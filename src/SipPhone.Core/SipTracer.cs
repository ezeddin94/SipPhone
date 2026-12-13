using System.Text.RegularExpressions;
using SIPSorcery.SIP;

namespace SipPhone.Core;

public enum TraceDirection { In, Out }

/// <summary>One SIP message as it went over the wire.</summary>
public sealed record TraceEntry(
    int Index,
    DateTime Time,
    TraceDirection Direction,
    string Local,
    string Remote,
    string Label,
    string CallId,
    string CSeqMethod,
    int CSeq,
    int StatusCode,
    bool HasSdp,
    bool IsRetransmit,
    string Raw)
{
    public bool IsRequest => StatusCode == 0;

    /// <summary>Codec names from the SDP body, e.g. "PCMU, PCMA, telephone-event".</summary>
    public string SdpCodecs => HasSdp ? string.Join(", ", SdpInfo.Codecs(Raw)) : "";

    /// <summary>Connection address from the SDP body (c= line), if any.</summary>
    public string? SdpAddress => HasSdp ? SdpInfo.ConnectionAddress(Raw) : null;
}

/// <summary>Records every SIP request and response that passes the transport.</summary>
public sealed class SipTracer
{
    private readonly List<TraceEntry> _entries = new();
    private readonly Lock _lock = new();
    private int _next;

    public event Action<TraceEntry>? EntryAdded;
    public event Action? Cleared;

    public IReadOnlyList<TraceEntry> Snapshot()
    {
        lock (_lock) return _entries.ToArray();
    }

    public void Clear()
    {
        lock (_lock) _entries.Clear();
        Cleared?.Invoke();
    }

    public void Attach(SIPTransport transport)
    {
        transport.SIPRequestInTraceEvent += (l, r, req) => Add(TraceDirection.In, l, r, req, false);
        transport.SIPRequestOutTraceEvent += (l, r, req) => Add(TraceDirection.Out, l, r, req, false);
        transport.SIPResponseInTraceEvent += (l, r, resp) => Add(TraceDirection.In, l, r, resp, false);
        transport.SIPResponseOutTraceEvent += (l, r, resp) => Add(TraceDirection.Out, l, r, resp, false);
        transport.SIPBadRequestInTraceEvent += (l, r, msg, _, raw) => AddBad(l, r, msg, raw);
        transport.SIPBadResponseInTraceEvent += (l, r, msg, _, raw) => AddBad(l, r, msg, raw);
    }

    private void Add(TraceDirection dir, SIPEndPoint local, SIPEndPoint remote, SIPRequest req, bool retransmit)
    {
        var h = req.Header;
        var label = req.Method.ToString();
        Push(dir, local, remote, label, h.CallId, h.CSeqMethod.ToString(), h.CSeq, 0, HasSdp(h.ContentType, req.Body), retransmit, req.ToString());
    }

    private void Add(TraceDirection dir, SIPEndPoint local, SIPEndPoint remote, SIPResponse resp, bool retransmit)
    {
        var h = resp.Header;
        var label = $"{resp.StatusCode} {resp.ReasonPhrase}";
        Push(dir, local, remote, label, h.CallId, h.CSeqMethod.ToString(), h.CSeq, resp.StatusCode, HasSdp(h.ContentType, resp.Body), retransmit, resp.ToString());
    }

    private void AddBad(SIPEndPoint local, SIPEndPoint remote, string message, string raw) =>
        Push(TraceDirection.In, local, remote, "Ungültige Nachricht: " + message, "", "", 0, -1, false, false, raw);

    private void Push(TraceDirection dir, SIPEndPoint local, SIPEndPoint remote, string label, string? callId,
        string cseqMethod, int cseq, int status, bool sdp, bool retransmit, string raw)
    {
        callId ??= "";
        TraceEntry entry;
        lock (_lock)
        {
            // An identical message sent again within the same transaction is a retransmission.
            retransmit |= dir == TraceDirection.Out && _entries.Any(e =>
                e.Direction == TraceDirection.Out && e.CallId == callId && e.CSeq == cseq &&
                e.CSeqMethod == cseqMethod && e.StatusCode == status && e.Label == label && e.Remote == Format(remote));
            entry = new TraceEntry(++_next, DateTime.Now, dir, Format(local), Format(remote), label,
                callId, cseqMethod, cseq, status, sdp, retransmit, raw);
            _entries.Add(entry);
        }
        EntryAdded?.Invoke(entry);
    }

    private static bool HasSdp(string? contentType, string? body) =>
        !string.IsNullOrEmpty(body) && (contentType ?? "").Contains("sdp", StringComparison.OrdinalIgnoreCase);

    public static string Format(SIPEndPoint? ep) =>
        ep is null || ep.Address is null ? "?" : $"{ep.Address}:{ep.Port}";
}

/// <summary>Small helpers to read the interesting bits out of an SDP body.</summary>
public static partial class SdpInfo
{
    public static IEnumerable<string> Codecs(string message) =>
        RtpMap().Matches(message).Select(m => m.Groups[1].Value).Distinct();

    public static string? ConnectionAddress(string message)
    {
        var m = Connection().Match(message);
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"a=rtpmap:\d+\s+([^/\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RtpMap();

    [GeneratedRegex(@"c=IN IP[46] ([^\s\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Connection();
}
