using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;

namespace Mappy.Classes;

/// <summary>
/// 圖示編號可能來自別的插件或位移跑掉的遊戲資料，不保證存在：不存在的一律換成問號，不擲例外。
/// 契約：只在繪製執行緒使用。查過的編號記住結果（Dalamud 不快取「找不到」、每次都重查檔案），
/// 每個「情境＋編號」只記一行 Information。刻意不包 try：Dalamud 卸載中的 ObjectDisposedException 照常往外傳。
/// </summary>
public static class GameIconTexture
{
    private static readonly Dictionary<uint, bool> KnownIcons = [];
    private static readonly HashSet<(string Context, string? Source, uint IconId)> LoggedMissing = [];

    public static bool Exists(uint iconId, string context, string? source = null)
    {
        if (!KnownIcons.TryGetValue(iconId, out var exists)) {
            exists = Service.TextureProvider.TryGetIconPath(iconId, out _);
            KnownIcons[iconId] = exists;
        }

        if (!exists && LoggedMissing.Add((context, source, iconId))) {
            var where = source is null ? context : $"{context}，來源「{source}」";
            Service.Log.Information($"[Mappy] 圖示 {iconId} 不存在（{where}），改畫問號。");
        }

        return exists;
    }

    /// <returns>連問號圖示都取不到時回 null，呼叫端略過不畫。</returns>
    public static IDalamudTextureWrap? GetWrapOrQuestionMark(uint iconId, string context)
        => GetWrap(Exists(iconId, context) ? iconId : DrawHelpers.QuestionMarkIcon);

    /// <summary>給已經用 <see cref="Exists"/> 把不存在的編號換成問號的呼叫端：不再查一次存不存在。</summary>
    public static IDalamudTextureWrap? GetWrap(uint iconId)
        => Service.TextureProvider.TryGetFromGameIcon(iconId, out var texture) ? texture.GetWrapOrEmpty() : null;

    /// <summary>清單列用：取不到圖時放同尺寸的空白，版面不跳。</summary>
    public static void Image(uint iconId, string context, Vector2 size)
    {
        if (GetWrapOrQuestionMark(iconId, context) is { } texture) {
            ImGui.Image(texture.Handle, size);
        }
        else {
            ImGui.Dummy(size);
        }
    }
}
