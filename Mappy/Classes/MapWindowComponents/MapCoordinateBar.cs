using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace Mappy.Classes.MapWindowComponents;

public unsafe class MapCoordinateBar
{
    // 座標文字每幀都要；先格式化進堆疊緩衝區，跟上一幀逐字相同就沿用同一個字串。
    private readonly ReusedText characterText = new();
    private readonly ReusedText cursorText = new();

    // 出廠字級下列高＝16＋2×2＝20，與舊的固定高度相同；字放大時列跟著高，不再切到字的下緣。
    private const float TextPadding = 2.0f;

    // 卡片的兩格用同一個固定寬度，游標出現／消失時卡片不跳動。
    private const string SlotWidthTemplate = "游標  -00.0  -00.0";
    private const string UnknownCharacter = "角色  —";
    private const string UnknownCursor = "游標  —";
    private const double CopiedFeedbackSeconds = 1.5;

    private long copiedTimestamp;
    private string copiedText = string.Empty;

    /// <summary>經典樣式：整寬的座標帶。</summary>
    public void Draw(bool isMapHovered, Vector2 mapDrawOffset)
    {
        var coordinateBarSize = new Vector2(ImGui.GetContentRegionMax().X, ImGui.GetTextLineHeight() + UiScale.FontPx(TextPadding) * 2.0f);
        ImGui.SetCursorPos(ImGui.GetContentRegionMax() - coordinateBarSize);

        using var childBackgroundStyle = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero with { W = System.SystemConfig.CoordinateBarFade });
        using var coordinateChild = ImRaii.Child("coordinate_child", coordinateBarSize);
        if (!coordinateChild) return;

