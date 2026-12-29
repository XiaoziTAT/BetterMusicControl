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

internal enum JokebearDoodleIcon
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
/// "自嘲熊绘本" (Jokebear Sketchbook) — Hand-drawn Japanese doodle bear skin blending
/// retro pastel-pop cute window chrome (pastel pink header bar + crisp mint-cream canvas
/// + chunky dark marker outlines &amp; comic offset shadows) with FIVE completely distinct
/// die-cut white-bordered Jokebear poses (zero pose reuse across any mode):
/// - Expanded Controls: wearing pastel-pink headphones, arms raised vibing with notes
/// - Lyrics Mode: lounging flat on tummy resting chin on paws with a floating heart &amp; note
/// - Mini Vinyl Mode: peeking playfully over the sketch vinyl rim with sky-blue bow
/// - Playlist Top-Right: sitting cheerfully hugging a pastel-mint &amp; pink songbook
/// - Playlist Bottom-Left: cozy huddled bear + tiny blue-cap snowman buddy
/// - Complete bespoke hand-drawn marker buttons (bear-ear play/pause button, tactile
///   sticker pills, doodle icons, and miniature bear-head progress knob).
/// </summary>
internal sealed class JokebearSkinAssets : IDisposable
{
    // Hand-drawn sketchbook & retro pastel-pop palette
    public static readonly Vector4 InkBlack = new(0.137f, 0.122f, 0.125f, 1f);      // #231F20 marker charcoal ink
    public static readonly Vector4 PencilGray = new(0.408f, 0.365f, 0.376f, 1f);    // #685D60 warm pencil secondary ink
    public static readonly Vector4 PaperCream = new(1.000f, 0.992f, 0.976f, 1f);    // #FFFDF9 milk-white sketchbook paper
    public static readonly Vector4 WindowChrome = new(0.953f, 0.941f, 0.945f, 1f);  // #F3F0F1 retro pastel window frame
    public static readonly Vector4 PastelPink = new(1.000f, 0.655f, 0.776f, 1f);    // #FFA7C6 retro pink header strip
    public static readonly Vector4 BlushCoral = new(0.949f, 0.373f, 0.545f, 1f);     // #F25F8B strawberry accent
    public static readonly Vector4 MintBody = new(0.667f, 0.914f, 0.929f, 1f);      // #AAE9ED retro pastel mint band
    public static readonly Vector4 SoftMint = new(0.902f, 0.976f, 0.980f, 1f);      // #E6F9FA high-readability mint paper
    public static readonly Vector4 ButterYellow = new(1.000f, 0.910f, 0.569f, 1f);  // #FFE891 cozy hover buttercream
    public static readonly Vector4 SkyRibbon = new(0.647f, 0.859f, 1.000f, 1f);     // #A5DBFF sky-blue bow & heart accent
    public static readonly Vector4 SketchVinyl = new(0.996f, 0.988f, 0.969f, 1f);   // #FEFDF7 sketchbook paper disc

    public const float ControlsAspect = 419f / 440f;
    public const float LyricsAspect = 440f / 349f;
    public const float MiniAspect = 386f / 400f;
    public const float PlaylistAspect = 338f / 420f;
    public const float BuddyAspect = 420f / 337f;

    private const int DotGridTileSize = 512;
    private const int DotGridCellsPerTile = 16;
    private const int DashedHaloSize = 256;
    private const float DashedHaloRadiusRatio = 0.44f;
    private const int DoodleIconCount = 15;
    private const int DoodleIconCellSize = 64;

    private readonly ITextureProvider textureProvider;
    private readonly ISharedImmediateTexture controlsBear;
    private readonly ISharedImmediateTexture lyricsBear;
    private readonly ISharedImmediateTexture miniBear;
    private readonly ISharedImmediateTexture playlistBear;
    private readonly ISharedImmediateTexture buddyBear;
    private IDalamudTextureWrap? dotGridTexture;
    private IDalamudTextureWrap? dashedHaloTexture;
    private IDalamudTextureWrap? doodleIconAtlas;
    private byte[]? pendingDotGridRgba;
    private byte[]? pendingDashedHaloRgba;
    private byte[]? pendingDoodleIconAtlasRgba;
    private int prebakeStarted;
    private bool dotGridUploadAttempted;
    private bool dashedHaloUploadAttempted;
    private bool doodleIconAtlasUploadAttempted;
    private volatile bool disposed;

    public JokebearSkinAssets(ITextureProvider textureProvider)
    {
        this.textureProvider = textureProvider;
        var assembly = typeof(JokebearSkinAssets).Assembly;
        controlsBear = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.jokebear_controls.png");
        lyricsBear = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.jokebear_lyrics.png");
        miniBear = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.jokebear_mini.png");
        playlistBear = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.jokebear_playlist.png");
        buddyBear = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.jokebear_buddy.png");
    }

    private void EnsureBackgroundPrebakeStarted()
    {
        if (disposed || Interlocked.CompareExchange(ref prebakeStarted, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            if (disposed)
            {
                return;
            }

            Volatile.Write(ref pendingDotGridRgba, BuildPrebakedDotGridRgba());
            if (disposed)
            {
                return;
            }

            Volatile.Write(ref pendingDashedHaloRgba, BuildPrebakedDashedHaloRgba());
            if (disposed)
            {
                return;
            }

            Volatile.Write(ref pendingDoodleIconAtlasRgba, BuildPrebakedDoodleIconAtlasRgba());
        });
    }

    public IDalamudTextureWrap? GetDotGridTexture()
    {
        if (disposed)
        {
            return null;
        }

        if (dotGridTexture is not null)
        {
            return dotGridTexture;
        }

        if (!dotGridUploadAttempted)
        {
            EnsureBackgroundPrebakeStarted();
            var bytes = Interlocked.Exchange(ref pendingDotGridRgba, null);
            if (bytes is not null)
            {
                dotGridUploadAttempted = true;
                dotGridTexture = UploadRgbaSafe(textureProvider, DotGridTileSize, DotGridTileSize, bytes, "BMC.JokebearDotGrid");
            }
        }

        return dotGridTexture;
    }

    public IDalamudTextureWrap? GetDashedHaloTexture()
    {
        if (disposed)
        {
            return null;
        }

        if (dashedHaloTexture is not null)
        {
            return dashedHaloTexture;
        }

        if (!dashedHaloUploadAttempted)
        {
            EnsureBackgroundPrebakeStarted();
            var bytes = Interlocked.Exchange(ref pendingDashedHaloRgba, null);
            if (bytes is not null)
            {
                dashedHaloUploadAttempted = true;
                dashedHaloTexture = UploadRgbaSafe(textureProvider, DashedHaloSize, DashedHaloSize, bytes, "BMC.JokebearDashedHalo");
            }
        }

        return dashedHaloTexture;
    }

    public IDalamudTextureWrap? GetDoodleIconAtlas()
    {
        if (disposed)
        {
            return null;
        }

        if (doodleIconAtlas is not null)
        {
            return doodleIconAtlas;
        }

        if (!doodleIconAtlasUploadAttempted)
        {
            EnsureBackgroundPrebakeStarted();
            var bytes = Interlocked.Exchange(ref pendingDoodleIconAtlasRgba, null);
            if (bytes is not null)
            {
                doodleIconAtlasUploadAttempted = true;
                doodleIconAtlas = UploadRgbaSafe(
                    textureProvider,
                    DoodleIconCellSize * DoodleIconCount,
                    DoodleIconCellSize,
                    bytes,
                    "BMC.JokebearDoodleIcons");
            }
        }

        return doodleIconAtlas;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Interlocked.Exchange(ref pendingDotGridRgba, null);
        Interlocked.Exchange(ref pendingDashedHaloRgba, null);
        Interlocked.Exchange(ref pendingDoodleIconAtlasRgba, null);
        DisposeWrapSafe(ref dotGridTexture);
        DisposeWrapSafe(ref dashedHaloTexture);
        DisposeWrapSafe(ref doodleIconAtlas);
    }

    private static IDalamudTextureWrap? UploadRgbaSafe(
        ITextureProvider provider,
        int width,
        int height,
        byte[] rgba,
        string debugName)
    {
        try
        {
            return provider.CreateFromRaw(
                RawImageSpecification.Rgba32(width, height),
                rgba,
                debugName);
        }
        catch
        {
            return null;
        }
    }

    private static void DisposeWrapSafe(ref IDalamudTextureWrap? wrap)
    {
        if (wrap is null)
        {
            return;
        }

        try
        {
            wrap.Dispose();
        }
        catch
        {
        }

        wrap = null;
    }

