using System;
using System.Collections.Generic;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// Fills one row of code-blocks of a band: <paramref name="blockRow"/> of <see cref="Subband.BlocksHigh"/>. The band's
/// <see cref="Subband.Values"/> or <see cref="Subband.Coefficients"/> is a zeroed window over exactly that row, addressed
/// through <see cref="Subband.Offset"/> and <see cref="Subband.Stride"/> as any band array is.
/// </summary>
internal delegate void BlockRowLoader(Subband band, int blockRow);

/// <summary>The tier-1 loader: decodes the blocks of one block row with <see cref="BlockDecoder"/>.</summary>
internal sealed class Tier1BlockRows(ReadOnlyMemory<byte> tilePartData, BlockState state)
{
    /// <summary>Code-blocks with at least one pass that have been decoded so far.</summary>
    public int BlocksDecoded { get; private set; }

    /// <summary>A <see cref="BlockRowLoader"/>.</summary>
    public void Load(Subband band, int blockRow)
    {
        var data = tilePartData.Span;
        for (var bx = 0; bx < band.BlocksWide; bx++)
        {
            var block = band.Blocks[blockRow * band.BlocksWide + bx];
            BlockDecoder.Decode(band, block, data, state);
            if (block.PassCount > 0) BlocksDecoded++;
        }
    }
}

/// <summary>
/// One tile-component's samples at a decoded resolution, a row at a time, top to bottom: what
/// <see cref="InverseWavelet.ReconstructInPlace"/> and <see cref="InverseWavelet.ReconstructInPlaceIrreversible"/> leave
/// in their plane, bit for bit, without ever holding the plane.
/// <para>
/// Each subband holds one row of code-blocks, decoded when its first row is asked for, so no block is decoded twice.
/// Each resolution level above the lowest holds a ring of a few rows: a row comes from the level below and HL (an even
/// absolute row) or from LH and HH (an odd one), is filtered along the row, and then the vertical lifting steps run over
/// the rows behind it. So what is held follows the width, not the height. The samples are before the level shift and the
/// component transform.
/// </para>
/// <para>
/// The engine owns the tile it is given: it points the bands at its windows.
/// </para>
/// </summary>
/// <typeparam name="T"><see cref="int"/> for the 5/3 wavelet, <see cref="float"/> for the 9/7.</typeparam>
internal sealed class ComponentRows<T> where T : unmanaged
{
    private readonly IRowSource<T> _top;

    internal ComponentRows(IRowSource<T> top, int width, int height, long heldBytes)
    {
        _top = top;
        Width = width;
        Height = height;
        HeldBytes = heldBytes;
    }

    /// <summary>Samples in a row.</summary>
    public int Width { get; }

    /// <summary>Rows.</summary>
    public int Height { get; }

    /// <summary>Rows handed out so far.</summary>
    public int RowsGiven { get; private set; }

    /// <summary>The bytes of the arrays held: the band windows, the levels' rings and the row scratch. Fixed at construction.</summary>
    public long HeldBytes { get; }

    /// <summary>The next row, valid until the call after.</summary>
    /// <exception cref="InvalidOperationException">Every row has been given.</exception>
    public ReadOnlySpan<T> NextRow()
    {
        if (RowsGiven >= Height) throw new InvalidOperationException("JPEG 2000: every row of the component has been given.");

        var (array, offset) = _top.Next();
        RowsGiven++;
        return array.AsSpan(offset, Width);
    }
}

/// <summary>Builds a <see cref="ComponentRows{T}"/>.</summary>
internal static class ComponentRows
{
    /// <summary>The rows of a 5/3 tile-component at its first <paramref name="resolutions"/> resolution levels.</summary>
    public static ComponentRows<int> Reversible(TileComponent tile, int resolutions, BlockRowLoader load)
    {
        if (tile.Irreversible) throw new InvalidOperationException("JPEG 2000: integer rows of an irreversible tile-component.");
        return Build<int>(tile, resolutions, load, static width =>
        {
            // One pair for every level: a row's filter is done with it before the next one starts.
            var extended = new int[width + 4];
            var lifted = new int[width + 4];
            return ((bounds, below, source, hl, lh, hh) => new ReversibleLevel(bounds, below, source, hl, lh, hh, extended, lifted),
                (long)(extended.Length + lifted.Length) * 4);
        });
    }

