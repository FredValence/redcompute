using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RedCompute.Plugin.VoicePipeline;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

public sealed class LocalIceTcpRelayTests
{
    // RFC 5769 §2.1, including the FINGERPRINT after MESSAGE-INTEGRITY.
    private const string Password = "VOkJxbRl1RmTxUk/WvJxBt";
    private static readonly byte[] Binding = Convert.FromHexString(
        "000100582112A442B7E7A701BC34D686FA87DFAE802200105354554E207465737420636C69656E74"
        + "002400046E0001FF80290008932FF9B151263B36000600096576746A3A68367659202020"
        + "000800149AEAA70CBFD8CB56781EF2B5B2D3F249C1B571A280280004E57A3BCF");

    [Fact]
    public void AdmissionChecksThePublishedStunVectorAndRejectsChangedPackets()
    {
        Assert.True(LocalIceTcpRelay.IsAuthenticatedBindingRequest(Binding, "VOkJxbRl1RmTxUk/WvJxBt"u8));
        Assert.False(LocalIceTcpRelay.IsAuthenticatedBindingRequest(Binding, "another-call"u8));
        var changed = Binding.ToArray();
        changed[8] ^= 1;
        Assert.False(LocalIceTcpRelay.IsAuthenticatedBindingRequest(changed, "VOkJxbRl1RmTxUk/WvJxBt"u8));
        Assert.False(LocalIceTcpRelay.IsAuthenticatedBindingRequest(Binding.AsSpan(0, 25), "VOkJxbRl1RmTxUk/WvJxBt"u8));
    }

    [Fact]
    public async Task RelayAdmitsOnlyAuthenticatedFramesAndForwardsWithoutChangingDatagrams()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var native = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)native.Client.LocalEndPoint!).Port;
        var sdp = $"a=ice-pwd:{Password}\r\na=candidate:1 1 UDP 100 127.0.0.1 {port} typ host\r\na=end-of-candidates\r\n";
        var (answer, relay) = LocalIceTcpRelay.AddCandidate(sdp, _ => { });
        using var lifetime = relay;
        Assert.NotNull(relay);
        Assert.Contains($"127.0.0.1 {relay.Port} typ host tcptype passive\r\na=end-of-candidates", answer);

        using var forged = new TcpClient();
        await forged.ConnectAsync(IPAddress.Loopback, relay.Port, deadline.Token);
        var invalid = Binding.ToArray();
        invalid[8] ^= 1;
        await WriteFrameAsync(forged.GetStream(), invalid, deadline.Token);
        Assert.Equal(0, await forged.GetStream().ReadAsync(new byte[1], deadline.Token));

        using var browser = new TcpClient();
        await browser.ConnectAsync(IPAddress.Loopback, relay.Port, deadline.Token);
        await WriteFrameAsync(browser.GetStream(), Binding, deadline.Token);
        var incoming = await native.ReceiveAsync(deadline.Token);
        Assert.Equal(Binding, incoming.Buffer);
        Assert.True(IPAddress.IsLoopback(incoming.RemoteEndPoint.Address));

        byte[] response = [1, 3, 5];
        await native.SendAsync(response, incoming.RemoteEndPoint, deadline.Token);
        var framed = new byte[2 + response.Length];
        await browser.GetStream().ReadExactlyAsync(framed, deadline.Token);
        Assert.Equal(response.Length, BinaryPrimitives.ReadUInt16BigEndian(framed));
        Assert.Equal(response, framed[2..]);
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte[] payload, CancellationToken ct)
    {
        var prefix = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(prefix, checked((ushort)payload.Length));
        await stream.WriteAsync(prefix, ct);
        await stream.WriteAsync(payload, ct);
    }
}
