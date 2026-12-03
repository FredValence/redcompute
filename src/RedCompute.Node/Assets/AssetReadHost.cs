using System.Collections.Concurrent;
using System.Security.Cryptography;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;

namespace RedCompute.Node.Assets;

/// <summary>
/// The node's side of <c>asset.read.v1</c> (S8 R1): one read of the enrolled fixture per server-opened <c>blob</c>
/// channel. At OPEN, under the link's lock and before any disk access: the request's shape, an encrypted link to the
/// pinned controller key, the grant (signature under the asset domain, lifetime, binding to this pairing, controller
/// and link, and to the request), one read at a time, and the per-link replay guard. Then, off the lock: the owner's
/// opt-in and the enrollment (loaded from disk on each read), the id's grammar and that it is the fixture, generation,
/// size and SHA-256 against the grant, the confined open by handle, and the opened bytes against both, all before the
/// first byte goes. The bytes follow, then CLOSE with the <c>{bytes, sha256}</c> trailer. Any refusal is a RESET with
/// an <see cref="AssetReadErrors"/> code, no content byte, and a line in the local audit log. A RESET from the server
/// stops the send and closes the file.
/// </summary>
public sealed class AssetReadHost
{
    public const string AuditKind = "asset";
    private const int ChunkBytes = 64 * 1024;

    private readonly AssetFixtureStore _store;
    private readonly Func<NodePairing?> _pairing;
    private readonly AuditLog _audit;
    private readonly NodeLog _log;
    private readonly TimeProvider _time;
    private readonly AssetReplayGuard _replay;
    private readonly ConcurrentDictionary<Exchange, LinkChannelHandle> _live = new();
    private int _active;

    public AssetReadHost(AssetFixtureStore store, Func<NodePairing?> activePairing, AuditLog audit, NodeLog log, TimeProvider? time = null)
    {
        _store = store;
        _pairing = activePairing;
        _audit = audit;
        _log = log;
        _time = time ?? TimeProvider.System;
        _replay = new AssetReplayGuard(_time);
    }

    /// <summary>Reads holding the one slot (0 or 1); the file is closed before the slot is freed.</summary>
    public int ActiveReads => Volatile.Read(ref _active);

    /// <summary>Whether the hello lists <see cref="LinkFeatures.AssetReadV1"/>: opted in, a fixture enrolled.</summary>
    public bool ShouldAdvertise(string nodeId) => _store.IsReadable(nodeId);

    public static bool IsAssetClass(string @class) => @class == ChannelClasses.Blob.Name;

    /// <summary>
    /// Accepts a read OPEN or throws <see cref="LinkChannelResetException"/> with the refusal's code. Runs under the
    /// session's lock: it reads no file.
    /// </summary>
    public ChannelAcceptance Accept(LinkSession session, ChannelOpenInfo info)
    {
        if (!session.HasFeature(LinkFeatures.AssetReadV1))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported, $"This link did not negotiate {LinkFeatures.AssetReadV1}.");
        var open = AssetReadOpen.Parse(info.Meta);
        if (open is null) throw Refuse(session, null, AssetReadErrors.BadRequest, "The OPEN is not exactly an asset read request.");

        var pairing = _pairing();
        if (pairing is null) throw Refuse(session, open, AssetReadErrors.Disabled, "No active pairing.");
        if (pairing.LinkPin is not { } pin)
            throw Refuse(session, open, AssetReadErrors.LinkNotEncrypted, "This pairing pinned no controller key; reads need an encrypted link.");
        var pinned = pin.PublicKeyBytes();
        if (session.PeerStaticKey is not { } peer || !CryptographicOperations.FixedTimeEquals(peer, pinned))
            throw Refuse(session, open, AssetReadErrors.LinkNotEncrypted, "The channel's link is not encrypted to the pinned controller key.");
        if (pairing.ServerInstallId is not { Length: > 0 } leaf)
            throw Refuse(session, open, AssetReadErrors.GrantMismatch, "This pairing recorded no Leaf install id to bind a grant to.");

