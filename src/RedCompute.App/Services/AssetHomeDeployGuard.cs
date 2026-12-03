using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using RedBamboo.AppHost.Auth;

namespace RedCompute.App.Services;

/// <summary>Why a staged RedLeaf deployment is refused: a stable <see cref="Code"/> and a sentence for the person.</summary>
public sealed record AssetHomeDeployRefusal(string Code, string Message)
{
    /// <summary>RedLeaf keeps an asset on a paired node and the staged build does not know node homes.</summary>
    public const string IncompatibleBuild = "asset_home_incompatible_build";

    /// <summary>The staged build does not know node homes, RedLeaf could not say, and its downgrade fence is present.</summary>
    public const string CheckUnavailable = "asset_home_check_unavailable";
}

/// <summary>A deployment the guard refused after admission (before the desktop handoff). Carries the refusal's code.</summary>
public sealed class AssetHomeDeployRefusedException(AssetHomeDeployRefusal refusal) : InvalidOperationException(refusal.Message)
{
    public AssetHomeDeployRefusal Refusal { get; } = refusal;
}

/// <summary>RedLeaf's answer to <c>GET api/system/assets/node-homes</c>, or why there is none.</summary>
public sealed record NodeHomesAnswer(int Count, IReadOnlyList<string> AssetIds, string? Unavailable)
{
    public bool Known => Unavailable is null;

    public static NodeHomesAnswer Of(int count, IReadOnlyList<string> assetIds) => new(count, assetIds, null);

    public static NodeHomesAnswer Failed(string reason) => new(0, [], reason);
}

/// <summary>
/// S8 prerequisite: a staged RedLeaf build that does not know node asset homes (an <c>AssetLocations</c> row with a NodeId) is
/// never deployed while such a row exists, since a kernel built before that work ignores the node and loses the asset. Every
/// development deploy of RedLeaf is admitted by <see cref="MaintenanceDeploymentCoordinator"/>, which this process keeps running
/// across a RedLeaf stage, so an older RedLeaf checkout (whose own scripts carry no guard) cannot get past it through that path.
/// <list type="number">
/// <item>The stage's <c>leaf-compat.json</c> (beside RedLeaf.exe) is schema 1 and lists exactly <c>asset-home-node.v1</c>: proceed,
/// without asking RedLeaf. Missing, unreadable, malformed or another schema: the build is treated as not knowing node homes.</item>
/// <item>Otherwise RedLeaf's rows decide (<c>GET api/system/assets/node-homes</c> as RedCompute's system badge): any node home
/// refuses <see cref="AssetHomeDeployRefusal.IncompatibleBuild"/>, none proceeds (a verified handback allows the downgrade).</item>
/// <item>When RedLeaf cannot answer (down, 404 from an older kernel, 503, malformed): the kernel's downgrade fence
/// (<c>%LOCALAPPDATA%\RedLeaf\update\asset-home-fence.json</c> or its <c>.bak</c>, present even unreadable) refuses
/// <see cref="AssetHomeDeployRefusal.CheckUnavailable"/>; no fence proceeds, and the log says the rows could not be asked.</item>
/// </list>
/// There is deliberately no switch that turns this off.
/// </summary>
public sealed class AssetHomeDeployGuard
{
    public const string MarkerFileName = "leaf-compat.json";
    public const string NodeHomesCapability = "asset-home-node.v1";
    public const string FenceFileName = "asset-home-fence.json";
    internal const string NodeHomesRoute = "api/system/assets/node-homes";
    private const int MarkerMaxBytes = 64 * 1024;

    private readonly Func<string, bool> _stageIsCompatible;
    private readonly Func<CancellationToken, Task<NodeHomesAnswer>> _readNodeHomes;
    private readonly Func<bool> _fencePresent;
    private readonly Action<string> _log;

    public AssetHomeDeployGuard(
        Func<string, bool> stageIsCompatible,
        Func<CancellationToken, Task<NodeHomesAnswer>> readNodeHomes,
        Func<bool> fencePresent,
        Action<string> log)
    {
        _stageIsCompatible = stageIsCompatible;
        _readNodeHomes = readNodeHomes;
        _fencePresent = fencePresent;
        _log = log;
    }

