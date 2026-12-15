using System;
using System.Numerics;
using Lumina.Data.Files;

namespace Mappy.MapRenderer;

/// <summary>
/// 深色（黑灰）地圖風格的底圖轉換。純函式：不碰 Dalamud 服務，執行緒池上呼叫、可離線測。
/// 契約：只取前景、不乘羊皮紙底紋；輸出 2048×2048 灰階 RGBA，GPU 透明的像素維持 (0,0,0,0)。
/// 陸地＝被懸崖陰影（比紙色暗很多）或亮白區包住、從圖邊走不到的區域，以 4×4 像素格判定、邊界雙線性平滑；
/// 判定不出來（幾乎全是或全不是陸地）就退回單純的灰階壓暗，<see cref="DarkStyleInfo.LandDetected"/> 為 false。
/// 水（<see cref="MapWaterMask"/>）不論陸地判不判得出來都蓋上藍灰：水面到水底兩階之間依原圖亮度深淺，海底的明暗與等深線看得出來。
/// </summary>
public static class MapDarkStyle
{
    public const int Size = MapTextureBlend.Size;

    private const float BackgroundLevel = MapDarkPalette.Background;
    private const float LandLevel = MapDarkPalette.Land;
    private const float BlockedLevel = MapDarkPalette.Blocked;
    private const float LandHighlightMax = 0x16;
    private const float RimLevel = MapDarkPalette.Border;
    private const float RimStrength = 0.6f;
    private const float OutsideDetailScale = 0.08f;
    private const float OutsideDetailMax = 8.0f;

    // 水色在 Water→Seabed 之間的位置：中位亮度落在 WaterBase，亮一階（淺水、海岸）往 Seabed、暗的等深線往 Water。
    private const float WaterBase = 0.35f;
    private const float WaterDetailScale = 1.0f / 40.0f;

    // 有獨立底紋的地圖，圖外是一整片平的填色；只有前景的地圖自帶羊皮紙，陸地外圍的陰影淡得多。
    private const int WallDarkThreshold = 35;
    private const int WallDarkThresholdForegroundOnly = 25;
    private const int WallBrightThreshold = 15;

    private const int Cell = 4;
    private const int Grid = Size / Cell;
    private const int ClosingRadius = 6;
    private const int CoreRadius = 2;
    private const int MaxSeedDepth = Grid * 8 / 100;
    private const int EdgeBandCells = Grid * 6 / 100;

    private const float MinLandFraction = 0.0003f;
    private const float MaxLandFraction = 0.97f;
    private const float SeedStopLandFraction = 0.9f;

    /// <summary>
    /// 前景是 2048×2048、單層的 BC1 才轉換並回傳新陣列；其餘格式回 null（呼叫端退回官方畫法）。
    /// </summary>
    /// <param name="foreground">地圖前景（<c>_m.tex</c>）。</param>
    /// <param name="foregroundOnly">這張地圖沒有獨立底紋（<c>m_m.tex</c>），前景自帶羊皮紙。</param>
    /// <param name="detectWater">為 false 時完全不判水，輸出與加水之前逐位元組相同。</param>
    public static byte[]? TryConvertBc1(TexFile foreground, bool foregroundOnly, bool detectWater, out DarkStyleInfo info)
    {
        info = default;
        var rgba = MapTextureBlend.TryDecodeBc1(foreground);
        if (rgba is null) return null;

        info = ConvertInPlace(rgba, foregroundOnly, detectWater);
        return rgba;
    }

    /// <summary>
    /// 同上，但解碼與轉換都用 <paramref name="scratch"/> 的暫存，回傳的就是 <see cref="MapScratch.Rgba"/>（歸還前要用完）。
    /// 回傳非 null 且 <paramref name="detectWater"/> 為 true 時，<paramref name="water"/> 是對轉換前原色判的水（null＝沒有水），和單獨呼叫 <see cref="MapWaterMask.Detect(ReadOnlySpan{byte})"/> 相同。
    /// </summary>
    public static byte[]? TryConvertBc1(TexFile foreground, bool foregroundOnly, bool detectWater, MapScratch scratch, out DarkStyleInfo info, out MapWaterMask? water)
    {
        info = default;
        water = null;
        var rgba = scratch.Rgba;
        if (!MapTextureBlend.TryDecodeBc1(foreground, rgba)) return null;

        info = ConvertInPlace(rgba, foregroundOnly, detectWater, scratch, out water);
        return rgba;
    }

