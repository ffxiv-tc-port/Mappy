using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Mappy.Classes;
using Mappy.Data;

namespace Mappy.MapRenderer;

// 本檔假設與契約：
// - 深色風格、設定開著、看的是目前所在的地圖時，底圖改畫 vnavmesh 導航網格點陣化的地形；任何一關不過就畫第一刀的轉換底圖，角落寫原因。
// - 狀態欄位只在繪製執行緒讀寫；背景工作只拿請求裡的快照，經 completedNavTerrain 交棒，世代不符就丟掉。
// - 同時只有一個背景工作（navTerrainBusy），建圖、讀快取、寫快取都在它裡面，所以快取檔沒有並行寫入。
// - vnavmesh 端點只呼叫既有的，型別照它的 IPCProvider 逐字抄；擲的例外到這裡是 TargetInvocationException 等，一律 catch (Exception)。
// - 水遮罩從這張圖的官方前景判，每張圖只判一次：第一個背景工作判完隨結果交棒，之後的請求直接帶著它。
public unsafe partial class MapRenderer
{
    private const string VnavmeshInternalName = "vnavmesh";
    private const double NavTerrainCheckSeconds = 2.0;
    private const double NavTerrainZoneSettleSeconds = 2.0;
    private const float NavTerrainSeedRadius = 10.0f;
    private const float NavTerrainBoundsMargin = 64.0f;
    private const float NavTerrainUnboundedY = 100000.0f;
    private const double NavTerrainRetrySeconds = 30.0;

    private readonly ICallGateSubscriber<bool> navIsReady = Service.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    private readonly ICallGateSubscriber<float> navBuildProgress = Service.PluginInterface.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress");
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> navNearestPoint = Service.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint");

    // 用有界線的那支：XZ 限在地圖範圍外擴一點，小比例尺地圖的網格比地圖大很多時點陣不會爆大；Y 不限（樓層靠從玩家位置洪水填充分開）。
    private readonly ICallGateSubscriber<Vector3, string, float, Vector3, Vector3, (Vector3, Vector3)> navBuildBitmapBounded =
        Service.PluginInterface.GetIpcSubscriber<Vector3, string, float, Vector3, Vector3, (Vector3, Vector3)>("vnavmesh.Nav.BuildBitmapBounded");

    private NavTerrainKey? navTerrainKey;
    private NavBitmap? navTerrainBitmap;
    private MapWaterMask? navTerrainWater;
    private bool navTerrainWaterLoaded;
    private bool navTerrainWaterSetting = true;
    private IDalamudTextureWrap? navTerrainTexture;
    private bool navTerrainCacheTried;
    private readonly List<Vector3> navTerrainSeeds = [];
    private long navTerrainNextCheck;
    private long navTerrainRetryAt;
    private uint navTerrainZoneTerritory;
    private long navTerrainZoneSince;
    private NavTerrainStatus navTerrainStatus;
    private string navTerrainStatusText = string.Empty;
    private readonly HashSet<(uint Territory, NavTerrainStatus Status)> navTerrainLogged = [];
    private string? navTerrainGameVersion;
    private bool navTerrainDrawnThisFrame;

    private long navTerrainGeneration;
    private int navTerrainBusy;
    private NavTerrainResult? completedNavTerrain;
    private static int navTerrainCachePruned;

    // 讀地形快取與判水的每小時彙總（要使用者回報的診斷，Information）；背景累加、繪製執行緒跟著底圖混色彙總一起清。
    private int navCacheLoads;
    private int navCacheHits;
    private long navCacheMicroseconds;
    private long navCacheBytes;
    private int navWaterShared;
    private int navWaterDecoded;
    private int scratchCreatedLogged;

    private enum NavTerrainStatus
    {
        Off,
        Ready,
        NotCurrentMap,
        NoMapData,
        LoadingCache,
        NeedVnavmesh,
        MeshNotReady,
        MeshBuilding,
        WaitingZone,
        Building,
        NotOnMesh,
        Rejected,
        Failed,
    }

