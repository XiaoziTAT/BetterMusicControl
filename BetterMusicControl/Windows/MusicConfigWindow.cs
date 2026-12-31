using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow : Window
{
    private static readonly Vector4 AccentGreen = new(0.10f, 0.78f, 0.46f, 1f);
    private static readonly Vector4 WarnColor = new(1f, 0.62f, 0.36f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.48f, 0.44f, 1f);

    private readonly Plugin plugin;
    private volatile IReadOnlyList<SystemFontEntry> systemFonts = [];
    private volatile bool systemFontsLoaded;
    private int systemFontScanInProgress;
    private string fontSearchFilter = string.Empty;
    private bool pendingColorSave;
    private string cachedSystemFontKey = string.Empty;
    private string? cachedSystemFontResolved;
    private string cachedCustomFontPath = string.Empty;
    private bool cachedCustomFontValid;
    private bool editingCustomFontPath;
    private string customFontPathBuffer = string.Empty;
    private bool editingQuickLaunchCustomPath;
    private string quickLaunchCustomPathBuffer = string.Empty;
    private bool editingQuickLaunchCustomArgs;
    private string quickLaunchOverrideTargetKey = string.Empty;
    private bool editingQuickLaunchOverridePath;
    private string quickLaunchOverridePathBuffer = string.Empty;
    private bool hasWindowRect;
    private bool collapsedThisFrame;
    private Vector2 lastWindowPos;
    private Vector2 lastWindowSize;
    private bool fontEditorShown;
    private bool launchEditorShown;
    private static readonly string[] Pages =
        ["悬浮窗###TabWindow", "外观###TabAppearance", "字体###TabFonts", "播放器###TabPlayer", "高级###TabAdvanced"];


    public bool ContainsScreenPoint(Vector2 pt)
    {
        if (!IsOpen || !hasWindowRect || lastWindowSize.X <= 1f || lastWindowSize.Y <= 1f)
        {
            return false;
        }

        var height = collapsedThisFrame ? MathF.Max(26f, ImGui.GetFrameHeight() + 4f) : lastWindowSize.Y;
        return pt.X >= lastWindowPos.X
            && pt.X <= lastWindowPos.X + lastWindowSize.X
            && pt.Y >= lastWindowPos.Y
            && pt.Y <= lastWindowPos.Y + height;
    }

    public MusicConfigWindow(Plugin plugin)
        : base("BetterMusicControl · 设置###BetterMusicControlConfig")
    {
        this.plugin = plugin;
        Size = new Vector2(540f, 490f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420f, 360f),
            MaximumSize = new Vector2(820f, 860f),
        };
    }

    public override void PreDraw()
    {
        collapsedThisFrame = true;
    }

    public override void OnClose()
    {
        hasWindowRect = false;
        collapsedThisFrame = false;
        CommitPendingCustomFontEdit();
        CommitPendingQuickLaunchEdits();
        if (pendingColorSave)
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }
    }

    public override void Draw()
    {
        hasWindowRect = true;
        collapsedThisFrame = false;
        lastWindowPos = ImGui.GetWindowPos();
        lastWindowSize = ImGui.GetWindowSize();
        var config = plugin.Config;
        if (pendingColorSave && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }

        var state = plugin.Current;
        if (state.HasSession)
            ImGui.TextColored(AccentGreen, $"已连接  ·  {state.SourceDisplayName}");
        else
            ImGui.TextDisabled("等待播放器");
        if (ImGui.GetItemRectSize().X + 11 * ImGui.GetFontSize() < ImGui.GetContentRegionAvail().X)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("  ·  /music 或 /bmc");
            if (ImGui.IsItemHovered())
                DrawingPrimitives.SetTooltip(config, "playpause / next / prev / seek <秒> / lock / hide / config", useOverlayFontScale: false);
        }
        ImGui.Spacing();
        fontEditorShown = launchEditorShown = false;
        using var tabBar = ImRaii.TabBar("##BetterMusicControlConfigTabs");
        if (!tabBar)
        {
            return;
        }

        for (var i = 0; i < Pages.Length; i++)
        {
            using var tab = ImRaii.TabItem(Pages[i]);
            if (!tab) continue;
            ImGui.Spacing();
            using var page = ImRaii.Child(Pages[i], Vector2.Zero);
            if (!page) continue;
            switch (i)
            {
                case 0: DrawWindowTab(config); break;
                case 1: DrawAppearanceTab(config); break;
                case 2: DrawFontsTab(config); break;
                case 3: DrawPlayerTab(config); break;
                case 4: DrawAdvancedTab(config); break;
            }
        }

        if (!fontEditorShown && editingCustomFontPath) CommitPendingCustomFontEdit();
        if (!launchEditorShown && (editingQuickLaunchCustomPath || editingQuickLaunchOverridePath || editingQuickLaunchCustomArgs))
            CommitPendingQuickLaunchEdits();
    }

    private static void Hint(string text, Vector4? color = null)
    {
        using var muted = ImRaii.PushColor(ImGuiCol.Text, color ?? ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.PushTextWrapPos(0);
        try { ImGui.TextUnformatted(text); }
        finally { ImGui.PopTextWrapPos(); }
    }

    private static void Field(string label)
    {
        var start = ImGui.GetCursorPosX();
        var width = ImGui.GetContentRegionAvail().X;
        var em = ImGui.GetFontSize();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (width >= 15 * em) ImGui.SameLine(start + Math.Min(7.5f * em, width * .36f));
        ImGui.SetNextItemWidth(-1f);
    }

    private static bool Choice(string label, string id, int current, string[] items, out int selected)
    {
        Field(label);
        selected = Math.Clamp(current, 0, items.Length - 1);
        using var combo = ImRaii.Combo(id, items[selected]);
        if (!combo) return false;
        for (var i = 0; i < items.Length; ++i)
        {
            if (ImGui.Selectable(items[i], i == current)) selected = i;
            if (i == current) ImGui.SetItemDefaultFocus();
        }
        return selected != current;
    }

    private void SaveAfterEdit()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            plugin.SaveConfig();
        }
    }
}
