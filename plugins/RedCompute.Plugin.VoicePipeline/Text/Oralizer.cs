using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace RedCompute.Plugin.VoicePipeline.Text;

internal sealed record OralizerOptions
{
    /// <summary>The total spoken, cut at the end of a sentence.</summary>
    public int MaxSpokenChars { get; init; } = 520;
    public int MaxSentences { get; init; } = 6;
    /// <summary>A longer sentence is cut at a comma, a colon or a space.</summary>
    public int MaxSentenceChars { get; init; } = 200;
    /// <summary>A shorter fragment is merged with its neighbour.</summary>
    public int MinSentenceChars { get; init; } = 24;
}

/// <summary>
/// Turns a reply of Nova (the final text of the chat: Markdown, tables, code, links, a cut at 1,500 characters) into
/// sentences to say, without rewriting anything. Code and tables become a short mention, links and long inline code a
/// word, emojis are removed, the text is cut into sentences (versions, times, abbreviations and file names are not
/// boundaries), a short fragment is merged and a long sentence is cut at its last comma, and the reading stops at the
/// end of a sentence with a pointer to the chat. The rule, tested: the words said are included in the words received,
/// plus the fixed lexicon of <see cref="Phrases"/>.
/// </summary>
internal static class Oralizer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables().UseAutoLinks().UseTaskLists().Build();

    // Nova's own marker when it cut its reply (VoiceSessionService, TruncateForVoice): English, a pointer to the chat.
    private static readonly Regex TruncationMarker = new(@"\[The full answer remains available in chat\.\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Url = new(@"(?:https?://|www\.)[^\s<>()\[\]""']+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex LeftoverMarkup = new(@"(?<![\p{L}\p{N}])[*_~#>|`]+|[*~`|]+(?![\p{L}\p{N}])", RegexOptions.Compiled);

    private static readonly HashSet<string> TitleAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "Mme", "Mlle", "Mr", "Me", "Dr", "Pr", "St", "Ste", "cf", "vs", "fig", "art", "p", "pp", "n", "no", "tel", "réf", "ref", "av", "apr",
    };

    public static IReadOnlyList<string> Oralize(string? markdown, OralizerOptions? options = null)
    {
        options ??= new();
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        bool truncated = TruncationMarker.IsMatch(markdown);
        var text = TruncationMarker.Replace(markdown, "").TrimEnd();

        var units = new List<string>();
        bool code = false, table = false;
        void Mention(ref bool seen, string phrase) { if (!seen) { seen = true; units.Add(phrase); } }
        Walk(Markdown.Parse(text, Pipeline), units, ref code, ref table, Mention);

        var sentences = new List<string>();
        foreach (var unit in units) sentences.AddRange(Segment(unit, options));
        sentences = Merge(sentences, options);

        var spoken = new List<string>();
        int chars = 0;
        int taken = 0;
        foreach (var sentence in sentences)
        {
            if (taken > 0 && (chars + sentence.Length > options.MaxSpokenChars || taken >= options.MaxSentences)) break;
            spoken.Add(sentence);
            chars += sentence.Length;
            taken++;
        }
        bool cut = taken < sentences.Count;
        if (spoken.Count == 0) return [Phrases.RepliedInChat];
        if (cut || truncated) spoken.Add(Phrases.SeeChat);
        return spoken;
    }

    private delegate void MentionFn(ref bool seen, string phrase);

    private static void Walk(ContainerBlock container, List<string> units, ref bool code, ref bool table, MentionFn mention)
    {
        foreach (var block in container)
        {
            switch (block)
            {
                case Table:
                    mention(ref table, Phrases.TableInChat);
                    break;
                case CodeBlock: // fenced or indented
                    mention(ref code, Phrases.CodeInChat);
                    break;
                case HtmlBlock or ThematicBreakBlock or LinkReferenceDefinitionGroup or LinkReferenceDefinition:
                    break;
                case HeadingBlock heading:
                    AddUnit(units, heading.Inline);
                    break;
                case LeafBlock leaf:
                    AddUnit(units, leaf.Inline);
                    break;
                case ContainerBlock inner:
                    Walk(inner, units, ref code, ref table, mention);
                    break;
            }
        }
    }

    private static void AddUnit(List<string> units, ContainerInline? inline)
    {
        if (inline is null) return;
        var text = Clean(RenderInline(inline));
        if (text.Length == 0) return;
        char last = text[^1];
        if (last is ':' or ';' or ',') text = text[..^1].TrimEnd() + ".";
        else if (last is not ('.' or '!' or '?' or '…' or '»' or '"' or ')')) text += ".";
        units.Add(text);
    }

    private static string RenderInline(ContainerInline? container)
    {
        if (container is null) return "";
        var sb = new StringBuilder();
        for (var child = container.FirstChild; child != null; child = child.NextSibling)
        {
            switch (child)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.ToString());
                    break;
                case CodeInline inlineCode:
                    sb.Append(inlineCode.Content.Length <= 30 && !inlineCode.Content.Contains('\n')
                        ? inlineCode.Content : Phrases.InlineCode);
                    break;
                case AutolinkInline:
                    sb.Append(Phrases.Link);
                    break;
                case LinkInline link:
                {
                    var label = Clean(RenderInline(link));
                    if (link.IsImage) sb.Append(label.Length > 0 ? label : Phrases.Image);
                    else if (link.IsAutoLink || label.Length == 0 || Url.IsMatch(label)) sb.Append(Phrases.Link);
                    else sb.Append(label);
                    break;
                }
                case LineBreakInline:
                    sb.Append(' ');
                    break;
                case HtmlInline:
                    break;
                case HtmlEntityInline entity:
                    sb.Append(entity.Transcoded.ToString());
                    break;
                case ContainerInline nested: // emphasis, task list items and the like
                    sb.Append(RenderInline(nested));
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Clean(string text)
    {
        text = Url.Replace(text, Phrases.Link);
        text = text.Replace("→", ", ").Replace("⇒", ", ").Replace("➜", ", ");
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            if (!IsEmojiOrFormatting(rune)) sb.Append(rune.ToString());
        text = LeftoverMarkup.Replace(sb.ToString(), " ");
        return Spaces.Replace(text, " ").Trim(' ', ',');
    }

    private static bool IsEmojiOrFormatting(Rune r)
    {
        int v = r.Value;
        return v is >= 0x1F000 and <= 0x1FAFF
            or >= 0x2600 and <= 0x27BF
            or >= 0x2B00 and <= 0x2BFF
            or >= 0xE0020 and <= 0xE007F
            or 0xFE0F or 0xFE0E or 0x200D or 0x20E3 or 0x2B50 or 0x2B55 or 0x231A or 0x231B or 0x23E9 or 0x23F0 or 0x23F3;
    }

    // ---- sentence segmentation ----

    internal static IReadOnlyList<string> Segment(string text, OralizerOptions? options = null)
    {
        options ??= new();
        var result = new List<string>();
        text = Spaces.Replace(text, " ").Trim();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is not ('.' or '!' or '?' or '…')) continue;
            int end = i;
            while (end + 1 < text.Length && text[end + 1] is '.' or '!' or '?' or '…') end++;
            while (end + 1 < text.Length && text[end + 1] is '»' or '"' or ')' or '”') end++;
            bool atEnd = end + 1 >= text.Length;
            if (!atEnd && text[end + 1] != ' ') { i = end; continue; }
            if (!atEnd && !IsBoundary(text, start, i, end)) { i = end; continue; }
            AddSentence(result, text.Substring(start, end - start + 1), options);
            start = end + 1;
            while (start < text.Length && text[start] == ' ') start++;
            i = Math.Max(i, start - 1);
        }
        if (start < text.Length) AddSentence(result, text[start..], options);
        return result;
    }

    private static bool IsBoundary(string text, int sentenceStart, int punctuation, int end)
    {
        char mark = text[punctuation];
        int next = end + 1;
        while (next < text.Length && text[next] == ' ') next++;
        if (next >= text.Length) return true;
        char following = text[next];
        if (mark is '!' or '?') return true;
        if (!(char.IsUpper(following) || char.IsDigit(following) || following is '«' or '"' or '“' or '(' or '[')) return false;
        if (end != punctuation) return true; // "..." then a capital: a boundary

        // The token before the dot.
        int tokenStart = punctuation;
        while (tokenStart > sentenceStart && text[tokenStart - 1] != ' ') tokenStart--;
        var token = text[tokenStart..punctuation].TrimStart('(', '[', '"', '«');
        if (token.Length == 1 && char.IsLetter(token[0])) return false;          // an initial: "J. Dupont", "v. 3"
        if (TitleAbbreviations.Contains(token)) return false;                  // "M. Dupont", "cf. page 3"
        if (token.Length > 0 && token.All(char.IsDigit) && tokenStart == sentenceStart) return false; // "1. Item"
        return true;
    }

    private static void AddSentence(List<string> result, string sentence, OralizerOptions options)
    {
        sentence = sentence.Trim();
        if (sentence.Length == 0) return;
        while (sentence.Length > options.MaxSentenceChars)
        {
            int cut = FindCut(sentence, options.MaxSentenceChars);
            result.Add(sentence[..cut].Trim());
            sentence = sentence[cut..].Trim();
        }
        if (sentence.Length > 0) result.Add(sentence);
    }

    private static int FindCut(string sentence, int max)
    {
        int best = -1;
        foreach (var separator in new[] { ", ", "; ", ": ", " — ", " - ", " (" })
        {
            int at = sentence.LastIndexOf(separator, Math.Min(max, sentence.Length - 1), StringComparison.Ordinal);
            if (at >= max / 3 && at > best) best = at + (separator[0] == ' ' ? 0 : 1);
        }
        if (best > 0) return best;
        int space = sentence.LastIndexOf(' ', Math.Min(max, sentence.Length - 1));
        return space > 0 ? space : Math.Min(max, sentence.Length);
    }

    private static List<string> Merge(List<string> sentences, OralizerOptions options)
    {
        var merged = new List<string>();
        foreach (var sentence in sentences)
        {
            if (merged.Count > 0 && merged[^1].Length < options.MinSentenceChars
                && merged[^1].Length + 1 + sentence.Length <= options.MaxSentenceChars)
                merged[^1] = merged[^1] + " " + sentence;
            else merged.Add(sentence);
        }
        if (merged.Count > 1 && merged[^1].Length < options.MinSentenceChars
            && merged[^2].Length + 1 + merged[^1].Length <= options.MaxSentenceChars)
        {
            merged[^2] = merged[^2] + " " + merged[^1];
            merged.RemoveAt(merged.Count - 1);
        }
        return merged;
    }
}
