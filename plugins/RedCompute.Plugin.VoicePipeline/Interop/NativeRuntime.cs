using System.Reflection;
using System.Runtime.InteropServices;

namespace RedCompute.Plugin.VoicePipeline.Interop;

/// <summary>
/// The library's process-wide life: <c>rtcInitLogger</c> once, <c>rtcCleanup</c> once, never per session.
/// <c>rtcCleanup</c> acts on the whole library (it deletes every peer connection of the process), so a session, or a
/// provider that RedCompute replaces while it runs, must never call it. After it ran the library is not used again.
/// </summary>
internal sealed class NativeLifecycle
{
    private readonly object _gate = new();
    private readonly Action _init;
    private readonly Action _cleanup;
    private bool _initialized, _cleaned;

    public NativeLifecycle(Action init, Action cleanup) { _init = init; _cleanup = cleanup; }

    public int InitCalls { get; private set; }
    public int CleanupCalls { get; private set; }

    public void EnsureInitialized()
    {
        lock (_gate)
        {
            if (_cleaned) throw new ObjectDisposedException("libdatachannel", "the native library was cleaned up with the process");
            if (_initialized) return;
            _init();
            _initialized = true;
            InitCalls++;
        }
    }

    /// <summary>Idempotent, and a no-op when the library was never initialized.</summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            if (!_initialized || _cleaned) return;
            _cleaned = true;
            _cleanup();
            CleanupCalls++;
        }
    }
}

internal static class NativeRuntime
{
    private const string LibraryName = "datachannel";
    private static Action<string>? _sink;
    private static long _suppressedSendFailures;
    private static readonly Rtc.LogCb LogCallback = (level, message) => Safe.Run(() =>
    {
        var text = Marshal.PtrToStringUTF8(message) ?? "";
        // libjuice also tries the browser's LAN and IPv6 candidates from its loopback socket: expected failures.
        if (text.Contains("Send failed") || text.Contains("STUN message send failed") || text.Contains("ICE-TCP is disabled"))
        {
            Interlocked.Increment(ref _suppressedSendFailures);
            return;
        }
        _sink?.Invoke($"[voice-pipeline] libdatachannel {level}: {text}");
    });

    public static readonly NativeLifecycle Lifecycle = new(
        () => { Rtc.rtcInitLogger(3 /* warning */, LogCallback); Rtc.rtcPreload(); },
        () => Rtc.rtcCleanup());

    static NativeRuntime()
    {
        NativeLibrary.SetDllImportResolver(typeof(Rtc).Assembly, Resolve);
        // The only place rtcCleanup is called: the end of the process.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Safe.Run(Lifecycle.Shutdown);
    }

    public static void SetLogSink(Action<string> sink) => _sink = sink;

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != LibraryName) return IntPtr.Zero;
        var candidates = new List<string>();
        var pluginDir = Path.GetDirectoryName(assembly.Location);
        if (!string.IsNullOrEmpty(pluginDir)) candidates.Add(Path.Combine(pluginDir, "datachannel.dll"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "datachannel.dll"));
        foreach (var candidate in candidates)
            if (NativeLibrary.TryLoad(candidate, out var handle)) return handle;
        return IntPtr.Zero; // the default probing, which reports the failure
    }

    private static readonly object AvailabilityGate = new();
    private static bool? _available;
    private static string? _availabilityDetail;

    /// <summary>Whether the native library can be loaded here (Windows x64 binary beside the plugin). Checked once, not at every status probe.</summary>
    public static bool IsAvailable(out string? detail)
    {
        lock (AvailabilityGate)
        {
            if (_available is null) { _available = Probe(out _availabilityDetail); }
            detail = _availabilityDetail;
            return _available.Value;
        }
    }

    private static bool Probe(out string? detail)
    {
        detail = null;
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            detail = "the libdatachannel binary shipped with this plugin is for Windows x64";
            return false;
        }
        try
        {
            var handle = Resolve(LibraryName, typeof(Rtc).Assembly, null);
            if (handle == IntPtr.Zero && !NativeLibrary.TryLoad(LibraryName, typeof(Rtc).Assembly, null, out handle))
            {
                detail = "datachannel.dll was not found beside the plugin (see plugins/RedCompute.Plugin.VoicePipeline/native/README.md)";
                return false;
            }
            NativeLibrary.Free(handle);
            return true;
        }
        catch (Exception ex)
        {
            detail = $"datachannel.dll could not be loaded ({ex.GetType().Name})";
            return false;
        }
    }
}

/// <summary>No exception goes back into native code or out of a background thread into the host process.</summary>
internal static class Safe
{
    public static void Run(Action action, Action<string>? log = null)
    {
        try { action(); }
        catch (Exception ex) { try { log?.Invoke($"[voice-pipeline] caught {ex.GetType().Name} in a background callback"); } catch { } }
    }

    public static async Task RunAsync(Func<Task> action, Action<string>? log = null)
    {
        try { await action().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { try { log?.Invoke($"[voice-pipeline] caught {ex.GetType().Name} in a background task"); } catch { } }
    }
}
