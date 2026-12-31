using SharpAstro.Raster;
using Xunit;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The sweep and the mask do only the work a fill's own pixels need: a row clears and hands over just
/// the columns its spans wrote, the mask composites just the blocks of columns it was given, a row is blended
/// four pixels at a time with its clip and mapping settled once, nothing calls a function for a pixel, and the
/// crossings and edges are sorted without a delegate. None of that may move a pixel. <see cref="Reference"/> is the sweep and the flush as they were, and
/// every case here is held to it byte for byte.
/// </summary>
public class CoverageSweepEquivalenceTests
{
    private const int Size = 96;

    public static TheoryData<int> Seeds => new() { 1, 2, 3, 4, 5, 6, 7, 8 };

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomFillsComeOutAsTheyDidBefore(int seed) => AssertSame(seed, image => { });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomFillsUnderAClipComeOutAsTheyDidBefore(int seed) =>
        AssertSame(seed, image => image.SetClip(13, 7, 71, 88));

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomFillsOnAQuarterTurnedImageComeOutAsTheyDidBefore(int seed) =>
        AssertSame(seed, image => image.SetContentTransform(new ContentTransform(Rotation90.Cw90, 1f, Size - 1, 0)));

    /// <summary>
    /// A surface whose rows are remembered in blocks of 32 columns, and operations that hold little at both ends of a
    /// row and nothing between: the outline of a box, two marks far apart, single pixels. Every flush leaves the mask
    /// all zero, or what it forgot would show in a later operation's colour.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void MarksFarApartOnAWideSurfaceComeOutAsTheyDidBefore(int seed)
    {
        const int width = 1300, height = 40;
        var random = new Random(seed);
        var actual = Blank(_ => { }, width, height);
        var expected = Blank(_ => { }, width, height);
        var mask = new CoverageMask(width, height);
        var rasterizer = new PolygonRasterizer();
        var reference = new Reference(width, height);

        for (var operation = 0; operation < 30; operation++)
        {
            for (var mark = random.Next(1, 4); mark > 0; mark--)
            {
                float x0 = random.Next(-20, width), y0 = random.Next(-5, height), x1 = x0 + random.Next(1, width), y1 = y0 + random.Next(1, height);
                var edge = (float)random.NextDouble() * 3;
                float[] points = random.Next(3) switch
                {
                    // Four thin sides: a box in a box, the inside left out by the even-odd rule.
                    0 => [x0, y0, x1, y0, x1, y1, x0, y1,
                        x0 + edge, y0 + edge, x1 - edge, y0 + edge, x1 - edge, y1 - edge, x0 + edge, y1 - edge],
                    // One mark at either end.
                    1 => [x0, y0, x0 + edge, y0, x0 + edge, y1, x0, y1, x1, y0, x1 + 2 * edge, y0, x1 + 2 * edge, y1, x1, y1],
                    // A slanted one across, over another.
                    _ => [x0, y0, x1, y1, x1, y1 + edge, x0, y0 + edge, x0 + 3, y0, x0 + 40, y0, x0 + 30, y1, x0 + 5, y1],
                };
                rasterizer.FillInto(mask, points, [0, 4], evenOdd: true);
                reference.Fill(points, [0, 4], evenOdd: true);
            }

            for (var mark = random.Next(4); mark > 0; mark--)
            {
                var (x, y, value) = (random.Next(-2, width + 2), random.Next(-2, height + 2), (float)random.NextDouble());
                mask.MaxPixel(x, y, value);
                reference.Pixel(x, y, value);
            }

            var color = new RGBAColor32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256),
                (byte)(random.Next(3) == 0 ? 255 : random.Next(256)));
            mask.FlushTo(actual, color);
            reference.FlushTo(expected, color);

