using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Mappy.Classes;

/// <summary>
/// 卡片子視窗的底色、細邊與圓角。只包住建立子視窗那一行（ImGui 在 BeginChild 當下畫底與邊），
/// 之後就彈掉，不影響子視窗裡開的彈出窗。
/// 每幀都用，直接推／彈（推入數固定、無條件），不經 ImRaii 配置物件。
/// </summary>
public readonly struct CardSurface : IDisposable
{
    private const int ColorCount = 2;
    private const int StyleCount = 3;

    private readonly bool pushed;

    private CardSurface(bool pushed) => this.pushed = pushed;

    public static CardSurface Push()
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, CardTheme.Surface);
        ImGui.PushStyleColor(ImGuiCol.Border, CardTheme.Hairline);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, UiScale.FontPx(CardTheme.Rounding));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 1.0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        return new CardSurface(true);
    }

    public void Dispose()
    {
        if (!pushed) return;

        ImGui.PopStyleVar(StyleCount);
        ImGui.PopStyleColor(ColorCount);
    }
}

/// <summary>卡片工具列的按鈕樣式：透明底、hover 微亮、圓角。推／彈規則同 <see cref="CardSurface"/>。</summary>
public readonly struct CardButtonStyle : IDisposable
{
    private const int ColorCount = 3;
    private const int StyleCount = 1;

    private readonly bool pushed;

    private CardButtonStyle(bool pushed) => this.pushed = pushed;

    public static CardButtonStyle Push()
    {
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, CardTheme.ButtonHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, CardTheme.ButtonPressed);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, UiScale.FontPx(CardTheme.ControlRounding));
        return new CardButtonStyle(true);
    }

    public void Dispose()
    {
        if (!pushed) return;

        ImGui.PopStyleVar(StyleCount);
        ImGui.PopStyleColor(ColorCount);
    }
}
