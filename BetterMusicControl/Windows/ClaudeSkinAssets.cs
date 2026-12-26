using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

/// <summary>
/// "Claude 大小姐的午后茶会" player skin.
/// Ivory porcelain card with lace hem, slowly turning Claude spark watermark,
/// drifting coral sparks and gold dust, coral→gold ribbon progress bar,
/// spark-corona vinyl halo and two embedded chibi stickers (tea-time sitting / reading on the roof).
/// </summary>
internal sealed class ClaudeSkinAssets
{
    public static readonly Vector4 Ivory = new(0.980f, 0.976f, 0.961f, 1f);       // #FAF9F5 card body
    public static readonly Vector4 Parchment = new(0.941f, 0.922f, 0.878f, 1f);   // #F0EBE0 lower wash
    public static readonly Vector4 Coral = new(0.910f, 0.502f, 0.227f, 1f);       // #E8803A hair orange (accent)
    public static readonly Vector4 Terracotta = new(0.784f, 0.376f, 0.165f, 1f);  // #C8602A burnt orange sash
    public static readonly Vector4 Peach = new(0.961f, 0.725f, 0.541f, 1f);       // #F5B98A soft petal
    public static readonly Vector4 Gold = new(0.831f, 0.647f, 0.306f, 1f);        // #D4A54E tassel / button gold
    public static readonly Vector4 Onyx = new(0.118f, 0.102f, 0.094f, 1f);        // #1E1A18 cravat / ribbon black
    public static readonly Vector4 Cocoa = new(0.169f, 0.129f, 0.110f, 1f);       // #2B211C primary ink
    public static readonly Vector4 Mocha = new(0.541f, 0.455f, 0.400f, 1f);       // #8A7466 secondary ink
    public static readonly Vector4 CocoaVinyl = new(0.110f, 0.090f, 0.082f, 1f);  // #1C1715 vinyl body

    // Pixel size of the embedded stickers (used by layout code to reserve overflow room).
    public const float SittingAspect = ClaudeSittingWidth / ClaudeSittingHeight;
    public const float LoungeAspect = ClaudeLoungeHeight / ClaudeLoungeWidth;
    private const float ClaudeSittingWidth = 294f;
    private const float ClaudeSittingHeight = 480f;
    private const float ClaudeLoungeWidth = 480f;
    private const float ClaudeLoungeHeight = 347f;

    private static readonly float[] SparkRayLengths = [1.00f, 0.80f, 0.94f, 0.76f, 0.98f, 0.84f, 0.90f, 0.78f, 0.96f, 0.82f];

    private readonly ISharedImmediateTexture chibiSitting;
    private readonly ISharedImmediateTexture chibiLounging;

    public ClaudeSkinAssets(ITextureProvider textureProvider)
    {
        var assembly = typeof(ClaudeSkinAssets).Assembly;
        chibiSitting = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.claude_chibi.png");
        chibiLounging = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.claude_lounge.png");
    }

    public bool TryDrawSittingChibi(ImDrawListPtr draw, Vector2 center, float height, float alpha, bool flipHorizontal = false, float tiltRadians = 0f)
    {
        if (alpha <= 0.005f || height <= 2f)
        {
            return false;
        }

        var tex = chibiSitting.GetWrapOrDefault();
        if (tex is null || tex.Height <= 0)
        {
            return false;
        }

        var aspect = (float)tex.Width / tex.Height;
        DrawStickerQuad(draw, tex.Handle, center, height * aspect, height, alpha, flipHorizontal, tiltRadians);
        return true;
    }

    public bool TryDrawLoungingChibi(ImDrawListPtr draw, Vector2 bottomCenter, float width, float alpha, bool flipHorizontal = false, float tiltRadians = 0f)
    {
        if (alpha <= 0.005f || width <= 2f)
        {
            return false;
        }

        var tex = chibiLounging.GetWrapOrDefault();
        if (tex is null || tex.Width <= 0)
        {
            return false;
        }

        var height = width * ((float)tex.Height / tex.Width);
        var center = new Vector2(bottomCenter.X, bottomCenter.Y - height * 0.5f);
        DrawStickerQuad(draw, tex.Handle, center, width, height, alpha, flipHorizontal, tiltRadians);
        return true;
    }

