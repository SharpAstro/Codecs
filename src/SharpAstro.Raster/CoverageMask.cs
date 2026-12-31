using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpAstro.Raster;

/// <summary>
/// Per-pixel coverage for one paint operation, composited onto an <see cref="RgbaImage"/> when the
/// operation is complete.
///
/// <para><b>Why an operation does not composite as it draws.</b> A stroked polyline is many segments
/// that overlap at every join, and a source-over blend applied per segment darkens those overlaps:
/// a right angle comes out visibly heavier than the two lines meeting at it. Gathering the whole
/// operation's coverage first, by <see cref="MaxRow(int, int, ReadOnlySpan{float})"/> rather than by addition, makes an overlap
/// idempotent, which is what one stroke actually means.</para>
///
/// <para>Only what an operation touched is composited and cleared, so a drawing made of thousands of small marks pays
/// for each mark's own pixels. It used to be the rows alone, each across the whole surface: on a 1,448 px wide page of
/// 2,400 small fills that full-width walk was 40% of the render. Then it was the rectangle around the operation, which
/// for the outline of a box is all of its inside: so each row keeps which of its columns were touched, in up to 64
/// blocks of them.</para>
///
/// <para><b>A mask can hold a band of a larger picture</b> (<see cref="Top"/>): its rows are
/// <c>Top..Top + Height - 1</c>, and <see cref="Row"/>, <see cref="MaxRow(int, int, ReadOnlySpan{float})"/>,
/// <see cref="MaxPixel"/> and a fill all take the picture's row numbers. <see cref="MoveTo"/> gives a mask other rows
/// to hold, so that one mask serves every band of a page.</para>
/// </summary>
public sealed class CoverageMask
{
    private readonly float[] _coverage;
    // Where row 0 starts in _coverage, and how far apart rows are: 0 and Width for a mask of its own, and a window onto
    // a larger picture otherwise.
    private readonly int _start;
    private readonly int _stride;
    // For each row the blocks of columns that hold something, a bit for each, of 1 << BlockShift columns. None for a
    // window onto the caller's array, whose rows are read rather than flushed.
    private readonly ulong[]? _touched;
    private int _dirtyTop = int.MaxValue;
    private int _dirtyBottom = int.MinValue;
    private int _dirtyLeft = int.MaxValue;
    private int _dirtyRight = int.MinValue;

    public CoverageMask(int width, int height) : this(width, height, 0)
    {
    }

