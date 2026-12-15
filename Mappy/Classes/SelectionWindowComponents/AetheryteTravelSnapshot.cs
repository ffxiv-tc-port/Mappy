using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Map = Lumina.Excel.Sheets.Map;

namespace Mappy.Classes.SelectionWindowComponents;

/// <summary>
/// 地圖搜尋列上「開啟／傳送費／距離」用的遊戲狀態快照，最多每秒重讀一次（換區域時立刻重讀）。
/// 契約：只在框架（繪製）執行緒呼叫；只存複製出來的值（Gil、位元、座標），不存任何原生指標。
/// </summary>
public static unsafe class AetheryteTravelSnapshot
{
    private const long RefreshIntervalMs = 1000;

    private static readonly Dictionary<uint, uint> GilCosts = [];
    private static readonly List<uint> CalibrationIds = [];
    private static bool[] unlockedBits = [];
    private static bool unlockedBitsTrusted;
    private static long nextRefreshAt;
    private static uint lastTerritory;
    private static bool loggedCalibration;
    private static bool loggedReadFailure;

    public static uint PlayerTerritory { get; private set; }

    public static Vector3? PlayerPosition { get; private set; }

    public static void RefreshIfStale()
    {
        var now = Environment.TickCount64;
        var territory = (uint)Service.ClientState.TerritoryType;
        if (now < nextRefreshAt && territory == lastTerritory) return;

        nextRefreshAt = now + RefreshIntervalMs;
        lastTerritory = territory;

        GilCosts.Clear();
        CalibrationIds.Clear();
        unlockedBitsTrusted = false;
        PlayerTerritory = 0;
        PlayerPosition = null;

        if (!Service.ClientState.IsLoggedIn) return;

        PlayerTerritory = territory;
        PlayerPosition = Service.ObjectTable.LocalPlayer?.Position;

        try {
            ReadTeleportList();
        }
        catch (Exception exception) {
            GilCosts.Clear();
            CalibrationIds.Clear();
            LogReadFailureOnce(exception, "傳送清單");
        }

        try {
            ReadUnlockedBits();
        }
        catch (Exception exception) {
            unlockedBitsTrusted = false;
            LogReadFailureOnce(exception, "乙太之光開啟紀錄");
        }
    }

    private static void LogReadFailureOnce(Exception exception, string what)
    {
        if (loggedReadFailure) return;
        loggedReadFailure = true;

        Service.Log.Information(exception, $"[Mappy] 地圖搜尋讀不到{what}，列上對應的欄位改顯示「?」。");
    }

    public static int TeleportListCount => GilCosts.Count;

    public static uint? GetGilCost(uint aetheryteId) => GilCosts.TryGetValue(aetheryteId, out var cost) ? cost : null;

    public static bool IsInTeleportList(uint aetheryteId) => GilCosts.ContainsKey(aetheryteId);

    /// <returns><see langword="null"/>＝不可信或超出範圍；不要摺成 false。</returns>
    public static bool? IsUnlocked(uint aetheryteId)
    {
        if (!unlockedBitsTrusted) return null;
        if (aetheryteId >= unlockedBits.Length) return null;

        return unlockedBits[aetheryteId];
    }

    private static void ReadTeleportList()
    {
        var sheet = Service.DataManager.GetExcelSheet<Aetheryte>();

        foreach (var entry in Service.AetheryteList) {
            // Telepo.Teleport(id, 0) 走的是 SubIndex 0 那一筆，其他筆（房屋分號）的價錢對不上按鈕。
            if (entry.SubIndex is not 0) continue;

            GilCosts.TryAdd(entry.AetheryteId, entry.GilCost);

            if (entry is { IsSharedHouse: false, IsApartment: false, Ward: 0, Plot: 0 } &&
                sheet.GetRowOrDefault(entry.AetheryteId) is { IsAetheryte: true }) {
                CalibrationIds.Add(entry.AetheryteId);
            }
        }
    }