    // Water＝這張圖要不要畫水（設定＋區域規則）；不進檔名，快取的點陣與水無關。
    private readonly record struct NavTerrainKey(uint Territory, uint MapId, float PixelSize, bool Water)
    {
        public string FileStem(string gameVersion) => string.Create(CultureInfo.InvariantCulture, $"t{Territory}_m{MapId}_p{PixelSize:R}_{gameVersion}");
    }

    // WaterLoaded 為假＝這張圖還沒判過水，背景工作要自己讀 FgTexPath 判。
    private sealed record NavTerrainRequest(long Generation, NavTerrainKey Key, MapTexelTransform Transform, Vector3 Position, NavBitmap? Previous, string? CacheDirectory, string? GameVersion, string FgTexPath, bool WaterLoaded, MapWaterMask? Water);

    // Bitmap／Texture 為 null＝這一輪沒有新地形（Status 說明為什麼）；有 Texture 一定有 Bitmap。WaterLoaded 為真時 Water 是這張圖的水（null＝沒有水）。
    private sealed record NavTerrainResult(long Generation, NavTerrainKey Key, NavTerrainStatus Status, string Detail, NavBitmap? Bitmap, IDalamudTextureWrap? Texture, bool WaterLoaded = false, MapWaterMask? Water = null);

    /// <summary>設定頁「重建地形」：清掉目前所在地圖的累積與磁碟快取，下一次檢查從玩家位置重建。只在繪製執行緒呼叫。</summary>
    public void RebuildNavTerrain()
    {
        if (navTerrainKey is { } key && navTerrainGameVersion is { } version && NavTerrainCacheDirectory() is { } directory) {
            var stem = key.FileStem(version);
            TryDeleteFile(Path.Combine(directory, stem + ".bmp"));
            TryDeleteFile(Path.Combine(directory, stem + ".json"));
            Service.Log.Information($"[Mappy] 地形：使用者要求重建，已清掉區域 {key.Territory} 地圖 {key.MapId} 的快取。");
        }

        ResetNavTerrain(null);
        navTerrainNextCheck = 0;
    }

    private void DisposeNavTerrain()
    {
        Interlocked.Increment(ref navTerrainGeneration);
        if (Service.Framework.IsFrameworkUnloading) return;

        Interlocked.Exchange(ref completedNavTerrain, null)?.Texture?.Dispose();
        navTerrainTexture?.Dispose();
        navTerrainTexture = null;
    }

    /// <summary>每幀從底圖繪製呼叫：交棒、每 2 秒一次的檢查。不配置。</summary>
    private void UpdateNavTerrain(AgentMap* agent, MapStyle style)
    {
        navTerrainDrawnThisFrame = false;
        AdoptNavTerrain();

        if (style is not MapStyle.Dark || !System.SystemConfig.UseNavmeshTerrain) {
            if (navTerrainKey is not null) ResetNavTerrain(null);
            SetNavTerrainStatus(NavTerrainStatus.Off, 0, string.Empty);
            return;
        }

        // 切了畫水的開關就立刻重查，不等下一輪檢查。
        if (navTerrainWaterSetting != System.SystemConfig.DarkStyleWater) {
            navTerrainWaterSetting = System.SystemConfig.DarkStyleWater;
            navTerrainNextCheck = 0;
        }

        var now = Stopwatch.GetTimestamp();
        if (now < navTerrainNextCheck) return;

        navTerrainNextCheck = now + (long)(NavTerrainCheckSeconds * Stopwatch.Frequency);
        CheckNavTerrain(agent, now);
    }

