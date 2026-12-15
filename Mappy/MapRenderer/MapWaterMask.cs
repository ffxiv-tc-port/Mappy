using System;
using System.Collections.Generic;

namespace Mappy.MapRenderer;

/// <summary>
/// 從官方地圖前景辨識水面（海、湖、河）。純函式：不碰 Dalamud 服務，執行緒池上呼叫、可離線測。
/// 官方把水畫成偏綠的紙色（陸地與紙張偏黃）：4×4 像素格的顏色鄰域平均後，色相 ≥55° 的格子是候選，
/// 連通的候選裡要有一格 ≥62° 才算水，擋掉紙張本身的淡綠斑；再去掉 3×3 格放不下的細線（紙框）與紙邊幾格。
/// 海裡的小島在前景上也是淡綠，但比四周的海亮：周圍一圈有不少水、又比那圈水亮一截的區塊當成島丟掉。
/// 判出的水太少（＜0.1%）回 null＝這張圖當作沒有水。
/// </summary>
public sealed class MapWaterMask
{
    public const int Size = 2048;
    public const int Cell = 4;
    public const int Grid = Size / Cell;

    private const float WeakHue = 55.0f;
    private const float StrongHue = 62.0f;
    private const float MaxHue = 200.0f;
    private const float MinChroma = 12.0f;
    private const int EdgeCells = 6;
    private const float MinFraction = 0.001f;
    private const int IslandRingCells = 16;
    private const float IslandLumaMargin = 12.0f;

    private static readonly int[] Cell0 = new int[Size];
    private static readonly int[] Cell1 = new int[Size];
    private static readonly float[] Weight = new float[Size];

    private readonly float[] amount;

    /// <summary>每格 1＝水、0＝不是（3×3 平均前），給離線探針與統計用；建好之後不再改寫。</summary>
    public byte[] Cells { get; }

    public float Fraction { get; }

    static MapWaterMask()
    {
        for (var p = 0; p < Size; p++) {
            var f = (p + 0.5f) / Cell - 0.5f;
            var c0 = (int)MathF.Floor(f);
            var w = f - c0;
            if (c0 < 0) {
                c0 = 0;
                w = 0;
            }

            Cell0[p] = c0;
            Cell1[p] = Math.Min(c0 + 1, Grid - 1);
            Weight[p] = w;
        }
    }

    private MapWaterMask(byte[] cells, float fraction)
    {
        Cells = cells;
        Fraction = fraction;
        amount = Smooth(cells);
    }

    /// <summary>
    /// 這張地圖的區域要不要判水：只判能游泳的開放區域（主城 0、野外 1、住宅區 13、無名島 49），而且區域不屬於任何副本內容（ContentFinderCondition 為 0）。
    /// 副本裡官方常畫淡綠光暈，判成水會把走道與周圍整片塗藍；區域 0（世界、地區總圖）也不判。
    /// </summary>
    public static bool AppliesTo(uint territoryId, uint intendedUse, uint contentFinderCondition)
        => territoryId != 0 && contentFinderCondition == 0 && intendedUse is 0 or 1 or 13 or 49;

    /// <summary>這個像素是水的程度（0～1，格子邊界雙線性平滑）。</summary>
    public float AmountAt(int x, int y)
    {
        int row0 = Cell0[y] * Grid, row1 = Cell1[y] * Grid, c0 = Cell0[x], c1 = Cell1[x];
        float wx = Weight[x], wy = Weight[y];
        var top = amount[row0 + c0] + (amount[row0 + c1] - amount[row0 + c0]) * wx;
        var bottom = amount[row1 + c0] + (amount[row1 + c1] - amount[row1 + c0]) * wx;
        return top + (bottom - top) * wy;
    }

    /// <summary>吃官方前景解碼後的 2048×2048 RGBA（轉換前的原色）。沒有水或尺寸不符回 null。</summary>
    public static MapWaterMask? Detect(ReadOnlySpan<byte> rgba) => Detect(rgba, null);

