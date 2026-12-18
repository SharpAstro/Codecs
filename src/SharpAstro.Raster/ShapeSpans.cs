namespace SharpAstro.Raster;

/// <summary>
/// Takes the spans a <see cref="ShapeSpans"/> walk cuts a shape into: each a half-open box of whole pixels,
/// [x0, x1) x [y0, y1), never empty, in the coordinates the shape was given in.
/// </summary>
public interface ISpanSink
{
    /// <summary>Takes one span.</summary>
    void Fill(int x0, int y0, int x1, int y1);
}

/// <summary>
/// Cuts lines and ellipses into spans of whole pixels for anything that can fill a rectangle. <see cref="RgbaImage"/>
/// draws its lines and ellipses through these walks, and from DIR.Lib 14.2 DIR.Lib's <c>Renderer</c> can draw through them
/// where a backend has no drawing of its own, so each shape can have one implementation. Nothing here is anti-aliased, and a walk only cuts:
/// clipping, colour and blending are the sink's.
/// </summary>
/// <remarks>
/// <para>The sink is passed by <c>ref</c>, so a struct sink is called directly, with no copy, no allocation and no
/// interface dispatch, and whatever it counts is still there when the walk returns.</para>
/// <para><b>Lines</b> are DIR.Lib's renderer code, unchanged: the ends truncated to whole pixels and both drawn; an
/// axis-aligned line one span, a short diagonal (under 200 px) Bresenham with a square of the thickness at each step, a
/// longer one a rotated quad filled a row at a time.</para>
/// <para><b>Ellipses follow one rule:</b> a pixel is in the ellipse inscribed in [x0, x1) x [y0, y1) when its centre
/// is inside it; a centre on the edge is outside, so a fill and a 1 px outline stay inside the box. It is worked in doubled coordinates, where the box's centre is x0 + x1, its half width x1 - x0 and a pixel's
/// centre 2x + 1, so the test is exact integer arithmetic and every ellipse is its own mirror image about its box's
/// centre. An outline is the ellipse grown by half its stroke less the ellipse shrunk by half of it, so the stroke is
/// centred on the edge, and a fill of the shrunk ellipse and the outline together are exactly a fill of the grown one.
/// Each row is one span (or two, either side of an outline's hole), so no pixel is given twice.</para>
/// </remarks>
public static class ShapeSpans
{
    /// <summary>
    /// A line between two points, <paramref name="thickness"/> pixels thick (at least 1). The ends are truncated to
    /// whole pixels and both are drawn. An axis-aligned line is one span; a short diagonal (under 200 px) is
    /// Bresenham, a longer one a scanline-filled rotated quad.
    /// </summary>
    public static void Line<TSink>(float x0, float y0, float x1, float y1, int thickness, ref TSink sink)
        where TSink : ISpanSink
    {
        var t = Math.Max(1, thickness);
        var halfT = (t - 1) / 2;
        var ix0 = (int)x0;
        var iy0 = (int)y0;
        var ix1 = (int)x1;
        var iy1 = (int)y1;

        // Horizontal
        if (iy0 == iy1)
        {
            var xMin = Math.Min(ix0, ix1);
            var xMax = Math.Max(ix0, ix1);
            sink.Fill(xMin, iy0 - halfT, xMax + 1, iy0 - halfT + t);
            return;
        }

        // Vertical
        if (ix0 == ix1)
        {
            var yMin = Math.Min(iy0, iy1);
            var yMax = Math.Max(iy0, iy1);
            sink.Fill(ix0 - halfT, yMin, ix0 - halfT + t, yMax + 1);
            return;
        }

        // Diagonal: heuristic — Bresenham for short lines (< 200px), scanline quad for longer.
        // Scanline setup (sqrt, 4 corners, edge arrays) has ~300ns overhead that dominates
        // short lines but pays off at ~200px+ where per-pixel Bresenham becomes expensive.
        var fdx = (double)(ix1 - ix0);
        var fdy = (double)(iy1 - iy0);
        var lenSq = fdx * fdx + fdy * fdy;
        if (lenSq < 0.25) return;

        if (lenSq < 200 * 200)
        {
            // Short diagonal: Bresenham per-pixel
            var dx = Math.Abs(ix1 - ix0);
            var dy = Math.Abs(iy1 - iy0);
            var sx = ix0 < ix1 ? 1 : -1;
            var sy = iy0 < iy1 ? 1 : -1;
            var err = dx - dy;

            while (true)
            {
                sink.Fill(ix0 - halfT, iy0 - halfT, ix0 - halfT + t, iy0 - halfT + t);
                if (ix0 == ix1 && iy0 == iy1) break;
                var e2 = 2 * err;
                if (e2 > -dy) { err -= dy; ix0 += sx; }
                if (e2 < dx) { err += dx; iy0 += sy; }
            }
            return;
        }

        // Long diagonal: scanline-filled rotated quad (ImageMagick approach).
        // Compute a thin rectangle from the line endpoints, then fill it row by row
        // with horizontal spans. O(height) calls vs O(length) per-pixel.
        var len = Math.Sqrt(lenSq);

        // Perpendicular half-width
        var hw = t * 0.5;
        var nx = -fdy / len * hw;
        var ny = fdx / len * hw;

        // 4 corners of the rotated quad
        double c0x = ix0 + nx, c0y = iy0 + ny;
        double c1x = ix0 - nx, c1y = iy0 - ny;
        double c2x = ix1 - nx, c2y = iy1 - ny;
        double c3x = ix1 + nx, c3y = iy1 + ny;

        // Scanline Y range
        var scanYMin = (int)Math.Floor(Math.Min(Math.Min(c0y, c1y), Math.Min(c2y, c3y)));
        var scanYMax = (int)Math.Ceiling(Math.Max(Math.Max(c0y, c1y), Math.Max(c2y, c3y)));

        // Edges: c0→c3, c3→c2, c2→c1, c1→c0
        ReadOnlySpan<double> edgeX = [c0x, c3x, c2x, c1x, c0x];
        ReadOnlySpan<double> edgeY = [c0y, c3y, c2y, c1y, c0y];

        for (var y = scanYMin; y <= scanYMax; y++)
        {
            var scanY = y + 0.5; // sample at pixel center
            var xLeft = double.MaxValue;
            var xRight = double.MinValue;

            for (var e = 0; e < 4; e++)
            {
                var ey0d = edgeY[e];
                var ey1d = edgeY[e + 1];
                // Does scanline cross this edge?
                if ((ey0d <= scanY && ey1d > scanY) || (ey1d <= scanY && ey0d > scanY))
                {
                    var et = (scanY - ey0d) / (ey1d - ey0d);
                    var ex = edgeX[e] + et * (edgeX[e + 1] - edgeX[e]);
                    if (ex < xLeft) xLeft = ex;
                    if (ex > xRight) xRight = ex;
                }
            }

            if (xLeft <= xRight)
            {
                // Round (not floor/ceil) to keep spans tight — prevents 3px-wide
                // spans for thickness=1 diagonals where the quad is only 1px wide
                var spanLeft = (int)Math.Round(xLeft);
                var spanRight = (int)Math.Round(xRight);
                if (spanRight <= spanLeft) spanRight = spanLeft + 1;
                sink.Fill(spanLeft, y, spanRight, y + 1);
            }
        }
    }

