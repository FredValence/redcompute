using System.Diagnostics;
using System.Globalization;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>
/// The limits a Linux session runs under, computed from the machine and <see cref="SessionLimitsConfig"/>.
/// Every member is 0 when there is no limit. Pure, so every machine size is a unit test.
/// </summary>
public sealed record SessionLimits(
    long MemoryMaxBytes, long MemoryHighBytes, long SliceMemoryMaxBytes, int CpuWeight, int OomScoreAdjust,
    int HighGraceSeconds = SessionLimits.DefaultHighGraceSeconds, int OomDescendantOffset = SessionLimits.DefaultOomDescendantOffset)
{
    public const int DefaultHighGraceSeconds = 30;
    public const long Mebibyte = 1024L * 1024;
    public const long Gibibyte = 1024L * Mebibyte;
    public const int DefaultCpuWeight = 20;
    public const int DefaultOomScoreAdjust = 500;
    public const int DefaultOomDescendantOffset = 400;

    /// <summary>
    /// The score every non-root process of a session gets: the root's plus the offset, at most 1000. At or below the
    /// root's own (offset 0, or the root already at 1000) there is nothing to raise.
    /// </summary>
    public static int DescendantScore(int rootScore, int offset) => offset <= 0 ? rootScore : Math.Min(1000, rootScore + offset);

    /// <summary>
    /// Defaults: a session may use half the RAM (never under 1 GiB), with no <c>MemoryHigh</c> (it only throttles
    /// memory that cannot be reclaimed, so a hog would crawl under the ceiling instead of being killed); all sessions
    /// together may use RAM minus 2 GiB (never under 1 GiB), which leaves the suite its room; the slice's CPU
    /// weight is 20 against the suite's 100; session processes get OOM score +500.
    /// </summary>
    public static SessionLimits Compute(long machineMemoryBytes, SessionLimitsConfig? config)
    {
        config ??= new SessionLimitsConfig();
        var max = Resolve(config.SessionMemoryMaxMb, Math.Max(Gibibyte, machineMemoryBytes / 2));
        var high = Resolve(config.SessionMemoryHighMb, 0);   // off: a hog runs into the ceiling and loses its process in seconds
        var slice = Resolve(config.TotalMemoryMaxMb, Math.Max(Gibibyte, machineMemoryBytes - 2 * Gibibyte));
        var weight = config.CpuWeight is { } w ? Math.Clamp(w, 0, 10000) : DefaultCpuWeight;
        var oom = Math.Clamp(config.OomScoreAdjust ?? DefaultOomScoreAdjust, -1000, 1000);
        var grace = Math.Max(0, config.SessionMemoryHighGraceSeconds ?? DefaultHighGraceSeconds);
        var offset = Math.Clamp(config.OomDescendantOffset ?? DefaultOomDescendantOffset, 0, 2000);
        return new SessionLimits(max, high, slice, weight, oom, grace, offset);
    }

    private static long Resolve(long? megabytes, long fallback)
        => megabytes is { } mb ? Math.Max(0, mb) * Mebibyte : fallback;

    /// <summary>The memory sentence for a session killed above <see cref="MemoryMaxBytes"/>.</summary>
    public string MemoryKillMessage => SessionStopReasons.MemoryLimitMessage(MemoryMaxBytes);
}

/// <summary>The parts a session cgroup needs, in the order the detection checks them.</summary>
internal enum SessionCgroupGap
{
    NotLinux,
    ScopesDisabledByConfig,
    NoCgroupV2,
    NoSystemdRun,
    NoUserManager,
    MemoryControllerNotDelegated,
    CpuControllerNotDelegated,
    ScopeProbeFailed,
}

