using RedCompute.Plugin.VoicePipeline.Audio;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

public sealed class TurnDetectorTests
{
    private static short[] Frame(short amplitude)
    {
        var f = new short[TurnDetector.FrameSamples];
        for (int i = 0; i < f.Length; i++) f[i] = (short)(i % 2 == 0 ? amplitude : -amplitude);
        return f;
    }

    private static TurnDetector Detector(int silenceMs = 700, int minSpeechMs = 300, int holdMs = 120, int maxTurnMs = 30000)
        => new() { SilenceMs = silenceMs, MinSpeechMs = minSpeechMs, HoldMs = holdMs, MaxTurnMs = maxTurnMs };

    private static DetectedTurn? Run(TurnDetector d, params (short Amp, int Ms)[] parts)
    {
        DetectedTurn? last = null;
        foreach (var (amp, ms) in parts)
            for (int i = 0; i < ms / 20; i++)
                if (d.Feed(Frame(amp)) is { } turn) last = turn;
        return last;
    }

    [Fact]
    public void A_turn_ends_after_the_silence_and_keeps_the_audio_around_the_voice()
    {
        var turn = Run(Detector(), (0, 400), (6000, 1000), (0, 1000));
        Assert.NotNull(turn);
        Assert.InRange(turn!.VoicedMs, 940, 1060);
        Assert.InRange(turn.DurationMs, 1000, 1500); // pre-roll and a short tail, not the whole silence
    }

    [Fact]
    public void A_short_dip_inside_the_hold_does_not_end_the_turn()
    {
        var turn = Run(Detector(silenceMs: 400), (6000, 500), (0, 100), (6000, 500), (0, 800));
        Assert.NotNull(turn);
        Assert.InRange(turn!.VoicedMs, 940, 1060);
    }

    [Fact]
    public void Silence_longer_than_the_threshold_splits_two_turns()
    {
        var d = Detector(silenceMs: 300, minSpeechMs: 100);
        int turns = 0;
        foreach (var (amp, ms) in new (short, int)[] { (6000, 400), (0, 600), (6000, 400), (0, 600) })
            for (int i = 0; i < ms / 20; i++) if (d.Feed(Frame(amp)) != null) turns++;
        Assert.Equal(2, turns);
    }

    [Fact]
    public void A_click_shorter_than_the_minimum_is_dropped()
    {
        var d = Detector(minSpeechMs: 300);
        var turn = Run(d, (0, 200), (6000, 100), (0, 1500));
        Assert.Null(turn);
        Assert.Equal(1, d.Discarded);
    }

    [Fact]
    public void Silence_alone_gives_nothing_and_a_very_long_turn_is_cut()
    {
        Assert.Null(Run(Detector(), (0, 5000)));
        var cut = Run(Detector(maxTurnMs: 2000), (6000, 5000));
        Assert.NotNull(cut);
        Assert.InRange(cut!.DurationMs, 1900, 2300);
    }

    [Fact]
    public void Consecutive_voiced_time_is_exposed_for_the_barge_in()
    {
        var d = Detector();
        Run(d, (0, 100), (6000, 200));
        Assert.Equal(200, d.ConsecutiveVoicedMs);
        d.Feed(Frame(0));
        Assert.Equal(0, d.ConsecutiveVoicedMs);
    }

    [Fact]
    public void Level_is_measured_in_dbfs()
    {
        Assert.InRange(TurnDetector.Dbfs(Frame(16384)), -6.1, -5.9);
        Assert.True(TurnDetector.Dbfs(Frame(0)) < -100);
    }
}

public sealed class PlaybackBufferTests
{
    private static short[] Chunk(int n, short v = 1) => Enumerable.Repeat(v, n).Select(x => x).ToArray();

    [Fact]
    public void Frames_come_out_in_order_padded_and_the_played_callback_fires_when_the_audio_has_left()
    {
        var b = new PlaybackBuffer();
        b.Enqueue(Chunk(1000, 7));
        int played = 0;
        b.NotifyWhenPlayed(() => played++);
        var frame = new short[PlaybackBuffer.FrameSamples];
        Assert.True(b.Take(frame));
        Assert.Equal(0, played);
        Assert.True(b.Take(frame)); // 40 samples and silence
        Assert.Equal(1, played);
        Assert.Equal(7, frame[0]);
        Assert.Equal(0, frame[100]);
        Assert.False(b.Take(frame));
    }

    [Fact]
    public void Clear_drops_the_audio_and_the_callbacks_so_a_cut_sentence_is_never_reported()
    {
        var b = new PlaybackBuffer();
        b.Enqueue(Chunk(5000));
        int played = 0;
        b.NotifyWhenPlayed(() => played++);
        Assert.Equal(5000, b.Clear());
        var frame = new short[PlaybackBuffer.FrameSamples];
        for (int i = 0; i < PlaybackBuffer.SilenceFramesAfterClear; i++) Assert.True(b.Take(frame)); // the silence owed after a cut
        Assert.False(b.Take(frame));
        Assert.Equal(0, played);
        Assert.Equal(0, b.PlayedSamples);
        b.NotifyWhenPlayed(() => played++); // nothing pending: at once
        Assert.Equal(1, played);
    }

