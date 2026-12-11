using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiLib.Classes;
using Mappy.Data;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace Mappy.MapRenderer;

public unsafe partial class MapRenderer
{
    private delegate void ImmediateContextProcessCommands(ImmediateContext* commands, RenderCommandBufferGroup* bufferGroup, uint a3);

    [Signature("E8 ?? ?? ?? ?? 48 8B 4B 30 FF 15 ?? ?? ?? ??", DetourName = nameof(OnImmediateContextProcessCommands), Fallibility = Fallibility.Fallible)]
    private readonly Hook<ImmediateContextProcessCommands>? immediateContextProcessCommandsHook = null;

    // 啟用前抄下 Original：detour 跑在 RenderThread，卸載時 hook 在另一條執行緒 Dispose 後再讀屬性會擲 ObjectDisposedException。
    // Reloaded 的 Dispose 只 Disable、跳板不釋放，抄下的委派之後仍可呼叫。
    private ImmediateContextProcessCommands? immediateContextProcessCommandsOriginal;

    // AddonAreaMap 與 AtkComponentMap 在本 pin 的 FFXIVClientStructs 裡**都沒有具名成員**
    // （兩者都是空結構，只有 Size：0x7E0 與 0x420），所以下面兩個位移只能寫數字。
    // 遊戲改版時這兩個位移要重驗。
    private const int MapComponentOffset = 0x430;
    private const int MaskTextureOffset = 0x270;

    // 迷霧合成寫死的尺寸：遮罩 128×128、底紋 2048×2048，每像素 4 位元組。
    private const int MaskSize = 128;
    private const int MaskRowBytes = MaskSize * 4;
    private const int MaskBytes = MaskRowBytes * MaskSize;
    private const int FogTextureBytes = 2048 * 2048 * 4;

    // 下界擋「假 null」（會被當成 NullReference 攔下來的低位址），上界擋 non-canonical 位址。
    // 解參考之前這兩個檢查是唯一擋得住 AccessViolation 的東西 —— try/catch 擋不到它。
    private const ulong MinimumPlausiblePointer = 0x1_0000;
    private const ulong MaximumUserSpacePointer = 0x0000_7FFF_FFFF_FFFF;

    // volatile：寫入端是繪製（框架）執行緒，讀取端是 ProcessCommands hook（遊戲的 RenderThread）。
    private volatile bool requestUpdatedMaskingTexture;

    // LoadFogTexture 是丟到執行緒集區上跑的（Task.Run），那裡不准解 AgentMap 這類原生指標。
    // 所以背景貼圖路徑「趁還在繪製（框架）執行緒上先抄成字串」，背景只拿這份純資料快照。
    // volatile：寫入端是繪製執行緒，讀取端是 ProcessCommands hook。
    private volatile string? pendingFogBgPath;

    // 與 pendingFogBgPath 同時由繪製執行緒寫：這一輪迷霧要合成哪一種風格。
    private volatile MapStyle pendingFogStyle;

    // 換風格時探索旗標沒變，要另外要求重算一次迷霧。只在繪製執行緒讀寫。
    private bool fogRefreshRequested;

    // 遮罩貼圖的來源。框架執行緒解析完 addon 指標鏈之後，對 ID3D11Texture2D 加一次 COM 參考
    // 才發佈出去 ⇒ hook 拿到的是「我們自己持有的資源」，不是「遊戲隨時可以回收的 addon 指標」。
    // 這樣即使 AreaMap 在發佈與消費之間被關掉，那顆貼圖也不會在我們手上被釋放。
    private FogMaskSource? fogMaskSource;

    // 解析失敗的原因，給 hook 那行 Information 用，免得「霧一直不更新」查不出是卡在哪一關。
    private volatile string? fogMaskUnavailableReason;

    // 背景工作建立、繪製執行緒每幀讀來畫：交棒走 Interlocked，換下來的舊 wrap 進佇列，
    // 由繪製執行緒釋放 —— 背景執行緒不可以釋放這一幀可能正在被畫的那一顆。
    private IDalamudTextureWrap? fogTexture;
    private readonly ConcurrentQueue<IDalamudTextureWrap> retiredFogTextures = new();