    /// <summary>同上；中間陣列向 <paramref name="scratch"/> 借（null＝新配）。回傳的遮罩只持有自己新配的陣列，歸還 scratch 後照樣可用。</summary>
    public static MapWaterMask? Detect(ReadOnlySpan<byte> rgba, MapScratch? scratch)
    {
        if (rgba.Length != Size * Size * 4) return null;

        var sumR = NewFloats(scratch);
        var sumG = NewFloats(scratch);
        var sumB = NewFloats(scratch);
        var solid = NewCells(scratch);
        int x0 = Grid, y0 = Grid, x1 = -1, y1 = -1;

        for (var cellY = 0; cellY < Grid; cellY++)
        for (var cellX = 0; cellX < Grid; cellX++) {
            int r = 0, g = 0, b = 0, count = 0;
            for (var dy = 0; dy < Cell; dy++) {
                var row = ((cellY * Cell + dy) * Size + cellX * Cell) * 4;
                for (var dx = 0; dx < Cell; dx++) {
                    var index = row + dx * 4;
                    if (rgba[index + 3] == 0) continue;
                    r += rgba[index];
                    g += rgba[index + 1];
                    b += rgba[index + 2];
                    count++;
                }
            }

            if (count == 0) continue;

            var cell = cellY * Grid + cellX;
            sumR[cell] = r / (float)count;
            sumG[cell] = g / (float)count;
            sumB[cell] = b / (float)count;
            solid[cell] = (byte)(count == Cell * Cell ? 1 : 0);
            x0 = Math.Min(x0, cellX);
            y0 = Math.Min(y0, cellY);
            x1 = Math.Max(x1, cellX);
            y1 = Math.Max(y1, cellY);
        }

        if (x1 < 0) return null;

        // 0＝不是、1＝弱候選、2＝強候選。色相用鄰域 3×3 格平均後的顏色算，壓掉 BC1 的色塊雜訊。
        var candidate = NewCells(scratch);
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            var cell = y * Grid + x;
            if (solid[cell] == 0) continue;

            float r = 0, g = 0, b = 0;
            var count = 0;
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++) {
                var neighbor = Math.Clamp(y + dy, 0, Grid - 1) * Grid + Math.Clamp(x + dx, 0, Grid - 1);
                if (solid[neighbor] == 0) continue;
                r += sumR[neighbor];
                g += sumG[neighbor];
                b += sumB[neighbor];
                count++;
            }

