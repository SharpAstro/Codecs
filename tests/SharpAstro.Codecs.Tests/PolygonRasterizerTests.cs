using SharpAstro.Raster;
using Xunit;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The scanline polygon rasterizer, asserted on pixels.
///
/// <para>Every interesting property of a rasterizer is a pixel property, and none of them survive
/// being checked at the API level. The shapes are chosen so the right answer is arithmetic rather
/// than a baseline image: a donut has a hole of known size, and the same two contours read
/// differently under the two fill rules in a known place.</para>
/// </summary>
public class PolygonRasterizerTests
{
    private static readonly RGBAColor32 Black = new(0, 0, 0, 255);
    private static readonly RGBAColor32 White = new(255, 255, 255, 255);

    [Fact]
    public void ARectangleFillsItsInterior()
    {
        var image = Fill([10, 10, 90, 10, 90, 90, 10, 90], [], evenOdd: false);

        Assert.Equal(0, Red(image, 50, 50));
        Assert.Equal(255, Red(image, 5, 5));
    }

    [Fact]
    public void ADonutLeavesItsHoleUnfilled()
    {
        // Inner contour wound the opposite way, which is how a counter is drawn.
        var image = Fill(
            [10, 10, 90, 10, 90, 90, 10, 90, 40, 60, 60, 60, 60, 40, 40, 40],
            [0, 4], evenOdd: false);

        Assert.Equal(0, Red(image, 20, 50));
        Assert.Equal(255, Red(image, 50, 50));
    }

    [Fact]
    public void EvenOddLeavesAHoleWhereWindingDoesNot()
    {
        // Both contours wound the SAME way, so only the fill rule separates the two readings.
        float[] points = [10, 10, 90, 10, 90, 90, 10, 90, 40, 40, 60, 40, 60, 60, 40, 60];

        Assert.Equal(0, Red(Fill(points, [0, 4], evenOdd: false), 50, 50));
        Assert.Equal(255, Red(Fill(points, [0, 4], evenOdd: true), 50, 50));
    }

    [Fact]
    public void EdgesAreAntiAliasedRatherThanSteppedToPixelCentres()
    {
        var image = Fill([10, 10, 50.5f, 10, 50.5f, 90, 10, 90], [], evenOdd: false);

        var edge = Red(image, 50, 50);
        Assert.True(edge is > 0 and < 255, $"expected a partial pixel at the boundary, got {edge}");
    }

    [Fact]
    public void OverlappingShapesInOneMaskDoNotDarkenEachOther()
    {
        // The property the mask exists for: coverage unions rather than sums, so one paint
        // operation made of overlapping pieces is not heavier where the pieces meet.
        var image = new RgbaImage(100, 100);
        image.Clear(White);

        var mask = new CoverageMask(100, 100);
        var rasterizer = new PolygonRasterizer();

        // Two half-covering slivers over the same pixel column.
        rasterizer.FillInto(mask, [10, 10, 50.5f, 10, 50.5f, 90, 10, 90], default, evenOdd: false);
        var once = ReadAfterFlush(rasterizer, image, mask);

        var image2 = new RgbaImage(100, 100);
        image2.Clear(White);
        var mask2 = new CoverageMask(100, 100);
        rasterizer.FillInto(mask2, [10, 10, 50.5f, 10, 50.5f, 90, 10, 90], default, evenOdd: false);
        rasterizer.FillInto(mask2, [10, 10, 50.5f, 10, 50.5f, 90, 10, 90], default, evenOdd: false);
        mask2.FlushTo(image2, Black);

        Assert.True(once is > 0 and < 255, $"expected partial coverage to make this meaningful, got {once}");
        Assert.Equal(once, Red(image2, 50, 50));
    }

