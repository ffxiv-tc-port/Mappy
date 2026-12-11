using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using KamiLib.Classes;
using KamiLib.CommandManager;
using KamiLib.Extensions;
using KamiLib.Window;
using Mappy.Classes;
using Mappy.Controllers;
using Mappy.Data;

namespace Mappy.Windows;

public class ConfigurationWindow : Window
{
    private readonly TabBar tabBar = new("mappy_tab_bar", [
        new IconConfigurationTab(),
        new MapFunctionsTab(),
        new StyleOptionsTab(),
        new PlayerOptionsTab(),
        new IpcMarkerTab(),
        new RouteOverlayTab(),
    ]);

    private static readonly Vector2 DesignMinSize = new(500.0f, 580.0f);

    public ConfigurationWindow() : base("Mappy－設定", DesignMinSize)
    {
        System.CommandManager.RegisterCommand(new CommandHandler
        {
            Delegate = _ => System.ConfigWindow.Toggle(), ActivationPath = "/",
        });
    }

    public override void PreDraw()
    {
        base.PreDraw();
        SizeConstraints = UiScale.MinWindowSize(DesignMinSize);
    }

    protected override void DrawContents() => tabBar.Draw();
}

public class MapFunctionsTab : ITabItem
{
    // 與 Enum.GetValues(typeof(CenterTarget)) 同序；描述仍每幀走 GetDescription（翻譯可在執行期切換）。
    private static readonly CenterTarget[] CenterTargets = Enum.GetValues<CenterTarget>();
    private static readonly ChromeStyle[] ChromeStyles = Enum.GetValues<ChromeStyle>();
    private static readonly FollowReturnTrigger[] FollowReturnTriggers = Enum.GetValues<FollowReturnTrigger>();

    public string Name => "地圖功能";

    public bool Disabled => false;

    public void Draw()
    {
        var configChanged = false;

        if (ImGui.CollapsingHeader("縮放選項###mappy-map-zoom")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("使用線性縮放", ref System.SystemConfig.UseLinearZoom);
                configChanged |= ImGui.Checkbox("圖示隨縮放比例調整", ref System.SystemConfig.ScaleWithZoom);
                configChanged |= ImGui.Checkbox("文字標籤隨縮放比例調整", ref System.SystemConfig.ScaleTextWithZoom);

                UiScale.Dummy(5.0f);

                configChanged |= ImGuiTweaks.Checkbox("自動縮放", ref System.SystemConfig.AutoZoom, "依地圖大小自動設定合適的縮放比例。");
                configChanged |= ImGui.SliderFloat("自動縮放比例", ref System.SystemConfig.AutoZoomScaleFactor, 0.20f, 1.00f);

                UiScale.Dummy(5.0f);

                configChanged |= ImGui.SliderFloat("縮放速度", ref System.SystemConfig.ZoomSpeed, 0.001f, 0.500f);
                configChanged |= ImGui.SliderFloat("圖示比例", ref System.SystemConfig.IconScale, 0.10f, 3.0f);
            }
        }

