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

        // Precompute O(N) cumulative visual-width estimates calibrated to exact totalW
        // so candidate scoring executes in microseconds instead of 50-100 GDI+ MeasureString calls.
        var len = normalized.Length;
        Span<float> cumWeight = len <= 256 ? stackalloc float[len + 1] : new float[len + 1];
        cumWeight[0] = 0f;
        for (var i = 0; i < len; i++)
        {
            cumWeight[i + 1] = cumWeight[i] + EstimateCharWeight(normalized[i]);
        }

        var weightToPx = cumWeight[len] > 0.001f ? totalW / cumWeight[len] : 0f;

        // Track top-3 candidate split indices by fast heuristic score, then verify them
        // with exact measureWidth so final typographic decisions remain 100% accurate.
        int top0 = -1, top1 = -1, top2 = -1;
        float sc0 = float.NegativeInfinity, sc1 = float.NegativeInfinity, sc2 = float.NegativeInfinity;

        for (var k = minSplit; k <= maxFit; k++)
        {
            if (k >= len)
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

            var firstEnd = k;
            while (firstEnd > 0 && char.IsWhiteSpace(normalized[firstEnd - 1])) firstEnd--;
            var secondStart = k;
            while (secondStart < len && char.IsWhiteSpace(normalized[secondStart])) secondStart++;
            if (firstEnd == 0 || secondStart >= len)
            {
                continue;
            }

            var estFirstW = cumWeight[firstEnd] * weightToPx;
            if (estFirstW > maxWidth * 1.06f)
            {
                continue;
            }

            var estSecondW = (cumWeight[len] - cumWeight[secondStart]) * weightToPx;
            var score = ScoreSplit(
                normalized,
                firstEnd,
                secondStart,
                leftChar,
                rightChar,
                estFirstW,
                estSecondW,
                maxWidth,
                targetFirstW);

            if (score > sc0)
            {
                sc2 = sc1; top2 = top1;
                sc1 = sc0; top1 = top0;
                sc0 = score; top0 = k;
            }
            else if (score > sc1)
            {
                sc2 = sc1; top2 = top1;
                sc1 = score; top1 = k;
            }
            else if (score > sc2)
            {
                sc2 = score; top2 = k;
            }
        }

        Span<int> candidates = [top0, top1, top2, maxFit];
        for (var ci = 0; ci < candidates.Length; ci++)
        {
            var k = candidates[ci];
            if (k <= 0 || k >= len)
            {
                continue;
            }

            var duplicate = false;
            for (var prev = 0; prev < ci; prev++)
            {
                if (candidates[prev] == k)
                {
                    duplicate = true;
                    break;
                }
            }

            if (duplicate)
            {
                continue;
            }

            var firstTrimmed = normalized[..k].TrimEnd();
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
            var exactScore = ScoreSplit(
                normalized,
                firstTrimmed.Length,
                len - secondTrimmed.Length,
                normalized[k - 1],
                normalized[k],
                firstW,
                secondW,
                maxWidth,
                targetFirstW);
            if (exactScore > bestScore)
            {
                bestScore = exactScore;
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

    private static float ScoreSplit(
        string normalized,
        int firstLen,
        int secondStart,
        char leftChar,
        char rightChar,
        float firstW,
        float secondW,
        float maxWidth,
        float targetFirstW)
    {
        var score = 0f;
        if (secondW <= maxWidth + 0.5f)
        {
            score += 120f;
        }
        else
        {
            score -= (secondW - maxWidth) / MathF.Max(1f, maxWidth) * 60f;
        }

        var balanceErr = MathF.Abs(firstW - targetFirstW) / MathF.Max(1f, maxWidth);
        score -= balanceErr * 48f;

        var secondLen = normalized.Length - secondStart;
        if (secondLen <= 2 && firstLen > 4)
        {
            score -= 28f;
        }

        var firstLast = normalized[firstLen - 1];
        var secondFirst = normalized[secondStart];
        if (TrailingPunctuation.IndexOf(secondFirst) >= 0)
        {
            score -= 70f;
        }

        if (OpeningBrackets.IndexOf(firstLast) >= 0)
        {
            score -= 60f;
        }

        if (IsAsciiWordChar(leftChar) && IsAsciiWordChar(rightChar))
        {
            score -= 55f;
        }

        if (ClausePunctuation.IndexOf(firstLast) >= 0)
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

        return score;
    }

    private static float EstimateCharWeight(char c)
    {
        if (c > 0x024F) return 1.00f; // CJK / fullwidth / symbols
        if (char.IsWhiteSpace(c)) return 0.30f;
        if (c is 'i' or 'l' or 'I' or '!' or '.' or ',' or ':' or ';' or '\'' or '|') return 0.28f;
        if (c is 'm' or 'w' or 'M' or 'W') return 0.80f;
        if (char.IsUpper(c)) return 0.66f;
        return 0.54f;
    }

    private static bool IsAsciiWordChar(char c) =>
        c < 128 && (char.IsLetterOrDigit(c) || c == '\'' || c == '-');

    private static bool IsCjk(char c) =>
        c is >= '\u3000' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
}