    private void CheckNavTerrain(AgentMap* agent, long now)
    {
        uint territory = Service.ClientState.TerritoryType;
        if (territory != navTerrainZoneTerritory || Service.Condition[ConditionFlag.BetweenAreas] || Service.Condition[ConditionFlag.BetweenAreas51]) {
            navTerrainZoneTerritory = territory;
            navTerrainZoneSince = now;
        }

        if (!IsViewingCurrentMap(agent, territory)) {
            SetNavTerrainStatus(NavTerrainStatus.NotCurrentMap, territory, string.Empty);
            return;
        }

        var transform = new MapTexelTransform(agent->CurrentMapSizeFactorFloat, agent->CurrentOffsetX, agent->CurrentOffsetY);
        var pixel = NavTerrainMath.PixelSizeFor(transform.Scale);
        if (!transform.IsValid || pixel <= 0.0f) {
            SetNavTerrainStatus(NavTerrainStatus.NoMapData, territory, $"SizeFactor={transform.Scale}");
            return;
        }

        var key = new NavTerrainKey(territory, agent->CurrentMapId, pixel, WaterAllowedForMap(agent->CurrentMapId));
        if (navTerrainKey != key) ResetNavTerrain(key);
        if (Volatile.Read(ref navTerrainBusy) != 0) return;

        navTerrainGameVersion ??= ReadGameVersion();
        if (!navTerrainCacheTried) {
            navTerrainCacheTried = true;
            if (navTerrainBitmap is null) SetNavTerrainStatus(NavTerrainStatus.LoadingCache, territory, string.Empty);
            QueueNavTerrainWork(CreateNavTerrainRequest(agent, key, transform, default), loadCache: true);
            return;
        }

        if (!IsVnavmeshLoaded()) {
            SetNavTerrainStatus(NavTerrainStatus.NeedVnavmesh, territory, string.Empty);
            return;
        }

        bool ready;
        float progress;
        try {
            ready = navIsReady.InvokeFunc();
            progress = navBuildProgress.InvokeFunc();
        }
        catch (Exception exception) {
            SetNavTerrainStatus(NavTerrainStatus.Failed, territory, $"查詢 vnavmesh 狀態失敗：{exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (progress >= 0.0f) {
            SetNavTerrainStatus(NavTerrainStatus.MeshBuilding, territory, string.Empty);
            return;
        }

        if (!ready) {
            SetNavTerrainStatus(NavTerrainStatus.MeshNotReady, territory, string.Empty);
            return;
        }

        // vnavmesh 換區時先換區域鍵、下一個 tick 才清網格，這段期間 IsReady 仍是真、拿到的是上一區的網格。
        if (Stopwatch.GetElapsedTime(navTerrainZoneSince, now).TotalSeconds < NavTerrainZoneSettleSeconds) {
            SetNavTerrainStatus(NavTerrainStatus.WaitingZone, territory, string.Empty);
            navTerrainNextCheck = now + Stopwatch.Frequency / 2;
            return;
        }

        if (now < navTerrainRetryAt || Service.ObjectTable.LocalPlayer is not { } player) return;

        var position = player.Position;
        if (navTerrainBitmap is not null && navTerrainBitmap.IsWalkableNear(position.X, position.Z, 1)) {
            SetNavTerrainStatus(NavTerrainStatus.Ready, territory, string.Empty);
            return;
        }

        // 同一處試過（不在網格上、或補建後那格仍不可走）就不再試，人走開才再試。
        foreach (var seed in navTerrainSeeds) {
            if (Vector2.Distance(new Vector2(seed.X, seed.Z), new Vector2(position.X, position.Z)) < NavTerrainSeedRadius) return;
        }

        navTerrainSeeds.Add(position);
        if (navTerrainBitmap is null) SetNavTerrainStatus(NavTerrainStatus.Building, territory, string.Empty);
        QueueNavTerrainWork(CreateNavTerrainRequest(agent, key, transform, position), loadCache: false);
    }

    /// <summary>看的是不是玩家目前所在的地圖（區域也要對得上：換區途中 AgentMap 可能還是上一區）。</summary>
    private static bool IsViewingCurrentMap(AgentMap* agent, uint territory)
        => agent->CurrentMapId != 0 && agent->SelectedMapId == agent->CurrentMapId && agent->CurrentTerritoryId == territory && territory != 0;

    private NavTerrainRequest CreateNavTerrainRequest(AgentMap* agent, NavTerrainKey key, MapTexelTransform transform, Vector3 position)
        => new(Volatile.Read(ref navTerrainGeneration), key, transform, position, navTerrainBitmap, NavTerrainCacheDirectory(), navTerrainGameVersion,
            mapPathCache.Update(agent->SelectedMapPath.AsSpan()).TexPath, !key.Water || navTerrainWaterLoaded, key.Water ? navTerrainWater : null);

    private void ResetNavTerrain(NavTerrainKey? key)
    {
        Interlocked.Increment(ref navTerrainGeneration);
        navTerrainKey = key;
        navTerrainRetryAt = 0;
        navTerrainBitmap = null;
        navTerrainWater = null;
        navTerrainWaterLoaded = false;
        navTerrainTexture?.Dispose();
        navTerrainTexture = null;
        navTerrainCacheTried = false;
        navTerrainSeeds.Clear();
    }

    private void AdoptNavTerrain()
    {
        if (Volatile.Read(ref completedNavTerrain) is null) return;

        var done = Interlocked.Exchange(ref completedNavTerrain, null);
        if (done is null) return;

        if (done.Generation != Volatile.Read(ref navTerrainGeneration) || done.Key != navTerrainKey) {
            done.Texture?.Dispose();
            return;
        }

        navTerrainNextCheck = 0;
        if (done.WaterLoaded) {
            navTerrainWater = done.Water;
            navTerrainWaterLoaded = true;
        }

        // 失敗或結果不合格多半是暫時的（網格剛好在換）：撤掉這個起點，隔一段時間在原地再試一次。
        if (done.Status is NavTerrainStatus.Failed or NavTerrainStatus.Rejected && navTerrainSeeds.Count > 0) {
            navTerrainSeeds.RemoveAt(navTerrainSeeds.Count - 1);
            navTerrainRetryAt = Stopwatch.GetTimestamp() + (long)(NavTerrainRetrySeconds * Stopwatch.Frequency);
        }

        if (done.Texture is not null) {
            navTerrainTexture?.Dispose();
            navTerrainTexture = done.Texture;
            navTerrainBitmap = done.Bitmap;
        }

        if (done.Status is not NavTerrainStatus.Off) SetNavTerrainStatus(done.Status, done.Key.Territory, done.Detail);
    }

    /// <summary>深色、設定開著、看的是目前所在地圖、地形貼圖屬於這張圖時畫它並回 true；否則什麼都不畫。</summary>
    private bool TryDrawNavTerrain(AgentMap* agent)
    {
        if (navTerrainTexture is null || navTerrainKey is not { } key) return false;
        if (key.MapId != agent->SelectedMapId || !IsViewingCurrentMap(agent, key.Territory)) return false;

        ImGui.SetCursorPos(DrawPosition);
        ImGui.Image(navTerrainTexture.Handle, new Vector2(MapTexelTransform.Size * Scale));
        navTerrainDrawnThisFrame = true;
        return true;
    }

    // 只用繪圖清單畫字、不建立 ImGui 項目。地形畫出來時不寫字；退回轉換底圖時寫原因。
    private void DrawNavTerrainStatus()
    {
        if (navTerrainDrawnThisFrame || navTerrainStatusText.Length == 0) return;

        var margin = UiScale.FontPx(8.0f);
        var bottom = ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y - margin;
        if (System.SystemConfig.ShowCoordinateBar) {
            bottom -= System.SystemConfig.ChromeStyle is ChromeStyle.Classic ? ImGui.GetTextLineHeight() + UiScale.FontPx(4.0f) : 0.0f;
        }

        var position = new Vector2(MathF.Round(ImGui.GetWindowPos().X + margin), MathF.Round(bottom - ImGui.GetTextLineHeight()));
        var drawList = ImGui.GetWindowDrawList();
        var shadow = MathF.Max(1.0f, UiScale.FontPx(1.0f));
        drawList.AddText(position + new Vector2(shadow), ImGui.GetColorU32(new Vector4(0.0f, 0.0f, 0.0f, 0.8f)), navTerrainStatusText);
        drawList.AddText(position, ImGui.GetColorU32(ImGuiCol.TextDisabled), navTerrainStatusText);
    }

    private void SetNavTerrainStatus(NavTerrainStatus status, uint territory, string detail)
    {
        if (status != navTerrainStatus) {
            navTerrainStatus = status;
            navTerrainStatusText = status switch
            {
                NavTerrainStatus.NotCurrentMap => "地形：只畫目前所在的地圖",
                NavTerrainStatus.NoMapData => "地形：這張地圖沒有比例尺資料",
                NavTerrainStatus.LoadingCache => "地形：讀取快取中",
                NavTerrainStatus.NeedVnavmesh => "地形：需要 vnavmesh",
                NavTerrainStatus.MeshNotReady => "地形：vnavmesh 還沒載入導航網格",
                NavTerrainStatus.MeshBuilding => "地形：vnavmesh 建網格中",
                NavTerrainStatus.WaitingZone => "地形：等區域載完",
                NavTerrainStatus.Building => "地形：建圖中",
                NavTerrainStatus.NotOnMesh => "地形：你不在導航網格上，走動後再試",
                NavTerrainStatus.Rejected => "地形：結果不合格（詳情見記錄檔）",
                NavTerrainStatus.Failed => "地形：建圖失敗（詳情見記錄檔）",
                _ => string.Empty,
            };
        }

        if (status is NavTerrainStatus.Off or NavTerrainStatus.LoadingCache or NavTerrainStatus.Building || territory == 0) return;
        if (!navTerrainLogged.Add((territory, status))) return;

        Service.Log.Information($"[Mappy] 地形：區域 {territory} → {status}{(detail.Length == 0 ? string.Empty : "（" + detail + "）")}；同一區域同一狀態只記這一次。");
    }

    private static bool IsVnavmeshLoaded()
    {
        foreach (var plugin in Service.PluginInterface.InstalledPlugins) {
            if (plugin is { InternalName: VnavmeshInternalName, IsLoaded: true }) return true;
        }

        return false;
    }

    private static string? ReadGameVersion()
    {
        try {
            return Service.DataManager.GameData.Repositories.TryGetValue("ffxiv", out var repository) && !string.IsNullOrWhiteSpace(repository.Version) ? repository.Version : null;
        }
        catch (Exception) {
            return null;
        }
    }

    private static string? NavTerrainCacheDirectory()
    {
        try {
            return Path.Combine(Service.PluginInterface.ConfigDirectory.FullName, "navterrain");
        }
        catch (Exception) {
            return null;
        }
    }

    // 只由 CheckNavTerrain 呼叫，它已經確認沒有別的背景工作。閉包放在這裡：捕獲呼叫端區域變數的閉包會在方法一進來就配置。
    private void QueueNavTerrainWork(NavTerrainRequest request, bool loadCache)
    {
        Volatile.Write(ref navTerrainBusy, 1);
        Task.Run(() => RunNavTerrainWork(request, loadCache));
    }

    private void RunNavTerrainWork(NavTerrainRequest request, bool loadCache)
    {
        NavTerrainResult result;
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        try {
            result = loadCache ? LoadNavTerrainCache(request) : BuildNavTerrain(request);
        }
        catch (Exception exception) {
            result = new NavTerrainResult(request.Generation, request.Key, NavTerrainStatus.Failed, $"{exception.GetType().Name}: {exception.InnerException?.Message ?? exception.Message}", null, null);
        }

        if (loadCache) {
            Interlocked.Increment(ref navCacheLoads);
            if (result.Texture is not null) Interlocked.Increment(ref navCacheHits);
            Interlocked.Add(ref navCacheMicroseconds, (long)(Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000));
            Interlocked.Add(ref navCacheBytes, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        }

        try {
            PublishNavTerrain(result);
        }
        finally {
            Volatile.Write(ref navTerrainBusy, 0);
        }
    }

    private void PublishNavTerrain(NavTerrainResult result)
    {
        var current = Volatile.Read(ref navTerrainGeneration) == result.Generation && !Service.Framework.IsFrameworkUnloading;
        if (!current) {
            if (!Service.Framework.IsFrameworkUnloading) result.Texture?.Dispose();
            return;
        }

        Interlocked.Exchange(ref completedNavTerrain, result)?.Texture?.Dispose();

        // Dispose 可能剛好在交棒前後換了世代：沒人會再來取，自己收回。
        if (Volatile.Read(ref navTerrainGeneration) != result.Generation && Interlocked.CompareExchange(ref completedNavTerrain, null, result) == result) {
            if (!Service.Framework.IsFrameworkUnloading) result.Texture?.Dispose();
        }
    }

    // 執行緒池上：只用請求裡的快照，不碰 AgentMap、ImGui、物件表。
    private NavTerrainResult BuildNavTerrain(NavTerrainRequest request)
    {
        var key = request.Key;
        var position = request.Position;
        if (request.CacheDirectory is not { } directory) return Fail(NavTerrainStatus.Failed, "取不到插件設定目錄");

        // 先確認人在網格上：不在的話 vnavmesh 不擲例外，而是寫出一張 2 MB 的退化圖。
        if (navNearestPoint.InvokeFunc(position, 5.0f, 5.0f) is null) return Fail(NavTerrainStatus.NotOnMesh, $"({position.X:F1}, {position.Y:F1}, {position.Z:F1}) 附近 5 碼沒有網格");

        var (mapMin, mapMax) = request.Transform.WorldBounds;
        var boundsMin = new Vector3(mapMin.X - NavTerrainBoundsMargin, -NavTerrainUnboundedY, mapMin.Y - NavTerrainBoundsMargin);
        var boundsMax = new Vector3(mapMax.X + NavTerrainBoundsMargin, NavTerrainUnboundedY, mapMax.Y + NavTerrainBoundsMargin);

        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"build_{key.Territory}_{key.MapId}_{Guid.NewGuid():N}.tmp");
        var start = Stopwatch.GetTimestamp();
        byte[] file;
        (Vector3 Min, Vector3 Max) bounds;
        try {
            bounds = navBuildBitmapBounded.InvokeFunc(position, temporary, key.PixelSize, boundsMin, boundsMax);
            file = File.ReadAllBytes(temporary);
        }
        finally {
            TryDeleteFile(temporary);
        }

        var elapsed = Stopwatch.GetElapsedTime(start);

        if (!(bounds.Min.X <= position.X && position.X <= bounds.Max.X && bounds.Min.Z <= position.Z && position.Z <= bounds.Max.Z)) {
            return Fail(NavTerrainStatus.Rejected, $"回傳界線 ({bounds.Min.X},{bounds.Min.Z})～({bounds.Max.X},{bounds.Max.Z}) 沒包住玩家 ({position.X:F1},{position.Z:F1})");
        }

        var bitmap = NavBitmap.TryParse(file, key.PixelSize, new Vector2(bounds.Min.X, bounds.Min.Z), new Vector2(bounds.Max.X, bounds.Max.Z), out var failure);
        if (bitmap is null) return Fail(NavTerrainStatus.Rejected, "BMP 檔頭：" + failure);

        // 建圖途中 vnavmesh 換了網格（換區或重建）：這張圖可能屬於別的網格。
        if (!navIsReady.InvokeFunc() || navBuildProgress.InvokeFunc() >= 0.0f) return Fail(NavTerrainStatus.Rejected, "建圖途中 vnavmesh 開始換網格");

        var merged = NavTerrainMath.Merge(request.Previous, bitmap, request.Transform);
        if (merged is null) return Fail(NavTerrainStatus.Rejected, "走得到的範圍不在這張地圖上");

        var before = request.Previous?.CountWalkable() ?? 0;
        var after = merged.CountWalkable();
        using var scratch = MapScratch.Rent();
        var water = ResolveNavTerrainWater(request, scratch, out var waterNote);
        var note = $"{bitmap.Width}×{bitmap.Height}、像素 {key.PixelSize} 碼、vnavmesh {elapsed.TotalMilliseconds:F0} ms；可走 {before}→{after} 格{waterNote}";
        if (request.Previous is not null && after <= before) {
            Service.Log.Information($"[Mappy] 地形：區域 {key.Territory} 地圖 {key.MapId} 從 ({position.X:F0}, {position.Z:F0}) 補建沒有新範圍（{note}）。");
            return new NavTerrainResult(request.Generation, key, NavTerrainStatus.Ready, string.Empty, null, null, true, water);
        }

        var texture = CreateNavTerrainTexture(merged, request.Transform, water, scratch);
        var saved = SaveNavTerrainCache(request, directory, merged);
        Service.Log.Information($"[Mappy] 地形：區域 {key.Territory} 地圖 {key.MapId} 從 ({position.X:F0}, {position.Z:F0}) {(request.Previous is null ? "建圖" : "補建")}（{note}；{saved}）。");
        return new NavTerrainResult(request.Generation, key, NavTerrainStatus.Ready, string.Empty, merged, texture, true, water);

        NavTerrainResult Fail(NavTerrainStatus status, string detail) => new(request.Generation, key, status, detail, null, null);
    }

    // CreateFromRaw 同步複製到 GPU，回來之後 scratch 才可歸還。
    private static IDalamudTextureWrap CreateNavTerrainTexture(NavBitmap bitmap, MapTexelTransform transform, MapWaterMask? water, MapScratch scratch)
        => Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(MapTexelTransform.Size, MapTexelTransform.Size), NavTerrainMath.Render(bitmap, transform, water, scratch));

