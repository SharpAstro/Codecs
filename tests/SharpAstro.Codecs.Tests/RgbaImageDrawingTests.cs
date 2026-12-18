using SharpAstro.Raster;
using Xunit;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="RgbaImage"/>'s line, polyline and dash drawing is DIR.Lib's RgbaImageRenderer drawing, moved with plain
/// parameters, and <see cref="Reference"/> keeps that code as it was (DIR.Lib 2486c72): every line case is held to it
/// byte for byte on a plain, a clipped and a quarter-turned image, opaque and translucent. The ellipses follow one rule
/// since 4.4, a pixel is drawn when its centre is in the shape, which DIR.Lib's ellipses missed by half a pixel;
/// <see cref="Reference"/> applies that rule a pixel at a time. A few pixel facts are counted by hand, and an ellipse's
/// symmetry, its box and its single blend are checked apart from the reference, so a change made to both copies is
/// still caught.
/// </summary>
public class RgbaImageDrawingTests
{
    private const int Size = 256;

    private static readonly RGBAColor32 Opaque = new(200, 40, 40, 255);
    private static readonly RGBAColor32 Translucent = new(40, 200, 40, 128);

    private static RgbaImage Surface(string mode)
    {
        var image = new RgbaImage(Size, Size);
        // A non-empty backdrop, so a translucent write shows what it blended with and a missed write shows.
        image.Clear(new RGBAColor32(10, 20, 30, 255));
        switch (mode)
        {
            case "clip": image.SetClip(13, 7, 171, 188); break;
            case "turn": image.SetContentTransform(new ContentTransform(Rotation90.Cw90, 1f, Size - 1, 0)); break;
        }
        return image;
    }

    public static TheoryData<string, bool> Modes => new()
    {
        { "plain", true }, { "plain", false },
        { "clip", true }, { "clip", false },
        { "turn", true }, { "turn", false },
    };

    private static void AssertSame(string mode, bool opaque, Action<RgbaImage, RGBAColor32> actual, Action<Reference, RGBAColor32> expected)
    {
        var color = opaque ? Opaque : Translucent;
        var a = Surface(mode);
        var r = Surface(mode);
        actual(a, color);
        expected(new Reference(r), color);
        Assert.True(a.Pixels.AsSpan().SequenceEqual(r.Pixels), $"{mode}, {(opaque ? "opaque" : "translucent")}: pixels differ");
    }

    private static int Alpha(RgbaImage image, int x, int y) => image.Pixels[(y * image.Width + x) * 4 + 3];

    private static List<(int X, int Y)> Lit(RgbaImage image)
    {
        var list = new List<(int, int)>();
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
                if (Alpha(image, x, y) != 0) list.Add((x, y));
        return list;
    }

    // ---- lines

