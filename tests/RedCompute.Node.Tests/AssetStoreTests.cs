using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Credentials;
using RedCompute.Node.Link;
using RedCompute.Node.Pairing;
using RedCompute.Node.Reports;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// The node side of <c>asset.store.v1</c> (S8 R1's read pilot, generalized by the product surface to a store of many
/// files with read, write and delete), over a real in-process link encrypted with Noise (NodeHub's responder, the
/// agent's initiator): the owner's switch and quota, one operation per server-opened <c>blob</c> channel under a grant
/// the test controller signs with the link key the node pinned, every refusal with a typed code, zero bytes and nothing
/// stored, handle-based confinement for reads and for the write's temporary file and rename target, and a RESET that
/// stops an operation and leaves nothing behind.
/// </summary>
public sealed class AssetStoreTests : IAsyncLifetime
{
    private const string NodeId = NodeAgentLinkTests.NodeId;
    private const string LeafInstallId = "leaf_install_01JTEST";
    private const int AssetBytes = 700_000;
    private const long Quota = 256L * 1024 * 1024;

    private readonly NodeHome _home = new("asset");
    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly string _outside;
    private readonly byte[] _png = Png(AssetBytes, seed: 7);
    private readonly string _assetId = Guid.NewGuid().ToString("D") + ".png";
    private LinkServer? _server;
    private ServerSide? _side;
    private (NodeAgent Agent, Task Run, CancellationTokenSource Stop)? _running;
    private int _jti;

    public AssetStoreTests()
    {
        _outside = Path.Combine(_home.Root, "outside");
        Directory.CreateDirectory(_outside);
    }

    public Task InitializeAsync() => PairPinnedAsync();

