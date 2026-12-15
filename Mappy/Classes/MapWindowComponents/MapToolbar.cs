using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiLib.Extensions;
using KamiLib.Window;
using Lumina.Excel.Sheets;
using Mappy.Data;
using Mappy.Windows;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace Mappy.Classes.MapWindowComponents;

public unsafe class MapToolbar
{
    private const string LayersPopupId = "Mappy_Show_Layers";
    private const string RouteOverlayTooltip = "路線疊加層（vnavmesh 目前路徑、其他插件送來的路線與節點）";

    private readonly MarkerFilterPopup markerFilter = new();
    private bool layersPopupOpen;

    /// <summary>上一幀有沒有開著工具列的彈出窗（樓層、標記篩選）；卡片樣式靠它在選單開著時不淡出。</summary>
    public bool IsPopupOpen => layersPopupOpen || markerFilter.IsOpen;

    /// <summary>最近一次算出的卡片工具列大小（地點卡用來避開）；還沒畫過是 0。</summary>
    public Vector2 LastCardSize { get; private set; }

    /// <summary>經典樣式：整寬的工具列帶。</summary>
    public void Draw()
    {
        var toolbarSize = new Vector2(ImGui.GetContentRegionMax().X, UiScale.FontPx(33.0f));

        using var childBackgroundStyle = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero with { W = System.SystemConfig.ToolbarFade });
        using var toolbarChild = ImRaii.Child("toolbar_child", toolbarSize);
        if (!toolbarChild) return;

