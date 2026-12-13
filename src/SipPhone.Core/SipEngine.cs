using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace SipPhone.Core;

public enum RegistrationState { NotRegistered, Registering, Registered, Failed }

/// <summary>
/// Owns the SIP transport and runs the network tests: DNS lookup, OPTIONS ping and registration.
/// All events are raised on background threads.
/// </summary>
public sealed class SipEngine : IDisposable
{
    private readonly List<TestResult> _results = new();
    private readonly Lock _lock = new();
    private SIPRegistrationUserAgent? _registration;

    public SipTracer Tracer { get; } = new();
    public SIPTransport? Transport { get; private set; }
    public DiagSettings Settings { get; private set; } = new();
    public bool IsRunning => Transport is not null;
    public RegistrationState Registration { get; private set; }

    /// <summary>Address the transport actually listens on, e.g. "0.0.0.0:5070 (UDP)".</summary>
    public string LocalEndPoint { get; private set; } = "";

    public event Action<TestResult>? ResultAdded;
    public event Action<RegistrationState, string>? RegistrationChanged;
    public event Action<string>? Log;

    public IReadOnlyList<TestResult> Results { get { lock (_lock) return _results.ToArray(); } }

    // ─── Lifecycle

    /// <summary>Opens the SIP port. Throws <see cref="SocketException"/> if the port is in use.</summary>
    public void Start(DiagSettings settings)
    {
        Stop();
        Settings = settings;
        var transport = new SIPTransport();
        var ep = new IPEndPoint(IPAddress.Any, settings.LocalPort);
        SIPChannel channel = settings.Transport == SipTransportKind.Tcp
            ? new SIPTCPChannel(ep)
            : new SIPUDPChannel(ep);
        transport.AddSIPChannel(channel);
        Tracer.Attach(transport);
        transport.SIPTransportRequestReceived += OnRequestReceived;
        Transport = transport;
        LocalEndPoint = $"{ep} ({settings.Transport.ToString().ToUpperInvariant()})";
        Log?.Invoke($"SIP-Stack gestartet auf {LocalEndPoint}");
    }

    public void Stop()
    {
        if (_registration is not null)
        {
            try { _registration.Stop(false); } catch { /* already gone */ }
            _registration = null;
            SetRegistration(RegistrationState.NotRegistered, "Gestoppt");
        }
        Transport?.Shutdown();
        Transport = null;
    }

    public void Dispose() => Stop();

    public void ClearResults()
    {
        lock (_lock) _results.Clear();
    }