    // 慢的那一輪不准蓋掉快的那一輪：背景工作發佈結果之前先比世代。
    private long fogGeneration;

    // Stopwatch 不是執行緒安全的，而這個等待窗是「繪製執行緒開始、hook 判到期」。
    // 所以用單一 long 時間戳，兩端都只做原子讀寫。
    private long maskRequestTimestamp;

    private int lastKnownDiscoveryFlags;

    // 建構子在啟用 hook 之前指派：hook 每次呼叫都要交一個 Action 給 ExecuteSafe，沿用同一個才不會每次配置。
    private readonly Action updateMaskingTextureAction;

    private static int CurrentDiscoveryFlags => AtkStage.Instance()->GetNumberArrayData(NumberArrayType.AreaMap2)->IntArray[2];

    private void LoadFogHooks()
    {
        Service.Hooker.InitializeFromAttributes(this);
        if (immediateContextProcessCommandsHook is null) {
            Service.Log.Warning("[Mappy] 找不到繪圖指令處理函式（遊戲改版後特徵碼對不上），「顯示戰爭迷霧」的迷霧貼圖不會更新，其餘功能照常。");
            return;
        }

        immediateContextProcessCommandsOriginal = immediateContextProcessCommandsHook.Original;
        immediateContextProcessCommandsHook.Enable();
    }

    private void UnloadFogHooks()
    {
        immediateContextProcessCommandsHook?.Dispose();

        // hook 停掉之後才把還沒被消費的那份參考還掉。Interlocked 保證同一份快照只會被其中
        // 一邊取到，所以這裡與 hook 不會重複 Release。
        var leftover = Interlocked.Exchange(ref fogMaskSource, null);

        // 遊戲收攤的時候整個 D3D device 都在拆，這時候再去碰 COM 參考沒有好處；
        // 行程本來就要結束了，漏一個參考無害。
        if (leftover is not null && !Service.Framework.IsFrameworkUnloading) {
            ComRelease(leftover.D3D11Texture2D);
        }

        // 換世代讓還在跑的背景工作不要再發佈貼圖。視窗系統在這之前就已經拆掉，
        // 所以這一刻不會有人在畫這些貼圖。
        Interlocked.Increment(ref fogGeneration);

        if (!Service.Framework.IsFrameworkUnloading) {
            SwapFogTexture(null);
            DisposeRetiredFogTextures();
        }
    }

    // 🔴 這支跑在**遊戲自己的 "RenderThread" 上，不是 Dalamud 的框架執行緒**。
    //    ⇒ 所以這裡**一律不解 addon／AgentMap 指標**，只消費框架執行緒發佈的快照。
    //      CopyResource／MapSubresource 仍然留在命令處理點（進 Original 之前、
    //      RenderThread 獨佔 immediate context 的那一刻）。
    private void OnImmediateContextProcessCommands(ImmediateContext* commands, RenderCommandBufferGroup* bufferGroup, uint a3)
    {
        // 我們自己的工作即使整段失敗，原函式也一定要被叫下去，否則遊戲這一幀不會被畫出來。
        HookSafety.ExecuteSafe(updateMaskingTextureAction, Service.Log, "Exception during OnImmediateContextProcessCommands");

        immediateContextProcessCommandsOriginal!(commands, bufferGroup, a3);
    }