        if (ImGui.CollapsingHeader("開啟地圖時###mappy-map-open")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("開啟時跟隨玩家", ref System.SystemConfig.FollowOnOpen);

                UiScale.Dummy(5.0f);

                DrawCenterModeRadio();
            }
        }

        if (ImGui.CollapsingHeader("拖曳地圖###mappy-map-drag")) {
            using (ImRaii.PushIndent()) {
                configChanged |= DrawFollowReturnOptions();
            }
        }

        if (ImGui.CollapsingHeader("連結行為###mappy-map-link")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("以地圖旗標為中心", ref System.SystemConfig.CenterOnFlag);
                configChanged |= ImGui.Checkbox("以採集區域為中心", ref System.SystemConfig.CenterOnGathering);
                configChanged |= ImGui.Checkbox("以任務為中心", ref System.SystemConfig.CenterOnQuest);
            }
        }

        if (ImGui.CollapsingHeader("其他選項###mappy-map-misc")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("顯示其他工具提示", ref System.SystemConfig.ShowMiscTooltips);
                configChanged |= ImGui.Checkbox("置中後鎖定地圖", ref System.SystemConfig.LockCenterOnMap);
                configChanged |= ImGui.Checkbox("顯示其他玩家", ref System.SystemConfig.ShowPlayers);
                configChanged |= ImGui.Checkbox("地圖出現時不取得焦點", ref System.SystemConfig.NoFocusOnAppear);

                UiScale.Dummy(5.0f);

                configChanged |= ImGui.Checkbox("顯示文字標籤", ref System.SystemConfig.ShowTextLabels);
                configChanged |= ImGui.DragFloat("大型標籤比例", ref System.SystemConfig.LargeAreaTextScale, 0.01f, 1.0f, 4.0f);
                configChanged |= ImGui.DragFloat("小型標籤比例", ref System.SystemConfig.SmallAreaTextScale, 0.01f, 0.5f, 3.0f);

                UiScale.Dummy(5.0f);

                configChanged |= ImGui.Checkbox("顯示戰爭迷霧", ref System.SystemConfig.ShowFogOfWar);

                UiScale.Dummy(5.0f);

                configChanged |= ImGuiTweaks.Checkbox("顯示小地圖標記", ref System.SystemConfig.ShowMiniMapMarkers,
                    "遊戲另外有一份只給小地圖用的標記，其他插件（例如 EurekaHelper）也會往裡面寫。\n" +
                    "開啟後這些標記也會畫到大地圖上，與大地圖既有標記重覆的會自動去除。");

                UiScale.Dummy(5.0f);

                configChanged |= ImGuiTweaks.Checkbox("地圖右鍵「移動到這裡」", ref System.SystemConfig.EnableTravelToHere,
                    "在地圖上按右鍵時多出「移動到這裡」與「停止移動」兩個項目。\n" +
                    "跨區時會自動傳送到最近的乙太之光，再由 vnavmesh 走過去。\n" +
                    "需要 Lifestream 與 vnavmesh 兩個插件；缺哪個會在選單上直接寫出來。");

                using (ImRaii.Disabled(!System.SystemConfig.EnableTravelToHere)) {
                    using (ImRaii.PushIndent()) {
                        configChanged |= MappyGuiTweaks.Checkbox("移動時使用飛行坐騎", ref System.SystemConfig.TravelUseFlying,
                            "允許 Lifestream 上坐騎飛過去。\n" +
                            "不能飛的區域（或風脈泉還沒集滿）會自動改成用走的。");
                    }
                }

                UiScale.Dummy(5.0f);

                configChanged |= ImGui.Checkbox("偵錯模式", ref System.SystemConfig.DebugMode);
            }
        }

        if (ImGui.CollapsingHeader("工具提示###mappy-map-tooltip")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.DragFloat("字體大小##tooltip", ref System.SystemConfig.TooltipTextScale, 0.01f, 0.50f, 3.00f);
                configChanged |= ImGui.DragFloat("不透明度##tooltip", ref System.SystemConfig.TooltipOpacity, 0.01f, 0.05f, 1.00f);

                UiScale.Dummy(5.0f);
                configChanged |= ImGuiTweaks.Checkbox("跟隨地圖淡化", ref System.SystemConfig.TooltipFollowsMapFade,
                    "工具提示畫在地圖視窗裡面，地圖淡化時它也會跟著一起變淡。\n" +
                    "關閉這個選項之後，工具提示只依照上面的「不透明度」顯示，不受地圖淡化影響。");

                UiScale.Dummy(5.0f);
                configChanged |= ImGuiTweaks.ColorEditWithDefault("說明文字顏色", ref System.SystemConfig.TooltipSecondaryTextColor, KnownColor.LightGray.Vector());
                ImGuiComponents.HelpMarker("滑鼠移到地圖標記上時，提示框第一行名稱以下的文字（例如 F.A.T.E. 的剩餘時間與進度）。");
            }
        }

        if (ImGui.CollapsingHeader("工具列###mappy-map-toolbar")) {
            using (ImRaii.PushIndent()) {
                configChanged |= DrawChromeStyleRadio();

                UiScale.Dummy(5.0f);
                configChanged |= ImGui.Checkbox("永遠顯示", ref System.SystemConfig.AlwaysShowToolbar);
                configChanged |= ImGui.Checkbox("滑鼠指向時顯示", ref System.SystemConfig.ShowToolbarOnHover);

                UiScale.Dummy(5.0f);
                configChanged |= ClassicOnlyDragFloat("不透明度##toolbar", ref System.SystemConfig.ToolbarFade);
            }
        }

        if (ImGui.CollapsingHeader("座標###mappy-map-coords")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("顯示座標列", ref System.SystemConfig.ShowCoordinateBar);

                UiScale.Dummy(5.0f);
                configChanged |= ImGuiTweaks.ColorEditWithDefault("文字顏色", ref System.SystemConfig.CoordinateTextColor, KnownColor.White.Vector());

                UiScale.Dummy(5.0f);
                configChanged |= ClassicOnlyDragFloat("不透明度##coordinatebar", ref System.SystemConfig.CoordinateBarFade);
            }
        }

        if (configChanged) {
            SystemConfig.Save();
        }
    }

    private static bool DrawFollowReturnOptions()
    {
        var changed = MappyGuiTweaks.Checkbox("拖曳後自動回到跟隨", ref System.SystemConfig.FollowReturnAfterDrag,
            "跟隨玩家開著時拖曳地圖，只是暫時離開跟隨；下面的條件滿足後，地圖會平滑移回角色。\n" +
            "暫離時按工具列的「跟隨」或「以玩家為中心」會立刻回去；按「以地圖為中心」、用搜尋跳到別處才會真的關掉跟隨。\n" +
            "關閉＝原本的行為：一拖曳就關掉跟隨。");

        using (ImRaii.Disabled(!System.SystemConfig.FollowReturnAfterDrag)) {
            using (ImRaii.PushIndent()) {
                foreach (var trigger in FollowReturnTriggers) {
                    if (trigger != FollowReturnTriggers[0]) ImGui.SameLine();

                    if (ImGui.RadioButton($"{trigger.GetDescription()}##followReturn", System.SystemConfig.FollowReturnTrigger == trigger)) {
                        System.SystemConfig.FollowReturnTrigger = trigger;
                        changed = true;
                    }
                }

                if (System.SystemConfig.FollowReturnTrigger is FollowReturnTrigger.Idle) {
                    changed |= ImGui.DragFloat("閒置秒數##followReturn", ref System.SystemConfig.FollowReturnIdleSeconds, 0.1f, 1.0f, 60.0f, "%.1f 秒");
                }
            }
        }

        return changed;
    }

    private static bool DrawChromeStyleRadio()
    {
        var changed = false;

        foreach (var style in ChromeStyles) {
            if (style != ChromeStyles[0]) ImGui.SameLine();

            if (ImGui.RadioButton($"{style.GetDescription()}##chromeStyle", System.SystemConfig.ChromeStyle == style)) {
                System.SystemConfig.ChromeStyle = style;
                changed = true;
            }
        }

        ImGui.SameLine();
        ImGui.TextUnformatted("樣式（工具列與座標）");
        if (ImGui.IsItemHovered()) {
            ImGui.SetTooltip("卡片：頂部置中的圓角工具列，滑鼠離開地圖一秒後淡出；座標改成底部小卡，點角色座標可以複製。\n" +
                             "經典：原本的整寬工具列帶與座標帶。");
        }

        return changed;
    }

    // 卡片樣式的底色固定，這兩個不透明度只管經典樣式；停用時說明在 EndDisabled 之後畫，保持全亮。
    private static bool ClassicOnlyDragFloat(string label, ref float value)
    {
        var card = System.SystemConfig.ChromeStyle is ChromeStyle.Card;
        bool changed;

        using (ImRaii.Disabled(card)) {
            changed = ImGui.DragFloat(label, ref value, 0.01f, 0.0f, 1.0f);
        }

        if (card && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) {
            ImGui.SetTooltip("只影響經典樣式；卡片樣式的底色是固定的。");
        }

        return changed;
    }

    private void DrawCenterModeRadio()
    {
        var enumObject = System.SystemConfig.CenterOnOpen;
        var firstLine = true;

        foreach (var enumValue in CenterTargets) {
            if (!firstLine) ImGui.SameLine();

            if (ImGui.RadioButton(enumValue.GetDescription(), enumValue == enumObject)) {
                System.SystemConfig.CenterOnOpen = enumValue;
                SystemConfig.Save();
            }

            firstLine = false;
        }

        ImGui.SameLine();
        ImGui.Text("\t\t開啟時置中於");
    }
}

