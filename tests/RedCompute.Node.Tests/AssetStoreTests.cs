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
using RedCompute.NodeLink.Noise;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// S8 R1, the node side of the remote read pilot, over a real in-process link encrypted with Noise (NodeHub's responder,
/// the agent's initiator): the owner's opt-in and the one enrolled fixture, <c>asset.read.v1</c> on a server-opened
/// <c>blob</c> channel under a grant the test controller signs with the link key the node pinned, every refusal with a
/// typed code and zero bytes, handle-based confinement, and a RESET that stops the read.
/// </summary>
public sealed class AssetReadTests : IAsyncLifetime
{
    private const string NodeId = NodeAgentLinkTests.NodeId;
    private const string LeafInstallId = "leaf_install_01JTEST";
    private const int FixtureBytes = 700_000;

    private readonly NodeHome _home = new("asset");
    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly string _outside;
    private readonly byte[] _png = Png(FixtureBytes, seed: 7);
    private readonly string _fixtureId = Guid.NewGuid().ToString("D") + ".png";
    private LinkServer? _server;
    private (NodeAgent Agent, Task Run, CancellationTokenSource Stop)? _running;
    private int _jti;

    public AssetReadTests()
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

    private AssetFixtureStore Store => new(_home.Paths);
    private string FilesFolder => Store.FilesFolder(NodeId);
    private string FixturePath => Path.Combine(FilesFolder, _fixtureId);

    private AssetFixture Enroll()
    {
        var source = Path.Combine(_outside, "source.png");
        File.WriteAllBytes(source, _png);
        return Store.Add(NodeId, source, _fixtureId);
    }

    private byte[] NodeSpki()
    {
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        using var key = new FileKeyStore(_home.Paths).Open(pairing.KeyRef, pairing.ServerOrigin)!;
        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>NodeHub in miniature: the controller key answers the Noise handshake and the server lists asset.read.v1.</summary>
    private async Task<LinkSession> StartAsync()
    {
        _server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => new ServerSide(),
            Features = [.. LinkedAgent.Phase4Features, LinkFeatures.AssetReadV1],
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

    private AssetReadGrant Grant(LinkSession session, AssetFixture fixture, string? assetId = null, string? op = null, string? jti = null,
        long? generation = null, long? size = null, string? sha = null, int notBefore = 0, int lifetime = 30, string? nodeId = null,
        string? leaf = null, string? keyId = null, string? linkSessionId = null, NoiseKeyPair? key = null)
    {
        var binding = new AssetGrantBinding(nodeId ?? NodeId, leaf ?? LeafInstallId, keyId ?? NodeLinkKeyInfo.For(_controller.PublicKey).KeyId,
            linkSessionId ?? session.LinkSessionId);
        var now = DateTimeOffset.UtcNow;
        var n = Interlocked.Increment(ref _jti);
        return AssetReadGrant.Issue(key ?? _controller, binding, op ?? $"op-{n}", assetId ?? fixture.AssetId, generation ?? fixture.Generation,
            size ?? fixture.Size, sha ?? fixture.Sha256, jti ?? $"jti-{n}", now.AddSeconds(notBefore), now.AddSeconds(notBefore + lifetime));
    }

    private static async Task<(AssetReadResult? Result, string? Code, byte[] Bytes)> ReadAsync(LinkSession session, AssetReadOpen open,
        CancellationToken ct = default, int? window = null, Stream? destination = null)
    {
        var received = destination ?? new MemoryStream();
        try
        {
            var result = await AssetReadClient.ReadAsync(session, open, received, ct, window).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return (result, null, (received as MemoryStream)?.ToArray() ?? []);
        }
        catch (AssetReadException refused)
        {
            return (null, refused.Code, (received as MemoryStream)?.ToArray() ?? []);
        }
    }

    private static AssetReadOpen Open(AssetReadGrant grant) => new(grant.AssetId, grant.OperationId, grant);

    private async Task<JsonObject> AuditLineAsync(string outcome)
    {
        var lines = await Wait.AuditAsync(_home.Environment().Audit,
            a => a.Any(l => l["kind"]!.GetValue<string>() == AssetReadHost.AuditKind && l["outcome"]!.GetValue<string>() == outcome));
        return Assert.Single(lines, l => l["kind"]!.GetValue<string>() == AssetReadHost.AuditKind && l["outcome"]!.GetValue<string>() == outcome);
    }

    /// <summary>A PNG signature and IHDR chunk header, then seeded bytes: an "ordinary PNG" to the enrollment's checks.</summary>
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
    public async Task One_valid_read_returns_exactly_the_fixture_bytes_and_a_matching_trailer()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetReadV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));

