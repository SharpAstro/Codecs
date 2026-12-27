using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The inverse discrete wavelet transform of T.800 Annex F: the reversible 5/3
/// filter in integers, and the irreversible 9/7 filter in single-precision floats.
/// <para>
/// Reconstruction climbs the resolutions: level 0's LL band is the starting
/// image, and each level up interleaves that image with the level's HL, LH and
/// HH bands and filters the result, first along rows and then along columns.
/// </para>
/// <para>
/// Everything is done in absolute coordinates. F.3.3's interleave places a
/// sample by the <em>parity</em> of its index on the resolution grid, so an
/// image whose origin is not at zero interleaves differently from one that is,
/// and a version of this that worked in widths and heights would decode a
/// correct-looking but shifted picture for any codestream with a non-zero
/// <c>XOsiz</c>.
/// </para>
/// <para>
/// <b>The columns are filtered a whole row at a time.</b> A lifting step updates
/// every sample of one parity from its two neighbours of the other, so down a
/// column it is "this row, less a multiple of the rows above and below", which is
/// the same arithmetic for every column at once: a vector operation over
/// contiguous rows rather than a strided walk down each column. The symmetric
/// extension needs no materialising there, because both filters are symmetric:
/// lifting a whole-sample-symmetric signal leaves it symmetric, so the sample
/// beyond an edge is always the current value of its mirror inside, and reading
/// the mirror row gives exactly what extending first would have. Walking each
/// column through a copied line was most of the wavelet's time, and the wavelet
/// was half of a lossy decode.
/// </para>
/// </summary>
internal static class InverseWavelet
{
    /// <summary>
    /// Reconstructs the tile-component's samples from its decoded subband
    /// coefficients, at the first <paramref name="resolutions"/> resolution
    /// levels: all of them for the full image, fewer for a reduced one.
    /// </summary>
    /// <returns>The samples, row-major over that resolution level's bounds.</returns>
    public static int[] Reconstruct(TileComponent tile, int resolutions, FreeList<int>? free = null)
    {
        // Resolution 0 is the LL band verbatim — for a codestream with no
        // decomposition at all, this is the whole answer.
        var lowPass = tile.Resolutions[0].Bands[0];
        if (resolutions == 1) return Copy(lowPass.Coefficients, lowPass, free);

        var bounds = tile.Resolutions[resolutions - 1].Bounds;
        var (result, other) = Buffers(tile, resolutions, free);
        var current = FirstInput(result, other, resolutions);
        CopyWindow(lowPass.Coefficients, lowPass, current);
        var currentBounds = lowPass.Bounds;

        var line = Math.Max(bounds.Width, bounds.Height) + 8;
        var extended = new int[line];
        var lifted = new int[line];

        for (var r = 1; r < resolutions; r++)
        {
            var resolution = tile.Resolutions[r];
            var next = current == result ? other : result;
            Lift(current, currentBounds, resolution, next, extended, lifted);
            current = next;
            currentBounds = resolution.Bounds;
        }

        free?.Return(other);
        return result;
    }

    /// <summary>
    /// <see cref="Reconstruct"/> for a 9/7 tile-component: the same climb over the
    /// same interleave, from the dequantized coefficients, in floats.
    /// <para>
    /// Single precision, deliberately. The 9/7 coefficients are irrational, so no
    /// width makes this exact, and the reference decoders compute in floats too:
    /// matching their arithmetic is what keeps the difference from them to the
    /// rounding of the last step rather than a drift built up over five levels.
    /// </para>
    /// </summary>
    /// <returns>The samples, row-major over that resolution level's bounds, before rounding.</returns>
    public static float[] ReconstructIrreversible(TileComponent tile, int resolutions, FreeList<float>? free = null)
    {
        var lowPass = tile.Resolutions[0].Bands[0];
        if (resolutions == 1) return Copy(lowPass.Values, lowPass, free);

        var bounds = tile.Resolutions[resolutions - 1].Bounds;
        var (result, other) = Buffers(tile, resolutions, free);
        var current = FirstInput(result, other, resolutions);
        CopyWindow(lowPass.Values, lowPass, current);
        var currentBounds = lowPass.Bounds;

        var extended = new float[Math.Max(bounds.Width, bounds.Height) + 2 * IrreversibleMargin];

        for (var r = 1; r < resolutions; r++)
        {
            var resolution = tile.Resolutions[r];
            var next = current == result ? other : result;
            LiftIrreversible(current, currentBounds, resolution, next, extended);
            current = next;
            currentBounds = resolution.Bounds;
        }

        free?.Return(other);
        return result;
    }

    /// <summary>
    /// The two buffers a reconstruction alternates between: each level reads the one below it from
    /// one and writes itself to the other. Only the last level is full size, so only one buffer is;
    /// the other holds at most the level below it, a quarter as much. Two full-size buffers cost a
    /// lossy decode a quarter more memory than it had needed when every level got a fresh array.
    /// </summary>
    /// <summary>
    /// The level's output and its spare: the result is the component's samples and outlives the decode; the spare is
    /// needed only while the levels run, so it comes from the decode's <paramref name="free"/> list when there is one
    /// (the next component of the same size takes it again) and is handed back at the end.
    /// </summary>
    private static (T[] Result, T[] Other) Buffers<T>(TileComponent tile, int resolutions, FreeList<T>? free)
        where T : unmanaged
    {
        var spare = Math.Max(tile.Resolutions[resolutions - 2].Bounds.Area, tile.Resolutions[0].Bands[0].Bounds.Area);
        var result = tile.Resolutions[resolutions - 1].Bounds.Area;
        // The result comes from the free list too: within one decode nothing of its length has been handed back yet,
        // but a scratch's lists hold the planes of its last decodes, and a decode of a size seen before takes them.
        return (free?.Rent(checked((int)result), zeroed: Level < 5) ?? Allocate<T>(result),
                free?.Rent(checked((int)spare), zeroed: Level < 5) ?? Allocate<T>(spare));
    }

    /// <summary>
    /// The LL band as the whole answer (no decomposition to undo): a copy, so the band can go back to the free list. A
    /// band's array may be longer than the band (a scratch's, of a size a little larger), so only its area is copied.
    /// </summary>
    private static T[] Copy<T>(T[] source, Subband band, FreeList<T>? free) where T : unmanaged
    {
        var area = checked((int)band.Bounds.Area);
        var copy = free?.Rent(area, zeroed: false) ?? GC.AllocateUninitializedArray<T>(area);
        CopyWindow(source, band, copy);
        return copy;
    }

    /// <summary>Copies a band's window (its <see cref="Subband.Offset"/> and <see cref="Subband.Stride"/>) into <paramref name="destination"/>, packed row-major over the band's bounds.</summary>
    private static void CopyWindow<T>(T[] source, Subband band, T[] destination) where T : unmanaged
    {
        var width = band.Bounds.Width;
        var height = band.Bounds.Height;
        if (width == 0 || height == 0) return;

        if (band.Stride == width)
        {
            source.AsSpan(band.Offset, width * height).CopyTo(destination);
            return;
        }

        for (var y = 0; y < height; y++)
            source.AsSpan(band.Offset + y * band.Stride, width).CopyTo(destination.AsSpan(y * width, width));
    }

    /// <summary>
    /// A plane no one reads before writing (cut 5): each level writes every cell of its own area (the 9/7
    /// rows write whole rows, the 5/3 interleave clears first), and only the area is ever read, so the
    /// runtime need not zero the array first. At full size that is a memset of the whole plane.
    /// </summary>
    private static T[] Allocate<T>(long length) =>
        Level >= 5 ? GC.AllocateUninitializedArray<T>(checked((int)length)) : new T[length];

    /// <summary>
    /// Where the LL band starts, chosen so that the levels, alternating, end in the full-size buffer:
    /// with an odd number of levels above it the first writes the full-size buffer, so the band starts
    /// in the other, and with an even number the other way round.
    /// </summary>
    private static T[] FirstInput<T>(T[] result, T[] other, int resolutions) =>
        (resolutions - 1) % 2 == 1 ? other : result;

