using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jbig2PackedBitmap"/> against plain per-pixel loops over a byte-a-pixel copy of the same picture: packing,
/// both unpackings, cropping and the five combination operators, at every width up to 200 (and some wide enough for the
/// vector loop), every bit offset, placements clipping on every side and the ends of <c>int</c>. The padding bits past
/// the width must stay zero after every operation.
/// </summary>
public sealed class Jbig2PackedBitmapTests
{
    private static IEnumerable<int> Widths() => Enumerable.Range(1, 200).Concat([256, 263, 512, 777, 1000]);

    [Fact]
    public void PackUnpackAndGrey_MatchTheSourcePixels()
    {
        var random = new Random(1);
        foreach (var width in Widths())
        {
            var source = Random(random, width, 3);
            var packed = Pack(source);
            packed.Stride.ShouldBe((width + 7) / 8);
            packed.Data.Length.ShouldBe(packed.Stride * 3);
            PaddingIsZero(packed);

            for (var y = 0; y < 3; y++)
                for (var x = 0; x <= Math.Min(17, width); x++)
                {
                    var expected = source.Data.AsSpan(y * width + x, width - x).ToArray();
                    var bits = new byte[width - x];
                    packed.UnpackRow(y, x, bits);
                    bits.ShouldEqualSamples(expected, $"width {width}, from {x}");

                    var gray = new byte[width - x];
                    packed.UnpackRowToGray8(y, x, gray);
                    gray.ShouldEqualSamples([.. expected.Select(b => b != 0 ? (byte)0 : (byte)255)], $"grey, width {width}, from {x}");
                }

            for (var x = -2; x <= width + 1; x++)
                packed.Get(x, 1).ShouldBe(source.Get(x, 1));
            packed.Get(0, -1).ShouldBe(0);
            packed.Get(0, 3).ShouldBe(0);
        }
    }

    [Fact]
    public void Pack_TreatsAnyNonZeroByteAsBlack_AtEveryWidthAndValue()
    {
        // Every byte value at every place in a word, among zeros and among non-zeros.
        var random = new Random(2);
        for (var width = 1; width <= 40; width++)
            for (var round = 0; round < 64; round++)
            {
                var pixels = new byte[width];
                for (var x = 0; x < width; x++)
                    pixels[x] = random.Next(3) == 0 ? (byte)0 : (byte)random.Next(256);

                var expected = new byte[(width + 7) / 8];
                for (var x = 0; x < width; x++)
                    if (pixels[x] != 0) expected[x >> 3] |= (byte)(1 << (x & 7));

                var row = new byte[expected.Length];
                row.AsSpan().Fill(0xFF);
                Jbig2PackedBitmap.Pack(pixels, row);
                row.ShouldEqualSamples(expected, $"width {width}, round {round}");
            }

        for (var value = 0; value < 256; value++)
        {
            var row = new byte[2];
            Jbig2PackedBitmap.Pack([0, (byte)value, 0, 0, 0, 0, 0, (byte)value, (byte)value], row);
            row.ShouldEqualSamples(value == 0 ? [0, 0] : [0x82, 1], $"value {value}");
        }
    }

