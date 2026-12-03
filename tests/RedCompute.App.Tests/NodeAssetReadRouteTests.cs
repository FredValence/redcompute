using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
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
/// S8 R2, RedCompute's side of the remote read pilot: <c>POST /nodes/internal/asset-read</c> over the real NodeHub with
/// its link key, a node linked through Noise to it (the agent's initiator, its identity binding checked against the
/// kernel's SPKI) and the real node side of R1 (<see cref="NodeLinkHandler"/>, <see cref="AssetReadHost"/>, an enrolled
/// fixture in a private root). The kernel alone may ask, only for the lab-enrolled pairing, only with the canonical
/// descriptor; nothing but verified bytes is ever answered, and every way of giving up resets the node's channel.
/// </summary>
public sealed class NodeAssetReadRouteTests : IAsyncLifetime
{
    private const string LeafInstallId = "leaf_install_01JLAB0000000000000000000";
    private const int FixtureBytes = 700_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-asset-read-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _node = RemoteId(1);
    private readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly NoiseKeyPair _nodeLinkKey = NoiseKeyPair.Generate();
    private readonly JwtService _jwt = new(JwtOptions());
    private readonly byte[] _png = Png(FixtureBytes, seed: 11);
    private readonly string _fixtureId = Guid.NewGuid().ToString("D") + ".png";
    private readonly ConcurrentQueue<string> _rcLog = new();
    private NodeRegistry _registry = null!;
    private NodeLinkKeyStore _keys = null!;
    private NodeHub _hub = null!;
    private WebApplication _app = null!;
    private NodePaths _paths = null!;
    private AuditLog _audit = null!;
    private AssetReadHost _assets = null!;
    private AssetFixture _fixture = null!;
    private PipedNode? _link;
    private NodeAssetReadPilotConfig? _pilot;