    /// <summary>
    /// T.800 F.3.2 (2D_SR) for one resolution level: interleave, filter the rows,
    /// then filter the columns.
    /// </summary>
    private static void Lift(
        int[] lowPass, Rect lowPassBounds, Resolution resolution, int[] destination, int[] extended, int[] lifted)
    {
        var bounds = resolution.Bounds;
        var width = bounds.Width;
        var height = bounds.Height;
        if (width == 0 || height == 0) return;

        var samples = destination.AsSpan(0, width * height);
        Interleave(samples, bounds, lowPass, lowPassBounds, resolution, static band => band.Coefficients);

        // F.3.4 HOR_SR then F.3.5 VER_SR. The order is fixed by the spec and is
        // not a free choice: the 5/3 lifting steps do not commute across
        // dimensions.
        for (var y = 0; y < height; y++)
            Filter(samples.Slice(y * width, width), bounds.X0, bounds.X1, extended, lifted);

        FilterColumns(samples, width, bounds.Y0, bounds.Y1);
    }

    /// <summary>
    /// <see cref="Lift"/> for the 9/7 filter: the same interleave and the same row-then-column
    /// order, over floats.
    /// </summary>
    private static void LiftIrreversible(
        float[] lowPass, Rect lowPassBounds, Resolution resolution, float[] destination, float[] extended)
    {
        var bounds = resolution.Bounds;
        var width = bounds.Width;
        var height = bounds.Height;
        if (width == 0 || height == 0) return;

        var samples = destination.AsSpan(0, width * height);

        if (Level < 1)
        {
            // The reference: interleave the whole level, then filter each row in place.
            Interleave(samples, bounds, lowPass, lowPassBounds, resolution, static band => band.Values);

            for (var y = 0; y < height; y++)
                Filter97(samples.Slice(y * width, width), bounds.X0, bounds.X1, extended);

            FilterColumns97(samples, width, bounds.Y0, bounds.Y1);
            return;
        }

        // Cut 1: the interleave is folded into the row pass. A row of the level is made of one row of
        // a band that is low-pass horizontally (LL on an even row, LH on an odd one) and one that is
        // high-pass (HL, HH), and FilterRow97 reads those straight into its scratch, so the level is
        // never interleaved as a whole and, every cell being written by a row, never cleared.
        Subband? hl = null, lh = null, hh = null;
        foreach (var band in resolution.Bands)
        {
            switch (band.Kind)
            {
                case BandKind.Hl: hl = band; break;
                case BandKind.Lh: lh = band; break;
                case BandKind.Hh: hh = band; break;
            }
        }

        if (hl is null || lh is null || hh is null)
        {
            throw new InvalidOperationException("JPEG 2000: a resolution level above the lowest is missing one of its HL, LH and HH bands.");
        }

        var vector = Level >= 2;
        var fused = Level >= 3 && height > 1;
        var lowRowBounds = lowPassBounds;
        for (var y = 0; y < height; y++)
        {
            var absoluteRow = bounds.Y0 + y;
            var v = absoluteRow >> 1;
            float[] low, high;
            Rect lowBounds, highBounds;
            int lowBase, highBase;
            if ((absoluteRow & 1) == 0)
            {
                // The level below is a plain buffer packed over its bounds: offset 0, stride its width.
                low = lowPass; lowBounds = lowRowBounds;
                lowBase = (v - lowBounds.Y0) * lowBounds.Width;
                high = hl.Values; highBounds = hl.Bounds;
                highBase = hl.Offset + (v - highBounds.Y0) * hl.Stride;
            }
            else
            {
                low = lh.Values; lowBounds = lh.Bounds;
                lowBase = lh.Offset + (v - lowBounds.Y0) * lh.Stride;
                high = hh.Values; highBounds = hh.Bounds;
                highBase = hh.Offset + (v - highBounds.Y0) * hh.Stride;
            }

            if (vector)
            {
                FilterRowVector97(
                    samples.Slice(y * width, width), bounds.X0, bounds.X1,
                    low, lowBase, lowBounds.X0,
                    high, highBase, highBounds.X0,
                    extended);
            }
            else
            {
                FilterRow97(
                    samples.Slice(y * width, width), bounds.X0, bounds.X1,
                    low, lowBase, lowBounds.X0,
                    high, highBase, highBounds.X0,
                    extended);
            }

            // Cut 3: the row just filtered goes straight into the vertical pipeline, while it is still in cache.
            if (fused) VerticalStep97(samples, width, height, bounds.Y0, y);
        }

        if (fused)
        {
            // The last rows have no row below them to wait for; drain what is still in flight.
            for (var t = height; t < height + 4; t++) VerticalStep97(samples, width, height, bounds.Y0, t);
        }
        else
        {
            FilterColumns97(samples, width, bounds.Y0, bounds.Y1);
        }
    }

    /// <summary>
    /// One step of the fused vertical pass (cut 3), run as row <paramref name="t"/> arrives from the row
    /// filter. <see cref="FilterColumns97"/> sweeps the whole plane five times (the scaling, then each
    /// lifting step), reading and writing every row five times from memory. The same arithmetic can be
    /// run as a pipeline, because a step on a row needs only its two neighbours' state after the step
    /// before it: scale row <c>t</c>, then D on <c>t-1</c>, G on <c>t-2</c>, B on <c>t-3</c>, A on <c>t-4</c>
    /// (each only where the row is of that step's parity). Within a step they go in that order, which is
    /// what keeps each read ahead of the write that would spoil it: G(t-2) reads rows t-3 and t-1 after
    /// D has written them and before B(t-3) and B(t-1) do. So each row is touched a handful of times
    /// within a window of about six rows, and the plane is swept once. Every sample sees the same
    /// operations, with the same operands, as in <see cref="FilterColumns97"/>.
    /// </summary>
    private static void VerticalStep97(Span<float> samples, int width, int height, int y0, int t) =>
        VerticalStep97(samples, width, width, height, y0, t);

    /// <summary><see cref="VerticalStep97(Span{float}, int, int, int, int)"/> over rows <paramref name="stride"/> floats apart, of which the first <paramref name="width"/> are the level's.</summary>
    private static void VerticalStep97(Span<float> samples, int width, int stride, int height, int y0, int t)
    {
        if (t < height)
        {
            var row = samples.Slice(t * stride, width);
            var scale = ((y0 + t) & 1) == 0 ? K : InverseK;
            ScaleInPlace(row, scale);
        }

        // y0 + j even is a row of the low-pass kind (steps D and B), odd of the high-pass (G and A).
        TryLiftRow97(samples, width, stride, height, t - 1, y0, 0, Delta);
        TryLiftRow97(samples, width, stride, height, t - 2, y0, 1, Gamma);
        TryLiftRow97(samples, width, stride, height, t - 3, y0, 0, Beta);
        TryLiftRow97(samples, width, stride, height, t - 4, y0, 1, Alpha);
    }

    private static void TryLiftRow97(Span<float> samples, int width, int stride, int height, int j, int y0, int parity, float c)
    {
        if ((uint)j >= (uint)height || ((y0 + j) & 1) != parity) return;

        var row = samples.Slice(j * stride, width);
        var above = samples.Slice(MirrorRow(j - 1, height) * stride, width);
        var below = samples.Slice(MirrorRow(j + 1, height) * stride, width);
        LiftRowFrom97(row, above, below, c);
    }

    internal static void ScaleInPlace(Span<float> row, float scale)
    {
        var x = 0;
        var factor = new Vector<float>(scale);
        for (; x <= row.Length - Vector<float>.Count; x += Vector<float>.Count)
            (new Vector<float>(row[x..]) * factor).CopyTo(row[x..]);
        for (; x < row.Length; x++) row[x] *= scale;
    }

