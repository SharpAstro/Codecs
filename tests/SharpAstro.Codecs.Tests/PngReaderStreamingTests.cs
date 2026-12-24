using SharpAstro.Png;
using Shouldly;
using static SharpAstro.Codecs.Tests.PngRowBuilder;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="PngReader"/> inflates the IDAT stream a row at a time straight into the samples and
/// unfilters each row in place, reading the compressed bytes where they lie in the file. These pin what
/// that changes: every filter type undone in place, a zlib stream split across IDATs anywhere, and a
/// stream that is a row short or runs past the last row refused as before.
/// </summary>
public sealed class PngReaderStreamingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EachFilterType_IsUndoneInPlace(byte filterType)
    {
        foreach (var (colorType, bitDepth, channels) in new[] { (2, 8, 3), (6, 8, 4), (0, 16, 1), (4, 8, 2) })
        {
            const int w = 13, h = 9;
            var bpp = channels * bitDepth / 8;
            var samples = new byte[w * h * bpp];
            new Random(filterType * 100 + colorType).NextBytes(samples);

            var png = PngFile(w, h, colorType, bitDepth, Filtered(samples, w * bpp, h, bpp, filterType));
            var img = PngReader.Decode(png);

            img.Pixels.ShouldBe(samples, $"filter {filterType}, colour type {colorType}, {bitDepth}-bit");
        }
    }

    /// <summary>The spec lets a producer split the zlib stream across IDATs anywhere, even mid-token.</summary>
    [Fact]
    public void ZlibStreamSplitAcrossManyIdats_DecodesTheSame()
    {
        const int w = 31, h = 17;
        var samples = new byte[w * h * 4];
        new Random(7).NextBytes(samples);
        var raw = Filtered(samples, w * 4, h, 4, filterType: 4);

        foreach (var chunk in new[] { 1, 2, 7, 64, int.MaxValue })
            PngReader.Decode(PngFile(w, h, 6, 8, raw, chunk)).Pixels.ShouldBe(samples, $"IDATs of {chunk} bytes");
    }

    [Fact]
    public void StreamARowShort_Throws()
    {
        const int w = 5, h = 4;
        var raw = Filtered(new byte[w * h * 3], w * 3, h, 3, filterType: 0);
        var png = PngFile(w, h + 1, 2, 8, raw);

        Should.Throw<InvalidDataException>(() => PngReader.Decode(png));
        PngReader.TryDecode(png, out _).ShouldBeFalse();
    }

    [Fact]
    public void StreamRunningPastTheLastRow_Throws()
    {
        const int w = 5, h = 4;
        var raw = Filtered(new byte[w * h * 3], w * 3, h, 3, filterType: 0);
        var png = PngFile(w, h, 2, 8, [.. raw, 0]);

        Should.Throw<InvalidDataException>(() => PngReader.Decode(png));
        PngReader.TryDecode(png, out _).ShouldBeFalse();
    }
}
