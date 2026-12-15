using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Data.Files;
using Mappy.Classes;
using Mappy.Data;

namespace Mappy.MapRenderer;

public unsafe partial class MapRenderer : IDisposable
{
    public static float Scale
    {
        get => System.SystemConfig.MapScale;
        set => System.SystemConfig.MapScale = value;
    }

    public Vector2 DrawOffset { get; set; }
    public Vector2 DrawPosition { get; private set; }

    // 混色底圖在執行緒池上解碼（每次約 25 ms，暫存陣列向 MapScratch 借）。blendedTexture／blendedPath／blendTargetPath／blendLoadStarted
    // 只在繪製執行緒讀寫；背景只經 completedBlend 交棒，結果的世代與 blendGeneration 不符就丟掉。
    // 鍵＝（路徑, 風格）：有底紋的地圖用底紋路徑，深色風格下只有前景的地圖用前景路徑。
    private IDalamudTextureWrap? blendedTexture;
    private string blendedPath = string.Empty;
    private MapStyle blendedStyle;
    private bool blendedWater;
    private bool blendedUsesGameForeground;
    private string blendTargetPath = string.Empty;
    private MapStyle blendTargetStyle;
    private bool blendTargetWater;
    private bool blendLoadStarted;
    private MapStyle? lastDrawnStyle;

    // 深色轉換退回官方畫法的那行 Information 只記一次（背景執行緒寫）。
    private static int darkFallbackLogged;
    private long blendGeneration;
    private BlendResult? completedBlend;
    private uint lastMissingTextureMapId;
    private long blendLoadStartTimestamp;

    // 判水規則的單筆快取：地圖表查一次就好（規則見 MapWaterMask.AppliesTo）。
    private uint waterRuleMapId = uint.MaxValue;
    private bool waterRuleAllowed;

    // 解碼通常約 50 ms，「載入中」只在拖得比這久時才寫，不然每次換圖都閃一下。
    private const double LoadingTextDelayMilliseconds = 200;

    // 視窗連續顯示不到這麼久就不解碼：換角登入後原生地圖會閃開一幀就關，那種開窗看不到底圖。
    // 用時間不用幀數：高更新率下一閃也有好幾幀。只畫一幀的開窗經過時間是 0，一定略過。
    private const double BlendLoadMinVisibleMilliseconds = 50;
    private int lastBackgroundDrawFrame = int.MinValue;
    private int visibleFrames;
    private long visibleSinceTimestamp;

    // 換圖解碼的每小時彙總（要使用者回報的診斷，Information）。後三個由背景執行緒累加。
    private long blendSummarySinceTimestamp = Stopwatch.GetTimestamp();
    private int skippedBlendLoads;
    private int blendLoads;
    private long blendLoadMicroseconds;
    private long blendLoadBytes;

    // 最近一次深色轉換判出的水；背景寫、背景讀（地形）。
    private ForegroundWater? blendWater;

    // 每幀都要拿地圖路徑字串，位元組沒變就沿用上一幀的字串。
    private readonly Utf8PathCache mapPathCache = new();
    private readonly Utf8PathCache mapBgPathCache = new();

    public MapRenderer()
    {
        updateMaskingTextureAction = UpdateMaskingTextureIfRequested;
        LoadFogHooks();
    }

    public void Dispose()
    {
        UnloadFogHooks();
        DisposeNavTerrain();

        // 換世代讓還在解碼的背景工作不再交棒。視窗系統已先拆掉，這一刻沒有人在畫底圖。
        Interlocked.Increment(ref blendGeneration);
        if (!Service.Framework.IsFrameworkUnloading) {
            Interlocked.Exchange(ref completedBlend, null)?.Texture?.Dispose();
            blendedTexture?.Dispose();
            blendedTexture = null;
        }
    }

    public void CenterOnGameObject(IGameObject obj) => CenterOnCoordinate(new Vector2(obj.Position.X, obj.Position.Z));

