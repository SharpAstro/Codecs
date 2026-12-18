using SharpAstro.Jpeg;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="JpegColor.YCbCrToRgbaRow"/>'s vector body is the scalar loop's arithmetic a pixel a lane: every one of
/// the 16,777,216 (Y, Cb, Cr) triples gives the same four bytes both ways, at every row length and offset the vector
/// body's sixteen-pixel blocks and the scalar tail can split it into.
/// </summary>
public sealed class JpegColorVectorTests
{
    private static void Scalar(Span<byte> dst, ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, int count)
    {
        var o = 0;
        for (var i = 0; i < count; ++i)
        {
            var yFixed = (y[i] << 20) + (1 << 19);
            var crv = cr[i] - 128;
            var cbv = cb[i] - 128;
            var r = yFixed + crv * ((int)(1.40200f * 4096.0f + 0.5f) << 8);
            var g = yFixed + crv * -((int)(0.71414f * 4096.0f + 0.5f) << 8) +
                    ((cbv * -((int)(0.34414f * 4096.0f + 0.5f) << 8)) & unchecked((int)0xffff0000));
            var b = yFixed + cbv * ((int)(1.77200f * 4096.0f + 0.5f) << 8);
            r >>= 20;
            g >>= 20;
            b >>= 20;
            if ((uint)r > 255) r = r < 0 ? 0 : 255;
            if ((uint)g > 255) g = g < 0 ? 0 : 255;
            if ((uint)b > 255) b = b < 0 ? 0 : 255;
            dst[o] = (byte)r;
            dst[o + 1] = (byte)g;
            dst[o + 2] = (byte)b;
            dst[o + 3] = 255;
            o += 4;
        }
    }

    [Fact]
    public void EveryTriple_MatchesTheScalarLoop()
    {
        const int row = 4096;
        var y = new byte[row];
        var cb = new byte[row];
        var cr = new byte[row];
        var expected = new byte[row * 4];
        var actual = new byte[row * 4];
        var triple = 0;
        while (triple < 1 << 24)
        {
            for (var i = 0; i < row; i++, triple++)
            {
                y[i] = (byte)triple;
                cb[i] = (byte)(triple >> 8);
                cr[i] = (byte)(triple >> 16);
            }
            Scalar(expected, y, cb, cr, row);
            JpegColor.YCbCrToRgbaRow(actual, y, cb, cr, row);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"a block ending at triple {triple} differs");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(33)]
    [InlineData(250)]
    public void EveryLength_MatchesTheScalarLoop(int count)
    {
        var random = new Random(count);
        var y = new byte[count + 7];
        var cb = new byte[count + 7];
        var cr = new byte[count + 7];
        random.NextBytes(y);
        random.NextBytes(cb);
        random.NextBytes(cr);
        var expected = new byte[(count + 7) * 4];
        var actual = new byte[(count + 7) * 4];
        Scalar(expected, y, cb, cr, count);
        JpegColor.YCbCrToRgbaRow(actual, y, cb, cr, count);
        Assert.Equal(expected, actual);
    }
}
