using System.Text.RegularExpressions;

namespace RedCompute.Plugin.VoicePipeline.Text;

/// <summary>
/// The ghost filter of the <c>nova_voix</c> base (<c>oreille.py</c>, <c>FANTOMES</c> and <c>filtrer_segments</c>),
/// ported rule for rule: Whisper hallucinates subtitles credits and subscription calls in French on noise or silence.
/// A segment probably not spoken (no_speech_prob at least 0.6), or a known hallucination of 12 words at most, is
/// removed; an empty segment is skipped without counting. A known phrase inside a longer dictation stays.
/// </summary>
internal static class GhostFilter
{
    private static readonly Regex Ghosts = new(
        @"sous-titr|amara\.org|merci d'avoir regard|abonnez-vous|n'oubliez pas de vous abonner",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public const double NoSpeechLimit = 0.6;
    public const int ShortGhostWords = 12;

    public static (string Text, int Removed) Filter(IEnumerable<(string? Text, double NoSpeechProb)> segments)
    {
        var kept = new List<string>();
        int removed = 0;
        foreach (var (rawText, prob) in segments)
        {
            var text = (rawText ?? "").Trim();
            if (text.Length == 0) continue;
            if (prob >= NoSpeechLimit || (Ghosts.IsMatch(text) && WordCount(text) <= ShortGhostWords))
            {
                removed++;
                continue;
            }
            kept.Add(text);
        }
        return (string.Join(" ", kept).Trim(), removed);
    }

    private static int WordCount(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
