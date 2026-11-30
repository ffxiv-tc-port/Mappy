using System;
using System.Collections.Generic;

namespace Mappy.Classes;

/// <summary>
/// 插件標記／路線來源的中文顯示名。只改顯示，開關與 IPC 仍以原始來源名為鍵；查不到就顯示原名。
/// </summary>
public static class IpcSourceNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["TCToolbox.AetherCurrents"] = "風脈泉（TCToolbox）",
        ["TCToolbox.CustomDeliveries"] = "老主顧交易（TCToolbox）",
        ["TCToolbox.HuntTrain"] = "狩獵列車（TCToolbox）",
        ["TCToolbox.PalacePal"] = "深層迷宮陷阱與寶藏（TCToolbox）",
        ["TCToolbox.QuestionableStep"] = "任務進度（TCToolbox）",
        ["XivTreasureParty"] = "寶物地圖（XivTreasureParty）",
        ["BOCCHI"] = "新月島（BOCCHI）",
        ["EurekaHelper"] = "優雷卡（EurekaHelper）",
    };

    public static string Display(string source) => Names.TryGetValue(source, out var name) ? name : source;
}
