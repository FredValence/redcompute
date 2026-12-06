using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// S8 R1: the asset read grant (signed by the pinned controller key under its own domain, bound to pairing, controller,
/// link, operation and asset, at most 60 s), the strict OPEN meta, the asset id grammar and the per-link replay guard.
/// </summary>
public sealed class AssetReadGrantTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private const string Sha = "0f343b0931126a20f133d67c2b018a3b5d7e5f2e0c7c8d9a1b2c3d4e5f607182";

    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly AssetGrantBinding _binding;

    public AssetReadGrantTests() =>
        _binding = new AssetGrantBinding("node_1", "leaf_install_1", NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, "ls_1");

    public void Dispose() => _controller.Dispose();

    private AssetReadGrant Issue(NoiseKeyPair? key = null, AssetGrantBinding? binding = null, string op = "op-1", string asset = "a1b2.png",
        long generation = 3, long size = 1000, string sha = Sha, string jti = "jti-1", int notBefore = 0, int lifetime = 30)
        => AssetReadGrant.Issue(key ?? _controller, binding ?? _binding, op, asset, generation, size, sha, jti,
            Now.AddSeconds(notBefore), Now.AddSeconds(notBefore + lifetime));

    [Fact]
    public void A_grant_verifies_for_its_binding_and_survives_the_wire()
    {
        var grant = Issue();
        var open = new AssetReadOpen("a1b2.png", "op-1", grant);
        var parsed = AssetReadOpen.Parse(JsonNode.Parse(open.ToMeta().ToJsonString())!.AsObject())!;

        Assert.Equal(open, parsed);
        Assert.Null(parsed.Grant.Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(parsed.Grant.Verify(_controller.PublicKey, _binding, Now.AddSeconds(29)));
    }

    [Fact]
    public void Each_bound_field_is_checked()
    {
        var grant = Issue();
        Assert.Equal(AssetReadErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { NodeId = "node_2" }, Now));
        Assert.Equal(AssetReadErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { LeafInstallId = "leaf_2" }, Now));
        Assert.Equal(AssetReadErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { ControllerKeyId = "lk_other" }, Now));
        Assert.Equal(AssetReadErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { LinkSessionId = "ls_2" }, Now));

        // Any signed field changed after signing breaks the signature.
        foreach (var altered in new[]
                 {
                     grant with { AssetId = "other.png" }, grant with { OperationId = "op-2" }, grant with { Generation = 4 },
                     grant with { Size = 1001 }, grant with { Sha256 = Sha.Replace('0', '1') }, grant with { Jti = "jti-2" },
                     grant with { ExpiresAt = grant.ExpiresAt + 1 }, grant with { NotBefore = grant.NotBefore - 1 },
                     grant with { NodeId = "node_2" }, grant with { LinkSessionId = "ls_2" },
                 })
            Assert.Equal(AssetReadErrors.GrantInvalid, altered.Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void Another_key_and_a_bad_signature_are_invalid()
    {
        using var other = NoiseKeyPair.Generate();
        Assert.Equal(AssetReadErrors.GrantInvalid, Issue(other).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetReadErrors.GrantInvalid, Issue().Verify(other.PublicKey, _binding, Now));
        Assert.Equal(AssetReadErrors.GrantInvalid, (Issue() with { Signature = "not base64!" }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetReadErrors.GrantInvalid, (Issue() with { Signature = "" }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetReadErrors.GrantInvalid, (Issue() with { Verb = "asset.write.v1" }).Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void The_asset_domain_is_separate_from_every_other_signature_of_the_controller_key()
    {
        var grant = Issue();
        // The same key and fields under another domain, or the session command's domain, never verify.
        foreach (var domain in new[] { "leaf.node-link.ai-session.command.v1", "leaf.node-link.asset-grant.v2", "" })
        {
            var foreign = grant with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(grant.SigningBytes(domain))) };
            Assert.Equal(AssetReadErrors.GrantInvalid, foreign.Verify(_controller.PublicKey, _binding, Now));
        }

        // A session command the controller signed is not an asset grant, and vice versa.
        var command = SessionRuntimeGrant.Issue(_controller, new SessionRuntimeScope("node_1", "rt-1", "s-1", 0, "o", "a"),
            SessionRuntimeOperation.Inspect, "op-1", Now.AddSeconds(30), [1]);
        var borrowed = grant with { Signature = NodeLinkKeyInfo.Base64Url(command.Signature) };
        Assert.Equal(AssetReadErrors.GrantInvalid, borrowed.Verify(_controller.PublicKey, _binding, Now));
        Assert.False((command with { Signature = NodeLinkKeyInfo.FromBase64Url(grant.Signature) })
            .Verify(_controller.PublicKey, "node_1", "rt-1", SessionRuntimeOperation.Inspect, Now));

        // The signed bytes start with the ASCII domain line; a session command's start with '{'.
        Assert.StartsWith(AssetReadGrant.Domain + "\n", System.Text.Encoding.ASCII.GetString(grant.SigningBytes(AssetReadGrant.Domain)));
    }

    [Fact]
    public void The_lifetime_is_at_most_sixty_seconds_and_checked_against_the_clock()
    {
        Assert.Throws<ArgumentException>(() => Issue(lifetime: 61));
        Assert.Throws<ArgumentException>(() => Issue(lifetime: 0));
        Assert.Null(Issue(lifetime: 60).Verify(_controller.PublicKey, _binding, Now));

        var grant = Issue();
        Assert.Equal(AssetReadErrors.GrantExpired, grant.Verify(_controller.PublicKey, _binding, Now.AddSeconds(30)));
        Assert.Equal(AssetReadErrors.GrantExpired, grant.Verify(_controller.PublicKey, _binding, Now.AddMinutes(10)));
        Assert.Equal(AssetReadErrors.GrantNotYetValid, Issue(notBefore: 20).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Issue(notBefore: AssetReadGrant.ClockSkewSeconds).Verify(_controller.PublicKey, _binding, Now));
    }

    [Theory]
    [InlineData("3f2a9c1e-0b7d-4e55-9a11-2c3d4e5f6a7b.png", true)]
    [InlineData("A1.png", true)]
    [InlineData("stable-0123abcd.png", false)]
    [InlineData("STABLE-0123abcd.png", false)]
    [InlineData("abc.jpg", false)]
    [InlineData("abc.PNG", false)]
    [InlineData(".png", false)]
    [InlineData("../abc.png", false)]
    [InlineData("..\\abc.png", false)]
    [InlineData("a/b.png", false)]
    [InlineData("a\\b.png", false)]
    [InlineData("C:\\abc.png", false)]
    [InlineData("abc.png:stream", false)]
    [InlineData("ABCDEF~1.PNG", false)]
    [InlineData("abc..png", false)]
    [InlineData("abc.png.", false)]
    [InlineData("-abc.png", false)]
    [InlineData("abc .png", false)]
    [InlineData("", false)]
    public void Fixture_ids_are_fresh_png_ids_in_the_kernels_grammar(string id, bool fixture)
    {
        Assert.Equal(fixture, AssetIds.IsFixtureId(id));
        if (fixture) Assert.True(AssetIds.IsAssetId(id));
    }

    [Fact]
    public void The_open_meta_is_parsed_strictly()
    {
        var meta = new AssetReadOpen("a1b2.png", "op-1", Issue()).ToMeta();
        Assert.NotNull(AssetReadOpen.Parse(meta));

        var extra = meta.DeepClone().AsObject();
        extra["path"] = "C:\\Windows\\win.ini";
        Assert.Null(AssetReadOpen.Parse(extra));

        var missing = meta.DeepClone().AsObject();
        missing.Remove("operationId");
        Assert.Null(AssetReadOpen.Parse(missing));

        var version = meta.DeepClone().AsObject();
        version["assetRead"] = 2;
        Assert.Null(AssetReadOpen.Parse(version));

        var grantExtra = meta.DeepClone().AsObject();
        grantExtra["grant"]!.AsObject()["path"] = "/etc/passwd";
        Assert.Null(AssetReadOpen.Parse(grantExtra));

        var stringSize = meta.DeepClone().AsObject();
        stringSize["grant"]!["size"] = "1000";
        Assert.Null(AssetReadOpen.Parse(stringSize));

        Assert.Null(AssetReadOpen.Parse(null));
        Assert.Null(AssetReadOpen.Parse(new JsonObject()));
    }

    [Fact]
    public void The_replay_guard_spends_jti_and_operation_once_per_link_until_expiry()
    {
        var time = new ManualTime(Now);
        var guard = new AssetReplayGuard(time, capacity: 4);
        var grant = Issue();

        Assert.Null(guard.TrySpend("ls_1", grant));
        Assert.Equal(AssetReadErrors.GrantReplayed, guard.TrySpend("ls_1", grant));
        Assert.Equal(AssetReadErrors.GrantReplayed, guard.TrySpend("ls_1", Issue(jti: "jti-2")));       // same operation
        Assert.Equal(AssetReadErrors.GrantReplayed, guard.TrySpend("ls_1", Issue(op: "op-2")));         // same jti
        Assert.Null(guard.TrySpend("ls_2", grant));                                                     // another link
        Assert.Equal(AssetReadErrors.Busy, guard.TrySpend("ls_3", Issue(op: "op-3", jti: "jti-3")));    // full: refuses, forgets nothing

        time.Now = Now.AddSeconds(30 + AssetReadGrant.ClockSkewSeconds + 1);
        Assert.Null(guard.TrySpend("ls_3", Issue(op: "op-3", jti: "jti-3")));
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
