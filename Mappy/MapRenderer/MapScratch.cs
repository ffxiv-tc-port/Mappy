using System;
using System.Collections.Generic;
using System.Threading;

namespace Mappy.MapRenderer;

/// <summary>
/// 換圖背景工作（底圖混色、地形貼圖）的暫存陣列組，重複使用、不每次新配。
/// 契約：同一時間只借給一個工作——<see cref="Rent"/> 以 Interlocked 取走唯一的閒置組，借不到就給一組新的；
/// 用完 <see cref="Dispose"/> 歸還，之後不得再碰從它拿到的任何陣列（交給 CreateFromRaw 的要等它回來，它是同步複製）。
/// <see cref="TakeBytes"/>／<see cref="TakeInts"/>／<see cref="TakeFloats"/> 回傳全 0 的陣列（和 new 一樣），一次借用內每次都是不同的陣列；
/// <see cref="Rgba"/> 只有一張、內容未定義，呼叫端要整張覆寫，前一個用途用完才能給下一個。
/// </summary>
public sealed class MapScratch : IDisposable
{
    public const int Size = 2048;

    // 刻意不用 ArrayPool.Shared：16 MB 的陣列在 GC 修剪下留不留得住沒有保證。
    private static MapScratch? idle;
    private static int created;

    private readonly List<Shelf<byte>> byteShelves = [];
    private readonly List<Shelf<int>> intShelves = [];
    private readonly List<Shelf<float>> floatShelves = [];
    private byte[]? rgba;
    private int rented;

    private MapScratch()
    {
    }

    /// <summary>借不到閒置組而新建的累計組數，第一次借用也算（診斷用）。</summary>
    public static int CreatedCount => Volatile.Read(ref created);

    /// <summary>2048×2048 RGBA；內容未定義。</summary>
    public byte[] Rgba => rgba ??= GC.AllocateUninitializedArray<byte>(Size * Size * 4);

    public static MapScratch Rent()
    {
        var scratch = Interlocked.Exchange(ref idle, null);
        if (scratch is null) {
            Interlocked.Increment(ref created);
            scratch = new MapScratch();
        }

        scratch.rented = 1;
        foreach (var shelf in scratch.byteShelves) shelf.Reset();
        foreach (var shelf in scratch.intShelves) shelf.Reset();
        foreach (var shelf in scratch.floatShelves) shelf.Reset();
        return scratch;
    }

    /// <summary>歸還；閒置位置已有別組就把這組丟給 GC。重複呼叫無效。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref rented, 0) == 0) return;
        Interlocked.CompareExchange(ref idle, this, null);
    }

    public byte[] TakeBytes(int length) => Take(byteShelves, length);

    public int[] TakeInts(int length) => Take(intShelves, length);

    public float[] TakeFloats(int length) => Take(floatShelves, length);

    private static T[] Take<T>(List<Shelf<T>> shelves, int length)
    {
        foreach (var shelf in shelves) {
            if (shelf.Length == length) return shelf.Take();
        }

        var added = new Shelf<T>(length);
        shelves.Add(added);
        return added.Take();
    }

    private sealed class Shelf<T>(int length)
    {
        private readonly List<T[]> arrays = [];
        private int used;

        public int Length { get; } = length;

        public void Reset() => used = 0;

        public T[] Take()
        {
            if (used == arrays.Count) arrays.Add(new T[Length]);
            else Array.Clear(arrays[used]);
            return arrays[used++];
        }
    }
}
