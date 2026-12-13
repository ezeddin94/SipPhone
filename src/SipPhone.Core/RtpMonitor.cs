using System.Diagnostics;
using System.Net;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace SipPhone.Core;

/// <summary>Media quality of one call at a point in time.</summary>
public sealed record RtpStats(
    string Codec,
    int ClockRate,
    long PacketsReceived,
    long BytesReceived,
    long PacketsExpected,
    long PacketsLost,
    double LossPercent,
    double JitterMs,
    double MaxJitterMs,
    int OutOfOrder,
    long PacketsSent,
    string RtpSource,
    string RtpTarget,
    double? RemoteLossPercent,
    long? RemoteLostTotal,
    double? RemoteJitterMs,
    double? SecondsSinceLastPacket,
    bool MediaTimeout)
{
    public static RtpStats Empty { get; } = new("", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "", "", null, null, null, null, false);

    /// <summary>True if RTP arrives from a different address than the SDP announced (typical for NAT).</summary>
    public bool SourceDiffersFromSdp =>
        RtpSource.Length > 0 && RtpTarget.Length > 0 && Host(RtpSource) != Host(RtpTarget);

    private static string Host(string endPoint) => endPoint[..endPoint.LastIndexOf(':')];
}

/// <summary>
/// Collects RTP/RTCP statistics for one media session: loss from sequence numbers,
/// interarrival jitter as in RFC 3550 (A.8) and the remote side's view from RTCP reports.
/// </summary>
public sealed class RtpMonitor : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly RTPSession _session;

    private string _codec = "";
    private int _clockRate = 8000;
    private long _received, _bytes, _sent;
    private int _outOfOrder;
    private bool _haveSeq;
    private long _baseSeq, _maxSeq;          // extended sequence numbers (with wrap-around cycles)
    private long _expectedBefore;            // expected packets of earlier segments (before hold)
    private bool _haveTransit;
    private double _lastTransit, _jitter, _maxJitter;
    private double _lastPacketAt = -1;
    private IPEndPoint? _source;
    private double? _remoteLoss, _remoteJitter;
    private long? _remoteLost;
    private bool _timeout;
    private readonly Timer _poll;

    public RtpMonitor(RTPSession session)
    {
        _session = session;
        session.OnAudioFormatsNegotiated += OnFormats;
        session.OnRtpPacketReceived += OnRtp;
        session.OnRtpEvent += OnRtpEvent;
        session.OnReceiveReport += OnReceiveReport;
        session.OnSendReport += OnSendReport;
        session.OnTimeout += _ => { lock (_lock) _timeout = true; };

        // The RTCP session is gone once the call is closed, so keep its send counter while it lives.
        _poll = new Timer(_ => PollSent(), null, 500, 500);
    }

    private void PollSent()
    {
        uint count = 0;
        try { count = _session.AudioRtcpSession?.PacketsSentCount ?? 0; } catch { /* closing */ }
        lock (_lock) _sent = Math.Max(_sent, count);
    }

    public void Dispose() => _poll.Dispose();

    /// <summary>
    /// Starts a new measuring segment, e.g. when the call is put on hold or resumed. The pause
    /// in the stream (and possible sequence jumps) must not count as packet loss or jitter.
    /// </summary>
    public void Rebase()
    {
        lock (_lock)
        {
            if (_haveSeq) _expectedBefore += _maxSeq - _baseSeq + 1;
            _haveSeq = false;
            _haveTransit = false;
        }
    }

    private void OnFormats(List<AudioFormat> formats)
    {
        if (formats.Count == 0) return;
        var f = formats[0];
        lock (_lock)
        {
            _codec = $"{f.FormatName}/{f.ClockRate}";
            _clockRate = f.RtpClockRate > 0 ? f.RtpClockRate : f.ClockRate;
        }
    }

    private void OnRtp(IPEndPoint remote, SDPMediaTypesEnum kind, RTPPacket packet)
    {
        if (kind != SDPMediaTypesEnum.audio) return;
        double now = _clock.Elapsed.TotalSeconds;
        lock (_lock)
        {
            _received++;
            _bytes += packet.Payload.Length;
            _source ??= remote;
            _lastPacketAt = now;

            TrackSequence(packet.Header.SequenceNumber);

            // Jitter (RFC 3550 A.8), calculated in RTP timestamp units.
            double arrival = now * _clockRate;
            double transit = arrival - packet.Header.Timestamp;
            if (_haveTransit)
            {
                double d = Math.Abs(transit - _lastTransit);
                if (d < _clockRate * 10)                       // ignore timestamp jumps (e.g. after hold)
                {
                    _jitter += (d - _jitter) / 16.0;
                    _maxJitter = Math.Max(_maxJitter, _jitter);
                }
            }
            _lastTransit = transit;
            _haveTransit = true;
        }
    }

    /// <summary>DTMF (RFC 4733) packets share the audio sequence numbers, so count them too.</summary>
    private void OnRtpEvent(IPEndPoint remote, RTPEvent rtpEvent, RTPHeader header)
    {
        lock (_lock)
        {
            _received++;
            TrackSequence(header.SequenceNumber);
        }
    }

    /// <summary>Extends the 16 bit sequence number so wrap-around does not look like loss. Caller holds the lock.</summary>
    private void TrackSequence(ushort seq)
    {
        if (!_haveSeq)
        {
            _baseSeq = _maxSeq = seq;
            _haveSeq = true;
            return;
        }
        long candidate = (_maxSeq & ~0xFFFFL) | seq;
        if (candidate < _maxSeq - 0x8000) candidate += 0x10000;
        else if (candidate > _maxSeq + 0x8000) candidate -= 0x10000;
        if (candidate > _maxSeq) _maxSeq = candidate;
        else if (candidate < _baseSeq) { _baseSeq = candidate; _outOfOrder++; }
        else _outOfOrder++;
    }

    private void OnReceiveReport(IPEndPoint remote, SDPMediaTypesEnum kind, RTCPCompoundPacket report)
    {
        if (kind != SDPMediaTypesEnum.audio) return;
        var samples = report.ReceiverReport?.ReceptionReports ?? report.SenderReport?.ReceptionReports;
        var r = samples?.FirstOrDefault();
        if (r is null) return;
        lock (_lock)
        {
            _remoteLoss = r.FractionLost / 256.0 * 100;
            _remoteLost = r.PacketsLost;
            _remoteJitter = r.Jitter * 1000.0 / _clockRate;
        }
    }

    private void OnSendReport(SDPMediaTypesEnum kind, RTCPCompoundPacket report)
    {
        if (kind != SDPMediaTypesEnum.audio || report.SenderReport is null) return;
        lock (_lock) _sent = Math.Max(_sent, report.SenderReport.PacketCount);
    }

    public RtpStats Snapshot()
    {
        PollSent();
        lock (_lock)
        {
            long expected = _expectedBefore + (_haveSeq ? _maxSeq - _baseSeq + 1 : 0);
            long lost = Math.Max(0, expected - _received);
            double lossPct = expected > 0 ? lost * 100.0 / expected : 0;
            double toMs = 1000.0 / _clockRate;
            var target = _session.AudioDestinationEndPoint;
            double? since = _lastPacketAt < 0 ? null : _clock.Elapsed.TotalSeconds - _lastPacketAt;

            return new RtpStats(
                _codec, _clockRate, _received, _bytes, expected, lost, lossPct,
                _jitter * toMs, _maxJitter * toMs, _outOfOrder, _sent,
                _source is null ? "" : $"{_source.Address}:{_source.Port}",
                target is null ? "" : $"{target.Address}:{target.Port}",
                _remoteLoss, _remoteLost, _remoteJitter, since, _timeout);
        }
    }
}