    /// <summary><c>row -= c * (above + below)</c>, element-wise: one row of a vertical lifting step.</summary>
    internal static void LiftRowFrom97(Span<float> row, ReadOnlySpan<float> above, ReadOnlySpan<float> below, float c)
    {
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var a = ref MemoryMarshal.GetReference(above);
        ref var b = ref MemoryMarshal.GetReference(below);
        var width = row.Length;
        if (above.Length < width || below.Length < width)
            throw new InvalidOperationException("JPEG 2000: a lifting step reaches outside its rows.");

        var factor = new Vector<float>(c);
        var x = 0;
        for (; x <= width - Vector<float>.Count; x += Vector<float>.Count)
        {
            var sum = Vector.LoadUnsafe(ref a, (nuint)x) + Vector.LoadUnsafe(ref b, (nuint)x);
            (Vector.LoadUnsafe(ref r, (nuint)x) - factor * sum).StoreUnsafe(ref r, (nuint)x);
        }

        for (; x < width; x++) row[x] -= c * (above[x] + below[x]);
    }

    /// <summary>
    /// Which form of the 9/7 level runs: 0 is the reference (interleave the level, filter each row in place
    /// with the scalar <see cref="Filter97"/>, five column sweeps, scalar convert, zeroed arrays), and each
    /// number above it adds one cut from Codecs #114 (1 the interleave folded into the row pass, 2 the vector
    /// row filter, 3 the fused vertical pipeline, 4 the vector convert, 5 uninitialised planes; 6, from Codecs 4.1,
    /// the band arrays and the spare buffer handed from one component to the next, <see cref="DecodeArrays"/>; 7, Codecs #127,
    /// reconstruct in place: one plane per component at the decoded resolution, the bands windows into it in the
    /// <see cref="MallatLayout"/>, both wavelets reconstructing inside it, so no band arrays and no spare). Production is
    /// always the newest; the number is only ever set by a test, so a machine that runs one form cannot let
    /// the other rot. (The A/B timing of the cuts used an environment variable for the same switch, removed.)
    /// </summary>
    internal static int Level => LevelOverride ?? int.MaxValue;

    /// <summary>Set by a test, on its own thread, to run a decode through one form of the level.</summary>
    [ThreadStatic] internal static int? LevelOverride;

    /// <summary>
    /// <see cref="Filter97"/> for one row of a level, reading it from the two band rows it is made of
    /// instead of from an interleaved row. <c>low[lowBase + (u - lowU0)]</c> is the sample at index
    /// <c>2u</c> and <c>high[highBase + (u - highU0)]</c> the one at <c>2u + 1</c>. Every operation on
    /// every sample is the one <see cref="Filter97"/> does, in the same order, so the floats are the same.
    /// </summary>
    private static void FilterRow97(
        Span<float> destination, int i0, int i1,
        float[] low, int lowBase, int lowU0, float[] high, int highBase, int highU0, float[] scratch)
    {
        var length = i1 - i0;
        if (length <= 0) return;

        if (length == 1)
        {
            destination[0] = (i0 & 1) == 0
                ? low[lowBase + (i0 >> 1) - lowU0]
                : LoneHighPass(high[highBase + (i0 >> 1) - highU0]);
            return;
        }

        const int margin = IrreversibleMargin;
        var origin = i0 - margin;
        var count = length + 2 * margin;
        var x = scratch.AsSpan(0, count);

        // The row itself, scaled as it is read: the low-pass samples by K, the high-pass by 1/K.
        var lowSource = low.AsSpan(lowBase);
        var highSource = high.AsSpan(highBase);
        var firstLow = (i0 + 1) >> 1;
        var endLow = (i1 + 1) >> 1;
        for (var u = firstLow; u < endLow; u++) x[margin + 2 * u - i0] = lowSource[u - lowU0] * K;

        var firstHigh = i0 >> 1;
        var endHigh = i1 >> 1;
        for (var u = firstHigh; u < endHigh; u++) x[margin + 2 * u + 1 - i0] = highSource[u - highU0] * InverseK;

        // The symmetric extension, mirrored from the row's own samples (the mirror of an index has the
        // parity of the index, so the scale is the right one).
        for (var j = 0; j < margin; j++)
        {
            x[j] = Mirrored(lowSource, lowU0, highSource, highU0, origin + j, i0, i1);
            x[count - 1 - j] = Mirrored(lowSource, lowU0, highSource, highU0, origin + count - 1 - j, i0, i1);
        }

        var firstEven = (origin & 1) == 0 ? 0 : 1;
        var firstOdd = 1 - firstEven;

        Lift97(x, firstEven, Delta);
        Lift97(x, firstOdd, Gamma);
        Lift97(x, firstEven, Beta);
        Lift97(x, firstOdd, Alpha);

        x.Slice(margin, length).CopyTo(destination);
    }

    /// <summary>
    /// <see cref="FilterRow97"/> in vector form (cut 2). The row is held as two arrays, the even-index
    /// samples (<c>E</c>) and the odd-index ones (<c>O</c>), each with the four-sample margin split into
    /// two entries a side, so a lifting step is "every <c>E</c> less c times the two <c>O</c> beside it"
    /// over contiguous floats, and the four steps run over whole vectors with unaligned loads. The row is
    /// interleaved on the way out. Each sample still gets the same operations in the same order
    /// (<c>x - c * (a + b)</c>, a multiply and a subtract, never a fused one), so the floats are the same.
    /// </summary>
    internal static void FilterRowVector97(
        Span<float> destination, int i0, int i1,
        float[] low, int lowBase, int lowU0, float[] high, int highBase, int highU0, float[] scratch)
    {
        var length = i1 - i0;
        if (length <= 0) return;

        if (length == 1)
        {
            destination[0] = (i0 & 1) == 0
                ? low[lowBase + (i0 >> 1) - lowU0]
                : LoneHighPass(high[highBase + (i0 >> 1) - highU0]);
            return;
        }

        const int halfMargin = IrreversibleMargin / 2;
        var origin = i0 - IrreversibleMargin;
        var lowCount = ((i1 + 1) >> 1) - ((i0 + 1) >> 1);
        var highCount = (i1 >> 1) - (i0 >> 1);
        var evenCount = lowCount + 2 * halfMargin;
        var oddCount = highCount + 2 * halfMargin;

        var even = scratch.AsSpan(0, evenCount);
        var odd = scratch.AsSpan(evenCount, oddCount);

        var lowSource = low.AsSpan(lowBase);
        var highSource = high.AsSpan(highBase);
        Scale(lowSource.Slice(((i0 + 1) >> 1) - lowU0, lowCount), even.Slice(halfMargin, lowCount), K);
        Scale(highSource.Slice((i0 >> 1) - highU0, highCount), odd.Slice(halfMargin, highCount), InverseK);

        // The extension, mirrored from the row's own samples: four indices either side, two of each parity.
        for (var j = 0; j < IrreversibleMargin; j++)
        {
            PutMirrored(even, odd, lowSource, lowU0, highSource, highU0, origin + j, origin, i0, i1);
            PutMirrored(even, odd, lowSource, lowU0, highSource, highU0, i1 + j, origin, i0, i1);
        }

        // delta is 1 when the extended row starts on an odd index: then E[k] sits between O[k] and O[k + 1]
        // (E[k] has the neighbours O[k + delta - 1] and O[k + delta]) and O[k] between E[k - delta] and
        // E[k - delta + 1]. A step updates only what has both neighbours, as the scalar steps do.
        var delta = (origin & 1) == 0 ? 0 : 1;
        var evenEnd = Math.Min(evenCount, oddCount - delta);
        var oddEnd = Math.Min(oddCount, evenCount - 1 + delta);

        LiftHalf(even, odd, delta - 1, 1 - delta, evenEnd, Delta);
        LiftHalf(odd, even, -delta, delta, oddEnd, Gamma);
        LiftHalf(even, odd, delta - 1, 1 - delta, evenEnd, Beta);
        LiftHalf(odd, even, -delta, delta, oddEnd, Alpha);

        // Out: the row's first sample is E[2] when i0 is even, O[2] when it is odd.
        var first = (i0 & 1) == 0 ? even : odd;
        var second = (i0 & 1) == 0 ? odd : even;
        Zip(first.Slice(halfMargin), second.Slice(halfMargin), destination, length >> 1);
        if ((length & 1) != 0) destination[length - 1] = first[halfMargin + (length >> 1)];
    }

