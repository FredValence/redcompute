using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Concentus;
using Concentus.Enums;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Interop;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>
/// The transport of one session, as the pipeline sees it: audio frames in (16 kHz mono, 20 ms), audio out through a
/// <see cref="PlaybackBuffer"/>, and a text channel to the browser (the data channel <c>oai-events</c>).
/// The real one is <see cref="WebRtcPeer"/> (libdatachannel); the tests use a fake.
/// </summary>
internal interface IVoicePeer : IDisposable
{
    string Id { get; }
    PlaybackBuffer Playback { get; }
    /// <summary>One 20 ms frame of the user, 16 kHz mono (320 samples). Called on a transport thread: do not block.</summary>
    Action<short[]>? OnAudioFrame { get; set; }
    /// <summary>The data channel is open.</summary>
    Action? OnOpened { get; set; }
    /// <summary>The connection failed or was lost, with a stable code.</summary>
    Action<string>? OnFailed { get; set; }
    /// <summary>Applies the browser's offer and returns the answer. Throws <see cref="ArgumentException"/> for an offer that cannot be used.</summary>
    Task<string> NegotiateAsync(string offerSdp, CancellationToken ct);
    bool SendText(string json);
}

/// <summary>
/// One WebRTC session ended in .NET with libdatachannel (P/Invoke of its C API) and Concentus (Opus): the data channel
/// "oai-events", the user's Opus track decoded to 16 kHz, and an Opus track of the provider's voice fed every 20 ms by
/// the shared transmit clock. UDP and the passive ICE-TCP candidate are bound to 127.0.0.1 only. No exception goes back
/// into native code: every callback goes through <see cref="Safe"/>.
/// </summary>
internal sealed unsafe partial class WebRtcPeer : IVoicePeer
{
    private const int OpusRate = 48000;
    private const int RxRate = 16000;

    private static readonly ConcurrentDictionary<int, WebRtcPeer> ByPc = new();
    private static readonly ConcurrentDictionary<int, WebRtcPeer> ByDc = new();
    private static readonly ConcurrentDictionary<int, WebRtcPeer> ByTr = new();

    private static readonly Rtc.StateCb OnStateCb = (pc, state, _) => Safe.Run(() => { if (ByPc.TryGetValue(pc, out var s)) s.OnState(state); });
    private static readonly Rtc.StateCb OnGatherCb = (pc, state, _) => Safe.Run(() => { if (ByPc.TryGetValue(pc, out var s)) s.OnGather(state); });
    private static readonly Rtc.DataChannelCb OnDataChannelCb = (pc, dc, _) => Safe.Run(() => { if (ByPc.TryGetValue(pc, out var s)) s.OnDataChannel(dc); });
    private static readonly Rtc.TrackCb OnTrackCb = (pc, tr, _) => Safe.Run(() => { if (ByPc.TryGetValue(pc, out var s)) s.OnTrack(tr); });
    private static readonly Rtc.IdCb OnDcOpenCb = (dc, _) => Safe.Run(() => { if (ByDc.TryGetValue(dc, out var s)) s.OnDcOpen(); });
    private static readonly Rtc.IdCb OnTrOpenCb = (tr, _) => Safe.Run(() => { if (ByTr.TryGetValue(tr, out var s)) s.OnTrackOpen(); });
    private static readonly Rtc.MessageCb OnTrMessageCb = (tr, msg, size, _) => Safe.Run(() => { if (ByTr.TryGetValue(tr, out var s)) s.OnRtp((byte*)msg, size); });
    private static readonly Rtc.ErrorCb OnErrorCb = (id, err, _) => Safe.Run(() => { });

