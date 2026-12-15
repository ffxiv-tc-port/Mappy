using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using KamiLib.Classes;
using Mappy.Data;

namespace Mappy.Classes.MapWindowComponents;

/// <summary>
/// 工具列的「標記篩選」：暫時關掉某個插件放的標記或路線來源。開關與設定頁「插件標記」「疊加層」分頁是同一份（IpcSourceEnabled）。
/// 只在繪製執行緒使用。
/// </summary>
public sealed class MarkerFilterPopup
{
    private const string PopupId = "Mappy_Marker_Filter";
    private const long FilteredCheckIntervalMs = 1000;

    private readonly List<(string Source, int Count)> routeSummary = [];
    private readonly List<string> routeSources = [];
    private bool anyFiltered;
    private long nextFilteredCheck;

    public bool IsOpen { get; private set; }

    /// <summary>只畫按鈕與藍點；彈出窗另外呼叫 <see cref="DrawPopup"/>（要在同一個 ID 範圍、按鈕用的樣式之外）。</summary>
    /// <param name="drawButton">畫按鈕的方法（經典／卡片樣式各自的畫法）；回傳 true＝按下。</param>
    public void DrawButton(Func<FontAwesomeIcon, string, string, bool> drawButton)
    {
        UpdateFilteredState();

        var tooltip = anyFiltered
            ? "標記篩選（目前有來源被關閉）\n暫時隱藏某個插件放的標記或路線"
            : "標記篩選\n暫時隱藏某個插件放的標記或路線";

        if (drawButton(FontAwesomeIcon.Filter, "markerFilter", tooltip)) {
            ImGui.OpenPopup(PopupId);
        }

        if (anyFiltered) {
            var max = ImGui.GetItemRectMax();
            var min = ImGui.GetItemRectMin();
            var radius = UiScale.FontPx(3.0f);
            ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(max.X - radius * 1.8f, min.Y + radius * 1.8f), radius, ImGui.GetColorU32(CardTheme.Accent));
        }
    }

    private void UpdateFilteredState()
    {
        var now = Environment.TickCount64;
        if (now < nextFilteredCheck) return;
        nextFilteredCheck = now + FilteredCheckIntervalMs;

        // 列舉 ConcurrentDictionary 會配置列舉器，所以每秒才看一次。
        var filtered = !System.SystemConfig.ShowVnavmeshPath;
        foreach (var (_, enabled) in System.SystemConfig.IpcSourceEnabled) {
            if (!enabled) filtered = true;
        }

        anyFiltered = filtered;
    }

    public void DrawPopup()
    {
        using var popup = ImRaii.Popup(PopupId);
        IsOpen = popup.Success;
        if (!popup) return;

        var changed = DrawMarkerSources();

        ImGui.Separator();
        changed |= DrawRouteSources();

        if (changed) {
            nextFilteredCheck = 0;
            SystemConfig.Save();
        }
    }

    private static bool DrawMarkerSources()
    {
        ImGuiTweaks.TextColoredUnformatted(CardTheme.SubtleText, "插件標記");

        var sources = System.MarkerIpcController.GetSourceSummary();
        if (sources.Count is 0) {
            ImGuiTweaks.TextColoredUnformatted(KnownColor.Gray.Vector(), "目前沒有插件放標記上來");
            return false;
        }

        sources.Sort((left, right) => string.Compare(IpcSourceNames.Display(left.Source), IpcSourceNames.Display(right.Source), StringComparison.Ordinal));

        var changed = false;
        foreach (var (source, count) in sources) {
            changed |= DrawSourceToggle(source, "ipcFilter");
            ImGui.SameLine();
            ImGuiTweaks.TextColoredUnformatted(KnownColor.Gray.Vector(), $"{count} 個");
        }

        return changed;
    }

    private bool DrawRouteSources()
    {
        ImGuiTweaks.TextColoredUnformatted(CardTheme.SubtleText, "路線與節點");

        if (!System.SystemConfig.ShowRouteOverlay) {
            ImGuiTweaks.TextColoredUnformatted(KnownColor.Orange.Vector(), "路線疊加層目前關閉（工具列的路線按鈕）");
        }

        var changed = ImGui.Checkbox("vnavmesh 目前路徑##routeFilterVnav", ref System.SystemConfig.ShowVnavmeshPath);

        System.RouteOverlayController.Store.CopySummary(Environment.TickCount64, routeSummary);
        routeSources.Clear();
        foreach (var (source, _) in routeSummary) routeSources.Add(source);
        foreach (var source in System.SystemConfig.RouteOverlaySources.Keys) {
            if (!routeSources.Contains(source)) routeSources.Add(source);
        }

        routeSources.Sort((left, right) => string.Compare(IpcSourceNames.Display(left), IpcSourceNames.Display(right), StringComparison.Ordinal));

        foreach (var source in routeSources) {
            changed |= DrawSourceToggle(source, "routeFilter");

            var count = -1;
            foreach (var (name, entryCount) in routeSummary) {
                if (name == source) count = entryCount;
            }

            ImGui.SameLine();
            ImGuiTweaks.TextColoredUnformatted(KnownColor.Gray.Vector(), count >= 0 ? $"{count} 筆" : "這次還沒送過");
        }

        return changed;
    }

    /// <summary>一個來源的顯示開關；設定頁的「插件標記」「疊加層」分頁也用這一支。回 true＝改了，呼叫端要存檔。</summary>
    internal static bool DrawSourceToggle(string source, string idPrefix)
    {
        var enabled = System.SystemConfig.IsIpcSourceShown(source);
        if (!ImGui.Checkbox($"{IpcSourceNames.Display(source)}##{idPrefix}{source}", ref enabled)) return false;

        System.SystemConfig.IpcSourceEnabled[source] = enabled;
        return true;
    }
}