    /// <summary>Writes the scaled, mirrored sample for extended index <paramref name="index"/> to its place in E or O.</summary>
    private static void PutMirrored(
        Span<float> even, Span<float> odd, ReadOnlySpan<float> low, int lowU0, ReadOnlySpan<float> high, int highU0,
        int index, int origin, int i0, int i1)
    {
        var mirrored = Mirror(index, i0, i1);
        if ((index & 1) == 0)
            even[(index >> 1) - ((origin + 1) >> 1)] = low[(mirrored >> 1) - lowU0] * K;
        else
            odd[(index >> 1) - (origin >> 1)] = high[(mirrored >> 1) - highU0] * InverseK;
    }

    /// <summary><c>destination[k] = source[k] * factor</c>: the one multiply the scalar scaling does.</summary>
    private static void Scale(ReadOnlySpan<float> source, Span<float> destination, float factor)
    {
        ref var s = ref MemoryMarshal.GetReference(source);
        ref var d = ref MemoryMarshal.GetReference(destination);
        var k = 0;
        var scale = new Vector<float>(factor);
        for (; k <= source.Length - Vector<float>.Count; k += Vector<float>.Count)
            (Vector.LoadUnsafe(ref s, (nuint)k) * scale).StoreUnsafe(ref d, (nuint)k);

        for (; k < source.Length; k++) destination[k] = source[k] * factor;
    }

    /// <summary>
    /// One lifting step over a half: <c>target[k] -= c * (source[k + first] + source[k + first + 1])</c> for
    /// <c>k</c> from <paramref name="start"/> to <paramref name="end"/>. The caller keeps both neighbours inside the source.
    /// </summary>
    private static void LiftHalf(Span<float> target, ReadOnlySpan<float> source, int first, int start, int end, float c)
    {
        if (start >= end) return;
        if (start + first < 0 || end + first >= source.Length || end > target.Length)
            throw new InvalidOperationException("JPEG 2000: a lifting step reaches outside its row.");

        ref var t = ref MemoryMarshal.GetReference(target);
        ref var s = ref MemoryMarshal.GetReference(source);
        var factor = new Vector<float>(c);
        var k = start;
        for (; k <= end - Vector<float>.Count; k += Vector<float>.Count)
        {
            var sum = Vector.LoadUnsafe(ref s, (nuint)(k + first)) + Vector.LoadUnsafe(ref s, (nuint)(k + first + 1));
            (Vector.LoadUnsafe(ref t, (nuint)k) - factor * sum).StoreUnsafe(ref t, (nuint)k);
        }

        for (; k < end; k++) target[k] -= c * (source[k + first] + source[k + first + 1]);
    }

    /// <summary>output[2m] = first[m], output[2m + 1] = second[m] for m in [0, pairs).</summary>
    private static void Zip(ReadOnlySpan<float> first, ReadOnlySpan<float> second, Span<float> output, int pairs)
    {
        if (pairs > first.Length || pairs > second.Length || 2 * pairs > output.Length)
            throw new InvalidOperationException("JPEG 2000: a row interleave reaches outside its row.");

        ref var a = ref MemoryMarshal.GetReference(first);
        ref var b = ref MemoryMarshal.GetReference(second);
        ref var o = ref MemoryMarshal.GetReference(output);
        var m = 0;
        if (AdvSimd.Arm64.IsSupported)
        {
            for (; m <= pairs - 4; m += 4)
            {
                var va = Vector128.LoadUnsafe(ref a, (nuint)m);
                var vb = Vector128.LoadUnsafe(ref b, (nuint)m);
                AdvSimd.Arm64.ZipLow(va, vb).StoreUnsafe(ref o, (nuint)(2 * m));
                AdvSimd.Arm64.ZipHigh(va, vb).StoreUnsafe(ref o, (nuint)(2 * m + 4));
            }
        }
        else if (Sse.IsSupported)
        {
            for (; m <= pairs - 4; m += 4)
            {
                var va = Vector128.LoadUnsafe(ref a, (nuint)m);
                var vb = Vector128.LoadUnsafe(ref b, (nuint)m);
                Sse.UnpackLow(va, vb).StoreUnsafe(ref o, (nuint)(2 * m));
                Sse.UnpackHigh(va, vb).StoreUnsafe(ref o, (nuint)(2 * m + 4));
            }
        }

        for (; m < pairs; m++)
        {
            output[2 * m] = first[m];
            output[2 * m + 1] = second[m];
        }
    }

    /// <summary>The scaled sample at <paramref name="index"/> of an extended row, mirrored into <c>[i0, i1)</c>; the sources are the band rows, <c>u0</c> the first index of each.</summary>
    private static float Mirrored(ReadOnlySpan<float> low, int lowU0, ReadOnlySpan<float> high, int highU0, int index, int i0, int i1)
    {
        var mirrored = Mirror(index, i0, i1);
        return (mirrored & 1) == 0 ? low[(mirrored >> 1) - lowU0] * K : high[(mirrored >> 1) - highU0] * InverseK;
    }

    /// <summary>
    /// F.3.3 (2D_INTERLEAVE). The four bands land on the four parities of the
    /// resolution grid: LL on even/even, HL on odd/even, LH on even/odd, HH on
    /// odd/odd — in ABSOLUTE coordinates, so which band a given cell takes
    /// depends on where the image sits, not merely on its size.
    /// <para>
    /// The destination is a reused buffer, so it is cleared first: the four bands
    /// cover every cell of the level between them, but a cell no band reached must
    /// read zero, as it did when every level had a fresh array.
    /// </para>
    /// </summary>
    private static void Interleave<T>(
        Span<T> samples, Rect bounds, T[] lowPass, Rect lowPassBounds, Resolution resolution,
        Func<Subband, T[]> coefficients)
    {
        samples.Clear();
        // The level below is a plain buffer packed over its bounds: offset 0, stride its width.
        Scatter(samples, bounds, lowPass, 0, lowPassBounds.Width, lowPassBounds, xOdd: false, yOdd: false);
        foreach (var band in resolution.Bands)
        {
            switch (band.Kind)
            {
                case BandKind.Hl:
                    Scatter(samples, bounds, coefficients(band), band.Offset, band.Stride, band.Bounds, xOdd: true, yOdd: false);
                    break;
                case BandKind.Lh:
                    Scatter(samples, bounds, coefficients(band), band.Offset, band.Stride, band.Bounds, xOdd: false, yOdd: true);
                    break;
                case BandKind.Hh:
                    Scatter(samples, bounds, coefficients(band), band.Offset, band.Stride, band.Bounds, xOdd: true, yOdd: true);
                    break;
            }
        }
    }

    /// <summary>
    /// Places one band's coefficients on the interleaved grid at the parity its
    /// orientation dictates.
    /// </summary>
    private static void Scatter<T>(
        Span<T> destination, Rect destinationBounds, T[] source, int sourceOffset, int sourceStride, Rect sourceBounds,
        bool xOdd, bool yOdd)
    {
        if (sourceBounds.IsEmpty) return;

        var width = destinationBounds.Width;

        for (var v = sourceBounds.Y0; v < sourceBounds.Y1; v++)
        {
            // A band sample at index v sits at 2v (+1 for a high-pass band) on
            // the resolution grid.
            var y = 2 * v + (yOdd ? 1 : 0) - destinationBounds.Y0;
            if ((uint)y >= (uint)destinationBounds.Height) continue;

            var sourceRow = sourceOffset + (v - sourceBounds.Y0) * sourceStride;
            var destinationRow = y * width;

            for (var u = sourceBounds.X0; u < sourceBounds.X1; u++)
            {
                var x = 2 * u + (xOdd ? 1 : 0) - destinationBounds.X0;
                if ((uint)x >= (uint)width) continue;

                destination[destinationRow + x] = source[sourceRow + (u - sourceBounds.X0)];
            }
        }
    }

