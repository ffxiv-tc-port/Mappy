using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mappy.MapRenderer;

/// <summary>
/// 世界座標（X, Z）↔ 地圖貼圖像素（2048×2048）的換算。純值型別：在繪製執行緒抄快照，背景執行緒照用。
/// 契約：texel＝(world − Offset)×Scale＋1024；Offset 是 AgentMap 的 SelectedOffsetX/Y（＝Map 表 OffsetX/Y 取負），Scale＝SizeFactor÷100。
/// </summary>
public readonly record struct MapTexelTransform(float Scale, float OffsetX, float OffsetZ)
{
    public const int Size = 2048;
    private const float Center = Size / 2.0f;

    public bool IsValid => Scale > 0.0f && float.IsFinite(Scale) && float.IsFinite(OffsetX) && float.IsFinite(OffsetZ);

    public Vector2 WorldToTexel(float worldX, float worldZ) => new((worldX - OffsetX) * Scale + Center, (worldZ - OffsetZ) * Scale + Center);

    public Vector2 TexelToWorld(float texelX, float texelY) => new((texelX - Center) / Scale + OffsetX, (texelY - Center) / Scale + OffsetZ);

    /// <summary>整張貼圖蓋到的世界範圍（X, Z）。</summary>
    public (Vector2 Min, Vector2 Max) WorldBounds => (TexelToWorld(0, 0), TexelToWorld(Size, Size));
}

/// <summary>
/// vnavmesh <c>NavmeshBitmap</c> 的 1 位元可走圖（BMP）。建好之後不再改寫，可跨執行緒共用。
/// 慣例：位元 1＝擋住；第 0 列＝MinZ（北）；每位元組最高位＝最左；每列補齊到 4 位元組。
/// BMP 裡沒有世界原點，MinX／MinZ 一律跟著 IPC 回傳值或快取旁的小檔走。
/// </summary>
public sealed class NavBitmap
{
    public const int HeaderBytes = 62;
    public const int MaxSide = 8192;
    private const uint WalkablePalette = 0x00000000u;
    private const uint BlockedPalette = 0xFFFF7F00u;

    public float MinX { get; }
    public float MinZ { get; }
    public float PixelSize { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] Bits { get; }

