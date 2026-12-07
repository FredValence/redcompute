using System.Text.RegularExpressions;

namespace RedCompute.Plugin.VoicePipeline.Text;

/// <summary>
/// Every sentence the provider says that is not a sentence of Nova's reply, in French. The "fixed lexicon" of the
/// oralization rule (the words said are included in the words received, plus this lexicon) is the words of these.
/// </summary>
internal static class Phrases
{
    public const string Wait = "Un instant, je regarde ça.";
    public const string Thinking = "Je réfléchis encore à ta demande.";
    public const string Failed = "Je n'ai pas réussi à terminer cette demande. Le détail est dans le chat.";
    public const string NovaSilent = "Je n'ai pas encore de réponse. Elle arrivera dans le chat.";
    public const string RateLimited = "Doucement, je ne peux pas transmettre autant de demandes à la suite.";
    public const string NotHeard = "Je n'ai pas réussi à t'entendre. Peux-tu répéter ?";

    // Pieces of an oralized reply.
    public const string SeeChat = "La suite est dans le chat.";
    public const string CodeInChat = "Il y a un extrait de code dans le chat.";
    public const string TableInChat = "Il y a un tableau dans le chat.";
    public const string RepliedInChat = "J'ai répondu dans le chat.";
    public const string Link = "un lien";
    public const string Image = "une image";
    public const string InlineCode = "un extrait de code";

    public static readonly IReadOnlyList<string> All =
    [
        Wait, Thinking, Failed, NovaSilent, RateLimited, NotHeard,
        SeeChat, CodeInChat, TableInChat, RepliedInChat, Link, Image, InlineCode,
    ];

    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);

    public static IEnumerable<string> Words(string text)
        => Word.Matches(text).Select(m => m.Value.ToLowerInvariant());

    /// <summary>
    /// The sentences the oralizer adds on its own to a reply: a reply is checked against these as whole sentences, never word by word,
    /// so a word of them (a negation such as "pas") can not stand in for a word dropped from Nova's reply.
    /// </summary>
    public static readonly IReadOnlySet<string> FixedSentences = new[] { SeeChat, CodeInChat, TableInChat, RepliedInChat }.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The only words the oralizer puts INSIDE a sentence of a reply: the mentions that replace a link, an image or a long
    /// piece of inline code. Nothing here is a function word that changes meaning.
    /// </summary>
    public static readonly IReadOnlySet<string> Lexicon = new[] { Link, Image, InlineCode }.SelectMany(Words).ToHashSet();

    /// <summary>The French sentence for a delegation update that carries no text to read (<c>failed</c>, <c>thinking</c>).</summary>
    public static string? ForKind(string kind) => kind switch
    {
        "failed" => Failed,
        "thinking" => Thinking,
        _ => null,
    };
}