    /// <summary>
    /// A mask holding the rows <paramref name="top"/> to <c>top + height - 1</c> of a larger picture, for a picture
    /// drawn a band of rows at a time. <see cref="PolygonRasterizer.FillInto"/> sweeps only those rows, in the
    /// picture's own coordinates, so their coverage is bit for bit that of a mask as tall as the picture. Do not take
    /// the band's top off the points instead: in <see cref="float"/> that rounds them differently.
    /// <para><see cref="Width"/> and <see cref="Height"/> are the size of what the mask holds, not of the picture.</para>
    /// <para><paramref name="top"/> is where the mask starts; <see cref="MoveTo"/> gives it other rows later.</para>
    /// </summary>
    public CoverageMask(int width, int height, int top)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        // So that Top + Height - 1 cannot wrap, and a sweep's loop over the rows ends.
        ArgumentOutOfRangeException.ThrowIfGreaterThan(top, int.MaxValue - height);
        Top = top;
        Width = width;
        Height = height;
        _coverage = new float[checked(width * height)];
        _stride = width;
        _touched = new ulong[height];
        BlockShift = ShiftFor(width);
    }

    /// <summary>
    /// A mask that gathers into the caller's own array rather than one of its own: <paramref name="width"/> x
    /// <paramref name="height"/> pixels whose row <c>y</c> starts at <c>coverage[start + y * stride]</c>, a window onto a
    /// larger picture when the stride is wider than the mask. For a caller that reads the coverage itself instead of
    /// compositing it (SharpAstro.Fonts' glyph and scene rasterizers), at no copy and no second picture. Nothing is
    /// written outside the window: a fill clips to it as to any mask's edges.
    /// <para>A pixel is only ever raised (see <see cref="MaxRow(int, int, ReadOnlySpan{float})"/>), so what the window
    /// holds is the floor: clear it first to read the fill's own coverage.</para>
    /// <para>A window's caller reads <see cref="Row"/> and does not call <see cref="FlushTo"/>: a flush clears (and
    /// composites) the whole rectangle the fill touched, so anything the caller kept there is wiped, not only the pixels
    /// the fill raised.</para>
    /// </summary>
    public CoverageMask(float[] coverage, int start, int stride, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width);
        // The last row's last pixel, in long so that a large picture cannot wrap the check round.
        if (start + ((long)(height - 1) * stride) + width > coverage.Length)
        {
            throw new ArgumentException(
                $"A {width} x {height} window from {start} with rows {stride} apart needs {start + ((long)(height - 1) * stride) + width} values; the array holds {coverage.Length}.",
                nameof(coverage));
        }
        Width = width;
        Height = height;
        _coverage = coverage;
        _start = start;
        _stride = stride;
        BlockShift = ShiftFor(width);
    }

    // The smallest blocks, of 16 columns or more, of which 64 span the width.
    private static int ShiftFor(int width) => Math.Max(4, 32 - BitOperations.LeadingZeroCount((uint)(width - 1)) - 6);

    /// <summary>How far a column is shifted for the number of its block.</summary>
    internal int BlockShift { get; }

    /// <summary>The blocks from the one that holds column <paramref name="left"/> to the one that holds <paramref name="right"/>.</summary>
    internal static ulong BlocksOf(int left, int right, int shift) =>
        (ulong.MaxValue << (left >> shift)) & (ulong.MaxValue >> (63 - (right >> shift)));

    /// <summary>Whether two columns are in one block or in two neighbouring ones, so that no block between them is empty.</summary>
    internal static bool AreNear(int left, int right, int shift) => (right >> shift) - (left >> shift) < 2;

    /// <summary>
    /// Takes the first run of neighbouring blocks out of <paramref name="blocks"/> and gives the columns it spans, up to
    /// but not including <paramref name="to"/>, no further than from <paramref name="left"/> to <paramref name="right"/>
    /// (the outermost columns that hold anything). False when there is none.
    /// </summary>
    internal static bool TakeRun(ref ulong blocks, int shift, int left, int right, out int from, out int to)
    {
        (from, to) = (0, 0);
        if (blocks == 0) return false;
        var first = BitOperations.TrailingZeroCount(blocks);
        var end = first + BitOperations.TrailingZeroCount(~(blocks >> first));
        blocks = end < 64 ? blocks & (ulong.MaxValue << end) : 0;
        from = Math.Max(first << shift, left);
        to = (int)Math.Min((long)end << shift, right + 1L);
        return true;
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>The picture's row number of the first row the mask holds; 0 unless constructed or moved otherwise.</summary>
    public int Top { get; private set; }

    public bool IsEmpty => _dirtyTop > _dirtyBottom;

    /// <summary>
    /// Makes the mask hold the picture's rows <paramref name="top"/> to <c>top + Height - 1</c> from now on, with its
    /// own array kept, so that a page drawn a band of rows at a time needs one mask rather than one per band.
    /// <para>The mask must be empty. <see cref="FlushTo"/> empties it, with a fully transparent colour too. It is
    /// refused rather than cleared, because an operation that vanished would go unnoticed.</para>
    /// <para>It works on a mask over an array of the caller's as well: the window stays where it is in the array, and
    /// only the row numbers change. Such a mask, though, stays non-empty after a fill when its coverage is only read
    /// through <see cref="Row"/>, so moving it then throws. Only <see cref="FlushTo"/> empties it (a fully transparent
    /// colour leaves the image untouched), and that clears what the fill touched in the array too. A caller that wants to
    /// keep those values makes a new mask over the array instead, which allocates no coverage.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="top"/> is negative or above <c>int.MaxValue - Height</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The mask holds coverage that was not flushed, even if <paramref name="top"/> is <see cref="Top"/>.
    /// </exception>
    public void MoveTo(int top)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(top, int.MaxValue - Height);
        if (!IsEmpty)
        {
            throw new InvalidOperationException("The mask holds coverage that was not flushed; flush it before moving it.");
        }

        Top = top;
    }

    /// <summary>The coverage of the picture's row <paramref name="y"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The row is outside <c>Top..Top + Height - 1</c>.</exception>
    public ReadOnlySpan<float> Row(int y)
    {
        // One unsigned comparison for both ends: the constructor's limit on Top keeps a wrapped y - Top above Height.
        if ((uint)(y - Top) >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y), y, $"Row {y} is outside {Top}..{Top + Height - 1}.");
        return _coverage.AsSpan(_start + (y - Top) * _stride, Width);
    }

    /// <summary>
    /// Unions <paramref name="values"/> into the picture's row <paramref name="y"/>, keeping the larger per pixel;
    /// a row the mask does not hold is ignored.
    /// Union rather than sum: see the type's remarks.
    /// </summary>
    public void MaxRow(int y, ReadOnlySpan<float> values) => MaxRow(y, 0, values);

    /// <summary>
    /// Unions <paramref name="values"/> into row <paramref name="y"/> from column <paramref name="x0"/>
    /// on, keeping the larger per pixel: a caller that knows where its span lies hands over only that.
    /// <paramref name="y"/> is the picture's row number; a row the mask does not hold is ignored.
    /// </summary>
    public void MaxRow(int y, int x0, ReadOnlySpan<float> values)
    {
        var held = y - Top;
        if ((uint)held >= (uint)Height) return;
        if (x0 < 0)
        {
            values = values[Math.Min(-x0, values.Length)..];
            x0 = 0;
        }

        var to = Math.Min(values.Length, Width - x0);
        if (to <= 0) return;

        var first = 0;
        while (first < to && values[first] <= 0f) first++;
        if (first == to) return;
        var last = to - 1;
        while (values[last] <= 0f) last--;

        Raise(_coverage.AsSpan(_start + held * _stride + x0 + first, last + 1 - first), values.Slice(first, last + 1 - first));
        Touch(x0 + first, x0 + last, held);
    }

    /// <summary>The larger of the two in every place, but nothing where there is no coverage.</summary>
    private static void Raise(Span<float> row, ReadOnlySpan<float> values)
    {
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var held = ref MemoryMarshal.GetReference(row);
            ref var given = ref MemoryMarshal.GetReference(values[..row.Length]);
            for (; x <= row.Length - 4; x += 4)
            {
                var v = Vector128.LoadUnsafe(ref given, (nuint)x);
                var h = Vector128.LoadUnsafe(ref held, (nuint)x);
                var raised = Vector128.GreaterThan(v, Vector128<float>.Zero) & Vector128.GreaterThan(v, h);
                Vector128.ConditionalSelect(raised, v, h).StoreUnsafe(ref held, (nuint)x);
            }
        }

        for (; x < row.Length; x++)
        {
            var v = values[x];
            if (v > 0f && v > row[x]) row[x] = v;
        }
    }

    /// <summary>Unions a single pixel, for marks too small to have a span. <paramref name="y"/> is the picture's row.</summary>
    public void MaxPixel(int x, int y, float value)
    {
        var held = y - Top;
        if ((uint)x >= (uint)Width || (uint)held >= (uint)Height || value <= 0f) return;

        var i = _start + held * _stride + x;
        if (value > _coverage[i]) _coverage[i] = value;

        if (_touched is not null) _touched[held] |= 1UL << (x >> BlockShift);
        Widen(x, x, held);
    }

    /// <summary>
    /// Unions one value into the picture's row <paramref name="y"/> from column <paramref name="x0"/> up to, but not
    /// including, <paramref name="x1"/>: the inside of a level line. A row the mask does not hold is ignored, and so
    /// are the columns past its edges.
    /// </summary>
    public void MaxRun(int y, int x0, int x1, float value)
    {
        var held = y - Top;
        x0 = Math.Max(x0, 0);
        x1 = Math.Min(x1, Width);
        if ((uint)held >= (uint)Height || x0 >= x1 || value <= 0f) return;

        var row = _coverage.AsSpan(_start + held * _stride + x0, x1 - x0);
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var first = ref MemoryMarshal.GetReference(row);
            var v = Vector128.Create(value);
            for (; x <= row.Length - 4; x += 4)
            {
                var h = Vector128.LoadUnsafe(ref first, (nuint)x);
                Vector128.ConditionalSelect(Vector128.GreaterThan(v, h), v, h).StoreUnsafe(ref first, (nuint)x);
            }
        }

        for (; x < row.Length; x++)
        {
            if (value > row[x]) row[x] = value;
        }

        Touch(x0, x1 - 1, held);
    }

    // The dirty rows are counted from the mask's first row, not the picture's: they are the image's rows in FlushTo.
    private void Touch(int left, int right, int y)
    {
        if (_touched is not null) _touched[y] |= BlocksOf(left, right, BlockShift);
        Widen(left, right, y);
    }

    private void Widen(int left, int right, int y)
    {
        if (y < _dirtyTop) _dirtyTop = y;
        if (y > _dirtyBottom) _dirtyBottom = y;
        if (left < _dirtyLeft) _dirtyLeft = left;
        if (right > _dirtyRight) _dirtyRight = right;
    }

    /// <summary>
    /// Composites what has been gathered onto <paramref name="image"/> in <paramref name="color"/>,
    /// and clears it ready for the next operation, which a fully transparent colour does as well: it
    /// paints nothing, but what it gathered must not carry into the next operation.
    /// <para>The image holds the same rows as the mask: the picture's row <c>y</c> goes onto the image's row
    /// <c>y - Top</c>, and rows past the image's height are dropped. So the image's clip and content transform are in
    /// its own coordinates, not the picture's. An image with fewer rows than the mask (a last, shorter band) thus takes
    /// the rows it has, and the rest of the coverage is dropped and cleared.</para>
    /// </summary>
    public void FlushTo(RgbaImage image, RGBAColor32 color)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (IsEmpty) return;

        var small = AreNear(_dirtyLeft, _dirtyRight, BlockShift);
        for (var y = _dirtyTop; y <= _dirtyBottom; y++)
        {
            var blocks = ulong.MaxValue;
            if (_touched is not null) (blocks, _touched[y]) = (_touched[y], 0);
            if (small) FlushRun(image, color, y, _dirtyLeft, _dirtyRight + 1);
            else
            {
                while (TakeRun(ref blocks, BlockShift, _dirtyLeft, _dirtyRight, out var from, out var to)) FlushRun(image, color, y, from, to);
            }
        }

        _dirtyTop = int.MaxValue;
        _dirtyBottom = int.MinValue;
        _dirtyLeft = int.MaxValue;
        _dirtyRight = int.MinValue;
    }

    private void FlushRun(RgbaImage image, RGBAColor32 color, int y, int from, int to)
    {
        var run = _coverage.AsSpan(_start + y * _stride + from, to - from);
        var seen = Math.Min(to, image.Width) - from;
        // Coverage scales the source alpha, which is what makes a half-covered pixel a half strength
        // mark rather than a differently coloured one: RgbaImage.CoverageAlpha, a row at a time.
        if (color.Alpha != 0 && y < image.Height && seen > 0) image.BlendCoverageRow(y, from, run[..seen], color);
        run.Clear();
    }
}