    public NavBitmap(float minX, float minZ, float pixelSize, int width, int height, byte[] bits)
    {
        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide) throw new ArgumentOutOfRangeException(nameof(width), $"{width}×{height}");
        MinX = minX;
        MinZ = minZ;
        PixelSize = pixelSize;
        Width = width;
        Height = height;
        Stride = StrideOf(width);
        if (bits.Length != Stride * height) throw new ArgumentException($"位元組數 {bits.Length} ≠ {Stride}×{height}", nameof(bits));
        Bits = bits;
    }

    public float MaxX => MinX + Width * PixelSize;
    public float MaxZ => MinZ + Height * PixelSize;

    public static int StrideOf(int width) => ((width + 31) >> 5) << 2;

    public bool IsWalkable(int x, int z)
        => (uint)x < (uint)Width && (uint)z < (uint)Height && (Bits[z * Stride + (x >> 3)] & (0x80 >> (x & 7))) == 0;

    /// <summary>這個世界座標所在的像素、以及周圍 <paramref name="radius"/> 格內有沒有可走的。</summary>
    public bool IsWalkableNear(float worldX, float worldZ, int radius)
    {
        var x = (int)MathF.Floor((worldX - MinX) / PixelSize);
        var z = (int)MathF.Floor((worldZ - MinZ) / PixelSize);
        for (var dz = -radius; dz <= radius; dz++)
        for (var dx = -radius; dx <= radius; dx++) {
            if (IsWalkable(x + dx, z + dz)) return true;
        }

        return false;
    }

    public int CountWalkable()
    {
        var count = 0;
        for (var z = 0; z < Height; z++)
        for (var x = 0; x < Width; x++) {
            if (IsWalkable(x, z)) count++;
        }

        return count;
    }

    /// <summary>
    /// 驗 vnavmesh 寫出的 BMP 並讀成點陣。任何一欄不符回 null 並給原因（不擲）。
    /// <paramref name="min"/>／<paramref name="max"/> 是同一次 IPC 回傳的界線；只驗格式時傳 null（例：快取，界線另存）。
    /// </summary>
    public static NavBitmap? TryParse(ReadOnlySpan<byte> file, float pixelSize, Vector2 origin, Vector2? max, out string failure)
    {
        failure = Validate(file, pixelSize, origin, max, out var width, out var height);
        if (failure.Length != 0) return null;

        return new NavBitmap(origin.X, origin.Y, pixelSize, width, height, file.Slice(HeaderBytes, StrideOf(width) * height).ToArray());
    }

    private static string Validate(ReadOnlySpan<byte> file, float pixelSize, Vector2 origin, Vector2? max, out int width, out int height)
    {
        width = height = 0;
        if (!(pixelSize > 0.0f) || !float.IsFinite(pixelSize)) return $"像素大小 {pixelSize} 不合法";
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y)) return "界線不是有限數";
        if (max is { } upper && !(origin.X < upper.X && origin.Y < upper.Y)) return $"界線 ({origin.X},{origin.Y})～({upper.X},{upper.Y}) 不是由小到大（退化輸出）";
        if (file.Length < HeaderBytes) return $"檔案只有 {file.Length} 位元組";
        if (file[0] != (byte)'B' || file[1] != (byte)'M') return "不是 BMP（magic 不符）";

        var fileSize = BinaryPrimitives.ReadInt32LittleEndian(file[2..]);
        var offBits = BinaryPrimitives.ReadInt32LittleEndian(file[10..]);
        var infoSize = BinaryPrimitives.ReadInt32LittleEndian(file[14..]);
        width = BinaryPrimitives.ReadInt32LittleEndian(file[18..]);
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(file[22..]);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(file[26..]);
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(file[28..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(file[30..]);
        var resolutionX = BinaryPrimitives.ReadInt32LittleEndian(file[38..]);
        var resolutionY = BinaryPrimitives.ReadInt32LittleEndian(file[42..]);
        var palette0 = BinaryPrimitives.ReadUInt32LittleEndian(file[54..]);
        var palette1 = BinaryPrimitives.ReadUInt32LittleEndian(file[58..]);

        if (offBits != HeaderBytes || infoSize != 40) return $"檔頭長度不符（OffBits={offBits}、biSize={infoSize}）";
        if (width <= 0 || rawHeight >= 0) return $"寬 {width}、高 {rawHeight}：不是由上往下的點陣（退化輸出）";
        height = -rawHeight;
        if (width > MaxSide || height > MaxSide) return $"{width}×{height} 超過上限 {MaxSide}";
        if (planes != 1 || bitCount != 1 || compression != 0) return $"格式不符（planes={planes}、bpp={bitCount}、壓縮={compression}）";

        var expectedResolution = (int)(1024 * (1.0f / pixelSize));
        if (resolutionX != expectedResolution || resolutionY != expectedResolution) return $"解析度 {resolutionX}／{resolutionY} 不是 {expectedResolution}（像素 {pixelSize}）";
        if (palette0 != WalkablePalette || palette1 != BlockedPalette) return $"調色盤 {palette0:X8}／{palette1:X8} 不符";

        var expectedSize = HeaderBytes + (long)StrideOf(width) * height;
        if (fileSize != expectedSize || file.Length != expectedSize) return $"檔長 {file.Length}（檔頭寫 {fileSize}）不是 {expectedSize}";

        // 像素不是 2 的冪時寬高和「界線÷像素」會差一格；擺放只用 origin＋寬×像素。
        if (max is { } bound && (MathF.Abs(width - (bound.X - origin.X) / pixelSize) > 1.01f || MathF.Abs(height - (bound.Y - origin.Y) / pixelSize) > 1.01f)) {
            return $"寬高 {width}×{height} 和界線換算對不上";
        }

        return string.Empty;
    }

    /// <summary>寫成和 vnavmesh 同格式的 BMP（磁碟快取用；讀回走同一支 <see cref="TryParse"/>）。</summary>
    public byte[] ToBmp()
    {
        var file = new byte[HeaderBytes + Bits.Length];
        var resolution = (int)(1024 * (1.0f / PixelSize));
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(18), Width);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(22), -Height);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(28), 1);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(38), resolution);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(42), resolution);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(54), WalkablePalette);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(58), BlockedPalette);
        Bits.CopyTo(file.AsSpan(HeaderBytes));
        return file;
    }
}

