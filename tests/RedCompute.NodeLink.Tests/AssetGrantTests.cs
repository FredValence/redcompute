using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// S8 R1, generalized by the product surface: the asset grant for a read, write or delete (signed by the pinned controller
/// key under its own domain, bound to verb, pairing, controller, link, operation and asset, at most 60 s and 64 MiB), the
/// strict OPEN meta, the asset id grammar and the per-link replay guard.
/// </summary>
public sealed class AssetGrantTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private const string Sha = "0f343b0931126a20f133d67c2b018a3b5d7e5f2e0c7c8d9a1b2c3d4e5f607182";

    private readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private readonly AssetGrantBinding _binding;

    public AssetGrantTests() =>
        _binding = new AssetGrantBinding("node_1", "leaf_install_1", NodeLinkKeyInfo.For(_controller.PublicKey).KeyId, "ls_1");

    public void Dispose() => _controller.Dispose();

    private AssetGrant Issue(NoiseKeyPair? key = null, AssetGrantBinding? binding = null, string op = "op-1", string asset = "a1b2.png",
        long generation = 3, long size = 1000, string sha = Sha, string jti = "jti-1", int notBefore = 0, int lifetime = 30,
        string verb = AssetGrant.ReadVerb)
        => AssetGrant.Issue(key ?? _controller, binding ?? _binding, verb, op, asset, generation, size, sha, jti,
            Now.AddSeconds(notBefore), Now.AddSeconds(notBefore + lifetime));

    [Fact]
    public void A_grant_verifies_for_its_binding_and_survives_the_wire()
    {
        var grant = Issue();
        var open = new AssetOpen(AssetOps.Read, "a1b2.png", "op-1", grant);
        var parsed = AssetOpen.Parse(JsonNode.Parse(open.ToMeta().ToJsonString())!.AsObject())!;

        Assert.Equal(open, parsed);
        Assert.Null(parsed.Grant.Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(parsed.Grant.Verify(_controller.PublicKey, _binding, Now.AddSeconds(29)));
    }

    [Fact]
    public void Each_verb_signs_its_own_grant_and_maps_to_one_operation()
    {
        var write = Issue(verb: AssetGrant.WriteVerb, size: AssetGrant.MaxBytes);
        var delete = Issue(verb: AssetGrant.DeleteVerb, size: 0, sha: AssetGrant.EmptySha256);
        Assert.Null(write.Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(delete.Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetGrant.ReadVerb, AssetOps.VerbFor(AssetOps.Read));
        Assert.Equal(AssetGrant.WriteVerb, AssetOps.VerbFor(AssetOps.Write));
        Assert.Equal(AssetGrant.DeleteVerb, AssetOps.VerbFor(AssetOps.Delete));
        Assert.Null(AssetOps.VerbFor("list"));

        // The verb is signed: a read grant relabelled as a write, or the reverse, no longer verifies.
        Assert.Equal(AssetErrors.GrantInvalid, (Issue() with { Verb = AssetGrant.WriteVerb }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, (write with { Verb = AssetGrant.ReadVerb }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, (delete with { Verb = AssetGrant.WriteVerb }).Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void Sizes_are_at_most_64_mib_and_a_delete_names_no_bytes()
    {
        Assert.Throws<ArgumentException>(() => Issue(size: AssetGrant.MaxBytes + 1));
        Assert.Throws<ArgumentException>(() => Issue(verb: AssetGrant.WriteVerb, size: AssetGrant.MaxBytes + 1));
        Assert.Throws<ArgumentException>(() => Issue(size: -1));
        Assert.Null(Issue(size: AssetGrant.MaxBytes).Verify(_controller.PublicKey, _binding, Now));
        Assert.Throws<ArgumentException>(() => Issue(verb: AssetGrant.DeleteVerb, size: 1000, sha: AssetGrant.EmptySha256));
        Assert.Throws<ArgumentException>(() => Issue(verb: AssetGrant.DeleteVerb, size: 0, sha: Sha));
        Assert.Throws<ArgumentException>(() => Issue(verb: "asset.list.v1"));
        // A grant beyond the cap that arrives signed anyway is invalid at the node.
        var huge = Issue(size: 10) with { Size = AssetGrant.MaxBytes + 1 };
        Assert.Equal(AssetErrors.GrantInvalid, huge.Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetGrant.EmptySha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([])));
    }

    [Fact]
    public void Each_bound_field_is_checked()
    {
        var grant = Issue();
        Assert.Equal(AssetErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { NodeId = "node_2" }, Now));
        Assert.Equal(AssetErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { LeafInstallId = "leaf_2" }, Now));
        Assert.Equal(AssetErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { ControllerKeyId = "lk_other" }, Now));
        Assert.Equal(AssetErrors.GrantMismatch, grant.Verify(_controller.PublicKey, _binding with { LinkSessionId = "ls_2" }, Now));

        // Any signed field changed after signing breaks the signature.
        foreach (var altered in new[]
                 {
                     grant with { AssetId = "other.png" }, grant with { OperationId = "op-2" }, grant with { Generation = 4 },
                     grant with { Size = 1001 }, grant with { Sha256 = Sha.Replace('0', '1') }, grant with { Jti = "jti-2" },
                     grant with { ExpiresAt = grant.ExpiresAt + 1 }, grant with { NotBefore = grant.NotBefore - 1 },
                     grant with { NodeId = "node_2" }, grant with { LinkSessionId = "ls_2" },
                 })
            Assert.Equal(AssetErrors.GrantInvalid, altered.Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void Another_key_and_a_bad_signature_are_invalid()
    {
        using var other = NoiseKeyPair.Generate();
        Assert.Equal(AssetErrors.GrantInvalid, Issue(other).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, Issue().Verify(other.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, (Issue() with { Signature = "not base64!" }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, (Issue() with { Signature = "" }).Verify(_controller.PublicKey, _binding, Now));
        Assert.Equal(AssetErrors.GrantInvalid, (Issue() with { Verb = "asset.list.v1" }).Verify(_controller.PublicKey, _binding, Now));
    }

    [Fact]
    public void The_asset_domain_is_separate_from_every_other_signature_of_the_controller_key()
    {
        var grant = Issue();
        // The same key and fields under another domain, or the session command's domain, never verify.
        foreach (var domain in new[] { "leaf.node-link.ai-session.command.v1", "leaf.node-link.asset-grant.v2", "" })
        {
            var foreign = grant with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(grant.SigningBytes(domain))) };
            Assert.Equal(AssetErrors.GrantInvalid, foreign.Verify(_controller.PublicKey, _binding, Now));
        }

        // A session command the controller signed is not an asset grant, and vice versa.
        var command = SessionRuntimeGrant.Issue(_controller, new SessionRuntimeScope("node_1", "rt-1", "s-1", 0, "o", "a"),
            SessionRuntimeOperation.Inspect, "op-1", Now.AddSeconds(30), [1]);
        var borrowed = grant with { Signature = NodeLinkKeyInfo.Base64Url(command.Signature) };
        Assert.Equal(AssetErrors.GrantInvalid, borrowed.Verify(_controller.PublicKey, _binding, Now));
        Assert.False((command with { Signature = NodeLinkKeyInfo.FromBase64Url(grant.Signature) })
            .Verify(_controller.PublicKey, "node_1", "rt-1", SessionRuntimeOperation.Inspect, Now));

        // The signed bytes start with the ASCII domain line; a session command's start with '{'.
        Assert.StartsWith(AssetGrant.Domain + "\n", System.Text.Encoding.ASCII.GetString(grant.SigningBytes(AssetGrant.Domain)));
    }

    [Fact]
    public void The_lifetime_is_at_most_sixty_seconds_and_checked_against_the_clock()
    {
        Assert.Throws<ArgumentException>(() => Issue(lifetime: 61));
        Assert.Throws<ArgumentException>(() => Issue(lifetime: 0));
        Assert.Null(Issue(lifetime: 60).Verify(_controller.PublicKey, _binding, Now));

        var grant = Issue();
        Assert.Equal(AssetErrors.GrantExpired, grant.Verify(_controller.PublicKey, _binding, Now.AddSeconds(30)));
        Assert.Equal(AssetErrors.GrantExpired, grant.Verify(_controller.PublicKey, _binding, Now.AddMinutes(10)));
        Assert.Equal(AssetErrors.GrantNotYetValid, Issue(notBefore: 20).Verify(_controller.PublicKey, _binding, Now));
        Assert.Null(Issue(notBefore: AssetGrant.ClockSkewSeconds).Verify(_controller.PublicKey, _binding, Now));
    }

    [Theory]
    [InlineData("3f2a9c1e-0b7d-4e55-9a11-2c3d4e5f6a7b.png", true)]
    [InlineData("A1.png", true)]
    [InlineData("stable-0123abcd.png", true)]
    [InlineData("abc.jpg", true)]
    [InlineData("thumb_256.webp", true)]
    [InlineData("abc", true)]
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
    public void Asset_ids_are_the_kernels_plain_file_name_grammar(string id, bool valid) => Assert.Equal(valid, AssetIds.IsAssetId(id));

    [Fact]
    public void Asset_ids_are_at_most_200_characters() =>
        Assert.Equal([true, false], new[] { new string('a', 200), new string('a', 201) }.Select(AssetIds.IsAssetId));

    [Fact]
    public void The_open_meta_is_parsed_strictly()
    {
        var meta = new AssetOpen(AssetOps.Read, "a1b2.png", "op-1", Issue()).ToMeta();
        Assert.NotNull(AssetOpen.Parse(meta));
        Assert.Equal(["assetOp", "assetId", "operationId", "grant"], meta.Select(p => p.Key));

        var extra = meta.DeepClone().AsObject();
        extra["path"] = "C:\\Windows\\win.ini";
        Assert.Null(AssetOpen.Parse(extra));

        var missing = meta.DeepClone().AsObject();
        missing.Remove("operationId");
        Assert.Null(AssetOpen.Parse(missing));

        foreach (var op in new JsonNode?[] { "list", "READ", "", 1, null })
        {
            var unknown = meta.DeepClone().AsObject();
            unknown["assetOp"] = op;
            Assert.Null(AssetOpen.Parse(unknown));
        }
        foreach (var op in new[] { AssetOps.Write, AssetOps.Delete })
        {
            var other = meta.DeepClone().AsObject();
            other["assetOp"] = op;
            Assert.Equal(op, AssetOpen.Parse(other)!.Op); // the verb is matched to the operation by the node, after the signature
        }

        var grantExtra = meta.DeepClone().AsObject();
        grantExtra["grant"]!.AsObject()["path"] = "/etc/passwd";
        Assert.Null(AssetOpen.Parse(grantExtra));

        var stringSize = meta.DeepClone().AsObject();
        stringSize["grant"]!["size"] = "1000";
        Assert.Null(AssetOpen.Parse(stringSize));

        Assert.Null(AssetOpen.Parse(null));
        Assert.Null(AssetOpen.Parse(new JsonObject()));
    }

    [Fact]
    public void The_replay_guard_spends_jti_and_operation_once_per_link_until_expiry()
    {
        var time = new ManualTime(Now);
        var guard = new AssetReplayGuard(time, capacity: 4);
        var grant = Issue();

        Assert.Null(guard.TrySpend("ls_1", grant));
        Assert.Equal(AssetErrors.GrantReplayed, guard.TrySpend("ls_1", grant));
        Assert.Equal(AssetErrors.GrantReplayed, guard.TrySpend("ls_1", Issue(jti: "jti-2")));       // same operation
        Assert.Equal(AssetErrors.GrantReplayed, guard.TrySpend("ls_1", Issue(op: "op-2")));         // same jti
        Assert.Null(guard.TrySpend("ls_2", grant));                                                     // another link
        Assert.Equal(AssetErrors.Busy, guard.TrySpend("ls_3", Issue(op: "op-3", jti: "jti-3")));    // full: refuses, forgets nothing

        time.Now = Now.AddSeconds(30 + AssetGrant.ClockSkewSeconds + 1);
        Assert.Null(guard.TrySpend("ls_3", Issue(op: "op-3", jti: "jti-3")));
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
