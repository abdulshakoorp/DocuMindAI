using System.Text.RegularExpressions;

namespace DocuMind.FakeOpenAI;

/// <summary>
/// Deterministic stand-ins for an embedding model and a chat model. They make it possible to run and test the whole app
/// without an API key. The "chat model" only quotes the best-matching source, so its answers are crude but verifiable.
/// </summary>
public static partial class FakeAi
{
    public const string ChatModel = "fake-chat";
    public const string EmbeddingModel = "fake-embedding";
    public const string NotFound = "I couldn't find sufficient information in the uploaded documentation.";
    public const int Dimensions = 256;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "how", "i", "in", "is", "it", "many", "much", "my", "of", "on", "or",
        "that", "the", "their", "this", "to", "was", "what", "when", "where", "which", "who", "with", "about", "get", "have", "has",
    };

    public static IReadOnlyList<string> Terms(string text) => Word().Matches(text.ToLowerInvariant())
        .Select(m => m.Value.Length > 3 && m.Value.EndsWith('s') ? m.Value[..^1] : m.Value)
        .Where(t => !StopWords.Contains(t)).ToList();

    /// <summary>A bag-of-words vector: texts that share words are close.</summary>
    public static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var term in Terms(text))
        {
            var hash = 2166136261u;
            foreach (var c in term)
            {
                hash = (hash ^ c) * 16777619u;
            }
            vector[hash % Dimensions] += 1;
        }
        var length = MathF.Sqrt(vector.Sum(v => v * v));
        if (length == 0)
        {
            vector[0] = 1;
            return vector;
        }
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] /= length;
        }
        return vector;
    }

    /// <summary>Produces a reply for the prompts DocuMind sends.</summary>
    public static string Reply(string system, string user)
    {
        user = user.ReplaceLineEndings("\n");
        if (system.StartsWith("Rewrite", StringComparison.Ordinal))
        {
            // Stand-in for query rewriting: a short follow-up such as "And on holidays?" is joined with the question before it.
            var previous = user.Split('\n').LastOrDefault(l => l.StartsWith("User:", StringComparison.Ordinal))?[5..].Trim();
            var latest = user[(user.LastIndexOf("Latest question:", StringComparison.Ordinal) + 16)..].Trim();
            return Terms(latest).Count >= 3 ? latest : $"{previous} {latest}".Trim();
        }
        if (!user.Contains("<<QUESTION", StringComparison.Ordinal))
        {
            return "OK";
        }
        var question = Terms(user[(user.LastIndexOf(">>", StringComparison.Ordinal) + 2)..]).ToHashSet();
        var best = Source().Matches(user)
            .SelectMany(m => Sentence().Split(Body(m.Groups["text"].Value)).Select(s => (Number: m.Groups["n"].Value, Sentence: s.Trim())))
            .Where(s => s.Sentence.Length > 0 && s.Sentence[^1] is '.' or '!' or '?') // full sentences, not headings
            .Select(s => (s.Number, s.Sentence, Score: Terms(s.Sentence).Distinct().Count(question.Contains)))
            .OrderByDescending(s => s.Score).FirstOrDefault(); // on a tie, the earliest sentence
        return best.Score == 0 ? NotFound : $"{best.Sentence} [{best.Number}]";
    }

    /// <summary>Drops the "Document:" and "Section:" lines that precede the source text.</summary>
    private static string Body(string source) =>
        string.Join("\n", source.Split('\n').SkipWhile(l => l.StartsWith("Document:", StringComparison.Ordinal) || l.StartsWith("Section:", StringComparison.Ordinal)));

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"<<SOURCE (?<n>\d+) \w+>>\n(?<text>.*?)<<END SOURCE", RegexOptions.Singleline)]
    private static partial Regex Source();

    [GeneratedRegex(@"(?<=[.!?])\s+|\n+")]
    private static partial Regex Sentence();
}