    // 執行緒池上。前景讀不到、不是 2048 BC1、判不出水都當作沒有水（照舊畫灰階地形），同一張圖不再重判；note 進記錄檔。
    // 底圖混色已經對同一個前景路徑判過水就直接用：兩邊都是對轉換前的原色呼叫同一支 Detect，結果相同。
    private MapWaterMask? ResolveNavTerrainWater(NavTerrainRequest request, MapScratch scratch, out string note)
    {
        note = string.Empty;
        if (request.WaterLoaded) return request.Water;

        if (Volatile.Read(ref blendWater) is { } shared && shared.FgTexPath == request.FgTexPath) {
            Interlocked.Increment(ref navWaterShared);
            note = $"；水 {shared.Mask?.Fraction ?? 0.0f:P1}（沿用底圖混色）";
            return shared.Mask;
        }

        try {
            Interlocked.Increment(ref navWaterDecoded);
            var foreground = GetTexFile(request.FgTexPath);
            var decoded = foreground is not null && MapTextureBlend.TryDecodeBc1(foreground, scratch.Rgba);
            var water = decoded ? MapWaterMask.Detect(scratch.Rgba, scratch) : null;
            note = !decoded ? "；水：讀不到前景，不畫水" : $"；水 {water?.Fraction ?? 0.0f:P1}";
            return water;
        }
        catch (Exception exception) {
            note = $"；水：判定失敗（{exception.GetType().Name}: {exception.Message}），不畫水";
            return null;
        }
    }