    /// <summary>This machine's: the stage marker on disk, RedLeaf at <paramref name="redLeafBaseUrl"/>, the development fence.</summary>
    public static AssetHomeDeployGuard ForMachine(string redLeafBaseUrl, JwtService jwtService, Action<string> log)
    {
        var http = new HttpClient(new BadgeBearerHandler(
            () => jwtService.GenerateAccessToken("system", "system@redsuite", "System", ["admin"])))
        {
            BaseAddress = new Uri(redLeafBaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        var updateDirectory = DevelopmentUpdateDirectory();
        return new(StageIsCompatible, ct => ReadNodeHomesAsync(http, ct), () => FencePresent(updateDirectory), log);
    }

    /// <summary>
    /// Null to proceed, else why the staged RedLeaf build in <paramref name="leafStageDirectory"/> must not replace the kernel.
    /// Never throws for a RedLeaf or file-system failure: those fall back to the fence.
    /// </summary>
    public async Task<AssetHomeDeployRefusal?> CheckAsync(string leafStageDirectory, CancellationToken ct)
    {
        bool compatible;
        try { compatible = _stageIsCompatible(leafStageDirectory); }
        catch (Exception ex) when (ex is not OperationCanceledException) { compatible = false; }
        if (compatible) return null;

        NodeHomesAnswer answer;
        try { answer = await _readNodeHomes(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { answer = NodeHomesAnswer.Failed(ex.GetType().Name); }

        if (answer.Known)
        {
            if (answer.Count <= 0) return null;
            var named = answer.AssetIds.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            var which = named is null ? $"{answer.Count} asset(s)" : answer.Count > 1
                ? $"asset {Shown(named)} and {answer.Count - 1} more"
                : $"asset {Shown(named)}";
            return new(AssetHomeDeployRefusal.IncompatibleBuild,
                $"RedLeaf keeps {which} on a paired node, and the staged RedLeaf build does not carry {MarkerFileName} with "
                + $"{NodeHomesCapability}, so it would lose them. Hand every asset back to this machine first, or stage a build "
                + $"that carries {MarkerFileName}.");
        }

        bool fence;
        try { fence = _fencePresent(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { fence = true; }
        if (fence)
            return new(AssetHomeDeployRefusal.CheckUnavailable,
                $"The staged RedLeaf build does not carry {MarkerFileName} with {NodeHomesCapability}, RedLeaf could not say whether "
                + $"an asset is kept on a paired node ({answer.Unavailable}), and its asset-home fence "
                + $"(%LOCALAPPDATA%\\RedLeaf\\update\\{FenceFileName}) is present. Start RedLeaf and hand every asset back, or "
                + $"stage a build that carries {MarkerFileName}.");

        _log($"[Maintenance] The staged RedLeaf build does not carry {MarkerFileName}; RedLeaf's asset homes could not be asked "
            + $"({answer.Unavailable}) and no asset-home fence is present, so the deployment proceeds.");
        return null;
    }

    /// <summary>
    /// <c>&lt;stage&gt;/leaf-compat.json</c> parses as <c>{"schemaVersion":1,"capabilities":[...]}</c> and the capabilities hold
    /// exactly the string <see cref="NodeHomesCapability"/>. Anything else (missing, unreadable, too large, malformed, another
    /// schema) is false.
    /// </summary>
    public static bool StageIsCompatible(string leafStageDirectory)
    {
        try
        {
            var path = Path.Combine(leafStageDirectory, MarkerFileName);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MarkerMaxBytes) return false;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("schemaVersion", out var schema)
                && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) && version == 1
                && root.TryGetProperty("capabilities", out var capabilities)
                && capabilities.ValueKind == JsonValueKind.Array
                && capabilities.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String
                    && string.Equals(item.GetString(), NodeHomesCapability, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The update directory a development RedLeaf kernel on this machine uses: no release layout, so its release state root is
    /// the anchor <c>%LOCALAPPDATA%\RedLeaf</c> (RedLeaf's <c>LeafStorage.ReleaseStateRoot</c>, which never moves with the data
    /// folder) and <c>ReleaseStateStore.UpdateDirectory</c> is <c>update</c> below it.
    /// </summary>
    public static string DevelopmentUpdateDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "RedLeaf", "update");

    /// <summary>
    /// The fence or its <c>.bak</c> exists in <paramref name="updateDirectory"/>. Only those two names are looked at, and only
    /// their attributes; anything but "not found" (access denied, an I/O error) counts as present (fails closed).
    /// </summary>
    public static bool FencePresent(string updateDirectory)
    {
        var path = Path.Combine(updateDirectory, FenceFileName);
        foreach (var file in new[] { path, path + ".bak" })
        {
            try
            {
                _ = File.GetAttributes(file);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception) { return true; }
        }
        return false;
    }

    /// <summary>
    /// 200 <c>{"count": n, "assetIds": [...]}</c> is the answer; any other status (404 from an older kernel, 503
    /// <c>asset_homes_unreadable</c>), a transport failure, a timeout or a malformed body is <see cref="NodeHomesAnswer.Failed"/>.
    /// </summary>
    internal static async Task<NodeHomesAnswer> ReadNodeHomesAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(NodeHomesRoute, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return NodeHomesAnswer.Failed($"HTTP {(int)response.StatusCode}");
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            return ParseNodeHomes(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return NodeHomesAnswer.Failed("timed out"); }
        catch (HttpRequestException ex) { return NodeHomesAnswer.Failed($"unreachable: {ex.HttpRequestError}"); }
    }

    internal static NodeHomesAnswer ParseNodeHomes(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("count", out var countValue)
                || countValue.ValueKind != JsonValueKind.Number || !countValue.TryGetInt32(out var count) || count < 0)
                return NodeHomesAnswer.Failed("malformed answer");
            var ids = new List<string>();
            if (root.TryGetProperty("assetIds", out var idsValue))
            {
                if (idsValue.ValueKind != JsonValueKind.Array) return NodeHomesAnswer.Failed("malformed answer");
                foreach (var item in idsValue.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return NodeHomesAnswer.Failed("malformed answer");
                    ids.Add(item.GetString()!);
                }
            }
            // A count of 0 beside ids, or ids without a count, is not an answer to act on.
            if (count == 0 && ids.Count > 0) return NodeHomesAnswer.Failed("malformed answer");
            return NodeHomesAnswer.Of(count, ids);
        }
        catch (JsonException)
        {
            return NodeHomesAnswer.Failed("malformed answer");
        }
    }

    private static string Shown(string id) => id.Length <= 128 ? id : id[..128] + "…";
}