/// <summary>
/// 導航網格地形的純計算：像素大小、累積（OR）、裁到地圖範圍、重新取樣成地圖貼圖。不碰 Dalamud 服務，可離線測。
/// 三色與牆線照 BMR <c>TerrainTexels.Fill</c>（可走／擋住且上下左右有可走＝牆線／擋住）；改規則要和 BMR 一起看。
/// </summary>
public static class NavTerrainMath
{
    public const int Size = MapTexelTransform.Size;

    /// <summary>2^round(log2(100÷SizeFactor))：和地圖貼圖約一比一，又讓 vnavmesh 的界線落在整數格上。不合法回 0。</summary>
    public static float PixelSizeFor(float scale)
    {
        if (!(scale > 0.0f) || !float.IsFinite(scale)) return 0.0f;
        var exponent = (int)MathF.Round(MathF.Log2(1.0f / scale));
        return MathF.Pow(2.0f, Math.Clamp(exponent, -6, 6));
    }

    /// <summary>
    /// 兩張同像素大小的點陣取可走區聯集，結果裁到地圖貼圖蓋到的世界範圍（外擴到整數格）。
    /// <paramref name="previous"/> 為 null 時只裁切。原點沒對齊到同一組格線（不該發生）時丟掉舊的、只留新的。
    /// 裁完沒有任何範圍回 null。
    /// </summary>
    public static NavBitmap? Merge(NavBitmap? previous, NavBitmap next, MapTexelTransform transform)
    {
        var pixel = next.PixelSize;
        if (previous is not null && (previous.PixelSize != pixel || !IsAligned(previous.MinX - next.MinX, pixel) || !IsAligned(previous.MinZ - next.MinZ, pixel))) {
            previous = null;
        }

        var minX = previous is null ? next.MinX : MathF.Min(previous.MinX, next.MinX);
        var minZ = previous is null ? next.MinZ : MathF.Min(previous.MinZ, next.MinZ);
        var maxX = previous is null ? next.MaxX : MathF.Max(previous.MaxX, next.MaxX);
        var maxZ = previous is null ? next.MaxZ : MathF.Max(previous.MaxZ, next.MaxZ);

        var (mapMin, mapMax) = transform.WorldBounds;
        minX = MathF.Max(minX, next.MinX + MathF.Floor((mapMin.X - next.MinX) / pixel) * pixel);
        minZ = MathF.Max(minZ, next.MinZ + MathF.Floor((mapMin.Y - next.MinZ) / pixel) * pixel);
        maxX = MathF.Min(maxX, next.MinX + MathF.Ceiling((mapMax.X - next.MinX) / pixel) * pixel);
        maxZ = MathF.Min(maxZ, next.MinZ + MathF.Ceiling((mapMax.Y - next.MinZ) / pixel) * pixel);

        var width = (int)MathF.Round((maxX - minX) / pixel);
        var height = (int)MathF.Round((maxZ - minZ) / pixel);
        if (width <= 0 || height <= 0) return null;

        width = Math.Min(width, NavBitmap.MaxSide);
        height = Math.Min(height, NavBitmap.MaxSide);
        var stride = NavBitmap.StrideOf(width);
        var bits = new byte[stride * height];
        Array.Fill(bits, (byte)0xFF);

        var merged = new NavBitmap(minX, minZ, pixel, width, height, bits);
        if (previous is not null) CopyWalkable(previous, merged);
        CopyWalkable(next, merged);
        return merged;
    }

