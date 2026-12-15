using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace Mappy.Classes.MapWindowComponents;

/// <summary>
/// 左上角的地點卡：灰色小字一行（上層地名）＋主字一行（最細的地名）。給隱藏視窗邊框、看不到標題列的人用。
/// 放不下時截斷加「…」，完整地點放在提示框。只在繪製執行緒使用。
/// </summary>
public sealed class MapLocationCard
{
    private const float SmallTextScale = 0.8f;
    private const string Ellipsis = "…";

    private string small = string.Empty;
    private string main = string.Empty;
    private string full = string.Empty;

    // 截斷要逐字量寬度，只在文字、可用寬度或字級變了才重算。
    private readonly TruncateCache smallCache = new();
    private readonly TruncateCache mainCache = new();

    /// <param name="parts">由大到小的地名（空字串略過），例如：地區、地圖、區域、子區域。</param>
    public void SetLocation(ReadOnlySpan<string> parts)
    {
        var count = 0;
        Span<int> indices = stackalloc int[parts.Length];
        for (var index = 0; index < parts.Length; index++) {
            if (!string.IsNullOrEmpty(parts[index])) indices[count++] = index;
        }

        main = count > 0 ? parts[indices[count - 1]] : string.Empty;
        small = count > 1 ? string.Join(" · ", Select(parts, indices[..(count - 1)])) : string.Empty;
        full = count > 0 ? string.Join(" - ", Select(parts, indices[..count])) : string.Empty;
    }

    private static string[] Select(ReadOnlySpan<string> parts, ReadOnlySpan<int> indices)
    {
        var result = new string[indices.Length];
        for (var index = 0; index < indices.Length; index++) result[index] = parts[indices[index]];
        return result;
    }

    public void Draw(Vector2 position, float maxWidth)
    {
        if (main.Length is 0) return;

        var padding = new Vector2(UiScale.FontPx(CardTheme.Padding * 1.5f), UiScale.FontPx(CardTheme.Padding));
        var maxTextWidth = MathF.Max(UiScale.FontPx(40.0f), maxWidth - padding.X * 2.0f);
        var lineHeight = ImGui.GetTextLineHeight();
        var smallLineHeight = small.Length is 0 ? 0.0f : lineHeight * SmallTextScale;

        // 縮小字的寬度與字級成正比：用原字級量、乘倍率，換算回原字級的寬度上限。
        var smallShown = smallCache.Get(small, maxTextWidth / SmallTextScale);
        var mainShown = mainCache.Get(main, maxTextWidth);
        var textWidth = MathF.Max(ImGui.CalcTextSize(smallShown).X * SmallTextScale, ImGui.CalcTextSize(mainShown).X);
        var cardSize = new Vector2(textWidth + padding.X * 2.0f, smallLineHeight + lineHeight + padding.Y * 2.0f);

        ImGui.SetCursorPos(position);

        ImRaii.IEndObject card;
        using (CardSurface.Push()) {
            card = ImRaii.Child("location_card", cardSize, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        }

        using (card) {
            if (!card) return;

            ImGui.SetCursorPos(padding);
            if (smallShown.Length > 0) {
                ImGui.SetWindowFontScale(SmallTextScale);
                ImGui.TextColored(CardTheme.SubtleText, smallShown);
                ImGui.SetWindowFontScale(1.0f);
                ImGui.SetCursorPos(new Vector2(padding.X, padding.Y + smallLineHeight));
            }

            ImGui.TextUnformatted(mainShown);
        }

        if (ImGui.IsItemHovered()) {
            ImGui.SetTooltip(full);
        }
    }

    private sealed class TruncateCache
    {
        private string source = string.Empty;
        private string result = string.Empty;
        private float width = -1.0f;
        private float fontSize = -1.0f;

        public string Get(string text, float maxWidth)
        {
            var currentFontSize = ImGui.GetFontSize();
            if (ReferenceEquals(text, source) && maxWidth == width && currentFontSize == fontSize) return result;

            source = text;
            width = maxWidth;
            fontSize = currentFontSize;
            result = Truncate(text, maxWidth);
            return result;
        }

        private static string Truncate(string text, float maxWidth)
        {
            if (ImGui.CalcTextSize(text).X <= maxWidth) return text;

            var ellipsisWidth = ImGui.CalcTextSize(Ellipsis).X;
            for (var length = text.Length - 1; length > 0; length--) {
                if (char.IsLowSurrogate(text[length])) continue;

                var candidate = text[..length];
                if (ImGui.CalcTextSize(candidate).X + ellipsisWidth <= maxWidth) return candidate + Ellipsis;
            }

            return Ellipsis;
        }
    }
}
