using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Storage;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>The one enrolled fixture: what the owner's machine recorded when it copied the bytes in.</summary>
public sealed record AssetFixture(string AssetId, long Size, string Sha256, DateTime LastWriteUtc, long Generation, DateTimeOffset EnrolledAt);

/// <summary>
/// <c>&lt;asset root&gt;/fixture.json</c>: the owner's machine-side opt-in and the enrolled fixture of one pairing.
/// <see cref="LastGeneration"/> survives a removal, so a fixture enrolled again never reuses a generation.
/// </summary>
public sealed record AssetFixtureState
{
    public int Version { get; init; } = 1;
    public required string NodeId { get; init; }
    public bool OptIn { get; init; }
    public DateTimeOffset? OptInChangedAt { get; init; }
    public long LastGeneration { get; init; }
    public AssetFixture? Fixture { get; init; }

    /// <summary>Reads are possible only with both: the owner's opt-in and an enrolled fixture.</summary>
    [JsonIgnore]
    public bool Readable => OptIn && Fixture is not null;
}

/// <summary>
/// The lab pilot's asset store on the node (S8 R1). Only the owner's local CLI writes it (<c>leaf-node lab asset-fixture</c>);
/// nothing on the link writes. Each pairing has its own private root, <c>&lt;data&gt;/assets/&lt;node id&gt;</c>: owner-only
/// ACL on Windows (inheritance cut, only the current user), 0700 on Linux, with the bytes under <c>files</c> and the
/// state in <c>fixture.json</c>. The read path loads the state from disk on every read, so a removal or a disable
/// takes effect at the next read; the agent also resets reads in flight when the CLI tells it.
/// </summary>
public sealed class AssetFixtureStore(NodePaths paths, TimeProvider? time = null)
{
    public const string StateFileName = "fixture.json";
    public const string FilesFolderName = "files";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Root(string nodeId) => paths.AssetRoot(CheckedNodeId(nodeId));
    public string FilesFolder(string nodeId) => Path.Combine(Root(nodeId), FilesFolderName);
    public string StateFile(string nodeId) => Path.Combine(Root(nodeId), StateFileName);

    /// <summary>
    /// Opens a file of <paramref name="nodeId"/>'s <c>files</c> folder by handle, confined below the node's data folder
    /// (<see cref="ConfinedFile"/>: no link followed at <c>assets</c>, the pairing's root, <c>files</c> or the file).
    /// </summary>
    public ConfinedFile OpenConfined(string nodeId, string assetId) =>
        ConfinedFile.Open(paths.Data, [NodePaths.AssetsFolderName, CheckedNodeId(nodeId), FilesFolderName], assetId);

    /// <summary>The state of <paramref name="nodeId"/>'s root; no opt-in and no fixture when there is none. Throws when it is unreadable.</summary>
    public AssetFixtureState Load(string nodeId)
    {
        var file = StateFile(nodeId);
        if (!File.Exists(file)) return new AssetFixtureState { NodeId = nodeId };
        var state = JsonSerializer.Deserialize<AssetFixtureState>(File.ReadAllText(file), Json)
                    ?? throw new InvalidDataException($"{file} is empty.");
        if (state.NodeId != nodeId) throw new InvalidDataException($"{file} belongs to {state.NodeId}.");
        return state;
    }

    /// <summary>True only while the owner opted in and a fixture is enrolled; any doubt (unreadable state) is false.</summary>
    public bool IsReadable(string nodeId)
    {
        try
        {
            return Load(nodeId).Readable;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                                          or NodeCommandException)
        {
            return false;
        }
    }

