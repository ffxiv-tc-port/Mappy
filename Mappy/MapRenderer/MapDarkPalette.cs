using System.Numerics;

namespace Mappy.MapRenderer;

/// <summary>
/// 深色（黑灰）風格的灰階色票，同 BMR 深層迷宮雷達。底圖轉換、迷霧、視窗底色與外框共用；改值要與 BMR 的雷達色票一起看。
/// </summary>
public static class MapDarkPalette
{
    public const byte Background = 0x14;
    public const byte Land = 0x4A;
    public const byte Blocked = 0x26;
    public const byte Wall = 0xB4;
    public const byte Border = 0x6E;

    public static readonly Vector4 BackgroundColor = Gray(Background);
    public static readonly Vector4 BorderColor = Gray(Border);

    private static Vector4 Gray(byte level) => new(level / 255.0f, level / 255.0f, level / 255.0f, 1.0f);
}
