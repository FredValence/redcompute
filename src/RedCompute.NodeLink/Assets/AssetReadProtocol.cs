using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Forward;

namespace RedCompute.NodeLink.Assets;

/// <summary>
/// The OPEN meta of one asset read on a server-opened <c>blob</c> channel (S8 R1):
/// <c>{"assetRead": 1, "assetId", "operationId", "grant": {…}}</c>, exactly those members. The node answers with the
/// file's bytes, then CLOSE with the <see cref="ForwardTrailer"/> <c>{bytes, sha256}</c>; or RESET with an
/// <see cref="AssetReadErrors"/> code and no content byte. A fresh channel and grant per attempt; no path is ever sent.
/// </summary>
public sealed record AssetReadOpen(string AssetId, string OperationId, AssetReadGrant Grant)
{
    public const int Version = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] GrantMembers =
        ["verb", "leafInstallId", "controllerKeyId", "linkSessionId", "nodeId", "operationId", "assetId", "generation", "size",
         "sha256", "jti", "notBefore", "expiresAt", "signature"];

    public JsonObject ToMeta() => new()
    {
        ["assetRead"] = Version,
        ["assetId"] = AssetId,
        ["operationId"] = OperationId,
        ["grant"] = JsonSerializer.SerializeToNode(Grant, Json),
    };

    /// <summary>The request in <paramref name="meta"/>, or null when it is not exactly one (unknown or missing members included).</summary>
    public static AssetReadOpen? Parse(JsonObject? meta)
    {
        try
        {
            if (meta is null || meta.Count != 4
                || meta["assetRead"] is not JsonValue version || version.GetValueKind() != JsonValueKind.Number
                || !version.TryGetValue<int>(out var v) || v != Version
                || Text(meta["assetId"]) is not { } assetId || Text(meta["operationId"]) is not { } operationId
                || meta["grant"] is not JsonObject grant || grant.Count != GrantMembers.Length
                || !GrantMembers.All(name => grant.ContainsKey(name)))
                return null;
            foreach (var (name, value) in grant)
            {
                var number = name is "generation" or "size" or "notBefore" or "expiresAt";
                if (value is not JsonValue member || member.GetValueKind() != (number ? JsonValueKind.Number : JsonValueKind.String))
                    return null;
            }
            var parsed = grant.Deserialize<AssetReadGrant>(Json);
            return parsed is null ? null : new AssetReadOpen(assetId, operationId, parsed);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

/// <summary>
/// The per-link replay guard (S8 audit 3, finding 1): a grant's jti and its operation id are each spent once on a link
/// session, remembered until the grant expires (plus the clock skew). A full guard refuses rather than forgets.
/// </summary>
public sealed class AssetReplayGuard(TimeProvider? time = null, int capacity = 4096)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _spent = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public int Count { get { lock (_gate) return _spent.Count; } }

    /// <summary>
    /// Spends <paramref name="grant"/>'s jti and operation id on <paramref name="linkSessionId"/>: null on success,
    /// <see cref="AssetReadErrors.GrantReplayed"/> when either was already spent, <see cref="AssetReadErrors.Busy"/> when full.
    /// </summary>
    public string? TrySpend(string linkSessionId, AssetReadGrant grant)
    {
        var jti = $"{linkSessionId}\njti\n{grant.Jti}";
        var operation = $"{linkSessionId}\nop\n{grant.OperationId}";
        var until = grant.ExpiresAt + AssetReadGrant.ClockSkewSeconds;
        lock (_gate)
        {
            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            if (_spent.Count >= capacity)
                foreach (var (key, expiry) in _spent.ToArray())
                    if (expiry < now) _spent.Remove(key);
            if (_spent.ContainsKey(jti) || _spent.ContainsKey(operation)) return AssetReadErrors.GrantReplayed;
            if (_spent.Count + 2 > capacity) return AssetReadErrors.Busy;
            _spent[jti] = until;
            _spent[operation] = until;
            return null;
        }
    }
}

/// <summary>An asset read that ended without verified bytes: the node's refusal code, or the receiver's own finding.</summary>
public sealed class AssetReadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What a completed read delivered: the byte count and SHA-256 that matched the node's trailer and the grant.</summary>
public sealed record AssetReadResult(long Bytes, string Sha256);

/// <summary>
/// The server's side of one asset read (for R2's route; the tests' controller): opens a fresh <c>blob</c> channel with
/// the request, writes what arrives to a destination, and completes only when the byte count and SHA-256 equal both
/// the node's trailer and the grant. Cancelling resets the channel, which stops the node's I/O.
/// </summary>
public static class AssetReadClient
{
    public static async Task<AssetReadResult> ReadAsync(LinkSession session, AssetReadOpen open, Stream destination,
        CancellationToken ct, int? window = null)
    {
        var receiver = new Receiver(destination, open.Grant.Size, open.Grant.Sha256);
        LinkChannelHandle channel;
        try
        {
            channel = await session.OpenChannelAsync(new ChannelOpenRequest(ChannelClasses.Blob.Name, Window: window, Meta: open.ToMeta()),
                receiver, ct);
        }
        catch (LinkChannelResetException refused)
        {
            throw new AssetReadException(refused.Code, refused.Message);
        }
        // The server sends nothing on a read: half-close now, so the channel retires once the node's CLOSE arrives.
        try
        {
            channel.Close();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
        }
        using var cancel = ct.Register(() => receiver.Cancel(channel));
        return await receiver.Result;
    }

    private sealed class Receiver(Stream destination, long expectedBytes, string expectedSha256) : IChannelHandler
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly TaskCompletionSource<AssetReadResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _bytes;

        public Task<AssetReadResult> Result => _result.Task;

        public void Cancel(LinkChannelHandle channel)
        {
            if (!_result.TrySetCanceled()) return;
            try
            {
                channel.Reset(LinkErrorCodes.Closed, "The reader cancelled the asset read.");
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or LinkChannelResetException)
            {
            }
        }

        public async ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (_result.Task.IsCompleted) return;
            _bytes += data.Payload.Length;
            if (_bytes > expectedBytes)
            {
                Fail(channel, AssetReadErrors.IntegrityMismatch, $"The node sent more than the grant's {expectedBytes} bytes.");
                return;
            }
            _sha.AppendData(data.Payload.Span);
            await destination.WriteAsync(data.Payload, ct);
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (_result.Task.IsCompleted) return ValueTask.CompletedTask;
            var sha = Convert.ToHexStringLower(_sha.GetHashAndReset());
            if (ForwardTrailer.Check(channel.RemoteClosePayload.Span, _bytes, sha) is { } truncated)
                Fail(channel, AssetReadErrors.Truncated, truncated.Message);
            else if (_bytes != expectedBytes || sha != expectedSha256)
                Fail(channel, AssetReadErrors.IntegrityMismatch, "The bytes differ from the grant's size or SHA-256.");
            else
                _result.TrySetResult(new AssetReadResult(_bytes, sha));
            return ValueTask.CompletedTask;
        }

        public void OnReset(LinkChannelHandle channel, string code, string message) =>
            _result.TrySetException(new AssetReadException(code, message));

        private void Fail(LinkChannelHandle channel, string code, string message)
        {
            if (!_result.TrySetException(new AssetReadException(code, message))) return;
            try
            {
                channel.Reset(code, message);
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or LinkChannelResetException)
            {
            }
        }
    }
}