    /// <summary>The rows of a 9/7 tile-component at its first <paramref name="resolutions"/> resolution levels.</summary>
    public static ComponentRows<float> Irreversible(TileComponent tile, int resolutions, BlockRowLoader load)
    {
        if (!tile.Irreversible) throw new InvalidOperationException("JPEG 2000: float rows of a reversible tile-component.");
        return Build<float>(tile, resolutions, load, static width =>
        {
            var scratch = new float[width + 2 * InverseWavelet.IrreversibleMargin];
            return ((bounds, below, source, hl, lh, hh) => new IrreversibleLevel(bounds, below, source, hl, lh, hh, scratch),
                (long)scratch.Length * 4);
        });
    }

    /// <summary>
    /// The one refusal the wavelet makes, a lone high-pass sample, made from the geometry alone, so it can be made before
    /// any row is decoded. A level with no samples is skipped, as the whole-plane reconstruction skips it.
    /// </summary>
    /// <exception cref="NotSupportedException">A level one sample wide or high starts at an odd coordinate.</exception>
    public static void CheckGeometry(TileComponent tile, int resolutions)
    {
        for (var r = 1; r < resolutions; r++)
        {
            var bounds = tile.Resolutions[r].Bounds;
            if (bounds.IsEmpty) continue;
            if (bounds.Width == 1) InverseWavelet.RefuseALoneHighPassSample(bounds.X0);
            if (bounds.Height == 1) InverseWavelet.RefuseALoneHighPassSample(bounds.Y0);
        }
    }

    private delegate LevelRows<T> LevelFactory<T>(
        Rect bounds, Rect below, IRowSource<T> source, BandRows<T> hl, BandRows<T> lh, BandRows<T> hh) where T : unmanaged;

    /// <param name="levels">
    /// Given the width of the widest level above the lowest, allocates the row filter's scratch they all share and returns
    /// how to build a level with it, and its bytes.
    /// </param>
    private static ComponentRows<T> Build<T>(
        TileComponent tile, int resolutions, BlockRowLoader load, Func<int, (LevelFactory<T> Level, long ScratchBytes)> levels)
        where T : unmanaged
    {
        if (resolutions < 1 || resolutions > tile.Resolutions.Length)
            throw new ArgumentOutOfRangeException(nameof(resolutions));
        CheckGeometry(tile, resolutions);

        var lowest = new BandRows<T>(tile.Resolutions[0].Bands[0], load);
        IRowSource<T> source = lowest;
        var held = lowest.HeldBytes;

        LevelFactory<T>? level = null;
        if (resolutions > 1)
        {
            // Widths never fall from one level to the next, so the top level's scratch serves all of them.
            var (factory, scratchBytes) = levels(tile.Resolutions[resolutions - 1].Bounds.Width);
            level = factory;
            held += scratchBytes;
        }

        for (var r = 1; r < resolutions; r++)
        {
            Subband? hl = null, lh = null, hh = null;
            foreach (var band in tile.Resolutions[r].Bands)
            {
                switch (band.Kind)
                {
                    case BandKind.Hl: hl = band; break;
                    case BandKind.Lh: lh = band; break;
                    case BandKind.Hh: hh = band; break;
                }
            }

            if (hl is null || lh is null || hh is null)
                throw new InvalidOperationException("JPEG 2000: a resolution level above the lowest is missing one of its HL, LH and HH bands.");

            var (high, low, both) = (new BandRows<T>(hl, load), new BandRows<T>(lh, load), new BandRows<T>(hh, load));
            var next = level!(tile.Resolutions[r].Bounds, tile.Resolutions[r - 1].Bounds, source, high, low, both);
            held += high.HeldBytes + low.HeldBytes + both.HeldBytes + next.HeldBytes;
            source = next;
        }

        var top = tile.Resolutions[resolutions - 1].Bounds;
        return new ComponentRows<T>(source, top.Width, top.Height, held);
    }
}

/// <summary>Something that gives rows in order, as an array and where the row starts in it.</summary>
internal interface IRowSource<T>
{
    (T[] Array, int Offset) Next();
}

/// <summary>
/// One subband's window: a row of code-blocks high and the band wide. As a source it gives the band's rows in order
/// (the lowest band is the lowest level's rows); <see cref="Row"/> takes a row number that may not go backwards past the
/// window.
/// </summary>
internal sealed class BandRows<T> : IRowSource<T> where T : unmanaged
{
    private readonly Subband _band;
    private readonly BlockRowLoader _load;
    private readonly T[] _window;
    private readonly int _width;
    private int _blockRow = -1;
    private int _top;
    private int _end;
    private int _next;

