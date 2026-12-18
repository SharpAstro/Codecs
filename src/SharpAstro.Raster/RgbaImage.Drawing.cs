namespace SharpAstro.Raster;

// Lines, polylines and ellipses, cut into spans by ShapeSpans (which DIR.Lib's Renderer can walk too from DIR.Lib 14.2,
// so each shape can have one implementation) and filled here. The lines are DIR.Lib's RgbaImageRenderer drawing (taken from DIR.Lib commit
// 2486c72, the arithmetic unchanged); the ellipses follow one rule since 4.4, a pixel is drawn when its centre is in the
// shape. None of it is anti-aliased; only PolygonRasterizer is. Every write goes through FillRect, so the clip and the
// content transform apply to all of it as they do to a rectangle.
public sealed partial class RgbaImage
{
    /// <summary>What a <see cref="ShapeSpans"/> walk fills this image through: every span a <see cref="FillRect"/> in one colour.</summary>
    private readonly struct FillSink : ISpanSink
    {
        private readonly RgbaImage _image;
        private readonly RGBAColor32 _color;

        public FillSink(RgbaImage image, RGBAColor32 color)
        {
            _image = image;
            _color = color;
        }

        public void Fill(int x0, int y0, int x1, int y1) => _image.FillRect(x0, y0, x1, y1, _color);
    }

    /// <summary>
    /// Draws a line between two points with the given colour and thickness (pixels, at least 1). The ends
    /// are truncated to whole pixels and both are drawn. An axis-aligned line is one rectangle; a short
    /// diagonal (under 200 px) is Bresenham, a longer one a scanline-filled rotated quad.
    /// </summary>
    public void DrawLine(float x0, float y0, float x1, float y1, RGBAColor32 color, int thickness = 1)
    {
        var sink = new FillSink(this, color);
        ShapeSpans.Line(x0, y0, x1, y1, thickness, ref sink);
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
    /// [<paramref name="x0"/>, <paramref name="x1"/>) x [<paramref name="y0"/>, <paramref name="y1"/>),
    /// <paramref name="strokeWidth"/> pixels wide (truncated to a whole number, at least 1) and centred on the ellipse's
    /// edge: the pixels whose centres are in the ellipse grown by half the stroke and not in the one shrunk by half of it,
    /// each written once. A stroke of 1 stays inside the box; a wider one reaches past it by half of itself. The corners
    /// may come in either order; a box under 2 px in either direction draws nothing.
    /// </summary>
    public void DrawEllipse(int x0, int y0, int x1, int y1, RGBAColor32 color, float strokeWidth = 1f)
    {
        var sink = new FillSink(this, color);
        ShapeSpans.EllipseOutline(x0, y0, x1, y1, strokeWidth, ref sink);
    }

    /// <summary>
    /// Fills the ellipse inscribed in the half-open box [<paramref name="x0"/>, <paramref name="x1"/>) x
    /// [<paramref name="y0"/>, <paramref name="y1"/>): the pixels whose centres are inside it, one span a row. An empty
    /// box draws nothing.
    /// </summary>
    public void FillEllipse(int x0, int y0, int x1, int y1, RGBAColor32 color)
    {
        var sink = new FillSink(this, color);
        ShapeSpans.FilledEllipse(x0, y0, x1, y1, ref sink);
    }
}