    private void UpdateMaskingTextureIfRequested()
    {
        // Delay by a certain number of frames because the game hasn't loaded the new texture yet.
        if (!requestUpdatedMaskingTexture) return;
        if (Stopwatch.GetElapsedTime(Volatile.Read(ref maskRequestTimestamp)).TotalMilliseconds <= 200) return;

        requestUpdatedMaskingTexture = false;

        // 原子取走：取到就由這裡負責 Release；沒取到就是已經被 UnloadFogHooks 收走了。
        var maskSource = Interlocked.Exchange(ref fogMaskSource, null);

        // 路徑一定要用繪製執行緒抄好的那一份，不可以在 Task.Run 裡面重新去讀 AgentMap。
        var pendingBgPath = pendingFogBgPath;
        var pendingStyle = pendingFogStyle;
        var generation = Volatile.Read(ref fogGeneration);

        try {
            if (maskSource is null) {
                Service.Log.Information($"[Mappy] 霧貼圖：主執行緒這一輪沒有交出可用的探索遮罩貼圖（{fogMaskUnavailableReason ?? "原因未記錄"}），這次略過更新。");
                return;
            }

            if (string.IsNullOrEmpty(pendingBgPath)) {
                Service.Log.Information("[Mappy] 霧貼圖：尚未從主執行緒取得地圖材質路徑，這次略過更新。");
                return;
            }

            var maskBytes = ReadMaskTextureBytes(maskSource.D3D11Texture2D, out var readFailure);

            if (maskBytes is null) {
                Service.Log.Information($"[Mappy] 霧貼圖：讀回探索遮罩貼圖失敗（{readFailure}），這次略過更新。");
                return;
            }

            // 遮罩位元組以參數交棒而不放欄位：欄位版本會被下一輪在背景讀到一半時設成 null。
            QueueLoadFogTexture(pendingBgPath, maskBytes, generation, pendingStyle);
        }
        finally {
            if (maskSource is not null) ComRelease(maskSource.D3D11Texture2D);
        }
    }

    // 閉包放在這裡而不是呼叫端：捕獲呼叫端區域變數的閉包會在方法一進來就配置，連「沒要更新」的每一次呼叫都付。
    private void QueueLoadFogTexture(string bgPath, byte[] maskBytes, long generation, MapStyle style)
        => Task.Run(() => LoadFogTexture(bgPath, maskBytes, generation, style));

    /// <summary>只在繪製執行緒呼叫：作廢目前的迷霧，下一次畫迷霧時照新風格重算。</summary>
    private void RequestFogRefresh()
    {
        Interlocked.Increment(ref fogGeneration);
        SwapFogTexture(null);
        fogRefreshRequested = true;
    }

    private void DrawFogOfWar()
    {
        // 換下來的貼圖只能在繪製執行緒上釋放，所以這一行要在所有提早 return 之前。
        DisposeRetiredFogTextures();

        if (!System.SystemConfig.ShowFogOfWar) return;
        if (CurrentDiscoveryFlags == AgentMap.Instance()->SelectedMapDiscoveryFlag) return;
        if (CurrentDiscoveryFlags == -1) return;

        var flagsChanged = lastKnownDiscoveryFlags != CurrentDiscoveryFlags || fogRefreshRequested;
        lastKnownDiscoveryFlags = CurrentDiscoveryFlags;
        fogRefreshRequested = false;

        // hook 不在就沒有人會清「要求更新」旗標：不設旗標、不走 addon 指標鏈，直接畫預設底紋。
        if (flagsChanged && immediateContextProcessCommandsHook is not null) {
            Service.Log.Debug("[Fog of War] Discovery Bits Changed, updating fog texture.");

            // 世代與時間戳都要在旗標之前發佈：hook 看到旗標為真時才保證讀得到本輪的值。
            Interlocked.Increment(ref fogGeneration);
            Volatile.Write(ref maskRequestTimestamp, Stopwatch.GetTimestamp());
            requestUpdatedMaskingTexture = true;
            SwapFogTexture(null);
        }

        // 這裡是繪製（框架）執行緒，讀 AgentMap 是合法的。等待期間每幀更新一次，
        // 讓 hook 真正送出背景工作時拿到的是最新一幀的路徑。
        if (requestUpdatedMaskingTexture) {
            var fogAgent = AgentMap.Instance();
            if (fogAgent is not null) {
                pendingFogBgPath = mapBgPathCache.Update(fogAgent->SelectedMapBgPath.AsSpan()).TexPath;
            }

            pendingFogStyle = System.SystemConfig.MapStyle;

            // addon 指標鏈只在這裡走 —— 這裡確定是框架執行緒。
            // 等待的那 200 毫秒內每幀重新發佈一次，hook 拿到的就是最新一幀的貼圖。
            PublishFogMaskSource();
        }

        var currentFogTexture = Volatile.Read(ref fogTexture);

        if (currentFogTexture is not null) {
            ImGui.SetCursorPos(DrawPosition);
            ImGui.Image(currentFogTexture.Handle, currentFogTexture.Size * Scale);
        }
        else if (System.SystemConfig.MapStyle is MapStyle.Dark) {
            // 與官方畫法的整張底紋相同的語意（迷霧還沒算好＝整張蓋住），只是改成底色。不建立 ImGui 項目。
            var min = ImGui.GetWindowPos() + DrawPosition;
            ImGui.GetWindowDrawList().AddRectFilled(min, min + new global::System.Numerics.Vector2(MapTextureBlend.Size * Scale), ImGui.GetColorU32(MapDarkPalette.BackgroundColor));
        }
        else {
            var defaultBackgroundTexture = Service.TextureProvider.GetFromGame(mapBgPathCache.Update(AgentMap.Instance()->SelectedMapBgPath.AsSpan()).TexPath).GetWrapOrEmpty();

            ImGui.SetCursorPos(DrawPosition);
            ImGui.Image(defaultBackgroundTexture.Handle, defaultBackgroundTexture.Size * Scale);
        }
    }

