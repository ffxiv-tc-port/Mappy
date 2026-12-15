using System;
using System.Collections.Generic;
using System.Linq;
using Mappy.Data;

namespace Mappy.Classes;

/// <summary>
/// 「圖示設定」分頁的清單：照圖示編號排好的 <see cref="IconConfig.IconSettingMap"/> 副本，內容沒變就沿用上次排好的陣列。
/// 契約：每次呼叫都逐筆比對（筆數相同、每個鍵還在、值是同一個物件），不靠呼叫端通知，任何新增／刪除／換值物件／重新載入下一次呼叫就重排。
/// 存的是值物件的參考：分頁裡勾選、改顏色、改比例改的就是字典裡那個物件，不必重排也立即看得到。只在繪製執行緒使用。
/// </summary>
public sealed class SortedIconSettings
{
    private KeyValuePair<uint, IconSetting>[] sorted = [];

    public ReadOnlySpan<KeyValuePair<uint, IconSetting>> Get(Dictionary<uint, IconSetting> map)
    {
        if (!Matches(map)) {
            sorted = map.OrderBy(pairData => pairData.Key).ToArray();
        }

        return sorted;
    }

    private bool Matches(Dictionary<uint, IconSetting> map)
    {
        if (map.Count != sorted.Length) return false;

        foreach (var (iconId, settings) in sorted) {
            if (!map.TryGetValue(iconId, out var current) || !ReferenceEquals(current, settings)) return false;
        }

        return true;
    }
}