        var characterPosition = FormatCharacter(GetCharacterMapPosition());

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + UiScale.FontPx(TextPadding));

        var characterStringSize = ImGui.CalcTextSize(characterPosition);
        ImGui.SetCursorPosX(ImGui.GetContentRegionMax().X / 3.0f - characterStringSize.X / 2.0f);

        if (AgentMap.Instance()->SelectedMapId == AgentMap.Instance()->CurrentMapId) {
            ImGui.TextColored(System.SystemConfig.CoordinateTextColor, characterPosition);
        }

        if (isMapHovered) {
            var cursorPositionString = FormatCursor(GetCursorMapPosition(mapDrawOffset));
            var cursorStringSize = ImGui.CalcTextSize(characterPosition);
            ImGui.SameLine(ImGui.GetContentRegionMax().X * 2.0f / 3.0f - cursorStringSize.X / 2.0f);
            ImGui.TextColored(System.SystemConfig.CoordinateTextColor, cursorPositionString);
        }
    }

    /// <summary>
    /// 卡片樣式：底部置中的圓角小卡，左「角色」右「游標」。角色那一格點擊複製座標，Shift＋點擊連地圖名一起複製。
    /// 不知道的值（角色不在這張地圖、滑鼠不在地圖上）畫灰色「—」，不留白。
    /// </summary>
    public void DrawCard(bool isMapHovered, Vector2 mapDrawOffset)
    {
        var padding = new Vector2(UiScale.FontPx(CardTheme.Padding * 1.5f), UiScale.FontPx(CardTheme.Padding * 0.75f));
        var gap = UiScale.FontPx(14.0f);
        var margin = UiScale.FontPx(CardTheme.Margin);
        var slotSize = new Vector2(ImGui.CalcTextSize(SlotWidthTemplate).X, ImGui.GetTextLineHeight());
        var cardSize = new Vector2(padding.X * 2.0f + slotSize.X * 2.0f + gap, padding.Y * 2.0f + slotSize.Y);

        var region = ImGui.GetContentRegionMax();
        ImGui.SetCursorPos(new Vector2(MathF.Max(margin, (region.X - cardSize.X) / 2.0f), region.Y - cardSize.Y - margin));

        ImRaii.IEndObject card;
        using (CardSurface.Push()) {
            card = ImRaii.Child("coordinate_card", cardSize, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        }

        using (card) {
            if (!card) return;

            var textColor = System.SystemConfig.CoordinateTextColor;
            var onSelectedMap = AgentMap.Instance()->SelectedMapId == AgentMap.Instance()->CurrentMapId;
            var characterMapPosition = GetCharacterMapPosition();
            var characterPosition = onSelectedMap ? FormatCharacter(characterMapPosition) : UnknownCharacter;
            var justCopied = Stopwatch.GetElapsedTime(copiedTimestamp).TotalSeconds < CopiedFeedbackSeconds;

            DrawSlotText(padding, slotSize, characterPosition, !onSelectedMap ? CardTheme.SubtleText : justCopied ? CardTheme.Accent : textColor);

            ImGui.SetCursorPos(padding);
            if (ImGui.InvisibleButton("copyCharacterPosition", slotSize) && onSelectedMap) {
                CopyCharacterPosition(characterMapPosition, ImGui.GetIO().KeyShift);
                justCopied = true;
            }

            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip(!onSelectedMap ? "角色不在這張地圖上" : justCopied ? $"已複製：{copiedText}" : "點擊複製座標\nShift＋點擊連地圖名一起複製");
            }

            var dividerX = ImGui.GetWindowPos().X + padding.X + slotSize.X + MathF.Round(gap / 2.0f);
            var top = ImGui.GetWindowPos().Y;
            ImGui.GetWindowDrawList().AddLine(new Vector2(dividerX, top + padding.Y), new Vector2(dividerX, top + cardSize.Y - padding.Y), ImGui.GetColorU32(CardTheme.Hairline), 1.0f);

            var cursorPosition = isMapHovered ? FormatCursor(GetCursorMapPosition(mapDrawOffset)) : UnknownCursor;
            DrawSlotText(padding with { X = padding.X + slotSize.X + gap }, slotSize, cursorPosition, isMapHovered ? textColor : CardTheme.SubtleText);
        }
    }

    private static void DrawSlotText(Vector2 slotPosition, Vector2 slotSize, string text, Vector4 color)
    {
        var textWidth = ImGui.CalcTextSize(text).X;
        ImGui.SetCursorPos(slotPosition with { X = slotPosition.X + MathF.Max(0.0f, (slotSize.X - textWidth) / 2.0f) });
        ImGui.TextColored(color, text);
    }

    private void CopyCharacterPosition(Vector3 mapPosition, bool withMapName)
    {
        var coordinates = $"({mapPosition.X:F1}, {mapPosition.Y:F1})";
        var mapName = withMapName
            ? Service.DataManager.GetExcelSheet<Map>().GetRowOrDefault(AgentMap.Instance()->CurrentMapId)?.PlaceName.ValueNullable?.Name.ExtractText()
            : null;

        copiedText = string.IsNullOrEmpty(mapName) ? coordinates : $"{mapName} {coordinates}";
        copiedTimestamp = Stopwatch.GetTimestamp();
        ImGui.SetClipboardText(copiedText);
    }

    private static Vector3 GetCharacterMapPosition()
    {
        var offsetX = -AgentMap.Instance()->SelectedOffsetX;
        var offsetY = -AgentMap.Instance()->SelectedOffsetY;
        var scale = AgentMap.Instance()->SelectedMapSizeFactor;

        return MapUtil.WorldToMap(Service.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero, offsetX, offsetY, 0, (uint)scale);
    }

    private static Vector3 GetCursorMapPosition(Vector2 mapDrawOffset)
    {
        var offsetX = -AgentMap.Instance()->SelectedOffsetX;
        var offsetY = -AgentMap.Instance()->SelectedOffsetY;
        var scale = AgentMap.Instance()->SelectedMapSizeFactor;

        var cursorPosition = ImGui.GetMousePos() - mapDrawOffset;
        cursorPosition -= System.MapRenderer.DrawPosition;
        cursorPosition /= MapRenderer.MapRenderer.Scale;
        cursorPosition -= new Vector2(1024.0f, 1024.0f);
        cursorPosition -= new Vector2(offsetX, offsetY);
        cursorPosition /= AgentMap.Instance()->SelectedMapSizeFactorFloat;

        return MapUtil.WorldToMap(new Vector3(cursorPosition.X, 0.0f, cursorPosition.Y), offsetX, offsetY, 0, (uint)scale);
    }

    private string FormatCharacter(Vector3 position)
    {
        Span<char> buffer = stackalloc char[128];
        return buffer.TryWrite($"角色  {position.X:F1}  {position.Y:F1}", out var length)
            ? characterText.Get(buffer[..length])
            : $"角色  {position.X:F1}  {position.Y:F1}";
    }

    private string FormatCursor(Vector3 position)
    {
        Span<char> buffer = stackalloc char[128];
        return buffer.TryWrite($"游標  {position.X:F1}  {position.Y:F1}", out var length)
            ? cursorText.Get(buffer[..length])
            : $"游標  {position.X:F1}  {position.Y:F1}";
    }
}
