using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IEndpointRouteBuilder = Microsoft.AspNetCore.Routing.IEndpointRouteBuilder;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Configuration;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// The canonical descriptor the kernel loaded for one transfer (S8 audit 3, finding 3), and nothing else: the asset id,
/// the node its location row names, the row's generation, size and SHA-256, and the kernel's operation id. Never a path.
/// </summary>
public sealed record NodeAssetDescriptor(string AssetId, string NodeId, long Generation, long Size, string Sha256, string OperationId)
{
    /// <summary>A descriptor is a few hundred bytes; a larger body is refused unread.</summary>
    public const int MaxBodyBytes = 4096;

    private static readonly string[] Members = ["assetId", "nodeId", "generation", "size", "sha256", "operationId"];

    private static readonly JsonDocumentOptions Strict = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4 };

    /// <summary>
    /// The descriptor in <paramref name="json"/>, or null with the problem: exactly the six members, each once, with
    /// its type and grammar (the pilot's fixture id, a node id, a SHA-256 in lower-case hex, a size of 1 byte to
    /// <see cref="AssetReadGrant.MaxPilotBytes"/>). An unknown member (a path, say) is refused, never ignored. The
    /// problem names the member, never its value.
    /// </summary>
    public static NodeAssetDescriptor? Parse(ReadOnlyMemory<byte> json, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(json, Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("The body must be a JSON object.", out problem);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? assetId = null, nodeId = null, sha256 = null, operationId = null;
            long generation = -1, size = -1;
            foreach (var member in root.EnumerateObject())
            {
                if (!Members.Contains(member.Name, StringComparer.Ordinal))
                    return Fail($"Unknown member '{Printable(member.Name)}': the descriptor is exactly {string.Join(", ", Members)}.", out problem);
                if (!seen.Add(member.Name)) return Fail($"'{member.Name}' appears twice.", out problem);
                var value = member.Value;
                switch (member.Name)
                {
                    case "generation" or "size":
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                            return Fail($"'{member.Name}' must be an integer.", out problem);
                        if (member.Name == "generation") generation = number;
                        else size = number;
                        break;
                    default:
                        if (value.ValueKind != JsonValueKind.String) return Fail($"'{member.Name}' must be a string.", out problem);
                        var text = value.GetString();
                        switch (member.Name)
                        {
                            case "assetId": assetId = text; break;
                            case "nodeId": nodeId = text; break;
                            case "sha256": sha256 = text; break;
                            default: operationId = text; break;
                        }
                        break;
                }
            }
            if (seen.Count != Members.Length)
                return Fail($"Missing {string.Join(", ", Members.Where(name => !seen.Contains(name)))}.", out problem);
            if (!AssetIds.IsFixtureId(assetId))
                return Fail("'assetId' is not a pilot asset id (the kernel's id grammar, a fresh .png, not stable-).", out problem);
            if (!KernelNode.IsNodeId(nodeId)) return Fail("'nodeId' must be node_ followed by a 26-character ULID.", out problem);
            if (generation < 0) return Fail("'generation' must be 0 or more.", out problem);
            if (size is < 1 or > AssetReadGrant.MaxPilotBytes)
                return Fail($"'size' must be between 1 and {AssetReadGrant.MaxPilotBytes}.", out problem);
            if (!AssetIds.IsSha256(sha256)) return Fail("'sha256' must be 64 lower-case hex digits.", out problem);
            if (!IsOperationId(operationId))
                return Fail("'operationId' must be 1 to 128 of A-Z a-z 0-9 . _ : -.", out problem);
            return new NodeAssetDescriptor(assetId!, nodeId!, generation, size, sha256!, operationId!);
        }
        catch (JsonException)
        {
            return Fail("The body is not one JSON object.", out problem);
        }
    }

    private static bool IsOperationId(string? value)
        => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');

    private static string Printable(string name)
        => name.Length <= 40 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? name : "(unprintable)";

    private static NodeAssetDescriptor? Fail(string message, out string? problem)
    {
        problem = message;
        return null;
    }
}