    /// <summary>
    /// T.800 F.3.7 (1D_SR) with the reversible filter of F.3.8.2, over the
    /// half-open index range <c>[i0, i1)</c>.
    /// </summary>
    /// <param name="extended">Scratch for the extended signal, at least <c>i1 - i0 + 4</c> long.</param>
    /// <param name="lifted">Scratch for the lifted signal, as long.</param>
    private static void Filter(Span<int> signal, int i0, int i1, int[] extended, int[] lifted)
    {
        var length = i1 - i0;
        if (length <= 0) return;

        if (length == 1)
        {
            if ((i0 & 1) != 0) signal[0] = LoneHighPass(signal[0]);
            return;
        }

        // Work over a margin-padded copy so the symmetric extension of F.3.6 can
        // be materialised once rather than tested for on every access.
        const int margin = 2;
        var count = length + 2 * margin;
        var y = extended.AsSpan(0, count);
        for (var j = 0; j < count; j++)
        {
            y[j] = signal[Mirror(i0 - margin + j, i0, i1) - i0];
        }

        var x = lifted.AsSpan(0, count);
        Lift53(y, x, i0, i1);
        x.Slice(margin, length).CopyTo(signal);
    }

    /// <summary>
    /// The two lifting steps of F.3.8.2 over an extended line <paramref name="y"/> (the signal with two samples
    /// of symmetric extension each side, the first of them at index <c>i0 - 2</c>), leaving the lifted line in
    /// <paramref name="x"/> (same length). Shared by <see cref="Filter"/> and the in-place row filter.
    /// </summary>
    private static void Lift53(Span<int> y, Span<int> x, int i0, int i1)
    {
        const int margin = 2;
        var low = FloorHalf(i0);
        var high = FloorHalf(i1);
        y.CopyTo(x);

        var origin = i0 - margin;

        // F.3.8.2, step 1: every even-indexed sample, undoing the update.
        for (var n = low; n <= high; n++)
        {
            var index = 2 * n - origin;
            if ((uint)index >= (uint)x.Length) continue;

            // >> is an arithmetic shift, which IS the floor division the spec
            // writes; `/ 4` would round toward zero and be wrong for negatives.
            x[index] = y[index] - ((y[index - 1] + y[index + 1] + 2) >> 2);
        }

        // F.3.8.2, step 2: every odd-indexed sample, from the even ones just
        // recovered.
        for (var n = low; n < high; n++)
        {
            var index = 2 * n + 1 - origin;
            if ((uint)index >= (uint)x.Length) continue;

            x[index] = y[index] + ((x[index - 1] + x[index + 1]) >> 1);
        }
    }

    /// <summary>
    /// <see cref="Filter"/> down every column at once: F.3.8.2's two steps, each a whole row
    /// of one parity updated from the rows either side of it, mirrored at the edges.
    /// </summary>
    private static void FilterColumns(Span<int> samples, int width, int y0, int y1)
    {
        var height = y1 - y0;
        if (height <= 1)
        {
            if (height == 1 && (y0 & 1) != 0) LoneHighPassRow(samples[..width]);
            return;
        }

        var firstEven = (y0 & 1) == 0 ? 0 : 1;
        var firstOdd = 1 - firstEven;

        // Step 1: every even row, less a quarter of the two odd rows beside it, rounded down.
        for (var j = firstEven; j < height; j += 2)
        {
            UpdateRow53(
                samples.Slice(j * width, width),
                samples.Slice(MirrorRow(j - 1, height) * width, width),
                samples.Slice(MirrorRow(j + 1, height) * width, width));
        }

        // Step 2: every odd row, plus half of the two even rows beside it, now recovered.
        for (var j = firstOdd; j < height; j += 2)
        {
            PredictRow53(
                samples.Slice(j * width, width),
                samples.Slice(MirrorRow(j - 1, height) * width, width),
                samples.Slice(MirrorRow(j + 1, height) * width, width));
        }
    }

    /// <summary><c>row -= (above + below + 2) >> 2</c>, element-wise: one row of the 5/3's first vertical step.</summary>
    internal static void UpdateRow53(Span<int> row, ReadOnlySpan<int> above, ReadOnlySpan<int> below)
    {
        var width = row.Length;
        var two = new Vector<int>(2);
        var x = 0;
        for (; x <= width - Vector<int>.Count; x += Vector<int>.Count)
        {
            var sum = new Vector<int>(above[x..]) + new Vector<int>(below[x..]) + two;
            (new Vector<int>(row[x..]) - Vector.ShiftRightArithmetic(sum, 2)).CopyTo(row[x..]);
        }

        for (; x < width; x++) row[x] -= (above[x] + below[x] + 2) >> 2;
    }

    /// <summary><c>row += (above + below) >> 1</c>, element-wise: one row of the 5/3's second vertical step.</summary>
    internal static void PredictRow53(Span<int> row, ReadOnlySpan<int> above, ReadOnlySpan<int> below)
    {
        var width = row.Length;
        var x = 0;
        for (; x <= width - Vector<int>.Count; x += Vector<int>.Count)
        {
            var sum = new Vector<int>(above[x..]) + new Vector<int>(below[x..]);
            (new Vector<int>(row[x..]) + Vector.ShiftRightArithmetic(sum, 1)).CopyTo(row[x..]);
        }

        for (; x < width; x++) row[x] += (above[x] + below[x]) >> 1;
    }

    /// <summary>
    /// Columns per strip of the in-place vertical pass (cut 7): a strip is gathered into a small temporary of
    /// rows this wide, filtered, and written back. A multiple of <see cref="Vector{T}.Count"/> so a strip is
    /// whole vectors (the last strip of a level may be narrower). 32 floats: measured 8, 16, 32 and 64 on the IA scan
    /// (full size, 3 alternating pairs, whole decode): 8 is 191-196 ms, 16 162-174, 32 159-171, 64 162-174, so 32 by a
    /// hair; roadmap/jpx.md "Reconstruct in place" has the table.
    /// </summary>
    internal static readonly int StripWidth = Math.Max(32, Vector<float>.Count);

    /// <summary>
    /// Cut 7 (Codecs #127): reconstructs a 9/7 tile-component in place. <paramref name="plane"/> is one array at the
    /// decoded resolution, rows of that resolution's width, with every decoded band already in its
    /// <see cref="MallatLayout"/> quadrant (tier-1 wrote it there). Each level r climbs inside the
    /// <c>[0, w_r) x [0, h_r)</c> corner: its rows are filtered horizontally where they stand (low half at the row
    /// start, high half after the level below's width), then its columns in strips. On return the plane holds the
    /// samples, row-major, before rounding: no band arrays and no spare buffer.
    /// </summary>
    internal static void ReconstructInPlaceIrreversible(TileComponent tile, int resolutions, float[] plane)
    {
        if (resolutions <= 1) return;

        var top = tile.Resolutions[resolutions - 1].Bounds;
        var stride = top.Width;
        var extended = new float[top.Width + 2 * IrreversibleMargin];
        var rowTemporary = new float[top.Width];
        var done = new bool[top.Height];
        for (var r = 1; r < resolutions; r++)
        {
            var bounds = tile.Resolutions[r].Bounds;
            if (bounds.Width == 0 || bounds.Height == 0) continue;

            RowsInPlace97(plane, stride, bounds, tile.Resolutions[r - 1].Bounds, extended, rowTemporary, done);
            ColumnsInPlace97(plane, stride, bounds);
        }
    }