    public void CenterOnCoordinate(Vector2 coord) => DrawOffset = GetCenterOffset(coord);

    /// <summary>置中在這個世界座標（X, Z）時的 DrawOffset，不套用。</summary>
    public static Vector2 GetCenterOffset(Vector2 coord) => -coord * DrawHelpers.GetMapScaleFactor() + DrawHelpers.GetMapOffsetVector();

    public void DrawBaseTexture()
    {
        UpdateScaleLimits();
        UpdateDrawOffset();

        DrawBackgroundTexture();
    }

    public void DrawDynamicElements()
    {
        DrawFogOfWar();
        DrawDarkMapBorder();
        DrawMapMarkers();
        DrawNavTerrainStatus();
    }

    private void UpdateScaleLimits() => Scale = Math.Clamp(Scale, 0.05f, 20.0f);

    private void UpdateDrawOffset()
    {
        var childCenterOffset = ImGui.GetContentRegionAvail() / 2.0f;
        var mapCenterOffset = new Vector2(1024.0f, 1024.0f) * Scale;

        DrawPosition = childCenterOffset - mapCenterOffset + DrawOffset * Scale;
    }

    private void DrawBackgroundTexture()
    {
        var agent = AgentMap.Instance();

        // 開放 PvP 之後會畫到上游沒假設過的區域，這些地圖不保證有材質路徑。
        // 取不到就不畫，並印一行 Information 級診斷（每張地圖只印一次）。
        if (agent->SelectedMapPath.Length is 0 && agent->SelectedMapBgPath.Length is 0) {
            if (lastMissingTextureMapId != agent->SelectedMapId) {
                lastMissingTextureMapId = agent->SelectedMapId;
                Service.Log.Information($"[Mappy] MapId {agent->SelectedMapId} 沒有可用的地圖材質路徑，略過底圖繪製。");
            }

            DrawEmptyStateText("這個區域沒有地圖");
            return;
        }

        var style = System.SystemConfig.MapStyle;
        if (lastDrawnStyle != style) {
            lastDrawnStyle = style;
            RequestFogRefresh();
        }

        UpdateNavTerrain(agent, style);

        var hasBackground = agent->SelectedMapBgPath.Length is not 0;
        if (!hasBackground && style is not MapStyle.Dark) {
            DrawGameForeground(agent);
            return;
        }

        var key = hasBackground ? mapBgPathCache.Update(agent->SelectedMapBgPath.AsSpan()).Text : mapPathCache.Update(agent->SelectedMapPath.AsSpan()).Text;
        TrackVisibleFrames();
        AdoptCompletedBlend();
        LogBlendSummaryIfDue();

        var water = style is MapStyle.Dark && WaterAllowedForMap(agent->SelectedMapId);
        if (blendTargetPath != key || blendTargetStyle != style) {
            // 換圖或換風格：霧貼圖屬於舊圖、在途的解碼作廢。舊底圖留到新的一張交棒才釋放，換回原圖不必重解。
            SwapFogTexture(null);
            Interlocked.Increment(ref blendGeneration);
            blendTargetPath = key;
            blendTargetStyle = style;
            blendTargetWater = water;
            blendLoadStarted = false;
        }
        else if (blendTargetWater != water) {
            // 只切了畫水的開關：迷霧不變，只重解底圖。
            Interlocked.Increment(ref blendGeneration);
            blendTargetWater = water;
            blendLoadStarted = false;
        }

        if (!IsBlendCurrent && !blendLoadStarted && Stopwatch.GetElapsedTime(visibleSinceTimestamp).TotalMilliseconds >= BlendLoadMinVisibleMilliseconds) {
            StartBlendLoad(key, style, water, hasBackground, agent);
        }

        // 轉換底圖照常解碼：地形不能用時（換圖、離開網格、看別張圖）可以立刻退回。
        if (TryDrawNavTerrain(agent)) return;

        // 解碼完成前不畫底圖（約 50 ms＋解碼時間）。刻意不先畫遊戲的共用貼圖墊檔：那會讓一閃即關的開窗
        // 也去讀同兩張檔（約 8 MB），省下的又花回去。
        if (IsBlendCurrent && blendedTexture is not null) {
            ImGui.SetCursorPos(DrawPosition);
            ImGui.Image(blendedTexture.Handle, blendedTexture.Size * Scale);
        }
        else if (IsBlendCurrent && blendedUsesGameForeground) {
            DrawGameForeground(agent);
        }
        else if (IsBlendCurrent) {
            DrawEmptyStateText("地圖圖片讀取失敗（詳情見記錄檔）");
        }
        else if (blendLoadStarted && Stopwatch.GetElapsedTime(blendLoadStartTimestamp).TotalMilliseconds >= LoadingTextDelayMilliseconds) {
            DrawEmptyStateText("正在載入地圖…");
        }
    }