    private NavTerrainResult LoadNavTerrainCache(NavTerrainRequest request)
    {
        var key = request.Key;
        var empty = new NavTerrainResult(request.Generation, key, NavTerrainStatus.Off, string.Empty, null, null);
        if (request.CacheDirectory is null || request.GameVersion is null) return empty;

        PruneNavTerrainCache(request.CacheDirectory, request.GameVersion);

        var stem = Path.Combine(request.CacheDirectory, key.FileStem(request.GameVersion));
        if (!File.Exists(stem + ".json") || !File.Exists(stem + ".bmp")) return empty;

        var parsed = NavTerrainCacheMeta.TryParse(File.ReadAllBytes(stem + ".json"));
        var file = File.ReadAllBytes(stem + ".bmp");
        if (parsed is not { } meta || meta.PixelSize != key.PixelSize || meta.BmpHash != NavTerrainCacheMeta.Hash(file)) {
            Service.Log.Information($"[Mappy] 地形：快取 {Path.GetFileName(stem)} 和小檔對不上，不用它（之後重建會蓋掉）。");
            return empty;
        }

        var bitmap = NavBitmap.TryParse(file, meta.PixelSize, new Vector2(meta.MinX, meta.MinZ), null, out var failure);
        if (bitmap is null || bitmap.Width != meta.Width || bitmap.Height != meta.Height) {
            Service.Log.Information($"[Mappy] 地形：快取 {Path.GetFileName(stem)} 檔頭不合格（{(failure.Length == 0 ? "寬高和小檔不符" : failure)}），不用它。");
            return empty;
        }

        using var scratch = MapScratch.Rent();
        var water = ResolveNavTerrainWater(request, scratch, out _);
        var texture = CreateNavTerrainTexture(bitmap, request.Transform, water, scratch);
        return new NavTerrainResult(request.Generation, key, NavTerrainStatus.Off, string.Empty, bitmap, texture, true, water);
    }

