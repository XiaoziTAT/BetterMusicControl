using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

internal enum HdIcon
{
    Previous = 0,
    Next = 1,
    Play = 2,
    Pause = 3,
    Back = 4,
    List = 5,
    ModeCycle = 6,
    ModeSingle = 7,
    ModeRandom = 8,
    ModeOrder = 9,
    Lock = 10,
    Unlock = 11,
    Close = 12,
    VolumeMute = 13,
    VolumeOff = 14,
    VolumeLow = 15,
    VolumeHigh = 16,
    Music = 17,
    Settings = 18,
    Link = 19,
}

/// <summary>
/// Hybrid HD vector icon renderer:
/// - Static triple-mip atlases (24px, 48px, 96px) for rotation animations and instant fallback.
/// - Dynamic 1:1 exact integer-pixel GPU texture cache resampled from the 512x512-supersampled
///   96px master alpha masks via exact continuous-area integration + optical sharpness curve so
///   every icon renders 1:1 pixel-locked with zero GPU bilinear blur at any UI scale.
/// </summary>
internal sealed class OverlayIconAtlas : IDisposable
{
    private const int AtlasIconCount = 19;
    private const int IconCount = 20;
    private const int PadPx = 4;
    private const int TinyCellIconPx = 24;
    private const int SmallCellIconPx = 48;
    private const int LargeCellIconPx = 96;
    private const int MaxDynamicCacheEntries = 64;
    private const int DisposeDelayFrames = 3;

    private readonly ITextureProvider textureProvider;
    private readonly ISharedImmediateTexture atlas24;
    private readonly ISharedImmediateTexture atlas48;
    private readonly ISharedImmediateTexture atlas96;
    private readonly byte[][]? masterMasks96;

    private readonly Dictionary<DynamicIconKey, DynamicIconEntry> dynamicCache = [];
    private readonly HashSet<DynamicIconKey> failedDynamicIcons = [];
    private readonly List<(IDalamudTextureWrap Wrap, long DisposeAtFrame)> deferredDisposals = [];

    private long frameCounter;
    private bool disposed;

    public OverlayIconAtlas(ITextureProvider textureProvider, byte[][]? precomputedMasterMasks = null)
    {
        this.textureProvider = textureProvider;
        var assembly = typeof(OverlayIconAtlas).Assembly;
        atlas24 = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.icons_hd_24.png");
        atlas48 = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.icons_hd_48.png");
        atlas96 = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.icons_hd_96.png");
        masterMasks96 = precomputedMasterMasks ?? ExtractMasterAlphaMasks(assembly);
    }

    internal static byte[][]? PrepareMasterMasks() =>
        ExtractMasterAlphaMasks(typeof(OverlayIconAtlas).Assembly);

    public void Tick()
    {
        if (disposed)
        {
            return;
        }

        frameCounter++;
        DrainDeferredDisposals(forceAll: false);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var entry in dynamicCache.Values)
        {
            try
            {
                entry.Texture.Dispose();
            }
            catch
            {
            }
        }

