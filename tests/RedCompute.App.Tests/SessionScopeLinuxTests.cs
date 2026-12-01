using System.Diagnostics;
using RedCompute.Core.Configuration;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

// Real systemd scopes, on a Linux host with a systemd user manager, cgroup v2 and the memory and cpu controllers
// delegated to it. Everywhere else each test returns at once: the cases that need no host are in
// SessionCgroupPlanTests, and Windows keeps its job objects (SessionProcessContainmentTests).
[Collection("Session process containment")]
public sealed class SessionScopeLinuxTests : IDisposable
{
    private readonly List<IHostProcess> _started = [];
    private readonly List<string> _log = [];
    private readonly LocalExecutionHost _host = new("local");

    public SessionScopeLinuxTests()
    {
        if (!OperatingSystem.IsLinux()) return;
        _host.Containment.Log = _log.Add;
        SessionScopes.ResetForTests();
    }

    private bool Configure(SessionLimitsConfig? config = null)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var report = _host.Containment.ConfigureSessionLimits(config ?? new SessionLimitsConfig());
        return report.Mode == "scope";
    }

    private IHostProcess Start(string owner, string script, IReadOnlyDictionary<string, string>? env = null)
    {
        var process = _host.Processes.Start(new HostSpawnSpec
        {
            FileName = "/bin/sh", ArgumentList = ["-c", script], WorkingDirectory = _host.Path("/tmp"), EnvironmentOverlay = env,
            StandardInput = StdioMode.Pipe, StandardOutput = StdioMode.Pipe, StandardError = StdioMode.Pipe,
            Containment = ContainmentMode.Session, OwnerLabel = owner,
        })!;
        _started.Add(process);
        return process;
    }

    private static string CgroupOf(int pid) => File.ReadAllText($"/proc/{pid}/cgroup").Trim();

    private static bool Alive(int pid)
        => Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal);

    private static async Task<bool> WaitUntil(Func<bool> condition, int milliseconds = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public async Task Two_sessions_are_in_two_scopes_under_the_slice_and_keep_their_streams_environment_and_directory()
    {
        if (!Configure()) return;

        var a = Start("claude-code", "echo \"$FOO\"; pwd; cat", new Dictionary<string, string> { ["FOO"] = "bar" });
        var b = Start("codex", "sleep 60");
        await Task.Delay(500);

        var slice = _host.Containment.SessionIsolation!.Slice!;
        var cgroupA = CgroupOf(a.Id);
        var cgroupB = CgroupOf(b.Id);
        Assert.Contains($"/{slice}/", cgroupA);
        Assert.Contains($"/{slice}/", cgroupB);
        Assert.EndsWith(".scope", cgroupA);
        Assert.NotEqual(cgroupA, cgroupB);

        a.StandardInput.WriteLine("through stdin");
        a.StandardInput.Close();
        Assert.Equal("bar|/tmp|through stdin|", a.StandardOutput.ReadToEnd().Replace("\n", "|"));
        Assert.True(await WaitUntil(() => a.HasExited));
        Assert.Equal(0, a.ExitCode);
        Assert.True(Alive(b.Id));
    }

    [Fact]
    public async Task The_exit_code_of_the_session_is_the_commands_own()
    {
        if (!Configure()) return;

        var process = Start("codex", "exit 7");

        Assert.True(await WaitUntil(() => process.HasExited));
        Assert.Equal(7, process.ExitCode);
        Assert.Null(process.ContainmentEnd?.Message);
    }

    [Fact]
    public async Task A_detached_child_is_gone_when_the_session_ends()
    {
        if (!Configure()) return;

        var session = Start("claude-code", "nohup sleep 600 >/dev/null 2>&1 & echo $!; (sleep 601 &) ; sleep 600");
        var child = int.Parse(session.StandardOutput.ReadLine()!);
        Assert.True(Alive(child));
        Assert.Equal(CgroupOf(session.Id), CgroupOf(child));   // the same scope, however it detached

        session.Kill(false);   // only the root; a PPID walk would find nothing

        Assert.True(await WaitUntil(() => !Alive(child)), "the detached child outlived its session");
    }

    [Fact]
    public async Task A_child_left_by_a_root_that_exited_by_itself_is_reaped_too()
    {
        if (!Configure()) return;

        var session = Start("claude-code", "nohup sleep 600 >/dev/null 2>&1 & echo $!");
        var child = int.Parse(session.StandardOutput.ReadLine()!);

        Assert.True(await WaitUntil(() => session.HasExited));
        Assert.True(await WaitUntil(() => !Alive(child)), "the child of a finished session kept running");
    }

    [Fact]
    public async Task A_child_that_allocates_past_the_ceiling_is_killed_and_the_session_lives_on()
    {
        if (!Configure(new SessionLimitsConfig { SessionMemoryMaxMb = 512, TotalMemoryMaxMb = 2048 })) return;

        var session = Start("claude-code", "tail /dev/zero; echo child-exit=$?; while read l; do echo pong:$l; done");
        var bystander = Start("codex", "sleep 60");
        var rootId = session.Id;

        var first = await Task.Run(() => session.StandardOutput.ReadLine()).WaitAsync(TimeSpan.FromSeconds(60));
        session.StandardInput.WriteLine("ping");
        var answer = await Task.Run(() => session.StandardOutput.ReadLine()).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("child-exit=137", first);                 // the tool call returned "Killed"
        Assert.Equal("pong:ping", answer);                     // the same root still answers on its pipes
        Assert.Equal(rootId, session.Id);
        Assert.False(session.HasExited);
        Assert.Null(session.ContainmentEnd);
        Assert.True(Alive(bystander.Id));
        Assert.True(await WaitUntil(() => _host.Containment.SessionIsolation!.MemoryKills >= 1));
        Assert.True(await WaitUntil(() => _log.Any(line => line.Contains("killed 1 process(es) in this session for memory"))));
        Assert.Empty(FailedUnits());                           // OOMPolicy=continue: the scope is not left failed
    }

    [Fact]
    public async Task A_root_that_is_itself_the_largest_process_dies_and_the_session_ends_with_the_memory_sentence()
    {
        if (!Configure(new SessionLimitsConfig { SessionMemoryMaxMb = 512, TotalMemoryMaxMb = 2048 })) return;

        for (var run = 0; run < 3; run++)
        {
            var hog = Start("session-a", "exec tail /dev/zero");
            var bystander = Start("session-b", "sleep 60");
            var ended = new TaskCompletionSource<ContainmentEnd?>();
            hog.Exited += (_, _) => ended.TrySetResult(hog.ContainmentEnd);   // the reason is known before Exited is raised
            hog.EnableRaisingEvents = true;

            var end = await ended.Task.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(ContainmentEndKind.MemoryLimit, end!.Kind);
            Assert.Equal("This session used more memory than this server allows (512 MB) and was stopped.", end.Message);
            Assert.True(Alive(bystander.Id));
        }
        Assert.Empty(FailedUnits());
    }

    [Fact]
    public async Task A_session_held_at_its_high_mark_is_stopped_after_the_grace_period()
    {
        if (!Configure(new SessionLimitsConfig
        {
            SessionMemoryMaxMb = 1024, SessionMemoryHighMb = 400, SessionMemoryHighGraceSeconds = 6, TotalMemoryMaxMb = 2048,
        })) return;

        var hog = Start("session-a", "tail /dev/zero");
        var ended = new TaskCompletionSource<ContainmentEnd?>();
        hog.Exited += (_, _) => ended.TrySetResult(hog.ContainmentEnd);
        hog.EnableRaisingEvents = true;

        var end = await ended.Task.WaitAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(ContainmentEndKind.MemoryLimit, end!.Kind);
        Assert.Equal("This session used more memory than this server allows (1 GB) and was stopped.", end.Message);
    }

    [Fact]
    public async Task Processes_a_session_starts_are_scored_above_the_root_and_never_lowered()
    {
        if (!Configure(new SessionLimitsConfig { OomScoreAdjust = 500 })) return;

        var session = Start("claude-code", "sleep 60 & (sleep 61 &) ; echo ready; wait");
        Assert.Equal("ready", await Task.Run(() => session.StandardOutput.ReadLine()).WaitAsync(TimeSpan.FromSeconds(10)));
        var cgroup = "/sys/fs/cgroup" + CgroupOf(session.Id)[3..];

        Assert.True(await WaitUntil(() => File.ReadAllLines($"{cgroup}/cgroup.procs")
            .Where(p => int.Parse(p) != session.Id).All(p => File.ReadAllText($"/proc/{p}/oom_score_adj").Trim() == "900")));
        Assert.Equal("500", File.ReadAllText($"/proc/{session.Id}/oom_score_adj").Trim());   // the root keeps its own
        Assert.True(File.ReadAllLines($"{cgroup}/cgroup.procs").Length >= 3);                 // a grandchild too
    }

    [Fact]
    public async Task Session_processes_get_the_raised_OOM_score()
    {
        if (!OperatingSystem.IsLinux()) return;
        _host.Containment.ConfigureSessionLimits(new SessionLimitsConfig { Enabled = false, OomScoreAdjust = 300 });

        var session = Start("claude-code", "sleep 60");
        await Task.Delay(200);

        Assert.True(int.Parse(File.ReadAllText($"/proc/{session.Id}/oom_score_adj").Trim()) >= 300);
        Assert.Equal("oom-score-only", _host.Containment.SessionIsolation!.Mode);
        Assert.Single(_log, line => line.Contains("without a cgroup of their own"));   // said once, at start
    }

    [Fact]
    public async Task A_restarted_RedCompute_reaps_the_session_scopes_an_earlier_one_left()
    {
        if (!Configure()) return;

        // A scope of a RedCompute that no longer exists: its name carries a pid that is not running.
        var slice = _host.Containment.SessionIsolation!.Slice!;
        var unit = "redleaf-session-orphan-2000000000-1-1.scope";
        using var orphan = Process.Start(new ProcessStartInfo("systemd-run")
        {
            ArgumentList = { "--user", "--scope", "--quiet", "--slice=" + slice, "--unit=" + unit, "--", "/bin/sleep", "600" },
            UseShellExecute = false,
        })!;
        Assert.True(await WaitUntil(() => ListScopes().Contains(unit)));

        var reaped = _host.Containment.SweepLedgers();

        Assert.True(reaped >= 1);
        Assert.True(orphan.WaitForExit(10000), "the orphaned scope's process kept running");
        Assert.True(await WaitUntil(() => !ListScopes().Contains(unit)));
    }

    private static string[] FailedUnits()
    {
        var info = Process.Start(new ProcessStartInfo("systemctl", "--user --failed --no-legend --plain redleaf-session-*")
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        var text = info.StandardOutput.ReadToEnd();
        info.WaitForExit();
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string ListScopes()
    {
        var info = Process.Start(new ProcessStartInfo("systemctl", "--user list-units --all --no-legend --plain redleaf-session-*")
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        var text = info.StandardOutput.ReadToEnd();
        info.WaitForExit();
        return text;
    }

    public void Dispose()
    {
        foreach (var process in _started)
            try { if (!process.HasExited) process.Kill(true); } catch { }
        if (OperatingSystem.IsLinux())
            foreach (var process in _started)
                try { process.Dispose(); } catch { }
    }
}