public class StyleOptionsTab : ITabItem
{
    // 與 Enum.GetValues(typeof(FadeMode)) 同序；按鈕 ID 沿用列舉名稱。
    private static readonly FadeMode[] FadeModes = Enum.GetValues<FadeMode>();
    private static readonly string[] FadeModeIds = Array.ConvertAll(FadeModes, mode => mode.ToString());

    // 深色排前面（預設值）。
    private static readonly MapStyle[] MapStyles = [MapStyle.Dark, MapStyle.Official];

    private const string MapStyleHelp =
        "深色：底圖轉成黑灰（配色同 BMR 深層迷宮雷達），沒探索過的地方是黑的、看過才亮；其他插件放上來的路線與標記會自動提亮，其他玩家的色點也會加深。\n" +
        "陸地是從遊戲地圖的懸崖陰影自動判斷的，少數地圖可能判不準；印在圖上的地名、箭頭會淡淡留著。\n" +
        "海、湖、河畫成藍灰：遊戲地圖畫成綠色的水面會自動辨識，水裡較亮的是淺水與海底高處；少數地圖會把淡綠的草地也當成水。不想要可以關掉下面的「把海、湖、河畫成藍灰」。\n" +
        "官方：與遊戲地圖相同的羊皮紙畫法。\n" +
        "切換後底圖會重新產生一次。";

    private const string NavTerrainHelp =
        "開著時，深色風格下目前所在的地圖改畫 vnavmesh 導航網格算出來的地形：灰色是走得到的地方、亮線是牆，和 BMR 雷達同一種畫法。\n" +
        "水裡走得到（或游得到）的地方是較亮的藍灰，走不到的水面是較暗的藍灰。\n" +
        "只畫從你站的位置走得到的範圍；走到還沒畫出來的地方（例如另一塊不相連的區域）會自動補上。\n" +
        "沒有 vnavmesh、網格還沒建好、看的不是目前所在的地圖時，改用上面轉換過的遊戲底圖，地圖左下角會寫原因。\n" +
        "建好的地形存在本插件設定目錄的 navterrain 資料夾（每張地圖約數十到數百 KB），換遊戲版本時自動清掉舊的。";

