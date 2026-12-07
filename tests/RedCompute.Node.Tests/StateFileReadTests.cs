using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RedCompute.Node.Assets;
using RedCompute.Node.Credentials;
using RedCompute.Node.Runtimes;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// The node's state files are replaced by one process (the agent, or the owner's CLI) while the other reads them. On
/// Windows a read that meets the replace in flight, or a scanner that shares nothing, is refused for a moment; each reader
/// waits it out (<c>TransientFileLocks</c>, 2 s) instead of failing the command or the agent's step.
/// </summary>
public sealed class StateFileReadTests : IDisposable
{
    private const string NodeId = "node_01JTESTTESTTESTTESTTESTTES";
    private const int HoldMilliseconds = 300;

    private readonly NodeHome _home = new("state-read");

    public void Dispose() => _home.Dispose();

    public enum Hold
    {
        /// <summary>A rename over the file in flight: its target open for delete, sharing everything.</summary>
        RenameInFlight,

        /// <summary>A scanner that opens the file for reading and shares nothing.</summary>
        ExclusiveScanner,
    }

    public enum StateFile
    {
        Node,
        Runtimes,
        AssetStore,
        IdentityKey,
        LinkKey,
    }

    public static TheoryData<StateFile, Hold> Cases()
    {
        var cases = new TheoryData<StateFile, Hold>();
        foreach (var file in Enum.GetValues<StateFile>())
        foreach (var hold in Enum.GetValues<Hold>())
            cases.Add(file, hold);
        return cases;
    }

    [WindowsTheory("only Windows refuses to open a file another process holds without sharing")]
    [MemberData(nameof(Cases))]
    public void A_read_waits_out_a_moment_when_the_file_is_held(StateFile file, Hold hold)
    {
        var (path, read) = Prepare(file);
        read(); // readable before the hold

        var holder = HoldFor(path, hold, HoldMilliseconds);
        var watch = Stopwatch.StartNew();
        read();
        watch.Stop();
        holder.Join();

        Assert.True(watch.ElapsedMilliseconds >= HoldMilliseconds / 2, $"the read returned after {watch.ElapsedMilliseconds} ms, during the hold");
    }

    /// <summary>The file written as its writer writes it, and a read through its reader that checks what it read.</summary>
    private (string Path, Action Read) Prepare(StateFile file)
    {
        var env = _home.Environment();
        switch (file)
        {
            case StateFile.Node:
                var ended = new NodeEnding(NodeId, "https://leaf.example.test", "unpaired", DateTimeOffset.UtcNow);
                env.StateStore.Save(new NodeState { Ended = ended });
                return (_home.Paths.StateFile, () => Assert.Equal(ended, env.StateStore.Load().Ended));
            case StateFile.Runtimes:
                var registry = new RuntimeRegistry(_home.Host, _home.Paths);
                registry.Save([]);
                return (_home.Paths.RuntimesFile, () => Assert.Empty(registry.Load()));
            case StateFile.AssetStore:
                var store = new AssetStore(_home.Paths);
                store.Enable(NodeId, 1_000_000);
                return (store.StateFile(NodeId), () => Assert.Equal(1_000_000, store.Load(NodeId).QuotaBytes));
            case StateFile.IdentityKey:
                var keys = new FileKeyStore(_home.Paths);
                var key = keys.Create("https://leaf.example.test");
                keys.Commit(key, NodeId);
                return (_home.Paths.KeyFile, () =>
                {
                    using var opened = keys.Open(key.KeyRef, "https://leaf.example.test");
                    Assert.NotNull(opened);
                });
            default:
                var linkKeys = new FileKeyStore(_home.Paths);
                linkKeys.CreateLinkKey(FileKeyStore.Prefix + "key.p8", "https://leaf.example.test", NodeId).Dispose();
                return (_home.Paths.LinkKeyFile, () =>
                {
                    using var opened = linkKeys.OpenLinkKey(FileKeyStore.Prefix + "key.p8", "https://leaf.example.test");
                    Assert.NotNull(opened);
                });
        }
    }

    /// <summary>
    /// Holds <paramref name="path"/> as <paramref name="hold"/> does, on its own thread, for <paramref name="milliseconds"/>.
    /// Returns once the file is held; join the thread to wait for the release.
    /// </summary>
    private static Thread HoldFor(string path, Hold hold, int milliseconds)
    {
        using var held = new ManualResetEventSlim();
        Exception? failed = null;
        var holder = new Thread(() =>
        {
            try
            {
                using IDisposable handle = hold == Hold.RenameInFlight
                    ? (IDisposable)OpenForDelete(path)
                    : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                held.Set();
                Thread.Sleep(milliseconds);
            }
            catch (Exception error)
            {
                failed = error;
                held.Set();
            }
        }) { IsBackground = true };
        holder.Start();
        held.Wait();
        if (failed is not null) throw new InvalidOperationException("The hold did not start.", failed);
        return holder;
    }

    private const uint Delete = 0x00010000;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;

    /// <summary>What a rename holds of the file it replaces: delete access, every sharing granted.</summary>
    private static SafeFileHandle OpenForDelete(string path)
    {
        var handle = CreateFileW(path, Delete, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"CreateFileW failed ({Marshal.GetLastWin32Error()}).");
        return handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition,
        uint flags, IntPtr template);
}
