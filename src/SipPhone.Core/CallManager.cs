using System.Diagnostics;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace SipPhone.Core;

public enum CallState { Idle, Calling, Alerting, Incoming, Connected, OnHold }

public enum CallDirection { Outgoing, Incoming }

/// <summary>Everything we know about one test call, for the report and the analyzer.</summary>
public sealed class CallRecord
{
    public CallDirection Direction { get; init; }
    public string Remote { get; init; } = "";
    public DateTime Started { get; init; } = DateTime.Now;
    public string CallId { get; set; } = "";
    public TimeSpan? TryingAfter { get; set; }
    public TimeSpan? RingingAfter { get; set; }
    public TimeSpan? AnsweredAfter { get; set; }
    public TimeSpan? Duration { get; set; }
    public int FinalStatus { get; set; }
    public string Result { get; set; } = "";
    public string EndedBy { get; set; } = "";
    public RtpStats Media { get; set; } = RtpStats.Empty;
    public List<string> Events { get; } = new();

    public bool WasAnswered => AnsweredAfter is not null;
}

/// <summary>
/// Places and receives test calls with SIPSorcery's <see cref="SIPUserAgent"/>, measures
/// setup timing and watches the media stream.
/// </summary>
public sealed class CallManager
{
    private readonly SipEngine _engine;
    private readonly IAudioProvider _audio;
    private readonly List<CallRecord> _history = new();
    private SIPUserAgent? _ua;
    private SIPServerUserAgent? _pendingIncoming;
    private VoIPMediaSession? _media;
    private RtpMonitor? _monitor;
    private Stopwatch _timer = new();
    private bool _localHangup;
    private bool _muted;

    public CallManager(SipEngine engine, IAudioProvider audio)
    {
        _engine = engine;
        _audio = audio;
    }

    public CallState State { get; private set; }
    public CallRecord? Current { get; private set; }
    public bool IsMuted => _muted;
    public IReadOnlyList<CallRecord> History { get { lock (_history) return _history.ToArray(); } }

    /// <summary>Raised on every state change with a short German status text.</summary>
    public event Action<CallState, string>? StateChanged;
    public event Action<string>? IncomingCall;
    public event Action<CallRecord>? CallEnded;
    public event Action<string>? Log;

    /// <summary>Live media statistics of the current call.</summary>
    public RtpStats LiveStats => _monitor?.Snapshot() ?? RtpStats.Empty;

    public TimeSpan Elapsed => _timer.Elapsed;

    /// <summary>Must be called after <see cref="SipEngine.Start"/> so we use the new transport.</summary>
    public void Attach()
    {
        Detach();
        var transport = _engine.Transport ?? throw new InvalidOperationException("SIP-Stack ist nicht gestartet.");
        var ua = new SIPUserAgent(transport, null);
        ua.ClientCallTrying += (_, _) => Mark(r => r.TryingAfter ??= _timer.Elapsed, "100 Trying");
        ua.ClientCallRinging += (_, resp) =>
        {
            Mark(r => r.RingingAfter ??= _timer.Elapsed, $"{resp.StatusCode} {resp.ReasonPhrase}");
            SetState(CallState.Alerting, "Es klingelt bei der Gegenstelle …");
        };
        ua.ClientCallAnswered += (_, resp) => Mark(r => r.FinalStatus = resp.StatusCode, $"{resp.StatusCode} {resp.ReasonPhrase}");
        ua.ClientCallFailed += (_, error, resp) =>
        {
            if (Current is { } r)
            {
                r.FinalStatus = resp?.StatusCode ?? 0;
                if (!_localHangup) r.Result = resp is null ? error : $"{resp.StatusCode} {resp.ReasonPhrase}";
            }
        };
        ua.OnIncomingCall += OnIncomingCall;
        ua.ServerCallCancelled += (_, cancel) =>
        {
            if (State == CallState.Incoming && IsCurrent(cancel?.Header.CallId)) End("Anrufer hat abgebrochen", "Gegenseite");
        };
        // Late events of an earlier call must not end the next one, so check state and Call-ID.
        ua.OnCallHungup += dialogue =>
        {
            if (State is CallState.Connected or CallState.OnHold && IsCurrent(dialogue?.CallId))
                End(_localHangup ? "Aufgelegt" : "Gegenseite hat aufgelegt", _localHangup ? "Lokal" : "Gegenseite");
        };
        ua.RemotePutOnHold += () => { _monitor?.Rebase(); Note("Gegenseite hat gehalten"); };
        ua.RemoteTookOffHold += () => { _monitor?.Rebase(); Note("Gegenseite hat das Halten beendet"); };
        ua.OnDtmfTone += (tone, _) => Note($"DTMF empfangen: {DtmfChar(tone)}");
        _ua = ua;
    }

    public void Detach()
    {
        if (_ua is null) return;
        if (State != CallState.Idle) End("Stack gestoppt", "Lokal");
        _ua.Dispose();
        _ua = null;
    }

    // ─── Outgoing

