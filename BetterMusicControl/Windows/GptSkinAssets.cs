using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

internal enum GptArcaneIcon
{
    Previous,
    Play,
    Pause,
    Next,
    Back,
    List,
    ModeCycle,
    ModeSingle,
    ModeRandom,
    ModeOrder,
    Lock,
    Unlock,
    Settings,
    Link,
    Close,
}

/// <summary>
/// "银翼星咏" (Silver-Winged Astral Aria) — GPT White Dragon Girl luminous bright-silver
/// &amp; obsidian-crystal arcane skin with three bespoke chibi illustrations:
/// - Main Overlay: winking silver-note chibi hugging the right corner flush with the bottom rail.
/// - Playlist Window: studious round-glasses chibi holding an obsidian-silver music book perched on the top-right rim.
/// - Mini Mode: cheerful closed-eye smile chibi cradling a starlight crystal orb hugging the mini vinyl disc.
/// - Complete bespoke forged-silver rune iconography, rotating silver magic circle, and octagonal obsidian crystal card.
/// </summary>
internal sealed class GptSkinAssets : IDisposable
{
    // Luminous Bright Silver & Arcane Astral Obsidian palette (100% distinct from Gemini/DeepSeek/Claude)
    public static readonly Vector4 MirrorSilver = new(0.961f, 0.976f, 1.000f, 1f);    // #F5F9FF mirror specular silver / primary ink
    public static readonly Vector4 PlatinumSilver = new(0.847f, 0.894f, 0.973f, 1f);  // #D8E4F8 forged bright silver accent
    public static readonly Vector4 MoonlightChrome = new(0.659f, 0.737f, 0.847f, 1f); // #A8BCD8 liquid metallic silver trim
    public static readonly Vector4 IceAstralGlow = new(0.796f, 0.918f, 1.000f, 1f);   // #CBEAFF faint mystical moonlight magic glow
    public static readonly Vector4 SilverMist = new(0.580f, 0.647f, 0.753f, 1f);      // #94A5C0 calm secondary text
    public static readonly Vector4 ObsidianGlass = new(0.039f, 0.055f, 0.102f, 1f);   // #0A0E1A translucent dark crystal base
    public static readonly Vector4 AstralSlate = new(0.075f, 0.106f, 0.184f, 1f);     // #131B2F inner obsidian facet sheen
    public static readonly Vector4 SilverVinyl = new(0.043f, 0.063f, 0.125f, 1f);     // #0B1020 obsidian scrying-mirror vinyl

    public const float MainChibiAspect = 461f / 440f;
    public const float PlaylistChibiAspect = 416f / 440f;
    public const float MiniChibiAspect = 349f / 380f;

    private readonly ITextureProvider textureProvider;
    private readonly ISharedImmediateTexture mainChibi;
    private readonly ISharedImmediateTexture playlistChibi;
    private readonly ISharedImmediateTexture miniChibi;
    private IDalamudTextureWrap? magicCircleTexture;
    private byte[]? pendingMagicCircleRgba;
    private int magicCircleBakeStarted;
    private bool magicCircleUploadAttempted;
    private volatile bool disposed;

    public GptSkinAssets(ITextureProvider textureProvider)
    {
        this.textureProvider = textureProvider;
        var assembly = typeof(GptSkinAssets).Assembly;
        mainChibi = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.gpt_chibi_main.png");
        playlistChibi = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.gpt_chibi_playlist.png");
        miniChibi = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.gpt_chibi_mini.png");
    }

    public IDalamudTextureWrap? GetMagicCircleTexture()
    {
        if (disposed)
        {
            return null;
        }

        if (magicCircleTexture is not null)
        {
            return magicCircleTexture;
        }

        if (!magicCircleUploadAttempted)
        {
            if (Interlocked.CompareExchange(ref magicCircleBakeStarted, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    if (!disposed)
                    {
                        Volatile.Write(ref pendingMagicCircleRgba, BuildPrebakedMagicCircleRgba());
                    }
                });
            }

            var bytes = Interlocked.Exchange(ref pendingMagicCircleRgba, null);
            if (bytes is not null)
            {
                magicCircleUploadAttempted = true;
                try
                {
                    magicCircleTexture = textureProvider.CreateFromRaw(
                        RawImageSpecification.Rgba32(256, 256),
                        bytes,
                        "BMC.GptMagicCircle");
                }
                catch
                {
                    magicCircleTexture = null;
                }
            }
        }

        return magicCircleTexture;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Interlocked.Exchange(ref pendingMagicCircleRgba, null);
        try
        {
            magicCircleTexture?.Dispose();
        }
        catch
        {
        }