    private bool IsBlendCurrent => blendedPath == blendTargetPath && blendedStyle == blendTargetStyle && blendedWater == blendTargetWater;

    /// <summary>深色風格下這張地圖要不要畫水：設定開著、而且地圖所屬區域符合 <see cref="MapWaterMask.AppliesTo"/>。只在繪製執行緒呼叫。</summary>
    private bool WaterAllowedForMap(uint mapId)
    {
        if (!System.SystemConfig.DarkStyleWater) return false;
        if (mapId == waterRuleMapId) return waterRuleAllowed;

        waterRuleMapId = mapId;
        var territory = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Map>().GetRowOrDefault(mapId)?.TerritoryType.ValueNullable;
        waterRuleAllowed = territory is { } row && MapWaterMask.AppliesTo(row.RowId, row.TerritoryIntendedUse.RowId, row.ContentFinderCondition.RowId);
        return waterRuleAllowed;
    }

    private void DrawGameForeground(AgentMap* agent)
    {
        var texture = Service.TextureProvider.GetFromGame(mapPathCache.Update(agent->SelectedMapPath.AsSpan()).TexPath).GetWrapOrEmpty();

        ImGui.SetCursorPos(DrawPosition);
        ImGui.Image(texture.Handle, texture.Size * Scale);
    }

    // 只用繪圖清單畫線、不建立 ImGui 項目：地圖貼圖的 hover 判斷在這之前就做完了。
    private void DrawDarkMapBorder()
    {
        if (System.SystemConfig.MapStyle is not MapStyle.Dark) return;

        var agent = AgentMap.Instance();
        if (agent->SelectedMapPath.Length is 0 && agent->SelectedMapBgPath.Length is 0) return;

        var min = ImGui.GetWindowPos() + DrawPosition;
        var max = min + new Vector2(MapTextureBlend.Size * Scale);
        ImGui.GetWindowDrawList().AddRect(min, max, ImGui.GetColorU32(MapDarkPalette.BorderColor), 0.0f, ImDrawFlags.None, MathF.Max(1.0f, UiScale.FontPx(1.0f)));
    }

    // 只用繪圖清單畫字、不建立 ImGui 項目：呼叫端緊接著用 IsItemHovered 判斷地圖貼圖有沒有被指到。
    private static void DrawEmptyStateText(string text)
    {
        var center = ImGui.GetWindowPos() + ImGui.GetWindowSize() / 2.0f;
        var position = center - ImGui.CalcTextSize(text) / 2.0f;
        ImGui.GetWindowDrawList().AddText(new Vector2(MathF.Round(position.X), MathF.Round(position.Y)), ImGui.GetColorU32(ImGuiCol.TextDisabled), text);
    }