    [Fact]
    public void AMaskIsReusableAfterFlushing()
    {
        var image = new RgbaImage(100, 100);
        image.Clear(White);

        var mask = new CoverageMask(100, 100);
        var rasterizer = new PolygonRasterizer();

        rasterizer.FillInto(mask, [10, 10, 40, 10, 40, 40, 10, 40], default, evenOdd: false);
        mask.FlushTo(image, Black);
        Assert.True(mask.IsEmpty);

        // The second shape must not carry any of the first one's coverage with it.
        rasterizer.FillInto(mask, [60, 60, 90, 60, 90, 90, 60, 90], default, evenOdd: false);
        mask.FlushTo(image, Black);

        Assert.Equal(0, Red(image, 20, 20));
        Assert.Equal(0, Red(image, 70, 70));
        Assert.Equal(255, Red(image, 50, 50));
    }

    private static int ReadAfterFlush(PolygonRasterizer _, RgbaImage image, CoverageMask mask)
    {
        mask.FlushTo(image, Black);
        return Red(image, 50, 50);
    }

    /// <summary>
    /// The sub-sample count is how many heights of each pixel row are sampled. A strip from y = 10 to 10.3 covers 30% of
    /// row 10: one sample at its middle (10.5) misses it, four (10.125 to 10.875) catch one, ten (10.05 to 10.95) catch
    /// three. Across the row the coverage stays exact, so the strip's interior pixels read 0, 0.25 and 0.3.
    /// </summary>
    [Theory]
    [InlineData(1, 0f)]
    [InlineData(4, 0.25f)]
    [InlineData(10, 0.3f)]
    public void TheSubSampleCountIsHowManyHeightsOfARowAreSampled(int subSamples, float coverage)
    {
        var mask = new CoverageMask(100, 100);
        new PolygonRasterizer(subSamples).FillInto(mask, [10, 10, 90, 10, 90, 10.3f, 10, 10.3f], [], evenOdd: false);

        Assert.Equal(coverage, mask.Row(10)[50], 5);
        Assert.Equal(0f, mask.Row(11)[50]);
    }

    [Fact]
    public void WithNoCountItSamplesFourHeights()
    {
        var mask = new CoverageMask(100, 100);
        new PolygonRasterizer().FillInto(mask, [10, 10, 90, 10, 90, 10.3f, 10, 10.3f], [], evenOdd: false);

        Assert.Equal(4, PolygonRasterizer.DefaultSubSamples);
        Assert.Equal(0.25f, mask.Row(10)[50], 5);
    }

    /// <summary>
    /// A mask can be a window onto the caller's array: a fill gathers into it as into a mask of its own, clipped to the
    /// window's edges, and every value outside the window stays as it was, through the fill and the flush that clears it.
    /// The shape runs past every edge of the window, so the rasterizer's clipping is exercised on all four; the mask's own
    /// guards are driven directly by the next test.
    /// </summary>
    [Fact]
    public void AWindowMaskGathersOnlyIntoItsWindowOfTheCallersArray()
    {
        const int pictureWidth = 100, left = 30, top = 20, width = 40, height = 30;
        const float outside = -1f;
        var picture = new float[pictureWidth * 80];
        Array.Fill(picture, outside);
        for (var y = 0; y < height; y++) Array.Clear(picture, (top + y) * pictureWidth + left, width);

        // In the window's own coordinates: a triangle whose corners are all outside it, and a hole wound the other way.
        float[] shape = [-10.3f, -5.6f, 55.2f, 12.7f, 8.4f, 41.9f, 15.5f, 10.5f, 20.5f, 20.5f, 25.5f, 10.5f];
        int[] starts = [0, 3];
        var own = new CoverageMask(width, height);
        new PolygonRasterizer().FillInto(own, shape, starts, evenOdd: false);
        var window = new CoverageMask(picture, start: top * pictureWidth + left, stride: pictureWidth, width, height);
        new PolygonRasterizer().FillInto(window, shape, starts, evenOdd: false);

        for (var y = 0; y < height; y++)
        {
            Assert.Equal(own.Row(y).ToArray(), window.Row(y).ToArray());
            Assert.Equal(own.Row(y).ToArray(), picture.AsSpan((top + y) * pictureWidth + left, width).ToArray());
        }
        Assert.True(own.Row(height / 2).ToArray().Any(c => c > 0.99f), "premise: the shape covers part of the window");
        Assert.Equal(picture.Length - width * height, CountOutside(picture));

        window.FlushTo(new RgbaImage(width, height), Black);
        for (var y = 0; y < height; y++) Assert.All(window.Row(y).ToArray(), c => Assert.Equal(0f, c));
        Assert.Equal(picture.Length - width * height, CountOutside(picture));

        static int CountOutside(float[] values) => values.Count(v => v == outside);
    }