    public BandRows(Subband band, BlockRowLoader load)
    {
        _band = band;
        _load = load;
        _width = band.Bounds.Width;

        // The first block row may be partial (the grid is anchored at the band's origin, not at its corner), so the
        // window is as high as the highest one.
        var rows = 0;
        for (var by = 0; by < band.BlocksHigh; by++)
            rows = Math.Max(rows, band.Blocks[by * band.BlocksWide].Bounds.Height);
        _window = new T[checked(rows * _width)];
    }

    public long HeldBytes => (long)_window.Length * 4;

    public (T[] Array, int Offset) Next() => Row(_next++);

    /// <summary>Row <paramref name="y"/> of the band, counted from its top.</summary>
    public (T[] Array, int Offset) Row(int y)
    {
        // A band with no width has no blocks, and its rows are empty.
        if (_width == 0) return (_window, 0);

        while (y >= _end) LoadNextBlockRow();
        return (_window, (y - _top) * _width);
    }

    private void LoadNextBlockRow()
    {
        _blockRow++;
        var block = _band.Blocks[_blockRow * _band.BlocksWide].Bounds;
        _top = block.Y0 - _band.Bounds.Y0;
        _end = _top + block.Height;

        // Tier-1 writes only the non-zero coefficients.
        Array.Clear(_window);
        if ((object)_window is float[] values) _band.Values = values;
        else _band.Coefficients = (int[])(object)_window;

        // So that the block row's first band row lands on the window's first row.
        _band.Offset = -_top * _width;
        _band.Stride = _width;
        _load(_band, _blockRow);
    }
}

/// <summary>
/// One resolution level above the lowest, as a pipeline of rows. Row <c>t</c> is built from the two sources its parity
/// names, filtered along the row into slot <c>t mod capacity</c> of the ring, and the vertical lifting steps then run on
/// the rows behind it. A row is given once no later step reads or writes it: <c>Lag</c> steps after it arrived.
/// </summary>
internal abstract class LevelRows<T> : IRowSource<T> where T : unmanaged
{
    protected readonly Rect Bounds;
    protected readonly Rect Below;
    protected readonly T[] Ring;
    private readonly IRowSource<T> _source;
    private readonly BandRows<T> _hl;
    private readonly BandRows<T> _lh;
    private readonly BandRows<T> _hh;
    private readonly int _capacity;
    private readonly int _lag;
    private int _step;
    private int _next;

    /// <param name="lag">The last step that touches row <c>j</c> is <c>j + lag</c>, so the ring holds <c>lag + 1</c> rows.</param>
    protected LevelRows(Rect bounds, Rect below, IRowSource<T> source, BandRows<T> hl, BandRows<T> lh, BandRows<T> hh, int lag)
    {
        Bounds = bounds;
        Below = below;
        _source = source;
        _hl = hl;
        _lh = lh;
        _hh = hh;
        _lag = lag;
        _capacity = Math.Min(lag + 1, bounds.Height);
        Ring = new T[checked(_capacity * bounds.Width)];
    }

    /// <summary>The ring. The row filter's scratch is shared by the levels and counted once by their builder.</summary>
    public long HeldBytes => (long)Ring.Length * 4;

    public (T[] Array, int Offset) Next()
    {
        // A level with no samples takes nothing from below.
        if (Bounds.IsEmpty) return (Ring, 0);

        var y = _next++;
        var height = Bounds.Height;

        // A level one row high has no vertical transform, so its row is ready as soon as it is filtered.
        var last = height == 1 ? y : y + _lag;
        for (; _step <= last; _step++)
        {
            if (_step < height) Arrive(_step);
            if (height > 1) Lift(_step);
        }

        return (Ring, Slot(y));
    }

    private void Arrive(int t)
    {
        var absolute = Bounds.Y0 + t;
        var v = absolute >> 1;
        var (low, lowOffset) = (absolute & 1) == 0 ? _source.Next() : _lh.Row(v - (Bounds.Y0 >> 1));
        var (high, highOffset) = (absolute & 1) == 0 ? _hl.Row(v - Below.Y0) : _hh.Row(v - (Bounds.Y0 >> 1));
        FilterRow(t, low, lowOffset, high, highOffset);
    }

    /// <summary>Where row <paramref name="row"/> of the level is in the ring.</summary>
    protected int Slot(int row) => row % _capacity * Bounds.Width;

    protected Span<T> RingRow(int row) => Ring.AsSpan(Slot(row), Bounds.Width);