    private void TrackVisibleFrames()
    {
        var frame = ImGui.GetFrameCount();
        if (frame == lastBackgroundDrawFrame) return;

        if (frame != lastBackgroundDrawFrame + 1) {
            // 上一段連續顯示結束時還缺底圖、也沒開始解碼＝被「顯示不夠久」擋掉的一次。
            if (lastBackgroundDrawFrame != int.MinValue && !IsBlendCurrent && !blendLoadStarted) skippedBlendLoads++;

            visibleFrames = 0;
            visibleSinceTimestamp = Stopwatch.GetTimestamp();
        }

        visibleFrames++;
        lastBackgroundDrawFrame = frame;
    }

    private void StartBlendLoad(string key, MapStyle style, bool water, bool hasBackground, AgentMap* agent)
    {
        blendLoadStarted = true;
        blendLoadStartTimestamp = Stopwatch.GetTimestamp();

        // 路徑在繪製執行緒上抄成字串；背景只拿這份快照，不讀 AgentMap。
        var request = new BlendRequest(
            Volatile.Read(ref blendGeneration),
            key,
            style,
            water,
            hasBackground ? mapBgPathCache.TexPath : null,
            mapPathCache.Update(agent->SelectedMapPath.AsSpan()).TexPath,
            visibleFrames,
            Stopwatch.GetElapsedTime(visibleSinceTimestamp).TotalMilliseconds);

        QueueBlendLoad(request);
    }

    // 閉包放在這裡而不是呼叫端：捕獲呼叫端區域變數的閉包會在方法一進來就配置。
    private void QueueBlendLoad(BlendRequest request)
        => Task.Run(() => LoadBlendedTexture(request));