    public static IEnumerable<(float X0, float Y0, float X1, float Y1)> Lines()
    {
        // Eight octants out of one centre, then horizontal, vertical and degenerate ones.
        const float c = 100;
        foreach (var (dx, dy) in new (float, float)[] { (60, 0), (60, 25), (60, 60), (25, 60), (0, 60), (-25, 60), (-60, 60), (-60, 25), (-60, 0), (-60, -25), (-60, -60), (-25, -60), (0, -60), (25, -60), (60, -60), (60, -25) })
            yield return (c, c, c + dx, c + dy);
        yield return (10.7f, 20.2f, 90.9f, 20.9f);   // horizontal after truncation
        yield return (30.2f, 5, 30.9f, 140);         // vertical after truncation
        yield return (50, 50, 50, 50);               // zero length
        yield return (50.2f, 50.2f, 50.9f, 50.9f);   // sub-pixel: truncates to one point
        yield return (50, 50, 51, 51);
        yield return (5, 5, 199, 5);
        // Long diagonals: past the 200 px threshold, and just either side of it.
        yield return (2, 3, 250, 210);
        yield return (250, 3, 4, 240);
        yield return (3, 2, 240, 31);                // shallow
        yield return (3, 2, 33, 250);                // steep
        yield return (10, 10, 10 + 141, 10 + 141);   // 199.4: short
        yield return (10, 10, 10 + 142, 10 + 142);   // 200.8: long
        yield return (-20, -10, 300, 270);           // runs off the image
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawLine_IsWhatTheRendererDrew(string mode, bool opaque)
    {
        foreach (var (x0, y0, x1, y1) in Lines())
            foreach (var t in new[] { 1, 2, 3, 4 })
                AssertSame(mode, opaque,
                    (img, c) => img.DrawLine(x0, y0, x1, y1, c, t),
                    (r, c) => r.DrawLine(x0, y0, x1, y1, c, t));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawLine_WithTheDefaultThickness_IsThicknessOne(string mode, bool opaque)
    {
        AssertSame(mode, opaque, (img, c) => img.DrawLine(10, 10, 90, 70, c), (r, c) => r.DrawLine(10, 10, 90, 70, c, 1));
        AssertSame(mode, opaque, (img, c) => img.DrawLine(10, 10, 90, 70, c, 0), (r, c) => r.DrawLine(10, 10, 90, 70, c, 0));
    }

    // ---- dashes and polylines

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawLineDashed_IsWhatTheRendererDrew(string mode, bool opaque)
    {
        foreach (var (x0, y0, x1, y1) in new (float, float, float, float)[] { (10, 20, 200, 20), (30, 10, 30, 200), (10, 10, 180, 120), (200, 30, 20, 150), (10, 10, 40, 14), (240, 10, 5, 245) })
            foreach (var (dash, gap) in new (float, float)[] { (3, 3), (5, 2), (0, 4), (4, 0), (-1, -1), (500, 3), (2.5f, 1.5f) })
                foreach (var t in new[] { 1, 3 })
                    AssertSame(mode, opaque,
                        (img, c) => img.DrawLineDashed(x0, y0, x1, y1, c, dash, gap, t),
                        (r, c) => r.DrawLineDashed(x0, y0, x1, y1, c, dash, gap, t));
    }

    public static TheoryData<int> PointCounts => new() { 0, 1, 2, 3, 7 };

    private static (float X, float Y)[] Points(int count) =>
        Enumerable.Range(0, count).Select(i => (20f + i * 29.5f, 30f + ((i * 37) % 11) * 15.25f)).ToArray();

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawPolyline_IsWhatTheRendererDrew(string mode, bool opaque)
    {
        foreach (var n in new[] { 2, 3, 7 })
            foreach (var t in new[] { 1, 2, 4 })
            {
                var pts = Points(n);
                AssertSame(mode, opaque, (img, c) => img.DrawPolyline(pts, c, t), (r, c) => r.DrawPolyline(pts, c, t));
            }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawPolylineDashed_IsWhatTheRendererDrew(string mode, bool opaque)
    {
        foreach (var n in new[] { 2, 3, 7 })
            foreach (var (dash, gap) in new (float, float)[] { (3, 3), (6, 2), (0, 3) })
            {
                var pts = Points(n);
                AssertSame(mode, opaque, (img, c) => img.DrawPolylineDashed(pts, c, dash, gap, 2), (r, c) => r.DrawPolylineDashed(pts, c, dash, gap, 2));
            }
    }

    [Theory]
    [MemberData(nameof(PointCounts))]
    public void APolylineOfFewerThanTwoPoints_DrawsNothing(int count)
    {
        var pts = Points(count);
        var plain = Surface("plain");
        plain.DrawPolyline(pts, Opaque);
        plain.DrawPolylineDashed(pts, Opaque, 3, 3);
        if (count < 2)
            Assert.True(plain.Pixels.AsSpan().SequenceEqual(Surface("plain").Pixels));
        else
            Assert.False(plain.Pixels.AsSpan().SequenceEqual(Surface("plain").Pixels));
    }

    // ---- ellipses: a pixel is drawn when its centre is in the shape

    private static IEnumerable<(int X0, int Y0, int X1, int Y1)> Boxes()
    {
        yield return (20, 20, 120, 90);    // even
        yield return (20, 20, 121, 91);    // odd
        yield return (30, 30, 31, 31);     // under 2 px
        yield return (30, 30, 32, 90);     // 2 wide
        yield return (30, 30, 90, 32);     // 2 high
        yield return (30, 30, 33, 33);
        yield return (50, 20, 70, 160);    // tall
        yield return (20, 50, 230, 80);    // wide
        yield return (60, 60, 60, 100);    // empty
        yield return (120, 90, 20, 20);    // reversed corners
        yield return (-10, -10, 40, 30);   // off the image
        yield return (200, 200, 300, 300);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DrawEllipse_IsTheRingBetweenTheEllipseGrownAndShrunkByHalfTheStroke(string mode, bool opaque)
    {
        foreach (var (x0, y0, x1, y1) in Boxes())
            foreach (var sw in new[] { 1f, 0f, 0.5f, 2f, 3f, 3.9f, 5f, 9f })
                AssertSame(mode, opaque,
                    (img, c) => img.DrawEllipse(x0, y0, x1, y1, c, sw),
                    (r, c) => r.DrawEllipse(x0, y0, x1, y1, c, sw));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void FillEllipse_TakesThePixelsWhoseCentresAreInside(string mode, bool opaque)
    {
        foreach (var (x0, y0, x1, y1) in Boxes())
            AssertSame(mode, opaque, (img, c) => img.FillEllipse(x0, y0, x1, y1, c), (r, c) => r.FillEllipse(x0, y0, x1, y1, c));
    }

    [Fact]
    public void DrawEllipse_WithTheDefaultStroke_IsStrokeOne()
    {
        var a = Surface("plain");
        var b = Surface("plain");
        a.DrawEllipse(20, 20, 120, 90, Opaque);
        b.DrawEllipse(20, 20, 120, 90, Opaque, 1f);
        Assert.True(a.Pixels.AsSpan().SequenceEqual(b.Pixels));
    }

    private static readonly (string Name, Action<RgbaImage, RGBAColor32, int, int, int, int> Draw)[] EllipseDraws =
    [
        ("fill", (img, c, x0, y0, x1, y1) => img.FillEllipse(x0, y0, x1, y1, c)),
        ("stroke 1", (img, c, x0, y0, x1, y1) => img.DrawEllipse(x0, y0, x1, y1, c, 1f)),
        ("stroke 2", (img, c, x0, y0, x1, y1) => img.DrawEllipse(x0, y0, x1, y1, c, 2f)),
        ("stroke 3", (img, c, x0, y0, x1, y1) => img.DrawEllipse(x0, y0, x1, y1, c, 3f)),
    ];

    public static TheoryData<int, int> Sizes => new() { { 6, 6 }, { 7, 7 }, { 10, 6 }, { 9, 14 }, { 2, 2 }, { 3, 2 }, { 41, 17 }, { 100, 60 }, { 101, 61 } };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AnEllipse_IsTheSameMirroredAboutItsBoxCentre(int w, int h)
    {
        foreach (var (name, draw) in EllipseDraws)
        {
            var image = new RgbaImage(Size, Size);
            draw(image, Opaque, 20, 30, 20 + w, 30 + h);
            var lit = Lit(image).ToHashSet();
            foreach (var (x, y) in lit)
            {
                Assert.True(lit.Contains((40 + w - 1 - x, y)), $"{name}, {w} x {h}: ({x}, {y}) has no mirror across");
                Assert.True(lit.Contains((x, 60 + h - 1 - y)), $"{name}, {w} x {h}: ({x}, {y}) has no mirror down");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AFillOrAStrokeOfOne_StaysInsideItsBox(int w, int h)
    {
        foreach (var (name, draw) in EllipseDraws.Take(2))
        {
            var image = new RgbaImage(Size, Size);
            draw(image, Opaque, 20, 30, 20 + w, 30 + h);
            foreach (var (x, y) in Lit(image))
                Assert.True(x >= 20 && x < 20 + w && y >= 30 && y < 30 + h, $"{name}, {w} x {h}: ({x}, {y}) is outside the box");
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void ATranslucentEllipse_BlendsEachPixelOnce(int w, int h)
    {
        // On one backdrop, every pixel the shape covers comes out one colour. A pixel written twice comes out
        // greener, which is how a translucent outline showed a darker spot wherever two of its spans met.
        foreach (var (name, draw) in EllipseDraws)
        {
            var backdrop = Surface("plain");
            var image = Surface("plain");
            draw(image, Translucent, 20, 30, 20 + w, 30 + h);
            var colours = new HashSet<uint>();
            for (var i = 0; i < image.Pixels.Length; i += 4)
            {
                var v = BitConverter.ToUInt32(image.Pixels, i);
                if (v != BitConverter.ToUInt32(backdrop.Pixels, i)) colours.Add(v);
            }
            Assert.True(colours.Count == 1, $"{name}, {w} x {h}: {colours.Count} colours where the shape blended");
        }
    }

    [Fact]
    public void AStrokeOfThree_IsThreePixelsWideAcrossTheMiddle()
    {
        // A circle in [10, 30), radius 10, centre 20. The stroke is centred on the edge, a pixel and a half either side
        // of it, so the middle row takes the pixels whose centres are from 8.5 up to 11.5 from the centre: 9 to 11 and 28 to 30.
        var image = new RgbaImage(40, 40);
        image.DrawEllipse(10, 10, 30, 30, Opaque, 3f);
        Assert.Equal([9, 10, 11, 28, 29, 30], Lit(image).Where(p => p.Y == 20).Select(p => p.X).ToArray());
    }

    // ---- what the callers draw

    [Theory]
    [MemberData(nameof(Modes))]
    public void WhatPlateSolveAnnotatorAndMetricSampleMapDraw_IsTheReference(string mode, bool opaque)
    {
        var line = new (float X, float Y)[] { (12.4f, 200.7f), (60.1f, 150.3f), (110.9f, 160.2f), (180.5f, 40.8f) };
        AssertSame(mode, opaque,
            (img, c) =>
            {
                img.DrawLine(5, 5, 230, 140, c, 1);
                img.DrawEllipse(80, 80, 120, 120, c, 1f);
                img.DrawPolyline(line, c, 2);
                img.DrawLineDashed(10, 230, 240, 230, c, 3, 3, 1);
                for (var i = 0; i < 6; i++) img.FillEllipse(20 + i * 30, 20, 25 + i * 30, 25, c);
            },
            (r, c) =>
            {
                r.DrawLine(5, 5, 230, 140, c, 1);
                r.DrawEllipse(80, 80, 120, 120, c, 1f);
                r.DrawPolyline(line, c, 2);
                r.DrawLineDashed(10, 230, 240, 230, c, 3, 3, 1);
                for (var i = 0; i < 6; i++) r.FillEllipse(20 + i * 30, 20, 25 + i * 30, 25, c);
            });
    }

    // ---- pixels counted by hand

    [Fact]
    public void AHorizontalLineOfThicknessThree_CoversRowsAboveToBelow_AndBothEndColumns()
    {
        var image = new RgbaImage(40, 40);
        image.DrawLine(5, 10, 20, 10, Opaque, 3);

        var lit = Lit(image);
        Assert.Equal(3 * 16, lit.Count);
        Assert.Equal(9, lit.Min(p => p.Y));
        Assert.Equal(11, lit.Max(p => p.Y));
        Assert.Equal(5, lit.Min(p => p.X));
        Assert.Equal(20, lit.Max(p => p.X)); // x1 is drawn: the box is [x0, x1 + 1)
    }

    [Fact]
    public void AVerticalLineOfThicknessTwo_CoversTheColumnAtAndAfter_AndBothEndRows()
    {
        var image = new RgbaImage(40, 40);
        image.DrawLine(10, 4, 10, 14, Opaque, 2);

        var lit = Lit(image);
        Assert.Equal(2 * 11, lit.Count);
        Assert.Equal([10, 11], lit.Select(p => p.X).Distinct().Order().ToArray()); // halfT = 0 for an even thickness
        Assert.Equal(4, lit.Min(p => p.Y));
        Assert.Equal(14, lit.Max(p => p.Y));
    }

    [Fact]
    public void AShortDiagonalOfThicknessOne_IsOnePixelPerStep()
    {
        var image = new RgbaImage(20, 20);
        image.DrawLine(2, 2, 8, 8, Opaque);
        Assert.Equal(Enumerable.Range(2, 7).Select(i => (i, i)).ToList(), Lit(image));
    }

    [Fact]
    public void AFilledEllipseInAFourByFourBox_IsTwoFourFourAndTwoPixels()
    {
        // Centre (2, 2), half widths 2. Rows 0 and 3 have their centres 1.5 from the middle, where the half width is
        // 2 sqrt(1 - 0.5625) = 1.32: columns 1 and 2 (centres 0.5 from the middle) are in, 0 and 3 (1.5) are not.
        // Rows 1 and 2 (0.5 from the middle) have a half width of 1.94: all four columns.
        var image = new RgbaImage(8, 8);
        image.FillEllipse(0, 0, 4, 4, Opaque);

        List<(int, int)> expected = [(1, 0), (2, 0), (0, 1), (1, 1), (2, 1), (3, 1), (0, 2), (1, 2), (2, 2), (3, 2), (1, 3), (2, 3)];
        Assert.Equal(expected, Lit(image));
    }

    [Fact]
    public void AnEmptyOrUnderTwoPixelBox_DrawsNothing()
    {
        var image = new RgbaImage(20, 20);
        image.DrawEllipse(5, 5, 6, 6, Opaque);        // 1 x 1: half radius 0
        image.DrawEllipse(5, 5, 6, 6, Opaque, 3);     // the thick path refuses it too
        image.DrawEllipse(5, 5, 6, 15, Opaque);       // 1 wide, 10 high
        image.DrawEllipse(5, 5, 15, 6, Opaque);       // 10 wide, 1 high
        image.FillEllipse(5, 5, 5, 15, Opaque);       // empty: no width
        image.FillEllipse(5, 5, 15, 5, Opaque);       // empty: no height
        Assert.Empty(Lit(image));
    }

    [Fact]
    public void ATwoPixelWideBox_DoesDraw()
    {
        // The counterpart of the test above: half width 1 is the smallest that draws.
        var image = new RgbaImage(20, 20);
        image.DrawEllipse(5, 5, 7, 20, Opaque, 3);
        Assert.NotEmpty(Lit(image));
    }

    [Fact]
    public void AThinEllipseInASixBySixBox_IsSixteenPixelsInsideTheBox()
    {
        // Centre (3, 3), radius 3, stroke 1: the pixels whose centres lie less than 3.5 from the centre and not less than 2.5.
        // Rows 0 and 5 (centres 2.5 from the middle) take columns 1 to 4; rows 1 to 4 take columns 0 and 5.
        var image = new RgbaImage(8, 8);
        image.DrawEllipse(0, 0, 6, 6, Opaque);

        var expected = new List<(int, int)>();
        foreach (var x in new[] { 1, 2, 3, 4 }) expected.Add((x, 0));
        foreach (var y in new[] { 1, 2, 3, 4 }) { expected.Add((0, y)); expected.Add((5, y)); }
        foreach (var x in new[] { 1, 2, 3, 4 }) expected.Add((x, 5));
        Assert.Equal(expected.OrderBy(p => p.Item2).ThenBy(p => p.Item1).ToList(), Lit(image));
        Assert.Equal(16, expected.Count);
    }

    [Fact]
    public void AThickEllipseOfStrokeThreeInASixBySixBox_IsTheRingBetweenFourAndAHalfAndOneAndAHalf()
    {
        // Box (2, 2, 8, 8): centre (5, 5), radius 3, stroke 3: the pixels whose centres lie less than 4.5 from the centre and
        // not less than 1.5, half the stroke either side of the edge. Rows 1 and 8 take columns 2 to 7; rows 2, 3, 6 and 7
        // columns 1 to 8; rows 4 and 5 columns 1 to 3 and 6 to 8.
        var image = new RgbaImage(10, 10);
        image.DrawEllipse(2, 2, 8, 8, Opaque, 3f);

        var expected = new List<(int, int)>();
        for (var y = 1; y <= 8; y++)
        {
            int[] xs = y is 1 or 8 ? [2, 3, 4, 5, 6, 7] : y is 4 or 5 ? [1, 2, 3, 6, 7, 8] : [1, 2, 3, 4, 5, 6, 7, 8];
            foreach (var x in xs) expected.Add((x, y));
        }
        Assert.Equal(expected, Lit(image));
        Assert.Equal(56, expected.Count);
    }

    [Fact]
    public void APolylineOfTwoSegments_IsBothSegmentsAndTheirSharedCorner()
    {
        // (2,2) -> (10,2) is row 2, columns 2 to 10: 9 pixels. (10,2) -> (10,8) is column 10, rows 2 to 8: 7
        // pixels. They share (10, 2), so 15.
        var image = new RgbaImage(16, 16);
        image.DrawPolyline(new (float X, float Y)[] { (2, 2), (10, 2), (10, 8) }, Opaque);

        var expected = new List<(int, int)>();
        for (var x = 2; x <= 10; x++) expected.Add((x, 2));
        for (var y = 3; y <= 8; y++) expected.Add((10, y));
        Assert.Equal(expected.OrderBy(p => p.Item2).ThenBy(p => p.Item1).ToList(), Lit(image));
        Assert.Equal(15, expected.Count);
    }

    [Fact]
    public void ADottedLine_StartsWithADash()
    {
        var image = new RgbaImage(40, 4);
        image.DrawLineDashed(0, 1, 19, 1, Opaque, 3, 3);
        // Dashes [0,3], [6,9], [12,15], [18,19]; each DrawLine takes both its ends.
        var xs = Lit(image).Select(p => p.X).ToArray();
        Assert.Equal([0, 1, 2, 3, 6, 7, 8, 9, 12, 13, 14, 15, 18, 19], xs);
    }

    // ---- the reference: DIR.Lib's drawing as it was

    private sealed class Reference(RgbaImage surface)
    {
        // RgbaImageRenderer.DrawLine, with Surface.FillRect written out
        public void DrawLine(float x0, float y0, float x1, float y1, RGBAColor32 color, int thickness = 1)
        {
            var t = Math.Max(1, thickness);
            var halfT = (t - 1) / 2;
            var ix0 = (int)x0;
            var iy0 = (int)y0;
            var ix1 = (int)x1;
            var iy1 = (int)y1;
            var img = surface;

            if (iy0 == iy1)
            {
                var xMin = Math.Min(ix0, ix1);
                var xMax = Math.Max(ix0, ix1);
                img.FillRect(xMin, iy0 - halfT, xMax + 1, iy0 - halfT + t, color);
                return;
            }

            if (ix0 == ix1)
            {
                var yMin = Math.Min(iy0, iy1);
                var yMax = Math.Max(iy0, iy1);
                img.FillRect(ix0 - halfT, yMin, ix0 - halfT + t, yMax + 1, color);
                return;
            }

            var fdx = (double)(ix1 - ix0);
            var fdy = (double)(iy1 - iy0);
            var lenSq = fdx * fdx + fdy * fdy;
            if (lenSq < 0.25) return;

            if (lenSq < 200 * 200)
            {
                var dx = Math.Abs(ix1 - ix0);
                var dy = Math.Abs(iy1 - iy0);
                var sx = ix0 < ix1 ? 1 : -1;
                var sy = iy0 < iy1 ? 1 : -1;
                var err = dx - dy;

                while (true)
                {
                    img.FillRect(ix0 - halfT, iy0 - halfT, ix0 - halfT + t, iy0 - halfT + t, color);
                    if (ix0 == ix1 && iy0 == iy1) break;
                    var e2 = 2 * err;
                    if (e2 > -dy) { err -= dy; ix0 += sx; }
                    if (e2 < dx) { err += dx; iy0 += sy; }
                }
                return;
            }

            var len = Math.Sqrt(lenSq);
            var hw = t * 0.5;
            var nx = -fdy / len * hw;
            var ny = fdx / len * hw;

            double c0x = ix0 + nx, c0y = iy0 + ny;
            double c1x = ix0 - nx, c1y = iy0 - ny;
            double c2x = ix1 - nx, c2y = iy1 - ny;
            double c3x = ix1 + nx, c3y = iy1 + ny;

            var scanYMin = (int)Math.Floor(Math.Min(Math.Min(c0y, c1y), Math.Min(c2y, c3y)));
            var scanYMax = (int)Math.Ceiling(Math.Max(Math.Max(c0y, c1y), Math.Max(c2y, c3y)));

            ReadOnlySpan<double> edgeX = [c0x, c3x, c2x, c1x, c0x];
            ReadOnlySpan<double> edgeY = [c0y, c3y, c2y, c1y, c0y];

            for (var y = scanYMin; y <= scanYMax; y++)
            {
                var scanY = y + 0.5;
                var xLeft = double.MaxValue;
                var xRight = double.MinValue;

                for (var e = 0; e < 4; e++)
                {
                    var ey0d = edgeY[e];
                    var ey1d = edgeY[e + 1];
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
                    var spanLeft = (int)Math.Round(xLeft);
                    var spanRight = (int)Math.Round(xRight);
                    if (spanRight <= spanLeft) spanRight = spanLeft + 1;
                    img.FillRect(spanLeft, y, spanRight, y + 1, color);
                }
            }
        }

        // Renderer.DrawLineDashed (RgbaImageRenderer does not override it, so its DrawLine is the one called)
        public void DrawLineDashed(float x0, float y0, float x1, float y1, RGBAColor32 color, float dashLength, float gapLength, int thickness = 1)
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

        public void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, int thickness = 1)
        {
            if (points.Length < 2) return;
            for (var i = 1; i < points.Length; i++)
                DrawLine(points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y, color, thickness);
        }

        public void DrawPolylineDashed(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, float dashLength, float gapLength, int thickness = 1)
        {
            if (points.Length < 2) return;
            for (var i = 1; i < points.Length; i++)
                DrawLineDashed(points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y, color, dashLength, gapLength, thickness);
        }

        // The ellipses, since 4.4, by the rule a pixel at a time: a pixel is in the ellipse inscribed in [x0, x1) x [y0, y1)
        // when its centre is inside it, a centre on the edge being outside. In doubled coordinates, where the box's centre is x0 + x1, its half width x1 - x0 and a pixel's
        // centre 2x + 1, the test is exact integer arithmetic.
        private static bool Inside(long p, long q, long a, long b) =>
            a > 0 && b > 0 && (Int128)p * p * b * b + (Int128)q * q * a * a < (Int128)a * a * b * b;

        public void FillEllipse(int x0, int y0, int x1, int y1, RGBAColor32 fillColor)
        {
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    if (Inside(2L * x + 1 - x0 - x1, 2L * y + 1 - y0 - y1, x1 - x0, y1 - y0))
                        surface.FillRect(x, y, x + 1, y + 1, fillColor);
        }

        // The stroke, a whole number of pixels and at least one, is centred on the edge: the ellipse grown by half of it,
        // less the ellipse shrunk by half of it. The corners may come in either order; a box under 2 px draws nothing.
        public void DrawEllipse(int x0, int y0, int x1, int y1, RGBAColor32 strokeColor, float strokeWidth = 1f)
        {
            var (l, r) = (Math.Min(x0, x1), Math.Max(x0, x1));
            var (t, b) = (Math.Min(y0, y1), Math.Max(y0, y1));
            if (r - l < 2 || b - t < 2) return;
            var w = Math.Max(1, (int)strokeWidth);
            for (var y = t - w; y < b + w; y++)
                for (var x = l - w; x < r + w; x++)
                {
                    var p = 2L * x + 1 - l - r;
                    var q = 2L * y + 1 - t - b;
                    if (Inside(p, q, r - l + w, b - t + w) && !Inside(p, q, r - l - w, b - t - w))
                        surface.FillRect(x, y, x + 1, y + 1, strokeColor);
                }
        }
    }
}
