using System.Diagnostics;
using RedCompute.Core.Providers;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>
/// The provider with a fake transport, fake STT and TTS and a fake host: ordering of events, N commentary, no deadlock
/// with the coordinator's gate, the speaking rules, the failures, two sessions at once. One collection: the session
/// limit and the native library are process-wide.
/// </summary>
[Collection("VoicePipeline")]
public sealed class VoicePipelineProviderTests
{
    // ---- events ----

    [Fact(Timeout = 30_000)]
    public async Task A_turn_gives_started_then_the_user_transcript_then_the_delegation_with_unique_event_ids()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);

        peer.Say();
        var delegation = await log.WaitForType("session.delegation.created");

        Assert.Equal(["session.started", "session.input_transcript.delta", "session.delegation.created"], log.Types.Take(3));
        Assert.Equal("Bonjour Nova", log.Of("session.input_transcript.delta")[0].Delta);
        Assert.False(string.IsNullOrEmpty(delegation.DelegationId));
        var ids = log.All.Select(e => e.EventId).ToArray();
        Assert.All(ids, e => Assert.False(string.IsNullOrEmpty(e)));
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // The browser reads the same events on the data channel, in the GPT-Live shapes.
        Assert.Contains(peer.Sent, s => s.Contains("\"type\":\"session.input_transcript.delta\"") && s.Contains("Bonjour Nova"));
        Assert.Contains(peer.Sent, s => s.Contains("\"type\":\"session.delegation.created\"") && s.Contains($"\"delegation\":{{\"id\":\"{delegation.DelegationId}\"}}"));

        // STT: the named provider, French, a WAV of the turn.
        var stt = Assert.Single(calls.SttCalls);
        Assert.Equal("stt-test", stt.ProviderName);
        Assert.Equal("stt", stt.CapabilitySlug);
        Assert.Equal("fr", stt.Parameters["language"]);
        Assert.StartsWith("UklGR", (string)stt.Parameters["audio_base64"]!); // "RIFF" in base64
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Several_commentary_are_all_spoken_in_order_and_each_is_acknowledged()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Première partie. Deuxième phrase."), default);
        await provider.SendDelegationUpdateAsync(id, d, Update("c2", "commentary", "Autre commentaire."), default);
        await provider.SendDelegationUpdateAsync(id, d, Update("c3", "commentary", "Troisième."), default);

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == "Troisième. ");
        Assert.Equal(["c1", "c2", "c3"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId));
        Assert.Equal("Première partie. Deuxième phrase. Autre commentaire. Troisième. ",
            string.Concat(log.Of("session.output_transcript.delta").Select(e => e.Delta)));
        // Warm-up phrase first (audio only), then the three replies, one TTS call each, the provider named explicitly.
        Assert.Equal([Phrases.Wait, "Première partie. Deuxième phrase.", "Autre commentaire.", "Troisième."], calls.SpokenTexts);
        Assert.All(calls.TtsCalls, c =>
        {
            Assert.Equal("tts-test", c.ProviderName);
            Assert.Equal("Serena", c.Parameters["voice"]);
            Assert.Equal("French", c.Parameters["language"]);
            Assert.Equal(true, c.Parameters["stream"]);
        });
        var ids = log.All.Select(e => e.EventId).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Sending_an_update_returns_at_once_even_when_the_host_is_stuck_on_its_gate()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        // The coordinator holds state.Gate while it calls SendDelegationUpdateAsync, and its own event handler takes the
        // same gate: a provider that awaited onEvent in there would never return.
        var gate = new SemaphoreSlim(1, 1);
        log.Behind = async _ => { await gate.WaitAsync(); gate.Release(); };
        await gate.WaitAsync();
        var sw = Stopwatch.StartNew();
        for (int i = 1; i <= 3; i++)
            await provider.SendDelegationUpdateAsync(id, d, Update($"u{i}", "commentary", $"Réponse numéro {i}."), default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(sw.ElapsedMilliseconds < 500, $"returned after {sw.ElapsedMilliseconds} ms");

        gate.Release(); // the host frees its gate: the queued events flow
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("numéro 3"));
        Assert.Equal(3, log.Of("session.delegation.update.accepted").Length);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_host_that_throws_on_an_event_does_not_stop_the_events_after_it()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        log.Behind = evt => evt.Type == "session.started" ? throw new InvalidOperationException("host refused") : Task.CompletedTask;
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        await provider.CloseVoiceSessionAsync(id, default);
        Assert.Contains("session.closed", log.Types);
    }

    // ---- what is said ----

    [Fact(Timeout = 30_000)]
    public async Task The_waiting_phrase_is_audio_only_and_never_transcribed()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => { c["waitPhraseDelayMs"] = 150; c["novaTimeoutMs"] = 60_000; });
        peer.Say();
        await log.WaitForType("session.delegation.created");

        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 10), "the waiting phrase was played");
        await Task.Delay(300);
        Assert.Empty(log.Of("session.output_transcript.delta"));
        Assert.Equal(Phrases.Wait, calls.SpokenTexts[0]); // synthesized when the session opened, not when it was needed
        Assert.Single(calls.TtsCalls);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_commentary_before_the_delay_means_the_waiting_phrase_is_never_played()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["waitPhraseDelayMs"] = 400);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Voici la réponse complète."), default);

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta");
        await Task.Delay(700); // past the delay
        Assert.InRange(calls.TtsCalls.Count, 1, 2);                   // the warm-up and the reply, nothing else
        Assert.InRange(peer.FramesPlayed, 1, 14);                      // one 200 ms sentence, not two
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_commentary_cuts_the_waiting_phrase_that_is_playing()
    {
        var calls = new FakeCalls { TtsDurationMs = 3000 };
        calls.TtsBody = inv => ((string)inv.Parameters["text"]!).StartsWith("Réponse") ? new MemoryStream(FakeCalls.ToneWav(100, 24000)) : null;
        var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["waitPhraseDelayMs"] = 100);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5), "the waiting phrase is playing");

        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Réponse courte."), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == "Réponse courte. ");
        Assert.True(peer.FramesPlayed < 60, $"the 3 s phrase was cut, {peer.FramesPlayed} frames were played"); // 3 s would be 150
        Assert.Equal(0, peer.Playback.QueuedSamples);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Only_the_last_delegation_is_read()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d1 = (await log.WaitForType("session.delegation.created")).DelegationId!;
        peer.Say();
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != d1);
        var d2 = log.Of("session.delegation.created")[1].DelegationId!;

        await provider.SendDelegationUpdateAsync(id, d1, Update("old", "commentary", "Réponse de la première demande."), default);
        await provider.SendDelegationUpdateAsync(id, d2, Update("new", "commentary", "Réponse de la dernière demande."), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta");
        await Task.Delay(200);

        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("première"));
        Assert.Contains(calls.SpokenTexts, t => t.Contains("dernière"));
        Assert.Equal(["old", "new"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId)); // both acknowledged
        Assert.Equal(1, provider.MetricsOf(id)!.StaleUpdatesIgnored);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Too_many_delegations_a_minute_are_refused_with_a_spoken_phrase()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["maxDelegationsPerMinute"] = 2);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        peer.Say();
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e != log.Of("session.delegation.created")[0]);
        peer.Say();

        Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains(Phrases.RateLimited)), "the third turn is answered by the fixed phrase");
        Assert.Equal(2, log.Of("session.delegation.created").Length);
        Assert.Equal(1, provider.MetricsOf(id)!.RateLimited);
        Assert.Equal(2, calls.SttCalls.Count); // the refused turn was not even transcribed
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Failed_and_thinking_say_a_fixed_french_phrase_whatever_their_content()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        await provider.SendDelegationUpdateAsync(id, d, Update("t1", "thinking", "Looking at the repository (dynamic English)"), default);
        Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains(Phrases.Thinking)));
        Assert.Empty(log.Of("session.output_transcript.delta")); // thinking is audio only
        await provider.SendDelegationUpdateAsync(id, d, Update("f1", "failed", "NullReferenceException at line 12"), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("détail"));

        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("NullReference") || t.Contains("Looking"));
        Assert.Equal(Phrases.Failed, string.Concat(log.Of("session.output_transcript.delta").Select(e => e.Delta)).Trim());
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Code_and_tables_of_a_reply_are_never_sent_to_the_tts()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary",
            "Voici le résultat :\n\n```csharp\nvar secret = Foo();\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\nVoir https://example.org/x pour la suite 🎉"), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("suite"));

        var said = string.Join(" ", calls.SpokenTexts.Skip(1));
        Assert.DoesNotContain("secret", said);
        Assert.DoesNotContain("example.org", said);
        Assert.DoesNotContain("🎉", said);
        Assert.Contains(Phrases.CodeInChat, said);
        Assert.Contains(Phrases.TableInChat, said);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_ghost_of_the_stt_is_not_delegated()
    {
        var calls = new FakeCalls { SttDefaultText = "Sous-titrage ST' 501" }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        Assert.True(await UntilAsync(() => calls.SttCalls.Count == 1));
        await Task.Delay(200);
        Assert.DoesNotContain("session.delegation.created", log.Types);
        Assert.DoesNotContain("session.input_transcript.delta", log.Types);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_silent_nova_gets_a_fixed_phrase_and_a_late_reply_is_still_read()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => { c["waitPhraseDelayMs"] = 100; c["novaTimeoutMs"] = 400; });
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("chat"));
        Assert.Equal(Phrases.NovaSilent, string.Concat(log.Of("session.output_transcript.delta").Select(e => e.Delta)).Trim());
        Assert.DoesNotContain("session.closed", log.Types); // the session stays open

        await provider.SendDelegationUpdateAsync(id, d, Update("late", "commentary", "Finalement voici la réponse."), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("Finalement"));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- barge-in and half-duplex ----

    [Fact(Timeout = 30_000)]
    public async Task Voice_over_the_voice_cuts_it_in_full_duplex_and_the_cut_sentence_is_not_reported_as_said()
    {
        var calls = new FakeCalls { TtsDurationMs = 3000 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fullDuplex"] = true);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse assez longue à dire."), default);
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5 && peer.Playback.QueuedSamples > 0));

        peer.Voice(400);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.Interrupts == 1), "the voice was cut");
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples == 0));
        Assert.Equal(d, (await log.WaitForType("session.delegation.cancelled")).DelegationId);
        const string late = "Cette réponse est arrivée trop tard.";
        await provider.SendDelegationUpdateAsync(id, d, Update("late", "commentary", late), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.StaleUpdatesIgnored == 1));
        Assert.DoesNotContain(late, calls.SpokenTexts);
        peer.Voice(600);   // the user goes on talking: still one cut, not one per frame
        peer.Silence(400); // what the user said becomes the next turn
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != d);

        Assert.Equal(1, provider.MetricsOf(id)!.Interrupts);
        Assert.Empty(log.Of("session.output_transcript.delta"));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Half_duplex_the_default_does_not_listen_while_it_speaks()
    {
        var calls = new FakeCalls { TtsDurationMs = 3000 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse assez longue à dire."), default);
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5 && peer.Playback.QueuedSamples > 0));

        peer.Voice(400);   // echo of the speaker, or the user: ignored either way
        peer.Silence(400);
        await Task.Delay(200);

        Assert.Equal(0, provider.MetricsOf(id)!.Interrupts);
        Assert.Single(calls.SttCalls);
        Assert.Single(log.Of("session.delegation.created"));
        Assert.True(peer.Playback.QueuedSamples > 0 || peer.FramesPlayed > 5);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_spoken_backend_update_waits_for_the_voice_to_be_quiet_and_a_context_one_is_not_spoken()
    {
        var calls = new FakeCalls { TtsDurationMs = 1200 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        Assert.True(provider.SupportsBackendUpdates);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Première réponse du fil."), default);
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));

        await provider.SendBackendUpdateAsync(id, new VoiceBackendUpdate("b1", "u1", VoiceBackendUpdateModes.Speak, "Un message arrivé entre-temps."), default);
        await provider.SendBackendUpdateAsync(id, new VoiceBackendUpdate("b2", "u2", VoiceBackendUpdateModes.Context, "Une note de contexte."), default);
        await Task.Delay(300);
        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("entre-temps")); // held while the voice speaks

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("entre-temps"), 8000);
        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("contexte"));
        Assert.Equal(["c1", "b1", "b2"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- closing ----

    [Fact(Timeout = 30_000)]
    public async Task Closing_twice_or_at_the_same_time_closes_once()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        int before = provider.LiveSessions;

        await Task.WhenAll(provider.CloseVoiceSessionAsync(id, default), provider.CloseVoiceSessionAsync(id, default));
        await provider.CloseVoiceSessionAsync(id, default);
        await provider.CloseVoiceSessionAsync("unknown", default); // not an error

        Assert.Single(log.Of("session.closed"));
        Assert.Equal(1, peer.DisposeCount);
        Assert.Contains(peer.Sent, s => s.Contains("\"type\":\"session.closed\"")); // the browser is told too
        Assert.True(await UntilAsync(() => provider.LiveSessions == before - 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.SendDelegationUpdateAsync(id, "d", Update("x", "commentary", "Salut."), default));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_lost_connection_ends_the_session_with_an_error_event_then_session_closed()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.OnFailed!("peer_failed");

        await log.WaitForType("session.closed");
        Assert.Equal(["session.started", "error", "session.closed"], log.Types);
        Assert.Equal("peer_failed", log.Of("error")[0].ErrorCode);
        Assert.True(await UntilAsync(() => peer.DisposeCount == 1));
        await provider.CloseVoiceSessionAsync(id, default); // still fine
        Assert.Equal(1, peer.DisposeCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_browser_that_never_opens_the_data_channel_is_given_up_on()
    {
        var calls = new FakeCalls(); var peer = new FakePeer { OpenOnNegotiate = false }; var log = new EventLog();
        var provider = VoicePipelineTestKit.NewProvider(Config(c => c["connectTimeoutMs"] = 300), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);

        await log.WaitForType("session.closed");
        Assert.Equal("connect_timeout", log.Of("error")[0].ErrorCode);
        Assert.DoesNotContain("session.started", log.Types);
    }

    // ---- the speech capabilities fail ----

    [Theory(Timeout = 30_000)]
    [InlineData("provider_not_found")]       // STT absent or misnamed
    [InlineData("session_not_authorized")]   // the session's token refused
    public async Task A_stt_that_can_never_work_ends_the_session_with_an_error(string code)
    {
        var calls = new FakeCalls { SttError = code }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, _) = await OpenAsync(calls, peer, log);
        peer.Say();

        await log.WaitForType("session.closed");
        var error = log.Of("error").Single();
        Assert.Equal("stt_unavailable", error.ErrorCode);
        Assert.Contains(code, error.ErrorMessage);
        Assert.DoesNotContain("session.delegation.created", log.Types);
        Assert.True(log.Types.ToList().IndexOf("error") < log.Types.ToList().IndexOf("session.closed"));
        Assert.True(await UntilAsync(() => peer.DisposeCount == 1));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_transient_stt_failure_is_told_to_the_user_and_the_next_turn_works()
    {
        var calls = new FakeCalls { SttError = "backend_error" }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains("Je n'ai pas réussi à t'entendre.")));
        Assert.DoesNotContain("error", log.Types);

        calls.SttError = null;
        await UntilAsync(() => peer.Playback.QueuedSamples == 0);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_tts_that_keeps_failing_ends_the_session_but_one_failure_does_not()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fatalFailureStreak"] = 2);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        calls.TtsError = "backend_unavailable";

        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Première réponse."), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.SpeechFailures == 1));
        Assert.DoesNotContain("error", log.Types); // one failure: logged, the answer is still in the chat

        await provider.SendDelegationUpdateAsync(id, d, Update("c2", "commentary", "Seconde réponse."), default);
        await log.WaitForType("session.closed");
        Assert.Equal("tts_unavailable", log.Of("error").Single().ErrorCode);
        Assert.Empty(log.Of("session.output_transcript.delta"));
    }

    [Fact(Timeout = 30_000)]
    public async Task Exceptions_of_the_speech_calls_stay_inside_the_provider()
    {
        var calls = new FakeCalls { SttThrows = true }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fatalFailureStreak"] = 10);
        peer.Say();
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.TranscriptionFailures == 1));
        calls.SttThrows = false;
        calls.TtsThrows = true;
        await UntilAsync(() => peer.Playback.QueuedSamples == 0);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse."), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.SpeechFailures >= 1));
        Assert.DoesNotContain("session.closed", log.Types);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- creating a session ----

    [Fact(Timeout = 30_000)]
    public async Task An_unusable_offer_fails_the_creation_and_releases_the_slot()
    {
        var calls = new FakeCalls(); var peer = new FakePeer { Negotiate = _ => throw new ArgumentException("the SDP offer was refused") };
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        int before = provider.LiveSessions;

        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
        Assert.Equal(before, provider.LiveSessions);
        Assert.Equal(1, peer.DisposeCount);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateVoiceSessionAsync(Request(offer: " "), new EventLog().Sink, default));
    }

    [Fact(Timeout = 30_000)]
    public async Task The_creation_needs_the_providers_authorization_and_a_host_with_speech()
    {
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, new FakeCalls(), _ => new FakePeer());
        await provider.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateVoiceSessionAsync(
            Request() with { CallAuthorization = null }, new EventLog().Sink, default));

        var noHost = VoicePipelineTestKit.NewProvider(Config(), _ => { }, null, _ => new FakePeer());
        await noHost.StartAsync();
        Assert.Equal(BackendStatus.Error, await noHost.GetStatusAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => noHost.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
    }

    [Fact(Timeout = 30_000)]
    public async Task The_speech_providers_have_no_default_and_the_voice_key_may_not_pick_another_tts_provider()
    {
        var bare = VoicePipelineTestKit.NewProvider(new() { Type = "VoicePipeline" }, _ => { }, new FakeCalls(), _ => new FakePeer());
        await bare.StartAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bare.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
        Assert.Contains("sttProvider", ex.Message);
        Assert.Equal(BackendStatus.Error, await bare.GetStatusAsync());
        Assert.Contains("sttProvider", bare.StatusDetail);

        var configured = VoicePipelineSettings.From(Config());
        Assert.Equal(("tts-test", "Ryan"), VoicePipelineProvider.ParseVoice("tts-test/Ryan", configured));
        Assert.Equal(("tts-test", "Ryan"), VoicePipelineProvider.ParseVoice("Ryan", configured));
        Assert.Equal(("tts-test", "Serena"), VoicePipelineProvider.ParseVoice("", configured));
        // The voice key is the client's data: it can not choose a provider that is not configured.
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("tts-other/Ryan", configured));
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("elevenlabs/Rachel", configured));
        var listed = VoicePipelineSettings.From(Config(c => c["ttsProviders"] = "tts-b, tts-c"));
        Assert.Equal(("tts-c", "Ryan"), VoicePipelineProvider.ParseVoice("tts-c/Ryan", listed));
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("tts-d/Ryan", listed));

        var refused = new EventLog();
        var provider0 = VoicePipelineTestKit.NewProvider(Config(), _ => { }, new FakeCalls(), _ => new FakePeer());
        await provider0.StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => provider0.CreateVoiceSessionAsync(Request(voice: "tts-other/Ryan"), refused.Sink, default));
        Assert.Equal(0, provider0.LiveSessions);

        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, voice: "tts-test/Ryan");
        await UntilAsync(() => calls.TtsCalls.Count == 1);
        Assert.Equal("tts-test", calls.TtsCalls[0].ProviderName);
        Assert.Equal("Ryan", calls.TtsCalls[0].Parameters["voice"]);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task The_number_of_sessions_is_capped()
    {
        var calls = new FakeCalls();
        var peers = new Queue<FakePeer>(new[] { new FakePeer(), new FakePeer(), new FakePeer() });
        var provider = VoicePipelineTestKit.NewProvider(Config(c => c["maxSessions"] = 2), _ => { }, calls, _ => peers.Dequeue());
        await provider.StartAsync();
        int before = provider.LiveSessions;
        var a = await provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default);
        var b = await provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default);

        // The cap counts the whole process: another test's session must not make this one flaky.
        if (before == 0)
        {
            await Assert.ThrowsAsync<VoicePipelineBusyException>(() => provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
            Assert.Equal(2, provider.LiveSessions);
        }
        await provider.CloseVoiceSessionAsync(a.ProviderSessionId, default);
        await provider.CloseVoiceSessionAsync(b.ProviderSessionId, default);
        Assert.True(await UntilAsync(() => provider.LiveSessions == before));
    }

    // ---- two sessions at once ----

    [Fact(Timeout = 30_000)]
    public async Task One_session_closes_while_the_other_is_speaking_and_the_other_is_not_disturbed()
    {
        var authA = new FakeAuthorization(); var authB = new FakeAuthorization();
        var calls = new FakeCalls();
        // A's synthesis never finishes (it is in flight when A closes); B's lasts 1.5 s of real-time playback.
        calls.TtsBody = inv => ReferenceEquals(inv.Authorization, authA) ? new BlockedStream() : new MemoryStream(FakeCalls.ToneWav(1500, 24000));
        var peerA = new FakePeer(TimeSpan.FromMilliseconds(20)); var peerB = new FakePeer(TimeSpan.FromMilliseconds(20));
        var peers = new Queue<FakePeer>(new[] { peerA, peerB });
        var problems = new List<string>();
        var provider = VoicePipelineTestKit.NewProvider(Config(), m => { lock (problems) problems.Add(m); }, calls, _ => peers.Dequeue());
        await provider.StartAsync();
        var logA = new EventLog(); var logB = new EventLog();
        var a = await provider.CreateVoiceSessionAsync(Request() with { CallAuthorization = authA }, logA.Sink, default);
        var b = await provider.CreateVoiceSessionAsync(Request() with { CallAuthorization = authB }, logB.Sink, default);
        await logA.WaitForType("session.started"); await logB.WaitForType("session.started");

        peerA.Say(); peerB.Say();
        var dA = (await logA.WaitForType("session.delegation.created")).DelegationId!;
        var dB = (await logB.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(a.ProviderSessionId, dA, Update("a1", "commentary", "Réponse pour la session A."), default);
        await provider.SendDelegationUpdateAsync(b.ProviderSessionId, dB, Update("b1", "commentary", "Réponse pour la session B."), default);
        Assert.True(await UntilAsync(() => peerB.Playback.QueuedSamples > 0), "B is speaking");
        long playedBefore = peerB.FramesPlayed;

        await provider.CloseVoiceSessionAsync(a.ProviderSessionId, default); // A closes while B talks

        Assert.Single(logA.Of("session.closed"));
        Assert.Equal(1, peerA.DisposeCount);
        Assert.True(await UntilAsync(() => calls.TtsCancelled >= 1), "A's synthesis in flight was cut");
        Assert.DoesNotContain("session.closed", logB.Types);
        Assert.Equal(0, peerB.DisposeCount);

        await logB.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("session B"), 8000);
        Assert.True(peerB.FramesPlayed > playedBefore + 10, "B kept playing after A closed");
        Assert.Empty(logA.Of("session.output_transcript.delta"));
        Assert.DoesNotContain(logB.Types, t => t == "error");
        lock (problems) Assert.DoesNotContain(problems, m => m.Contains("caught") || m.Contains("failed"));

        await provider.CloseVoiceSessionAsync(b.ProviderSessionId, default);
        Assert.Single(logB.Of("session.closed"));
    }

    private sealed class BlockedStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