    // 執行緒集區上跑、沒人觀察的 Task：例外在這裡接住記一行，不留給 Dalamud 在記憶體回收時才補記。
    private void LoadFogTexture(string vanillaBgPath, byte[] maskBytes, long generation, MapStyle style)
    {
        try {
            LoadFogTextureCore(vanillaBgPath, maskBytes, generation, style);
        }
        catch (Exception exception) {
            Service.Log.Information(exception, "[Mappy] 霧貼圖：合成迷霧貼圖失敗，這次不更新。");
        }
    }

    private void LoadFogTextureCore(string vanillaBgPath, byte[] maskBytes, long generation, MapStyle style)
    {
        // 卸載期不要再碰 Dalamud 的貼圖服務。這支整支都在執行緒集區上跑，
        // 路徑與遮罩位元組都是呼叫端交棒的快照，所以這裡不再有任何原生指標可解。
        if (Service.Framework.IsFrameworkUnloading) return;

        byte[] backgroundBytes;
        if (style is MapStyle.Dark) {
            // 深色：迷霧本身就是底色，看過的地方透明＝沒探索過的地方是黑的。不讀底紋檔。
            backgroundBytes = GC.AllocateUninitializedArray<byte>(FogTextureBytes);
            MemoryMarshal.Cast<byte, uint>(backgroundBytes.AsSpan()).Fill(MapDarkPalette.Background * 0x010101u);
        }
        else {
            var bgFile = GetTexFile(vanillaBgPath);

            if (bgFile is null) {
                Service.Log.Warning("Failed to load map textures");
                return;
            }

            // Load non-transparent background texture
            backgroundBytes = bgFile.GetRgbaImageData();
        }

        // 底紋可能被材質模組換成別的尺寸，下面的迴圈寫死 2048×2048。
        if (backgroundBytes.Length != FogTextureBytes) {
            Service.Log.Information($"[Mappy] 霧貼圖：地圖底紋解出來是 {backgroundBytes.Length} 位元組，不是 2048×2048 的 {FogTextureBytes}，這次不更新。");
            return;
        }

        if (maskBytes.Length != MaskBytes) {
            Service.Log.Information($"[Mappy] 霧貼圖：探索遮罩是 {maskBytes.Length} 位元組，不是 128×128 的 {MaskBytes}，這次不更新。");
            return;
        }

        var timer = Stopwatch.StartNew();

        // Make background texture fully invisible
        for (var index = 0; index < 2048 * 2048; index++) {
            backgroundBytes[index * 4 + 3] = 0;
        }

        // Make non-transparent any section that the player has not-already explored
        for (var x = 0; x < 128; x++)
        for (var y = 0; y < 128; y++) {
            var pixelIndex = (x + y * 128) * 4;
            var targetPixel = (x + 2048 * y) * 4;

            var redAmount = maskBytes[pixelIndex + 0] / 255.0f;
            var greenAmount = maskBytes[pixelIndex + 1] / 255.0f;
            var blueAmount = maskBytes[pixelIndex + 2] / 255.0f;

            var maxAlpha = Math.Max(redAmount, Math.Max(greenAmount, blueAmount));
            var alphaSum = (byte)(maxAlpha * 255);

            if (alphaSum is not 0) {
                const int scaleFactor = 16;
                foreach (var xScalar in Enumerable.Range(0, scaleFactor))
                foreach (var yScalar in Enumerable.Range(0, scaleFactor)) {
                    var scalingPixelTarget = targetPixel * scaleFactor + xScalar * 4 + yScalar * 2048 * 4;
                    backgroundBytes[scalingPixelTarget + 3] = alphaSum;
                }
            }
        }

        Service.Log.Debug($"Fog of War Calculated in {timer.ElapsedMilliseconds} ms");

        if (Volatile.Read(ref fogGeneration) != generation) return;

        SwapFogTexture(Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(2048, 2048), backgroundBytes));

