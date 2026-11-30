using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiLib.Extensions;
using KamiLib.Window;
using Lumina.Excel.Sheets;
using Mappy.Data;
using Mappy.Windows;

namespace Mappy.Classes.MapWindowComponents;

public unsafe class MapToolbar
{
    private readonly MarkerFilterPopup markerFilter = new();

    public void Draw()
    {
        var toolbarSize = new Vector2(ImGui.GetContentRegionMax().X, UiScale.FontPx(33.0f));

        using var childBackgroundStyle = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero with { W = System.SystemConfig.ToolbarFade });
        using var toolbarChild = ImRaii.Child("toolbar_child", toolbarSize);
        if (!toolbarChild) return;

        ImGui.SetCursorPos(new Vector2(UiScale.FontPx(5.0f), UiScale.FontPx(5.0f)));

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.ArrowUp, "up", "開啟上一層地圖")) {
            var valueArgs = new AtkValue
            {
                Type = ValueType.Int, Int = 5,
            };

            var returnValue = new AtkValue();
            AgentMap.Instance()->ReceiveEvent(&returnValue, &valueArgs, 1, 0);
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.LayerGroup, "layers", "顯示地圖樓層")) {
            ImGui.OpenPopup("Mappy_Show_Layers");
        }

        DrawLayersContextMenu();

        ImGui.SameLine();

        using (var _ = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().GetColor(ImGuiCol.ButtonActive), System.SystemConfig.FollowPlayer)) {
            if (MappyGuiTweaks.IconButton(FontAwesomeIcon.LocationArrow, "follow", "切換跟隨玩家")) {
                System.SystemConfig.FollowPlayer = !System.SystemConfig.FollowPlayer;

                if (System.SystemConfig.FollowPlayer) {
                    System.IntegrationsController.OpenOccupiedMap();
                }
            }
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.ArrowsToCircle, "centerPlayer", "以玩家為中心") && Service.ObjectTable.LocalPlayer is not null) {
            // Don't center on player if we are already following the player.
            if (!System.SystemConfig.FollowPlayer) {
                System.IntegrationsController.OpenOccupiedMap();
                System.MapRenderer.CenterOnGameObject(Service.ObjectTable.LocalPlayer);
            }
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.MapMarked, "centerMap", "以地圖為中心")) {
            System.SystemConfig.FollowPlayer = false;
            System.MapRenderer.DrawOffset = Vector2.Zero;
        }

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Search, "search", "搜尋地圖")) {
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

        ImGui.SameLine();

        using (var _ = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetStyle().GetColor(ImGuiCol.ButtonActive), System.SystemConfig.ShowRouteOverlay)) {
            if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Route, "routeOverlay", "路線疊加層（vnavmesh 目前路徑、其他插件送來的路線與節點）")) {
                System.SystemConfig.ShowRouteOverlay = !System.SystemConfig.ShowRouteOverlay;
                SystemConfig.Save();
            }
        }

        ImGui.SameLine();
        markerFilter.DrawButton(MappyGuiTweaks.IconButton);

        var offset = System.SystemConfig.HideWindowFrame ? 50.0f : 25.0f;

        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetContentRegionMax().X - UiScale.FontPx(offset) - ImGui.GetStyle().ItemSpacing.X);

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Cog, "settings", "開啟設定")) {
            System.ConfigWindow.UnCollapseOrShow();
            ImGui.SetWindowFocus(System.ConfigWindow.WindowName);
        }

        if (!System.SystemConfig.HideWindowFrame) return;

        ImGui.SameLine();

        if (MappyGuiTweaks.IconButton(FontAwesomeIcon.Times, "closeMap", "關閉地圖"))
        {
            System.MapWindow.Close();
        }
    }

    private void DrawLayersContextMenu()
    {
        using var contextMenu = ImRaii.Popup("Mappy_Show_Layers");
        if (!contextMenu) return;

        // 台服的 Map 表不保證涵蓋所有區域，GetRow 對缺列會擲例外。
        var selectedMapId = AgentMap.Instance()->SelectedMapId;
        if (Service.DataManager.GetExcelSheet<Map>().GetRowOrDefault(selectedMapId) is not { } currentMap) {
            Service.Log.Information($"[Mappy] Map 表中找不到 MapId {selectedMapId}，無法列出樓層。");
            ImGui.Text("此地圖沒有其他樓層");
            return;
        }

        if (currentMap.RowId is 0) return;

        // If this is a region map
        if (currentMap.Hierarchy is 3) {
            foreach (var marker in AgentMap.Instance()->MapMarkers) {
                if (!DrawHelpers.IsRegionIcon(marker.MapMarker.IconId)) continue;

                var label = marker.MapMarker.Subtext.AsDalamudSeString();

                if (ImGui.MenuItem(label.ToString())) {
                    System.IntegrationsController.OpenMap(marker.DataKey);
                    System.SystemConfig.FollowPlayer = false;
                    System.MapRenderer.DrawOffset = Vector2.Zero;
                }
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
                if (ImGui.MenuItem(layer.PlaceNameSub.ValueNullable?.Name.ExtractText() ?? $"#{layer.RowId}", "", AgentMap.Instance()->SelectedMapId == layer.RowId)) {
                    System.IntegrationsController.OpenMap(layer.RowId);
                    System.SystemConfig.FollowPlayer = false;
                    System.MapRenderer.DrawOffset = Vector2.Zero;
                }
            }
        }
    }
}
