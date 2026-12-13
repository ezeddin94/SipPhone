using System.Net;

namespace SipPhone.Core;

/// <summary>
/// Turns raw test results, calls and the SIP trace into plain-language findings
/// ("wrong password", "one-way audio, probably NAT", ...).
/// </summary>
public static class Analyzer
{
    public static IReadOnlyList<Finding> Analyze(
        IReadOnlyList<TestResult> results,
        IReadOnlyList<CallRecord> calls,
        IReadOnlyList<TraceEntry> trace)
    {
        var f = new List<Finding>();
        CheckSignalling(trace, f);
        CheckNat(trace, f);
        CheckOptions(results, f);
        foreach (var call in calls) CheckCall(call, f);

        if (f.Count == 0 && (results.Count > 0 || trace.Count > 0))
            f.Add(new(Outcome.Ok, "Keine Auffälligkeiten", "Alle durchgeführten Tests sehen gut aus."));
        return f.DistinctBy(x => x.Title).ToList();
    }

    private static void CheckSignalling(IReadOnlyList<TraceEntry> trace, List<Finding> f)
    {
        var responses = trace.Where(e => e.Direction == TraceDirection.In && e.StatusCode > 0).ToList();

        // Two challenges in a row for the same dialog/method (the second one answering our
        // authenticated retry) → the credentials were rejected. Refreshes (401, 200, 401, 200) are fine.
        var repeatedChallenge = responses
            .Where(e => e.StatusCode >= 200 && !e.IsRetransmit)
            .GroupBy(e => (e.CallId, e.CSeqMethod))
            .FirstOrDefault(g => g.DistinctBy(e => e.CSeq).Zip(g.DistinctBy(e => e.CSeq).Skip(1))
                .Any(p => p.First.StatusCode is 401 or 407 && p.Second.StatusCode is 401 or 407));
        if (repeatedChallenge is not null)
            f.Add(new(Outcome.Failed, $"Anmeldedaten abgelehnt ({repeatedChallenge.Key.CSeqMethod})",
                "Der Server hat die Authentifizierung zweimal verlangt. Benutzer, Auth-Benutzer oder Passwort sind falsch."));

        foreach (var code in responses.Select(e => e.StatusCode).Distinct())
        {
            var hint = code switch
            {
                403 => ("403 Forbidden", "Der Server lehnt ab: Konto gesperrt, falsche Domain oder IP-Adresse nicht freigegeben."),
                404 => ("404 Not Found", "Benutzer oder Rufnummer ist dem Server unbekannt. Schreibweise und Domain prüfen."),
                408 => ("408 Request Timeout", "Ein nachgelagertes Ziel hat nicht geantwortet."),
                480 => ("480 Temporarily Unavailable", "Ziel ist zurzeit nicht erreichbar (nicht registriert oder DND)."),
                488 or 415 or 606 => ($"{code} – Medien nicht akzeptiert", "Die Gegenstelle akzeptiert kein angebotenes Codec/SDP. Codecs auf beiden Seiten vergleichen (z. B. PCMA/PCMU)."),
                500 or 502 or 503 or 504 => ($"{code} – Serverfehler", "Der Server oder ein Trunk hat ein Problem. Server-Log prüfen."),
                _ => default((string, string)?),
            };
            if (hint is { } h) f.Add(new(Outcome.Failed, h.Item1, h.Item2));
        }

        // Requests we sent that never got any response.
        var unanswered = trace
            .Where(e => e.Direction == TraceDirection.Out && e.IsRequest && e.CSeqMethod != "ACK" && !e.IsRetransmit)
            .Where(req => !responses.Any(r => r.CallId == req.CallId && r.CSeq == req.CSeq && r.CSeqMethod == req.CSeqMethod))
            .Select(e => e.Remote).Distinct().ToList();
        foreach (var remote in unanswered)
            f.Add(new(Outcome.Failed, $"Keine Antwort von {remote}",
                "Anfragen blieben unbeantwortet: Server/Port falsch, Firewall blockiert UDP 5060 oder das Ziel ist aus."));

        int retransmits = trace.Count(e => e.IsRetransmit);
        if (retransmits > 0 && unanswered.Count == 0)
            f.Add(new(Outcome.Warning, $"{retransmits} SIP-Wiederholungen",
                "Nachrichten mussten wiederholt werden. Hinweis auf Paketverlust oder eine langsame Gegenstelle."));

        if (trace.Any(e => e.StatusCode == -1))
            f.Add(new(Outcome.Warning, "Ungültige SIP-Nachrichten empfangen",
                "Ein Gerät sendet fehlerhafte SIP-Pakete. Details im SIP-Trace."));
    }

