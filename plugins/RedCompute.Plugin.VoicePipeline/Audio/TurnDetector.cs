namespace RedCompute.Plugin.VoicePipeline.Audio;

/// <summary>One finished turn of the user: 16 kHz mono PCM, with what the detector measured.</summary>
internal sealed record DetectedTurn(short[] Pcm, int VoicedMs, int DurationMs, long FirstFrame, long LastActiveFrame);

/// <summary>
/// Energy VAD with a hold, and the end-of-turn rule: a turn starts after a short run of voiced frames (the audio just
/// before it is kept), a dip below the threshold shorter than the hold does not count as silence, and the turn ends
/// after <see cref="SilenceMs"/> of silence, or at <see cref="MaxTurnMs"/>. A turn with less than
/// <see cref="MinSpeechMs"/> of voice (a click, a cough) is dropped. Frames are 20 ms at 16 kHz and time is counted in
/// frames, so the detector is deterministic.
/// </summary>
internal sealed class TurnDetector
{
    public const int FrameMs = 20;
    public const int SampleRate = 16000;
    public const int FrameSamples = SampleRate * FrameMs / 1000; // 320

    public double ThresholdDbfs { get; init; } = -45;
    public int HoldMs { get; init; } = 120;
    public int SilenceMs { get; init; } = 700;
    public int MinSpeechMs { get; init; } = 300;
    public int MaxTurnMs { get; init; } = 30_000;
    public int PreRollMs { get; init; } = 200;
    public int StartMs { get; init; } = 40;

    private readonly List<short[]> _preRoll = new();
    private readonly List<short[]> _turn = new();
    private bool _inSpeech;
    private int _hold, _voicedFrames, _silenceFrames, _consecutiveVoiced;
    private long _frameIndex, _firstFrame, _lastActiveFrame;

    public bool InSpeech => _inSpeech;
    public bool LastFrameVoiced { get; private set; }
    public int ConsecutiveVoicedMs => _consecutiveVoiced * FrameMs;
    public int Discarded { get; private set; }
    public long FrameIndex => _frameIndex;

    public static double Dbfs(ReadOnlySpan<short> frame)
    {
        if (frame.Length == 0) return -180;
        double sum = 0;
        foreach (var s in frame) { double v = s / 32768.0; sum += v * v; }
        double rms = Math.Sqrt(sum / frame.Length);
        return rms <= 1e-9 ? -180 : 20 * Math.Log10(rms);
    }

    public void Reset()
    {
        _preRoll.Clear();
        _turn.Clear();
        _inSpeech = false;
        _hold = _voicedFrames = _silenceFrames = _consecutiveVoiced = 0;
    }

    /// <summary>Feeds one frame. Returns the turn this frame finished, if it did.</summary>
    public DetectedTurn? Feed(short[] frame)
    {
        _frameIndex++;
        bool voiced = Dbfs(frame) > ThresholdDbfs;
        LastFrameVoiced = voiced;
        if (voiced) { _hold = Math.Max(1, HoldMs / FrameMs); _consecutiveVoiced++; }
        else { if (_hold > 0) _hold--; _consecutiveVoiced = 0; }
        bool active = voiced || _hold > 0;

        if (!_inSpeech)
        {
            _preRoll.Add(frame);
            int keep = Math.Max(1, PreRollMs / FrameMs) + Math.Max(1, StartMs / FrameMs);
            while (_preRoll.Count > keep) _preRoll.RemoveAt(0);
            if (_consecutiveVoiced * FrameMs >= StartMs)
            {
                _inSpeech = true;
                _turn.AddRange(_preRoll);
                _preRoll.Clear();
                _voicedFrames = _consecutiveVoiced;
                _silenceFrames = 0;
                _firstFrame = _frameIndex - _turn.Count + 1;
                _lastActiveFrame = _frameIndex;
            }
            return null;
        }

        _turn.Add(frame);
        if (active) { _silenceFrames = 0; _lastActiveFrame = _frameIndex; if (voiced) _voicedFrames++; }
        else _silenceFrames++;

        if (_silenceFrames * FrameMs < SilenceMs && _turn.Count * FrameMs < MaxTurnMs) return null;

        int voicedMs = _voicedFrames * FrameMs;
        int trailing = Math.Max(0, _silenceFrames - Math.Max(1, PreRollMs / FrameMs)); // keep a little tail
        var frames = trailing > 0 ? _turn.GetRange(0, _turn.Count - trailing) : _turn;
        DetectedTurn? result = null;
        if (voicedMs >= MinSpeechMs)
        {
            var pcm = new short[frames.Count * FrameSamples];
            for (int i = 0; i < frames.Count; i++) frames[i].CopyTo(pcm, i * FrameSamples);
            result = new DetectedTurn(pcm, voicedMs, frames.Count * FrameMs, _firstFrame, _lastActiveFrame);
        }
        else Discarded++;
        Reset();
        return result;
    }
}