/// <summary>What the host offers, decided once at start.</summary>
internal sealed record SessionCgroupSupport(
    bool CanUseScopes, IReadOnlyList<SessionCgroupGap> Gaps, string? SystemdRunPath, string? RuntimeDirectory,
    string? ManagerCgroupPath, string? Detail)
{
    /// <summary>The one plain line RedCompute logs at start. Null when scopes work.</summary>
    public string? Describe()
    {
        if (CanUseScopes) return null;
        var parts = Gaps.Select(gap => gap switch
        {
            SessionCgroupGap.NotLinux => "not Linux",
            SessionCgroupGap.ScopesDisabledByConfig => "turned off in config (SessionLimits.Enabled=false)",
            SessionCgroupGap.NoCgroupV2 => "cgroup v2 is not mounted at /sys/fs/cgroup",
            SessionCgroupGap.NoSystemdRun => "systemd-run was not found",
            SessionCgroupGap.NoUserManager => "no systemd user manager for this account (no user@<uid>.service cgroup or no user bus)",
            SessionCgroupGap.MemoryControllerNotDelegated => "the memory controller is not delegated to the user manager",
            SessionCgroupGap.CpuControllerNotDelegated => "the cpu controller is not delegated to the user manager",
            SessionCgroupGap.ScopeProbeFailed => "a test scope could not be started" + (Detail is null ? "" : $" ({Detail})"),
            _ => gap.ToString(),
        });
        return "[Containment] Sessions start without a cgroup of their own (no memory or CPU limits, no tree containment): "
            + string.Join("; ", parts) + ". Session processes still get an OOM score adjustment where the OS allows it.";
    }
}

/// <summary>What detection reads from the machine; a fake in tests.</summary>
internal interface ICgroupHostProbe
{
    bool IsLinux { get; }
    int Uid { get; }
    long MachineMemoryBytes { get; }
    string? Environment(string name);
    bool Exists(string path);
    string? ReadText(string path);
    string? FindOnPath(string executable);

    /// <summary>Runs a command with a timeout; null when it could not start or timed out.</summary>
    (int ExitCode, string Output)? Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout);
}

internal static class SessionCgroupDetection
{
    public const string CgroupRoot = "/sys/fs/cgroup";

    public static string ManagerCgroupPath(int uid)
        => $"{CgroupRoot}/user.slice/user-{uid}.slice/user@{uid}.service";

    public static string RuntimeDirectory(ICgroupHostProbe probe)
        => probe.Environment("XDG_RUNTIME_DIR") is { Length: > 0 } dir ? dir : $"/run/user/{probe.Uid}";

    /// <summary>
    /// Checks each part once, in order, and collects every gap (a machine missing several lists them all).
    /// The last step really starts a scope, so a bus that exists but does not answer is a gap too.
    /// </summary>
    public static SessionCgroupSupport Detect(ICgroupHostProbe probe, SessionLimitsConfig? config)
    {
        var gaps = new List<SessionCgroupGap>();
        if (!probe.IsLinux)
            return new SessionCgroupSupport(false, [SessionCgroupGap.NotLinux], null, null, null, null);
        if (config is { Enabled: false })
            return new SessionCgroupSupport(false, [SessionCgroupGap.ScopesDisabledByConfig], null, null, null, null);

        if (!probe.Exists($"{CgroupRoot}/cgroup.controllers")) gaps.Add(SessionCgroupGap.NoCgroupV2);
        var systemdRun = probe.FindOnPath("systemd-run");
        if (systemdRun is null) gaps.Add(SessionCgroupGap.NoSystemdRun);

        var runtime = RuntimeDirectory(probe);
        var manager = ManagerCgroupPath(probe.Uid);
        var controllers = probe.ReadText($"{manager}/cgroup.controllers");
        var hasBus = probe.Exists($"{runtime}/bus") || !string.IsNullOrEmpty(probe.Environment("DBUS_SESSION_BUS_ADDRESS"));
        if (controllers is null || !hasBus) gaps.Add(SessionCgroupGap.NoUserManager);
        else
        {
            var delegated = controllers.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (!delegated.Contains("memory")) gaps.Add(SessionCgroupGap.MemoryControllerNotDelegated);
            if (!delegated.Contains("cpu")) gaps.Add(SessionCgroupGap.CpuControllerNotDelegated);
        }

        string? detail = null;
        if (gaps.Count == 0)
        {
            var result = probe.Run(systemdRun!,
                ["--user", "--scope", "--quiet", "--collect", "--", "/bin/true"], TimeSpan.FromSeconds(10));
            if (result is not { ExitCode: 0 })
            {
                gaps.Add(SessionCgroupGap.ScopeProbeFailed);
                detail = result is null ? "no answer" : result.Value.Output.Trim();
            }
        }

        return new SessionCgroupSupport(gaps.Count == 0, gaps, systemdRun, runtime, manager, detail);
    }
}