    /// <summary>繪製執行緒上、跟著底圖混色的每小時彙總呼叫；沒有讀過快取、暫存組也沒被占用就不寫。</summary>
    private void LogNavTerrainCacheSummary(TimeSpan elapsed)
    {
        var loads = Interlocked.Exchange(ref navCacheLoads, 0);
        var hits = Interlocked.Exchange(ref navCacheHits, 0);
        var micros = Interlocked.Exchange(ref navCacheMicroseconds, 0);
        var bytes = Interlocked.Exchange(ref navCacheBytes, 0);
        var shared = Interlocked.Exchange(ref navWaterShared, 0);
        var decoded = Interlocked.Exchange(ref navWaterDecoded, 0);
        var created = MapScratch.CreatedCount;
        var extraSets = created - scratchCreatedLogged;
        scratchCreatedLogged = created;
        if (loads is 0 && shared is 0 && decoded is 0 && extraSets is 0) return;

        Service.Log.Information($"[Mappy] 讀地形快取（過去 {elapsed.TotalMinutes:F0} 分鐘）：{loads} 次（有快取 {hits} 次）、共 {micros / 1000.0:F0} ms、配置 {bytes / 1048576.0:F0} MB；地形判水沿用底圖混色 {shared} 次、自己解碼前景 {decoded} 次；換圖暫存組新建 {extraSets} 組（正常只有插件載入後第一次換圖建 1 組，多的＝兩個換圖工作重疊）。");
    }