        magicCircleTexture = null;
    }

    private static byte[]? BuildPrebakedMagicCircleRgba()
    {
        const int size = 256;
        const float cx = size * 0.5f;
        const float cy = size * 0.5f;
        const float r = size * 0.465f; // Leaves clean AA margin around outer stroke

        try
        {
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using var brightPen = new Pen(Color.FromArgb(255, 255, 255, 255), 2.15f);
                using var innerRingPen = new Pen(Color.FromArgb(184, 255, 255, 255), 1.65f);
                using var majorTickPen = new Pen(Color.FromArgb(205, 255, 255, 255), 2.20f);
                using var minorTickPen = new Pen(Color.FromArgb(165, 255, 255, 255), 1.45f);
                using var knotPen = new Pen(Color.FromArgb(245, 255, 255, 255), 2.65f);

                // Outer calibrated alchemy ring + inner track ring
                g.DrawEllipse(brightPen, cx - r, cy - r, r * 2f, r * 2f);
                var rInner = r * 0.90f;
                g.DrawEllipse(innerRingPen, cx - rInner, cy - rInner, rInner * 2f, rInner * 2f);

                // 24 calibrated arcane tick marks
                const int ticks = 24;
                for (var i = 0; i < ticks; i++)
                {
                    var a = i * (MathF.Tau / ticks);
                    var cos = MathF.Cos(a);
                    var sin = MathF.Sin(a);
                    g.DrawLine(
                        i % 4 == 0 ? majorTickPen : minorTickPen,
                        cx + cos * rInner,
                        cy + sin * rInner,
                        cx + cos * r,
                        cy + sin * r);
                }

                // Inner core ring + 6-petal interwoven OpenAI silver knot
                var rCore = r * 0.48f;
                g.DrawEllipse(brightPen, cx - rCore, cy - rCore, rCore * 2f, rCore * 2f);

                var knotR = r * 0.42f;
                var loopOffset = knotR * 0.44f;
                var loopRx = knotR * 0.46f;
                var loopRy = knotR * 0.25f;
                for (var i = 0; i < 6; i++)
                {
                    var baseAng = i * (MathF.Tau / 6f);
                    var px = cx + MathF.Cos(baseAng) * loopOffset;
                    var py = cy + MathF.Sin(baseAng) * loopOffset;
                    var tiltDeg = (baseAng + 0.52f) * (180f / MathF.PI);
                    var state = g.Save();
                    g.TranslateTransform(px, py);
                    g.RotateTransform(tiltDeg);
                    g.DrawEllipse(knotPen, -loopRx, -loopRy, loopRx * 2f, loopRy * 2f);
                    g.Restore(state);
                }
            }

            // Convert to pure-white straight-alpha RGBA32 so ImGui vertex tinting produces
            // razor-sharp anti-aliasing with zero dark fringes.
            var rect = new Rectangle(0, 0, size, size);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bgra = new byte[size * size * 4];
                var stride = data.Stride;
                if (stride == size * 4)
                {
                    Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                }
                else
                {
                    for (var y = 0; y < size; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), bgra, y * size * 4, size * 4);
                    }
                }

                var rgba = new byte[size * size * 4];
                for (var i = 0; i < rgba.Length; i += 4)
                {
                    var a = bgra[i + 3];
                    if (a > 0)
                    {
                        rgba[i] = 255;
                        rgba[i + 1] = 255;
                        rgba[i + 2] = 255;
                        rgba[i + 3] = a;
                    }
                }

                return rgba;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct MainChibiLayout(
        Vector2 Min,
        Vector2 Max,
        Vector2 HaloCenter,
        float HaloRadius);

    private static MainChibiLayout ComputeMainChibiLayout(
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float textureAspect,
        float time,
        float activity,
        bool mirrored)
    {
        // IME-style right-corner overlapping chibi (compact, refined proportions):
        // bottom flush with card bottom rail, wing/tail resting gracefully past outer edge.
        var baseH = Math.Clamp(cardSize.Y * 0.93f, 90f * scale, 159f * scale);
        var breath = 1f + MathF.Sin(time * 2.05f) * 0.013f * (0.35f + 0.65f * activity);
        var drawH = baseH * breath;
        var drawW = baseH * textureAspect;
        var bottomY = cardPos.Y + cardSize.Y - 0.5f * scale;
        var topY = bottomY - drawH;

        var centerX = mirrored
            ? cardPos.X - drawW * 0.08f
            : cardPos.X + cardSize.X + drawW * 0.08f;
        var min = new Vector2(centerX - drawW * 0.5f, topY);
        var max = new Vector2(centerX + drawW * 0.5f, bottomY);
        var haloCenter = new Vector2(centerX + (mirrored ? -drawW * 0.04f : drawW * 0.04f), topY + drawH * 0.48f);
        var haloRadius = MathF.Min(drawW, drawH) * 0.44f;
        return new MainChibiLayout(min, max, haloCenter, haloRadius);
    }

    /// <summary>
    /// LAYER 1 (drawn BEFORE DrawSurface): Soft moonlight-silver ambient aura and forged-silver
    /// vertical eclipse arc cradling the right-corner chibi from behind the crystal bar.
    /// </summary>
    public void DrawMainChibiBack(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float alpha,
        float time,
        float hoverEased,
        float activity,
        bool mirrored)
    {
        if (alpha <= 0.005f || cardSize.X < 40f || cardSize.Y < 40f)
        {
            return;
        }

        var tex = mainChibi.GetWrapOrDefault();
        var aspect = tex is { Height: > 0 } ? (float)tex.Width / tex.Height : MainChibiAspect;
        var layout = ComputeMainChibiLayout(cardPos, cardSize, scale, aspect, time, activity, mirrored);

        draw.AddCircleFilled(
            layout.HaloCenter,
            layout.HaloRadius * (1.22f + hoverEased * 0.08f),
            ColorPack.Rgba(IceAstralGlow, (0.08f + hoverEased * 0.045f) * alpha),
            32);

        DrawVerticalEclipseHalo(draw, layout.HaloCenter, layout.HaloRadius, scale, alpha * 0.90f, time, hoverEased, activity, mirrored);
    }

    /// <summary>
    /// LAYER 3 (drawn IN FRONT after controls): Renders the winking music-note chibi GPT
    /// hugging the right corner of the main overlay flush with the bottom silver border
    /// (horizontally mirrored cleanly when mini mode expands leftward).
    /// </summary>
    public void DrawMainChibiFront(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float alpha,
        float time,
        float hoverEased,
        float activity,
        bool mirrored)
    {
        if (alpha <= 0.005f || cardSize.X < 40f || cardSize.Y < 40f)
        {
            return;
        }

        var tex = mainChibi.GetWrapOrDefault();
        var aspect = tex is { Height: > 0 } ? (float)tex.Width / tex.Height : MainChibiAspect;
        var layout = ComputeMainChibiLayout(cardPos, cardSize, scale, aspect, time, activity, mirrored);

        if (tex is not null)
        {
            var uv0 = mirrored ? new Vector2(1f, 0f) : Vector2.Zero;
            var uv1 = mirrored ? new Vector2(0f, 1f) : Vector2.One;
            var tint = ColorPack.Rgba(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f));
            var shadowCol = ColorPack.Rgba(0.02f, 0.04f, 0.10f, 0.34f * alpha);
            var shOff = new Vector2(mirrored ? -1.5f * scale : 1.5f * scale, 2.0f * scale);

            draw.AddImage(tex.Handle, layout.Min + shOff, layout.Max + shOff, uv0, uv1, shadowCol);
            draw.AddImage(tex.Handle, layout.Min, layout.Max, uv0, uv1, tint);
        }

        // Drifting silver starlight motes & miniature OpenAI silver sigil near her horns/wings
        var dirSign = mirrored ? -1f : 1f;
        var sparkBoost = 0.68f + 0.32f * hoverEased + 0.20f * activity;
        for (var i = 0; i < 3; i++)
        {
            var phase = (time * (0.22f + i * 0.05f) + i * 0.33f) % 1f;
            var fade = MathF.Sin(phase * MathF.PI) * alpha * sparkBoost;
            if (fade <= 0.02f)
            {
                continue;
            }

            var sx = layout.HaloCenter.X + dirSign * (layout.HaloRadius * (0.45f + i * 0.26f)) + MathF.Sin(time * 1.6f + i * 2.2f) * 3.5f * scale;
            var sy = layout.Max.Y - 12f * scale - phase * (layout.Max.Y - layout.Min.Y) * 0.92f;
            if (i == 0)
            {
                DrawOpenAiKnot(
                    draw,
                    new Vector2(sx, sy),
                    4.0f * scale,
                    time * 0.85f,
                    ColorPack.Rgba(MirrorSilver, 0.85f * fade),
                    MathF.Max(0.85f, 0.9f * scale),
                    ColorPack.Rgba(IceAstralGlow, 0.95f * fade));
            }
            else
            {
                DrawFourPointSilverStar(
                    draw,
                    new Vector2(sx, sy),
                    (3.3f + (i % 2) * 1.2f) * scale,
                    ColorPack.Rgba(MirrorSilver, 0.90f * fade),
                    ColorPack.Rgba(IceAstralGlow, 0.45f * fade),
                    time * 0.6f + i);
            }
        }
    }

    /// <summary>
    /// Mini Vinyl Mode (collapsed): Cheerful closed-eye smile chibi GPT cradling her starlight
    /// crystal orb hugs the upper-right arc of the spinning obsidian-silver scrying mirror.
    /// </summary>
    public void DrawMiniChibi(
        ImDrawListPtr draw,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float alpha,
        float time,
        float activity)
    {
        if (alpha <= 0.01f || vinylDiameter <= 8f)
        {
            return;
        }

        var radius = vinylDiameter * 0.5f;
        var tex = miniChibi.GetWrapOrDefault();
        var bob = -MathF.Sin(time * 2.0f) * 1.5f * scale * (0.25f + 0.75f * activity);

        // 1. Forged-silver eclipse halo framing the upper chibi & spinning disc
        var chibiH = Math.Clamp(vinylDiameter * 1.06f, 74f * scale, 156f * scale);
        var aspect = tex is { Height: > 0 } ? (float)tex.Width / tex.Height : MiniChibiAspect;
        var chibiW = chibiH * aspect;
        var center = new Vector2(
            vinylCenter.X + radius * 0.10f,
            vinylCenter.Y - radius * 0.86f - chibiH * 0.18f + bob);

        var eclipseR = radius * 1.10f;
        DrawVerticalEclipseHalo(draw, vinylCenter + new Vector2(radius * 0.06f, -radius * 0.44f + bob * 0.4f), eclipseR, scale * 0.90f, alpha * 0.88f, time, 0.35f, activity, mirrored: false);

        // 2. Cheerful closed-eye smile chibi GPT cradling the starlight orb
        if (tex is not null && tex.Height > 0)
        {
            var half = new Vector2(chibiW * 0.5f, chibiH * 0.5f);
            var shOff = new Vector2(1.2f * scale, 2.0f * scale);
            draw.AddImage(
                tex.Handle,
                center - half + shOff,
                center + half + shOff,
                Vector2.Zero,
                Vector2.One,
                ColorPack.Rgba(0.02f, 0.04f, 0.10f, 0.32f * alpha));
            draw.AddImage(
                tex.Handle,
                center - half,
                center + half,
                Vector2.Zero,
                Vector2.One,
                ColorPack.Rgba(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f)));
        }

        // 3. Sweeping luminous silver crescent hugging the lower rim of the mini disc
        var tailArcR = radius + 6.0f * scale;
        var sweep = MathF.Sin(time * 1.8f) * 0.08f * activity;
        draw.PathClear();
        draw.PathArcTo(vinylCenter, tailArcR, 0.42f + sweep, MathF.PI - 0.28f + sweep, 28);
        draw.PathStroke(
            ColorPack.Rgba(PlatinumSilver, 0.78f * alpha),
            ImDrawFlags.None,
            1.65f * scale);
        draw.PathClear();
        draw.PathArcTo(vinylCenter, tailArcR + 3.0f * scale, 0.78f + sweep, MathF.PI - 0.52f + sweep, 22);
        draw.PathStroke(
            ColorPack.Rgba(IceAstralGlow, 0.48f * alpha),
            ImDrawFlags.None,
            1.0f * scale);

        // Orbiting bright-silver star mote
        var orbAng = time * (0.65f + 0.35f * activity);
        var p1 = vinylCenter + new Vector2(MathF.Cos(orbAng), MathF.Sin(orbAng)) * (radius + 10.5f * scale);
        DrawFourPointSilverStar(
            draw,
            p1,
            4.0f * scale,
            ColorPack.Rgba(MirrorSilver, 0.92f * alpha),
            ColorPack.Rgba(IceAstralGlow, 0.45f * alpha),
            time);
    }

    /// <summary>
    /// Playlist Window Mascot: Studious round-glasses chibi GPT holding her obsidian-silver
    /// music-sheet songbook perched flush along the top-right rim of the playlist panel,
    /// paired with a forged-silver lunar arch and an inlaid rotating 6-petal OpenAI sigil.
    /// </summary>
    public void DrawPlaylistChibi(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float time,
        bool playing)
    {
        var tex = playlistChibi.GetWrapOrDefault();
        var aspect = tex is { Height: > 0 } ? (float)tex.Width / tex.Height : PlaylistChibiAspect;
        var baseH = Math.Clamp(cardSize.X * 0.25f, 92f * scale, 118f * scale);
        var breath = 1f + MathF.Sin(time * 1.9f) * 0.012f * (playing ? 1f : 0.35f);
        var drawH = baseH * breath;
        var drawW = baseH * aspect;

        // Flat bottom rests flush along the top silver border near the right corner,
        // overlapping slightly past the top-right corner without obstructing close/action buttons.
        var anchorX = cardPos.X + cardSize.X - 48f * scale;
        var bottomY = cardPos.Y + 2.5f * scale;
        var topY = bottomY - drawH;

        var haloCenter = new Vector2(anchorX, topY + drawH * 0.48f);
        var haloR = drawH * 0.44f;
        DrawVerticalEclipseHalo(draw, haloCenter, haloR, scale * 0.82f, 0.85f, time, 0.22f, playing ? 1f : 0.2f, mirrored: false);

        if (tex is not null && tex.Height > 0)
        {
            var min = new Vector2(anchorX - drawW * 0.5f, topY);
            var max = new Vector2(anchorX + drawW * 0.5f, bottomY);
            var shOff = new Vector2(1.2f * scale, 2.0f * scale);
            draw.AddImage(tex.Handle, min + shOff, max + shOff, Vector2.Zero, Vector2.One, ColorPack.Rgba(0.02f, 0.04f, 0.10f, 0.32f));
            draw.AddImage(tex.Handle, min, max, Vector2.Zero, Vector2.One, ColorPack.Rgba(Vector4.One));
        }

        // Delicate inlaid hollow silver sigil diamond straddling the top-left silver rail
        var crestCenter = new Vector2(cardPos.X + 46f * scale, cardPos.Y);
        draw.AddCircleFilled(crestCenter, 10.5f * scale, ColorPack.Rgba(ObsidianGlass, 0.96f), 20);
        draw.AddCircle(crestCenter, 10.5f * scale, ColorPack.Rgba(PlatinumSilver, 0.92f), 20, 1.25f * scale);
        DrawOpenAiKnot(
            draw,
            crestCenter,
            6.5f * scale,
            playing ? time * 0.72f : time * 0.14f,
            ColorPack.Rgba(MirrorSilver),
            MathF.Max(0.85f, 0.95f * scale),
            ColorPack.Rgba(IceAstralGlow));
    }

    /// <summary>
    /// Sculpted Chamfered-Octagonal Obsidian-Silver Arcane Crystal Reliquary:
    /// translucent dark astral glass, rotating multi-layered silver magic circle + inscribed
    /// hexagram + 6-petal OpenAI sigil, live 60fps flowing liquid-silver hair-light filaments,
    /// double forged-silver filigree bezel, and four crystal-lance corner clasps.
    /// </summary>
    public static void DrawSilverArcaneCard(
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
        bool isPlaylist = false,
        IDalamudTextureWrap? magicCircleTexture = null)
    {
        var end = pos + size;
        var maxChamfer = MathF.Max(0f, MathF.Min(16f * scale, MathF.Min(size.X, size.Y) * 0.28f));
        var minChamfer = MathF.Min(6f * scale, maxChamfer);
        var chamfer = Math.Clamp(radius * 0.68f, minChamfer, maxChamfer);

        // 1. Ethereal moonlight-silver outer aura behind the octagonal crystal
        if (bgOpacity > 0.05f && borderOpacity > 0.05f)
        {
            var glowAlpha = (0.10f + hoverEased * 0.08f + activity * 0.04f) * Math.Clamp(bgOpacity, 0.25f, 1f) * borderOpacity;
            var glowPad = 3.2f * scale;
            DrawOctagonFilled(
                draw,
                pos - new Vector2(glowPad, glowPad * 0.75f),
                end + new Vector2(glowPad, glowPad * 1.15f),
                chamfer + glowPad * 0.8f,
                ColorPack.Rgba(IceAstralGlow, glowAlpha));
        }

        if (bgOpacity > 0.004f)
        {
            var fill = Math.Clamp(bgOpacity, 0f, 1f);

            // Deep translucent obsidian-silver crystal body
            DrawOctagonFilled(
                draw,
                pos,
                end,
                chamfer,
                ColorPack.Rgba(ObsidianGlass, fill));

            // Upper astral-slate crystal bevel facet
            var facetInset = 1.4f * scale;
            var facetMaxY = pos.Y + size.Y * 0.44f;
            Span<Vector2> upperVerts = stackalloc Vector2[6];
            upperVerts[0] = new Vector2(pos.X + chamfer, pos.Y + facetInset);
            upperVerts[1] = new Vector2(end.X - chamfer, pos.Y + facetInset);
            upperVerts[2] = new Vector2(end.X - facetInset, pos.Y + chamfer);
            upperVerts[3] = new Vector2(end.X - facetInset, facetMaxY);
            upperVerts[4] = new Vector2(pos.X + facetInset, facetMaxY);
            upperVerts[5] = new Vector2(pos.X + facetInset, pos.Y + chamfer);
            draw.AddConvexPolyFilled(ref upperVerts[0], upperVerts.Length, ColorPack.Rgba(AstralSlate, 0.62f * fill));

            draw.PushClipRect(pos + new Vector2(2f * scale), end - new Vector2(2f * scale), true);
            try
            {
                // 1a. Multi-layered Rotating Bright-Silver Arcane Magic Circle in the crystal depth
                var circleR = MathF.Min(size.Y * (isPlaylist ? 0.34f : 0.74f), 116f * scale);
                var circleCenter = isPlaylist
                    ? new Vector2(end.X - circleR * 0.56f, end.Y - circleR * 0.54f)
                    : new Vector2(end.X - circleR * 0.52f, pos.Y + size.Y * 0.52f);
                var pulse = 1f + 0.025f * MathF.Sin(time * 2.0f) * activity;
                var mcAlpha = (0.11f + hoverEased * 0.055f + activity * 0.03f) * fill;
                DrawArcaneMagicCircle(draw, circleCenter, circleR * pulse, time, scale, mcAlpha, magicCircleTexture);

                // 1b. Live 60fps Flowing Liquid-Silver Hair & Starlight Filaments weaving across the glass
                //     (connects the right-flank White Dragon Girl organically all the way to the left vinyl!)
                var strandCount = isPlaylist ? 2 : 3;
                const int segs = 14;
                Span<Vector2> ribbonPts = stackalloc Vector2[segs + 1];
                for (var s = 0; s < strandCount; s++)
                {
                    var yBase = pos.Y + size.Y * (isPlaylist ? (0.16f + s * 0.68f) : (0.18f + s * 0.32f));
                    var amp = (3.5f + s * 2.1f) * scale;
                    var freq = 2.4f + s * 0.65f;
                    var speed = 1.15f + s * 0.32f + activity * 0.6f;
                    for (var i = 0; i <= segs; i++)
                    {
                        var u = (float)i / segs;
                        var px = pos.X + u * size.X;
                        var py = yBase + MathF.Sin(u * MathF.Tau * freq - time * speed + s * 1.7f) * amp * MathF.Sin(u * MathF.PI);
                        ribbonPts[i] = new Vector2(px, py);
                    }

                    var ribbonAlpha = (0.065f + hoverEased * 0.035f + (s == 1 ? 0.02f : 0f)) * fill;
                    draw.AddPolyline(
                        ref ribbonPts[0],
                        ribbonPts.Length,
                        ColorPack.Rgba(PlatinumSilver, ribbonAlpha),
                        ImDrawFlags.None,
                        (1.25f - s * 0.22f) * scale);
                }

                // 1c. Subtle drifting bright-silver star-motes & diamond rune specks inside the dark glass
                var moteCount = isPlaylist ? 10 : 8;
                for (var i = 0; i < moteCount; i++)
                {
                    var seed = (i * 0.6180339887f) % 1f;
                    var speed = 0.034f + (i % 3) * 0.014f + activity * 0.025f;
                    var cycle = (time * speed + seed) % 1f;
                    var x = pos.X + size.X * (0.10f + ((i * 0.237f + 0.05f) % 0.80f))
                        + MathF.Sin(time * (0.85f + i * 0.22f) + i * 2.4f) * 6f * scale;
                    var y = end.Y - cycle * size.Y * 0.90f;
                    var fade = MathF.Sin(cycle * MathF.PI) * fill;
                    if (i % 3 == 0)
                    {
                        DrawFourPointSilverStar(
                            draw,
                            new Vector2(x, y),
                            (2.8f + (i % 3) * 0.7f) * scale,
                            ColorPack.Rgba(MirrorSilver, 0.42f * fade),
                            ColorPack.Rgba(IceAstralGlow, 0.18f * fade),
                            time * 0.5f + i);
                    }
                    else
                    {
                        DrawCrystalDiamond(
                            draw,
                            new Vector2(x, y),
                            (2.0f + (i % 2) * 0.8f) * scale,
                            ColorPack.Rgba(PlatinumSilver, 0.36f * fade));
                    }
                }

                // 1d. Crisp razor-thin mirror-silver top prism highlight
                var sheenInset = chamfer + 6f * scale;
                if (end.X - pos.X > sheenInset * 2f)
                {
                    var sheenAlpha = (0.38f + hoverEased * 0.22f) * fill;
                    draw.AddLine(
                        new Vector2(pos.X + sheenInset, pos.Y + 2.0f * scale),
                        new Vector2(end.X - sheenInset, pos.Y + 2.0f * scale),
                        ColorPack.Rgba(MirrorSilver, sheenAlpha),
                        1.15f * scale);
                }
            }
            finally
            {
                draw.PopClipRect();
            }
        }

        // 2. Forged Bright-Silver Double Octagonal Filigree Frame + Crystal-Lance Corner Clasps
        if (borderOpacity > 0.004f)
        {
            var shimmer = 0.5f + 0.5f * MathF.Sin(time * 1.6f);
            var outerCol = Vector4.Lerp(PlatinumSilver, MirrorSilver, 0.28f + shimmer * 0.42f);
            outerCol.W = (0.72f + hoverEased * 0.24f) * borderOpacity;
            DrawOctagonStroke(draw, pos + new Vector2(0.75f * scale), end - new Vector2(0.75f * scale), chamfer, ColorPack.Rgba(outerCol), 1.55f * scale);

            // Inner engraved hairline silver frame
            var innerOff = 3.8f * scale;
            var innerChamfer = MathF.Max(2f * scale, chamfer - 2.2f * scale);
            DrawOctagonStroke(
                draw,
                pos + new Vector2(innerOff),
                end - new Vector2(innerOff),
                innerChamfer,
                ColorPack.Rgba(MoonlightChrome, (0.30f + hoverEased * 0.16f) * borderOpacity),
                0.85f * scale);

            // Engraved arcane silver scale notches centered along top & bottom edges
            var midX = (pos.X + end.X) * 0.5f;
            var notchCol = ColorPack.Rgba(MirrorSilver, 0.72f * borderOpacity);
            for (var side = -1; side <= 1; side += 2)
            {
                var nx = midX + side * 14f * scale;
                draw.AddLine(new Vector2(nx, pos.Y + 0.8f * scale), new Vector2(nx, pos.Y + 4.4f * scale), notchCol, 1.0f * scale);
                draw.AddLine(new Vector2(nx, end.Y - 4.4f * scale), new Vector2(nx, end.Y - 0.8f * scale), notchCol, 1.0f * scale);
            }

            DrawCrystalDiamond(draw, new Vector2(midX, pos.Y + 1.2f * scale), 3.1f * scale, notchCol, 1.35f);
            DrawCrystalDiamond(draw, new Vector2(midX, end.Y - 1.2f * scale), 3.1f * scale, notchCol, 1.35f);

            // Four chamfered corner silver crystal clasps
            var cOff = chamfer * 0.58f;
            var claspCol = ColorPack.Rgba(MirrorSilver, 0.86f * borderOpacity);
            DrawCrystalDiamond(draw, new Vector2(pos.X + cOff, pos.Y + cOff), 2.9f * scale, claspCol);
            DrawCrystalDiamond(draw, new Vector2(end.X - cOff, pos.Y + cOff), 2.9f * scale, claspCol);
            DrawCrystalDiamond(draw, new Vector2(pos.X + cOff, end.Y - cOff), 2.9f * scale, claspCol);
            DrawCrystalDiamond(draw, new Vector2(end.X - cOff, end.Y - cOff), 2.9f * scale, claspCol);
        }
    }

    /// <summary>
    /// Scrying-Mirror Silver Vinyl Halo: transforms the spinning vinyl into an arcane silver
    /// scrying aperture with counter-rotating calibrated rune rings, four sharp forged-silver
    /// cardinal spear-brackets, and ethereal bright-silver dragon-wing light arcs.
    /// </summary>
    public static void DrawArcaneVinylHalo(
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
        var bezelR = outerRadius + (3.4f + extraIntensity * 1.4f) * scale * strokeBoost;
        var ringAlpha = 0.62f + 0.22f * activity + 0.14f * extraIntensity;

        // 1. Ethereal bright-silver dragon-wing light arcs embracing left & right of the scrying mirror
        var wingBloom = Math.Clamp(activity * 0.55f + extraIntensity * 0.78f, 0.20f, 1f);
        var wingSpread = (4.2f + wingBloom * 5.2f) * scale * strokeBoost;
        var silverArc = ColorPack.Rgba(PlatinumSilver, 0.56f * wingBloom);
        var astralArc = ColorPack.Rgba(IceAstralGlow, 0.36f * wingBloom);
        for (var side = -1; side <= 1; side += 2)
        {
            var baseAngle = side < 0 ? MathF.PI : 0f;
            var flap = MathF.Sin(time * 2.0f) * 0.055f * activity;
            draw.PathClear();
            draw.PathArcTo(center, bezelR + wingSpread * 0.45f, baseAngle - 0.62f + flap * side, baseAngle + 0.62f + flap * side, 18);
            draw.PathStroke(silverArc, ImDrawFlags.None, 1.9f * scale * strokeBoost);

            draw.PathClear();
            draw.PathArcTo(center, bezelR + wingSpread * 0.96f, baseAngle - 0.36f + flap * side, baseAngle + 0.36f + flap * side, 14);
            draw.PathStroke(astralArc, ImDrawFlags.None, 1.0f * scale * strokeBoost);
        }

        // 2. Calibrated bright-silver scrying bezel + 16 engraved arcane rune ticks
        draw.AddCircle(center, bezelR, ColorPack.Rgba(PlatinumSilver, ringAlpha), segs, 1.4f * scale * strokeBoost);
        draw.AddCircle(center, bezelR + 2.8f * scale * strokeBoost, ColorPack.Rgba(MoonlightChrome, ringAlpha * 0.35f), segs, 0.85f * scale * strokeBoost);

        const int ticks = 16;
        var tickRot = time * 0.18f;
        var tickCol = ColorPack.Rgba(MirrorSilver, 0.48f + 0.30f * activity);
        for (var i = 0; i < ticks; i++)
        {
            var a = tickRot + i * (MathF.Tau / ticks);
            var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
            var len = (i % 4 == 0 ? 4.2f : 1.9f) * scale * strokeBoost;
            var p0 = center + dir * (bezelR + 0.8f * scale * strokeBoost);
            draw.AddLine(p0, p0 + dir * len, tickCol, (i % 4 == 0 ? 1.35f : 0.95f) * scale * strokeBoost);
        }

        // 3. Four sharp cardinal forged-silver crystal spear-brackets
        var spearCol = ColorPack.Rgba(MirrorSilver, 0.86f);
        for (var k = 0; k < 4; k++)
        {
            var a = k * (MathF.PI * 0.5f) - time * 0.10f;
            var dir = new Vector2(MathF.Cos(a), MathF.Sin(a));
            var perp = new Vector2(-dir.Y, dir.X);
            var basePt = center + dir * (bezelR + 1.5f * scale * strokeBoost);
            var tipPt = center + dir * (bezelR + 7.2f * scale * strokeBoost);
            var hw = 1.9f * scale * strokeBoost;
            draw.AddTriangleFilled(tipPt, basePt + perp * hw, basePt - perp * hw, spearCol);
        }

        // 4. Tilted liquid-silver elliptical orbit + orbiting star-crystal
        var orbitRx = bezelR + 8.6f * scale * strokeBoost;
        var orbitRy = bezelR * 0.38f;
        var orbitTilt = -0.38f + MathF.Sin(time * 0.6f) * 0.04f;
        DrawTiltedOrbit(
            draw,
            center,
            orbitRx,
            orbitRy,
            orbitTilt,
            ColorPack.Rgba(IceAstralGlow, 0.44f + 0.26f * activity + 0.14f * extraIntensity),
            1.15f * scale * strokeBoost,
            28);

        var cosT = MathF.Cos(orbitTilt);
        var sinT = MathF.Sin(orbitTilt);
        var orbAng = time * (0.55f + 0.35f * activity) + 0.4f;
        var lx = MathF.Cos(orbAng) * orbitRx;
        var ly = MathF.Sin(orbAng) * orbitRy;
        var orbPt = center + new Vector2(lx * cosT - ly * sinT, lx * sinT + ly * cosT);
        DrawFourPointSilverStar(
            draw,
            orbPt,
            3.8f * scale * MathF.Sqrt(MathF.Max(0.7f, strokeBoost)),
            ColorPack.Rgba(MirrorSilver),
            ColorPack.Rgba(IceAstralGlow, 0.55f),
            time * 1.4f);
    }

    /// <summary>
    /// Luminous Liquid-Silver Ley-Line Bar (AstralSlate -> MoonlightChrome -> MirrorSilver -> IceAstralGlow)
    /// with engraved rune ticks and a fast moonlight comet sheen.
    /// </summary>
    public static void DrawSilverLeylineBar(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 max,
        float thickness,
        float alpha,
        float time,
        float scale,
        bool drawTipCrystal = false,
        float tipRadius = 0f)
    {
        var width = max.X - min.X;
        if (width <= 0.5f || alpha <= 0.005f)
        {
            return;
        }

        var r = thickness * 0.5f;
        var cy = (min.Y + max.Y) * 0.5f;
        var lc = ColorPack.Rgba(MoonlightChrome.X * 0.72f, MoonlightChrome.Y * 0.76f, MoonlightChrome.Z * 0.84f, 0.90f * alpha);
        var mc = ColorPack.Rgba(PlatinumSilver, 0.98f * alpha);
        var rc = ColorPack.Rgba(MirrorSilver, alpha);

        // Subtle ethereal silver glow underneath the active ley-line
        draw.AddRectFilled(
            min - new Vector2(0f, 1.4f * scale),
            max + new Vector2(0f, 1.4f * scale),
            ColorPack.Rgba(IceAstralGlow, 0.22f * alpha),
            thickness);

        if (width <= thickness)
        {
            draw.AddCircleFilled(new Vector2(min.X + width * 0.5f, cy), MathF.Max(r, width * 0.5f), rc, 10);
        }
        else
        {
            var bodyLeft = min.X + r;
            var bodyRight = max.X - r;
            var bodyMid = (bodyLeft + bodyRight) * 0.5f;
            draw.AddRectFilledMultiColor(new Vector2(bodyLeft, min.Y), new Vector2(bodyMid, max.Y), lc, mc, mc, lc);
            draw.AddRectFilledMultiColor(new Vector2(bodyMid, min.Y), new Vector2(bodyRight, max.Y), mc, rc, rc, mc);
            draw.AddCircleFilled(new Vector2(bodyLeft, cy), r, lc, 10);
            draw.AddCircleFilled(new Vector2(bodyRight, cy), r, rc, 10);

            // Travelling moonlight comet sheen along the silver beam
            var glintLen = MathF.Min(width * 0.36f, 28f + thickness * 2f);
            var phase = (time * 0.38f) % 1f;
            var gx = min.X + phase * (width + glintLen) - glintLen;
            var g0 = MathF.Max(bodyLeft, gx);
            var g1 = MathF.Min(bodyRight, gx + glintLen);
            if (g1 > g0 + 1f)
            {
                var gMid = (g0 + g1) * 0.5f;
                var clear = ColorPack.Rgba(1f, 1f, 1f, 0f);
                var gleam = ColorPack.Rgba(1f, 1f, 1f, 0.72f * alpha);
                draw.AddRectFilledMultiColor(new Vector2(g0, min.Y), new Vector2(gMid, max.Y), clear, gleam, gleam, clear);
                draw.AddRectFilledMultiColor(new Vector2(gMid, min.Y), new Vector2(g1, max.Y), gleam, clear, clear, gleam);
            }
        }

        if (drawTipCrystal && tipRadius > 1f)
        {
            DrawSilverCrystalHandle(draw, new Vector2(max.X, cy), tipRadius, scale, alpha, time, expanded: false);
        }
    }

    /// <summary>
    /// Faceted Bright-Silver Crystal Diamond inside a miniature lunar crescent halo (seek/volume handle).
    /// </summary>
    public static void DrawSilverCrystalHandle(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float alpha,
        float time,
        bool expanded)
    {
        if (radius <= 1f || alpha <= 0.01f)
        {
            return;
        }

        // Moonlight aura
        draw.AddCircleFilled(
            center,
            radius * 1.48f,
            ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, 0.28f * alpha)),
            20);

        // Rotating miniature silver crescent arc cradling the diamond
        var arcStart = time * 1.35f;
        draw.PathClear();
        draw.PathArcTo(center, radius * 1.24f, arcStart, arcStart + MathF.PI * 1.25f, 20);
        draw.PathStroke(
            ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, 0.90f * alpha)),
            ImDrawFlags.None,
            1.25f * scale);

        // Faceted obsidian-backed silver diamond gem
        DrawCrystalDiamond(draw, center, radius * 0.92f, ImGui.GetColorU32(new Vector4(ObsidianGlass.X, ObsidianGlass.Y, ObsidianGlass.Z, 0.96f * alpha)), 0.85f);
        DrawCrystalDiamond(draw, center, radius * 0.78f, ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, 0.98f * alpha)), 0.85f);

        if (expanded)
        {
            DrawOpenAiKnot(
                draw,
                center,
                radius * 0.56f,
                -time * 1.2f,
                ImGui.GetColorU32(new Vector4(ObsidianGlass.X, ObsidianGlass.Y, ObsidianGlass.Z, 0.90f * alpha)),
                MathF.Max(0.8f, 0.9f * scale));
        }
        else
        {
            DrawCrystalDiamond(draw, center, radius * 0.34f, ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, 0.98f * alpha)), 0.85f);
        }
    }

    /// <summary>
    /// Draws the bespoke sculpted octagonal silver-magic seal for the primary Play/Pause button
    /// (completely replacing the standard solid circle button when Silver Wing Astral Aria is active).
    /// </summary>
    public static void DrawArcanePrimaryButton(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float hover,
        float press,
        float pulse,
        float activity,
        float playPauseMorph,
        float alpha,
        bool enabled,
        float time)
    {
        var breath = activity > 0.02f ? (0.5f + 0.5f * MathF.Sin(time * 2.8f)) * activity : 0f;

        // 1. Ethereal moonlight glow + click shockwave rune ring
        if (enabled)
        {
            draw.AddCircleFilled(
                center,
                radius + (3.0f + hover * 3.0f + breath * 2.2f) * scale,
                ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, (0.12f + hover * 0.14f + breath * 0.08f) * alpha)),
                44);
        }

        if (pulse > 0.01f && enabled)
        {
            var rp = 1f - pulse;
            var ease = 1f - (1f - rp) * (1f - rp) * (1f - rp);
            var ringR = radius * (1.02f + ease * 0.58f);
            draw.AddCircle(center, ringR, ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, pulse * 0.65f)), 44, 1.5f * scale);
        }

        // 2. Counter-rotating thin silver rune ring + 4 cardinal crystal finials
        var outerR = radius + 1.8f * scale;
        var ringCol = ImGui.GetColorU32(new Vector4(PlatinumSilver.X, PlatinumSilver.Y, PlatinumSilver.Z, (enabled ? (0.68f + hover * 0.28f) : 0.25f) * alpha));
        draw.AddCircle(center, outerR, ringCol, 48, 1.15f * scale);
        for (var i = 0; i < 4; i++)
        {
            var a = i * (MathF.PI * 0.5f) + time * (0.28f + hover * 0.55f);
            var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
            DrawCrystalDiamond(draw, center + d * (outerR + 0.6f * scale), (2.2f + hover * 0.6f) * scale, ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, (enabled ? 0.92f : 0.30f) * alpha)));
        }

        // 3. Faceted octagonal silver seal body (dark obsidian core + forged bright-silver rim)
        var bodyMin = center - new Vector2(radius);
        var bodyMax = center + new Vector2(radius);
        var chamfer = radius * 0.42f;
        var coreTint = Vector4.Lerp(AstralSlate, PlatinumSilver, (0.14f + hover * 0.16f - press * 0.08f) * (enabled ? 1f : 0.4f));
        coreTint.W = (enabled ? 0.95f : 0.42f) * alpha;
        DrawOctagonFilled(draw, bodyMin, bodyMax, chamfer, ImGui.GetColorU32(coreTint));

        var rimCol = Vector4.Lerp(PlatinumSilver, MirrorSilver, 0.45f + hover * 0.45f);
        rimCol.W = (enabled ? 0.96f : 0.34f) * alpha;
        DrawOctagonStroke(draw, bodyMin + new Vector2(0.7f * scale), bodyMax - new Vector2(0.7f * scale), chamfer, ImGui.GetColorU32(rimCol), 1.65f * scale);

        // 4. Bespoke morphing Silver Crystal-Blade Play Prism <-> Twin Silver Rune Obelisks Pause
        var t = Math.Clamp(playPauseMorph, 0f, 1f);
        t = t * t * (3f - 2f * t);
        var playAlpha = (1f - t) * alpha;
        var pauseAlpha = t * alpha;
        var unit = (radius * 2f) / 24f;

        if (playAlpha > 0.01f)
        {
            var pScale = 1f - 0.30f * t;
            var ang = t * 0.45f;
            var u = unit * pScale;
            var cos = MathF.Cos(ang);
            var sin = MathF.Sin(ang);
            Vector2 Rot(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos) * u;

            // Sharp faceted diamond-blade play prism (not a blunt rounded triangle!)
            var tip = Rot(6.8f, 0f);
            var top = Rot(-4.2f, -6.4f);
            var bot = Rot(-4.2f, 6.4f);
            var notch = Rot(-2.0f, 0f);

            var topFace = ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, playAlpha));
            var botFace = ImGui.GetColorU32(new Vector4(PlatinumSilver.X * 0.88f, PlatinumSilver.Y * 0.92f, PlatinumSilver.Z, playAlpha));
            draw.AddTriangleFilled(top, tip, notch, topFace);
            draw.AddTriangleFilled(notch, tip, bot, botFace);
            draw.AddLine(top, tip, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.95f * playAlpha)), MathF.Max(1.0f, 0.9f * scale));
        }

        if (pauseAlpha > 0.01f)
        {
            var pScale = 0.70f + 0.30f * t;
            var spread = 1f + (1f - t) * 0.25f;
            var u = unit * pScale;
            var bright = ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, pauseAlpha));
            var edge = ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, 0.78f * pauseAlpha));

            // Twin tapered silver rune obelisks with pointed crystal finials
            Span<Vector2> poly = stackalloc Vector2[6];
            for (var s = -1; s <= 1; s += 2)
            {
                var cx = center.X + s * 3.4f * spread * u;
                var hw = 1.65f * u;
                var hh = 5.4f * u;
                var peak = 1.6f * u;
                poly[0] = new Vector2(cx, center.Y - hh - peak);
                poly[1] = new Vector2(cx + hw, center.Y - hh);
                poly[2] = new Vector2(cx + hw, center.Y + hh);
                poly[3] = new Vector2(cx, center.Y + hh + peak);
                poly[4] = new Vector2(cx - hw, center.Y + hh);
                poly[5] = new Vector2(cx - hw, center.Y - hh);
                draw.AddConvexPolyFilled(ref poly[0], poly.Length, bright);
                draw.AddLine(new Vector2(cx, center.Y - hh - peak), new Vector2(cx, center.Y + hh + peak), edge, MathF.Max(0.8f, 0.85f * scale));
            }
        }
    }

    /// <summary>
    /// Draws a sculpted diamond/octagonal silver rune hover/toggle halo behind secondary icons.
    /// </summary>
    public static void DrawArcaneButtonBackplate(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float hover,
        float press,
        float pulse,
        bool toggled,
        bool enabled)
    {
        if (!enabled)
        {
            return;
        }

        var min = center - new Vector2(radius);
        var max = center + new Vector2(radius);
        var chamfer = radius * 0.45f;

        if (toggled)
        {
            DrawOctagonFilled(draw, min, max, chamfer, ImGui.GetColorU32(new Vector4(PlatinumSilver.X, PlatinumSilver.Y, PlatinumSilver.Z, 0.24f + hover * 0.12f)));
            DrawOctagonStroke(draw, min, max, chamfer, ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, 0.88f)), 1.25f * scale);
        }
        else if (hover > 0.01f)
        {
            DrawOctagonFilled(draw, min, max, chamfer, ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, hover * 0.14f + press * 0.08f)));
            DrawOctagonStroke(draw, min, max, chamfer, ImGui.GetColorU32(new Vector4(PlatinumSilver.X, PlatinumSilver.Y, PlatinumSilver.Z, hover * 0.58f)), 1.0f * scale);
        }

        if (pulse > 0.01f)
        {
            var rp = 1f - pulse;
            var ease = 1f - (1f - rp) * (1f - rp) * (1f - rp);
            var r = radius * (0.85f + ease * 0.55f);
            DrawOctagonStroke(draw, center - new Vector2(r), center + new Vector2(r), r * 0.45f, ImGui.GetColorU32(new Vector4(MirrorSilver.X, MirrorSilver.Y, MirrorSilver.Z, pulse * 0.45f)), 1.1f * scale);
        }
    }

    /// <summary>
    /// Complete bespoke Forged-Silver Dragon-Rune icon suite replacing EVERY generic player icon.
    /// </summary>
    public static void DrawArcaneIcon(
        ImDrawListPtr draw,
        GptArcaneIcon icon,
        Vector2 center,
        float buttonSize,
        float scale,
        Vector4 color,
        float time)
    {
        var col = ImGui.GetColorU32(color);
        var glowCol = ImGui.GetColorU32(new Vector4(IceAstralGlow.X, IceAstralGlow.Y, IceAstralGlow.Z, color.W * 0.45f));
        var unit = buttonSize / 24f;
        var stroke = MathF.Max(1.25f, 1.55f * unit);

        switch (icon)
        {
            case GptArcaneIcon.Previous:
            case GptArcaneIcon.Next:
            {
                var dir = icon == GptArcaneIcon.Next ? 1f : -1f;
                // Faceted silver dragon-wing chevron blade + diamond-tipped silver rune bar
                var tip = center + new Vector2(dir * 4.8f * unit, 0f);
                var backTop = center + new Vector2(-dir * 6.8f * unit, -6.4f * unit);
                var backBot = center + new Vector2(-dir * 6.8f * unit, 6.4f * unit);
                var notch = center + new Vector2(-dir * 3.8f * unit, 0f);
                draw.AddTriangleFilled(backTop, tip, notch, col);
                draw.AddTriangleFilled(notch, tip, backBot, ImGui.GetColorU32(new Vector4(color.X * 0.85f, color.Y * 0.90f, color.Z, color.W)));

                // Slender tapered rune pillar with diamond ends
                var barX = center.X + dir * 7.2f * unit;
                draw.AddLine(new Vector2(barX, center.Y - 5.6f * unit), new Vector2(barX, center.Y + 5.6f * unit), col, MathF.Max(1.6f, 2.0f * unit));
                DrawCrystalDiamond(draw, new Vector2(barX, center.Y - 6.2f * unit), 1.7f * unit, col, 0.75f);
                DrawCrystalDiamond(draw, new Vector2(barX, center.Y + 6.2f * unit), 1.7f * unit, col, 0.75f);
                break;
            }

            case GptArcaneIcon.Play:
            {
                var tip = center + new Vector2(6.8f * unit, 0f);
                var top = center + new Vector2(-4.4f * unit, -6.6f * unit);
                var bot = center + new Vector2(-4.4f * unit, 6.6f * unit);
                var notch = center + new Vector2(-2.2f * unit, 0f);
                draw.AddTriangleFilled(top, tip, notch, col);
                draw.AddTriangleFilled(notch, tip, bot, ImGui.GetColorU32(new Vector4(color.X * 0.88f, color.Y * 0.92f, color.Z, color.W)));
                break;
            }

            case GptArcaneIcon.Pause:
            {
                for (var s = -1; s <= 1; s += 2)
                {
                    var cx = center.X + s * 3.4f * unit;
                    draw.AddLine(new Vector2(cx, center.Y - 6.2f * unit), new Vector2(cx, center.Y + 6.2f * unit), col, MathF.Max(2.2f, 2.8f * unit));
                    DrawCrystalDiamond(draw, new Vector2(cx, center.Y - 6.6f * unit), 1.8f * unit, col, 0.75f);
                    DrawCrystalDiamond(draw, new Vector2(cx, center.Y + 6.6f * unit), 1.8f * unit, col, 0.75f);
                }

                break;
            }

            case GptArcaneIcon.Back:
            {
                var tip = center + new Vector2(-6.2f * unit, 0f);
                draw.AddLine(center + new Vector2(6.4f * unit, 0f), tip, col, stroke);
                draw.AddTriangleFilled(tip, center + new Vector2(-1.4f * unit, -4.6f * unit), center + new Vector2(-3.2f * unit, 0f), col);
                draw.AddTriangleFilled(tip, center + new Vector2(-3.2f * unit, 0f), center + new Vector2(-1.4f * unit, 4.6f * unit), col);
                DrawCrystalDiamond(draw, center + new Vector2(6.4f * unit, 0f), 1.8f * unit, col);
                break;
            }

            case GptArcaneIcon.List:
            {
                // Arcane grimoire staves: 3 razor-tapered silver bars with 4-point diamond rune bullets
                for (var r = 0; r < 3; r++)
                {
                    var ry = center.Y + (r - 1) * 5.2f * unit;
                    DrawCrystalDiamond(draw, new Vector2(center.X - 6.8f * unit, ry), (r == 0 ? 2.4f : 1.75f) * unit, r == 0 ? col : glowCol, 0.85f);
                    if (r > 0)
                    {
                        DrawCrystalDiamond(draw, new Vector2(center.X - 6.8f * unit, ry), 1.65f * unit, col, 0.85f);
                    }

                    var x0 = center.X - 2.6f * unit;
                    var x1 = center.X + (r == 1 ? 8.2f : 7.0f) * unit;
                    draw.AddLine(new Vector2(x0, ry), new Vector2(x1, ry), col, MathF.Max(1.35f, 1.75f * unit));
                    DrawCrystalDiamond(draw, new Vector2(x1 + 0.6f * unit, ry), 1.15f * unit, col);
                }

                break;
            }

            case GptArcaneIcon.ModeCycle:
            case GptArcaneIcon.ModeSingle:
            {
                // Silver Ouroboros Twin-Crescent Dragon Ring
                var r = 6.4f * unit;
                draw.PathClear();
                draw.PathArcTo(center, r, -MathF.PI * 0.82f, -0.18f, 18);
                draw.PathStroke(col, ImDrawFlags.None, stroke);
                draw.PathClear();
                draw.PathArcTo(center, r, 0.32f, MathF.PI - 0.18f, 18);
                draw.PathStroke(col, ImDrawFlags.None, stroke);

                // Sharp dragon-blade arrowheads at crescent tips
                DrawSpearTip(draw, center + new Vector2(MathF.Cos(-0.12f) * r, MathF.Sin(-0.12f) * r), new Vector2(0.35f, 0.94f), 3.3f * unit, col);
                DrawSpearTip(draw, center + new Vector2(MathF.Cos(MathF.PI - 0.12f) * r, MathF.Sin(MathF.PI - 0.12f) * r), new Vector2(-0.35f, -0.94f), 3.3f * unit, col);

                if (icon == GptArcaneIcon.ModeSingle)
                {
                    // Sharp crystal rune "1" inside the ouroboros seal
                    draw.AddLine(center + new Vector2(0f, -3.0f * unit), center + new Vector2(0f, 3.2f * unit), col, MathF.Max(1.3f, 1.55f * unit));
                    draw.AddLine(center + new Vector2(-1.6f * unit, -1.6f * unit), center + new Vector2(0f, -3.2f * unit), col, MathF.Max(1.2f, 1.4f * unit));
                    DrawCrystalDiamond(draw, center + new Vector2(0f, 3.2f * unit), 1.3f * unit, col);
                }
                else
                {
                    DrawCrystalDiamond(draw, center, 2.0f * unit, glowCol);
                }

                break;
            }

            case GptArcaneIcon.ModeRandom:
            {
                // Crossed silver ley-line ribbons with star-spear arrowheads
                draw.PathClear();
                draw.PathLineTo(center + new Vector2(-7.2f * unit, -4.4f * unit));
                draw.PathBezierCubicCurveTo(
                    center + new Vector2(-2.2f * unit, -4.4f * unit),
                    center + new Vector2(1.4f * unit, 4.4f * unit),
                    center + new Vector2(6.4f * unit, 4.4f * unit),
                    16);
                draw.PathStroke(col, ImDrawFlags.None, stroke);

                draw.PathClear();
                draw.PathLineTo(center + new Vector2(-7.2f * unit, 4.4f * unit));
                draw.PathBezierCubicCurveTo(
                    center + new Vector2(-2.2f * unit, 4.4f * unit),
                    center + new Vector2(1.4f * unit, -4.4f * unit),
                    center + new Vector2(6.4f * unit, -4.4f * unit),
                    16);
                draw.PathStroke(col, ImDrawFlags.None, stroke);

                DrawSpearTip(draw, center + new Vector2(7.6f * unit, 4.4f * unit), new Vector2(1f, 0f), 3.3f * unit, col);
                DrawSpearTip(draw, center + new Vector2(7.6f * unit, -4.4f * unit), new Vector2(1f, 0f), 3.3f * unit, col);
                DrawCrystalDiamond(draw, center, 1.7f * unit, glowCol);
                break;
            }

            case GptArcaneIcon.ModeOrder:
            {
                // Twin aligned forged-silver rune spears
                for (var s = -1; s <= 1; s += 2)
                {
                    var y = center.Y + s * 3.6f * unit;
                    draw.AddLine(new Vector2(center.X - 7.2f * unit, y), new Vector2(center.X + 5.8f * unit, y), col, stroke);
                    DrawCrystalDiamond(draw, new Vector2(center.X - 7.2f * unit, y), 1.6f * unit, col);
                    DrawSpearTip(draw, new Vector2(center.X + 7.6f * unit, y), new Vector2(1f, 0f), 3.4f * unit, col);
                }

                break;
            }

            case GptArcaneIcon.Lock:
            case GptArcaneIcon.Unlock:
            {
                // Gothic-arched silver rune seal padlock with diamond shield body
                var unlocked = icon == GptArcaneIcon.Unlock;
                var archC = center + new Vector2(0f, (unlocked ? -4.4f : -3.6f) * unit);
                var archR = 3.5f * unit;
                draw.PathClear();
                draw.PathLineTo(new Vector2(archC.X - archR, center.Y - 0.8f * unit));
                draw.PathArcTo(archC, archR, MathF.PI, unlocked ? MathF.Tau - 0.55f : MathF.Tau, 18);
                if (!unlocked)
                {
                    draw.PathLineTo(new Vector2(archC.X + archR, center.Y - 0.8f * unit));
                }

                draw.PathStroke(col, ImDrawFlags.None, stroke);

                // Shield-cut silver lock body
                Span<Vector2> body = stackalloc Vector2[5];
                body[0] = center + new Vector2(-5.4f * unit, -0.8f * unit);
                body[1] = center + new Vector2(5.4f * unit, -0.8f * unit);
                body[2] = center + new Vector2(5.4f * unit, 4.6f * unit);
                body[3] = center + new Vector2(0f, 7.6f * unit);
                body[4] = center + new Vector2(-5.4f * unit, 4.6f * unit);
                draw.AddConvexPolyFilled(ref body[0], body.Length, col);
                DrawCrystalDiamond(
                    draw,
                    center + new Vector2(0f, 3.0f * unit),
                    2.1f * unit,
                    ColorPack.Rgba(ObsidianGlass, color.W));
                break;
            }

            case GptArcaneIcon.Settings:
            {
                // Signature 6-petal OpenAI Silver Astrolabe Seal (bespoke GPT settings glyph!)
                DrawOpenAiKnot(draw, center, 6.2f * unit, time * 0.22f, col, MathF.Max(1.1f, 1.35f * unit), glowCol);
                for (var i = 0; i < 6; i++)
                {
                    var a = i * (MathF.Tau / 6f) + time * 0.22f;
                    var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    DrawCrystalDiamond(draw, center + d * (7.6f * unit), 1.35f * unit, col);
                }

                break;
            }

            case GptArcaneIcon.Link:
            {
                // Arcane Silver Dragon Summoning Sigil (for standby vinyl quick-launch!)
                draw.AddCircle(center, 7.8f * unit, col, 32, stroke * 0.95f);
                DrawOpenAiKnot(draw, center, 5.4f * unit, time * 0.55f, col, MathF.Max(1.1f, 1.3f * unit), ColorPack.Rgba(MirrorSilver));
                for (var i = 0; i < 4; i++)
                {
                    var a = i * (MathF.PI * 0.5f);
                    var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
                    draw.AddLine(center + d * (7.6f * unit), center + d * (10.2f * unit), col, stroke * 0.85f);
                }

                break;
            }

            case GptArcaneIcon.Close:
            {
                // Crossed tapered silver twin-blades with glowing center crystal
                var d = 5.4f * unit;
                draw.AddLine(center + new Vector2(-d, -d), center + new Vector2(d, d), col, stroke);
                draw.AddLine(center + new Vector2(d, -d), center + new Vector2(-d, d), col, stroke);
                DrawCrystalDiamond(draw, center + new Vector2(-d, -d), 1.3f * unit, col);
                DrawCrystalDiamond(draw, center + new Vector2(d, d), 1.3f * unit, col);
                DrawCrystalDiamond(draw, center + new Vector2(d, -d), 1.3f * unit, col);
                DrawCrystalDiamond(draw, center + new Vector2(-d, d), 1.3f * unit, col);
                DrawCrystalDiamond(draw, center, 2.0f * unit, glowCol);
                break;
            }
        }
    }

    /// <summary>
    /// Bespoke Silver Lunar Chime-Horn speaker icon with radiating silver moonlight wave-crescents.
    /// </summary>
    public static void DrawArcaneSpeaker(
        ImDrawListPtr draw,
        Vector2 center,
        float scale,
        Vector4 color,
        bool muted,
        float volumeRatio)
    {
        var col = ColorPack.Rgba(color);
        var c = new Vector2(MathF.Round(center.X), MathF.Round(center.Y));

        // Faceted crystalline silver acoustic chalice
        Span<Vector2> horn = stackalloc Vector2[6];
        horn[0] = c + new Vector2(-7.0f * scale, 0f);
        horn[1] = c + new Vector2(-4.4f * scale, -2.8f * scale);
        horn[2] = c + new Vector2(1.4f * scale, -6.2f * scale);
        horn[3] = c + new Vector2(2.2f * scale, 0f);
        horn[4] = c + new Vector2(1.4f * scale, 6.2f * scale);
        horn[5] = c + new Vector2(-4.4f * scale, 2.8f * scale);
        draw.AddConvexPolyFilled(ref horn[0], horn.Length, col);
        draw.AddLine(c + new Vector2(-6.2f * scale, 0f), c + new Vector2(1.4f * scale, 0f), ColorPack.Rgba(ObsidianGlass, color.W * 0.45f), 0.9f * scale);

        if (muted)
        {
            var stroke = MathF.Max(1.35f, 1.55f * scale);
            draw.AddLine(c + new Vector2(3.8f * scale, -3.0f * scale), c + new Vector2(8.6f * scale, 3.0f * scale), col, stroke);
            draw.AddLine(c + new Vector2(8.6f * scale, -3.0f * scale), c + new Vector2(3.8f * scale, 3.0f * scale), col, stroke);
        }
        else if (volumeRatio > 0.01f)
        {
            var stroke = MathF.Max(1.25f, 1.4f * scale);
            var origin = c + new Vector2(1.5f * scale, 0f);
            draw.PathClear();
            draw.PathArcTo(origin, 3.8f * scale, -0.78f, 0.78f, 14);
            draw.PathStroke(col, ImDrawFlags.None, stroke);

            if (volumeRatio >= 0.45f)
            {
                var outerCol = ColorPack.Rgba(IceAstralGlow, color.W * 0.85f);
                draw.PathClear();
                draw.PathArcTo(origin, 6.6f * scale, -0.88f, 0.88f, 18);
                draw.PathStroke(outerCol, ImDrawFlags.None, stroke);
                DrawCrystalDiamond(draw, origin + new Vector2(6.6f * scale, 0f), 1.3f * scale, col);
            }
        }
    }

    /// <summary>
    /// Draws the signature 6-petal interwoven OpenAI silver knot sigil.
    /// </summary>
    public static void DrawOpenAiKnot(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float rotation,
        uint color,
        float thickness,
        uint? coreColor = null)
    {
        if (radius <= 1.2f)
        {
            return;
        }

        var stroke = MathF.Max(0.8f, thickness);
        var loopOffset = radius * 0.44f;
        var loopRx = radius * 0.46f;
        var loopRy = radius * 0.25f;
        const int segs = 10;
        Span<Vector2> petalPts = stackalloc Vector2[segs];

        for (var i = 0; i < 6; i++)
        {
            var baseAng = rotation + i * (MathF.Tau / 6f);
            var dir = new Vector2(MathF.Cos(baseAng), MathF.Sin(baseAng));
            var petalCenter = center + dir * loopOffset;
            var tilt = baseAng + 0.52f;
            var tc = MathF.Cos(tilt);
            var ts = MathF.Sin(tilt);

            for (var s = 0; s < segs; s++)
            {
                var a = s * (MathF.Tau / segs);
                var lx = MathF.Cos(a) * loopRx;
                var ly = MathF.Sin(a) * loopRy;
                petalPts[s] = petalCenter + new Vector2(lx * tc - ly * ts, lx * ts + ly * tc);
            }

            draw.AddPolyline(ref petalPts[0], segs, color, ImDrawFlags.Closed, stroke);
        }

        if (coreColor is { } core && radius >= 4.0f)
        {
            DrawCrystalDiamond(draw, center, radius * 0.22f, core);
        }
    }

    public static void DrawCrystalDiamond(ImDrawListPtr draw, Vector2 center, float radius, uint color, float aspect = 0.68f)
    {
        if (radius <= 0.6f)
        {
            return;
        }

        draw.AddQuadFilled(
            center + new Vector2(0f, -radius),
            center + new Vector2(radius * aspect, 0f),
            center + new Vector2(0f, radius),
            center + new Vector2(-radius * aspect, 0f),
            color);
    }

    public static void DrawFourPointSilverStar(ImDrawListPtr draw, Vector2 center, float radius, uint coreColor, uint glowColor, float rotation = 0f)
    {
        if (radius <= 0.8f)
        {
            return;
        }

        draw.AddCircleFilled(center, radius * 0.65f, glowColor, 8);
        var cos = MathF.Cos(rotation);
        var sin = MathF.Sin(rotation);
        Vector2 Rot(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos);

        var thin = radius * 0.22f;
        draw.AddQuadFilled(Rot(0f, -radius), Rot(thin, 0f), Rot(0f, radius), Rot(-thin, 0f), coreColor);
        draw.AddQuadFilled(Rot(-radius, 0f), Rot(0f, -thin), Rot(radius, 0f), Rot(0f, thin), coreColor);
    }

    public static void DrawTiltedOrbit(
        ImDrawListPtr draw,
        Vector2 center,
        float rx,
        float ry,
        float tiltRadians,
        uint color,
        float thickness,
        int segments = 32,
        float startAngle = 0f,
        float endAngle = MathF.Tau,
        bool closed = true)
    {
        var cos = MathF.Cos(tiltRadians);
        var sin = MathF.Sin(tiltRadians);
        var clampedSegs = Math.Clamp(segments, 4, 64);
        var ptCount = closed ? clampedSegs : clampedSegs + 1;
        Span<Vector2> pts = stackalloc Vector2[ptCount];
        for (var i = 0; i < ptCount; i++)
        {
            var a = startAngle + (endAngle - startAngle) * ((float)i / clampedSegs);
            var lx = MathF.Cos(a) * rx;
            var ly = MathF.Sin(a) * ry;
            pts[i] = center + new Vector2(lx * cos - ly * sin, lx * sin + ly * cos);
        }

        draw.AddPolyline(ref pts[0], ptCount, color, closed ? ImDrawFlags.Closed : ImDrawFlags.None, thickness);
    }

    /// <summary>
    /// Multi-layered rotating Bright-Silver Arcane Magic Circle (outer calibrated circle,
    /// counter-rotating inscribed hexagram star, inner 6-petal OpenAI silver sigil).
    /// When <paramref name="magicCircleTexture"/> is provided, renders the calibrated outer rings,
    /// 24 tick marks, and 6-petal knot as 1 rotated supersampled quad (4 vertices vs ~900).
    /// </summary>
    public static void DrawArcaneMagicCircle(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float time,
        float scale,
        float alpha,
        IDalamudTextureWrap? magicCircleTexture = null)
    {
        if (radius <= 8f || alpha <= 0.004f)
        {
            return;
        }

        var silverCol = ColorPack.Rgba(PlatinumSilver, alpha);
        var faintCol = ColorPack.Rgba(IceAstralGlow, alpha * 0.72f);

        if (magicCircleTexture is not null)
        {
            // Half-extent scaled so the baked ring (at 0.465 * 2 = 0.93 of texture width) maps 1:1 to `radius`.
            var halfExtent = radius / 0.93f;
            var rot = time * 0.065f;
            var cos = MathF.Cos(rot);
            var sin = MathF.Sin(rot);
            var right = new Vector2(cos, sin) * halfExtent;
            var down = new Vector2(-sin, cos) * halfExtent;
            draw.AddImageQuad(
                magicCircleTexture.Handle,
                center - right - down,
                center + right - down,
                center + right + down,
                center - right + down,
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
                silverCol);
        }
        else
        {
            // Fallback vector path when texture is unavailable
            draw.AddCircle(center, radius, silverCol, 40, 1.05f * scale);
            draw.AddCircle(center, radius * 0.90f, faintCol, 36, 0.8f * scale);
            const int ticks = 24;
            var tickRot = time * 0.055f;
            for (var i = 0; i < ticks; i++)
            {
                var a = tickRot + i * (MathF.Tau / ticks);
                var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
                draw.AddLine(center + d * (radius * 0.90f), center + d * radius, faintCol, (i % 4 == 0 ? 1.15f : 0.75f) * scale);
            }

            draw.AddCircle(center, radius * 0.48f, silverCol, 28, 0.95f * scale);
            DrawOpenAiKnot(draw, center, radius * 0.42f, time * 0.085f, silverCol, 1.35f * scale);
        }

        // Inscribed counter-rotating bright-silver Hexagram (two equilateral triangles = 6 vertices)
        var hexR = radius * 0.86f;
        var hexRot = -time * 0.065f;
        var hexThick = 0.95f * scale;
        const float step120 = MathF.Tau / 3f;
        for (var tri = 0; tri < 2; tri++)
        {
            var a0 = hexRot + tri * (MathF.PI / 3f);
            var a1 = a0 + step120;
            var a2 = a1 + step120;
            draw.AddTriangle(
                center + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * hexR,
                center + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * hexR,
                center + new Vector2(MathF.Cos(a2), MathF.Sin(a2)) * hexR,
                faintCol,
                hexThick);
        }
    }

    private static void DrawVerticalEclipseHalo(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float alpha,
        float time,
        float hoverEased,
        float activity,
        bool mirrored)
    {
        var shimmer = 0.5f + 0.5f * MathF.Sin(time * 1.8f);
        var brightAlpha = (0.68f + hoverEased * 0.22f + shimmer * 0.10f) * alpha;
        var glowCol = ColorPack.Rgba(IceAstralGlow, (0.20f + hoverEased * 0.12f) * alpha);
        var mainCol = ColorPack.Rgba(MirrorSilver, brightAlpha);
        var thinCol = ColorPack.Rgba(PlatinumSilver, 0.46f * alpha);

        // Soft outer luminous halo ring
        draw.AddCircle(center, radius, glowCol, 28, 5.2f * scale);
        draw.AddCircle(center, radius, mainCol, 28, 1.8f * scale);

        // Offset inner lunar crescent ring (gives sculptural forged-crescent thickness)
        var offset = new Vector2((mirrored ? 1f : -1f) * 3.8f * scale, 0f);
        draw.AddCircle(center + offset, radius * 0.94f, thinCol, 24, 1.0f * scale);

        // Counter-rotating faint arcane ticks outside the eclipse ring
        const int runes = 12;
        var rot = time * (0.14f + 0.10f * activity);
        for (var i = 0; i < runes; i++)
        {
            var a = rot + i * (MathF.Tau / runes);
            var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
            draw.AddLine(center + d * (radius + 2.5f * scale), center + d * (radius + (i % 3 == 0 ? 6.5f : 3.8f) * scale), thinCol, 0.95f * scale);
        }

        // Sharp needle-like vertical forged-silver spires top & bottom (proportionally refined)
        var spireTopLen = (12f + hoverEased * 4f) * scale;
        var spireBotLen = (10f + hoverEased * 3f) * scale;
        var hw = 2.4f * scale;
        draw.AddTriangleFilled(
            new Vector2(center.X, center.Y - radius - spireTopLen),
            new Vector2(center.X + hw, center.Y - radius + 2.5f * scale),
            new Vector2(center.X - hw, center.Y - radius + 2.5f * scale),
            mainCol);
        draw.AddTriangleFilled(
            new Vector2(center.X, center.Y + radius + spireBotLen),
            new Vector2(center.X + hw, center.Y + radius - 2.5f * scale),
            new Vector2(center.X - hw, center.Y + radius - 2.5f * scale),
            mainCol);
    }

    private static void DrawOctagonFilled(ImDrawListPtr draw, Vector2 min, Vector2 max, float chamfer, uint col)
    {
        var maxChamfer = MathF.Max(0f, MathF.Min(max.X - min.X, max.Y - min.Y) * 0.45f);
        var c = Math.Clamp(chamfer, 0f, maxChamfer);
        Span<Vector2> verts = stackalloc Vector2[8];
        verts[0] = new Vector2(min.X + c, min.Y);
        verts[1] = new Vector2(max.X - c, min.Y);
        verts[2] = new Vector2(max.X, min.Y + c);
        verts[3] = new Vector2(max.X, max.Y - c);
        verts[4] = new Vector2(max.X - c, max.Y);
        verts[5] = new Vector2(min.X + c, max.Y);
        verts[6] = new Vector2(min.X, max.Y - c);
        verts[7] = new Vector2(min.X, min.Y + c);
        draw.AddConvexPolyFilled(ref verts[0], verts.Length, col);
    }

    private static void DrawOctagonStroke(ImDrawListPtr draw, Vector2 min, Vector2 max, float chamfer, uint col, float thickness)
    {
        var maxChamfer = MathF.Max(0f, MathF.Min(max.X - min.X, max.Y - min.Y) * 0.45f);
        var c = Math.Clamp(chamfer, 0f, maxChamfer);
        Span<Vector2> verts = stackalloc Vector2[8];
        verts[0] = new Vector2(min.X + c, min.Y);
        verts[1] = new Vector2(max.X - c, min.Y);
        verts[2] = new Vector2(max.X, min.Y + c);
        verts[3] = new Vector2(max.X, max.Y - c);
        verts[4] = new Vector2(max.X - c, max.Y);
        verts[5] = new Vector2(min.X + c, max.Y);
        verts[6] = new Vector2(min.X, max.Y - c);
        verts[7] = new Vector2(min.X, min.Y + c);
        draw.AddPolyline(ref verts[0], verts.Length, col, ImDrawFlags.Closed, thickness);
    }

    private static void DrawSpearTip(ImDrawListPtr draw, Vector2 tip, Vector2 dir, float size, uint col)
    {
        var len = dir.Length();
        if (len <= 0.0001f)
        {
            return;
        }

        var d = dir / len;
        var p = new Vector2(-d.Y, d.X);
        var back = tip - d * size;
        var notch = tip - d * (size * 0.58f);
        var wing = size * 0.62f;
        draw.AddTriangleFilled(tip, back + p * wing, notch, col);
        draw.AddTriangleFilled(tip, notch, back - p * wing, col);
    }
}
