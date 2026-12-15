using System.Numerics;

namespace Mappy.MapRenderer;

/// <summary>
/// 深色（黑灰）風格的色票，灰階同 BMR 深層迷宮雷達。底圖轉換、迷霧、視窗底色與外框共用；改灰階值要與 BMR 的雷達色票一起看。
/// 水是 Mappy 自己加的兩階低飽和藍灰：<see cref="Water"/> 給看不到底的水面，<see cref="Seabed"/> 給可走的水底與淺水，比水面亮。
/// </summary>
public static class MapDarkPalette
{
    public const byte Background = 0x14;
    public const byte Land = 0x4A;
    public const byte Blocked = 0x26;
    public const byte Wall = 0xB4;
    public const byte Border = 0x6E;

    public static readonly Vector3 Water = Rgb(0x1A, 0x29, 0x36);
    public static readonly Vector3 Seabed = Rgb(0x2E, 0x45, 0x58);

    public static readonly Vector4 BackgroundColor = Gray(Background);
    public static readonly Vector4 BorderColor = Gray(Border);

    private static Vector4 Gray(byte level) => new(level / 255.0f, level / 255.0f, level / 255.0f, 1.0f);

    // 0～255 的 RGB，不除 255：轉換迴圈直接拿來內插再寫成位元組。
    private static Vector3 Rgb(byte r, byte g, byte b) => new(r, g, b);
}
