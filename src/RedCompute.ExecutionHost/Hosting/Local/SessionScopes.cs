using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using RedCompute.Core.Configuration;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>What a Linux node zero reports about its session isolation (carried in the node's host facts).</summary>
public sealed record SessionIsolationReport(
    string Mode, IReadOnlyList<string> Missing, string? Slice, SessionLimits? Limits, int ActiveScopes, string? Note, long MemoryKills = 0, double MonitorTickMicros = 0);

/// <summary>
/// Linux's session containment: every session root starts in its own transient systemd scope under
/// a slice beside the suite's own service (<see cref="SessionScopeCommand.SliceFor"/>), which gives it memory limits and makes the cgroup the containment: ending the
/// session kills everything in it, however it detached, as the job object does on Windows. Where that is
/// impossible (no systemd user manager, no cgroup v2, no memory and cpu controllers delegated, a container)
/// sessions start as they always did, and only the OOM score adjustment is applied. Detected once.
/// <para>
/// The scope outlives RedCompute (a job object does not outlive its owner), so a restarted RedCompute <b>reaps</b>
/// the scopes it finds, as Windows reaps what its ledgers recorded: the session's pipes died with the old process,
/// nothing could be re-attached, and a resumed session starts a new process in a new scope. A graceful exit reaps
/// them too. After a crash they run until the next start.
/// </para>
/// </summary>
internal static class SessionScopes
{
    private static readonly object Gate = new();
    private static State? _state;
    private static SessionLimitsConfig _config = new();
    private static long _sequence;
    private static int _exitHooked;
    private static readonly ConcurrentDictionary<int, ScopeTree> Trees = new();
    private static readonly ConcurrentDictionary<int, (ContainmentEnd End, DateTime At)> RecentEnds = new();

    internal static ICgroupHostProbe Probe { get; set; } = new LinuxHostProbe();

    private static void Log(string message) => SessionProcessContainment.Log?.Invoke(message);

    internal sealed record State(SessionCgroupSupport Support, SessionLimits Limits, string Slice, string? ServiceUnit = null)
    {
        public bool Scoped => Support.CanUseScopes;
    }

    /// <summary>Set the limits and detect the host, once, logging what is missing. Later calls change nothing.</summary>
    public static SessionIsolationReport Configure(SessionLimitsConfig? config)
    {
        lock (Gate)
        {
            if (_state is null)
            {
                _config = config ?? new SessionLimitsConfig();
                _state = Initialize(_config);
            }
            return ReportCore();
        }
    }

    internal static void ResetForTests(ICgroupHostProbe? probe = null)
    {
        lock (Gate)
        {
            if (probe is not null) Probe = probe;
            _state = null;
        }
    }

    private static State EnsureState()
    {
        lock (Gate) return _state ??= Initialize(_config);
    }

    private static State Initialize(SessionLimitsConfig config)
    {
        var support = SessionCgroupDetection.Detect(Probe, config);
        var limits = SessionLimits.Compute(Probe.MachineMemoryBytes, config);
        var self = Probe.ReadText("/proc/self/cgroup");
        var slice = SessionScopeCommand.SliceFor(self, Probe.Uid);
        var service = SessionScopeCommand.ServiceFor(self, Probe.Uid);
        if (!Probe.IsLinux) return new State(support, limits, slice, service);
        if (support.Describe() is { } line) Log(line);
        else ApplySliceLimits(slice, service, limits);
        return new State(support, limits, slice, service);
    }

    /// <summary>The slice's own ceiling and CPU weight, as a runtime drop-in so they hold until reboot.</summary>
    private static void ApplySliceLimits(string slice, string? service, SessionLimits limits)
    {
        var args = new List<string> { "--user", "set-property", "--runtime", slice,
            $"MemoryMax={(limits.SliceMemoryMaxBytes > 0 ? limits.SliceMemoryMaxBytes.ToString(CultureInfo.InvariantCulture) : "infinity")}",
            $"CPUWeight={(limits.CpuWeight > 0 ? limits.CpuWeight.ToString(CultureInfo.InvariantCulture) : "100")}" };
        var result = Probe.Run("systemctl", args, TimeSpan.FromSeconds(10));
        if (result is { ExitCode: 0 })
            Log($"[Containment] Sessions run in their own cgroups under {slice}: "
                + $"{Describe(limits.MemoryMaxBytes)} each ({(limits.MemoryHighBytes > 0 ? $"slowed from {Describe(limits.MemoryHighBytes)}, stopped after {limits.HighGraceSeconds} s there" : "the kernel kills the process that exceeds it, the session lives on")}), "
                + $"{Describe(limits.SliceMemoryMaxBytes)} together, CPU weight {limits.CpuWeight}, OOM score +{limits.OomScoreAdjust}"
                + (service is null ? "; not bound to a service (RedCompute does not run as one)" : $"; bound to {service}"));
        else
            Log($"[Containment] Could not set the limits of {slice} ({result?.Output.Trim() ?? "no answer"}); sessions keep their own limits");
    }

    private static string Describe(long bytes)
        => bytes <= 0 ? "no limit" : bytes >= SessionLimits.Gibibyte
            ? $"{(bytes / (double)SessionLimits.Gibibyte).ToString("0.##", CultureInfo.InvariantCulture)} GiB"
            : $"{bytes / SessionLimits.Mebibyte} MiB";

    public static SessionIsolationReport Report()
    {
        lock (Gate) return ReportCore();
    }

    private static SessionIsolationReport ReportCore()
    {
        var state = _state;
        if (state is null) return new SessionIsolationReport("unconfigured", [], null, null, 0, null);
        return new SessionIsolationReport(
            state.Scoped ? "scope" : "oom-score-only",
            state.Support.Gaps.Select(g => g.ToString()).ToArray(),
            state.Scoped ? state.Slice : null,
            state.Limits, Trees.Values.Count(t => !t.IsReaped),
            state.Scoped ? null : state.Support.Describe(), Interlocked.Read(ref _memoryKills),
            Interlocked.Read(ref _tickCount) is var ticks and > 0 ? Interlocked.Read(ref _tickStopwatchTicks) * 1_000_000.0 / Stopwatch.Frequency / ticks : 0);
    }

    /// <summary>
    /// Start a session root, in its own scope when the host allows it. The result is the process as
    /// <see cref="Process.Start(ProcessStartInfo)"/> returns it; a scope that cannot be started never fails
    /// the launch.
    /// </summary>
    public static Process? Start(ProcessStartInfo startInfo, string owner, Action? onReaped)
    {
        var state = EnsureState();
        ScopeTree? tree = null;
        ProcessStartInfo effective = startInfo;
        if (state.Scoped)
        {
            try
            {
                if (TryPrepare(state, startInfo, owner, out var scoped, out tree)) effective = scoped!;
                else tree = null;
            }
            catch (Exception ex)
            {
                Log($"[Containment] {owner} starts without its own cgroup: {ex.Message}");
                tree = null;
            }
        }

        Process? process;
        try
        {
            process = Process.Start(effective);
        }
        catch (Exception ex) when (tree is not null)
        {
            Log($"[Containment] {owner} starts without its own cgroup: could not start the scope ({ex.Message})");
            tree = null;
            process = Process.Start(startInfo);
        }
        if (process is null) return null;

        ApplyOomScore(process.Id, state.Limits.OomScoreAdjust);
        if (tree is not null)
        {
            tree.Attach(process, onReaped);
            Trees[process.Id] = tree;
            HookProcessExit();
        }
        else if (onReaped is not null)
        {
            SessionProcessContainment.ObserveRootExit(process, _ => onReaped());
        }
        return process;
    }

    private static bool TryPrepare(State state, ProcessStartInfo start, string owner, out ProcessStartInfo? scoped, out ScopeTree? tree)
    {
        scoped = null;
        tree = null;
        if (start.UseShellExecute || (start.ArgumentList.Count == 0 && !string.IsNullOrEmpty(start.Arguments)))
        {
            Log($"[Containment] {owner} starts without its own cgroup: its command line is a raw argument string, which only Windows launches use");
            return false;
        }
        var executable = ResolveExecutable(start.FileName);
        if (executable is null)
        {
            Log($"[Containment] {owner} starts without its own cgroup: could not resolve {start.FileName}");
            return false;
        }

        var childEnvironment = new Dictionary<string, string?>(start.Environment, StringComparer.Ordinal);
        var manager = new Dictionary<string, string>();
        if (state.Support.RuntimeDirectory is { } runtime) manager["XDG_RUNTIME_DIR"] = runtime;
        // A session that names its own bus keeps it; systemd-run needs to find the manager's.
        if (Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is { Length: > 0 } bus) manager["DBUS_SESSION_BUS_ADDRESS"] = bus;
        // env restores what systemd-run changes (INVOCATION_ID always, the bus variables when the session's differ).
        var envPath = Probe.FindOnPath("env");

        var sequence = Interlocked.Increment(ref _sequence);
        var unit = SessionScopeCommand.UnitName(owner, SessionProcessContainment.Writer.Pid,
            SessionProcessContainment.Writer.CreatedUtcTicks, sequence);
        var command = SessionScopeCommand.Build(state.Support.SystemdRunPath!, state.Slice, unit, state.Limits, executable,
            start.ArgumentList.ToArray(), childEnvironment, manager, envPath, $"RedCompute {owner} session", state.ServiceUnit);

        var clone = new ProcessStartInfo
        {
            FileName = command.FileName,
            CreateNoWindow = start.CreateNoWindow,
            UseShellExecute = false,
            RedirectStandardInput = start.RedirectStandardInput,
            RedirectStandardOutput = start.RedirectStandardOutput,
            RedirectStandardError = start.RedirectStandardError,
            WorkingDirectory = start.WorkingDirectory,
        };
        foreach (var argument in command.Arguments) clone.ArgumentList.Add(argument);
        if (start.StandardInputEncoding is not null) clone.StandardInputEncoding = start.StandardInputEncoding;
        if (start.StandardOutputEncoding is not null) clone.StandardOutputEncoding = start.StandardOutputEncoding;
        if (start.StandardErrorEncoding is not null) clone.StandardErrorEncoding = start.StandardErrorEncoding;
        clone.Environment.Clear();
        foreach (var (key, value) in childEnvironment) clone.Environment[key] = value;
        foreach (var (key, value) in command.AddedEnvironment) clone.Environment[key] = value;

        scoped = clone;
        tree = new ScopeTree(unit, state.Slice, owner, state.Limits);
        return true;
    }

    /// <summary>The file .NET would run for this name: an absolute or relative path as given, else the first match on PATH.</summary>
    internal static string? ResolveExecutable(string fileName)
    {
        if (fileName.Contains('/'))
        {
            var full = Path.GetFullPath(fileName);
            return File.Exists(full) ? full : null;
        }
        return Probe.FindOnPath(fileName);
    }

    // ---- OOM score ---------------------------------------------------------------------------------

    /// <summary>
    /// Raise the process's <c>oom_score_adj</c> and its children's. Needs no systemd. A process already above the
    /// value keeps it; lowering is never attempted.
    /// </summary>
    internal static void ApplyOomScore(int pid, int adjust)
    {
        if (adjust == 0 || !OperatingSystem.IsLinux()) return;
        try
        {
            Raise(pid, adjust, 0);
        }
        catch (Exception ex)
        {
            Log($"[Containment] OOM score of PID {pid} left as it was: {ex.Message}");
        }
    }

    private static void Raise(int pid, int adjust, int depth)
    {
        var path = $"/proc/{pid}/oom_score_adj";
        int current;
        try { current = int.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture); }
        catch { return; }
        if (current < adjust) File.WriteAllText(path, adjust.ToString(CultureInfo.InvariantCulture));
        if (depth >= 3) return;
        try
        {
            foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
                foreach (var child in File.ReadAllText(Path.Combine(task, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(child, out var childPid)) Raise(childPid, adjust, depth + 1);
        }
        catch { }
    }

    // ---- trees ---------------------------------------------------------------------------------------

    public static IContainedTree? FindByRoot(int rootPid)
        => Trees.TryGetValue(rootPid, out var tree) && !tree.IsReaped ? tree : null;

    public static bool IsMember(int pid)
        => Trees.Values.Any(tree => !tree.IsReaped && tree.Contains(pid));

    /// <summary>
    /// Called when a session root exits, before anything that watches it hears of it: the tree is ended and the
    /// cause (a memory kill) is known, so the session's end reason can use it. Returns at once for a process
    /// that is not a scope's root.
    /// </summary>
    public static ContainmentEnd? AwaitEnd(int rootPid, int exitCode)
    {
        if (!Trees.TryGetValue(rootPid, out var tree)) return RecentEnds.TryGetValue(rootPid, out var known) ? known.End : null;
        tree.OnRootExited(exitCode);
        return tree.End;
    }

    /// <summary>A provider or RedCompute itself is about to kill this root: a SIGKILL that follows is not a memory kill.</summary>
    public static void NoteKillRequested(int rootPid)
    {
        if (Trees.TryGetValue(rootPid, out var tree)) tree.NoteKillRequested();
    }

    public static ContainmentEnd? EndOf(int rootPid)
        => RecentEnds.TryGetValue(rootPid, out var known) ? known.End
            : Trees.TryGetValue(rootPid, out var tree) ? tree.End : null;

    internal static void Ended(ScopeTree tree)
    {
        if (tree.End is { } end) RecentEnds[tree.RootPid] = (end, DateTime.UtcNow);
        Trees.TryRemove(new KeyValuePair<int, ScopeTree>(tree.RootPid, tree));
        foreach (var stale in RecentEnds.Where(p => DateTime.UtcNow - p.Value.At > TimeSpan.FromMinutes(10)).Select(p => p.Key).ToArray())
            RecentEnds.TryRemove(stale, out _);
    }

    /// <summary>Boot: reap the session scopes an earlier RedCompute left, never a live RedCompute's.</summary>
    public static int Sweep()
    {
        var state = EnsureState();
        if (!state.Scoped || state.Support.ManagerCgroupPath is not { } manager) return 0;
        var directory = $"{manager}/{SessionScopeCommand.SliceRelativePath(state.Slice)}";
        if (!Directory.Exists(directory)) return 0;
        var reaped = 0;
        foreach (var scope in Directory.EnumerateDirectories(directory, SessionScopeCommand.ScopePrefix + "*.scope"))
        {
            var unit = Path.GetFileName(scope);
            try
            {
                var writer = SessionScopeCommand.ParseWriter(unit);
                if (writer is { } w && IsLiveWriter(w.Pid, w.StartTicks)) continue;
                if (ScopeTree.KillCgroup(scope, unit)) reaped++;
            }
            catch (Exception ex)
            {
                Log($"[Containment] Could not reap {unit}: {ex.Message}");
            }
        }
        Probe.Run("systemctl", ["--user", "reset-failed", SessionScopeCommand.ScopePrefix + "*.scope"], TimeSpan.FromSeconds(5));
        if (reaped > 0) Log($"[Containment] Boot sweep reaped {reaped} session scope(s) of an earlier RedCompute");
        return reaped;
    }

    private static bool IsLiveWriter(int pid, long startTicks)
    {
        if (pid == SessionProcessContainment.Writer.Pid && startTicks == SessionProcessContainment.Writer.CreatedUtcTicks) return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && SessionProcessContainment.CreationUtcTicks(process) == startTicks;
        }
        catch { return false; }
    }

    private static Timer? _monitor;
    private static long _memoryKills;
    private static long _tickCount;
    private static long _tickStopwatchTicks;
    private static int _tick;
    private static int _checking;

    internal static void AddMemoryKills(long count) => Interlocked.Add(ref _memoryKills, count);

    /// <summary>
    /// Every few seconds: a session whose unreclaimable memory has stayed at its <c>MemoryHigh</c> for the grace
    /// period is stopped for memory (the kernel only throttles it, see <see cref="SessionLimits.HighGraceSeconds"/>).
    /// </summary>
    private static void CheckMemory()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        var started = Stopwatch.GetTimestamp();
        try
        {
            // Four times a second: a process the kernel kills in a session is counted and logged; every eighth tick
            // (2 s) the high-mark grace is checked.
            var graceTick = Interlocked.Increment(ref _tick) % 8 == 0;
            foreach (var tree in Trees.Values.ToArray())
            {
                try
                {
                    if (tree.IsReaped) continue;
                    tree.TagDescendants();
                    tree.ObserveOomKills();
                    tree.RefreshSliceBaseline();
                    if (graceTick && tree.OverHighTooLong()) tree.StopForMemory();
                }
                catch (Exception ex) { Log($"[Containment] Memory check of {tree.Owner} PID {tree.RootPid}: {ex.Message}"); }
            }
        }
        finally
        {
            Interlocked.Add(ref _tickStopwatchTicks, Stopwatch.GetTimestamp() - started);
            Interlocked.Increment(ref _tickCount);
            Volatile.Write(ref _checking, 0);
        }
    }

    private static void HookProcessExit()
    {
        if (Interlocked.Exchange(ref _exitHooked, 1) == 1) return;
        _monitor = new Timer(_ => CheckMemory(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        // A job object closes with its owner; a scope does not. A graceful exit ends every session tree.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var tree in Trees.Values.ToArray()) tree.Reap();
        };
    }

    // ---- the real machine --------------------------------------------------------------------------------

    private sealed class LinuxHostProbe : ICgroupHostProbe
    {
        public bool IsLinux => OperatingSystem.IsLinux();
        public int Uid => (int)geteuid();
        public string? Environment(string name) => System.Environment.GetEnvironmentVariable(name);
        public bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

        public string? ReadText(string path)
        {
            try { return File.ReadAllText(path); }
            catch { return null; }
        }

        public string? FindOnPath(string executable)
        {
            foreach (var directory in (Environment("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory, executable);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        public long MachineMemoryBytes
        {
            get
            {
                if (!IsLinux) return 0;
                ulong total = 0;
                try { LinuxProc.TryParseMemInfo(File.ReadAllText("/proc/meminfo"), out total, out _); } catch { }
                var limit = (long)Math.Min(total, long.MaxValue);
                // A container or a parent slice with its own memory.max is the machine this server really has.
                foreach (var path in new[] { SessionCgroupDetection.ManagerCgroupPath(Uid), $"/sys/fs/cgroup/user.slice/user-{Uid}.slice", "/sys/fs/cgroup/user.slice", "/sys/fs/cgroup" })
                    if (ReadText($"{path}/memory.max")?.Trim() is { } text && long.TryParse(text, out var max) && max > 0 && (limit == 0 || max < limit))
                        limit = max;
                return limit;
            }
        }

        public (int ExitCode, string Output)? Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            try
            {
                var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                using var process = Process.Start(start);
                if (process is null) return null;
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeout))
                {
                    try { process.Kill(true); } catch { }
                    return null;
                }
                Task.WaitAll([output, error], 2000);
                return (process.ExitCode, output.IsCompletedSuccessfully ? output.Result + (error.IsCompletedSuccessfully ? error.Result : "") : "");
            }
            catch
            {
                return null;
            }
        }

        [System.Runtime.InteropServices.DllImport("libc")]
        private static extern uint geteuid();
    }
}

/// <summary>One session's scope: the cgroup that is its containment.</summary>
internal sealed class ScopeTree : IContainedTree
{
    private readonly string _unit;
    private readonly string _slice;
    private readonly SessionLimits _limits;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action? _onReaped;
    private bool _exitHandled;
    private bool _reaped;
    private long _lastExitTicks;

    public ScopeTree(string unit, string slice, string owner, SessionLimits limits)
    {
        _unit = unit;
        _slice = slice;
        Owner = owner;
        _limits = limits;
    }

    public string Owner { get; }
    public int RootPid { get; private set; }
    public long RootCreatedUtcTicks { get; private set; }
    public bool IsKept => false;
    public ContainmentEnd? End { get; private set; }
    public bool IsReaped { get { lock (_gate) return _reaped; } }
    public event Action<IContainedTree>? Reaped;

    public DateTimeOffset? LastExitAt
        => Interlocked.Read(ref _lastExitTicks) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    private string CgroupDirectory(string manager)
        => $"{manager}/{SessionScopeCommand.SliceRelativePath(_slice)}/{_unit}";

    private string? CgroupPath
        => SessionCgroupDetection.ManagerCgroupPath(SessionScopes.Probe.Uid) is var manager ? CgroupDirectory(manager) : null;

    public void Attach(Process root, Action? onReaped)
    {
        RootPid = root.Id;
        RootCreatedUtcTicks = SessionProcessContainment.CreationUtcTicks(root);
        _onReaped = onReaped;
        _sliceKillsBaseline = ReadKillCount(SliceMemoryEvents);
        StartWatching();
        // An observer of its own, so the tree ends with the root whether or not the provider still holds its wrapper.
        SessionProcessContainment.ObserveRootExit(root, code => OnRootExited(code));
    }

    /// <summary>The root exited: find out why, then end the tree. Once; later callers wait for the first.</summary>
    public void OnRootExited(int? exitCode)
    {
        bool first;
        lock (_gate)
        {
            first = !_exitHandled;
            _exitHandled = true;
        }
        if (!first)
        {
            // Another thread is ending the tree; the end is known when it says so.
            _ended.Task.Wait(TimeSpan.FromSeconds(5));
            return;
        }
        Interlocked.Exchange(ref _lastExitTicks, DateTime.UtcNow.Ticks);
        try { End = Determine(exitCode); }
        catch (Exception ex)
        {
            SessionProcessContainment.Log?.Invoke($"[Containment] {Owner} PID {RootPid}: could not read how its cgroup ended: {ex.Message}");
            End = ContainmentEnd.Normal;
        }
        _ended.TrySetResult();
        _ = Task.Run(FinishAsync);
    }

    private DateTime? _overHighSince;
    private bool _memoryStopRequested;

    /// <summary>True once the cgroup's anonymous memory has stayed at or above <c>MemoryHigh</c> for the grace period.</summary>
    internal bool OverHighTooLong(DateTime? now = null, long? anonBytes = null)
    {
        if (_limits.MemoryHighBytes <= 0 || _limits.HighGraceSeconds <= 0) return false;
        var anon = anonBytes ?? ReadAnonBytes();
        var at = now ?? DateTime.UtcNow;
        if (anon is null || anon < _limits.MemoryHighBytes)
        {
            _overHighSince = null;
            return false;
        }
        _overHighSince ??= at;
        return at - _overHighSince >= TimeSpan.FromSeconds(_limits.HighGraceSeconds);
    }

    private long? ReadAnonBytes()
    {
        if (CgroupPath is not { } directory) return null;
        try
        {
            foreach (var line in File.ReadLines($"{directory}/memory.stat"))
                if (line.StartsWith("anon ", StringComparison.Ordinal))
                    return long.Parse(line.AsSpan(5), CultureInfo.InvariantCulture);
        }
        catch { }
        return null;
    }

    /// <summary>Kill the session for memory: it sat at its ceiling and the kernel could only slow it.</summary>
    internal void StopForMemory()
    {
        lock (_gate) _memoryStopRequested = true;
        SessionProcessContainment.Log?.Invoke(
            $"[Containment] {Owner} PID {RootPid} held at least {_limits.MemoryHighBytes / SessionLimits.Mebibyte} MiB of unreclaimable memory for {_limits.HighGraceSeconds} s: stopping it");
        Reap();
    }

    private long? _sliceKillsBaseline;
    private volatile bool _killRequested;

    private string? SliceMemoryEvents
        => SessionCgroupDetection.ManagerCgroupPath(SessionScopes.Probe.Uid) is { } manager
            ? $"{manager}/{SessionScopeCommand.SliceRelativePath(_slice)}/memory.events" : null;

    internal void NoteKillRequested() => _killRequested = true;

    /// <summary>
    /// Move the slice baseline up to now, but only while the scope's own counters can be read: a kill in this scope is
    /// then already seen there (and counted as "just before"), so the slice count may absorb it and everyone else's.
    /// When the scope is already gone the baseline stays, and the slice's rise is what tells the exit handler.
    /// </summary>
    internal void RefreshSliceBaseline()
    {
        if (ReadOomKills() is null) return;
        if (ReadKillCount(SliceMemoryEvents) is { } now) _sliceKillsBaseline = now;
    }

    /// <summary>
    /// Did the slice's <c>oom_kill</c> rise since the baseline, with no kill asked for by RedCompute or a provider?
    /// The counter is bumped by the kernel before the victim's exit can be seen; a few short re-reads cover the
    /// microseconds between the victim's signal and the count.
    /// </summary>
    private bool SliceKillsRose()
    {
        if (_killRequested || IsReaped || _sliceKillsBaseline is not { } baseline) return false;
        for (var i = 0; i < 10; i++)
        {
            if (ReadKillCount(SliceMemoryEvents) is { } now && now > baseline) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    private static long? ReadKillCount(string? file)
    {
        if (file is null) return null;
        try
        {
            foreach (var line in File.ReadLines(file))
                if (line.StartsWith("oom_kill ", StringComparison.Ordinal))
                    return long.Parse(line.AsSpan(9), CultureInfo.InvariantCulture);
        }
        catch { }
        return null;
    }

    private long _oomKillsSeen;
    private long _lastOomKillTicks;
    private FileSystemWatcher? _watcher;

    /// <summary>
    /// How long after an observed kill a SIGKILLed root still counts as its victim. The kernel signals the victim and
    /// the exit follows within milliseconds (the teardown of a large address space takes longer, never seconds), so
    /// half a second covers it; a longer window would call an unrelated kill -9 of the root, shortly after a child's
    /// kill, a memory stop. What stays open is exactly that coincidence inside the window: a child killed for memory
    /// and the root signalled from outside within 500 ms of each other.
    /// </summary>
    private static readonly long JustBeforeTicks = TimeSpan.FromMilliseconds(500).Ticks;

    /// <summary>
    /// Watch the cgroup's <c>memory.events</c> (inotify, as systemd does): a kill is noticed as it happens, while the
    /// cgroup still exists, however fast the victim dies. The scope is created by systemd-run before it execs the
    /// command, so it may take a moment to appear.
    /// </summary>
    internal void StartWatching()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 600 && !IsReaped; i++)
                {
                    if (CgroupPath is { } directory && Directory.Exists(directory))
                    {
                        var watcher = new FileSystemWatcher(directory, "memory.events")
                        {
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                        };
                        watcher.Changed += (_, _) => { try { ObserveOomKills(); } catch { } };
                        _watcher = watcher;
                        watcher.EnableRaisingEvents = true;
                        ObserveOomKills();
                        return;
                    }
                    await Task.Delay(5);
                }
            }
            catch (Exception ex)
            {
                SessionProcessContainment.Log?.Invoke($"[Containment] {Owner}: no watch on the cgroup's memory events ({ex.Message}); the poll still counts kills");
            }
        });
    }

    private long? ReadOomKills() => CgroupPath is { } directory ? ReadKillCount($"{directory}/memory.events") : null;

    /// <summary>
    /// A process the kernel killed for memory while the session's root lives: counted and logged once, nothing more. The
    /// agent sees the kill in its own tool output (exit 137) and adapts.
    /// </summary>
    private readonly HashSet<int> _tagged = [];

    /// <summary>
    /// Raise every process of the scope other than the root to the root's OOM score plus the configured offset, so a
    /// memory kill at the ceiling takes what a tool started and not the agent CLI. One read of <c>cgroup.procs</c>;
    /// a write only for a process not tagged yet and whose score is lower (nothing is ever lowered). A child inherits
    /// its parent's score at fork, so only the root's first-level children are ever untagged, for up to one tick: a
    /// burst of small children that all start and grow inside one tick, each smaller than the root, can still lose
    /// the root. Returns how many processes were raised.
    /// </summary>
    internal int TagDescendants()
    {
        if (_limits.OomDescendantOffset <= 0 || CgroupPath is not { } directory || RootPid == 0) return 0;
        string text;
        try { text = File.ReadAllText($"{directory}/cgroup.procs"); } catch { return 0; }
        var live = new HashSet<int>();
        foreach (var field in text.Split((char)10, StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(field, out var pid)) live.Add(pid);
        _tagged.RemoveWhere(pid => !live.Contains(pid));   // a PID that left may be reused: it is tagged again
        if (live.Count <= 1 || _tagged.Count >= live.Count - 1) return 0;

        int rootScore;
        try { rootScore = int.Parse(File.ReadAllText($"/proc/{RootPid}/oom_score_adj").Trim(), CultureInfo.InvariantCulture); }
        catch { return 0; }
        var target = SessionLimits.DescendantScore(rootScore, _limits.OomDescendantOffset);
        var raised = 0;
        foreach (var pid in live)
        {
            if (pid == RootPid || _tagged.Contains(pid)) continue;
            var path = $"/proc/{pid}/oom_score_adj";
            try
            {
                if (int.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture) < target)
                {
                    File.WriteAllText(path, target.ToString(CultureInfo.InvariantCulture));
                    raised++;
                }
                _tagged.Add(pid);
            }
            catch { /* it exited between the read of cgroup.procs and now */ }
        }
        return raised;
    }

    internal void ObserveOomKills()
    {
        if (ReadOomKills() is not { } now) return;
        var seen = Interlocked.Read(ref _oomKillsSeen);
        if (now <= seen || Interlocked.CompareExchange(ref _oomKillsSeen, now, seen) != seen) return;
        SessionScopes.AddMemoryKills(now - seen);
        Interlocked.Exchange(ref _lastOomKillTicks, DateTime.UtcNow.Ticks);
        SessionProcessContainment.Log?.Invoke(
            $"[Containment] {Owner} PID {RootPid}: the kernel killed {now - seen} process(es) in this session for memory "
            + $"(ceiling {_limits.MemoryMaxBytes / SessionLimits.Mebibyte} MiB; {now} so far)");
    }

    private ContainmentEnd Determine(int? exitCode)
    {
        bool stoppedForMemory;
        lock (_gate) stoppedForMemory = _memoryStopRequested;
        if (stoppedForMemory)
            return ContainmentEnd.Analyze(null, "oom-kill", _limits.MemoryMaxBytes);

        var now = ReadOomKills();
        var seen = Interlocked.Read(ref _oomKillsSeen);
        var last = Interlocked.Read(ref _lastOomKillTicks);
        var justBefore = last != 0 && DateTime.UtcNow.Ticks - last <= JustBeforeTicks;
        var analysis = ContainmentEnd.ForRootExit(now, seen, justBefore, exitCode, () =>
        {
            // The cgroup is already gone: ask systemd, which keeps a scope that failed for memory until it is reset.
            var result = SessionScopes.Probe.Run("systemctl", ["--user", "show", _unit, "-p", "Result", "--value"], TimeSpan.FromSeconds(3));
            if (result is not { ExitCode: 0 }) return null;
            if (result.Value.Output.Trim() is { Length: > 0 } text && text != "success")
                SessionScopes.Probe.Run("systemctl", ["--user", "reset-failed", _unit], TimeSpan.FromSeconds(3));
            return result.Value.Output;
        }, _limits.MemoryMaxBytes, SliceKillsRose);
        if (now > seen) SessionScopes.AddMemoryKills((now ?? 0) - seen);
        if (analysis.Kind == ContainmentEndKind.MemoryLimit)
            SessionProcessContainment.Log?.Invoke($"[Containment] {Owner} PID {RootPid} ended: {analysis.Message}");
        return analysis;
    }

    private Task FinishAsync()
    {
        try { Reap(); }
        finally
        {
            try { _watcher?.Dispose(); } catch { }
            if (End?.Kind == ContainmentEndKind.MemoryLimit) _ = Task.Run(ResetFailedAsync);
            Action? callback;
            lock (_gate) callback = _onReaped;
            SessionScopes.Ended(this);
            try { Reaped?.Invoke(this); } catch { }
            try { callback?.Invoke(); } catch { }
        }
        return Task.CompletedTask;
    }

    /// <summary>systemd keeps a scope that failed for memory until it is reset; it has been read, so clear it.</summary>
    private async Task ResetFailedAsync()
    {
        foreach (var delay in new[] { 1000, 3000 })
        {
            await Task.Delay(delay);
            SessionScopes.Probe.Run("systemctl", ["--user", "reset-failed", _unit], TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>Kill everything in the scope. The tree is reaped for good: the scope is the session.</summary>
    public void Reap()
    {
        lock (_gate)
        {
            if (_reaped) return;
            _reaped = true;
        }
        if (CgroupPath is { } directory) KillCgroup(directory, _unit);
    }

    /// <summary>
    /// Kill a cgroup's processes at once: <c>cgroup.kill</c> (kernel 5.14, in a subtree the user owns) stops a fork
    /// race too; otherwise systemd is asked to SIGKILL the scope.
    /// </summary>
    internal static bool KillCgroup(string directory, string unit)
    {
        try
        {
            File.WriteAllText($"{directory}/cgroup.kill", "1");
            return true;
        }
        catch (Exception)
        {
            var result = SessionScopes.Probe.Run("systemctl", ["--user", "kill", "--kill-whom=all", "--signal=SIGKILL", unit], TimeSpan.FromSeconds(5));
            return result is { ExitCode: 0 };
        }
    }

    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> LiveProcesses
    {
        get
        {
            var live = new List<(int, long)>();
            if (CgroupPath is not { } directory) return live;
            string text;
            try { text = File.ReadAllText($"{directory}/cgroup.procs"); } catch { return live; }
            foreach (var field in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(field, out var pid)) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    live.Add((pid, SessionProcessContainment.CreationUtcTicks(process)));
                }
                catch { }
            }
            return live;
        }
    }

    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Escapees => LiveProcesses.Where(p => p.Pid != RootPid).ToArray();
    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Refresh() => LiveProcesses;
    public bool Tracks(int pid, long createdUtcTicks) => LiveProcesses.Any(p => p.Pid == pid && p.CreatedUtcTicks == createdUtcTicks);
    public bool Contains(int pid) => LiveProcesses.Any(p => p.Pid == pid);

    public async Task<bool> TryReapAndConfirmExitAsync(CancellationToken ct)
    {
        Reap();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (LiveProcesses.Count == 0) return true;
            await Task.Delay(50, ct);
        }
        return LiveProcesses.Count == 0;
    }

    public void Release(bool deleteLedger) { }
}