    /// <summary>把解碼好的 2048×2048 RGBA 就地轉成深色風格。</summary>
    public static DarkStyleInfo ConvertInPlace(byte[] rgba, bool foregroundOnly, bool detectWater = true) => ConvertInPlace(rgba, foregroundOnly, detectWater, null, out _);

    /// <summary>同上；<paramref name="scratch"/> 為 null 時一律新配。<paramref name="water"/> 見 <see cref="TryConvertBc1(TexFile, bool, bool, MapScratch, out DarkStyleInfo, out MapWaterMask?)"/>。</summary>
    public static DarkStyleInfo ConvertInPlace(byte[] rgba, bool foregroundOnly, bool detectWater, MapScratch? scratch, out MapWaterMask? water)
    {
        water = null;
        if (rgba.Length != Size * Size * 4) throw new ArgumentException("需要 2048×2048 RGBA", nameof(rgba));

        Span<int> histogram = stackalloc int[256];
        var opaque = 0;
        for (var index = 0; index < rgba.Length; index += 4) {
            if (rgba[index + 3] == 0) continue;
            histogram[Luma(rgba, index)]++;
            opaque++;
        }

        if (opaque == 0) return default;

        water = detectWater ? MapWaterMask.Detect(rgba, scratch) : null;
        var paper = ArgMax(histogram);
        var wall = NewCells(scratch);
        var cellLuma = NewCells(scratch);
        var sheet = ClassifyCells(rgba, paper, foregroundOnly ? WallDarkThresholdForegroundOnly : WallDarkThreshold, wall, cellLuma);

        var inside = FindEnclosedCells(wall, sheet, scratch, out var seedDepth);
        var dropped = DropDecorations(inside, sheet, foregroundOnly ? seedDepth + EdgeBandCells : -1, scratch);

        var landCells = 0;
        Span<int> landHistogram = stackalloc int[256];
        for (var cell = 0; cell < inside.Length; cell++) {
            if (inside[cell] == 0) continue;
            landCells++;
            landHistogram[cellLuma[cell]]++;
        }

        var waterTone = WaterTone(water, cellLuma);
        var waterFraction = water?.Fraction ?? 0.0f;
        var landFraction = landCells / (float)(Grid * Grid);
        if (landFraction < MinLandFraction || landFraction > MaxLandFraction) {
            ApplyFallback(rgba, histogram, opaque, water, waterTone);
            return new DarkStyleInfo(false, landFraction, paper, -1, dropped, waterFraction);
        }

        var land = Median(landHistogram, landCells);
        ApplyLandMapping(rgba, inside, paper, land, water, waterTone, scratch);
        return new DarkStyleInfo(true, landFraction, paper, land, dropped, waterFraction);
    }

    // scratch 為 null＝照舊新配；兩者都是全 0。
    private static byte[] NewCells(MapScratch? scratch) => scratch?.TakeBytes(Grid * Grid) ?? new byte[Grid * Grid];

    private static int[] NewCellIndices(MapScratch? scratch) => scratch?.TakeInts(Grid * Grid) ?? new int[Grid * Grid];

    /// <summary>原圖亮度→Water（0）～Seabed（1）之間的位置；以水格的中位亮度為基準。沒有水回 null。</summary>
    private static float[]? WaterTone(MapWaterMask? water, byte[] cellLuma)
    {
        if (water is null) return null;

        Span<int> histogram = stackalloc int[256];
        var count = 0;
        for (var cell = 0; cell < water.Cells.Length; cell++) {
            if (water.Cells[cell] == 0) continue;
            histogram[cellLuma[cell]]++;
            count++;
        }

        var median = Median(histogram, count);
        var tone = new float[256];
        for (var luma = 0; luma < 256; luma++) tone[luma] = Math.Clamp(WaterBase + (luma - median) * WaterDetailScale, 0.0f, 1.0f);
        return tone;
    }