/// <summary>
/// <c>POST /nodes/internal/asset-read</c> (S8 R2): the kernel reads the pilot's one enrolled fixture from the enrolled
/// pairing's node, over that node's live encrypted link, and gets the bytes only once all of them arrived and matched
/// its descriptor.
/// <list type="number">
/// <item>Caller: the kernel's service identity (<see cref="SettingsEndpoints.IsRedLeafService"/>, as every
/// <c>service:redleaf</c>-only route decides it) from a direct loopback peer with no forwarding header
/// (<see cref="NodeHub.RefusePeer"/>, NodeHub's rule); then <see cref="NodeUse.ReadAsset"/>, decided before
/// <see cref="NodeAccess"/>'s defaults. Anything else is 403 with no read.</item>
/// <item>Lab gate: <see cref="NodeAssetReadPilotConfig"/> names the one pairing (node id and the Leaf install id it
/// recorded); unset, or another node, is 403.</item>
/// <item>The descriptor, strictly (<see cref="NodeAssetDescriptor.Parse"/>).</item>
/// <item>The node: known, remote, confirmed, not revoked, attached now, its link encrypted (the session's transport is
/// Noise and the node's plaintext is refused) and <c>asset.read.v1</c> negotiated.</item>
/// <item>One transfer per node at a time (no single-flight, no cache): a second is 429.</item>
/// <item>A fresh grant (<see cref="AssetReadGrant.Issue"/>, the controller key the session negotiated, bound to the
/// node, the Leaf install id, that key id and the live link session id, a fresh jti, <see cref="GrantLifetime"/>) and a
/// fresh <c>blob</c> channel (<see cref="AssetReadClient"/>), received into a buffer of the descriptor's size.</item>
/// <item>A fixed budget (<see cref="DefaultBudget"/>) and an idle bound (<see cref="DefaultIdle"/> without a byte);
/// either, or the kernel's abort, resets the channel (the node stops and closes its file) and answers nothing.</item>
/// <item>Length and SHA-256 recomputed over the buffer against the descriptor (the trailer is only the completeness
/// check); only then 200 <c>application/octet-stream</c> with its Content-Length. Every failure is a typed JSON error
/// with none of the asset's bytes.</item>
/// </list>
/// Mapped on the app, outside the endpoint registry and excluded from description: never in <c>/discover</c> or OpenAPI.
/// The kernel's public <c>/compute</c> proxy blocks <c>/compute/nodes/internal</c> and below.
/// </summary>
public sealed class NodeAssetReader
{
    public const string Route = "/nodes/internal/asset-read";

    /// <summary>The whole request, from the grant to the last byte.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(30);

    /// <summary>The longest wait for the first byte, or between two.</summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromSeconds(10);

    /// <summary>A grant only has to reach the node's OPEN check; it outlives the budget by nothing.</summary>
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan OfflineRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BusyRetryAfter = TimeSpan.FromSeconds(1);

    private readonly NodeRegistry _registry;
    private readonly NodeHub _hub;
    private readonly Func<NodeAssetReadPilotConfig?> _pilot;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, byte> _busy = new(StringComparer.Ordinal);

    public NodeAssetReader(NodeRegistry registry, NodeHub hub, Func<NodeAssetReadPilotConfig?> pilot, Action<string> log, TimeProvider? time = null)
    {
        _registry = registry;
        _hub = hub;
        _pilot = pilot;
        _log = log;
        _time = time ?? TimeProvider.System;
    }

    internal TimeSpan Budget { get; init; } = DefaultBudget;
    internal TimeSpan Idle { get; init; } = DefaultIdle;

    /// <summary>The blob channel's receive window (tests make it small to hold a transfer mid-way); null = the class default.</summary>
    internal int? Window { get; init; }

    // Test hooks: each runs on the read's token (cancelled by the abort, the budget or the idle bound).
    internal Func<CancellationToken, Task>? BeforeOpen { get; set; }
    internal Func<long, CancellationToken, Task>? AfterChunk { get; set; }
    internal Func<CancellationToken, Task>? AfterVerified { get; set; }

    public static IEndpointConventionBuilder MapRoute(IEndpointRouteBuilder app, NodeAssetReader reader)
        => app.MapPost(Route, reader.HandleAsync).ExcludeFromDescription();

    public async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;

        if (!SettingsEndpoints.IsRedLeafService(context.User))
        {
            await RefuseAsync(context, new(StatusCodes.Status403Forbidden, "service_only", "Only the kernel reads node assets."));
            return;
        }
        if (NodeHub.RefusePeer(context) is { } peer)
        {
            await RefuseAsync(context, new(peer.Status, peer.Code, "Only the kernel's direct loopback call reads node assets."));
            return;
        }
        if (_pilot() is not { IsConfigured: true } pilot)
        {
            await RefuseAsync(context, new(StatusCodes.Status403Forbidden, "asset_read_pilot_off",
                "No pairing is enrolled for remote asset reads on this RedCompute."));
            return;
        }

