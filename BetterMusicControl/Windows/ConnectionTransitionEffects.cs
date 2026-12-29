using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BetterMusicControl.Windows;

/// <summary>
/// Art-directed, theme-matched "Connection Awakening" transition choreography
/// played at native refresh rate (60/120/144+ FPS) when the overlay wakes from
/// standby ("未检测到媒体会话") into an active music session.
/// </summary>
internal static class ConnectionTransitionEffects
{
    public const float DurationSeconds = 1.08f;

    public static bool UsesIrisSpinReveal(OverlayThemeStyle theme) =>
        theme == OverlayThemeStyle.NetEaseRed;

    /// <summary>
    /// Draws a theme-matched light sweep / tide surge across the card surface
    /// during the awakening beat (clipped cleanly to the card bounds).
    /// </summary>
    public static void DrawCardAwakeningSweep(
        ImDrawListPtr draw,
        OverlayThemeStyle theme,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float scale,
        float t,
        Vector4 accentColor,
        Vector4 surfaceTint,
        bool isDark)
    {
        if (t <= 0.01f || t >= 0.99f || cardSize.X <= 10f || cardSize.Y <= 10f)
        {
            return;
        }

        // TransparentLyric stays ultra-clean and weightless with no card backdrop sweep.
        if (theme == OverlayThemeStyle.TransparentLyric)
        {
            return;
        }

        var sweepRaw = SubProgress(t, 0.24f, 0.88f);
        if (sweepRaw <= 0.001f || sweepRaw >= 0.999f)
        {
            return;
        }

        var sweepEased = EaseOutQuart(sweepRaw);
        var env = MathF.Sin(sweepRaw * MathF.PI);
        var end = cardPos + cardSize;

        draw.PushClipRect(cardPos + new Vector2(1.5f * scale), end - new Vector2(1.5f * scale), true);
        try
        {
            switch (theme)
            {
                case OverlayThemeStyle.GeminiAnime:
                {
                    // Dreamy diagonal iridescent starlight ribbon (Periwinkle -> Lilac -> Gold)
                    var bandW = 92f * scale;
                    var slant = 38f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(GeminiSkinAssets.Periwinkle.X, GeminiSkinAssets.Periwinkle.Y, GeminiSkinAssets.Periwinkle.Z, 0.26f * env),
                        new Vector4(GeminiSkinAssets.LilacPink.X, GeminiSkinAssets.LilacPink.Y, GeminiSkinAssets.LilacPink.Z, 0.30f * env),
                        new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.16f * env));
                    break;
                }

                case OverlayThemeStyle.DeepSeekWhale:
                {
                    // Bioluminescent underwater caustic curtain + gentle rising tide crest
                    var bandW = 104f * scale;
                    var slant = 46f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(DeepSeekSkinAssets.GlacierAqua.X, DeepSeekSkinAssets.GlacierAqua.Y, DeepSeekSkinAssets.GlacierAqua.Z, 0.22f * env),
                        new Vector4(DeepSeekSkinAssets.SkyPulse.X, DeepSeekSkinAssets.SkyPulse.Y, DeepSeekSkinAssets.SkyPulse.Z, 0.30f * env),
                        new Vector4(DeepSeekSkinAssets.FoamWhite.X, DeepSeekSkinAssets.FoamWhite.Y, DeepSeekSkinAssets.FoamWhite.Z, 0.14f * env));

                    // Luminous surging ocean wave line cresting up from bottom
                    var surgeY = end.Y - (14f + 26f * env) * scale;
                    const int segs = 28;
                    draw.PathClear();
                    for (var i = 0; i <= segs; i++)
                    {
                        var u = (float)i / segs;
                        var px = cardPos.X + cardSize.X * u;
                        var py = surgeY + MathF.Sin(u * 10f - t * 9f) * 4.5f * scale * env;
                        draw.PathLineTo(new Vector2(px, py));
                    }

                    draw.PathStroke(
                        ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.SkyPulse.X, DeepSeekSkinAssets.SkyPulse.Y, DeepSeekSkinAssets.SkyPulse.Z, 0.42f * env)),
                        ImDrawFlags.None,
                        1.8f * scale);
                    break;
                }

                case OverlayThemeStyle.ClaudeOjousama:
                {
                    // Warm champagne-gold & peach satin page-turn sheen sweeping across ivory porcelain
                    var bandW = 96f * scale;
                    var slant = 34f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(ClaudeSkinAssets.Peach.X, ClaudeSkinAssets.Peach.Y, ClaudeSkinAssets.Peach.Z, 0.20f * env),
                        new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.34f * env),
                        new Vector4(1f, 0.98f, 0.92f, 0.28f * env));
                    break;
                }

                case OverlayThemeStyle.GptDragon:
                {
                    // "Silver Dragon Wing Unfurl & Arcane Sweep": luminous forged-silver dragon-wing
                    // energy blades surging across the obsidian crystal, trailed by a razor-bright
                    // moonlight refraction flash and faint silver rune arc.
                    var mirrored = vinylCenter.X > cardPos.X + cardSize.X * 0.5f;
                    var arcStart = mirrored ? MathF.PI - 0.72f : -0.72f;
                    var arcEnd = mirrored ? MathF.PI + 0.72f : 0.72f;
                    var wingReach = cardSize.X * (0.22f + 0.90f * sweepEased);
                    var silverBlade = ImGui.GetColorU32(new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.56f * env));
                    var astralBlade = ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.42f * env));

                    for (var w = 0; w < 2; w++)
                    {
                        var rArc = wingReach * (1f - w * 0.20f);
                        draw.PathClear();
                        draw.PathArcTo(vinylCenter, rArc, arcStart, arcEnd, 36);
                        draw.PathStroke(w == 0 ? silverBlade : astralBlade, ImDrawFlags.None, (w == 0 ? 2.4f : 1.3f) * scale);
                    }

                    var bandW = 86f * scale;
                    var slant = 32f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.18f * env),
                        new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.34f * env),
                        new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.22f * env));
                    break;
                }

                case OverlayThemeStyle.Jokebear:
                {
                    // Cheerful sketchbook pastel-pink, butter-yellow & mint marker sweep
                    var bandW = 92f * scale;
                    var slant = 30f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(JokebearSkinAssets.PastelPink.X, JokebearSkinAssets.PastelPink.Y, JokebearSkinAssets.PastelPink.Z, 0.28f * env),
                        new Vector4(JokebearSkinAssets.ButterYellow.X, JokebearSkinAssets.ButterYellow.Y, JokebearSkinAssets.ButterYellow.Z, 0.32f * env),
                        new Vector4(JokebearSkinAssets.MintBody.X, JokebearSkinAssets.MintBody.Y, JokebearSkinAssets.MintBody.Z, 0.26f * env));
                    break;
                }

                case OverlayThemeStyle.NetEaseRed:
                {
                    // Sharp crimson laser scanline sweeping horizontally outward from the vinyl record
                    var mirrored = vinylCenter.X > cardPos.X + cardSize.X * 0.5f;
                    var trailW = 68f * scale;
                    var clear = ImGui.GetColorU32(new Vector4(0.92f, 0.18f, 0.22f, 0f));
                    var crimson = ImGui.GetColorU32(new Vector4(0.96f, 0.24f, 0.26f, 0.34f * env));
                    var beamCol = ImGui.GetColorU32(new Vector4(1f, 0.72f, 0.72f, 0.55f * env));
                    if (mirrored)
                    {
                        var x = vinylCenter.X - (vinylCenter.X - cardPos.X + 40f * scale) * sweepEased;
                        var leftX = MathF.Max(cardPos.X, x);
                        var rightX = MathF.Min(end.X, x + trailW);
                        if (rightX > leftX + 1f)
                        {
                            draw.AddRectFilledMultiColor(
                                new Vector2(leftX, cardPos.Y),
                                new Vector2(rightX, end.Y),
                                crimson, clear, clear, crimson);
                            draw.AddLine(
                                new Vector2(leftX, cardPos.Y + 4f * scale),
                                new Vector2(leftX, end.Y - 4f * scale),
                                beamCol,
                                1.6f * scale);
                        }
                    }
                    else
                    {
                        var x = vinylCenter.X + (end.X - vinylCenter.X + 40f * scale) * sweepEased;
                        var leftX = MathF.Max(cardPos.X, x - trailW);
                        var rightX = MathF.Min(end.X, x);
                        if (rightX > leftX + 1f)
                        {
                            draw.AddRectFilledMultiColor(
                                new Vector2(leftX, cardPos.Y),
                                new Vector2(rightX, end.Y),
                                clear, crimson, crimson, clear);
                            draw.AddLine(
                                new Vector2(rightX, cardPos.Y + 4f * scale),
                                new Vector2(rightX, end.Y - 4f * scale),
                                beamCol,
                                1.6f * scale);
                        }
                    }

                    break;
                }

                case OverlayThemeStyle.Light:
                {
                    // Apple frosted glass specular refraction wipe — crisp, airy, ultra-subtle
                    var bandW = 78f * scale;
                    var slant = 30f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(1f, 1f, 1f, 0.08f * env),
                        new Vector4(1f, 1f, 1f, 0.44f * env),
                        new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.12f * env));
                    break;
                }

                case OverlayThemeStyle.Dark:
                {
                    // Midnight radial ignition bloom + delicate neon horizon scan
                    var glowR = cardSize.X * (0.35f + 0.55f * sweepEased);
                    var tint = surfaceTint.W > 0.1f ? surfaceTint : accentColor;
                    draw.AddCircleFilled(
                        vinylCenter,
                        glowR,
                        ImGui.GetColorU32(new Vector4(tint.X, tint.Y, tint.Z, 0.11f * env)),
                        48);
                    var bandW = 64f * scale;
                    var slant = 28f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.06f * env),
                        new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.22f * env),
                        new Vector4(1f, 1f, 1f, 0.16f * env));
                    break;
                }

                default: // Custom
                {
                    var bandW = 82f * scale;
                    var slant = 32f * scale;
                    var x = cardPos.X - bandW - slant + (cardSize.X + bandW * 2f + slant * 2f) * sweepEased;
                    var midAlpha = isDark ? 0.24f : 0.20f;
                    DrawDiagonalRibbon(draw, x, cardPos.Y, end.Y, bandW, slant,
                        new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.08f * env),
                        new Vector4(accentColor.X, accentColor.Y, accentColor.Z, midAlpha * env),
                        new Vector4(1f, 1f, 1f, 0.18f * env));
                    break;
                }
            }
        }
        finally
        {
            draw.PopClipRect();
        }
    }

    /// <summary>
    /// Draws bespoke theme particles, ripples, coronas, and acoustic rings radiating
    /// from the vinyl record at the moment of awakening (t = 0.26 -> 1.00).
    /// </summary>
    public static void DrawVinylAwakeningBurst(
        ImDrawListPtr draw,
        OverlayThemeStyle theme,
        Vector2 vinylCenter,
        float vinylRadius,
        float scale,
        float t,
        Vector4 accentColor)
    {
        var burstRaw = SubProgress(t, 0.26f, 0.98f);
        if (burstRaw <= 0.001f || burstRaw >= 0.999f)
        {
            return;
        }

        var burstEased = EaseOutCubic(burstRaw);
        var fadeOut = 1f - SmoothStep(SubProgress(burstRaw, 0.28f, 1.0f));
        var popIn = SmoothStep(SubProgress(burstRaw, 0.0f, 0.18f));
        var alpha = popIn * fadeOut;
        if (alpha <= 0.005f)
        {
            return;
        }

        switch (theme)
        {
            case OverlayThemeStyle.GeminiAnime:
            {
                // Twin iridescent starlight halo rings + 10 spiraling 4-pointed anime stars
                var r1 = vinylRadius * (0.98f + 0.62f * burstEased);
                var r2 = vinylRadius * (0.95f + 0.92f * EaseOutQuart(burstRaw));
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(GeminiSkinAssets.LilacPink.X, GeminiSkinAssets.LilacPink.Y, GeminiSkinAssets.LilacPink.Z, 0.62f * alpha)), 64, 1.8f * scale);
                draw.AddCircle(vinylCenter, r2, ImGui.GetColorU32(new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.48f * alpha)), 64, 1.2f * scale);

                const int starCount = 10;
                for (var i = 0; i < starCount; i++)
                {
                    var baseAng = i * (MathF.Tau / starCount) - 0.35f + burstEased * 0.42f;
                    var distFactor = (i % 2 == 0) ? 1.0f : 0.72f;
                    var dist = vinylRadius * (0.68f + (0.62f + 0.45f * distFactor) * burstEased);
                    var pt = vinylCenter + new Vector2(MathF.Cos(baseAng), MathF.Sin(baseAng)) * dist;
                    var sizeMul = (i % 3 == 0) ? 1.25f : ((i % 3 == 1) ? 0.92f : 0.68f);
                    var sr = (5.4f * sizeMul * scale) * (0.4f + 0.6f * popIn) * (0.55f + 0.45f * fadeOut);
                    var col = i % 3 == 0 ? GeminiSkinAssets.StarGold : (i % 3 == 1 ? GeminiSkinAssets.LilacPink : GeminiSkinAssets.Periwinkle);
                    GeminiSkinAssets.DrawFourPointStar(
                        draw,
                        pt,
                        sr,
                        ImGui.GetColorU32(new Vector4(1f, 0.99f, 1f, 0.95f * alpha)),
                        ImGui.GetColorU32(new Vector4(col.X, col.Y, col.Z, 0.92f * alpha)),
                        0.95f * scale,
                        rotation: burstEased * 0.8f + i * 0.4f);
                }

                break;
            }

            case OverlayThemeStyle.DeepSeekWhale:
            {
                // Twin bioluminescent water ripple rings + 12 buoyant glass ocean bubbles
                var r1 = vinylRadius * (1.00f + 0.68f * burstEased);
                var r2 = vinylRadius * (0.96f + 1.08f * EaseOutQuart(burstRaw));
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.SkyPulse.X, DeepSeekSkinAssets.SkyPulse.Y, DeepSeekSkinAssets.SkyPulse.Z, 0.66f * alpha)), 64, 1.9f * scale);
                draw.AddCircle(vinylCenter, r2, ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.GlacierAqua.X, DeepSeekSkinAssets.GlacierAqua.Y, DeepSeekSkinAssets.GlacierAqua.Z, 0.40f * alpha)), 64, 1.25f * scale);

                const int bubbles = 12;
                for (var i = 0; i < bubbles; i++)
                {
                    var ang = i * (MathF.Tau / bubbles) + 0.22f;
                    var spread = vinylRadius * (0.76f + (0.42f + (i % 3) * 0.24f) * burstEased);
                    var buoyancy = -burstEased * (14f + (i % 4) * 5f) * scale;
                    var wobble = MathF.Sin(burstRaw * 8f + i * 1.6f) * 3.2f * scale;
                    var pt = vinylCenter + new Vector2(MathF.Cos(ang) * spread + wobble, MathF.Sin(ang) * spread + buoyancy);
                    var br = (2.4f + (i % 3) * 1.45f) * scale * (0.65f + 0.35f * fadeOut);
                    DeepSeekSkinAssets.DrawOceanBubble(draw, pt, br, 0.92f * alpha, filledCore: i % 3 == 0);
                }

                break;
            }

            case OverlayThemeStyle.ClaudeOjousama:
            {
                // Expanding spinning Claude spark corona + champagne gold dust & coral miniature sparks
                var r1 = vinylRadius * (1.02f + 0.56f * burstEased);
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.70f * alpha)), 64, 1.6f * scale);

                const int rays = 16;
                var rot = burstEased * 0.55f;
                for (var i = 0; i < rays; i++)
                {
                    var a = rot + i * (MathF.Tau / rays);
                    var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    var p0 = vinylCenter + dir * (r1 + 1.5f * scale);
                    var len = ((i % 2 == 0) ? 9.5f : 5.5f) * scale * alpha;
                    var col = i % 2 == 0 ? ClaudeSkinAssets.Coral : ClaudeSkinAssets.Gold;
                    draw.AddLine(p0, p0 + dir * len, ImGui.GetColorU32(new Vector4(col.X, col.Y, col.Z, 0.80f * alpha)), 1.6f * scale);
                }

                const int particles = 12;
                for (var i = 0; i < particles; i++)
                {
                    var a = i * (MathF.Tau / particles) - burstEased * 0.35f;
                    var dist = vinylRadius * (0.78f + (0.48f + (i % 3) * 0.25f) * burstEased);
                    var driftY = -burstEased * 8f * scale;
                    var pt = vinylCenter + new Vector2(MathF.Cos(a) * dist, MathF.Sin(a) * dist + driftY);
                    if (i % 2 == 0)
                    {
                        ClaudeSkinAssets.DrawSpark(
                            draw,
                            pt,
                            (3.8f + (i % 3) * 0.9f) * scale * (0.55f + 0.45f * fadeOut),
                            burstEased * 2.2f + i,
                            ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Coral.X, ClaudeSkinAssets.Coral.Y, ClaudeSkinAssets.Coral.Z, 0.88f * alpha)),
                            0.28f,
                            ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.90f * alpha)));
                    }
                    else
                    {
                        draw.AddCircleFilled(
                            pt,
                            (1.6f + (i % 3) * 0.6f) * scale,
                            ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.92f * alpha)),
                            12);
                    }
                }

                break;
            }

            case OverlayThemeStyle.GptDragon:
            {
                // Silver Arcane Magic-Circle Awakening: expanding forged-silver rune rings +
                // inscribed counter-rotating hexagram + radiating 6-petal silver sigils & 4-point silver stars.
                var r1 = vinylRadius * (1.02f + 0.62f * burstEased);
                var r2 = vinylRadius * (0.98f + 1.00f * EaseOutQuart(burstRaw));
                GptSkinAssets.DrawArcaneMagicCircle(draw, vinylCenter, r1, t * 2.4f, scale, 0.72f * alpha);
                draw.AddCircle(
                    vinylCenter,
                    r2,
                    ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.48f * alpha)),
                    64,
                    1.2f * scale);

                var orbRx = vinylRadius * (1.16f + 0.70f * burstEased);
                var orbRy = vinylRadius * (0.42f + 0.24f * burstEased);
                GptSkinAssets.DrawTiltedOrbit(
                    draw,
                    vinylCenter,
                    orbRx,
                    orbRy,
                    -0.42f + burstEased * 0.22f,
                    ImGui.GetColorU32(new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.80f * alpha)),
                    1.45f * scale,
                    48);
                GptSkinAssets.DrawTiltedOrbit(
                    draw,
                    vinylCenter,
                    orbRx * 0.94f,
                    orbRy * 0.88f,
                    0.42f - burstEased * 0.22f,
                    ImGui.GetColorU32(new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.60f * alpha)),
                    1.15f * scale,
                    48);

                const int motes = 12;
                for (var i = 0; i < motes; i++)
                {
                    var ang = i * (MathF.Tau / motes) + burstEased * 0.36f;
                    var dist = vinylRadius * (0.82f + (0.52f + (i % 3) * 0.25f) * burstEased);
                    var pt = vinylCenter + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * dist;
                    if (i % 4 == 0)
                    {
                        GptSkinAssets.DrawOpenAiKnot(
                            draw,
                            pt,
                            (4.4f * scale) * (0.55f + 0.45f * fadeOut),
                            burstEased * 1.8f + i,
                            ImGui.GetColorU32(new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.90f * alpha)),
                            MathF.Max(0.85f, 0.9f * scale),
                            ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.92f * alpha)));
                    }
                    else
                    {
                        GptSkinAssets.DrawFourPointSilverStar(
                            draw,
                            pt,
                            (4.0f + (i % 3) * 0.9f) * scale * (0.55f + 0.45f * fadeOut),
                            ImGui.GetColorU32(new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.94f * alpha)),
                            ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.45f * alpha)),
                            burstEased * 1.4f + i);
                    }
                }

                break;
            }

            case OverlayThemeStyle.Jokebear:
            {
                // Cute hand-drawn popping comic ink ring + bursting pastel hearts & yellow sparkles!
                var r1 = vinylRadius * (1.00f + 0.56f * burstEased);
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.58f * alpha)), 48, 1.9f * scale);
                const int hearts = 8;
                for (var i = 0; i < hearts; i++)
                {
                    var ang = i * (MathF.Tau / hearts) + burstEased * 0.32f;
                    var dist = vinylRadius * (0.88f + (0.48f + (i % 2) * 0.22f) * burstEased);
                    var pt = vinylCenter + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * dist;
                    var sz = (4.2f * scale) * (0.55f + 0.45f * fadeOut);
                    if (i % 2 == 0)
                    {
                        JokebearSkinAssets.DrawDoodleHeart(
                            draw,
                            pt,
                            sz,
                            ImGui.GetColorU32(new Vector4(JokebearSkinAssets.PastelPink.X, JokebearSkinAssets.PastelPink.Y, JokebearSkinAssets.PastelPink.Z, 0.95f * alpha)),
                            ImGui.GetColorU32(new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.88f * alpha)),
                            1.1f * scale);
                    }
                    else
                    {
                        JokebearSkinAssets.DrawDoodleSparkle(
                            draw,
                            pt,
                            sz,
                            ImGui.GetColorU32(new Vector4(JokebearSkinAssets.ButterYellow.X, JokebearSkinAssets.ButterYellow.Y, JokebearSkinAssets.ButterYellow.Z, 0.95f * alpha)),
                            ImGui.GetColorU32(new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.85f * alpha)),
                            1.0f * scale);
                    }
                }

                break;
            }

            case OverlayThemeStyle.NetEaseRed:
            {
                // Twin crimson acoustic shockwave rings + rotating crimson tonearm light arc
                var crimson = new Vector4(0.95f, 0.22f, 0.25f, 1f);
                var r1 = vinylRadius * (0.98f + 0.66f * burstEased);
                var r2 = vinylRadius * (0.94f + 1.05f * EaseOutQuart(burstRaw));
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(crimson.X, crimson.Y, crimson.Z, 0.78f * alpha)), 72, 2.2f * scale);
                draw.AddCircle(vinylCenter, r2, ImGui.GetColorU32(new Vector4(crimson.X, crimson.Y, crimson.Z, 0.42f * alpha)), 72, 1.3f * scale);

                var arcStart = -MathF.PI * 0.75f + burstEased * MathF.Tau * 0.65f;
                draw.PathClear();
                draw.PathArcTo(vinylCenter, vinylRadius + 3.5f * scale, arcStart, arcStart + 1.35f, 28);
                draw.PathStroke(ImGui.GetColorU32(new Vector4(1f, 0.56f, 0.58f, 0.88f * alpha)), ImDrawFlags.None, 2.0f * scale);
                break;
            }

            case OverlayThemeStyle.Light:
            {
                // Single refined Apple whisper pulse ring
                var r = vinylRadius * (1.00f + 0.52f * burstEased);
                draw.AddCircle(
                    vinylCenter,
                    r,
                    ImGui.GetColorU32(new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.52f * alpha)),
                    64,
                    1.65f * scale);
                break;
            }

            case OverlayThemeStyle.Dark:
            {
                // Dual midnight neon soundwave ripples + soft outer corona
                var r1 = vinylRadius * (1.00f + 0.58f * burstEased);
                var r2 = vinylRadius * (0.98f + 0.92f * EaseOutQuart(burstRaw));
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.68f * alpha)), 64, 1.9f * scale);
                draw.AddCircle(vinylCenter, r2, ImGui.GetColorU32(new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.34f * alpha)), 64, 1.15f * scale);
                break;
            }

            case OverlayThemeStyle.TransparentLyric:
            {
                // Whisper-thin ethereal white light thread
                var r = vinylRadius * (1.00f + 0.48f * burstEased);
                draw.AddCircle(
                    vinylCenter,
                    r,
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.55f * alpha)),
                    64,
                    1.25f * scale);
                break;
            }

            default: // Custom
            {
                var r1 = vinylRadius * (1.00f + 0.60f * burstEased);
                var r2 = vinylRadius * (0.96f + 0.90f * EaseOutQuart(burstRaw));
                draw.AddCircle(vinylCenter, r1, ImGui.GetColorU32(new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.68f * alpha)), 64, 1.8f * scale);
                draw.AddCircle(vinylCenter, r2, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.36f * alpha)), 64, 1.15f * scale);
                for (var i = 0; i < 6; i++)
                {
                    var a = i * (MathF.Tau / 6f) + burstEased * 0.45f;
                    var dist = vinylRadius * (0.85f + 0.65f * burstEased);
                    var pt = vinylCenter + new Vector2(MathF.Cos(a), MathF.Sin(a)) * dist;
                    draw.AddCircleFilled(pt, 2.2f * scale * fadeOut, ImGui.GetColorU32(new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.85f * alpha)), 12);
                }

                break;
            }
        }
    }

    /// <summary>
    /// Computes skin-flavored outgoing drift offset for the dissolving "未检测到媒体会话" text.
    /// </summary>
    public static Vector2 ComputeOutgoingTextDrift(OverlayThemeStyle theme, float exitProgress, float scale)
    {
        var e = EaseOutCubic(exitProgress);
        return theme switch
        {
            OverlayThemeStyle.GeminiAnime => new Vector2(12f * scale * e, -7f * scale * e),
            OverlayThemeStyle.DeepSeekWhale => new Vector2(4f * scale * e, -11f * scale * e),
            OverlayThemeStyle.ClaudeOjousama => new Vector2(8f * scale * e, -5f * scale * e),
            OverlayThemeStyle.GptDragon => new Vector2(6f * scale * e, -8f * scale * e),
            OverlayThemeStyle.Jokebear => new Vector2(5f * scale * e, -7f * scale * e),
            OverlayThemeStyle.NetEaseRed => new Vector2(18f * scale * e, 0f),
            _ => new Vector2(0f, -9f * scale * e),
        };
    }

    private static void DrawDiagonalRibbon(
        ImDrawListPtr draw,
        float x,
        float topY,
        float bottomY,
        float width,
        float slant,
        Vector4 leftCol,
        Vector4 centerCol,
        Vector4 rightCol)
    {
        var halfW = width * 0.5f;
        var p0 = new Vector2(x, topY);
        var p1 = new Vector2(x + halfW, topY);
        var p2 = new Vector2(x + width, topY);
        var b0 = new Vector2(x + slant, bottomY);
        var b1 = new Vector2(x + halfW + slant, bottomY);
        var b2 = new Vector2(x + width + slant, bottomY);

        var cMid = ImGui.GetColorU32(centerCol);
        var cLeft = ImGui.GetColorU32(new Vector4(leftCol.X, leftCol.Y, leftCol.Z, leftCol.W * 0.55f));
        var cRight = ImGui.GetColorU32(new Vector4(rightCol.X, rightCol.Y, rightCol.Z, rightCol.W * 0.55f));
        draw.AddQuadFilled(p0, p1, b1, b0, cLeft);
        draw.AddQuadFilled(p1, p2, b2, b1, cRight);

        // Soft bright spine along center of the diagonal ribbon
        var spineHalf = width * 0.16f;
        draw.AddQuadFilled(
            new Vector2(x + halfW - spineHalf, topY),
            new Vector2(x + halfW + spineHalf, topY),
            new Vector2(x + halfW + spineHalf + slant, bottomY),
            new Vector2(x + halfW - spineHalf + slant, bottomY),
            cMid);
    }

    private static float SubProgress(float progress, float start, float end) =>
        end <= start
            ? (progress >= end ? 1f : 0f)
            : Math.Clamp((progress - start) / (end - start), 0f, 1f);

    private static float SmoothStep(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c * c * (3f - 2f * c);
    }

    private static float EaseOutCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv;
    }

    private static float EaseOutQuart(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv * inv;
    }
}
