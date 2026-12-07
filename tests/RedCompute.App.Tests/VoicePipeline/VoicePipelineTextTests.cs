using RedCompute.Plugin.VoicePipeline.Text;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>The ghost filter ported from the nova_voix base: the same cases as its tests (tests/test_oreille_octets.py).</summary>
public sealed class GhostFilterTests
{
    private static readonly string Douze = "sous-titres " + string.Join(" ", Enumerable.Repeat("mot", 11)); // 12 words with a ghost: removed
    private static readonly string Treize = Douze + " encore";                                              // 13 words: kept

    public static IEnumerable<object[]> Cases()
    {
        yield return Case([], "", 0);
        yield return Case([("Bonjour", 0.1)], "Bonjour", 0);
        yield return Case([(" Bonjour ", 0.1), ("Sous-titrage ST' 501", 0.1), ("la suite", 0.2)], "Bonjour la suite", 1);
        yield return Case([("bruit", 0.6), ("presque", 0.59)], "presque", 1);
        yield return Case([(null, 0.1), ("", 0.9), ("   ", 0.1), ("reste", 0)], "reste", 0);
        yield return Case([(Douze, 0.1)], "", 1);
        yield return Case([(Treize, 0.1)], Treize, 0);
        yield return Case([("Merci d'avoir regardé cette vidéo", 0.0), ("ABONNEZ-VOUS", 0.0), ("amara.org", 0.0)], "", 3);
        yield return Case([("Active les sous-titres stp", 0.1), ("et lance la vidéo", 0.1)], "et lance la vidéo", 1);
        yield return Case([("N'oubliez pas de vous abonner", 0.3), ("oui", 0.7)], "", 2);
    }

    private static object[] Case((string? Text, double Prob)[] segments, string expectedText, int expectedRemoved)
        => [segments, expectedText, expectedRemoved];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Matches_the_nova_voix_cases((string? Text, double Prob)[] segments, string expectedText, int expectedRemoved)
    {
        var (text, removed) = GhostFilter.Filter(segments);
        Assert.Equal(expectedText, text);
        Assert.Equal(expectedRemoved, removed);
    }

    [Fact]
    public void A_lazy_sequence_is_enough()
    {
        static IEnumerable<(string?, double)> Gen() { yield return ("a", 0); yield return ("b", 0); }
        Assert.Equal(("a b", 0), GhostFilter.Filter(Gen()));
    }
}

public sealed class OralizerTests
{
    // Realistic replies of Nova in the chat: Markdown, code, tables, lists, emojis, versions, times, URLs.
    public static readonly string[] Corpus =
    [
        "J'ai mis à jour le plugin en **v0.3** : la build passe et les 42 tests sont verts. Tu peux relancer RedCompute quand tu veux.",
        "Voici ce que j'ai trouvé :\n\n1. Le fichier `config.json` est lu au démarrage.\n2. La clé `sttProvider` doit être nommée exactement.\n3. Sans elle, la session échoue.\n\nDis-moi si tu veux que je corrige.",
        "Le résultat :\n\n```csharp\nvar x = new Foo();\nConsole.WriteLine(x);\n```\n\nCe code crée l'objet puis l'affiche.",
        "| Étape | Durée |\n|---|---|\n| STT | 0,4 s |\n| TTS | 1,2 s |\n\nLe TTS est donc le poste le plus long.",
        "Rendez-vous à 13 h 30 pour la revue. La note est ici : https://example.org/docs/note-v0.6.md?x=1&y=2 et le dépôt aussi.",
        "C'est prêt ✅ 🎉 Merci d'avoir attendu ! Le correctif est dans `VoicePipelineProvider.cs` (voir [la PR](https://example.org/pr/12)).",
        "# Bilan\n\n- Chromium : OK\n- Firefox : reporté\n- Téléphone : plus tard\n\n> À retenir : loopback strict.",
        "Il faut installer M. Dupont, Dr Martin, etc. Ensuite, on teste la version 3.2. Puis on livre.",
        "Je n'ai pas pu lancer `dotnet test --filter \"FullyQualifiedName~VoicePipeline\" --artifacts-path /tmp/x/y/z` : le chemin n'existe pas.",
        "Une réponse très longue qui continue encore et encore, avec beaucoup de mots, de virgules, et de propositions, afin de dépasser la longueur maximale d'une phrase pour vérifier que la coupe se fait à une virgule ou à un espace plutôt qu'au milieu d'un mot, ce qui serait désagréable à entendre.",
        "Oui.",
    ];

    // Replies with negations: a word dropped from them changes the meaning, which a set of words can not see.
    public static readonly string[] Negations =
    [
        "Ce n'est pas terminé, mais je n'ai pas bloqué le déploiement. Ne lance jamais ça en production.",
        "Non, ce n'est pas possible sans l'accès.",
    ];