    private void LoadBlendedTexture(BlendRequest request)
    {
        if (Service.Framework.IsFrameworkUnloading || Volatile.Read(ref blendGeneration) != request.Generation) return;

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();

        IDalamudTextureWrap? texture = null;
        var useGameForeground = false;
        var styleNote = string.Empty;
        try {
            texture = LoadTexture(request, out useGameForeground, out styleNote, out var water);
            if (water is not null) Volatile.Write(ref blendWater, water);
        }
        catch (Exception exception) {
            Service.Log.Warning(exception, $"[Mappy] 底圖混色：{request.Path} 載入失敗，這張圖不顯示底圖。");
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Interlocked.Increment(ref blendLoads);
        Interlocked.Add(ref blendLoadMicroseconds, (long)(elapsed.TotalMilliseconds * 1000));
        Interlocked.Add(ref blendLoadBytes, allocated);

        var current = Volatile.Read(ref blendGeneration) == request.Generation && !Service.Framework.IsFrameworkUnloading;
        Service.Log.Information($"[Mappy] 底圖混色：{request.Path} 背景解碼 {elapsed.TotalMilliseconds:F0} ms、配置 {allocated / 1048576.0:F1} MB（開窗第 {request.VisibleFrames} 幀、已顯示 {request.VisibleMilliseconds:F0} ms 時開始）{styleNote}{(current ? string.Empty : "；完成時已換圖或卸載，丟棄")}");

        if (!current) {
            if (!Service.Framework.IsFrameworkUnloading) texture?.Dispose();
            return;
        }

        // 被擠掉的那份從沒被畫過，在這裡釋放安全（Dalamud 的 Dispose 本身延到幀尾，任何執行緒可呼叫）。
        var result = new BlendResult(request.Generation, request.Path, request.Style, request.Water, texture, useGameForeground);
        Interlocked.Exchange(ref completedBlend, result)?.Texture?.Dispose();

        // Dispose() 可能剛好在交棒前後換了世代：沒人會再來取，自己收回。
        if (Volatile.Read(ref blendGeneration) != request.Generation && Interlocked.CompareExchange(ref completedBlend, null, result) == result) {
            if (!Service.Framework.IsFrameworkUnloading) texture?.Dispose();
        }
    }

    private void AdoptCompletedBlend()
    {
        if (Volatile.Read(ref completedBlend) is null) return;

        var done = Interlocked.Exchange(ref completedBlend, null);
        if (done is null) return;

        if (done.Generation != Volatile.Read(ref blendGeneration) || done.Path != blendTargetPath || done.Style != blendTargetStyle || done.Water != blendTargetWater) {
            done.Texture?.Dispose();
            return;
        }

        // 失敗（null）也交棒：同一張圖不重試，與同步載入時一樣。
        blendedTexture?.Dispose();
        blendedTexture = done.Texture;
        blendedPath = done.Path;
        blendedStyle = done.Style;
        blendedWater = done.Water;
        blendedUsesGameForeground = done.UseGameForeground;
    }

    private void LogBlendSummaryIfDue()
    {
        var elapsed = Stopwatch.GetElapsedTime(blendSummarySinceTimestamp);
        if (elapsed.TotalHours < 1) return;

        blendSummarySinceTimestamp = Stopwatch.GetTimestamp();
        var skipped = skippedBlendLoads;
        skippedBlendLoads = 0;
        var loads = Interlocked.Exchange(ref blendLoads, 0);
        var micros = Interlocked.Exchange(ref blendLoadMicroseconds, 0);
        var bytes = Interlocked.Exchange(ref blendLoadBytes, 0);
        LogNavTerrainCacheSummary(elapsed);
        if (skipped is 0 && loads is 0) return;

        Service.Log.Information($"[Mappy] 底圖混色（過去 {elapsed.TotalMinutes:F0} 分鐘）：背景解碼 {loads} 次、共 {micros / 1000.0:F0} ms、配置 {bytes / 1048576.0:F0} MB；開窗未滿 {BlendLoadMinVisibleMilliseconds:F0} ms 就關、略過解碼 {skipped} 次。");
    }

    // BgTexPath 為 null＝這張地圖只有前景（只有深色風格會送這種請求）。
    private sealed record BlendRequest(long Generation, string Path, MapStyle Style, bool Water, string? BgTexPath, string FgTexPath, int VisibleFrames, double VisibleMilliseconds);

    // UseGameForeground：深色轉換不了的只有前景地圖，改畫遊戲自己的前景貼圖（Texture 為 null）。
    private sealed record BlendResult(long Generation, string Path, MapStyle Style, bool Water, IDalamudTextureWrap? Texture, bool UseGameForeground);

    /// <summary>某張前景判出的水（Mask 為 null＝判過、沒有水）。同一個前景路徑判出的結果相同，地形那邊拿來省掉重解前景與重判。</summary>
    private sealed record ForegroundWater(string FgTexPath, MapWaterMask? Mask);

    /// <summary>
    /// 執行緒池上呼叫：只用呼叫端抄好的路徑字串，不碰 AgentMap 與 ImGui。
    /// 深色轉換不了（格式不符或擲例外）就退回官方畫法。water：這次深色轉換順便判出的水，沒判就是 null。
    /// </summary>
    private static IDalamudTextureWrap? LoadTexture(BlendRequest request, out bool useGameForeground, out string styleNote, out ForegroundWater? water)
    {
        useGameForeground = false;
        styleNote = string.Empty;
        water = null;

        // 交給 CreateFromRaw 的陣列在它回來前不歸還（它同步複製到 GPU）。
        using var scratch = MapScratch.Rent();
        if (request.Style is MapStyle.Dark) {
            var foreground = GetTexFile(request.FgTexPath);
            if (foreground is null) {
                Service.Log.Warning("Failed to load map textures");
                return null;
            }

            var dark = TryConvertDark(request.Path, foreground, request.BgTexPath is null, request.Water, scratch, out styleNote, out var mask);
            if (dark is not null) {
                if (request.Water) water = new ForegroundWater(request.FgTexPath, mask);
                return Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(MapTextureBlend.Size, MapTextureBlend.Size), dark);
            }

            if (request.BgTexPath is null) {
                useGameForeground = true;
                return null;
            }
        }

        if (request.BgTexPath is null) return null;

        var bgFile = GetTexFile(request.BgTexPath);
        var fgFile = GetTexFile(request.FgTexPath);

        if (bgFile is null || fgFile is null) {
            Service.Log.Warning("Failed to load map textures");
            return null;
        }

        // 遊戲內的地圖都是 2048 BC1：直接解成混好的 RGBA，省掉整張解碼的中間陣列（每次換圖約 130 MB → 16 MB）。
        if (MapTextureBlend.TryBlendBc1(bgFile, fgFile, scratch.Rgba)) {
            return Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(MapTextureBlend.Size, MapTextureBlend.Size), scratch.Rgba);
        }

