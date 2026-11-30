using System;

namespace Mappy.Classes;

/// <summary>
/// 卡片工具列的閒置淡出：有互動（滑鼠在地圖視窗上、選單開著）的那一幀立刻回到 1；
/// 停止互動後先等 <see cref="IdleDelaySeconds"/>，再用 <see cref="FadeSeconds"/> 平滑降到 0。不依賴 ImGui，離線可測。
/// </summary>
public sealed class ChromeFade
{
    public const double IdleDelaySeconds = 1.0;
    public const double FadeSeconds = 0.18;

    private double lastActiveSeconds = double.NegativeInfinity;

    public float Alpha { get; private set; }

    public float Update(double nowSeconds, bool active)
    {
        if (active || nowSeconds < lastActiveSeconds) lastActiveSeconds = nowSeconds;

        var t = Math.Clamp((nowSeconds - lastActiveSeconds - IdleDelaySeconds) / FadeSeconds, 0.0, 1.0);
        Alpha = (float)(1.0 - t * t * (3.0 - 2.0 * t));
        return Alpha;
    }
}