    [Fact]
    public void After_a_cut_a_few_silent_frames_follow_so_the_browser_does_not_stretch_the_last_sound()
    {
        var b = new PlaybackBuffer();
        var frame = new short[PlaybackBuffer.FrameSamples];
        int started = 0;
        b.PlaybackStarted = () => started++;
        b.Enqueue(Chunk(5000, 9));
        b.Clear();
        for (int i = 0; i < PlaybackBuffer.SilenceFramesAfterClear; i++)
        {
            Array.Fill(frame, (short)5);
            Assert.True(b.Take(frame), $"silent frame {i + 1}");
            Assert.All(frame, s => Assert.Equal(0, s));
        }
        Assert.False(b.Take(frame));
        Assert.Equal(0, started);                 // silence is not playback
        Assert.Equal(0, b.PlayedSamples);

        b.Clear();                                 // nothing was queued: nothing is owed
        Assert.False(b.Take(frame));

        b.Enqueue(Chunk(100)); b.Clear(); b.Enqueue(Chunk(100, 3)); // new audio replaces the silence
        Assert.True(b.Take(frame));
        Assert.Equal(3, frame[0]);
        Assert.False(b.Take(frame));
    }

    [Fact]
    public void Playback_started_is_raised_once_per_burst()
    {
        var b = new PlaybackBuffer();
        int started = 0;
        b.PlaybackStarted = () => started++;
        var frame = new short[PlaybackBuffer.FrameSamples];
        b.Enqueue(Chunk(2000));
        while (b.Take(frame)) { }
        Assert.Equal(1, started);
        b.Enqueue(Chunk(100));
        b.Take(frame);
        Assert.Equal(2, started);
    }
}

public sealed class ResamplerAndReaderTests
{
    [Fact]
    public void Doubling_24k_to_48k_gives_twice_the_samples_and_is_the_same_in_chunks_or_whole()
    {
        var input = Enumerable.Range(0, 2400).Select(i => (short)(Math.Sin(i / 20.0) * 10000)).ToArray();
        var whole = StreamingResampler.Resample(input, 24000, 48000);
        Assert.InRange(whole.Length, 4796, 4800);

        var chunked = new List<short>();
        var r = new StreamingResampler(24000, 48000);
        for (int i = 0; i < input.Length; i += 333) r.Process(input.AsSpan(i, Math.Min(333, input.Length - i)), chunked);
        Assert.Equal(whole.Length, chunked.Count);
        Assert.Equal(whole, chunked.ToArray());
    }

    [Fact]
    public async Task A_streamed_wav_with_unknown_sizes_is_read_as_it_arrives()
    {
        var wav = RedCompute.App.Tests.VoicePipeline.FakeCalls.ToneWav(250, 24000);
        // A streaming server does not know the length: sizes 0xFFFFFFFF.
        BitConverter.GetBytes(uint.MaxValue).CopyTo(wav, 4);
        BitConverter.GetBytes(uint.MaxValue).CopyTo(wav, 40);
        var chunks = new List<short[]>();
        await foreach (var c in TtsAudioReader.ReadAsync(new SlowStream(wav, 1000), "audio/wav", CancellationToken.None)) chunks.Add(c);
        Assert.True(chunks.Count > 1, "the audio arrives in several chunks");
        Assert.InRange(chunks.Sum(c => c.Length), 11900, 12000); // 250 ms at 48 kHz
    }

    [Fact]
    public async Task Headerless_pcm_uses_the_rate_of_the_content_type_and_odd_cuts_lose_nothing()
    {
        var pcm = new byte[2 * 4800];
        for (int i = 0; i < 4800; i++) BitConverter.GetBytes((short)(i % 100)).CopyTo(pcm, i * 2);
        var chunks = new List<short[]>();
        await foreach (var c in TtsAudioReader.ReadAsync(new SlowStream(pcm, 777), "audio/L16;rate=48000", CancellationToken.None)) chunks.Add(c);
        Assert.InRange(chunks.Sum(c => c.Length), 4798, 4800); // rate 48000: not resampled
    }

    [Fact]
    public async Task An_unsupported_format_is_reported()
    {
        var header = new byte[44];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(header, 8);
        BitConverter.GetBytes(16).CopyTo(header, 16);
        BitConverter.GetBytes((short)1).CopyTo(header, 20);
        BitConverter.GetBytes((short)1).CopyTo(header, 22);
        BitConverter.GetBytes(24000).CopyTo(header, 24);
        BitConverter.GetBytes((short)24).CopyTo(header, 34); // 24 bits
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in TtsAudioReader.ReadAsync(new MemoryStream(header), "audio/wav", CancellationToken.None)) { }
        });
    }

    private sealed class SlowStream(byte[] data, int chunk) : Stream
    {
        private int _pos;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Yield();
            int n = Math.Min(Math.Min(chunk, buffer.Length), data.Length - _pos);
            data.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
