using System.Runtime.InteropServices;
using SharpAstro.Raster;
using Xunit;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// A <see cref="CoverageMask"/> that holds a band of rows of a larger picture (Codecs #148): filled with the picture's
/// own coordinates it must hold, bit for bit, the rows of a mask as tall as the picture.
/// </summary>
public class CoverageMaskBandTests
{
    private const int Width = 48;
    private const int Picture = 80;

    private static readonly RGBAColor32 White = new(255, 255, 255, 255);
    private static readonly RGBAColor32[] Colors = [new(20, 40, 60, 255), new(200, 30, 90, 110)];
    private static readonly int[] WindowHeights = [1, 7, 64];

    private sealed record Shape(float[] Points, int[] Contours);

    // Fixed seeds. The second shape of each pair has a hole (two contours), and both reach thousands of rows above and
    // below the picture, so edges start far above a window.
    private static IEnumerable<Shape> Shapes()
    {
        for (var seed = 1; seed <= 3; seed++)
        {
            var random = new Random(seed);
            yield return new Shape(Contour(random, 9), []);
            yield return new Shape([.. Contour(random, 8), .. Contour(random, 5)], [0, 8]);
        }
    }

    private static float[] Contour(Random random, int vertices)
    {
        var points = new float[vertices * 2];
        for (var i = 0; i < vertices; i++)
        {
            points[i * 2] = random.NextSingle() * (Width + 16) - 8;
            points[i * 2 + 1] = i % 4 == 1
                ? (random.NextSingle() - 0.5f) * 8000f
                : random.NextSingle() * (Picture + 16) - 8;
        }
        return points;
    }

    private static CoverageMask Fill(Shape shape, bool evenOdd, int height, int top)
    {
        var mask = new CoverageMask(Width, height, top);
        new PolygonRasterizer().FillInto(mask, shape.Points, shape.Contours, evenOdd);
        return mask;
    }