    /// <summary>
    /// The row pass of one level, in place. A plane row below the level underneath's height holds an LL row then an
    /// HL row (it is an even row of the level), and one at or below it an LH row then an HH row (an odd one); either
    /// way the low half starts the row and the high half starts after the level underneath's width, so every row is
    /// the same call. The filter reads every sample of the row into its scratch before it writes any back
    /// (<see cref="FilterRowVector97"/>: the scaling and the extension, then the lifting, then the zip out), which is
    /// the only reason writing the result over its own source is safe. The rows leave in natural order (see the body).
    /// </summary>
    private static void RowsInPlace97(float[] plane, int stride, Rect bounds, Rect below, float[] extended, float[] temporary, bool[] done)
    {
        // The rows also move from Mallat order to natural order as they are filtered: natural row y is the filter of
        // plane row p(y), written to row y. Following the cycles of p, a row's old content is read (into the filter's
        // scratch) before anything is written over it, and the one row a cycle has to save first goes to the temporary,
        // so there is no separate pass that copies rows.
        var height = bounds.Height;
        var lowRows = below.Height;
        var highY0 = bounds.Y0 >> 1;
        Array.Clear(done, 0, height);
        for (var s = 0; s < height; s++)
        {
            if (done[s]) continue;
            var q = SourceRow(s);
            if (q == s)
            {
                done[s] = true;
                Filter(plane, s * stride, plane, s * stride + below.Width, s);
                continue;
            }

            Array.Copy(plane, s * stride, temporary, 0, bounds.Width);
            var y = s;
            while (true)
            {
                done[y] = true;
                if (q == s)
                {
                    Filter(temporary, 0, temporary, below.Width, y);
                    break;
                }

                Filter(plane, q * stride, plane, q * stride + below.Width, y);
                y = q;
                q = SourceRow(y);
                if (q != s && done[q]) throw RowReachedTwice(q);
            }
        }

        void Filter(float[] low, int lowBase, float[] high, int highBase, int natural) =>
            FilterRowVector97(
                plane.AsSpan(natural * stride, bounds.Width), bounds.X0, bounds.X1,
                low, lowBase, below.X0,
                high, highBase, bounds.X0 >> 1,
                extended);

        int SourceRow(int natural)
        {
            var a = bounds.Y0 + natural;
            return (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;
        }
    }

    /// <summary>
    /// Moves the level's rows from Mallat order (the even rows, then the odd) to natural order, in place, by following
    /// the cycles of the permutation with one row of temporary. Natural row <c>y</c> (absolute <c>a = Y0 + y</c>) sits
    /// at plane row <c>a/2 - below.Y0</c> when <c>a</c> is even and <c>below.Height + a/2 - floor(Y0/2)</c> when odd.
    /// A row is copied once, sequentially; this is what lets the column pass run over whole rows with no gather.
    /// </summary>
    private static void PermuteRowsToNatural<T>(T[] plane, int stride, Rect bounds, Rect below, T[] temporary, bool[] done)
    {
        var height = bounds.Height;
        var lowRows = below.Height;
        var highY0 = bounds.Y0 >> 1;
        var width = bounds.Width;
        Array.Clear(done, 0, height);
        for (var s = 0; s < height; s++)
        {
            if (done[s]) continue;
            var y = s;
            var q = SourceRow(y);
            if (q == s) { done[s] = true; continue; }

            plane.AsSpan(s * stride, width).CopyTo(temporary);
            while (q != s)
            {
                plane.AsSpan(q * stride, width).CopyTo(plane.AsSpan(y * stride, width));
                done[y] = true;
                y = q;
                q = SourceRow(y);
                if (q != s && done[q]) throw RowReachedTwice(q);
            }

            temporary.AsSpan(0, width).CopyTo(plane.AsSpan(y * stride, width));
            done[y] = true;
        }

        int SourceRow(int natural)
        {
            var a = bounds.Y0 + natural;
            return (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;
        }
    }

    /// <summary>
    /// What the two cycle walks (<see cref="RowsInPlace97"/>, <see cref="PermuteRowsToNatural{T}"/>) throw when a walk
    /// comes to a row already moved before it is back where it started. The cycles of a permutation never meet, so the
    /// row mapping is not one: a bug in it, never in the file, since it is worked out from the level's bounds alone.
    /// Unchecked, the walk goes round the other cycle for ever, spinning a core (a mutation of the mapping did that).
    /// </summary>
    private static InvalidOperationException RowReachedTwice(int row) =>
        new($"JPEG 2000: row {row} of a level was reached twice while moving the rows to natural order: the row mapping is not a permutation.");

    /// <summary>
    /// The column pass of one level, in place, over rows already in natural order (the row pass leaves them so): the same vertical pipeline
    /// as cut 3 (<see cref="VerticalStep97(Span{float}, int, int, int, int, int)"/>) runs over whole rows, so every
    /// sample gets the same operations with the same operands as in cut 6. (The strips of 32 columns gathered into a
    /// temporary that cut 7 first used were 35-55% slower at full size: a strided read and write of every row, per strip.)
    /// </summary>
    private static void ColumnsInPlace97(float[] plane, int stride, Rect bounds)
    {
        var height = bounds.Height;
        if (height <= 1)
        {
            if (height == 1 && (bounds.Y0 & 1) != 0) LoneHighPassRow(plane.AsSpan(0, bounds.Width));
            return;
        }

        var samples = plane.AsSpan(0, (height - 1) * stride + bounds.Width);
        for (var t = 0; t < height + 4; t++) VerticalStep97(samples, bounds.Width, stride, height, bounds.Y0, t);
    }

    /// <summary><see cref="ReconstructInPlaceIrreversible"/> for a 5/3 tile-component, in integers.</summary>
    internal static void ReconstructInPlace(TileComponent tile, int resolutions, int[] plane)
    {
        if (resolutions <= 1) return;

        var top = tile.Resolutions[resolutions - 1].Bounds;
        var stride = top.Width;
        var line = Math.Max(top.Width, top.Height) + 8;
        var extended = new int[line];
        var lifted = new int[line];
        var strip = System.Buffers.ArrayPool<int>.Shared.Rent(checked(top.Height * StripWidth));
        try
        {
            for (var r = 1; r < resolutions; r++)
            {
                var bounds = tile.Resolutions[r].Bounds;
                if (bounds.Width == 0 || bounds.Height == 0) continue;
                var below = tile.Resolutions[r - 1].Bounds;

                for (var p = 0; p < bounds.Height; p++)
                    RowInPlace53(plane.AsSpan(p * stride, bounds.Width), below.Width, bounds.X0, bounds.X1, extended, lifted);

                ColumnsInPlace53(plane, stride, bounds, below, strip);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(strip);
        }
    }

    /// <summary>
    /// <see cref="Filter"/> for a row held as its two halves in one span: the samples at the even indices of
    /// <c>[i0, i1)</c> from the start of <paramref name="row"/>, those at the odd indices from
    /// <paramref name="lowCount"/>. The extended line is filled from both halves before anything is written back, so
    /// the result may go over its own source.
    /// </summary>
    internal static void RowInPlace53(Span<int> row, int lowCount, int i0, int i1, int[] extended, int[] lifted)
    {
        var length = i1 - i0;
        if (length <= 0) return;

        if (length == 1)
        {
            // A lone odd sample has no low half before it (lowCount is 0), so it starts the row.
            if ((i0 & 1) != 0) row[0] = LoneHighPass(row[0]);
            return;
        }

        const int margin = 2;
        var count = length + 2 * margin;
        var y = extended.AsSpan(0, count);
        var lowU0 = (i0 + 1) >> 1;
        var highU0 = i0 >> 1;
        for (var j = 0; j < count; j++)
        {
            var m = Mirror(i0 - margin + j, i0, i1);
            y[j] = (m & 1) == 0 ? row[(m >> 1) - lowU0] : row[lowCount + (m >> 1) - highU0];
        }

        var x = lifted.AsSpan(0, count);
        Lift53(y, x, i0, i1);
        for (var k = 0; k < length; k++) row[k] = x[margin + k];
    }

    /// <summary><see cref="ColumnsInPlace97"/> for 5/3: the strip goes through <see cref="FilterColumns"/>.</summary>
    private static void ColumnsInPlace53(int[] plane, int stride, Rect bounds, Rect below, int[] strip)
    {
        var height = bounds.Height;
        if (height <= 1)
        {
            if (height == 1 && (bounds.Y0 & 1) != 0) LoneHighPassRow(plane.AsSpan(0, bounds.Width));
            return;
        }

        var lowRows = below.Height;
        var highY0 = bounds.Y0 >> 1;
        for (var c = 0; c < bounds.Width; c += StripWidth)
        {
            var width = Math.Min(StripWidth, bounds.Width - c);
            var rows = strip.AsSpan(0, height * width);
            for (var y = 0; y < height; y++)
            {
                var a = bounds.Y0 + y;
                var p = (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;
                plane.AsSpan(p * stride + c, width).CopyTo(rows.Slice(y * width, width));
            }

            FilterColumns(rows, width, bounds.Y0, bounds.Y1);

            for (var y = 0; y < height; y++)
                rows.Slice(y * width, width).CopyTo(plane.AsSpan(y * stride + c, width));
        }
    }

    // T.800 Table F.4: the 9/7 lifting parameters and scaling factor.
    internal const float Alpha = -1.586134342059924f;
    internal const float Beta = -0.052980118572961f;
    internal const float Gamma = 0.882911075530934f;
    internal const float Delta = 0.443506852043971f;
    internal const float K = 1.230174104914001f;
    internal const float InverseK = 1f / K;

    /// <summary>
    /// How far the signal is extended past each end before filtering. Each of the four lifting
    /// steps reads one neighbour each way, so a value computed next to the end of the extended
    /// buffer, where one neighbour is missing, is wrong, and the wrongness moves one sample
    /// inward per step: four steps, four samples. With this margin every wrong value is in the
    /// extension and none is in the signal.
    /// </summary>
    internal const int IrreversibleMargin = 4;

    /// <summary>
    /// T.800 F.3.7 (1D_SR) with the irreversible filter of F.3.8.2, over the half-open index range
    /// <c>[i0, i1)</c>: undo the scaling (the low-pass samples by K, the high-pass by 1/K), then
    /// the four lifting steps in reverse, each subtracting what the forward transform added.
    /// </summary>
    private static void Filter97(Span<float> signal, int i0, int i1, float[] scratch)
    {
        var length = i1 - i0;
        if (length <= 0) return;

        if (length == 1)
        {
            if ((i0 & 1) != 0) signal[0] = LoneHighPass(signal[0]);
            return;
        }

        var origin = i0 - IrreversibleMargin;
        var count = length + 2 * IrreversibleMargin;
        var x = scratch.AsSpan(0, count);
        for (var j = 0; j < count; j++) x[j] = signal[Mirror(origin + j, i0, i1) - i0];

        // x[j] holds the sample at absolute index origin + j, and which samples are low-pass is
        // decided by the parity of that ABSOLUTE index, not of j.
        var firstEven = (origin & 1) == 0 ? 0 : 1;
        var firstOdd = 1 - firstEven;

        // Steps 1 and 2.
        for (var j = firstEven; j < count; j += 2) x[j] *= K;
        for (var j = firstOdd; j < count; j += 2) x[j] *= InverseK;

        // Steps 3 to 6, each over every sample of its parity that has both neighbours.
        Lift97(x, firstEven, Delta);
        Lift97(x, firstOdd, Gamma);
        Lift97(x, firstEven, Beta);
        Lift97(x, firstOdd, Alpha);

        x.Slice(IrreversibleMargin, length).CopyTo(signal);
    }

    /// <summary>One lifting step: every sample of one parity less <paramref name="c"/> times the sum of its neighbours.</summary>
    private static void Lift97(Span<float> x, int first, float c)
    {
        var start = first == 0 ? 2 : first;
        for (var j = start; j + 1 < x.Length; j += 2) x[j] -= c * (x[j - 1] + x[j + 1]);
    }

    /// <summary>
    /// <see cref="Filter97"/> down every column at once, as <see cref="FilterColumns"/> is for the
    /// 5/3: the scaling, then each lifting step a whole row of one parity at a time. The
    /// arithmetic per sample is the same, in the same order, as the line filter's, so the two give
    /// the same floats.
    /// </summary>
    private static void FilterColumns97(Span<float> samples, int width, int y0, int y1)
    {
        var height = y1 - y0;
        if (height <= 1)
        {
            if (height == 1 && (y0 & 1) != 0) LoneHighPassRow(samples[..width]);
            return;
        }

        var firstEven = (y0 & 1) == 0 ? 0 : 1;
        var firstOdd = 1 - firstEven;

        for (var j = 0; j < height; j++)
        {
            var row = samples.Slice(j * width, width);
            var scale = ((j - firstEven) & 1) == 0 ? K : InverseK;
            var x = 0;
            var factor = new Vector<float>(scale);
            for (; x <= width - Vector<float>.Count; x += Vector<float>.Count)
                (new Vector<float>(row[x..]) * factor).CopyTo(row[x..]);
            for (; x < width; x++) row[x] *= scale;
        }

        LiftRows97(samples, width, height, firstEven, Delta);
        LiftRows97(samples, width, height, firstOdd, Gamma);
        LiftRows97(samples, width, height, firstEven, Beta);
        LiftRows97(samples, width, height, firstOdd, Alpha);
    }

    /// <summary>One lifting step over whole rows: every row of one parity less <paramref name="c"/> times the sum of the rows beside it.</summary>
    private static void LiftRows97(Span<float> samples, int width, int height, int first, float c)
    {
        var factor = new Vector<float>(c);
        for (var j = first; j < height; j += 2)
        {
            var row = samples.Slice(j * width, width);
            var above = samples.Slice(MirrorRow(j - 1, height) * width, width);
            var below = samples.Slice(MirrorRow(j + 1, height) * width, width);

            var x = 0;
            for (; x <= width - Vector<float>.Count; x += Vector<float>.Count)
            {
                var sum = new Vector<float>(above[x..]) + new Vector<float>(below[x..]);
                (new Vector<float>(row[x..]) - factor * sum).CopyTo(row[x..]);
            }

            for (; x < width; x++) row[x] -= c * (above[x] + below[x]);
        }
    }

    /// <summary>
    /// F.3.7's degenerate case, a signal of one sample. At an even index it is a lone low-pass sample and passes through
    /// untouched, which happens for any image one sample wide. At an odd index it is a lone high-pass sample, which needs
    /// an odd origin (of the image, or of a tile), and T.800 halves it, for both filters. For the 5/3 the division rounds
    /// toward zero: that is what opj_decompress does with a negative odd value, which a lossless codestream never holds
    /// (the forward transform doubled it) and a truncated one can.
    /// </summary>
    internal static int LoneHighPass(int value) => value / 2;

    /// <inheritdoc cref="LoneHighPass(int)"/>
    internal static float LoneHighPass(float value) => value * 0.5f;

    /// <summary><see cref="LoneHighPass(int)"/> of every sample of a row that is a whole level: one row high, at an odd index.</summary>
    internal static void LoneHighPassRow(Span<int> row)
    {
        for (var x = 0; x < row.Length; x++) row[x] = LoneHighPass(row[x]);
    }

    /// <inheritdoc cref="LoneHighPassRow(Span{int})"/>
    internal static void LoneHighPassRow(Span<float> row) => ScaleInPlace(row, 0.5f);

    /// <summary>
    /// Whole-point symmetric extension (T.800 F.3.6): reflect about <c>i0</c> and
    /// <c>i1 - 1</c> without repeating the edge sample.
    /// </summary>
    private static int Mirror(int index, int i0, int i1)
    {
        var period = 2 * (i1 - i0 - 1);
        if (period <= 0) return i0;

        var k = (index - i0) % period;
        if (k < 0) k += period;

        return i0 + (k >= i1 - i0 ? period - k : k);
    }

    /// <summary>
    /// <see cref="Mirror"/> one row beyond either edge of a column of <paramref name="height"/>
    /// rows (at least two), in row numbers from 0, which is as far as a lifting step reaches.
    /// </summary>
    internal static int MirrorRow(int row, int height) =>
        row < 0 ? -row : row >= height ? 2 * (height - 1) - row : row;

    /// <summary>Floor of half, correct for negative values (<c>>></c>, not <c>/</c>).</summary>
    private static int FloorHalf(int value) => value >> 1;

    /// <summary>
    /// Runs one 1D synthesis over an interleaved signal, for tests that need to
    /// check the lifting arithmetic without building a codestream around it.
    /// </summary>
    internal static int[] FilterForTests(int[] interleaved, int i0, int i1)
    {
        var signal = (int[])interleaved.Clone();
        Filter(signal.AsSpan(), i0, i1, new int[signal.Length + 8], new int[signal.Length + 8]);
        return signal;
    }

    /// <summary>
    /// <see cref="FilterRow97"/> over a row given as its two band rows, for tests: <paramref name="low"/>
    /// holds the samples at the even indices of <c>[i0, i1)</c> and <paramref name="high"/> those at the odd ones.
    /// </summary>
    internal static float[] FilterRow97ForTests(float[] low, float[] high, int i0, int i1, bool vector = false)
    {
        var row = new float[Math.Max(0, i1 - i0)];
        var scratch = new float[row.Length + 2 * IrreversibleMargin];
        if (vector) FilterRowVector97(row, i0, i1, low, 0, (i0 + 1) >> 1, high, 0, i0 >> 1, scratch);
        else FilterRow97(row, i0, i1, low, 0, (i0 + 1) >> 1, high, 0, i0 >> 1, scratch);
        return row;
    }

    /// <summary>The same row through the reference: interleave it, then <see cref="Filter97"/>.</summary>
    internal static float[] FilterRow97ReferenceForTests(float[] low, float[] high, int i0, int i1)
    {
        var row = new float[Math.Max(0, i1 - i0)];
        var firstLow = (i0 + 1) >> 1;
        var firstHigh = i0 >> 1;
        for (var i = i0; i < i1; i++)
            row[i - i0] = (i & 1) == 0 ? low[(i >> 1) - firstLow] : high[(i >> 1) - firstHigh];

        Filter97(row, i0, i1, new float[row.Length + 2 * IrreversibleMargin]);
        return row;
    }

    /// <summary>
    /// The vertical 9/7 pass over a plane of rows (the rows already filtered horizontally), for tests:
    /// the reference sweeps (<see cref="FilterColumns97"/>) or the fused pipeline fed row by row.
    /// </summary>
    internal static float[] Vertical97ForTests(float[] plane, int width, int height, int y0, bool fused)
    {
        var samples = (float[])plane.Clone();
        if (!fused || height <= 1)
        {
            FilterColumns97(samples, width, y0, y0 + height);
            return samples;
        }

        for (var t = 0; t < height + 4; t++) VerticalStep97(samples, width, height, y0, t);
        return samples;
    }

    /// <summary>
    /// The in-place 9/7 row filter, for tests: the row is laid out as <c>low ++ high</c> in one array (low at the
    /// start, high after <paramref name="low"/>'s length), filtered where it stands, and its samples returned.
    /// </summary>
    internal static float[] FilterRowInPlace97ForTests(float[] low, float[] high, int i0, int i1)
    {
        var length = Math.Max(0, i1 - i0);
        var row = new float[Math.Max(length, low.Length + high.Length)];
        low.CopyTo(row, 0);
        high.CopyTo(row, low.Length);
        var scratch = new float[length + 2 * IrreversibleMargin];
        FilterRowVector97(row.AsSpan(0, length), i0, i1, row, 0, (i0 + 1) >> 1, row, low.Length, i0 >> 1, scratch);
        return row.AsSpan(0, length).ToArray();
    }

    /// <summary>The in-place 5/3 row filter, for tests: an interleaved row is split into halves, filtered, and returned.</summary>
    internal static int[] FilterRowInPlace53ForTests(int[] interleaved, int i0, int i1)
    {
        var length = Math.Max(0, i1 - i0);
        var row = new int[length];
        var lowCount = 0;
        for (var i = i0; i < i1; i++) if ((i & 1) == 0) lowCount++;
        int l = 0, h = lowCount;
        for (var i = i0; i < i1; i++) row[(i & 1) == 0 ? l++ : h++] = interleaved[i - i0];
        RowInPlace53(row, lowCount, i0, i1, new int[length + 8], new int[length + 8]);
        return row;
    }

    /// <summary>
    /// The strip vertical pass, for tests: <paramref name="natural"/> is the rows (already filtered horizontally) in
    /// natural order; they are put in Mallat row order (even absolute rows first), run through the strips, and the
    /// result returned in natural order, that is, as the plane's first rows hold it.
    /// </summary>
    internal static float[] VerticalStrips97ForTests(float[] natural, int width, int height, int y0)
    {
        var (plane, bounds, below) = ToMallatRows(natural, width, height, y0);
        PermuteRowsToNatural(plane, width, bounds, below, new float[width], new bool[height]);
        ColumnsInPlace97(plane, width, bounds);
        return plane;
    }

    /// <summary>
    /// Runs the two cycle walks over bounds and <paramref name="lowHeight"/> that do not describe one level, so the
    /// row mapping is not a permutation: each must throw <see cref="InvalidOperationException"/> where it would
    /// have gone round another cycle for ever. <paramref name="inPlace"/> selects <see cref="RowsInPlace97"/>.
    /// </summary>
    internal static void WalkNonPermutationForTests(bool inPlace, int width, int height, int lowHeight)
    {
        var bounds = new Rect(0, 0, width, height);
        var below = new Rect(0, 0, Math.Max(1, width / 2), lowHeight);
        var plane = new float[width * height];
        if (inPlace)
            RowsInPlace97(plane, width, bounds, below, new float[width + 2 * IrreversibleMargin], new float[width], new bool[height]);
        else
            PermuteRowsToNatural(plane, width, bounds, below, new float[width], new bool[height]);
    }

    /// <summary>The 5/3 counterpart of <see cref="VerticalStrips97ForTests"/>.</summary>
    internal static int[] VerticalStrips53ForTests(int[] natural, int width, int height, int y0)
    {
        var (plane, bounds, below) = ToMallatRows(natural, width, height, y0);
        ColumnsInPlace53(plane, width, bounds, below, new int[Math.Max(1, height * StripWidth)]);
        return plane;
    }

    /// <summary>The 5/3 vertical pass over a natural-order plane through <see cref="FilterColumns"/>, the reference.</summary>
    internal static int[] Vertical53ForTests(int[] plane, int width, int height, int y0)
    {
        var samples = (int[])plane.Clone();
        FilterColumns(samples, width, y0, y0 + height);
        return samples;
    }

    private static (T[] Plane, Rect Bounds, Rect Below) ToMallatRows<T>(T[] natural, int width, int height, int y0)
    {
        var lowRows = ((y0 + height + 1) >> 1) - ((y0 + 1) >> 1);
        var plane = new T[natural.Length];
        for (var y = 0; y < height; y++)
        {
            var a = y0 + y;
            var p = (a & 1) == 0 ? (a >> 1) - ((y0 + 1) >> 1) : lowRows + (a >> 1) - (y0 >> 1);
            natural.AsSpan(y * width, width).CopyTo(plane.AsSpan(p * width, width));
        }

        return (plane, new Rect(0, y0, width, y0 + height), new Rect(0, (y0 + 1) >> 1, width, ((y0 + height + 1) >> 1)));
    }

    /// <summary>The 9/7 counterpart of <see cref="FilterForTests"/>.</summary>
    internal static float[] Filter97ForTests(float[] interleaved, int i0, int i1)
    {
        var signal = (float[])interleaved.Clone();
        Filter97(signal.AsSpan(), i0, i1, new float[signal.Length + 2 * IrreversibleMargin]);
        return signal;
    }
}