    private static void DrawStickerQuad(ImDrawListPtr draw, ImTextureID handle, Vector2 center, float width, float height, float alpha, bool flipHorizontal, float tiltRadians)
    {
        var uv0 = flipHorizontal ? new Vector2(1f, 0f) : new Vector2(0f, 0f);
        var uv1 = flipHorizontal ? new Vector2(0f, 0f) : new Vector2(1f, 0f);
        var uv2 = flipHorizontal ? new Vector2(0f, 1f) : new Vector2(1f, 1f);
        var uv3 = flipHorizontal ? new Vector2(1f, 1f) : new Vector2(0f, 1f);

        var cos = MathF.Cos(tiltRadians);
        var sin = MathF.Sin(tiltRadians);
        var right = new Vector2(cos, sin) * (width * 0.5f);
        var down = new Vector2(-sin, cos) * (height * 0.5f);
        var p0 = center - right - down;
        var p1 = center + right - down;
        var p2 = center + right + down;
        var p3 = center - right + down;

        // Warm cocoa drop shadow keeps the sticker readable on bright game scenes.
        var shadowOffset = new Vector2(0f, MathF.Max(1.5f, height * 0.026f));
        draw.AddImageQuad(handle, p0 + shadowOffset, p1 + shadowOffset, p2 + shadowOffset, p3 + shadowOffset, uv0, uv1, uv2, uv3,
            ImGui.GetColorU32(new Vector4(0.24f, 0.12f, 0.07f, 0.26f * alpha)));
        draw.AddImageQuad(handle, p0, p1, p2, p3, uv0, uv1, uv2, uv3,
            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f))));
    }

    /// <summary>
    /// Draws the Claude emblem as her chrysanthemum hair ornament: ten slightly uneven pointed
    /// petals (the Claude spark silhouette) around a round core. Pass <paramref name="coreColor"/>
    /// to give it the gold jewel center seen on the character sheet.
    /// </summary>
    public static void DrawSpark(ImDrawListPtr draw, Vector2 center, float radius, float rotation, uint color, float thicknessRatio = 0.21f, uint? coreColor = null)
    {
        if (radius <= 0.8f)
        {
            return;
        }

        var halfW = MathF.Max(0.6f, radius * thicknessRatio * 0.75f);
        var rays = SparkRayLengths.Length;
        for (var i = 0; i < rays; i++)
        {
            var angle = rotation + i * (MathF.Tau / rays);
            var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var perp = new Vector2(-dir.Y, dir.X);
            var len = radius * SparkRayLengths[i];
            var mid = center + dir * (len * 0.46f);
            draw.AddQuadFilled(center + dir * (radius * 0.08f), mid + perp * halfW, center + dir * len, mid - perp * halfW, color);
        }

        var coreR = MathF.Max(1f, radius * 0.26f);
        draw.AddCircleFilled(center, coreR, color, 16);
        if (coreColor is { } core && radius >= 3f)
        {
            draw.AddCircleFilled(center, coreR * 0.78f, core, 16);
        }
    }

    /// <summary>
    /// Ivory porcelain tea-party card: coral halo, parchment wash, rotating spark watermark,
    /// drifting sparks / gold dust, lace hem, gloss, coral + gold double bezel and corner ornaments.
    /// </summary>
    public static void DrawTeaPartyCard(
        ImDrawListPtr draw,
        Vector2 pos,
        Vector2 size,
        float radius,
        float bgOpacity,
        float borderOpacity,
        float scale,
        float hoverEased,
        float time,
        float activity,
        bool isPlaylist = false)
    {
        var end = pos + size;

        // 1. Soft warm coral glow
        if (bgOpacity > 0.06f && borderOpacity > 0.05f)
        {
            var glowAlpha = (0.10f + hoverEased * 0.06f + activity * 0.03f) * Math.Clamp(bgOpacity, 0.25f, 1f) * borderOpacity;
            draw.AddRectFilled(
                pos - new Vector2(3f * scale, 2f * scale),
                end + new Vector2(3f * scale, 5f * scale),
                ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, glowAlpha)),
                radius + 4f * scale);
        }

        if (bgOpacity > 0.004f)
        {
            var fill = Math.Clamp(bgOpacity, 0f, 1f);
            draw.AddRectFilled(pos, end, ImGui.GetColorU32(new Vector4(Ivory.X, Ivory.Y, Ivory.Z, fill)), radius);

            var inset = 1.2f * scale;
            draw.AddRectFilled(
                new Vector2(pos.X + inset, pos.Y + size.Y * 0.46f),
                end - new Vector2(inset),
                ImGui.GetColorU32(new Vector4(Parchment.X, Parchment.Y, Parchment.Z, 0.75f * fill)),
                MathF.Max(0f, radius - inset),
                ImDrawFlags.RoundCornersBottom);

            draw.PushClipRect(pos + new Vector2(1.5f * scale), end - new Vector2(1.5f * scale), true);
            try
            {
                // 1a. Huge slowly turning Claude spark watermark (bottom-right, breathes with the music)
                var wmRadius = MathF.Min(size.Y * (isPlaylist ? 0.34f : 0.78f), 120f * scale);
                var wmCenter = isPlaylist
                    ? new Vector2(end.X - wmRadius * 0.55f, end.Y - wmRadius * 0.55f)
                    : new Vector2(end.X - wmRadius * 0.62f, end.Y - wmRadius * 0.30f);
                var breathe = 1f + 0.035f * MathF.Sin(time * 2.2f) * activity;
                DrawSpark(draw, wmCenter, wmRadius * breathe, time * 0.06f,
                    ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, (0.055f + hoverEased * 0.015f) * fill)), 0.17f);

                // 1b. Drifting coral sparks + gold dust floating up like tea steam
                var count = isPlaylist ? 9 : 7;
                for (var i = 0; i < count; i++)
                {
                    var seed = (i * 0.6180339887f) % 1f;
                    var speed = 0.045f + (i % 3) * 0.018f + activity * 0.03f;
                    var cycle = (time * speed + seed) % 1f;
                    var x = pos.X + size.X * (0.07f + ((i * 0.197f + 0.05f) % 0.86f))
                        + MathF.Sin(time * (0.9f + i * 0.23f) + i * 1.9f) * 7f * scale;
                    var y = end.Y - cycle * size.Y * 0.95f;
                    var fade = MathF.Sin(cycle * MathF.PI) * fill;
                    if (i % 2 == 0)
                    {
                        DrawSpark(draw, new Vector2(x, y), (2.6f + (i % 3) * 0.9f) * scale, time * 0.8f + i,
                            ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, 0.30f * fade)), 0.26f);
                    }
                    else
                    {
                        draw.AddCircleFilled(new Vector2(x, y), (1.1f + (i % 3) * 0.45f) * scale,
                            ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, 0.45f * fade)), 10);
                    }
                }

                // 1c. Scalloped lace hem along the bottom edge
                DrawLaceHem(draw, pos.X, end.X, end.Y, scale, fill);
            }
            finally
            {
                draw.PopClipRect();
            }

            // 1d. Porcelain gloss on top
            var glossH = MathF.Min(size.Y * 0.22f, 20f * scale);
            draw.AddRectFilled(
                pos + new Vector2(2.5f * scale, 1.5f * scale),
                new Vector2(end.X - 2.5f * scale, pos.Y + glossH),
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (0.42f + hoverEased * 0.12f) * fill)),
                MathF.Max(0f, radius - 2f * scale),
                ImDrawFlags.RoundCornersTop);
        }

        // 2. Coral outer bezel + thin gold inner line + corner ornaments
        if (borderOpacity > 0.004f)
        {
            var shimmer = 0.5f + 0.5f * MathF.Sin(time * 1.6f);
            var rim = Vector4.Lerp(Coral, Peach, shimmer * 0.35f);
            rim.W = (0.62f + hoverEased * 0.24f) * borderOpacity;
            draw.AddRect(pos + new Vector2(0.75f * scale), end - new Vector2(0.75f * scale), ImGui.GetColorU32(rim), radius, ImDrawFlags.None, 1.6f * scale);

            draw.AddRect(
                pos + new Vector2(3.2f * scale),
                end - new Vector2(3.2f * scale),
                ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, (0.30f + hoverEased * 0.14f) * borderOpacity)),
                MathF.Max(0f, radius - 2.8f * scale),
                ImDrawFlags.None,
                0.9f * scale);

            var o = MathF.Max(radius * 0.42f, 7f * scale);
            // Black satin cravat ribbon tails hanging from the top edge (character's signature black accent)
            DrawRibbonTails(draw, new Vector2(pos.X + MathF.Max(radius * 1.6f, 30f * scale), pos.Y + 1f * scale), scale, borderOpacity, time);
            var ornCol = ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, 0.70f * borderOpacity));
            DrawDiamond(draw, new Vector2(pos.X + o, pos.Y + o), 2.6f * scale, ornCol);
            DrawDiamond(draw, new Vector2(end.X - o, end.Y - o), 2.6f * scale, ornCol);
            DrawDiamond(draw, new Vector2(end.X - o, pos.Y + o), 2.0f * scale, ornCol);
            DrawDiamond(draw, new Vector2(pos.X + o, end.Y - o), 2.0f * scale, ornCol);
        }
    }

    private static void DrawRibbonTails(ImDrawListPtr draw, Vector2 knot, float scale, float alpha, float time)
    {
        var sway = MathF.Sin(time * 1.3f) * 0.8f * scale;
        var onyx = ImGui.GetColorU32(new Vector4(Onyx.X, Onyx.Y, Onyx.Z, 0.92f * alpha));
        var gold = ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, 0.90f * alpha));
        var w = 3.2f * scale;
        var l = 12f * scale;
        // left tail
        draw.AddQuadFilled(knot + new Vector2(-1f * scale, 0f), knot + new Vector2(-1f * scale - w, 0f),
            knot + new Vector2(-4.5f * scale - w + sway, l), knot + new Vector2(-3f * scale + sway, l - 2.4f * scale), onyx);
        // right tail
        draw.AddQuadFilled(knot + new Vector2(1f * scale, 0f), knot + new Vector2(1f * scale + w, 0f),
            knot + new Vector2(4.5f * scale + w + sway, l - 1.5f * scale), knot + new Vector2(3f * scale + sway, l - 3.8f * scale), onyx);
        // bow loops
        draw.AddTriangleFilled(knot, knot + new Vector2(-7f * scale, -3.4f * scale), knot + new Vector2(-7f * scale, 3.4f * scale), onyx);
        draw.AddTriangleFilled(knot, knot + new Vector2(7f * scale, -3.4f * scale), knot + new Vector2(7f * scale, 3.4f * scale), onyx);
        draw.AddCircleFilled(knot, 2.0f * scale, gold, 10);
    }

    private static void DrawDiamond(ImDrawListPtr draw, Vector2 c, float r, uint color)
    {
        draw.AddQuadFilled(c + new Vector2(0f, -r * 1.35f), c + new Vector2(r, 0f), c + new Vector2(0f, r * 1.35f), c + new Vector2(-r, 0f), color);
    }

    private static void DrawLaceHem(ImDrawListPtr draw, float left, float right, float bottom, float scale, float alpha)
    {
        var r = 4.2f * scale;
        var step = r * 2f;
        var col = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.78f * alpha));
        var edge = ImGui.GetColorU32(new Vector4(Peach.X, Peach.Y, Peach.Z, 0.42f * alpha));
        var hole = ImGui.GetColorU32(new Vector4(Peach.X, Peach.Y, Peach.Z, 0.30f * alpha));
        for (var x = left + r; x < right + r; x += step)
        {
            var c = new Vector2(x, bottom + r * 0.15f);
            draw.AddCircleFilled(c, r, col, 14);
            draw.AddCircle(c, r, edge, 14, 0.8f * scale);
            draw.AddCircleFilled(new Vector2(x, bottom - r * 0.45f), 0.8f * scale, hole, 6);
        }
    }

    /// <summary>
    /// Coral → peach → gold satin ribbon bar with a travelling sheen and optional spinning spark tip.
    /// </summary>
    public static void DrawRibbonBar(ImDrawListPtr draw, Vector2 min, Vector2 max, float thickness, float alpha, float time, bool drawTipSpark = false, float sparkRadius = 0f)
    {
        var width = max.X - min.X;
        if (width <= 0.5f || alpha <= 0.005f)
        {
            return;
        }

        var r = thickness * 0.5f;
        var cy = (min.Y + max.Y) * 0.5f;
        var left = new Vector4(Terracotta.X, Terracotta.Y, Terracotta.Z, alpha);
        var rightCol = Vector4.Lerp(Coral, Gold, Math.Clamp(width / 260f, 0.15f, 0.75f));
        rightCol.W = alpha;
        var lc = ImGui.GetColorU32(left);
        var rc = ImGui.GetColorU32(rightCol);

        if (width <= thickness)
        {
            draw.AddCircleFilled(new Vector2(min.X + width * 0.5f, cy), MathF.Max(r, width * 0.5f), lc, 12);
        }
        else
        {
            draw.AddRectFilledMultiColor(new Vector2(min.X + r, min.Y), new Vector2(max.X - r, max.Y), lc, rc, rc, lc);
            draw.AddCircleFilled(new Vector2(min.X + r, cy), r, lc, 12);
            draw.AddCircleFilled(new Vector2(max.X - r, cy), r, rc, 12);

            // Travelling satin sheen
            var sheenLen = MathF.Min(width * 0.4f, 26f + thickness * 2f);
            var phase = (time * 0.35f) % 1f;
            var sx = min.X + phase * (width + sheenLen) - sheenLen;
            var s0 = MathF.Max(min.X + r, sx);
            var s1 = MathF.Min(max.X - r, sx + sheenLen);
            if (s1 > s0 + 1f)
            {
                var mid = (s0 + s1) * 0.5f;
                var clear = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0f));
                var bright = ImGui.GetColorU32(new Vector4(1f, 0.97f, 0.90f, 0.45f * alpha));
                draw.AddRectFilledMultiColor(new Vector2(s0, min.Y), new Vector2(mid, max.Y), clear, bright, bright, clear);
                draw.AddRectFilledMultiColor(new Vector2(mid, min.Y), new Vector2(s1, max.Y), bright, clear, clear, bright);
            }
        }

        if (drawTipSpark && sparkRadius > 1f)
        {
            var tip = new Vector2(max.X, cy);
            draw.AddCircleFilled(tip, sparkRadius * 1.25f, ImGui.GetColorU32(new Vector4(Peach.X, Peach.Y, Peach.Z, 0.35f * alpha)), 20);
            DrawSpark(draw, tip, sparkRadius, time * 1.1f, ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, alpha)), 0.30f, ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, alpha)));
        }
    }

    /// <summary>
    /// Ivory pill badge with coral rim, spinning spark icon and terracotta label (e.g. "CLAUDE").
    /// </summary>
    public static void DrawBadgePill(ImDrawListPtr draw, Vector2 anchorCenter, float scale, float alpha, float time, bool playing, string label = "CLAUDE")
    {
        if (alpha <= 0.01f)
        {
            return;
        }

        var font = ImGui.GetFont();
        var fontSize = MathF.Round(10.0f * scale);
        var textScale = fontSize / MathF.Max(1f, ImGui.GetFontSize());
        var textSize = ImGui.CalcTextSize(label) * textScale;
        var iconZone = 14f * scale;
        var padX = 8f * scale;
        var pillW = padX + iconZone + textSize.X + padX;
        var pillH = MathF.Max(17f * scale, fontSize + 6f * scale);
        var min = new Vector2(MathF.Round(anchorCenter.X - pillW * 0.5f), MathF.Round(anchorCenter.Y - pillH * 0.5f));
        var max = min + new Vector2(pillW, pillH);
        var rounding = pillH * 0.5f;

        // Black satin pill with gold piping, like her cravat
        draw.AddRectFilled(min - new Vector2(1.5f * scale), max + new Vector2(1.5f * scale), ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, 0.30f * alpha)), rounding + 1.5f * scale);
        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(Onyx.X, Onyx.Y, Onyx.Z, 0.96f * alpha)), rounding);
        draw.AddRect(min + new Vector2(0.5f * scale), max - new Vector2(0.5f * scale), ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, 0.92f * alpha)), rounding, ImDrawFlags.None, 1.1f * scale);

        var spin = playing ? time * 0.9f : 0f;
        var iconCenter = new Vector2(min.X + padX + iconZone * 0.32f, anchorCenter.Y);
        DrawSpark(draw, iconCenter, 5.6f * scale, spin, ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, alpha)), 0.30f, ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, alpha)));

        var textPos = new Vector2(MathF.Round(min.X + padX + iconZone), MathF.Round(anchorCenter.Y - textSize.Y * 0.5f));
        draw.AddText(font, fontSize, textPos, ImGui.GetColorU32(new Vector4(Ivory.X, Ivory.Y, Ivory.Z, alpha)), label);
    }

    /// <summary>
    /// Gold bezel + rotating spark corona of rays around the vinyl, with three orbiting tiny sparks.
    /// </summary>
    public static void DrawVinylHalo(ImDrawListPtr draw, Vector2 center, float outerRadius, float scale, float strokeBoost, float time, float activity, float extraIntensity)
    {
        var segs = Math.Clamp((int)MathF.Ceiling(outerRadius * 2.4f), 72, 220);
        var bezelR = outerRadius + (3.0f + extraIntensity * 1.6f) * scale * strokeBoost;
        draw.AddCircle(center, bezelR, ImGui.GetColorU32(new Vector4(Gold.X, Gold.Y, Gold.Z, 0.55f + 0.20f * activity + 0.15f * extraIntensity)), segs, 1.4f * scale * strokeBoost);

        // Corona: 20 short rounded rays that slowly rotate and pulse with playback
        const int rays = 20;
        var rot = time * 0.25f;
        var rayCol = ImGui.GetColorU32(new Vector4(Coral.X, Coral.Y, Coral.Z, 0.30f + 0.40f * activity + 0.15f * extraIntensity));
        var rayThick = 1.5f * scale * strokeBoost;
        for (var i = 0; i < rays; i++)
        {
            var a = rot + i * (MathF.Tau / rays);
            var pulse = 0.5f + 0.5f * MathF.Sin(time * 3.2f + i * 1.3f);
            var len = (2.2f + (i % 2 == 0 ? 2.4f : 1.0f) + pulse * 2.2f * activity) * scale * strokeBoost;
            var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
            var p0 = center + dir * (bezelR + 2.2f * scale * strokeBoost);
            var p1 = p0 + dir * len;
            draw.AddLine(p0, p1, rayCol, rayThick);
            draw.AddCircleFilled(p1, rayThick * 0.5f, rayCol, 6);
        }

        for (var i = 0; i < 3; i++)
        {
            var a = -time * (0.30f + 0.25f * activity) + i * (MathF.Tau / 3f) + 0.4f;
            var dist = bezelR + (9.5f + MathF.Sin(time * 1.8f + i * 2f) * 1.6f) * scale * strokeBoost;
            var pt = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * dist;
            var sr = (i == 0 ? 3.6f : 2.6f) * scale * MathF.Sqrt(MathF.Max(0.7f, strokeBoost));
            DrawSpark(draw, pt, sr, time * 1.4f + i, ImGui.GetColorU32(new Vector4(i == 1 ? Gold.X : Coral.X, i == 1 ? Gold.Y : Coral.Y, i == 1 ? Gold.Z : Coral.Z, 0.85f)), 0.26f);
        }
    }
}
