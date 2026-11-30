using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using KamiLib.Extensions;
using Lumina.Excel.Sheets;
using Mappy.Extensions;

namespace Mappy.Classes.SelectionWindowComponents;

public class AetheryteDrawableOption : DrawableOption
{
    public required Aetheryte Aetheryte { get; set; }

    public override string ExtraLineLong => GetName();

    public override Map Map => GetAetheryteMap()!.Value; // Probably a bad idea

    protected override string[] GetAdditionalFilterStrings() =>
    [
        Aetheryte.PlaceName.Value.Name.ExtractText(),
        Aetheryte.AethernetName.Value.Name.ExtractText(),
    ];

    protected override void DrawIcon()
    {
        using var imageFrame = ImRaii.Child($"image_frame{Aetheryte.RowId}#{MarkerLocation}#{ExtraLineLong}", new Vector2(Width, Height), false, ImGuiWindowFlags.NoInputs);
        if (!imageFrame) return;

        var xOffset = (Width - Height) / 2.0f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + xOffset);
        ImGui.Image(Service.TextureProvider.GetFromGameIcon(Aetheryte.IsAetheryte ? 60453 : 60430).GetWrapOrEmpty().Handle, new Vector2(Height, Height));
    }

    private Map? GetAetheryteMap()
    {
        if (Aetheryte.Map.RowId is not 0) return Aetheryte.Map.Value;

        if (Service.DataManager.GetExcelSheet<Aetheryte>().FirstOrNull(aetheryte => aetheryte.IsAetheryte && aetheryte.AethernetGroup == Aetheryte.AethernetGroup) is not
            { } targetAetheryte)
            return null;

        return targetAetheryte.Map.Value;
    }

    private string GetName()
    {
        if (Aetheryte.AethernetName.RowId is not 0) return Aetheryte.AethernetName.Value.Name.ExtractText();
        if (Aetheryte.PlaceName.RowId is not 0) return Aetheryte.PlaceName.Value.Name.ExtractText();

        return string.Empty;
    }

    public override string GetElementKey() => base.GetElementKey() + $"{Aetheryte.RowId}";

    /// <summary>城內分店與城門；房屋類（沒有乙太網名稱）照一般傳送顯示傳送費。</summary>
    private bool IsAethernetShard => Aetheryte is { IsAetheryte: false, AethernetName.RowId: not 0 };

    private readonly record struct TravelState(AetheryteAttunement Attunement, uint? Cost, bool? SameTerritory, float? Distance);

    private bool locationResolved;
    private uint locationTerritory;
    private Vector2? worldPosition;
    private string zoneName = string.Empty;

    // 列上文字只在輸入變了才重組：搜尋視窗開著時每幀每列都會畫。
    private (AetheryteAttunement, uint?)? labelKey;
    private string? buttonLabel;
    private (bool?, int)? suffixKey;
    private string? distanceSuffix;

    protected override void DrawExtraLineLong()
    {
        ImGui.TextUnformatted(ExtraLineLong);

        var suffix = GetDistanceSuffix(GetTravelState());
        if (suffix is null) return;

        ImGui.SameLine(0.0f, 0.0f);
        ImGui.TextUnformatted(suffix);
    }

    /// <remarks>
    /// 整列畫在 KamiLib 的 NoInputs 子視窗裡，按鈕要包一層沒有 NoInputs 的子視窗才點得到；
    /// 滑鼠在這層上時底下的整列選取不會被觸發，所以按傳送不會順便開地圖。
    /// </remarks>
    protected override void DrawExtraLineShort()
    {
        var state = GetTravelState();
        var label = GetButtonLabel(state);

        using var travelFrame = ImRaii.Child($"travel_frame#{Aetheryte.RowId}", new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetTextLineHeight()), false, ImGuiWindowFlags.NoScrollbar);
        if (!travelFrame) return;

        if (label is null) {
            ImGui.TextUnformatted(AetheryteTravelFormat.NotAttunedText);
        }
        else {
            using var textColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite);
            if (ImGui.SmallButton(label)) {
                Teleport(state);
            }
        }

        if (ImGui.IsWindowHovered()) {
            using var tooltipColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite);
            ImGui.SetTooltip(AetheryteTravelFormat.BuildTooltip(GetName(), IsAethernetShard, state.Attunement, state.Cost, state.SameTerritory, state.Distance, zoneName));
        }
    }

    private TravelState GetTravelState()
    {
        AetheryteTravelSnapshot.RefreshIfStale();
        ResolveLocation();

        var id = Aetheryte.RowId;
        var attunement = AetheryteTravelFormat.ResolveAttunement(AetheryteTravelSnapshot.IsInTeleportList(id), AetheryteTravelSnapshot.IsUnlocked(id));
        var cost = IsAethernetShard ? null : AetheryteTravelSnapshot.GetGilCost(id);

        var playerTerritory = AetheryteTravelSnapshot.PlayerTerritory;
        bool? sameTerritory = playerTerritory is 0 || locationTerritory is 0 ? null : playerTerritory == locationTerritory;
        var distance = sameTerritory is true ? AetheryteTravelFormat.HorizontalDistance(AetheryteTravelSnapshot.PlayerPosition, worldPosition) : null;

        return new TravelState(attunement, cost, sameTerritory, distance);
    }

    private void ResolveLocation()
    {
        if (locationResolved) return;
        locationResolved = true;

        var location = AetheryteLocations.Find(Aetheryte, IsAethernetShard);
        worldPosition = location?.World;
        locationTerritory = location?.Territory ?? Aetheryte.Territory.RowId;
        zoneName = Service.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(locationTerritory)?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
    }

    private string? GetButtonLabel(TravelState state)
    {
        var key = (state.Attunement, state.Cost);
        if (labelKey != key) {
            labelKey = key;
            buttonLabel = AetheryteTravelFormat.ButtonLabel(IsAethernetShard, state.Attunement, state.Cost);
        }

        return buttonLabel;
    }

    private string? GetDistanceSuffix(TravelState state)
    {
        var rounded = state.Distance is { } value && float.IsFinite(value) ? (int)MathF.Round(value) : -1;
        var key = (state.SameTerritory, rounded);
        if (suffixKey != key) {
            suffixKey = key;
            distanceSuffix = AetheryteTravelFormat.DistanceSuffix(state.SameTerritory, state.Distance);
        }

        return distanceSuffix;
    }

    private void Teleport(TravelState state)
    {
        var distanceText = state.SameTerritory switch
        {
            true when state.Distance is { } value => $"{MathF.Round(value):0} 米",
            false => "其他區域",
            _ => AetheryteTravelFormat.UnknownMark,
        };

        try {
            var viaLifestream = MapMarkerInfoExtensions.TeleportToAetheryte(Aetheryte.RowId);

            // 不含角色名：只記地點、列上顯示的值與走哪一條路。
            Service.Log.Information(
                $"[Mappy] 地圖搜尋傳送：乙太之光 {Aetheryte.RowId}「{GetName()}」，開啟={state.Attunement}，" +
                $"列上傳送費={(IsAethernetShard ? "乙太網" : AetheryteTravelFormat.GilText(state.Cost))}，距離={distanceText}，" +
                $"傳送清單 {AetheryteTravelSnapshot.TeleportListCount} 筆，走{(viaLifestream ? "Lifestream 乙太網" : "遊戲傳送")}。");
        }
        catch (Exception exception) {
            Service.Log.Warning(exception, $"[Mappy] 地圖搜尋傳送到乙太之光 {Aetheryte.RowId} 失敗。");
        }
    }
}