    public async Task<bool> CallAsync(string target)
    {
        var ua = Require();
        if (State != CallState.Idle) throw new InvalidOperationException("Es läuft bereits ein Anruf.");

        var uri = _engine.ToUri(target);
        Begin(new CallRecord { Direction = CallDirection.Outgoing, Remote = uri.ToString() });
        SetState(CallState.Calling, $"Rufe {uri} an …");

        var s = _engine.Settings;
        var user = s.Username.Length > 0 ? s.Username : "sipphone";
        var domain = s.HasServer ? s.ServerHost : uri.HostAddress;
        var descriptor = new SIPCallDescriptor(
            s.Username, s.Password, uri.ToString(),
            $"<sip:{user}@{domain}>", uri.ToString(), null, null,
            s.EffectiveAuthUser != s.Username ? s.EffectiveAuthUser : null,
            SIPCallDirection.Out, SDP.SDP_MIME_CONTENTTYPE, null, null);
        bool ok;
        try
        {
            ok = await ua.Call(descriptor, _media!, 60);
        }
        catch (Exception ex)
        {
            if (Current is { } r) r.Result = ex.Message;
            ok = false;
        }
        if (Current is { } rec && ua.Dialogue?.CallId is { } id) rec.CallId = id;

        if (ok)
        {
            Mark(r => r.AnsweredAfter = _timer.Elapsed, "Verbunden");
            SetState(CallState.Connected, "Verbunden mit " + uri);
        }
        else
        {
            End(Current?.Result is { Length: > 0 } reason ? reason : "Anruf fehlgeschlagen", _localHangup ? "Lokal" : "Gegenseite");
        }
        return ok;
    }

    // ─── Incoming