        var backgroundBytes = bgFile.GetRgbaImageData();
        var foregroundBytes = fgFile.GetRgbaImageData();

        // Blend textures together
        Parallel.For(0, 2048 * 2048, i =>
        {
            var index = i * 4;

            // Blend, R, G, B, skip A.
            backgroundBytes[index + 0] = (byte)(backgroundBytes[index + 0] * foregroundBytes[index + 0] / 255);
            backgroundBytes[index + 1] = (byte)(backgroundBytes[index + 1] * foregroundBytes[index + 1] / 255);
            backgroundBytes[index + 2] = (byte)(backgroundBytes[index + 2] * foregroundBytes[index + 2] / 255);
        });

        return Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(2048, 2048), backgroundBytes);
    }

    private static byte[]? TryConvertDark(string path, TexFile foreground, bool foregroundOnly, bool water, MapScratch scratch, out string styleNote, out MapWaterMask? mask)
    {
        styleNote = "；深色轉換失敗，改用官方畫法";
        mask = null;
        byte[]? converted;
        DarkStyleInfo info;
        try {
            converted = MapDarkStyle.TryConvertBc1(foreground, foregroundOnly, water, scratch, out info, out mask);
        }
        catch (Exception exception) {
            LogDarkFallbackOnce(path, $"{exception.GetType().Name}: {exception.Message}");
            return null;
        }

        if (converted is null) {
            LogDarkFallbackOnce(path, $"前景不是 2048×2048 的 BC1（{foreground.Header.Format}、{foreground.Header.Width}×{foreground.Header.Height}）");
            return null;
        }

        styleNote = (info.LandDetected ? $"；深色：陸地約 {info.LandFraction:P1}" : "；深色：判不出陸地，整張改用灰階") + (info.WaterFraction > 0 ? $"、水約 {info.WaterFraction:P1}" : string.Empty);
        return converted;
    }

    private static void LogDarkFallbackOnce(string path, string reason)
    {
        if (Interlocked.Exchange(ref darkFallbackLogged, 1) != 0) return;
        Service.Log.Information($"[Mappy] 深色地圖：{path} 無法轉換（{reason}），這張改用官方畫法；之後再發生不重複記錄。");
    }

    private static TexFile? GetTexFile(string rawPath)
    {
        var path = Service.TextureSubstitutionProvider.GetSubstitutedPath(rawPath);

        if (Path.IsPathRooted(path)) {
            return Service.DataManager.GameData.GetFileFromDisk<TexFile>(path);
        }

        return Service.DataManager.GetFile<TexFile>(path);
    }

    private void DrawMapMarkers()
    {
        DrawRouteOverlayLines();
        DrawStaticMapMarkers();
        DrawMiniMapMarkers();
        DrawDynamicMarkers();
        DrawSocialMarkers();
        DrawGameObjects();
        DrawGroupMembers();
        DrawTemporaryMarkers();
        DrawGatheringMarkers();
        DrawFieldMarkers();
        DrawRouteOverlayPoints();
        DrawPlayer();
        DrawStaticTextMarkers();
        DrawFlag();
        DrawIpcMarkers();
    }
}