        dynamicCache.Clear();
        DrainDeferredDisposals(forceAll: true);
    }

    public bool TryDraw(
        ImDrawListPtr draw,
        HdIcon icon,
        Vector2 center,
        float drawSize,
        Vector4 color,
        float rotationRadians = 0f,
        bool useCrispVector = true,
        float sharpness = 1.20f,
        bool animating = false,
        float baseDrawSize = 0f,
        float scaleX = 1f)
    {
        if (drawSize <= 1f || color.W <= 0.005f || scaleX <= 0.01f)
        {
            return true;
        }

        var tint = ColorPack.Rgba(color);
        var snappedSize = Math.Clamp((int)MathF.Round(drawSize), 6, 96);
        var isRotated = MathF.Abs(rotationRadians) >= 0.001f;
        var isSqueezed = MathF.Abs(scaleX - 1f) >= 0.005f;
        var isSmoothMotion = animating || isRotated || isSqueezed || MathF.Abs(drawSize - snappedSize) >= 0.06f;

        // Use exact 1:1 dynamically resampled icon texture when crisp vector mode is enabled.
        // During smooth hover/press/spring animations, reuse the button's stable rest-size
        // texture and sample at continuous sub-pixel coordinates (zero per-frame texture churn
        // and silky 60/120/144+ FPS fluid scaling instead of choppy 1px integer steps).
        var rawTargetPx = baseDrawSize > 1f
            ? (int)MathF.Round(baseDrawSize)
            : snappedSize;
        var isProceduralIcon = (int)icon >= AtlasIconCount;
        var useDynamic = (useCrispVector || isProceduralIcon)
            && masterMasks96 is not null
            && (rawTargetPx <= 72 || isProceduralIcon);
        var targetTexPx = Math.Clamp(rawTargetPx, 6, isProceduralIcon ? LargeCellIconPx : 72);
        if (useDynamic
            && TryGetOrBuildDynamicIcon(icon, targetTexPx, sharpness, out var dynamicTex)
            && dynamicTex is not null)
        {
            if (isRotated || isSqueezed)
            {
                var cos = MathF.Cos(rotationRadians);
                var sin = MathF.Sin(rotationRadians);
                var half = drawSize * 0.5f;
                var right = new Vector2(cos * scaleX, sin) * half;
                var down = new Vector2(-sin * scaleX, cos) * half;
                draw.AddImageQuad(
                    dynamicTex.Handle,
                    center - right - down,
                    center + right - down,
                    center + right + down,
                    center - right + down,
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f),
                    tint);
            }
            else if (isSmoothMotion)
            {
                var half = drawSize * 0.5f;
                var min = new Vector2(center.X - half, center.Y - half);
                var max = new Vector2(center.X + half, center.Y + half);
                draw.AddImage(dynamicTex.Handle, min, max, Vector2.Zero, Vector2.One, tint);
            }
            else
            {
                var min = new Vector2(MathF.Round(center.X - snappedSize * 0.5f), MathF.Round(center.Y - snappedSize * 0.5f));
                var max = min + new Vector2(snappedSize, snappedSize);
                draw.AddImage(dynamicTex.Handle, min, max, Vector2.Zero, Vector2.One, tint);
            }

            return true;
        }

        // Procedural icons outside the static PNG sheet cannot fall back to the PNG atlas.
        if ((int)icon >= AtlasIconCount)
        {
            return false;
        }

        // Static triple-mip fallback (used when vector icon mode is off or for >72px sizes).
        var (selectedAtlas, iconPx) = drawSize <= 20f
            ? (atlas24, TinyCellIconPx)
            : drawSize <= 40f
                ? (atlas48, SmallCellIconPx)
                : (atlas96, LargeCellIconPx);

        var texture = selectedAtlas.GetWrapOrDefault();
        if (texture is null)
        {
            return false;
        }

        var cellPx = iconPx + PadPx * 2;
        var totalWidth = (float)(cellPx * AtlasIconCount);
        var totalHeight = (float)cellPx;
        var idx = (int)icon;

        var u0 = (idx * cellPx + PadPx) / totalWidth;
        var u1 = (idx * cellPx + PadPx + iconPx) / totalWidth;
        var v0 = PadPx / totalHeight;
        var v1 = (PadPx + iconPx) / totalHeight;

        if (!isRotated && !isSqueezed)
        {
            if (isSmoothMotion)
            {
                var half = drawSize * 0.5f;
                var min = new Vector2(center.X - half, center.Y - half);
                var max = new Vector2(center.X + half, center.Y + half);
                draw.AddImage(texture.Handle, min, max, new Vector2(u0, v0), new Vector2(u1, v1), tint);
            }
            else
            {
                var half = snappedSize * 0.5f;
                var min = new Vector2(MathF.Round(center.X - half), MathF.Round(center.Y - half));
                var max = min + new Vector2(snappedSize, snappedSize);
                draw.AddImage(texture.Handle, min, max, new Vector2(u0, v0), new Vector2(u1, v1), tint);
            }
        }
        else
        {
            var cos = MathF.Cos(rotationRadians);
            var sin = MathF.Sin(rotationRadians);
            var right = new Vector2(cos * scaleX, sin) * (drawSize * 0.5f);
            var down = new Vector2(-sin * scaleX, cos) * (drawSize * 0.5f);
            draw.AddImageQuad(
                texture.Handle,
                center - right - down,
                center + right - down,
                center + right + down,
                center - right + down,
                new Vector2(u0, v0),
                new Vector2(u1, v0),
                new Vector2(u1, v1),
                new Vector2(u0, v1),
                tint);
        }

        return true;
    }

    private bool TryGetOrBuildDynamicIcon(HdIcon icon, int targetPx, float sharpness, out IDalamudTextureWrap? texture)
    {
        texture = null;
        if (disposed || masterMasks96 is null)
        {
            return false;
        }

        var idx = (int)icon;
        if ((uint)idx >= (uint)masterMasks96.Length)
        {
            return false;
        }

        // Quantize sharpness to 0.05 steps so cache stays tiny and hits nearly 100% of the time.
        var sharpBucket = (int)MathF.Round(Math.Clamp(sharpness, 0.85f, 1.55f) * 20f);
        var key = new DynamicIconKey(icon, targetPx, sharpBucket);
        if (failedDynamicIcons.Contains(key))
        {
            return false;
        }

        if (dynamicCache.TryGetValue(key, out var existing))
        {
            existing.LastUsedFrame = frameCounter;
            texture = existing.Texture;
            return true;
        }

        try
        {
            var effectiveSharpness = sharpBucket / 20f;
            var rgba = ResampleMaskToExactRgba(masterMasks96[idx], targetPx, effectiveSharpness);
            var wrap = textureProvider.CreateFromRaw(
                RawImageSpecification.Rgba32(targetPx, targetPx),
                rgba,
                "BMC.VectorIcon");
            dynamicCache[key] = new DynamicIconEntry(wrap) { LastUsedFrame = frameCounter };
            EvictIfNeeded();
            texture = wrap;
            return true;
        }
        catch
        {
            if (failedDynamicIcons.Count >= MaxDynamicCacheEntries)
            {
                failedDynamicIcons.Clear();
            }

            failedDynamicIcons.Add(key);
            return false;
        }
    }

    /// <summary>
    /// Exact continuous-area box integration from the 96x96 master alpha mask onto the
    /// exact targetPx x targetPx pixel grid, followed by optical sharpness shaping.
    /// Produces pure-white straight-alpha RGBA32 with zero halo and razor-sharp strokes.
    /// </summary>
    private static byte[] ResampleMaskToExactRgba(byte[] src96, int targetPx, float sharpness)
    {
        var rgba = new byte[targetPx * targetPx * 4];
        var ratio = (float)LargeCellIconPx / targetPx;
        var invGamma = 1f / Math.Clamp(sharpness, 0.85f, 1.55f);

        for (var oy = 0; oy < targetPx; oy++)
        {
            var y0 = oy * ratio;
            var y1 = (oy + 1) * ratio;
            var syStart = Math.Max(0, (int)MathF.Floor(y0));
            var syEnd = Math.Min(LargeCellIconPx - 1, (int)MathF.Ceiling(y1) - 1);
            var dstRow = oy * targetPx * 4;

            for (var ox = 0; ox < targetPx; ox++)
            {
                var x0 = ox * ratio;
                var x1 = (ox + 1) * ratio;
                var sxStart = Math.Max(0, (int)MathF.Floor(x0));
                var sxEnd = Math.Min(LargeCellIconPx - 1, (int)MathF.Ceiling(x1) - 1);

                var sum = 0f;
                var weightSum = 0f;
                for (var sy = syStart; sy <= syEnd; sy++)
                {
                    var wy = MathF.Min(y1, sy + 1f) - MathF.Max(y0, sy);
                    if (wy <= 0f)
                    {
                        continue;
                    }

                    var srcRow = sy * LargeCellIconPx;
                    for (var sx = sxStart; sx <= sxEnd; sx++)
                    {
                        var wx = MathF.Min(x1, sx + 1f) - MathF.Max(x0, sx);
                        if (wx <= 0f)
                        {
                            continue;
                        }

                        var w = wx * wy;
                        sum += src96[srcRow + sx] * w;
                        weightSum += w;
                    }
                }

                var rawA = weightSum > 0f ? Math.Clamp(sum / (weightSum * 255f), 0f, 1f) : 0f;
                if (rawA > 1e-4f)
                {
                    var shaped = rawA >= 1f ? 1f : MathF.Pow(rawA, invGamma);
                    var aByte = (byte)Math.Clamp((int)MathF.Round(shaped * 255f), 0, 255);
                    if (aByte > 0)
                    {
                        var dstIdx = dstRow + ox * 4;
                        rgba[dstIdx] = 255;
                        rgba[dstIdx + 1] = 255;
                        rgba[dstIdx + 2] = 255;
                        rgba[dstIdx + 3] = aByte;
                    }
                }
            }
        }

        return rgba;
    }

    private static unsafe byte[][]? ExtractMasterAlphaMasks(System.Reflection.Assembly assembly)
    {
        try
        {
            using var stream = assembly.GetManifestResourceStream("BetterMusicControl.Embedded.icons_hd_96.png");
            if (stream is null)
            {
                return null;
            }

            using var bmp = new Bitmap(stream);
            var cellPx = LargeCellIconPx + PadPx * 2;
            if (bmp.Width < cellPx * AtlasIconCount || bmp.Height < cellPx)
            {
                return null;
            }

            var masks = new byte[IconCount][];
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var basePtr = (byte*)data.Scan0;
                var stride = data.Stride;
                for (var iconIdx = 0; iconIdx < AtlasIconCount; iconIdx++)
                {
                    var mask = new byte[LargeCellIconPx * LargeCellIconPx];
                    var srcX0 = iconIdx * cellPx + PadPx;
                    var srcY0 = PadPx;
                    for (var y = 0; y < LargeCellIconPx; y++)
                    {
                        var rowPtr = basePtr + (srcY0 + y) * stride;
                        var dstRow = y * LargeCellIconPx;
                        for (var x = 0; x < LargeCellIconPx; x++)
                        {
                            mask[dstRow + x] = rowPtr[(srcX0 + x) * 4 + 3];
                        }
                    }

                    masks[iconIdx] = mask;
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            masks[(int)HdIcon.Link] = RasterizeLinkMasterMask96();
            return masks;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Generates a mathematically exact 4x4-supersampled 96x96 master alpha mask
    /// for a crisp 45-degree diagonal two-link chain icon matching the stroke weight
    /// and visual density of the embedded icon sheet.
    /// </summary>
    private static byte[] RasterizeLinkMasterMask96()
    {
        const int size = LargeCellIconPx;
        const int ss = 4;
        const float strokeHalf = 0.092f;
        const float radius = 0.285f;
        const float arcCenter = 0.44f;
        const float innerEnd = 0.14f;
        const float bridgeHalf = 0.30f;
        const float invSqrt2 = 0.70710678f;

        static float Hypot(float a, float b) => MathF.Sqrt(a * a + b * b);

        static float DistSegment(float px, float py, float ax, float ay, float bx, float by)
        {
            var dx = bx - ax;
            var dy = by - ay;
            var lenSq = dx * dx + dy * dy;
            var t = lenSq > 1e-6f ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0f, 1f) : 0f;
            var cx = ax + dx * t;
            var cy = ay + dy * t;
            return Hypot(px - cx, py - cy);
        }

        static float DistArch(float u, float v)
        {
            // Symmetric U-arch along +u with semicircular cap centered at (+arcCenter, 0)
            // and open arms extending inward to +innerEnd at v = +/-radius.
            var absU = MathF.Abs(u);
            var absV = MathF.Abs(v);
            var dCap = absU >= arcCenter
                ? MathF.Abs(Hypot(absU - arcCenter, absV) - radius)
                : MathF.Min(
                    Hypot(absU - arcCenter, absV - radius),
                    Hypot(absU - arcCenter, absV + radius));
            var dArm = DistSegment(absU, absV, innerEnd, radius, arcCenter, radius);
            return MathF.Min(dCap, dArm);
        }

        var mask = new byte[size * size];
        var halfPixelNorm = 1f / size;
        var edgeAA = halfPixelNorm * 0.85f;

        for (var y = 0; y < size; y++)
        {
            var row = y * size;
            for (var x = 0; x < size; x++)
            {
                var cov = 0f;
                for (var sy = 0; sy < ss; sy++)
                {
                    var ny = ((y + (sy + 0.5f) / ss) / size) * 2f - 1f;
                    for (var sx = 0; sx < ss; sx++)
                    {
                        var nx = ((x + (sx + 0.5f) / ss) / size) * 2f - 1f;
                        // Rotate -45 deg so chain links run cleanly from bottom-left to top-right.
                        var u = (nx - ny) * invSqrt2;
                        var v = (nx + ny) * invSqrt2;

                        var dArch = DistArch(u, v);
                        var dBridge = DistSegment(u, v, -bridgeHalf, 0f, bridgeHalf, 0f);
                        var sd = MathF.Min(dArch, dBridge) - strokeHalf;
                        var sampleAlpha = Math.Clamp(0.5f - sd / (2f * edgeAA), 0f, 1f);
                        cov += sampleAlpha;
                    }
                }

                mask[row + x] = (byte)Math.Clamp((int)MathF.Round((cov / (ss * ss)) * 255f), 0, 255);
            }
        }

        return mask;
    }

    private void EvictIfNeeded()
    {
        while (dynamicCache.Count > MaxDynamicCacheEntries)
        {
            DynamicIconKey? oldestKey = null;
            var oldestFrame = long.MaxValue;
            foreach (var pair in dynamicCache)
            {
                if (pair.Value.LastUsedFrame < oldestFrame)
                {
                    oldestFrame = pair.Value.LastUsedFrame;
                    oldestKey = pair.Key;
                }
            }

            if (oldestKey is null)
            {
                break;
            }

            var removed = dynamicCache[oldestKey.Value];
            dynamicCache.Remove(oldestKey.Value);
            deferredDisposals.Add((removed.Texture, frameCounter + DisposeDelayFrames));
        }
    }

    private void DrainDeferredDisposals(bool forceAll)
    {
        for (var i = deferredDisposals.Count - 1; i >= 0; i--)
        {
            var (wrap, disposeAt) = deferredDisposals[i];
            if (forceAll || frameCounter >= disposeAt)
            {
                try
                {
                    wrap.Dispose();
                }
                catch
                {
                }

                deferredDisposals.RemoveAt(i);
            }
        }
    }

    private readonly record struct DynamicIconKey(HdIcon Icon, int SizePx, int SharpnessBucket);

    private sealed class DynamicIconEntry(IDalamudTextureWrap texture)
    {
        public IDalamudTextureWrap Texture { get; } = texture;
        public long LastUsedFrame;
    }
}
