using Microsoft.ML.Tokenizers;

namespace DocuMind.Application.Ai;

/// <summary>
/// Counts tokens with cl100k_base, the encoding of OpenAI's embedding models. For other models the count is a close estimate,
/// which is enough for budgeting.
/// </summary>
public sealed class TokenCounter
{
    private readonly TiktokenTokenizer _tokenizer = TiktokenTokenizer.CreateForEncoding("cl100k_base");

    public int Count(string text) => _tokenizer.CountTokens(text);

    /// <summary>The length of the longest prefix that fits in <paramref name="maxTokens"/>.</summary>
    public int PrefixLength(string text, int maxTokens) => _tokenizer.GetIndexByTokenCount(text, maxTokens, out _, out _);

    /// <summary>The start of the longest suffix that fits in <paramref name="maxTokens"/>.</summary>
    public int SuffixStart(string text, int maxTokens) => _tokenizer.GetIndexByTokenCountFromEnd(text, maxTokens, out _, out _);
}
