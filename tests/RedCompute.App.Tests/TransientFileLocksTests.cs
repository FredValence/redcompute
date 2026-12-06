using System.Diagnostics;
using RedCompute.Core.Storage;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// One test per error Windows was measured to give while another handle holds a file (see <see cref="TransientFileLocks"/>):
/// each first pins the raw error, so a Windows that answers otherwise shows here, then shows the helper waiting the hold out.
/// </summary>
public sealed class TransientFileLocksTests : IDisposable
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int UnableToRemoveReplaced = unchecked((int)0x80070497);

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "transient-file-locks-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A scanner on its own thread: holds <paramref name="path"/> with <paramref name="share"/> until <paramref name="release"/> is set.</summary>
    private static Thread Hold(string path, FileShare share, ManualResetEventSlim release)
    {
        using var held = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
            held.Set();
            release.Wait();
        }) { IsBackground = true };
        holder.Start();
        held.Wait();
        return holder;
    }

    /// <summary>Holds <paramref name="path"/> for 300 ms from another thread while <paramref name="operation"/> runs through the helper.</summary>
    private static void RetriedWhileHeldFor300Ms(string path, FileShare share, Action operation)
    {
        using var release = new ManualResetEventSlim();
        var holder = Hold(path, share, release);
        var releaser = Task.Delay(300).ContinueWith(_ => release.Set());
        try { TransientFileLocks.Retry(operation, TransientFileLocks.SmallFile); }
        finally
        {
            releaser.Wait();
            holder.Join();
        }
    }

    private static int RawHResult(string path, FileShare share, Action operation)
    {
        using var release = new ManualResetEventSlim();
        var holder = Hold(path, share, release);
        try { return Assert.ThrowsAny<IOException>(operation).HResult; }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    private (string Temp, string Target, string Backup) Files(bool withBackup = false)
    {
        var target = Path.Combine(_root, "state.json");
        File.WriteAllText(target, "old");
        File.WriteAllText(target + ".tmp", "new");
        if (withBackup) File.WriteAllText(target + ".bak", "older");
        return (target + ".tmp", target, target + ".bak");
    }

    [Fact]
    public void Access_denied_a_move_over_a_held_destination_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return; // only Windows refuses to rename over a file another handle holds
        var (temp, target, _) = Files();
        // Access denied even when the holder shares everything: MoveFileEx never replaces an open file.
        var unauthorized = Assert.Throws<UnauthorizedAccessException>(() =>
        {
            using var release = new ManualResetEventSlim();
            var holder = Hold(target, FileShare.ReadWrite | FileShare.Delete, release);
            try { File.Move(temp, target, overwrite: true); }
            finally
            {
                release.Set();
                holder.Join();
            }
        });
        Assert.Equal(AccessDenied, unauthorized.HResult);

        RetriedWhileHeldFor300Ms(target, FileShare.Read, () => File.Move(temp, target, overwrite: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_sharing_violation_a_move_of_a_held_source_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, _) = Files();
        Assert.Equal(SharingViolation, RawHResult(temp, FileShare.Read, () => File.Move(temp, target, overwrite: true)));

        RetriedWhileHeldFor300Ms(temp, FileShare.Read, () => File.Move(temp, target, overwrite: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_sharing_violation_a_replace_of_a_held_destination_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, backup) = Files();
        Assert.Equal(SharingViolation, RawHResult(target, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true)));
        Assert.Equal("old", File.ReadAllText(target)); // nothing moved

        RetriedWhileHeldFor300Ms(target, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(backup));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void Unable_to_remove_replaced_a_replace_whose_backup_is_held_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, backup) = Files(withBackup: true);
        // Whatever the holder shares (here everything), a held backup fails the replace with ERROR_UNABLE_TO_REMOVE_REPLACED ...
        Assert.Equal(UnableToRemoveReplaced,
            RawHResult(backup, FileShare.ReadWrite | FileShare.Delete, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true)));
        // ... and leaves all three files as they were, so trying again is safe.
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(temp));
        Assert.Equal("older", File.ReadAllText(backup));

        RetriedWhileHeldFor300Ms(backup, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(backup));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void Any_other_error_stands_at_once()
    {
        var missing = Path.Combine(_root, "missing.tmp");
        var calls = 0;
        var clock = Stopwatch.StartNew();
        Assert.Throws<FileNotFoundException>(() => TransientFileLocks.Retry(() =>
        {
            calls++;
            File.Move(missing, Path.Combine(_root, "target"), overwrite: true);
        }, TransientFileLocks.SmallFile));
        Assert.Equal(1, calls);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), clock.Elapsed.ToString());
    }

    [Fact]
    public void A_held_error_stands_at_once_off_Windows_and_after_the_budget_on_it()
    {
        var calls = 0;
        var clock = Stopwatch.StartNew();
        Assert.Throws<UnauthorizedAccessException>(() => TransientFileLocks.Retry(() =>
        {
            calls++;
            throw new UnauthorizedAccessException("held");
        }, TimeSpan.FromMilliseconds(200)));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(calls > 1, $"{calls} calls");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        }
        else Assert.Equal(1, calls);
    }
}
