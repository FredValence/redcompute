using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Storage;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>
/// One file this Leaf keeps here: the location generation it was written at, its size and SHA-256, and the block size
/// and block-list root it was written with (<see cref="RedCompute.NodeLink.Assets.AssetBlocks"/>; the list itself is not
/// kept yet, large-media M2).
/// </summary>
public sealed record StoredAsset(long Generation, long Size, string Sha256, DateTimeOffset WrittenAt, long? BlockSize = null,
    string? BlockListRoot = null);

/// <summary>
/// <c>&lt;asset root&gt;/store.json</c> (version 2): the owner's machine-side permission for one pairing's Leaf to keep files
/// here, the quota it gave, and the manifest of what is stored. Only the owner's local CLI turns it on or off or changes
/// the quota; the agent records each write and delete the server made under a grant.
/// </summary>
public sealed record AssetStoreState
{
    public int Version { get; init; } = 2;
    public required string NodeId { get; init; }
    public bool Enabled { get; init; }
    public long QuotaBytes { get; init; }
    public DateTimeOffset? ChangedAt { get; init; }
    public Dictionary<string, StoredAsset> Assets { get; init; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    public long UsedBytes => Assets.Values.Sum(asset => asset.Size);
}

/// <summary>What a node reports of its store: the quota, the bytes and files kept, and the free space of the root's volume.</summary>
public sealed record AssetStoreFigures(long QuotaBytes, long UsedBytes, long FreeBytes, long TotalBytes, int Files);

/// <summary>
/// The node's store of one pairing's Leaf files (S8 product surface, replacing the R1 lab fixture). Each pairing has its
/// own private root, <c>&lt;data&gt;/assets/&lt;node id&gt;</c>: owner-only ACL on Windows (inheritance cut, only the current
/// user), 0700 on Linux, with the bytes under <c>files</c> and the state in <c>store.json</c>. Reads and writes go through
/// <see cref="ConfinedFile"/> and <see cref="ConfinedFolder"/> (no link followed below the node's data folder). Every
/// read-modify-write of the state holds <c>store.lock</c> exclusively, so the owner's CLI and the agent never lose each
/// other's change. Turning the store off refuses every operation and deletes nothing.
/// </summary>
public sealed class AssetStore(NodePaths paths, TimeProvider? time = null)
{
    public const string StateFileName = "store.json";
    public const string LockFileName = "store.lock";
    public const string FilesFolderName = "files";

    /// <summary>The share of the root volume's total size a write must leave free, whatever the quota (design B9: 2%).</summary>
    public const double VolumeFloor = 0.02;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Root(string nodeId) => paths.AssetRoot(CheckedNodeId(nodeId));
    public string FilesFolder(string nodeId) => Path.Combine(Root(nodeId), FilesFolderName);
    public string StateFile(string nodeId) => Path.Combine(Root(nodeId), StateFileName);

    /// <summary>Tests only: the volume's free and total bytes (default: the volume that holds the root).</summary>
    internal Func<string, (long Free, long Total)>? VolumeOverride { get; init; }

    /// <summary>The folder names of a pairing's <c>files</c> folder below the node's data folder.</summary>
    private static string[] Below(string nodeId) => [NodePaths.AssetsFolderName, CheckedNodeId(nodeId), FilesFolderName];

    /// <summary>Opens a stored file by handle, confined below the node's data folder (<see cref="ConfinedFile"/>).</summary>
    public ConfinedFile OpenConfined(string nodeId, string assetId) => ConfinedFile.Open(paths.Data, Below(nodeId), assetId);

    /// <summary>The pairing's <c>files</c> folder, held for writes (<see cref="ConfinedFolder"/>).</summary>
    public ConfinedFolder OpenFolder(string nodeId) => ConfinedFolder.Open(paths.Data, Below(nodeId));