    /// <summary>
    /// Enrolls exactly one ordinary PNG of at most <see cref="AssetReadGrant.MaxPilotBytes"/> under a fresh fixture id
    /// (<see cref="AssetIds.IsFixtureId"/>), and opts in: the bytes are copied in atomically (a flushed temporary renamed
    /// over the name), read back through the confined open and hashed, then the state records id, size, SHA-256, the
    /// source's last-write UTC and the next generation. Refused while a fixture is enrolled.
    /// </summary>
    public AssetFixture Add(string nodeId, string source, string assetId)
    {
        if (!AssetIds.IsFixtureId(assetId))
            throw new NodeCommandException("asset_id_invalid",
                $"'{assetId}' is not a fresh PNG asset id: letters, digits, '.', '_' and '-', ending .png, not stable-.", NodeExitCodes.Usage);
        var state = Load(nodeId);
        if (state.Fixture is { } enrolled)
            throw new NodeCommandException("fixture_enrolled",
                $"'{enrolled.AssetId}' is already enrolled. The pilot holds one fixture: remove it first.", NodeExitCodes.Refused);

        var (bytes, lastWrite) = ReadSource(source);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));

        EnsurePrivateRoot(nodeId);
        var target = Path.Combine(FilesFolder(nodeId), assetId);
        DurableFile.WriteAllBytes(target, bytes, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetLastWriteTimeUtc(target, lastWrite);
        try
        {
            using var copy = OpenConfined(nodeId, assetId);
            if (copy.Length != bytes.Length || Convert.ToHexStringLower(SHA256.HashData(copy.ReadAll(bytes.Length))) != sha)
                throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, "The copy differs from the source.");
        }
        catch (AssetRefusedException error)
        {
            TryDelete(target);
            throw new NodeCommandException("fixture_copy_failed", $"The copied fixture did not verify: {error.Message}", NodeExitCodes.Failed);
        }

        var now = _time.GetUtcNow();
        var fixture = new AssetFixture(assetId, bytes.Length, sha, lastWrite, state.LastGeneration + 1, now);
        Save(state with { OptIn = true, OptInChangedAt = state.OptIn ? state.OptInChangedAt : now, LastGeneration = fixture.Generation, Fixture = fixture });
        return fixture;
    }

    /// <summary>
    /// Removes the fixture from the state (a read loads the state, so it is refused from then on). Its file goes next
    /// (<see cref="DeleteFile"/>), once the agent has ended a read that may hold it. Returns the removed fixture, or null
    /// when none was enrolled.
    /// </summary>
    public AssetFixture? Remove(string nodeId)
    {
        var state = Load(nodeId);
        if (state.Fixture is not { } fixture) return null;
        Save(state with { Fixture = null });
        return fixture;
    }

    /// <summary>Deletes a removed fixture's bytes; false when the file is still there.</summary>
    public bool DeleteFile(string nodeId, string assetId)
    {
        if (!AssetIds.IsAssetId(assetId)) return false;
        var path = Path.Combine(FilesFolder(nodeId), assetId);
        TryDelete(path);
        return !File.Exists(path);
    }

    /// <summary>Turns the owner's opt-in on or off; off refuses every read at once and keeps the fixture enrolled.</summary>
    public AssetFixtureState SetOptIn(string nodeId, bool optIn)
    {
        var state = Load(nodeId);
        if (state.OptIn == optIn) return state;
        if (optIn) EnsurePrivateRoot(nodeId);
        var changed = state with { OptIn = optIn, OptInChangedAt = _time.GetUtcNow() };
        Save(changed);
        return changed;
    }

    private void Save(AssetFixtureState state)
    {
        EnsurePrivateRoot(state.NodeId);
        DurableFile.WriteAllText(StateFile(state.NodeId), JsonSerializer.Serialize(state, Json), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static (byte[] Bytes, DateTime LastWriteUtc) ReadSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(Path.GetFullPath(source)))
            throw new NodeCommandException("usage", "Name the PNG to enroll.", NodeExitCodes.Usage);
        var info = new FileInfo(Path.GetFullPath(source));
        if (!info.Exists) throw new NodeCommandException("fixture_source_missing", $"{info.FullName} does not exist.");
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new NodeCommandException("fixture_source_link", $"{info.FullName} is a link; name the file itself.");
        using var handle = File.OpenHandle(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = RandomAccess.GetLength(handle);
        if (length > AssetReadGrant.MaxPilotBytes)
            throw new NodeCommandException("fixture_too_large", $"The pilot fixture is at most {AssetReadGrant.MaxPilotBytes} bytes; this one has {length}.");
        var buffer = new byte[AssetReadGrant.MaxPilotBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(handle, buffer.AsSpan(total), total);
            if (read == 0) break;
            total += read;
        }
        if (total > AssetReadGrant.MaxPilotBytes)
            throw new NodeCommandException("fixture_too_large", $"The pilot fixture is at most {AssetReadGrant.MaxPilotBytes} bytes.");
        var bytes = buffer.AsSpan(0, total).ToArray();
        if (bytes.Length < PngSignature.Length + 25 || !bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature)
            || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new NodeCommandException("fixture_not_png", $"{info.FullName} is not a PNG image.");
        return (bytes, File.GetLastWriteTimeUtc(handle));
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

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