    private static bool IsAligned(float delta, float pixel)
    {
        var cells = delta / pixel;
        return MathF.Abs(cells - MathF.Round(cells)) < 1e-3f;
    }

    private static void CopyWalkable(NavBitmap source, NavBitmap target)
    {
        var offsetX = (int)MathF.Round((source.MinX - target.MinX) / source.PixelSize);
        var offsetZ = (int)MathF.Round((source.MinZ - target.MinZ) / source.PixelSize);
        for (var z = 0; z < source.Height; z++) {
            var targetZ = z + offsetZ;
            if ((uint)targetZ >= (uint)target.Height) continue;

            for (var x = 0; x < source.Width; x++) {
                var targetX = x + offsetX;
                if ((uint)targetX >= (uint)target.Width || !source.IsWalkable(x, z)) continue;
                target.Bits[targetZ * target.Stride + (targetX >> 3)] &= (byte)~(0x80 >> (targetX & 7));
            }
        }
    }

    /// <summary>
    /// 最近點取樣到 2048×2048 的地圖貼圖座標，回傳每格 1＝可走、0＝不可走（含點陣外）。
    /// 和官方底圖同尺寸同位置，迷霧與標記照舊疊在上面。
    /// </summary>
    public static byte[] SampleWalkable(NavBitmap bitmap, MapTexelTransform transform) => SampleWalkable(bitmap, transform, null);

    /// <summary>同上；輸出向 <paramref name="scratch"/> 借（null＝新配）。只寫可走的 1，靠借來的陣列是全 0。</summary>
    public static byte[] SampleWalkable(NavBitmap bitmap, MapTexelTransform transform, MapScratch? scratch)
    {
        var walk = scratch?.TakeBytes(Size * Size) ?? new byte[Size * Size];
        var columns = new int[Size];
        for (var texelX = 0; texelX < Size; texelX++) {
            columns[texelX] = (int)MathF.Floor((transform.TexelToWorld(texelX + 0.5f, 0).X - bitmap.MinX) / bitmap.PixelSize);
        }

        for (var texelY = 0; texelY < Size; texelY++) {
            var z = (int)MathF.Floor((transform.TexelToWorld(0, texelY + 0.5f).Y - bitmap.MinZ) / bitmap.PixelSize);
            if ((uint)z >= (uint)bitmap.Height) continue;

            var row = texelY * Size;
            for (var texelX = 0; texelX < Size; texelX++) {
                if (bitmap.IsWalkable(columns[texelX], z)) walk[row + texelX] = 1;
            }
        }

        return walk;
    }

    /// <summary>
    /// 可走格→陸地灰、牆線（不可走且上下左右有可走）→亮灰、其餘→深色底，全部不透明。
    /// 擋住的地方刻意和圖外同色（不用 BMR 的擋住灰）：地圖上不會出現「地形圖範圍」的矩形邊界。
    /// 有水遮罩時，水裡的可走格（水底、可游泳的水面）畫成 Seabed、水裡的其餘格畫成 Water；牆線不變。
    /// </summary>
    public static byte[] Colorize(ReadOnlySpan<byte> walk, MapWaterMask? water = null) => Colorize(walk, water, GC.AllocateUninitializedArray<byte>(Size * Size * 4));