    private void OnIncomingCall(SIPUserAgent ua, SIPRequest invite)
    {
        if (State != CallState.Idle)
        {
            // Busy: answer statelessly so the running call is not disturbed.
            var busy = SIPResponse.GetResponse(invite, SIPResponseStatusCodesEnum.BusyHere, null);
            _ = _engine.Transport?.SendResponseAsync(busy);
            Note($"Zweiter Anruf von {invite.Header.From.FromURI} mit 486 abgewiesen");
            return;
        }

        var from = invite.Header.From.FromURI.ToString();
        Begin(new CallRecord { Direction = CallDirection.Incoming, Remote = from, CallId = invite.Header.CallId });
        _pendingIncoming = ua.AcceptCall(invite);
        _pendingIncoming.Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);
        Mark(r => r.RingingAfter = _timer.Elapsed, "180 Ringing gesendet");
        SetState(CallState.Incoming, "Eingehender Anruf von " + from);
        IncomingCall?.Invoke(from);
    }

    public async Task<bool> AnswerAsync()
    {
        var ua = Require();
        if (State != CallState.Incoming || _pendingIncoming is null) return false;
        var uas = _pendingIncoming;
        _pendingIncoming = null;
        bool ok = await ua.Answer(uas, _media!);
        if (ok)
        {
            if (!_media!.IsAudioStarted) await _media.Start();
            Mark(r => { r.AnsweredAfter = _timer.Elapsed; r.FinalStatus = 200; }, "Angenommen");
            SetState(CallState.Connected, "Verbunden mit " + Current?.Remote);
        }
        else
        {
            End("Annehmen fehlgeschlagen", "Lokal");
        }
        return ok;
    }

    public void Reject()
    {
        if (State != CallState.Incoming || _pendingIncoming is null) return;
        _pendingIncoming.Reject(SIPResponseStatusCodesEnum.Decline, null, null);
        _pendingIncoming = null;
        if (Current is { } r) r.FinalStatus = 603;
        End("Abgelehnt (603 Decline)", "Lokal");
    }

    // ─── During the call

    public void Hangup()
    {
        var ua = _ua;
        if (ua is null) return;
        _localHangup = true;
        switch (State)
        {
            case CallState.Calling or CallState.Alerting:
                if (Current is { } r) r.Result = "Abgebrochen (CANCEL)";   // before Cancel(): it can end the call synchronously
                ua.Cancel();
                break;
            case CallState.Incoming:
                Reject();
                return;
            case CallState.Connected or CallState.OnHold:
                ua.Hangup();
                End("Aufgelegt", "Lokal");
                break;
        }
    }

    public async Task ToggleHoldAsync()
    {
        var ua = Require();
        if (State == CallState.Connected)
        {
            ua.PutOnHold();
            await _media!.PutOnHold();
            _monitor?.Rebase();
            Note("Gehalten");
            SetState(CallState.OnHold, "Gehalten");
        }
        else if (State == CallState.OnHold)
        {
            ua.TakeOffHold();
            await _media!.TakeOffHold();
            _monitor?.Rebase();
            Note("Halten beendet");
            SetState(CallState.Connected, "Verbunden mit " + Current?.Remote);
        }
    }

    public async Task SetMutedAsync(bool muted)
    {
        _muted = muted;
        await _audio.SetMutedAsync(muted);
        Note(muted ? "Mikrofon stumm" : "Mikrofon an");
    }

    public async Task SendDtmfAsync(char key)
    {
        var ua = Require();
        if (State != CallState.Connected) return;
        byte tone = key switch
        {
            >= '0' and <= '9' => (byte)(key - '0'),
            '*' => 10,
            '#' => 11,
            _ => throw new ArgumentException("Ungültige DTMF-Taste: " + key),
        };
        await ua.SendDtmf(tone);
        Note($"DTMF gesendet: {key}");
    }

    // ─── Internals

    private void Begin(CallRecord record)
    {
        _localHangup = false;
        _muted = false;
        _timer = Stopwatch.StartNew();
        Current = record;
        _media = new VoIPMediaSession(new VoIPMediaSessionConfig { MediaEndPoint = _audio.Create() });
        _media.AcceptRtpFromAny = true;
        _monitor = new RtpMonitor(_media);
    }

    private void End(string result, string endedBy)
    {
        var record = Current;
        if (record is null) return;
        Current = null;

        record.Media = _monitor?.Snapshot() ?? RtpStats.Empty;
        if (record.WasAnswered) record.Duration = _timer.Elapsed - record.AnsweredAfter;
        if (string.IsNullOrEmpty(record.Result) || record.WasAnswered) record.Result = result;
        record.EndedBy = endedBy;
        record.Events.Add($"{_timer.Elapsed.TotalSeconds,7:0.000}s  Ende: {result}");
        if (string.IsNullOrEmpty(record.CallId)) record.CallId = _ua?.Dialogue?.CallId ?? "";
        _timer.Stop();

        try { _media?.Close("call ended"); } catch { /* already closed */ }
        _monitor?.Dispose();
        _media = null;
        _monitor = null;
        _pendingIncoming = null;

        lock (_history) _history.Add(record);
        _engine.Add(Summarize(record));
        SetState(CallState.Idle, result);
        CallEnded?.Invoke(record);
    }

    private static TestResult Summarize(CallRecord r)
    {
        var m = r.Media;
        var details = new List<string>
        {
            $"Richtung: {(r.Direction == CallDirection.Outgoing ? "abgehend" : "ankommend")}, Gegenstelle: {r.Remote}",
        };
        if (r.TryingAfter is { } t) details.Add($"100 Trying nach {t.TotalMilliseconds:0} ms");
        if (r.RingingAfter is { } g) details.Add($"Klingeln nach {g.TotalMilliseconds:0} ms");
        if (r.AnsweredAfter is { } a) details.Add($"Verbunden nach {a.TotalSeconds:0.0} s");
        if (r.Duration is { } d) details.Add($"Gesprächsdauer {d:mm\\:ss}");
        if (r.WasAnswered)
        {
            details.Add($"Codec: {(m.Codec.Length > 0 ? m.Codec : "unbekannt")}");
            details.Add($"RTP empfangen: {m.PacketsReceived} Pakete, verloren {m.PacketsLost} ({m.LossPercent:0.0} %), Jitter {m.JitterMs:0.0} ms (max {m.MaxJitterMs:0.0})");
            details.Add($"RTP gesendet: {m.PacketsSent} Pakete an {m.RtpTarget}");
            if (m.RtpSource.Length > 0) details.Add($"RTP kommt von {m.RtpSource}");
            if (m.RemoteLossPercent is { } rl) details.Add($"Sicht der Gegenstelle (RTCP): Verlust {rl:0.0} %, Jitter {m.RemoteJitterMs:0.0} ms");
        }
        details.AddRange(r.Events);

        Outcome outcome;
        if (!r.WasAnswered) outcome = r.FinalStatus is 486 or 603 or 487 ? Outcome.Info : Outcome.Failed;
        else if (m.PacketsReceived == 0 || m.LossPercent > 5 || m.JitterMs > 50) outcome = Outcome.Failed;
        else if (m.LossPercent > 1 || m.JitterMs > 30 || m.SourceDiffersFromSdp) outcome = Outcome.Warning;
        else outcome = Outcome.Ok;

        var summary = r.WasAnswered
            ? $"{r.Result} – {m.Codec}, Verlust {m.LossPercent:0.0} %, Jitter {m.JitterMs:0.0} ms"
            : r.Result;
        return new TestResult(r.Started, "Anruf", outcome, summary, details, r.Duration ?? TimeSpan.Zero);
    }

    private void Mark(Action<CallRecord> update, string text)
    {
        if (Current is not { } r) return;
        update(r);
        r.Events.Add($"{_timer.Elapsed.TotalSeconds,7:0.000}s  {text}");
    }

    private void Note(string text)
    {
        Mark(_ => { }, text);
        Log?.Invoke(text);
    }

    private void SetState(CallState state, string text)
    {
        State = state;
        StateChanged?.Invoke(state, text);
    }

    private bool IsCurrent(string? callId) =>
        Current is { } r && (string.IsNullOrEmpty(callId) || r.CallId.Length == 0 || r.CallId == callId);

    private SIPUserAgent Require() =>
        _ua ?? throw new InvalidOperationException("SIP-Stack ist nicht gestartet.");

    private static char DtmfChar(byte tone) => tone switch { < 10 => (char)('0' + tone), 10 => '*', 11 => '#', _ => '?' };
}