        // 位元組陣列也以參數交棒：模糊那一輪就地改寫它，所以持有者必須只有一個。
        Task.Run(() => CleanupFogTexture(backgroundBytes, generation));
    }

    /// <summary>
    /// 在框架（繪製）執行緒上把探索遮罩貼圖解析好，加一次 COM 參考之後發佈給 ProcessCommands hook。
    /// </summary>
    private void PublishFogMaskSource()
    {
        var resolved = ResolveFogMaskSource();

        var previous = Interlocked.Exchange(ref fogMaskSource, resolved);
        if (previous is not null) ComRelease(previous.D3D11Texture2D);
    }

    /// <summary>
    /// 走 AreaMap -&gt; AtkComponentMap -&gt; Texture -&gt; ID3D11Texture2D 這條鏈，每一步都先驗證再解參考。
    /// 任何一關不過就整輪放棄（fail-closed），並把原因記下來給 hook 那行 log 用。
    /// </summary>
    private FogMaskSource? ResolveFogMaskSource()
    {
        var addon = Service.GameGui.GetAddonByName<AddonAreaMap>("AreaMap");
        if (addon is null) return FogMaskUnavailable("AreaMap 沒有開著");

        // ULD 還在載的時候下面那些欄位還沒被填好，+0x430 拿到的不保證是有效指標。
        if (addon->UldManager.LoadedState is not AtkLoadState.Loaded) return FogMaskUnavailable($"AreaMap 的 UldManager 還沒載完（LoadedState={addon->UldManager.LoadedState}）");
        if (addon->UldManager.NodeListCount is 0) return FogMaskUnavailable("AreaMap 的節點列表是空的");

        var componentAddress = *(nint*)((byte*)addon + MapComponentOffset);
        if (!IsPlausiblePointer(componentAddress)) return FogMaskUnavailable("地圖元件指標不像有效位址");

        var mapComponent = (AtkComponentMap*)componentAddress;

        // 型別檢查：照遊戲自己那支取元件函式的判準再走一次，擋掉
        // 「這一格其實掛著別的元件樣板」那整類問題 —— 那是位移對不上時最常見的失敗形狀。
        var ownerNode = mapComponent->OwnerNode;
        if (ownerNode is null) return FogMaskUnavailable("地圖元件沒有 OwnerNode");
        if ((nint)ownerNode->Component != componentAddress) return FogMaskUnavailable("地圖元件與 OwnerNode 對不起來");
        if (mapComponent->UldManager.LoadedState is not AtkLoadState.Loaded) return FogMaskUnavailable($"地圖元件的 UldManager 還沒載完（LoadedState={mapComponent->UldManager.LoadedState}）");

        var objectInfo = (AtkUldComponentInfo*)mapComponent->UldManager.Objects;
        if (objectInfo is null) return FogMaskUnavailable("地圖元件沒有 ULD 物件資訊");
        if (objectInfo->ComponentType is not ComponentType.Map) return FogMaskUnavailable($"+0x430 掛的不是地圖元件（ComponentType={objectInfo->ComponentType}）");

        var textureAddress = *(nint*)((byte*)mapComponent + MaskTextureOffset);
        if (!IsPlausiblePointer(textureAddress)) return FogMaskUnavailable("遮罩貼圖指標不像有效位址（地圖元件可能還沒建好貼圖）");

        var maskTexture = (Texture*)textureAddress;
        var d3D11Texture2D = (nint)maskTexture->D3D11Texture2D;
        if (!IsPlausiblePointer(d3D11Texture2D)) return FogMaskUnavailable("遮罩貼圖還沒有對應的 ID3D11Texture2D");

        // 加一次參考之後這顆貼圖就不會在我們手上被釋放，hook 那邊可以放心用。
        ComAddRef(d3D11Texture2D);
        fogMaskUnavailableReason = null;

        return new FogMaskSource(d3D11Texture2D);
    }

    private FogMaskSource? FogMaskUnavailable(string reason)
    {
        fogMaskUnavailableReason = reason;
        return null;
    }

    /// <summary>
    /// 下界擋假 null、上界擋 non-canonical 位址。這是解參考之前唯一擋得住 AccessViolation 的檢查
    /// —— AccessViolationException 在 .NET Core 是 corrupted-state exception，try/catch 攔不到。
    /// </summary>
    private static bool IsPlausiblePointer(nint value)
        => (ulong)value >= MinimumPlausiblePointer && (ulong)value <= MaximumUserSpacePointer;

    /// <summary>
    /// 把遊戲的遮罩貼圖複製到一張 staging 貼圖再讀回 CPU。呼叫點刻意留在 ProcessCommands 的
    /// detour 裡（進 Original 之前），那一刻 RenderThread 獨佔 immediate context。
    /// </summary>
    private static byte[]? ReadMaskTextureBytes(nint d3D11Texture2D, out string? failureReason)
    {
        failureReason = null;

        var deviceHandle = Service.PluginInterface.UiBuilder.DeviceHandle;
        if (deviceHandle == nint.Zero) {
            failureReason = "還沒有 D3D 裝置";
            return null;
        }

        var device = CppObject.FromPointer<Device>(deviceHandle);
        var texture = CppObject.FromPointer<Texture2D>(d3D11Texture2D);

        var sourceDescription = texture.Description;
        if (sourceDescription.Width != MaskSize || sourceDescription.Height != MaskSize || !IsFourBytesPerPixel(sourceDescription.Format)) {
            failureReason = $"遮罩貼圖是 {sourceDescription.Width}×{sourceDescription.Height}、{sourceDescription.Format}，不是預期的 128×128、每像素 4 位元組";
            return null;
        }

        var desc = new Texture2DDescription
        {
            ArraySize = 1,
            BindFlags = BindFlags.None,
            CpuAccessFlags = CpuAccessFlags.Read,
            Format = sourceDescription.Format,
            Height = sourceDescription.Height,
            Width = sourceDescription.Width,
            MipLevels = 1,
            OptionFlags = sourceDescription.OptionFlags,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging
        };

        using var stagingTexture = new Texture2D(device, desc);
        var context = device.ImmediateContext;

        context.CopyResource(texture, stagingTexture);
        var mapped = context.MapSubresource(stagingTexture, 0, MapMode.Read, MapFlags.None);

        try {
            // 驅動可以把每列補齊到更寬：照 RowPitch 逐列抄成緊密排列，合成迴圈才能用 (x + y * 128) * 4 定位。
            if (mapped.RowPitch < MaskRowBytes) {
                failureReason = $"讀回的列距 {mapped.RowPitch} 小於 {MaskRowBytes}";
                return null;
            }

            var result = new byte[MaskBytes];
            var source = (byte*)mapped.DataPointer;
            for (var row = 0; row < MaskSize; row++) {
                new ReadOnlySpan<byte>(source + (long)row * mapped.RowPitch, MaskRowBytes).CopyTo(result.AsSpan(row * MaskRowBytes));
            }

            return result;
        }
        finally {
            // 少了這一步，staging 貼圖會在還被 map 著的狀態下被釋放。
            context.UnmapSubresource(stagingTexture, 0);
        }
    }

    private static bool IsFourBytesPerPixel(Format format)
        => format is Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb or Format.R8G8B8A8_Typeless
            or Format.B8G8R8A8_UNorm or Format.B8G8R8A8_UNorm_SRgb or Format.B8G8R8A8_Typeless
            or Format.B8G8R8X8_UNorm or Format.B8G8R8X8_UNorm_SRgb or Format.B8G8R8X8_Typeless;

    // IUnknown 的 vtable 前三格固定是 QueryInterface／AddRef／Release。這裡直接走 vtable 而不用
    // Marshal.AddRef／Marshal.Release，是為了不依賴執行期的內建 COM 互通開關。
    private static void ComAddRef(nint pUnknown)
    {
        var vtable = *(nint**)pUnknown;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtable[1])(pUnknown);
    }

    private static void ComRelease(nint pUnknown)
    {
        var vtable = *(nint**)pUnknown;
        ((delegate* unmanaged[Stdcall]<nint, uint>)vtable[2])(pUnknown);
    }

    /// <summary>
    /// 已經加過一次 COM 參考的遮罩貼圖。持有者負責在用完之後 <see cref="ComRelease"/> 一次。
    /// </summary>
    private sealed class FogMaskSource(nint d3D11Texture2D)
    {
        public nint D3D11Texture2D { get; } = d3D11Texture2D;
    }

    /// <summary>
    /// 交棒 fogTexture。舊的那顆只推進佇列、不在這裡釋放 —— 呼叫端可能是背景執行緒。
    /// </summary>
    private void SwapFogTexture(IDalamudTextureWrap? next)
    {
        var previous = Interlocked.Exchange(ref fogTexture, next);
        if (previous is not null) retiredFogTextures.Enqueue(previous);
    }

    /// <summary>
    /// 只能從繪製執行緒呼叫：排在這裡的貼圖最後一次被畫是在前一幀，那一幀已經送出去了。
    /// </summary>
    private void DisposeRetiredFogTextures()
    {
        while (retiredFogTextures.TryDequeue(out var retired)) {
            retired.Dispose();
        }
    }

    private void CleanupFogTexture(byte[] fogBytes, long generation)
    {
        try {
            CleanupFogTextureCore(fogBytes, generation);
        }
        catch (Exception exception) {
            Service.Log.Information(exception, "[Mappy] 霧貼圖：模糊迷霧邊緣失敗，維持未模糊的版本。");
        }
    }

    private void CleanupFogTextureCore(byte[] fogBytes, long generation)
    {
        if (Service.Framework.IsFrameworkUnloading) return;

        var timer = Stopwatch.StartNew();

        // Because we had to scale a 128x128 texture mapping onto a 2048x2048, it'll look very blurry, lets blend the alpha channel
        const int blurRadius = 8;

        for (var x = 0; x < 2048; x++)
        for (var y = 0; y < 2048; y++) {
            var pixelIndex = (x + y * 2048) * 4;

            var alphaAverage = 0.0f;
            var numAveraged = 0;

            if (fogBytes[pixelIndex + 3] == 255) continue;

            for (var xBlur = -blurRadius; xBlur < -blurRadius + blurRadius * 2; ++xBlur) {
                var currentX = x + xBlur;
                if (currentX is < 0 or >= 2048) continue;
                var currentPixelIndex = (currentX + y * 2048) * 4;

                alphaAverage += fogBytes[currentPixelIndex + 3];
                numAveraged++;
            }

            for (var yBlur = -blurRadius; yBlur < -blurRadius + blurRadius * 2; ++yBlur) {
                var currentY = y + yBlur;

                if (currentY is < 0 or >= 2048) continue;
                var currentPixelIndex = (x + currentY * 2048) * 4;

                alphaAverage += fogBytes[currentPixelIndex + 3];
                numAveraged++;
            }

            var newAlpha = (byte)(alphaAverage / numAveraged);
            fogBytes[pixelIndex + 3] = newAlpha;
        }

        Service.Log.Debug($"Texture Cleanup completed in {timer.ElapsedMilliseconds} ms");

        if (Volatile.Read(ref fogGeneration) != generation) return;

        SwapFogTexture(Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(2048, 2048), fogBytes));
    }
}