    private const string NavTerrainRebuildHelp =
        "清掉目前所在地圖已累積的地形與快取，下一次開地圖時從你站的位置重新建。地形缺一大塊或位置不對時用。";

    private const string WaterHelp =
        "開著時，深色風格把海、湖、河畫成藍灰：遊戲地圖畫成綠色的水面會自動辨識，水裡較亮的是淺水與海底高處。\n" +
        "只畫在能游泳的開放區域（主城、野外、住宅區、無名島）；迷宮挑戰、討伐戰、大型任務、深層迷宮等副本內容一律不畫。\n" +
        "關掉時完全不畫水，和加入這個功能之前一樣。";

    public string Name => "外觀";

    public bool Disabled => false;

    public void Draw()
    {
        var configChanged = false;

        if (ImGui.CollapsingHeader("地圖風格###mappy-style-map")) {
            using (ImRaii.PushIndent()) {
                configChanged |= DrawMapStyleRadio();

                using (ImRaii.Disabled(System.SystemConfig.MapStyle is not MapStyle.Dark)) {
                    configChanged |= MappyGuiTweaks.Checkbox("把海、湖、河畫成藍灰", ref System.SystemConfig.DarkStyleWater, WaterHelp);
                    configChanged |= MappyGuiTweaks.Checkbox("地形：用 vnavmesh 導航網格（只用於目前所在的地圖）", ref System.SystemConfig.UseNavmeshTerrain, NavTerrainHelp);

                    if (ImGui.Button("重建地形")) System.MapRenderer.RebuildNavTerrain();
                    MappyGuiTweaks.HelpMarker(NavTerrainRebuildHelp);
                }
            }
        }

        if (ImGui.CollapsingHeader("視窗選項###mappy-style-window")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("保持開啟", ref System.SystemConfig.KeepOpen);
                configChanged |= ImGui.Checkbox("鎖定視窗位置", ref System.SystemConfig.LockWindow);
                configChanged |= ImGui.Checkbox("隱藏視窗邊框", ref System.SystemConfig.HideWindowFrame);
                configChanged |= ImGui.Checkbox("隱藏視窗背景", ref System.SystemConfig.HideWindowBackground);
                configChanged |= ImGui.Checkbox("允許按住 Shift 拖曳視窗邊框", ref System.SystemConfig.EnableShiftDragMove);
            }
        }

        if (ImGui.CollapsingHeader("視窗隱藏條件###mappy-style-hide")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("隨遊戲介面隱藏", ref System.SystemConfig.HideWithGameGui);
                configChanged |= ImGui.Checkbox("切換區域時隱藏", ref System.SystemConfig.HideBetweenAreas);
                configChanged |= ImGui.Checkbox("戰鬥中隱藏", ref System.SystemConfig.HideInCombat);

                UiScale.Dummy(5.0f);

                if (ImGuiTweaks.Checkbox("PvP 中允許開啟地圖", ref System.SystemConfig.AllowInPvP,
                        "原版行為是在 PvP 區域（紛爭前線、機工樂園、水晶衝突等）強制關閉 Mappy，改用遊戲原生地圖。\n" +
                        "開啟本選項後 Mappy 在 PvP 中照常運作。\n" +
                        "副本／任務中本來就沒有限制，不受此選項影響。")) {
                    configChanged = true;
                    System.IntegrationsController.ApplyPvPPolicy();
                }
            }
        }

        if (ImGui.CollapsingHeader("視窗標題###mappy-style-title")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("顯示地區文字", ref System.SystemConfig.ShowRegionLabel);
                configChanged |= ImGui.Checkbox("顯示地圖文字", ref System.SystemConfig.ShowMapLabel);
                configChanged |= ImGui.Checkbox("顯示區域文字", ref System.SystemConfig.ShowAreaLabel);
                configChanged |= ImGui.Checkbox("顯示子區域文字", ref System.SystemConfig.ShowSubAreaLabel);

                UiScale.Dummy(5.0f);
                configChanged |= ImGuiTweaks.Checkbox("隱藏邊框時在左上角顯示地點卡", ref System.SystemConfig.ShowLocationCard,
                    "「隱藏視窗邊框」開著時沒有標題列，地點完全看不到；這張小卡補上（顯示哪幾層照上面四個勾選）。\n" +
                    "有邊框時標題列已經寫了，不畫。");
            }
        }

        if (ImGui.CollapsingHeader("視窗位置###mappy-style-position")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.DragFloat2("視窗座標", ref System.SystemConfig.WindowPosition);
                configChanged |= ImGui.DragFloat2("視窗大小", ref System.SystemConfig.WindowSize);
            }
        }

        if (ImGui.CollapsingHeader("淡化選項###mappy-style-fade")) {
            using (ImRaii.PushIndent()) {
                using (var columns = ImRaii.Table("fade_options_toggles", 2)) {
                    if (!columns) return;

                    var value = System.SystemConfig.FadeMode;
                    ImGui.TableNextColumn();

                    for (var index = 0; index < FadeModes.Length; index++) {
                        var enumValue = FadeModes[index];
                        var isFlagSet = value.HasFlag(enumValue);
                        if (ImGuiComponents.ToggleButton(FadeModeIds[index], ref isFlagSet)) {
                            var sourceValue = (int)value;
                            var targetValue = (int)enumValue;

                            if (value.HasFlag(enumValue)) {
                                System.SystemConfig.FadeMode = (FadeMode)(sourceValue & ~targetValue);
                            }
                            else {
                                System.SystemConfig.FadeMode = (FadeMode)(sourceValue | targetValue);
                            }

                            configChanged = true;
                        }

                        ImGui.SameLine();
                        ImGui.TextUnformatted(enumValue.GetDescription());

                        ImGui.TableNextColumn();
                    }
                }

                configChanged |= ImGui.DragFloat("淡化後不透明度", ref System.SystemConfig.FadePercent, 0.01f, 0.05f, 1.0f);
            }
        }

        if (ImGui.CollapsingHeader("區域外觀###mappy-style-area")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGuiTweaks.ColorEditWithDefault("區域顏色", ref System.SystemConfig.AreaColor, KnownColor.CornflowerBlue.Vector() with { W = 0.33f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("區域外框顏色", ref System.SystemConfig.AreaOutlineColor,
                    KnownColor.CornflowerBlue.Vector() with { W = 0.30f });
            }
        }

        if (configChanged) {
            if (System.MapWindow.SizeConstraints is { } constraints) {
                System.SystemConfig.WindowSize.X = MathF.Max(System.SystemConfig.WindowSize.X, constraints.MinimumSize.X);
                System.SystemConfig.WindowSize.Y = MathF.Max(System.SystemConfig.WindowSize.Y, constraints.MinimumSize.Y);
            }

            System.MapWindow.RefreshTitle();
            SystemConfig.Save();
        }
    }

    private static bool DrawMapStyleRadio()
    {
        var changed = false;

        foreach (var style in MapStyles) {
            if (style != MapStyles[0]) ImGui.SameLine();

            if (ImGui.RadioButton($"{style.GetDescription()}##mapStyle", System.SystemConfig.MapStyle == style)) {
                System.SystemConfig.MapStyle = style;
                changed = true;
            }
        }

        MappyGuiTweaks.HelpMarker(MapStyleHelp);
        return changed;
    }
}

