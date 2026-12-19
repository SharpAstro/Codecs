using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The large arrays one decode hands back and takes again. (From Level 7, Codecs #127, a component's bands are windows into
/// its one result plane and the wavelet reconstructs in it, so a decode rents just that plane per component; what follows
/// describes the separate band arrays and spare of Level 6, still the reference.) A component's band arrays are needed only from its tier-1
/// until its wavelet has run, and the wavelet's spare buffer only during it, so the next component (in practice the
/// same size: the three of an RGB image share one geometry) reuses them instead of allocating its own. Before this a
/// 3-component image allocated its band storage three times over, every array on the large object heap. Nothing is
/// kept after the decode unless the caller hands a <see cref="Jpeg2000Scratch"/> in: then these lists are the scratch's,
/// they outlive the decode for the next one, and the scratch says how much they may keep. Without one this is one
/// decode's free lists, not a pool, so an idle caller holds no decoder memory.
/// <para>
/// A 5/3 component's arrays are integers and a 9/7 one's floats, and a codestream may mix the two (COC), so there is
/// one list of each; every caller knows which it needs.
/// </para>
/// </summary>
internal sealed class DecodeArrays
{
    private long _stamp;

    public DecodeArrays()
    {
        Integers = new FreeList<int>(this);
        Reals = new FreeList<float>(this);
    }

    /// <summary>The 5/3 path's: reversible band coefficients and the integer wavelet's spare.</summary>
    public FreeList<int> Integers { get; }

    /// <summary>The 9/7 path's: dequantized band values and the float wavelet's spare.</summary>
    public FreeList<float> Reals { get; }

    /// <summary>What the two lists hold now, in bytes.</summary>
    public long Bytes => Integers.Bytes + Reals.Bytes;

    /// <summary>The order arrays were handed back in, across both lists, so <see cref="TrimTo"/> drops the oldest first.</summary>
    internal long NextStamp() => ++_stamp;

    /// <summary>
    /// Drops arrays, the longest-held first, until the lists hold at most <paramref name="maxBytes"/>. Only a
    /// <see cref="Jpeg2000Scratch"/> keeps its lists past a decode, and it trims them when the decode ends, never
    /// during it: within a decode every array the next component can take is kept, as before.
    /// </summary>
    public void TrimTo(long maxBytes)
    {
        while (Bytes > maxBytes)
        {
            if (Integers.OldestStamp <= Reals.OldestStamp) Integers.DropOldest();
            else Reals.DropOldest();
        }
    }

    /// <summary>Drops every array.</summary>
    public void Clear()
    {
        Integers.Clear();
        Reals.Clear();
    }
}

/// <summary>
/// One element type's arrays, handed back during a decode and taken again: by the smallest that is long enough, and at
/// most a quarter longer than asked. A longer array serves because every reader takes the image's own count of samples
/// (the band's or plane's area), never the array's length; the quarter bounds what a reuse can hold beyond its use, and
/// lets a scan's pages, a few percent apart in size, share one set of arrays.
/// </summary>
internal sealed class FreeList<T>(DecodeArrays owner) where T : unmanaged
{
    private readonly List<(T[] Array, long Stamp)> _free = [];

    /// <summary>What the list holds now, in bytes.</summary>
    public long Bytes { get; private set; }

    /// <summary>
    /// An array of at least <paramref name="length"/>: the shortest returned one up to a quarter longer when there is
    /// one, else a new one of exactly that length. Only the first <paramref name="length"/> elements are the caller's.
    /// </summary>
    /// <param name="zeroed">The caller reads cells it never wrote (tier-1 writes only non-zero coefficients).</param>
    public T[] Rent(int length, bool zeroed)
    {
        if (length == 0) return [];

        var longest = length + (long)length / MaxOvershootDivisor;
        var best = -1;
        for (var i = _free.Count - 1; i >= 0; i--)
        {
            var candidate = _free[i].Array.Length;
            if (candidate < length || candidate > longest) continue;
            if (best < 0 || candidate < _free[best].Array.Length) best = i;
        }

        if (best < 0) return zeroed ? new T[length] : GC.AllocateUninitializedArray<T>(length);

        var array = _free[best].Array;
        _free.RemoveAt(best);
        Bytes -= SizeOf(array);
        if (zeroed) array.AsSpan(0, length).Clear();
        return array;
    }

    /// <summary>A returned array serves a request at most a quarter shorter than itself.</summary>
    internal const int MaxOvershootDivisor = 4;

    /// <summary>Hands <paramref name="array"/> back. The caller no longer reads it.</summary>
    public void Return(T[] array)
    {
        if (array.Length == 0) return;

        _free.Add((array, owner.NextStamp()));
        Bytes += SizeOf(array);
    }

    /// <summary>When the longest-held array was handed back, or <see cref="long.MaxValue"/> when the list is empty.</summary>
    internal long OldestStamp
    {
        get
        {
            var oldest = long.MaxValue;
            foreach (var (_, stamp) in _free) oldest = Math.Min(oldest, stamp);
            return oldest;
        }
    }

    /// <summary>Drops the longest-held array.</summary>
    internal void DropOldest()
    {
        var oldest = 0;
        for (var i = 1; i < _free.Count; i++)
        {
            if (_free[i].Stamp < _free[oldest].Stamp) oldest = i;
        }

        Bytes -= SizeOf(_free[oldest].Array);
        _free.RemoveAt(oldest);
    }

    internal void Clear()
    {
        _free.Clear();
        Bytes = 0;
    }

    private static long SizeOf(T[] array) => (long)array.Length * Unsafe.SizeOf<T>();
}