    /// <summary>
    /// 開啟紀錄位元只在和遊戲自己的傳送清單對得上時才採用：台服有別的位元陣列順序和國際服相反過，
    /// 位移或順序錯了會讓「未開啟」畫錯，那比畫「?」更糟。
    /// </summary>
    private static void ReadUnlockedBits()
    {
        var bits = UIState.Instance()->UnlockedAetherytesBitArray;
        if (unlockedBits.Length != bits.BitCount) unlockedBits = new bool[bits.BitCount];

        for (var index = 0; index < unlockedBits.Length; index++) {
            unlockedBits[index] = bits.Get(index);
        }

        var checkedCount = 0;
        var mismatches = new List<uint>();
        foreach (var id in CalibrationIds) {
            if (id >= unlockedBits.Length) continue;

            checkedCount++;
            if (!unlockedBits[id]) mismatches.Add(id);
        }

        // 至少 5 筆可對、錯不到一成才信：少數房屋類的例外不該讓整個功能退成「?」。
        unlockedBitsTrusted = checkedCount >= 5 && mismatches.Count * 10 <= checkedCount;

        if (loggedCalibration || checkedCount < 5) return;
        loggedCalibration = true;

        Service.Log.Information(
            $"[Mappy] 地圖搜尋：乙太之光開啟紀錄對傳送清單校準 {checkedCount} 筆、不符 {mismatches.Count} 筆" +
            $"（{string.Join(",", mismatches.Take(10))}），{(unlockedBitsTrusted ? "採用" : "不採用，列上未知的改顯示「?」")}。");
    }
}

/// <summary>
/// 乙太之光實際所在的區域與世界座標（X/Z），從 MapMarker 表算。只讀 Excel，結果是靜態資料、算一次就記住。
/// </summary>
/// <remarks>
/// 不用 Aetheryte.Level：台服 Level 表只有約六萬列，乙太之光引用的列大多不存在。
/// 不直接信 Aetheryte.Territory：城門類分店填的是門外通往的區域，標記其實畫在城裡的地圖上。
/// </remarks>
public static class AetheryteLocations
{
    private const byte AetheryteMarkerType = 3;
    private const byte AethernetMarkerType = 4;

    private static Dictionary<(byte DataType, uint DataKey), List<(uint Range, Vector2 Pixel)>>? markers;
    private static Dictionary<uint, List<Map>>? mapsByRange;

    /// <returns><see langword="null"/>＝地圖上找不到這座的標記。</returns>
    public static (uint Territory, Vector2 World)? Find(Aetheryte aetheryte, bool isAethernetShard)
    {
        markers ??= BuildMarkerIndex();
        mapsByRange ??= BuildMapIndex();

        var key = isAethernetShard ? (AethernetMarkerType, aetheryte.AethernetName.RowId) : (AetheryteMarkerType, aetheryte.RowId);
        if (key.Item2 is 0 || !markers.TryGetValue(key, out var hits)) return null;

        (Map Map, Vector2 Pixel)? best = null;
        var bestRank = int.MaxValue;
        foreach (var (range, pixel) in hits) {
            if (!mapsByRange.TryGetValue(range, out var maps)) continue;

            foreach (var map in maps) {
                var rank = map.RowId == aetheryte.Map.RowId ? 0 : map.TerritoryType.RowId == aetheryte.Territory.RowId ? 1 : 2;
                if (rank >= bestRank) continue;

                bestRank = rank;
                best = (map, pixel);
            }
        }

        if (best is not { } chosen) return null;

        var world = AetheryteTravelFormat.MarkerToWorld(chosen.Pixel.X, chosen.Pixel.Y, chosen.Map.SizeFactor, chosen.Map.OffsetX, chosen.Map.OffsetY);
        if (world is not { } position || chosen.Map.TerritoryType.RowId is 0) return null;

        return (chosen.Map.TerritoryType.RowId, position);
    }

    private static Dictionary<(byte, uint), List<(uint, Vector2)>> BuildMarkerIndex()
    {
        var index = new Dictionary<(byte, uint), List<(uint, Vector2)>>();

        foreach (var subrows in Service.DataManager.GetSubrowExcelSheet<MapMarker>()) {
            foreach (var marker in subrows) {
                if (marker.DataType is not (AetheryteMarkerType or AethernetMarkerType)) continue;

                var key = (marker.DataType, marker.DataKey.RowId);
                if (!index.TryGetValue(key, out var list)) index[key] = list = [];
                list.Add((marker.RowId, new Vector2(marker.X, marker.Y)));
            }
        }

        return index;
    }

    private static Dictionary<uint, List<Map>> BuildMapIndex()
    {
        var index = new Dictionary<uint, List<Map>>();

        foreach (var map in Service.DataManager.GetExcelSheet<Map>()) {
            if (map.MapMarkerRange is 0) continue;

            if (!index.TryGetValue(map.MapMarkerRange, out var list)) index[map.MapMarkerRange] = list = [];
            list.Add(map);
        }

        return index;
    }
}