    /// <summary>
    /// The ellipse inscribed in the half-open box [<paramref name="x0"/>, <paramref name="x1"/>) x
    /// [<paramref name="y0"/>, <paramref name="y1"/>), filled: the pixels whose centres are inside it (not on its edge), one span a row.
    /// An empty box (<paramref name="x1"/> at or left of <paramref name="x0"/>, or likewise for y) gives nothing.
    /// </summary>
    public static void FilledEllipse<TSink>(int x0, int y0, int x1, int y1, ref TSink sink)
        where TSink : ISpanSink
    {
        if (x1 <= x0 || y1 <= y0) return;

        long sx = (long)x0 + x1, sy = (long)y0 + y1;
        long a = (long)x1 - x0, b = (long)y1 - y0;
        for (var y = y0; y < y1; y++)
        {
            var reach = Reach(a, b, (2L * y) + 1 - sy, sx);
            if (reach < 0) continue;
            sink.Fill((int)((sx - 1 - reach) / 2), y, (int)((sx - 1 + reach) / 2) + 1, y + 1);
        }
    }

    /// <summary>
    /// The outline of the ellipse inscribed in the half-open box [<paramref name="x0"/>, <paramref name="x1"/>) x
    /// [<paramref name="y0"/>, <paramref name="y1"/>), <paramref name="strokeWidth"/> pixels wide (truncated to a whole
    /// number, at least 1) and centred on the ellipse's edge: the pixels whose centres are inside the ellipse grown by
    /// half the stroke and not inside the one shrunk by half of it (a centre on an edge is not inside). A stroke of 1 stays
    /// inside the box; a wider one reaches past it by half of itself.
    /// The corners may come in either order; a box under 2 px in either direction gives nothing.
    /// </summary>
    public static void EllipseOutline<TSink>(int x0, int y0, int x1, int y1, float strokeWidth, ref TSink sink)
        where TSink : ISpanSink
    {
        var (l, r) = x0 <= x1 ? (x0, x1) : (x1, x0);
        var (t, b) = y0 <= y1 ? (y0, y1) : (y1, y0);
        if ((long)r - l < 2 || (long)b - t < 2) return;

        var w = Math.Max(1, (int)strokeWidth);
        long sx = (long)l + r, sy = (long)t + b;
        long width = (long)r - l, height = (long)b - t;
        for (var y = t - w; y < b + w; y++)
        {
            var q = (2L * y) + 1 - sy;
            var outer = Reach(width + w, height + w, q, sx);
            if (outer < 0) continue;

            var left = (int)((sx - 1 - outer) / 2);
            var right = (int)((sx - 1 + outer) / 2) + 1;
            var inner = Reach(width - w, height - w, q, sx);
            if (inner < 0)
            {
                sink.Fill(left, y, right, y + 1);
                continue;
            }

            // The hole is [holeLeft, holeRight); the shrunk ellipse lies inside the grown one, so both sides are
            // at least empty, and an empty side is not given.
            var holeLeft = (int)((sx - 1 - inner) / 2);
            var holeRight = (int)((sx - 1 + inner) / 2) + 1;
            if (holeLeft > left) sink.Fill(left, y, holeLeft, y + 1);
            if (right > holeRight) sink.Fill(holeRight, y, right, y + 1);
        }
    }

