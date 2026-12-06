using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Forward;

namespace RedCompute.NodeLink.Assets;

/// <summary>The operations of <c>asset.store.v1</c>, as named in the OPEN meta's <c>assetOp</c>.</summary>
public static class AssetOps
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Delete = "delete";

    /// <summary>The grant verb an operation needs; null for an unknown operation.</summary>
    public static string? VerbFor(string? op) => op switch
    {
        Read => AssetGrant.ReadVerb,
        Write => AssetGrant.WriteVerb,
        Delete => AssetGrant.DeleteVerb,
        _ => null,
    };
}

/// <summary>
/// The OPEN meta of one asset operation on a server-opened <c>blob</c> channel:
/// <c>{"assetOp": "read"|"write"|"delete", "assetId", "operationId", "grant": {…}}</c>, exactly those members.
/// <list type="bullet">
/// <item><b>read</b>: the server half-closes at once; the node sends the file's bytes, then CLOSE with the
/// <see cref="ForwardTrailer"/> <c>{bytes, sha256}</c>.</item>
/// <item><b>write</b>: the meta also carries <c>blockSize</c> and <c>blockListRoot</c> (equal to the grant's). The server
/// sends the block list (<see cref="AssetBlocks"/>, 32 bytes per block), then exactly the grant's bytes, and half-closes
/// with the file bytes' trailer; the node checks the list against the grant's root, each block against the list before
/// writing it to a temporary file, then the whole file against the grant, publishes it and closes with
/// <see cref="AssetWriteTrailer"/> <c>{bytes, sha256, blockSize, blockListRoot}</c> as it computed them.</item>
/// <item><b>delete</b>: the server half-closes at once; the node closes with <c>{"deleted": bool}</c>.</item>
/// </list>
/// Any refusal is a RESET with an <see cref="AssetErrors"/> code and no content byte. A fresh channel and grant per
/// attempt; no path is ever sent.
/// </summary>
public sealed record AssetOpen(string Op, string AssetId, string OperationId, AssetGrant Grant, long? BlockSize = null,
    string? BlockListRoot = null)
{
    /// <summary>A write's OPEN: the block list's size and root, as its grant binds them.</summary>
    public static AssetOpen ForWrite(AssetGrant grant) =>
        new(AssetOps.Write, grant.AssetId, grant.OperationId, grant, grant.BlockSize, grant.BlockListRoot);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] GrantMembers =
        ["verb", "leafInstallId", "controllerKeyId", "linkSessionId", "nodeId", "operationId", "assetId", "generation", "size",
         "sha256", "jti", "notBefore", "expiresAt", "signature"];

    private static readonly string[] BlockMembers = ["blockSize", "blockListRoot"];

    public JsonObject ToMeta()
    {
        var meta = new JsonObject
        {
            ["assetOp"] = Op,
            ["assetId"] = AssetId,
            ["operationId"] = OperationId,
            ["grant"] = JsonSerializer.SerializeToNode(Grant, Json),
        };
        if (BlockSize is { } blockSize) meta["blockSize"] = blockSize;
        if (BlockListRoot is { } root) meta["blockListRoot"] = root;
        return meta;
    }

    /// <summary>The request in <paramref name="meta"/>, or null when it is not exactly one (unknown or missing members included).</summary>
    public static AssetOpen? Parse(JsonObject? meta)
    {
        try
        {
            // A write carries the block list's size and root, beside the request and inside the grant; nothing else does.
            if (meta is null || Text(meta["assetOp"]) is not { } op || AssetOps.VerbFor(op) is null) return null;
            var blocks = op == AssetOps.Write;
            if (meta.Count != (blocks ? 6 : 4)
                || Text(meta["assetId"]) is not { } assetId || Text(meta["operationId"]) is not { } operationId
                || meta["grant"] is not JsonObject grant || grant.Count != GrantMembers.Length + (blocks ? 2 : 0)
                || !GrantMembers.All(name => grant.ContainsKey(name)) || blocks && !BlockMembers.All(name => grant.ContainsKey(name)))
                return null;
            long? blockSize = null;
            string? blockListRoot = null;
            if (blocks)
            {
                if (meta["blockSize"] is not JsonValue size || size.GetValueKind() != JsonValueKind.Number
                    || Text(meta["blockListRoot"]) is not { } root)
                    return null;
                blockSize = size.GetValue<long>();
                blockListRoot = root;
            }
            foreach (var (name, value) in grant)
            {
                var number = name is "generation" or "size" or "notBefore" or "expiresAt" or "blockSize";
                if (value is not JsonValue member || member.GetValueKind() != (number ? JsonValueKind.Number : JsonValueKind.String))
                    return null;
            }
            var parsed = grant.Deserialize<AssetGrant>(Json);
            return parsed is null ? null : new AssetOpen(op, assetId, operationId, parsed, blockSize, blockListRoot);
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
    /// <see cref="AssetErrors.GrantReplayed"/> when either was already spent, <see cref="AssetErrors.Busy"/> when full.
    /// </summary>
    public string? TrySpend(string linkSessionId, AssetGrant grant)
    {
        var jti = $"{linkSessionId}\njti\n{grant.Jti}";
        var operation = $"{linkSessionId}\nop\n{grant.OperationId}";
        var until = grant.ExpiresAt + AssetGrant.ClockSkewSeconds;
        lock (_gate)
        {
            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            if (_spent.Count >= capacity)
                foreach (var (key, expiry) in _spent.ToArray())
                    if (expiry < now) _spent.Remove(key);
            if (_spent.ContainsKey(jti) || _spent.ContainsKey(operation)) return AssetErrors.GrantReplayed;
            if (_spent.Count + 2 > capacity) return AssetErrors.Busy;
            _spent[jti] = until;
            _spent[operation] = until;
            return null;
        }
    }
}

/// <summary>An asset operation that ended without its result: the node's refusal code, or the receiver's own finding.</summary>
public sealed class AssetException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// What a completed read or write delivered: the byte count and SHA-256 that matched the node's trailer and the grant;
/// for a write, also the block size and list root the node computed from the bytes it received.
/// </summary>
public sealed record AssetTransferResult(long Bytes, string Sha256, long? BlockSize = null, string? BlockListRoot = null);

/// <summary>The CLOSE payload a node ends a write with: <c>{bytes, sha256, blockSize, blockListRoot}</c>, exactly, as it computed them.</summary>
public sealed record AssetWriteTrailer(long Bytes, string Sha256, long BlockSize, string BlockListRoot)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static AssetWriteTrailer? TryParse(ReadOnlySpan<byte> payload)
    {
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject { Count: 4 } body) return null;
            foreach (var (name, value) in body)
            {
                var number = name is "bytes" or "blockSize";
                if (name is not ("bytes" or "sha256" or "blockSize" or "blockListRoot") || value is not JsonValue member
                    || member.GetValueKind() != (number ? JsonValueKind.Number : JsonValueKind.String))
                    return null;
            }
            var trailer = body.Deserialize<AssetWriteTrailer>(Json);
            return trailer is { Bytes: >= 0 } && AssetIds.IsSha256(trailer.Sha256) && AssetIds.IsSha256(trailer.BlockListRoot) ? trailer : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// The server's side of <c>asset.store.v1</c> (RedCompute's asset routes; the tests' controller): each call opens a
/// fresh <c>blob</c> channel with the request and completes only when the node's answer matches the grant. Cancelling
/// resets the channel, which stops the node's I/O (and, for a write, discards its temporary file).
/// </summary>
public static class AssetStoreClient
{
    /// <summary>Bytes per message the server sends on a write (the node's reads use the same).</summary>
    public const int ChunkBytes = 64 * 1024;

    /// <summary>Reads the grant's asset into <paramref name="destination"/>: exactly its size and SHA-256, or an <see cref="AssetException"/>.</summary>
    public static async Task<AssetTransferResult> ReadAsync(LinkSession session, AssetOpen open, Stream destination,
        CancellationToken ct, int? window = null)
    {
        var receiver = new Receiver(destination, open.Grant.Size, open.Grant.Sha256);
        var channel = await OpenAsync(session, open, receiver, ct, window);
        // The server sends nothing on a read: half-close now, so the channel retires once the node's CLOSE arrives.
        TryClose(channel);
        using var cancel = ct.Register(() => receiver.Cancel(channel));
        return await receiver.Result;
    }

    /// <summary>
    /// Writes <paramref name="hashList"/> (the block list, whose root the grant binds), then <paramref name="source"/>
    /// (exactly the grant's bytes) to the node. Completes when the node published the file and its trailer (size,
    /// SHA-256, block size and list root, as the node computed them) matches the grant. A node that already holds this
    /// exact generation refuses at OPEN with <see cref="AssetErrors.AlreadyStored"/>, which the caller counts as done.
    /// </summary>
    public static async Task<AssetTransferResult> WriteAsync(LinkSession session, AssetOpen open, ReadOnlyMemory<byte> hashList, Stream source,
        CancellationToken ct, int? window = null, Func<long, CancellationToken, Task>? progress = null)
    {
        var receiver = new WriteReceiver(open.Grant);
        var channel = await OpenAsync(session, open, receiver, ct, window);
        using var cancel = ct.Register(() => receiver.Cancel(channel));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long sent = 0;
        try
        {
            for (var at = 0; at < hashList.Length && !receiver.Result.IsCompleted; at += ChunkBytes)
                await channel.SendAsync(hashList.Slice(at, Math.Min(ChunkBytes, hashList.Length - at)).ToArray(), ct);
            var buffer = new byte[ChunkBytes];
            int read;
            while (!receiver.Result.IsCompleted && (read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (sent + read > open.Grant.Size)
                {
                    receiver.Fail(channel, AssetErrors.IntegrityMismatch, $"The source holds more than the grant's {open.Grant.Size} bytes.");
                    break;
                }
                sha.AppendData(buffer, 0, read);
                await channel.SendAsync(buffer.AsMemory(0, read).ToArray(), ct);
                sent += read;
                if (progress is not null) await progress(sent, ct);
            }
            if (!receiver.Result.IsCompleted)
                channel.Close(new ForwardTrailer(sent, Convert.ToHexStringLower(sha.GetHashAndReset())).Encode());
        }
        catch (Exception error) when (error is LinkChannelResetException or InvalidOperationException or ObjectDisposedException
                                          && !ct.IsCancellationRequested)
        {
            // The node reset the channel while we sent: its code is the receiver's result.
        }
        catch
        {
            // Cancelled, or the source failed: the node must not wait for bytes that never come (it discards its
            // temporary file at the RESET). The registration above may not have run yet when the cancel unwound this.
            receiver.Cancel(channel);
            throw;
        }
        return await receiver.Result;
    }

    /// <summary>Asks the node to delete the asset at the grant's generation: true when it did, false when it held another or none.</summary>
    public static async Task<bool> DeleteAsync(LinkSession session, AssetOpen open, CancellationToken ct, int? window = null)
    {
        var receiver = new DeleteReceiver();
        var channel = await OpenAsync(session, open, receiver, ct, window);
        TryClose(channel);
        using var cancel = ct.Register(() => receiver.Cancel(channel));
        return await receiver.Result;
    }

    private static async Task<LinkChannelHandle> OpenAsync(LinkSession session, AssetOpen open, IChannelHandler handler,
        CancellationToken ct, int? window)
    {
        try
        {
            return await session.OpenChannelAsync(new ChannelOpenRequest(ChannelClasses.Blob.Name, Window: window, Meta: open.ToMeta()),
                handler, ct);
        }
        catch (LinkChannelResetException refused)
        {
            throw new AssetException(refused.Code, refused.Message);
        }
    }

    private static void TryClose(LinkChannelHandle channel)
    {
        try
        {
            channel.Close();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static void TryReset(LinkChannelHandle channel, string code, string message)
    {
        try
        {
            channel.Reset(code, message);
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or LinkChannelResetException)
        {
        }
    }

    /// <summary>The common end of every receiver: one result, a cancel that resets the channel, a failure that resets it with a code.</summary>
    private abstract class Outcome<T>
    {
        protected readonly TaskCompletionSource<T> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Result => Completion.Task;

        public void Cancel(LinkChannelHandle channel)
        {
            if (Completion.TrySetCanceled()) TryReset(channel, LinkErrorCodes.Closed, "The server cancelled the asset operation.");
        }

        public void Fail(LinkChannelHandle channel, string code, string message)
        {
            if (Completion.TrySetException(new AssetException(code, message))) TryReset(channel, code, message);
        }

        public void OnReset(LinkChannelHandle channel, string code, string message) =>
            Completion.TrySetException(new AssetException(code, message));
    }

    private sealed class Receiver(Stream destination, long expectedBytes, string expectedSha256) : Outcome<AssetTransferResult>, IChannelHandler
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _bytes;

        public async ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (Result.IsCompleted) return;
            _bytes += data.Payload.Length;
            if (_bytes > expectedBytes)
            {
                Fail(channel, AssetErrors.IntegrityMismatch, $"The node sent more than the grant's {expectedBytes} bytes.");
                return;
            }
            _sha.AppendData(data.Payload.Span);
            await destination.WriteAsync(data.Payload, ct);
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (Result.IsCompleted) return ValueTask.CompletedTask;
            var sha = Convert.ToHexStringLower(_sha.GetHashAndReset());
            if (ForwardTrailer.Check(channel.RemoteClosePayload.Span, _bytes, sha) is { } truncated)
                Fail(channel, AssetErrors.Truncated, truncated.Message);
            else if (_bytes != expectedBytes || sha != expectedSha256)
                Fail(channel, AssetErrors.IntegrityMismatch, "The bytes differ from the grant's size or SHA-256.");
            else
                Completion.TrySetResult(new AssetTransferResult(_bytes, sha));
            return ValueTask.CompletedTask;
        }

        void IChannelHandler.OnReset(LinkChannelHandle channel, string code, string message) => OnReset(channel, code, message);
    }

    /// <summary>A write's answer: the node's CLOSE trailer, which must be the grant's size, SHA-256, block size and list root (it sends no data).</summary>
    private sealed class WriteReceiver(AssetGrant grant) : Outcome<AssetTransferResult>, IChannelHandler
    {
        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            Fail(channel, AssetErrors.BadRequest, "The node sent data on a write.");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (Result.IsCompleted) return ValueTask.CompletedTask;
            if (AssetWriteTrailer.TryParse(channel.RemoteClosePayload.Span) is not { } trailer)
                Fail(channel, AssetErrors.Truncated, "The node closed the write without a valid trailer.");
            else if (trailer.Bytes != grant.Size || trailer.Sha256 != grant.Sha256 || trailer.BlockSize != grant.BlockSize
                     || trailer.BlockListRoot != grant.BlockListRoot)
                Fail(channel, AssetErrors.IntegrityMismatch, "The node stored other bytes, or another block list, than the grant's.");
            else
                Completion.TrySetResult(new AssetTransferResult(trailer.Bytes, trailer.Sha256, trailer.BlockSize, trailer.BlockListRoot));
            return ValueTask.CompletedTask;
        }

        void IChannelHandler.OnReset(LinkChannelHandle channel, string code, string message) => OnReset(channel, code, message);
    }

    /// <summary>A delete's answer: the node's CLOSE payload <c>{"deleted": bool}</c>.</summary>
    private sealed class DeleteReceiver : Outcome<bool>, IChannelHandler
    {
        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            Fail(channel, AssetErrors.BadRequest, "The node sent data on a delete.");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (Result.IsCompleted) return ValueTask.CompletedTask;
            if (ParseDeleted(channel.RemoteClosePayload.Span) is { } deleted) Completion.TrySetResult(deleted);
            else Fail(channel, AssetErrors.BadRequest, "The node closed the delete without {\"deleted\": bool}.");
            return ValueTask.CompletedTask;
        }

        void IChannelHandler.OnReset(LinkChannelHandle channel, string code, string message) => OnReset(channel, code, message);
    }

    /// <summary>The payload a node closes a delete with.</summary>
    public static byte[] DeletedPayload(bool deleted) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["deleted"] = deleted });

    internal static bool? ParseDeleted(ReadOnlySpan<byte> payload)
    {
        try
        {
            return JsonNode.Parse(payload) is JsonObject { Count: 1 } body && body["deleted"] is JsonValue value
                   && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                ? value.GetValue<bool>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