    private static void CheckNat(IReadOnlyList<TraceEntry> trace, List<Finding> f)
    {
        // Our own SDP shows a private address while the other side is public → audio may not reach us.
        var ownSdp = trace.FirstOrDefault(e => e.Direction == TraceDirection.Out && e.HasSdp);
        if (ownSdp?.SdpAddress is { } own && IPAddress.TryParse(own, out var ownIp) && SipEngine.IsPrivate(ownIp))
        {
            var remoteHost = ownSdp.Remote[..ownSdp.Remote.LastIndexOf(':')];
            if (IPAddress.TryParse(remoteHost, out var remoteIp) && !SipEngine.IsPrivate(remoteIp))
                f.Add(new(Outcome.Warning, "Private IP im SDP an öffentlichen Server",
                    $"Wir melden {own} als Medienadresse an {remoteHost}. Ohne STUN/SBC oder NAT-Hilfe des Servers kommt evtl. kein Audio an."));
        }
    }

    private static void CheckOptions(IReadOnlyList<TestResult> results, List<Finding> f)
    {
        foreach (var r in results.Where(r => r.Name == "OPTIONS" && r.Outcome == Outcome.Warning))
            f.Add(new(Outcome.Warning, "Signalisierung langsam oder verlustbehaftet", r.Summary));
    }

    private static void CheckCall(CallRecord c, List<Finding> f)
    {
        if (!c.WasAnswered) return;
        var m = c.Media;
        var when = c.Started.ToString("HH:mm:ss");

        if (m.PacketsReceived == 0)
            f.Add(new(Outcome.Failed, $"Kein Audio empfangen (Anruf {when})",
                "Einseitiges Audio: Es kamen keine RTP-Pakete an. Typisch für NAT/Firewall – RTP-Portbereich freigeben oder STUN/SBC nutzen."));
        else if (m.PacketsSent == 0 && c.Duration?.TotalSeconds > 6)
            f.Add(new(Outcome.Warning, $"Kein Senden bestätigt (Anruf {when})",
                "Es wurde kein RTCP-Senderbericht erzeugt. Mikrofon prüfen."));

        if (m.LossPercent > 5)
            f.Add(new(Outcome.Failed, $"Hoher Paketverlust {m.LossPercent:0.0} % (Anruf {when})", "Ab 5 % wird Sprache deutlich abgehackt. Netzwerk/WLAN prüfen, QoS einrichten."));
        else if (m.LossPercent > 1)
            f.Add(new(Outcome.Warning, $"Paketverlust {m.LossPercent:0.0} % (Anruf {when})", "Leichte Aussetzer möglich. Über 1 % ist für Sprache grenzwertig."));

        if (m.JitterMs > 50)
            f.Add(new(Outcome.Failed, $"Sehr hoher Jitter {m.JitterMs:0} ms (Anruf {when})", "Laufzeitschwankungen über 50 ms führen zu Aussetzern. Auslastung und QoS prüfen."));
        else if (m.JitterMs > 30)
            f.Add(new(Outcome.Warning, $"Erhöhter Jitter {m.JitterMs:0} ms (Anruf {when})", "Über 30 ms kann der Jitter-Puffer an Grenzen kommen."));

        if (m.SourceDiffersFromSdp)
            f.Add(new(Outcome.Warning, $"NAT erkannt (Anruf {when})",
                $"Das SDP nennt {m.RtpTarget}, das Audio kommt aber von {m.RtpSource}. Ein NAT-Router schreibt Adressen um."));

        if (m.MediaTimeout)
            f.Add(new(Outcome.Failed, $"RTP-Timeout (Anruf {when})", "Der Audiostrom ist während des Gesprächs abgerissen."));

        if (m.RemoteLossPercent > 5)
            f.Add(new(Outcome.Warning, $"Gegenstelle meldet {m.RemoteLossPercent:0.0} % Verlust (Anruf {when})",
                "Unser gesendetes Audio kommt bei der Gegenseite lückenhaft an (Upload-Richtung prüfen)."));
    }
}
