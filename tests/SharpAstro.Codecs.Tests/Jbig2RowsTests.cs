using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jbig2Image.CopyRows"/> and <see cref="Jbig2Image.CopyRowsToGray8"/> (Codecs #143): on every committed
/// JBIG2 fixture and at several band heights, exactly the rows of that fixture's committed raster, without ever
/// unpacking <see cref="Jbig2Image.Bits"/>. <c>nonterminating-symbol-dict.jb2</c> has no raster: it is refused.
/// </summary>
public sealed class Jbig2RowsTests
{
    private const string ScanMask = "ia-addresssettingfo01miss-p12-smask";

    public static TheoryData<string> Fixtures() => ["s", "s_tpgd", "e", "e_tpgd", "sym", "sym_tpgd", ScanMask];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void CopyRows_GivesTheCommittedRaster_AtEveryBandHeight(string name)
    {
        var (image, expected) = Decode(name);
        var (width, height) = (image.Width, image.Height);
        var gray = expected.Select(b => b != 0 ? (byte)0 : (byte)255).ToArray();

        foreach (var band in (int[])[1, 7, 64, height])
        {
            var bits = new byte[width * height];
            var grays = new byte[width * height];
            for (var first = 0; first < height; first += band)
            {
                var rows = Math.Min(band, height - first);
                image.CopyRows(first, rows, bits.AsSpan(first * width, rows * width));
                image.CopyRowsToGray8(first, rows, grays.AsSpan(first * width, rows * width));
            }

            bits.ShouldEqualSamples(expected, $"{name}, bands of {band}");
            grays.ShouldEqualSamples(gray, $"{name} grey, bands of {band}");
        }

        image.HasUnpackedBits.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void GreyProjectionsDoNotUnpackBits_AndBitsIsUnchanged(string name)
    {
        var (image, expected) = Decode(name);
        var gray = expected.Select(b => b != 0 ? (byte)0 : (byte)255).ToArray();

        image.ToGray8().ShouldEqualSamples(gray);
        image.ToRaster().Pixels.ToArray().ShouldEqualSamples(gray);
        var caller = new byte[expected.Length + 3];
        image.ExpandToGray8(caller);
        caller.AsSpan(0, expected.Length).SequenceEqual(gray).ShouldBeTrue();
        image.HasUnpackedBits.ShouldBeFalse();

        image.Bits.SequenceEqual(expected).ShouldBeTrue();
        image.HasUnpackedBits.ShouldBeTrue();
        image.Bits.Overlaps(image.Bits).ShouldBeTrue("the array is kept, not rebuilt");
    }

    [Fact]
    public void FacadeRgba_ReadsThePageInRows()
    {
        var file = Fixture("sym.jb2");
        var (image, expected) = Decode("sym");
        var rgba = new byte[image.Width * image.Height * 4];

        Jbig2ImageDecoder.TryDecodeIntoRgba8(file, rgba).ShouldBeTrue();

        var want = new byte[rgba.Length];
        for (var i = 0; i < expected.Length; i++)
        {
            var v = expected[i] != 0 ? (byte)0 : (byte)255;
            want[4 * i] = want[4 * i + 1] = want[4 * i + 2] = v;
            want[4 * i + 3] = 255;
        }

        rgba.ShouldEqualSamples(want);
    }

    [Fact]
    public async Task Bits_AskedByManyThreadsAtOnce_IsOneArray()
    {
        var (image, expected) = Decode(ScanMask);
        using var start = new Barrier(4);

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                return image.Bits.SequenceEqual(expected);
            },
            TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        (await Task.WhenAll(tasks)).ShouldAllBe(same => same);
        image.Bits.Overlaps(image.Bits).ShouldBeTrue();
    }

    [Fact]
    public void ZeroRows_AreAllowedAnywhereOnThePage()
    {
        var (image, _) = Decode("sym");

        image.CopyRows(0, 0, []);
        image.CopyRows(image.Height, 0, []);
        image.CopyRowsToGray8(image.Height, 0, []);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, -1)]
    [InlineData(int.MinValue, 1)]
    [InlineData(1, int.MaxValue)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(100_000, 0)]
    public void ARangeOutsideThePage_IsRefused(int first, int count)
    {
        var (image, _) = Decode("sym");

        Should.Throw<ArgumentOutOfRangeException>(() => image.CopyRows(first, count, new byte[16]));
        Should.Throw<ArgumentOutOfRangeException>(() => image.CopyRowsToGray8(first, count, new byte[16]));
    }

    [Fact]
    public void AShortDestination_IsRefused()
    {
        var (image, _) = Decode("sym");

        Should.Throw<ArgumentException>(() => image.CopyRows(0, 2, new byte[image.Width * 2 - 1]));
        Should.Throw<ArgumentException>(() => image.CopyRowsToGray8(0, 2, new byte[image.Width * 2 - 1]));
    }

    private static byte[] Fixture(string file) =>
        File.ReadAllBytes(Path.Combine(Jbig2SymbolFixtureTests.FixtureDirectory, file));

    private static (Jbig2Image Image, byte[] Expected) Decode(string name)
    {
        var data = Fixture(name + ".jb2");
        if (name == ScanMask || name.StartsWith("sym", StringComparison.Ordinal))
        {
            var pbm = Jbig2ScanMaskFixtureTests.ReadPbm(Path.Combine(Jbig2SymbolFixtureTests.FixtureDirectory, name + ".pbm"));
            var image = name == ScanMask ? Jbig2Decoder.Decode(data, pbm.Width, pbm.Height) : Jbig2Decoder.DecodeFile(data);
            return (image, pbm.Bits);
        }

        // jbig2enc's 32x16 pattern: e*.jb2 are embedded streams, s*.jb2 standalone files.
        var page = name.StartsWith('e') ? Jbig2Decoder.Decode(data, 32, 16) : Jbig2Decoder.DecodeFile(data);
        return (page, [.. Jbig2EncoderFixtureTests.Expected.SelectMany(row => row.Select(c => c == '#' ? (byte)1 : (byte)0))]);
    }
}