    private static void WritePixel(byte[] rgba, int index, float gray, float waterAmount, float waterTone)
    {
        if (waterAmount <= 0.0f) {
            rgba[index] = rgba[index + 1] = rgba[index + 2] = (byte)Math.Clamp((int)(gray + 0.5f), 0, 255);
            return;
        }

        var color = Vector3.Lerp(MapDarkPalette.Water, MapDarkPalette.Seabed, waterTone);
        color = Vector3.Lerp(new Vector3(gray), color, waterAmount);
        rgba[index] = (byte)Math.Clamp((int)(color.X + 0.5f), 0, 255);
        rgba[index + 1] = (byte)Math.Clamp((int)(color.Y + 0.5f), 0, 255);
        rgba[index + 2] = (byte)Math.Clamp((int)(color.Z + 0.5f), 0, 255);
    }

    private static int Luma(byte[] rgba, int index) => (rgba[index] * 54 + rgba[index + 1] * 183 + rgba[index + 2] * 19) >> 8;

    private static int ArgMax(ReadOnlySpan<int> histogram)
    {
        var best = 0;
        for (var level = 1; level < histogram.Length; level++) {
            if (histogram[level] > histogram[best]) best = level;
        }

        return best;
    }

    private static int Median(ReadOnlySpan<int> histogram, int count)
    {
        var half = (count + 1) / 2;
        var seen = 0;
        for (var level = 0; level < histogram.Length; level++) {
            seen += histogram[level];
            if (seen >= half) return level;
        }

        return histogram.Length - 1;
    }

    // 牆格：一半以上的像素比紙色暗很多（懸崖陰影、外框）或亮很多（羊皮紙主城圖上的白色陸地）。
    private static Sheet ClassifyCells(byte[] rgba, int paper, int darkThreshold, byte[] wall, byte[] cellLuma)
    {
        var sheet = new Sheet(Grid, Grid, -1, -1);
        for (var cellY = 0; cellY < Grid; cellY++)
        for (var cellX = 0; cellX < Grid; cellX++) {
            int walls = 0, sum = 0, count = 0;
            for (var dy = 0; dy < Cell; dy++) {
                var row = ((cellY * Cell + dy) * Size + cellX * Cell) * 4;
                for (var dx = 0; dx < Cell; dx++) {
                    var index = row + dx * 4;
                    if (rgba[index + 3] == 0) continue;
                    var luma = Luma(rgba, index);
                    sum += luma;
                    count++;
                    if (luma < paper - darkThreshold || luma > paper + WallBrightThreshold) walls++;
                }
            }

            var cell = cellY * Grid + cellX;
            wall[cell] = (byte)(walls * 2 >= Cell * Cell ? 1 : 0);
            cellLuma[cell] = (byte)(count == 0 ? paper : sum / count);
            if (count > 0) sheet = sheet.Include(cellX, cellY);
        }

        return sheet;
    }

    /// <summary>不透明像素所在的格子範圍（含兩端）。羊皮紙比整張圖小的地圖（周圍透明）以這張紙的邊為「圖邊」。</summary>
    private readonly record struct Sheet(int X0, int Y0, int X1, int Y1)
    {
        public Sheet Include(int x, int y) => new(Math.Min(X0, x), Math.Min(Y0, y), Math.Max(X1, x), Math.Max(Y1, y));

        public int Depth(int x, int y) => Math.Min(Math.Min(x - X0, y - Y0), Math.Min(X1 - x, Y1 - y));
    }

