using System;

namespace Mappy.Classes;

/// <summary>懸停卡的排序鍵：數字小的排前面。</summary>
public static class HoverCardOrder
{
    public const int Flag = 0;
    public const int Quest = 1;
    public const int Plugin = 2;
    public const int Route = 3;
    public const int Teleport = 4;
    public const int Link = 5;
    public const int Other = 6;
}

public struct HoverCardRow
{
    public uint IconId;
    public uint SwatchColor;
    public string Primary;
    public string? Secondary;
    public int Order;
    public int Sequence;
}

/// <summary>
/// 一幀內被滑鼠指到的標記，收齊後排序、只顯示前幾列。不依賴 ImGui，離線可測。
/// 契約：只存當場抄下的字串與圖示 ID，不存任何標記物件（繪製路徑的 MarkerInfo 是每幀共用的）。
/// 換幀時自動清空：上一幀沒畫完（例外、提早 return）的列不會漏到下一幀。
/// </summary>
public sealed class HoverCardRows
{
    public const int MaxVisibleRows = 4;
    public const int Capacity = 32;

    private readonly HoverCardRow[] rows = new HoverCardRow[Capacity];
    private int count;
    private int total;
    private long frame = long.MinValue;

    public int Count => count;

    public int VisibleCount => Math.Min(count, MaxVisibleRows);

    /// <summary>沒顯示出來的標記數（含超過容量沒存下的）。</summary>
    public int HiddenCount => total - VisibleCount;

    public ref readonly HoverCardRow this[int index] => ref rows[index];

    public void BeginFrame(long currentFrame)
    {
        if (currentFrame == frame) return;

        Clear();
        frame = currentFrame;
    }

    /// <returns>這一列有沒有被計入（空字串與完全相同的重複列不計）。</returns>
    public bool Add(long currentFrame, uint iconId, uint swatchColor, string? primary, string? secondary, int order)
    {
        BeginFrame(currentFrame);
        if (string.IsNullOrEmpty(primary)) return false;
        if (string.IsNullOrEmpty(secondary)) secondary = null;

        for (var index = 0; index < count; index++) {
            ref readonly var row = ref rows[index];
            if (row.IconId == iconId && row.SwatchColor == swatchColor && row.Primary == primary && row.Secondary == secondary) return false;
        }

        total++;
        var candidate = new HoverCardRow { IconId = iconId, SwatchColor = swatchColor, Primary = primary, Secondary = secondary, Order = order, Sequence = total };

        if (count < Capacity) {
            rows[count++] = candidate;
            return true;
        }

        // 滿了：只在新列排得比最後一名前面時換掉它，被擠掉的照樣算在 HiddenCount 裡。
        var worst = 0;
        for (var index = 1; index < count; index++) {
            if (Compare(rows[index], rows[worst]) > 0) worst = index;
        }

        if (Compare(candidate, rows[worst]) < 0) rows[worst] = candidate;
        return true;
    }

    /// <summary>依排序鍵、同鍵依加入順序（穩定）；插入排序，不配置。</summary>
    public void Sort()
    {
        for (var index = 1; index < count; index++) {
            var current = rows[index];
            var target = index - 1;

            while (target >= 0 && Compare(rows[target], current) > 0) {
                rows[target + 1] = rows[target];
                target--;
            }

            rows[target + 1] = current;
        }
    }

    public void Clear()
    {
        Array.Clear(rows, 0, count);
        count = 0;
        total = 0;
    }

    private static int Compare(in HoverCardRow left, in HoverCardRow right)
        => left.Order != right.Order ? left.Order.CompareTo(right.Order) : left.Sequence.CompareTo(right.Sequence);
}