    /// <summary>同上，寫進呼叫端給的 2048×2048 RGBA（每個像素都覆寫）並回傳它。</summary>
    public static byte[] Colorize(ReadOnlySpan<byte> walk, MapWaterMask? water, byte[] rgba)
    {
        if (walk.Length != Size * Size) throw new ArgumentException("需要 2048×2048", nameof(walk));
        if (rgba.Length != Size * Size * 4) throw new ArgumentException("需要 2048×2048 RGBA", nameof(rgba));

        var pixels = MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        var land = Opaque(MapDarkPalette.Land);
        var wall = Opaque(MapDarkPalette.Wall);
        var background = Opaque(MapDarkPalette.Background);

        for (var y = 0; y < Size; y++) {
            var row = y * Size;
            for (var x = 0; x < Size; x++) {
                var i = row + x;
                var walkable = walk[i] != 0;
                if (!walkable && (x > 0 && walk[i - 1] != 0 || x + 1 < Size && walk[i + 1] != 0 || y > 0 && walk[i - Size] != 0 || y + 1 < Size && walk[i + Size] != 0)) {
                    pixels[i] = wall;
                    continue;
                }

                var amount = water?.AmountAt(x, y) ?? 0.0f;
                pixels[i] = amount <= 0.0f ? walkable ? land : background
                    : walkable ? Blend(MapDarkPalette.Land, MapDarkPalette.Seabed, amount) : Blend(MapDarkPalette.Background, MapDarkPalette.Water, amount);
            }
        }

        return rgba;
    }

    public static byte[] Render(NavBitmap bitmap, MapTexelTransform transform, MapWaterMask? water = null) => Colorize(SampleWalkable(bitmap, transform), water);

    /// <summary>同上，全部用 <paramref name="scratch"/> 的暫存；回傳的就是 <see cref="MapScratch.Rgba"/>（歸還前要用完）。</summary>
    public static byte[] Render(NavBitmap bitmap, MapTexelTransform transform, MapWaterMask? water, MapScratch scratch)
        => Colorize(SampleWalkable(bitmap, transform, scratch), water, scratch.Rgba);

    // R8G8B8A8 的記憶體順序在小端 uint 裡是 ABGR。
    private static uint Opaque(byte gray) => 0xFF000000u | gray * 0x010101u;

    private static uint Blend(byte gray, Vector3 color, float amount)
    {
        var mixed = Vector3.Lerp(new Vector3(gray), color, amount);
        return 0xFF000000u | (uint)(mixed.Z + 0.5f) << 16 | (uint)(mixed.Y + 0.5f) << 8 | (uint)(mixed.X + 0.5f);
    }
}

/// <summary>磁碟快取 BMP 旁的小檔：點陣的世界原點（BMP 裡沒有）與點陣位元組的雜湊。</summary>
public readonly record struct NavTerrainCacheMeta(int Format, float MinX, float MinZ, float PixelSize, int Width, int Height, ulong BmpHash)
{
    public const int CurrentFormat = 1;

    public byte[] ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) {
            writer.WriteStartObject();
            writer.WriteNumber("Format", Format);
            writer.WriteNumber("MinX", MinX);
            writer.WriteNumber("MinZ", MinZ);
            writer.WriteNumber("PixelSize", PixelSize);
            writer.WriteNumber("Width", Width);
            writer.WriteNumber("Height", Height);
            writer.WriteString("BmpHash", BmpHash.ToString("X16", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>格式不符、缺欄位、數值不是有限數都回 null（不擲）。</summary>
    public static NavTerrainCacheMeta? TryParse(ReadOnlySpan<byte> json)
    {
        try {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var meta = new NavTerrainCacheMeta(
                root.GetProperty("Format").GetInt32(),
                root.GetProperty("MinX").GetSingle(),
                root.GetProperty("MinZ").GetSingle(),
                root.GetProperty("PixelSize").GetSingle(),
                root.GetProperty("Width").GetInt32(),
                root.GetProperty("Height").GetInt32(),
                ulong.Parse(root.GetProperty("BmpHash").GetString() ?? string.Empty, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            var finite = float.IsFinite(meta.MinX) && float.IsFinite(meta.MinZ) && float.IsFinite(meta.PixelSize);
            return meta.Format == CurrentFormat && finite ? meta : null;
        }
        catch (Exception) {
            return null;
        }
    }

    /// <summary>FNV-1a 64 位元：只用來發現「BMP 和小檔不是同一次寫的」，不是安全用途。</summary>
    public static ulong Hash(ReadOnlySpan<byte> data)
    {
        var hash = 0xCBF29CE484222325UL;
        foreach (var value in data) {
            hash ^= value;
            hash *= 0x100000001B3UL;
        }

        return hash;
    }
}