    /// <summary>Answers OPTIONS from the other side so they see us as alive.</summary>
    private async Task OnRequestReceived(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        if (request.Method == SIPMethodsEnum.OPTIONS && Transport is { } t)
        {
            var ok = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.Ok, null);
            await t.SendResponseAsync(ok);
        }
    }

    // ─── Target parsing

    /// <summary>
    /// Turns user input into a SIP URI: "100" → sip:100@server, "10.0.0.5" → sip:10.0.0.5,
    /// "alice@host" → sip:alice@host, "sip:..." stays as it is.
    /// </summary>
    public SIPURI ToUri(string input)
    {
        input = input.Trim();
        if (input.Length == 0)
        {
            if (!Settings.HasServer) throw new ArgumentException("Kein Ziel angegeben und kein Server eingestellt.");
            input = Settings.Server;
        }
        if (input.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || input.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
            return SIPURI.ParseSIPURIRelaxed(input);
        if (!input.Contains('@') && !input.Contains('.') && !input.Contains(':') && Settings.HasServer)
            return SIPURI.ParseSIPURIRelaxed($"sip:{input}@{Settings.Server}");
        return SIPURI.ParseSIPURIRelaxed("sip:" + input);
    }

    // ─── Tests

    public async Task<TestResult> ResolveAsync(string target)
    {
        var transport = Require();
        var sw = Stopwatch.StartNew();
        var uri = ToUri(target);
        try
        {
            var ep = await transport.ResolveSIPUriAsync(uri);
            sw.Stop();
            if (ep is null || ep == SIPEndPoint.Empty || ep.Address is null)
                return Add(new(DateTime.Now, "DNS", Outcome.Failed, $"{uri.Host} konnte nicht aufgelöst werden",
                    ["Hostname prüfen, DNS-Server erreichbar?"], sw.Elapsed));

            var details = new List<string> { $"URI: {uri}", $"Ziel: {ep}" };
            if (IsPrivate(ep.Address)) details.Add("Ziel ist eine private Adresse (LAN).");
            return Add(new(DateTime.Now, "DNS", Outcome.Ok, $"{uri.Host} → {ep.Address}:{ep.Port} ({sw.ElapsedMilliseconds} ms)", details, sw.Elapsed));
        }
        catch (Exception ex)
        {
            return Add(new(DateTime.Now, "DNS", Outcome.Failed, $"Fehler: {ex.Message}", [], sw.Elapsed));
        }
    }

    /// <summary>Sends <paramref name="count"/> OPTIONS requests and measures the round trip time.</summary>
    public async Task<TestResult> OptionsPingAsync(string target, int count = 4, int timeoutMs = 3000, CancellationToken ct = default)
    {
        Require();
        var uri = ToUri(target);
        var rtts = new List<double>();
        var details = new List<string> { $"Ziel: {uri}" };
        var total = Stopwatch.StartNew();
        int lastStatus = 0;
        string lastReason = "", userAgent = "";

        for (int i = 1; i <= count && !ct.IsCancellationRequested; i++)
        {
            var (resp, ms) = await SendOptionsAsync(uri, timeoutMs, ct);
            if (resp is null)
            {
                details.Add($"#{i}: keine Antwort nach {timeoutMs} ms");
            }
            else
            {
                rtts.Add(ms);
                lastStatus = resp.StatusCode;
                lastReason = resp.ReasonPhrase;
                userAgent = resp.Header.UserAgent ?? resp.Header.Server ?? userAgent;
                details.Add($"#{i}: {resp.StatusCode} {resp.ReasonPhrase} in {ms:0.0} ms");
            }
            if (i < count) await Task.Delay(500, ct).ContinueWith(_ => { });
        }
        total.Stop();

        if (!string.IsNullOrWhiteSpace(userAgent)) details.Add($"Gegenstelle: {userAgent}");
        int lost = count - rtts.Count;
        if (rtts.Count == 0)
            return Add(new(DateTime.Now, "OPTIONS", Outcome.Failed, $"Keine Antwort von {uri.Host} ({count}/{count} verloren)",
                details, total.Elapsed));

        var summary = $"{lastStatus} {lastReason}, RTT min/Ø/max {rtts.Min():0}/{rtts.Average():0}/{rtts.Max():0} ms, Verlust {lost}/{count}";
        var outcome = lost > 0 || rtts.Average() > 150 ? Outcome.Warning : Outcome.Ok;
        if (lastStatus is 401 or 407) details.Add("Server verlangt Authentifizierung auch für OPTIONS – Erreichbarkeit ist trotzdem bestätigt.");
        return Add(new(DateTime.Now, "OPTIONS", outcome, summary, details, total.Elapsed));
    }

    private async Task<(SIPResponse? Response, double Ms)> SendOptionsAsync(SIPURI uri, int timeoutMs, CancellationToken ct)
    {
        var transport = Require();
        var request = SIPRequest.GetRequest(SIPMethodsEnum.OPTIONS, uri);
        if (!string.IsNullOrWhiteSpace(Settings.Username))
        {
            var fromUri = SIPURI.ParseSIPURIRelaxed($"sip:{Settings.Username}@{(Settings.HasServer ? Settings.ServerHost : uri.HostAddress)}");
            request.Header.From = new SIPFromHeader(null, fromUri, CallProperties.CreateNewTag());
        }
        var tcs = new TaskCompletionSource<SIPResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tx = new SIPNonInviteTransaction(transport, request, null);
        tx.NonInviteTransactionFinalResponseReceived += (_, _, _, resp) =>
        {
            tcs.TrySetResult(resp);
            return Task.FromResult(SocketError.Success);
        };
        tx.NonInviteTransactionFailed += (_, _) => tcs.TrySetResult(null);

        var sw = Stopwatch.StartNew();
        tx.SendRequest();
        var finished = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, ct));
        sw.Stop();
        return finished == tcs.Task ? (await tcs.Task, sw.Elapsed.TotalMilliseconds) : (null, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// Registers with the server and waits for the first result. On success the registration
    /// stays active (and refreshes itself) so incoming test calls can reach us.
    /// </summary>
    public async Task<TestResult> RegisterAsync(int timeoutMs = 10000)
    {
        var transport = Require();
        if (!Settings.HasServer)
            return Add(new(DateTime.Now, "Registrierung", Outcome.Failed, "Kein Server eingestellt", [], TimeSpan.Zero));
        if (string.IsNullOrWhiteSpace(Settings.Username))
            return Add(new(DateTime.Now, "Registrierung", Outcome.Failed, "Kein Benutzer eingestellt", [], TimeSpan.Zero));

        _registration?.Stop(false);
        SetRegistration(RegistrationState.Registering, $"Registriere {Settings.Username}@{Settings.Server} …");

        // AOR sip:user@domain, separate auth user possible. The transport fills in the real
        // local address for the 0.0.0.0 placeholder in the Contact.
        var aor = SIPURI.ParseSIPURIRelaxed($"sip:{Settings.Username}@{Settings.ServerHost}");
        var contact = SIPURI.ParseSIPURIRelaxed($"sip:{Settings.Username}@0.0.0.0:0");
        var reg = new SIPRegistrationUserAgent(transport, null, aor, Settings.EffectiveAuthUser, Settings.Password,
            null, Settings.Server, contact, Settings.RegisterExpiry, null);
        _registration = reg;

        var tcs = new TaskCompletionSource<(bool Ok, SIPResponse? Resp, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        reg.RegistrationSuccessful += (_, resp) =>
        {
            tcs.TrySetResult((true, resp, ""));
            SetRegistration(RegistrationState.Registered, $"Registriert als {Settings.Username}@{Settings.ServerHost}");
        };
        reg.RegistrationFailed += (_, resp, err) =>
        {
            tcs.TrySetResult((false, resp, err));
            SetRegistration(RegistrationState.Failed, "Registrierung fehlgeschlagen: " + err);
        };
        reg.RegistrationTemporaryFailure += (_, resp, err) =>
        {
            tcs.TrySetResult((false, resp, err));
            SetRegistration(RegistrationState.Failed, "Registrierung vorübergehend fehlgeschlagen: " + err);
        };
        reg.RegistrationRemoved += (_, _) => SetRegistration(RegistrationState.NotRegistered, "Registrierung entfernt");

        var sw = Stopwatch.StartNew();
        reg.Start();
        var finished = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        sw.Stop();

        var details = new List<string> { $"Konto: {Settings.Username}@{Settings.Server}" };
        if (Settings.EffectiveAuthUser != Settings.Username) details.Add($"Auth-Benutzer: {Settings.EffectiveAuthUser}");

        if (finished != tcs.Task)
        {
            reg.Stop(false);
            _registration = null;
            SetRegistration(RegistrationState.Failed, "Keine Antwort vom Registrar");
            details.Add("Kein Ergebnis innerhalb von " + timeoutMs / 1000 + " s.");
            return Add(new(DateTime.Now, "Registrierung", Outcome.Failed, "Keine Antwort vom Registrar", details, sw.Elapsed));
        }

        var (ok, resp, error) = await tcs.Task;
        if (resp is not null)
        {
            details.Add($"Antwort: {resp.StatusCode} {resp.ReasonPhrase}");
            if (resp.Header.Expires > 0) details.Add($"Gültig für {resp.Header.Expires} s");
            if (resp.Header.Contact?.Count > 0) details.Add("Contact: " + string.Join(", ", resp.Header.Contact.Select(c => c.ToString())));
            var ua = resp.Header.Server ?? resp.Header.UserAgent;
            if (!string.IsNullOrWhiteSpace(ua)) details.Add("Server: " + ua);
        }
        if (ok)
            return Add(new(DateTime.Now, "Registrierung", Outcome.Ok, $"Registriert in {sw.ElapsedMilliseconds} ms", details, sw.Elapsed));

        reg.Stop(false);
        _registration = null;
        details.Add("Fehler: " + error);
        var summary = resp is null ? error : $"{resp.StatusCode} {resp.ReasonPhrase}";
        return Add(new(DateTime.Now, "Registrierung", Outcome.Failed, summary, details, sw.Elapsed));
    }

    /// <summary>Sends REGISTER with Expires: 0 and waits briefly for the server's answer.</summary>
    public async Task UnregisterAsync(int timeoutMs = 2000)
    {
        var reg = _registration;
        if (reg is null) return;
        _registration = null;
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reg.RegistrationRemoved += (_, _) => removed.TrySetResult();
        reg.RegistrationFailed += (_, _, _) => removed.TrySetResult();
        reg.Stop(true);
        await Task.WhenAny(removed.Task, Task.Delay(timeoutMs));
        SetRegistration(RegistrationState.NotRegistered, "Abgemeldet");
    }

    // ─── Helpers

    public TestResult Add(TestResult result)
    {
        lock (_lock) _results.Add(result);
        ResultAdded?.Invoke(result);
        return result;
    }

    private void SetRegistration(RegistrationState state, string text)
    {
        Registration = state;
        RegistrationChanged?.Invoke(state, text);
    }

    private SIPTransport Require() =>
        Transport ?? throw new InvalidOperationException("SIP-Stack ist nicht gestartet.");

    public static bool IsPrivate(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);   // carrier-grade NAT
    }
}