    private readonly VoicePipelineSettings _settings;
    private readonly Action<string> _log;
    private readonly TaskCompletionSource _gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _trackReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lock = new();
    private readonly object _txLock = new();
    private readonly uint _ssrc = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
    private readonly Action<double> _tickAction;
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(RxRate, 1);
    private readonly IOpusEncoder _encoder = OpusCodecFactory.CreateEncoder(OpusRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
    private readonly float[] _decodeBuf = new float[RxRate * 120 / 1000]; // up to 120 ms per packet
    private readonly short[] _rxCarry = new short[TurnDetector.FrameSamples * 2];
    private int _rxCarryCount;
    private readonly short[] _txPcm = new short[PlaybackBuffer.FrameSamples];
    private readonly byte[] _txPacket = new byte[1275];
    private int _pc = -1, _dc = -1, _tr = -1, _opusPt = 111;
    private int _disposedFlag;
    private volatile bool _dcOpen, _trOpen, _failedRaised;
    private long _tick;
    private uint _txTs0;
    private IntPtr _bindAddr;
    private LocalIceTcpRelay? _iceTcp;
    private Timer? _disconnectTimer;

    public WebRtcPeer(VoicePipelineSettings settings, Action<string> log)
    {
        _settings = settings;
        _log = log;
        _tickAction = TxTick;
        _decoder.ResetState();
        _encoder.Bitrate = 32000;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public PlaybackBuffer Playback { get; } = new();
    public Action<short[]>? OnAudioFrame { get; set; }
    public Action? OnOpened { get; set; }
    public Action<string>? OnFailed { get; set; }

    private bool Disposed => Volatile.Read(ref _disposedFlag) != 0;

    // ---- Negotiation ----

    private void CreateAndApplyOffer(string offerSdp)
    {
        NativeRuntime.Lifecycle.EnsureInitialized();
        // Bound to 127.0.0.1 only, in a bounded port range, no ICE server, no ICE-TCP, no UDP mux.
        _bindAddr = Marshal.StringToCoTaskMemUTF8("127.0.0.1");
        var cfg = new Rtc.RtcConfiguration
        {
            bindAddress = _bindAddr,
            portRangeBegin = _settings.UdpPortBegin,
            portRangeEnd = _settings.UdpPortEnd,
            enableIceTcp = false,
            enableIceUdpMux = false,
            forceMediaTransport = true,
        };
        _pc = Rtc.rtcCreatePeerConnection(ref cfg);
        if (_pc < 0) throw new InvalidOperationException("the native peer connection could not be created");
        ByPc[_pc] = this;
        Rtc.rtcSetStateChangeCallback(_pc, OnStateCb);
        Rtc.rtcSetGatheringStateChangeCallback(_pc, OnGatherCb);
        Rtc.rtcSetDataChannelCallback(_pc, OnDataChannelCb);
        Rtc.rtcSetTrackCallback(_pc, OnTrackCb);
        if (Rtc.rtcSetRemoteDescription(_pc, offerSdp, "offer") < 0)
            throw new ArgumentException("the SDP offer was refused", nameof(offerSdp));
    }

    private string ReadAnswer()
    {
        var local = Rtc.ReadString((p, n) => Rtc.rtcGetLocalDescription(_pc, (byte*)p, n));
        if (string.IsNullOrEmpty(local)) throw new InvalidOperationException("no local description");
        return PatchSsrc(local);
    }

    /// <summary>Adds a=ssrc (ssrc, cname, msid) to the audio section of the answer, keeping one a=msid.</summary>
    private string PatchSsrc(string local)
    {
        var name = Marshal.StringToCoTaskMemUTF8("voicepipeline");
        var msid = Marshal.StringToCoTaskMemUTF8("voicepipeline-stream");
        var tid = Marshal.StringToCoTaskMemUTF8("voicepipeline-audio");
        try
        {
            var init = new Rtc.RtcSsrcForTypeInit { ssrc = _ssrc, name = name, msid = msid, trackId = tid };
            var buf = new byte[local.Length + 1024];
            fixed (byte* pb = buf)
            {
                int n = Rtc.rtcSetSsrcForType("audio", local, pb, buf.Length, ref init);
                if (n <= 0) return local;
                // The library copies the a=msid of the offer: keep only ours (one msid per section).
                var lines = Encoding.UTF8.GetString(pb, n - 1).Split("\r\n");
                return string.Join("\r\n", lines.Where(l => !l.StartsWith("a=msid:") || l == "a=msid:voicepipeline-stream voicepipeline-audio"));
            }
        }
        finally { Marshal.FreeCoTaskMem(name); Marshal.FreeCoTaskMem(msid); Marshal.FreeCoTaskMem(tid); }
    }

    // ---- Native callbacks ----

    private void OnGather(int state) { if (state == Rtc.RTC_GATHERING_COMPLETE) _gathered.TrySetResult(); }

    private void OnState(int state)
    {
        if (state is Rtc.RTC_FAILED or Rtc.RTC_CLOSED)
        {
            _disconnectTimer?.Dispose();
            RaiseFailed(state == Rtc.RTC_FAILED ? "peer_failed" : "peer_closed");
        }
        else if (state == Rtc.RTC_DISCONNECTED)
        {
            // A disconnection may heal (a tab in the background, a Wi-Fi change): wait before giving up.
            _disconnectTimer?.Dispose();
            _disconnectTimer = new Timer(_ => Safe.Run(() => RaiseFailed("peer_disconnected")), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        }
        else if (state == Rtc.RTC_CONNECTED) { _disconnectTimer?.Dispose(); _disconnectTimer = null; }
    }

    private void RaiseFailed(string code)
    {
        if (Disposed || _failedRaised) return;
        _failedRaised = true;
        OnFailed?.Invoke(code);
    }

    private void OnDataChannel(int dc)
    {
        var label = Rtc.ReadString((p, n) => Rtc.rtcGetDataChannelLabel(dc, (byte*)p, n));
        if (label != "oai-events") { Rtc.rtcDeleteDataChannel(dc); return; }
        if (_dc >= 0) { Rtc.rtcDeleteDataChannel(dc); return; }
        _dc = dc;
        ByDc[dc] = this;
        Rtc.rtcSetOpenCallback(dc, OnDcOpenCb);
        Rtc.rtcSetErrorCallback(dc, OnErrorCb);
        if (Rtc.rtcIsOpen(dc)) OnDcOpen();
    }

    private void OnDcOpen()
    {
        lock (_lock) { if (_dcOpen) return; _dcOpen = true; }
        OnOpened?.Invoke();
    }

    private void OnTrack(int tr)
    {
        if (_tr >= 0) return;
        _tr = tr;
        ByTr[tr] = this;
        var pts = stackalloc int[4];
        int n = Rtc.rtcGetTrackPayloadTypesForCodec(tr, "opus", pts, 4);
        if (n > 0) _opusPt = pts[0];
        var cname = Marshal.StringToCoTaskMemUTF8("voicepipeline");
        try
        {
            var init = new Rtc.RtcPacketizerInit
            {
                ssrc = _ssrc, cname = cname, payloadType = (byte)_opusPt, clockRate = OpusRate,
                sequenceNumber = (ushort)Random.Shared.Next(1, 60000), timestamp = (uint)Random.Shared.Next(),
            };
            Rtc.rtcSetOpusPacketizer(tr, ref init);
            Rtc.rtcChainRtcpSrReporter(tr);
            Rtc.rtcChainRtcpReceivingSession(tr);
        }
        finally { Marshal.FreeCoTaskMem(cname); }
        _txTs0 = (uint)Random.Shared.Next();
        Rtc.rtcSetOpenCallback(tr, OnTrOpenCb);
        Rtc.rtcSetMessageCallback(tr, OnTrMessageCb);
        Rtc.rtcSetErrorCallback(tr, OnErrorCb);
        _trackReady.TrySetResult();
        if (Rtc.rtcIsOpen(tr)) OnTrackOpen();
    }

    private void OnTrackOpen()
    {
        lock (_lock) { if (_trOpen) return; _trOpen = true; }
        TxClock.Add(_tickAction); // the shared 20 ms clock
    }

    // ---- Up: RTP -> Opus -> 16 kHz PCM frames ----

    private void OnRtp(byte* p, int size)
    {
        if (Disposed || size < 12) return;
        int pt = p[1] & 0x7F;
        if (pt != _opusPt) return; // RTCP or another codec
        int cc = p[0] & 0x0F;
        bool ext = (p[0] & 0x10) != 0, pad = (p[0] & 0x20) != 0;
        int hdr = 12 + 4 * cc;
        if (ext) { if (size < hdr + 4) return; hdr += 4 + 4 * ((p[hdr + 2] << 8) | p[hdr + 3]); }
        int end = size - (pad ? p[size - 1] : 0);
        if (end <= hdr) return;
        List<short[]>? frames = null;
        lock (_decodeBuf)
        {
            int n;
            try { n = _decoder.Decode(new ReadOnlySpan<byte>(p + hdr, end - hdr), _decodeBuf, _decodeBuf.Length, false); }
            catch { return; }
            if (n <= 0) return;
            for (int i = 0; i < n; i++)
            {
                _rxCarry[_rxCarryCount++] = (short)Math.Clamp((int)Math.Round(_decodeBuf[i] * 32767f), short.MinValue, short.MaxValue);
                if (_rxCarryCount == TurnDetector.FrameSamples)
                {
                    (frames ??= new()).Add(_rxCarry.AsSpan(0, TurnDetector.FrameSamples).ToArray());
                    _rxCarryCount = 0;
                }
            }
        }
        if (frames == null) return;
        var sink = OnAudioFrame;
        if (sink != null) foreach (var frame in frames) sink(frame);
    }

    // ---- Down: the playback buffer every 20 ms ----

    private void TxTick(double lagMs)
    {
        lock (_txLock)
        {
            if (Disposed || !_trOpen) return;
            long tick = _tick++; // the timeline follows the wall clock, even in silence
            if (!Playback.Take(_txPcm)) return;
            int len = _encoder.Encode(_txPcm, PlaybackBuffer.FrameSamples, _txPacket, _txPacket.Length);
            if (len <= 0) return;
            Rtc.rtcSetTrackRtpTimestamp(_tr, _txTs0 + (uint)(tick * PlaybackBuffer.FrameSamples));
            fixed (byte* pp = _txPacket) Rtc.rtcSendMessage(_tr, pp, len);
        }
    }

    // ---- Data channel ----

    public bool SendText(string json)
    {
        if (Disposed || _dc < 0 || !_dcOpen) return false;
        var utf8 = Encoding.UTF8.GetBytes(json);
        var buf = new byte[utf8.Length + 1]; // final NUL: size = -1 means a text message
        utf8.CopyTo(buf, 0);
        fixed (byte* p = buf) return Rtc.rtcSendMessage(_dc, p, -1) >= 0;
    }

    // ---- End ----

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return; // atomic: one release only
        Interlocked.Exchange(ref _iceTcp, null)?.Dispose();
        _disconnectTimer?.Dispose();
        TxClock.Remove(_tickAction);
        lock (_txLock) { } // wait for a tick in progress before the track is deleted
        int dc = _dc, tr = _tr, pc = _pc;
        if (dc >= 0) { Rtc.rtcSetMessageCallback(dc, null); ByDc.TryRemove(dc, out _); }
        if (tr >= 0) { Rtc.rtcSetMessageCallback(tr, null); ByTr.TryRemove(tr, out _); }
        if (pc >= 0)
        {
            ByPc.TryRemove(pc, out _);
            Rtc.rtcClosePeerConnection(pc);
            // v0.25.0: rtcDeletePeerConnection only removes the connection; its tracks and data channels stay in
            // the C API's registries and would leak at every session.
            if (dc >= 0) Rtc.rtcDeleteDataChannel(dc);
            if (tr >= 0) Rtc.rtcDeleteTrack(tr);
            Rtc.rtcDeletePeerConnection(pc);
        }
        var bind = Interlocked.Exchange(ref _bindAddr, IntPtr.Zero);
        if (bind != IntPtr.Zero) Marshal.FreeCoTaskMem(bind);
        Playback.Clear();
    }
}