/// <summary>How a session scope is started: the command line and the environment it needs. Pure.</summary>
internal sealed record SessionScopeCommand(string FileName, IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> AddedEnvironment, IReadOnlyCollection<string> RestoredFromWrapper)
{
    /// <summary>The slice when RedCompute's own cgroup does not say (user services land in <c>app.slice</c>).</summary>
    public const string DefaultSliceName = "app-redleaf_sessions.slice";
    public const string ScopePrefix = "redleaf-session-";

    /// <summary>Variables systemd-run sets in the command's environment itself.</summary>
    public static readonly string[] ScopeOverriddenVariables = ["INVOCATION_ID"];

    /// <summary>
    /// <c>systemd-run --user --scope --quiet --slice=... --unit=... -p ... -- &lt;command&gt;</c>. systemd-run
    /// registers the scope and then execs the command in place, so the process keeps its PID, pipes,
    /// working directory and environment: the launch is the one it was, one cgroup deeper.
    /// <para>
    /// systemd-run reaches the user manager through <c>XDG_RUNTIME_DIR</c>, which a session whose
    /// environment is cleared or overridden does not carry, and it sets <c>INVOCATION_ID</c> for the command.
    /// Those variables are added for systemd-run where needed and put back to the session's own value (or
    /// removed) by <c>env</c> in front of the command, so the session's environment stays exactly what the
    /// launch asked for.
    /// </para>
    /// </summary>
    public static SessionScopeCommand Build(string systemdRun, string slice, string unitName, SessionLimits limits,
        string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> childEnvironment,
        IReadOnlyDictionary<string, string> managerEnvironment, string? envPath, string description,
        string? serviceUnit = null)
    {
        var args = new List<string>
        {
            "--user", "--scope", "--quiet",
            $"--slice={slice}", $"--unit={unitName}", $"--description={description}",
            // At the ceiling the kernel kills the largest process in the scope and the rest live: the agent sees its
            // build killed (exit 137) and carries on. The session ends only when its root is what died.
            "-p", "OOMPolicy=continue",
            // A stopped scope ends its processes within seconds, so a service restart is not held up by a session.
            "-p", "TimeoutStopSec=5s",
        };
        // The scope is a sibling of the service RedCompute runs as, so nothing ends it with the service. BindsTo
        // stops it whenever that unit stops, restarts, fails (kill -9 included) or waits to be restarted;
        // After makes the sessions stop before the service does.
        if (serviceUnit is not null)
            args.AddRange(["-p", $"BindsTo={serviceUnit}", "-p", $"After={serviceUnit}"]);
        if (limits.MemoryMaxBytes > 0)
        {
            args.AddRange(["-p", $"MemoryMax={limits.MemoryMaxBytes.ToString(CultureInfo.InvariantCulture)}"]);
            // A session pushed past its ceiling is killed, not parked in the host's shared swap.
            args.AddRange(["-p", "MemorySwapMax=0"]);
        }
        if (limits.MemoryHighBytes > 0)
            args.AddRange(["-p", $"MemoryHigh={limits.MemoryHighBytes.ToString(CultureInfo.InvariantCulture)}"]);
        args.Add("--");

        var added = new Dictionary<string, string>();
        var wrapper = new List<string>();
        // systemd-run gives the command its own INVOCATION_ID; the session keeps the one it would have had.
        foreach (var key in ScopeOverriddenVariables)
        {
            if (managerEnvironment.ContainsKey(key)) continue;
            if (childEnvironment.TryGetValue(key, out var own) && own is not null) wrapper.Add($"{key}={own}");
            else wrapper.AddRange(["-u", key]);
        }
        foreach (var (key, value) in managerEnvironment)
        {
            childEnvironment.TryGetValue(key, out var childValue);
            if (childValue == value) continue;
            added[key] = value;
            if (childValue is null) wrapper.AddRange(["-u", key]);
            else wrapper.Add($"{key}={childValue}");
        }
        if (wrapper.Count > 0)
        {
            if (envPath is null) throw new InvalidOperationException("env is needed to restore the session's environment and was not found");
            args.Add(envPath);
            args.AddRange(wrapper);
        }
        args.Add(executable);
        args.AddRange(arguments);
        return new SessionScopeCommand(systemdRun, args, added, wrapper);
    }

