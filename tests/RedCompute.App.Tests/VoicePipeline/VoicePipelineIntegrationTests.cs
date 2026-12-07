using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>A fact that needs the libdatachannel binary (not versioned): skipped, with its reason, where it is not beside the plugin.</summary>
internal sealed class NativeFactAttribute : FactAttribute
{
    public NativeFactAttribute()
    {
        if (!NativeRuntime.IsAvailable(out var detail)) Skip = $"libdatachannel is not available: {detail}";
    }
}

/// <summary>The provider under the real <see cref="VoiceSessionCoordinator"/>: the same gate, the same callbacks.</summary>
[Collection("VoicePipeline")]
public sealed class VoicePipelineCoordinatorTests
{
    [Fact(Timeout = 30_000)]
    public async Task A_real_coordinator_gets_the_transcript_before_the_delegation_and_never_waits_for_the_provider()
    {
        var callbacks = new RecordingHandler();
        var coordinator = new VoiceSessionCoordinator(new HttpClient(callbacks), (_, _) => { }, "http://127.0.0.1:18804");
        var calls = new FakeCalls(); var peer = new FakePeer();
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, calls, _ => peer);
        await provider.StartAsync();

        var created = await coordinator.CreateAsync(provider, Start(), default);
        var sessionId = created.Session.Id;
        Assert.True(await UntilAsync(() => callbacks.Types.Contains("voice.session.started")));

        peer.Say();
        Assert.True(await UntilAsync(() => callbacks.Types.Contains("voice.delegation.created")));
        var types = callbacks.Types;
        Assert.True(types.IndexOf("voice.utterance.finalized") < types.IndexOf("voice.delegation.created"),
            "the user's utterance is finalized with the delegation, in that order: " + string.Join(", ", types));
        var user = callbacks.Bodies.First(b => b.GetProperty("type").GetString() == "voice.utterance.finalized").GetProperty("data");
        Assert.Equal("user", user.GetProperty("role").GetString());
        Assert.Equal("Bonjour Nova", user.GetProperty("content").GetString());
        var delegationId = callbacks.Bodies.First(b => b.GetProperty("type").GetString() == "voice.delegation.created")
            .GetProperty("data").GetProperty("delegationId").GetString()!;

        // UpdateDelegationAsync holds the session gate while it calls the provider, and the provider's events need that gate.
        var sw = Stopwatch.StartNew();
        Assert.True(await coordinator.UpdateDelegationAsync(sessionId, delegationId,
            new VoiceDelegationUpdate("res-1", "commentary", "Voici la réponse de Nova."), "user-1", false, default).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(sw.ElapsedMilliseconds < 1500, $"UpdateDelegationAsync took {sw.ElapsedMilliseconds} ms");

        Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains("Voici la réponse de Nova.")));
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 10 && peer.Playback.QueuedSamples == 0));
        await Task.Delay(100); // the played sentence is reported as an output delta
        Assert.True(await coordinator.CloseAsync(sessionId, "user-1", false, default));
        Assert.True(await coordinator.CloseAsync(sessionId, "user-1", false, default)); // idempotent

        var assistant = callbacks.Bodies.Where(b => b.GetProperty("type").GetString() == "voice.utterance.finalized"
            && b.GetProperty("data").GetProperty("role").GetString() == "assistant").ToList();
        Assert.Single(assistant);
        Assert.Equal("Voici la réponse de Nova.", assistant[0].GetProperty("data").GetProperty("content").GetString()!.Trim());
        Assert.Equal(1, peer.DisposeCount);
        Assert.Equal("closed", coordinator.Get(sessionId, "user-1")!.State);
    }

    private static VoiceSessionStart Start() => new(
        "offer", "pipeline", "tts-test/Serena", "Be Nova.", "discussion-1", "ai-session-1",
        new JobProvenance(
            JobProvenance.CurrentSchemaVersion,
            new JobOrigin("redleaf", new JobAppReference("app", "nova", null, "Nova"),
                new JobEntrypoint("http", "/voice", "POST")),
            new JobActor("agent", "Nova", EntityId: "agent-1"),
            new JobBeneficiary("user", "user-1", "Test"),
            [new JobContextReference("discussion", "discussion-1")],
            new JobTrace(), JobProvenanceAssurance.Verified, DateTimeOffset.UtcNow));

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<JsonElement> _bodies = new();
        public JsonElement[] Bodies { get { lock (_bodies) return _bodies.ToArray(); } }
        public List<string> Types => Bodies.Select(b => b.GetProperty("type").GetString()!).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = await request.Content!.ReadAsStringAsync(ct);
            lock (_bodies) _bodies.Add(JsonDocument.Parse(json).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}

