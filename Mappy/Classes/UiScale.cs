using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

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

    public static Vector2 FontPx(float designX, float designY) => new(FontPx(designX), FontPx(designY));

    public static void Dummy(float designPixels) => ImGui.Dummy(new Vector2(FontPx(designPixels)));

    /// <summary>
    /// 給 Dalamud Window 的 SizeConstraints：Window 套用時會再乘 GlobalScale，這裡先除掉。
    /// 要在 <c>PreDraw</c> 呼叫（字級可在執行中改，建構子裡也還沒有繪製中的字型）。
    /// </summary>
    public static Vector2 WindowSize(Vector2 design) => design * (ImGui.GetFontSize() / (FactoryFontSizePx * ImGuiHelpers.GlobalScale));

    public static Dalamud.Interface.Windowing.Window.WindowSizeConstraints MinWindowSize(Vector2 design, bool fixedSize = false)
    {
        var min = WindowSize(design);
        return new Dalamud.Interface.Windowing.Window.WindowSizeConstraints
        {
            MinimumSize = min,
            MaximumSize = fixedSize ? min : new Vector2(float.PositiveInfinity),
        };
    }
}
