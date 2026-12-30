namespace BetterMusicControl.Core;

internal static class AdaptiveCurves
{
    public static double Safe(double x, double fallback, double min, double max) =>
        double.IsFinite(x) ? Math.Clamp(x, min, max) : fallback;

    public static double Smooth(double a, double b, double x)
    {
        double f = Math.Clamp((x - a) / (b - a), 0, 1);
        return f * f * (3 - 2 * f);
    }
}

// All dimensions in rendered pixels. InkHeightEm and MeanAdvanceEm are measured once using a
// representative sample in the selected face, independent of the currently playing track.
internal readonly record struct LayoutInput(double Width, double Height, double DpiScale,
    double DalamudScale, double InkHeightEm = .90, double MeanAdvanceEm = 1, double ReadingBias = 1);

internal readonly record struct Typography(double UiScale, double PrimaryPx, double SecondaryPx,
    double PlaylistPx, bool NeedsMoreHeight);

internal static class AdaptiveTypography
{
    private static double EnvironmentFactor(LayoutInput e)
    {
        var h = AdaptiveCurves.Safe(e.Height, 1080, 480, 8640) / 1080;
        var w = AdaptiveCurves.Safe(e.Width, 1920, 640, 15360) / 1920 * 1.15;
        // Smooth the transition between a short window and a narrow window.
        return Math.Clamp(.5 * (h + w - Math.Sqrt((h - w) * (h - w) + .0016)), .55, 3.0);
    }

    public static double WindowScale(LayoutInput e) =>
        Math.Clamp(Math.Pow(EnvironmentFactor(e), .46) *
            Math.Pow(AdaptiveCurves.Safe(e.DpiScale, 1, .75, 3), .14) *
            Math.Pow(AdaptiveCurves.Safe(e.DalamudScale, 1, .6, 3), .16), .8, 1.6);

    // Pass the actual lane and two-row budget AFTER ornaments, margins and row gap.
    // No per-song adjustment. Convert to logical pixels only at the font manager boundary.
    public static Typography Resolve(LayoutInput e, double lanePx, double rowsPx)
    {
        var scale = WindowScale(e);
        var lane = AdaptiveCurves.Safe(lanePx, 346 * scale, 1, 20000);
        var height = AdaptiveCurves.Safe(rowsPx, 70 * scale, 1, 5000);
        var eye = Math.Pow(EnvironmentFactor(e), .34) *
            Math.Pow(AdaptiveCurves.Safe(e.DpiScale, 1, .75, 3), .10) *
            Math.Pow(AdaptiveCurves.Safe(e.DalamudScale, 1, .6, 3), .17) *
            AdaptiveCurves.Safe(e.ReadingBias, 1, .85, 1.20);
        var face = Math.Clamp(.90 / AdaptiveCurves.Safe(e.InkHeightEm, .90, .45, 1.3), .9, 1.13);
        var size = 20 * eye * face;
        var chars = lane / (size * AdaptiveCurves.Safe(e.MeanAdvanceEm, 1, .4, 1.4));
        // A narrow lane may trim up to 8%. Long content belongs to the scroll planner.
        var desired = size * (.92 + .08 * AdaptiveCurves.Smooth(8, 15, chars));
        var minMain = Math.Max(15, 13 * scale);
        var minSub = Math.Max(11, 10 * scale);
        var main = Math.Clamp(desired, minMain, Math.Min(34, 36 * scale));
        var sub = Math.Clamp(.68 * desired, minSub, Math.Min(23, 24 * scale));
        var spare = Math.Max(0, height - minMain - minSub);
        var requested = main - minMain + sub - minSub;
        var fit = requested > 0 ? Math.Min(1, spare / requested) : 1;
        return new(scale, minMain + fit * (main - minMain), minSub + fit * (sub - minSub),
            Math.Clamp(.74 * size, Math.Max(12, 11 * scale), Math.Min(25, 26 * scale)),
            height < minMain + minSub);
    }
}

// One per discrete font size. Apply the final layout bounds again after rounding.
// Call only on input changes and during a pending stabilization window.
internal sealed class StablePixels
{
    private int current, candidate;
    private double since;
    public int Sample(double px, double nowSeconds)
    {
        px = AdaptiveCurves.Safe(px, current == 0 ? 20 : current, 1, 256);
        int next = (int)Math.Round(px);
        if (current == 0) return current = candidate = next;
        if (Math.Abs(px - current) <= .70)
        {
            candidate = current;
            return current;
        }
        if (candidate != next || nowSeconds < since)
        {
            candidate = next;
            since = nowSeconds;
        }
        if (nowSeconds - since >= .25) current = next;
        return current;
    }
}
