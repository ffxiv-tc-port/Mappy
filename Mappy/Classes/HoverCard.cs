using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using KamiLib.Classes;

namespace Mappy.Classes;

/// <summary>
/// 同一點的多個標記合成一張懸停卡：各繪製路徑在滑鼠指到時 <see cref="Add"/>，地圖視窗每幀結束前 <see cref="Draw"/> 一次。
/// 契約：只在繪製執行緒使用；Add 的字串由呼叫端當場取好（委派讀的共用狀態只在那次繪製呼叫內有效）。
/// </summary>
public static class HoverCard
{
    private static readonly HoverCardRows Rows = new();

    public static void Add(uint iconId, string? primary, string? secondary, int order)
        => Rows.Add(ImGui.GetFrameCount(), iconId, 0, primary, secondary, order);

    /// <summary>沒有遊戲圖示的列（路線、節點）：前面畫一塊這個顏色的方塊。</summary>
    public static void AddSwatch(uint color, string? primary, string? secondary, int order)
        => Rows.Add(ImGui.GetFrameCount(), 0, color, primary, secondary, order);

    public static void Draw()
    {
        Rows.BeginFrame(ImGui.GetFrameCount());
        if (Rows.Count is 0) return;

        Rows.Sort();
        try {
            DrawCard();
        }
        finally {
            Rows.Clear();
        }
    }

    private static void DrawCard()
    {
        var textScale = DrawHelpers.GetTooltipTextScale();
        var secondaryColor = System.SystemConfig.TooltipSecondaryTextColor;

        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, DrawHelpers.GetTooltipAlpha());
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, UiScale.FontPx(CardTheme.Rounding));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(UiScale.FontPx(10.0f), UiScale.FontPx(8.0f)));
        using var border = ImRaii.PushStyle(ImGuiStyleVar.WindowBorderSize, 1.0f);
        using var background = ImRaii.PushColor(ImGuiCol.PopupBg, CardTheme.Surface);
        using var borderColor = ImRaii.PushColor(ImGuiCol.Border, CardTheme.Hairline);
        using var separatorColor = ImRaii.PushColor(ImGuiCol.Separator, CardTheme.Hairline);
        using var tooltip = ImRaii.Tooltip();

        ImGui.SetWindowFontScale(textScale);

        var iconSize = new Vector2(ImGui.GetTextLineHeight() * 1.5f);
        for (var index = 0; index < Rows.VisibleCount; index++) {
            if (index > 0) ImGui.Separator();

            ref readonly var row = ref Rows[index];
            DrawRowIcon(row, iconSize);
            ImGui.SameLine();

            using (ImRaii.Group()) {
                ImGui.TextUnformatted(row.Primary);
                if (row.Secondary is { } secondary) {
                    ImGuiTweaks.TextColoredUnformatted(secondaryColor, secondary);
                }
            }
        }

        if (Rows.HiddenCount > 0) {
            ImGui.Separator();
            ImGuiTweaks.TextColoredUnformatted(secondaryColor, $"還有 {Rows.HiddenCount} 個標記在這裡");
        }

        // 工具提示視窗是整個 ImGui context 共用的，字體倍率留著會污染別的插件。
        ImGui.SetWindowFontScale(1.0f);
    }

    private static void DrawRowIcon(in HoverCardRow row, Vector2 size)
    {
        if (row.IconId is not 0) {
            ImGui.Image(Service.TextureProvider.GetFromGameIcon(row.IconId).GetWrapOrEmpty().Handle, size);
            return;
        }

        var start = ImGui.GetCursorScreenPos();
        var inset = size * 0.2f;
        ImGui.GetWindowDrawList().AddRectFilled(start + inset, start + size - inset, row.SwatchColor, UiScale.FontPx(3.0f));
        ImGui.Dummy(size);
    }
}
