using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace RedCompute.Plugin.VoicePipeline.Audio;

internal static class Wav
{
    /// <summary>A WAV file (PCM 16 bits, mono) holding <paramref name="pcm"/>.</summary>
    public static byte[] Encode(ReadOnlySpan<short> pcm, int sampleRate)
    {
        int dataBytes = pcm.Length * 2;
        var bytes = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);          // PCM
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);          // mono
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), dataBytes);
        for (int i = 0; i < pcm.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + i * 2), pcm[i]);
        return bytes;
    }
}

/// <summary>
/// Reads what a TTS call streams, as it arrives, into 48 kHz mono PCM chunks. A WAV (header, then data; the sizes of a
/// streamed WAV are often 0 or 0xFFFFFFFF and are not trusted) or headerless PCM 16 bits (24 kHz unless the content
/// type says <c>rate=</c>). Anything else raises <see cref="NotSupportedException"/>, which the session reports as a TTS error.
/// </summary>
internal static class TtsAudioReader
{
    public const int DefaultRawRate = 24000;

    public static async IAsyncEnumerable<short[]> ReadAsync(Stream body, string? contentType,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var head = new byte[4];
        if (!await ReadExactAsync(body, head, 4, ct)) yield break;
        int rate = DefaultRawRate, channels = 1, bits = 16;
        bool isFloat = false;
        byte[]? carry = head;
        if (Encoding.ASCII.GetString(head) == "RIFF")
        {
            var rest = new byte[8];
            if (!await ReadExactAsync(body, rest, 8, ct)) yield break; // size + "WAVE"
            carry = null;
            var chunkHead = new byte[8];
            while (true)
            {
                if (!await ReadExactAsync(body, chunkHead, 8, ct)) yield break;
                string id = Encoding.ASCII.GetString(chunkHead, 0, 4);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHead.AsSpan(4));
                if (id == "data") break;
                if (size > 1 << 20) throw new NotSupportedException("unexpected WAV chunk");
                var payload = new byte[size + (size & 1)];
                if (!await ReadExactAsync(body, payload, payload.Length, ct)) yield break;
                if (id == "fmt " && size >= 16)
                {
                    int tag = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2));
                    rate = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
                    bits = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(14));
                    isFloat = tag == 3 || (tag == 0xFFFE && bits == 32 && size >= 26
                        && BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(24)) == 3);
                }
            }
        }
        else if (contentType is not null)
        {
            var marker = contentType.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var digits = new string(contentType.Skip(marker + 5).TakeWhile(char.IsDigit).ToArray());
                if (int.TryParse(digits, out var parsed) && parsed is >= 8000 and <= 96000) rate = parsed;
            }
        }
        if (channels is < 1 or > 2 || rate is < 8000 or > 96000 || !((bits == 16 && !isFloat) || (bits == 32 && isFloat)))
            throw new NotSupportedException("unsupported audio format");

        int bytesPerSample = bits / 8, frameBytes = bytesPerSample * channels;
        var resampler = new StreamingResampler(rate, PlaybackBuffer.SampleRate);
        var read = new byte[frameBytes * 2400];
        int held = 0;
        if (carry != null) { Array.Copy(carry, read, carry.Length); held = carry.Length; }
        var mono = new short[read.Length / frameBytes];
        var output = new List<short>(8192);
        while (true)
        {
            int n = await body.ReadAsync(read.AsMemory(held, read.Length - held), ct);
            if (n == 0) break;
            held += n;
            int frames = held / frameBytes;
            if (frames == 0) continue;
            for (int f = 0; f < frames; f++)
            {
                double sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    int at = f * frameBytes + c * bytesPerSample;
                    sum += isFloat
                        ? BitConverter.ToSingle(read, at) * 32767.0
                        : BinaryPrimitives.ReadInt16LittleEndian(read.AsSpan(at));
                }
                mono[f] = (short)Math.Clamp((int)Math.Round(sum / channels), short.MinValue, short.MaxValue);
            }
            int used = frames * frameBytes;
            Buffer.BlockCopy(read, used, read, 0, held - used);
            held -= used;
            output.Clear();
            resampler.Process(mono.AsSpan(0, frames), output);
            if (output.Count > 0) yield return output.ToArray();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buffer, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buffer.AsMemory(got, count - got), ct);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }
}
