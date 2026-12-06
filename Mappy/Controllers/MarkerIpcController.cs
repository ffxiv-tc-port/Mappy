using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Ipc;
using Mappy.Data;

namespace Mappy.Controllers;

/// <summary>
/// 一筆由其他外掛透過 IPC 放上來的標記。建立之後不再變動。
/// </summary>
public class IpcMarker
{
    public required uint Handle { get; init; }
    public required string Source { get; init; }
    public required uint MapId { get; init; }
    public required Vector2 MapCoordinates { get; init; }
    public required uint IconId { get; init; }
    public required string Tooltip { get; init; }
}

/// <summary>
/// Mappy 的通用標記 IPC。讓其他外掛（狩獵列車、藏寶圖……）把標記畫到 Mappy 的地圖上，
/// 不必自己處理 SizeFactor／Offset 的換算。
/// 執行緒：呼叫端可能在任何執行緒上呼叫，繪製則在框架執行緒上，所以全部經過 syncRoot、繪製時取的是快照；鎖內只准改記憶體狀態，log 在鎖外做，存檔只設旗標交給框架執行緒。
/// </summary>
public class MarkerIpcController : IDisposable
{
    public const int IpcVersion = 1;

    private const int MaxSources = 32;
    private const int MaxMarkersPerSource = 512;
    private const int MaxTooltipLength = 256;

    // 來源名是使用者開關的鍵、會永久寫進設定；與路線疊加層的上限相同。
    private const int MaxSourceLength = 64;

    private const long RejectLogIntervalMs = 60_000;
    private const int MaxRejectLogKeys = 256;

    private readonly object syncRoot = new();
    private readonly object rejectLogLock = new();
    private readonly Dictionary<string, RejectLogState> rejectLog = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IpcMarker>> markersBySource = [];
    private uint nextHandle = 1;

    private readonly ICallGateProvider<int> getVersionProvider;
    private readonly ICallGateProvider<string, uint, Vector2, uint, string, uint> addMarkerProvider;
    private readonly ICallGateProvider<string, uint, bool> removeMarkerProvider;
    private readonly ICallGateProvider<string, bool> clearSourceProvider;

    public MarkerIpcController()
    {
        getVersionProvider = Service.PluginInterface.GetIpcProvider<int>("Mappy.GetVersion");
        addMarkerProvider = Service.PluginInterface.GetIpcProvider<string, uint, Vector2, uint, string, uint>("Mappy.AddMarker");
        removeMarkerProvider = Service.PluginInterface.GetIpcProvider<string, uint, bool>("Mappy.RemoveMarker");
        clearSourceProvider = Service.PluginInterface.GetIpcProvider<string, bool>("Mappy.ClearSource");

        getVersionProvider.RegisterFunc(GetVersion);
        addMarkerProvider.RegisterFunc(AddMarker);
        removeMarkerProvider.RegisterFunc(RemoveMarker);
        clearSourceProvider.RegisterFunc(ClearSource);
    }

    public void Dispose()
    {
        getVersionProvider.UnregisterFunc();
        addMarkerProvider.UnregisterFunc();
        removeMarkerProvider.UnregisterFunc();
        clearSourceProvider.UnregisterFunc();

        lock (syncRoot) {
            markersBySource.Clear();
        }
    }

    private static int GetVersion() => IpcVersion;