        var binding = new AssetGrantBinding(pairing.NodeId, leaf, pin.KeyId, session.LinkSessionId);
        if (open.Grant.Verify(pinned, binding, _time.GetUtcNow()) is { } refused)
            throw Refuse(session, open, refused, "The grant was refused.");
        if (open.AssetId != open.Grant.AssetId || open.OperationId != open.Grant.OperationId)
            throw Refuse(session, open, AssetReadErrors.GrantMismatch, "The request names another asset or operation than its grant.");

        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw Refuse(session, open, AssetReadErrors.Busy, "Another asset read is in flight.");
        if (_replay.TrySpend(session.LinkSessionId, open.Grant) is { } spent)
        {
            Volatile.Write(ref _active, 0);
            throw Refuse(session, open, spent, "The grant's jti or operation id was already used on this link.");
        }
        return new ChannelAcceptance(new Exchange(this, pairing.NodeId, open, session.LinkSessionId));
    }

    /// <summary>Resets every read in flight (the owner removed or disabled the fixture, or ran kill-all).</summary>
    public int ResetAll(string code, string message)
    {
        var reset = 0;
        foreach (var (exchange, channel) in _live.ToArray())
            if (exchange.Abort(channel, code, message))
                reset++;
        return reset;
    }

    private LinkChannelResetException Refuse(LinkSession session, AssetReadOpen? open, string code, string message)
    {
        Audit(open, code, 0, session.LinkSessionId);
        return new LinkChannelResetException(code, message);
    }

    private void Audit(AssetReadOpen? open, string outcome, long bytes, string linkSessionId)
    {
        var asset = open is null ? "?" : AssetIds.IsAssetId(open.AssetId) ? open.AssetId : "(invalid id)";
        var operation = open is null ? "?" : Printable(open.OperationId);
        _audit.Record(AuditKind, LinkFeatures.AssetReadV1, outcome, $"asset {asset} op {operation} bytes {bytes}", linkSessionId);
    }

    private static string Printable(string value) =>
        value.Length <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':') ? value : "(invalid)";

    /// <summary>One read: verified off the link's lock, then streamed.</summary>
    private sealed class Exchange(AssetReadHost host, string nodeId, AssetReadOpen open, string linkSessionId)
        : IChannelHandler, IChannelOpenedHandler
    {
        private readonly CancellationTokenSource _cancel = new();
        private string? _resetCode;
        private int _ended;

        public void OnOpened(LinkChannelHandle channel)
        {
            host._live[this] = channel;
            _ = Task.Run(() => RunAsync(channel));
        }

        private async Task RunAsync(LinkChannelHandle channel)
        {
            var ct = _cancel.Token;
            ConfinedFile? file = null;
            long sent = 0;
            var outcome = "ok";
            try
            {
                var bytes = Verify(ref file);
                for (var offset = 0; offset < bytes.Length; offset += ChunkBytes)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = bytes.AsMemory(offset, Math.Min(ChunkBytes, bytes.Length - offset));
                    await channel.SendAsync(chunk, ct);
                    sent += chunk.Length;
                }
                ct.ThrowIfCancellationRequested();
                channel.Close(new ForwardTrailer(bytes.Length, open.Grant.Sha256).Encode());
            }
            catch (AssetRefusedException refused)
            {
                outcome = refused.Code;
                host._log.Warn($"Asset read refused ({refused.Code}): {refused.Message}");
                TryReset(channel, refused.Code, refused.Message);
            }
            catch (Exception error) when (error is OperationCanceledException or LinkChannelResetException)
            {
                outcome = "reset:" + (Volatile.Read(ref _resetCode) ?? (error as LinkChannelResetException)?.Code ?? LinkErrorCodes.Closed);
            }
            catch (Exception error)
            {
                outcome = AssetReadErrors.ReadFailed;
                host._log.Warn($"Asset read failed: {error.Message}");
                TryReset(channel, AssetReadErrors.ReadFailed, "The node could not read the asset.");
            }
            finally
            {
                file?.Dispose();
                host._live.TryRemove(this, out _);
                Interlocked.Exchange(ref _ended, 1);
                Volatile.Write(ref host._active, 0);
                host.Audit(open, outcome, sent, linkSessionId);
            }
        }

        /// <summary>Every check that reads the disk, then the confined open and the opened bytes, before anything is sent.</summary>
        private byte[] Verify(ref ConfinedFile? file)
        {
            AssetFixtureState state;
            try
            {
                state = host._store.Load(nodeId);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new AssetRefusedException(AssetReadErrors.Disabled, $"The fixture state is unreadable ({error.GetType().Name}).");
            }
            if (!state.OptIn) throw new AssetRefusedException(AssetReadErrors.Disabled, "The node's owner has not opted in to asset reads.");
            if (!AssetIds.IsAssetId(open.AssetId)) throw new AssetRefusedException(AssetReadErrors.IdInvalid, "The asset id is not the kernel's grammar.");
            if (state.Fixture is not { } fixture || !string.Equals(fixture.AssetId, open.AssetId, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetReadErrors.NotEnrolled, "That asset is not the enrolled fixture.");
            if (open.Grant.Generation != fixture.Generation)
                throw new AssetRefusedException(AssetReadErrors.GenerationMismatch, $"The grant is for generation {open.Grant.Generation}, the fixture is {fixture.Generation}.");
            if (open.Grant.Size != fixture.Size || !string.Equals(open.Grant.Sha256, fixture.Sha256, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, "The grant's size or SHA-256 is not the enrollment's.");
            _cancel.Token.ThrowIfCancellationRequested();

            file = ConfinedFile.Open(host._store.FilesFolder(nodeId), fixture.AssetId);
            if (file.Length != fixture.Size)
                throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, $"The file has {file.Length} bytes, the enrollment {fixture.Size}.");
            var bytes = file.ReadAll(fixture.Size);
            if (bytes.Length != fixture.Size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != fixture.Sha256)
                throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, "The file's bytes changed since enrollment.");
            return bytes;
        }

        public bool Abort(LinkChannelHandle channel, string code, string message)
        {
            if (Volatile.Read(ref _ended) != 0) return false;
            Volatile.Write(ref _resetCode, code);
            Cancel();
            TryReset(channel, code, message);
            return true;
        }

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            // A read carries nothing from the server.
            Abort(channel, AssetReadErrors.BadRequest, "An asset read takes no data from the server.");
            return ValueTask.CompletedTask;
        }

        /// <summary>The server half-closes right after its OPEN: nothing to do.</summary>
        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
            Interlocked.CompareExchange(ref _resetCode, code, null);
            Cancel();
        }

        private void Cancel()
        {
            try
            {
                _cancel.Cancel();
            }
            catch (ObjectDisposedException)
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
    }
}
