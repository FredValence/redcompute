using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedCompute.NodeLink.Noise;

namespace RedCompute.NodeLink.Assets;

/// <summary>
/// What a node expects of an asset read grant: its own pairing and the link the channel opened on. Built by the node
/// from its state and the live session, never from the request.
/// </summary>
/// <param name="NodeId">This node's id (one pairing: pairing again mints a new id).</param>
/// <param name="LeafInstallId">The Leaf installation the pairing was made with (<c>serverInstallId</c> at pairing).</param>
/// <param name="ControllerKeyId">The key id of the controller link key this node pinned.</param>
/// <param name="LinkSessionId">The link session the channel was opened on.</param>
public sealed record AssetGrantBinding(string NodeId, string LeafInstallId, string ControllerKeyId, string LinkSessionId);

/// <summary>
/// One asset read, signed by the controller link key the node pinned at pairing (S8 R1). It binds the verb, the Leaf
/// pairing (install id, node id), the controller (key id, and the key itself through the signature) and the link
/// session, the operation, the asset (id, location generation, size, SHA-256), a single-use <see cref="Jti"/> and a
/// lifetime of at most <see cref="MaxLifetimeSeconds"/>.
/// <para>
/// Domain separation: the signed bytes are <see cref="Domain"/> and a newline, then the JSON of the fields, so they
/// never equal what <see cref="SessionRuntimeGrant"/> signs with the same key (a JSON object, first byte <c>{</c>), and
/// the domain names this grant's version. The Noise handshake uses the key for ECDH only and signs nothing.
/// </para>
/// </summary>
public sealed record AssetReadGrant(
    string Verb,
    string LeafInstallId,
    string ControllerKeyId,
    string LinkSessionId,
    string NodeId,
    string OperationId,
    string AssetId,
    long Generation,
    long Size,
    string Sha256,
    string Jti,
    long NotBefore,
    long ExpiresAt,
    string Signature)
{
    public const string Domain = "leaf.node-link.asset-grant.v1";
    public const string ReadVerb = "asset.read.v1";
    public const int MaxLifetimeSeconds = 60;

    /// <summary>Tolerated difference between the controller's clock and the node's, on <see cref="NotBefore"/> only.</summary>
    public const int ClockSkewSeconds = 5;

    /// <summary>The pilot's ceiling on one asset (S8 audit 3: one ordinary PNG of about 1 MiB).</summary>
    public const long MaxPilotBytes = 1024 * 1024;

    /// <summary>Signs a read grant with the controller key. For R2's minting route, and the tests' controller.</summary>
    public static AssetReadGrant Issue(NoiseKeyPair controller, AssetGrantBinding binding, string operationId, string assetId,
        long generation, long size, string sha256, string jti, DateTimeOffset notBefore, DateTimeOffset expiresAt)
    {
        var grant = new AssetReadGrant(ReadVerb, binding.LeafInstallId, binding.ControllerKeyId, binding.LinkSessionId,
            binding.NodeId, operationId, assetId, generation, size, sha256, jti, notBefore.ToUnixTimeSeconds(),
            expiresAt.ToUnixTimeSeconds(), "");
        if (!grant.HasValidFields() || grant.ExpiresAt - grant.NotBefore is <= 0 or > MaxLifetimeSeconds)
            throw new ArgumentException("Invalid asset read grant fields.");
        return grant with { Signature = NodeLinkKeyInfo.Base64Url(controller.SignControllerGrant(grant.SigningBytes(Domain))) };
    }

    /// <summary>
    /// Null when this grant is a valid read grant for <paramref name="binding"/> signed by <paramref name="pinnedControllerKey"/>
    /// at <paramref name="now"/>, else the <see cref="AssetReadErrors"/> code that refuses it. The signature is checked
    /// before any field is compared, so an unsigned grant never learns which field was wrong.
    /// </summary>
    public string? Verify(ReadOnlySpan<byte> pinnedControllerKey, AssetGrantBinding binding, DateTimeOffset now)
    {
        if (!HasValidFields() || Verb != ReadVerb || !NoiseKeyPair.IsValidPublicKey(pinnedControllerKey))
            return AssetReadErrors.GrantInvalid;
        byte[] signature;
        try
        {
            signature = NodeLinkKeyInfo.FromBase64Url(Signature);
        }
        catch (FormatException)
        {
            return AssetReadErrors.GrantInvalid;
        }
        if (signature.Length != NoiseBinding.SignatureLength) return AssetReadErrors.GrantInvalid;
        using (var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = pinnedControllerKey[1..33].ToArray(), Y = pinnedControllerKey[33..65].ToArray() },
        }))
        {
            if (!verifier.VerifyData(SigningBytes(Domain), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return AssetReadErrors.GrantInvalid;
        }
        if (ExpiresAt - NotBefore is <= 0 or > MaxLifetimeSeconds) return AssetReadErrors.GrantInvalid;
        var seconds = now.ToUnixTimeSeconds();
        if (seconds >= ExpiresAt) return AssetReadErrors.GrantExpired;
        if (seconds + ClockSkewSeconds < NotBefore) return AssetReadErrors.GrantNotYetValid;
        if (!Same(NodeId, binding.NodeId) || !Same(LeafInstallId, binding.LeafInstallId)
            || !Same(ControllerKeyId, binding.ControllerKeyId) || !Same(LinkSessionId, binding.LinkSessionId))
            return AssetReadErrors.GrantMismatch;
        return null;
    }

    /// <summary>The bytes the controller signs under <paramref name="domain"/> (tests sign under another to prove separation).</summary>
    internal byte[] SigningBytes(string domain)
    {
        var fields = JsonSerializer.SerializeToUtf8Bytes(new SignedFields(domain, Verb, LeafInstallId, ControllerKeyId, LinkSessionId,
            NodeId, OperationId, AssetId, Generation, Size, Sha256, Jti, NotBefore, ExpiresAt));
        return [.. Encoding.ASCII.GetBytes(domain + "\n"), .. fields];
    }

    private bool HasValidFields() =>
        IsField(Verb) && IsField(LeafInstallId) && IsField(ControllerKeyId) && IsField(LinkSessionId) && IsField(NodeId)
        && IsField(OperationId) && IsField(AssetId) && IsField(Jti) && Generation >= 0 && Size is >= 0 and <= MaxPilotBytes
        && AssetIds.IsSha256(Sha256) && Signature is not null;

    /// <summary>Any identifier: printable, at most 256 characters. The asset id's own grammar is the node's next check.</summary>
    private static bool IsField(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl) && !string.IsNullOrWhiteSpace(value);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private sealed record SignedFields(string Domain, string Verb, string LeafInstallId, string ControllerKeyId,
        string LinkSessionId, string NodeId, string OperationId, string AssetId, long Generation, long Size, string Sha256,
        string Jti, long NotBefore, long ExpiresAt);
}