    /// <summary>
    /// Pre-bakes a 16x16 analytical AA dot-grid tile into pure-white straight-alpha RGBA32 so
    /// DrawDoodleWindowCard renders the sketchbook dot grid in 1-4 AddImage calls (UV in [0,1])
    /// instead of ~600-800 per-frame AddCircleFilled P/Invokes.
    /// </summary>
    private static byte[]? BuildPrebakedDotGridRgba()
    {
        const int size = DotGridTileSize;
        const float cell = (float)size / DotGridCellsPerTile; // 32px
        const float dotOffset = cell * 0.7f;
        const float dotRadius = 1.65f;

        try
        {
            var rgba = new byte[size * size * 4];
            for (var cy = 0; cy < DotGridCellsPerTile; cy++)
            {
                var centerY = cy * cell + dotOffset;
                var minY = Math.Max(0, (int)MathF.Floor(centerY - dotRadius - 1.5f));
                var maxY = Math.Min(size - 1, (int)MathF.Ceiling(centerY + dotRadius + 1.5f));
                for (var cx = 0; cx < DotGridCellsPerTile; cx++)
                {
                    var centerX = cx * cell + dotOffset;
                    var minX = Math.Max(0, (int)MathF.Floor(centerX - dotRadius - 1.5f));
                    var maxX = Math.Min(size - 1, (int)MathF.Ceiling(centerX + dotRadius + 1.5f));

                    for (var py = minY; py <= maxY; py++)
                    {
                        var dy = (py + 0.5f) - centerY;
                        var rowBase = py * size * 4;
                        for (var px = minX; px <= maxX; px++)
                        {
                            var dx = (px + 0.5f) - centerX;
                            var dist = MathF.Sqrt(dx * dx + dy * dy);
                            var cov = Math.Clamp(dotRadius + 0.5f - dist, 0f, 1f);
                            if (cov <= 0f)
                            {
                                continue;
                            }

                            var idx = rowBase + px * 4;
                            var a = (byte)Math.Clamp((int)MathF.Round(cov * 255f), 0, 255);
                            if (a > rgba[idx + 3])
                            {
                                rgba[idx] = 255;
                                rgba[idx + 1] = 255;
                                rgba[idx + 2] = 255;
                                rgba[idx + 3] = a;
                            }
                        }
                    }
                }
            }

            return rgba;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Pre-bakes the 16-dash rotating comic vinyl halo ring into a single 256x256 pure-white
    /// straight-alpha RGBA32 texture so DrawDoodleVinylHalo emits 1 rotated quad instead of 48 P/Invokes.
    /// </summary>
    private static byte[]? BuildPrebakedDashedHaloRgba()
    {
        const int size = DashedHaloSize;
        const float cx = size * 0.5f;
        const float cy = size * 0.5f;
        const float r = size * DashedHaloRadiusRatio;
        const int dashes = 16;

        try
        {
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using var pen = new Pen(Color.White, 4.1f)
                {
                    StartCap = LineCap.Flat,
                    EndCap = LineCap.Flat,
                };

                var sweepDeg = (360f / dashes) * 0.46f;
                for (var i = 0; i < dashes; i++)
                {
                    var startDeg = i * (360f / dashes);
                    g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, startDeg, sweepDeg);
                }
            }

            return ExtractBitmapAlphaToWhiteRgba(bmp);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Pre-bakes all 15 hand-drawn marker doodle icons into a 960x64 pure-white straight-alpha
    /// RGBA32 horizontal atlas so each button icon renders in 1 AddImage call instead of 10-30 P/Invokes.
    /// </summary>
    private static byte[]? BuildPrebakedDoodleIconAtlasRgba()
    {
        const int cell = DoodleIconCellSize;
        const int width = cell * DoodleIconCount;
        const int height = cell;
        const float unit = cell / 24f;
        const float stroke = 2.25f * unit;

        try
        {
            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using var brush = new SolidBrush(Color.White);
                using var mainPen = new Pen(Color.White, stroke)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round,
                };

                static void FillRoundRect(Graphics gr, Brush br, float x, float y, float w, float h, float rad)
                {
                    var d = MathF.Min(rad * 2f, MathF.Min(w, h));
                    using var path = new GraphicsPath();
                    path.AddArc(x, y, d, d, 180, 90);
                    path.AddArc(x + w - d, y, d, d, 270, 90);
                    path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
                    path.AddArc(x, y + h - d, d, d, 90, 90);
                    path.CloseFigure();
                    gr.FillPath(br, path);
                }

                static void DrawHeartGlyph(Graphics gr, Brush br, float hx, float hy, float size)
                {
                    var r = size * 0.54f;
                    var lx = hx - r * 0.78f;
                    var ly = hy - r * 0.25f;
                    var rx = hx + r * 0.78f;
                    var ry = ly;
                    gr.FillEllipse(br, lx - r, ly - r, r * 2f, r * 2f);
                    gr.FillEllipse(br, rx - r, ry - r, r * 2f, r * 2f);
                    gr.FillPolygon(br,
                    [
                        new PointF(lx - r * 0.82f, ly + r * 0.35f),
                        new PointF(rx + r * 0.82f, ry + r * 0.35f),
                        new PointF(hx, hy + size * 0.92f),
                    ]);
                }

                for (var i = 0; i < DoodleIconCount; i++)
                {
                    var cx = i * cell + cell * 0.5f;
                    var cy = cell * 0.5f;
                    switch ((JokebearDoodleIcon)i)
                    {
                        case JokebearDoodleIcon.Previous:
                        {
                            FillRoundRect(g, brush, cx - 8.0f * unit, cy - 6.4f * unit, 2.8f * unit, 12.8f * unit, 1.4f * unit);
                            var tri = new[]
                            {
                                new PointF(cx - 3.2f * unit, cy),
                                new PointF(cx + 6.8f * unit, cy - 6.2f * unit),
                                new PointF(cx + 6.8f * unit, cy + 6.2f * unit),
                            };
                            using var p = new Pen(Color.White, stroke * 0.72f) { LineJoin = LineJoin.Round };
                            g.FillPolygon(brush, tri);
                            g.DrawPolygon(p, tri);
                            break;
                        }

                        case JokebearDoodleIcon.Next:
                        {
                            var tri = new[]
                            {
                                new PointF(cx - 6.8f * unit, cy - 6.2f * unit),
                                new PointF(cx - 6.8f * unit, cy + 6.2f * unit),
                                new PointF(cx + 3.2f * unit, cy),
                            };
                            using var p = new Pen(Color.White, stroke * 0.72f) { LineJoin = LineJoin.Round };
                            g.FillPolygon(brush, tri);
                            g.DrawPolygon(p, tri);
                            FillRoundRect(g, brush, cx + 5.2f * unit, cy - 6.4f * unit, 2.8f * unit, 12.8f * unit, 1.4f * unit);
                            break;
                        }

                        case JokebearDoodleIcon.Play:
                        {
                            var tri = new[]
                            {
                                new PointF(cx - 4.0f * unit, cy - 6.6f * unit),
                                new PointF(cx - 4.0f * unit, cy + 6.6f * unit),
                                new PointF(cx + 7.4f * unit, cy),
                            };
                            using var p = new Pen(Color.White, stroke * 0.75f) { LineJoin = LineJoin.Round };
                            g.FillPolygon(brush, tri);
                            g.DrawPolygon(p, tri);
                            break;
                        }

                        case JokebearDoodleIcon.Pause:
                        {
                            FillRoundRect(g, brush, cx - 5.8f * unit, cy - 6.6f * unit, 4.0f * unit, 13.2f * unit, 1.8f * unit);
                            FillRoundRect(g, brush, cx + 1.8f * unit, cy - 6.6f * unit, 4.0f * unit, 13.2f * unit, 1.8f * unit);
                            break;
                        }

                        case JokebearDoodleIcon.Back:
                        {
                            var tip = new PointF(cx - 5.4f * unit, cy);
                            g.DrawLine(mainPen, new PointF(cx + 5.8f * unit, cy), tip);
                            g.DrawLine(mainPen, new PointF(cx - 0.8f * unit, cy - 4.4f * unit), tip);
                            g.DrawLine(mainPen, new PointF(cx - 0.8f * unit, cy + 4.4f * unit), tip);
                            break;
                        }

                        case JokebearDoodleIcon.List:
                        {
                            DrawHeartGlyph(g, brush, cx - 5.6f * unit, cy - 4.4f * unit, 2.75f * unit);
                            using var p = new Pen(Color.White, stroke * 0.95f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            g.DrawLine(p, cx - 0.8f * unit, cy - 4.4f * unit, cx + 7.0f * unit, cy - 4.4f * unit);
                            g.DrawLine(p, cx - 6.6f * unit, cy + 0.4f * unit, cx + 7.0f * unit, cy + 0.4f * unit);
                            g.DrawLine(p, cx - 6.6f * unit, cy + 5.2f * unit, cx + 4.6f * unit, cy + 5.2f * unit);
                            break;
                        }

                        case JokebearDoodleIcon.ModeCycle:
                        case JokebearDoodleIcon.ModeSingle:
                        {
                            var rx = 6.4f * unit;
                            var ry = 4.2f * unit;
                            var topY = cy - ry;
                            var botY = cy + ry;
                            using var pLine = new Pen(Color.White, stroke * 0.92f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            using var pArr = new Pen(Color.White, stroke * 0.88f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            g.DrawLine(pLine, cx - rx * 0.65f, topY, cx + rx * 0.72f, topY);
                            g.DrawLine(pLine, cx + rx * 0.65f, botY, cx - rx * 0.72f, botY);
                            g.DrawArc(pLine, (cx - rx * 0.65f) - ry, cy - ry, ry * 2f, ry * 2f, 117f, 153f);
                            g.DrawArc(pLine, (cx + rx * 0.65f) - ry, cy - ry, ry * 2f, ry * 2f, -63f, 153f);
                            var aTopX = cx + rx * 0.72f;
                            g.DrawLine(pArr, aTopX - 2.6f * unit, topY - 2.4f * unit, aTopX, topY);
                            g.DrawLine(pArr, aTopX - 2.6f * unit, topY + 2.4f * unit, aTopX, topY);
                            var aBotX = cx - rx * 0.72f;
                            g.DrawLine(pArr, aBotX + 2.6f * unit, botY - 2.4f * unit, aBotX, botY);
                            g.DrawLine(pArr, aBotX + 2.6f * unit, botY + 2.4f * unit, aBotX, botY);
                            if ((JokebearDoodleIcon)i == JokebearDoodleIcon.ModeSingle)
                            {
                                using var p1 = new Pen(Color.White, stroke * 0.90f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                                using var p2 = new Pen(Color.White, stroke * 0.80f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                                g.DrawLine(p1, cx, cy - 2.4f * unit, cx, cy + 2.5f * unit);
                                g.DrawLine(p2, cx - 1.6f * unit, cy - 1.2f * unit, cx, cy - 2.4f * unit);
                            }

                            break;
                        }

                        case JokebearDoodleIcon.ModeRandom:
                        {
                            using var pCurve = new Pen(Color.White, stroke * 0.92f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            using var pArr = new Pen(Color.White, stroke * 0.85f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            var pA0 = new PointF(cx - 6.6f * unit, cy - 3.6f * unit);
                            var pA1 = new PointF(cx + 6.4f * unit, cy + 3.6f * unit);
                            var pB0 = new PointF(cx - 6.6f * unit, cy + 3.6f * unit);
                            var pB1 = new PointF(cx + 6.4f * unit, cy - 3.6f * unit);
                            g.DrawBezier(pCurve, pA0, new PointF(cx - 1.5f * unit, cy - 3.6f * unit), new PointF(cx + 1.5f * unit, cy + 3.6f * unit), pA1);
                            g.DrawBezier(pCurve, pB0, new PointF(cx - 1.5f * unit, cy + 3.6f * unit), new PointF(cx + 1.5f * unit, cy - 3.6f * unit), pB1);
                            g.DrawLine(pArr, pA1.X - 2.6f * unit, pA1.Y - 2.2f * unit, pA1.X, pA1.Y);
                            g.DrawLine(pArr, pA1.X - 2.6f * unit, pA1.Y + 2.0f * unit, pA1.X, pA1.Y);
                            g.DrawLine(pArr, pB1.X - 2.6f * unit, pB1.Y - 2.0f * unit, pB1.X, pB1.Y);
                            g.DrawLine(pArr, pB1.X - 2.6f * unit, pB1.Y + 2.2f * unit, pB1.X, pB1.Y);
                            break;
                        }

                        case JokebearDoodleIcon.ModeOrder:
                        {
                            var y1 = cy - 3.4f * unit;
                            var y2 = cy + 3.4f * unit;
                            var lX = cx - 6.8f * unit;
                            var rX = cx + 6.4f * unit;
                            using var pLine = new Pen(Color.White, stroke * 0.92f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            using var pArr = new Pen(Color.White, stroke * 0.85f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            g.DrawLine(pLine, lX, y1, rX, y1);
                            g.DrawLine(pArr, rX - 2.6f * unit, y1 - 2.3f * unit, rX, y1);
                            g.DrawLine(pArr, rX - 2.6f * unit, y1 + 2.3f * unit, rX, y1);
                            g.DrawLine(pLine, lX, y2, rX, y2);
                            g.DrawLine(pArr, rX - 2.6f * unit, y2 - 2.3f * unit, rX, y2);
                            g.DrawLine(pArr, rX - 2.6f * unit, y2 + 2.3f * unit, rX, y2);
                            break;
                        }

                        case JokebearDoodleIcon.Lock:
                        case JokebearDoodleIcon.Unlock:
                        {
                            var isLock = (JokebearDoodleIcon)i == JokebearDoodleIcon.Lock;
                            var scY = cy + (isLock ? -3.2f : -3.9f) * unit;
                            var sr = 3.2f * unit;
                            using var pLock = new Pen(Color.White, stroke * 0.95f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            using var path = new GraphicsPath();
                            path.AddLine(cx - sr, cy - 0.6f * unit, cx - sr, scY);
                            path.AddArc(cx - sr, scY - sr, sr * 2f, sr * 2f, 180f, isLock ? 180f : (180f - 31.5f));
                            if (isLock)
                            {
                                path.AddLine(cx + sr, scY, cx + sr, cy - 0.6f * unit);
                            }

                            g.DrawPath(pLock, path);
                            FillRoundRect(g, brush, cx - 5.2f * unit, cy - 0.8f * unit, 10.4f * unit, 7.2f * unit, 2.4f * unit);
                            break;
                        }

                        case JokebearDoodleIcon.Settings:
                        {
                            using var pGear = new Pen(Color.White, stroke * 0.95f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            var gr = 4.0f * unit;
                            g.DrawEllipse(pGear, cx - gr, cy - gr, gr * 2f, gr * 2f);
                            for (var k = 0; k < 6; k++)
                            {
                                var ang = k * (MathF.Tau / 6f);
                                var dx = MathF.Cos(ang);
                                var dy = MathF.Sin(ang);
                                g.DrawLine(pGear, cx + dx * 4.8f * unit, cy + dy * 4.8f * unit, cx + dx * 6.8f * unit, cy + dy * 6.8f * unit);
                            }

                            break;
                        }

                        case JokebearDoodleIcon.Link:
                        {
                            var headLX = cx - 4.2f * unit;
                            var headLY = cy + 4.4f * unit;
                            var headRX = cx + 4.0f * unit;
                            var headRY = cy + 2.6f * unit;
                            var topLX = cx - 2.2f * unit;
                            var topLY = cy - 5.0f * unit;
                            var topRX = cx + 6.0f * unit;
                            var topRY = cy - 6.8f * unit;
                            var hr = 2.6f * unit;
                            g.FillEllipse(brush, headLX - hr, headLY - hr, hr * 2f, hr * 2f);
                            g.FillEllipse(brush, headRX - hr, headRY - hr, hr * 2f, hr * 2f);
                            using var pStem = new Pen(Color.White, stroke * 0.95f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            using var pBeam = new Pen(Color.White, stroke * 1.15f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                            g.DrawLine(pStem, headLX + 2.0f * unit, headLY - 0.4f * unit, topLX, topLY);
                            g.DrawLine(pStem, headRX + 2.0f * unit, headRY - 0.4f * unit, topRX, topRY);
                            g.DrawLine(pBeam, topLX, topLY, topRX, topRY);
                            break;
                        }

                        case JokebearDoodleIcon.Close:
                        {
                            var d = 4.4f * unit;
                            g.DrawLine(mainPen, cx - d, cy - d, cx + d, cy + d);
                            g.DrawLine(mainPen, cx + d, cy - d, cx - d, cy + d);
                            break;
                        }
                    }
                }
            }

            return ExtractBitmapAlphaToWhiteRgba(bmp);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ExtractBitmapAlphaToWhiteRgba(Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[w * h * 4];
            var stride = data.Stride;
            if (stride == w * 4)
            {
                Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            }
            else
            {
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), bgra, y * w * 4, w * 4);
                }
            }

            var rgba = new byte[w * h * 4];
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

    /// <summary>
    /// POSE 1 (Expanded Controls): Headphones Jokebear bouncing joyfully on the outer right corner.
    /// </summary>
    public void DrawControlsBear(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float alpha,
        float time,
        float activity,
        bool mirrored)
    {
        if (alpha <= 0.005f || cardSize.X < 40f || cardSize.Y < 40f)
        {
            return;
        }

        var tex = controlsBear.GetWrapOrDefault();
        if (tex is null || tex.Height <= 0)
        {
            return;
        }

        var aspect = (float)tex.Width / tex.Height;
        var baseH = Math.Clamp(cardSize.Y * 0.86f, 84f * scale, 146f * scale);
        var bounce = -MathF.Abs(MathF.Sin(time * 3.1f)) * 3.0f * scale * (0.28f + 0.72f * activity);
        var tilt = MathF.Sin(time * 2.2f) * 0.042f * (0.30f + 0.70f * activity);
        var drawW = baseH * aspect;
        var bottomY = cardPos.Y + cardSize.Y + 4f * scale + bounce;
        var centerX = mirrored
            ? cardPos.X - drawW * 0.04f
            : cardPos.X + cardSize.X + drawW * 0.04f;
        var center = new Vector2(centerX, bottomY - baseH * 0.5f);

        DrawStickerQuad(draw, tex.Handle, center, drawW, baseH, alpha, flipHorizontal: mirrored, tiltRadians: mirrored ? -tilt : tilt, scale);
    }

    /// <summary>
    /// POSE 2 (Lyrics Mode): Lounging tummy-flat Jokebear resting its chin on the top-right roof edge.
    /// </summary>
    public void DrawLyricsBear(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float alpha,
        float time,
        float activity,
        bool mirrored)
    {
        if (alpha <= 0.005f || cardSize.X < 40f || cardSize.Y < 40f)
        {
            return;
        }

        var tex = lyricsBear.GetWrapOrDefault();
        if (tex is null || tex.Width <= 0)
        {
            return;
        }

        var aspect = (float)tex.Height / tex.Width;
        var drawW = Math.Clamp(cardSize.X * 0.21f, 82f * scale, 108f * scale);
        var drawH = drawW * aspect;
        var bob = -MathF.Abs(MathF.Sin(time * 2.0f)) * 1.5f * scale * (0.25f + 0.75f * activity);
        var tilt = MathF.Sin(time * 1.3f) * 0.018f * (0.25f + 0.75f * activity);
        var centerX = mirrored
            ? cardPos.X + 74f * scale
            : cardPos.X + cardSize.X - 74f * scale;
        var bottomY = cardPos.Y + 12f * scale + bob;
        var center = new Vector2(centerX, bottomY - drawH * 0.5f);

        DrawStickerQuad(draw, tex.Handle, center, drawW, drawH, alpha, flipHorizontal: mirrored, tiltRadians: tilt, scale);
    }

    /// <summary>
    /// POSE 3 (Mini Vinyl Mode): Peeking Jokebear with sky-blue bow gripping the top rim of the spinning vinyl.
    /// </summary>
    public void DrawMiniBear(
        ImDrawListPtr draw,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float alpha,
        float time,
        float activity)
    {
        if (alpha <= 0.005f || vinylDiameter < 20f)
        {
            return;
        }

        var tex = miniBear.GetWrapOrDefault();
        if (tex is null || tex.Height <= 0)
        {
            return;
        }

        var aspect = (float)tex.Width / tex.Height;
        var popScale = 0.86f + 0.14f * alpha;
        var drawH = Math.Clamp(vinylDiameter * 0.84f, 56f * scale, 134f * scale) * popScale;
        var drawW = drawH * aspect;
        var bob = -MathF.Abs(MathF.Sin(time * 2.4f)) * 1.9f * scale * (0.25f + 0.75f * activity);
        var sway = MathF.Sin(time * 1.45f) * 0.032f * (0.25f + 0.75f * activity);
        var center = new Vector2(
            vinylCenter.X,
            vinylCenter.Y - vinylDiameter * 0.44f - drawH * 0.25f + bob);

        DrawStickerQuad(draw, tex.Handle, center, drawW, drawH, alpha, flipHorizontal: false, tiltRadians: sway, scale);
    }

    /// <summary>
    /// POSE 4 + POSE 5 (Playlist Window):
    /// - Top-Right corner: Sitting songbook Jokebear perched over the retro pink titlebar corner.
    /// - Bottom-Left corner: Cozy huddled Jokebear &amp; tiny blue-cap buddy hugging the lower-left frame.
    /// </summary>
    public void DrawPlaylistBears(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        float scale,
        float time,
        bool playing)
    {
        var activity = playing ? 1f : 0.25f;

        // Top-right sticker: songbook bear (Pose 4)
        var topTex = playlistBear.GetWrapOrDefault();
        if (topTex is not null && topTex.Height > 0)
        {
            var aspect = (float)topTex.Width / topTex.Height;
            var h = Math.Clamp(cardSize.X * 0.22f, 74f * scale, 96f * scale);
            var w = h * aspect;
            var bob = -MathF.Abs(MathF.Sin(time * 2.2f)) * 1.5f * scale * activity;
            var tilt = MathF.Sin(time * 1.4f) * 0.024f * activity;
            var center = new Vector2(
                cardPos.X + cardSize.X - w * 0.26f,
                cardPos.Y - h * 0.22f + bob);
            DrawStickerQuad(draw, topTex.Handle, center, w, h, 1f, flipHorizontal: false, tiltRadians: tilt, scale);
        }

        // Bottom-left sticker: huddled bear + blue-cap buddy (Pose 5)
        var botTex = buddyBear.GetWrapOrDefault();
        if (botTex is not null && botTex.Width > 0)
        {
            var aspect = (float)botTex.Height / botTex.Width;
            var w = Math.Clamp(cardSize.X * 0.24f, 78f * scale, 102f * scale);
            var h = w * aspect;
            var shiver = MathF.Sin(time * (playing ? 10.5f : 5.5f)) * (playing ? 0.85f : 0.35f) * scale;
            var center = new Vector2(
                cardPos.X + w * 0.16f + shiver,
                cardPos.Y + cardSize.Y - h * 0.22f);
            DrawStickerQuad(draw, botTex.Handle, center, w, h, 1f, flipHorizontal: false, tiltRadians: -0.02f, scale);
        }
    }

    private static void DrawStickerQuad(
        ImDrawListPtr draw,
        ImTextureID handle,
        Vector2 center,
        float width,
        float height,
        float alpha,
        bool flipHorizontal,
        float tiltRadians,
        float scale)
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

        var shadowOff = new Vector2(1.8f * scale, 2.4f * scale);
        var shadowCol = ColorPack.Rgba(InkBlack, 0.22f * alpha);
        draw.AddImageQuad(handle, p0 + shadowOff, p1 + shadowOff, p2 + shadowOff, p3 + shadowOff, uv0, uv1, uv2, uv3, shadowCol);

        var tint = ColorPack.Rgba(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f));
        draw.AddImageQuad(handle, p0, p1, p2, p3, uv0, uv1, uv2, uv3, tint);
    }

    /// <summary>
    /// Draws the retro Y2K pastel-pop doodle window inspired by the user's reference frame:
    /// - Crisp comic hard offset shadow
    /// - Soft pastel chrome shell with chunky charcoal-ink outline
    /// - Top pastel-pink header strip with cute sky-heart, slider-bar &amp; star doodles
    /// - High-readability pastel mint-cream interior sketchbook canvas with crisp ink inner border
    /// </summary>
    public static void DrawDoodleWindowCard(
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
        IDalamudTextureWrap? dotGridTexture = null)
    {
        var end = pos + size;
        var r = Math.Clamp(radius, 8f * scale, 18f * scale);
        var fillAlpha = Math.Clamp(bgOpacity, 0f, 1f);
        var inkAlpha = Math.Clamp(borderOpacity, 0f, 1f);

        // 1. Crisp hard comic-sticker offset drop shadow
        if (fillAlpha > 0.05f && inkAlpha > 0.05f)
        {
            var shOff = new Vector2(3.2f * scale, 3.8f * scale);
            draw.AddRectFilled(
                pos + shOff,
                end + shOff,
                ColorPack.Rgba(InkBlack, (0.20f + hoverEased * 0.05f) * fillAlpha * inkAlpha),
                r);
        }

        // 2. Outer retro window chrome shell
        if (fillAlpha > 0.004f)
        {
            draw.AddRectFilled(pos, end, ColorPack.Rgba(WindowChrome, fillAlpha), r);

            var inset = 3.4f * scale;
            var headerH = MathF.Min(isPlaylist ? 18f * scale : 11.5f * scale, size.Y * 0.20f);
            var innerR = MathF.Max(4f * scale, r - inset * 0.7f);

            var headerMin = new Vector2(pos.X + inset, pos.Y + inset);
            var headerMax = new Vector2(end.X - inset, pos.Y + inset + headerH);
            var bodyMin = new Vector2(pos.X + inset, headerMax.Y + 1.5f * scale);
            var bodyMax = new Vector2(end.X - inset, end.Y - inset);

            // 2a. Top pastel-pink retro titlebar strip (echoing reference image 1!)
            draw.AddRectFilled(
                headerMin,
                headerMax,
                ColorPack.Rgba(PastelPink, Math.Clamp(fillAlpha * 0.96f, 0f, 1f)),
                innerR,
                ImDrawFlags.RoundCornersTop);

            // Tiny cute left-side retro chrome doodles inside top strip: sky heart + mini bar + star
            var barMidY = (headerMin.Y + headerMax.Y) * 0.5f;
            var heartCenter = new Vector2(headerMin.X + 11f * scale, barMidY);
            DrawDoodleHeart(draw, heartCenter, (isPlaylist ? 4.4f : 3.5f) * scale, ColorPack.Rgba(SkyRibbon, fillAlpha), ColorPack.Rgba(InkBlack, 0.85f * fillAlpha), 1.15f * scale);

            var pillLeft = headerMin.X + 20f * scale;
            var pillW = MathF.Min(56f * scale, size.X * 0.16f);
            var pillH = (isPlaylist ? 6.2f : 4.6f) * scale;
            var pillMin = new Vector2(pillLeft, barMidY - pillH * 0.5f);
            var pillMax = new Vector2(pillLeft + pillW, barMidY + pillH * 0.5f);
            draw.AddRectFilled(pillMin, pillMax, ColorPack.Rgba(PaperCream, 0.95f * fillAlpha), pillH * 0.5f);
            var pulseFill = 0.55f + 0.28f * (0.5f + 0.5f * MathF.Sin(time * (1.8f + activity * 1.4f)));
            draw.AddRectFilled(
                pillMin + new Vector2(1f * scale, 1f * scale),
                new Vector2(pillMin.X + (pillW - 2f * scale) * pulseFill, pillMax.Y - 1f * scale),
                ColorPack.Rgba(SkyRibbon, 0.95f * fillAlpha),
                pillH * 0.5f);
            draw.AddRect(pillMin, pillMax, ColorPack.Rgba(InkBlack, 0.85f * fillAlpha), pillH * 0.5f, ImDrawFlags.None, 1.1f * scale);

            // Cute tiny 4-point sparkle beside the mini bar
            var sparkCenter = new Vector2(pillMax.X + 9f * scale, barMidY);
            DrawDoodleSparkle(draw, sparkCenter, (isPlaylist ? 3.8f : 3.0f) * scale, ColorPack.Rgba(ButterYellow, fillAlpha), ColorPack.Rgba(InkBlack, 0.75f * fillAlpha), 0.95f * scale);

            // Right-side three cute retro pastel window dots (butter / mint / white)
            var dotR = (isPlaylist ? 2.6f : 2.1f) * scale;
            var dotBaseX = headerMax.X - (isPlaylist ? 54f : 20f) * scale;
            for (var d = 0; d < 3; d++)
            {
                var dc = new Vector2(dotBaseX - d * (dotR * 3.1f), barMidY);
                var dotFill = d == 0 ? ButterYellow : (d == 1 ? MintBody : PaperCream);
                draw.AddCircleFilled(dc, dotR, ColorPack.Rgba(dotFill, fillAlpha), 14);
                draw.AddCircle(dc, dotR, ColorPack.Rgba(InkBlack, 0.80f * fillAlpha), 14, 1.0f * scale);
            }

            // 2b. Inner pastel mint-cream sketchbook canvas body
            if (bodyMax.Y > bodyMin.Y + 4f)
            {
                draw.AddRectFilled(
                    bodyMin,
                    bodyMax,
                    ColorPack.Rgba(SoftMint, fillAlpha),
                    innerR,
                    ImDrawFlags.RoundCornersBottom);

                // Gentle pastel mint lower band wash + milky cream top sheen for crisp contrast
                var topCreamH = (bodyMax.Y - bodyMin.Y) * 0.52f;
                draw.AddRectFilledMultiColor(
                    bodyMin + new Vector2(1f * scale, 1f * scale),
                    new Vector2(bodyMax.X - 1f * scale, bodyMin.Y + topCreamH),
                    ColorPack.Rgba(PaperCream, 0.72f * fillAlpha),
                    ColorPack.Rgba(PaperCream, 0.72f * fillAlpha),
                    ColorPack.Rgba(PaperCream, 0.08f * fillAlpha),
                    ColorPack.Rgba(PaperCream, 0.08f * fillAlpha));

                var lowerMintY = bodyMax.Y - MathF.Min((bodyMax.Y - bodyMin.Y) * 0.30f, (isPlaylist ? 56f : 34f) * scale);
                draw.AddRectFilled(
                    new Vector2(bodyMin.X + 1f * scale, lowerMintY),
                    bodyMax - new Vector2(1f * scale, 1f * scale),
                    ColorPack.Rgba(MintBody, (0.28f + hoverEased * 0.06f) * fillAlpha),
                    MathF.Max(2f * scale, innerR - 1f * scale),
                    ImDrawFlags.RoundCornersBottom);

                // Subtle sketchbook dot-grid texture inside body (super light & clean).
                // Uses pre-baked 16x16 AA dot tile (1-4 AddImage quads with UVs strictly in [0,1])
                // instead of ~600-800 per-frame AddCircleFilled P/Invokes.
                var dotStep = (isPlaylist ? 22f : 18f) * scale;
                var gridCol = ColorPack.Rgba(InkBlack, 0.048f * fillAlpha);
                var clipMin = bodyMin + new Vector2(2f * scale, 2f * scale);
                var clipMax = bodyMax - new Vector2(2f * scale, 2f * scale);
                if (dotGridTexture is not null && dotStep > 2f && clipMax.X > clipMin.X && clipMax.Y > clipMin.Y)
                {
                    var tileSpan = DotGridCellsPerTile * dotStep;
                    for (var tx = bodyMin.X; tx < clipMax.X; tx += tileSpan)
                    {
                        var x0 = MathF.Max(tx, clipMin.X);
                        var x1 = MathF.Min(tx + tileSpan, clipMax.X);
                        if (x1 <= x0)
                        {
                            continue;
                        }

                        var u0 = (x0 - tx) / tileSpan;
                        var u1 = (x1 - tx) / tileSpan;
                        for (var ty = bodyMin.Y; ty < clipMax.Y; ty += tileSpan)
                        {
                            var y0 = MathF.Max(ty, clipMin.Y);
                            var y1 = MathF.Min(ty + tileSpan, clipMax.Y);
                            if (y1 <= y0)
                            {
                                continue;
                            }

                            var v0 = (y0 - ty) / tileSpan;
                            var v1 = (y1 - ty) / tileSpan;
                            draw.AddImage(
                                dotGridTexture.Handle,
                                new Vector2(x0, y0),
                                new Vector2(x1, y1),
                                new Vector2(u0, v0),
                                new Vector2(u1, v1),
                                gridCol);
                        }
                    }
                }
                else
                {
                    draw.PushClipRect(clipMin, clipMax, true);
                    try
                    {
                        for (var gx = bodyMin.X + dotStep * 0.7f; gx < bodyMax.X - 4f * scale; gx += dotStep)
                        {
                            for (var gy = bodyMin.Y + dotStep * 0.7f; gy < bodyMax.Y - 4f * scale; gy += dotStep)
                            {
                                draw.AddCircleFilled(new Vector2(gx, gy), 1.0f * scale, gridCol, 6);
                            }
                        }
                    }
                    finally
                    {
                        draw.PopClipRect();
                    }
                }

                // Crisp ink inner panel frame + divider line between pink bar & mint body
                if (inkAlpha > 0.05f)
                {
                    var innerStroke = MathF.Max(1.35f, 1.55f * scale);
                    var innerInkCol = ColorPack.Rgba(InkBlack, 0.88f * inkAlpha);
                    draw.AddRect(headerMin, bodyMax, innerInkCol, innerR, ImDrawFlags.None, innerStroke);
                    draw.AddLine(
                        new Vector2(headerMin.X, headerMax.Y + 0.75f * scale),
                        new Vector2(headerMax.X, headerMax.Y + 0.75f * scale),
                        innerInkCol,
                        innerStroke);
                }
            }
        }

        // 3. Outer chunky hand-drawn charcoal marker frame
        if (inkAlpha > 0.01f)
        {
            var outerStroke = MathF.Max(1.9f, 2.25f * scale);
            draw.AddRect(
                pos + new Vector2(0.8f * scale, 0.8f * scale),
                end - new Vector2(0.8f * scale, 0.8f * scale),
                ColorPack.Rgba(InkBlack, 0.94f * inkAlpha),
                r,
                ImDrawFlags.None,
                outerStroke);
        }
    }

    /// <summary>
    /// Draws a cute doodle sticker halo around the sketchbook vinyl record:
    /// dashed ink ring + tiny orbiting pink hearts and black eighth-note doodles.
    /// </summary>
    public static void DrawDoodleVinylHalo(
        ImDrawListPtr draw,
        Vector2 center,
        float outerRadius,
        float scale,
        float strokeBoost,
        float time,
        float activity,
        float intensity,
        IDalamudTextureWrap? dashedHaloTexture = null)
    {
        var haloR = outerRadius + 5.0f * scale * strokeBoost;
        var inkAlpha = (0.34f + intensity * 0.30f + activity * 0.14f);
        var dashCol = ColorPack.Rgba(InkBlack, inkAlpha);

        // Hand-drawn comic dashed circle rotating slowly
        var rotBase = time * (0.22f + activity * 0.30f);
        if (dashedHaloTexture is not null)
        {
            var halfExtent = haloR / (DashedHaloRadiusRatio * 2f);
            var cos = MathF.Cos(rotBase);
            var sin = MathF.Sin(rotBase);
            var right = new Vector2(cos, sin) * halfExtent;
            var down = new Vector2(-sin, cos) * halfExtent;
            draw.AddImageQuad(
                dashedHaloTexture.Handle,
                center - right - down,
                center + right - down,
                center + right + down,
                center - right + down,
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
                dashCol);
        }
        else
        {
            const int dashes = 16;
            var dashThick = MathF.Max(1.3f, 1.55f * scale * strokeBoost);
            for (var i = 0; i < dashes; i++)
            {
                var a0 = rotBase + i * (MathF.Tau / dashes);
                var a1 = a0 + (MathF.Tau / dashes) * 0.46f;
                draw.PathClear();
                draw.PathArcTo(center, haloR, a0, a1, 5);
                draw.PathStroke(dashCol, ImDrawFlags.None, dashThick);
            }
        }

        // Orbiting tiny pastel hearts & doodle dots
        var ornamentR = haloR + 3.2f * scale * strokeBoost;
        for (var i = 0; i < 4; i++)
        {
            var a = -rotBase * 0.8f + i * (MathF.Tau / 4f) + 0.4f;
            var pt = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * ornamentR;
            var bob = MathF.Sin(time * 2.8f + i * 1.5f) * 1.2f * scale;
            pt.Y += bob;
            if (i % 2 == 0)
            {
                DrawDoodleHeart(
                    draw,
                    pt,
                    3.6f * scale * strokeBoost,
                    ColorPack.Rgba(i == 0 ? PastelPink : SkyRibbon, 0.92f),
                    ColorPack.Rgba(InkBlack, 0.86f),
                    1.1f * scale * strokeBoost);
            }
            else
            {
                DrawDoodleSparkle(
                    draw,
                    pt,
                    3.6f * scale * strokeBoost,
                    ColorPack.Rgba(ButterYellow, 0.95f),
                    ColorPack.Rgba(InkBlack, 0.80f),
                    1.0f * scale * strokeBoost);
            }
        }
    }

    /// <summary>
    /// Draws a hand-drawn ink-bordered capsule progress/volume bar filled with
    /// strawberry-pink &amp; candy-doodle stripes.
    /// </summary>
    public static void DrawDoodleTrack(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 max,
        float scale,
        float hoverAnim)
    {
        var h = MathF.Max(4.8f * scale, max.Y - min.Y + 1.6f * scale);
        var cy = (min.Y + max.Y) * 0.5f;
        var tMin = new Vector2(min.X, cy - h * 0.5f);
        var tMax = new Vector2(max.X, cy + h * 0.5f);
        var r = h * 0.5f;

        draw.AddRectFilled(tMin, tMax, ColorPack.Rgba(PaperCream, 0.96f), r);
        draw.AddRect(tMin, tMax, ColorPack.Rgba(InkBlack, 0.85f + hoverAnim * 0.12f), r, ImDrawFlags.None, MathF.Max(1.35f, 1.55f * scale));
    }

    public static void DrawDoodleBarFill(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 max,
        float scale,
        float alpha,
        float time,
        bool drawTipBear = false)
    {
        if (max.X <= min.X + 1f)
        {
            return;
        }

        var h = MathF.Max(4.8f * scale, max.Y - min.Y + 1.6f * scale);
        var cy = (min.Y + max.Y) * 0.5f;
        var fMin = new Vector2(min.X + 1.0f * scale, cy - h * 0.5f + 1.0f * scale);
        var fMax = new Vector2(MathF.Max(fMin.X + 2f, max.X - 0.5f * scale), cy + h * 0.5f - 1.0f * scale);
        var r = (fMax.Y - fMin.Y) * 0.5f;

        draw.AddRectFilled(fMin, fMax, ColorPack.Rgba(PastelPink, alpha), r);

        // Candy-blush glossy upper band + animated doodle diagonal stripes
        draw.PushClipRect(fMin, fMax, true);
        try
        {
            draw.AddRectFilled(
                fMin,
                new Vector2(fMax.X, cy),
                ColorPack.Rgba(PaperCream, 0.30f * alpha),
                r);

            var stripeStep = 10f * scale;
            var shift = (time * 16f * scale) % stripeStep;
            var stripeCol = ColorPack.Rgba(BlushCoral, 0.42f * alpha);
            for (var x = fMin.X - h + shift; x < fMax.X + h; x += stripeStep)
            {
                draw.AddLine(
                    new Vector2(x, fMax.Y + 1f),
                    new Vector2(x + h * 0.85f, fMin.Y - 1f),
                    stripeCol,
                    2.2f * scale);
            }
        }
        finally
        {
            draw.PopClipRect();
        }

        if (drawTipBear && alpha > 0.25f)
        {
            DrawMiniBearHeadKnob(draw, new Vector2(max.X, cy), 4.6f * scale, scale, alpha);
        }
    }

    /// <summary>
    /// Draws a miniature hand-drawn white Jokebear head as the seek/volume slider handle!
    /// </summary>
    public static void DrawMiniBearHeadKnob(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float alpha)
    {
        var stroke = MathF.Max(1.35f, 1.55f * scale);
        var inkCol = ColorPack.Rgba(InkBlack, 0.96f * alpha);
        var whiteCol = ColorPack.Rgba(PaperCream, alpha);
        var pinkCol = ColorPack.Rgba(PastelPink, 0.92f * alpha);

        // Tiny round bear ears on top-left & top-right
        var earR = radius * 0.36f;
        var earL = center + new Vector2(-radius * 0.62f, -radius * 0.66f);
        var earRt = center + new Vector2(radius * 0.62f, -radius * 0.66f);
        draw.AddCircleFilled(earL, earR, whiteCol, 14);
        draw.AddCircle(earL, earR, inkCol, 14, stroke);
        draw.AddCircleFilled(earRt, earR, whiteCol, 14);
        draw.AddCircle(earRt, earR, inkCol, 14, stroke);

        // Soft ink drop shadow + round bear head
        draw.AddCircleFilled(center + new Vector2(1.0f * scale, 1.3f * scale), radius, ColorPack.Rgba(InkBlack, 0.22f * alpha), 22);
        draw.AddCircleFilled(center, radius, whiteCol, 22);
        draw.AddCircle(center, radius, inkCol, 22, stroke);

        // Cute dot eyes & pink blush cheeks when knob is large enough to read cleanly
        if (radius >= 4.8f * scale)
        {
            var eyeR = MathF.Max(0.95f, radius * 0.13f);
            draw.AddCircleFilled(center + new Vector2(-radius * 0.27f, -radius * 0.12f), eyeR, inkCol, 8);
            draw.AddCircleFilled(center + new Vector2(radius * 0.27f, -radius * 0.12f), eyeR, inkCol, 8);
            draw.AddCircleFilled(center + new Vector2(-radius * 0.48f, radius * 0.12f), radius * 0.17f, pinkCol, 8);
            draw.AddCircleFilled(center + new Vector2(radius * 0.48f, radius * 0.12f), radius * 0.17f, pinkCol, 8);
            draw.AddCircleFilled(center + new Vector2(0f, radius * 0.08f), eyeR * 0.95f, inkCol, 8);
        }
    }

    /// <summary>
    /// Draws the bespoke bear-ear Play/Pause primary button with chunky charcoal outline,
    /// comic offset shadow, squishy press travel, and morphing doodle Play/Pause glyph!
    /// </summary>
    public static void DrawDoodlePrimaryButton(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        float scale,
        float hover,
        float press,
        float pulse,
        float activity,
        float pauseMorph,
        float alpha,
        bool enabled,
        float time)
    {
        var lift = new Vector2(press * 1.1f * scale, (press * 1.3f - hover * 1.0f) * scale);
        var c = center + lift;
        var stroke = MathF.Max(1.8f, 2.05f * scale);
        var inkCol = ColorPack.Rgba(InkBlack, (enabled ? 0.95f : 0.40f) * alpha);

        var fillVec = Vector4.Lerp(PastelPink, BlushCoral, hover * 0.65f + press * 0.25f);
        var fillCol = ColorPack.Rgba(fillVec, (enabled ? 0.98f : 0.35f) * alpha);
        var earInnerCol = ColorPack.Rgba(PaperCream, (enabled ? 0.85f : 0.35f) * alpha);

        // Click pop heart/ring ripple
        if (pulse > 0.01f && enabled)
        {
            var rp = 1f - pulse;
            draw.AddCircle(c, radius * (1.02f + rp * 0.45f), ColorPack.Rgba(BlushCoral, pulse * 0.55f), 28, 1.8f * scale);
        }

        // Cute bear ears on top-left and top-right of the primary Play/Pause button!
        var earR = radius * 0.33f;
        var earWiggle = MathF.Sin(time * 3.0f) * 0.03f * activity;
        var earL = c + new Vector2(-radius * 0.64f, -radius * (0.68f + earWiggle));
        var earRt = c + new Vector2(radius * 0.64f, -radius * (0.68f - earWiggle));

        if (enabled)
        {
            var shOff = new Vector2(1.8f * scale, 2.2f * scale) * (1f - press * 0.55f);
            var shCol = ColorPack.Rgba(InkBlack, 0.24f * alpha);
            draw.AddCircleFilled(earL + shOff, earR, shCol, 16);
            draw.AddCircleFilled(earRt + shOff, earR, shCol, 16);
            draw.AddCircleFilled(c + shOff, radius, shCol, 32);
        }

        draw.AddCircleFilled(earL, earR, fillCol, 16);
        draw.AddCircle(earL, earR, inkCol, 16, stroke);
        draw.AddCircleFilled(earL, earR * 0.45f, earInnerCol, 12);

        draw.AddCircleFilled(earRt, earR, fillCol, 16);
        draw.AddCircle(earRt, earR, inkCol, 16, stroke);
        draw.AddCircleFilled(earRt, earR * 0.45f, earInnerCol, 12);

        // Main chunky circular button face
        draw.AddCircleFilled(c, radius, fillCol, 32);
        // Cute hand-drawn top-left white gloss crescent dot
        draw.AddCircleFilled(c + new Vector2(-radius * 0.38f, -radius * 0.38f), radius * 0.14f, ColorPack.Rgba(PaperCream, 0.55f * alpha), 10);
        draw.AddCircle(c, radius, inkCol, 32, stroke);

        // Morphing chunky hand-drawn white Play/Pause icon with crisp charcoal outline
        var unit = (radius * 2f) / 24f;
        var glyphFill = ColorPack.Rgba(PaperCream, alpha);
        var glyphStroke = MathF.Max(1.3f, 1.55f * scale);
        var t = Math.Clamp(pauseMorph, 0f, 1f);

        if (t < 0.5f)
        {
            var s = 1f - t * 0.3f;
            var p0 = c + new Vector2(-3.6f * unit * s, -6.2f * unit * s);
            var p1 = c + new Vector2(-3.6f * unit * s, 6.2f * unit * s);
            var p2 = c + new Vector2(7.0f * unit * s, 0f);
            draw.AddTriangleFilled(p0, p1, p2, glyphFill);
            draw.AddTriangle(p0, p1, p2, inkCol, glyphStroke);
            draw.AddCircleFilled(p0, glyphStroke * 0.5f, inkCol, 8);
            draw.AddCircleFilled(p1, glyphStroke * 0.5f, inkCol, 8);
            draw.AddCircleFilled(p2, glyphStroke * 0.5f, inkCol, 8);
        }
        else
        {
            var s = 0.7f + (t - 0.5f) * 0.6f;
            var barW = 3.5f * unit * s;
            var barH = 11.4f * unit * s;
            var gap = 2.6f * unit * s;
            var br = barW * 0.48f;
            var lMin = new Vector2(c.X - gap * 0.5f - barW, c.Y - barH * 0.5f);
            var lMax = new Vector2(c.X - gap * 0.5f, c.Y + barH * 0.5f);
            var rMin = new Vector2(c.X + gap * 0.5f, c.Y - barH * 0.5f);
            var rMax = new Vector2(c.X + gap * 0.5f + barW, c.Y + barH * 0.5f);
            draw.AddRectFilled(lMin, lMax, glyphFill, br);
            draw.AddRect(lMin, lMax, inkCol, br, ImDrawFlags.None, glyphStroke);
            draw.AddRectFilled(rMin, rMax, glyphFill, br);
            draw.AddRect(rMin, rMax, inkCol, br, ImDrawFlags.None, glyphStroke);
        }
    }

    /// <summary>
    /// Draws a tactile hand-drawn paper-sticker backplate for secondary buttons:
    /// cream paper at rest, sunny butter-yellow on hover, strawberry-coral when toggled,
    /// crisp charcoal marker outline &amp; comic offset shadow!
    /// </summary>
    public static void DrawDoodleButtonBackplate(
        ImDrawListPtr draw,
        Vector2 center,
        float pillRadius,
        float scale,
        float hover,
        float press,
        float pulse,
        bool toggled,
        bool enabled)
    {
        var lift = new Vector2(press * 0.9f * scale, (press * 1.1f - hover * 0.8f) * scale);
        var c = center + lift;
        var half = new Vector2(pillRadius * 0.96f, pillRadius * 0.92f);
        var min = c - half;
        var max = c + half;
        var rounding = pillRadius * 0.58f;
        var stroke = MathF.Max(1.45f, 1.65f * scale);

        if (pulse > 0.01f && enabled)
        {
            var rp = 1f - pulse;
            var expand = rp * 4.5f * scale;
            draw.AddRect(
                min - new Vector2(expand),
                max + new Vector2(expand),
                ColorPack.Rgba(BlushCoral, pulse * 0.48f),
                rounding + expand * 0.5f,
                ImDrawFlags.None,
                1.5f * scale);
        }

        if (enabled)
        {
            var shOff = new Vector2(1.4f * scale, 1.7f * scale) * (1f - press * 0.55f);
            draw.AddRectFilled(min + shOff, max + shOff, ColorPack.Rgba(InkBlack, 0.18f + hover * 0.08f), rounding);
        }

        Vector4 bgVec;
        if (!enabled)
        {
            bgVec = new Vector4(PaperCream.X, PaperCream.Y, PaperCream.Z, 0.45f);
        }
        else if (toggled)
        {
            bgVec = Vector4.Lerp(BlushCoral, PastelPink, hover * 0.25f);
        }
        else
        {
            bgVec = Vector4.Lerp(PaperCream, ButterYellow, hover * 0.88f);
        }

        draw.AddRectFilled(min, max, ColorPack.Rgba(bgVec), rounding);
        draw.AddRect(
            min,
            max,
            ColorPack.Rgba(InkBlack, enabled ? (0.86f + hover * 0.12f) : 0.30f),
            rounding,
            ImDrawFlags.None,
            stroke);
    }

    /// <summary>
    /// Draws all 15 bespoke hand-drawn marker-pen doodle icons with chunky rounded strokes.
    /// </summary>
    public static void DrawDoodleIcon(
        ImDrawListPtr draw,
        JokebearDoodleIcon icon,
        Vector2 center,
        float buttonSize,
        float scale,
        Vector4 color,
        IDalamudTextureWrap? doodleIconAtlas = null)
    {
        var col = ColorPack.Rgba(color);
        if (doodleIconAtlas is not null && (uint)icon < DoodleIconCount)
        {
            var half = buttonSize * 0.5f;
            var idx = (int)icon;
            var u0 = idx / (float)DoodleIconCount;
            var u1 = (idx + 1) / (float)DoodleIconCount;
            draw.AddImage(
                doodleIconAtlas.Handle,
                new Vector2(center.X - half, center.Y - half),
                new Vector2(center.X + half, center.Y + half),
                new Vector2(u0, 0f),
                new Vector2(u1, 1f),
                col);
            return;
        }

        var unit = buttonSize / 24f;
        var stroke = MathF.Max(1.9f, 2.25f * unit);

        switch (icon)
        {
            case JokebearDoodleIcon.Previous:
            {
                // Chunky rounded pill bar + plump doodle triangle
                var barMin = center + new Vector2(-8.0f * unit, -6.4f * unit);
                var barMax = center + new Vector2(-5.2f * unit, 6.4f * unit);
                draw.AddRectFilled(barMin, barMax, col, 1.4f * unit);
                var p0 = center + new Vector2(-3.2f * unit, 0f);
                var p1 = center + new Vector2(6.8f * unit, -6.2f * unit);
                var p2 = center + new Vector2(6.8f * unit, 6.2f * unit);
                draw.AddTriangleFilled(p0, p1, p2, col);
                draw.AddTriangle(p0, p1, p2, col, stroke * 0.72f);
                DrawCap(draw, p0, stroke * 0.72f, col);
                DrawCap(draw, p1, stroke * 0.72f, col);
                DrawCap(draw, p2, stroke * 0.72f, col);
                break;
            }

            case JokebearDoodleIcon.Next:
            {
                var p0 = center + new Vector2(-6.8f * unit, -6.2f * unit);
                var p1 = center + new Vector2(-6.8f * unit, 6.2f * unit);
                var p2 = center + new Vector2(3.2f * unit, 0f);
                draw.AddTriangleFilled(p0, p1, p2, col);
                draw.AddTriangle(p0, p1, p2, col, stroke * 0.72f);
                DrawCap(draw, p0, stroke * 0.72f, col);
                DrawCap(draw, p1, stroke * 0.72f, col);
                DrawCap(draw, p2, stroke * 0.72f, col);
                var barMin = center + new Vector2(5.2f * unit, -6.4f * unit);
                var barMax = center + new Vector2(8.0f * unit, 6.4f * unit);
                draw.AddRectFilled(barMin, barMax, col, 1.4f * unit);
                break;
            }

            case JokebearDoodleIcon.Play:
            {
                var p0 = center + new Vector2(-4.0f * unit, -6.6f * unit);
                var p1 = center + new Vector2(-4.0f * unit, 6.6f * unit);
                var p2 = center + new Vector2(7.4f * unit, 0f);
                draw.AddTriangleFilled(p0, p1, p2, col);
                draw.AddTriangle(p0, p1, p2, col, stroke * 0.75f);
                break;
            }

            case JokebearDoodleIcon.Pause:
            {
                draw.AddRectFilled(center + new Vector2(-5.8f * unit, -6.6f * unit), center + new Vector2(-1.8f * unit, 6.6f * unit), col, 1.8f * unit);
                draw.AddRectFilled(center + new Vector2(1.8f * unit, -6.6f * unit), center + new Vector2(5.8f * unit, 6.6f * unit), col, 1.8f * unit);
                break;
            }

            case JokebearDoodleIcon.Back:
            {
                var tip = center + new Vector2(-5.4f * unit, 0f);
                var tail = center + new Vector2(5.8f * unit, 0f);
                var up = center + new Vector2(-0.8f * unit, -4.4f * unit);
                var dn = center + new Vector2(-0.8f * unit, 4.4f * unit);
                DrawRoundLine(draw, tail, tip, col, stroke);
                DrawRoundLine(draw, up, tip, col, stroke);
                DrawRoundLine(draw, dn, tip, col, stroke);
                break;
            }

            case JokebearDoodleIcon.List:
            {
                // Cute mini songbook lines with a tiny hand-drawn heart bullet!
                DrawDoodleHeart(draw, center + new Vector2(-5.6f * unit, -4.4f * unit), 2.5f * unit, col, col, 0.7f * unit);
                DrawRoundLine(draw, center + new Vector2(-0.8f * unit, -4.4f * unit), center + new Vector2(7.0f * unit, -4.4f * unit), col, stroke * 0.95f);
                DrawRoundLine(draw, center + new Vector2(-6.6f * unit, 0.4f * unit), center + new Vector2(7.0f * unit, 0.4f * unit), col, stroke * 0.95f);
                DrawRoundLine(draw, center + new Vector2(-6.6f * unit, 5.2f * unit), center + new Vector2(4.6f * unit, 5.2f * unit), col, stroke * 0.95f);
                break;
            }

            case JokebearDoodleIcon.ModeCycle:
            case JokebearDoodleIcon.ModeSingle:
            {
                var rx = 6.4f * unit;
                var ry = 4.2f * unit;
                var topY = center.Y - ry;
                var botY = center.Y + ry;
                DrawRoundLine(draw, new Vector2(center.X - rx * 0.65f, topY), new Vector2(center.X + rx * 0.72f, topY), col, stroke * 0.92f);
                DrawRoundLine(draw, new Vector2(center.X + rx * 0.65f, botY), new Vector2(center.X - rx * 0.72f, botY), col, stroke * 0.92f);
                // Side curves
                draw.PathClear();
                draw.PathArcTo(new Vector2(center.X - rx * 0.65f, center.Y), ry, MathF.PI * 0.65f, MathF.PI * 1.5f, 10);
                draw.PathStroke(col, ImDrawFlags.None, stroke * 0.92f);
                draw.PathClear();
                draw.PathArcTo(new Vector2(center.X + rx * 0.65f, center.Y), ry, -MathF.PI * 0.35f, MathF.PI * 0.5f, 10);
                draw.PathStroke(col, ImDrawFlags.None, stroke * 0.92f);
                // Cute plump arrowheads
                var aTop = new Vector2(center.X + rx * 0.72f, topY);
                DrawRoundLine(draw, aTop + new Vector2(-2.6f * unit, -2.4f * unit), aTop, col, stroke * 0.88f);
                DrawRoundLine(draw, aTop + new Vector2(-2.6f * unit, 2.4f * unit), aTop, col, stroke * 0.88f);
                var aBot = new Vector2(center.X - rx * 0.72f, botY);
                DrawRoundLine(draw, aBot + new Vector2(2.6f * unit, -2.4f * unit), aBot, col, stroke * 0.88f);
                DrawRoundLine(draw, aBot + new Vector2(2.6f * unit, 2.4f * unit), aBot, col, stroke * 0.88f);

                if (icon == JokebearDoodleIcon.ModeSingle)
                {
                    DrawRoundLine(draw, center + new Vector2(0f, -2.4f * unit), center + new Vector2(0f, 2.5f * unit), col, stroke * 0.9f);
                    DrawRoundLine(draw, center + new Vector2(-1.6f * unit, -1.2f * unit), center + new Vector2(0f, -2.4f * unit), col, stroke * 0.8f);
                }

                break;
            }

            case JokebearDoodleIcon.ModeRandom:
            {
                var pA0 = center + new Vector2(-6.6f * unit, -3.6f * unit);
                var pA1 = center + new Vector2(6.4f * unit, 3.6f * unit);
                var pB0 = center + new Vector2(-6.6f * unit, 3.6f * unit);
                var pB1 = center + new Vector2(6.4f * unit, -3.6f * unit);
                draw.PathClear();
                draw.PathLineTo(pA0);
                draw.PathBezierCubicCurveTo(center + new Vector2(-1.5f * unit, -3.6f * unit), center + new Vector2(1.5f * unit, 3.6f * unit), pA1, 14);
                draw.PathStroke(col, ImDrawFlags.None, stroke * 0.92f);
                draw.PathClear();
                draw.PathLineTo(pB0);
                draw.PathBezierCubicCurveTo(center + new Vector2(-1.5f * unit, 3.6f * unit), center + new Vector2(1.5f * unit, -3.6f * unit), pB1, 14);
                draw.PathStroke(col, ImDrawFlags.None, stroke * 0.92f);
                DrawCap(draw, pA0, stroke * 0.92f, col);
                DrawCap(draw, pB0, stroke * 0.92f, col);
                DrawRoundLine(draw, pA1 + new Vector2(-2.6f * unit, -2.2f * unit), pA1, col, stroke * 0.85f);
                DrawRoundLine(draw, pA1 + new Vector2(-2.6f * unit, 2.0f * unit), pA1, col, stroke * 0.85f);
                DrawRoundLine(draw, pB1 + new Vector2(-2.6f * unit, -2.0f * unit), pB1, col, stroke * 0.85f);
                DrawRoundLine(draw, pB1 + new Vector2(-2.6f * unit, 2.2f * unit), pB1, col, stroke * 0.85f);
                break;
            }

            case JokebearDoodleIcon.ModeOrder:
            {
                var y1 = center.Y - 3.4f * unit;
                var y2 = center.Y + 3.4f * unit;
                var lX = center.X - 6.8f * unit;
                var rX = center.X + 6.4f * unit;
                DrawRoundLine(draw, new Vector2(lX, y1), new Vector2(rX, y1), col, stroke * 0.92f);
                DrawRoundLine(draw, new Vector2(rX - 2.6f * unit, y1 - 2.3f * unit), new Vector2(rX, y1), col, stroke * 0.85f);
                DrawRoundLine(draw, new Vector2(rX - 2.6f * unit, y1 + 2.3f * unit), new Vector2(rX, y1), col, stroke * 0.85f);
                DrawRoundLine(draw, new Vector2(lX, y2), new Vector2(rX, y2), col, stroke * 0.92f);
                DrawRoundLine(draw, new Vector2(rX - 2.6f * unit, y2 - 2.3f * unit), new Vector2(rX, y2), col, stroke * 0.85f);
                DrawRoundLine(draw, new Vector2(rX - 2.6f * unit, y2 + 2.3f * unit), new Vector2(rX, y2), col, stroke * 0.85f);
                break;
            }

            case JokebearDoodleIcon.Lock:
            case JokebearDoodleIcon.Unlock:
            {
                var sc = center + new Vector2(0f, icon == JokebearDoodleIcon.Lock ? -3.2f * unit : -3.9f * unit);
                var sr = 3.2f * unit;
                draw.PathClear();
                draw.PathLineTo(new Vector2(sc.X - sr, center.Y - 0.6f * unit));
                draw.PathArcTo(sc, sr, MathF.PI, icon == JokebearDoodleIcon.Lock ? MathF.Tau : MathF.Tau - 0.55f, 16);
                if (icon == JokebearDoodleIcon.Lock)
                {
                    draw.PathLineTo(new Vector2(sc.X + sr, center.Y - 0.6f * unit));
                }

                draw.PathStroke(col, ImDrawFlags.None, stroke * 0.95f);
                var bodyMin = center + new Vector2(-5.2f * unit, -0.8f * unit);
                var bodyMax = center + new Vector2(5.2f * unit, 6.4f * unit);
                draw.AddRectFilled(bodyMin, bodyMax, col, 2.4f * unit);
                break;
            }

            case JokebearDoodleIcon.Settings:
            {
                // Chunky cute 6-petal flower gear doodle
                draw.AddCircle(center, 4.0f * unit, col, 18, stroke * 0.95f);
                for (var i = 0; i < 6; i++)
                {
                    var ang = i * (MathF.Tau / 6f);
                    var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
                    DrawRoundLine(draw, center + dir * (4.8f * unit), center + dir * (6.8f * unit), col, stroke * 0.95f);
                }

                break;
            }

            case JokebearDoodleIcon.Link:
            {
                // Cute hand-drawn double eighth note (♫) for quick-launch vinyl / link!
                var headL = center + new Vector2(-4.2f * unit, 4.4f * unit);
                var headR = center + new Vector2(4.0f * unit, 2.6f * unit);
                var topL = center + new Vector2(-2.2f * unit, -5.0f * unit);
                var topR = center + new Vector2(6.0f * unit, -6.8f * unit);
                draw.AddCircleFilled(headL, 2.6f * unit, col, 14);
                draw.AddCircleFilled(headR, 2.6f * unit, col, 14);
                DrawRoundLine(draw, headL + new Vector2(2.0f * unit, -0.4f * unit), topL, col, stroke * 0.95f);
                DrawRoundLine(draw, headR + new Vector2(2.0f * unit, -0.4f * unit), topR, col, stroke * 0.95f);
                DrawRoundLine(draw, topL, topR, col, stroke * 1.15f);
                break;
            }

            case JokebearDoodleIcon.Close:
            {
                var d = 4.4f * unit;
                DrawRoundLine(draw, center + new Vector2(-d, -d), center + new Vector2(d, d), col, stroke);
                DrawRoundLine(draw, center + new Vector2(d, -d), center + new Vector2(-d, d), col, stroke);
                break;
            }
        }
    }

    public static void DrawDoodleSpeaker(
        ImDrawListPtr draw,
        Vector2 center,
        float scale,
        Vector4 color,
        bool muted,
        float volumeRatio)
    {
        var col = ColorPack.Rgba(color);
        var c = new Vector2(MathF.Round(center.X), MathF.Round(center.Y));
        var stroke = MathF.Max(1.75f, 1.95f * scale);

        // Chubby doodle speaker body
        var boxMin = c + new Vector2(-7.0f * scale, -2.8f * scale);
        var boxMax = c + new Vector2(-3.0f * scale, 2.8f * scale);
        draw.AddRectFilled(boxMin, boxMax, col, 1.4f * scale);
        draw.AddQuadFilled(
            c + new Vector2(-3.4f * scale, -2.8f * scale),
            c + new Vector2(1.4f * scale, -5.8f * scale),
            c + new Vector2(1.4f * scale, 5.8f * scale),
            c + new Vector2(-3.4f * scale, 2.8f * scale),
            col);
        DrawCap(draw, c + new Vector2(1.4f * scale, -5.8f * scale), 1.4f * scale, col);
        DrawCap(draw, c + new Vector2(1.4f * scale, 5.8f * scale), 1.4f * scale, col);

        if (muted)
        {
            var muteCol = ColorPack.Rgba(BlushCoral, color.W);
            DrawRoundLine(draw, c + new Vector2(3.6f * scale, -2.8f * scale), c + new Vector2(8.0f * scale, 2.8f * scale), muteCol, stroke);
            DrawRoundLine(draw, c + new Vector2(8.0f * scale, -2.8f * scale), c + new Vector2(3.6f * scale, 2.8f * scale), muteCol, stroke);
        }
        else if (volumeRatio > 0.01f)
        {
            var orig = c + new Vector2(1.2f * scale, 0f);
            var r1 = 3.8f * scale;
            draw.PathClear();
            draw.PathArcTo(orig, r1, -0.72f, 0.72f, 12);
            draw.PathStroke(col, ImDrawFlags.None, stroke * 0.88f);
            if (volumeRatio >= 0.45f)
            {
                var r2 = 6.5f * scale;
                draw.PathClear();
                draw.PathArcTo(orig, r2, -0.78f, 0.78f, 14);
                draw.PathStroke(ColorPack.Rgba(BlushCoral, color.W * 0.90f), ImDrawFlags.None, stroke * 0.85f);
            }
        }
    }

    public static void DrawDoodleHeart(
        ImDrawListPtr draw,
        Vector2 center,
        float size,
        uint fillCol,
        uint strokeCol,
        float strokeWidth)
    {
        var r = size * 0.54f;
        var leftLobe = center + new Vector2(-r * 0.78f, -r * 0.25f);
        var rightLobe = center + new Vector2(r * 0.78f, -r * 0.25f);
        var tip = center + new Vector2(0f, size * 0.92f);

        draw.AddCircleFilled(leftLobe, r, fillCol, 12);
        draw.AddCircleFilled(rightLobe, r, fillCol, 12);
        draw.AddTriangleFilled(
            leftLobe + new Vector2(-r * 0.82f, r * 0.35f),
            rightLobe + new Vector2(r * 0.82f, r * 0.35f),
            tip,
            fillCol);

        if (strokeWidth > 0.2f)
        {
            const int arcSegs = 8;
            Span<Vector2> pts = stackalloc Vector2[1 + (arcSegs + 1) * 2];
            var idx = 0;
            pts[idx++] = tip;
            var lStart = MathF.PI * 0.78f;
            var lStep = (MathF.PI * 1.92f - lStart) / arcSegs;
            for (var i = 0; i <= arcSegs; i++)
            {
                var a = lStart + i * lStep;
                pts[idx++] = leftLobe + new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r);
            }

            var rStart = MathF.PI * 1.08f;
            var rStep = (MathF.PI * 2.22f - rStart) / arcSegs;
            for (var i = 0; i <= arcSegs; i++)
            {
                var a = rStart + i * rStep;
                pts[idx++] = rightLobe + new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r);
            }

            draw.AddPolyline(ref pts[0], idx, strokeCol, ImDrawFlags.Closed, strokeWidth);
        }
    }

    public static void DrawDoodleSparkle(
        ImDrawListPtr draw,
        Vector2 center,
        float radius,
        uint fillCol,
        uint strokeCol,
        float strokeWidth)
    {
        var inner = radius * 0.36f;
        Span<Vector2> pts = stackalloc Vector2[8];
        for (var i = 0; i < 8; i++)
        {
            var a = i * (MathF.PI * 0.25f) - MathF.PI * 0.5f;
            var r = (i % 2 == 0) ? radius : inner;
            pts[i] = center + new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r);
        }

        // Fill as 4 convex kites around center so concave notches never bleed outside the outline.
        for (var arm = 0; arm < 4; arm++)
        {
            var tip = pts[arm * 2];
            var prev = pts[(arm * 2 + 7) & 7];
            var next = pts[(arm * 2 + 1) & 7];
            draw.AddQuadFilled(center, prev, tip, next, fillCol);
        }

        if (strokeWidth > 0.2f)
        {
            draw.AddPolyline(ref pts[0], pts.Length, strokeCol, ImDrawFlags.Closed, strokeWidth);
        }
    }

    private static void DrawCap(ImDrawListPtr draw, Vector2 pt, float diameter, uint color) =>
        draw.AddCircleFilled(pt, diameter * 0.5f, color, 10);

    private static void DrawRoundLine(ImDrawListPtr draw, Vector2 a, Vector2 b, uint color, float thickness)
    {
        draw.AddLine(a, b, color, thickness);
        DrawCap(draw, a, thickness, color);
        DrawCap(draw, b, thickness, color);
    }
}
