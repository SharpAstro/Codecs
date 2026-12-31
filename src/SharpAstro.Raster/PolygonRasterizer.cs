using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpAstro.Raster;

/// <summary>
/// Gathers anti-aliased coverage for contours into a <see cref="CoverageMask"/> by scanline sweep.
///
/// <para>Slices the plane into horizontal bands and pairs edge crossings by fill rule, nonzero
/// winding or even-odd, so a hole is a hole whether it comes from a separate contour or from one
/// contour looping back through itself. Unlike a triangulator it emits the spans directly, because
/// a software target wants runs of pixels rather than triangles.</para>
///
/// <para><b>Anti-aliasing is not decoration when the output is small.</b> Testing pixel centres
/// turns a downscaled drawing into noise: every hairline either lands on a centre and draws at full
/// strength or misses and vanishes, so a regular hatch becomes a moire. Coverage is accumulated over
/// horizontal sub-scanlines per pixel row (<see cref="DefaultSubSamples"/> unless asked), each contributing exact
/// fractional x coverage at its span ends, which is where the quality actually comes from: the
/// vertical direction is sampled, the horizontal direction is analytic.</para>
///
/// <para>Cost is O(edges log edges) to sort plus O(active edges) per sub-scanline. The active edge
/// list is carried across rows rather than rebuilt, so a page of many small shapes does not pay a
/// full scan per row.</para>
/// </summary>
public sealed class PolygonRasterizer
{
    /// <summary>
    /// Vertical sub-scanlines per pixel row unless asked otherwise. Four is the knee: it resolves the
    /// near-horizontal hairlines a drawing is full of, and going to eight costs another full sweep for
    /// a difference that does not survive being looked at in a small image.
    /// </summary>
    public const int DefaultSubSamples = 4;

    private readonly int _subSamples;

    /// <summary>
    /// A rasterizer at <see cref="DefaultSubSamples"/>. An explicit constructor, not a default value on the
    /// other one, so that a call site compiled against 3.46 to 4.5 (which bound to <c>.ctor()</c>) still runs.
    /// </summary>
    public PolygonRasterizer() : this(DefaultSubSamples)
    {
    }