public class PlayerOptionsTab : ITabItem
{
    public string Name => "玩家";

    public bool Disabled => false;

    public void Draw()
    {
        var configChanged = false;

        if (ImGui.CollapsingHeader("方向錐選項###mappy-player-cone")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("縮放玩家方向錐", ref System.SystemConfig.ScalePlayerCone);

                UiScale.Dummy(5.0f);
                configChanged |= ImGui.DragFloat("方向錐大小", ref System.SystemConfig.ConeSize, 0.25f);

                UiScale.Dummy(5.0f);
                configChanged |= ImGuiTweaks.ColorEditWithDefault("方向錐顏色", ref System.SystemConfig.PlayerConeColor, KnownColor.CornflowerBlue.Vector() with { W = 0.33f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("方向錐外框顏色", ref System.SystemConfig.PlayerConeOutlineColor,
                    KnownColor.CornflowerBlue.Vector() with { W = 1.00f });
            }
        }

        if (ImGui.CollapsingHeader("雷達選項###mappy-player-radar")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("顯示雷達範圍", ref System.SystemConfig.ShowRadar);
                configChanged |= ImGui.Checkbox("任務中顯示", ref System.SystemConfig.ShowRadarInDuties);

                UiScale.Dummy(5.0f);

                configChanged |= ImGuiTweaks.ColorEditWithDefault("雷達區域顏色", ref System.SystemConfig.RadarColor, KnownColor.Gray.Vector() with { W = 0.10f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("雷達外框顏色", ref System.SystemConfig.RadarOutlineColor, KnownColor.Gray.Vector() with { W = 0.30f });
            }
        }

        if (ImGui.CollapsingHeader("玩家圖示選項###mappy-player-icon")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGui.Checkbox("顯示玩家圖示", ref System.SystemConfig.ShowPlayerIcon);

                UiScale.Dummy(5.0f);
                configChanged |= ImGui.DragFloat("玩家圖示大小", ref System.SystemConfig.PlayerIconScale, 0.05f);
            }
        }

        if (ImGui.CollapsingHeader("好友與公會標示###mappy-player-social")) {
            using (ImRaii.PushIndent()) {
                configChanged |= ImGuiTweaks.Checkbox("標示好友與同公會成員", ref System.SystemConfig.ShowSocialMarkers,
                    "在其他玩家的圖示底下墊一個色點。\n" +
                    "小隊與團隊成員不受此選項影響，它們一直都是用另外的圖示顯示。");

                UiScale.Dummy(5.0f);

                configChanged |= ImGuiTweaks.ColorEditWithDefault("好友顏色", ref System.SystemConfig.FriendMarkerColor,
                    KnownColor.Gold.Vector() with { W = 0.85f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("同公會顏色", ref System.SystemConfig.FreeCompanyMarkerColor,
                    KnownColor.MediumSeaGreen.Vector() with { W = 0.85f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("一般玩家顏色", ref System.SystemConfig.OtherPlayerMarkerColor,
                    KnownColor.Gray.Vector() with { W = 0.25f });
                configChanged |= ImGuiTweaks.ColorEditWithDefault("色點外框顏色", ref System.SystemConfig.SocialMarkerOutlineColor,
                    KnownColor.Black.Vector() with { W = 0.60f });

                UiScale.Dummy(5.0f);
                configChanged |= ImGui.DragFloat("色點大小", ref System.SystemConfig.SocialMarkerRadius, 0.1f, 2.0f, 30.0f);
            }
        }

        if (configChanged) {
            SystemConfig.Save();
        }
    }
}

public class IpcMarkerTab : ITabItem
{
    private readonly List<string> orphanSources = [];

    public string Name => "插件標記";

    public bool Disabled => false;

    public void Draw()
    {
        ImGuiTweaks.Header("其他插件放上來的標記");

        using (ImRaii.PushIndent()) {
            var sources = System.MarkerIpcController.GetSourceSummary();

            if (sources.Count is 0) {
                using var textColor = ImRaii.PushColor(ImGuiCol.Text, KnownColor.Gray.Vector());

                ImGui.TextWrapped("目前沒有任何插件把標記放到 Mappy 上。\n" +
                                  "支援這項功能的插件載入之後，來源會自動出現在這裡。");
            }

            var configChanged = false;

            foreach (var (source, count) in sources.OrderBy(entry => entry.Source)) {
                var enabled = !System.SystemConfig.IpcSourceEnabled.TryGetValue(source, out var value) || value;

                if (ImGui.Checkbox($"{IpcSourceNames.Display(source)}##ipcSource{source}", ref enabled)) {
                    System.SystemConfig.IpcSourceEnabled[source] = enabled;
                    configChanged = true;
                }

                ImGui.SameLine();
                ImGuiTweaks.TextColoredUnformatted(KnownColor.Gray.Vector(), $"（{count} 個標記）");
            }

            configChanged |= DrawOrphanSources(sources);

            if (configChanged) {
                SystemConfig.Save();
            }
        }
    }

    /// <summary>設定裡有、這次啟動以來沒放過標記的來源（路線疊加層的來源由「疊加層」分頁列）：可以改開關或從設定刪掉。</summary>
    private bool DrawOrphanSources(List<(string Source, int Count)> sessionSources)
    {
        orphanSources.Clear();
        foreach (var source in System.SystemConfig.IpcSourceEnabled.Keys) {
            if (System.SystemConfig.RouteOverlaySources.ContainsKey(source)) continue;
            if (sessionSources.Exists(entry => entry.Source == source)) continue;

            orphanSources.Add(source);
        }

        if (orphanSources.Count is 0) return false;

        orphanSources.Sort(StringComparer.OrdinalIgnoreCase);

        UiScale.Dummy(5.0f);
        ImGuiTweaks.TextColoredUnformatted(KnownColor.Gray.Vector(), "以前出現過、這次遊戲啟動以來還沒放過標記的來源：");

        var changed = false;
        foreach (var source in orphanSources) {
            var enabled = !System.SystemConfig.IpcSourceEnabled.TryGetValue(source, out var value) || value;

            if (ImGui.Checkbox($"{IpcSourceNames.Display(source)}##ipcOrphanSource{source}", ref enabled)) {
                System.SystemConfig.IpcSourceEnabled[source] = enabled;
                changed = true;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton($"移除##ipcOrphanRemove{source}")) {
                changed |= System.SystemConfig.IpcSourceEnabled.TryRemove(source, out _);
            }

            if (ImGui.IsItemHovered()) {
                ImGui.SetTooltip("從設定裡刪掉這個來源。它之後再放標記時會重新出現，預設為顯示。");
            }
        }

        return changed;
    }
}

public class RouteOverlayTab : ITabItem
{
    private static readonly Vector4 DefaultVnavmeshPathColor = KnownColor.Cyan.Vector() with { W = 0.88f };

    private readonly List<(string Source, int Count)> sessionSources = [];
    private readonly List<string> rowSources = [];

    public string Name => "疊加層";

    public bool Disabled => false;

    public void Draw()
    {
        var configChanged = false;

        ImGuiTweaks.Header("路線疊加層");
        using (ImRaii.PushIndent()) {
            configChanged |= ImGuiTweaks.Checkbox("顯示路線疊加層", ref System.SystemConfig.ShowRouteOverlay,
                "總開關，與地圖工具列上的「路線疊加層」按鈕是同一個設定。\n" +
                "線畫在地圖標記底下、點畫在角色圖示底下，不會擋住圖示的點擊。");
        }

        ImGuiTweaks.Header("來源");
        using (ImRaii.PushIndent()) {
            configChanged |= DrawVnavmeshRow();
            configChanged |= DrawIpcSourceRows();
        }

        if (configChanged) {
            SystemConfig.Save();
        }
    }

    private bool DrawIpcSourceRows()
    {
        System.RouteOverlayController.Store.CopySummary(Environment.TickCount64, sessionSources);

        rowSources.Clear();
        foreach (var (source, _) in sessionSources) {
            rowSources.Add(source);
        }

        foreach (var source in System.SystemConfig.RouteOverlaySources.Keys) {
            if (!rowSources.Contains(source)) rowSources.Add(source);
        }

        if (rowSources.Count is 0) {
            using var textColor = ImRaii.PushColor(ImGuiCol.Text, KnownColor.Gray.Vector());
            ImGui.TextWrapped("目前沒有其他插件把路線或節點送到 Mappy。\n支援這項功能的插件送過一次之後，來源會出現在這裡。");
            return false;
        }

        rowSources.Sort(StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var source in rowSources) {
            var enabled = !System.SystemConfig.IpcSourceEnabled.TryGetValue(source, out var value) || value;

            if (ImGui.Checkbox($"{IpcSourceNames.Display(source)}##routeOverlaySource{source}", ref enabled)) {
                System.SystemConfig.IpcSourceEnabled[source] = enabled;
                changed = true;
            }

            ImGui.SameLine();
            DrawIpcSourceStatus(source);
        }

        return changed;
    }

    private void DrawIpcSourceStatus(string source)
    {
        var sessionCount = -1;
        foreach (var (name, count) in sessionSources) {
            if (name == source) sessionCount = count;
        }

        string text;
        Vector4 color;
        string tooltip;

        if (sessionCount >= 0) {
            text = $"{sessionCount} 筆";
            color = sessionCount is 0 ? KnownColor.Gray.Vector() : KnownColor.White.Vector();
            tooltip = "這個插件目前放在 Mappy 上、還沒過期的路線與節點筆數。\n勾選與「插件標記」分頁的同名來源是同一個開關。";
        }
        else if (!System.RouteOverlayController.TryGetPlugin(source, out var plugin)) {
            text = "未安裝";
            color = KnownColor.Gray.Vector();
            tooltip = $"找不到內部名稱是「{source}」的插件：可能沒有安裝，或來源名稱與插件名稱不同。\n這次遊戲啟動以來它還沒有送過路線或節點。";
        }
        else if (!plugin.IsLoaded) {
            text = "未載入";
            color = KnownColor.Orange.Vector();
            tooltip = $"插件「{plugin.Name}」已安裝但沒有載入（停用中或載入失敗），所以沒有送路線或節點過來。";
        }
        else {
            text = "還沒送過";
            color = KnownColor.Gray.Vector();
            tooltip = $"插件「{plugin.Name}」已載入，但這次遊戲啟動以來還沒有送過路線或節點。";
        }

        ImGuiTweaks.TextColoredUnformatted(color, text);
        if (ImGui.IsItemHovered()) {
            ImGui.SetTooltip(tooltip);
        }
    }

    private static bool DrawVnavmeshRow()
    {
        var changed = ImGui.Checkbox("vnavmesh 目前路徑##routeOverlayVnav", ref System.SystemConfig.ShowVnavmeshPath);

        ImGui.SameLine();
        ImGui.ColorEdit4("##routeOverlayVnavColor", ref System.SystemConfig.VnavmeshPathColor, ImGuiColorEditFlags.AlphaPreviewHalf | ImGuiColorEditFlags.NoInputs);
        changed |= ImGui.IsItemDeactivatedAfterEdit();

        ImGui.SameLine();
        if (ImGui.Button("預設##routeOverlayVnavColor")) {
            System.SystemConfig.VnavmeshPathColor = DefaultVnavmeshPathColor;
            changed = true;
        }

        ImGui.SameLine();
        DrawVnavmeshStatus();

        return changed;
    }

    private static void DrawVnavmeshStatus()
    {
        var controller = System.RouteOverlayController;

        var (text, color, tooltip) = controller.VnavStatus switch
        {
            VnavPathStatus.NotInstalled => ("vnavmesh 未安裝", KnownColor.Gray.Vector(), "沒有安裝 vnavmesh，這一列不會畫任何東西。"),
            VnavPathStatus.NotLoaded => ("vnavmesh 未載入", KnownColor.Orange.Vector(), "vnavmesh 已安裝但沒有載入（停用中或載入失敗），這一列不會畫任何東西。"),
            VnavPathStatus.ReadFailed => ("?", KnownColor.Orange.Vector(), "向 vnavmesh 讀取路徑失敗（版本太舊或沒有回應），原因記在 dalamud.log。"),
            VnavPathStatus.Ok when controller.VnavRemainingCount is 0 => ("沒有在走", KnownColor.Gray.Vector(), "vnavmesh 目前沒有要走的路徑。"),
            VnavPathStatus.Ok => ($"剩 {controller.VnavRemainingCount} 點", KnownColor.White.Vector(), "vnavmesh 目前路徑還沒走到的點數。不知道是哪個插件叫 vnavmesh 走的。"),
            _ => ("?", KnownColor.Gray.Vector(), "只在地圖開著、而且看的是目前所在區域時才向 vnavmesh 讀取路徑（疊加層或這一列關著時也不讀），現在沒有讀取，所以不知道。"),
        };

        ImGuiTweaks.TextColoredUnformatted(color, text);
        if (ImGui.IsItemHovered()) {
            ImGui.SetTooltip(tooltip);
        }
    }
}

public class IconConfigurationTab : ITabItem
{
    public string Name => "圖示設定";

    public bool Disabled => false;

    private IconSetting? currentSetting;

    public void Draw()
    {
        using (var leftChild = ImRaii.Child("left_child", new Vector2(UiScale.FontPx(48.0f) + ImGui.GetStyle().ItemSpacing.X, ImGui.GetContentRegionAvail().Y))) {
            if (leftChild) {
                using var selectionList = ImRaii.ListBox("iconSelection", ImGui.GetContentRegionAvail());

                foreach (var (iconId, settings) in System.IconConfig.IconSettingMap.OrderBy(pairData => pairData.Key)) {
                    if (iconId is 0) continue;
                    if (DrawHelpers.IsDisallowedIcon(iconId)) continue;

                    var texture = GameIconTexture.GetWrapOrQuestionMark(iconId, "圖示設定");
                    var cursorStart = ImGui.GetCursorScreenPos();
                    if (ImGui.Selectable($"##iconSelect{iconId}", currentSetting == settings, ImGuiSelectableFlags.None, UiScale.FontPx(32.0f, 32.0f))) {
                        currentSetting = currentSetting == settings ? null : settings;
                    }

                    if (texture is not null) {
                        ImGui.SetCursorScreenPos(cursorStart);
                        ImGui.Image(texture.Handle, UiScale.FontPx(texture.Size.X / 2.0f, texture.Size.Y / 2.0f));
                    }
                }
            }
        }

        ImGui.SameLine();

        using (var rightChild = ImRaii.Child("right_child", ImGui.GetContentRegionAvail(), false, ImGuiWindowFlags.NoScrollbar)) {
            if (rightChild) {
                if (currentSetting is null) {
                    using var textColor = ImRaii.PushColor(ImGuiCol.Text, KnownColor.Orange.Vector());

                    ImGui.SetCursorPosY(ImGui.GetContentRegionAvail().Y / 2.0f);
                    ImGuiHelpers.CenteredText("請選擇要編輯的圖示");
                }
                else {
                    // Draw background texture
                    var settingsChanged = false;
                    var texture = GameIconTexture.GetWrapOrQuestionMark(currentSetting.IconId, "圖示設定");
                    var smallestAxis = MathF.Min(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y);

                    if (ImGui.GetContentRegionAvail().X > ImGui.GetContentRegionAvail().Y) {
                        var remainingSpace = ImGui.GetContentRegionAvail().X - smallestAxis;
                        ImGui.SetCursorPosX(remainingSpace / 2.0f);
                    }

                    if (texture is not null) {
                        ImGui.Image(texture.Handle, new Vector2(smallestAxis, smallestAxis), Vector2.Zero, Vector2.One, new Vector4(1.0f, 1.0f, 1.0f, 0.20f));
                    }

                    ImGui.SetCursorPos(Vector2.Zero);

                    // Draw settings
                    ImGuiTweaks.Header($"設定標記 #{currentSetting.IconId}");
                    using (ImRaii.PushIndent()) {
                        settingsChanged |= ImGui.Checkbox("隱藏圖示", ref currentSetting.Hide);
                        settingsChanged |= ImGui.Checkbox("允許工具提示", ref currentSetting.AllowTooltip);
                        settingsChanged |= ImGui.Checkbox("允許點擊互動", ref currentSetting.AllowClick);

                        UiScale.Dummy(5.0f);
                        settingsChanged |= ImGuiTweaks.ColorEditWithDefault("顏色", ref currentSetting.Color, KnownColor.White.Vector());

                        UiScale.Dummy(5.0f);
                        settingsChanged |= ImGui.DragFloat("圖示比例", ref currentSetting.Scale, 0.01f, 0.05f, 20.0f);
                    }

                    ImGui.SetCursorPosY(ImGui.GetContentRegionMax().Y - UiScale.FontPx(25.0f));
                    if (ImGui.Button("重設為預設值", new Vector2(ImGui.GetContentRegionAvail().X, UiScale.FontPx(25.0f)))) {
                        currentSetting.Reset();
                        System.IconConfig.Save();
                    }

                    if (settingsChanged) {
                        System.IconConfig.Save();
                    }
                }
            }
        }
    }
}
