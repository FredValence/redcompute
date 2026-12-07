using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.Node;
using RedCompute.Node.Assets;
using RedCompute.Node.Link;
using RedCompute.Node.Reports;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// RedCompute's side of node storage (S8 R2's read route, generalized by the product surface, design B9): the switch
/// (<c>GET|PUT /nodes/internal/asset-storage</c>), the nodes list, and the read, write and delete routes over the real
/// NodeHub with its link key, a node linked through Noise to it (the agent's initiator, its identity binding checked
/// against the kernel's SPKI) and the real node side (<see cref="NodeLinkHandler"/>, <see cref="AssetStoreHost"/>, a
/// store in a private root). The kernel alone may ask, only while node storage is armed, only with the canonical
/// descriptor; nothing but verified bytes is answered or sent, and every way of giving up resets the node's channel.
/// </summary>
public sealed class NodeAssetStoreRouteTests : IAsyncLifetime
{
    private const string LeafInstallId = "0123456789abcdef0123456789abcdef";
    private const int AssetBytes = 700_000;
    private const long Quota = 256L * 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-asset-store-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _node = RemoteId(1);
    private readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly NoiseKeyPair _nodeLinkKey = NoiseKeyPair.Generate();
    private readonly JwtService _jwt = new(JwtOptions());
    private readonly byte[] _png = Png(AssetBytes, seed: 11);
    private readonly string _assetId = Guid.NewGuid().ToString("D") + ".png";
    private readonly ConcurrentQueue<string> _rcLog = new();
    private NodeRegistry _registry = null!;
    private NodeLinkKeyStore _keys = null!;
    private NodeHub _hub = null!;
    private WebApplication _app = null!;
    private NodePaths _paths = null!;
    private AuditLog _audit = null!;
    private AssetStore _store = null!;
    private AssetStoreHost _assets = null!;
    private NodeAssetStorage _storage = null!;
    private PipedNode? _link;

    private string StorageFile => Path.Combine(_root, "rc-state", "node-asset-storage.json");
    private string Spool => Path.Combine(_root, "rc-state", "node-asset-spool");
    private string FilesFolder => _store.FilesFolder(_node);
    private string AssetPath => Path.Combine(FilesFolder, _assetId);
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public Task InitializeAsync()
    {
        _registry = Registry(Path.Combine(_root, "nodes"), trustDirectory: Path.Combine(_root, "node-trust"));
        _keys = new NodeLinkKeyStore(Path.Combine(_root, "node-link-key"), _ => { });
        _storage = NodeAssetStorage.Load(StorageFile, line => _rcLog.Enqueue(line));
        _storage.Set(true, LeafInstallId);
        _hub = NewHub();
        _app = WebApplication.CreateSlimBuilder().Build();

        // The node's side, as `leaf-node storage enable` and pairing leave it, holding one file at generation 1.
        var home = Path.Combine(_root, "node-home");
        _paths = NodePaths.Resolve(name => name == NodePaths.HomeVariable ? home : null,
            _ => throw new InvalidOperationException("an isolated home asks for no OS folder"), OperatingSystem.IsWindows());
        Directory.CreateDirectory(_root);
        _store = new AssetStore(_paths);
        _store.Enable(_node, Quota);
        Seed(_png, _assetId, 1);
        _audit = new AuditLog(_paths.Audit);
        var controller = NodeLinkKeyInfo.For(_keys.Keys()[0].PublicKey);
        var pairing = new NodePairing
        {
            NodeId = _node,
            ServerOrigin = "https://leaf.example.test",
            LinkPath = "/api/nodes/link",
            ServerInstallId = LeafInstallId,
            KeyRef = "test-key",
            CredentialStore = "file",
            Fingerprint = "test",
            PairedAt = DateTimeOffset.UtcNow,
            LinkPin = new NodeLinkPin(controller.PublicKey, controller.Fingerprint, controller.KeyId, DateTimeOffset.UtcNow),
        };
        _assets = new AssetStoreHost(_store, () => pairing, _audit, new NodeLog(_paths.LogFile));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_link is not null) await _link.DisposeAsync();
        await _hub.DisposeAsync();
        await _app.DisposeAsync();
        _keys.Dispose();
        _identity.Dispose();
        _nodeLinkKey.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // ================================================================= the rig

    private NodeHub NewHub(Func<bool>? offers = null)
        => new(_registry, _ => { }, new NodeHubOptions { LinkKeys = _keys, AssetStore = offers ?? (() => _storage.Armed) });

    private NodeAssetStoreRoutes Routes(TimeSpan? budget = null, TimeSpan? perMiB = null, TimeSpan? idle = null, int? window = null,
        NodeAssetStorage? storage = null)
        => new(_registry, _hub, storage ?? _storage, Spool, line => _rcLog.Enqueue(line))
        {
            Budget = budget ?? NodeAssetStoreRoutes.DefaultBudget,
            PerMiB = perMiB ?? NodeAssetStoreRoutes.DefaultPerMiB,
            Idle = idle ?? NodeAssetStoreRoutes.DefaultIdle,
            Window = window,
        };

    private void Seed(byte[] bytes, string id, long generation)
    {
        File.WriteAllBytes(Path.Combine(FilesFolder, id), bytes);
        _store.RecordWrite(_node, id, new StoredAsset(generation, bytes.Length, Sha(bytes), DateTimeOffset.UtcNow, AssetBlocks.BlockSize,
            AssetBlocks.RootOf(bytes)));
    }

