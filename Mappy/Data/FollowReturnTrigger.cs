using System.ComponentModel;

namespace Mappy.Data;

/// <summary>拖曳地圖暫時離開跟隨後，什麼時候回到角色。以數字存進設定檔。</summary>
public enum FollowReturnTrigger
{
    [Description("角色移動時")]
    PlayerMoves = 0,

    [Description("閒置幾秒後")]
    Idle = 1,

    [Description("地圖失去焦點時")]
    WindowUnfocused = 2,
}
