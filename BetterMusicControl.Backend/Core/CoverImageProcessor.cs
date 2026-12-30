using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

namespace BetterMusicControl.Core;

/// <summary>
/// Pure image processing used by the artwork cache. These methods only touch
/// the supplied paths and are safe to call on a worker thread.
/// </summary>
public static class CoverImageProcessor
{
    internal static bool CanDecode(string path) =>
        LoadScaledArgbPixels(path, 1, 1, centerSquareCrop: false) is not null;

    public static Vector4 ExtractAccent(string coverPath, Vector4 fallback)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return fallback;
        }

        try
        {
            // Downsample directly to 28x28 and read via LockBits (with WIC fallback
            // for WebP/modern formats unsupported by GDI+).
            const int sampleSize = 28;
            var pixels = LoadScaledArgbPixels(coverPath, sampleSize, sampleSize, centerSquareCrop: false);
            if (pixels is null)
            {
                return fallback;
            }

            var weightSum = 0f;
            var colorSum = Vector3.Zero;

            for (var i = 0; i < pixels.Length; i++)
            {
                var argb = pixels[i];
                var a = (argb >> 24) & 0xFF;
                if (a < 96)
                {
                    continue;
                }

                var r = (argb >> 16) & 0xFF;
                var gCh = (argb >> 8) & 0xFF;
                var b = argb & 0xFF;
                var maximum = Math.Max(r, Math.Max(gCh, b));
                var minimum = Math.Min(r, Math.Min(gCh, b));
                var colorfulness = (maximum - minimum) / 255.0;
                var luminance = (r * 0.2126 + gCh * 0.7152 + b * 0.0722) / 255.0;
                if (luminance < 0.035 || luminance > 0.97)
                {
                    continue;
                }

                var midpoint = Math.Max(0.0, 1.0 - Math.Abs(luminance - 0.52) * 1.35);
                var weight = (float)(0.12 + colorfulness * 2.25 + midpoint * 0.45);
                colorSum += new Vector3(r, gCh, b) / 255f * weight;
                weightSum += weight;
            }

            if (weightSum < 0.001f)
            {
                return fallback;
            }

            var color = colorSum / weightSum;
            var range = Math.Max(color.X, Math.Max(color.Y, color.Z))
                        - Math.Min(color.X, Math.Min(color.Y, color.Z));
            if (range < 0.09f)
            {
                return fallback;
            }

            var peak = Math.Max(color.X, Math.Max(color.Y, color.Z));
            var scale = peak > 0.75f ? 0.75f / peak : peak < 0.22f ? 0.22f / Math.Max(peak, 0.01f) : 1f;
            return new Vector4(
                Math.Clamp(color.X * scale, 0.05f, 0.85f),
                Math.Clamp(color.Y * scale, 0.05f, 0.85f),
                Math.Clamp(color.Z * scale, 0.05f, 0.85f),
                1f);
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    /// Writes a square, blurred PNG. Returns <paramref name="outputPath"/> on
    /// success and an empty string for a missing/corrupt/unsupported image.
    /// </summary>
    public static string BuildBlurredBackdrop(string coverPath, string outputPath, int size = 64, int radius = 4)
    {
        if (string.IsNullOrWhiteSpace(coverPath)
            || !File.Exists(coverPath)
            || string.IsNullOrWhiteSpace(outputPath)
            || size < 8
            || radius < 1)
        {
            return string.Empty;
        }

        var directory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrEmpty(directory))
        {
            return string.Empty;
        }

        var tempPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            var pixels = LoadScaledArgbPixels(coverPath, size, size, centerSquareCrop: true);
            if (pixels is null)
            {
                return string.Empty;
            }

            pixels = BoxBlur(pixels, size, size, radius);
            pixels = BoxBlur(pixels, size, size, radius);
            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            CopyToBitmap(bitmap, pixels);

            bitmap.Save(tempPath, ImageFormat.Png);
            File.Move(tempPath, outputPath, overwrite: true);
            return outputPath;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    public static int[] BoxBlur(int[] source, int width, int height, int radius)
    {
        if (source.Length != width * height || width <= 0 || height <= 0 || radius < 1)
        {
            return source.ToArray();
        }

        var horizontal = new int[source.Length];
        var result = new int[source.Length];
        var count = radius * 2 + 1;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                long alpha = 0, red = 0, green = 0, blue = 0;
                for (var offset = -radius; offset <= radius; offset++)
                {
                    var color = source[y * width + Math.Clamp(x + offset, 0, width - 1)];
                    alpha += (color >> 24) & 0xFF;
                    red += (color >> 16) & 0xFF;
                    green += (color >> 8) & 0xFF;
                    blue += color & 0xFF;
                }

                horizontal[y * width + x] = ((int)(alpha / count) << 24)
                    | ((int)(red / count) << 16)
                    | ((int)(green / count) << 8)
                    | (int)(blue / count);
            }
        }

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                long alpha = 0, red = 0, green = 0, blue = 0;
                for (var offset = -radius; offset <= radius; offset++)
                {
                    var color = horizontal[Math.Clamp(y + offset, 0, height - 1) * width + x];
                    alpha += (color >> 24) & 0xFF;
                    red += (color >> 16) & 0xFF;
                    green += (color >> 8) & 0xFF;
                    blue += color & 0xFF;
                }

                result[y * width + x] = ((int)(alpha / count) << 24)
                    | ((int)(red / count) << 16)
                    | ((int)(green / count) << 8)
                    | (int)(blue / count);
            }
        }

        return result;
    }

    private static int[]? LoadScaledArgbPixels(string coverPath, int width, int height, bool centerSquareCrop)
    {
        try
        {
            using var source = Image.FromFile(coverPath);
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Black);
                if (centerSquareCrop)
                {
                    graphics.CompositingQuality = CompositingQuality.HighQuality;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    var side = Math.Min(source.Width, source.Height);
                    graphics.DrawImage(
                        source,
                        new Rectangle(0, 0, width, height),
                        new Rectangle((source.Width - side) / 2, (source.Height - side) / 2, side, side),
                        GraphicsUnit.Pixel);
                }
                else
                {
                    graphics.InterpolationMode = InterpolationMode.Bilinear;
                    graphics.DrawImage(source, new Rectangle(0, 0, width, height));
                }
            }

            var pixels = new int[width * height];
            CopyFromBitmap(bitmap, pixels);
            return pixels;
        }
        catch
        {
            // Fall back to Windows Imaging Component (WIC) for formats GDI+ cannot decode (e.g. WebP).
            return TryLoadScaledArgbPixelsWic(coverPath, width, height, centerSquareCrop);
        }
    }

    private static int[]? TryLoadScaledArgbPixelsWic(string coverPath, int width, int height, bool centerSquareCrop)
    {
        try
        {
            using var stream = new FileStream(coverPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ras = stream.AsRandomAccessStream();
            var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
            var srcWidth = decoder.PixelWidth;
            var srcHeight = decoder.PixelHeight;
            if (srcWidth == 0 || srcHeight == 0)
            {
                return null;
            }

            var transform = new BitmapTransform
            {
                InterpolationMode = BitmapInterpolationMode.Fant,
            };

            if (centerSquareCrop)
            {
                var side = Math.Min(srcWidth, srcHeight);
                var scale = (double)width / side;
                var scaledW = Math.Max((uint)width, (uint)Math.Round(srcWidth * scale));
                var scaledH = Math.Max((uint)height, (uint)Math.Round(srcHeight * scale));
                transform.ScaledWidth = scaledW;
                transform.ScaledHeight = scaledH;
                transform.Bounds = new BitmapBounds
                {
                    X = (scaledW - (uint)width) / 2,
                    Y = (scaledH - (uint)height) / 2,
                    Width = (uint)width,
                    Height = (uint)height,
                };
            }
            else
            {
                transform.ScaledWidth = (uint)width;
                transform.ScaledHeight = (uint)height;
            }

            var pixelProvider = decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();
            var rawBytes = pixelProvider.DetachPixelData();
            var expectedBytes = width * height * 4;
            if (rawBytes is null || rawBytes.Length < expectedBytes)
            {
                return null;
            }

            var pixels = new int[width * height];
            Buffer.BlockCopy(rawBytes, 0, pixels, 0, expectedBytes);
            return pixels;
        }
        catch
        {
            return null;
        }
    }

    private static void CopyFromBitmap(Bitmap bitmap, int[] dest)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride == bitmap.Width * 4)
            {
                Marshal.Copy(data.Scan0, dest, 0, dest.Length);
            }
            else
            {
                for (var y = 0; y < bitmap.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, dest, y * bitmap.Width, bitmap.Width);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void CopyToBitmap(Bitmap bitmap, int[] src)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (data.Stride == bitmap.Width * 4)
            {
                Marshal.Copy(src, 0, data.Scan0, src.Length);
            }
            else
            {
                for (var y = 0; y < bitmap.Height; y++)
                {
                    Marshal.Copy(src, y * bitmap.Width, data.Scan0 + y * data.Stride, bitmap.Width);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
