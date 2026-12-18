using System;
using System.Collections.Generic;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The large arrays one decode hands back and takes again. A component's band arrays are needed only from its tier-1
/// until its wavelet has run, and the wavelet's spare buffer only during it, so the next component (in practice the
/// same size: the three of an RGB image share one geometry) reuses them instead of allocating its own. Before this a
/// 3-component image allocated its band storage three times over, every array on the large object heap. Nothing is
/// kept after the decode: this is one decode's free lists, not a pool, so an idle viewer holds no decoder memory.
/// <para>
/// A 5/3 component's arrays are integers and a 9/7 one's floats, and a codestream may mix the two (COC), so there is
/// one list of each; every caller knows which it needs.
/// </para>
/// </summary>
internal sealed class DecodeArrays
{
    /// <summary>The 5/3 path's: reversible band coefficients and the integer wavelet's spare.</summary>
    public FreeList<int> Integers { get; } = new();

    /// <summary>The 9/7 path's: dequantized band values and the float wavelet's spare.</summary>
    public FreeList<float> Reals { get; } = new();
}

/// <summary>One element type's arrays, handed back during a decode and taken again by exact length.</summary>
internal sealed class FreeList<T>
{
    private readonly List<T[]> _free = [];

    /// <summary>An array of exactly <paramref name="length"/>: a returned one when there is one, else a new one.</summary>
    /// <param name="zeroed">The caller reads cells it never wrote (tier-1 writes only non-zero coefficients).</param>
    public T[] Rent(int length, bool zeroed)
    {
        if (length == 0) return [];

        for (var i = _free.Count - 1; i >= 0; i--)
        {
            var array = _free[i];
            if (array.Length != length) continue;

            _free.RemoveAt(i);
            if (zeroed) array.AsSpan().Clear();
            return array;
        }

        return zeroed ? new T[length] : GC.AllocateUninitializedArray<T>(length);
    }

    /// <summary>Hands <paramref name="array"/> back for the rest of this decode. The caller no longer reads it.</summary>
    public void Return(T[] array)
    {
        if (array.Length > 0) _free.Add(array);
    }
}