    /// <summary>Exact expected readings (reviewed by hand): any change of the oralizer shows here.</summary>
    public static IEnumerable<object[]> Golden()
    {
        yield return G(0, "J'ai mis à jour le plugin en v0.3 : la build passe et les 42 tests sont verts.", "Tu peux relancer RedCompute quand tu veux.");
        yield return G(1, "Voici ce que j'ai trouvé.", "Le fichier config.json est lu au démarrage.", "La clé sttProvider doit être nommée exactement.", "Sans elle, la session échoue.", "Dis-moi si tu veux que je corrige.");
        yield return G(2, "Le résultat. Il y a un extrait de code dans le chat.", "Ce code crée l'objet puis l'affiche.");
        yield return G(3, "Il y a un tableau dans le chat.", "Le TTS est donc le poste le plus long.");
        yield return G(4, "Rendez-vous à 13 h 30 pour la revue.", "La note est ici : un lien et le dépôt aussi.");
        yield return G(5, "C'est prêt Merci d'avoir attendu !", "Le correctif est dans VoicePipelineProvider.cs (voir la PR).");
        yield return G(6, "Bilan. Chromium : OK. Firefox : reporté.", "Téléphone : plus tard. À retenir : loopback strict.");
        yield return G(7, "Il faut installer M. Dupont, Dr Martin, etc.", "Ensuite, on teste la version 3.2. Puis on livre.");
        yield return G(8, "Je n'ai pas pu lancer un extrait de code : le chemin n'existe pas.");
        yield return G(9, "Une réponse très longue qui continue encore et encore, avec beaucoup de mots, de virgules, et de propositions,",
            "afin de dépasser la longueur maximale d'une phrase pour vérifier que la coupe se fait à une virgule ou à un espace plutôt qu'au milieu d'un mot, ce qui serait désagréable à entendre.");
        yield return G(10, "Oui.");
        yield return [Negations[0], new[] { "Ce n'est pas terminé, mais je n'ai pas bloqué le déploiement.", "Ne lance jamais ça en production." }];
        yield return [Negations[1], new[] { "Non, ce n'est pas possible sans l'accès." }];
    }

    private static object[] G(int corpusIndex, params string[] expected) => [Corpus[corpusIndex], expected];

    [Theory]
    [MemberData(nameof(Golden))]
    public void The_reading_of_each_reply_is_exactly_the_reviewed_one(string reply, string[] expected)
        => Assert.Equal(expected, Oralizer.Oralize(reply));

    [Fact]
    public void Every_word_said_is_an_ordered_subsequence_of_the_words_received_counting_occurrences()
    {
        foreach (var reply in Corpus.Concat(Negations))
        {
            var spoken = string.Join(" ", Oralizer.Oralize(reply));
            // The sentences the oralizer adds whole are taken out; what remains is Nova's own words.
            foreach (var fixedSentence in Phrases.FixedSentences) spoken = spoken.Replace(fixedSentence, " ");
            var received = Phrases.Words(reply).ToList();
            int at = 0;
            foreach (var word in Phrases.Words(spoken))
            {
                int found = received.FindIndex(at, w => w == word);
                if (found >= 0) { at = found + 1; continue; }
                // Not found in order: only the mentions that replace a link, an image or long code may be new words.
                Assert.True(Phrases.Lexicon.Contains(word),
                    $"{word} is not, in order, a word of the reply (nor a word of the three mentions). Reply: {reply} Spoken: {spoken}");
            }
        }
    }

    [Fact]
    public void The_fixed_lexicon_holds_no_word_that_changes_a_meaning()
    {
        Assert.DoesNotContain("pas", Phrases.Lexicon);
        Assert.DoesNotContain("n", Phrases.Lexicon);
        Assert.DoesNotContain("ne", Phrases.Lexicon);
        Assert.DoesNotContain("non", Phrases.Lexicon);
        Assert.DoesNotContain("jamais", Phrases.Lexicon);
    }

    [Fact]
    public void A_negation_is_kept_in_every_reply_that_has_one()
    {
        foreach (var reply in Corpus.Concat(Negations).Where(r => Phrases.Words(r).Contains("pas")))
        {
            var said = string.Join(" ", Oralizer.Oralize(reply));
            Assert.Equal(Phrases.Words(reply).Count(w => w == "pas"), Phrases.Words(said).Count(w => w == "pas"));
        }
    }

    [Fact]
    public void Code_tables_and_urls_are_replaced_by_a_short_mention()
    {
        var spoken = string.Join(" ", Oralizer.Oralize(Corpus[2]));
        Assert.DoesNotContain("Console", spoken);
        Assert.DoesNotContain("```", spoken);
        Assert.Contains(Phrases.CodeInChat, spoken);

        spoken = string.Join(" ", Oralizer.Oralize(Corpus[3]));
        Assert.DoesNotContain("|", spoken);
        Assert.Contains(Phrases.TableInChat, spoken);

        spoken = string.Join(" ", Oralizer.Oralize(Corpus[4]));
        Assert.DoesNotContain("http", spoken);
        Assert.DoesNotContain("example.org", spoken);
        Assert.Contains("un lien", spoken);
    }

