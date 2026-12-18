using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jbig2Bitmap.Combine"/> merges a region into the page a vector at a time.
/// Held here against the operators of T.88 §7.4.1.5 applied one pixel at a time, at
/// placements that clip on every side and at widths shorter and longer than a vector,
/// so both the vector loop and the pixel tail are reached.
/// </summary>
public sealed class Jbig2BitmapCombineTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Combine_MatchesTheOperatorPixelByPixel(int operatorCode)
    {
        // The operator travels as its T.88 code: the enum is internal, a test method is public.
        var op = (CombinationOperator)operatorCode;
        var random = new Random(77 + operatorCode);
        (int Width, int Height)[] regions = [(1, 1), (7, 3), (16, 2), (17, 4), (70, 9), (131, 5)];
        (int X, int Y)[] placements = [(0, 0), (3, 2), (-5, -1), (40, 6), (-20, 3), (90, -2)];

        foreach (var (width, height) in regions)
            foreach (var (x0, y0) in placements)
            {
                var page = Random(random, 100, 12);
                var region = Random(random, width, height);
                var expected = (byte[])page.Data.Clone();
                for (var sy = 0; sy < height; sy++)
                    for (var sx = 0; sx < width; sx++)
                    {
                        var (x, y) = (x0 + sx, y0 + sy);
                        if ((uint)x >= (uint)page.Width || (uint)y >= (uint)page.Height) continue;
                        ref var d = ref expected[y * page.Width + x];
                        var s = region.Data[sy * width + sx];
                        d = op switch
                        {
                            CombinationOperator.Or => (byte)(d | s),
                            CombinationOperator.And => (byte)(d & s),
                            CombinationOperator.Xor => (byte)(d ^ s),
                            CombinationOperator.Xnor => (byte)(d == s ? 1 : 0),
                            _ => s,
                        };
                    }

                page.Combine(region, x0, y0, op);

                page.Data.ShouldBe(expected, $"{op}, a {width}x{height} region at ({x0},{y0})");
            }
    }

    private static Jbig2Bitmap Random(Random random, int width, int height)
    {
        var bitmap = new Jbig2Bitmap(width, height);
        for (var i = 0; i < bitmap.Data.Length; i++) bitmap.Data[i] = (byte)random.Next(2);
        return bitmap;
    }
}
