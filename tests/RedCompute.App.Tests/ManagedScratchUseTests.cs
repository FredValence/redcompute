using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ManagedScratchUseTests
{
    [WindowsFact("Exercises Windows provider process containment")]
    public async Task The_launched_provider_holds_the_lease_until_its_tree_is_reaped()
    {
        var root = Directory.CreateTempSubdirectory("compute-provider-scratch-").FullName;
        try
        {
            var locks = Path.Combine(root, ".redleaf-scratch-leases");
            Directory.CreateDirectory(locks);
            var scratch = Path.Combine(root, "Nova", "discussion");
            var host = LocalExecutionHost.Shared;
            var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            using var process = host.Processes.Start(new HostSpawnSpec
            {
                FileName = powerShell,
                ArgumentList = ["-NoProfile", "-NonInteractive", "-Command", "[void][Console]::ReadLine()"],
                OwnerLabel = "scratch-lease-fixture",
                Containment = ContainmentMode.Session,
                ScratchDirectory = scratch,
                StandardInput = StdioMode.Pipe,
                CreateNoWindow = true,
            });
            Assert.NotNull(process);
            var lease = Assert.Single(Directory.GetFiles(locks));
            Assert.Throws<IOException>(() => File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None));

            process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(deadline.Token);
            for (;;)
            {
                try
                {
                    using var acquired = File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(20, deadline.Token);
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_nested_working_path_protects_the_whole_unit_and_a_later_launch_recreates_it()
    {
        var root = Directory.CreateTempSubdirectory("compute-discussion-scratch-").FullName;
        try
        {
            var locks = Path.Combine(root, ".redleaf-scratch-leases");
            Directory.CreateDirectory(locks);
            var unit = Path.Combine(root, "Nova", "test-discussion");
            var work = Path.Combine(unit, "legacy-subdirectory");
            using (var use = ManagedScratchUse.Acquire(work))
            {
                Assert.NotNull(use);
                var lockPath = Assert.Single(Directory.GetFiles(locks));
                Assert.Throws<IOException>(() => File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                Assert.True(File.Exists(Path.Combine(unit, ".redleaf-scratch-execution")));
            }

            using (File.Open(Assert.Single(Directory.GetFiles(locks)), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Directory.Move(unit, Path.Combine(root, "retired"));

            using var recreated = ManagedScratchUse.Acquire(work);
            Assert.NotNull(recreated);
            Assert.True(Directory.Exists(work));
            Assert.True(File.Exists(Path.Combine(unit, ".redleaf-scratch-execution")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
