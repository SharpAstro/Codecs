namespace SharpAstro.Raster;

// Lines, polylines and ellipses, as DIR.Lib's RgbaImageRenderer drew them (taken from DIR.Lib commit
// 2486c72, the code unchanged): the same arithmetic and the same FillRect calls, so every pixel is the same.
// None of it is anti-aliased; only PolygonRasterizer is. Every write goes through FillRect, so the clip and the
// content transform apply to all of it as they do to a rectangle.
public sealed partial class RgbaImage
{
    /// <summary>
    /// Draws a line between two points with the given colour and thickness (pixels, at least 1). The ends
    /// are truncated to whole pixels and both are drawn. An axis-aligned line is one rectangle; a short
    /// diagonal (under 200 px) is Bresenham, a longer one a scanline-filled rotated quad.
    /// </summary>
    public void DrawLine(float x0, float y0, float x1, float y1, RGBAColor32 color, int thickness = 1)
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
            FillRect(xMin, iy0 - halfT, xMax + 1, iy0 - halfT + t, color);
            return;
        }

        // Vertical
        if (ix0 == ix1)
        {
            var yMin = Math.Min(iy0, iy1);
            var yMax = Math.Max(iy0, iy1);
            FillRect(ix0 - halfT, yMin, ix0 - halfT + t, yMax + 1, color);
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
                FillRect(ix0 - halfT, iy0 - halfT, ix0 - halfT + t, iy0 - halfT + t, color);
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
                FillRect(spanLeft, y, spanRight, y + 1, color);
            }
        }
    }

    /// <summary>
    /// Draws a dashed line between two points. <paramref name="dashLength"/>
    /// is the on-stroke run, <paramref name="gapLength"/> the off-stroke gap,
    /// both measured along the segment in pixels. Equivalent to SVG
    /// <c>stroke-dasharray="dashLength gapLength"</c> with the pattern reset
    /// at the start of each call (no phase continuity across segments).
    /// Either length being &lt;= 0 degrades to a solid <see cref="DrawLine"/>.
    /// Emits one <see cref="DrawLine"/> per visible dash.
    /// </summary>
    public void DrawLineDashed(float x0, float y0, float x1, float y1,
        RGBAColor32 color, float dashLength, float gapLength, int thickness = 1)
    {
        if (dashLength <= 0f || gapLength <= 0f)
        {
            DrawLine(x0, y0, x1, y1, color, thickness);
            return;
        }

        var dx = x1 - x0;
        var dy = y1 - y0;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len <= 0f) return;

        var ux = dx / len;
        var uy = dy / len;
        var period = dashLength + gapLength;
        var t = 0f;
        while (t < len)
        {
            var dashEnd = MathF.Min(t + dashLength, len);
            DrawLine(x0 + ux * t, y0 + uy * t, x0 + ux * dashEnd, y0 + uy * dashEnd, color, thickness);
            t += period;
        }
    }

    /// <summary>
    /// Draws a connected sequence of line segments through <paramref name="points"/>.
    /// Equivalent to calling <see cref="DrawLine"/> for each consecutive pair.
    /// No special join handling — for thick strokes corners can show small gaps;
    /// callers needing rounded joins can stamp a small <see cref="FillEllipse"/>
    /// at each interior vertex.
    /// </summary>
    public void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, int thickness = 1)
    {
        if (points.Length < 2) return;
        for (var i = 1; i < points.Length; i++)
        {
            DrawLine(points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y, color, thickness);
        }
    }

    /// <summary>
    /// Dashed variant of <see cref="DrawPolyline"/>. Each segment is dashed
    /// independently (no phase continuity across vertices) — sufficient for
    /// charts/axes/grid lines that match ImageMagick's <c>StrokeDashArray</c>
    /// behaviour. See <see cref="DrawLineDashed"/> for the dash/gap semantics.
    /// </summary>
    public void DrawPolylineDashed(ReadOnlySpan<(float X, float Y)> points,
        RGBAColor32 color, float dashLength, float gapLength, int thickness = 1)
    {
        if (points.Length < 2) return;
        for (var i = 1; i < points.Length; i++)
        {
            DrawLineDashed(points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y,
                color, dashLength, gapLength, thickness);
        }
    }

    /// <summary>
    /// Draws the outline of the ellipse inscribed in the half-open box
    /// [<paramref name="x0"/>, <paramref name="x1"/>) x [<paramref name="y0"/>, <paramref name="y1"/>).
    /// A stroke of 1 or less is the midpoint algorithm (one pixel per row on each side); a wider one fills the
    /// ring between an outer and an inner ellipse, scanline by scanline. A box under 2 px in either direction
    /// draws nothing.
    /// </summary>
    public void DrawEllipse(int x0, int y0, int x1, int y1, RGBAColor32 color, float strokeWidth = 1f)
    {
        var icx = (x0 + x1) / 2;
        var icy = (y0 + y1) / 2;
        var irx = Math.Abs(x1 - x0) / 2;
        var iry = Math.Abs(y1 - y0) / 2;
        if (irx < 1 || iry < 1) return;

        var sw = Math.Max(1, (int)strokeWidth);

        if (sw <= 1)
        {
            // Midpoint algorithm with direct pixel buffer writes
            long rx2 = (long)irx * irx;
            long ry2 = (long)iry * iry;
            long twoRx2 = 2 * rx2;
            long twoRy2 = 2 * ry2;

            var x = 0;
            var y = iry;
            long px = 0;
            long py = twoRx2 * y;

            var spanX0 = 0;
            var spanY = y;
            var d1 = ry2 - rx2 * iry + rx2 / 4.0;
            while (px < py)
            {
                x++;
                px += twoRy2;
                if (d1 < 0)
                {
                    d1 += ry2 + px;
                }
                else
                {
                    EmitSpan(icx, icy, spanX0, x - 1, spanY, color);
                    y--;
                    py -= twoRx2;
                    d1 += ry2 + px - py;
                    spanX0 = x;
                    spanY = y;
                }
            }
            EmitSpan(icx, icy, spanX0, x, spanY, color);

            var d2 = ry2 * (x + 0.5) * (x + 0.5) + rx2 * (y - 1.0) * (y - 1.0) - rx2 * ry2;
            while (y >= 0)
            {
                y--;
                py -= twoRx2;
                if (d2 > 0)
                {
                    d2 += rx2 - py;
                }
                else
                {
                    x++;
                    px += twoRy2;
                    d2 += rx2 - py + px;
                }
                EmitSpan(icx, icy, x, x, y, color);
            }
        }
        else
        {
            // Thick outline: trace outer and inner ellipses, fill the ring scanline by scanline.
            // Uses sqrt per row (acceptable for thick outlines which are less frequent).
            var halfSW = sw / 2;
            var outerRx = irx + halfSW;
            var outerRy = iry + halfSW;
            var innerRx = Math.Max(0, irx - halfSW);
            var innerRy = Math.Max(0, iry - halfSW);
            ScanlineEllipseRing(icx, icy, outerRx, outerRy, innerRx, innerRy, color);
        }
    }

    private void EmitSpan(int cx, int cy, int x0, int x1, int y, RGBAColor32 color)
    {
        FillRect(cx + x0, cy + y, cx + x1 + 1, cy + y + 1, color);
        FillRect(cx + x0, cy - y, cx + x1 + 1, cy - y + 1, color);
        FillRect(cx - x1, cy + y, cx - x0 + 1, cy + y + 1, color);
        FillRect(cx - x1, cy - y, cx - x0 + 1, cy - y + 1, color);
    }

    // Scanline ring fill for thick ellipse outlines. Uses sqrt per row for outer/inner
    // ellipse intersections, filling horizontal spans between them.
    private void ScanlineEllipseRing(int cx, int cy, int outerRx, int outerRy,
        int innerRx, int innerRy, RGBAColor32 color)
    {
        for (var dy = -outerRy; dy <= outerRy; dy++)
        {
            var y = cy + dy;

            // Outer ellipse X half-width at this row
            var outerTerm = 1.0 - (double)(dy * dy) / (outerRy * outerRy);
            if (outerTerm < 0) continue;
            var outerHalfW = (int)Math.Round(outerRx * Math.Sqrt(outerTerm));

            // Inner ellipse X half-width (the hole)
            var innerTerm = innerRy > 0 ? 1.0 - (double)(dy * dy) / (innerRy * innerRy) : -1.0;
            if (innerTerm <= 0 || innerRx < 1)
            {
                // No inner ellipse at this row — fill full outer span
                FillRect(cx - outerHalfW, y, cx + outerHalfW, y + 1, color);
            }
            else
            {
                var innerHalfW = (int)Math.Round(innerRx * Math.Sqrt(innerTerm));

                // Left arc
                if (outerHalfW > innerHalfW)
                {
                    FillRect(cx - outerHalfW, y, cx - innerHalfW, y + 1, color);
                    // Right arc
                    FillRect(cx + innerHalfW, y, cx + outerHalfW, y + 1, color);
                }
            }
        }
    }

    /// <summary>
    /// Fills the ellipse inscribed in the half-open box [<paramref name="x0"/>, <paramref name="x1"/>) x
    /// [<paramref name="y0"/>, <paramref name="y1"/>): each row is sampled at its centre and takes the pixels
    /// whose centres are inside. An empty box draws nothing.
    /// </summary>
    public void FillEllipse(int x0, int y0, int x1, int y1, RGBAColor32 color)
    {
        var cx = (x0 + x1) * 0.5f;
        var cy = (y0 + y1) * 0.5f;
        var rx = (x1 - x0) * 0.5f;
        var ry = (y1 - y0) * 0.5f;

        if (rx <= 0 || ry <= 0) return;

        var rxSq = rx * rx;
        var rySq = ry * ry;

        for (var y = y0; y < y1; y++)
        {
            var dy = y + 0.5f - cy;
            var xSpan = rxSq * (1 - dy * dy / rySq);
            if (xSpan <= 0) continue;
            var halfW = MathF.Sqrt(xSpan);
            var left = (int)MathF.Ceiling(cx - halfW);
            var right = (int)MathF.Floor(cx + halfW);
            FillRect(left, y, right + 1, y + 1, color);
        }
    }
}
