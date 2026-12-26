namespace BetterMusicControl.Core;

internal readonly record struct WrappedLyricLines(
    string FirstLine,
    string SecondLine,
    bool IsDualLine,
    bool Truncated);

/// <summary>
/// Balanced typographic line breaker for Dual-Line Lyrics mode.
/// Prefers clause punctuation and whitespace near a visually balanced split point,
/// respects CJK kinsoku rules (no leading closing punctuation or dangling opening brackets),
/// avoids splitting ASCII words, and cleanly ellipsizes only when a lyric exceeds two full lines.
/// </summary>
internal static class LyricWrapLayout
{
    private const string TrailingPunctuation = "，。！？；：、）】」』》”’,.!?;:)]}…~～";
    private const string OpeningBrackets = "（【「『《“‘([{";
    private const string ClausePunctuation = "，。！？；：、—,.!?;:";

    public static WrappedLyricLines SplitBalanced(
        string text,
        float maxWidth,
        Func<string, float> measureWidth)
    {
        var normalized = NormalizeWhitespace(text);
        if (normalized.Length == 0 || maxWidth <= 8f)
        {
            return new WrappedLyricLines(normalized, string.Empty, IsDualLine: false, Truncated: false);
        }

        var totalW = measureWidth(normalized);
        if (totalW <= maxWidth + 0.5f)
        {
            return new WrappedLyricLines(normalized, string.Empty, IsDualLine: false, Truncated: false);
        }

        // Find the maximum prefix length that fits inside maxWidth.
        var maxFit = FindMaxFitLength(normalized, maxWidth, measureWidth);
        if (maxFit >= normalized.Length)
        {
            return new WrappedLyricLines(normalized, string.Empty, IsDualLine: false, Truncated: false);
        }

        // Aim for a slightly top-heavy balanced split (~54-60% on row 1) when the entire
        // sentence fits within two rows; otherwise maximize capacity on row 1 before ellipsizing row 2.
        var fitsTwoRowsEstimate = totalW <= maxWidth * 1.94f;
        var targetFirstW = fitsTwoRowsEstimate
            ? MathF.Min(maxWidth * 0.96f, MathF.Max(totalW * 0.54f, totalW - maxWidth * 0.94f))
            : maxWidth * 0.98f;

        var minSplit = Math.Max(1, maxFit / 3);
        var bestSplit = maxFit;
        var bestScore = float.NegativeInfinity;

        for (var k = minSplit; k <= maxFit; k++)
        {
            if (k >= normalized.Length)
            {
                break;
            }

            var leftChar = normalized[k - 1];
            var rightChar = normalized[k];

            // Never slice inside a UTF-16 surrogate pair (e.g. emoji or supplementary CJK).
            if (char.IsHighSurrogate(leftChar) && char.IsLowSurrogate(rightChar))
            {
                continue;
            }

            // Skip breaks right after spaces (prefer breaking AT the space boundary itself so trim is clean).
            var firstRaw = normalized[..k];
            var firstTrimmed = firstRaw.TrimEnd();
            var secondTrimmed = normalized[k..].TrimStart();
            if (firstTrimmed.Length == 0 || secondTrimmed.Length == 0)
            {
                continue;
            }

            var firstW = measureWidth(firstTrimmed);
            if (firstW > maxWidth + 0.5f)
            {
                continue;
            }

            var secondW = measureWidth(secondTrimmed);
            var score = 0f;

            // Strongly prefer breaks where BOTH rows fit without needing an ellipsis.
            if (secondW <= maxWidth + 0.5f)
            {
                score += 120f;
            }
            else
            {
                // When truncation is unavoidable, reward packing more content into row 1.
                score -= (secondW - maxWidth) / MathF.Max(1f, maxWidth) * 60f;
            }

            // Distance from ideal visual balance point.
            var balanceErr = MathF.Abs(firstW - targetFirstW) / MathF.Max(1f, maxWidth);
            score -= balanceErr * 48f;

            // Avoid tiny 1-2 character orphan lines on row 2.
            if (secondTrimmed.Length <= 2 && firstTrimmed.Length > 4)
            {
                score -= 28f;
            }

            // Kinsoku rules: never start row 2 with closing punctuation; never leave opening bracket at row 1 end.
            if (TrailingPunctuation.IndexOf(secondTrimmed[0]) >= 0)
            {
                score -= 70f;
            }

            if (OpeningBrackets.IndexOf(firstTrimmed[^1]) >= 0)
            {
                score -= 60f;
            }

            // Avoid slicing inside an ASCII word (e.g. "beaut-iful").
            if (IsAsciiWordChar(leftChar) && IsAsciiWordChar(rightChar))
            {
                score -= 55f;
            }

            // Reward natural clause/word breaks.
            if (ClausePunctuation.IndexOf(firstTrimmed[^1]) >= 0)
            {
                score += 26f;
            }
            else if (char.IsWhiteSpace(leftChar) || char.IsWhiteSpace(rightChar))
            {
                score += 18f;
            }
            else if (IsCjk(leftChar) != IsCjk(rightChar))
            {
                score += 6f;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestSplit = k;
            }
        }

        var line1 = normalized[..bestSplit].Trim();
        var line2 = normalized[bestSplit..].Trim();
        if (line1.Length == 0)
        {
            line1 = normalized[..maxFit].Trim();
            line2 = normalized[maxFit..].Trim();
        }

        var truncated = false;
        if (line2.Length > 0 && measureWidth(line2) > maxWidth + 0.5f)
        {
            line2 = EllipsizeToWidth(line2, maxWidth, measureWidth);
            truncated = true;
        }

        return new WrappedLyricLines(line1, line2, IsDualLine: line2.Length > 0, Truncated: truncated);
    }