/// <summary>The native library's life: once per process, never per session.</summary>
[Collection("VoicePipeline")]
public sealed class NativeLifecycleTests
{
    [Fact]
    public void Init_and_cleanup_each_run_once_whatever_the_number_of_calls()
    {
        int init = 0, cleanup = 0;
        var life = new NativeLifecycle(() => init++, () => cleanup++);
        life.Shutdown();                       // never initialized: nothing to clean
        Assert.Equal(0, cleanup);
        for (int i = 0; i < 5; i++) life.EnsureInitialized();
        Assert.Equal(1, init);
        Assert.Equal(0, cleanup);
        life.Shutdown(); life.Shutdown(); life.Shutdown();
        Assert.Equal(1, cleanup);
        Assert.Equal((1, 1), (life.InitCalls, life.CleanupCalls));
        Assert.Throws<ObjectDisposedException>(life.EnsureInitialized); // after the cleanup the library is not used again
        Assert.Equal(1, init);
    }

    [Fact(Timeout = 30_000)]
    public async Task Concurrent_first_use_initializes_once()
    {
        int init = 0;
        var life = new NativeLifecycle(() => { Thread.Sleep(20); Interlocked.Increment(ref init); }, () => { });
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(life.EnsureInitialized)));
        Assert.Equal(1, init);
    }

    [NativeFact(Timeout = 30_000)]
    public async Task Real_sessions_never_initialize_or_clean_up_the_library_again()
    {
        var calls = new FakeCalls();
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, calls, settings => new WebRtcPeer(settings, _ => { }));
        await provider.StartAsync();
        var initBefore = NativeRuntime.Lifecycle.InitCalls;

        // A refused offer, three times: each opens (and releases) a native peer connection.
        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateVoiceSessionAsync(Request(offer: "not an sdp"), new EventLog().Sink, default));
        // Two real sessions at once, closed in turn.
        var a = await provider.CreateVoiceSessionAsync(Request(offer: OfferSdp()), new EventLog().Sink, default);
        var b = await provider.CreateVoiceSessionAsync(Request(offer: OfferSdp()), new EventLog().Sink, default);
        await provider.CloseVoiceSessionAsync(a.ProviderSessionId, default);
        await provider.CloseVoiceSessionAsync(b.ProviderSessionId, default);

        Assert.Equal(1, NativeRuntime.Lifecycle.InitCalls);
        Assert.True(initBefore <= 1);
        Assert.Equal(0, NativeRuntime.Lifecycle.CleanupCalls); // only the end of the process calls rtcCleanup
        Assert.Equal(0, provider.LiveSessions);
    }

    [NativeFact(Timeout = 30_000)]
    public async Task A_real_answer_offers_only_loopback_udp_and_passive_tcp_candidates()
    {
        var calls = new FakeCalls();
        var provider = VoicePipelineTestKit.NewProvider(Config(c => { c["udpPortBegin"] = 50300; c["udpPortEnd"] = 50319; }),
            _ => { }, calls, settings => new WebRtcPeer(settings, _ => { }));
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request(offer: OfferSdp()), new EventLog().Sink, default);
        try
        {
            var candidates = Regex.Matches(created.AnswerSdp, @"a=candidate:\S+ \d+ UDP \d+ (\S+) (\d+) typ (\w+)").ToList();
            Assert.NotEmpty(candidates);
            Assert.All(candidates, m =>
            {
                Assert.Equal("127.0.0.1", m.Groups[1].Value);
                Assert.InRange(int.Parse(m.Groups[2].Value), 50300, 50319);
                Assert.Equal("host", m.Groups[3].Value);
            });
            Assert.Matches(@"a=candidate:leafLocalTcp 1 tcp \d+ 127\.0\.0\.1 \d+ typ host tcptype passive\r\n", created.AnswerSdp);
            Assert.Contains("a=rtpmap:111 opus/48000/2", created.AnswerSdp);
            Assert.Contains("webrtc-datachannel", created.AnswerSdp);
            Assert.Single(Regex.Matches(created.AnswerSdp, "a=msid:").ToList()); // one msid in the audio section
        }
        finally { await provider.CloseVoiceSessionAsync(created.ProviderSessionId, default); }
    }

    /// <summary>A browser-like offer, written by hand: one Opus audio track and the data channel, no candidates.</summary>
    internal static string OfferSdp()
    {
        var fingerprint = string.Join(":", Enumerable.Range(0, 32).Select(i => (i * 7 % 256).ToString("X2")));
        return string.Join("\r\n",
            "v=0", "o=- 4611731400430051336 2 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=group:BUNDLE 0 1", "a=msid-semantic: WMS stream",
            "m=audio 9 UDP/TLS/RTP/SAVPF 111", "c=IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 0.0.0.0",
            "a=ice-ufrag:abcd", "a=ice-pwd:0123456789abcdef01234567", $"a=fingerprint:sha-256 {fingerprint}", "a=setup:actpass",
            "a=mid:0", "a=sendrecv", "a=rtcp-mux", "a=rtpmap:111 opus/48000/2", "a=fmtp:111 minptime=10;useinbandfec=1",
            "a=msid:stream track", "a=ssrc:1234 cname:test",
            "m=application 9 UDP/DTLS/SCTP webrtc-datachannel", "c=IN IP4 0.0.0.0",
            "a=ice-ufrag:abcd", "a=ice-pwd:0123456789abcdef01234567", $"a=fingerprint:sha-256 {fingerprint}", "a=setup:actpass",
            "a=mid:1", "a=sctp-port:5000", "a=max-message-size:262144", "");
    }
}