    private static ReadOnlySpan<uint> Bits(CoverageMask mask, int y) => MemoryMarshal.Cast<float, uint>(mask.Row(y));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWindowAtEveryTopHoldsTheWholePicturesBits(bool evenOdd)
    {
        foreach (var shape in Shapes())
        {
            var whole = Fill(shape, evenOdd, Picture, 0);
            Assert.False(whole.IsEmpty);

            foreach (var height in WindowHeights)
            {
                for (var top = 0; top < Picture; top++)
                {
                    var band = Fill(shape, evenOdd, height, top);
                    Assert.Equal(top, band.Top);
                    for (var y = top; y < Math.Min(top + height, Picture); y++)
                    {
                        Assert.True(Bits(whole, y).SequenceEqual(Bits(band, y)), $"window {height} at {top}, row {y}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFlushedWindowHoldsTheWholePicturesBytes(bool evenOdd)
    {
        foreach (var shape in Shapes())
        {
            foreach (var color in Colors)
            {
                var whole = new RgbaImage(Width, Picture);
                whole.Clear(White);
                Fill(shape, evenOdd, Picture, 0).FlushTo(whole, color);

                foreach (var height in WindowHeights)
                {
                    var image = new RgbaImage(Width, height);
                    for (var top = 0; top < Picture; top++)
                    {
                        image.Clear(White);
                        Fill(shape, evenOdd, height, top).FlushTo(image, color);

                        var rows = Math.Min(height, Picture - top);
                        Assert.True(
                            whole.Pixels.AsSpan(top * Width * 4, rows * Width * 4).SequenceEqual(image.Pixels.AsSpan(0, rows * Width * 4)),
                            $"window {height} at {top}, alpha {color.Alpha}");
                    }
                }
            }
        }
    }

    // Every top of the picture, up it, down it and in a fixed shuffled order.
    private static IEnumerable<int[]> Walks()
    {
        var up = Enumerable.Range(0, Picture).ToArray();
        var shuffled = (int[])up.Clone();
        new Random(151).Shuffle(shuffled);
        yield return up;
        yield return [.. up.Reverse()];
        yield return shuffled;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMovedMaskHoldsTheWholePicturesBitsAndBytes(bool evenOdd)
    {
        var rasterizer = new PolygonRasterizer();
        foreach (var shape in Shapes())
        {
            var whole = Fill(shape, evenOdd, Picture, 0);
            var painted = new RgbaImage(Width, Picture);
            painted.Clear(White);
            Fill(shape, evenOdd, Picture, 0).FlushTo(painted, Colors[1]);

            foreach (var height in WindowHeights)
            {
                var mask = new CoverageMask(Width, height);
                var image = new RgbaImage(Width, height);
                foreach (var walk in Walks())
                {
                    foreach (var top in walk)
                    {
                        mask.MoveTo(top);
                        Assert.Equal(top, mask.Top);
                        rasterizer.FillInto(mask, shape.Points, shape.Contours, evenOdd);
                        var rows = Math.Min(height, Picture - top);
                        for (var y = top; y < top + rows; y++)
                        {
                            Assert.True(Bits(whole, y).SequenceEqual(Bits(mask, y)), $"window {height} at {top}, row {y}");
                        }

                        image.Clear(White);
                        mask.FlushTo(image, Colors[1]);
                        Assert.True(
                            painted.Pixels.AsSpan(top * Width * 4, rows * Width * 4).SequenceEqual(image.Pixels.AsSpan(0, rows * Width * 4)),
                            $"window {height} at {top}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 7)]
    [InlineData(false, 64)]
    [InlineData(false, 200)]
    [InlineData(true, 1)]
    [InlineData(true, 7)]
    [InlineData(true, 64)]
    [InlineData(true, 200)]
    public void APageWalkedWithOneMaskIsTheWholePicture(bool evenOdd, int bandRows)
    {
        var rasterizer = new PolygonRasterizer();
        var mask = new CoverageMask(Width, Math.Min(bandRows, Picture));
        foreach (var shape in Shapes())
        {
            var whole = new RgbaImage(Width, Picture);
            whole.Clear(White);
            Fill(shape, evenOdd, Picture, 0).FlushTo(whole, Colors[1]);

            var page = new byte[Width * Picture * 4];
            for (var top = 0; top < Picture; top += bandRows)
            {
                // The last band's image holds only the rows left, fewer than the mask's.
                var band = new RgbaImage(Width, Math.Min(bandRows, Picture - top));
                band.Clear(White);
                mask.MoveTo(top);
                rasterizer.FillInto(mask, shape.Points, shape.Contours, evenOdd);
                mask.FlushTo(band, Colors[1]);
                band.Pixels.AsSpan(0, band.Height * Width * 4).CopyTo(page.AsSpan(top * Width * 4));
            }

            Assert.Equal(whole.Pixels.AsSpan(0, page.Length).ToArray(), page);
            Assert.True(mask.IsEmpty);
            for (var y = mask.Top; y < mask.Top + mask.Height; y++) Assert.All(mask.Row(y).ToArray(), v => Assert.Equal(0f, v));
            mask.MoveTo(0);
            Assert.Equal(0, mask.Top);
        }
    }

    [Fact]
    public void AfterAMoveRowsTakeTheNewNumbers()
    {
        var mask = new CoverageMask(Width, 16, 32);
        mask.MoveTo(100);

        mask.MaxRow(100, 2, [0.25f]);
        mask.MaxPixel(3, 115, 0.5f);
        Assert.Equal(0.25f, mask.Row(100)[2]);
        Assert.Equal(0.5f, mask.Row(115)[3]);

        mask.FlushTo(new RgbaImage(Width, 16), White);
        foreach (var y in new[] { 32, 47, 99, 116 })
        {
            var thrown = Assert.Throws<ArgumentOutOfRangeException>(() => mask.Row(y).Length);
            Assert.Contains("100..115", thrown.Message);
            mask.MaxRow(y, [1f]);
            mask.MaxPixel(3, y, 1f);
            Assert.True(mask.IsEmpty);
        }
    }

    [Fact]
    public void AFillAfterAMoveSweepsOnlyTheNewRows()
    {
        var mask = new CoverageMask(Width, 16);
        var rasterizer = new PolygonRasterizer();
        mask.MoveTo(500);
        rasterizer.FillInto(mask, [4, -1000, 40, -1000, 40, 508, 4, 508], [], evenOdd: false);

        // Rows 500 to 508: the shape ends inside the window.
        Assert.Equal(9, rasterizer.RowsSwept);
        Assert.Equal(1f, mask.Row(500)[10]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue - 16 + 1)]
    [InlineData(int.MaxValue)]
    public void AMoveOutOfRangeIsRefusedAndChangesNothing(int top)
    {
        var mask = new CoverageMask(Width, 16, 32);
        Assert.Throws<ArgumentOutOfRangeException>(() => mask.MoveTo(top));
        Assert.Equal(32, mask.Top);

        mask.MaxPixel(3, 40, 0.5f);
        Assert.Throws<ArgumentOutOfRangeException>(() => mask.MoveTo(top));
        Assert.Equal(32, mask.Top);
        Assert.Equal(0.5f, mask.Row(40)[3]);
    }

    [Fact]
    public void TheHighestTopIsAccepted()
    {
        var mask = new CoverageMask(Width, 16);
        mask.MoveTo(int.MaxValue - 16);
        Assert.Equal(int.MaxValue - 16, mask.Top);
    }

    [Theory]
    [InlineData(false, 32)]
    [InlineData(false, 100)]
    [InlineData(true, 32)]
    [InlineData(true, 100)]
    public void AMaskWithUnflushedCoverageDoesNotMove(bool byFill, int top)
    {
        var mask = new CoverageMask(Width, 16, 32);
        if (byFill) new PolygonRasterizer().FillInto(mask, [4, 33, 40, 33, 40, 34, 4, 34], [], evenOdd: false);
        else mask.MaxPixel(10, 33, 1f);

        // To the top it already has as well.
        Assert.Throws<InvalidOperationException>(() => mask.MoveTo(top));
        Assert.Equal(32, mask.Top);
        Assert.False(mask.IsEmpty);
        Assert.Equal(1f, mask.Row(33)[10]);
    }

    [Fact]
    public void AMaskOverTheCallersArrayMoves()
    {
        const int start = 5, stride = Width + 3;
        var array = new float[start + stride * 16];
        var mask = new CoverageMask(array, start, stride, Width, 16);
        mask.MoveTo(64);
        mask.MaxPixel(3, 65, 0.5f);

        Assert.Equal(64, mask.Top);
        Assert.Equal(0.5f, array[start + stride + 3]);
        Assert.Equal(0.5f, mask.Row(65)[3]);
    }

    [Fact]
    public void WalkingATallerPictureAllocatesNoMore()
    {
        const int bandRows = 16;
        var shape = Shapes().First();
        var rasterizer = new PolygonRasterizer();
        var mask = new CoverageMask(Width, bandRows);
        var image = new RgbaImage(Width, bandRows);

        void Walk(int height)
        {
            for (var top = 0; top < height; top += bandRows)
            {
                mask.MoveTo(top);
                rasterizer.FillInto(mask, shape.Points, shape.Contours, evenOdd: false);
                mask.FlushTo(image, Colors[0]);
            }
        }

        Walk(Picture * 2);
        var once = AllocationReadings.Least(() => Walk(Picture));
        var twice = AllocationReadings.Least(() => Walk(Picture * 2));
        Assert.True(twice <= once, $"{once} bytes for the picture, {twice} for one twice as tall");
    }

    [Fact]
    public void TakingTheTopOffThePointsInsteadGivesOtherBits()
    {
        // The counter-test: it shows the comparison above can fail, and why the points must stay where they are.
        const int height = 64;
        var differing = 0;
        foreach (var shape in Shapes())
        {
            var whole = Fill(shape, false, Picture, 0);
            for (var top = 1; top < Picture; top++)
            {
                var shifted = (float[])shape.Points.Clone();
                for (var i = 1; i < shifted.Length; i += 2) shifted[i] -= top;
                var band = Fill(shape with { Points = shifted }, false, height, 0);

                for (var row = 0; row < Math.Min(height, Picture - top); row++)
                {
                    if (!Bits(whole, top + row).SequenceEqual(Bits(band, row))) differing++;
                }
            }
        }

        Assert.True(differing > 0, "shifting the points changed no bit, so the band comparison proves nothing");
    }

    [Theory]
    [InlineData(-50f, -10f)]
    [InlineData(70f, 3000f)]
    public void AFillWhollyOutsideTheWindowTouchesNothing(float from, float to)
    {
        var mask = new CoverageMask(Width, 16, 32);
        new PolygonRasterizer().FillInto(mask, [4, from, 40, from, 40, to, 4, to], [], evenOdd: false);

        Assert.True(mask.IsEmpty);
        for (var y = 32; y < 48; y++) Assert.All(mask.Row(y).ToArray(), v => Assert.Equal(0f, v));

        var image = new RgbaImage(Width, 16);
        image.Clear(White);
        var before = (byte[])image.Pixels.Clone();
        mask.FlushTo(image, Colors[0]);
        Assert.Equal(before, image.Pixels);
    }

    [Fact]
    public void AFillSweepsOnlyTheRowsTheWindowHolds()
    {
        // The shape covers rows -1000 to 3000. Rows outside the window are dropped by MaxRow anyway, so only the
        // count of rows walked shows that the sweep skips them.
        var mask = new CoverageMask(Width, 16, 32);
        var rasterizer = new PolygonRasterizer();
        rasterizer.FillInto(mask, [4, -1000, 40, -1000, 40, 3000, 4, 3000], [], evenOdd: false);

        Assert.Equal(16, rasterizer.RowsSwept);
        Assert.Equal(1f, mask.Row(32)[10]);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(48)]
    [InlineData(int.MaxValue)]
    public void RowsOutsideTheWindowAreRefusedOrIgnored(int y)
    {
        var mask = new CoverageMask(Width, 16, 32);

        var thrown = Assert.Throws<ArgumentOutOfRangeException>(() => mask.Row(y).Length);
        Assert.Contains("32..47", thrown.Message);

        mask.MaxRow(y, [1f, 1f]);
        mask.MaxRow(y, 3, [1f]);
        mask.MaxPixel(3, y, 1f);
        Assert.True(mask.IsEmpty);
    }

    [Fact]
    public void RowsInsideTheWindowTakeThePicturesNumber()
    {
        var mask = new CoverageMask(Width, 16, 32);
        mask.MaxRow(32, 2, [0.25f]);
        mask.MaxPixel(3, 47, 0.5f);

        Assert.Equal(0.25f, mask.Row(32)[2]);
        Assert.Equal(0.5f, mask.Row(47)[3]);
    }

    [Fact]
    public void ImpossibleWindowsAreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(10, 10, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(10, 1, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(10, 10, int.MaxValue - 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(0, 10, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(10, 0, 0));
    }

    [Fact]
    public void TheHighestWindowSweepsAndEnds()
    {
        const int top = int.MaxValue - 4;
        var mask = new CoverageMask(10, 4, top);

        // The shape reaches past every row an int can name, so the sweep runs to the window's last one and stops.
        new PolygonRasterizer().FillInto(mask, [1, 0, 9, 0, 9, 1e10f, 1, 1e10f], [], evenOdd: false);

        Assert.False(mask.IsEmpty);
        Assert.Equal(1f, mask.Row(top + 3)[5]);
    }

    [Fact]
    public void TheOlderConstructorsStartAtRowZero()
    {
        Assert.Equal(0, new CoverageMask(Width, Picture).Top);
        Assert.Equal(0, new CoverageMask(new float[Width * Picture], 0, Width, Width, Picture).Top);

        var shape = Shapes().First();
        var two = new CoverageMask(Width, Picture);
        new PolygonRasterizer().FillInto(two, shape.Points, shape.Contours, evenOdd: false);
        var three = Fill(shape, false, Picture, 0);
        for (var y = 0; y < Picture; y++) Assert.True(Bits(two, y).SequenceEqual(Bits(three, y)), $"row {y}");
    }

    [Theory]
    [InlineData(255)]
    [InlineData(0)]
    public void AWindowIsClearAfterAFlushAndCanBeUsedAgain(byte alpha)
    {
        // The image is shorter than the mask: the rows past it are dropped, and cleared all the same.
        var mask = new CoverageMask(Width, 16, 32);
        var rasterizer = new PolygonRasterizer();
        rasterizer.FillInto(mask, [4, 0, 40, 0, 40, 100, 4, 100], [], evenOdd: false);

        var image = new RgbaImage(Width, 4);
        image.Clear(White);
        mask.FlushTo(image, new RGBAColor32(0, 0, 0, alpha));

        Assert.True(mask.IsEmpty);
        for (var y = 32; y < 48; y++) Assert.All(mask.Row(y).ToArray(), v => Assert.Equal(0f, v));

        rasterizer.FillInto(mask, [4, 33, 40, 33, 40, 34, 4, 34], [], evenOdd: false);
        image.Clear(White);
        mask.FlushTo(image, Colors[0]);

        Assert.Equal(255, image.Pixels[10 * 4]);
        Assert.Equal(Colors[0].Red, image.Pixels[(Width + 10) * 4]);
        Assert.Equal(255, image.Pixels[(2 * Width + 10) * 4]);
    }
}