/// <summary>The asset ids a node accepts (S8 R1): the kernel's strict file-name grammar, and the pilot's fixture rule.</summary>
public static class AssetIds
{
    /// <summary>
    /// The kernel's asset-id grammar as its backup pin checks it (<c>^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$</c>, not ending
    /// in a dot): one plain file name, so no separator, drive, <c>..</c> segment, stream (<c>:</c>) or 8.3 alias (<c>~</c>).
    /// </summary>
    public static bool IsAssetId(string? id)
    {
        if (id is null || id.Length is 0 or > 200 || id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal)) return false;
        if (!char.IsAsciiLetterOrDigit(id[0])) return false;
        foreach (var c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
                return false;
        return true;
    }

    /// <summary>
    /// A pilot fixture: a fresh, ordinary PNG id (<see cref="IsAssetId"/>, ending <c>.png</c>, not a content-addressed
    /// <c>stable-</c> id).
    /// </summary>
    public static bool IsFixtureId(string? id) =>
        IsAssetId(id) && id!.EndsWith(".png", StringComparison.Ordinal) && id.Length > 4
        && !id.StartsWith("stable-", StringComparison.OrdinalIgnoreCase);

    /// <summary>64 lower-case hex characters.</summary>
    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}

/// <summary>The typed refusals of an asset read: the code of the channel's RESET, never with a content byte before it.</summary>
public static class AssetReadErrors
{
    /// <summary>The OPEN's meta is not exactly an asset read request.</summary>
    public const string BadRequest = "asset_read_bad_request";

    /// <summary>The grant is malformed, not signed by the pinned controller key under the asset domain, or overlong.</summary>
    public const string GrantInvalid = "asset_grant_invalid";
    public const string GrantExpired = "asset_grant_expired";
    public const string GrantNotYetValid = "asset_grant_not_yet_valid";

    /// <summary>A valid grant for another node, Leaf, controller key, link, or not for this request.</summary>
    public const string GrantMismatch = "asset_grant_mismatch";

    /// <summary>The grant's jti or operation id was already used on this link.</summary>
    public const string GrantReplayed = "asset_grant_replayed";

    /// <summary>The channel's link is not encrypted to the controller key this node pinned.</summary>
    public const string LinkNotEncrypted = "asset_link_not_encrypted";

    /// <summary>The node's owner did not opt in (or turned it off), or the node has no active pairing.</summary>
    public const string Disabled = "asset_read_disabled";

    /// <summary>The asset id is not the kernel's grammar (path-shaped, a stream, an alias).</summary>
    public const string IdInvalid = "asset_id_invalid";

    /// <summary>No fixture is enrolled, or the id is not the enrolled one.</summary>
    public const string NotEnrolled = "asset_not_enrolled";

    /// <summary>The grant names another location generation than the enrollment.</summary>
    public const string GenerationMismatch = "asset_generation_mismatch";

    /// <summary>Size or SHA-256 differ: grant against enrollment, or the opened bytes against both.</summary>
    public const string IntegrityMismatch = "asset_integrity_mismatch";

    /// <summary>The file is a link or reparse point, has another name, or opened outside the asset root.</summary>
    public const string UnsafePath = "asset_unsafe_path";

    /// <summary>The enrolled file is gone.</summary>
    public const string Missing = "asset_missing";

    /// <summary>Another read is in flight (one transfer at a time in the pilot).</summary>
    public const string Busy = "asset_busy";

    /// <summary>The file could not be read.</summary>
    public const string ReadFailed = "asset_read_failed";

    /// <summary>The bytes received differ from the node's trailer (server side).</summary>
    public const string Truncated = "asset_read_truncated";

    /// <summary>The node's owner removed or disabled the fixture during the read.</summary>
    public const string Withdrawn = "asset_withdrawn";
}