    public async Task DisposeAsync()
    {
        if (_running is { } running)
        {
            running.Stop.Cancel();
            await running.Agent.DisposeAsync();
            try { await running.Run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
        }
        if (_server is not null) await _server.DisposeAsync();
        _controller.Dispose();
        _home.Dispose(); // a recursive delete removes a junction or symlink left behind, never its target
    }

    // ================================================================= the rig

    /// <summary>One stored file as the kernel names it: id, generation, bytes.</summary>
    private sealed record Asset(string Id, long Generation, byte[] Bytes)
    {
        public long Size => Bytes.Length;
        public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Bytes));
    }

    /// <summary>A pinned pairing as pair leaves it: identity and link keys, the controller key pinned, the Leaf's install id.</summary>
    private async Task PairPinnedAsync()
    {
        await LinkedAgent.PairLocallyAsync(_home);
        var env = _home.Environment();
        var state = env.StateStore.Load();
        var pairing = state.Pairing!;
        new FileKeyStore(_home.Paths).CreateLinkKey(pairing.KeyRef, pairing.ServerOrigin, pairing.NodeId).Dispose();
        var info = NodeLinkKeyInfo.For(_controller.PublicKey);
        env.StateStore.Save(state with
        {
            Pairing = pairing with { ServerInstallId = LeafInstallId, LinkPin = new NodeLinkPin(info.PublicKey, info.Fingerprint, info.KeyId, DateTimeOffset.UtcNow) },
        });
    }

    /// <summary>
    /// Pairs again the way <c>leaf-node pair</c> does (S8 R3a), against a kernel whose answer pins the controller key as
    /// the server link key and carries <paramref name="serverInstallId"/> (none when null), replacing the rig's pairing.
    /// </summary>
    private async Task PairThroughKernelAsync(string? serverInstallId)
    {
        var info = NodeLinkKeyInfo.For(_controller.PublicKey);
        var http = new StubHttp((request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != NodeServerClient.PairPath)
                return PairingTests.Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            var answer = new JsonObject
            {
                ["nodeId"] = NodeId,
                ["fingerprint"] = NodeCrypto.Fingerprint(Convert.FromBase64String(JsonNode.Parse(body)!["publicKey"]!.GetValue<string>())),
                ["linkKey"] = new JsonObject
                {
                    ["protocol"] = info.Protocol, ["publicKey"] = info.PublicKey, ["fingerprint"] = info.Fingerprint, ["keyId"] = info.KeyId,
                },
            };
            if (serverInstallId is not null) answer["serverInstallId"] = serverInstallId;
            return PairingTests.Json(HttpStatusCode.Created, answer);
        });
        var env = _home.Environment(server: () => new NodeServerClient(http));
        env.StateStore.Save(NodeState.Empty);
        Assert.Equal(0, await new NodeCommands(env, new StringWriter())
            .RunAsync(["pair", "--server", "https://leaf.example.test", "--code", "ABCD-EFGH"], CancellationToken.None));
        Assert.Equal(serverInstallId, env.StateStore.Load().Pairing!.ServerInstallId);
    }

    private AssetStore Store => new(_home.Paths);
    private string FilesFolder => Store.FilesFolder(NodeId);
    private string AssetPath => Path.Combine(FilesFolder, _assetId);

    private void EnableStore(long quota = Quota) => Store.Enable(NodeId, quota);

    /// <summary>A file the store holds, put there directly (as a finished write leaves it).</summary>
    private Asset Seed(byte[]? bytes = null, string? id = null, long generation = 1)
    {
        var asset = new Asset(id ?? _assetId, generation, bytes ?? _png);
        if (!Store.IsEnabled(NodeId)) EnableStore();
        File.WriteAllBytes(Path.Combine(FilesFolder, asset.Id), asset.Bytes);
        Store.RecordWrite(NodeId, asset.Id, new StoredAsset(generation, asset.Size, asset.Sha256, DateTimeOffset.UtcNow,
            AssetBlocks.BlockSize, AssetBlocks.RootOf(asset.Bytes)));
        return asset;
    }

    private Asset NewAsset(int length = AssetBytes, int seed = 11, long generation = 1, string? id = null) =>
        new(id ?? _assetId, generation, Png(length, seed));

    /// <summary>Nothing of <paramref name="id"/> is in the store: no manifest entry, no file, no temporary file.</summary>
    private void AssertNothingStored(string id)
    {
        Assert.False(Store.Load(NodeId).Assets.ContainsKey(id));
        Assert.Empty(Directory.GetFiles(FilesFolder, id + "*"));
        Assert.Empty(Directory.GetFiles(FilesFolder, "." + id + "*"));
    }

    private byte[] NodeSpki()
    {
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        using var key = new FileKeyStore(_home.Paths).Open(pairing.KeyRef, pairing.ServerOrigin)!;
        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>NodeHub in miniature: the controller key answers the Noise handshake and the server lists asset.store.v1.</summary>
    private async Task<LinkSession> StartAsync()
    {
        _server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => _side = new ServerSide(),
            Features = [.. LinkedAgent.Phase4Features, LinkFeatures.AssetStoreV1],
            Secure = async (transport, nodeId, ct) => (await NoiseLink.AcceptAsync(transport, new NoiseResponderOptions
            {
                NodeId = nodeId,
                LocalStatics = [_controller],
                Verify = (binding, payload, _) => ValueTask.FromResult(NoiseBinding.Verify(NodeSpki(), binding, payload)),
                AllowPlaintext = _ => ValueTask.FromResult(false),
            }, ct)).Transport,
        });
        var server = _server;
        var env = _home.Environment(dial: (pairing, key) => token =>
        {
            var (node, hub) = LinkPipe.Create();
            _ = server.RunAsync(hub, pairing.NodeId, CancellationToken.None);
            return Task.FromResult(node);
        });
        var agent = new NodeAgent(env);
        var stop = new CancellationTokenSource();
        _running = (agent, agent.RunAsync(stop.Token), stop);
        await Wait.UntilAsync(() => server.IsOnline(NodeId) && agent.Client?.Status == LinkClientStatus.Online, "the encrypted link");
        return server.FindSession(NodeId)!;
    }

    private NodeAgent Agent => _running!.Value.Agent;

    /// <summary>The owner changed the store: the agent sets the link up again; the new session.</summary>
    private async Task<LinkSession> RelinkAsync()
    {
        var before = _server!.FindSession(NodeId)!.LinkSessionId;
        Agent.AssetsChanged();
        await Wait.UntilAsync(() => _server.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before
                                    && Agent.Client?.Status == LinkClientStatus.Online, "the new link");
        return _server.FindSession(NodeId)!;
    }

    private Task IdleAsync() => Wait.UntilAsync(() => Agent.Assets.ActiveOperations == 0, "the operation's slot");

    private AssetGrant Grant(LinkSession session, Asset asset, string verb = AssetGrant.ReadVerb, string? assetId = null, string? op = null,
        string? jti = null, long? generation = null, long? size = null, string? sha = null, int notBefore = 0, int lifetime = 30,
        string? nodeId = null, string? leaf = null, string? keyId = null, string? linkSessionId = null, NoiseKeyPair? key = null,
        string? blockListRoot = null)
    {
        var binding = new AssetGrantBinding(nodeId ?? NodeId, leaf ?? LeafInstallId, keyId ?? NodeLinkKeyInfo.For(_controller.PublicKey).KeyId,
            linkSessionId ?? session.LinkSessionId);
        var now = DateTimeOffset.UtcNow;
        var n = Interlocked.Increment(ref _jti);
        var delete = verb == AssetGrant.DeleteVerb;
        return AssetGrant.Issue(key ?? _controller, binding, verb, op ?? $"op-{n}", assetId ?? asset.Id, generation ?? asset.Generation,
            size ?? (delete ? 0 : asset.Size), sha ?? (delete ? AssetGrant.EmptySha256 : asset.Sha256), jti ?? $"jti-{n}",
            now.AddSeconds(notBefore), now.AddSeconds(notBefore + lifetime),
            verb == AssetGrant.WriteVerb ? AssetBlocks.BlockSize : null,
            verb == AssetGrant.WriteVerb ? blockListRoot ?? AssetBlocks.RootOf(asset.Bytes) : null);
    }

    private static string OpFor(string verb) => verb switch
    {
        AssetGrant.ReadVerb => AssetOps.Read,
        AssetGrant.WriteVerb => AssetOps.Write,
        _ => AssetOps.Delete,
    };

    private static AssetOpen Open(AssetGrant grant) =>
        grant.Verb == AssetGrant.WriteVerb ? AssetOpen.ForWrite(grant) : new(OpFor(grant.Verb), grant.AssetId, grant.OperationId, grant);

    private static async Task<(AssetTransferResult? Result, string? Code, byte[] Bytes)> ReadAsync(LinkSession session, AssetOpen open,
        CancellationToken ct = default, int? window = null, Stream? destination = null)
    {
        var received = destination ?? new MemoryStream();
        try
        {
            var result = await AssetStoreClient.ReadAsync(session, open, received, ct, window).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return (result, null, (received as MemoryStream)?.ToArray() ?? []);
        }
        catch (AssetException refused)
        {
            return (null, refused.Code, (received as MemoryStream)?.ToArray() ?? []);
        }
    }

    /// <summary>The message of the last write the node refused (the block index of a bad block is in it).</summary>
    private string? _refusal;

    /// <summary>Sends <paramref name="list"/> (default: <paramref name="body"/>'s own block list), then <paramref name="body"/>.</summary>
    private async Task<(AssetTransferResult? Result, string? Code)> WriteAsync(LinkSession session, AssetOpen open, byte[] body,
        CancellationToken ct = default, Func<long, CancellationToken, Task>? progress = null, byte[]? list = null)
    {
        try
        {
            return (await AssetStoreClient.WriteAsync(session, open, list ?? AssetBlocks.HashList(body), new MemoryStream(body), ct, progress: progress)
                .WaitAsync(TimeSpan.FromSeconds(30), ct), null);
        }
        catch (AssetException refused)
        {
            _refusal = refused.Message;
            return (null, refused.Code);
        }
    }

    private Task<(AssetTransferResult? Result, string? Code)> WriteAsync(LinkSession session, Asset asset) =>
        WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes);

    private async Task<(bool? Deleted, string? Code)> DeleteAsync(LinkSession session, Asset asset, long? generation = null)
    {
        try
        {
            return (await AssetStoreClient.DeleteAsync(session, Open(Grant(session, asset, AssetGrant.DeleteVerb, generation: generation)),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)), null);
        }
        catch (AssetException refused)
        {
            return (null, refused.Code);
        }
    }

    /// <summary>The <paramref name="count"/>-th audit line with this outcome (waited for).</summary>
    private async Task<JsonObject> AuditLineAsync(string outcome, int count = 1)
    {
        static bool Matches(JsonObject l, string outcome) =>
            l["kind"]!.GetValue<string>() == AssetStoreHost.AuditKind && l["outcome"]!.GetValue<string>() == outcome;
        var lines = await Wait.AuditAsync(_home.Environment().Audit, a => a.Count(l => Matches(l, outcome)) >= count);
        var matching = lines.Where(l => Matches(l, outcome)).ToList();
        Assert.True(matching.Count >= count, $"{count} audit line(s) {outcome}, found {matching.Count}");
        return matching[count - 1];
    }

    private IEnumerable<JsonObject> StoreReports() => TimedStoreReports().Select(r => r.Store);

    private IEnumerable<(DateTime At, JsonObject Store)> TimedStoreReports() =>
        _side?.TimedReports.Where(r => r.Report["assetStore"] is JsonObject).Select(r => (r.At, r.Report["assetStore"]!.AsObject())) ?? [];

    /// <summary>A PNG signature and IHDR chunk header, then seeded bytes.</summary>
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
    public async Task One_valid_read_returns_exactly_the_stored_bytes_and_a_matching_trailer()
    {
        var asset = Seed();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));

        Assert.Null(code);
        Assert.Equal(_png, bytes);
        Assert.Equal(new AssetTransferResult(_png.Length, asset.Sha256), result);
        var line = await AuditLineAsync("ok");
        Assert.Equal(AssetGrant.ReadVerb, line["name"]!.GetValue<string>());
        Assert.Contains($"asset {_assetId}", line["detail"]!.GetValue<string>());
        Assert.Contains($"bytes {AssetBytes}", line["detail"]!.GetValue<string>());
        await IdleAsync();

        // A second read with a fresh grant works too.
        var (again, _, second) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.NotNull(again);
        Assert.Equal(_png, second);
    }

    [Fact]
    public async Task Reads_over_one_mebibyte_are_exact_and_several_files_are_kept_apart()
    {
        var large = Seed(Png(5 * 1024 * 1024 + 3, seed: 21));
        var small = Seed(Png(1000, seed: 22), id: Guid.NewGuid().ToString("N") + ".jpg", generation: 4);
        var session = await StartAsync();

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, large)));
        Assert.Null(code);
        Assert.Equal(large.Bytes, bytes);
        Assert.Equal(large.Size, result!.Bytes);
        await IdleAsync();
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, small)));
        Assert.Null(code);
        Assert.Equal(small.Bytes, bytes);
        Assert.Equal(2, Store.Figures(NodeId).Files);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_node_paired_with_a_leaf_install_id_is_read_and_one_paired_without_is_refused(bool kernelSentIt)
    {
        await PairThroughKernelAsync(kernelSentIt ? PairingTests.LeafInstallId : null);
        var asset = Seed();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset, leaf: PairingTests.LeafInstallId)));

        if (kernelSentIt)
        {
            Assert.Null(code);
            Assert.Equal(_png, bytes);
            Assert.NotNull(result);
        }
        else
        {
            Assert.Null(result);
            Assert.Equal(AssetErrors.GrantMismatch, code);
            Assert.Empty(bytes);
            Assert.Contains("bytes 0", (await AuditLineAsync(AssetErrors.GrantMismatch))["detail"]!.GetValue<string>());
        }
        // The running agent and its link left the pairing's record as pairing wrote it.
        Assert.Equal(kernelSentIt ? PairingTests.LeafInstallId : null, _home.Environment().StateStore.Load().Pairing!.ServerInstallId);
    }

    public enum Denial
    {
        WrongNode, WrongLeaf, WrongControllerKeyId, WrongLinkSession, RequestNamesAnotherAsset, RequestNamesAnotherOperation,
        WriteGrantOpensRead, DeleteGrantOpensRead, ReadGrantOpensWrite,
        WrongGeneration, WrongSize, WrongHash, BadSignature, WrongDomain, SessionCommandSignature, Expired, NotYetValid, Overlong,
        UnknownId, PathShapedId, DotDotId, StreamId, ShortNameId, DriveId,
    }

    [Theory]
    [InlineData(Denial.WrongNode, AssetErrors.GrantMismatch)]
    [InlineData(Denial.WrongLeaf, AssetErrors.GrantMismatch)]
    [InlineData(Denial.WrongControllerKeyId, AssetErrors.GrantMismatch)]
    [InlineData(Denial.WrongLinkSession, AssetErrors.GrantMismatch)]
    [InlineData(Denial.RequestNamesAnotherAsset, AssetErrors.GrantMismatch)]
    [InlineData(Denial.RequestNamesAnotherOperation, AssetErrors.GrantMismatch)]
    [InlineData(Denial.WriteGrantOpensRead, AssetErrors.BadRequest)] // a write grant's block fields make it no read request at all
    [InlineData(Denial.DeleteGrantOpensRead, AssetErrors.GrantMismatch)]
    [InlineData(Denial.ReadGrantOpensWrite, AssetErrors.BadRequest)] // a write request needs a grant with block fields
    [InlineData(Denial.WrongGeneration, AssetErrors.GenerationMismatch)]
    [InlineData(Denial.WrongSize, AssetErrors.IntegrityMismatch)]
    [InlineData(Denial.WrongHash, AssetErrors.IntegrityMismatch)]
    [InlineData(Denial.BadSignature, AssetErrors.GrantInvalid)]
    [InlineData(Denial.WrongDomain, AssetErrors.GrantInvalid)]
    [InlineData(Denial.SessionCommandSignature, AssetErrors.GrantInvalid)]
    [InlineData(Denial.Expired, AssetErrors.GrantExpired)]
    [InlineData(Denial.NotYetValid, AssetErrors.GrantNotYetValid)]
    [InlineData(Denial.Overlong, AssetErrors.GrantInvalid)]
    [InlineData(Denial.UnknownId, AssetErrors.Missing)]
    [InlineData(Denial.PathShapedId, AssetErrors.IdInvalid)]
    [InlineData(Denial.DotDotId, AssetErrors.IdInvalid)]
    [InlineData(Denial.StreamId, AssetErrors.IdInvalid)]
    [InlineData(Denial.ShortNameId, AssetErrors.IdInvalid)]
    [InlineData(Denial.DriveId, AssetErrors.IdInvalid)]
    public async Task A_refused_read_gets_a_typed_error_zero_bytes_and_an_audit_line(Denial denial, string expected)
    {
        var asset = Seed();
        var session = await StartAsync();
        using var other = NoiseKeyPair.Generate();
        var valid = Grant(session, asset);
        var open = denial switch
        {
            Denial.WrongNode => Open(Grant(session, asset, nodeId: "node_01JOTHEROTHEROTHEROTHEROT")),
            Denial.WrongLeaf => Open(Grant(session, asset, leaf: "leaf_install_other")),
            Denial.WrongControllerKeyId => Open(Grant(session, asset, keyId: NodeLinkKeyInfo.For(other.PublicKey).KeyId)),
            Denial.WrongLinkSession => Open(Grant(session, asset, linkSessionId: "ls_another_link")),
            Denial.RequestNamesAnotherAsset => new AssetOpen(AssetOps.Read, Guid.NewGuid() + ".png", valid.OperationId, valid),
            Denial.RequestNamesAnotherOperation => new AssetOpen(AssetOps.Read, valid.AssetId, "op-other", valid),
            Denial.WriteGrantOpensRead => Open(Grant(session, asset, AssetGrant.WriteVerb)) with { Op = AssetOps.Read, BlockSize = null, BlockListRoot = null },
            Denial.DeleteGrantOpensRead => Open(Grant(session, asset, AssetGrant.DeleteVerb)) with { Op = AssetOps.Read },
            Denial.ReadGrantOpensWrite => Open(valid) with { Op = AssetOps.Write, BlockSize = AssetBlocks.BlockSize, BlockListRoot = asset.Sha256 },
            Denial.WrongGeneration => Open(Grant(session, asset, generation: asset.Generation + 1)),
            Denial.WrongSize => Open(Grant(session, asset, size: asset.Size - 1)),
            Denial.WrongHash => Open(Grant(session, asset, sha: Convert.ToHexStringLower(SHA256.HashData("other"u8)))),
            Denial.BadSignature => Open(Grant(session, asset, key: other)),
            Denial.WrongDomain => Open(valid with
            {
                Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(valid.SigningBytes("leaf.node-link.ai-session.command.v1"))),
            }),
            Denial.SessionCommandSignature => Open(valid with
            {
                Signature = NodeLinkKeyInfo.Base64Url(SessionRuntimeGrant.Issue(_controller,
                    new SessionRuntimeScope(NodeId, "rt-1", "s-1", 0, "owner", "scope"), SessionRuntimeOperation.Inspect, valid.OperationId,
                    DateTimeOffset.UtcNow.AddSeconds(30), [1]).Signature),
            }),
            Denial.Expired => Open(Grant(session, asset, notBefore: -40, lifetime: 30)),
            Denial.NotYetValid => Open(Grant(session, asset, notBefore: 30, lifetime: 20)),
            Denial.Overlong => Open(valid with { ExpiresAt = valid.NotBefore + 120 }),
            Denial.UnknownId => Open(Grant(session, asset, assetId: Guid.NewGuid() + ".png")),
            Denial.PathShapedId => Open(Grant(session, asset, assetId: "files/" + _assetId)),
            Denial.DotDotId => Open(Grant(session, asset, assetId: "..\\..\\node.json")),
            Denial.StreamId => Open(Grant(session, asset, assetId: _assetId + ":secret")),
            Denial.ShortNameId => Open(Grant(session, asset, assetId: "FIXTUR~1.PNG")),
            Denial.DriveId => Open(Grant(session, asset, assetId: "C:\\Windows\\win.ini")),
            _ => throw new ArgumentOutOfRangeException(nameof(denial)),
        };

        var (result, code, bytes) = await ReadAsync(session, open);

        Assert.Null(result);
        Assert.Equal(expected, code);
        Assert.Empty(bytes);
        var line = await AuditLineAsync(expected);
        Assert.Contains("bytes 0", line["detail"]!.GetValue<string>());
        Assert.DoesNotContain("win.ini", line.ToJsonString());
        Assert.DoesNotContain("node.json", line.ToJsonString());

        // The refusal spent nothing a valid read needs, changed nothing, and the node still serves the file.
        await IdleAsync();
        Assert.Equal(asset.Generation, Store.Load(NodeId).Assets[asset.Id].Generation);
        var (ok, _, served) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.NotNull(ok);
        Assert.Equal(_png, served);
    }

    [Fact]
    public async Task A_replayed_jti_or_operation_id_gets_no_bytes()
    {
        var asset = Seed();
        var session = await StartAsync();
        var first = Grant(session, asset, op: "op-once", jti: "jti-once");
        Assert.NotNull((await ReadAsync(session, Open(first))).Result);
        await IdleAsync();

        foreach (var replay in new[] { first, Grant(session, asset, op: "op-once", jti: "jti-fresh"), Grant(session, asset, op: "op-fresh", jti: "jti-once") })
        {
            var (result, code, bytes) = await ReadAsync(session, Open(replay));
            Assert.Null(result);
            Assert.Equal(AssetErrors.GrantReplayed, code);
            Assert.Empty(bytes);
        }
        // A write or delete cannot reuse a read's operation id either.
        var (written, writeCode) = await WriteAsync(session, Open(Grant(session, NewAsset(), AssetGrant.WriteVerb, op: "op-once")), NewAsset().Bytes);
        Assert.Null(written);
        Assert.Equal(AssetErrors.GrantReplayed, writeCode);
        await AuditLineAsync(AssetErrors.GrantReplayed, 4);
    }

    [Fact]
    public async Task At_most_two_operations_run_at_once_and_a_third_is_refused_busy()
    {
        var asset = Seed();
        var session = await StartAsync();
        var gates = new[] { new GatedStream(), new GatedStream() };
        var reads = gates.Select(gate => AssetStoreClient.ReadAsync(session, Open(Grant(session, asset)), gate, CancellationToken.None, window: 16 * 1024)).ToArray();
        await Task.WhenAll(gates.Select(g => g.FirstWrite)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AssetStoreHost.MaxConcurrent, Agent.Assets.ActiveOperations);

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.Busy, code);
        Assert.Empty(bytes);
        var (written, writeCode) = await WriteAsync(session, NewAsset(id: Guid.NewGuid().ToString("N") + ".png"));
        Assert.Equal(AssetErrors.Busy, writeCode);
        Assert.Null(written);

        foreach (var gate in gates) gate.Release();
        await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(30));
        await IdleAsync();
        Assert.NotNull((await ReadAsync(session, Open(Grant(session, asset)))).Result);
    }

    // ================================================================= the write

    [Fact]
    public async Task A_write_publishes_exactly_the_granted_bytes_records_them_and_reads_back()
    {
        EnableStore();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));
        var asset = NewAsset(1_500_000);

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(code);
        var root = AssetBlocks.RootOf(asset.Bytes);
        Assert.Equal(new AssetTransferResult(asset.Size, asset.Sha256, AssetBlocks.BlockSize, root), result);
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder)); // no temporary file left
        var stored = Store.Load(NodeId).Assets[asset.Id];
        Assert.Equal((1L, asset.Size, asset.Sha256, (long?)AssetBlocks.BlockSize, root),
            (stored.Generation, stored.Size, stored.Sha256, stored.BlockSize, stored.BlockListRoot));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Store.StateFile(NodeId)))!["assets"]![asset.Id]!;
        Assert.Equal(root, json["blockListRoot"]!.GetValue<string>());
        Assert.Equal(AssetBlocks.BlockSize, json["blockSize"]!.GetValue<long>());
        var line = await AuditLineAsync("ok");
        Assert.Equal(AssetGrant.WriteVerb, line["name"]!.GetValue<string>());
        Assert.Contains($"generation 1 bytes {asset.Size}", line["detail"]!.GetValue<string>());
        await IdleAsync();

        var (read, _, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.NotNull(read);
        Assert.Equal(asset.Bytes, bytes);
        await IdleAsync();

        // A newer generation replaces it; the old generation no longer reads.
        var next = NewAsset(300_000, seed: 12, generation: 2);
        (result, code) = await WriteAsync(session, next);
        Assert.Null(code);
        Assert.Equal(next.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(2, Store.Load(NodeId).Assets[asset.Id].Generation);
        Assert.Equal(300_000, Store.Load(NodeId).UsedBytes);
        await IdleAsync();
        Assert.Equal(AssetErrors.GenerationMismatch, (await ReadAsync(session, Open(Grant(session, asset)))).Code);
    }

    [Fact]
    public async Task The_same_generation_with_the_same_bytes_is_already_stored_and_nothing_is_rewritten()
    {
        var asset = Seed();
        var session = await StartAsync();
        var before = File.GetLastWriteTimeUtc(AssetPath);

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(result);
        Assert.Equal(AssetErrors.AlreadyStored, code); // RedCompute's route counts this as done
        Assert.Equal(before, File.GetLastWriteTimeUtc(AssetPath));
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Single(Directory.GetFiles(FilesFolder));
        await AuditLineAsync(AssetErrors.AlreadyStored);
    }

    [Fact]
    public async Task An_older_generation_or_the_same_generation_with_other_bytes_is_stale()
    {
        var asset = Seed(generation: 2);
        var session = await StartAsync();

        foreach (var stale in new[] { NewAsset(generation: 1), NewAsset(generation: 2, seed: 30) })
        {
            var (result, code) = await WriteAsync(session, stale);
            Assert.Null(result);
            Assert.Equal(AssetErrors.GenerationStale, code);
            await IdleAsync();
        }
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(2, Store.Load(NodeId).Assets[asset.Id].Generation);
        Assert.Single(Directory.GetFiles(FilesFolder));
    }

    [Fact]
    public async Task A_write_over_the_quota_is_refused_full_and_a_replacement_counts_what_it_replaces()
    {
        EnableStore(quota: 1_000_000);
        var session = await StartAsync();

        var (result, code) = await WriteAsync(session, NewAsset(1_500_000));
        Assert.Null(result);
        Assert.Equal(AssetErrors.StoreFull, code);
        AssertNothingStored(_assetId);
        await IdleAsync();

        var first = NewAsset(800_000);
        Assert.Null((await WriteAsync(session, first)).Code);
        await IdleAsync();
        // 800 000 + 900 000 is over the quota, but generation 2 replaces generation 1.
        Assert.Null((await WriteAsync(session, NewAsset(900_000, seed: 13, generation: 2))).Code);
        await IdleAsync();
        // Another file of 200 000 is not.
        var other = NewAsset(200_000, id: Guid.NewGuid().ToString("N") + ".png");
        Assert.Equal(AssetErrors.StoreFull, (await WriteAsync(session, other)).Code);
        AssertNothingStored(other.Id);
        Assert.Equal(900_000, Store.Figures(NodeId).UsedBytes);
    }

    [Fact]
    public void The_volume_floor_keeps_two_percent_of_the_disk_free_whatever_the_quota()
    {
        var store = new AssetStore(_home.Paths) { VolumeOverride = _ => (Free: 3_000_000, Total: 100_000_000) };
        store.Enable(NodeId, Quota);
        var state = store.Load(NodeId);
        Assert.Null(store.SpaceProblem(NodeId, state, 900_000, replacing: 0, pending: 0));
        Assert.NotNull(store.SpaceProblem(NodeId, state, 1_100_000, replacing: 0, pending: 0));
        Assert.NotNull(store.SpaceProblem(NodeId, state, 900_000, replacing: 0, pending: 200_000)); // a write in flight counts
        var figures = store.Figures(NodeId);
        Assert.Equal((Quota, 3_000_000L, 100_000_000L), (figures.QuotaBytes, figures.FreeBytes, figures.TotalBytes));
    }

    /// <summary>A write refused: the code and message, no file, no temporary file, no manifest entry, the slot free.</summary>
    private async Task AssertRefusedAsync((AssetTransferResult? Result, string? Code) write, string code, string says, string id)
    {
        Assert.Null(write.Result);
        Assert.Equal(code, write.Code);
        Assert.Contains(says, _refusal);
        await IdleAsync();
        AssertNothingStored(id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_flipped_byte_in_block_k_is_refused_at_that_block_and_nothing_is_kept(int k)
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(3 * AssetBlocks.BlockSize - 1);
        var flipped = asset.Bytes.ToArray();
        flipped[k * AssetBlocks.BlockSize + 5] ^= 0x80;

        // The grant's and the list's are the real file's; the body is not.
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), flipped, list: AssetBlocks.HashList(asset.Bytes)),
            AssetErrors.IntegrityMismatch, $"Block {k} ", asset.Id);
        await AuditLineAsync(AssetErrors.IntegrityMismatch);

        // The real bytes then go through.
        Assert.Null((await WriteAsync(session, asset)).Code);
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
    }

    [Fact]
    public async Task A_list_or_root_that_is_not_the_grants_is_refused_before_any_byte_is_written()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(2 * AssetBlocks.BlockSize + 10);
        var list = AssetBlocks.HashList(asset.Bytes);

        // A tampered list: one entry changed, so it no longer hashes to the grant's root.
        var tampered = list.ToArray();
        tampered[40] ^= 0x01;
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes, list: tampered),
            AssetErrors.IntegrityMismatch, "block list does not hash", asset.Id);

        // A grant signed over another root (a list made for other bytes): the real list does not hash to it.
        var otherRoot = AssetBlocks.RootOf(Png(asset.Bytes.Length, seed: 77));
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb, blockListRoot: otherRoot)), asset.Bytes),
            AssetErrors.IntegrityMismatch, "block list does not hash", asset.Id);

        // A request whose root is not its grant's: refused at OPEN.
        var grant = Grant(session, asset, AssetGrant.WriteVerb);
        await AssertRefusedAsync(await WriteAsync(session, AssetOpen.ForWrite(grant) with { BlockListRoot = otherRoot }, asset.Bytes),
            AssetErrors.GrantMismatch, "block list", asset.Id);

        // A root changed after signing: the signature no longer holds.
        await AssertRefusedAsync(await WriteAsync(session, AssetOpen.ForWrite(Grant(session, asset, AssetGrant.WriteVerb) with { BlockListRoot = otherRoot }), asset.Bytes),
            AssetErrors.GrantInvalid, "grant", asset.Id);
    }

    [Fact]
    public async Task Bytes_that_are_not_the_grants_are_never_published_and_the_block_check_fires_first()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(AssetBlocks.BlockSize + 1000);
        var list = AssetBlocks.HashList(asset.Bytes);

        // The right size and list, other bytes (so another whole SHA-256 too): the first block stops it.
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), Png(asset.Bytes.Length, seed: 99), list: list),
            AssetErrors.IntegrityMismatch, "Block 0 ", asset.Id);

        // Fewer bytes (the server's trailer honest about it): every block present is fine, the last never completes.
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes[..^1], list: list),
            AssetErrors.IntegrityMismatch, "stop at", asset.Id);

        // The list and the bytes agree, the grant's whole SHA-256 does not: the final step refuses.
        var wrongSha = Convert.ToHexStringLower(SHA256.HashData("another file"u8));
        await AssertRefusedAsync(await WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb, sha: wrongSha)), asset.Bytes),
            AssetErrors.IntegrityMismatch, "size or SHA-256", asset.Id);

        // More bytes than the grant's, sent raw: the node stops at the first byte too many.
        var raw = new Collector();
        var channel = await session.OpenChannelAsync(
            new ChannelOpenRequest(ChannelClasses.Blob.Name, Meta: Open(Grant(session, asset, AssetGrant.WriteVerb)).ToMeta()), raw, default);
        await SendQuietlyAsync(channel, [.. list, .. asset.Bytes, 1]);
        await Wait.UntilAsync(() => raw.ResetCode is not null, "the node's refusal");
        Assert.Equal(AssetErrors.IntegrityMismatch, raw.ResetCode);
        await IdleAsync();
        AssertNothingStored(asset.Id);

        // The right bytes with a trailer that claims another hash: the node trusts its own count and hash.
        raw = new Collector();
        channel = await session.OpenChannelAsync(
            new ChannelOpenRequest(ChannelClasses.Blob.Name, Meta: Open(Grant(session, asset, AssetGrant.WriteVerb)).ToMeta()), raw, default);
        await SendQuietlyAsync(channel, [.. list, .. asset.Bytes]);
        channel.Close(new ForwardTrailer(asset.Size, wrongSha).Encode());
        await Wait.UntilAsync(() => raw.ResetCode is not null, "the node's refusal");
        Assert.Equal(AssetErrors.Truncated, raw.ResetCode);
        await IdleAsync();
        AssertNothingStored(asset.Id);

        // The honest write still goes through, and the node answers the root it computed.
        var (result, code) = await WriteAsync(session, asset);
        Assert.Null(code);
        Assert.Equal(AssetBlocks.RootOf(asset.Bytes), result!.BlockListRoot);
    }

    [Fact]
    public async Task A_repeated_write_is_already_stored_only_with_the_same_root()
    {
        var asset = Seed();
        var session = await StartAsync();
        var before = File.GetLastWriteTimeUtc(AssetPath);

        // Same generation and SHA-256, another root (a list that is not this file's): not the stored write.
        var otherList = AssetBlocks.HashList(Png(asset.Bytes.Length, seed: 55));
        var (result, code) = await WriteAsync(session,
            Open(Grant(session, asset, AssetGrant.WriteVerb, blockListRoot: AssetBlocks.Root(AssetBlocks.BlockSize, asset.Size, otherList))),
            asset.Bytes, list: otherList);
        Assert.Null(result);
        Assert.Equal(AssetErrors.GenerationStale, code);
        await IdleAsync();

        Assert.Equal(AssetErrors.AlreadyStored, (await WriteAsync(session, asset)).Code);
        Assert.Equal(before, File.GetLastWriteTimeUtc(AssetPath));
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
    }

    [Fact]
    public async Task A_store_turned_off_refuses_writes_reads_and_deletes_and_keeps_its_files()
    {
        var asset = Seed();
        var session = await StartAsync();
        Store.Disable(NodeId);

        Assert.Equal(AssetErrors.Disabled, (await WriteAsync(session, NewAsset(id: Guid.NewGuid().ToString("N") + ".png"))).Code);
        await IdleAsync();
        Assert.Equal(AssetErrors.Disabled, (await WriteAsync(session, asset with { Generation = 2 })).Code);
        await IdleAsync();
        Assert.Equal(AssetErrors.Disabled, (await ReadAsync(session, Open(Grant(session, asset)))).Code);
        await IdleAsync();
        Assert.Equal(AssetErrors.Disabled, (await DeleteAsync(session, asset)).Code);
        await IdleAsync();

        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Single(Directory.GetFiles(FilesFolder));
        Assert.Equal(1, Store.Load(NodeId).Assets[asset.Id].Generation);
    }

    [Fact]
    public async Task A_write_cancelled_mid_way_leaves_no_file_and_no_manifest_entry()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();

        var write = AssetStoreClient.WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), AssetBlocks.HashList(asset.Bytes),
            new MemoryStream(asset.Bytes),
            cancel.Token, progress: async (sent, ct) =>
            {
                firstChunk.TrySetResult();
                await hold.Task.WaitAsync(ct);
            });
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Directory.GetFiles(FilesFolder, "*.tmp").Length == 1, "the temporary file");
        Assert.Equal(Path.Combine(FilesFolder, $".{asset.Id}.1.tmp"), Directory.GetFiles(FilesFolder, "*.tmp").Single());

        cancel.Cancel(); // the server gives up: its channel is reset
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10)));

        await IdleAsync();
        AssertNothingStored(asset.Id);
        Assert.StartsWith("reset:", (await Wait.AuditAsync(_home.Environment().Audit,
            a => a.Any(l => l["name"]!.GetValue<string>() == AssetGrant.WriteVerb)))
            .Last(l => l["name"]!.GetValue<string>() == AssetGrant.WriteVerb)["outcome"]!.GetValue<string>());

        // The same write again, from the start, goes through.
        Assert.Null((await WriteAsync(session, asset)).Code);
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
    }

    [Fact]
    public async Task Turning_the_store_off_ends_a_write_in_flight_and_nothing_is_recorded()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes, progress: async (_, ct) =>
        {
            firstChunk.TrySetResult();
            await hold.Task.WaitAsync(ct);
        });
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Directory.GetFiles(FilesFolder, "*.tmp").Length == 1, "the temporary file");

        Store.Disable(NodeId);
        Assert.Equal(1, Agent.AssetsChanged());
        hold.TrySetResult();

        Assert.Equal(AssetErrors.Withdrawn, (await write).Code);
        await IdleAsync();
        AssertNothingStored(asset.Id);
    }

    // ================================================================= the write's confinement

    [Fact]
    public async Task A_files_folder_swapped_for_a_link_gets_no_write()
    {
        EnableStore();
        var session = await StartAsync();
        var decoyFolder = Path.Combine(_outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        var aside = FilesFolder + ".aside";
        Directory.Move(FilesFolder, aside);
        LinkFolder(FilesFolder, decoyFolder);

        var (result, code) = await WriteAsync(session, NewAsset());
        Assert.Null(result);
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(Directory.GetFileSystemEntries(decoyFolder));
        Assert.False(Store.Load(NodeId).Assets.ContainsKey(_assetId));

        Directory.Delete(FilesFolder);
        Directory.Move(aside, FilesFolder);
        await IdleAsync();
        Assert.Null((await WriteAsync(session, NewAsset())).Code);
    }

    [Fact]
    public async Task A_link_at_the_temporary_or_the_target_name_is_replaced_and_its_target_is_never_written()
    {
        EnableStore();
        var session = await StartAsync();
        var decoy = Path.Combine(_outside, "decoy.bin");
        byte[] kept = [1, 2, 3, 4];
        File.WriteAllBytes(decoy, kept);
        var asset = NewAsset();

        // A link where the write's temporary file goes, and one at the name it is published under.
        LinkFile(Path.Combine(FilesFolder, AssetStoreHost.TemporaryName(asset.Id, 1)), decoy);
        LinkFile(AssetPath, decoy);

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(code);
        Assert.NotNull(result);
        Assert.Equal(kept, File.ReadAllBytes(decoy));
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Null(new FileInfo(AssetPath).LinkTarget);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder));
        await IdleAsync();
        Assert.Equal(asset.Bytes, (await ReadAsync(session, Open(Grant(session, asset)))).Bytes);
    }

    // ================================================================= the write's temporary name

    [Fact]
    public async Task A_stored_asset_named_like_another_writes_old_temporary_name_is_never_touched_by_that_write()
    {
        // "<id>.<generation>.tmp" is itself a valid asset id: the kernel's grammar takes it.
        var lookalikeId = $"{_assetId}.1.tmp";
        Assert.True(AssetIds.IsAssetId(lookalikeId));
        var lookalike = Seed(id: lookalikeId);
        var session = await StartAsync();
        var asset = NewAsset(1_500_000);

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(code);
        Assert.NotNull(result);
        Assert.Equal(lookalike.Bytes, File.ReadAllBytes(Path.Combine(FilesFolder, lookalikeId)));
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(new[] { AssetPath, Path.Combine(FilesFolder, lookalikeId) }.Order(),
            Directory.GetFiles(FilesFolder).Order()); // no temporary file left either
        await IdleAsync();
        Assert.Equal(lookalike.Bytes, (await ReadAsync(session, Open(Grant(session, lookalike)))).Bytes);
        await IdleAsync();
        Assert.Equal(asset.Bytes, (await ReadAsync(session, Open(Grant(session, asset)))).Bytes);

        // A write cancelled mid-way cleans up its own temporary file, never the look-alike.
        await IdleAsync();
        var next = NewAsset(1_500_000, seed: 12, generation: 2);
        var lookalike2 = Seed(Png(AssetBytes, seed: 8), id: $"{_assetId}.2.tmp");
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var write = AssetStoreClient.WriteAsync(session, Open(Grant(session, next, AssetGrant.WriteVerb)), AssetBlocks.HashList(next.Bytes),
            new MemoryStream(next.Bytes), cancel.Token, progress: async (_, ct) =>
            {
                firstChunk.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            });
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Directory.GetFiles(FilesFolder).Length == 4, "the temporary file");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10)));
        await IdleAsync();
        Assert.Equal(lookalike2.Bytes, File.ReadAllBytes(Path.Combine(FilesFolder, lookalike2.Id)));
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(3, Directory.GetFiles(FilesFolder).Length);
    }

    [Fact]
    public async Task A_write_names_its_temporary_file_with_a_leading_dot_no_asset_id_can_take()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes, progress: async (_, ct) =>
        {
            firstChunk.TrySetResult();
            await hold.Task.WaitAsync(ct);
        });
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Directory.GetFiles(FilesFolder).Length == 1, "the temporary file");

        var temporary = Path.GetFileName(Directory.GetFiles(FilesFolder).Single());
        Assert.Equal($".{asset.Id}.1.tmp", temporary);
        Assert.False(AssetIds.IsAssetId(temporary));

        hold.TrySetResult();
        Assert.Null((await write).Code);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder));
    }

    [Fact]
    public async Task An_old_style_temporary_file_left_by_an_earlier_version_stays_an_orphan_outside_the_figures()
    {
        // An agent from before the leading dot was interrupted mid-write: "<id>.<generation>.tmp" stays behind.
        EnableStore();
        var orphan = Path.Combine(FilesFolder, $"{_assetId}.1.tmp");
        byte[] leftover = [9, 9, 9];
        File.WriteAllBytes(orphan, leftover);
        var session = await StartAsync();
        var asset = NewAsset();

        Assert.Null((await WriteAsync(session, asset)).Code);

        Assert.Equal(leftover, File.ReadAllBytes(orphan)); // not deleted, not overwritten: it may be someone's asset
        var figures = Store.Figures(NodeId);
        Assert.Equal((asset.Size, 1), (figures.UsedBytes, figures.Files));
        Assert.Equal([asset.Id], Store.Load(NodeId).Assets.Keys);

        // A real asset of that name is published over the orphan.
        await IdleAsync();
        var named = NewAsset(400_000, seed: 13, id: $"{_assetId}.1.tmp");
        Assert.Null((await WriteAsync(session, named)).Code);
        Assert.Equal(named.Bytes, File.ReadAllBytes(orphan));
        Assert.Equal((asset.Size + named.Size, 2), (Store.Figures(NodeId).UsedBytes, Store.Figures(NodeId).Files));
    }

    [Fact]
    public async Task A_second_write_of_an_asset_already_being_written_is_refused_busy()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes, progress: async (_, ct) =>
        {
            firstChunk.TrySetResult();
            await hold.Task.WaitAsync(ct);
        });
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => Directory.GetFiles(FilesFolder).Length == 1, "the temporary file");

        // The same generation (same temporary name) and a newer one (same published name) both wait their turn.
        Assert.Equal(AssetErrors.Busy, (await WriteAsync(session, NewAsset(300_000, seed: 14))).Code);
        await Wait.UntilAsync(() => Agent.Assets.ActiveOperations == 1, "the refused write's slot");
        var newer = NewAsset(300_000, seed: 15, generation: 2);
        Assert.Equal(AssetErrors.Busy, (await WriteAsync(session, newer)).Code);
        await Wait.UntilAsync(() => Agent.Assets.ActiveOperations == 1, "the refused write's slot");

        hold.TrySetResult();
        Assert.Null((await first).Code);
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        await IdleAsync();
        Assert.Null((await WriteAsync(session, newer)).Code);
        Assert.Equal(newer.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(2, Store.Load(NodeId).Assets[asset.Id].Generation);
    }

    // ================================================================= ids that differ only in case

    [Fact]
    public async Task A_write_whose_id_differs_from_a_stored_one_only_in_case_is_refused_and_the_stored_file_kept()
    {
        var stored = Seed();
        var session = await StartAsync();
        var alias = NewAsset(400_000, seed: 16, id: _assetId.ToUpperInvariant());
        Assert.True(AssetIds.IsAssetId(alias.Id));

        var (result, code) = await WriteAsync(session, alias);

        Assert.Null(result);
        Assert.Equal(AssetErrors.IdConflict, code);
        Assert.Equal(stored.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal([stored.Id], Store.Load(NodeId).Assets.Keys);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder)); // no temporary file either
        await AuditLineAsync(AssetErrors.IdConflict);
        await IdleAsync();
        Assert.Equal(stored.Bytes, (await ReadAsync(session, Open(Grant(session, stored)))).Bytes);

        // The exact id is not an alias of itself: its next generation goes through.
        await IdleAsync();
        var next = NewAsset(300_000, seed: 17, generation: 2);
        Assert.Null((await WriteAsync(session, next)).Code);
        Assert.Equal(next.Bytes, File.ReadAllBytes(AssetPath));
    }

    [Fact]
    public async Task With_two_ids_that_differ_only_in_case_from_an_older_agent_neither_reaches_the_others_bytes()
    {
        // An agent from before the rule stored x.png, then published X.png the way it did (a rename over the name): on a
        // case-insensitive folder one file is left, named X.png, holding X.png's bytes.
        var lower = Seed();
        var upper = new Asset(_assetId.ToUpperInvariant(), 1, Png(400_000, seed: 18));
        var temporary = Path.Combine(FilesFolder, $"{upper.Id}.1.tmp");
        File.WriteAllBytes(temporary, upper.Bytes);
        File.Move(temporary, Path.Combine(FilesFolder, upper.Id), overwrite: true);
        Store.RecordWrite(NodeId, upper.Id, new StoredAsset(1, upper.Size, upper.Sha256, DateTimeOffset.UtcNow,
            AssetBlocks.BlockSize, AssetBlocks.RootOf(upper.Bytes)));
        var oneFile = Directory.GetFiles(FilesFolder).Length == 1;
        var session = await StartAsync();

        // A read opens only a file named exactly its id, then checks its entry's size and hash: it gets its own bytes or
        // none, never the other's.
        var read = await ReadAsync(session, Open(Grant(session, lower)));
        if (oneFile)
        {
            Assert.NotNull(read.Code);
            Assert.Empty(read.Bytes);
        }
        else
        {
            Assert.Equal(lower.Bytes, read.Bytes);
        }
        await IdleAsync();

        // Deleting one entry keeps the file the other may own.
        Assert.Equal(((bool?)true, (string?)null), await DeleteAsync(session, lower));
        Assert.Equal([upper.Id], Store.Load(NodeId).Assets.Keys);
        await IdleAsync();
        Assert.Equal(upper.Bytes, (await ReadAsync(session, Open(Grant(session, upper)))).Bytes);
        await IdleAsync();

        // The last entry's delete removes the file.
        Assert.Equal(((bool?)true, (string?)null), await DeleteAsync(session, upper));
        Assert.Empty(Store.Load(NodeId).Assets);
        Assert.Equal(oneFile ? 0 : 1, Directory.GetFiles(FilesFolder).Length);
    }

    /// <summary>Sends <paramref name="bytes"/> as the server would; stops quietly once the node has reset the channel.</summary>
    private static async Task SendQuietlyAsync(LinkChannelHandle channel, byte[] bytes)
    {
        try
        {
            for (var at = 0; at < bytes.Length; at += AssetStoreClient.ChunkBytes)
                await channel.SendAsync(bytes.AsMemory(at, Math.Min(AssetStoreClient.ChunkBytes, bytes.Length - at)).ToArray());
        }
        catch (Exception error) when (error is LinkChannelResetException or InvalidOperationException)
        {
        }
    }

    /// <summary>A hard link on Windows (no privilege needed), a symbolic link elsewhere.</summary>
    private static void LinkFile(string link, string target)
    {
        if (OperatingSystem.IsWindows()) Mklink("/H", link, target);
        else File.CreateSymbolicLink(link, target);
    }

    // ================================================================= the delete

    [Fact]
    public async Task A_delete_at_the_stored_generation_removes_the_file_and_the_entry()
    {
        var asset = Seed(generation: 3);
        var session = await StartAsync();

        var (deleted, code) = await DeleteAsync(session, asset);

        Assert.Null(code);
        Assert.True(deleted);
        AssertNothingStored(asset.Id);
        var line = await AuditLineAsync("ok");
        Assert.Equal(AssetGrant.DeleteVerb, line["name"]!.GetValue<string>());
        Assert.Contains("generation 3", line["detail"]!.GetValue<string>());
        await IdleAsync();

        // Again: nothing held, nothing deleted.
        Assert.False((await DeleteAsync(session, asset)).Deleted);
    }

    [Fact]
    public async Task A_delete_at_another_generation_deletes_nothing()
    {
        var asset = Seed(generation: 3);
        var session = await StartAsync();

        foreach (var generation in new long[] { 2, 4 })
        {
            var (deleted, code) = await DeleteAsync(session, asset, generation);
            Assert.Null(code);
            Assert.False(deleted);
            await IdleAsync();
        }
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(3, Store.Load(NodeId).Assets[asset.Id].Generation);
        Assert.False((await DeleteAsync(session, NewAsset(id: Guid.NewGuid().ToString("N") + ".png"))).Deleted);
    }

    [Fact]
    public async Task A_delete_needs_a_delete_grant_with_no_size_or_hash()
    {
        var asset = Seed();
        var session = await StartAsync();
        // A read grant opening a delete.
        var refused = await Assert.ThrowsAsync<AssetException>(() =>
            AssetStoreClient.DeleteAsync(session, Open(Grant(session, asset)) with { Op = AssetOps.Delete }, CancellationToken.None));
        Assert.Equal(AssetErrors.GrantMismatch, refused.Code);
        // A delete grant cannot even be issued with a size.
        Assert.Throws<ArgumentException>(() => Grant(session, asset, AssetGrant.DeleteVerb, size: asset.Size));
        Assert.True(File.Exists(AssetPath));
    }

    // ================================================================= the owner's machine decides

    [Fact]
    public async Task Disabling_the_store_refuses_the_next_read_at_once_and_drops_the_feature()
    {
        var asset = Seed();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));

        Store.Disable(NodeId);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.Disabled, code);
        Assert.Empty(bytes);
        await AuditLineAsync(AssetErrors.Disabled);

        // The CLI tells the agent: the link is set up again, and its hello no longer lists the feature.
        var relinked = await RelinkAsync();
        Assert.False(relinked.HasFeature(LinkFeatures.AssetStoreV1));
        var refused = await ReadAsync(relinked, Open(Grant(relinked, asset)));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.Empty(refused.Bytes);
    }

    [Fact]
    public async Task The_feature_is_advertised_only_while_the_store_is_on()
    {
        // Never turned on: a node lists exactly what it listed before.
        var session = await StartAsync();
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        var refused = await WriteAsync(session, NewAsset());
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.False(Directory.Exists(FilesFolder));

        EnableStore();
        Assert.True((await RelinkAsync()).HasFeature(LinkFeatures.AssetStoreV1));
        Store.Disable(NodeId);
        Assert.False((await RelinkAsync()).HasFeature(LinkFeatures.AssetStoreV1));
        EnableStore();
        Assert.True((await RelinkAsync()).HasFeature(LinkFeatures.AssetStoreV1));
    }

    [Fact]
    public async Task The_node_reports_its_store_on_the_link_at_most_every_ten_seconds()
    {
        EnableStore();
        var session = await StartAsync();
        await Wait.UntilAsync(() => StoreReports().Any(), "the report at the session's start");
        var first = StoreReports().First();
        Assert.Equal(Quota, first["quotaBytes"]!.GetValue<long>());
        Assert.Equal(0, first["usedBytes"]!.GetValue<long>());
        Assert.Equal(0, first["files"]!.GetValue<int>());
        Assert.True(first["freeBytes"]!.GetValue<long>() > 0);

        var asset = NewAsset();
        Assert.Null((await WriteAsync(session, asset)).Code);
        await IdleAsync();
        Assert.Null((await WriteAsync(session, NewAsset(id: Guid.NewGuid().ToString("N") + ".png", seed: 5))).Code);

        await Wait.UntilAsync(() => StoreReports().Count() >= 2, "the report after the writes", timeoutMs: 20_000);
        var times = TimedStoreReports().Select(r => r.At).ToList();
        Assert.True(times[1] - times[0] >= TimeSpan.FromSeconds(9.5), $"the second report came {times[1] - times[0]} after the first");
        var second = StoreReports().ElementAt(1);
        Assert.Equal(2, second["files"]!.GetValue<int>());
        Assert.Equal(2L * AssetBytes, second["usedBytes"]!.GetValue<long>());
        Assert.Equal(2, StoreReports().Count()); // two writes, one report
    }

    // ================================================================= read confinement and integrity

    [Fact]
    public async Task A_file_changed_after_it_was_stored_gets_zero_bytes()
    {
        var asset = Seed();
        var session = await StartAsync();

        // Same size, other content.
        File.WriteAllBytes(AssetPath, Png(AssetBytes, seed: 8));
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.IntegrityMismatch, code);
        Assert.Empty(bytes);

        // Grown by one byte.
        File.WriteAllBytes(AssetPath, [.. _png, 0]);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.IntegrityMismatch, code);
        Assert.Empty(bytes);

        // Gone.
        File.Delete(AssetPath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.Missing, code);
        Assert.Empty(bytes);
    }

    [WindowsFact("junctions and hard links are the Windows link kinds a user can make without privileges")]
    public async Task On_windows_a_junction_or_hard_link_swapped_in_after_the_write_gets_zero_bytes()
    {
        var asset = Seed();
        var session = await StartAsync();
        // An identical copy outside the root: integrity alone would pass it, so only confinement can refuse.
        var decoyFolder = Path.Combine(_outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        File.WriteAllBytes(Path.Combine(decoyFolder, _assetId), _png);

        // 1. The files folder replaced by a junction to the decoy folder.
        var aside = FilesFolder + ".aside";
        Directory.Move(FilesFolder, aside);
        Mklink("/J", FilesFolder, decoyFolder);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(FilesFolder);
        Directory.Move(aside, FilesFolder);

        // 2. The file replaced by a junction of the same name.
        File.Move(AssetPath, AssetPath + ".aside");
        Mklink("/J", AssetPath, decoyFolder);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(AssetPath);

        // 3. The file replaced by a hard link to the decoy (same bytes, two names).
        Mklink("/H", AssetPath, Path.Combine(decoyFolder, _assetId));
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(AssetPath);

        // Put back: the real file reads again.
        File.Move(AssetPath + ".aside", AssetPath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(code);
        Assert.Equal(_png, bytes);
    }

    [NonWindowsFact("symbolic links: O_NOFOLLOW, openat under the held root and /proc/self/fd")]
    public async Task Off_windows_a_symlink_or_hard_link_swapped_in_after_the_write_gets_zero_bytes()
    {
        var asset = Seed();
        var session = await StartAsync();
        var decoyFolder = Path.Combine(_outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        var decoy = Path.Combine(decoyFolder, _assetId);
        File.WriteAllBytes(decoy, _png);

        var aside = FilesFolder + ".aside";
        Directory.Move(FilesFolder, aside);
        Directory.CreateSymbolicLink(FilesFolder, decoyFolder);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(FilesFolder);
        Directory.Move(aside, FilesFolder);

        File.Move(AssetPath, AssetPath + ".aside");
        File.CreateSymbolicLink(AssetPath, decoy);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(AssetPath);

        using (var ln = Process.Start("ln", [decoy, AssetPath]))
        {
            ln.WaitForExit(5000);
            Assert.Equal(0, ln.ExitCode);
        }
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(AssetPath);

        File.Move(AssetPath + ".aside", AssetPath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(code);
        Assert.Equal(_png, bytes);
    }

    /// <summary>
    /// S8 R6 F3: a link above the files folder, below the node's data folder (the pairing's root <c>assets/&lt;node id&gt;</c>,
    /// or <c>assets</c> itself), swapped for one that points at an identical copy elsewhere, store.json included. The
    /// state and the bytes then agree with the grant, so only confinement can refuse.
    /// </summary>
    [Fact]
    public async Task A_link_above_the_files_folder_gets_zero_bytes_and_an_audit_line()
    {
        var asset = Seed();
        var session = await StartAsync();
        var root = Store.Root(NodeId);
        var assets = Path.GetDirectoryName(root)!;

        // 1. The pairing's root replaced by a link to a copy.
        var rootCopy = Path.Combine(_outside, "root-copy");
        CopyTree(root, rootCopy);
        Directory.Move(root, root + ".aside");
        LinkFolder(root, rootCopy);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Assert.Contains("bytes 0", (await AuditLineAsync(AssetErrors.UnsafePath))["detail"]!.GetValue<string>());
        // A write is refused the same way, and the copy is not written.
        await IdleAsync();
        Assert.Equal(AssetErrors.UnsafePath, (await WriteAsync(session, asset with { Generation = 2, Bytes = Png(1000, 4) })).Code);
        Assert.Equal(_png, File.ReadAllBytes(Path.Combine(rootCopy, "files", _assetId)));
        Directory.Delete(root);
        Directory.Move(root + ".aside", root);

        // 2. The assets folder replaced by a link to a copy.
        var assetsCopy = Path.Combine(_outside, "assets-copy");
        CopyTree(assets, assetsCopy);
        Directory.Move(assets, assets + ".aside");
        LinkFolder(assets, assetsCopy);
        await IdleAsync();
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Equal(AssetErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(assets);
        Directory.Move(assets + ".aside", assets);

        // Put back: the real root reads again.
        await IdleAsync();
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(code);
        Assert.Equal(_png, bytes);
    }

    /// <summary>A junction on Windows (no privilege needed), a symbolic link elsewhere.</summary>
    internal static void LinkFolder(string link, string target)
    {
        if (OperatingSystem.IsWindows()) Mklink("/J", link, target);
        else Directory.CreateSymbolicLink(link, target);
    }

    internal static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var folder in Directory.GetDirectories(from)) CopyTree(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    internal static void Mklink(string kind, string link, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c mklink {kind} \"{link}\" \"{target}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        process.WaitForExit(10_000);
        Assert.True(process.ExitCode == 0, $"mklink {kind} failed: {process.StandardError.ReadToEnd()}");
    }

    // ================================================================= cancel

    [Fact]
    public async Task A_reset_mid_stream_stops_the_send_and_closes_the_file()
    {
        var asset = Seed();
        var session = await StartAsync();
        var gate = new GatedStream();
        using var cancel = new CancellationTokenSource();

        // A 16 KiB window and a destination that holds the first chunk: the node blocks with the file open.
        var read = AssetStoreClient.ReadAsync(session, Open(Grant(session, asset)), gate, cancel.Token, window: 16 * 1024);
        await gate.FirstWrite.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Agent.Assets.ActiveOperations);
        if (OperatingSystem.IsWindows())
            Assert.Throws<IOException>(() => new FileStream(AssetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        cancel.Cancel(); // the reader gives up: its channel is reset
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        gate.Release();

        await IdleAsync();
        // The handle is closed: the file can be opened exclusively and deleted.
        new FileStream(AssetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        var line = await AuditLineAsync("reset:" + LinkErrorCodes.Closed);
        var sent = long.Parse(line["detail"]!.GetValue<string>().Split("bytes ")[1]);
        Assert.InRange(sent, 1, 64 * 1024 + 16 * 1024);
        Assert.True(gate.Written < AssetBytes);
    }

    [Fact]
    public async Task Turning_the_store_off_ends_a_read_in_flight()
    {
        var asset = Seed();
        var session = await StartAsync();
        var gate = new GatedStream();
        var read = AssetStoreClient.ReadAsync(session, Open(Grant(session, asset)), gate, CancellationToken.None, window: 16 * 1024);
        await gate.FirstWrite.WaitAsync(TimeSpan.FromSeconds(10));

        Store.Disable(NodeId);
        Agent.AssetsChanged();
        gate.Release();

        var error = await Assert.ThrowsAsync<AssetException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(AssetErrors.Withdrawn, error.Code);
        await IdleAsync();
        Assert.True(File.Exists(AssetPath)); // turning it off deletes nothing
    }

    /// <summary>A destination whose first write waits for <see cref="Release"/>: the reader stops acking, the node's window fills.</summary>
    private sealed class GatedStream : MemoryStream
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstWrite => _first.Task;
        public long Written;
        public void Release() => _release.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Interlocked.Add(ref Written, buffer.Length);
            _first.TrySetResult();
            await _release.Task;
        }
    }

    // ================================================================= plaintext

    [Fact]
    public async Task A_plaintext_link_gets_no_bytes_even_with_a_pinned_pairing_and_a_valid_grant()
    {
        var asset = Seed();
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        var env = _home.Environment();
        await using var server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => new ServerSide(),
            Features = [LinkFeatures.AssetStoreV1],
        });
        var assets = new AssetStoreHost(Store, () => pairing, env.Audit, env.Log);
        var handler = new NodeLinkHandler(NodeId, new NodeReporter(_home.Host, new ScriptedProbes(), TimeProvider.System), env.Audit, env.Log,
            () => "file", assets: assets);
        await using var client = new LinkClient(new LinkClientOptions
        {
            NodeId = NodeId,
            Agent = AgentIdentity.Info,
            Handler = handler,
            Features = AgentIdentity.FeaturesFor(true),
            Dial = token =>
            {
                var (node, hub) = LinkPipe.Create();
                _ = server.RunAsync(hub, NodeId, CancellationToken.None);
                return Task.FromResult(node);
            },
        });
        using var stop = new CancellationTokenSource();
        var run = client.RunAsync(stop.Token);
        await Wait.UntilAsync(() => server.IsOnline(NodeId), "the plaintext link");
        var session = server.FindSession(NodeId)!;
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, asset)));
        Assert.Null(result);
        Assert.Equal(AssetErrors.LinkNotEncrypted, code);
        Assert.Empty(bytes);
        await AuditLineAsync(AssetErrors.LinkNotEncrypted);

        var written = await WriteAsync(session, asset with { Generation = 2, Bytes = Png(1000, 4) });
        Assert.Equal(AssetErrors.LinkNotEncrypted, written.Code);
        Assert.Equal(_png, File.ReadAllBytes(AssetPath));
        stop.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
    }

    // ================================================================= the owner's command

    [Fact]
    public async Task The_owner_turns_the_store_on_and_off_on_this_machine_and_nothing_is_deleted()
    {
        var output = new StringWriter();
        var commands = new NodeCommands(_home.Environment(), output);

        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "status"], default));
        Assert.Contains($"Leaf files for {NodeId}: off", output.ToString());
        Assert.False(Store.IsEnabled(NodeId));
        foreach (var bad in new[] { "lots", "0", "-5GB", "1.5XB" })
            Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["storage", "enable", "--quota", bad], default));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["storage", "frobnicate"], default));
        Assert.False(Store.IsEnabled(NodeId));

        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "enable", "--quota", "2GB"], default));
        var state = Store.Load(NodeId);
        Assert.True(state.Enabled);
        Assert.Equal(2L << 30, state.QuotaBytes);
        Assert.Equal(2, state.Version);
        // Enabling again without a quota keeps the owner's.
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "enable"], default));
        Assert.Equal(2L << 30, Store.Load(NodeId).QuotaBytes);
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "enable", "--quota", "512MB"], default));
        Assert.Equal(512L << 20, Store.Load(NodeId).QuotaBytes);

        var asset = Seed();
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "disable"], default));
        Assert.False(Store.IsEnabled(NodeId));
        Assert.True(File.Exists(AssetPath));
        Assert.Single(Store.Load(NodeId).Assets);
        Assert.Contains("1 file(s)", output.ToString());
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["storage", "enable"], default));
        Assert.Equal(512L << 20, Store.Load(NodeId).QuotaBytes);
        Assert.Equal(asset.Generation, Store.Load(NodeId).Assets[asset.Id].Generation);

        // The lab command is gone.
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["lab", "asset-fixture", "status"], default));

        var audit = _home.Environment().Audit.Read();
        Assert.Contains(audit, l => l["name"]!.GetValue<string>() == "asset-store-enable");
        Assert.Contains(audit, l => l["name"]!.GetValue<string>() == "asset-store-disable");
    }

    [Theory]
    [InlineData("1024", 1024L)]
    [InlineData("10KB", 10L << 10)]
    [InlineData("1.5 gb", 3L << 29)]
    [InlineData("2TB", 2L << 40)]
    [InlineData("50GB", 50L << 30)]
    public void Sizes_read_as_powers_of_1024(string text, long bytes) => Assert.Equal(bytes, NodeCommands.ParseSize(text));

    [Fact]
    public async Task The_asset_root_is_private_to_this_pairing_and_this_user()
    {
        EnableStore();
        var session = await StartAsync();
        Assert.Null((await WriteAsync(session, NewAsset())).Code);
        var root = Store.Root(NodeId);
        Assert.Equal(Path.Combine(_home.Paths.Data, "assets", NodeId), root);
        Assert.StartsWith(_home.Paths.Data, root);
        Assert.DoesNotContain(_home.Paths.Compute, root);
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(root).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            var rule = Assert.Single(rules);
            Assert.Equal(WindowsIdentity.GetCurrent().User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            // Everything inside inherits the same single rule, a written file included.
            var fileRules = new FileInfo(AssetPath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            Assert.Equal(WindowsIdentity.GetCurrent().User, Assert.Single(fileRules.Cast<FileSystemAccessRule>()).IdentityReference);
        }
        else
        {
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal(Private, File.GetUnixFileMode(root));
            Assert.Equal(Private, File.GetUnixFileMode(FilesFolder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AssetPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Store.StateFile(NodeId)));
        }
    }
}
