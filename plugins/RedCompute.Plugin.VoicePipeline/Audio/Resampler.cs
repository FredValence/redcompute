namespace RedCompute.Plugin.VoicePipeline.Audio;

/// <summary>
/// Streaming mono resampler by linear interpolation (24 kHz speech to the 48 kHz Opus is a factor of two). It keeps
/// its position between chunks, so a stream cut anywhere gives the same samples as the whole.
/// </summary>
internal sealed class StreamingResampler
{
    private readonly double _step; // input samples per output sample
    private double _t;             // position of the next output sample; index -1 is _prev
    private short _prev;

    public StreamingResampler(int inputRate, int outputRate)
    {
        if (inputRate <= 0 || outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(inputRate));
        _step = (double)inputRate / outputRate;
    }

    public void Process(ReadOnlySpan<short> input, List<short> output)
    {
        int n = input.Length;
        if (n == 0) return;
        while (true)
        {
            int i = (int)Math.Floor(_t);
            if (i + 1 >= n) break;
            double a = i < 0 ? _prev : input[i];
            double b = input[i + 1];
            double v = a + (b - a) * (_t - i);
            output.Add((short)Math.Clamp((int)Math.Round(v), short.MinValue, short.MaxValue));
            _t += _step;
        }
        _prev = input[n - 1];
        _t -= n;
    }

    public static short[] Resample(ReadOnlySpan<short> input, int inputRate, int outputRate)
    {
        if (inputRate == outputRate) return input.ToArray();
        var output = new List<short>(input.Length * outputRate / inputRate + 2);
        new StreamingResampler(inputRate, outputRate).Process(input, output);
        return output.ToArray();
    }
}
