using System;
using System.Numerics;
using Mappy.Data;

namespace Mappy.Classes;

public enum FollowReturnPhase
{
    /// <summary>照常跟隨（或根本沒在跟隨）：呼叫端自己決定要不要置中。</summary>
    Following,

    /// <summary>拖曳後暫時離開跟隨：不置中，等條件滿足。</summary>
    Suspended,

    /// <summary>回程動畫中：由 <see cref="FollowReturnState.ReturnOffset"/> 決定位移。</summary>
    Returning,
}

/// <summary>
/// 「拖曳只是暫時離開跟隨」的狀態機。不依賴 ImGui 與遊戲物件，離線可測。
/// 契約：只存數值（時間、座標），不存任何遊戲物件；角色位置每幀由呼叫端重查後傳進來。
/// </summary>
public sealed class FollowReturnState
{
    public const double ReturnSeconds = 0.65;

    /// <summary>角色離開放開滑鼠時的位置超過這個距離（遊戲世界單位）才算「移動」，原地轉身不算。</summary>
    public const float MoveThreshold = 1.0f;

    private bool dragging;
    private double lastInteraction;
    private Vector3? anchor;
    private double returnStart;
    private Vector2 returnFrom;

    public FollowReturnPhase Phase { get; private set; } = FollowReturnPhase.Following;

    public bool IsAway => Phase is not FollowReturnPhase.Following;

    /// <summary>開始拖曳（回程中再拖也一樣重新暫離）。</summary>
    public void BeginDrag()
    {
        Phase = FollowReturnPhase.Suspended;
        dragging = true;
        anchor = null;
    }

    /// <summary>放開滑鼠：從這一刻起開始判斷條件。</summary>
    public void EndDrag(double now, Vector3? playerPosition)
    {
        if (Phase is not FollowReturnPhase.Suspended || !dragging) return;

        dragging = false;
        lastInteraction = now;
        anchor = playerPosition;
    }

    /// <summary>暫離中的其他操作（例如滾輪縮放）：閒置計時重來。</summary>
    public void Interact(double now)
    {
        if (Phase is FollowReturnPhase.Suspended) lastInteraction = now;
    }

    /// <summary>跟隨被真的關掉、或要立刻恢復一般跟隨（不播回程）。</summary>
    public void Reset()
    {
        Phase = FollowReturnPhase.Following;
        dragging = false;
        anchor = null;
    }

    /// <summary>立刻開始回程（使用者按了跟隨／置中玩家）。</summary>
    public void ReturnNow(double now, Vector2 currentOffset)
    {
        if (Phase is FollowReturnPhase.Following) return;

        dragging = false;
        Phase = FollowReturnPhase.Returning;
        returnStart = now;
        returnFrom = currentOffset;
    }

    /// <summary>暫離中每幀呼叫一次；條件滿足就轉成回程。</summary>
    /// <param name="onPlayerMap">看的是角色所在的地圖；看別張地圖時不回去。</param>
    public void Update(double now, Vector2 currentOffset, FollowReturnTrigger trigger, double idleSeconds, Vector3? playerPosition, bool windowFocused, bool onPlayerMap)
    {
        if (Phase is not FollowReturnPhase.Suspended || dragging || !onPlayerMap) return;

        var shouldReturn = trigger switch
        {
            FollowReturnTrigger.Idle => now - lastInteraction >= Math.Max(0.0, idleSeconds),
            FollowReturnTrigger.WindowUnfocused => !windowFocused,
            _ => HasPlayerMoved(playerPosition),
        };

        if (shouldReturn) ReturnNow(now, currentOffset);
    }

    /// <summary>回程中這一幀的位移；動畫結束時轉回 <see cref="FollowReturnPhase.Following"/>。</summary>
    public Vector2 ReturnOffset(double now, Vector2 target)
    {
        var t = Math.Clamp((now - returnStart) / ReturnSeconds, 0.0, 1.0);
        if (t >= 1.0 || !(now >= returnStart)) {
            Phase = FollowReturnPhase.Following;
            return target;
        }

        var eased = (float)(t * t * (3.0 - 2.0 * t));
        return Vector2.Lerp(returnFrom, target, eased);
    }

    private bool HasPlayerMoved(Vector3? playerPosition)
    {
        if (playerPosition is not { } position) return false;

        // 放開滑鼠時剛好讀不到角色（換區中）：第一次讀到的位置當起點。
        if (anchor is not { } start) {
            anchor = position;
            return false;
        }

        return Vector3.Distance(position, start) > MoveThreshold;
    }
}