    /// <summary>The node linked to the hub: encrypted to RedCompute's key unless <paramref name="plaintext"/>, listing asset.store.v1 unless told not to.</summary>
    private async Task LinkAsync(bool plaintext = false, bool listAssetStore = true, LinkHandler? handler = null)
    {
        _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = !plaintext }]);
        var nodeHandler = handler ?? new NodeLinkHandler(_node, new NodeReporter(new LocalExecutionHost("node_asset_test"), new NoClis()),
            _audit, new NodeLog(_paths.LogFile), () => "file", assets: _assets);
        _link = new PipedNode(_hub, _node, nodeHandler: nodeHandler, features: AgentIdentity.FeaturesFor(listAssetStore),
            secure: plaintext ? null : Pinned());
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } session
                              && (plaintext || session.ControllerKeyId is not null)
                              && _registry.Find(_node)?.Status == NodeStatus.Online, "the node's link");
    }

    private Func<ILinkTransport, CancellationToken, Task<ILinkTransport>> Pinned()
        => async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
        {
            NodeId = _node,
            LocalStatic = _nodeLinkKey,
            ServerStatic = _keys.Keys()[0].PublicKey,
            Binding = binding => NoiseBinding.Payload(binding,
                bytes => _identity.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }, ct);

    private string Descriptor(string? assetId = null, string? nodeId = null, long? generation = null, long? size = null, string? sha = null,
        string? operationId = null)
        => new JsonObject
        {
            ["assetId"] = assetId ?? _assetId,
            ["nodeId"] = nodeId ?? _node,
            ["generation"] = generation ?? 1,
            ["size"] = size ?? AssetBytes,
            ["sha256"] = sha ?? Sha(_png),
            ["operationId"] = operationId ?? "op_" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();

    private string Query(byte[] bytes, string? assetId = null, string? nodeId = null, long generation = 1, long? size = null, string? sha = null,
        string? root = null, string blockSize = "1048576")
        => "?" + string.Join('&', new (string, string)[]
        {
            ("assetId", assetId ?? _assetId), ("nodeId", nodeId ?? _node), ("generation", generation.ToString()),
            ("size", (size ?? bytes.Length).ToString()), ("sha256", sha ?? Sha(bytes)), ("operationId", "op_" + Guid.NewGuid().ToString("N")),
            ("blockSize", blockSize), ("blockListRoot", root ?? AssetBlocks.RootOf(bytes)),
        }.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));

    /// <summary>A write's body: the block list (default: <paramref name="bytes"/>' own), then the bytes.</summary>
    private static byte[] Body(byte[] bytes, byte[]? list = null) => [.. list ?? AssetBlocks.HashList(bytes), .. bytes];

    private string DeleteBody(long generation, string? assetId = null, string? nodeId = null)
        => new JsonObject
        {
            ["assetId"] = assetId ?? _assetId, ["nodeId"] = nodeId ?? _node, ["generation"] = generation,
            ["operationId"] = "op_" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();

    private sealed record Answer(int Status, IHeaderDictionary Headers, byte[] Body)
    {
        public JsonNode? Json => Body.Length > 0 && Body[0] == (byte)'{' ? JsonNode.Parse(Body) : null;
        public string? Error => Json?["error"]?.GetValue<string>();
    }

    private async Task<Answer> SendAsync(NodeAssetStoreRoutes routes, string route, string method = "POST", byte[]? body = null,
        string? query = null, ClaimsPrincipal? user = null, CancellationTokenSource? abort = null, IPAddress? peer = null,
        (string Name, string Value)? header = null, long? contentLength = null)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        NodeAssetStoreRoutes.Map(app, routes);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user ?? RedLeafService(_jwt) };
        context.Request.Method = method;
        context.Connection.RemoteIpAddress = peer ?? IPAddress.Loopback;
        if (header is { } h) context.Request.Headers[h.Name] = h.Value;
        if (abort is not null) context.RequestAborted = abort.Token;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        body ??= [];
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = contentLength == -1 ? null : contentLength ?? body.Length; // -1: no declared length
        context.Request.ContentType = route == NodeAssetStoreRoutes.WriteRoute ? "application/octet-stream" : "application/json";
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context).WaitAsync(TimeSpan.FromSeconds(60));
        await app.DisposeAsync();
        return new Answer(context.Response.StatusCode, context.Response.Headers, response.ToArray());
    }

    private Task<Answer> ReadAsync(NodeAssetStoreRoutes routes, string? descriptor = null, CancellationTokenSource? abort = null)
        => SendAsync(routes, NodeAssetStoreRoutes.ReadRoute, body: Encoding.UTF8.GetBytes(descriptor ?? Descriptor()), abort: abort);

    private Task<Answer> WriteAsync(NodeAssetStoreRoutes routes, byte[] bytes, string? assetId = null, long generation = 1,
        CancellationTokenSource? abort = null, string? query = null, long? contentLength = null)
        => SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(bytes), query: query ?? Query(bytes, assetId, generation: generation),
            abort: abort, contentLength: contentLength);

    private Task<Answer> DeleteAsync(NodeAssetStoreRoutes routes, long generation, string? assetId = null)
        => SendAsync(routes, NodeAssetStoreRoutes.DeleteRoute, body: Encoding.UTF8.GetBytes(DeleteBody(generation, assetId)));

    private Task<Answer> PutStorageAsync(NodeAssetStoreRoutes routes, string body)
        => SendAsync(routes, NodeAssetStoreRoutes.StorageRoute, "PUT", Encoding.UTF8.GetBytes(body));

    /// <summary>The node's audit lines for asset operations (one per OPEN that reached <see cref="AssetStoreHost"/>).</summary>
    private IReadOnlyList<JsonObject> AssetAudit()
        => _audit.Read().Where(line => line["kind"]?.GetValue<string>() == AssetStoreHost.AuditKind).ToList();

    /// <summary>No byte of the stored file in an answer: a JSON error, or nothing at all.</summary>
    private void AssertNoAssetBytes(Answer answer)
    {
        Assert.True(answer.Body.Length < 1024, $"{answer.Body.Length} bytes answered");
        Assert.NotEqual("application/octet-stream", answer.Headers.ContentType.ToString());
        Assert.True(answer.Body.AsSpan().IndexOf(_png.AsSpan(0, 64)) < 0);
    }

    /// <summary>The node's store holds exactly the seeded file, nothing more (no other file, no temporary file).</summary>
    private void AssertStoreUnchanged()
    {
        var state = _store.Load(_node);
        Assert.Equal([_assetId], state.Assets.Keys);
        Assert.Equal(1, state.Assets[_assetId].Generation);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder));
        Assert.Equal(_png, File.ReadAllBytes(AssetPath));
    }

    private async Task AssertNodeSettledAsync()
    {
        await WaitAsync(() => _assets.ActiveOperations == 0, "the node's slot to be free");
        await WaitAsync(() => _hub.Server.FindSession(_node) is not { } session || session.OpenChannelCount == 0, "the blob channel to retire");
    }

    /// <summary>RedCompute's log reaches the kernel's records (compute-logs): no line names a file (R9 F-4).</summary>
    private void AssertNoAssetIdLogged(string assetId)
    {
        Assert.NotEmpty(_rcLog);
        Assert.DoesNotContain(_rcLog, line => line.Contains(Path.GetFileNameWithoutExtension(assetId), StringComparison.OrdinalIgnoreCase));
    }

    private void AssertSpoolEmpty() => Assert.True(!Directory.Exists(Spool) || Directory.GetFiles(Spool).Length == 0);

    internal static byte[] Png(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        byte[] head = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        head.AsSpan(0, Math.Min(head.Length, length)).CopyTo(bytes);
        return bytes;
    }

    // ================================================================= the read

    [Fact]
    public async Task The_kernel_gets_exactly_the_stored_bytes_and_nothing_is_cached()
    {
        await LinkAsync();
        var routes = Routes();

        var answer = await ReadAsync(routes);

        Assert.Equal(200, answer.Status);
        Assert.Equal(_png, answer.Body);
        Assert.Equal("application/octet-stream", answer.Headers.ContentType.ToString());
        Assert.Equal(AssetBytes, answer.Headers.ContentLength);
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        var line = await WaitForAuditAsync(outcome => outcome == "ok");
        Assert.Single(AssetAudit());
        Assert.Contains($"bytes {AssetBytes}", line["detail"]!.GetValue<string>());
        await AssertNodeSettledAsync();
        AssertSpoolEmpty();

        // A second request is a second transfer: a fresh grant (the node's replay guard would refuse a reused one).
        var again = await ReadAsync(routes);
        Assert.Equal(200, again.Status);
        Assert.Equal(_png, again.Body);
        await WaitAsync(() => AssetAudit().Count(l => l["outcome"]!.GetValue<string>() == "ok") == 2, "the second read's audit line");
    }

    [Fact]
    public async Task Reads_over_one_mebibyte_are_spooled_verified_and_exact()
    {
        var large = Png(5 * 1024 * 1024 + 3, seed: 12);
        var id = Guid.NewGuid().ToString("N") + ".webp";
        Seed(large, id, 7);
        await LinkAsync();

        var answer = await ReadAsync(Routes(), Descriptor(assetId: id, generation: 7, size: large.Length, sha: Sha(large)));

        Assert.Equal(200, answer.Status);
        Assert.Equal(large.Length, answer.Headers.ContentLength);
        Assert.Equal(large, answer.Body);
        await AssertNodeSettledAsync();
        AssertSpoolEmpty();
    }

    [Fact]
    public void Each_route_takes_its_one_method_and_is_hidden_from_discovery()
    {
        NodeAssetStoreRoutes.Map(_app, Routes());
        var endpoints = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var expected = new[]
        {
            ("/nodes/internal/asset-storage", "GET"), ("/nodes/internal/asset-storage", "PUT"), ("/nodes/internal/asset-storage/nodes", "GET"),
            ("/nodes/internal/asset-read", "POST"), ("/nodes/internal/asset-write", "POST"), ("/nodes/internal/asset-delete", "POST"),
        };
        Assert.Equal(expected.Order(), endpoints.Select(e => (e.RoutePattern.RawText!, Assert.Single(e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods))).Order());
        Assert.All(endpoints, e => Assert.NotNull(e.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>()));
    }

    // ================================================================= who may ask

    public static TheoryData<string, string> Callers()
    {
        var data = new TheoryData<string, string>();
        foreach (var caller in new[]
                 {
                     "no token", "LocalDefault", "owner", "admin", "agent execution token", "plugin service token", "app service token",
                     "node ingress identity", "redleaf subject from another client", "kernel with X-Forwarded-For", "kernel with Forwarded",
                     "kernel through a proxy header", "kernel from a remote peer",
                 })
            foreach (var route in new[] { "GET storage", "PUT storage", "GET nodes", "POST read", "POST write", "POST delete" })
                data.Add(caller, route);
        return data;
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Every_caller_but_the_kernel_on_loopback_gets_403_on_every_route(string caller, string route)
    {
        await LinkAsync();
        ClaimsPrincipal Validate(string token) => _jwt.ValidateToken(token) ?? throw new InvalidOperationException("token");
        var kernel = RedLeafService(_jwt);
        (ClaimsPrincipal user, IPAddress? peer, (string, string)? header) = caller switch
        {
            "no token" => (new ClaimsPrincipal(new ClaimsIdentity()), (IPAddress?)null, ((string, string)?)null),
            "LocalDefault" => (LocalDefault(), null, null),
            "owner" => (Validate(_jwt.GenerateAccessToken(Owner, "owner@example.test", "Owner", ["user"])), null, null),
            "admin" => (Validate(_jwt.GenerateAccessToken("someone-admin", "admin@example.test", "Admin", ["admin"])), null, null),
            "agent execution token" => (Context(_jwt, IngressToken(_jwt, "agent-1", owner: Owner, app: "nova", actorKind: "agent")).User, null, null),
            "plugin service token" => (Validate(_jwt.GenerateServiceAccessToken("compute-dashboard", roles: ["service", "admin"])), null, null),
            "app service token" => (Validate(_jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"])), null, null),
            "node ingress identity" => (Context(_jwt, IngressToken(_jwt, _node)).User, null, null),
            "redleaf subject from another client" => (new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "service:redleaf"), new Claim("client_id", "nova")], "test-signed")), null, null),
            "kernel with X-Forwarded-For" => (kernel, null, ("X-Forwarded-For", "203.0.113.9")),
            "kernel with Forwarded" => (kernel, null, ("Forwarded", "for=203.0.113.9")),
            "kernel through a proxy header" => (kernel, null, ("X-Original-For", "203.0.113.9")),
            "kernel from a remote peer" => (kernel, IPAddress.Parse("192.0.2.10"), null),
            _ => throw new ArgumentOutOfRangeException(nameof(caller)),
        };
        var other = Png(1000, seed: 3);
        var (path, method, body, query) = route switch
        {
            "GET storage" => (NodeAssetStoreRoutes.StorageRoute, "GET", Array.Empty<byte>(), (string?)null),
            "PUT storage" => (NodeAssetStoreRoutes.StorageRoute, "PUT", Encoding.UTF8.GetBytes("""{"enabled":false}"""), null),
            "GET nodes" => (NodeAssetStoreRoutes.NodesRoute, "GET", [], null),
            "POST read" => (NodeAssetStoreRoutes.ReadRoute, "POST", Encoding.UTF8.GetBytes(Descriptor()), null),
            "POST write" => (NodeAssetStoreRoutes.WriteRoute, "POST", Body(other), Query(other, generation: 2)),
            "POST delete" => (NodeAssetStoreRoutes.DeleteRoute, "POST", Encoding.UTF8.GetBytes(DeleteBody(1)), null),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };

        var answer = await SendAsync(Routes(), path, method, body, query, user, peer: peer, header: header);

        Assert.Equal(403, answer.Status);
        Assert.Contains(answer.Error, new[] { "service_only", "loopback_required" });
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        AssertNoAssetBytes(answer);
        Assert.Null(answer.Json?["nodes"]);
        Assert.Null(answer.Json?["enabled"]);
        Assert.Empty(AssetAudit()); // no channel reached the node
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);
        Assert.True(_storage.Armed); // the switch did not move
        AssertStoreUnchanged();
    }

    [Fact]
    public void Node_storage_is_the_kernels_alone_and_never_on_node_zero()
    {
        _registry.ApplyKernelNodes([Kernel(_node)]);
        var remote = _registry.Find(_node)!;
        var zero = _registry.Find(LocalId)!;
        var kernel = RedLeafService(_jwt);
        Assert.True(NodeAccess.Allows(kernel, remote, NodeUse.AssetStore));
        Assert.False(NodeAccess.Allows(kernel, zero, NodeUse.AssetStore));
        foreach (var other in new[]
                 {
                     LocalDefault(),
                     _jwt.ValidateToken(_jwt.GenerateAccessToken(Owner, "owner@example.test", "Owner", ["admin"]))!,
                     Context(_jwt, IngressToken(_jwt, "agent-1", owner: Owner, app: "nova", actorKind: "agent")).User,
                     _jwt.ValidateToken(_jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"]))!,
                 })
        {
            // The owner (an admin too) may place on its node, and everyone on node zero: neither reaches AssetStore.
            Assert.False(NodeAccess.Allows(other, remote, NodeUse.AssetStore));
            Assert.False(NodeAccess.Allows(other, zero, NodeUse.AssetStore));
        }
        Assert.True(NodeAccess.Allows(_jwt.ValidateToken(_jwt.GenerateAccessToken(Owner, "o@example.test", "Owner", ["user"]))!, remote, NodeUse.Place));
        Assert.False(NodeAccess.Allows(null, remote, NodeUse.AssetStore));
    }

    // ================================================================= the switch, the node

    public enum Refused
    {
        StorageOff, NoLink, PlaintextLink, NodeDidNotListFeature, HubDidNotListFeature, Revoked, NotConfirmed, UnknownNode, NodeZero,
    }

    [Theory]
    [InlineData(Refused.StorageOff, 403, "asset_storage_off")]
    [InlineData(Refused.NoLink, 503, "node_offline")]
    [InlineData(Refused.PlaintextLink, 409, "link_not_encrypted")]
    [InlineData(Refused.NodeDidNotListFeature, 409, "feature_not_negotiated")]
    [InlineData(Refused.HubDidNotListFeature, 409, "feature_not_negotiated")]
    [InlineData(Refused.Revoked, 409, "node_revoked")]
    [InlineData(Refused.NotConfirmed, 409, "node_not_confirmed")]
    [InlineData(Refused.UnknownNode, 404, "node_not_found")]
    [InlineData(Refused.NodeZero, 404, "node_not_found")]
    public async Task A_refused_operation_answers_a_typed_error_and_opens_nothing(Refused why, int status, string code)
    {
        var nodeId = _node;
        switch (why)
        {
            case Refused.StorageOff:
                await LinkAsync();
                _storage.Set(false, null); // without the renegotiation: the routes' own gate refuses
                Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetStoreV1));
                break;
            case Refused.NoLink:
                _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true }]);
                break;
            case Refused.PlaintextLink:
                await LinkAsync(plaintext: true);
                Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetStoreV1)); // only the link itself refuses it
                break;
            case Refused.NodeDidNotListFeature:
                await LinkAsync(listAssetStore: false);
                break;
            case Refused.HubDidNotListFeature:
                await _hub.DisposeAsync();
                _hub = NewHub(offers: () => false);
                await LinkAsync();
                break;
            case Refused.Revoked:
                await LinkAsync();
                await _hub.RevokeAsync(_node, "revoked_by_owner");
                break;
            case Refused.NotConfirmed:
                await LinkAsync();
                _registry.ApplyKernelNodes([Kernel(_node, confirmed: false) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true }]);
                break;
            case Refused.UnknownNode:
                await LinkAsync();
                nodeId = RemoteId(2);
                break;
            case Refused.NodeZero:
                await LinkAsync();
                nodeId = LocalId;
                break;
        }
        var routes = Routes();
        var other = Png(1000, seed: 3);

        foreach (var answer in new[]
                 {
                     await ReadAsync(routes, Descriptor(nodeId: nodeId)),
                     await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(other), query: Query(other, nodeId: nodeId, generation: 2)),
                     await SendAsync(routes, NodeAssetStoreRoutes.DeleteRoute, body: Encoding.UTF8.GetBytes(DeleteBody(1, nodeId: nodeId))),
                 })
        {
            Assert.Equal(status, answer.Status);
            Assert.Equal(code, answer.Error);
            AssertNoAssetBytes(answer);
            if (status == 503) Assert.Equal("5", answer.Headers.RetryAfter.ToString());
        }
        Assert.Empty(AssetAudit());
        AssertStoreUnchanged();
        AssertSpoolEmpty();
    }

    // ================================================================= bodies and queries

    public static TheoryData<string, string> BadBodies(string id, string sha, string node) => new()
    {
        { "not json", "not json" },
        { "an array", "[]" },
        { "empty object", "{}" },
        { "a path member", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1","path":"C:\\Users\\x\\a.png"}""" },
        { "a missing member", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}"}""" },
        { "a duplicate member", $$"""{"assetId":"{{id}}","assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a path-shaped id", $$"""{"assetId":"../{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a stream id", $$"""{"assetId":"{{id}}:x","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a size over the 64 MiB cap", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":67108865,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a zero size", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":0,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a size as text", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":"700000","sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a fractional generation", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1.5,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a negative generation", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":-1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "an upper-case hash", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha.ToUpperInvariant()}}","operationId":"op-1"}""" },
        { "a bad node id", $$"""{"assetId":"{{id}}","nodeId":"node_x","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a bad operation id", $$"""{"assetId":"{{id}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op 1/.."}""" },
        { "a comment", $$"""{"assetId":"{{id}}" /* x */,"nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "an oversized body", "{\"pad\":\"" + new string('x', 5000) + "\"}" },
    };

    [Fact]
    public async Task A_read_body_that_is_not_exactly_the_descriptor_is_400_and_opens_nothing()
    {
        await LinkAsync();
        var routes = Routes();
        foreach (var (name, body) in BadBodies(_assetId, Sha(_png), _node).Select(row => ((string)row[0], (string)row[1])))
        {
            var answer = await ReadAsync(routes, body);
            Assert.True(answer.Status == 400, $"{name}: {answer.Status}");
            Assert.Equal("invalid_descriptor", answer.Error);
            AssertNoAssetBytes(answer);
            Assert.DoesNotContain("Users", Encoding.UTF8.GetString(answer.Body));
        }
        Assert.Empty(AssetAudit());

        // The same routes then serve a correct descriptor.
        Assert.Equal(_png, (await ReadAsync(routes)).Body);
    }

    [Fact]
    public async Task A_write_query_that_is_not_exactly_the_descriptor_is_400_and_opens_nothing()
    {
        await LinkAsync();
        var routes = Routes();
        var bytes = Png(1000, seed: 4);
        var good = Query(bytes, generation: 2);
        foreach (var (name, query) in new[]
                 {
                     ("no query", ""),
                     ("a missing member", good.Replace("&generation=2", "")),
                     ("a duplicate member", good + "&generation=3"),
                     ("an extra member", good + "&path=C%3A%5Cx"),
                     ("a path-shaped id", Query(bytes, assetId: "../" + _assetId, generation: 2)),
                     ("a zero size", Query(bytes, generation: 2, size: 0)),
                     ("a size over the cap", Query(bytes, generation: 2, size: AssetGrant.MaxBytes + 1)),
                     ("an upper-case hash", Query(bytes, generation: 2, sha: Sha(bytes).ToUpperInvariant())),
                     ("a negative generation", good.Replace("generation=2", "generation=-2")),
                     ("a bad node id", Query(bytes, nodeId: "node_x", generation: 2)),
                     ("no block size", good.Replace("&blockSize=1048576", "")),
                     ("no block list root", Query(bytes, generation: 2).Split("&blockListRoot=")[0]),
                     ("a block size as text", Query(bytes, generation: 2, blockSize: "1MiB")),
                     ("an upper-case root", Query(bytes, generation: 2, root: AssetBlocks.RootOf(bytes).ToUpperInvariant())),
                     ("a short root", Query(bytes, generation: 2, root: AssetBlocks.RootOf(bytes)[..63])),
                 })
        {
            var answer = await WriteAsync(routes, bytes, query: query);
            Assert.True(answer.Status == 400, $"{name}: {answer.Status}");
            Assert.Equal("invalid_descriptor", answer.Error);
        }
        Assert.Empty(AssetAudit());
        AssertStoreUnchanged();
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task A_delete_body_that_is_not_exactly_the_request_is_400_and_opens_nothing()
    {
        await LinkAsync();
        var routes = Routes();
        foreach (var body in new[]
                 {
                     "not json", "{}", Descriptor(), // a descriptor's size and hash are not a delete's
                     $$"""{"assetId":"{{_assetId}}","nodeId":"{{_node}}","generation":1}""",
                     $$"""{"assetId":"{{_assetId}}","nodeId":"{{_node}}","generation":1,"operationId":"op-1","path":"x"}""",
                     $$"""{"assetId":"{{_assetId}}","nodeId":"{{_node}}","generation":"1","operationId":"op-1"}""",
                     $$"""{"assetId":"../x","nodeId":"{{_node}}","generation":1,"operationId":"op-1"}""",
                 })
        {
            var answer = await SendAsync(routes, NodeAssetStoreRoutes.DeleteRoute, body: Encoding.UTF8.GetBytes(body));
            Assert.Equal(400, answer.Status);
            Assert.Equal("invalid_request", answer.Error);
        }
        Assert.Empty(AssetAudit());
        AssertStoreUnchanged();
    }

    // ================================================================= read integrity

    public enum Mismatch { Hash, Size, Generation, UnknownId }

    [Theory]
    [InlineData(Mismatch.Hash, AssetErrors.IntegrityMismatch)]
    [InlineData(Mismatch.Size, AssetErrors.IntegrityMismatch)]
    [InlineData(Mismatch.Generation, AssetErrors.GenerationMismatch)]
    [InlineData(Mismatch.UnknownId, AssetErrors.Missing)]
    public async Task A_descriptor_the_node_does_not_hold_gets_no_bytes(Mismatch mismatch, string code)
    {
        await LinkAsync();
        var body = mismatch switch
        {
            Mismatch.Hash => Descriptor(sha: Sha("another file"u8.ToArray())),
            Mismatch.Size => Descriptor(size: AssetBytes - 1),
            Mismatch.Generation => Descriptor(generation: 2),
            _ => Descriptor(assetId: Guid.NewGuid() + ".png"),
        };

        var answer = await ReadAsync(Routes(), body);

        Assert.Equal(502, answer.Status);
        Assert.Equal(code, answer.Error);
        AssertNoAssetBytes(answer);
        await WaitForAuditAsync(outcome => outcome == code); // written as the node's operation ends, maybe after its RESET arrived
        Assert.Equal(code, Assert.Single(AssetAudit())["outcome"]!.GetValue<string>());
        Assert.Contains(_rcLog, line => line.StartsWith("[AssetStore] read ", StringComparison.Ordinal) && line.EndsWith(": " + code, StringComparison.Ordinal));
        AssertNoAssetIdLogged(JsonNode.Parse(body)!["assetId"]!.GetValue<string>());
        await AssertNodeSettledAsync();
        AssertSpoolEmpty();
    }

    public enum Lie { OtherBytesWithTheirOwnTrailer, FewerBytesThanTheTrailer, MoreBytesThanTheDescriptor }

    /// <summary>A node that accepts the read and sends what it likes: only the descriptor's length and hash let bytes through.</summary>
    [Theory]
    [InlineData(Lie.OtherBytesWithTheirOwnTrailer, AssetErrors.IntegrityMismatch)]
    [InlineData(Lie.FewerBytesThanTheTrailer, AssetErrors.Truncated)]
    [InlineData(Lie.MoreBytesThanTheDescriptor, AssetErrors.IntegrityMismatch)]
    public async Task Bytes_that_differ_from_the_descriptor_are_never_answered(Lie lie, string code)
    {
        var lying = new LyingNode(lie, _png);
        await LinkAsync(handler: lying);

        var answer = await ReadAsync(Routes());

        Assert.Equal(502, answer.Status);
        Assert.Equal(code, answer.Error);
        AssertNoAssetBytes(answer);
        Assert.Equal(1, lying.Opens);
        Assert.Contains(_rcLog, line => line.StartsWith("[AssetStore] read generation 1 on ", StringComparison.Ordinal)
                                        && line.Contains(code, StringComparison.Ordinal));
        AssertNoAssetIdLogged(_assetId);
        Assert.DoesNotContain(_rcLog, line => line.Contains(_root, StringComparison.OrdinalIgnoreCase));
        AssertSpoolEmpty();
    }

    private sealed class LyingNode(Lie lie, byte[] real) : LinkHandler
    {
        public int Opens;

        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info)
        {
            if (info.Class != ChannelClasses.Blob.Name) return base.AcceptChannel(session, info);
            Interlocked.Increment(ref Opens);
            return new ChannelAcceptance(new Sender(lie, real));
        }

        private sealed class Sender(Lie lie, byte[] real) : IChannelHandler, IChannelOpenedHandler
        {
            public void OnOpened(LinkChannelHandle channel) => _ = Task.Run(async () =>
            {
                var bytes = lie switch
                {
                    Lie.OtherBytesWithTheirOwnTrailer => Png(real.Length, seed: 99),
                    Lie.FewerBytesThanTheTrailer => real[..^100],
                    _ => [.. real, 1, 2, 3],
                };
                try
                {
                    for (var offset = 0; offset < bytes.Length; offset += 64 * 1024)
                        await channel.SendAsync(bytes.AsMemory(offset, Math.Min(64 * 1024, bytes.Length - offset)), CancellationToken.None);
                    var trailer = lie == Lie.FewerBytesThanTheTrailer
                        ? new ForwardTrailer(real.Length, Sha(real))
                        : new ForwardTrailer(bytes.Length, Sha(bytes));
                    channel.Close(trailer.Encode());
                }
                catch (Exception error) when (error is LinkChannelResetException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                {
                }
            });

            public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct) => ValueTask.CompletedTask;
            public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;
            public void OnReset(LinkChannelHandle channel, string code, string message) { }
        }
    }

    // ================================================================= the write

    [Fact]
    public async Task A_write_is_verified_sent_and_published_on_the_node_and_reads_back()
    {
        await LinkAsync();
        var routes = Routes();
        var bytes = Png(1_500_000, seed: 21);
        var id = Guid.NewGuid().ToString("N") + ".png";

        var answer = await WriteAsync(routes, bytes, id, generation: 3);

        Assert.Equal(200, answer.Status);
        Assert.Equal(bytes.Length, answer.Json!["bytes"]!.GetValue<long>());
        Assert.Equal(Sha(bytes), answer.Json["sha256"]!.GetValue<string>());
        Assert.Equal(3, answer.Json["generation"]!.GetValue<long>());
        Assert.Equal(AssetBlocks.BlockSize, answer.Json["blockSize"]!.GetValue<long>());
        Assert.Equal(AssetBlocks.RootOf(bytes), answer.Json["blockListRoot"]!.GetValue<string>());
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(FilesFolder, id)));
        var stored = _store.Load(_node).Assets[id];
        Assert.Equal((3L, (long)bytes.Length, Sha(bytes), (long?)AssetBlocks.BlockSize, AssetBlocks.RootOf(bytes)),
            (stored.Generation, stored.Size, stored.Sha256, stored.BlockSize, stored.BlockListRoot));
        Assert.Equal(2, Directory.GetFiles(FilesFolder).Length); // the seeded file and this one: no temporary file
        await AssertNodeSettledAsync();
        AssertSpoolEmpty();

        var read = await ReadAsync(routes, Descriptor(assetId: id, generation: 3, size: bytes.Length, sha: Sha(bytes)));
        Assert.Equal(bytes, read.Body);
    }

    [Fact]
    public async Task The_same_write_again_is_done_without_rewriting_and_a_stale_one_is_409()
    {
        await LinkAsync();
        var routes = Routes();
        var before = File.GetLastWriteTimeUtc(AssetPath);

        // The kernel retries a write the node already finished: the same answer, the file untouched.
        var again = await WriteAsync(routes, _png, generation: 1);
        Assert.Equal(200, again.Status);
        Assert.Equal(Sha(_png), again.Json!["sha256"]!.GetValue<string>());
        Assert.Equal(1, again.Json["generation"]!.GetValue<long>());
        Assert.Equal(AssetBlocks.RootOf(_png), again.Json["blockListRoot"]!.GetValue<string>());
        await WaitForAuditAsync(outcome => outcome == AssetErrors.AlreadyStored);
        Assert.Equal(before, File.GetLastWriteTimeUtc(AssetPath));
        await AssertNodeSettledAsync();

        // The same generation and SHA-256 with another root: its list is not these bytes' list, so a block fails here,
        // before the node is asked.
        var otherList = AssetBlocks.HashList(Png(AssetBytes, seed: 55));
        var otherRoot = await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(_png, otherList),
            query: Query(_png, root: AssetBlocks.Root(AssetBlocks.BlockSize, AssetBytes, otherList)));
        Assert.Equal(400, otherRoot.Status);
        Assert.Equal("asset_block_mismatch", otherRoot.Error);
        Assert.Single(AssetAudit()); // still only the already-stored answer

        // The same generation with other bytes, or an older one: stale.
        foreach (var (bytes, generation) in new[] { (Png(1000, seed: 5), 1L), (Png(1000, seed: 6), 0L) })
        {
            var stale = await WriteAsync(routes, bytes, generation: generation);
            Assert.Equal(409, stale.Status);
            Assert.Equal(AssetErrors.GenerationStale, stale.Error);
            await AssertNodeSettledAsync();
        }
        AssertStoreUnchanged();
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task A_write_over_the_nodes_quota_is_507_and_nothing_is_stored()
    {
        _store.Enable(_node, 1_000_000);
        await LinkAsync();
        var bytes = Png(400_000, seed: 22);
        var id = Guid.NewGuid().ToString("N") + ".png";

        var answer = await WriteAsync(Routes(), bytes, id);

        Assert.Equal(507, answer.Status);
        Assert.Equal(AssetErrors.StoreFull, answer.Error);
        await AssertNodeSettledAsync();
        AssertStoreUnchanged();
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task A_write_whose_id_differs_from_a_stored_one_only_in_case_is_409_and_nothing_is_stored()
    {
        await LinkAsync();
        var alias = _assetId.ToUpperInvariant();

        var answer = await WriteAsync(Routes(), Png(1000, seed: 24), alias);

        Assert.Equal(409, answer.Status);
        Assert.Equal(AssetErrors.IdConflict, answer.Error);
        await AssertNodeSettledAsync();
        AssertStoreUnchanged();
        Assert.Equal(_png, File.ReadAllBytes(AssetPath));
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task A_body_that_is_not_the_descriptors_list_and_bytes_never_reaches_a_channel()
    {
        await LinkAsync();
        var routes = Routes();
        var bytes = Png(3 * AssetBlocks.BlockSize - 1, seed: 23);
        var list = AssetBlocks.HashList(bytes);
        var id = Guid.NewGuid().ToString("N") + ".png";
        var query = Query(bytes, id);

        async Task Refused(byte[] body, string code, string? says = null, long? length = null, string? withQuery = null)
        {
            var answer = await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: body, query: withQuery ?? query, contentLength: length);
            Assert.True(answer.Status == 400, $"{code}: {answer.Status} {answer.Error}");
            Assert.Equal(code, answer.Error);
            if (says is not null) Assert.Contains(says, answer.Json!["message"]!.GetValue<string>());
        }

        // A declared length that is not the list's plus the file's (the shape without a list included): refused unread.
        await Refused(bytes, "body_mismatch", "make", length: bytes.Length);
        await Refused(Body(bytes), "body_mismatch", length: Body(bytes).Length + 1);

        // A tampered list: it does not hash to blockListRoot.
        var tampered = list.ToArray();
        tampered[33] ^= 0x01;
        await Refused(Body(bytes, tampered), "asset_block_list_mismatch");

        // A flipped byte in block k: the block check stops it, naming the block. The list is right, so the whole SHA-256
        // differs too: the block check fires first.
        for (var k = 0; k < 3; k++)
        {
            var flipped = bytes.ToArray();
            flipped[k * AssetBlocks.BlockSize + 9] ^= 0x40;
            await Refused(Body(flipped, list), "asset_block_mismatch", $"Block {k} ");
        }

        // Short and long bodies with no declared length: the list or a block never completes, or bytes are left over.
        await Refused(list[..^1], "body_mismatch", "block list", length: -1);
        await Refused(Body(bytes)[..^1], "body_mismatch", "stops at", length: -1);
        await Refused([.. Body(bytes), 1], "body_mismatch", "more than", length: -1);

        // The list and the bytes agree; the descriptor's whole SHA-256 does not: the final step refuses.
        await Refused(Body(bytes), "body_mismatch", "size or SHA-256", withQuery: Query(bytes, id, sha: Sha(Png(10, seed: 1))));

        Assert.Empty(AssetAudit()); // no OPEN reached the node
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);
        AssertStoreUnchanged();
        AssertSpoolEmpty();
        Assert.Contains(_rcLog, line => line.StartsWith("[AssetStore] write ", StringComparison.Ordinal) && line.EndsWith(": asset_block_mismatch", StringComparison.Ordinal));
        AssertNoAssetIdLogged(id);

        // The honest body goes through.
        Assert.Equal(200, (await WriteAsync(routes, bytes, id)).Status);
    }

    [Fact]
    public async Task A_block_size_other_than_one_mebibyte_is_unsupported()
    {
        await LinkAsync();
        var bytes = Png(1000, seed: 26);
        foreach (var size in new[] { "2097152", "65536", "0" })
        {
            var answer = await WriteAsync(Routes(), bytes, query: Query(bytes, generation: 2, blockSize: size));
            Assert.Equal(400, answer.Status);
            Assert.Equal("asset_block_size_unsupported", answer.Error);
        }
        Assert.Empty(AssetAudit());
        AssertStoreUnchanged();
    }

    [Fact]
    public async Task A_node_whose_owner_turned_its_store_off_refuses_with_409_and_keeps_its_files()
    {
        await LinkAsync();
        _store.Disable(_node);
        var routes = Routes();

        var write = await WriteAsync(routes, Png(1000, seed: 7), Guid.NewGuid().ToString("N") + ".png");
        Assert.Equal(409, write.Status);
        Assert.Equal(AssetErrors.Disabled, write.Error);
        await AssertNodeSettledAsync();
        var read = await ReadAsync(routes);
        Assert.Equal(409, read.Status);
        Assert.Equal(AssetErrors.Disabled, read.Error);
        AssertNoAssetBytes(read);
        await AssertNodeSettledAsync();
        var delete = await DeleteAsync(routes, 1);
        Assert.Equal(409, delete.Status);
        Assert.Equal(AssetErrors.Disabled, delete.Error);
        Assert.True(File.Exists(AssetPath));
    }

    [Fact]
    public async Task An_abort_mid_write_resets_the_channel_and_the_node_keeps_nothing()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var routes = Routes(window: 16 * 1024);
        var (hold, firstChunk) = HoldAfterFirstChunk();
        routes.AfterChunk = hold;
        var bytes = Png(1_500_000, seed: 25);
        var id = Guid.NewGuid().ToString("N") + ".png";

        var request = WriteAsync(routes, bytes, id, abort: abort);
        await firstChunk.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitAsync(() => Directory.GetFiles(FilesFolder, "*.tmp").Length == 1, "the node's temporary file");
        abort.Cancel();
        var answer = await request;

        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Equal(AssetGrant.WriteVerb, line["name"]!.GetValue<string>());
        Assert.False(_store.Load(_node).Assets.ContainsKey(id));
        Assert.Empty(Directory.GetFiles(FilesFolder, id + "*"));
        Assert.Contains(_rcLog, l => l.StartsWith("[AssetStore] write ", StringComparison.Ordinal) && l.EndsWith(": client_aborted", StringComparison.Ordinal));
        AssertNoAssetIdLogged(id);
        AssertSpoolEmpty();
    }

    // ================================================================= the delete

    [Fact]
    public async Task A_delete_removes_the_file_only_at_the_stored_generation()
    {
        await LinkAsync();
        var routes = Routes();

        var mismatch = await DeleteAsync(routes, 2);
        Assert.Equal(200, mismatch.Status);
        Assert.False(mismatch.Json!["deleted"]!.GetValue<bool>());
        AssertStoreUnchanged();
        await AssertNodeSettledAsync();

        var match = await DeleteAsync(routes, 1);
        Assert.Equal(200, match.Status);
        Assert.True(match.Json!["deleted"]!.GetValue<bool>());
        Assert.False(File.Exists(AssetPath));
        Assert.Empty(_store.Load(_node).Assets);
        await AssertNodeSettledAsync();

        // Gone already: nothing to delete, and the read says so.
        Assert.False((await DeleteAsync(routes, 1)).Json!["deleted"]!.GetValue<bool>());
        await AssertNodeSettledAsync();
        Assert.Equal(AssetErrors.Missing, (await ReadAsync(routes)).Error);
    }

    // ================================================================= giving up (reads)

    /// <summary>Holds a transfer after its first chunk until the transfer's token is cancelled.</summary>
    private static (Func<long, CancellationToken, Task> Hook, Task FirstChunk) HoldAfterFirstChunk()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (async (_, ct) =>
        {
            first.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, first.Task);
    }

    [Fact]
    public async Task An_abort_before_the_open_is_accepted_resets_the_channel_and_answers_nothing()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var routes = Routes();
        routes.BeforeOpen = _ =>
        {
            abort.Cancel(); // the kernel gives up after the grant is minted, as the OPEN goes out
            return Task.CompletedTask;
        };

        var answer = await ReadAsync(routes, abort: abort);

        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        // The node either never saw the OPEN or saw it reset: no read completed, nothing was sent.
        Assert.DoesNotContain(AssetAudit(), line => line["outcome"]!.GetValue<string>() == "ok");
        Assert.All(AssetAudit(), line => Assert.Contains("bytes 0", line["detail"]!.GetValue<string>()));
        Assert.Contains(_rcLog, line => line.EndsWith(": client_aborted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_abort_mid_read_resets_the_channel_the_node_closes_its_file_and_nothing_is_answered()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var routes = Routes(window: 16 * 1024);
        var (hold, firstChunk) = HoldAfterFirstChunk();
        routes.AfterChunk = hold;

        var request = ReadAsync(routes, abort: abort);
        await firstChunk.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, _assets.ActiveOperations); // the node holds the file open, blocked on the window
        abort.Cancel();
        var answer = await request;

        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Equal("reset:" + LinkErrorCodes.Closed, line["outcome"]!.GetValue<string>());
        Assert.InRange(long.Parse(line["detail"]!.GetValue<string>().Split("bytes ")[1]), 1, AssetBytes - 1);
        AssertFileClosed();
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task An_abort_after_verification_answers_nothing_and_leaves_the_node_settled()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var routes = Routes();
        routes.AfterVerified = _ =>
        {
            abort.Cancel();
            return Task.CompletedTask;
        };

        var answer = await ReadAsync(routes, abort: abort);

        // The node had already sent everything and closed (its trailer is what verification needed): there is no
        // channel left to reset. What matters is that the verified bytes were not written to a gone kernel.
        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        await WaitForAuditAsync(outcome => outcome == "ok");
        Assert.Equal("ok", Assert.Single(AssetAudit())["outcome"]!.GetValue<string>());
        Assert.Contains(_rcLog, line => line.EndsWith(": client_aborted", StringComparison.Ordinal));
        AssertFileClosed();
        AssertSpoolEmpty();
    }

    [Fact]
    public async Task The_request_budget_resets_the_channel_and_answers_504_without_bytes()
    {
        await LinkAsync();
        var routes = Routes(budget: TimeSpan.FromMilliseconds(800), perMiB: TimeSpan.Zero, idle: TimeSpan.FromSeconds(20), window: 16 * 1024);
        (routes.AfterChunk, _) = HoldAfterFirstChunk();

        var answer = await ReadAsync(routes);

        Assert.Equal(504, answer.Status);
        Assert.Equal("asset_transfer_budget_exceeded", answer.Error);
        AssertNoAssetBytes(answer);
        await AssertNodeSettledAsync();
        Assert.Equal("reset:" + LinkErrorCodes.Closed, (await WaitForAuditAsync(o => o.StartsWith("reset:", StringComparison.Ordinal)))["outcome"]!.GetValue<string>());
        AssertFileClosed();
    }

    [Fact]
    public async Task The_budget_grows_by_the_per_mebibyte_allowance()
    {
        await LinkAsync();
        // 800 ms alone would end the read held for 1.5 s; 0.7 MiB (counted as 1 started MiB) at 2 s per MiB adds 2 s.
        var routes = Routes(budget: TimeSpan.FromMilliseconds(800), perMiB: TimeSpan.FromSeconds(2), idle: TimeSpan.FromSeconds(20));
        var held = 0;
        routes.AfterChunk = async (_, ct) =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0) await Task.Delay(1500, ct);
        };

        var answer = await ReadAsync(routes);

        Assert.True(answer.Status == 200, $"{answer.Status} {answer.Error}");
        Assert.Equal(_png, answer.Body);
    }

    [Fact]
    public async Task The_idle_bound_resets_the_channel_and_answers_504_without_bytes()
    {
        await LinkAsync();
        var routes = Routes(budget: TimeSpan.FromSeconds(20), idle: TimeSpan.FromMilliseconds(800), window: 16 * 1024);
        (routes.AfterChunk, _) = HoldAfterFirstChunk();

        var answer = await ReadAsync(routes);

        Assert.Equal(504, answer.Status);
        Assert.Equal("asset_transfer_idle_timeout", answer.Error);
        AssertNoAssetBytes(answer);
        await AssertNodeSettledAsync();
        Assert.Equal("reset:" + LinkErrorCodes.Closed, (await WaitForAuditAsync(o => o.StartsWith("reset:", StringComparison.Ordinal)))["outcome"]!.GetValue<string>());
        AssertFileClosed();
    }

    [Fact]
    public async Task At_most_two_transfers_per_node_and_a_third_is_refused_busy()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var routes = Routes(window: 16 * 1024);
        var holding = 1;
        var started = 0;
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routes.AfterChunk = async (_, ct) =>
        {
            if (Volatile.Read(ref holding) == 0) return;
            if (Interlocked.Increment(ref started) == 2) bothHeld.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var held = new[] { ReadAsync(routes, abort: abort), ReadAsync(routes, abort: abort) };
        await bothHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, _assets.ActiveOperations);

        var busy = await ReadAsync(routes);
        Assert.Equal(429, busy.Status);
        Assert.Equal("asset_store_busy", busy.Error);
        Assert.Equal("1", busy.Headers.RetryAfter.ToString());
        AssertNoAssetBytes(busy);
        var other = Png(1000, seed: 8);
        var busyWrite = await WriteAsync(routes, other, Guid.NewGuid().ToString("N") + ".png");
        Assert.Equal(429, busyWrite.Status);
        Assert.Empty(AssetAudit()); // the held reads are still in flight (audited when they end); the refused ones never reached the node

        Volatile.Write(ref holding, 0);
        abort.Cancel();
        foreach (var answer in await Task.WhenAll(held)) Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();

        // The slots are free again: the next read is served.
        var next = await ReadAsync(routes);
        Assert.Equal(200, next.Status);
        Assert.Equal(_png, next.Body);
    }

    private async Task<JsonObject> WaitForAuditAsync(Func<string, bool> outcome)
    {
        await WaitAsync(() => AssetAudit().Any(line => outcome(line["outcome"]!.GetValue<string>())), "the node's audit line");
        return AssetAudit().First(line => outcome(line["outcome"]!.GetValue<string>()));
    }

    /// <summary>The node no longer holds the file: on Windows it opens exclusively.</summary>
    private void AssertFileClosed() => new FileStream(AssetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();

    // ================================================================= the switch

    [Fact]
    public async Task The_switch_persists_and_a_change_renegotiates_every_link()
    {
        await LinkAsync();
        var routes = Routes();
        var first = _hub.Server.FindSession(_node)!;
        Assert.True(first.HasFeature(LinkFeatures.AssetStoreV1));

        var get = await SendAsync(routes, NodeAssetStoreRoutes.StorageRoute, "GET");
        Assert.Equal(200, get.Status);
        Assert.True(get.Json!["enabled"]!.GetValue<bool>());
        Assert.Equal(LeafInstallId, get.Json["leafInstallId"]!.GetValue<string>());

        // Setting what is already set changes nothing: no renegotiation.
        var same = await PutStorageAsync(routes, $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""");
        Assert.Equal(200, same.Status);
        Assert.Same(first, _hub.Server.FindSession(_node));

        // Off: written first, then every link renegotiates; the node's next hello gets no asset.store.v1.
        var off = await PutStorageAsync(routes, """{"enabled":false,"leafInstallId":null}""");
        Assert.Equal(200, off.Status);
        Assert.False(off.Json!["enabled"]!.GetValue<bool>());
        Assert.Null(off.Json["leafInstallId"]);
        Assert.False(JsonNode.Parse(File.ReadAllText(StorageFile))!["enabled"]!.GetValue<bool>());
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != first.LinkSessionId
                              && s.ControllerKeyId is not null, "the renegotiated link");
        var second = _hub.Server.FindSession(_node)!;
        Assert.False(second.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.Equal("asset_storage_off", (await ReadAsync(routes)).Error);

        // On again: the same, the other way, and a read works.
        Assert.Equal(200, (await PutStorageAsync(routes, $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""")).Status);
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != second.LinkSessionId
                              && s.ControllerKeyId is not null && _registry.Find(_node)?.Status == NodeStatus.Online, "the link again");
        Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.Equal(_png, (await ReadAsync(routes)).Body);

        // RedCompute restarts: the file says on, with the install id.
        var reloaded = NodeAssetStorage.Load(StorageFile, _ => { });
        Assert.True(reloaded.Armed);
        Assert.Equal(LeafInstallId, reloaded.Current.LeafInstallId);
        Assert.NotNull(reloaded.Current.ChangedAt);
    }

    [Fact]
    public async Task A_switch_body_that_is_not_exactly_the_switch_is_400_and_changes_nothing()
    {
        var routes = Routes();
        foreach (var body in new[]
                 {
                     "not json", "{}", """{"enabled":"yes"}""", """{"enabled":true}""", """{"enabled":true,"leafInstallId":null}""",
                     """{"enabled":true,"leafInstallId":"0123456789ABCDEF0123456789ABCDEF"}""", """{"enabled":true,"leafInstallId":"leaf_install_1"}""",
                     $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}","quota":5}""", """{"enabled":false,"enabled":true}""", "[]",
                 })
        {
            var answer = await PutStorageAsync(routes, body);
            Assert.True(answer.Status == 400, $"{body}: {answer.Status}");
            Assert.Equal("invalid_request", answer.Error);
        }
        Assert.True(_storage.Armed);
        Assert.Equal(LeafInstallId, _storage.Current.LeafInstallId);
    }

    [Fact]
    public async Task A_switch_that_cannot_be_written_is_500_and_stays_off()
    {
        var folder = Path.Combine(_root, "a-folder-not-a-file");
        Directory.CreateDirectory(folder);
        var storage = NodeAssetStorage.Load(folder, line => _rcLog.Enqueue(line));
        Assert.False(storage.Armed);

        var answer = await PutStorageAsync(Routes(storage: storage), $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""");

        Assert.Equal(500, answer.Status);
        Assert.Equal("storage_unwritable", answer.Error);
        Assert.False(storage.Armed);
    }

    [Fact]
    public void A_missing_unreadable_or_incomplete_switch_file_is_off()
    {
        var file = Path.Combine(_root, "switch", "node-asset-storage.json");
        var log = new List<string>();
        Assert.False(NodeAssetStorage.Load(file, log.Add).Armed);
        Assert.Empty(log);

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ not json");
        Assert.False(NodeAssetStorage.Load(file, log.Add).Armed);
        Assert.Contains(log, line => line.Contains("unreadable", StringComparison.Ordinal));

        File.WriteAllText(file, """{"enabled":true,"leafInstallId":"not-an-install-id"}""");
        Assert.False(NodeAssetStorage.Load(file, log.Add).Current.Enabled);

        File.WriteAllText(file, $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""");
        Assert.True(NodeAssetStorage.Load(file, log.Add).Armed);
        Assert.Throws<ArgumentException>(() => NodeAssetStorage.Load(file, log.Add).Set(true, "ABC"));
    }

    // ================================================================= the nodes

    [Fact]
    public async Task The_nodes_route_lists_each_remote_nodes_link_and_the_store_it_last_reported()
    {
        await LinkAsync();
        var routes = Routes();

        var answer = await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET");
        Assert.Equal(200, answer.Status);
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        var node = Assert.Single(answer.Json!["nodes"]!.AsArray())!;
        Assert.Equal(_node, node["nodeId"]!.GetValue<string>());
        Assert.True(node["attached"]!.GetValue<bool>());
        Assert.True(node["linkEncrypted"]!.GetValue<bool>());
        Assert.True(node["assetStore"]!.GetValue<bool>());
        Assert.Null(node["store"]); // nothing reported yet

        // The node reports its store (the agent does at each session start and after writes, at most every 10 s).
        await _link!.Client.Session!.NotifyAsync("node.report", new JsonObject
        {
            ["assetStore"] = new JsonObject { ["quotaBytes"] = Quota, ["usedBytes"] = AssetBytes, ["freeBytes"] = 5_000_000_000L, ["files"] = 1 },
        });
        await WaitAsync(() => _hub.StoreFigures(_node) is not null, "the store figures");
        node = Assert.Single((await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!;
        Assert.Equal(Quota, node["store"]!["quotaBytes"]!.GetValue<long>());
        Assert.Equal(AssetBytes, node["store"]!["usedBytes"]!.GetValue<long>());
        Assert.Equal(1, node["store"]!["files"]!.GetValue<int>());
        Assert.NotNull(node["store"]!["reportedAt"]);

        // Malformed figures are dropped; the last good ones stay.
        await _link.Client.Session.NotifyAsync("node.report", new JsonObject { ["assetStore"] = new JsonObject { ["quotaBytes"] = -1 } });
        await Task.Delay(200);
        Assert.Equal(Quota, _hub.StoreFigures(_node)!.QuotaBytes);

        // The list answers while node storage is off too: the owner's page shows the machines before turning it on.
        _storage.Set(false, null);
        var off = await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET");
        Assert.Equal(200, off.Status);
        Assert.Single(off.Json!["nodes"]!.AsArray());
    }

    [Fact]
    public async Task The_nodes_route_shows_a_plaintext_or_featureless_link_as_such()
    {
        await LinkAsync(plaintext: true, listAssetStore: false);
        var node = Assert.Single((await SendAsync(Routes(), NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!;
        Assert.True(node["attached"]!.GetValue<bool>());
        Assert.False(node["linkEncrypted"]!.GetValue<bool>());
        Assert.False(node["assetStore"]!.GetValue<bool>());

        // Figures on a link without the feature are ignored.
        await _link!.Client.Session!.NotifyAsync("node.report", new JsonObject
        {
            ["assetStore"] = new JsonObject { ["quotaBytes"] = 1, ["usedBytes"] = 0, ["freeBytes"] = 1, ["files"] = 0 },
        });
        await Task.Delay(200);
        Assert.Null(_hub.StoreFigures(_node));
    }

    [Fact]
    public void A_transfer_a_previous_run_left_in_the_spool_is_swept_at_startup()
    {
        Directory.CreateDirectory(Spool);
        var left = Path.Combine(Spool, Guid.NewGuid().ToString("N") + ".part");
        File.WriteAllBytes(left, [1, 2, 3]);
        var other = Path.Combine(Spool, "keep.txt");
        File.WriteAllText(other, "not ours");

        _ = Routes();

        Assert.False(File.Exists(left));
        Assert.True(File.Exists(other));
    }

    /// <summary>A probe runner that finds no CLI and starts nothing.</summary>
    private sealed class NoClis : IProbeRunner
    {
        public Task<ProbeOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
            TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new ProbeOutput(false, -1, "", "not installed"));
    }
}
