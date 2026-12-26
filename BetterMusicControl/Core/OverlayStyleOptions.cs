using System.Numerics;

namespace BetterMusicControl.Core;

public enum OverlayFontSource
{
    NotoSansCjkMedium = 0,
    NotoSansCjkRegular = 1,
    SystemFont = 2,
    CustomFile = 3,
    GameAxis = 4,
}

public enum OverlayIdleMode
{
    Lyrics = 0,
    MiniVinyl = 1,
}

public enum MiniExpandDirection
{
    Auto = 0,
    Right = 1,
    Left = 2,
}

public sealed record SystemFontEntry(string FileName, string DisplayName, string FullPath);

public static class SystemFontCatalog
{
    private static readonly (string FileName, string DisplayName)[] KnownFonts =
    [
        ("msyh.ttc", "微软雅黑 (msyh.ttc)"),
        ("msyhbd.ttc", "微软雅黑 粗体 (msyhbd.ttc)"),
        ("msyhl.ttc", "微软雅黑 细体 (msyhl.ttc)"),
        ("Deng.ttf", "等线 (Deng.ttf)"),
        ("Dengb.ttf", "等线 粗体 (Dengb.ttf)"),
        ("simhei.ttf", "黑体 (simhei.ttf)"),
        ("simkai.ttf", "楷体 (simkai.ttf)"),
        ("simsun.ttc", "宋体 (simsun.ttc)"),
        ("simfang.ttf", "仿宋 (simfang.ttf)"),
        ("STXIHEI.TTF", "华文细黑 (STXIHEI.TTF)"),
        ("STZHONGS.TTF", "华文中宋 (STZHONGS.TTF)"),
        ("segoeui.ttf", "Segoe UI (segoeui.ttf)"),
    ];

    private static readonly string[] SupportedExtensions = [".ttf", ".otf", ".ttc"];

    public static IReadOnlyList<SystemFontEntry> ScanInstalledFonts()
    {
        var directories = GetFontDirectories();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<SystemFontEntry>();

        // Curated common CJK/UI fonts first for quick selection.
        foreach (var (fileName, displayName) in KnownFonts)
        {
            var found = FindInDirectories(directories, fileName);
            if (found is not null && seen.Add(fileName))
            {
                entries.Add(new SystemFontEntry(fileName, displayName, found));
            }
        }

        // Then append any other installed TTF/OTF/TTC fonts (including user-installed
        // Noto, Source Han, LXGW WenKai, HarmonyOS Sans, PingFang, etc.).
        var extra = new List<SystemFontEntry>();
        foreach (var dir in directories)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var ext = Path.GetExtension(file);
                    if (!SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var name = Path.GetFileName(file);
                    if (seen.Add(name))
                    {
                        extra.Add(new SystemFontEntry(name, name, file));
                    }
                }
            }
            catch
            {
            }
        }

        extra.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        entries.AddRange(extra);
        return entries;
    }

    public static string? ResolveSystemFontPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var trimmed = fileName.Trim();
        if (Path.IsPathRooted(trimmed) && File.Exists(trimmed))
        {
            return trimmed;
        }

        return FindInDirectories(GetFontDirectories(), trimmed);
    }

    public static string GetFontSourceLabel(OverlayFontSource source) => source switch
    {
        OverlayFontSource.NotoSansCjkMedium => "思源黑体 Medium（推荐）",
        OverlayFontSource.NotoSansCjkRegular => "思源黑体 Regular",
        OverlayFontSource.SystemFont => "系统字体",
        OverlayFontSource.CustomFile => "自定义字体",
        OverlayFontSource.GameAxis => "游戏内置字体（Axis）",
        _ => "思源黑体 Medium（推荐）",
    };

    private static string[] GetFontDirectories()
    {
        var systemFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userFonts = string.IsNullOrWhiteSpace(localAppData)
            ? string.Empty
            : Path.Combine(localAppData, "Microsoft", "Windows", "Fonts");

        return new[] { userFonts, systemFonts }
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? FindInDirectories(IEnumerable<string> directories, string fileName)
    {
        foreach (var dir in directories)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

public static class OverlayColorPresets
{
    public static readonly Vector4 DefaultAccent = new(0.07f, 0.76f, 0.43f, 1f);
    public static readonly Vector4 LightInk = new(0.105f, 0.122f, 0.150f, 1f);
    public static readonly Vector4 LightMuted = new(0.42f, 0.46f, 0.52f, 1f);
    public static readonly Vector4 DarkInk = new(0.95f, 0.965f, 0.985f, 1f);
    public static readonly Vector4 DarkMuted = new(0.62f, 0.67f, 0.74f, 1f);
    public static readonly Vector4 DarkBackground = new(0.085f, 0.095f, 0.125f, 1f);
}