    [Fact]
    public void Fill_SetsEveryPixel_AndLeavesThePaddingZero()
    {
        foreach (var width in Widths())
        {
            var packed = new Jbig2PackedBitmap(width, 2);
            packed.Fill(black: true);
            Unpack(packed).ShouldEqualSamples([.. Enumerable.Repeat((byte)1, width * 2)], $"width {width}");
            PaddingIsZero(packed);

            packed.Fill(black: false);
            packed.Data.ToArray().ShouldEqualSamples(new byte[packed.Stride * 2]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Combine_MatchesTheOperatorPixelByPixel(int operatorCode)
    {
        var op = (CombinationOperator)operatorCode;
        var random = new Random(100 + operatorCode);

        foreach (var pageWidth in (int[])[1, 9, 77, 200, 777])
            foreach (var width in Widths().Where(w => w <= pageWidth * 2 + 70 || w % 37 == 0))
            {
                var source = Random(random, width, 3);
                var packedSource = Pack(source);
                var start = Random(random, pageWidth, 4);

                int[] xs = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 63, 64, 65, -1, -3, -7, -8, -9, -64, -width, -width + 1,
                    pageWidth - 1, pageWidth, random.Next(-width, pageWidth)];
                foreach (var x in xs)
                {
                    var y = random.Next(-3, 5);
                    var expected = Expected(start, source, x, y, op);

                    var page = Pack(start);
                    page.Combine(packedSource, x, y, op);
                    Unpack(page).ShouldEqualSamples(expected, $"{op}, {width} onto {pageWidth} at ({x},{y})");
                    PaddingIsZero(page);

                }
            }
    }

    [Fact]
    public void Combine_AtTheEndsOfInt_ClipsEverything()
    {
        var start = Random(new Random(3), 30, 5);
        var source = Random(new Random(4), 20, 4);
        int[] ends = [int.MinValue, int.MinValue + 1, int.MaxValue - 1, int.MaxValue];
        foreach (var x in ends)
            foreach (var y in ends.Append(0))
            {
                var page = Pack(start);
                page.Combine(Pack(source), x, y, CombinationOperator.Replace);
                page.Combine(Pack(source), y, x, CombinationOperator.Replace);
                Unpack(page).ShouldEqualSamples(start.Data, $"({x},{y})");
            }
    }

    [Fact]
    public void Crop_ReadsOutsideAsWhite()
    {
        var random = new Random(5);
        foreach (var width in (int[])[1, 7, 8, 33, 200])
        {
            var source = Random(random, width, 9);
            var packed = Pack(source);
            foreach (var x0 in (int[])[0, 1, 5, 8, 13, -1, -7, -8, -20, width - 1, width, int.MinValue, int.MaxValue])
                foreach (var y0 in (int[])[0, 1, -1, -4, 8, 9, int.MinValue, int.MaxValue])
                {
                    var crop = packed.Crop(x0, y0, 19, 6);
                    var expected = new byte[19 * 6];
                    for (var y = 0; y < 6; y++)
                        for (var x = 0; x < 19; x++)
                        {
                            var (sx, sy) = (x0 + (long)x, y0 + (long)y);
                            expected[y * 19 + x] = sx >= 0 && sx < width && sy >= 0 && sy < 9
                                ? source.Data[sy * width + sx]
                                : (byte)0;
                        }

                    PaddingIsZero(crop);
                    Unpack(crop).ShouldEqualSamples(expected, $"width {width}, crop at ({x0},{y0})");
                }
        }
    }

    [Fact]
    public void AOnePixelWideBitmap_IsNoLargerThanItsPixelCount()
    {
        new Jbig2PackedBitmap(1, 100_000).Data.Length.ShouldBe(100_000);
    }

    [Fact]
    public void SizesAreRefusedAsForAByteAPixelBitmap()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new Jbig2PackedBitmap(0, 1));
        Should.Throw<ArgumentOutOfRangeException>(() => new Jbig2PackedBitmap(1, -1));
        Should.Throw<InvalidDataException>(() => new Jbig2PackedBitmap(1 << 15, 1 << 14));
    }

    private static byte[] Expected(Jbig2Bitmap start, Jbig2Bitmap source, int x0, int y0, CombinationOperator op)
    {
        var expected = (byte[])start.Data.Clone();
        for (var sy = 0; sy < source.Height; sy++)
            for (var sx = 0; sx < source.Width; sx++)
            {
                var (x, y) = (x0 + sx, y0 + sy);
                if ((uint)x >= (uint)start.Width || (uint)y >= (uint)start.Height) continue;
                ref var d = ref expected[y * start.Width + x];
                var s = source.Data[sy * source.Width + sx];
                d = op switch
                {
                    CombinationOperator.Or => (byte)(d | s),
                    CombinationOperator.And => (byte)(d & s),
                    CombinationOperator.Xor => (byte)(d ^ s),
                    CombinationOperator.Xnor => (byte)(d == s ? 1 : 0),
                    _ => s,
                };
            }

        return expected;
    }

    private static Jbig2PackedBitmap Pack(Jbig2Bitmap source)
    {
        var packed = new Jbig2PackedBitmap(source.Width, source.Height);
        for (var y = 0; y < source.Height; y++)
            packed.PackRow(y, source.Data.AsSpan(y * source.Width, source.Width));
        return packed;
    }

    private static byte[] Unpack(Jbig2PackedBitmap packed)
    {
        var bytes = new byte[packed.Width * packed.Height];
        for (var y = 0; y < packed.Height; y++)
            packed.UnpackRow(y, 0, bytes.AsSpan(y * packed.Width, packed.Width));
        return bytes;
    }

    private static void PaddingIsZero(Jbig2PackedBitmap packed)
    {
        if ((packed.Width & 7) == 0) return;
        for (var y = 0; y < packed.Height; y++)
            (packed.Data[y * packed.Stride + packed.Stride - 1] >> (packed.Width & 7)).ShouldBe(0, $"row {y}, width {packed.Width}");
    }

    private static Jbig2Bitmap Random(Random random, int width, int height)
    {
        var bitmap = new Jbig2Bitmap(width, height);
        for (var i = 0; i < bitmap.Data.Length; i++) bitmap.Data[i] = (byte)random.Next(2);
        return bitmap;
    }
}
