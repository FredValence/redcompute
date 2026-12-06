using System.Diagnostics;
using RedCompute.Node.Assets;
using RedCompute.NodeLink.Assets;
using RedCompute.Tests;
using Xunit;
using Walk = RedCompute.Node.Assets.ConfinedFile.LinuxRootWalk;

namespace RedCompute.Node.Tests;

/// <summary>
/// <see cref="ConfinedFile"/> on its own (S8 R6 F3): the trusted base is the node's data folder, and no link is followed
/// at any component below it (<c>assets</c>, the pairing's root, <c>files</c>) or at the file. Folder links are
/// junctions on Windows (no privilege needed) and symbolic links elsewhere. On Linux every case runs both ways the root
/// is reached: <c>openat2</c> (<see cref="Walk.Auto"/> on Linux 5.6+) and the component walk (the fallback); on Windows
/// the walk argument changes nothing.
/// </summary>
public sealed class ConfinedFileTests : IDisposable
{
    private const string NodeId = "node_01JCONFINEDTEST";
    private const string AssetId = "0b9d6c1e-8f3a-4c55-9a51-6f1d2c3b4a59.png";

    private readonly string _top = Path.Combine(Path.GetTempPath(), "leaf-node-confined-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly byte[] _bytes = AssetStoreTests.Png(4096, seed: 3);

    public ConfinedFileTests()
    {
        Directory.CreateDirectory(Files);
        Directory.CreateDirectory(Outside);
        File.WriteAllBytes(FilePath, _bytes);
    }

    public void Dispose()
    {
        // Links first, so the recursive delete never walks into a link's target.
        foreach (var link in Directory.EnumerateFileSystemEntries(_top, "*", SearchOption.AllDirectories)
                     .Where(p => new FileInfo(p).Attributes.HasFlag(FileAttributes.ReparsePoint)).ToList())
        {
            try
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                else File.Delete(link);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        try
        {
            Directory.Delete(_top, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Data => Path.Combine(_top, "data");
    private string Assets => Path.Combine(Data, "assets");
    private string PairingRoot => Path.Combine(Assets, NodeId);
    private string Files => Path.Combine(PairingRoot, "files");
    private string FilePath => Path.Combine(Files, AssetId);
    private string Outside => Path.Combine(_top, "outside");

    private static readonly string[] Below = ["assets", NodeId, "files"];

    private static Walk Way(bool componentWalk) => componentWalk ? Walk.ComponentWalk : Walk.Auto;

    private ConfinedFile Open(Walk walk, string? trustedBase = null) => ConfinedFile.Open(trustedBase ?? Data, Below, AssetId, walk);

    private void AssertRefused(Walk walk, string code = AssetErrors.UnsafePath)
    {
        var refused = Assert.Throws<AssetRefusedException>(() => Open(walk).Dispose());
        Assert.Equal(code, refused.Code);
    }

    private void AssertReads(Walk walk, string? trustedBase = null)
    {
        using var file = Open(walk, trustedBase);
        Assert.Equal(_bytes, file.ReadAll(_bytes.Length));
    }

    /// <summary>Moves <paramref name="folder"/> aside, links its name to an identical copy, runs the check, then puts it back.</summary>
    private void WithLinkedCopy(string folder, string copy, Action check)
    {
        AssetStoreTests.CopyTree(folder, copy);
        Directory.Move(folder, folder + ".aside");
        AssetStoreTests.LinkFolder(folder, copy);
        try
        {
            check();
        }
        finally
        {
            Directory.Delete(folder); // the link, never its target
            Directory.Move(folder + ".aside", folder);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_ordinary_file_reads(bool componentWalk)
    {
        using var file = Open(Way(componentWalk));
        Assert.Equal(_bytes.Length, file.Length);
        Assert.Equal(_bytes, file.ReadAll(_bytes.Length));
        if (OperatingSystem.IsWindows()) Assert.Equal("final-path", file.RootResolution);
        else if (componentWalk) Assert.Equal("walk", file.RootResolution);
    }

    [NonWindowsFact("openat2 is Linux 5.6+")]
    public void On_linux_5_6_or_later_the_root_is_reached_with_openat2()
    {
        if (Environment.OSVersion.Version < new Version(5, 6)) return; // the walk serves older kernels
        using var file = Open(Walk.Auto);
        Assert.Equal("openat2", file.RootResolution);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_at_the_pairing_root_is_refused(bool componentWalk) =>
        WithLinkedCopy(PairingRoot, Path.Combine(Outside, "root-copy"), () => AssertRefused(Way(componentWalk)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_at_the_assets_folder_is_refused(bool componentWalk) =>
        WithLinkedCopy(Assets, Path.Combine(Outside, "assets-copy"), () => AssertRefused(Way(componentWalk)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_at_the_files_folder_is_refused(bool componentWalk) =>
        WithLinkedCopy(Files, Path.Combine(Outside, "files-copy"), () => AssertRefused(Way(componentWalk)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_to_a_copy_inside_the_data_folder_is_refused_too(bool componentWalk) =>
        // Not an escape at all: any link below the base is refused, wherever it points.
        WithLinkedCopy(PairingRoot, Path.Combine(Data, "elsewhere"), () => AssertRefused(Way(componentWalk)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_base_reached_through_a_link_is_trusted(bool componentWalk)
    {
        // The data folder's own place is configuration (a profile on another disk): a link at or above it is followed.
        var linkedBase = Path.Combine(_top, "data-link");
        AssetStoreTests.LinkFolder(linkedBase, Data);
        AssertReads(Way(componentWalk), linkedBase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_component_or_file_is_missing(bool componentWalk)
    {
        File.Delete(FilePath);
        AssertRefused(Way(componentWalk), AssetErrors.Missing);
        Directory.Delete(Files);
        AssertRefused(Way(componentWalk), AssetErrors.Missing);
    }

    [Fact]
    public void A_name_or_component_that_is_not_plain_never_reaches_the_disk()
    {
        Assert.Equal(AssetErrors.IdInvalid, Assert.Throws<AssetRefusedException>(() => ConfinedFile.Open(Data, Below, "../" + AssetId)).Code);
        Assert.Throws<ArgumentException>(() => ConfinedFile.Open(Data, ["assets", "..", "files"], AssetId));
        Assert.Throws<ArgumentException>(() => ConfinedFile.Open(Data, ["assets/" + NodeId, "files"], AssetId));
        Assert.Throws<ArgumentException>(() => ConfinedFile.Open(Data, [], AssetId));
    }

    [NonWindowsFact("symbolic links and hard links without privilege")]
    public void Off_windows_a_symlinked_or_hard_linked_file_is_refused_both_ways()
    {
        var decoy = Path.Combine(Outside, AssetId);
        File.WriteAllBytes(decoy, _bytes);
        File.Move(FilePath, FilePath + ".aside");

        File.CreateSymbolicLink(FilePath, decoy);
        AssertRefused(Walk.Auto);
        AssertRefused(Walk.ComponentWalk);
        File.Delete(FilePath);

        using (var ln = Process.Start("ln", [decoy, FilePath]))
        {
            ln.WaitForExit(5000);
            Assert.Equal(0, ln.ExitCode);
        }
        AssertRefused(Walk.Auto);
        AssertRefused(Walk.ComponentWalk);
        File.Delete(FilePath);

        File.Move(FilePath + ".aside", FilePath);
        AssertReads(Walk.Auto);
        AssertReads(Walk.ComponentWalk);
    }

    [WindowsFact("junctions and hard links are the Windows link kinds a user can make without privileges")]
    public void On_windows_a_junction_or_hard_link_at_the_file_is_refused()
    {
        var decoy = Path.Combine(Outside, AssetId);
        File.WriteAllBytes(decoy, _bytes);
        File.Move(FilePath, FilePath + ".aside");

        AssetStoreTests.Mklink("/J", FilePath, Outside);
        AssertRefused(Walk.Auto);
        Directory.Delete(FilePath);

        AssetStoreTests.Mklink("/H", FilePath, decoy);
        AssertRefused(Walk.Auto);
        File.Delete(FilePath);

        File.Move(FilePath + ".aside", FilePath);
        AssertReads(Walk.Auto);
    }

    // ================================================================= ConfinedFolder (the store's writes)

    private ConfinedFolder Folder() => ConfinedFolder.Open(Data, Below);

    [Fact]
    public void A_folder_creates_replaces_and_deletes_only_plain_names_inside_it()
    {
        using (var folder = Folder())
        {
            using (var created = folder.CreateNew(AssetId + ".2.tmp")) created.Write([1, 2, 3]);
            // Never opens an existing name.
            var again = Assert.ThrowsAny<Exception>(() => folder.CreateNew(AssetId + ".2.tmp").Dispose());
            Assert.True(again is IOException || again is AssetRefusedException { Code: AssetErrors.WriteFailed }, again.ToString());
            folder.Replace(AssetId + ".2.tmp", AssetId);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(FilePath));
            Assert.False(File.Exists(FilePath + ".2.tmp"));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));

            foreach (var bad in new[] { "../" + AssetId, "..", "a/b", "a\b", "" })
            {
                Assert.Equal(AssetErrors.IdInvalid, Assert.Throws<AssetRefusedException>(() => folder.CreateNew(bad).Dispose()).Code);
                Assert.Equal(AssetErrors.IdInvalid, Assert.Throws<AssetRefusedException>(() => folder.Replace(AssetId, bad)).Code);
                Assert.Equal(AssetErrors.IdInvalid, Assert.Throws<AssetRefusedException>(() => folder.Delete(bad)).Code);
            }

            Assert.True(folder.Delete(AssetId));
            Assert.False(File.Exists(FilePath));
            Assert.True(folder.Delete(AssetId)); // already gone is gone
        }
    }

    [Theory]
    [InlineData("assets")]
    [InlineData("root")]
    [InlineData("files")]
    public void A_folder_behind_a_link_is_refused(string where)
    {
        var folder = where switch { "assets" => Assets, "root" => PairingRoot, _ => Files };
        WithLinkedCopy(folder, Path.Combine(Outside, where + "-copy"), () =>
            Assert.Equal(AssetErrors.UnsafePath, Assert.Throws<AssetRefusedException>(() => Folder().Dispose()).Code));
    }

    [Fact]
    public void Deleting_a_link_in_the_folder_removes_the_link_never_its_target()
    {
        var decoyFolder = Path.Combine(Outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        var decoy = Path.Combine(decoyFolder, "keep.bin");
        File.WriteAllBytes(decoy, [7, 7, 7]);
        var link = Path.Combine(Files, "linked.tmp");
        AssetStoreTests.LinkFolder(link, decoyFolder);

        using var folder = Folder();
        Assert.True(folder.Delete("linked.tmp"));
        Assert.False(Directory.Exists(link));
        Assert.Equal([7, 7, 7], File.ReadAllBytes(decoy));

        // A real folder of that name is not a file of the store: left alone.
        Directory.CreateDirectory(link);
        Assert.False(folder.Delete("linked.tmp"));
        Assert.True(Directory.Exists(link));
    }

    [WindowsFact("the held root is opened without FILE_SHARE_DELETE")]
    public void On_windows_the_held_folder_and_its_parents_cannot_be_moved_aside_while_a_write_holds_it()
    {
        using (var folder = Folder())
        {
            foreach (var held in new[] { Files, PairingRoot, Assets })
            {
                Assert.ThrowsAny<IOException>(() => Directory.Move(held, held + ".aside"));
                Assert.True(Directory.Exists(held));
            }
        }
        // Released: the owner can move it again.
        Directory.Move(Files, Files + ".aside");
        Directory.Move(Files + ".aside", Files);
    }

    [Fact]
    public void A_held_file_hashes_its_own_bytes()
    {
        using var file = Open(Walk.Auto);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(_bytes)), file.ComputeSha256());
        var head = new byte[16];
        Assert.Equal(16, file.ReadAt(head, 100));
        Assert.Equal(_bytes.AsSpan(100, 16).ToArray(), head);
    }
}