    /// <summary>
    /// The sessions' slice, a sibling of the cgroup RedCompute itself runs in, so a CPU weight compares the sessions with
    /// the suite and a limit on the slice does not touch it. systemd nests a slice by the dashes in its name, so
    /// <c>app-redleaf_sessions.slice</c> lives in <c>app.slice</c> beside <c>redleaf.service</c>. A name that would put
    /// the slice alone inside a new parent (<c>redleaf-sessions.slice</c> makes <c>redleaf.slice</c>) would weigh it
    /// against nothing.
    /// </summary>
    /// <param name="selfCgroup">The content of <c>/proc/self/cgroup</c> (cgroup v2: <c>0::/path</c>); null when unknown.</param>
    public static string SliceFor(string? selfCgroup, int uid)
    {
        var line = selfCgroup?.Split((char)10).FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
        if (line is null) return DefaultSliceName;
        var segments = line[3..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var manager = Array.IndexOf(segments, $"user@{uid}.service");
        if (manager < 0) return DefaultSliceName;
        // Below the manager: slices, then the unit RedCompute runs as. The parent slice is the last slice before it.
        var below = segments.Skip(manager + 1).ToArray();
        var parent = below.Length >= 2 ? below.Take(below.Length - 1).LastOrDefault(x => x.EndsWith(".slice", StringComparison.Ordinal)) : null;
        if (parent is null) return DefaultSliceName;
        return parent[..^".slice".Length] + "-redleaf_sessions.slice";
    }

    /// <summary>
    /// The service unit RedCompute runs as (<c>redleaf.service</c>), from its own cgroup; null when it does not run
    /// in a service of the user manager (a login session, a container), where there is no lifecycle to bind to.
    /// </summary>
    public static string? ServiceFor(string? selfCgroup, int uid)
    {
        var line = selfCgroup?.Split((char)10).FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
        if (line is null) return null;
        var segments = line[3..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var manager = Array.IndexOf(segments, $"user@{uid}.service");
        if (manager < 0) return null;
        var below = segments.Skip(manager + 1).ToArray();
        return below.Length >= 2 && below[^1].EndsWith(".service", StringComparison.Ordinal) ? below[^1] : null;
    }

    /// <summary>The unit name: owner, the RedCompute that started it (pid and start time) and a sequence.</summary>
    public static string UnitName(string owner, int writerPid, long writerStartTicks, long sequence)
    {
        var safe = new string(owner.Where(c => char.IsAsciiLetterOrDigit(c)).Take(24).ToArray());
        if (safe.Length == 0) safe = "x";
        return $"{ScopePrefix}{safe}-{writerPid}-{writerStartTicks:x}-{sequence}.scope";
    }

    /// <summary>The RedCompute identity a scope name carries; null when it is not one of ours.</summary>
    public static (int Pid, long StartTicks)? ParseWriter(string unitName)
    {
        if (!unitName.StartsWith(ScopePrefix, StringComparison.Ordinal) || !unitName.EndsWith(".scope", StringComparison.Ordinal))
            return null;
        var parts = unitName[..^".scope".Length].Split('-');
        // redleaf, session, owner, pid, ticks, sequence
        if (parts.Length != 6) return null;
        return int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            && long.TryParse(parts[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ticks)
            ? (pid, ticks) : null;
    }

    /// <summary>
    /// A slice name's cgroup directory below the user manager: systemd reads each dash as a level, so
    /// <c>app-redleaf_sessions.slice</c> is <c>app.slice/app-redleaf_sessions.slice</c>.
    /// </summary>
    public static string SliceRelativePath(string slice)
    {
        var name = slice[..^".slice".Length];
        var parts = name.Split('-');
        var levels = new List<string>();
        for (var i = 0; i < parts.Length; i++) levels.Add(string.Join('-', parts.Take(i + 1)) + ".slice");
        return string.Join('/', levels);
    }
}

/// <summary>How a session scope ended, as far as the cgroup says.</summary>
public enum ContainmentEndKind { None, MemoryLimit }

/// <summary>
/// Why a contained session ended, when the OS says more than the exit code. <see cref="Message"/> is the sentence
/// a person reads.
/// </summary>
public sealed record ContainmentEnd(ContainmentEndKind Kind, long LimitBytes, string? Message)
{
    public static ContainmentEnd Normal { get; } = new(ContainmentEndKind.None, 0, null);

    public string? StopReason => Kind == ContainmentEndKind.MemoryLimit ? SessionStopReasons.MemoryLimit : null;

    /// <summary>
    /// <summary>
    /// Whether the root's death was a memory kill. With <c>OOMPolicy=continue</c> the kernel kills one process, and by
    /// the time the root's exit is seen its cgroup may already be gone, so the evidence is what RedCompute saw as it
    /// happened: the scope's <c>oom_kill</c> count rose since it last looked (<paramref name="killsNow"/> above
    /// <paramref name="killsSeen"/>), or it had risen within the last moments (<paramref name="killSeenJustBefore"/>,
    /// from the inotify watch on <c>memory.events</c>), and the root left by SIGKILL (137). Last, systemd's
    /// <c>Result</c> when the cgroup could not be read at all.
    /// <para>
    /// A victim that dies within milliseconds of the kill leaves no time for any of that: systemd removes the scope's
    /// cgroup as soon as it is empty, usually before the exit is seen here, and the inotify event dies with it. The
    /// session slice outlives its scopes and its <c>oom_kill</c> counts its descendants', so when the scope's own
    /// counters are gone, <paramref name="sliceKillsRose"/> (the slice's count rose since RedCompute last looked, and
    /// nobody asked for the kill) is the last witness. Only sessions run in that slice.
    /// </para>
    /// </summary>
    public static ContainmentEnd ForRootExit(long? killsNow, long killsSeen, bool killSeenJustBefore, int? exitCode,
        Func<string?> systemdResult, long limitBytes, Func<bool>? sliceKillsRose = null)
    {
        if (limitBytes <= 0 || exitCode is not null and not 137) return Normal;
        if (killsNow > killsSeen || killSeenJustBefore) return Analyze("oom_kill 1", null, limitBytes);
        if (killsNow is null && sliceKillsRose?.Invoke() == true) return Analyze("oom_kill 1", null, limitBytes);
        if (killsNow is null && string.Equals(systemdResult()?.Trim(), "oom-kill", StringComparison.Ordinal))
            return Analyze(null, "oom-kill", limitBytes);
        return Normal;
    }

    public static ContainmentEnd Analyze(string? memoryEvents, string? systemdResult, long limitBytes)
    {
        var killed = string.Equals(systemdResult?.Trim(), "oom-kill", StringComparison.Ordinal);
        if (!killed && memoryEvents is not null)
            foreach (var line in memoryEvents.Split('\n'))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 2 && (fields[0] is "oom_kill" or "oom_group_kill")
                    && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0)
                    killed = true;
            }
        return killed
            ? new ContainmentEnd(ContainmentEndKind.MemoryLimit, limitBytes, SessionStopReasons.MemoryLimitMessage(limitBytes))
            : Normal;
    }
}