    /// <summary>
    /// How far a row of an ellipse reaches, in doubled coordinates: the largest offset <c>p</c> from the box's centre
    /// that a pixel centre can have (the parity of <paramref name="s"/> + 1, since a centre is 2x + 1 - s) with
    /// (p / a)^2 + (q / b)^2 below 1 (on the edge is outside), for the doubled half width <paramref name="a"/>, half height
    /// <paramref name="b"/> and row offset <paramref name="q"/>. The row's pixels in the ellipse are those whose offsets
    /// lie in [-p, p]. -1 when there are none, or the ellipse has no width or height.
    /// </summary>
    private static long Reach(long a, long b, long q, long s)
    {
        if (a <= 0 || b <= 0 || Math.Abs(q) >= b) return -1;

        // p^2 b^2 < a^2 (b^2 - q^2), exactly: 128 bits, as the products of two doubled box sizes can pass 64.
        var bb = (Int128)b * b;
        var limit = (Int128)a * a * (bb - ((Int128)q * q));
        var ratio = (double)q / b;
        var p = (long)Math.Floor(a * Math.Sqrt(Math.Max(0, 1 - (ratio * ratio))));
        while (p > 0 && (Int128)p * p * bb >= limit) p--;
        while ((Int128)(p + 1) * (p + 1) * bb < limit) p++;

        // A pixel centre's offset has the parity of s + 1; the largest of that parity at or under p.
        if (((p + s + 1) & 1) != 0) p--;
        return p;
    }
}