    public Task InitializeAsync()
    {
        _registry = Registry(Path.Combine(_root, "nodes"), trustDirectory: Path.Combine(_root, "node-trust"));
        _keys = new NodeLinkKeyStore(Path.Combine(_root, "node-link-key"), _ => { });
        _hub = NewHub(assetReads: true);
        _app = WebApplication.CreateSlimBuilder().Build();
        _pilot = new NodeAssetReadPilotConfig { NodeId = _node, LeafInstallId = LeafInstallId };

        // The node's side, as `leaf-node lab asset-fixture add --lab-opt-in` and pairing leave it.
        var home = Path.Combine(_root, "node-home");
        _paths = NodePaths.Resolve(name => name == NodePaths.HomeVariable ? home : null,
            _ => throw new InvalidOperationException("an isolated home asks for no OS folder"), OperatingSystem.IsWindows());
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.png");
        File.WriteAllBytes(source, _png);
        var store = new AssetFixtureStore(_paths);
        _fixture = store.Add(_node, source, _fixtureId);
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
        _assets = new AssetReadHost(store, () => pairing, _audit, new NodeLog(_paths.LogFile));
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

    private NodeHub NewHub(bool assetReads)
        => new(_registry, _ => { }, new NodeHubOptions { LinkKeys = _keys, AssetReads = assetReads });

    private NodeAssetReader Reader(TimeSpan? budget = null, TimeSpan? idle = null, int? window = null)
        => new(_registry, _hub, () => _pilot, line => _rcLog.Enqueue(line))
        {
            Budget = budget ?? NodeAssetReader.DefaultBudget,
            Idle = idle ?? NodeAssetReader.DefaultIdle,
            Window = window,
        };

    /// <summary>The node linked to the hub: encrypted to RedCompute's key unless <paramref name="plaintext"/>, listing asset.read.v1 unless told not to.</summary>
    private async Task LinkAsync(bool plaintext = false, bool listAssetRead = true, LinkHandler? handler = null)
    {
        _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = !plaintext }]);
        var nodeHandler = handler ?? new NodeLinkHandler(_node, new NodeReporter(new LocalExecutionHost("node_asset_test"), new NoClis()),
            _audit, new NodeLog(_paths.LogFile), () => "file", assets: _assets);
        _link = new PipedNode(_hub, _node, nodeHandler: nodeHandler, features: AgentIdentity.FeaturesFor(listAssetRead),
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
            ["assetId"] = assetId ?? _fixture.AssetId,
            ["nodeId"] = nodeId ?? _node,
            ["generation"] = generation ?? _fixture.Generation,
            ["size"] = size ?? _fixture.Size,
            ["sha256"] = sha ?? _fixture.Sha256,
            ["operationId"] = operationId ?? "op_" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();

    private sealed record Answer(int Status, IHeaderDictionary Headers, byte[] Body)
    {
        public string? Error => Body.Length > 0 && Body[0] == (byte)'{' ? JsonNode.Parse(Body)?["error"]?.GetValue<string>() : null;
    }

    private async Task<Answer> PostAsync(NodeAssetReader reader, string? body = null, ClaimsPrincipal? user = null,
        CancellationTokenSource? abort = null, IPAddress? peer = null, (string Name, string Value)? header = null)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        NodeAssetReader.MapRoute(app, reader);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == NodeAssetReader.Route);
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user ?? RedLeafService(_jwt) };
        context.Request.Method = "POST";
        context.Connection.RemoteIpAddress = peer ?? IPAddress.Loopback;
        if (header is { } h) context.Request.Headers[h.Name] = h.Value;
        if (abort is not null) context.RequestAborted = abort.Token;
        var bytes = Encoding.UTF8.GetBytes(body ?? Descriptor());
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context).WaitAsync(TimeSpan.FromSeconds(30));
        await app.DisposeAsync();
        return new Answer(context.Response.StatusCode, context.Response.Headers, response.ToArray());
    }

    /// <summary>The node's audit lines for asset reads (one per OPEN that reached <see cref="AssetReadHost"/>).</summary>
    private IReadOnlyList<JsonObject> AssetAudit()
        => _audit.Read().Where(line => line["kind"]?.GetValue<string>() == AssetReadHost.AuditKind).ToList();

    /// <summary>No byte of the fixture in an answer: a JSON error, or nothing at all.</summary>
    private void AssertNoAssetBytes(Answer answer)
    {
        Assert.True(answer.Body.Length < 1024, $"{answer.Body.Length} bytes answered");
        Assert.NotEqual("application/octet-stream", answer.Headers.ContentType.ToString());
        Assert.True(answer.Body.AsSpan().IndexOf(_png.AsSpan(0, 64)) < 0);
    }

    private async Task AssertNodeSettledAsync()
    {
        await WaitAsync(() => _assets.ActiveReads == 0, "the node's read slot to be free");
        await WaitAsync(() => _hub.Server.FindSession(_node) is not { } session || session.OpenChannelCount == 0, "the blob channel to retire");
    }

    internal static byte[] Png(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        byte[] head = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    // ================================================================= the read

    [Fact]
    public async Task The_kernel_gets_exactly_the_fixture_bytes_and_nothing_is_cached()
    {
        await LinkAsync();
        var reader = Reader();

        var answer = await PostAsync(reader);

        Assert.Equal(200, answer.Status);
        Assert.Equal(_png, answer.Body);
        Assert.Equal("application/octet-stream", answer.Headers.ContentType.ToString());
        Assert.Equal(FixtureBytes, answer.Headers.ContentLength);
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        var line = await WaitForAuditAsync(outcome => outcome == "ok");
        Assert.Single(AssetAudit());
        Assert.Contains($"bytes {FixtureBytes}", line["detail"]!.GetValue<string>());
        await AssertNodeSettledAsync();

        // A second request is a second transfer: a fresh grant (the node's replay guard would refuse a reused one).
        var again = await PostAsync(reader);
        Assert.Equal(200, again.Status);
        Assert.Equal(_png, again.Body);
        await WaitAsync(() => AssetAudit().Count(l => l["outcome"]!.GetValue<string>() == "ok") == 2, "the second read's audit line");
    }

    [Fact]
    public void The_route_is_post_only_and_hidden_from_discovery()
    {
        NodeAssetReader.MapRoute(_app, Reader());
        var endpoint = Assert.Single(((IEndpointRouteBuilder)_app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText == NodeAssetReader.Route);
        Assert.Equal("/nodes/internal/asset-read", NodeAssetReader.Route);
        Assert.Equal(["POST"], endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
        Assert.NotNull(endpoint.Metadata.GetMetadata<IExcludeFromDescriptionMetadata>());
    }

    // ================================================================= who may ask

    public static TheoryData<string> Callers => new()
    {
        "no token", "LocalDefault", "owner", "admin", "agent execution token", "plugin service token", "app service token",
        "node ingress identity", "redleaf subject from another client", "kernel with X-Forwarded-For", "kernel with Forwarded",
        "kernel through a proxy header", "kernel from a remote peer",
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Every_caller_but_the_kernel_on_loopback_gets_403_and_no_read(string caller)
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

        var answer = await PostAsync(Reader(), user: user, peer: peer, header: header);

        Assert.Equal(403, answer.Status);
        Assert.Contains(answer.Error, new[] { "service_only", "loopback_required" });
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        AssertNoAssetBytes(answer);
        Assert.Empty(AssetAudit()); // no channel reached the node
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);
    }

    [Fact]
    public void Reading_an_asset_is_the_kernels_alone_and_never_on_node_zero()
    {
        _registry.ApplyKernelNodes([Kernel(_node)]);
        var remote = _registry.Find(_node)!;
        var zero = _registry.Find(LocalId)!;
        var kernel = RedLeafService(_jwt);
        Assert.True(NodeAccess.Allows(kernel, remote, NodeUse.ReadAsset));
        Assert.False(NodeAccess.Allows(kernel, zero, NodeUse.ReadAsset));
        foreach (var other in new[]
                 {
                     LocalDefault(),
                     _jwt.ValidateToken(_jwt.GenerateAccessToken(Owner, "owner@example.test", "Owner", ["admin"]))!,
                     Context(_jwt, IngressToken(_jwt, "agent-1", owner: Owner, app: "nova", actorKind: "agent")).User,
                     _jwt.ValidateToken(_jwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"]))!,
                 })
        {
            // The owner (an admin too) may place on its node, and everyone on node zero: neither reaches ReadAsset.
            Assert.False(NodeAccess.Allows(other, remote, NodeUse.ReadAsset));
            Assert.False(NodeAccess.Allows(other, zero, NodeUse.ReadAsset));
        }
        Assert.True(NodeAccess.Allows(_jwt.ValidateToken(_jwt.GenerateAccessToken(Owner, "o@example.test", "Owner", ["user"]))!, remote, NodeUse.Place));
        Assert.False(NodeAccess.Allows(null, remote, NodeUse.ReadAsset));
    }

    // ================================================================= the lab gate, the node, the body

    public enum Refused
    {
        GateUnset, GateWithoutInstallId, GateNamesAnotherNode, NoLink, PlaintextLink, NodeDidNotListFeature, HubDidNotListFeature,
        Revoked,
    }

    [Theory]
    [InlineData(Refused.GateUnset, 403, "asset_read_pilot_off")]
    [InlineData(Refused.GateWithoutInstallId, 403, "asset_read_pilot_off")]
    [InlineData(Refused.GateNamesAnotherNode, 403, "asset_read_node_not_enrolled")]
    [InlineData(Refused.NoLink, 503, "node_offline")]
    [InlineData(Refused.PlaintextLink, 409, "link_not_encrypted")]
    [InlineData(Refused.NodeDidNotListFeature, 409, "feature_not_negotiated")]
    [InlineData(Refused.HubDidNotListFeature, 409, "feature_not_negotiated")]
    [InlineData(Refused.Revoked, 409, "node_revoked")]
    public async Task A_refused_read_answers_a_typed_error_and_opens_nothing(Refused why, int status, string code)
    {
        switch (why)
        {
            case Refused.GateUnset:
                _pilot = null;
                await LinkAsync();
                break;
            case Refused.GateWithoutInstallId:
                _pilot = new NodeAssetReadPilotConfig { NodeId = _node };
                await LinkAsync();
                break;
            case Refused.GateNamesAnotherNode:
                _pilot = new NodeAssetReadPilotConfig { NodeId = RemoteId(2), LeafInstallId = LeafInstallId };
                await LinkAsync();
                break;
            case Refused.NoLink:
                _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true }]);
                break;
            case Refused.PlaintextLink:
                await LinkAsync(plaintext: true);
                Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetReadV1)); // only the link itself refuses it
                break;
            case Refused.NodeDidNotListFeature:
                await LinkAsync(listAssetRead: false);
                break;
            case Refused.HubDidNotListFeature:
                await _hub.DisposeAsync();
                _hub = NewHub(assetReads: false);
                await LinkAsync();
                break;
            case Refused.Revoked:
                await LinkAsync();
                await _hub.RevokeAsync(_node, "revoked_by_owner");
                break;
        }

        var answer = await PostAsync(Reader());

        Assert.Equal(status, answer.Status);
        Assert.Equal(code, answer.Error);
        AssertNoAssetBytes(answer);
        if (status == 503) Assert.Equal("5", answer.Headers.RetryAfter.ToString());
        Assert.Empty(AssetAudit());
    }

    public static TheoryData<string, string> BadBodies(string fixtureId, string sha, string node) => new()
    {
        { "not json", "not json" },
        { "an array", "[]" },
        { "empty object", "{}" },
        { "a path member", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1","path":"C:\\Users\\x\\a.png"}""" },
        { "a missing member", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}"}""" },
        { "a duplicate member", $$"""{"assetId":"{{fixtureId}}","assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a path-shaped id", $$"""{"assetId":"../{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a stable id", $$"""{"assetId":"stable-{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a non-png id", $$"""{"assetId":"a.jpg","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a size over the pilot cap", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":1048577,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a zero size", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":0,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a size as text", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":"700000","sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a fractional generation", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1.5,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a negative generation", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":-1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "an upper-case hash", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha.ToUpperInvariant()}}","operationId":"op-1"}""" },
        { "a bad node id", $$"""{"assetId":"{{fixtureId}}","nodeId":"node_x","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "a bad operation id", $$"""{"assetId":"{{fixtureId}}","nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op 1/.."}""" },
        { "a comment", $$"""{"assetId":"{{fixtureId}}" /* x */,"nodeId":"{{node}}","generation":1,"size":700000,"sha256":"{{sha}}","operationId":"op-1"}""" },
        { "an oversized body", "{\"pad\":\"" + new string('x', 5000) + "\"}" },
    };

    [Fact]
    public async Task A_body_that_is_not_exactly_the_descriptor_is_400_and_opens_nothing()
    {
        await LinkAsync();
        var reader = Reader();
        foreach (var (name, body) in BadBodies(_fixtureId, _fixture.Sha256, _node).Select(row => ((string)row[0], (string)row[1])))
        {
            var answer = await PostAsync(reader, body);
            Assert.True(answer.Status == 400, $"{name}: {answer.Status}");
            Assert.Equal("invalid_descriptor", answer.Error);
            AssertNoAssetBytes(answer);
            Assert.DoesNotContain("Users", Encoding.UTF8.GetString(answer.Body));
        }
        Assert.Empty(AssetAudit());

        // The same reader then serves a correct descriptor.
        Assert.Equal(_png, (await PostAsync(reader)).Body);
    }

    // ================================================================= integrity

    public enum Mismatch { Hash, Size, Generation, OtherEnrolledId }

    [Theory]
    [InlineData(Mismatch.Hash, AssetReadErrors.IntegrityMismatch)]
    [InlineData(Mismatch.Size, AssetReadErrors.IntegrityMismatch)]
    [InlineData(Mismatch.Generation, AssetReadErrors.GenerationMismatch)]
    [InlineData(Mismatch.OtherEnrolledId, AssetReadErrors.NotEnrolled)]
    public async Task A_descriptor_the_node_does_not_hold_gets_no_bytes(Mismatch mismatch, string code)
    {
        await LinkAsync();
        var body = mismatch switch
        {
            Mismatch.Hash => Descriptor(sha: Convert.ToHexStringLower(SHA256.HashData("another file"u8))),
            Mismatch.Size => Descriptor(size: FixtureBytes - 1),
            Mismatch.Generation => Descriptor(generation: _fixture.Generation + 1),
            _ => Descriptor(assetId: Guid.NewGuid() + ".png"),
        };

        var answer = await PostAsync(Reader(), body);

        Assert.Equal(502, answer.Status);
        Assert.Equal(code, answer.Error);
        AssertNoAssetBytes(answer);
        await WaitForAuditAsync(outcome => outcome == code); // written as the node's read ends, maybe after its RESET arrived
        Assert.Equal(code, Assert.Single(AssetAudit())["outcome"]!.GetValue<string>());
        Assert.Contains(_rcLog, line => line.StartsWith("[AssetRead] ", StringComparison.Ordinal) && line.EndsWith(": " + code, StringComparison.Ordinal));
        await AssertNodeSettledAsync();
    }

    public enum Lie { OtherBytesWithTheirOwnTrailer, FewerBytesThanTheTrailer, MoreBytesThanTheDescriptor }

    /// <summary>A node that accepts the read and sends what it likes: only the descriptor's length and hash let bytes through.</summary>
    [Theory]
    [InlineData(Lie.OtherBytesWithTheirOwnTrailer, AssetReadErrors.IntegrityMismatch)]
    [InlineData(Lie.FewerBytesThanTheTrailer, AssetReadErrors.Truncated)]
    [InlineData(Lie.MoreBytesThanTheDescriptor, AssetReadErrors.IntegrityMismatch)]
    public async Task Bytes_that_differ_from_the_descriptor_are_never_answered(Lie lie, string code)
    {
        var lying = new LyingNode(lie, _png);
        await LinkAsync(handler: lying);

        var answer = await PostAsync(Reader());

        Assert.Equal(502, answer.Status);
        Assert.Equal(code, answer.Error);
        AssertNoAssetBytes(answer);
        Assert.Equal(1, lying.Opens);
        Assert.Contains(_rcLog, line => line.Contains(_fixture.AssetId, StringComparison.Ordinal) && line.Contains($"generation {_fixture.Generation}")
                                        && line.Contains(code, StringComparison.Ordinal));
        Assert.DoesNotContain(_rcLog, line => line.Contains(_root, StringComparison.OrdinalIgnoreCase));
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
                        ? new ForwardTrailer(real.Length, Convert.ToHexStringLower(SHA256.HashData(real)))
                        : new ForwardTrailer(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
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

    // ================================================================= giving up

    /// <summary>Holds a transfer after its first chunk until the read's token is cancelled.</summary>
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
        var reader = Reader();
        reader.BeforeOpen = _ =>
        {
            abort.Cancel(); // the kernel gives up after the grant is minted, as the OPEN goes out
            return Task.CompletedTask;
        };

        var answer = await PostAsync(reader, abort: abort);

        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        // The node either never saw the OPEN or saw it reset: no read completed, nothing was sent.
        Assert.DoesNotContain(AssetAudit(), line => line["outcome"]!.GetValue<string>() == "ok");
        Assert.All(AssetAudit(), line => Assert.Contains("bytes 0", line["detail"]!.GetValue<string>()));
        Assert.Contains(_rcLog, line => line.EndsWith(": client_aborted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_abort_mid_transfer_resets_the_channel_the_node_closes_its_file_and_nothing_is_answered()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var reader = Reader(window: 16 * 1024);
        var (hold, firstChunk) = HoldAfterFirstChunk();
        reader.AfterChunk = hold;

        var request = PostAsync(reader, abort: abort);
        await firstChunk.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, _assets.ActiveReads); // the node holds the file open, blocked on the window
        abort.Cancel();
        var answer = await request;

        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Equal("reset:" + LinkErrorCodes.Closed, line["outcome"]!.GetValue<string>());
        Assert.InRange(long.Parse(line["detail"]!.GetValue<string>().Split("bytes ")[1]), 1, FixtureBytes - 1);
        AssertFileClosed();
    }

    [Fact]
    public async Task An_abort_after_verification_answers_nothing_and_leaves_the_node_settled()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var reader = Reader();
        reader.AfterVerified = _ =>
        {
            abort.Cancel();
            return Task.CompletedTask;
        };

        var answer = await PostAsync(reader, abort: abort);

        // The node had already sent everything and closed (its trailer is what verification needed): there is no
        // channel left to reset. What matters is that the verified bytes were not written to a gone kernel.
        Assert.Empty(answer.Body);
        await AssertNodeSettledAsync();
        await WaitForAuditAsync(outcome => outcome == "ok");
        Assert.Equal("ok", Assert.Single(AssetAudit())["outcome"]!.GetValue<string>());
        Assert.Contains(_rcLog, line => line.EndsWith(": client_aborted", StringComparison.Ordinal));
        AssertFileClosed();
    }

    [Fact]
    public async Task The_request_budget_resets_the_channel_and_answers_504_without_bytes()
    {
        await LinkAsync();
        var reader = Reader(budget: TimeSpan.FromMilliseconds(800), idle: TimeSpan.FromSeconds(20), window: 16 * 1024);
        (reader.AfterChunk, _) = HoldAfterFirstChunk();

        var answer = await PostAsync(reader);

        Assert.Equal(504, answer.Status);
        Assert.Equal("asset_read_budget_exceeded", answer.Error);
        AssertNoAssetBytes(answer);
        await AssertNodeSettledAsync();
        Assert.Equal("reset:" + LinkErrorCodes.Closed, (await WaitForAuditAsync(o => o.StartsWith("reset:", StringComparison.Ordinal)))["outcome"]!.GetValue<string>());
        AssertFileClosed();
    }

    [Fact]
    public async Task The_idle_bound_resets_the_channel_and_answers_504_without_bytes()
    {
        await LinkAsync();
        var reader = Reader(budget: TimeSpan.FromSeconds(20), idle: TimeSpan.FromMilliseconds(800), window: 16 * 1024);
        (reader.AfterChunk, _) = HoldAfterFirstChunk();

        var answer = await PostAsync(reader);

        Assert.Equal(504, answer.Status);
        Assert.Equal("asset_read_idle_timeout", answer.Error);
        AssertNoAssetBytes(answer);
        await AssertNodeSettledAsync();
        Assert.Equal("reset:" + LinkErrorCodes.Closed, (await WaitForAuditAsync(o => o.StartsWith("reset:", StringComparison.Ordinal)))["outcome"]!.GetValue<string>());
        AssertFileClosed();
    }

    [Fact]
    public async Task A_second_concurrent_read_from_the_node_is_refused_busy()
    {
        await LinkAsync();
        using var abort = new CancellationTokenSource();
        var reader = Reader(window: 16 * 1024);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = 1;
        reader.AfterChunk = async (_, ct) =>
        {
            if (Volatile.Read(ref holding) == 0) return;
            first.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var held = PostAsync(reader, abort: abort);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var busy = await PostAsync(reader);
        Assert.Equal(429, busy.Status);
        Assert.Equal("asset_read_busy", busy.Error);
        Assert.Equal("1", busy.Headers.RetryAfter.ToString());
        AssertNoAssetBytes(busy);
        Assert.Empty(AssetAudit()); // the held read is still in flight (audited when it ends) and the refused one never reached the node
        Assert.Equal(1, _assets.ActiveReads);

        Volatile.Write(ref holding, 0);
        abort.Cancel();
        Assert.Empty((await held).Body);
        await AssertNodeSettledAsync();

        // The slot is free again: the next read is served.
        var next = await PostAsync(reader);
        Assert.Equal(200, next.Status);
        Assert.Equal(_png, next.Body);
    }

    private async Task<JsonObject> WaitForAuditAsync(Func<string, bool> outcome)
    {
        await WaitAsync(() => AssetAudit().Any(line => outcome(line["outcome"]!.GetValue<string>())), "the node's audit line");
        return AssetAudit().First(line => outcome(line["outcome"]!.GetValue<string>()));
    }

    /// <summary>The node no longer holds the fixture: on Windows it opens exclusively.</summary>
    private void AssertFileClosed()
    {
        var path = Path.Combine(new AssetFixtureStore(_paths).FilesFolder(_node), _fixtureId);
        new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
    }

    /// <summary>A probe runner that finds no CLI and starts nothing.</summary>
    private sealed class NoClis : IProbeRunner
    {
        public Task<ProbeOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
            TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new ProbeOutput(false, -1, "", "not installed"));
    }
}
