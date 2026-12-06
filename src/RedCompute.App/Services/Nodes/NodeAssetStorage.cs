using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Storage;

namespace RedCompute.App.Services.Nodes;

/// <summary>Whether node storage is on, the Leaf install id grants bind to, and when it last changed.</summary>
public sealed record NodeAssetStorageState(bool Enabled, string? LeafInstallId, DateTimeOffset? ChangedAt)
{
    public static readonly NodeAssetStorageState Off = new(false, null, null);

    /// <summary>On, with an install id a grant can carry (32 lower-case hex, the kernel's <c>Guid.ToString("N")</c>).</summary>
    [JsonIgnore]
    public bool Armed => Enabled && NodeAssetStorage.IsInstallId(LeafInstallId);
}

/// <summary>
/// RedCompute's half of the owner's one switch, "Keep some files on other machines" (S8 product surface; replaces the R2
/// lab gate <c>NodeAssetReadPilot</c>). Only the kernel sets it (<c>PUT /nodes/internal/asset-storage</c>); it persists in
/// <see cref="ComputeStorage.NodeAssetStorage"/>, written atomically, and is read once at startup (a missing or unreadable
/// file is off). While it is armed NodeHub offers <c>asset.store.v1</c> and the asset routes run; otherwise they refuse
/// <c>asset_storage_off</c> and no link negotiates the feature.
/// </summary>
public sealed class NodeAssetStorage
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private NodeAssetStorageState _current;

    private NodeAssetStorage(string file, Action<string> log, TimeProvider time, NodeAssetStorageState current)
    {
        _file = file;
        _log = log;
        _time = time;
        _current = current;
    }

    /// <summary>Reads <paramref name="file"/>: off when it is missing; off, with a log line, when it is unreadable.</summary>
    public static NodeAssetStorage Load(string file, Action<string> log, TimeProvider? time = null)
    {
        var state = NodeAssetStorageState.Off;
        try
        {
            if (File.Exists(file))
                state = JsonSerializer.Deserialize<NodeAssetStorageState>(File.ReadAllText(file), Json) ?? NodeAssetStorageState.Off;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"[NodeStorage] {Path.GetFileName(file)} is unreadable ({error.GetType().Name}): node storage stays off until the kernel sets it.");
            state = NodeAssetStorageState.Off;
        }
        if (state.Enabled && !IsInstallId(state.LeafInstallId)) state = NodeAssetStorageState.Off;
        return new NodeAssetStorage(file, log, time ?? TimeProvider.System, state);
    }

    public NodeAssetStorageState Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    public bool Armed => Current.Armed;

    /// <summary>
    /// Sets the state and writes it before it takes effect. Returns it and whether <c>enabled</c> changed (the caller then
    /// renegotiates the links). Off clears the install id. Throws <see cref="IOException"/> when the file cannot be written
    /// (nothing changes then).
    /// </summary>
    public (NodeAssetStorageState State, bool EnabledChanged) Set(bool enabled, string? leafInstallId)
    {
        if (enabled && !IsInstallId(leafInstallId)) throw new ArgumentException("An install id is 32 lower-case hex digits.", nameof(leafInstallId));
        lock (_gate)
        {
            var next = enabled ? new NodeAssetStorageState(true, leafInstallId, _current.ChangedAt) : new NodeAssetStorageState(false, null, _current.ChangedAt);
            if (next.Enabled == _current.Enabled && next.LeafInstallId == _current.LeafInstallId && File.Exists(_file)) return (_current, false);
            next = next with { ChangedAt = _time.GetUtcNow() };
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            DurableFile.WriteAllText(_file, JsonSerializer.Serialize(next, Json));
            var changed = next.Enabled != _current.Enabled;
            _current = next;
            _log($"[NodeStorage] node storage {(next.Enabled ? "on" : "off")}");
            return (next, changed);
        }
    }

    public static bool IsInstallId(string? value) =>
        value is { Length: 32 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
