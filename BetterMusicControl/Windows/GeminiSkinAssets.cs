using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

/// <summary>
/// Embedded transparent die-cut chibi stickers and bespoke vector ornaments
/// for the "星梦哈基米" (Gemini Starlight Anime) player skin.
/// Color palette is directly harmonized with the Starlight Nekomimi turnaround sheet.
/// </summary>
internal sealed class GeminiSkinAssets
{
    public static readonly Vector4 DeepIndigo = new(0.180f, 0.161f, 0.345f, 1f);     // #2E2958 (Primary Ink)
    public static readonly Vector4 DustyViolet = new(0.435f, 0.388f, 0.616f, 1f);    // #6F639D (Secondary Text)
    public static readonly Vector4 RoyalViolet = new(0.467f, 0.388f, 0.855f, 1f);    // #7763DA (Primary Accent)
    public static readonly Vector4 Periwinkle = new(0.510f, 0.569f, 0.980f, 1f);     // #8291FA (Periwinkle Blue)
    public static readonly Vector4 LilacPink = new(0.875f, 0.620f, 0.984f, 1f);      // #DF9EFB (Dreamy Lilac Pink)
    public static readonly Vector4 StarGold = new(0.918f, 0.741f, 0.431f, 1f);       // #EABD6E (Starlight Gold)
    public static readonly Vector4 PearlTop = new(0.980f, 0.973f, 1.000f, 1f);       // #FAF8FF
    public static readonly Vector4 PearlBottom = new(0.933f, 0.914f, 0.996f, 1f);    // #EEE9FE
    public static readonly Vector4 NavyVinyl = new(0.145f, 0.133f, 0.278f, 1f);      // #252247

    private readonly ISharedImmediateTexture chibiFull;
    private readonly ISharedImmediateTexture chibiPeek;

    public GeminiSkinAssets(ITextureProvider textureProvider)
    {
        var assembly = typeof(GeminiSkinAssets).Assembly;
        chibiFull = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.gemini_chibi.png");
        chibiPeek = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.gemini_peek.png");
    }

    public bool TryDrawChibiFull(
        ImDrawListPtr draw,
        Vector2 center,
        float height,
        float alpha,
        bool flipHorizontal = false,
        float tiltRadians = 0f)
    {
        if (alpha <= 0.005f || height <= 2f)
        {
            return false;
        }

        var tex = chibiFull.GetWrapOrDefault();
        if (tex is null || tex.Height <= 0)
        {
            return false;
        }

        var aspect = (float)tex.Width / tex.Height;
        var width = height * aspect;
        DrawStickerQuad(draw, tex.Handle, center, width, height, alpha, flipHorizontal, tiltRadians);
        return true;
    }

    public bool TryDrawChibiPeek(
        ImDrawListPtr draw,
        Vector2 bottomCenter,
        float width,
        float alpha,
        bool flipHorizontal = false,
        float tiltRadians = 0f)
    {
        if (alpha <= 0.005f || width <= 2f)
        {
            return false;
        }

        var tex = chibiPeek.GetWrapOrDefault();
        if (tex is null || tex.Width <= 0)
        {
            return false;
        }

        var aspect = (float)tex.Height / tex.Width;
        var height = width * aspect;
        var center = new Vector2(bottomCenter.X, bottomCenter.Y - height * 0.5f);
        DrawStickerQuad(draw, tex.Handle, center, width, height, alpha, flipHorizontal, tiltRadians);
        return true;
    }

