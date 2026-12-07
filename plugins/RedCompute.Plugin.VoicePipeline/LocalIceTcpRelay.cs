using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>
/// Presents a passive ICE-TCP candidate on localhost for browsers without a localhost UDP candidate.
/// RFC 4571 frames are forwarded unchanged to a single native localhost UDP peer. Native ICE and
/// DTLS still authenticate and terminate the media connection.
/// </summary>
internal sealed class LocalIceTcpRelay : IDisposable
{
    private const int MaxDatagramSize = 65_507;
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(2);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _password;
    private readonly Action<string> _log;
    private readonly Task _run;
    private int _disposed;

    private LocalIceTcpRelay(int nativePort, string password, Action<string> log)
    {
        _password = Encoding.UTF8.GetBytes(password);
        _log = log;
        try
        {
            _udp.Connect(IPAddress.Loopback, nativePort);
            _listener.ExclusiveAddressUse = true;
            _listener.Start(backlog: 4);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _run = RunAsync(_stop.Token);
        }
        catch
        {
            _listener.Stop();
            _udp.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    internal int Port { get; }

    public static (string Answer, LocalIceTcpRelay? Relay) AddCandidate(string answer, Action<string> log)
    {
        var lines = answer.Split("\r\n", StringSplitOptions.None).ToList();
        const string passwordPrefix = "a=ice-pwd:";
        var password = lines.FirstOrDefault(line => line.StartsWith(passwordPrefix, StringComparison.Ordinal));
        var candidateIndex = lines.FindIndex(line => line.StartsWith("a=candidate:", StringComparison.Ordinal));
        if (password is null || password.Length == passwordPrefix.Length || candidateIndex < 0) return (answer, null);

        var candidate = lines[candidateIndex].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (candidate.Length < 8 || candidate[1] != "1" || !candidate[2].Equals("udp", StringComparison.OrdinalIgnoreCase)
            || candidate[4] != "127.0.0.1" || !ushort.TryParse(candidate[5], out var nativePort) || nativePort == 0)
            return (answer, null);

        var relay = new LocalIceTcpRelay(nativePort, password[passwordPrefix.Length..], log);
        lines.Insert(candidateIndex + 1, $"a=candidate:leafLocalTcp 1 tcp 1518280447 127.0.0.1 {relay.Port} typ host tcptype passive");
        return (string.Join("\r\n", lines), relay);
    }

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                if (client.Client.RemoteEndPoint is not IPEndPoint peer || !IPAddress.IsLoopback(peer.Address)) continue;

                try { await ForwardAsync(client, stop).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (stop.IsCancellationRequested
            && ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        catch (Exception ex) { _log($"[voice-pipeline] localhost ICE-TCP relay stopped ({ex.GetType().Name})"); }
    }

    private async Task ForwardAsync(TcpClient client, CancellationToken stop)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var length = new byte[2];
        var first = new byte[2048];
        using (var admission = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            admission.CancelAfter(AdmissionTimeout);
            await stream.ReadExactlyAsync(length, admission.Token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt16BigEndian(length);
            if (size < 20 || size > first.Length) return;
            await stream.ReadExactlyAsync(first.AsMemory(0, size), admission.Token).ConfigureAwait(false);
            if (!IsAuthenticatedBindingRequest(first.AsSpan(0, size), _password)) return;
            await _udp.SendAsync(first.AsMemory(0, size), admission.Token).ConfigureAwait(false);
        }

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var incoming = ReadFramesAsync(stream, length, connection.Token);
        var outgoing = WriteFramesAsync(stream, connection.Token);
        await Task.WhenAny(incoming, outgoing).ConfigureAwait(false);
        await connection.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(incoming, outgoing).ConfigureAwait(false);
    }

    private async Task ReadFramesAsync(NetworkStream stream, byte[] prefix, CancellationToken ct)
    {
        var datagram = new byte[MaxDatagramSize];
        while (!ct.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt16BigEndian(prefix);
            if (size == 0) continue; // RFC 4571 null frame.
            if (size > datagram.Length) return;
            await stream.ReadExactlyAsync(datagram.AsMemory(0, size), ct).ConfigureAwait(false);
            await _udp.SendAsync(datagram.AsMemory(0, size), ct).ConfigureAwait(false);
        }
    }

    private async Task WriteFramesAsync(NetworkStream stream, CancellationToken ct)
    {
        var prefix = new byte[2];
        while (!ct.IsCancellationRequested)
        {
            var datagram = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
            BinaryPrimitives.WriteUInt16BigEndian(prefix, checked((ushort)datagram.Buffer.Length));
            await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            await stream.WriteAsync(datagram.Buffer, ct).ConfigureAwait(false);
        }
    }

    internal static bool IsAuthenticatedBindingRequest(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> password)
    {
        const int headerLength = 20;
        const int integrityLength = 20;
        if (packet.Length < headerLength || BinaryPrimitives.ReadUInt16BigEndian(packet) != 0x0001
            || BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != 0x2112A442
            || BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) != packet.Length - headerLength)
            return false;

        for (var offset = headerLength; offset + 4 <= packet.Length;)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
            var end = offset + 4 + ((length + 3) & ~3);
            if (end > packet.Length) return false;
            if (type == 0x0008) // ICE uses STUN short-term credentials and MESSAGE-INTEGRITY (RFC 8489 §14.5).
            {
                if (length != integrityLength) return false;
                var signed = packet[..offset].ToArray();
                BinaryPrimitives.WriteUInt16BigEndian(signed.AsSpan(2), checked((ushort)(end - headerLength)));
                Span<byte> expected = stackalloc byte[integrityLength];
                HMACSHA1.HashData(password, signed, expected);
                return CryptographicOperations.FixedTimeEquals(expected, packet.Slice(offset + 4, integrityLength));
            }
            offset = end;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _listener.Stop();
        _udp.Dispose();
        _ = _run.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
