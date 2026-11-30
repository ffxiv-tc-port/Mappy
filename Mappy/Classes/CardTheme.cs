using System.Numerics;

namespace Mappy.Classes;

/// <summary>地圖上「卡片」元件（懸停卡、工具列、座標卡、地點卡）共用的顏色與尺寸；尺寸是出廠字級下的設計像素。</summary>
public static class CardTheme
{
    public static readonly Vector4 Surface = new(0.05f, 0.05f, 0.06f, 0.88f);
    public static readonly Vector4 Hairline = new(1.0f, 1.0f, 1.0f, 0.12f);
    public static readonly Vector4 Accent = new(0.40f, 0.65f, 1.0f, 1.0f);
    public static readonly Vector4 AccentFill = Accent with { W = 0.28f };
    public static readonly Vector4 ButtonHover = new(1.0f, 1.0f, 1.0f, 0.10f);
    public static readonly Vector4 ButtonPressed = new(1.0f, 1.0f, 1.0f, 0.18f);
    public static readonly Vector4 SubtleText = new(0.62f, 0.62f, 0.66f, 1.0f);

    public const float Rounding = 8.0f;
    public const float ControlRounding = 6.0f;
    public const float Padding = 6.0f;
    public const float Margin = 8.0f;
}