            Assert.True(mask.IsEmpty);
            for (var y = 0; y < height; y++) Assert.Equal(-1, mask.Row(y).IndexOfAnyExcept(0f));
        }

        Assert.True(expected.Pixels.AsSpan().SequenceEqual(actual.Pixels));
    }

    /// <summary>
    /// A point at infinity gives crossings that are no numbers. They sort before every number, so a span may begin at
    /// one and never ends at one, and the fill draws what it always drew there.
    /// </summary>
    [Fact]
    public void PointsAtInfinityComeOutAsTheyDidBefore()
    {
        float[] far = [float.PositiveInfinity, float.NegativeInfinity, float.NaN, 1e30f, -1e30f];
        var random = new Random(3);
        var actual = Blank(_ => { });
        var expected = Blank(_ => { });
        var mask = new CoverageMask(Size, Size);
        var rasterizer = new PolygonRasterizer();
        var reference = new Reference(Size, Size);

        for (var shape = 0; shape < 200; shape++)
        {
            var points = new float[2 * random.Next(3, 8)];
            for (var i = 0; i < points.Length; i++) points[i] = (float)random.NextDouble() * Size;
            points[2 * random.Next(points.Length / 2)] = far[random.Next(far.Length)];
            var color = new RGBAColor32((byte)shape, 90, 200, 130);

            rasterizer.FillInto(mask, points, default, evenOdd: false);
            mask.FlushTo(actual, color);
            reference.Fill(points, [], evenOdd: false);
            reference.FlushTo(expected, color);
        }

        Assert.True(expected.Pixels.AsSpan().SequenceEqual(actual.Pixels));
    }

    // What a sweep never gives a row and a caller may (less than nothing, more than everything, no number), and
    // shares whose product with an opacity ends in a half.
    private static readonly float[] Shares =
    [
        0f, -0f, -1f, float.NegativeInfinity, float.NaN, 1f, 1.5f, float.PositiveInfinity, 1e-30f, 1f / 512, 0.001f, 0.1f,
        0.25f, 0.5f, 0.75f, 0.999f, MathF.BitDecrement(1f), MathF.BitIncrement(1f),
    ];

    // A row of shares: one all the way, or any beside any other.
    private static float[] RandomShares(Random random, int length)
    {
        var values = new float[length];
        if (random.Next(4) == 0)
        {
            Array.Fill(values, Shares[random.Next(Shares.Length)]);
            return values;
        }

        for (var i = 0; i < length; i++) values[i] = random.Next(3) == 0 ? (float)random.NextDouble() : Shares[random.Next(Shares.Length)];
        return values;
    }

    /// <summary>Every opacity at every length up to a dozen, so that each pixel of a four and each of the rest is met.</summary>
    [Fact]
    public void ARowIsBlendedAsItsPixelsWereOneByOne()
    {
        const int width = 12, x0 = 1;
        var random = new Random(11);
        var actual = new RgbaImage(width + 2, 1);
        var expected = new RgbaImage(width + 2, 1);
        for (var alpha = 0; alpha < 256; alpha++)
        {
            for (var length = 1; length <= width; length++)
            {
                for (var round = 0; round < 4; round++)
                {
                    var shares = RandomShares(random, length);
                    var color = new RGBAColor32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)alpha);
                    random.NextBytes(actual.Pixels);
                    actual.Pixels.CopyTo(expected.Pixels, 0);

                    actual.BlendCoverageRow(0, x0, shares, color);
                    for (var i = 0; i < length; i++)
                    {
                        if (!(shares[i] > 0f)) continue;
                        var a = (byte)Math.Clamp(MathF.Round(alpha * Math.Min(shares[i], 1f)), 0, 255);
                        expected.BlendPixelAt(x0 + i, 0, color with { Alpha = a });
                    }

                    if (!expected.Pixels.AsSpan().SequenceEqual(actual.Pixels))
                        Assert.Fail($"{color} over a row of {string.Join(' ', shares)}: {string.Join(' ', actual.Pixels)}, not {string.Join(' ', expected.Pixels)}");
                }
            }
        }
    }

    [Fact]
    public void ARowTakesTheLargerAtEveryPixelAsItDidOneByOne()
    {
        const int width = 40;
        var random = new Random(12);
        for (var round = 0; round < 500; round++)
        {
            var mask = new CoverageMask(width, 1);
            var expected = new float[width];
            for (var pass = 0; pass < 3; pass++)
            {
                var values = RandomShares(random, random.Next(1, width + 6));
                var x0 = random.Next(-5, width + 2);
                mask.MaxRow(0, x0, values);
                for (var i = 0; i < values.Length; i++)
                {
                    if ((uint)(x0 + i) < width && values[i] > 0f && values[i] > expected[x0 + i]) expected[x0 + i] = values[i];
                }
                Assert.Equal(expected, mask.Row(0).ToArray());
            }
        }
    }

    /// <summary>The inside of a level line, given at once: what <see cref="CoverageMask.MaxPixel"/> gathers one by one,
    /// what is flushed of it and what stays behind.</summary>
    [Fact]
    public void ARunIsItsPixelsOneByOne()
    {
        const int width = 700, height = 6, top = 20;
        var random = new Random(13);
        var runs = new CoverageMask(width, height, top);
        var pixels = new CoverageMask(width, height, top);
        var actual = Blank(_ => { }, width, height);
        var expected = Blank(_ => { }, width, height);
        for (var round = 0; round < 300; round++)
        {
            for (var pass = 0; pass < 3; pass++)
            {
                var (y, x0, value) = (random.Next(top - 1, top + height + 1), random.Next(-9, width + 2), RandomShares(random, 1)[0]);
                var x1 = x0 + random.Next(-1, random.Next(2) == 0 ? 12 : width + 9);
                runs.MaxRun(y, x0, x1, value);
                for (var x = x0; x < x1; x++) pixels.MaxPixel(x, y, value);
            }

            Assert.Equal(pixels.IsEmpty, runs.IsEmpty);
            for (var y = top; y < top + height; y++) Assert.True(pixels.Row(y).SequenceEqual(runs.Row(y)));
            var color = new RGBAColor32(20, 140, 220, (byte)random.Next(1, 256));
            runs.FlushTo(actual, color);
            pixels.FlushTo(expected, color);
            for (var y = top; y < top + height; y++) Assert.Equal(-1, runs.Row(y).IndexOfAnyExcept(0f));
        }

        Assert.True(expected.Pixels.AsSpan().SequenceEqual(actual.Pixels));
    }

    /// <summary>Whatever the width, 64 blocks hold every column, the last one too.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(70001)]
    public void TheLastColumnOfAnyWidthIsPaintedAndCleared(int width)
    {
        var mask = new CoverageMask(width, 1);
        var image = Blank(_ => { }, width, 1);
        mask.MaxPixel(width - 1, 0, 1f);
        mask.MaxPixel(0, 0, 1f);
        mask.FlushTo(image, new RGBAColor32(10, 20, 30, 255));

        Assert.Equal(10, image.Pixels[^4]);
        Assert.Equal(10, image.Pixels[0]);
        Assert.Equal(-1, mask.Row(0).IndexOfAnyExcept(0f));
    }

    /// <summary>What lies past the edge of an image narrower than the mask is dropped, and cleared like the rest.</summary>
    [Fact]
    public void AnImageNarrowerThanTheMaskTakesWhatItHas()
    {
        var mask = new CoverageMask(100, 2);
        var image = Blank(_ => { }, 40, 2);
        mask.MaxRun(0, 30, 90, 1f);
        mask.MaxRun(1, 60, 90, 1f);
        mask.FlushTo(image, new RGBAColor32(10, 20, 30, 255));

        Assert.Equal(255, image.Pixels[29 * 4]);
        Assert.Equal(10, image.Pixels[39 * 4]);
        Assert.Equal(-1, image.Pixels.AsSpan(40 * 4).IndexOfAnyExcept((byte)255));
        for (var y = 0; y < 2; y++) Assert.Equal(-1, mask.Row(y).IndexOfAnyExcept(0f));
    }

    [Fact]
    public void ATransparentFlushStillClearsWhatWasGathered()
    {
        // It used to return before clearing, so the next operation composited the transparent one's
        // coverage in its own colour.
        var mask = new CoverageMask(Size, Size);
        var image = Blank(_ => { });
        var rasterizer = new PolygonRasterizer();

        rasterizer.FillInto(mask, [10, 10, 40, 10, 40, 40, 10, 40], default, evenOdd: false);
        mask.FlushTo(image, new RGBAColor32(0, 0, 0, 0));
        Assert.True(mask.IsEmpty);

        rasterizer.FillInto(mask, [60, 60, 90, 60, 90, 90, 60, 90], default, evenOdd: false);
        mask.FlushTo(image, new RGBAColor32(0, 0, 0, 255));

        Assert.Equal(255, image.Pixels[(20 * Size + 20) * 4]);
        Assert.Equal(0, image.Pixels[(70 * Size + 70) * 4]);
    }

    [Fact]
    public void ARowHandedOverFromAColumnLandsThere()
    {
        var mask = new CoverageMask(Size, Size);
        mask.MaxRow(5, 40, [0f, 0.5f, 1f]);
        mask.MaxRow(6, -2, [1f, 1f, 0.25f, 0f]);   // starts off the left edge: its first two are dropped

        Assert.Equal([0f, 0.5f, 1f], mask.Row(5)[40..43].ToArray());
        Assert.Equal(0f, mask.Row(5)[39]);
        Assert.Equal([0.25f, 0f], mask.Row(6)[..2].ToArray());
    }

    private static void AssertSame(int seed, Action<RgbaImage> setUp)
    {
        var random = new Random(seed);
        var actual = Blank(setUp);
        var expected = Blank(setUp);
        var mask = new CoverageMask(Size, Size);
        var rasterizer = new PolygonRasterizer();
        var reference = new Reference(Size, Size);

        for (var shape = 0; shape < 40; shape++)
        {
            var (points, starts) = RandomShape(random);
            var evenOdd = random.Next(2) == 0;
            var color = new RGBAColor32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256),
                (byte)(random.Next(3) == 0 ? 255 : random.Next(256)));

            rasterizer.FillInto(mask, points, starts, evenOdd);
            mask.FlushTo(actual, color);

            reference.Fill(points, starts, evenOdd);
            reference.FlushTo(expected, color);
        }

        Assert.Equal(expected.Pixels, actual.Pixels);
    }

    // One or two contours of 3 to 9 points anywhere over the surface and a little past it, with some
    // points shared and some sides along a scanline, as page geometry has them.
    private static (float[] Points, int[] Starts) RandomShape(Random random)
    {
        var contours = random.Next(1, 3);
        var points = new List<float>();
        var starts = new List<int>();
        for (var c = 0; c < contours; c++)
        {
            starts.Add(points.Count / 2);
            var n = random.Next(3, 10);
            float cx = random.Next(-10, Size + 10), cy = random.Next(-10, Size + 10);
            var reach = random.Next(1, 60);
            float lastY = cy;
            for (var i = 0; i < n; i++)
            {
                var x = cx + (float)(random.NextDouble() * 2 - 1) * reach;
                var y = random.Next(4) == 0 ? lastY : cy + (float)(random.NextDouble() * 2 - 1) * reach;
                points.Add(x);
                points.Add(y);
                lastY = y;
            }
        }
        return ([.. points], contours > 1 ? [.. starts] : []);
    }

    private static RgbaImage Blank(Action<RgbaImage> setUp, int width = Size, int height = Size)
    {
        var image = new RgbaImage(width, height);
        image.Clear(new RGBAColor32(255, 255, 255, 255));
        setUp(image);
        return image;
    }

    /// <summary>
    /// The sweep and the flush as they were: every row cleared and handed over across the whole width,
    /// sorts through a comparison delegate, every pixel of every dirty row blended through
    /// <see cref="RgbaImage.BlendPixelAt"/>. Kept here, not in the library, as the oracle. One thing is
    /// as it is now and not as it was: a transparent flush clears what was gathered, which the old flush
    /// forgot (<see cref="ATransparentFlushStillClearsWhatWasGathered"/>).
    /// </summary>
    private sealed class Reference(int width, int height)
    {
        private readonly float[] _mask = new float[width * height];
        private int _top = int.MaxValue, _bottom = int.MinValue;

        private readonly record struct Edge(float YMin, float YMax, float XAtYMin, float DxDy, int Dir);

        public void Fill(float[] points, int[] starts, bool evenOdd)
        {
            var edges = new List<Edge>();
            var n = points.Length / 2;
            if (starts.Length > 1)
            {
                for (var c = 0; c < starts.Length; c++)
                    AddContour(edges, points, starts[c], c + 1 < starts.Length ? starts[c + 1] : n);
            }
            else
            {
                AddContour(edges, points, 0, n);
            }
            if (edges.Count == 0) return;
            edges.Sort((p, q) => p.YMin.CompareTo(q.YMin));

            float minY = float.MaxValue, maxY = float.MinValue;
            foreach (var e in edges)
            {
                minY = MathF.Min(minY, e.YMin);
                maxY = MathF.Max(maxY, e.YMax);
            }
            var yStart = Math.Max(0, (int)MathF.Floor(minY));
            var yEnd = Math.Min(height - 1, (int)MathF.Ceiling(maxY));

            var coverage = new float[width];
            var active = new List<int>();
            var crossings = new List<(float X, int Dir)>();
            var next = 0;
            for (var py = yStart; py <= yEnd; py++)
            {
                Array.Clear(coverage);
                while (next < edges.Count && edges[next].YMin < py + 1f) active.Add(next++);
                active.RemoveAll(i => edges[i].YMax <= py);
                if (active.Count == 0) continue;

                for (var s = 0; s < 4; s++)
                {
                    var sy = py + (s + 0.5f) / 4;
                    crossings.Clear();
                    foreach (var i in active)
                    {
                        var e = edges[i];
                        if (sy < e.YMin || sy >= e.YMax) continue;
                        crossings.Add((e.XAtYMin + (sy - e.YMin) * e.DxDy, e.Dir));
                    }
                    if (crossings.Count < 2) continue;
                    crossings.Sort((p, q) => p.X.CompareTo(q.X));

                    var winding = 0;
                    for (var c = 0; c < crossings.Count - 1; c++)
                    {
                        winding += crossings[c].Dir;
                        if (evenOdd ? ((c + 1) & 1) == 1 : winding != 0)
                            AddSpan(coverage, crossings[c].X, crossings[c + 1].X, 1f / 4);
                    }
                }

                var touched = false;
                for (var x = 0; x < width; x++)
                {
                    var v = coverage[x];
                    if (v <= 0f) continue;
                    ref var m = ref _mask[py * width + x];
                    if (v > m) m = v;
                    touched = true;
                }
                if (!touched) continue;
                _top = Math.Min(_top, py);
                _bottom = Math.Max(_bottom, py);
            }
        }

        public void Pixel(int x, int y, float value)
        {
            if (x < 0 || x >= width || y < 0 || y >= height || value <= 0f) return;
            _mask[y * width + x] = MathF.Max(_mask[y * width + x], value);
            _top = Math.Min(_top, y);
            _bottom = Math.Max(_bottom, y);
        }

        public void FlushTo(RgbaImage image, RGBAColor32 color)
        {
            if (_top > _bottom) return;
            for (var y = _top; y <= _bottom; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var c = _mask[y * width + x];
                    if (c <= 0f || color.Alpha == 0) continue;
                    if (c > 1f) c = 1f;
                    var a = (byte)Math.Clamp(MathF.Round(color.Alpha * c), 0, 255);
                    if (a == 0) continue;
                    image.BlendPixelAt(x, y, new RGBAColor32(color.Red, color.Green, color.Blue, a));
                }
            }
            Array.Clear(_mask);
            (_top, _bottom) = (int.MaxValue, int.MinValue);
        }

        private static void AddContour(List<Edge> edges, float[] points, int from, int to)
        {
            var count = to - from;
            if (count < 3) return;
            for (var i = 0; i < count; i++)
            {
                var a = from + i;
                var b = from + (i + 1) % count;
                float x0 = points[a * 2], y0 = points[a * 2 + 1], x1 = points[b * 2], y1 = points[b * 2 + 1];
                if (y0 == y1) continue;
                edges.Add(y0 < y1
                    ? new Edge(y0, y1, x0, (x1 - x0) / (y1 - y0), +1)
                    : new Edge(y1, y0, x1, (x0 - x1) / (y0 - y1), -1));
            }
        }

        private static void AddSpan(float[] coverage, float xa, float xb, float weight)
        {
            if (xb <= xa) return;
            var w = coverage.Length;
            if (xa < 0f) xa = 0f;
            if (xb > w) xb = w;
            if (xb <= xa) return;
            var ia = (int)MathF.Floor(xa);
            var ib = (int)MathF.Floor(xb);
            if (ia == ib)
            {
                if (ia < w) coverage[ia] += (xb - xa) * weight;
                return;
            }
            coverage[ia] += (ia + 1 - xa) * weight;
            for (var i = ia + 1; i < ib && i < w; i++) coverage[i] += weight;
            if (ib < w) coverage[ib] += (xb - ib) * weight;
        }
    }
}