    // 先去掉一格寬的細線（羊皮紙外框），再用閉運算補上出口道路切開的缺口，最後從圖邊淹水：淹不到的就是陸地（含牆）。
    private static byte[] FindEnclosedCells(byte[] wall, Sheet sheet, MapScratch? cells, out int seedDepth)
    {
        var opened = Open2x2(wall, cells);

        const int padded = Grid + 2 * ClosingRadius;
        var buffer = cells?.TakeBytes(padded * padded) ?? new byte[padded * padded];
        var scratch = cells?.TakeBytes(padded * padded) ?? new byte[padded * padded];
        for (var y = 0; y < Grid; y++) {
            Array.Copy(opened, y * Grid, buffer, (y + ClosingRadius) * padded + ClosingRadius, Grid);
        }

        SquareFilter(buffer, scratch, padded, ClosingRadius, erode: false);
        SquareFilter(buffer, scratch, padded, ClosingRadius, erode: true);

        var reached = NewCells(cells);
        var queue = NewCellIndices(cells);
        int head = 0, tail = 0;

        // 從最外圈開始淹；淹完幾乎整張都還是「陸地」＝最外圈被羊皮紙外框整圈擋住，就往內一圈加種子再淹，外框那幾圈算圖外。
        for (seedDepth = 0; seedDepth < MaxSeedDepth; seedDepth++) {
            int left = sheet.X0 + seedDepth, right = sheet.X1 - seedDepth, top = sheet.Y0 + seedDepth, bottom = sheet.Y1 - seedDepth;
            if (left > right || top > bottom) break;

            for (var x = left; x <= right; x++) {
                Seed(x, top);
                Seed(x, bottom);
            }

            for (var y = top; y <= bottom; y++) {
                Seed(left, y);
                Seed(right, y);
            }

            while (head < tail) {
                var cell = queue[head++];
                int x = cell % Grid, y = cell / Grid;
                if (x > 0) Seed(x - 1, y);
                if (x < Grid - 1) Seed(x + 1, y);
                if (y > 0) Seed(x, y - 1);
                if (y < Grid - 1) Seed(x, y + 1);
            }

            var interior = Math.Max(right - left - 1, 0) * Math.Max(bottom - top - 1, 0);
            var unreachedInterior = interior - CountReached(reached, left + 1, top + 1, right - 1, bottom - 1);
            if (unreachedInterior <= interior * SeedStopLandFraction) break;
        }

        var inside = NewCells(cells);
        for (var y = sheet.Y0; y <= sheet.Y1; y++)
        for (var x = sheet.X0; x <= sheet.X1; x++) {
            var cell = y * Grid + x;
            inside[cell] = (byte)(reached[cell] == 0 && sheet.Depth(x, y) > seedDepth ? 1 : 0);
        }

        return inside;

        void Seed(int x, int y)
        {
            var cell = y * Grid + x;
            if (reached[cell] != 0) return;
            if (buffer[(y + ClosingRadius) * padded + x + ClosingRadius] != 0) return;
            reached[cell] = 1;
            queue[tail++] = cell;
        }
    }

    private static int CountReached(byte[] reached, int left, int top, int right, int bottom)
    {
        var count = 0;
        for (var y = top; y <= bottom; y++)
        for (var x = left; x <= right; x++) {
            count += reached[y * Grid + x];
        }

        return count;
    }

    private static byte[] Open2x2(byte[] wall, MapScratch? scratch)
    {
        var eroded = NewCells(scratch);
        for (var y = 0; y < Grid - 1; y++)
        for (var x = 0; x < Grid - 1; x++) {
            var cell = y * Grid + x;
            eroded[cell] = (byte)(wall[cell] & wall[cell + 1] & wall[cell + Grid] & wall[cell + Grid + 1]);
        }

        var opened = NewCells(scratch);
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            var cell = y * Grid + x;
            var value = eroded[cell];
            if (x > 0) value |= eroded[cell - 1];
            if (y > 0) value |= eroded[cell - Grid];
            if (x > 0 && y > 0) value |= eroded[cell - Grid - 1];
            opened[cell] = value;
        }

