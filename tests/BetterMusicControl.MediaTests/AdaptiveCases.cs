using BetterMusicControl.Windows;
using System.Globalization;
using System.Text.Json;
using BetterMusicControl;
using BetterMusicControl.Core;

// Keep the offline test executable independent of the game host. Only the configuration
// interface is substituted. The settings, migration and normalization are production code.
namespace Dalamud.Configuration
{
    public interface IPluginConfiguration { int Version { get; set; } }
}

internal static class AdaptiveCases
{
    public static void Run(Action<bool, string> Expect)
    {
        var env = new LayoutInput(1920, 1080, 1, 1);
        var normal = AdaptiveTypography.Resolve(env, 346, 70);
        var smallFace = AdaptiveTypography.Resolve(env with { InkHeightEm = .82 }, 346, 70);
        Expect(smallFace.PrimaryPx > normal.PrimaryPx, "字面偏小的字体得到补偿");
        Expect(AdaptiveTypography.Resolve(env, 175, 70).PrimaryPx < normal.PrimaryPx, "窄卡片只做有限收缩");
        Expect(AdaptiveTypography.Resolve(env, 346, 22).NeedsMoreHeight, "高度不足时标记重排，不无限缩字");
        Expect(Math.Abs(AdaptiveTypography.Resolve(env with { Width = 3440 }, 346, 70).PrimaryPx
            - normal.PrimaryPx) < .1, "相同高度的超宽屏不按横向宽度放大");
        Expect(AdaptiveTypography.Resolve(env with { DpiScale = 1.5 }, 346, 70).PrimaryPx
            > normal.PrimaryPx, "显示缩放上调后字号随之增加");
        var equilibrated = new StablePixels();
        Expect(equilibrated.Sample(20.4, 0) == 20 && Enumerable.Range(1, 100)
            .All(i => equilibrated.Sample(i % 2 == 0 ? 20.53 : 20.47, i * .02) == 20),
            "在半像素边界来回振荡 100 次不切换字号");
        Expect(equilibrated.Sample(21.1, 3) == 20 && equilibrated.Sample(21.1, 3.20) == 20
            && equilibrated.Sample(21.1, 3.26) == 21, "稳定越过边界后只提交一次新字号");
        var scans = 0;
        foreach (var ratio in new double[] { 1.25, 1.6, 16d/9, 21d/9, 32d/9 })
        foreach (var dpi in new double[] { 1, 1.25, 1.5, 2 })
        foreach (var scale in new double[] { .8, 1, 1.25, 1.5, 2 })
        {
            Typography? prev = null;
            for (int h = 720; h <= 2880; ++h)
            {
                var e = env with { Width = h * ratio, Height = h, DpiScale = dpi, DalamudScale = scale };
                double ui = AdaptiveTypography.WindowScale(e);
                var t = AdaptiveTypography.Resolve(e, 300 * ui, 60 * ui);
                if (t.NeedsMoreHeight || !double.IsFinite(t.PrimaryPx) || t.PrimaryPx + t.SecondaryPx > 60 * ui + .001
                    || prev is { } old && (Math.Abs(t.PrimaryPx - old.PrimaryPx) > .04 || t.PrimaryPx < old.PrimaryPx - .001))
                    throw new Exception($"Unexpected size {t} at {e}");
                prev = t;
                scans++;
            }
        }
        Expect(scans > 0, $"{scans} 组视口、DPI 和卫月缩放组合连续扫描");
        Edges Edge(double opacity, double icon = 16) => AdaptiveEdges.Resolve(20, icon, .6, opacity, .05, .90, false);
        double jump = 0;
        for (int i=1; i<=1000; ++i)
        {
            var a = Edge((i - 1) * .001);
            var b = Edge(i * .001);
            jump = Math.Max(jump, Math.Abs(a.OutlinePx - b.OutlinePx));
            if (a.OutlinePx < b.OutlinePx || b.ShadowAlpha != 0) throw new Exception("Edge slope or shadow");
        }
        Expect(jump < .003, $"不透明度每步 0.1 个百分点，最大描边变化 {jump:F4} px，尊重阴影关闭");
        Expect(Edge(.7, 12).TextSharpness == Edge(.7, 36).TextSharpness
            && Edge(.7, 12).IconSharpness > Edge(.7, 36).IconSharpness, "图标尺寸独立影响图标锐度");
        Expect(Edge(.9).OutlinePx < AdaptiveEdges.Resolve(20, 16, .6, .9, .4, .6, false).OutlinePx,
            "前背景对比不足时增加描边");
        const string line = "列车驶过最后一座小桥，窗边的橘猫伸了个懒腰。";
        ScrollPlan Plan(double duration, double width = 240, double em = 20, double speed = 32) =>
            AdaptiveScroll.Plan(line, (_, n) => n * em, width, em, duration, speed);
        var regular = Plan(4);
        Expect(regular.At(0).OffsetPx == 0 && regular.At(3.99).OffsetPx == 200, "正常时间轴首尾停留");
        var atPause = regular.At(1.9);
        Expect(Enumerable.Range(0, 1440).All(_ => regular.At(1.9) == atPause), "暂停 1440 帧位置不变");
        Expect(regular.At(2.9).OffsetPx > atPause.OffsetPx && regular.At(1.1).OffsetPx < atPause.OffsetPx,
            "同一句内前进、回退均按媒体时间定位");
        Expect(Plan(3, 450).At(2).OffsetPx == 0 && Plan(3, 450).Pages.Length == 0, "整句可见时静止");
        Expect(Plan(0).Duration > 0 && double.IsFinite(Plan(double.NaN).At(1).OffsetPx), "缺失时长时回退估算");
        var fast = Plan(1.6);
        Expect(fast.Pages.Length == 2 && fast.Pages[0].Length == 11 && fast.At(.81).Start == 11
            && !fast.Limited, "短时间长句按逗号分成两段，保留单行高度");
        Expect(Plan(.25).Limited && Plan(.25).Duration == .25, "极短时长标记阅读时间不足，不虚构可用秒数");
        var mixed = "甲👨‍👩‍👦乙é。测试";
        var graphemes = StringInfo.ParseCombiningCharacters(mixed);
        var unicode = AdaptiveScroll.Plan(mixed, (start, len) =>
            StringInfo.ParseCombiningCharacters(mixed.Substring(start, len)).Length * 20, 40, 20, .65);
        Expect(unicode.Pages.Length > 1 && unicode.Pages.All(p => graphemes.Contains(p.Start))
            && string.Concat(unicode.Pages.Select(p => mixed.Substring(p.Start, p.Length))) == mixed,
            "换段不拆组合字符或家庭表情，不吞字");
        int plans = 0;
        foreach (double speed in new double[] { 10, 32, 60, 100 })
        foreach (double scale in new double[] { .75, 1, 1.25, 1.5, 2 })
        foreach (double width in new double[] { 140, 222, 256, 350, 412, 438, 462 })
        foreach (double time in new double[] { .4, 1.2, 1.6, 2, 3, 5, 10, 25 })
        {
            var p = Plan(time, width * scale, 20 * scale, speed);
            if (p.Pages.Length != 0)
            {
                if (p.Pages.Sum(a => a.Length) != line.Length || p.Pages.Any(a => a.Length * 20 > width + .001))
                    throw new Exception("Page overflow");
            }
            else
            {
                if (p.Peak > p.SpeedLimit + 1e-6 || Math.Abs(p.At(time).OffsetPx - p.Distance) > .001)
                    throw new Exception("Peak or end");
                foreach (var fps in new[] { 30, 60, 144 })
                {
                    double prev = 0;
                    for (int i = 0; i <= Math.Ceiling(fps*time); ++i)
                    {
                        var off = p.At(i/(double)fps).OffsetPx;
                        if (!double.IsFinite(off) || off < prev - .0001 || off > p.Distance + .0001
                            || (off - prev) * fps > p.SpeedLimit + .001) throw new Exception("Motion bound");
                        prev = off;
                    }
                }
            }
            plans++;
        }
        Expect(plans == 1120, $"{plans} 组滚动方案通过，连续滚动在 30、60、144 FPS 验证单调性与峰值");
        Expect(Plan(4, speed: 20).Peak < regular.Peak && Plan(4, speed: 55).Peak > regular.Peak,
            "三种偏好对同一句的连续滚速有实际影响");
        Expect(LyricScrollMath.Offset(500, 240, 1, 50, 50, null, false) == 0 &&
            LyricScrollMath.Offset(500, 240, 2.25f, 50, 50, null, false) == 50 &&
            LyricScrollMath.Offset(500, 240, 12.25f, 50, 50, null, false) == 0,
            "手动滚速和标题保留起始停留与循环间距");
        Expect(LyricScrollMath.Offset(500, 240, 1, 50, 50, 350, true) == 260 &&
            LyricScrollMath.Offset(500, 240, 1, 50, 50, 350, false) == 350,
            "智能滚动停在句尾，手动循环淡出保留原位移");
        var vector = new Configuration { TextShadow = false, TextOutlineThickness = 1.25f, VectorTextSharpness = 1.07f };
        float TextAt(EdgeMode mode)
        {
            vector.Edges = mode;
            return VectorRenderTuning.Resolve(vector, false, 18, 0xff171717u).TextSharpness;
        }
        var balanced = TextAt(EdgeMode.Balanced);
        Expect(TextAt(EdgeMode.Soft) < balanced && TextAt(EdgeMode.Crisp) > balanced,
            "柔和、均衡、清晰的实际文字锐度依次增加");
        var ink = new System.Numerics.Vector4(.10f, .11f, .15f, 1f);
        Expect(VectorRenderTuning.Icon(vector, false, 14, ink) > VectorRenderTuning.Icon(vector, false, 30, ink),
            "小图标根据自己的绘制尺寸增强边缘");
        var opaque = VectorRenderTuning.Resolve(vector, false, 18, 0xff171717u);
        vector.BackgroundOpacity = .15f;
        var translucent = VectorRenderTuning.Resolve(vector, false, 18, 0xff171717u);
        Expect(translucent.OutlineThicknessPx > opaque.OutlineThicknessPx && translucent.ShadowOpacity == 0,
            "透明卡片加强描边，保持投影关闭");
        Expect(TextAt(EdgeMode.Manual) == 1.07f &&
            VectorRenderTuning.Resolve(vector, false, 18, 0xff171717u).OutlineThicknessPx == 1.25f,
            "手动锐度与手动描边独立于自动模式");
        vector.TextOutlineAutoColor = false;
        vector.ApplyTransparentLyricPreset();
        vector.ResetAppearanceToDefault();
        Expect(vector.TextOutlineThickness == 1.25f && !vector.TextOutlineAutoColor,
            "切换主题和重置外观均保留手动描边");
        var invalid = AdaptiveScroll.Plan("测试", (_, _) => 0, double.NaN, double.NaN, 0);
        Expect(invalid.At(double.NaN).OffsetPx == 0 && invalid.Pages.Length == 0, "测量无效时保持静止");
        var fresh = new Configuration();
        fresh.Normalize();
        Expect(fresh.Sizing == SizingMode.Adaptive && fresh.Edges == EdgeMode.Balanced &&
            fresh.Scroll == ScrollMode.Balanced && !fresh.AutoLaunchPlayerOnStartup, "新配置默认智能均衡，不自动启动播放器");
        for (var flags = 0; flags < 8; ++flags)
        {
            var c = new Configuration
            {
                Version = 10, AutoLayoutSizing = (flags & 1) != 0, VectorRenderAutoTune = (flags & 2) != 0,
                AutoAdaptiveLyricSpeed = (flags & 4) != 0, UiScale = 1.25f, PrimaryFontSize = 26,
                VectorTextSharpness = 1.33f, MarqueeSpeed = 47, QuickLaunchEnabled = false,
            };
            c.Normalize();
            c.Normalize();
            Expect(c.Version == Configuration.CurrentVersion &&
                c.Sizing == ((flags & 1) != 0 ? SizingMode.Adaptive : SizingMode.Manual) &&
                c.Edges == ((flags & 2) != 0 ? EdgeMode.Balanced : EdgeMode.Manual) &&
                c.Scroll == ((flags & 4) != 0 ? ScrollMode.Balanced : ScrollMode.Manual) &&
                c.VectorTextSharpness == 1.33f && c.MarqueeSpeed == 47 && !c.QuickLaunchEnabled,
                $"RC1 三项开关组合 {flags} 迁移两次保留设置");
        }
        fresh.UiScale = 1.15f;
        fresh.PrimaryFontSize = 29;
        fresh.Automatic = new DisplaySettings(1.34f, 20, 14, 15, .65f);
        fresh.SetSizing(SizingMode.TextOnly);
        Expect(fresh.TextOnlyScale == 1.34f, "仅适配字号捕获当前实际缩放");
        fresh.Automatic = new DisplaySettings(1.34f, 21, 15, 16, .66f);
        fresh.Scroll = ScrollMode.Compact;
        fresh.Edges = EdgeMode.Soft;
        fresh.ReadingScale = 1.17f;
        fresh.Normalize();
        var saved = JsonSerializer.Serialize(fresh);
        var loaded = JsonSerializer.Deserialize<Configuration>(saved)!;
        loaded.Normalize();
        Expect(!saved.Contains("Automatic") && !saved.Contains("Display") &&
            loaded.Sizing == SizingMode.TextOnly && loaded.TextOnlyScale == 1.34f &&
            loaded.Scroll == ScrollMode.Compact && loaded.Edges == EdgeMode.Soft && loaded.ReadingScale == 1.17f,
            "保存后还原三项偏好和固定比例，不写入运行时布局");
        loaded.SetSizing(SizingMode.Manual);
        loaded.Normalize();
        Expect(loaded.Display.PrimaryFontSize == 29 && loaded.Display.UiScale == 1.15f && !loaded.AutoLayoutSizing,
            "切回手动后恢复原始字号和缩放");
        loaded.ReadingScale = float.NaN;
        loaded.TextOnlyScale = float.PositiveInfinity;
        loaded.Scroll = (ScrollMode)99;
        loaded.Normalize();
        Expect(loaded.ReadingScale == 1 && loaded.TextOnlyScale == 1 && loaded.Scroll == ScrollMode.Balanced,
            "越界偏好与非有限值安全回退");
    }
}