    private static int FindMaxFitLength(string text, float maxWidth, Func<string, float> measureWidth)
    {
        var lo = 1;
        var hi = text.Length;
        var best = 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var probe = AdjustOutOfSurrogatePair(text, mid);
            if (probe <= 0)
            {
                probe = Math.Min(text.Length, 2);
            }

            if (measureWidth(text[..probe]) <= maxWidth + 0.5f)
            {
                best = probe;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return AdjustOutOfSurrogatePair(text, best) is > 0 and var safeBest
            ? safeBest
            : Math.Min(text.Length, char.IsHighSurrogate(text[0]) && text.Length >= 2 ? 2 : 1);
    }

    private static string EllipsizeToWidth(string text, float maxWidth, Func<string, float> measureWidth)
    {
        const string ellipsis = "…";
        var lo = 0;
        var hi = text.Length;
        var best = 0;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var probe = AdjustOutOfSurrogatePair(text, mid);
            var candidate = text[..probe].TrimEnd() + ellipsis;
            if (measureWidth(candidate) <= maxWidth + 0.5f)
            {
                best = probe;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (best <= 0)
        {
            return ellipsis;
        }

        // Avoid cutting in the middle of an ASCII word right before the ellipsis when a word boundary is nearby.
        var cut = AdjustOutOfSurrogatePair(text, best);
        if (cut <= 0)
        {
            return ellipsis;
        }

        if (cut < text.Length && IsAsciiWordChar(text[cut - 1]) && IsAsciiWordChar(text[cut]))
        {
            for (var i = cut - 1; i >= Math.Max(1, cut - 8); i--)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    cut = i;
                    break;
                }
            }
        }

        cut = AdjustOutOfSurrogatePair(text, cut);
        var trimmed = cut > 0 ? text[..cut].TrimEnd() : string.Empty;
        return trimmed.Length > 0 ? trimmed + ellipsis : ellipsis;
    }

    private static int AdjustOutOfSurrogatePair(string text, int index) =>
        index > 0 && index < text.Length && char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index])
            ? index - 1
            : index;

    private static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return text.Replace("\r", string.Empty).Replace("\n", " ").Trim();
    }

    private static bool IsAsciiWordChar(char c) =>
        c < 128 && (char.IsLetterOrDigit(c) || c == '\'' || c == '-');

    private static bool IsCjk(char c) =>
        c is >= '\u3000' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
}
