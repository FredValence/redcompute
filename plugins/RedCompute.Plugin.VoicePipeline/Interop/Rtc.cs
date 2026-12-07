using System.Runtime.InteropServices;

namespace RedCompute.Plugin.VoicePipeline.Interop;

// Minimal P/Invoke of libdatachannel's C API (rtc/rtc.h, v0.25.0). On x64 cdecl and stdcall are the same.
internal static unsafe class Rtc
{
    private const string Lib = "datachannel";

    public const int RTC_NEW = 0, RTC_CONNECTING = 1, RTC_CONNECTED = 2, RTC_DISCONNECTED = 3, RTC_FAILED = 4, RTC_CLOSED = 5;
    public const int RTC_GATHERING_COMPLETE = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct RtcConfiguration
    {
        public IntPtr iceServers;       // const char**
        public int iceServersCount;
        public IntPtr proxyServer;
        public IntPtr bindAddress;      // const char*
        public int certificateType;
        public IntPtr certificatePemFile;
        public IntPtr keyPemFile;
        public IntPtr keyPemPass;
        public int iceTransportPolicy;
        [MarshalAs(UnmanagedType.U1)] public bool enableIceTcp;
        [MarshalAs(UnmanagedType.U1)] public bool enableIceUdpMux;
        [MarshalAs(UnmanagedType.U1)] public bool disableAutoNegotiation;
        [MarshalAs(UnmanagedType.U1)] public bool forceMediaTransport;
        public ushort portRangeBegin;
        public ushort portRangeEnd;
        public int mtu;
        public int maxMessageSize;
        [MarshalAs(UnmanagedType.U1)] public bool disableFingerprintVerification;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RtcPacketizerInit
    {
        public uint ssrc;
        public IntPtr cname;
        public byte payloadType;
        public uint clockRate;
        public ushort sequenceNumber;
        public uint timestamp;
        public ushort maxFragmentSize;
        public int nalSeparator;
        public int obuPacketization;
        public byte playoutDelayId;
        public ushort playoutDelayMin;
        public ushort playoutDelayMax;
        public byte colorSpaceId;
        public byte colorChromaSitingHorz;
        public byte colorChromaSitingVert;
        public byte colorRange;
        public byte colorPrimaries;
        public byte colorTransfer;
        public byte colorMatrix;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RtcSsrcForTypeInit
    {
        public uint ssrc;
        public IntPtr name;
        public IntPtr msid;
        public IntPtr trackId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void LogCb(int level, IntPtr message);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void StateCb(int pc, int state, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void DataChannelCb(int pc, int dc, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void TrackCb(int pc, int tr, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void IdCb(int id, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ErrorCb(int id, IntPtr error, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void MessageCb(int id, IntPtr message, int size, IntPtr ptr);

    [DllImport(Lib)] public static extern void rtcInitLogger(int level, LogCb? cb);
    [DllImport(Lib)] public static extern void rtcPreload();
    [DllImport(Lib)] public static extern void rtcCleanup();

    [DllImport(Lib)] public static extern int rtcCreatePeerConnection(ref RtcConfiguration config);
    [DllImport(Lib)] public static extern int rtcClosePeerConnection(int pc);
    [DllImport(Lib)] public static extern int rtcDeletePeerConnection(int pc);
    [DllImport(Lib)] public static extern int rtcSetStateChangeCallback(int pc, StateCb? cb);
    [DllImport(Lib)] public static extern int rtcSetGatheringStateChangeCallback(int pc, StateCb? cb);
    [DllImport(Lib)] public static extern int rtcSetDataChannelCallback(int pc, DataChannelCb? cb);
    [DllImport(Lib)] public static extern int rtcSetTrackCallback(int pc, TrackCb? cb);
    [DllImport(Lib)] public static extern int rtcSetRemoteDescription(int pc, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);
    [DllImport(Lib)] public static extern int rtcGetLocalDescription(int pc, byte* buffer, int size);

    [DllImport(Lib)] public static extern int rtcSetOpenCallback(int id, IdCb? cb);
    [DllImport(Lib)] public static extern int rtcSetClosedCallback(int id, IdCb? cb);
    [DllImport(Lib)] public static extern int rtcSetErrorCallback(int id, ErrorCb? cb);
    [DllImport(Lib)] public static extern int rtcSetMessageCallback(int id, MessageCb? cb);
    [DllImport(Lib)] public static extern int rtcSendMessage(int id, byte* data, int size);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool rtcIsOpen(int id);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool rtcIsClosed(int id);
    [DllImport(Lib)] public static extern int rtcGetDataChannelLabel(int dc, byte* buffer, int size);
    [DllImport(Lib)] public static extern int rtcDeleteDataChannel(int dc);
    [DllImport(Lib)] public static extern int rtcDeleteTrack(int tr);

    [DllImport(Lib)] public static extern int rtcGetTrackPayloadTypesForCodec(int tr, [MarshalAs(UnmanagedType.LPUTF8Str)] string codec, int* buffer, int size);
    [DllImport(Lib)] public static extern int rtcSetOpusPacketizer(int tr, ref RtcPacketizerInit init);
    [DllImport(Lib)] public static extern int rtcChainRtcpSrReporter(int tr);
    [DllImport(Lib)] public static extern int rtcChainRtcpReceivingSession(int tr);
    [DllImport(Lib)] public static extern int rtcSetTrackRtpTimestamp(int id, uint timestamp);
    [DllImport(Lib)] public static extern int rtcSetSsrcForType([MarshalAs(UnmanagedType.LPUTF8Str)] string mediaType, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, byte* buffer, int bufferSize, ref RtcSsrcForTypeInit init);

    /// <summary>Reads a string returned by a (buffer, size) getter that answers the length including the final NUL.</summary>
    public static string ReadString(Func<IntPtr, int, int> getter)
    {
        int size = getter(IntPtr.Zero, 0);
        if (size <= 0) return string.Empty;
        var buf = Marshal.AllocHGlobal(size + 1);
        try
        {
            int n = getter(buf, size + 1);
            return n <= 0 ? string.Empty : Marshal.PtrToStringUTF8(buf) ?? string.Empty;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