    // 寫完暫存檔才覆蓋；內容對不對由讀取端驗：小檔帶點陣的雜湊，寫壞或兩檔換到一半中斷時 LoadNavTerrainCache 會發現對不上。
    private string SaveNavTerrainCache(NavTerrainRequest request, string directory, NavBitmap bitmap)
    {
        if (request.GameVersion is null) return "沒有遊戲版本，不寫快取";
        if (Volatile.Read(ref navTerrainGeneration) != request.Generation) return "已換圖，不寫快取";

        try {
            var stem = Path.Combine(directory, request.Key.FileStem(request.GameVersion));
            var bmp = bitmap.ToBmp();
            var meta = new NavTerrainCacheMeta(NavTerrainCacheMeta.CurrentFormat, bitmap.MinX, bitmap.MinZ, bitmap.PixelSize, bitmap.Width, bitmap.Height, NavTerrainCacheMeta.Hash(bmp));
            ReplaceFile(stem + ".bmp", bmp);
            ReplaceFile(stem + ".json", meta.ToJson());
            return $"快取 {bmp.Length / 1024.0:F0} KB";
        }
        catch (Exception exception) {
            return $"寫快取失敗：{exception.GetType().Name}: {exception.Message}";
        }
    }

    private static void ReplaceFile(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    // 每次載入插件只做一次：刪掉別的遊戲版本的快取與中斷留下的暫存檔（只動本插件 navterrain 目錄裡自己命名的檔）。
    private static void PruneNavTerrainCache(string directory, string gameVersion)
    {
        if (Interlocked.Exchange(ref navTerrainCachePruned, 1) != 0 || !Directory.Exists(directory)) return;

        var suffix = "_" + gameVersion;
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory)) {
            var name = Path.GetFileName(path);
            var ours = name.StartsWith('t') || name.StartsWith("build_", StringComparison.Ordinal);
            if (!ours) continue;

            var stale = name.EndsWith(".tmp", StringComparison.Ordinal)
                        || (name.EndsWith(".bmp", StringComparison.Ordinal) || name.EndsWith(".json", StringComparison.Ordinal)) && !Path.GetFileNameWithoutExtension(name).EndsWith(suffix, StringComparison.Ordinal);
            if (stale && TryDeleteFile(path)) removed++;
        }

        if (removed > 0) Service.Log.Information($"[Mappy] 地形：清掉 {removed} 個舊版本或中斷留下的快取檔。");
    }

    private static bool TryDeleteFile(string path)
    {
        try {
            File.Delete(path);
            return true;
        }
        catch (Exception) {
            return false;
        }
    }
}