    private static void DrawStickerQuad(
        ImDrawListPtr draw,
        ImTextureID handle,
        Vector2 center,
        float width,
        float height,
        float alpha,
        bool flipHorizontal,
        float tiltRadians)
    {
        var uv0 = flipHorizontal ? new Vector2(1f, 0f) : new Vector2(0f, 0f);
        var uv1 = flipHorizontal ? new Vector2(0f, 0f) : new Vector2(1f, 0f);
        var uv2 = flipHorizontal ? new Vector2(0f, 1f) : new Vector2(1f, 1f);
        var uv3 = flipHorizontal ? new Vector2(1f, 1f) : new Vector2(0f, 1f);

        var halfW = width * 0.5f;
        var halfH = height * 0.5f;
        var cos = MathF.Cos(tiltRadians);
        var sin = MathF.Sin(tiltRadians);
        var right = new Vector2(cos, sin) * halfW;
        var down = new Vector2(-sin, cos) * halfH;

        var p0 = center - right - down;
        var p1 = center + right - down;
        var p2 = center + right + down;
        var p3 = center - right + down;

        // Subtle cool-indigo soft drop shadow behind the die-cut sticker so it lifts off the card
        var shadowOffset = new Vector2(0f, MathF.Max(1.5f, height * 0.025f));
        var shadowCol = ColorPack.Rgba(0.14f, 0.11f, 0.30f, 0.26f * alpha);
        draw.AddImageQuad(handle, p0 + shadowOffset, p1 + shadowOffset, p2 + shadowOffset, p3 + shadowOffset, uv0, uv1, uv2, uv3, shadowCol);

        var tint = ColorPack.Rgba(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f));
        draw.AddImageQuad(handle, p0, p1, p2, p3, uv0, uv1, uv2, uv3, tint);
    }

    /// <summary>
    /// Draws the dreamy pearl-lavender crystal card surface with outer starlight glow,
    /// glossy top jelly sheen, iridescent border, delicate stitched inner trim, and twinkling stars.
    /// </summary>
    public static void DrawStarlightCardSurface(
        ImDrawListPtr draw,
        Vector2 pos,
        Vector2 size,
        float radius,
        float bgOpacity,
        float borderOpacity,
        float scale,
        float hoverEased,
        float time,
        bool isPlaylist = false)
    {
        var end = pos + size;

        // 1. Soft dreamy lavender-indigo outer ambient glow
        if (bgOpacity > 0.08f && borderOpacity > 0.05f)
        {
            var glowAlpha = (0.13f + hoverEased * 0.06f) * Math.Clamp(bgOpacity, 0.25f, 1f) * borderOpacity;
            draw.AddRectFilled(
                pos - new Vector2(3.5f * scale, 2.5f * scale),
                end + new Vector2(3.5f * scale, 5.0f * scale),
                ColorPack.Rgba(0.35f, 0.29f, 0.68f, glowAlpha),
                radius + 4f * scale);
        }

        // 2. Pearl-lavender crystal card fill (clipped multi-color soft diagonal gradient)
        if (bgOpacity > 0.004f)
        {
            var fillAlpha = Math.Clamp(bgOpacity, 0f, 1f);
            // Base rounded fill ensures clean rounded corners everywhere
            draw.AddRectFilled(pos, end, ColorPack.Rgba(0.962f, 0.949f, 0.998f, fillAlpha), radius);

            // Soft upper-left cool periwinkle mist & lower-right dreamy lilac-pink blush inside rounded rect
            var inset = 1.5f * scale;
            var midY = pos.Y + size.Y * 0.56f;
            var topMist = ColorPack.Rgba(0.84f, 0.88f, 1.00f, 0.22f * fillAlpha);
            var botBlush = ColorPack.Rgba(0.93f, 0.78f, 1.00f, 0.24f * fillAlpha);
            draw.AddRectFilled(
                new Vector2(pos.X + inset, pos.Y + inset),
                new Vector2(end.X - inset, midY),
                topMist,
                MathF.Max(0f, radius - inset),
                ImDrawFlags.RoundCornersTop);
            draw.AddRectFilled(
                new Vector2(pos.X + inset, midY - radius * 0.25f),
                new Vector2(end.X - inset, end.Y - inset),
                botBlush,
                MathF.Max(0f, radius - inset),
                ImDrawFlags.RoundCornersBottom);

            // Glossy acrylic top highlight band (gives that juicy Y2K crystal sheen)
            var glossH = MathF.Min(size.Y * 0.28f, (isPlaylist ? 28f : 26f) * scale);
            draw.AddRectFilled(
                pos + new Vector2(3f * scale, 2f * scale),
                new Vector2(end.X - 3f * scale, pos.Y + glossH),
                ColorPack.Rgba(1f, 1f, 1f, (0.48f + hoverEased * 0.14f) * fillAlpha),
                MathF.Max(0f, radius - 2.5f * scale),
                ImDrawFlags.RoundCornersTop);

            // Subtle translucent decorative star watermark inside card background
            if (fillAlpha > 0.25f)
            {
                var wmPos = new Vector2(end.X - (isPlaylist ? 44f : 72f) * scale, pos.Y + size.Y * (isPlaylist ? 0.16f : 0.34f));
                DrawFourPointStar(
                    draw,
                    wmPos,
                    (isPlaylist ? 14f : 17f) * scale,
                    ColorPack.Rgba(0.66f, 0.58f, 0.96f, 0.14f * fillAlpha),
                    null,
                    0f);
                DrawFourPointStar(
                    draw,
                    wmPos + new Vector2(-18f * scale, 13f * scale),
                    7.5f * scale,
                    ColorPack.Rgba(0.92f, 0.74f, 0.44f, 0.20f * fillAlpha),
                    null,
                    0f);
            }
        }

        // 3. Fashionable twin-layer border: iridescent periwinkle-violet rim + delicate stitched inner trim
        if (borderOpacity > 0.004f)
        {
            // Outer crisp white glossy lip (sticker-card polish)
            draw.AddRect(
                pos - new Vector2(0.8f * scale),
                end + new Vector2(0.8f * scale),
                ColorPack.Rgba(1f, 1f, 1f, 0.85f * borderOpacity),
                radius + 0.8f * scale,
                ImDrawFlags.None,
                1.6f * scale);

            // Main iridescent violet-periwinkle border
            var rimPulse = 0.5f + 0.5f * MathF.Sin(time * 1.8f);
            var rimColor = Vector4.Lerp(Periwinkle, RoyalViolet, 0.35f + 0.30f * rimPulse);
            rimColor.W = (0.86f + hoverEased * 0.12f) * borderOpacity;
            draw.AddRect(
                pos + new Vector2(0.8f * scale),
                end - new Vector2(0.8f * scale),
                ColorPack.Rgba(rimColor),
                MathF.Max(0f, radius - 0.8f * scale),
                ImDrawFlags.None,
                1.85f * scale);

            // Delicate inner stitched starlight frame (clean, airy craft detail)
            var stitchInset = 5.0f * scale;
            if (size.X > stitchInset * 4f && size.Y > stitchInset * 4f)
            {
                var stitchCol = ColorPack.Rgba(0.56f, 0.49f, 0.88f, (0.34f + hoverEased * 0.14f) * borderOpacity);
                DrawDashedRectEdges(
                    draw,
                    pos + new Vector2(stitchInset),
                    end - new Vector2(stitchInset),
                    MathF.Max(4f * scale, radius - stitchInset),
                    stitchCol,
                    dashLen: 10.5f * scale,
                    gapLen: 6.5f * scale,
                    thickness: 1.05f * scale);
            }

            // Tiny twinkling 4-pointed gold & lilac corner sparkles along the frame
            var twinkle1 = 0.65f + 0.35f * MathF.Sin(time * 3.1f);
            var twinkle2 = 0.65f + 0.35f * MathF.Sin(time * 2.5f + 1.9f);
            DrawFourPointStar(
                draw,
                new Vector2(pos.X + 8f * scale, end.Y - 7f * scale),
                (4.8f + twinkle1 * 1.6f) * scale,
                ColorPack.Rgba(StarGold, 0.92f * borderOpacity),
                ColorPack.Rgba(1f, 1f, 1f, 0.88f * borderOpacity),
                0.9f * scale);
            DrawFourPointStar(
                draw,
                new Vector2(pos.X + 18f * scale, end.Y - 3f * scale),
                (3.0f + twinkle2 * 1.0f) * scale,
                ColorPack.Rgba(LilacPink, 0.88f * borderOpacity),
                null,
                0f);
        }
    }

    private static readonly Dictionary<(string Label, float FontSize, float CurrentSize, nint FontPtr), Vector2> BadgeTextSizeCache = [];

    /// <summary>
    /// Draws a sleek Y2K starlight floating pill tag ("✦ GEMINI") straddling the top border of the card.
    /// </summary>
    public static void DrawTopBadgePill(
        ImDrawListPtr draw,
        Vector2 anchorCenter,
        float scale,
        float alpha,
        float time,
        bool playing,
        string label = "GEMINI")
    {
        if (alpha <= 0.01f)
        {
            return;
        }

        var font = ImGui.GetFont();
        var fontSize = MathF.Round(10.5f * scale);
        var currentSize = MathF.Max(1f, ImGui.GetFontSize());
        nint fontPtr;
        unsafe { fontPtr = (nint)font.Handle; }
        var cacheKey = (label, fontSize, currentSize, fontPtr);
        if (!BadgeTextSizeCache.TryGetValue(cacheKey, out var textSize))
        {
            if (BadgeTextSizeCache.Count > 32)
            {
                BadgeTextSizeCache.Clear();
            }

            textSize = ImGui.CalcTextSize(label) * (fontSize / currentSize);
            BadgeTextSizeCache[cacheKey] = textSize;
        }
        var starZone = 14f * scale;
        var padX = 8f * scale;
        var pillW = padX + starZone + textSize.X + padX;
        var pillH = MathF.Max(17f * scale, fontSize + 6f * scale);
        var min = new Vector2(MathF.Round(anchorCenter.X - pillW * 0.5f), MathF.Round(anchorCenter.Y - pillH * 0.5f));
        var max = min + new Vector2(pillW, pillH);
        var rounding = pillH * 0.5f;

        // Crisp white die-cut backing
        draw.AddRectFilled(min - new Vector2(1.6f * scale), max + new Vector2(1.6f * scale), ColorPack.Rgba(1f, 1f, 1f, 0.95f * alpha), rounding + 1.6f * scale);
        // Midnight-indigo starlight pill body
        draw.AddRectFilled(min, max, ColorPack.Rgba(0.22f, 0.19f, 0.44f, 0.96f * alpha), rounding);
        // Subtle iridescent violet top sheen
        draw.AddRect(min + new Vector2(0.5f * scale), max - new Vector2(0.5f * scale), ColorPack.Rgba(0.76f, 0.68f, 1.00f, 0.72f * alpha), rounding, ImDrawFlags.None, 1.0f * scale);

        // Twinkling gold-rimmed 4-pointed star icon inside the left side of the badge
        var starCenter = new Vector2(min.X + padX + starZone * 0.35f, anchorCenter.Y);
        var pulse = playing ? (0.88f + 0.18f * MathF.Sin(time * 4.2f)) : 1f;
        DrawFourPointStar(
            draw,
            starCenter,
            5.4f * scale * pulse,
            ColorPack.Rgba(0.78f, 0.84f, 1.00f, alpha),
            ColorPack.Rgba(StarGold, alpha),
            1.0f * scale);

        // Crisp pearl-white label text
        var textPos = new Vector2(MathF.Round(min.X + padX + starZone), MathF.Round(anchorCenter.Y - textSize.Y * 0.5f));
        draw.AddText(font, fontSize, textPos, ColorPack.Rgba(0.98f, 0.96f, 1.00f, alpha), label);
    }

    /// <summary>
    /// Draws a luminous 3-stop iridescent starlight horizontal pill bar (Periwinkle -> Royal Violet -> Lilac Pink)
    /// with an optional glowing 4-pointed star tip.
    /// </summary>
    public static void DrawStarlightGradientBar(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 max,
        float rounding,
        float alpha,
        bool drawTipStar = false,
        float starRadius = 0f)
    {
        var width = max.X - min.X;
        var height = max.Y - min.Y;
        if (width <= 0.5f || height <= 0.5f || alpha <= 0.005f)
        {
            return;
        }

        var r = MathF.Min(rounding, height * 0.5f);
        var cy = (min.Y + max.Y) * 0.5f;
        var leftCol = ColorPack.Rgba(Periwinkle, alpha);
        var midCol = ColorPack.Rgba(RoyalViolet, alpha);
        var rightCol = ColorPack.Rgba(LilacPink, alpha);

        if (width <= height)
        {
            draw.AddRectFilled(min, max, leftCol, r);
        }
        else
        {
            var bodyLeft = min.X + r;
            var bodyRight = max.X - r;
            var bodyMid = (bodyLeft + bodyRight) * 0.5f;
            draw.AddRectFilledMultiColor(new Vector2(bodyLeft, min.Y), new Vector2(bodyMid, max.Y), leftCol, midCol, midCol, leftCol);
            draw.AddRectFilledMultiColor(new Vector2(bodyMid, min.Y), new Vector2(bodyRight, max.Y), midCol, rightCol, rightCol, midCol);
            if (r > 0.5f)
            {
                draw.AddCircleFilled(new Vector2(bodyLeft, cy), r, leftCol, 10);
                draw.AddCircleFilled(new Vector2(bodyRight, cy), r, rightCol, 10);
            }
        }

        if (drawTipStar && starRadius > 1f)
        {
            var tipCenter = new Vector2(max.X, (min.Y + max.Y) * 0.5f);
            DrawFourPointStar(
                draw,
                tipCenter,
                starRadius * 1.35f,
                ColorPack.Rgba(StarGold, 0.35f * alpha),
                null,
                0f);
            DrawFourPointStar(
                draw,
                tipCenter,
                starRadius,
                ColorPack.Rgba(1f, 0.98f, 1f, alpha),
                ColorPack.Rgba(StarGold, alpha),
                MathF.Max(1.0f, starRadius * 0.22f));
        }
    }

    /// <summary>
    /// Draws a dreamy constellation halo + orbiting 4-pointed stars around the vinyl record.
    /// </summary>
    public static void DrawStarlightVinylHalo(
        ImDrawListPtr draw,
        Vector2 center,
        float outerRadius,
        float scale,
        float strokeBoost,
        float time,
        float activity,
        float extraIntensity)
    {
        var segs = Math.Clamp((int)MathF.Ceiling(outerRadius * 1.15f), 36, 84);
        var haloRadius = outerRadius + (3.2f + extraIntensity * 2.2f) * scale * strokeBoost;

        // Soft periwinkle-lilac luminous ring
        var ringAlpha = 0.42f + 0.20f * activity + 0.16f * extraIntensity;
        draw.AddCircle(
            center,
            haloRadius,
            ColorPack.Rgba(0.66f, 0.60f, 1.00f, ringAlpha),
            segs,
            1.45f * scale * strokeBoost);

        // Delicate gold outer accent arc
        var arcAngle = time * (0.45f + 0.55f * activity);
        draw.PathClear();
        draw.PathArcTo(center, haloRadius + 2.2f * scale * strokeBoost, arcAngle, arcAngle + 1.55f, 20);
        draw.PathStroke(ColorPack.Rgba(StarGold, 0.65f * (0.5f + 0.5f * activity)), ImDrawFlags.None, 1.25f * scale * strokeBoost);

        draw.PathClear();
        draw.PathArcTo(center, haloRadius + 2.2f * scale * strokeBoost, arcAngle + MathF.PI, arcAngle + MathF.PI + 1.35f, 20);
        draw.PathStroke(ColorPack.Rgba(LilacPink, 0.62f * (0.5f + 0.5f * activity)), ImDrawFlags.None, 1.25f * scale * strokeBoost);

        // 3 twinkling 4-pointed stars orbiting gently on the halo
        var starOrbit = haloRadius + 2.2f * scale * strokeBoost;
        for (var i = 0; i < 3; i++)
        {
            var a = arcAngle + i * (MathF.Tau / 3f) + 0.25f;
            var pt = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * starOrbit;
            var twinkle = 0.72f + 0.28f * MathF.Sin(time * 3.6f + i * 2.1f);
            var sr = (i == 0 ? 5.2f : 3.8f) * scale * MathF.Sqrt(MathF.Max(0.7f, strokeBoost)) * twinkle;
            var fill = i == 0 ? StarGold : (i == 1 ? LilacPink : Periwinkle);
            DrawFourPointStar(
                draw,
                pt,
                sr,
                ColorPack.Rgba(1f, 0.99f, 1f, 0.96f),
                ColorPack.Rgba(fill, 0.95f),
                1.0f * scale);
        }
    }

    /// <summary>
    /// Draws a sharp, elegant 4-pointed anime star (✦) with optional outer border stroke.
    /// </summary>
    public static void DrawFourPointStar(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        uint fillColor,
        uint? rimColor,
        float rimThickness,
        float rotation = 0f)
    {
        if (radius <= 0.6f)
        {
            return;
        }

        var inner = radius * 0.30f;
        var cos = MathF.Cos(rotation);
        var sin = MathF.Sin(rotation);
        Vector2 Rot(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos);

        // Render as 4 strictly convex kites (half the draw calls of 8 triangles with identical geometry)
        var top = Rot(0f, -radius);
        var tr = Rot(inner, -inner);
        var right = Rot(radius, 0f);
        var br = Rot(inner, inner);
        var bottom = Rot(0f, radius);
        var bl = Rot(-inner, inner);
        var left = Rot(-radius, 0f);
        var tl = Rot(-inner, -inner);

        draw.AddQuadFilled(center, tl, top, tr, fillColor);
        draw.AddQuadFilled(center, tr, right, br, fillColor);
        draw.AddQuadFilled(center, br, bottom, bl, fillColor);
        draw.AddQuadFilled(center, bl, left, tl, fillColor);

        if (rimColor.HasValue && rimThickness > 0.1f)
        {
            Span<Vector2> rimPts = stackalloc Vector2[8];
            rimPts[0] = top;
            rimPts[1] = tr;
            rimPts[2] = right;
            rimPts[3] = br;
            rimPts[4] = bottom;
            rimPts[5] = bl;
            rimPts[6] = left;
            rimPts[7] = tl;
            draw.AddPolyline(ref rimPts[0], rimPts.Length, rimColor.Value, ImDrawFlags.Closed, rimThickness);
        }
    }

    private static void DrawDashedRectEdges(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 max,
        float radius,
        uint color,
        float dashLen,
        float gapLen,
        float thickness)
    {
        var r = MathF.Min(radius, MathF.Min((max.X - min.X) * 0.45f, (max.Y - min.Y) * 0.45f));
        DrawDashedSegment(draw, new Vector2(min.X + r, min.Y), new Vector2(max.X - r, min.Y), color, dashLen, gapLen, thickness);
        DrawDashedSegment(draw, new Vector2(min.X + r, max.Y), new Vector2(max.X - r, max.Y), color, dashLen, gapLen, thickness);
        DrawDashedSegment(draw, new Vector2(min.X, min.Y + r), new Vector2(min.X, max.Y - r), color, dashLen, gapLen, thickness);
        DrawDashedSegment(draw, new Vector2(max.X, min.Y + r), new Vector2(max.X, max.Y - r), color, dashLen, gapLen, thickness);

        // Soft quarter-arcs in the 4 corners to frame the stitched border seamlessly
        if (r > 2f)
        {
            DrawCornerArc(draw, new Vector2(min.X + r, min.Y + r), r, MathF.PI, MathF.PI * 1.5f, color, thickness);
            DrawCornerArc(draw, new Vector2(max.X - r, min.Y + r), r, MathF.PI * 1.5f, MathF.Tau, color, thickness);
            DrawCornerArc(draw, new Vector2(max.X - r, max.Y - r), r, 0f, MathF.PI * 0.5f, color, thickness);
            DrawCornerArc(draw, new Vector2(min.X + r, max.Y - r), r, MathF.PI * 0.5f, MathF.PI, color, thickness);
        }
    }

    private static void DrawCornerArc(ImDrawListPtr draw, Vector2 center, float radius, float a0, float a1, uint color, float thickness)
    {
        draw.PathClear();
        draw.PathArcTo(center, radius, a0, a1, 6);
        draw.PathStroke(color, ImDrawFlags.None, thickness);
    }

    private static void DrawDashedSegment(
        ImDrawListPtr draw,
        Vector2 start,
        Vector2 end,
        uint color,
        float dashLen,
        float gapLen,
        float thickness)
    {
        var delta = end - start;
        var length = delta.Length();
        if (length <= 1f)
        {
            return;
        }

        var dir = delta / length;
        var step = dashLen + gapLen;
        for (var d = 0f; d < length; d += step)
        {
            var segEnd = MathF.Min(d + dashLen, length);
            draw.AddLine(start + dir * d, start + dir * segEnd, color, thickness);
        }
    }
}