        var body = await ReadBodyAsync(context.Request, aborted);
        if (body is null)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_descriptor",
                $"The body must be one JSON descriptor of at most {NodeAssetDescriptor.MaxBodyBytes} bytes."));
            return;
        }
        if (NodeAssetDescriptor.Parse(body.Value, out var problem) is not { } descriptor)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_descriptor", problem!));
            return;
        }

        var failure = await ReadAsync(context, pilot, descriptor);
        if (failure is null) return;
        if (aborted.IsCancellationRequested)
        {
            Log(descriptor, "client_aborted");
            return; // the kernel is gone: nothing to answer
        }
        Log(descriptor, failure.Code);
        await RefuseAsync(context, failure);
    }

    /// <summary>Null when the verified bytes were written; else what to answer.</summary>
    private async Task<Refusal?> ReadAsync(HttpContext context, NodeAssetReadPilotConfig pilot, NodeAssetDescriptor descriptor)
    {
        if (!string.Equals(descriptor.NodeId, pilot.NodeId, StringComparison.Ordinal))
            return new(StatusCodes.Status403Forbidden, "asset_read_node_not_enrolled", "That node is not the pairing enrolled for remote asset reads.");
        if (_registry.Find(descriptor.NodeId) is not { } node || !NodeAccess.Allows(context.User, node, NodeUse.ReadAsset))
            return new(StatusCodes.Status404NotFound, "node_not_found", "No remote node has that id.");
        if (node.Status == NodeStatus.Revoked || _hub.Server.IsRevoked(node.Id))
            return new(StatusCodes.Status409Conflict, "node_revoked", "This node was revoked.");
        if (!node.Confirmed)
            return new(StatusCodes.Status409Conflict, "node_not_confirmed", "This node's owner has not confirmed it.");
        if (_hub.Server.FindSession(node.Id) is not { IsAttached: true } session)
            return new(StatusCodes.Status503ServiceUnavailable, "node_offline", "The node has no live link.", OfflineRetryAfter);
        if (session.ControllerKeyId is not { } keyId || session.PeerStaticKey is null || !_registry.LinkSecurity(node.Id).E2eRequired)
            return new(StatusCodes.Status409Conflict, "link_not_encrypted", "The node's link is not end-to-end encrypted; reads need it.");
        if (!session.HasFeature(LinkFeatures.AssetReadV1))
            return new(StatusCodes.Status409Conflict, "feature_not_negotiated", $"The node's link did not negotiate {LinkFeatures.AssetReadV1}.");
        if (_hub.ControllerKey(keyId) is not { } key)
            return new(StatusCodes.Status503ServiceUnavailable, "link_key_unavailable", "RedCompute's node link key does not open.", OfflineRetryAfter);

        if (!_busy.TryAdd(node.Id, 0))
            return new(StatusCodes.Status429TooManyRequests, "asset_read_busy", "Another read from this node is in flight.", BusyRetryAfter);
        try
        {
            return await TransferAsync(context, pilot, descriptor, session, keyId, key);
        }
        finally
        {
            _busy.TryRemove(node.Id, out _);
        }
    }

    private async Task<Refusal?> TransferAsync(HttpContext context, NodeAssetReadPilotConfig pilot, NodeAssetDescriptor descriptor,
        LinkSession session, string keyId, NodeLink.Noise.NoiseKeyPair key)
    {
        var now = _time.GetUtcNow();
        AssetReadGrant grant;
        try
        {
            grant = AssetReadGrant.Issue(key, new AssetGrantBinding(descriptor.NodeId, pilot.LeafInstallId, keyId, session.LinkSessionId),
                descriptor.OperationId, descriptor.AssetId, descriptor.Generation, descriptor.Size, descriptor.Sha256,
                "jti_" + Guid.NewGuid().ToString("N"), now, now + GrantLifetime);
        }
        catch (ArgumentException)
        {
            return new(StatusCodes.Status503ServiceUnavailable, "asset_read_pilot_misconfigured",
                "The enrolled pairing's Leaf install id is not a valid grant field.");
        }

        using var budget = new CancellationTokenSource(Budget, _time);
        using var idle = new CancellationTokenSource(Idle, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, budget.Token, idle.Token);
        var ct = linked.Token;
        var buffer = new BoundedBuffer(descriptor.Size, async (received, token) =>
        {
            try
            {
                idle.CancelAfter(Idle);
            }
            catch (ObjectDisposedException)
            {
            }
            if (AfterChunk is { } hook) await hook(received, token);
        }, ct);

        Refusal? Stopped()
        {
            if (context.RequestAborted.IsCancellationRequested)
                return new(499, "client_aborted", "The kernel abandoned the read.");
            if (budget.IsCancellationRequested)
                return new(StatusCodes.Status504GatewayTimeout, "asset_read_budget_exceeded",
                    $"The read did not finish within {Budget.TotalSeconds:0.###} s.");
            return new(StatusCodes.Status504GatewayTimeout, "asset_read_idle_timeout",
                $"The node sent nothing for {Idle.TotalSeconds:0.###} s.");
        }

        try
        {
            if (BeforeOpen is { } before) await before(ct);
            await AssetReadClient.ReadAsync(session, new AssetReadOpen(descriptor.AssetId, descriptor.OperationId, grant), buffer, ct, Window);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // AssetReadClient reset the channel (or the open was given up and reset): the node stops and closes its file.
            return Stopped();
        }
        catch (AssetReadException refused)
        {
            return refused.Code switch
            {
                AssetReadErrors.Busy => new(StatusCodes.Status429TooManyRequests, refused.Code, "The node is serving another read.", BusyRetryAfter),
                LinkErrorCodes.ClassNotSupported => new(StatusCodes.Status409Conflict, "feature_not_negotiated",
                    $"The node's link did not negotiate {LinkFeatures.AssetReadV1}."),
                LinkErrorCodes.LinkReset or LinkErrorCodes.Closed => new(StatusCodes.Status503ServiceUnavailable, "node_offline",
                    "The node's link ended during the read.", OfflineRetryAfter),
                _ => new(StatusCodes.Status502BadGateway, Code(refused.Code), "The node refused or did not complete the read."),
            };
        }
        catch (LinkChannelResetException reset)
        {
            return new(StatusCodes.Status503ServiceUnavailable, "node_offline", $"The node's link could not open a channel ({Code(reset.Code)}).",
                OfflineRetryAfter);
        }

        // The kernel's values decide: the node's trailer and the grant agreed, now the bytes themselves.
        if (!buffer.Overflowed && buffer.Length == descriptor.Size
            && Convert.ToHexStringLower(SHA256.HashData(buffer.Bytes.AsSpan(0, (int)buffer.Length))) == descriptor.Sha256)
        {
            try
            {
                if (AfterVerified is { } after) await after(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            if (context.RequestAborted.IsCancellationRequested) return Stopped();

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = descriptor.Size;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await context.Response.Body.WriteAsync(buffer.Bytes.AsMemory(0, (int)descriptor.Size), context.RequestAborted);
            return null;
        }
        return new(StatusCodes.Status502BadGateway, AssetReadErrors.IntegrityMismatch, "The bytes differ from the descriptor's size or SHA-256.");
    }

    /// <summary>A code from the node, if it is one of the link's or the asset read's; anything else is not echoed.</summary>
    private static string Code(string code)
        => code.Length <= 64 && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '.') ? code : "asset_read_failed";

    private void Log(NodeAssetDescriptor descriptor, string code)
        => _log($"[AssetRead] {descriptor.AssetId} generation {descriptor.Generation.ToString(CultureInfo.InvariantCulture)} "
                + $"on {descriptor.NodeId} (operation {descriptor.OperationId}): {code}");

    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > NodeAssetDescriptor.MaxBodyBytes) return null;
        var buffer = new byte[NodeAssetDescriptor.MaxBodyBytes + 1];
        var total = 0;
        try
        {
            int read;
            while (total < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(total), ct)) > 0)
                total += read;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or BadHttpRequestException)
        {
            return null;
        }
        return total is 0 or > NodeAssetDescriptor.MaxBodyBytes ? null : buffer.AsMemory(0, total);
    }

    private static Task RefuseAsync(HttpContext context, Refusal refusal)
    {
        if (context.RequestAborted.IsCancellationRequested) return Task.CompletedTask;
        context.Response.StatusCode = refusal.Status;
        if (refusal.RetryAfter is { } retryAfter)
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return context.Response.WriteAsJsonAsync(new { error = refusal.Code, message = refusal.Message });
    }

    private sealed record Refusal(int Status, string Code, string Message, TimeSpan? RetryAfter = null);

    /// <summary>
    /// Where a read lands: exactly the descriptor's size, in memory (at most <see cref="AssetReadGrant.MaxPilotBytes"/>).
    /// A write past the end is recorded and dropped (the receiver never makes one: it fails the read first), so the
    /// verification refuses it. Never throws into the link.
    /// </summary>
    private sealed class BoundedBuffer(long capacity, Func<long, CancellationToken, Task> progress, CancellationToken ct) : Stream
    {
        public byte[] Bytes { get; } = new byte[capacity];
        public bool Overflowed { get; private set; }
        private long _length;

        public override long Length => _length;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Overflowed) return;
            if (_length + buffer.Length > Bytes.Length)
            {
                Overflowed = true;
                return;
            }
            buffer.CopyTo(Bytes.AsMemory((int)_length));
            _length += buffer.Length;
            try
            {
                await progress(_length, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The read was given up: AssetReadClient resets the channel itself, with its own code.
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