        return opened;
    }

    // 正方形結構元素的膨脹／侵蝕（可分離，滑動計數）。範圍外一律當 0：侵蝕在邊上會吃掉，與 scipy 的 border_value=0 相同。
    private static void SquareFilter(byte[] data, byte[] scratch, int width, int radius, bool erode)
    {
        var window = 2 * radius + 1;
        for (var pass = 0; pass < 2; pass++) {
            var source = pass == 0 ? data : scratch;
            var target = pass == 0 ? scratch : data;
            var stride = pass == 0 ? 1 : width;
            var lineStride = pass == 0 ? width : 1;

            for (var line = 0; line < width; line++) {
                var count = 0;
                for (var k = 0; k < radius && k < width; k++) count += source[line * lineStride + k * stride];

                for (var i = 0; i < width; i++) {
                    if (i + radius < width) count += source[line * lineStride + (i + radius) * stride];
                    if (i - radius - 1 >= 0) count -= source[line * lineStride + (i - radius - 1) * stride];
                    target[line * lineStride + i * stride] = (byte)(erode ? (count == window ? 1 : 0) : (count > 0 ? 1 : 0));
                }
            }
        }
    }

    // 丟掉不是陸地的封閉區：沒有 5×5 格厚的核心（細線）、空心的長框（羊皮紙外框）、貼著圖邊的小碎片、上方置中的標題橫幅。
    // edgeBand ≥ 0（只有前景的地圖）：八成以上落在紙邊這幾格內的封閉區也丟（外框與內側的暗角）。
    private static int DropDecorations(byte[] inside, Sheet sheet, int edgeBand, MapScratch? cells)
    {
        var core = NewCells(cells);
        inside.CopyTo(core, 0);
        var scratch = NewCells(cells);
        SquareFilter(core, scratch, Grid, CoreRadius, erode: true);

        var labels = NewCellIndices(cells);
        var queue = NewCellIndices(cells);
        var dropped = 0;
        var label = 0;

        for (var start = 0; start < inside.Length; start++) {
            if (inside[start] == 0 || labels[start] != 0) continue;

            label++;
            int head = 0, tail = 0, area = 0, edgeCells = 0;
            int minX = Grid, minY = Grid, maxX = -1, maxY = -1;
            var hasCore = false;
            labels[start] = label;
            queue[tail++] = start;

            while (head < tail) {
                var cell = queue[head++];
                int x = cell % Grid, y = cell / Grid;
                area++;
                hasCore |= core[cell] != 0;
                if (edgeBand >= 0 && sheet.Depth(x, y) <= edgeBand) edgeCells++;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);

                if (x > 0) Visit(cell - 1);
                if (x < Grid - 1) Visit(cell + 1);
                if (y > 0) Visit(cell - Grid);
                if (y < Grid - 1) Visit(cell + Grid);
            }

            var hugsEdge = edgeBand >= 0 && edgeCells >= area * 0.8f;
            if (!hugsEdge && !IsDecoration(area, minX, minY, maxX, maxY, hasCore, sheet)) continue;

            dropped++;
            for (var i = 0; i < tail; i++) inside[queue[i]] = 0;

            void Visit(int next)
            {
                if (inside[next] == 0 || labels[next] != 0) return;
                labels[next] = label;
                queue[tail++] = next;
            }
        }

        return dropped;
    }

    private static bool IsDecoration(int area, int minX, int minY, int maxX, int maxY, bool hasCore, Sheet sheet)
    {
        if (!hasCore) return true;

        var width = maxX - minX + 1;
        var height = maxY - minY + 1;
        if (area < width * height * 0.08f) return true;

        var margin = Grid * 3 / 100;
        var touchesEdge = minX < sheet.X0 + margin || minY < sheet.Y0 + margin || maxX > sheet.X1 - margin || maxY > sheet.Y1 - margin;
        if (touchesEdge && area < Grid * Grid * 0.003f) return true;

        var sheetWidth = sheet.X1 - sheet.X0 + 1;
        var sheetHeight = sheet.Y1 - sheet.Y0 + 1;
        var centerX = (minX + maxX) / 2.0f - sheet.X0;
        var centerY = (minY + maxY) / 2.0f - sheet.Y0;
        return height <= sheetHeight * 0.12f && width >= sheetWidth * 0.10f && width <= sheetWidth * 0.50f
               && centerX >= sheetWidth * 0.40f && centerX <= sheetWidth * 0.60f && centerY < sheetHeight * 0.35f;
    }

    private static void ApplyLandMapping(byte[] rgba, byte[] inside, int paper, int land, MapWaterMask? water, float[]? waterTone, MapScratch? scratch)
    {
        Span<float> insideTone = stackalloc float[256];
        Span<float> outsideTone = stackalloc float[256];
        for (var luma = 0; luma < 256; luma++) {
            var delta = luma - land;
            insideTone[luma] = delta > 0 ? LandLevel + MathF.Min(delta * 0.8f, LandHighlightMax) : MathF.Max(LandLevel + delta * 0.5f, BlockedLevel);
            outsideTone[luma] = BackgroundLevel + MathF.Min(Math.Abs(luma - paper) * OutsideDetailScale, OutsideDetailMax);
        }

        var smooth = SmoothInside(inside, scratch);

        var cell0 = new int[Size];
        var cell1 = new int[Size];
        var weight = new float[Size];
        for (var p = 0; p < Size; p++) {
            var f = (p + 0.5f) / Cell - 0.5f;
            var c0 = (int)MathF.Floor(f);
            var w = f - c0;
            if (c0 < 0) {
                c0 = 0;
                w = 0;
            }

            cell0[p] = c0;
            cell1[p] = Math.Min(c0 + 1, Grid - 1);
            weight[p] = w;
        }

        for (var y = 0; y < Size; y++) {
            var row0 = cell0[y] * Grid;
            var row1 = cell1[y] * Grid;
            var wy = weight[y];

            for (var x = 0; x < Size; x++) {
                var index = (y * Size + x) * 4;
                if (rgba[index + 3] == 0) continue;

                var wx = weight[x];
                var top = smooth[row0 + cell0[x]] + (smooth[row0 + cell1[x]] - smooth[row0 + cell0[x]]) * wx;
                var bottom = smooth[row1 + cell0[x]] + (smooth[row1 + cell1[x]] - smooth[row1 + cell0[x]]) * wx;
                var amount = top + (bottom - top) * wy;

                var luma = Luma(rgba, index);
                var tone = outsideTone[luma] + (insideTone[luma] - outsideTone[luma]) * amount;
                var rim = Math.Clamp(1.0f - MathF.Abs(amount - 0.5f) * 4.0f, 0.0f, 1.0f);
                tone += rim * (RimLevel - tone) * RimStrength;

                WritePixel(rgba, index, tone, water?.AmountAt(x, y) ?? 0.0f, waterTone?[luma] ?? 0.0f);
            }
        }
    }

    // 3×3 平均（範圍外取最近的格），陸地邊界才不會是 4 像素一階的鋸齒。
    private static float[] SmoothInside(byte[] inside, MapScratch? scratch)
    {
        var smooth = scratch?.TakeFloats(Grid * Grid) ?? new float[Grid * Grid];
        for (var y = 0; y < Grid; y++)
        for (var x = 0; x < Grid; x++) {
            var sum = 0;
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++) {
                sum += inside[Math.Clamp(y + dy, 0, Grid - 1) * Grid + Math.Clamp(x + dx, 0, Grid - 1)];
            }

            smooth[y * Grid + x] = sum / 9.0f;
        }

        return smooth;
    }

    // 判不出陸地時：亮度依 2%～98% 分位拉成底色到陸地灰。
    private static void ApplyFallback(byte[] rgba, ReadOnlySpan<int> histogram, int opaque, MapWaterMask? water, float[]? waterTone)
    {
        int low = 0, high = 255, seen = 0;
        for (var level = 0; level < 256; level++) {
            seen += histogram[level];
            if (seen < opaque * 0.02f) low = level + 1;
            if (seen < opaque * 0.98f) high = level + 1;
        }

        high = Math.Max(high, low + 1);

        Span<byte> tones = stackalloc byte[256];
        for (var luma = 0; luma < 256; luma++) {
            var t = Math.Clamp((luma - low) / (float)(high - low), 0.0f, 1.0f);
            tones[luma] = (byte)(BackgroundLevel + MathF.Pow(t, 1.5f) * (LandLevel - BackgroundLevel) + 0.5f);
        }

        for (var index = 0; index < rgba.Length; index += 4) {
            if (rgba[index + 3] == 0) continue;
            var luma = Luma(rgba, index);
            var pixel = index / 4;
            WritePixel(rgba, index, tones[luma], water?.AmountAt(pixel % Size, pixel / Size) ?? 0.0f, waterTone?[luma] ?? 0.0f);
        }
    }

    /// <summary>
    /// 色相、飽和度不變，只把 HSL 亮度拉到對 #141414 底與水面（<see cref="MapDarkPalette.Water"/>）都至少 4.5:1（WCAG 對比）；已經夠亮的原樣回傳。
    /// </summary>
    public static Vector3 LiftForDarkBackground(Vector3 rgb)
    {
        const float minimumContrast = 4.5f;
        var backgroundLuminance = MathF.Max(RelativeLuminance(new Vector3(BackgroundLevel / 255.0f)), RelativeLuminance(MapDarkPalette.Water / 255.0f));
        var targetLuminance = minimumContrast * (backgroundLuminance + 0.05f) - 0.05f;
        if (RelativeLuminance(rgb) >= targetLuminance) return rgb;

        RgbToHsl(rgb, out var hue, out var saturation, out var lightness);
        float low = lightness, high = 1.0f;
        for (var iteration = 0; iteration < 12; iteration++) {
            var middle = (low + high) / 2.0f;
            if (RelativeLuminance(HslToRgb(hue, saturation, middle)) >= targetLuminance) high = middle;
            else low = middle;
        }

        return HslToRgb(hue, saturation, high);
    }

    public static float RelativeLuminance(Vector3 rgb) => 0.2126f * Linear(rgb.X) + 0.7152f * Linear(rgb.Y) + 0.0722f * Linear(rgb.Z);

    private static float Linear(float channel) => channel <= 0.04045f ? channel / 12.92f : MathF.Pow((channel + 0.055f) / 1.055f, 2.4f);

    private static void RgbToHsl(Vector3 rgb, out float hue, out float saturation, out float lightness)
    {
        var max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        var min = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
        lightness = (max + min) / 2.0f;
        var chroma = max - min;

        if (chroma <= 0.0f) {
            hue = 0.0f;
            saturation = 0.0f;
            return;
        }

        saturation = chroma / (1.0f - MathF.Abs(2.0f * lightness - 1.0f));
        if (max == rgb.X) hue = (rgb.Y - rgb.Z) / chroma % 6.0f;
        else if (max == rgb.Y) hue = (rgb.Z - rgb.X) / chroma + 2.0f;
        else hue = (rgb.X - rgb.Y) / chroma + 4.0f;

        if (hue < 0.0f) hue += 6.0f;
    }

    private static Vector3 HslToRgb(float hue, float saturation, float lightness)
    {
        var chroma = (1.0f - MathF.Abs(2.0f * lightness - 1.0f)) * saturation;
        var second = chroma * (1.0f - MathF.Abs(hue % 2.0f - 1.0f));
        var offset = lightness - chroma / 2.0f;

        var (r, g, b) = (int)hue switch
        {
            0 => (chroma, second, 0.0f),
            1 => (second, chroma, 0.0f),
            2 => (0.0f, chroma, second),
            3 => (0.0f, second, chroma),
            4 => (second, 0.0f, chroma),
            _ => (chroma, 0.0f, second),
        };

        return new Vector3(Math.Clamp(r + offset, 0.0f, 1.0f), Math.Clamp(g + offset, 0.0f, 1.0f), Math.Clamp(b + offset, 0.0f, 1.0f));
    }
}

/// <summary>深色轉換的結果摘要（給記錄檔與離線探針）。LandLuma 在退回時是 -1；WaterFraction 是判成水的格子比例（沒有水＝0）。</summary>
public readonly record struct DarkStyleInfo(bool LandDetected, float LandFraction, int PaperLevel, int LandLuma, int DroppedRegions, float WaterFraction);
