using System.Buffers;
using Launcher.Core.Utilities;

namespace Launcher.Core.Search;

/// <summary>
/// Precomputed query data reused across every candidate during a search pass.
/// </summary>
public readonly struct FuzzyQuery
{
    public string Trimmed { get; }
    public string Unaccent { get; }
    public string Normalized { get; }
    public string UnaccentNormalized { get; }
    public bool HasDiacritics { get; }
    public bool IsEmpty => Trimmed.Length == 0;

    internal FuzzyQuery(string trimmed, string unaccent, string normalized, string unaccentNormalized, bool hasDiacritics)
    {
        Trimmed = trimmed;
        Unaccent = unaccent;
        Normalized = normalized;
        UnaccentNormalized = unaccentNormalized;
        HasDiacritics = hasDiacritics;
    }
}

public static class FuzzyMatcher
{
    private readonly struct WordRange(int start, int length)
    {
        public readonly int Start = start;
        public readonly int Length = length;
    }

    private const int StackWordCapacity = 32;
    private const int StackNormCapacity = 128;

    private static readonly SearchValues<char> WordSeparatorValues =
        SearchValues.Create([' ', '-', '_', '.', '/', '\\']);

    /// <summary>
    /// Normalizes text to lowercase alphanumeric characters (used to precompute cached targets).
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var span = text.AsSpan();
        bool needsNorm = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsUpper(c) || !char.IsLetterOrDigit(c))
            {
                needsNorm = true;
                break;
            }
        }

        if (!needsNorm)
            return text;

        Span<char> buffer = span.Length <= StackNormCapacity
            ? stackalloc char[span.Length]
            : new char[span.Length];
        int len = WriteNormalized(span, buffer);
        return new string(buffer[..len]);
    }

    /// <summary>
    /// Precomputes normalized and diacritic-stripped variants of a query once per keystroke.
    /// </summary>
    public static FuzzyQuery PrepareQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new FuzzyQuery(string.Empty, string.Empty, string.Empty, string.Empty, false);

        var trimmed = query.Trim();
        bool hasNonAscii = VietnameseTextHelper.HasNonAscii(trimmed.AsSpan());
        var unaccent = hasNonAscii ? VietnameseTextHelper.RemoveDiacritics(trimmed) : trimmed;
        bool hasDiacritics = hasNonAscii && !string.Equals(unaccent, trimmed, StringComparison.Ordinal);
        var normalized = Normalize(trimmed);
        var unaccentNormalized = hasDiacritics ? Normalize(unaccent) : normalized;
        return new FuzzyQuery(trimmed, unaccent, normalized, unaccentNormalized, hasDiacritics);
    }

    /// <summary>
    /// Computes a fuzzy matching score between 0.0 and 100.0.
    /// Higher is better match. Returns 0 if no match found.
    /// </summary>
    public static double Score(string target, string query)
    {
        return Score(target, query, null, null);
    }

    /// <summary>
    /// High-throughput overload allowing precomputed diacritic-removed strings for target and query.
    /// </summary>
    public static double Score(string target, string query, string? unaccentQuery, string? unaccentTarget = null)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(query))
            return 0.0;

        var t = target.AsSpan().Trim();
        var q = query.AsSpan().Trim();

        Span<char> qNormBuf = q.Length <= StackNormCapacity ? stackalloc char[q.Length] : new char[q.Length];
        var qNorm = qNormBuf[..WriteNormalized(q, qNormBuf)];

        var rawScore = ComputeScore(t, q, default, false, qNorm);
        if (rawScore >= 99.0)
            return rawScore;

        bool targetHasDiff = unaccentTarget != null
            ? !string.Equals(unaccentTarget, target, StringComparison.Ordinal)
            : VietnameseTextHelper.HasNonAscii(target.AsSpan());
        bool queryHasDiff = unaccentQuery != null
            ? !string.Equals(unaccentQuery, query, StringComparison.Ordinal)
            : VietnameseTextHelper.HasNonAscii(query.AsSpan());

        if (!targetHasDiff && !queryHasDiff)
            return rawScore;

        unaccentTarget ??= VietnameseTextHelper.RemoveDiacritics(target);
        unaccentQuery ??= VietnameseTextHelper.RemoveDiacritics(query);

        if (!string.Equals(unaccentTarget, target, StringComparison.Ordinal) ||
            !string.Equals(unaccentQuery, query, StringComparison.Ordinal))
        {
            var ut = unaccentTarget.AsSpan().Trim();
            var uq = unaccentQuery.AsSpan().Trim();
            Span<char> uqNormBuf = uq.Length <= StackNormCapacity ? stackalloc char[uq.Length] : new char[uq.Length];
            var uqNorm = uqNormBuf[..WriteNormalized(uq, uqNormBuf)];
            var unaccentScore = ComputeScore(ut, uq, default, false, uqNorm);
            return Math.Max(rawScore, unaccentScore * 0.99);
        }

        return rawScore;
    }

    /// <summary>
    /// Zero-allocation hot-path overload using a prepared query and optional precomputed target forms.
    /// </summary>
    public static double Score(
        string target,
        in FuzzyQuery query,
        string? unaccentTarget = null,
        string? targetNorm = null,
        string? unaccentTargetNorm = null)
    {
        if (string.IsNullOrWhiteSpace(target) || query.IsEmpty)
            return 0.0;

        var t = target.AsSpan().Trim();
        bool hasPrecomputedTargetNorm = targetNorm != null;
        var rawScore = ComputeScore(t, query.Trimmed.AsSpan(), targetNorm.AsSpan(), hasPrecomputedTargetNorm, query.Normalized.AsSpan());
        if (rawScore >= 99.0)
            return rawScore;

        bool targetHasDiff = unaccentTarget != null
            ? !string.Equals(unaccentTarget, target, StringComparison.Ordinal)
            : VietnameseTextHelper.HasNonAscii(target.AsSpan());

        if (!targetHasDiff && !query.HasDiacritics)
            return rawScore;

        unaccentTarget ??= VietnameseTextHelper.RemoveDiacritics(target);
        if (!string.Equals(unaccentTarget, target, StringComparison.Ordinal) || query.HasDiacritics)
        {
            bool hasUnaccentNorm = unaccentTargetNorm != null;
            var unaccentScore = ComputeScore(
                unaccentTarget.AsSpan().Trim(),
                query.Unaccent.AsSpan(),
                unaccentTargetNorm.AsSpan(),
                hasUnaccentNorm,
                query.UnaccentNormalized.AsSpan());
            return Math.Max(rawScore, unaccentScore * 0.99);
        }

        return rawScore;
    }

    private static double ComputeScore(
        ReadOnlySpan<char> t,
        ReadOnlySpan<char> q,
        ReadOnlySpan<char> precomputedTNorm,
        bool hasPrecomputedTNorm,
        ReadOnlySpan<char> qNorm)
    {
        if (t.IsEmpty || q.IsEmpty)
            return 0.0;

        // 1. Exact match
        if (t.Equals(q, StringComparison.OrdinalIgnoreCase))
            return 100.0;

        // 2. Normalized match (punctuation and whitespace agnostic, e.g. "cpuinfo" matches "CPU-Info")
        Span<char> tNormBuf = hasPrecomputedTNorm
            ? Span<char>.Empty
            : (t.Length <= StackNormCapacity ? stackalloc char[t.Length] : new char[t.Length]);
        ReadOnlySpan<char> tNorm = hasPrecomputedTNorm
            ? precomputedTNorm
            : tNormBuf[..WriteNormalized(t, tNormBuf)];

        if (!tNorm.IsEmpty && !qNorm.IsEmpty)
        {
            if (tNorm.Equals(qNorm, StringComparison.Ordinal))
                return 99.0;

            if (tNorm.StartsWith(qNorm, StringComparison.Ordinal))
                return 92.0 + Math.Max(0, 7.0 - (tNorm.Length - qNorm.Length) * 0.35);
        }

        // 3. Prefix match
        if (t.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            return 90.0 + Math.Max(0, 10.0 - (t.Length - q.Length) * 0.5);

        // Zero-allocation word slicing via SearchValues<char>
        Span<WordRange> wordBuf = stackalloc WordRange[StackWordCapacity];
        int wordCount = ExtractWordRanges(t, wordBuf, out WordRange[]? rentedWords);
        ReadOnlySpan<WordRange> words = rentedWords != null ? rentedWords.AsSpan(0, wordCount) : wordBuf[..wordCount];

        // 4. Exact word match (e.g. "Gemini" in "Google Gemini" matching "gemini")
        for (int i = 0; i < wordCount; i++)
        {
            var word = t.Slice(words[i].Start, words[i].Length);
            if (word.Equals(q, StringComparison.OrdinalIgnoreCase))
                return 95.0 + Math.Max(0, 4.0 - (wordCount - 1) * 0.5);
        }

        // 5. Word prefix match (e.g. "gem" matching "Google Gemini", "vs" matching "Visual Studio")
        for (int i = 0; i < wordCount; i++)
        {
            var word = t.Slice(words[i].Start, words[i].Length);
            if (word.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                return 85.0 + Math.Max(0, 5.0 - (word.Length - q.Length) * 0.5);
        }

        // 6. Typo Tolerance via Levenshtein Distance (e.g. "notepd" -> "Notepad", "scrible" -> "Scrble")
        if (q.Length >= 4)
        {
            for (int i = 0; i < wordCount; i++)
            {
                var word = t.Slice(words[i].Start, words[i].Length);
                if (Math.Abs(word.Length - q.Length) > 2)
                    continue;

                var dist = ComputeLevenshtein(word, q);
                if (dist == 1 && Math.Abs(word.Length - q.Length) <= 1)
                    return 82.0 + Math.Max(0, 4.0 - (wordCount - 1) * 0.5);
                if (dist == 2 && word.Length >= 6 && q.Length >= 6)
                    return 70.0;
            }
        }

        // 7. Multi-token query match (e.g. "gg gemini", "vs code", "arc browser", "scrble ink")
        if (q.IndexOfAny(WordSeparatorValues) >= 0)
        {
            Span<WordRange> qWordBuf = stackalloc WordRange[16];
            int qWordCount = ExtractWordRanges(q, qWordBuf, out WordRange[]? rentedQWords);
            ReadOnlySpan<WordRange> qWords = rentedQWords != null ? rentedQWords.AsSpan(0, qWordCount) : qWordBuf[..qWordCount];

            if (qWordCount > 1)
            {
                var tokenScoreSum = 0.0;
                var matchedTokens = 0;

                for (int qi = 0; qi < qWordCount; qi++)
                {
                    var token = q.Slice(qWords[qi].Start, qWords[qi].Length);
                    var bestTokenScore = 0.0;
                    for (int wi = 0; wi < wordCount; wi++)
                    {
                        var word = t.Slice(words[wi].Start, words[wi].Length);
                        if (word.Equals(token, StringComparison.OrdinalIgnoreCase))
                        {
                            bestTokenScore = Math.Max(bestTokenScore, 95.0);
                        }
                        else if (word.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                        {
                            bestTokenScore = Math.Max(bestTokenScore, 85.0);
                        }
                        else if (word.Contains(token, StringComparison.OrdinalIgnoreCase))
                        {
                            bestTokenScore = Math.Max(bestTokenScore, 70.0);
                        }
                        else if (token.Length >= 4 && Math.Abs(word.Length - token.Length) <= 1 && ComputeLevenshtein(word, token) <= 1)
                        {
                            bestTokenScore = Math.Max(bestTokenScore, 80.0);
                        }
                    }

                    if (bestTokenScore > 0.0)
                    {
                        matchedTokens++;
                        tokenScoreSum += bestTokenScore;
                    }
                }

                if (matchedTokens == qWordCount)
                {
                    var avg = tokenScoreSum / qWordCount;
                    return Math.Min(98.0, avg);
                }
                else if (matchedTokens > 0)
                {
                    var ratio = (double)matchedTokens / qWordCount;
                    var avg = (tokenScoreSum / qWordCount) * (0.6 + 0.4 * ratio);
                    if (avg >= 35.0)
                        return avg;
                }
            }
        }

        // 8. Acronym match (e.g. "vs" for "Visual Studio", "vsc" for "Visual Studio Code")
        if (wordCount > 1 && q.Length <= wordCount)
        {
            Span<char> acronymChars = wordCount <= 64 ? stackalloc char[wordCount] : new char[wordCount];
            for (int i = 0; i < wordCount; i++)
            {
                acronymChars[i] = t[words[i].Start];
            }
            ReadOnlySpan<char> acronym = acronymChars;
            if (acronym.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                return 75.0 + Math.Max(0, 5.0 - (wordCount - q.Length) * 0.5);
        }

        // 9. Substring match
        var substringIndex = t.IndexOf(q, StringComparison.OrdinalIgnoreCase);
        if (substringIndex >= 0)
            return 65.0 + Math.Max(0, 10.0 - substringIndex * 0.5);

        // 9b. Normalized substring match (ignoring separators)
        if (!tNorm.IsEmpty && !qNorm.IsEmpty)
        {
            var normIdx = tNorm.IndexOf(qNorm, StringComparison.Ordinal);
            if (normIdx >= 0)
                return 68.0 + Math.Max(0, 10.0 - normIdx * 0.5);
        }

        // 10. Subsequence match (characters appear in order)
        var qIdx = 0;
        var consecutiveBonus = 0;
        var totalScore = 0.0;

        for (var i = 0; i < t.Length && qIdx < q.Length; i++)
        {
            if (char.ToLowerInvariant(t[i]) == char.ToLowerInvariant(q[qIdx]))
            {
                qIdx++;
                consecutiveBonus++;
                totalScore += 5.0 + (consecutiveBonus * 2.0);
            }
            else
            {
                consecutiveBonus = 0;
            }
        }

        if (qIdx == q.Length)
        {
            var coverage = (double)q.Length / t.Length;
            return Math.Min(50.0, 20.0 + totalScore * coverage);
        }

        return 0.0;
    }

    private static int ExtractWordRanges(ReadOnlySpan<char> text, Span<WordRange> stackBuffer, out WordRange[]? overflow)
    {
        overflow = null;
        if (text.IsEmpty)
            return 0;

        if (text.IndexOfAny(WordSeparatorValues) < 0)
        {
            stackBuffer[0] = new WordRange(0, text.Length);
            return 1;
        }

        int count = 0;
        int pos = 0;
        int len = text.Length;
        while (pos < len)
        {
            var remaining = text[pos..];
            int sepOffset = remaining.IndexOfAny(WordSeparatorValues);
            if (sepOffset < 0)
            {
                AppendWordRange(new WordRange(pos, len - pos), ref count, stackBuffer, ref overflow);
                break;
            }

            if (sepOffset > 0)
            {
                AppendWordRange(new WordRange(pos, sepOffset), ref count, stackBuffer, ref overflow);
            }
            pos += sepOffset + 1;
        }

        return count;
    }

    private static void AppendWordRange(WordRange range, ref int count, Span<WordRange> stackBuffer, ref WordRange[]? overflow)
    {
        if (overflow != null)
        {
            if (count == overflow.Length)
            {
                Array.Resize(ref overflow, overflow.Length * 2);
            }
            overflow[count++] = range;
            return;
        }

        if (count < stackBuffer.Length)
        {
            stackBuffer[count++] = range;
            return;
        }

        overflow = new WordRange[stackBuffer.Length * 2];
        stackBuffer.CopyTo(overflow);
        overflow[count++] = range;
    }

    private static int WriteNormalized(ReadOnlySpan<char> input, Span<char> destination)
    {
        int len = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsLetterOrDigit(c))
            {
                destination[len++] = char.ToLowerInvariant(c);
            }
        }
        return len;
    }

    private static int ComputeLevenshtein(ReadOnlySpan<char> s, ReadOnlySpan<char> t)
    {
        if (s.IsEmpty) return t.Length;
        if (t.IsEmpty) return s.Length;

        int n = s.Length;
        int m = t.Length;

        // Zero heap allocation Levenshtein distance using stack memory
        Span<int> prevRow = m + 1 <= 128 ? stackalloc int[m + 1] : new int[m + 1];
        Span<int> currRow = m + 1 <= 128 ? stackalloc int[m + 1] : new int[m + 1];

        for (int j = 0; j <= m; j++) prevRow[j] = j;

        for (int i = 1; i <= n; i++)
        {
            currRow[0] = i;
            char sChar = char.ToLowerInvariant(s[i - 1]);
            for (int j = 1; j <= m; j++)
            {
                int cost = sChar == char.ToLowerInvariant(t[j - 1]) ? 0 : 1;
                currRow[j] = Math.Min(
                    Math.Min(prevRow[j] + 1, currRow[j - 1] + 1),
                    prevRow[j - 1] + cost);
            }
            currRow.CopyTo(prevRow);
        }

        return prevRow[m];
    }
}