    /// <summary>
    /// The mask's own guards, driven directly (a fill clips before it gets here): a span or pixel outside the window
    /// writes nothing of the caller's picture around it.
    /// </summary>
    [Fact]
    public void AWindowMaskNeverWritesOutsideItsWindowThroughMaxRowOrMaxPixel()
    {
        // Below everything written (a mask only raises a pixel), so a write that leaks replaces it and shows.
        const float Outside = -1f;
        const int pictureWidth = 20, left = 5, top = 4, width = 6, height = 5;
        var picture = new float[pictureWidth * 15];
        Array.Fill(picture, Outside);
        for (var y = 0; y < height; y++) Array.Clear(picture, (top + y) * pictureWidth + left, width);
        var window = new CoverageMask(picture, top * pictureWidth + left, pictureWidth, width, height);

        float[] ones = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
        window.MaxRow(2, -3, ones);          // starts left of the window
        window.MaxRow(3, 2, ones);           // runs past the right edge
        window.MaxRow(-1, 0, ones);
        window.MaxRow(height, 0, ones);
        window.MaxRow(1, width, ones);       // wholly right of it
        window.MaxRow(1, -20, ones);         // wholly left of it
        window.MaxPixel(-1, 1, 1f);
        window.MaxPixel(width, 1, 1f);
        window.MaxPixel(1, -1, 1f);
        window.MaxPixel(1, height, 1f);

        for (var y = 0; y < 15; y++)
        {
            for (var x = 0; x < pictureWidth; x++)
            {
                var inside = y >= top && y < top + height && x >= left && x < left + width;
                if (!inside) Assert.Equal(Outside, picture[y * pictureWidth + x]);
            }
        }
        Assert.Equal(1f, picture[(top + 2) * pictureWidth + left]);
        Assert.Equal(1f, picture[(top + 3) * pictureWidth + left + width - 1]);
        Assert.Equal(0f, picture[(top + 3) * pictureWidth + left + 1]);

        Assert.Throws<ArgumentOutOfRangeException>(() => window.Row(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Row(height));
    }

    [Fact]
    public void AWindowThatDoesNotFitItsArrayIsRefused()
    {
        var picture = new float[100 * 80];
        Assert.Throws<ArgumentException>(() => new CoverageMask(picture, start: 79 * 100 + 70, stride: 100, width: 31, height: 1));
        Assert.Throws<ArgumentException>(() => new CoverageMask(picture, start: 0, stride: 100, width: 100, height: 81));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(picture, start: 0, stride: 99, width: 100, height: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CoverageMask(picture, start: -1, stride: 100, width: 10, height: 2));
        _ = new CoverageMask(picture, start: 79 * 100 + 70, stride: 100, width: 30, height: 1);
    }

    [Fact]
    public void ACountBelowOneIsRefused() => Assert.Throws<ArgumentOutOfRangeException>(() => new PolygonRasterizer(0));

    [Fact]
    public void TheParameterlessConstructorStaysItsOwnMember_SoBinariesBuiltAgainstEarlierVersionsStillBind()
        => Assert.NotNull(typeof(PolygonRasterizer).GetConstructor(Type.EmptyTypes));

    private static RgbaImage Fill(float[] points, int[] contourStarts, bool evenOdd)
    {
        var image = new RgbaImage(100, 100);
        image.Clear(White);

        var mask = new CoverageMask(100, 100);
        new PolygonRasterizer().FillInto(mask, points, contourStarts, evenOdd);
        mask.FlushTo(image, Black);
        return image;
    }

    private static int Red(RgbaImage image, int x, int y) => image.Pixels[(y * image.Width + x) * 4];
}
