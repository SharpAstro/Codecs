using System.Buffers.Binary;
using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Images in more than one tile and tile-part, decoded whole (Codecs #160). The lossless fixtures of
/// <c>jpeg2000-tiles</c> come back as their sources; the 9/7 ones of <c>jpeg2000-tiles-lossy</c>, and every reduced
/// decode, are compared with <c>opj_decompress</c>. The direct pixel paths against the samples are also walked by the
/// Rgba8, Gray8, Cmyk8 and raster tests.
/// </summary>
public class Jpeg2000TileTests
{
    private const string Exact = "jpeg2000-tiles";
    private const string Lossy = "jpeg2000-tiles-lossy";

    private static string PathOf(string relative) => Path.Combine(AppContext.BaseDirectory, "Fixtures", relative);

    private static byte[] Read(string relative) => File.ReadAllBytes(PathOf(relative));

    public static TheoryData<string> ExactFixtures() => new(Jpeg2000FixtureFiles.Paths(Exact));

    public static TheoryData<string> LossyFixtures() => new(Jpeg2000FixtureFiles.Paths(Lossy));

    public static TheoryData<string> AllFixtures() => new(Jpeg2000FixtureFiles.Paths(Exact, Lossy));

    [Theory]
    [MemberData(nameof(ExactFixtures))]
    public void ALosslessTiledImage_DecodesToItsSource(string fixture)
    {
        var image = Jpeg2000Decoder.Decode(Read(fixture));

        image.Samples.ShouldEqualSamples(Source(fixture, image), fixture);
    }

    [Theory]
    [MemberData(nameof(LossyFixtures))]
    public void AnIrreversibleTiledImage_IsOpenJpegsWithinTolerance(string fixture)
    {
        OpenJpegOracle.RequireOrSkip();
        var data = Read(fixture);
        var image = Jpeg2000Decoder.Decode(data);

        OpenJpegOracle.AssertWithinTolerance(image.Samples, OpenJpeg(data, image, reduce: 0));
    }

    /// <summary>Every reduction, against <c>opj_decompress -r</c>: exactly for the 5/3, within tolerance for the 9/7.</summary>
    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void AReducedTiledDecode_IsOpenJpegs(string fixture)
    {
        OpenJpegOracle.RequireOrSkip();
        var data = Read(fixture);
        var info = Jpeg2000Decoder.ReadInfo(data);
        for (var reduce = 1; reduce <= info.DecompositionLevels; reduce++)
        {
            var image = Jpeg2000Decoder.Decode(data, reduce);
            (image.Width, image.Height).ShouldBe(info.SizeAt(reduce));

            var expected = OpenJpeg(data, image, reduce);
            if (fixture.StartsWith(Lossy, StringComparison.Ordinal)) OpenJpegOracle.AssertWithinTolerance(image.Samples, expected);
            else image.Samples.ShouldEqualSamples(expected, $"{fixture} at reduce {reduce}");
        }

        // Asked for more than the tile with the fewest levels has, it is clamped to that.
        var most = Jpeg2000Decoder.Decode(data, info.DecompositionLevels);
        Jpeg2000Decoder.Decode(data, 30).Samples.ShouldEqualSamples(most.Samples, fixture);
    }

    /// <summary>Each direct path, into its own buffer and through a scratch, gives what the samples give.</summary>
    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void EveryDirectPath_IsTheSamples(string fixture)
    {
        var data = Read(fixture);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: 16L << 20);
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var image = Jpeg2000Decoder.Decode(data, reduce);
            var bytes = image.Samples.Select(s => (byte)s).ToArray();
            var what = $"{fixture} at reduce {reduce}";
            Jpeg2000Decoder.Decode(data, reduce, scratch).Samples.ShouldEqualSamples(image.Samples, what);

            var rgba = Jpeg2000Decoder.DecodeRgba8(data, reduce, scratch);
            var gray = Jpeg2000Decoder.DecodeGray8(data, reduce, scratch);
            var cmyk = Jpeg2000Decoder.DecodeCmyk8(data, reduce, scratch);
            (rgba is not null).ShouldBe(image.Components is 1 or 3, what);
            (gray is not null).ShouldBe(image.Components == 1, what);
            (cmyk is not null).ShouldBe(image.Components == 4, what);
            gray?.Gray.ShouldEqualSamples(bytes, what);
            cmyk?.Cmyk.ShouldEqualSamples(bytes, what);
            rgba?.Rgba.ShouldEqualSamples(Widened(bytes, image.Components), what);

            var raster = Jpeg2000ImageDecoder.ToRaster(data, reduce);
            var expected = Jpeg2000ImageDecoder.ToRasterFromSamples(image);
            (raster is null).ShouldBe(expected is null, what);
            raster?.Pixels.ToArray().ShouldEqualSamples(expected?.Pixels.ToArray(), what);
        }

        var full = Jpeg2000Decoder.Decode(data);
        var presentable = full.Components is 1 or 3;
        Jpeg2000ImageDecoder.TryReadInfo(data, out var header).ShouldBe(presentable, fixture);
        if (presentable) (header.Width, header.Height).ShouldBe((full.Width, full.Height));

        var destination = new byte[full.Width * full.Height * 4];
        Jpeg2000ImageDecoder.TryDecodeIntoRgba8(data, destination).ShouldBe(presentable, fixture);
        if (presentable)
            destination.ShouldEqualSamples(Widened(full.Samples.Select(s => (byte)s).ToArray(), full.Components), fixture);

        Jpeg2000ImageDecoder.TryDecodeIntoRgba8(data, destination.AsSpan(1)).ShouldBeFalse(fixture);
    }

    [Fact]
    public void DecodeWithStats_AddsUpOverTheTiles()
    {
        var data = Read(Path.Combine(Exact, "tiles-gray37x23.j2k"));
        var stats = new Jpeg2000DecodeStats();

        var image = Jpeg2000Decoder.DecodeWithStats(data, 0, stats);

        image.Samples.ShouldEqualSamples(Jpeg2000Decoder.Decode(data).Samples);
        // Six tiles of one component and three levels each, so far more code-blocks than one tile's seven.
        stats.Blocks.ShouldBeGreaterThan(14);
        stats.WaveletBufferBytes.ShouldBe(37 * 23 * sizeof(int));
        stats.OutputBytes.ShouldBe(37 * 23 * sizeof(ushort));
    }

    /// <summary>
    /// The planes of one tile are handed to the next, so a tiled decode allocates its output, one tile's plane and
    /// buffer, and the geometry: not a plane for each tile.
    /// </summary>
    [Fact]
    public void ATiledDecode_AllocatesAboutItsOutputAndOneTile()
    {
        const int side = 1024, tile = 128;
        var data = Empty(side, side, tile, tile);
        Jpeg2000Decoder.DecodeGray8(data, 0);

        var allocated = AllocationReadings.Least(() => Jpeg2000Decoder.DecodeGray8(data, 0).ShouldNotBeNull());

        // 64 planes of 128 x 128 ints would be 4 MiB over the 1 MiB output.
        allocated.ShouldBeLessThan(side * side + 4L * tile * tile * sizeof(int) + (1L << 20));
    }

    [Fact]
    public void ATiledImageOverTheSampleCeiling_IsInvalidBeforeAnythingIsAllocated()
    {
        var data = Empty(1 << 15, 1 << 14, 1 << 14, 1 << 14);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(data)).Message.ShouldContain("ceiling");
        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.DecodeRgba8(data, 0));
        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.DecodeGray8(data, 0));
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(1L << 20);
    }

    [Theory]
    [InlineData(1 << 14)]
    [InlineData(1 << 13)]
    public void SamplesThatDoNotFitOneArray_AreInvalidData(int tile)
    {
        var data = Empty(1 << 14, 1 << 14, tile, tile, components: 16);

        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(data)).Message.ShouldContain("one array");
    }

    /// <summary>
    /// From 2^30 samples an output is more bytes than a span holds and still one array, so a tile's place in it is
    /// counted in samples. Tested on the arithmetic, since such a decode allocates gigabytes.
    /// </summary>
    [Fact]
    public void ATilesPlaceInAnOutputOfMoreThanTwoGigabytes_IsCountedInSamples()
    {
        var image = new Rect(0, 0, 1 << 14, 1 << 14);

        Jpeg2000Decoder.TileOffset(new Rect(1 << 13, 0, 1 << 14, 1 << 14), image, 4).ShouldBe(1 << 15);
        Jpeg2000Decoder.TileOffset(new Rect(1 << 13, (1 << 14) - 1, 1 << 14, 1 << 14), image, 4)
            .ShouldBe((1 << 30) - (1 << 15));
        // Seven components, at the start of the last row: past int.MaxValue in bytes, within Array.MaxLength in samples.
        Jpeg2000Decoder.TileOffset(new Rect(0, (1 << 14) - 1, 1 << 10, 1 << 14), image, 7).ShouldBe(((1 << 28) - (1 << 14)) * 7);
    }

    /// <summary>
    /// A resolution crossing a multiple of 32,768 has two precincts, and only one packet a resolution is read. A large
    /// map in tiles reaches it, and so does one tile.
    /// </summary>
    [Theory]
    [InlineData(40_000, 1, 40_000, 1)]
    [InlineData(1, 40_000, 1, 40_000)]
    [InlineData(40_000, 8, 20_000, 8)]
    public void AResolutionOverOnePrecinct_IsRefusedByName(int width, int height, int tileWidth, int tileHeight) =>
        Should.Throw<NotSupportedException>(() => Jpeg2000Decoder.Decode(Empty(width, height, tileWidth, tileHeight)))
            .Message.ShouldContain("precinct");

    [Fact]
    public void AResolutionUpToTheFirstPrecinct_Decodes() =>
        Jpeg2000Decoder.Decode(Empty(1 << 15, 2, 1 << 15, 2)).Width.ShouldBe(1 << 15);

    /// <summary>Levels with no sample cost no packet, so their number is bounded over all the tiles.</summary>
    [Fact]
    public void MoreResolutionLevelsThanTheCeiling_AreInvalidData()
    {
        var data = Empty(2_100, 1, 1, 1, components: 64, levels: 32);

        Should.Throw<InvalidDataException>(() => Jpeg2000Decoder.Decode(data)).Message.ShouldContain("resolution levels");
    }

    /// <summary>RGBA8 and CMYK8 ask that each tile's components share a wavelet; another tile's may differ.</summary>
    [Fact]
    public void ATileWhoseComponentsDifferInWavelet_IsNotTakenByTheDirectPaths()
    {
        // Tile 1's component 1 is 9/7 with derived quantization.
        byte[][] own = [[0xFF, 0x53, 0, 9, 1, 0, 1, 4, 4, 0, 0], [0xFF, 0x5D, 0, 6, 1, 0x21, 0x40, 0]];
        var data = Empty(32, 16, 16, 16, components: 3, secondTile: own);

        Jpeg2000Decoder.Decode(data).Samples.Length.ShouldBe(32 * 16 * 3);
        Jpeg2000Decoder.DecodeRgba8(data, 0).ShouldBeNull();
    }

    [Theory]
    [InlineData("jpeg2000-tiles/tiles-rgb37x23.j2k")]
    [InlineData("jpeg2000-tiles/tiles-interleaved.j2k")]
    [InlineData("jpeg2000-tiles/tiles-layers-tpl.j2k")]
    [InlineData("jpeg2000-tiles/tiles-origin33x21.j2k")]
    [InlineData("jpeg2000-tiles-lossy/tiles97-rgb37x23.j2k")]
    public void ADamagedTiledFile_ThrowsOnlyWhatItSays(string fixture)
    {
        var data = Read(fixture);
        for (var i = 0; i < data.Length; i++)
        {
            foreach (var flip in (byte[])[0x01, 0x80, 0xFF])
            {
                var damaged = (byte[])data.Clone();
                damaged[i] ^= flip;
                Tolerated(damaged, $"{fixture}, byte {i} flipped by {flip:X2}");
            }
        }

        for (var length = 0; length < data.Length; length++) Tolerated(data[..length], $"{fixture}, {length} bytes");
    }

    private static void Tolerated(byte[] data, string what)
    {
        try
        {
            Jpeg2000Decoder.Decode(data);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
        }
        catch (Exception e)
        {
            throw new ShouldAssertException($"{what}: {e}");
        }
    }

    /// <summary>The source beside a lossless fixture, as interleaved samples.</summary>
    private static ushort[] Source(string fixture, Jpeg2000Image image)
    {
        var stem = PathOf(fixture)[..^Path.GetExtension(fixture).Length];
        foreach (var extension in (string[])[".pgm", ".ppm"])
        {
            if (File.Exists(stem + extension)) return Pnm.Read(stem + extension).Samples;
        }

        return Interleaved(File.ReadAllBytes(stem + ".raw"), image.Components);
    }

    private static ushort[] OpenJpeg(byte[] data, Jpeg2000Image image, int reduce)
    {
        string[] arguments = reduce == 0 ? [] : ["-r", reduce.ToString()];
        return image.Components is 1 or 3
            ? OpenJpegOracle.Decode(data, image.Components == 1 ? ".pgm" : ".ppm", arguments).Samples
            : Interleaved(OpenJpegOracle.DecodeRaw(data, arguments), image.Components);
    }

    private static ushort[] Interleaved(byte[] planes, int components)
    {
        var pixels = planes.Length / components;
        var samples = new ushort[planes.Length];
        for (var c = 0; c < components; c++)
        {
            for (var i = 0; i < pixels; i++) samples[i * components + c] = planes[c * pixels + i];
        }

        return samples;
    }

    private static byte[] Widened(byte[] samples, int components)
    {
        var rgba = new byte[samples.Length / components * 4];
        for (var i = 0; i < samples.Length / components; i++)
        {
            for (var c = 0; c < 3; c++) rgba[i * 4 + c] = samples[i * components + (components == 1 ? 0 : c)];
            rgba[i * 4 + 3] = 255;
        }

        return rgba;
    }

    /// <summary>
    /// A raw 8-bit 5/3 codestream whose every packet is empty, so it is all mid-grey: one tile-part a tile, each with a
    /// zero bit for every packet it may hold. <paramref name="secondTile"/> are the second tile's header segments.
    /// </summary>
    internal static byte[] Empty(
        int width, int height, int tileWidth, int tileHeight, int components = 1, int levels = 1,
        byte[][]? secondTile = null)
    {
        var data = new List<byte> { 0xFF, 0x4F };

        var siz = new List<byte> { 0, 0 };
        foreach (var value in (int[])[width, height, 0, 0, tileWidth, tileHeight, 0, 0]) Int32(siz, value);
        siz.AddRange([(byte)(components >> 8), (byte)components]);
        for (var c = 0; c < components; c++) siz.AddRange([7, 1, 1]);
        Segment(data, 0x51, siz);
        Segment(data, 0x52, [0, 0, 0, 1, 0, (byte)levels, 4, 4, 0, 1]);
        Segment(data, 0x5C, [0x40, .. Enumerable.Repeat((byte)(8 << 3), 3 * levels + 1)]);

        var tiles = (int)Math.Min(65_535, (long)((width + tileWidth - 1) / tileWidth) * ((height + tileHeight - 1) / tileHeight));
        var packets = new byte[(levels + 1) * components];
        for (var t = 0; t < tiles; t++)
        {
            var header = t == 1 && secondTile is not null ? secondTile.SelectMany(s => s).ToArray() : [];
            data.AddRange([0xFF, 0x90, 0, 10, (byte)(t >> 8), (byte)t]);
            Int32(data, 14 + header.Length + packets.Length);
            data.AddRange([0, 1]);
            data.AddRange(header);
            data.AddRange([0xFF, 0x93]);
            data.AddRange(packets);
        }

        data.AddRange([0xFF, 0xD9]);
        return [.. data];
    }

    private static void Int32(List<byte> into, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        into.AddRange(bytes);
    }

    private static void Segment(List<byte> into, byte marker, IReadOnlyCollection<byte> body)
    {
        into.AddRange([0xFF, marker, (byte)((body.Count + 2) >> 8), (byte)(body.Count + 2)]);
        into.AddRange(body);
    }
}