    [Fact]
    public void Emojis_and_markup_are_removed_and_inline_code_is_kept_as_a_word()
    {
        var spoken = string.Join(" ", Oralizer.Oralize(Corpus[5]));
        Assert.DoesNotContain("✅", spoken);
        Assert.DoesNotContain("🎉", spoken);
        Assert.DoesNotContain("**", spoken);
        Assert.DoesNotContain("`", spoken);
        Assert.Contains("VoicePipelineProvider.cs", spoken); // a file name is one word, not a boundary
        Assert.Contains("la PR", spoken);                    // the label of a link, not its address
        Assert.DoesNotContain("example.org", spoken);
    }

    [Fact]
    public void Versions_times_and_abbreviations_are_not_sentence_boundaries()
    {
        var one = Oralizer.Oralize(Corpus[0]);
        Assert.Contains(one, s => s.Contains("v0.3"));
        Assert.Contains(one, s => s.Contains("42 tests"));

        var time = Oralizer.Oralize(Corpus[4]);
        Assert.Contains(time, s => s.Contains("13 h 30"));

        var abbreviations = string.Join(" | ", Oralizer.Oralize(Corpus[7], new OralizerOptions { MinSentenceChars = 1 }));
        Assert.Contains("M. Dupont, Dr Martin, etc.", abbreviations);
        Assert.Contains("la version 3.2.", abbreviations);
        Assert.DoesNotContain("M. | Dupont", abbreviations);

        Assert.Equal(["Rendez-vous à 13 h 30 pour la revue.", "La note est ici : un lien et le dépôt aussi."],
            Oralizer.Oralize(Corpus[4]));
    }

    [Fact]
    public void Lists_become_one_sentence_per_item_and_numbers_of_the_list_are_not_read()
    {
        var spoken = Oralizer.Oralize(Corpus[1], new OralizerOptions { MinSentenceChars = 1 });
        Assert.Contains(spoken, s => s.StartsWith("Le fichier config.json est lu au démarrage"));
        Assert.DoesNotContain(spoken, s => s.TrimStart().StartsWith("1"));
    }

    [Fact]
    public void A_long_sentence_is_cut_at_a_comma_not_in_the_middle_of_a_word()
    {
        var spoken = Oralizer.Oralize(Corpus[9]);
        Assert.True(spoken.Count >= 2);
        Assert.All(spoken.Where(s => s != Phrases.SeeChat), s => Assert.True(s.Length <= 205, s));
        var rebuilt = string.Join(" ", spoken.Where(s => s != Phrases.SeeChat));
        // No word is split: every word of the reading is a whole word of the reply.
        var words = Phrases.Words(Corpus[9]).ToHashSet();
        Assert.All(Phrases.Words(rebuilt), w => Assert.Contains(w, words));
    }

    [Fact]
    public void The_reading_stops_at_the_end_of_a_sentence_and_points_to_the_chat()
    {
        var long1 = string.Join(" ", Enumerable.Range(1, 40).Select(i => $"Voici la phrase numéro {i} de cette réponse."));
        var spoken = Oralizer.Oralize(long1);
        Assert.Equal(Phrases.SeeChat, spoken[^1]);
        Assert.All(spoken.Take(spoken.Count - 1), s => Assert.EndsWith(".", s));
        Assert.True(spoken.Take(spoken.Count - 1).Sum(s => s.Length) <= 520 + 60);
    }

    [Fact]
    public void Nova_s_truncation_marker_becomes_a_french_pointer_to_the_chat()
    {
        var spoken = Oralizer.Oralize("Voici le début de la réponse qui a été coupée en plein mo\n[The full answer remains available in chat.]");
        Assert.Equal(Phrases.SeeChat, spoken[^1]);
        Assert.DoesNotContain(spoken, s => s.Contains("remains") || s.Contains("full answer"));
    }

    [Fact]
    public void Nothing_to_read_gives_a_pointer_not_silence_and_empty_gives_nothing()
    {
        Assert.Equal([Phrases.RepliedInChat], Oralizer.Oralize("🎉✅"));
        Assert.Empty(Oralizer.Oralize("   "));
        Assert.Empty(Oralizer.Oralize(null));
    }

    [Fact]
    public void Failed_and_thinking_have_a_fixed_french_phrase_that_ignores_the_content()
    {
        Assert.Equal(Phrases.Failed, Phrases.ForKind("failed"));
        Assert.Equal(Phrases.Thinking, Phrases.ForKind("thinking"));
        Assert.Null(Phrases.ForKind("commentary"));
        // The content of a failure (English, sometimes dynamic) is never said: nothing of it is in the phrase.
        Assert.DoesNotContain("exception", Phrases.Failed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Truncated_markdown_does_not_break_the_walk()
    {
        foreach (var cut in new[] { "Un tableau :\n\n| a | b |\n|---|", "Du code :\n\n```python\nprint(", "Un lien [texte](https://exa", "**gras non fermé et `code" })
        {
            var spoken = Oralizer.Oralize(cut);
            Assert.NotEmpty(spoken);
        }
    }
}