    private uint AddMarker(string source, uint mapId, Vector2 mapCoordinates, uint iconId, string tooltip)
    {
        if (string.IsNullOrWhiteSpace(source)) return 0;
        if (mapId is 0) return 0;

        // DrawMapMarker 對 IconId 0 直接 return，收下來只會變成看不見的幽靈標記。
        if (iconId is 0) return 0;

        if (!float.IsFinite(mapCoordinates.X) || !float.IsFinite(mapCoordinates.Y)) return 0;

        var trimmedSource = source.Trim();
        if (trimmedSource.Length > MaxSourceLength) {
            LogRejected(trimmedSource, $"來源名超過 {MaxSourceLength} 字");
            return 0;
        }

        var safeTooltip = Truncate(tooltip ?? string.Empty, MaxTooltipLength);

        // 這把鎖繪製端每幀都要拿（CopyMarkersForMap），而 IPC 端點是在呼叫端的執行緒上執行的，
        // 任何外掛隨時可能進來。所以鎖內只改狀態，把「要印什麼、要不要存檔」記進區域變數；
        // log 等出鎖之後再印；存檔只設旗標，由框架執行緒寫檔，不在呼叫端的執行緒上序列化整份設定。
        uint handle = 0;
        var needsSave = false;
        string? newSourceLog = null;
        string? rejectedReason = null;

        lock (syncRoot) {
            if (!markersBySource.TryGetValue(trimmedSource, out var sourceMarkers)) {
                if (markersBySource.Count >= MaxSources) {
                    rejectedReason = $"標記來源數量已達上限 {MaxSources}";
                }
                else {
                    sourceMarkers = [];
                    markersBySource[trimmedSource] = sourceMarkers;

                    // 來源數量有上限，這裡的寫檔次數是有界的，不會像逐 icon 記錄那樣洗檔。
                    needsSave = System.SystemConfig.IpcSourceEnabled.TryAdd(trimmedSource, true);

                    newSourceLog = $"[Mappy] 新的標記來源「{trimmedSource}」已註冊。";
                }
            }

            // sourceMarkers 是 null 只有一種可能：上面因為來源數量上限而拒絕了。
            // 被拒絕就不會走到下面配識別碼。
            if (sourceMarkers is not null) {
                if (sourceMarkers.Count >= MaxMarkersPerSource) {
                    rejectedReason = $"標記數已達上限 {MaxMarkersPerSource}";
                }
                else {
                    handle = nextHandle++;
                    if (nextHandle is 0) nextHandle = 1;

                    sourceMarkers.Add(new IpcMarker {
                        Handle = handle,
                        Source = trimmedSource,
                        MapId = mapId,
                        MapCoordinates = mapCoordinates,
                        IconId = iconId,
                        Tooltip = safeTooltip,
                    });
                }
            }
        }

        if (needsSave) {
            SystemConfig.RequestSave();
        }

        if (newSourceLog is not null) {
            Service.Log.Information(newSourceLog);
        }

        if (rejectedReason is not null) {
            LogRejected(trimmedSource, rejectedReason);
        }

        return handle;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;

        // 不要從代理字組中間切開。
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length];
    }

    /// <summary>同一個「來源＋原因」每 60 秒最多記一行，期間被擋下的次數併進下一行。在 syncRoot 外呼叫。</summary>
    private void LogRejected(string source, string reason)
    {
        var safeSource = Truncate(source, MaxSourceLength);
        var throttleKey = safeSource + "|" + reason;
        var now = Environment.TickCount64;
        int suppressed;

        lock (rejectLogLock) {
            if (rejectLog.TryGetValue(throttleKey, out var previous) && now - previous.LastLoggedAtMs < RejectLogIntervalMs) {
                previous.Suppressed++;
                return;
            }

            if (previous is null && rejectLog.Count >= MaxRejectLogKeys) {
                rejectLog.Clear();
            }

            suppressed = previous?.Suppressed ?? 0;
            rejectLog[throttleKey] = new RejectLogState { LastLoggedAtMs = now };
        }

        var suffix = suppressed > 0 ? $"（前 60 秒內另有 {suppressed} 次同樣原因，未逐筆記錄）" : string.Empty;
        Service.Log.Information($"[Mappy] 標記 IPC（來源「{safeSource}」）拒絕：{reason}{suffix}");
    }

    private sealed class RejectLogState
    {
        public long LastLoggedAtMs;
        public int Suppressed;
    }

    private bool RemoveMarker(string source, uint handle)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (handle is 0) return false;

        lock (syncRoot) {
            if (!markersBySource.TryGetValue(source.Trim(), out var sourceMarkers)) return false;

            return sourceMarkers.RemoveAll(marker => marker.Handle == handle) > 0;
        }
    }

    private bool ClearSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;

        lock (syncRoot) {
            return markersBySource.Remove(source.Trim());
        }
    }

    /// <summary>
    /// 取出某張地圖上、來源沒有被使用者關掉的標記快照，放進呼叫端的清單（先清空）。
    /// </summary>
    public void CopyMarkersForMap(uint mapId, List<IpcMarker> result)
    {
        result.Clear();

        lock (syncRoot) {
            foreach (var (source, sourceMarkers) in markersBySource) {
                if (System.SystemConfig.IpcSourceEnabled.TryGetValue(source, out var enabled) && !enabled) continue;

                foreach (var marker in sourceMarkers) {
                    if (marker.MapId != mapId) continue;

                    result.Add(marker);
                }
            }
        }
    }

    /// <summary>
    /// 設定頁用：目前有哪些來源、各有幾筆標記。
    /// </summary>
    public List<(string Source, int Count)> GetSourceSummary()
    {
        var result = new List<(string, int)>();

        lock (syncRoot) {
            foreach (var (source, sourceMarkers) in markersBySource) {
                result.Add((source, sourceMarkers.Count));
            }
        }

        return result;
    }
}
