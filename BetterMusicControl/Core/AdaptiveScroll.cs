using System.Globalization;

namespace BetterMusicControl.Core;

internal readonly record struct Phrase(int Start, int Length, double UntilSeconds);
internal readonly record struct LineFrame(int Start, int Length, double OffsetPx);

internal sealed record ScrollPlan(int Length, double Duration, double Distance, double Lead,
    double Motion, double Ramp, double Peak, double SpeedLimit, Phrase[] Pages, bool Limited)
{
    // Input is the smoothed playback position minus this line's time stamp.
    // Pause, seeking within the same line, and a delayed first draw all use this same function.
    public LineFrame At(double mediaElapsed)
    {
        var t = AdaptiveCurves.Safe(mediaElapsed, 0, 0, Duration);
        if (Pages.Length != 0)
        {
            foreach (var page in Pages)
                if (t < page.UntilSeconds) return new(page.Start, page.Length, 0);
            return new(Pages[^1].Start, Pages[^1].Length, 0);
        }
        if (t <= Lead || Distance == 0) return new(0, Length, 0);
        var x = t - Lead;
        if (x >= Motion) return new(0, Length, Distance);
        // Integral of smoothstep velocity. Acceleration is zero at both ends of both ramps.
        double Integral(double seconds)
        {
            var u = seconds / Ramp;
            return Peak * Ramp * u * u * u * (1 - .5 * u);
        }
        var px = x < Ramp ? Integral(x)
            : x <= Motion - Ramp ? Peak * (x - .5 * Ramp)
            : Distance - Integral(Motion - x);
        return new(0, Length, Math.Clamp(px, 0, Distance));
    }
}

internal static class AdaptiveScroll
{
    // The caller measures a text span in the same font as the renderer. Build once per line
    // and stable layout, keyed by playback sequence, line index and actual renderer metrics.
    public static ScrollPlan Plan(string text, Func<int, int, double> measure, double lanePx,
        double fontPx, double lineSeconds, double preference = 32, double recentSeconds = 0)
    {
        var lane = AdaptiveCurves.Safe(lanePx, 300, 1, 20000);
        var em = AdaptiveCurves.Safe(fontPx, 20, 6, 256);
        var full = AdaptiveCurves.Safe(measure(0, text.Length), 0, 0, 1000000);
        var d = Math.Max(0, full - lane);
        var speed = AdaptiveCurves.Safe(preference, 32, 10, 100) / 32;
        var typical = AdaptiveCurves.Safe(recentSeconds, 0, 0, 60);
        var estimate = Math.Clamp(.8 + full / (em * 4.8), 1.5, 12);
        var duration = double.IsFinite(lineSeconds) && lineSeconds > 0
            ? lineSeconds : typical > 0 ? .65 * estimate + .35 * typical : estimate;
        var limit = em * 6.8 * Math.Pow(speed, .22);
        if (d <= .5)
            return new(text.Length, duration, 0, 0, 0, 0, 0, limit, [], false);

        // A cruise at v, including two symmetric ramps, covers v * (motion - ramp).
        static double Travel(double cruiseTime) =>
            cruiseTime + Math.Min(.24, cruiseTime * .11 / .89);
        var shortest = Travel(d / limit);
        if (shortest > duration * .88)
        {
            var pages = Divide(text, lane, measure, duration, out var limited);
            return new(text.Length, duration, d, 0, 0, 0, 0, limit, pages, limited);
        }

        var preferred = Travel(d / (em * 1.6 * Math.Pow(speed, .62)));
        var share = Math.Clamp(.70 - .15 * Math.Log(speed), .56, .83);
        var target = Math.Clamp(preferred, Math.Min(.75, .5 * duration), share * duration);
        var motion = Math.Max(shortest, target);
        var lead = Math.Min(1.35, (duration - motion) * .46);
        var ramp = Math.Min(.24, motion * .11);
        var peak = d / (motion - ramp);
        return new(text.Length, duration, d, lead, motion, ramp, peak, limit, [], false);
    }

    // Keep the single row. Prefer punctuation or spaces, then whole grapheme clusters.
    // Called only if a smooth continuous traversal would exceed the peak speed budget.
    private static Phrase[] Divide(string text, double lane, Func<int, int, double> measure,
        double seconds, out bool limited)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        int Boundary(int n) => n == starts.Length ? text.Length : starts[n];
        List<Phrase> pages = [];
        double weight = 0;
        limited = false;
        for (int i = 0; i < starts.Length;)
        {
            int a = starts[i], low = i, high = Math.Min(i + 8, starts.Length);
            double Width(int end) => measure(a, Boundary(end) - a);
            // Probe near the current page, never bisect the entire remaining song on every page.
            while (high < starts.Length && Width(high) <= lane)
            {
                low = high;
                high = Math.Min(starts.Length, high + (high - i));
            }
            while (low < high)
            {
                int mid = low + (high - low + 1) / 2;
                if (Width(mid) <= lane) low = mid;
                else high = mid - 1;
            }
            if (low == i) { limited = true; low++; }
            var end = low;
            if (low < starts.Length)
            {
                var min = i + (int)Math.Ceiling((low - i) * .58);
                for (int j = low; j >= min; --j)
                {
                    var ch = text[Boundary(j) - 1];
                    if (char.IsWhiteSpace(ch) || "，。！？、,.!?".Contains(ch))
                    {
                        end = j;
                        break;
                    }
                }
            }
            weight += .4 + Math.Clamp(Width(end) / lane, 0, 1);
            pages.Add(new(a, Boundary(end) - a, weight));
            i = end;
        }
        double last = 0;
        for (int i = 0; i < pages.Count; ++i)
        {
            double until = seconds * (pages[i].UntilSeconds / weight);
            if (until - last < .65) limited = true;
            pages[i] = pages[i] with { UntilSeconds = until };
            last = until;
        }
        return pages.ToArray();
    }
}