    /// <summary>Filters row <paramref name="t"/> along the row, from its two band rows, into its slot.</summary>
    protected abstract void FilterRow(int t, T[] low, int lowOffset, T[] high, int highOffset);

    /// <summary>The vertical steps that run when row <paramref name="t"/> has arrived (or, past the last row, to drain).</summary>
    protected abstract void Lift(int t);
}

/// <summary>A 5/3 level. Step 1 runs on the even row <c>t - 1</c>, then step 2 on the odd row <c>t - 2</c>; a ring of 4.</summary>
internal sealed class ReversibleLevel : LevelRows<int>
{
    private readonly int[] _extended;
    private readonly int[] _lifted;

    public ReversibleLevel(
        Rect bounds, Rect below, IRowSource<int> source, BandRows<int> hl, BandRows<int> lh, BandRows<int> hh,
        int[] extended, int[] lifted)
        : base(bounds, below, source, hl, lh, hh, lag: 3)
    {
        _extended = extended;
        _lifted = lifted;
    }

    protected override void FilterRow(int t, int[] low, int lowOffset, int[] high, int highOffset)
    {
        var row = RingRow(t);
        low.AsSpan(lowOffset, Below.Width).CopyTo(row);
        high.AsSpan(highOffset, Bounds.Width - Below.Width).CopyTo(row[Below.Width..]);
        InverseWavelet.RowInPlace53(row, Below.Width, Bounds.X0, Bounds.X1, _extended, _lifted);
    }

    protected override void Lift(int t)
    {
        var height = Bounds.Height;

        // Y0 + j even is a row of step 1, odd of step 2.
        var j = t - 1;
        if ((uint)j < (uint)height && ((Bounds.Y0 + j) & 1) == 0)
        {
            InverseWavelet.UpdateRow53(
                RingRow(j), RingRow(InverseWavelet.MirrorRow(j - 1, height)), RingRow(InverseWavelet.MirrorRow(j + 1, height)));
        }

        j = t - 2;
        if ((uint)j < (uint)height && ((Bounds.Y0 + j) & 1) != 0)
        {
            InverseWavelet.PredictRow53(
                RingRow(j), RingRow(InverseWavelet.MirrorRow(j - 1, height)), RingRow(InverseWavelet.MirrorRow(j + 1, height)));
        }
    }
}

/// <summary>
/// A 9/7 level: <see cref="InverseWavelet"/>'s fused vertical pipeline (cut 3) with its row numbers taken modulo a ring
/// of 6. Row <c>t</c> is scaled as it arrives, then D on <c>t - 1</c>, G on <c>t - 2</c>, B on <c>t - 3</c> and A on
/// <c>t - 4</c>, each only where the row is of that step's parity.
/// </summary>
internal sealed class IrreversibleLevel : LevelRows<float>
{
    private readonly float[] _scratch;

    public IrreversibleLevel(
        Rect bounds, Rect below, IRowSource<float> source, BandRows<float> hl, BandRows<float> lh, BandRows<float> hh,
        float[] scratch)
        : base(bounds, below, source, hl, lh, hh, lag: 5)
    {
        _scratch = scratch;
    }

    protected override void FilterRow(int t, float[] low, int lowOffset, float[] high, int highOffset) =>
        InverseWavelet.FilterRowVector97(
            RingRow(t), Bounds.X0, Bounds.X1,
            low, lowOffset, Below.X0,
            high, highOffset, Bounds.X0 >> 1,
            _scratch);

    protected override void Lift(int t)
    {
        // The vertical scaling is part of the column transform, so a level one row high has none (the caller skips this).
        if (t < Bounds.Height)
            InverseWavelet.ScaleInPlace(RingRow(t), ((Bounds.Y0 + t) & 1) == 0 ? InverseWavelet.K : InverseWavelet.InverseK);

        Step(t - 1, 0, InverseWavelet.Delta);
        Step(t - 2, 1, InverseWavelet.Gamma);
        Step(t - 3, 0, InverseWavelet.Beta);
        Step(t - 4, 1, InverseWavelet.Alpha);
    }

    private void Step(int j, int parity, float c)
    {
        var height = Bounds.Height;
        if ((uint)j >= (uint)height || ((Bounds.Y0 + j) & 1) != parity) return;

        InverseWavelet.LiftRowFrom97(
            RingRow(j), RingRow(InverseWavelet.MirrorRow(j - 1, height)), RingRow(InverseWavelet.MirrorRow(j + 1, height)), c);
    }
}
