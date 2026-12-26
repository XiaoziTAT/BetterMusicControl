using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

/// <summary>
/// Embedded transparent Whale-chan chibi illustrations and animated deep-ocean
/// aquarium glassmorphism effects (live flowing waves, rising glowing bubbles,
/// underwater caustic shafts, and sine-wave tide progress bar) for the
/// "深海鲸语" (DeepSeek Whale-chan) player skin.
/// </summary>
internal sealed class DeepSeekSkinAssets
{
    public static readonly Vector4 FoamWhite = new(0.953f, 0.980f, 1.000f, 1f);      // #F3FAFF (Primary Ink)
    public static readonly Vector4 IceMist = new(0.608f, 0.788f, 0.945f, 1f);        // #9BC9F1 (Secondary Text)
    public static readonly Vector4 GlacierAqua = new(0.282f, 0.839f, 1.000f, 1f);    // #48D6FF (Primary Accent)
    public static readonly Vector4 SkyPulse = new(0.478f, 0.941f, 1.000f, 1f);       // #7AF0FF (Bioluminescent Cyan)
    public static readonly Vector4 DeepCobalt = new(0.055f, 0.125f, 0.278f, 1f);     // #0E2047 (Glass Base)
    public static readonly Vector4 OceanMid = new(0.098f, 0.220f, 0.455f, 1f);       // #193874 (Glass Mid)
    public static readonly Vector4 AbyssVinyl = new(0.045f, 0.102f, 0.235f, 1f);     // #0B1A3C (Vinyl Ring)
    public static readonly Vector4 CreamPearl = new(1.000f, 0.969f, 0.922f, 1f);     // #FFF7EB (Beret Accent)

    private readonly ISharedImmediateTexture chibiSitting;
    private readonly ISharedImmediateTexture chibiLounging;

    public DeepSeekSkinAssets(ITextureProvider textureProvider)
    {
        var assembly = typeof(DeepSeekSkinAssets).Assembly;
        chibiSitting = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.deepseek_chibi.png");
        chibiLounging = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.deepseek_lounge.png");
    }

    public bool TryDrawSittingChibi(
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

        var tex = chibiSitting.GetWrapOrDefault();
        if (tex is null || tex.Height <= 0)
        {
            return false;
        }

        var aspect = (float)tex.Width / tex.Height;
        DrawStickerQuad(draw, tex.Handle, center, height * aspect, height, alpha, flipHorizontal, tiltRadians);
        return true;
    }