    /// <summary>
    /// The state of <paramref name="nodeId"/>'s root; off and empty when there is none. Throws when it is unreadable. The
    /// CLI and the agent both replace it (under <c>store.lock</c>) and read it (mostly without): a read that meets the
    /// other's replace in flight, or a scanner, is waited out (<see cref="TransientFileLocks"/>).
    /// </summary>
    public AssetStoreState Load(string nodeId)
    {
        var file = StateFile(nodeId);
        if (!File.Exists(file)) return new AssetStoreState { NodeId = nodeId };
        var text = TransientFileLocks.Retry(() => File.ReadAllText(file), TransientFileLocks.SmallFile);
        var state = JsonSerializer.Deserialize<AssetStoreState>(text, Json)
                    ?? throw new InvalidDataException($"{file} is empty.");
        if (state.Version != 2) throw new InvalidDataException($"{file} is version {state.Version}, not 2.");
        if (state.NodeId != nodeId) throw new InvalidDataException($"{file} belongs to {state.NodeId}.");
        return state with { Assets = new Dictionary<string, StoredAsset>(state.Assets ?? [], StringComparer.Ordinal) };
    }

    /// <summary>True only while the owner allowed this Leaf's files here; any doubt (unreadable state) is false.</summary>
    public bool IsEnabled(string nodeId)
    {
        try
        {
            return Load(nodeId).Enabled;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                                          or NodeCommandException)
        {
            return false;
        }
    }

    /// <summary>
    /// The owner allows this Leaf's files here, up to <paramref name="quotaBytes"/> (default: a quarter of the root
    /// volume's free space, or the quota it had before). Creates the private root. Enabling again changes only the quota, when one
    /// is given.
    /// </summary>
    public AssetStoreState Enable(string nodeId, long? quotaBytes)
    {
        if (quotaBytes is <= 0) throw new NodeCommandException("usage", "The quota must be more than 0 bytes.", NodeExitCodes.Usage);
        EnsurePrivateRoot(nodeId);
        return Update(nodeId, state =>
        {
            var quota = quotaBytes ?? (state.QuotaBytes > 0 ? state.QuotaBytes : Volume(nodeId).Free / 4);
            return state with { Enabled = true, QuotaBytes = quota, ChangedAt = state.Enabled ? state.ChangedAt : _time.GetUtcNow() };
        });
    }

    /// <summary>The owner turns the store off: every operation is refused from now on; no file is deleted.</summary>
    public AssetStoreState Disable(string nodeId)
    {
        if (!File.Exists(StateFile(nodeId))) return new AssetStoreState { NodeId = nodeId };
        return Update(nodeId, state => state.Enabled ? state with { Enabled = false, ChangedAt = _time.GetUtcNow() } : state);
    }

    /// <summary>The figures the node reports; zeros (and the volume's space) when the store is off or unreadable.</summary>
    public AssetStoreFigures Figures(string nodeId)
    {
        var (free, total) = Volume(nodeId);
        try
        {
            var state = Load(nodeId);
            return new AssetStoreFigures(state.Enabled ? state.QuotaBytes : 0, state.UsedBytes, free, total, state.Assets.Count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new AssetStoreFigures(0, 0, free, total, 0);
        }
    }

    /// <summary>
    /// Null when <paramref name="size"/> more bytes fit (replacing <paramref name="replacing"/> bytes and with
    /// <paramref name="pending"/> bytes of other writes in flight), else why not.
    /// </summary>
    public string? SpaceProblem(string nodeId, AssetStoreState state, long size, long replacing, long pending)
    {
        if (state.UsedBytes - replacing + pending + size > state.QuotaBytes)
            return $"The {size} bytes would cross this Leaf's quota of {state.QuotaBytes} bytes ({state.UsedBytes} used).";
        var (free, total) = Volume(nodeId);
        if (total > 0 && free - pending - size < (long)(total * VolumeFloor))
            return $"The {size} bytes would leave less than {VolumeFloor:P0} of the volume free.";
        return null;
    }

    /// <summary>
    /// Records a published write: the entry for <paramref name="assetId"/> becomes <paramref name="asset"/>. Refused
    /// (<see cref="AssetErrors.GenerationStale"/>) when a newer generation was recorded meanwhile.
    /// </summary>
    public void RecordWrite(string nodeId, string assetId, StoredAsset asset)
    {
        Update(nodeId, state =>
        {
            if (!state.Enabled) throw new AssetRefusedException(AssetErrors.Withdrawn, "The node's owner turned the store off during the write.");
            if (state.Assets.TryGetValue(assetId, out var stored) && stored.Generation > asset.Generation)
                throw new AssetRefusedException(AssetErrors.GenerationStale, $"Generation {stored.Generation} was stored meanwhile.");
            var assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal) { [assetId] = asset };
            return state with { Assets = assets };
        });
    }

