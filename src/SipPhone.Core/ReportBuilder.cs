using System.Net;
using System.Reflection;
using System.Text;

namespace SipPhone.Core;

/// <summary>Everything that goes into a diagnostic report.</summary>
public sealed record ReportData(
    DiagSettings Settings,
    string LocalEndPoint,
    IReadOnlyList<TestResult> Results,
    IReadOnlyList<CallRecord> Calls,
    IReadOnlyList<TraceEntry> Trace,
    IReadOnlyList<Finding> Findings);

/// <summary>Writes the report as a self-contained HTML page or as plain text (for tickets).</summary>
public static class ReportBuilder
{
    private static string Version =>
        (Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly()).GetName().Version?.ToString(3) ?? "1.0.0";

    public static string Text(ReportData d)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SipPhone Diagnosebericht – {DateTime.Now:dd.MM.yyyy HH:mm:ss} (v{Version})");
        sb.AppendLine(new string('=', 72));
        foreach (var (k, v) in SettingsRows(d)) sb.AppendLine($"{k,-16} {v}");

        sb.AppendLine().AppendLine("ERGEBNIS");
        foreach (var f in d.Findings) sb.AppendLine($"  [{Label(f.Severity)}] {f.Title}{Environment.NewLine}         {f.Hint}");

        sb.AppendLine().AppendLine("TESTS");
        foreach (var r in d.Results)
        {
            sb.AppendLine($"  {r.Time:HH:mm:ss}  {r.Name,-13} [{Label(r.Outcome)}] {r.Summary}");
            foreach (var line in r.Details) sb.AppendLine($"                 {line}");
        }

        foreach (var group in CallGroups(d.Trace))
        {
            sb.AppendLine().AppendLine($"CALL-FLOW  {group.Key}");
            sb.AppendLine(CallFlowRenderer.Render(group));
        }

        sb.AppendLine().AppendLine("SIP-TRACE");
        foreach (var e in d.Trace)
        {
            sb.AppendLine($"--- #{e.Index} {e.Time:HH:mm:ss.fff} {(e.Direction == TraceDirection.Out ? "→" : "←")} {e.Remote} ---");
            sb.AppendLine(e.Raw.TrimEnd());
        }
        return sb.ToString();
    }

    public static string Html(ReportData d)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html lang="de"><head><meta charset="utf-8">
            <title>SipPhone Diagnosebericht</title>
            <style>
            body{font:14px/1.45 system-ui,Segoe UI,sans-serif;margin:24px auto;max-width:1100px;color:#1f2328;padding:0 16px}
            h1{font-size:22px;margin-bottom:2px} h2{font-size:17px;margin-top:28px;border-bottom:1px solid #d0d7de;padding-bottom:4px}
            .sub{color:#59636e;margin-top:0} table{border-collapse:collapse;width:100%} td,th{padding:5px 8px;border-bottom:1px solid #eaeef2;text-align:left;vertical-align:top}
            th{background:#f6f8fa;font-weight:600} .badge{display:inline-block;padding:1px 8px;border-radius:10px;font-size:12px;font-weight:600;color:#fff}
            .Ok{background:#1a7f37}.Warning{background:#bf8700}.Failed{background:#cf222e}.Info{background:#0969da}
            .finding{border-left:4px solid;padding:6px 10px;margin:8px 0;background:#f6f8fa}
            .f-Ok{border-color:#1a7f37}.f-Warning{border-color:#bf8700}.f-Failed{border-color:#cf222e}.f-Info{border-color:#0969da}
            pre{background:#f6f8fa;padding:10px;overflow:auto;font:12px/1.35 Consolas,monospace;border-radius:6px}
            details{margin:4px 0} summary{cursor:pointer} .muted{color:#59636e}
            </style></head><body>
            """);
        sb.Append($"<h1>SipPhone Diagnosebericht</h1><p class=\"sub\">{DateTime.Now:dd.MM.yyyy HH:mm:ss} · SipPhone v{Version}</p>");

        sb.Append("<h2>Einstellungen</h2><table>");
        foreach (var (k, v) in SettingsRows(d)) sb.Append($"<tr><th style=\"width:180px\">{E(k)}</th><td>{E(v)}</td></tr>");
        sb.Append("</table>");

        sb.Append("<h2>Ergebnis</h2>");
        foreach (var f in d.Findings)
            sb.Append($"<div class=\"finding f-{f.Severity}\"><span class=\"badge {f.Severity}\">{Label(f.Severity)}</span> <b>{E(f.Title)}</b><br><span class=\"muted\">{E(f.Hint)}</span></div>");
        if (d.Findings.Count == 0) sb.Append("<p class=\"muted\">Noch keine Tests durchgeführt.</p>");

        sb.Append("<h2>Tests</h2><table><tr><th>Zeit</th><th>Test</th><th>Status</th><th>Ergebnis</th></tr>");
        foreach (var r in d.Results)
        {
            sb.Append($"<tr><td>{r.Time:HH:mm:ss}</td><td>{E(r.Name)}</td><td><span class=\"badge {r.Outcome}\">{Label(r.Outcome)}</span></td><td>{E(r.Summary)}");
            if (r.Details.Count > 0)
                sb.Append("<details><summary class=\"muted\">Details</summary><pre>").Append(E(string.Join("\n", r.Details))).Append("</pre></details>");
            sb.Append("</td></tr>");
        }
        sb.Append("</table>");

        sb.Append("<h2>Call-Flow</h2>");
        foreach (var group in CallGroups(d.Trace))
            sb.Append($"<details open><summary>{E(group.First().CSeqMethod)} · Call-ID {E(group.Key)}</summary><pre>{E(CallFlowRenderer.Render(group))}</pre></details>");

        sb.Append("<h2>SIP-Trace</h2>");
        foreach (var e in d.Trace)
        {
            var arrow = e.Direction == TraceDirection.Out ? "→" : "←";
            sb.Append($"<details><summary>#{e.Index} {e.Time:HH:mm:ss.fff} {arrow} {E(e.Remote)} · <b>{E(e.Label)}</b>{(e.HasSdp ? " (SDP)" : "")}</summary><pre>{E(e.Raw)}</pre></details>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>Trace grouped by Call-ID, in order of first appearance.</summary>
    public static IEnumerable<IGrouping<string, TraceEntry>> CallGroups(IEnumerable<TraceEntry> trace) =>
        trace.Where(e => e.CallId.Length > 0).GroupBy(e => e.CallId);

    private static IEnumerable<(string, string)> SettingsRows(ReportData d)
    {
        var s = d.Settings;
        yield return ("Modus", s.HasServer ? "TK-Anlage / Registrar" : "Peer-to-Peer");
        if (s.HasServer) yield return ("Server", s.Server);
        if (s.Username.Length > 0) yield return ("Benutzer", s.Username);
        if (s.AuthUsername.Length > 0 && s.AuthUsername != s.Username) yield return ("Auth-Benutzer", s.AuthUsername);
        yield return ("Passwort", s.Password.Length > 0 ? "******** (nicht im Bericht)" : "(leer)");
        yield return ("Lokaler SIP-Port", d.LocalEndPoint);
        yield return ("Rechner-IPs", string.Join(", ", LocalAddresses()));
    }

    private static IEnumerable<string> LocalAddresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.ToString());
        }
        catch { return []; }
    }

    private static string Label(Outcome o) => o switch
    {
        Outcome.Ok => "OK",
        Outcome.Warning => "WARNUNG",
        Outcome.Failed => "FEHLER",
        _ => "INFO",
    };

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