        Assert.Null(code);
        Assert.Equal(_png, bytes);
        Assert.Equal(new AssetReadResult(_png.Length, Convert.ToHexStringLower(SHA256.HashData(_png))), result);
        var line = await AuditLineAsync("ok");
        Assert.Contains($"asset {_fixtureId}", line["detail"]!.GetValue<string>());
        Assert.Contains($"bytes {FixtureBytes}", line["detail"]!.GetValue<string>());
        await Wait.UntilAsync(() => Agent.Assets.ActiveReads == 0, "the read's slot");

        // A second read with a fresh grant works too: one transfer at a time, not one ever.
        var (again, _, second) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.NotNull(again);
        Assert.Equal(_png, second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_node_paired_with_a_leaf_install_id_is_read_and_one_paired_without_is_refused(bool kernelSentIt)
    {
        await PairThroughKernelAsync(kernelSentIt ? PairingTests.LeafInstallId : null);
        var fixture = Enroll();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetReadV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture, leaf: PairingTests.LeafInstallId)));

        if (kernelSentIt)
        {
            Assert.Null(code);
            Assert.Equal(_png, bytes);
            Assert.NotNull(result);
        }
        else
        {
            Assert.Null(result);
            Assert.Equal(AssetReadErrors.GrantMismatch, code);
            Assert.Empty(bytes);
            Assert.Contains("bytes 0", (await AuditLineAsync(AssetReadErrors.GrantMismatch))["detail"]!.GetValue<string>());
        }
        // The running agent and its link left the pairing's record as pairing wrote it.
        Assert.Equal(kernelSentIt ? PairingTests.LeafInstallId : null, _home.Environment().StateStore.Load().Pairing!.ServerInstallId);
    }

    public enum Denial
    {
        WrongNode, WrongLeaf, WrongControllerKeyId, WrongLinkSession, RequestNamesAnotherAsset, RequestNamesAnotherOperation,
        WrongGeneration, WrongSize, WrongHash, BadSignature, WrongDomain, SessionCommandSignature, Expired, NotYetValid, Overlong,
        UnknownId, PathShapedId, DotDotId, StreamId, ShortNameId, DriveId,
    }

    [Theory]
    [InlineData(Denial.WrongNode, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.WrongLeaf, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.WrongControllerKeyId, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.WrongLinkSession, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.RequestNamesAnotherAsset, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.RequestNamesAnotherOperation, AssetReadErrors.GrantMismatch)]
    [InlineData(Denial.WrongGeneration, AssetReadErrors.GenerationMismatch)]
    [InlineData(Denial.WrongSize, AssetReadErrors.IntegrityMismatch)]
    [InlineData(Denial.WrongHash, AssetReadErrors.IntegrityMismatch)]
    [InlineData(Denial.BadSignature, AssetReadErrors.GrantInvalid)]
    [InlineData(Denial.WrongDomain, AssetReadErrors.GrantInvalid)]
    [InlineData(Denial.SessionCommandSignature, AssetReadErrors.GrantInvalid)]
    [InlineData(Denial.Expired, AssetReadErrors.GrantExpired)]
    [InlineData(Denial.NotYetValid, AssetReadErrors.GrantNotYetValid)]
    [InlineData(Denial.Overlong, AssetReadErrors.GrantInvalid)]
    [InlineData(Denial.UnknownId, AssetReadErrors.NotEnrolled)]
    [InlineData(Denial.PathShapedId, AssetReadErrors.IdInvalid)]
    [InlineData(Denial.DotDotId, AssetReadErrors.IdInvalid)]
    [InlineData(Denial.StreamId, AssetReadErrors.IdInvalid)]
    [InlineData(Denial.ShortNameId, AssetReadErrors.IdInvalid)]
    [InlineData(Denial.DriveId, AssetReadErrors.IdInvalid)]
    public async Task A_refused_read_gets_a_typed_error_zero_bytes_and_an_audit_line(Denial denial, string expected)
    {
        var fixture = Enroll();
        var session = await StartAsync();
        using var other = NoiseKeyPair.Generate();
        var valid = Grant(session, fixture);
        var open = denial switch
        {
            Denial.WrongNode => Open(Grant(session, fixture, nodeId: "node_01JOTHEROTHEROTHEROTHEROT")),
            Denial.WrongLeaf => Open(Grant(session, fixture, leaf: "leaf_install_other")),
            Denial.WrongControllerKeyId => Open(Grant(session, fixture, keyId: NodeLinkKeyInfo.For(other.PublicKey).KeyId)),
            Denial.WrongLinkSession => Open(Grant(session, fixture, linkSessionId: "ls_another_link")),
            Denial.RequestNamesAnotherAsset => new AssetReadOpen(Guid.NewGuid() + ".png", valid.OperationId, valid),
            Denial.RequestNamesAnotherOperation => new AssetReadOpen(valid.AssetId, "op-other", valid),
            Denial.WrongGeneration => Open(Grant(session, fixture, generation: fixture.Generation + 1)),
            Denial.WrongSize => Open(Grant(session, fixture, size: fixture.Size - 1)),
            Denial.WrongHash => Open(Grant(session, fixture, sha: Convert.ToHexStringLower(SHA256.HashData("other"u8)))),
            Denial.BadSignature => Open(Grant(session, fixture, key: other)),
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
            Denial.Expired => Open(Grant(session, fixture, notBefore: -40, lifetime: 30)),
            Denial.NotYetValid => Open(Grant(session, fixture, notBefore: 30, lifetime: 20)),
            Denial.Overlong => Open(valid with { ExpiresAt = valid.NotBefore + 120 }),
            Denial.UnknownId => Open(Grant(session, fixture, assetId: Guid.NewGuid() + ".png")),
            Denial.PathShapedId => Open(Grant(session, fixture, assetId: "files/" + _fixtureId)),
            Denial.DotDotId => Open(Grant(session, fixture, assetId: "..\\..\\node.json")),
            Denial.StreamId => Open(Grant(session, fixture, assetId: _fixtureId + ":secret")),
            Denial.ShortNameId => Open(Grant(session, fixture, assetId: "FIXTUR~1.PNG")),
            Denial.DriveId => Open(Grant(session, fixture, assetId: "C:\\Windows\\win.ini")),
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

        // The refusal spent nothing a valid read needs, and the node still serves the fixture.
        await Wait.UntilAsync(() => Agent.Assets.ActiveReads == 0, "the read's slot");
        var (ok, _, served) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.NotNull(ok);
        Assert.Equal(_png, served);
    }

    [Fact]
    public async Task A_replayed_jti_or_operation_id_gets_no_bytes()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        var first = Grant(session, fixture, op: "op-once", jti: "jti-once");
        Assert.NotNull((await ReadAsync(session, Open(first))).Result);
        await Wait.UntilAsync(() => Agent.Assets.ActiveReads == 0, "the read's slot");

        foreach (var replay in new[] { first, Grant(session, fixture, op: "op-once", jti: "jti-fresh"), Grant(session, fixture, op: "op-fresh", jti: "jti-once") })
        {
            var (result, code, bytes) = await ReadAsync(session, Open(replay));
            Assert.Null(result);
            Assert.Equal(AssetReadErrors.GrantReplayed, code);
            Assert.Empty(bytes);
        }
        var lines = await Wait.AuditAsync(_home.Environment().Audit,
            a => a.Count(l => l["outcome"]!.GetValue<string>() == AssetReadErrors.GrantReplayed) == 3);
        Assert.Equal(3, lines.Count(l => l["outcome"]!.GetValue<string>() == AssetReadErrors.GrantReplayed));
    }

    // ================================================================= the owner's machine decides

    [Fact]
    public async Task Disabling_the_opt_in_refuses_the_next_read_at_once_and_drops_the_feature()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetReadV1));

        Store.SetOptIn(NodeId, false);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.Disabled, code);
        Assert.Empty(bytes);
        await AuditLineAsync(AssetReadErrors.Disabled);

        // The CLI tells the agent: the link is set up again, and its hello no longer lists the feature.
        var before = session.LinkSessionId;
        Agent.AssetsChanged();
        await Wait.UntilAsync(() => _server!.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before, "the new link");
        var relinked = _server!.FindSession(NodeId)!;
        Assert.False(relinked.HasFeature(LinkFeatures.AssetReadV1));
        var refused = await ReadAsync(relinked, Open(Grant(relinked, fixture)));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.Empty(refused.Bytes);
    }

    [Fact]
    public async Task A_removed_fixture_gets_no_bytes()
    {
        var fixture = Enroll();
        var session = await StartAsync();

        Assert.Equal(fixture, Store.Remove(NodeId));
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.NotEnrolled, code);
        Assert.Empty(bytes);
        Assert.True(Store.DeleteFile(NodeId, fixture.AssetId));
        Assert.False(File.Exists(FixturePath));
    }

    [Fact]
    public async Task The_feature_is_advertised_only_with_the_opt_in_and_a_fixture()
    {
        // Neither: a node that never opted in lists exactly what it listed before.
        var session = await StartAsync();
        Assert.False(session.HasFeature(LinkFeatures.AssetReadV1));
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        var refused = await ReadAsync(session, Open(AssetReadGrant.Issue(_controller,
            new AssetGrantBinding(NodeId, LeafInstallId, NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, session.LinkSessionId), "op-1",
            _fixtureId, 1, 10, new string('0', 64), "jti-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30))));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.Empty(refused.Bytes);

        async Task<LinkSession> RelinkAsync()
        {
            var before = _server!.FindSession(NodeId)!.LinkSessionId;
            Agent.AssetsChanged();
            await Wait.UntilAsync(() => _server.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before
                                        && Agent.Client?.Status == LinkClientStatus.Online, "the new link");
            return _server.FindSession(NodeId)!;
        }

        // Opt-in without a fixture: not listed.
        Store.SetOptIn(NodeId, true);
        Assert.False((await RelinkAsync()).HasFeature(LinkFeatures.AssetReadV1));

        // A fixture with the opt-in off: not listed.
        Enroll();
        Store.SetOptIn(NodeId, false);
        Assert.False((await RelinkAsync()).HasFeature(LinkFeatures.AssetReadV1));

        // Both: listed.
        Store.SetOptIn(NodeId, true);
        Assert.True((await RelinkAsync()).HasFeature(LinkFeatures.AssetReadV1));

        // Removed: not listed again.
        Store.Remove(NodeId);
        Assert.False((await RelinkAsync()).HasFeature(LinkFeatures.AssetReadV1));
    }

    // ================================================================= confinement and integrity

    [Fact]
    public async Task A_file_changed_after_enrollment_gets_zero_bytes()
    {
        var fixture = Enroll();
        var session = await StartAsync();

        // Same size, other content.
        var changed = Png(FixtureBytes, seed: 8);
        File.WriteAllBytes(FixturePath, changed);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.IntegrityMismatch, code);
        Assert.Empty(bytes);

        // Grown by one byte.
        File.WriteAllBytes(FixturePath, [.. _png, 0]);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.IntegrityMismatch, code);
        Assert.Empty(bytes);

        // Gone.
        File.Delete(FixturePath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.Missing, code);
        Assert.Empty(bytes);
    }

    [WindowsFact("junctions and hard links are the Windows link kinds a user can make without privileges")]
    public async Task On_windows_a_junction_or_hard_link_swapped_in_after_enrollment_gets_zero_bytes()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        // An identical copy outside the root: integrity alone would pass it, so only confinement can refuse.
        var decoyFolder = Path.Combine(_outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        File.WriteAllBytes(Path.Combine(decoyFolder, _fixtureId), _png);

        // 1. The files folder replaced by a junction to the decoy folder.
        var aside = FilesFolder + ".aside";
        Directory.Move(FilesFolder, aside);
        Mklink("/J", FilesFolder, decoyFolder);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(FilesFolder);
        Directory.Move(aside, FilesFolder);

        // 2. The file replaced by a junction of the same name.
        File.Move(FixturePath, FixturePath + ".aside");
        Mklink("/J", FixturePath, decoyFolder);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(FixturePath);

        // 3. The file replaced by a hard link to the decoy (same bytes, two names).
        Mklink("/H", FixturePath, Path.Combine(decoyFolder, _fixtureId));
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(FixturePath);

        // Put back: the real file reads again.
        File.Move(FixturePath + ".aside", FixturePath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(code);
        Assert.Equal(_png, bytes);
    }

    [NonWindowsFact("symbolic links: O_NOFOLLOW, openat under the held root and /proc/self/fd")]
    public async Task Off_windows_a_symlink_or_hard_link_swapped_in_after_enrollment_gets_zero_bytes()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        var decoyFolder = Path.Combine(_outside, "decoy");
        Directory.CreateDirectory(decoyFolder);
        var decoy = Path.Combine(decoyFolder, _fixtureId);
        File.WriteAllBytes(decoy, _png);

        var aside = FilesFolder + ".aside";
        Directory.Move(FilesFolder, aside);
        Directory.CreateSymbolicLink(FilesFolder, decoyFolder);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(FilesFolder);
        Directory.Move(aside, FilesFolder);

        File.Move(FixturePath, FixturePath + ".aside");
        File.CreateSymbolicLink(FixturePath, decoy);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(FixturePath);

        using (var ln = Process.Start("ln", [decoy, FixturePath]))
        {
            ln.WaitForExit(5000);
            Assert.Equal(0, ln.ExitCode);
        }
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        File.Delete(FixturePath);

        File.Move(FixturePath + ".aside", FixturePath);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(code);
        Assert.Equal(_png, bytes);
    }

    /// <summary>
    /// S8 R6 F3: a link above the files folder, below the node's data folder (the pairing's root <c>assets/&lt;node id&gt;</c>,
    /// or <c>assets</c> itself), swapped for one that points at an identical copy elsewhere, fixture.json included. The
    /// state and the bytes then agree with the grant, so only confinement can refuse.
    /// </summary>
    [Fact]
    public async Task A_link_above_the_files_folder_gets_zero_bytes_and_an_audit_line()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        var root = Store.Root(NodeId);
        var assets = Path.GetDirectoryName(root)!;

        // 1. The pairing's root replaced by a link to a copy.
        var rootCopy = Path.Combine(_outside, "root-copy");
        CopyTree(root, rootCopy);
        Directory.Move(root, root + ".aside");
        LinkFolder(root, rootCopy);
        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Null(result);
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Assert.Contains("bytes 0", (await AuditLineAsync(AssetReadErrors.UnsafePath))["detail"]!.GetValue<string>());
        Directory.Delete(root);
        Directory.Move(root + ".aside", root);

        // 2. The assets folder replaced by a link to a copy.
        var assetsCopy = Path.Combine(_outside, "assets-copy");
        CopyTree(assets, assetsCopy);
        Directory.Move(assets, assets + ".aside");
        LinkFolder(assets, assetsCopy);
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
        Assert.Equal(AssetReadErrors.UnsafePath, code);
        Assert.Empty(bytes);
        Directory.Delete(assets);
        Directory.Move(assets + ".aside", assets);

        // Put back: the real root reads again.
        (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));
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
        var fixture = Enroll();
        var session = await StartAsync();
        var gate = new GatedStream();
        using var cancel = new CancellationTokenSource();

        // A 16 KiB window and a destination that holds the first chunk: the node blocks with the file open.
        var read = AssetReadClient.ReadAsync(session, Open(Grant(session, fixture)), gate, cancel.Token, window: 16 * 1024);
        await gate.FirstWrite.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Agent.Assets.ActiveReads);
        if (OperatingSystem.IsWindows())
            Assert.Throws<IOException>(() => new FileStream(FixturePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        cancel.Cancel(); // the reader gives up: its channel is reset
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        gate.Release();

        await Wait.UntilAsync(() => Agent.Assets.ActiveReads == 0, "the read to end");
        // The handle is closed: the file can be opened exclusively and deleted.
        new FileStream(FixturePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        var line = await AuditLineAsync("reset:" + LinkErrorCodes.Closed);
        var sent = long.Parse(line["detail"]!.GetValue<string>().Split("bytes ")[1]);
        Assert.InRange(sent, 1, 64 * 1024 + 16 * 1024);
        Assert.True(gate.Written < FixtureBytes);
    }

    [Fact]
    public async Task Removing_the_fixture_ends_a_read_in_flight()
    {
        var fixture = Enroll();
        var session = await StartAsync();
        var gate = new GatedStream();
        var read = AssetReadClient.ReadAsync(session, Open(Grant(session, fixture)), gate, CancellationToken.None, window: 16 * 1024);
        await gate.FirstWrite.WaitAsync(TimeSpan.FromSeconds(10));

        Store.Remove(NodeId);
        Agent.AssetsChanged();
        gate.Release();

        var error = await Assert.ThrowsAsync<AssetReadException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(AssetReadErrors.Withdrawn, error.Code);
        await Wait.UntilAsync(() => Agent.Assets.ActiveReads == 0, "the read to end");
        Assert.True(Store.DeleteFile(NodeId, fixture.AssetId));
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
        var fixture = Enroll();
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        var env = _home.Environment();
        await using var server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => new ServerSide(),
            Features = [LinkFeatures.AssetReadV1],
        });
        var assets = new AssetReadHost(Store, () => pairing, env.Audit, env.Log);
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
        Assert.True(session.HasFeature(LinkFeatures.AssetReadV1));

        var (result, code, bytes) = await ReadAsync(session, Open(Grant(session, fixture)));

        Assert.Null(result);
        Assert.Equal(AssetReadErrors.LinkNotEncrypted, code);
        Assert.Empty(bytes);
        await AuditLineAsync(AssetReadErrors.LinkNotEncrypted);
        stop.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
    }

    // ================================================================= enrollment on the machine

    [Fact]
    public async Task Enrollment_needs_the_owners_explicit_opt_in_and_one_fresh_small_png()
    {
        var source = Path.Combine(_outside, "source.png");
        File.WriteAllBytes(source, _png);
        var output = new StringWriter();
        var commands = new NodeCommands(_home.Environment(), output);

        Assert.Equal(NodeExitCodes.Refused, await commands.RunAsync(["lab", "asset-fixture", "add", source, "--asset-id", _fixtureId], default));
        Assert.Contains("--lab-opt-in", output.ToString());
        Assert.False(Store.Load(NodeId).OptIn);
        Assert.False(Directory.Exists(FilesFolder) && File.Exists(FixturePath));

        foreach (var bad in new[] { "stable-" + _fixtureId, "x.jpg", "../" + _fixtureId, "a\\b.png" })
            Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["lab", "asset-fixture", "add", source, "--asset-id", bad, "--lab-opt-in"], default));
        var large = Path.Combine(_outside, "large.png");
        File.WriteAllBytes(large, Png((int)AssetReadGrant.MaxPilotBytes + 1, 3));
        Assert.Equal(NodeExitCodes.Failed, await commands.RunAsync(["lab", "asset-fixture", "add", large, "--asset-id", _fixtureId, "--lab-opt-in"], default));
        var text = Path.Combine(_outside, "text.png");
        File.WriteAllText(text, new string('x', 1000));
        Assert.Equal(NodeExitCodes.Failed, await commands.RunAsync(["lab", "asset-fixture", "add", text, "--asset-id", _fixtureId, "--lab-opt-in"], default));
        Assert.Null(Store.Load(NodeId).Fixture);

        var lastWrite = new DateTime(2026, 11, 30, 8, 15, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, lastWrite);
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["lab", "asset-fixture", "add", source, "--asset-id", _fixtureId, "--lab-opt-in"], default));
        var state = Store.Load(NodeId);
        Assert.True(state.OptIn);
        Assert.Equal(new AssetFixture(_fixtureId, FixtureBytes, Convert.ToHexStringLower(SHA256.HashData(_png)), lastWrite, 1, state.Fixture!.EnrolledAt),
            state.Fixture);
        Assert.Equal(_png, File.ReadAllBytes(FixturePath));
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(FixturePath));
        Assert.Single(Directory.GetFiles(FilesFolder)); // no temporary left beside it

        // One fixture: a second add is refused; remove, then a new enrollment takes the next generation.
        Assert.Equal(NodeExitCodes.Refused, await commands.RunAsync(["lab", "asset-fixture", "add", source, "--asset-id", "b" + _fixtureId, "--lab-opt-in"], default));
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["lab", "asset-fixture", "remove"], default));
        Assert.False(File.Exists(FixturePath));
        Assert.Null(Store.Load(NodeId).Fixture);
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["lab", "asset-fixture", "add", source, "--asset-id", _fixtureId, "--lab-opt-in"], default));
        Assert.Equal(2, Store.Load(NodeId).Fixture!.Generation);

        // Disable keeps the fixture and turns reads off; enable needs the opt-in flag again.
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["lab", "asset-fixture", "disable"], default));
        Assert.False(Store.IsReadable(NodeId));
        Assert.NotNull(Store.Load(NodeId).Fixture);
        Assert.Equal(NodeExitCodes.Refused, await commands.RunAsync(["lab", "asset-fixture", "enable"], default));
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["lab", "asset-fixture", "enable", "--lab-opt-in"], default));
        Assert.True(Store.IsReadable(NodeId));

        // Each local change is audited.
        var audit = _home.Environment().Audit.Read();
        Assert.Contains(audit, l => l["name"]!.GetValue<string>() == "asset-fixture-add");
        Assert.Contains(audit, l => l["name"]!.GetValue<string>() == "asset-fixture-remove");
    }

    [Fact]
    public void The_asset_root_is_private_to_this_pairing_and_this_user()
    {
        Enroll();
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
            // Everything inside inherits the same single rule.
            var fileRules = new FileInfo(FixturePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            Assert.Equal(WindowsIdentity.GetCurrent().User, Assert.Single(fileRules.Cast<FileSystemAccessRule>()).IdentityReference);
        }
        else
        {
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal(Private, File.GetUnixFileMode(root));
            Assert.Equal(Private, File.GetUnixFileMode(FilesFolder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FixturePath));
        }
    }
}