    /// <summary>
    /// The stored id that equals <paramref name="assetId"/> ignoring case but is not it, or null. On a case-insensitive
    /// folder (Windows, a casefolded or mounted Linux volume) the two would be one file, so the manifest never takes a
    /// second one: a write of such an id is refused (<see cref="AssetErrors.IdConflict"/>).
    /// </summary>
    public static string? CaseAlias(AssetStoreState state, string assetId) =>
        state.Assets.Keys.FirstOrDefault(id => !string.Equals(id, assetId, StringComparison.Ordinal)
                                               && string.Equals(id, assetId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deletes <paramref name="assetId"/> when the store holds exactly <paramref name="generation"/> of it: the file, then
    /// the entry. False when it holds another generation or none (nothing changes). A manifest from before
    /// <see cref="CaseAlias"/> was enforced may hold two ids that differ only in case: then only the entry goes, and the
    /// file stays, since it may be the other entry's bytes (that entry still counts it; its own delete removes it).
    /// </summary>
    public bool Delete(string nodeId, string assetId, long generation)
    {
        var deleted = false;
        Update(nodeId, state =>
        {
            if (!state.Assets.TryGetValue(assetId, out var stored) || stored.Generation != generation) return state;
            if (CaseAlias(state, assetId) is null)
                using (var folder = OpenFolder(nodeId))
                    if (!folder.Delete(assetId))
                        throw new AssetRefusedException(AssetErrors.WriteFailed, "The file could not be deleted.");
            deleted = true;
            var assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal);
            assets.Remove(assetId);
            return state with { Assets = assets };
        });
        return deleted;
    }

    /// <summary>One read-modify-write of the state under <c>store.lock</c> (exclusive across processes, waited for up to 10 s).</summary>
    public AssetStoreState Update(string nodeId, Func<AssetStoreState, AssetStoreState> change)
    {
        var root = Root(nodeId);
        if (!Directory.Exists(root)) throw new AssetRefusedException(AssetErrors.Disabled, "This Leaf's store was never turned on here.");
        using var held = Lock(Path.Combine(root, LockFileName));
        var state = Load(nodeId);
        var next = change(state);
        if (!ReferenceEquals(next, state)) Save(next);
        return next;
    }

    private static FileStream Lock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(100);
            }
        }
    }

    private void Save(AssetStoreState state)
    {
        EnsurePrivateRoot(state.NodeId);
        DurableFile.WriteAllText(StateFile(state.NodeId), JsonSerializer.Serialize(state, Json), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Free and total bytes of the volume that holds the pairing's root (the longest mount point containing it).</summary>
    public (long Free, long Total) Volume(string nodeId)
    {
        var root = Path.GetFullPath(Root(nodeId));
        if (VolumeOverride is { } fake) return fake(root);
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && root.StartsWith(d.RootDirectory.FullName, comparison))
                .OrderByDescending(d => d.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return drive is null ? (0, 0) : (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Creates the pairing's root and its <c>files</c> folder, owner-only: on Windows a protected DACL that grants only
    /// the current user (inherited by everything inside), on Linux mode 0700. A root that is a link is refused.
    /// </summary>
    private void EnsurePrivateRoot(string nodeId)
    {
        var root = Root(nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        foreach (var folder in new[] { root, FilesFolder(nodeId) })
        {
            var existing = new DirectoryInfo(folder);
            if (existing.Exists && (existing.LinkTarget is not null || (existing.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new NodeCommandException("asset_root_link", $"{folder} is a link; the asset root must be a plain folder.", NodeExitCodes.Refused);
            if (OperatingSystem.IsWindows())
            {
                if (folder == root)
                {
                    var security = OwnerOnly();
                    if (existing.Exists) existing.SetAccessControl(security);
                    else existing.Create(security);
                }
                else
                {
                    Directory.CreateDirectory(folder); // inherits the root's owner-only DACL
                }
            }
            else
            {
                const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(folder, Private);
                File.SetUnixFileMode(folder, Private);
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static DirectorySecurity OwnerOnly()
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current Windows user.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static string CheckedNodeId(string nodeId) =>
        nodeId is { Length: > 0 and <= 128 } && nodeId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? nodeId
            : throw new NodeCommandException("bad_state", "The pairing's node id cannot name an asset root.", NodeExitCodes.Configuration);
}