        ImGui.SetCursorPos(new Vector2(UiScale.FontPx(5.0f), UiScale.FontPx(5.0f)));

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.ArrowUp, "up", "開啟上一層地圖")) {
            OpenParentMap();
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.LayerGroup, "layers", "顯示地圖樓層")) {
            ImGui.OpenPopup(LayersPopupId);
        }

        DrawLayersContextMenu();

        ImGui.SameLine();

        using (var _ = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().GetColor(ImGuiCol.ButtonActive), System.SystemConfig.FollowPlayer)) {
            if (MappyGuiTweaks.IconButton(FontAwesomeIcon.LocationArrow, "follow", GetFollowTooltip())) {
                ToggleFollow();
            }
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.ArrowsToCircle, "centerPlayer", "以玩家為中心")) {
            CenterOnPlayer();
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.MapMarked, "centerMap", "以地圖為中心")) {
            CenterOnMap();
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Search, "search", "搜尋地圖")) {
            OpenSearch();
        }

        ImGui.SameLine();

        using (var _ = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().GetColor(ImGuiCol.ButtonActive), System.SystemConfig.ShowRouteOverlay)) {
            if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Route, "routeOverlay", RouteOverlayTooltip)) {
                ToggleRouteOverlay();
            }
        }

        ImGui.SameLine();
        markerFilter.DrawButton(MappyGuiTweaks.IconButton);
        markerFilter.DrawPopup();

        var offset = System.SystemConfig.HideWindowFrame ? 50.0f : 25.0f;

        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetContentRegionMax().X - UiScale.FontPx(offset) - ImGui.GetStyle().ItemSpacing.X);

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Cog, "settings", "開啟設定")) {
            OpenSettings();
        }

        if (!System.SystemConfig.HideWindowFrame) return;

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Times, "closeMap", "關閉地圖"))
        {
            System.MapWindow.Close();
        }
    }

    /// <summary>
    /// 卡片樣式：頂部置中的圓角工具列，按鈕分成「導覽｜視角｜工具｜設定」四組，開著的開關用強調色底。
    /// 子視窗只有卡片那麼大，卡片以外的地圖照常接得到滑鼠。
    /// </summary>
    public void DrawCard()
    {
        var showClose = System.SystemConfig.HideWindowFrame;
        var padding = UiScale.FontPx(4.0f);
        var spacing = UiScale.FontPx(2.0f);
        var groupGap = UiScale.FontPx(11.0f);
        var margin = UiScale.FontPx(CardTheme.Margin);

        float buttonWidth;
        float buttonHeight;
        using (Service.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push()) {
            buttonWidth = ImGui.CalcTextSize(MappyGuiTweaks.GetIconLabel(FontAwesomeIcon.Cog)).X + ImGui.GetStyle().FramePadding.X * 2.0f;
            buttonHeight = ImGui.GetFrameHeight();
        }

        // 四組按鈕數：導覽 2、視角 3、工具 3、設定 1（無框時多一顆關閉）。
        var buttonCount = 2 + 3 + 3 + (showClose ? 2 : 1);
        const int groupCount = 4;
        var cardSize = new Vector2(
            padding * 2.0f + buttonCount * buttonWidth + (buttonCount - groupCount) * spacing + (groupCount - 1) * groupGap,
            padding * 2.0f + buttonHeight);

        LastCardSize = cardSize;
        ImGui.SetCursorPos(new Vector2(MathF.Max(margin, (ImGui.GetContentRegionMax().X - cardSize.X) / 2.0f), margin));

        ImRaii.IEndObject card;
        using (CardSurface.Push()) {
            card = ImRaii.Child("toolbar_card", cardSize, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        }

        using (card) {
            if (!card) return;

            ImGui.SetCursorPos(new Vector2(padding, padding));

            using (CardButtonStyle.Push()) {
                if (CardButton(FontAwesomeIcon.ArrowUp, "up", "開啟上一層地圖", false)) OpenParentMap();
                ImGui.SameLine(0.0f, spacing);
                if (CardButton(FontAwesomeIcon.LayerGroup, "layers", "顯示地圖樓層", false)) ImGui.OpenPopup(LayersPopupId);

                SameLineWithDivider(groupGap, buttonHeight);
                if (CardButton(FontAwesomeIcon.LocationArrow, "follow", GetFollowTooltip(), System.SystemConfig.FollowPlayer)) ToggleFollow();
                ImGui.SameLine(0.0f, spacing);
                if (CardButton(FontAwesomeIcon.ArrowsToCircle, "centerPlayer", "以玩家為中心", false)) CenterOnPlayer();
                ImGui.SameLine(0.0f, spacing);
                if (CardButton(FontAwesomeIcon.MapMarked, "centerMap", "以地圖為中心", false)) CenterOnMap();

                SameLineWithDivider(groupGap, buttonHeight);
                if (CardButton(FontAwesomeIcon.Search, "search", "搜尋地圖", false)) OpenSearch();
                ImGui.SameLine(0.0f, spacing);
                if (CardButton(FontAwesomeIcon.Route, "routeOverlay", RouteOverlayTooltip, System.SystemConfig.ShowRouteOverlay)) ToggleRouteOverlay();
                ImGui.SameLine(0.0f, spacing);
                markerFilter.DrawButton(PlainCardButton);

                SameLineWithDivider(groupGap, buttonHeight);
                if (CardButton(FontAwesomeIcon.Cog, "settings", "開啟設定", false)) OpenSettings();

                if (showClose) {
                    ImGui.SameLine(0.0f, spacing);
                    if (CardButton(FontAwesomeIcon.Times, "closeMap", "關閉地圖", false)) System.MapWindow.Close();
                }
            }

            // 彈出窗在按鈕樣式之外畫（否則選單也變成透明底），但仍在同一個子視窗的 ID 範圍裡。
            DrawLayersContextMenu();
            markerFilter.DrawPopup();
        }
    }

    // 只有開著的開關才推強調色底：每幀都畫，沒開的按鈕不經 ImRaii 配置物件。
    private static bool CardButton(FontAwesomeIcon icon, string id, string tooltip, bool active)
    {
        if (!active) return MappyGuiTweaks.IconButton(icon, id, tooltip);

        using var fill = ImRaii.PushColor(ImGuiCol.Button, CardTheme.AccentFill);
        return MappyGuiTweaks.IconButton(icon, id, tooltip);
    }

    private static bool PlainCardButton(FontAwesomeIcon icon, string id, string tooltip) => CardButton(icon, id, tooltip, false);

    private static void SameLineWithDivider(float gap, float height)
    {
        ImGui.SameLine(0.0f, gap);

        var cursor = ImGui.GetCursorScreenPos();
        var x = MathF.Round(cursor.X - gap / 2.0f);
        var inset = height * 0.2f;
        ImGui.GetWindowDrawList().AddLine(new Vector2(x, cursor.Y + inset), new Vector2(x, cursor.Y + height - inset), ImGui.GetColorU32(CardTheme.Hairline), 1.0f);
    }

    private static void OpenParentMap()
    {
        var valueArgs = new AtkValue
        {
            Type = ValueType.Int, Int = 5,
        };

        var returnValue = new AtkValue();
        AgentMap.Instance()->ReceiveEvent(&returnValue, &valueArgs, 1, 0);
    }

    private static string GetFollowTooltip()
    {
        if (!System.MapWindow.IsFollowAway) return "切換跟隨玩家";

        return System.SystemConfig.FollowReturnTrigger switch
        {
            FollowReturnTrigger.Idle => "跟隨玩家（拖曳後暫時離開：閒置一段時間後自動回去）\n按這裡立刻回去",
            FollowReturnTrigger.WindowUnfocused => "跟隨玩家（拖曳後暫時離開：地圖失去焦點時自動回去）\n按這裡立刻回去",
            _ => "跟隨玩家（拖曳後暫時離開：角色移動時自動回去）\n按這裡立刻回去",
        };
    }

    private static void ToggleFollow()
    {
        // 拖曳後暫離中按跟隨＝「回去」，不是關掉跟隨。
        if (System.MapWindow.IsFollowAway) {
            System.MapWindow.ReturnToFollow();
            return;
        }

        System.SystemConfig.FollowPlayer = !System.SystemConfig.FollowPlayer;

        if (System.SystemConfig.FollowPlayer) {
            System.IntegrationsController.OpenOccupiedMap();
        }
    }

    private static void CenterOnPlayer()
    {
        if (Service.ObjectTable.LocalPlayer is null) return;

        if (System.MapWindow.IsFollowAway) {
            System.MapWindow.ReturnToFollow();
            return;
        }

        // Don't center on player if we are already following the player.
        if (!System.SystemConfig.FollowPlayer) {
            System.IntegrationsController.OpenOccupiedMap();
            System.MapRenderer.CenterOnGameObject(Service.ObjectTable.LocalPlayer);
        }
    }

    private static void CenterOnMap()
    {
        System.SystemConfig.FollowPlayer = false;
        System.MapRenderer.DrawOffset = Vector2.Zero;
    }

    private static void OpenSearch()
    {
        System.WindowManager.AddWindow(new MapSelectionWindow
        {
            SingleSelectionCallback = selection =>
            {
                if (selection?.Map != null) {
                    if (AgentMap.Instance()->SelectedMapId != selection.Map.RowId) {
                        System.IntegrationsController.OpenMap(selection.Map.RowId);
                    }

                    if (selection.MarkerLocation is { } location) {
                        System.SystemConfig.FollowPlayer = false;
                        System.MapRenderer.DrawOffset = -location + DrawHelpers.GetMapCenterOffsetVector();
                    }
                }
            },
        }, WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn);
    }

    private static void ToggleRouteOverlay()
    {
        System.SystemConfig.ShowRouteOverlay = !System.SystemConfig.ShowRouteOverlay;
        SystemConfig.Save();
    }

    private static void OpenSettings()
    {
        System.ConfigWindow.UnCollapseOrShow();
        ImGui.SetWindowFocus(System.ConfigWindow.WindowName);
    }

    private void DrawLayersContextMenu()
    {
        using var contextMenu = ImRaii.Popup(LayersPopupId);
        layersPopupOpen = contextMenu.Success;
        if (!contextMenu) return;

        // 台服的 Map 表不保證涵蓋所有區域，GetRow 對缺列會擲例外。
        var selectedMapId = AgentMap.Instance()->SelectedMapId;
        if (Service.DataManager.GetExcelSheet<Map>().GetRowOrDefault(selectedMapId) is not { } currentMap) {
            Service.Log.Information($"[Mappy] Map 表中找不到 MapId {selectedMapId}，無法列出樓層。");
            ImGui.Text("此地圖沒有其他樓層");
            return;
        }

        if (currentMap.RowId is 0) return;

        // 地區地圖：3＝一般，4＝奧薩德、遠東之國，5＝諾弗蘭特、古代世界。
        if (currentMap.Hierarchy is 3 or 4 or 5) {
            // 只看前 MapMarkerCount 格：遊戲換地圖只把筆數歸零、不清後面的格子，再往後是上一張地圖的殘留（文字指標也可能已失效）。
            // OpenMap 會重填這個陣列，所以先記下點了哪一項，走完迴圈才開。
            var markers = AgentMap.Instance()->MapMarkers;
            var count = Math.Min((int)AgentMap.Instance()->MapMarkerCount, markers.Length);
            uint clickedMapId = 0;

            for (var index = 0; index < count; index++) {
                ref var marker = ref markers[index];
                if (!DrawHelpers.IsRegionIcon(marker.MapMarker.IconId)) continue;
                if (marker.DataKey is 0) continue;

                using var id = ImRaii.PushId(index);

                var label = marker.MapMarker.Subtext.AsDalamudSeString().TextValue;
                if (string.IsNullOrWhiteSpace(label)) {
                    label = GetMapName(Service.DataManager.GetExcelSheet<Map>().GetRowOrDefault(marker.DataKey), marker.DataKey);
                }

                if (ImGui.MenuItem(label)) {
                    clickedMapId = marker.DataKey;
                }
            }

            if (clickedMapId is not 0) {
                OpenLayer(clickedMapId);
            }
        }

        // Any other map
        else {
            var layers = Service.DataManager.GetExcelSheet<Map>()
                .Where(eachMap => eachMap.PlaceName.RowId == currentMap.PlaceName.RowId)
                .Where(eachMap => eachMap.MapIndex != 0)
                .OrderBy(eachMap => eachMap.MapIndex)
                .ToList();

            if (layers.Count is 0) {
                ImGui.Text("此地圖沒有其他樓層");
            }

            foreach (var layer in layers) {
                using var id = ImRaii.PushId((int)layer.RowId);

                var label = layer.PlaceNameSub.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(label)) {
                    label = GetMapName(layer, layer.RowId);
                }

                if (ImGui.MenuItem(label, "", AgentMap.Instance()->SelectedMapId == layer.RowId)) {
                    OpenLayer(layer.RowId);
                }
            }
        }
    }

    /// <summary>選單項沒有自己的名稱時用的名字：地名，連地名都沒有就用 #地圖編號。不回空字串（空標籤會撞 ImGui 的空 ID 斷言）。</summary>
    private static string GetMapName(Map? map, uint mapId)
    {
        var name = map?.PlaceName.ValueNullable?.Name.ExtractText();

        return string.IsNullOrWhiteSpace(name) ? $"#{mapId}" : name;
    }

    private static void OpenLayer(uint mapId)
    {
        System.IntegrationsController.OpenMap(mapId);
        System.SystemConfig.FollowPlayer = false;
        System.MapRenderer.DrawOffset = Vector2.Zero;
    }
}
