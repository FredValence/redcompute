using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RedCompute.Plugin.VoicePipeline.Interop;

/// <summary>High-resolution Windows timer (Windows 10 1803+) that leaves the process timer resolution alone.</summary>
internal sealed class HighResTimer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, [MarshalAs(UnmanagedType.Bool)] bool resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr h);

    private IntPtr _h = OperatingSystem.IsWindows()
        ? CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS)
        : IntPtr.Zero;

    public void Wait(TimeSpan d)
    {
        if (d <= TimeSpan.Zero) return;
        if (_h == IntPtr.Zero) { Thread.Sleep(d); return; }
        long due = -d.Ticks; // relative, in 100 ns steps
        if (SetWaitableTimer(_h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) WaitForSingleObject(_h, 1000);
        else Thread.Sleep(d);
    }

    public void Dispose() { if (_h != IntPtr.Zero) { CloseHandle(_h); _h = IntPtr.Zero; } }
}

/// <summary>One 20 ms transmit clock for every session: one thread, not one busy wait per session.</summary>
internal static class TxClock
{
    private static readonly object L = new();
    private static readonly List<Action<double>> Subs = new();
    private static Thread? _thread;

    public static void Add(Action<double> tick)
    {
        lock (L)
        {
            Subs.Add(tick);
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "voice-pipeline-tx-clock", Priority = ThreadPriority.AboveNormal };
                _thread.Start();
            }
        }
    }

    public static void Remove(Action<double> tick) { lock (L) Subs.Remove(tick); }

    private static void Run()
    {
        using var timer = new HighResTimer();
        var sw = Stopwatch.StartNew();
        long n = 0;
        while (true)
        {
            var due = TimeSpan.FromMilliseconds(20 * ++n);
            timer.Wait(due - sw.Elapsed);
            double lagMs = (sw.Elapsed - due).TotalMilliseconds;
            Action<double>[] snapshot;
            lock (L)
            {
                if (Subs.Count == 0) { _thread = null; return; }
                snapshot = Subs.ToArray();
            }
            foreach (var tick in snapshot) { try { tick(lagMs); } catch { /* never an exception out of the clock thread */ } }
        }
    }
}