    /// <param name="subSamples">
    /// Vertical sub-scanlines per pixel row, at least 1: a row's coverage is sampled at that many evenly
    /// spaced heights, while across the row it stays exact. A glyph rasterizer that lets its caller choose
    /// (SharpAstro.Fonts' SmoothRasterizer) passes the choice on.
    /// </param>
    public PolygonRasterizer(int subSamples)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(subSamples, 1);
        _subSamples = subSamples;
    }

    private readonly record struct Edge(float YMin, float YMax, float XAtYMin, float DxDy, int Dir);

    private readonly List<Edge> _edges = new(256);
    private readonly List<int> _active = new(64);
    private readonly List<(float X, int Dir)> _crossings = new(64);
    private float[] _coverage = [];

    /// <summary>
    /// The pixel rows the last <see cref="FillInto"/> walked. For tests: skipping the rows a mask does not hold
    /// changes no pixel, only the work done, so nothing else can see it.
    /// </summary>
    internal int RowsSwept { get; private set; }

    /// <summary>
    /// Gathers coverage for <paramref name="points"/> (flat x,y pairs, already in device pixels)
    /// into <paramref name="target"/>. Each contour is implicitly closed. The caller composites,
    /// which is what lets a stroke union many overlapping quads before painting once.
    /// <paramref name="contourStarts"/> holds each contour's first vertex in POINT-PAIR units;
    /// empty means a single contour spanning every point. Only the rows <paramref name="target"/> holds are swept
    /// (from <see cref="CoverageMask.Top"/>), with <paramref name="points"/> still in the whole picture's coordinates.
    /// </summary>
    public void FillInto(CoverageMask target, ReadOnlySpan<float> points,
        ReadOnlySpan<int> contourStarts, bool evenOdd)
    {
        ArgumentNullException.ThrowIfNull(target);

        RowsSwept = 0;
        var n = points.Length / 2;
        if (n < 3) return;

        BuildEdges(points, contourStarts, n);
        if (_edges.Count == 0) return;

        // Sorting by YMin is what makes the active list a moving window rather than a rescan. A cached
        // delegate: given a struct comparer, the span sort boxes it and makes a delegate on every call.
        // The order among equal YMin does not reach a pixel (see SortByX).
        CollectionsMarshal.AsSpan(_edges).Sort(ByYMin);

        float minY = float.MaxValue, maxY = float.MinValue;
        foreach (var e in _edges)
        {
            if (e.YMin < minY) minY = e.YMin;
            if (e.YMax > maxY) maxY = e.YMax;
        }

        // Clamped to the rows the mask holds and nothing more: no coordinate is moved, so a band's rows are computed
        // with the same numbers as the whole picture's. Edges that began above the first row join on it, in order.
        var yStart = Math.Max(target.Top, (int)MathF.Floor(minY));
        var yEnd = Math.Min(target.Top + target.Height - 1, (int)MathF.Ceiling(maxY));
        if (yStart > yEnd) return;

        // The row buffer is all zero between rows (and between calls): each row clears the columns its spans
        // wrote, between lo and hi and in the blocks they touched, and hands over only those. It used to clear and
        // hand over the whole surface width, so a small fill on a wide page cleared and scanned the row twice for
        // every row it covered, which was 40% of rendering a page of 2,400 small fills.
        if (_coverage.Length < target.Width) _coverage = new float[target.Width];
        var coverage = _coverage.AsSpan(0, target.Width);

        _active.Clear();
        var next = 0;
        var weight = 1f / _subSamples;
        var shift = target.BlockShift;

        for (var py = yStart; py <= yEnd; py++)
        {
            int lo = int.MaxValue, hi = -1;
            var blocks = 0UL;
            RowsSwept++;

            var rowBottom = py + 1f;
            while (next < _edges.Count && _edges[next].YMin < rowBottom) _active.Add(next++);

            // Compacted in place rather than with RemoveAll, whose predicate would capture `py` and
            // allocate a closure on every row of every fill.
            var keep = 0;
            for (var i = 0; i < _active.Count; i++)
            {
                if (_edges[_active[i]].YMax > py) _active[keep++] = _active[i];
            }
            _active.RemoveRange(keep, _active.Count - keep);

            if (_active.Count == 0)
            {
                // Nothing overlaps this row, but later rows may: keep sweeping rather than stopping.
                continue;
            }

            for (var s = 0; s < _subSamples; s++)
            {
                var sy = py + (s + 0.5f) / _subSamples;
                _crossings.Clear();

                foreach (var i in _active)
                {
                    var e = _edges[i];
                    if (sy < e.YMin || sy >= e.YMax) continue;
                    _crossings.Add((e.XAtYMin + (sy - e.YMin) * e.DxDy, e.Dir));
                }

                if (_crossings.Count < 2) continue;
                var crossings = CollectionsMarshal.AsSpan(_crossings);
                SortByX(crossings);

                var winding = 0;
                for (var c = 0; c < crossings.Length - 1; c++)
                {
                    winding += crossings[c].Dir;
                    var inside = evenOdd
                        ? ((c + 1) & 1) == 1          // parity of crossings passed
                        : winding != 0;
                    if (!inside) continue;

                    AddSpan(coverage, crossings[c].X, crossings[c + 1].X, weight, shift, ref lo, ref hi, ref blocks);
                }
            }

            if (hi < lo) continue;
            if (CoverageMask.AreNear(lo, hi, shift)) HandOver(target, coverage, py, lo, hi + 1);
            else
            {
                while (CoverageMask.TakeRun(ref blocks, shift, lo, hi, out var from, out var to)) HandOver(target, coverage, py, from, to);
            }
        }
    }

    private static void HandOver(CoverageMask target, Span<float> coverage, int y, int from, int to)
    {
        var touched = coverage[from..to];
        target.MaxRow(y, from, touched);
        touched.Clear();
    }

    private static readonly Comparison<Edge> ByYMin = static (p, q) => p.YMin.CompareTo(q.YMin);

    private static readonly Comparison<(float X, int Dir)> ByX = static (p, q) => p.X.CompareTo(q.X);

    /// <summary>
    /// The crossings of one sub-scanline in x order: an insertion sort for the few a sub-scanline usually
    /// has, which a delegate-driven sort spent 6% of a vector page's render on. <para>The order among equal
    /// x does not reach a pixel, so neither does a stable sort where an unstable one was: the span between
    /// two equal crossings is empty, and the winding (or parity) past a run of equal crossings is the same
    /// in any order, so every span of positive width is inside or outside exactly as before.</para>
    /// </summary>
    private static void SortByX(Span<(float X, int Dir)> crossings)
    {
        if (crossings.Length > 32)
        {
            crossings.Sort(ByX);
            return;
        }

        for (var i = 1; i < crossings.Length; i++)
        {
            var item = crossings[i];
            var j = i - 1;
            // CompareTo, not >, so a NaN crossing sorts as the comparison above sorts it.
            while (j >= 0 && crossings[j].X.CompareTo(item.X) > 0)
            {
                crossings[j + 1] = crossings[j];
                j--;
            }
            crossings[j + 1] = item;
        }
    }

    private void BuildEdges(ReadOnlySpan<float> points, ReadOnlySpan<int> contourStarts, int n)
    {
        _edges.Clear();

        if (contourStarts.Length > 1)
        {
            for (var c = 0; c < contourStarts.Length; c++)
            {
                var from = contourStarts[c];
                var to = c + 1 < contourStarts.Length ? contourStarts[c + 1] : n;
                AddContour(points, from, to);
            }
        }
        else
        {
            AddContour(points, 0, n);
        }
    }

    private void AddContour(ReadOnlySpan<float> points, int from, int to)
    {
        var count = to - from;
        if (count < 3) return;

        for (var i = 0; i < count; i++)
        {
            var a = from + i;
            var b = from + (i + 1) % count;   // implicitly closed

            var x0 = points[a * 2];
            var y0 = points[a * 2 + 1];
            var x1 = points[b * 2];
            var y1 = points[b * 2 + 1];

            // A horizontal edge crosses no scanline, and including it would double-count the vertex
            // it shares with its neighbours.
            if (y0 == y1) continue;

            if (y0 < y1) _edges.Add(new Edge(y0, y1, x0, (x1 - x0) / (y1 - y0), +1));
            else _edges.Add(new Edge(y1, y0, x1, (x0 - x1) / (y0 - y1), -1));
        }
    }

    /// <summary>
    /// Adds <paramref name="weight"/> coverage across [xa, xb), exact at both ends. The fractional
    /// endpoints are where horizontal anti-aliasing comes from, so this is deliberately not a
    /// rounded span. Widens [<paramref name="lo"/>, <paramref name="hi"/>] to the columns it wrote, and adds
    /// their blocks to <paramref name="blocks"/>.
    /// </summary>
    private static void AddSpan(Span<float> coverage, float xa, float xb, float weight, int shift, ref int lo, ref int hi,
        ref ulong blocks)
    {
        if (xb <= xa) return;

        var width = coverage.Length;
        if (xa < 0f) xa = 0f;
        if (xb > width) xb = width;
        if (xb <= xa) return;

        // Neither is below 0, so cutting the fraction off is the floor of it, and costs no call where that is one.
        var ia = (int)xa;
        var ib = (int)xb;

        // Both inside the row: xa is at least 0 and below xb, which is at most the width.
        if (ia < lo) lo = ia;
        var last = Math.Min(ib, width - 1);
        if (last > hi) hi = last;
        blocks |= CoverageMask.BlocksOf(ia, last, shift);

        if (ia == ib)
        {
            if (ia < width) coverage[ia] += (xb - xa) * weight;
            return;
        }

        coverage[ia] += (ia + 1 - xa) * weight;
        AddTo(coverage[(ia + 1)..ib], weight);
        if (ib < width) coverage[ib] += (xb - ib) * weight;
    }

    private static void AddTo(Span<float> values, float weight)
    {
        var i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var first = ref MemoryMarshal.GetReference(values);
            var each = Vector128.Create(weight);
            for (; i <= values.Length - 4; i += 4) (Vector128.LoadUnsafe(ref first, (nuint)i) + each).StoreUnsafe(ref first, (nuint)i);
        }

        for (; i < values.Length; i++) values[i] += weight;
    }
}
