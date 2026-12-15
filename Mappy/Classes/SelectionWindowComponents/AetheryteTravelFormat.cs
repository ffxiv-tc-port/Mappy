using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Mappy.Classes.SelectionWindowComponents;

public enum AetheryteAttunement
{
    Unknown,
    Attuned,
    NotAttuned,
}

/// <summary>
/// 地圖搜尋裡乙太之光那一列的狀態判定與文字。純函式、不碰遊戲記憶體（離線探針直接呼叫）。
/// 契約：「不知道」一律畫成「?」，絕不畫成 0 或「未開啟」。
/// </summary>
public static class AetheryteTravelFormat
{
    public const string UnknownMark = "?";

    public const string NotAttunedText = "未開啟";

    public const string AethernetButtonText = "乙太網";

    /// <param name="inTeleportList">遊戲自己的傳送清單裡有這座（清單本身就只列已開啟的）。</param>
    /// <param name="unlockedBit">開啟紀錄位元；<see langword="null"/>＝讀不到或和傳送清單對不上、不可信。</param>
    public static AetheryteAttunement ResolveAttunement(bool inTeleportList, bool? unlockedBit)
    {
        if (inTeleportList) return AetheryteAttunement.Attuned;

        return unlockedBit switch
        {
            true => AetheryteAttunement.Attuned,
            false => AetheryteAttunement.NotAttuned,
            null => AetheryteAttunement.Unknown,
        };
    }

    public static string GilText(uint? cost) => cost is { } value ? value.ToString("N0", CultureInfo.InvariantCulture) : UnknownMark;

    /// <returns><see langword="null"/>＝不畫按鈕（已知未開啟），列上改畫 <see cref="NotAttunedText"/>。</returns>
    public static string? ButtonLabel(bool isAethernetShard, AetheryteAttunement attunement, uint? cost)
    {
        if (attunement is AetheryteAttunement.NotAttuned) return null;
        if (isAethernetShard) return AethernetButtonText;

        return $"傳送 {GilText(cost)}";
    }

    /// <param name="sameTerritory"><see langword="null"/>＝不知道自己在哪個區域。</param>
    /// <param name="distance"><see langword="null"/>＝地圖上找不到這座的位置。</param>
    /// <returns>接在名稱後面的距離；<see langword="null"/>＝在別的區域，不畫（區域名已在第一行）。</returns>
    public static string? DistanceSuffix(bool? sameTerritory, float? distance)
    {
        if (sameTerritory is false) return null;
        if (sameTerritory is true && distance is { } value && float.IsFinite(value) && value >= 0) {
            return $" · {MathF.Round(value).ToString("0", CultureInfo.InvariantCulture)} 米";
        }

        return $" · {UnknownMark} 米";
    }

    /// <summary>MapMarker 表的貼圖像素座標（2048 見方、中心 1024）換成世界座標 X/Z；公式同 <c>MapCursorMath</c>。</summary>
    public static Vector2? MarkerToWorld(float pixelX, float pixelY, ushort sizeFactor, short offsetX, short offsetY)
    {
        if (sizeFactor is 0) return null;

        var world = (new Vector2(pixelX, pixelY) - new Vector2(1024.0f)) * 100.0f / sizeFactor - new Vector2(offsetX, offsetY);
        if (!float.IsFinite(world.X) || !float.IsFinite(world.Y)) return null;

        return world;
    }

    /// <summary>只看水平（X/Z）距離：傳送決策看的是地面上離多遠，高低差另計沒有意義。</summary>
    public static float? HorizontalDistance(Vector3? player, Vector2? target)
    {
        if (player is not { } from || target is not { } to) return null;

        var distance = Vector2.Distance(new Vector2(from.X, from.Z), to);
        return float.IsFinite(distance) ? distance : null;
    }

    public static string BuildTooltip(string name, bool isAethernetShard, AetheryteAttunement attunement, uint? cost, bool? sameTerritory, float? distance, string otherZoneName)
    {
        var lines = new List<string> { name };

        lines.Add(attunement switch
        {
            AetheryteAttunement.Attuned => "已開啟，可以傳送。",
            AetheryteAttunement.NotAttuned => "尚未開啟這座乙太之光，無法傳送。",
            _ => $"{UnknownMark} 無法判斷是否已開啟（讀不到傳送清單或開啟紀錄）；仍可按，由遊戲判斷能不能傳。",
        });

        if (attunement is AetheryteAttunement.NotAttuned) {
            // 不能傳就不談費用與走法。
        }
        else if (isAethernetShard) {
            lines.Add("乙太網：交給 Lifestream 走乙太網（要站在同一座城的乙太之光或乙太網水晶旁）；");
            lines.Add("Lifestream 沒接手時改用遊戲傳送，和點地圖上的標記相同。");
        }
        else {
            lines.Add(cost switch
            {
                0 => "傳送費：0 Gil（遊戲傳送清單的值，通常是免費傳送點或目前所在地）。",
                { } value => $"傳送費：{GilText(value)} Gil（遊戲傳送清單的值）。",
                null => $"傳送費：{UnknownMark}（目前的傳送清單裡沒有這座，例如在副本內或這裡不能用傳送）。",
            });
        }

        lines.Add(sameTerritory switch
        {
            true when distance is { } value && float.IsFinite(value) => $"距離：約 {MathF.Round(value).ToString("0", CultureInfo.InvariantCulture)} 米（水平距離，每秒更新）。",
            true => $"距離：{UnknownMark}（地圖上找不到這座乙太之光的標記）。",
            false => $"位於其他區域：{(otherZoneName.Length is 0 ? UnknownMark : otherZoneName)}。",
            null => $"距離：{UnknownMark}（不知道你目前在哪個區域）。",
        });

        if (attunement is not AetheryteAttunement.NotAttuned) {
            lines.Add("點這個按鈕傳送；點這一列其他地方只會開地圖。");
        }

        var builder = new StringBuilder();
        foreach (var line in lines) {
            if (builder.Length is not 0) builder.Append('\n');
            builder.Append(line);
        }

        return builder.ToString();
    }
}
