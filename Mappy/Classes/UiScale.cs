using Dalamud.Bindings.ImGui;

namespace Mappy.Classes;

/// <summary>
/// 地圖上介面元件的尺寸基準：出廠字級下的設計像素換成目前字級的像素。
/// 字放大設在字型上、全域縮放留 1.0 的人只乘 GlobalScale 等於沒放大，元件會被字撐破。
/// </summary>
public static class UiScale
{
    // Dalamud 出廠字級（InterfaceManager.DefaultFontSizePx）；不用 UiBuilder.DefaultFontSizePx：那是使用者改過的字級，當分母會抵銷放大。
    public const float FactoryFontSizePx = 12.0f * 4.0f / 3.0f;

    /// <summary>GetFontSize() 已含全域縮放，所以不再乘 GlobalScale。</summary>
    public static float FontPx(float designPixels) => Scale(designPixels, ImGui.GetFontSize());

    public static float Scale(float designPixels, float fontSizePx) => designPixels * fontSizePx / FactoryFontSizePx;
}