    public bool TryDrawLoungingChibi(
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

        var tex = chibiLounging.GetWrapOrDefault();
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

        var shadowOffset = new Vector2(0f, MathF.Max(1.5f, height * 0.028f));
        var shadowCol = ImGui.GetColorU32(new Vector4(0.02f, 0.07f, 0.20f, 0.34f * alpha));
        draw.AddImageQuad(handle, p0 + shadowOffset, p1 + shadowOffset, p2 + shadowOffset, p3 + shadowOffset, uv0, uv1, uv2, uv3, shadowCol);

        var tint = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f)));
        draw.AddImageQuad(handle, p0, p1, p2, p3, uv0, uv1, uv2, uv3, tint);
    }

    /// <summary>
    /// Draws a translucent deep-sea aquarium glassmorphism capsule featuring:
    /// - Deep sapphire-ocean layered glass tint
    /// - Diagonal swaying underwater caustic light beams
    /// - Live animated dual-layer ocean waves along the bottom
    /// - Continuously rising luminous glass bubbles
    /// - Sleek icy-cyan frosted glass rim + modern corner accents
    /// </summary>
    public static void DrawOceanAquariumCard(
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

        // 1. Soft bioluminescent deep-ocean ambient glow behind the glass capsule
        if (bgOpacity > 0.06f && borderOpacity > 0.05f)
        {
            var glowAlpha = (0.16f + hoverEased * 0.08f) * Math.Clamp(bgOpacity, 0.25f, 1f) * borderOpacity;
            draw.AddRectFilled(
                pos - new Vector2(3.5f * scale, 2.5f * scale),
                end + new Vector2(3.5f * scale, 5.5f * scale),
                ImGui.GetColorU32(new Vector4(0.12f, 0.52f, 0.92f, glowAlpha)),
                radius + 4f * scale);
        }

        // 2. Deep sapphire-ocean translucent glass body
        if (bgOpacity > 0.004f)
        {
            var fillAlpha = Math.Clamp(bgOpacity, 0f, 1f);
            draw.AddRectFilled(pos, end, ImGui.GetColorU32(new Vector4(0.052f, 0.118f, 0.268f, fillAlpha)), radius);

            // Luminous lower ocean depth wash (subtle cyan-sapphire water scatter near bottom)
            var inset = 1.2f * scale;
            var lowerStart = pos.Y + size.Y * 0.42f;
            draw.AddRectFilled(
                new Vector2(pos.X + inset, lowerStart),
                new Vector2(end.X - inset, end.Y - inset),
                ImGui.GetColorU32(new Vector4(0.11f, 0.34f, 0.68f, 0.28f * fillAlpha)),
                MathF.Max(0f, radius - inset),
                ImDrawFlags.RoundCornersBottom);

            // Clipped interior ocean atmosphere: caustic light rays, dual animated waves, rising bubbles
            draw.PushClipRect(pos + new Vector2(1.5f * scale), end - new Vector2(1.5f * scale), true);
            try
            {
                // 2a. Gentle swaying underwater caustic light rays from top-left
                var rayAlphaBase = (0.048f + 0.020f * hoverEased) * fillAlpha;
                for (var r = 0; r < 3; r++)
                {
                    var sway = MathF.Sin(time * (0.55f + r * 0.17f) + r * 2.1f) * 16f * scale;
                    var topX = pos.X + size.X * (0.16f + r * 0.28f) + sway;
                    var rayW = (28f + r * 10f) * scale;
                    var slant = 42f * scale;
                    var colTop = ImGui.GetColorU32(new Vector4(0.58f, 0.92f, 1.00f, rayAlphaBase * (1f - r * 0.15f)));
                    draw.AddQuadFilled(
                        new Vector2(topX, pos.Y),
                        new Vector2(topX + rayW, pos.Y),
                        new Vector2(topX + rayW + slant, pos.Y + size.Y * 0.82f),
                        new Vector2(topX + slant * 0.85f, pos.Y + size.Y * 0.82f),
                        colTop);
                }

                // 2b. Dual-layer live undulating ocean wave bands along the bottom
                var waveSpeed = 1.15f + activity * 1.15f;
                var waveAmp = (3.0f + activity * 2.4f) * scale;
                var backBaseY = end.Y - MathF.Min(size.Y * 0.25f, (isPlaylist ? 38f : 30f) * scale);
                var frontBaseY = end.Y - MathF.Min(size.Y * 0.16f, (isPlaylist ? 24f : 19f) * scale);

                DrawWaveFillBand(
                    draw,
                    pos.X,
                    end.X,
                    end.Y,
                    backBaseY,
                    waveAmp * 0.95f,
                    freq: 0.017f / MathF.Max(0.5f, scale),
                    phase: time * waveSpeed * 0.85f,
                    fillColor: ImGui.GetColorU32(new Vector4(0.18f, 0.46f, 0.86f, 0.22f * fillAlpha)),
                    crestColor: ImGui.GetColorU32(new Vector4(0.55f, 0.86f, 1.00f, 0.20f * fillAlpha)),
                    crestThickness: 1.0f * scale);

                DrawWaveFillBand(
                    draw,
                    pos.X,
                    end.X,
                    end.Y,
                    frontBaseY,
                    waveAmp * 0.72f,
                    freq: 0.023f / MathF.Max(0.5f, scale),
                    phase: -time * waveSpeed * 1.15f + 1.8f,
                    fillColor: ImGui.GetColorU32(new Vector4(0.28f, 0.78f, 0.98f, 0.16f * fillAlpha)),
                    crestColor: ImGui.GetColorU32(new Vector4(0.75f, 0.96f, 1.00f, 0.34f * fillAlpha)),
                    crestThickness: 1.15f * scale);

                // 2c. Continuously rising translucent ocean bubbles
                var bubbleCount = isPlaylist ? 9 : 7;
                for (var i = 0; i < bubbleCount; i++)
                {
                    var seed = (i * 0.6180339887f) % 1f;
                    var speed = 0.09f + (i % 3) * 0.035f + activity * 0.04f;
                    var cycle = (time * speed + seed) % 1f;
                    var bx = pos.X + size.X * (0.09f + ((i * 0.173f + 0.08f) % 0.84f))
                        + MathF.Sin(time * (1.8f + i * 0.35f) + i * 1.7f) * 6.5f * scale;
                    var by = end.Y - cycle * (size.Y * 0.88f) - 4f * scale;
                    var fade = MathF.Sin(cycle * MathF.PI);
                    var br = (2.1f + (i % 3) * 1.35f) * scale;
                    DrawOceanBubble(draw, new Vector2(bx, by), br, fade * 0.52f * fillAlpha);
                }
            }
            finally
            {
                draw.PopClipRect();
            }

            // 2d. Top glossy glass water-surface refraction sheen
            var glossH = MathF.Min(size.Y * 0.24f, 22f * scale);
            draw.AddRectFilled(
                pos + new Vector2(2.5f * scale, 1.5f * scale),
                new Vector2(end.X - 2.5f * scale, pos.Y + glossH),
                ImGui.GetColorU32(new Vector4(0.76f, 0.94f, 1.00f, (0.11f + hoverEased * 0.05f) * fillAlpha)),
                MathF.Max(0f, radius - 2f * scale),
                ImDrawFlags.RoundCornersTop);
        }

        // 3. Sleek ocean-glass double bezel + modern glacier-cyan highlight arcs
        if (borderOpacity > 0.004f)
        {
            var shimmer = 0.5f + 0.5f * MathF.Sin(time * 2.0f);
            var rimCol = Vector4.Lerp(GlacierAqua, SkyPulse, shimmer * 0.45f);
            rimCol.W = (0.58f + hoverEased * 0.26f) * borderOpacity;

            draw.AddRect(
                pos + new Vector2(0.75f * scale),
                end - new Vector2(0.75f * scale),
                ImGui.GetColorU32(rimCol),
                radius,
                ImDrawFlags.None,
                1.65f * scale);

            // Inner delicate frosty glass depth line
            draw.AddRect(
                pos + new Vector2(2.6f * scale),
                end - new Vector2(2.6f * scale),
                ImGui.GetColorU32(new Vector4(0.86f, 0.97f, 1.00f, (0.14f + hoverEased * 0.08f) * borderOpacity)),
                MathF.Max(0f, radius - 2.2f * scale),
                ImDrawFlags.None,
                0.9f * scale);

            // Top specular icy highlight stroke
            var sheenInset = radius * 0.85f;
            draw.AddLine(
                new Vector2(pos.X + sheenInset, pos.Y + 1.3f * scale),
                new Vector2(end.X - sheenInset, pos.Y + 1.3f * scale),
                ImGui.GetColorU32(new Vector4(0.92f, 0.99f, 1.00f, (0.48f + hoverEased * 0.22f) * borderOpacity)),
                1.4f * scale);
        }
    }

    /// <summary>
    /// Draws a live animated sine-wave ocean tide progress bar with a luminous glass bubble tip!
    /// </summary>
    public static void DrawTideWaveBar(
        ImDrawListPtr draw,
        Vector2 start,
        float totalWidth,
        float progress,
        float thickness,
        float scale,
        float time,
        float activity,
        float alpha,
        bool drawBubbleTip,
        float bubbleRadius)
    {
        if (totalWidth <= 1f || alpha <= 0.005f)
        {
            return;
        }

        // Frosted underwater glass track channel
        var trackHalf = thickness * 0.5f;
        draw.AddRectFilled(
            new Vector2(start.X, start.Y - trackHalf),
            new Vector2(start.X + totalWidth, start.Y + trackHalf),
            ImGui.GetColorU32(new Vector4(0.46f, 0.84f, 1.00f, 0.18f * alpha)),
            thickness);

        var fillWidth = totalWidth * Math.Clamp(progress, 0f, 1f);
        if (fillWidth > 1.5f)
        {
            var amp = (0.55f + 1.25f * activity) * scale;
            var step = MathF.Max(2.5f * scale, 2.5f);
            var steps = Math.Clamp((int)MathF.Ceiling(fillWidth / step), 4, 140);
            var waveFreq = 0.22f / MathF.Max(0.5f, scale);
            var phase = time * (2.6f + activity * 2.8f);

            // Soft glowing aqua aura behind the wave line
            draw.PathClear();
            for (var i = 0; i <= steps; i++)
            {
                var t = (float)i / steps;
                var x = start.X + fillWidth * t;
                // Taper wave gently at the exact start and end points so endpoints stay anchored neatly
                var env = MathF.Sin(Math.Clamp(t * 5f, 0f, 1f) * MathF.PI * 0.5f)
                    * MathF.Sin(Math.Clamp((1f - t) * 5f, 0f, 1f) * MathF.PI * 0.5f);
                var y = start.Y + MathF.Sin((x - start.X) * waveFreq - phase) * amp * env;
                draw.PathLineTo(new Vector2(x, y));
            }

            draw.PathStroke(
                ImGui.GetColorU32(new Vector4(GlacierAqua.X, GlacierAqua.Y, GlacierAqua.Z, 0.28f * alpha)),
                ImDrawFlags.None,
                thickness + 3.4f * scale);

            // Crisp luminous core tide wave
            draw.PathClear();
            for (var i = 0; i <= steps; i++)
            {
                var t = (float)i / steps;
                var x = start.X + fillWidth * t;
                var env = MathF.Sin(Math.Clamp(t * 5f, 0f, 1f) * MathF.PI * 0.5f)
                    * MathF.Sin(Math.Clamp((1f - t) * 5f, 0f, 1f) * MathF.PI * 0.5f);
                var y = start.Y + MathF.Sin((x - start.X) * waveFreq - phase) * amp * env;
                draw.PathLineTo(new Vector2(x, y));
            }

            draw.PathStroke(
                ImGui.GetColorU32(new Vector4(SkyPulse.X, SkyPulse.Y, SkyPulse.Z, 0.96f * alpha)),
                ImDrawFlags.None,
                MathF.Max(2.2f * scale, thickness * 0.85f));
        }

        if (drawBubbleTip && bubbleRadius > 1f)
        {
            var tip = new Vector2(start.X + fillWidth, start.Y);
            draw.AddCircleFilled(tip, bubbleRadius * 1.42f, ImGui.GetColorU32(new Vector4(GlacierAqua.X, GlacierAqua.Y, GlacierAqua.Z, 0.28f * alpha)), 24);
            DrawOceanBubble(draw, tip, bubbleRadius, alpha, filledCore: true);
        }
    }

    /// <summary>
    /// Draws a frosted deep-sea glass pill tag ("DEEPSEEK") with a tiny wave-droplet emblem straddling the card rim.
    /// </summary>
    public static void DrawOceanBadgePill(
        ImDrawListPtr draw,
        Vector2 anchorCenter,
        float scale,
        float alpha,
        float time,
        bool playing,
        string label = "DEEPSEEK")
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

        // Soft cyan outer glow
        draw.AddRectFilled(min - new Vector2(1.5f * scale), max + new Vector2(1.5f * scale), ImGui.GetColorU32(new Vector4(0.32f, 0.82f, 1.00f, 0.34f * alpha)), rounding + 1.5f * scale);
        // Deep sapphire glass pill body
        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.065f, 0.165f, 0.375f, 0.95f * alpha)), rounding);
        // Crisp ice-aqua glass border
        draw.AddRect(min + new Vector2(0.5f * scale), max - new Vector2(0.5f * scale), ImGui.GetColorU32(new Vector4(0.54f, 0.90f, 1.00f, 0.88f * alpha)), rounding, ImDrawFlags.None, 1.1f * scale);

        // Mini glossy glowing bubble-droplet icon on left side of pill
        var pulse = playing ? (0.90f + 0.15f * MathF.Sin(time * 3.8f)) : 1f;
        var iconCenter = new Vector2(min.X + padX + iconZone * 0.32f, anchorCenter.Y);
        DrawOceanBubble(draw, iconCenter, 4.4f * scale * pulse, alpha, filledCore: true);

        var textPos = new Vector2(MathF.Round(min.X + padX + iconZone), MathF.Round(anchorCenter.Y - textSize.Y * 0.5f));
        draw.AddText(font, fontSize, textPos, ImGui.GetColorU32(new Vector4(FoamWhite.X, FoamWhite.Y, FoamWhite.Z, alpha)), label);
    }

    /// <summary>
    /// Draws rippling water rings & floating miniature bubbles around the spinning ocean vinyl orb.
    /// </summary>
    public static void DrawOceanVinylHalo(
        ImDrawListPtr draw,
        Vector2 center,
        float outerRadius,
        float scale,
        float strokeBoost,
        float time,
        float activity,
        float extraIntensity)
    {
        var segs = Math.Clamp((int)MathF.Ceiling(outerRadius * 2.4f), 72, 220);

        // Soft glowing ocean porthole outer bezel
        var bezelR = outerRadius + (3.2f + extraIntensity * 1.8f) * scale * strokeBoost;
        draw.AddCircle(
            center,
            bezelR,
            ImGui.GetColorU32(new Vector4(GlacierAqua.X, GlacierAqua.Y, GlacierAqua.Z, 0.50f + 0.22f * activity + 0.15f * extraIntensity)),
            segs,
            1.55f * scale * strokeBoost);

        // Expanding gentle water ripple pulse when playing
        if (activity > 0.02f)
        {
            var ripplePhase = (time * 0.55f) % 1f;
            var rippleR = bezelR + ripplePhase * 11f * scale * strokeBoost;
            var rippleAlpha = (1f - ripplePhase) * (1f - ripplePhase) * 0.42f * activity;
            draw.AddCircle(
                center,
                rippleR,
                ImGui.GetColorU32(new Vector4(SkyPulse.X, SkyPulse.Y, SkyPulse.Z, rippleAlpha)),
                segs,
                1.2f * scale * strokeBoost);
        }

        // 4 tiny floating glossy bubbles orbiting / rising softly around the orb
        for (var i = 0; i < 4; i++)
        {
            var angle = time * (0.35f + 0.30f * activity) + i * (MathF.Tau / 4f) + 0.6f;
            var dist = bezelR + (4.0f + MathF.Sin(time * 2.2f + i * 1.5f) * 2.0f) * scale * strokeBoost;
            var pt = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * dist;
            var br = (i % 2 == 0 ? 3.5f : 2.4f) * scale * MathF.Sqrt(MathF.Max(0.7f, strokeBoost));
            DrawOceanBubble(draw, pt, br, 0.85f, filledCore: false);
        }
    }

    public static void DrawOceanBubble(ImDrawListPtr draw, Vector2 center, float radius, float alpha, bool filledCore = false)
    {
        if (radius <= 0.6f || alpha <= 0.01f)
        {
            return;
        }

        var fillCol = filledCore
            ? new Vector4(0.52f, 0.90f, 1.00f, 0.88f * alpha)
            : new Vector4(0.62f, 0.93f, 1.00f, 0.22f * alpha);
        draw.AddCircleFilled(center, radius, ImGui.GetColorU32(fillCol), 20);
        draw.AddCircle(center, radius, ImGui.GetColorU32(new Vector4(0.88f, 0.98f, 1.00f, 0.88f * alpha)), 20, MathF.Max(0.8f, radius * 0.22f));

        // Crisp tiny upper-left specular reflection dot
        var glint = center + new Vector2(-radius * 0.34f, -radius * 0.34f);
        draw.AddCircleFilled(glint, MathF.Max(0.75f, radius * 0.24f), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.95f * alpha)), 10);
    }

    private static void DrawWaveFillBand(
        ImDrawListPtr draw,
        float left,
        float right,
        float bottom,
        float baseY,
        float amp,
        float freq,
        float phase,
        uint fillColor,
        uint crestColor,
        float crestThickness)
    {
        var width = right - left;
        if (width <= 4f || bottom <= baseY - amp)
        {
            return;
        }

        const int segments = 28;
        var dx = width / segments;

        // Fill as adjacent convex quads from wave crest down to bottom so concavity never artifacts
        var prevX = left;
        var prevY = baseY + MathF.Sin(phase) * amp;
        for (var i = 1; i <= segments; i++)
        {
            var curX = (i == segments) ? right : (left + i * dx);
            var curY = baseY + MathF.Sin((curX - left) * freq + phase) * amp;
            draw.AddQuadFilled(
                new Vector2(prevX, prevY),
                new Vector2(curX, curY),
                new Vector2(curX, bottom),
                new Vector2(prevX, bottom),
                fillColor);
            prevX = curX;
            prevY = curY;
        }

        // Luminous crest curve along top of wave
        draw.PathClear();
        for (var i = 0; i <= segments; i++)
        {
            var x = (i == segments) ? right : (left + i * dx);
            var y = baseY + MathF.Sin((x - left) * freq + phase) * amp;
            draw.PathLineTo(new Vector2(x, y));
        }

        draw.PathStroke(crestColor, ImDrawFlags.None, crestThickness);
    }
}