            var hue = Hue(r / count, g / count, b / count, out var chroma);
            if (chroma < MinChroma || hue < WeakHue || hue > MaxHue) continue;
            candidate[cell] = (byte)(hue >= StrongHue ? 2 : 1);
        }

        var water = KeepConnectedToStrong(candidate, scratch);
        water = Open3x3(water, scratch);
        DropBrightIslands(water, sumR, sumG, sumB, scratch);

        var cells = 0;
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            var cell = y * Grid + x;
            if (water[cell] == 0) continue;
            var depth = Math.Min(Math.Min(x - x0, y - y0), Math.Min(x1 - x, y1 - y));
            if (depth < EdgeCells) water[cell] = 0;
            else cells++;
        }

        var fraction = cells / (float)(Grid * Grid);
        return fraction < MinFraction ? null : new MapWaterMask(water, fraction);
    }

    // scratch 為 null＝照舊新配；兩者都是全 0。
    private static byte[] NewCells(MapScratch? scratch) => scratch?.TakeBytes(Grid * Grid) ?? new byte[Grid * Grid];

    private static int[] NewIndices(MapScratch? scratch) => scratch?.TakeInts(Grid * Grid) ?? new int[Grid * Grid];

    private static float[] NewFloats(MapScratch? scratch) => scratch?.TakeFloats(Grid * Grid) ?? new float[Grid * Grid];

    /// <summary>HSV 色相（度）；chroma＝最大減最小通道。</summary>
    private static float Hue(float r, float g, float b, out float chroma)
    {
        var max = MathF.Max(r, MathF.Max(g, b));
        chroma = max - MathF.Min(r, MathF.Min(g, b));
        if (chroma <= 0.0f) return 0.0f;

        float hue;
        if (max == r) hue = (g - b) / chroma;
        else if (max == g) hue = (b - r) / chroma + 2.0f;
        else hue = (r - g) / chroma + 4.0f;

        hue *= 60.0f;
        return hue < 0.0f ? hue + 360.0f : hue;
    }

    // 從強候選沿上下左右淹進弱候選；淹不到的弱候選丟掉。
    private static byte[] KeepConnectedToStrong(byte[] candidate, MapScratch? scratch)
    {
        var keep = NewCells(scratch);
        var queue = NewIndices(scratch);
        int head = 0, tail = 0;
        for (var cell = 0; cell < candidate.Length; cell++) {
            if (candidate[cell] != 2) continue;
            keep[cell] = 1;
            queue[tail++] = cell;
        }

        while (head < tail) {
            var cell = queue[head++];
            int x = cell % Grid, y = cell / Grid;
            if (x > 0) Visit(cell - 1);
            if (x < Grid - 1) Visit(cell + 1);
            if (y > 0) Visit(cell - Grid);
            if (y < Grid - 1) Visit(cell + Grid);
        }

        return keep;

        void Visit(int next)
        {
            if (keep[next] != 0 || candidate[next] == 0) return;
            keep[next] = 1;
            queue[tail++] = next;
        }
    }

    // 每個連通塊往外走 IslandRingCells 格當「周圍一圈」；那圈四分之一以上是別的水（島周圍的懸崖陰影不算水）、而且這塊比那些水平均亮 IslandLumaMargin 以上＝島。
    // 先全部判完再一起丟，判定不受丟的順序影響。
    private static void DropBrightIslands(byte[] water, float[] r, float[] g, float[] b, MapScratch? scratch)
    {
        var labels = NewIndices(scratch);
        var order = NewIndices(scratch);
        var starts = new List<int>();
        var count = 0;
        for (var start = 0; start < water.Length; start++) {
            if (water[start] == 0 || labels[start] != 0) continue;

            starts.Add(count);
            var label = starts.Count;
            labels[start] = label;
            order[count++] = start;
            for (var head = count - 1; head < count; head++) {
                var cell = order[head];
                int x = cell % Grid, y = cell / Grid;
                if (x > 0) Join(cell - 1, label);
                if (x < Grid - 1) Join(cell + 1, label);
                if (y > 0) Join(cell - Grid, label);
                if (y < Grid - 1) Join(cell + Grid, label);
            }
        }

        starts.Add(count);
        var stamp = NewIndices(scratch);
        var distance = NewCells(scratch);
        var ring = NewIndices(scratch);
        var drop = new bool[starts.Count];

        for (var component = 0; component + 1 < starts.Count; component++) {
            var label = component + 1;
            int first = starts[component], end = starts[component + 1];
            float lumaSum = 0;
            for (var i = first; i < end; i++) lumaSum += CellLuma(order[i]);

            int ringCount = 0, ringWater = 0, ringTail = 0;
            float ringWaterLuma = 0;
            for (var i = first; i < end; i++) {
                var cell = order[i];
                stamp[cell] = label;
                distance[cell] = 0;
                ring[ringTail++] = cell;
            }

            for (var head = 0; head < ringTail; head++) {
                var cell = ring[head];
                if (distance[cell] >= IslandRingCells) continue;
                int x = cell % Grid, y = cell / Grid;
                if (x > 0) Step(cell - 1, cell);
                if (x < Grid - 1) Step(cell + 1, cell);
                if (y > 0) Step(cell - Grid, cell);
                if (y < Grid - 1) Step(cell + Grid, cell);
            }

            drop[component] = ringWater > 0 && ringWater * 4 >= ringCount && lumaSum / (end - first) - ringWaterLuma / ringWater >= IslandLumaMargin;

            void Step(int next, int from)
            {
                if (stamp[next] == label) return;
                stamp[next] = label;
                distance[next] = (byte)(distance[from] + 1);
                ring[ringTail++] = next;
                ringCount++;
                if (water[next] == 0) return;
                ringWater++;
                ringWaterLuma += CellLuma(next);
            }
        }

        for (var cell = 0; cell < water.Length; cell++) {
            if (labels[cell] != 0 && drop[labels[cell] - 1]) water[cell] = 0;
        }

        void Join(int next, int label)
        {
            if (water[next] == 0 || labels[next] != 0) return;
            labels[next] = label;
            order[count++] = next;
        }

        float CellLuma(int cell) => (r[cell] * 54 + g[cell] * 183 + b[cell] * 19) / 256.0f;
    }

    // 3×3 開運算（範圍外當 0）：去掉一兩格寬的線。結果會成為 Cells、跟著遮罩留下，所以不向 scratch 借。
    private static byte[] Open3x3(byte[] mask, MapScratch? scratch)
    {
        var eroded = NewCells(scratch);
        for (var y = 1; y < Grid - 1; y++)
        for (var x = 1; x < Grid - 1; x++) {
            byte all = 1;
            for (var dy = -1; dy <= 1 && all != 0; dy++)
            for (var dx = -1; dx <= 1; dx++) {
                if (mask[(y + dy) * Grid + x + dx] != 0) continue;
                all = 0;
                break;
            }

            eroded[y * Grid + x] = all;
        }

        var opened = new byte[Grid * Grid];
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            byte any = 0;
            for (var dy = -1; dy <= 1 && any == 0; dy++)
            for (var dx = -1; dx <= 1; dx++) {
                int nx = x + dx, ny = y + dy;
                if ((uint)nx >= Grid || (uint)ny >= Grid || eroded[ny * Grid + nx] == 0) continue;
                any = 1;
                break;
            }

            opened[y * Grid + x] = (byte)(any & mask[y * Grid + x]);
        }

        return opened;
    }

    private static float[] Smooth(byte[] cells)
    {
        var smooth = new float[Grid * Grid];
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            var sum = 0;
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++) {
                sum += cells[Math.Clamp(y + dy, 0, Grid - 1) * Grid + Math.Clamp(x + dx, 0, Grid - 1)];
            }

            smooth[y * Grid + x] = sum / 9.0f;
        }

        return smooth;
    }
}
