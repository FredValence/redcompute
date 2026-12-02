using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

// Linux gives every session its own systemd scope with limits computed from the machine. These tests cover the
// pure parts on any OS: the limits, what detection finds missing and what it falls back to, the command that
// starts a scope, and how a memory kill is told from an ordinary exit. The real scopes are in
// SessionScopeLinuxTests.
public sealed class SessionCgroupPlanTests
{
    private const long Gib = SessionLimits.Gibibyte;
    private const long Mib = SessionLimits.Mebibyte;

    // ---- limits computed from the machine -------------------------------------------------------------

    [Theory]
    [InlineData(500, 400, 900)]
    [InlineData(800, 400, 1000)]    // capped
    [InlineData(1000, 400, 1000)]
    [InlineData(500, 0, 500)]       // offset 0: nothing to raise
    public void Descendants_get_the_roots_score_plus_the_offset_capped_at_1000(int root, int offset, int expected)
        => Assert.Equal(expected, SessionLimits.DescendantScore(root, offset));

    [Fact]
    public void The_descendant_offset_defaults_to_400_is_configurable_and_zero_turns_it_off()
    {
        Assert.Equal(400, SessionLimits.Compute(8 * Gib, null).OomDescendantOffset);
        Assert.Equal(250, SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { OomDescendantOffset = 250 }).OomDescendantOffset);
        Assert.Equal(0, SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { OomDescendantOffset = 0 }).OomDescendantOffset);
        Assert.Equal(0, SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { OomDescendantOffset = -5 }).OomDescendantOffset);
    }

    [Fact]
    public void A_memory_stop_is_neither_restart_recoverable_nor_auto_resumable()
    {
        Assert.Equal("memory_limit", SessionStopReasons.MemoryLimit);
        Assert.False(SessionStopReasons.IsRestartRecoverable(SessionStopReasons.MemoryLimit));
        Assert.False(SessionStopReasons.IsAutoResumable(SessionStopReasons.MemoryLimit));
    }

    [Fact]
    public void A_2_GiB_machine_gets_the_1_GiB_floors()
    {
        var limits = SessionLimits.Compute(2 * Gib, null);

        Assert.Equal(1 * Gib, limits.MemoryMaxBytes);            // half the RAM is 1 GiB
        Assert.Equal(0, limits.MemoryHighBytes);                  // no MemoryHigh: a hog hits the ceiling and is killed
        Assert.Equal(1 * Gib, limits.SliceMemoryMaxBytes);        // RAM minus 2 GiB is 0: the floor
        Assert.Equal(20, limits.CpuWeight);
        Assert.Equal(500, limits.OomScoreAdjust);
    }

    [Fact]
    public void An_8_GiB_machine_gets_4_GiB_a_session_and_6_GiB_for_all_sessions()
    {
        var limits = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig());

        Assert.Equal(4 * Gib, limits.MemoryMaxBytes);
        Assert.Equal(0, limits.MemoryHighBytes);
        Assert.Equal(6 * Gib, limits.SliceMemoryMaxBytes);
        Assert.Equal(20, limits.CpuWeight);
    }

    [Fact]
    public void A_64_GiB_machine_gets_32_GiB_a_session_and_62_GiB_for_all_sessions()
    {
        var limits = SessionLimits.Compute(64 * Gib, null);

        Assert.Equal(32 * Gib, limits.MemoryMaxBytes);
        Assert.Equal(62 * Gib, limits.SliceMemoryMaxBytes);
        Assert.Equal(0, limits.MemoryHighBytes);
    }

    [Fact]
    public void A_tiny_machine_never_goes_under_1_GiB()
    {
        var limits = SessionLimits.Compute(512 * Mib, null);

        Assert.Equal(1 * Gib, limits.MemoryMaxBytes);
        Assert.Equal(1 * Gib, limits.SliceMemoryMaxBytes);
    }

    [Fact]
    public void Configured_values_replace_the_defaults_and_zero_means_no_limit()
    {
        var set = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig
        {
            SessionMemoryMaxMb = 2048, SessionMemoryHighMb = 1500, TotalMemoryMaxMb = 5000, CpuWeight = 50, OomScoreAdjust = 800,
            SessionMemoryHighGraceSeconds = 5,
        });
        Assert.Equal(2048 * Mib, set.MemoryMaxBytes);
        Assert.Equal(1500 * Mib, set.MemoryHighBytes);
        Assert.Equal(5000 * Mib, set.SliceMemoryMaxBytes);
        Assert.Equal(50, set.CpuWeight);
        Assert.Equal(800, set.OomScoreAdjust);
        Assert.Equal(5, set.HighGraceSeconds);

        var off = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig
        {
            SessionMemoryMaxMb = 0, TotalMemoryMaxMb = 0, CpuWeight = 0, OomScoreAdjust = 0,
        });
        Assert.Equal(0, off.MemoryMaxBytes);
        Assert.Equal(0, off.MemoryHighBytes);          // follows the ceiling: nothing to be under
        Assert.Equal(0, off.SliceMemoryMaxBytes);
        Assert.Equal(0, off.CpuWeight);
        Assert.Equal(0, off.OomScoreAdjust);
    }

    [Fact]
    public void The_high_mark_is_off_unless_it_is_configured_whatever_the_ceiling()
    {
        Assert.Equal(0, SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryMaxMb = 1000 }).MemoryHighBytes);
        Assert.Equal(900 * Mib, SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryMaxMb = 1000, SessionMemoryHighMb = 900 }).MemoryHighBytes);
    }

    [Theory]
    [InlineData(4 * Gib, "This session used more memory than this server allows (4 GB) and was stopped.")]
    [InlineData(32 * Gib, "This session used more memory than this server allows (32 GB) and was stopped.")]
    [InlineData(1536 * Mib, "This session used more memory than this server allows (1.5 GB) and was stopped.")]
    [InlineData(512 * Mib, "This session used more memory than this server allows (512 MB) and was stopped.")]
    public void The_memory_sentence_names_the_ceiling(long bytes, string expected)
        => Assert.Equal(expected, SessionStopReasons.MemoryLimitMessage(bytes));

    // ---- what the host offers, and the fallback --------------------------------------------------------

    [Fact]
    public void A_host_with_everything_uses_scopes()
    {
        var support = SessionCgroupDetection.Detect(new FakeProbe(), new SessionLimitsConfig());

        Assert.True(support.CanUseScopes);
        Assert.Empty(support.Gaps);
        Assert.Null(support.Describe());
        Assert.Equal("/usr/bin/systemd-run", support.SystemdRunPath);
        Assert.Equal("/run/user/1000", support.RuntimeDirectory);
    }

    [Fact]
    public void Not_Linux_is_one_gap_and_nothing_else_is_asked()
    {
        var probe = new FakeProbe { IsLinux = false };
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.False(support.CanUseScopes);
        Assert.Equal([SessionCgroupGap.NotLinux], support.Gaps);
        Assert.Empty(probe.Ran);
    }

    [Fact]
    public void Turning_it_off_in_config_is_a_gap_with_its_own_words()
    {
        var support = SessionCgroupDetection.Detect(new FakeProbe(), new SessionLimitsConfig { Enabled = false });

        Assert.False(support.CanUseScopes);
        Assert.Equal([SessionCgroupGap.ScopesDisabledByConfig], support.Gaps);
        Assert.Contains("SessionLimits.Enabled=false", support.Describe());
    }

    [Fact]
    public void Without_cgroup_v2_sessions_start_as_they_do_today()
    {
        var probe = new FakeProbe();
        probe.Files.Remove("/sys/fs/cgroup/cgroup.controllers");
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.False(support.CanUseScopes);
        Assert.Contains(SessionCgroupGap.NoCgroupV2, support.Gaps);
        Assert.Contains("cgroup v2", support.Describe());
        Assert.Contains("OOM score", support.Describe());
        Assert.Empty(probe.Ran);   // never starts a scope on a host that already failed a check
    }

    [Fact]
    public void Without_systemd_run_there_is_no_scope()
    {
        var probe = new FakeProbe();
        probe.OnPath.Clear();
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.Equal([SessionCgroupGap.NoSystemdRun], support.Gaps);
        Assert.False(support.CanUseScopes);
    }

    [Fact]
    public void Without_a_user_manager_there_is_no_scope_whether_the_cgroup_or_the_bus_is_missing()
    {
        var noManager = new FakeProbe();
        noManager.Files.Remove("/sys/fs/cgroup/user.slice/user-1000.slice/user@1000.service/cgroup.controllers");
        Assert.Equal([SessionCgroupGap.NoUserManager], SessionCgroupDetection.Detect(noManager, null).Gaps);

        var noBus = new FakeProbe();
        noBus.Files.Remove("/run/user/1000/bus");
        var support = SessionCgroupDetection.Detect(noBus, null);
        Assert.Equal([SessionCgroupGap.NoUserManager], support.Gaps);
        Assert.Contains("no systemd user manager", support.Describe());
    }

    [Theory]
    [InlineData("cpu pids", "MemoryControllerNotDelegated")]
    [InlineData("memory pids", "CpuControllerNotDelegated")]
    public void A_controller_the_user_manager_does_not_hold_is_named(string delegated, string missingName)
    {
        var probe = new FakeProbe();
        probe.Files["/sys/fs/cgroup/user.slice/user-1000.slice/user@1000.service/cgroup.controllers"] = delegated;
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.False(support.CanUseScopes);
        Assert.Equal([Enum.Parse<SessionCgroupGap>(missingName)], support.Gaps);
    }

    [Fact]
    public void A_container_without_any_of_it_lists_every_gap_once()
    {
        var probe = new FakeProbe();
        probe.Files.Clear();
        probe.OnPath.Clear();
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.False(support.CanUseScopes);
        Assert.Equal([SessionCgroupGap.NoCgroupV2, SessionCgroupGap.NoSystemdRun, SessionCgroupGap.NoUserManager], support.Gaps);
        Assert.Single(support.Describe()!.Split('\n'));   // one line, logged once
    }

    [Fact]
    public void A_bus_that_does_not_answer_is_a_gap_found_by_really_starting_a_scope()
    {
        var probe = new FakeProbe { RunResult = (1, "Failed to connect to bus: No medium found\n") };
        var support = SessionCgroupDetection.Detect(probe, null);

        Assert.False(support.CanUseScopes);
        Assert.Equal([SessionCgroupGap.ScopeProbeFailed], support.Gaps);
        Assert.Contains("Failed to connect to bus", support.Describe());
        var run = Assert.Single(probe.Ran);
        Assert.Equal("/usr/bin/systemd-run", run.File);
        Assert.Equal(["--user", "--scope", "--quiet", "--collect", "--", "/bin/true"], run.Args);
    }

    [Fact]
    public void The_runtime_directory_is_the_one_the_environment_names()
    {
        var probe = new FakeProbe();
        probe.Env["XDG_RUNTIME_DIR"] = "/run/user/4242";
        probe.Files["/run/user/4242/bus"] = "";
        Assert.Equal("/run/user/4242", SessionCgroupDetection.Detect(probe, null).RuntimeDirectory);
    }

    // ---- the command that starts a session's scope ------------------------------------------------------

    private static readonly SessionLimits EightGib = SessionLimits.Compute(8 * Gib, null);

    [Fact]
    public void The_scope_command_carries_the_limits_and_keeps_the_command_and_its_arguments_last()
    {
        var command = SessionScopeCommand.Build("/usr/bin/systemd-run", "app-redleaf_sessions.slice",
            "redleaf-session-claude-1-a-1.scope", EightGib, "/home/redleaf/.local/bin/claude",
            ["--output-format", "stream-json", "--", "a b"],
            new Dictionary<string, string?> { ["XDG_RUNTIME_DIR"] = "/run/user/1000", ["HOME"] = "/home/redleaf", ["INVOCATION_ID"] = "suite-id" },
            new Dictionary<string, string> { ["XDG_RUNTIME_DIR"] = "/run/user/1000" }, "/usr/bin/env", "RedCompute claude session",
            "redleaf.service");

        Assert.Equal("/usr/bin/systemd-run", command.FileName);
        Assert.Equal(
        [
            "--user", "--scope", "--quiet",
            "--slice=app-redleaf_sessions.slice", "--unit=redleaf-session-claude-1-a-1.scope",
            "--description=RedCompute claude session",
            "-p", "OOMPolicy=continue",
            "-p", "TimeoutStopSec=5s",
            "-p", "BindsTo=redleaf.service", "-p", "After=redleaf.service",
            "-p", $"MemoryMax={4 * Gib}", "-p", "MemorySwapMax=0",
            "--",
            // systemd-run sets INVOCATION_ID for its command; the session keeps the suite's
            "/usr/bin/env", "INVOCATION_ID=suite-id",
            "/home/redleaf/.local/bin/claude", "--output-format", "stream-json", "--", "a b",
        ], command.Arguments);
        Assert.Empty(command.AddedEnvironment);   // the bus variable is already the session's own
    }

    [Fact]
    public void A_configured_high_mark_adds_MemoryHigh_after_the_ceiling()
    {
        var limits = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryHighMb = 3000 });
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", limits, "/bin/sh", [],
            new Dictionary<string, string?>(), new Dictionary<string, string>(), "/usr/bin/env", "d");

        var args = command.Arguments.ToList();
        Assert.Equal($"MemoryHigh={3000 * Mib}", args[args.IndexOf($"MemoryMax={4 * Gib}") + 4]);
    }

    [Fact]
    public void No_limit_means_no_property()
    {
        var off = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryMaxMb = 0 });
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", off, "/bin/sh", [],
            new Dictionary<string, string?>(), new Dictionary<string, string>(), "/usr/bin/env", "d");

        Assert.DoesNotContain(command.Arguments, a => a.StartsWith("MemoryMax", StringComparison.Ordinal));
        Assert.DoesNotContain(command.Arguments, a => a.StartsWith("MemoryHigh", StringComparison.Ordinal));
        Assert.DoesNotContain("MemorySwapMax=0", command.Arguments);
        Assert.Contains("OOMPolicy=continue", command.Arguments);   // the kernel kills one process, the session lives on
    }

    [Fact]
    public void A_cleared_environment_gets_the_manager_variable_for_systemd_run_and_loses_it_again_for_the_session()
    {
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", EightGib, "/opt/agy",
            ["--x"], new Dictionary<string, string?> { ["HOME"] = "/h" },
            new Dictionary<string, string> { ["XDG_RUNTIME_DIR"] = "/run/user/1000" }, "/usr/bin/env", "d");

        Assert.Equal("/run/user/1000", command.AddedEnvironment["XDG_RUNTIME_DIR"]);
        var tail = command.Arguments.SkipWhile(a => a != "--").Skip(1).ToArray();
        Assert.Equal(["/usr/bin/env", "-u", "INVOCATION_ID", "-u", "XDG_RUNTIME_DIR", "/opt/agy", "--x"], tail);
    }

    [Fact]
    public void A_session_with_its_own_runtime_directory_gets_it_back()
    {
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", EightGib, "/opt/x", [],
            new Dictionary<string, string?> { ["XDG_RUNTIME_DIR"] = "/tmp/own" },
            new Dictionary<string, string> { ["XDG_RUNTIME_DIR"] = "/run/user/1000" }, "/usr/bin/env", "d");

        Assert.Equal("/run/user/1000", command.AddedEnvironment["XDG_RUNTIME_DIR"]);
        Assert.Equal(["/usr/bin/env", "-u", "INVOCATION_ID", "XDG_RUNTIME_DIR=/tmp/own", "/opt/x"],
            command.Arguments.SkipWhile(a => a != "--").Skip(1).ToArray());
    }

    [Fact]
    public void Restoring_the_environment_without_env_is_refused_rather_than_changing_it()
        => Assert.Throws<InvalidOperationException>(() => SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope",
            EightGib, "/opt/x", [], new Dictionary<string, string?>(),
            new Dictionary<string, string> { ["XDG_RUNTIME_DIR"] = "/run/user/1000" }, null, "d"));

    [Fact]
    public void A_session_without_an_invocation_id_gets_none_added_by_systemd_run()
    {
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", EightGib, "/opt/x", ["a"],
            new Dictionary<string, string?>(), new Dictionary<string, string>(), "/usr/bin/env", "d");

        Assert.Equal(["/usr/bin/env", "-u", "INVOCATION_ID", "/opt/x", "a"], command.Arguments.SkipWhile(a => a != "--").Skip(1).ToArray());
    }

    [Fact]
    public void A_unit_name_carries_the_RedCompute_that_started_it_and_parses_back()
    {
        var name = SessionScopeCommand.UnitName("claude-code", 4242, 0x8df4ff33a419542, 7);

        Assert.Equal("redleaf-session-claudecode-4242-8df4ff33a419542-7.scope", name);
        Assert.Equal((4242, 0x8df4ff33a419542L), SessionScopeCommand.ParseWriter(name));
        Assert.Null(SessionScopeCommand.ParseWriter("redleaf-service.scope"));
        Assert.Null(SessionScopeCommand.ParseWriter("session-3.scope"));
    }

    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/redleaf.service", "app-redleaf_sessions.slice")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/redleaf.slice/redleaf.service", "redleaf-redleaf_sessions.slice")]
    [InlineData("0::/user.slice/user-1000.slice/session-3.scope", "app-redleaf_sessions.slice")]
    [InlineData("0::/", "app-redleaf_sessions.slice")]
    [InlineData(null, "app-redleaf_sessions.slice")]
    public void The_sessions_slice_sits_beside_the_service_the_suite_runs_in(string? self, string expected)
        => Assert.Equal(expected, SessionScopeCommand.SliceFor(self, 1000));

    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/redleaf.service", "redleaf.service")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/redleaf.service/", "redleaf.service")]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-x.slice/other.service", "other.service")]
    [InlineData("0::/user.slice/user-1000.slice/session-3.scope", null)]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice", null)]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-x.scope", null)]
    [InlineData(null, null)]
    public void Sessions_are_bound_to_the_service_RedCompute_runs_as(string? self, string? expected)
        => Assert.Equal(expected, SessionScopeCommand.ServiceFor(self, 1000));

    [Fact]
    public void A_session_scope_without_a_service_to_bind_to_carries_no_binding()
    {
        var command = SessionScopeCommand.Build("systemd-run", "s.slice", "u.scope", EightGib, "/opt/x", [],
            new Dictionary<string, string?>(), new Dictionary<string, string>(), "/usr/bin/env", "d");
        Assert.DoesNotContain(command.Arguments, a => a.StartsWith("BindsTo=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("app-redleaf_sessions.slice", "app.slice/app-redleaf_sessions.slice")]
    [InlineData("redleaf-sessions.slice", "redleaf.slice/redleaf-sessions.slice")]
    [InlineData("a-b-c.slice", "a.slice/a-b.slice/a-b-c.slice")]
    [InlineData("sessions.slice", "sessions.slice")]
    public void A_slice_name_nests_by_its_dashes(string slice, string expected)
        => Assert.Equal(expected, SessionScopeCommand.SliceRelativePath(slice));

    // ---- how a session ended ---------------------------------------------------------------------------------

    [Fact]
    public void A_memory_kill_in_memory_events_ends_the_session_with_the_sentence()
    {
        var end = ContainmentEnd.Analyze("low 0\nhigh 12\nmax 3\noom 1\noom_kill 1\noom_group_kill 1\n", null, 4 * Gib);

        Assert.Equal(ContainmentEndKind.MemoryLimit, end.Kind);
        Assert.Equal(SessionStopReasons.MemoryLimit, end.StopReason);
        Assert.Equal("This session used more memory than this server allows (4 GB) and was stopped.", end.Message);
        Assert.Equal(4 * Gib, end.LimitBytes);
    }

    [Fact]
    public void A_scope_systemd_reports_as_oom_kill_is_a_memory_kill_even_when_its_cgroup_is_gone()
    {
        var end = ContainmentEnd.Analyze(null, "oom-kill\n", 1 * Gib);

        Assert.Equal(ContainmentEndKind.MemoryLimit, end.Kind);
        Assert.Equal("This session used more memory than this server allows (1 GB) and was stopped.", end.Message);
    }

    [Fact]
    public void A_root_killed_by_SIGKILL_after_the_kernel_killed_a_process_in_its_scope_ended_for_memory()
    {
        // rose since last read, or seen a moment ago by the inotify watch (the cgroup is gone by the time the exit is seen)
        foreach (var (now, seen, justBefore) in new (long?, long, bool)[] { (1, 0, false), (null, 1, true), (1, 1, true) })
        {
            var end = ContainmentEnd.ForRootExit(now, seen, justBefore, 137, () => null, 4 * Gib);
            Assert.Equal(ContainmentEndKind.MemoryLimit, end.Kind);
            Assert.Equal("This session used more memory than this server allows (4 GB) and was stopped.", end.Message);
        }
    }

    [Theory]
    [InlineData(1, 1, false, 137)]    // a kill of a child, long ago: the root died of something else
    [InlineData(1, 0, false, 0)]      // the root exited by itself
    [InlineData(1, 0, true, 143)]     // stopped with SIGTERM
    [InlineData(0, 0, false, 137)]    // nothing was killed for memory
    public void A_root_that_was_not_the_one_the_kernel_killed_does_not_end_for_memory(long now, long seen, bool justBefore, int exitCode)
        => Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(now, seen, justBefore, exitCode, () => null, 4 * Gib).Kind);

    [Fact]
    public void The_slices_count_is_the_last_witness_when_the_scope_is_gone_before_the_exit_is_seen()
    {
        // the victim died within milliseconds: the scope's cgroup (and the inotify event with it) is gone, the slice's count rose
        var rose = ContainmentEnd.ForRootExit(null, 0, false, 137, () => null, 4 * Gib, () => true);
        Assert.Equal(ContainmentEndKind.MemoryLimit, rose.Kind);
        Assert.Equal("This session used more memory than this server allows (4 GB) and was stopped.", rose.Message);

        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(null, 0, false, 137, () => null, 4 * Gib, () => false).Kind);
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(null, 0, false, 137, () => null, 4 * Gib).Kind);          // no slice reading
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(null, 0, false, 1, () => null, 4 * Gib, () => true).Kind);  // not SIGKILL
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(null, 0, false, 137, () => null, 0, () => true).Kind);     // no ceiling
        // the scope's own counters answer when they can be read: the slice (everyone's kills) is not consulted
        var asked = false;
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(0, 0, false, 137, () => null, 4 * Gib, () => asked = true).Kind);
        Assert.False(asked);
    }

    [Fact]
    public void Systemds_result_is_the_witness_only_when_the_cgroup_could_not_be_read()
    {
        Assert.Equal(ContainmentEndKind.MemoryLimit, ContainmentEnd.ForRootExit(null, 0, false, 137, () => "oom-kill\n", 4 * Gib).Kind);
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(0, 0, false, 137, () => "oom-kill", 4 * Gib).Kind);
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(null, 0, false, 137, () => "success", 4 * Gib).Kind);
        Assert.Equal(ContainmentEndKind.None, ContainmentEnd.ForRootExit(1, 0, true, 137, () => null, 0).Kind);   // no ceiling, no memory kill
    }

    [Theory]
    [InlineData("low 0\nhigh 900\nmax 5\noom 0\noom_kill 0\noom_group_kill 0\n", "success")]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("high 5000\nmax 0\n", "exit-code")]
    public void Throttling_alone_or_an_ordinary_exit_is_not_a_memory_kill(string? events, string? result)
    {
        var end = ContainmentEnd.Analyze(events, result, 4 * Gib);

        Assert.Equal(ContainmentEndKind.None, end.Kind);
        Assert.Null(end.StopReason);
        Assert.Null(end.Message);
    }

    [Fact]
    public void A_session_that_stays_at_its_high_mark_is_stopped_after_the_grace_period_and_one_that_recovers_is_not()
    {
        var limits = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryHighMb = 3600, SessionMemoryHighGraceSeconds = 30 });
        var tree = new ScopeTree("u.scope", "app-redleaf_sessions.slice", "claude-code", limits);
        var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var over = limits.MemoryHighBytes;

        Assert.False(tree.OverHighTooLong(start, over));
        Assert.False(tree.OverHighTooLong(start.AddSeconds(29), over));
        Assert.True(tree.OverHighTooLong(start.AddSeconds(30), over));

        Assert.False(tree.OverHighTooLong(start.AddSeconds(31), over - 1));       // freed some: the clock starts over
        Assert.False(tree.OverHighTooLong(start.AddSeconds(60), over));
        Assert.True(tree.OverHighTooLong(start.AddSeconds(90), over));
    }

    [Fact]
    public void A_session_is_never_stopped_for_high_memory_when_no_grace_or_no_high_mark_is_set()
    {
        var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var noGrace = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryHighMb = 3600, SessionMemoryHighGraceSeconds = 0 });
        var noHigh = SessionLimits.Compute(8 * Gib, new SessionLimitsConfig { SessionMemoryMaxMb = 0 });

        Assert.False(new ScopeTree("u.scope", "s.slice", "x", noGrace).OverHighTooLong(start.AddHours(1), 100 * Gib));
        Assert.False(new ScopeTree("u.scope", "s.slice", "x", noHigh).OverHighTooLong(start.AddHours(1), 100 * Gib));
    }

    // ---- the settings are the node's host facts --------------------------------------------------------------------

    [Fact]
    public void Without_a_Linux_host_the_session_isolation_is_reported_as_unsupported()
    {
        var report = new RedCompute.PluginSdk.Hosting.Local.LocalExecutionHost("local").Containment
            .ConfigureSessionLimits(new SessionLimitsConfig());

        if (!OperatingSystem.IsLinux()) Assert.Equal("unsupported", report.Mode);
        else Assert.Contains(report.Mode, new[] { "scope", "oom-score-only" });
    }

    private sealed class FakeProbe : ICgroupHostProbe
    {
        public bool IsLinux { get; set; } = true;
        public int Uid => 1000;
        public long MachineMemoryBytes { get; set; } = 8 * Gib;
        public Dictionary<string, string> Env { get; } = new();
        public HashSet<string> OnPath { get; } = ["systemd-run"];
        public (int, string) RunResult { get; set; } = (0, "");
        public List<(string File, string[] Args)> Ran { get; } = [];

        public Dictionary<string, string> Files { get; } = new()
        {
            ["/sys/fs/cgroup/cgroup.controllers"] = "cpuset cpu io memory pids",
            ["/sys/fs/cgroup/user.slice/user-1000.slice/user@1000.service/cgroup.controllers"] = "cpu memory pids",
            ["/run/user/1000/bus"] = "",
        };

        public string? Environment(string name) => Env.GetValueOrDefault(name);
        public bool Exists(string path) => Files.ContainsKey(path);
        public string? ReadText(string path) => Files.GetValueOrDefault(path);
        public string? FindOnPath(string executable) => OnPath.Contains(executable) ? "/usr/bin/" + executable : null;

        public (int ExitCode, string Output)? Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Ran.Add((fileName, arguments.ToArray()));
            return RunResult;
        }
    }
}
