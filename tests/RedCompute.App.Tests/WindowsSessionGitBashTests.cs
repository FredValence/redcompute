using System.Diagnostics;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class WindowsSessionGitBashTests
{
    [WindowsFact("Git for Windows mount tables are local to the MSYS runtime installation")]
    public async Task Concurrent_shells_write_to_their_own_scratch_in_both_start_orders()
    {
        var parent = Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath();
        // Include a space and use the current session's mapped scratch when available.
        var root = Directory.CreateDirectory(Path.Combine(parent, "bash " + Guid.NewGuid().ToString("N")));

        WindowsSessionGitBash.Runtime? aRuntime = null, bRuntime = null;
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root.FullName, "b")).FullName;
            var aBase = SessionScratch.Environment(a, suiteAccess: false, sessionId: "a")!;
            var bBase = SessionScratch.Environment(b, suiteAccess: false, sessionId: "b")!;
            void Log(string _, Guid? __) { }
            aRuntime = WindowsSessionGitBash.Prepare(LocalExecutionHost.Shared, new(aBase, true, false, Log));
            bRuntime = WindowsSessionGitBash.Prepare(LocalExecutionHost.Shared, new(bBase, false, false, Log));
            if (aRuntime is null && bRuntime is null)
                return; // Git for Windows is an optional dependency on the test host.
            var aEnvironment = Assert.IsType<WindowsSessionGitBash.Runtime>(aRuntime).Environment;
            var bEnvironment = Assert.IsType<WindowsSessionGitBash.Runtime>(bRuntime).Environment;

            var aBash = aEnvironment[WindowsSessionGitBash.ClaudeBashPathVariable];
            var bBash = Path.Combine(bEnvironment["PATH"].Split(';', 2)[0], "bash.exe");
            Assert.NotEqual(aBash, bBash);
            await AssertIsolatedAsync(aBash, aEnvironment, bBash, bEnvironment, "a-first");
            await AssertIsolatedAsync(bBash, bEnvironment, aBash, aEnvironment, "b-first");
        }
        finally
        {
            aRuntime?.Retire();
            bRuntime?.Retire();
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Directory.Exists(aRuntime?.Root) || Directory.Exists(bRuntime?.Root))
                await Task.Delay(25, cleanupDeadline.Token);
            root.Delete(recursive: true);
        }
    }


    [WindowsTheory("Disk budget is checked before the Windows provider can start")]
    [InlineData(false)]
    [InlineData(true)]
    public void A_launch_below_the_scratch_disk_floor_does_not_start_a_process(bool confidential)
    {
        using var fixture = new LaunchFixture(confidential);
        fixture.Host.ReadGitBashFreeBytes = _ => WindowsSessionGitBash.FreeSpaceFloor;
        var error = Assert.Throws<WindowsGitBashIsolationException>(() => fixture.Host.Processes.Start(fixture.Spec));
        Assert.Contains("at least 4 GiB", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Scratch));
    }

    [WindowsFact("Confidential Windows sessions require a supported Git Bash and a scratch directory")]
    public void A_confidential_launch_refuses_missing_scratch_or_an_unsupported_shell()
    {
        using var fixture = new LaunchFixture(confidential: true);
        var missingScratch = WithIsolation(new Dictionary<string, string>());
        var error = Assert.Throws<WindowsGitBashIsolationException>(() => fixture.Host.Processes.Start(fixture.Spec with
        {
            EnvironmentOverlay = missingScratch,
        }));
        Assert.Contains("Restore scratch storage", error.Message);
        var unsupportedBash = WithIsolation(new Dictionary<string, string>
        {
            ["TMPDIR"] = fixture.Scratch,
            [WindowsSessionGitBash.ClaudeBashPathVariable] = Path.Combine(fixture.Scratch, "unknown", "bash.exe"),
        });
        error = Assert.Throws<WindowsGitBashIsolationException>(() => fixture.Host.Processes.Start(fixture.Spec with
        {
            EnvironmentOverlay = unsupportedBash,
        }));
        Assert.Contains("Install Git for Windows", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Scratch));

        IReadOnlyDictionary<string, string>? WithIsolation(IReadOnlyDictionary<string, string> env) =>
            WindowsSessionGitBash.WithIsolation(fixture.Host, env, claude: true, confidential: true, (_, _) => { });
    }

    [Fact]
    public void The_budget_uses_available_space_and_accounts_for_overlapping_copies()
    {
        const long chunk = 128L * 1024 * 1024;
        var volume = Guid.NewGuid().ToString("N");
        var available = WindowsSessionGitBash.FreeSpaceFloor + 20 * chunk;
        var admitted = 0;
        try
        {
            for (; admitted < 20; admitted++)
                WindowsSessionGitBash.Reserve(volume, chunk, _ => available);

            // 2.5 GiB of projected copies may proceed with enough free space. The next
            // reservation cannot use space already promised to those copies.
            Assert.Throws<WindowsGitBashIsolationException>(() => WindowsSessionGitBash.Reserve(volume, chunk, _ => available));
            WindowsSessionGitBash.Release(volume, chunk);
            admitted--;
            WindowsSessionGitBash.Reserve(volume, chunk, _ => available);
            admitted++;
        }
        finally
        {
            for (; admitted > 0; admitted--)
                WindowsSessionGitBash.Release(volume, chunk);
        }
    }

    private sealed class LaunchFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateDirectory(Path.Combine(
            Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(), $"git-bash-{Guid.NewGuid():N}"));

        public LocalExecutionHost Host { get; } = new("git-bash-fixture");
        public string Scratch { get; }
        public HostSpawnSpec Spec { get; }

        public LaunchFixture(bool confidential)
        {
            Scratch = Directory.CreateDirectory(Path.Combine(_root.FullName, "scratch")).FullName;
            var git = Path.Combine(_root.FullName, "git");
            var bin = Directory.CreateDirectory(Path.Combine(git, "bin")).FullName;
            var usrBin = Directory.CreateDirectory(Path.Combine(git, "usr", "bin")).FullName;
            var etc = Directory.CreateDirectory(Path.Combine(git, "etc")).FullName;
            File.WriteAllText(Path.Combine(bin, "bash.exe"), "fixture");
            File.WriteAllText(Path.Combine(bin, "sh.exe"), "fixture");
            File.WriteAllText(Path.Combine(usrBin, "bash.exe"), "fixture");
            File.WriteAllText(Path.Combine(usrBin, "msys-2.0.dll"), "fixture");
            File.WriteAllText(Path.Combine(etc, "fstab"), "none /tmp usertemp binary,posix=0,noacl 0 0\n");

            var environment = new Dictionary<string, string> { ["TMPDIR"] = Scratch };
            environment[WindowsSessionGitBash.ClaudeBashPathVariable] = Path.Combine(bin, "bash.exe");
            Spec = new HostSpawnSpec
            {
                // If the launcher reached the OS, missing.exe would produce a different error.
                FileName = Path.Combine(_root.FullName, "missing.exe"),
                Containment = ContainmentMode.Session,
                OwnerLabel = "git-bash-fixture",
                EnvironmentOverlay = WindowsSessionGitBash.WithIsolation(
                    Host, environment, claude: true, confidential, (_, _) => { }),
            };
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    private static async Task AssertIsolatedAsync(
        string firstBash, IReadOnlyDictionary<string, string> firstEnvironment,
        string secondBash, IReadOnlyDictionary<string, string> secondEnvironment, string suffix)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var firstName = "first-" + suffix;
        var secondName = "second-" + suffix;
        using var first = Start(firstBash, firstEnvironment, firstName);
        try
        {
            await VerifyReadyAsync(first, ct);
            using var second = Start(secondBash, secondEnvironment, secondName);
            try
            {
                await VerifyReadyAsync(second, ct);
                Assert.False(first.HasExited, "the first shell should still share the Windows user with the second");
                AssertMarker(firstEnvironment["TMPDIR"], firstName, secondName);
                AssertMarker(secondEnvironment["TMPDIR"], secondName, firstName);
                first.StandardInput.WriteLine();
                second.StandardInput.WriteLine();
                await Task.WhenAll(first.WaitForExitAsync(ct), second.WaitForExitAsync(ct));
                Assert.Equal(0, first.ExitCode);
                Assert.Equal(0, second.ExitCode);
            }
            finally
            {
                if (!second.HasExited) second.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            if (!first.HasExited) first.Kill(entireProcessTree: true);
        }
    }

    private static void AssertMarker(string directory, string ownName, string otherName)
    {
        Assert.Equal(ownName, File.ReadAllText(Path.Combine(directory, ownName)));
        Assert.False(File.Exists(Path.Combine(directory, otherName)));
    }

    private static async Task VerifyReadyAsync(Process shell, CancellationToken ct)
    {
        var result = await shell.StandardOutput.ReadLineAsync(ct);
        Assert.True(result == "ready", result ?? await shell.StandardError.ReadToEndAsync(ct));
    }

    private static Process Start(string bash, IReadOnlyDictionary<string, string> environment, string name)
    {
        var start = new ProcessStartInfo(bash)
        {
            ArgumentList =
            {
                "--noprofile", "--norc", "-c",
                """
                set -e
                test "$(cygpath -am /tmp)" = "$(cygpath -am "$TMPDIR")" || { printf "mount mismatch\n" >&2; exit 42; }
                printf '%s' "$REDCOMPUTE_TEST_MARKER" | /usr/bin/tee "/tmp/$REDCOMPUTE_TEST_MARKER" >/dev/null
                /bin/sh -c 'test -f "/tmp/$REDCOMPUTE_TEST_MARKER"'
                git --version >/dev/null
                printf 'ready\n'
                read -r release
                """,
            },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = environment["TMPDIR"],
        };
        foreach (var (key, value) in environment)
            start.Environment[key] = value;
        // Keep shell start and the probe data independent of the user's Git and shell profiles.
        start.Environment["HOME"] = start.WorkingDirectory;
        start.Environment.Remove("BASH_ENV");
        start.Environment.Remove("ENV");
        start.Environment["REDCOMPUTE_TEST_MARKER"] = name;
        return Process.Start(start)!;
    }
}
