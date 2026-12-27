using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jpeg2000RowReader"/> hands out an image a few rows at a time, and its contract is that the rows are
/// <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>'s, and
/// <see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/>'s where that takes the image, however they are cut.
/// The expected side is always the whole decode.
/// </summary>
public sealed class Jpeg2000RowReaderTests
{
    /// <summary>Rows per call, used in turn: one, a few, a band, more than any image has, and uneven ones.</summary>
    private static readonly int[][] Batches = [[1], [7], [64], [int.MaxValue], [1, 5, 2, 17, 64, 3]];

    public static IEnumerable<TheoryDataRow<string, string>> FixtureFiles() =>
        Jpeg2000FixtureFiles.In("jpeg2000", "jpeg2000-lossy", "jpeg2000-raw", "jpeg2000-tiles", "jpeg2000-tiles-lossy")
            .Select(file => new TheoryDataRow<string, string>(file.Folder, file.Name));

    private static byte[] File(string folder, string name) =>
        System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder, name));

    // ============================================================ exact rows

    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void EveryFixture_RowsAreThoseOfTheWholeDecode_AtEveryReduction(string folder, string name) =>
        ShouldReadAsDecode(File(folder, name), name);

    /// <summary>The large scan, which the fixture walks leave out.</summary>
    [Fact]
    public void TheLargeScan_RowsAreThoseOfTheWholeDecode_AtEveryReduction() =>
        ShouldReadAsDecode(File("jpeg2000-lossy", Jpeg2000FixtureFiles.LargeScan), Jpeg2000FixtureFiles.LargeScan);

    private static void ShouldReadAsDecode(byte[] data, string name)
    {
        var levels = Jpeg2000Decoder.ReadInfo(data).DecompositionLevels;

        // One past the levels there are: the reduction is clamped as Decode clamps it.
        for (var reduce = 0; reduce <= levels + 1; reduce++)
        {
            var expected = Jpeg2000Decoder.Decode(data, reduce);
            var rgba = Jpeg2000Decoder.DecodeRgba8(data, reduce);
            foreach (var batches in Batches)
            {
                var what = $"{name} reduce {reduce} batches {string.Join('/', batches)}";
                using (var reader = Jpeg2000RowReader.Open(data, reduce))
                {
                    (reader.Width, reader.Height, reader.Components, reader.BitDepth)
                        .ShouldBe((expected.Width, expected.Height, expected.Components, expected.BitDepth), what);
                    reader.Colour.ShouldBe(expected.Colour, what);
                    reader.CanReadRgba8.ShouldBe(rgba is not null, what);
                    Read(reader, batches, _ => false, expected, rgba, what);
                }

                if (rgba is null) continue;

                using (var reader = Jpeg2000RowReader.Open(data, reduce))
                    Read(reader, batches, _ => true, expected, rgba, what + " RGBA");
                using (var reader = Jpeg2000RowReader.Open(data, reduce))
                    Read(reader, batches, call => (call & 1) != 0, expected, rgba, what + " alternating");
            }
        }
    }

    /// <summary>A few values past the last row, fewer than a row, so that no further row fits in them.</summary>
    private static int Spare(int stride) => Math.Clamp(stride - 1, 0, 3);

    /// <summary>
    /// Reads to the end, each call with a buffer of the next batch's rows and spare values no call may write, as
    /// samples or as RGBA as <paramref name="asRgba"/> says of the call's number.
    /// </summary>
    private static void Read(
        Jpeg2000RowReader reader, int[] batches, Func<int, bool> asRgba, Jpeg2000Image expected, Jpeg2000Rgba8? rgba,
        string what)
    {
        var calls = 0;
        while (true)
        {
            var batch = Math.Min(batches[calls % batches.Length], Math.Max(1, reader.Height));
            var before = reader.NextRow;
            // One sample wide at an odd origin has none left one level down: rows of nothing, which all fit any buffer.
            var wanted = reader.Width == 0 ? reader.Height - before : Math.Min(batch, reader.Height - before);
            var context = $"{what} row {before}";
            int got;
            if (asRgba(calls))
            {
                var stride = reader.Width * 4;
                var buffer = new byte[batch * stride + Spare(stride)];
                Array.Fill(buffer, (byte)0xAB);
                got = reader.ReadRowsRgba8(buffer);
                got.ShouldBe(wanted, context);
                buffer.AsSpan(got * stride).IndexOfAnyExcept((byte)0xAB).ShouldBe(-1, context + ": wrote past its rows");
                buffer.AsSpan(0, got * stride).ToArray()
                    .ShouldEqualSamples(rgba!.Rgba.AsSpan(before * stride, got * stride).ToArray(), context);
            }
            else
            {
                var stride = reader.Width * reader.Components;
                var buffer = new ushort[batch * stride + Spare(stride)];
                Array.Fill(buffer, (ushort)0xABCD);
                got = reader.ReadRows(buffer);
                got.ShouldBe(wanted, context);
                buffer.AsSpan(got * stride).IndexOfAnyExcept((ushort)0xABCD).ShouldBe(-1, context + ": wrote past its rows");
                buffer.AsSpan(0, got * stride).ToArray()
                    .ShouldEqualSamples(expected.Samples.AsSpan(before * stride, got * stride).ToArray(), context);
            }

            reader.NextRow.ShouldBe(before + got, context);
            if (got == 0) break;
            (++calls).ShouldBeLessThan(100_000, what + ": the reader never ended");
        }

        reader.NextRow.ShouldBe(reader.Height, what);
        reader.ReadRows([]).ShouldBe(0, what + ": at the end any buffer gives 0");
    }

    // ============================================================ the arguments and the lifetime

    [Fact]
    public void BadArgumentsAndShortBuffers_AreRefused()
    {
        var data = File("jpeg2000", "cblk4-struct64.j2k");
        Should.Throw<ArgumentOutOfRangeException>(() => Jpeg2000RowReader.Open(data, -1));
        Should.Throw<InvalidDataException>(() => Jpeg2000RowReader.Open(new byte[] { 1, 2, 3 }));

        using var reader = Jpeg2000RowReader.Open(data);
        var row = reader.Width * reader.Components;
        Should.Throw<ArgumentException>(() => reader.ReadRows(new ushort[row - 1])).ParamName.ShouldBe("destination");
        Should.Throw<ArgumentException>(() => reader.ReadRows([]));
        Should.Throw<ArgumentException>(() => reader.ReadRowsRgba8(new byte[reader.Width * 4 - 1]));

        // Refusing a buffer is not a failure of the stream.
        reader.NextRow.ShouldBe(0);
        reader.ReadRows(new ushort[row]).ShouldBe(1);
    }

    [Fact]
    public void AnImageDecodeRgba8DoesNotTake_HasNoRgbaRows()
    {
        var data = File("jpeg2000-raw", "cmyk64-97.j2k");
        Jpeg2000Decoder.DecodeRgba8(data, 0).ShouldBeNull();

        using var reader = Jpeg2000RowReader.Open(data);
        reader.CanReadRgba8.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => reader.ReadRowsRgba8(new byte[reader.Width * 4]));
        reader.ReadRows(new ushort[reader.Width * reader.Components]).ShouldBe(1);
    }

    [Fact]
    public void ADisposedReader_Throws_AndDisposesTwice()
    {
        var reader = Jpeg2000RowReader.Open(File("jpeg2000", "cblk4-struct64.j2k"));
        reader.ReadRows(new ushort[reader.Width * reader.Components * 5]).ShouldBe(5);
        reader.Dispose();
        reader.Dispose();
        Should.Throw<ObjectDisposedException>(() => reader.ReadRows(new ushort[reader.Width * reader.Components]));
        Should.Throw<ObjectDisposedException>(() => reader.ReadRowsRgba8(new byte[reader.Width * 4]));
    }

    // ============================================================ what it costs, by count

    [Theory]
    [InlineData("jpeg2000", "cblk4-struct64.j2k")]
    [InlineData("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2")]
    [InlineData("jpeg2000-tiles", "tiles-gray37x23.j2k")]
    [InlineData("jpeg2000-tiles-lossy", "tiles97-among-53.j2k")]
    public void Open_DecodesNoCodeBlock_AndTheFirstRowsNotAll(string folder, string name)
    {
        using var reader = Jpeg2000RowReader.Open(File(folder, name));
        reader.BlocksDecoded.ShouldBe(0);

        var row = new ushort[reader.Width * reader.Components];
        reader.ReadRows(row).ShouldBe(1);
        var first = reader.BlocksDecoded;
        first.ShouldBeGreaterThan(0);

        while (reader.ReadRows(row) > 0)
        {
        }

        reader.BlocksDecoded.ShouldBeGreaterThan(first);
    }

    public static IEnumerable<TheoryDataRow<string, string>> TiledFixtureFiles() =>
        Jpeg2000FixtureFiles.In("jpeg2000-tiles", "jpeg2000-tiles-lossy")
            .Select(file => new TheoryDataRow<string, string>(file.Folder, file.Name));

    /// <summary>A whole decode decodes each code-block that has a pass once, so a reader that does as many did too.</summary>
    [Theory]
    [MemberData(nameof(TiledFixtureFiles))]
    public void ATiledImage_NoCodeBlockIsDecodedTwice(string folder, string name)
    {
        var data = File(folder, name);
        var levels = Jpeg2000Decoder.ReadInfo(data).DecompositionLevels;
        for (var reduce = 0; reduce <= levels; reduce++)
        {
            var stats = new Jpeg2000DecodeStats();
            Jpeg2000Decoder.DecodeWithStats(data, reduce, stats);

            using var reader = Jpeg2000RowReader.Open(data, reduce);
            var row = new ushort[reader.Width * reader.Components * 3];
            while (reader.ReadRows(row) > 0)
            {
            }

            reader.BlocksDecoded.ShouldBe(stats.Blocks, $"{name} reduce {reduce}");
        }
    }

    // ============================================================ what is held of a tiled image

    /// <summary>
    /// The arrays and the code-block bookkeeping the reader holds are those of one row of tiles, so 32 rows of tiles
    /// hold what 2 do, and nothing is held once a row of tiles has given its last row.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void WhatIsHeldOfATiledImage_DoesNotFollowTheRowsOfTiles(int components)
    {
        var few = Held(height: 32);
        var many = Held(height: 512);

        many.ShouldBe(few);
        few.Bytes.ShouldBeGreaterThan(0);
        few.Blocks.ShouldBeGreaterThan(0);

        (long Bytes, int Blocks) Held(int height)
        {
            using var reader = Jpeg2000RowReader.Open(Jpeg2000TileTests.Empty(64, height, 16, 16, components));
            var row = new ushort[reader.Width * components];
            (long Bytes, int Blocks) most = default;
            var rows = 0;
            while (reader.ReadRows(row) > 0)
            {
                most = (Math.Max(most.Bytes, reader.HeldBytes), Math.Max(most.Blocks, reader.HeldCodeBlocks));

                // At the end of a row of tiles only the pixels on their way to their columns are left.
                if (++rows % 16 == 0)
                {
                    reader.HeldCodeBlocks.ShouldBe(0, $"after row {rows}");
                    reader.HeldBytes.ShouldBeLessThan(16 * 8 * components * sizeof(ushort) + 1, $"after row {rows}");
                }
            }

            rows.ShouldBe(height);
            return most;
        }
    }

    [Fact]
    public void ATiledImageDecodeRefuses_IsRefusedByOpen()
    {
        // Over the ceiling a plane, a resolution over one precinct, and resolution levels over theirs.
        byte[][] images =
        [
            Jpeg2000TileTests.Empty(1 << 15, 1 << 14, 1 << 14, 1 << 14),
            Jpeg2000TileTests.Empty(40_000, 8, 20_000, 8),
            Jpeg2000TileTests.Empty(2_100, 1, 1, 1, components: 64, levels: 32),
        ];

        foreach (var data in images)
        {
            var expected = Should.Throw<Exception>(() => Jpeg2000Decoder.Decode(data)).GetType();
            Should.Throw<Exception>(() => Jpeg2000RowReader.Open(data)).GetType().ShouldBe(expected);
        }
    }

    /// <summary>
    /// The 2455 x 4076 Internet Archive scan in bands of 256 rows: under a quarter of what a whole decode allocates, and
    /// a call after the first next to nothing. The band is the caller's buffer and is allocated beforehand.
    /// </summary>
    [Fact]
    public void TheLargeScanInBands_AllocatesAFractionOfTheWholeDecode()
    {
        var data = File("jpeg2000-lossy", Jpeg2000FixtureFiles.LargeScan);
        var info = Jpeg2000Decoder.ReadInfo(data);
        var band = new ushort[info.Width * info.Components * 256];

        var whole = AllocationReadings.Least(() => Jpeg2000Decoder.Decode(data));
        var inBands = AllocationReadings.Least(() =>
        {
            using var all = Jpeg2000RowReader.Open(data);
            while (all.ReadRows(band) > 0)
            {
            }
        });
        inBands.ShouldBeLessThan(whole / 4, $"in bands {inBands:N0} bytes, whole {whole:N0}");

        using var reader = Jpeg2000RowReader.Open(data);
        reader.ReadRows(band).ShouldBe(256);
        var later = AllocationReadings.Least(() => reader.ReadRows(band));
        later.ShouldBeLessThan(1024);
        reader.NextRow.ShouldBe(256 * 4);
    }

    /// <summary>
    /// A very wide image one row high: everything the reader holds is bounded by the image, not by a fixed number of
    /// rows of its width. Every packet is empty, so every sample is the level shift's middle grey.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 3)]
    public void AVeryWideImageOneRowHigh_IsOpenedInProportionToItsSamples(int levels, int components)
    {
        const int width = 1 << 15;
        var data = EmptyOneRow(width, levels, components);
        var expected = Jpeg2000Decoder.Decode(data).Samples;

        // The strips and the rings are built with the first row, so that is in the measure.
        var read = new ushort[width * components];
        var allocated = AllocationReadings.Least(() =>
        {
            using var once = Jpeg2000RowReader.Open(data);
            once.ReadRows(read);
        });
        allocated.ShouldBeLessThan(28L * width * components);

        using var reader = Jpeg2000RowReader.Open(data);
        reader.ReadRows(read).ShouldBe(1);
        read.ShouldEqualSamples(expected);
    }

    /// <summary>A raw 5/3 codestream, 8-bit, one row high, code-blocks of 1024 x 4, with every packet empty.</summary>
    private static byte[] EmptyOneRow(int width, int levels, int components)
    {
        var data = new List<byte> { 0xFF, 0x4F };

        var siz = new List<byte>();
        Int16(siz, 0);
        foreach (var value in new[] { width, 1, 0, 0, width, 1, 0, 0 }) Int32(siz, value);
        Int16(siz, components);
        for (var c = 0; c < components; c++) siz.AddRange([7, 1, 1]);
        Segment(data, 0x51, siz);

        // LRCP, one layer, no component transform; the levels, code-blocks of 2^10 x 2^2, no style, the 5/3.
        Segment(data, 0x52, [0, 0, 0, 1, 0, (byte)levels, 8, 0, 0, 1]);

        // No quantization, two guard bits, and an exponent for every subband.
        var qcd = new List<byte> { 0x40 };
        for (var b = 0; b < 3 * levels + 1; b++) qcd.Add(8 << 3);
        Segment(data, 0x5C, qcd);

        // One tile-part: its header, SOD and a zero bit (an empty packet) for each resolution of each component.
        var packets = (levels + 1) * components;
        var sot = new List<byte>();
        Int16(sot, 0);
        Int32(sot, 14 + packets);
        sot.AddRange([0, 1]);
        Segment(data, 0x90, sot);
        data.AddRange([0xFF, 0x93]);
        data.AddRange(new byte[packets]);
        data.AddRange([0xFF, 0xD9]);
        return [.. data];

        static void Int16(List<byte> to, int value) => to.AddRange([(byte)(value >> 8), (byte)value]);

        static void Int32(List<byte> to, int value)
        {
            Int16(to, value >> 16);
            Int16(to, value);
        }

        static void Segment(List<byte> to, byte marker, List<byte> body)
        {
            to.AddRange([0xFF, marker]);
            Int16(to, body.Count + 2);
            to.AddRange(body);
        }
    }

    // ============================================================ what Decode refuses

    /// <summary>
    /// What the whole decode gives, as samples and as RGBA (empty when it takes no RGBA), or the type of what it throws.
    /// </summary>
    private static (ushort[]? Samples, byte[]? Rgba, Type? Refused) Whole(byte[] data)
    {
        try
        {
            return (Jpeg2000Decoder.Decode(data).Samples, Jpeg2000Decoder.DecodeRgba8(data, 0)?.Rgba ?? [], null);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            return (null, null, e.GetType());
        }
    }

    /// <summary>The reader against <see cref="Whole"/>. Whatever is refused is refused by Open.</summary>
    private static void ShouldBehaveAsDecode(byte[] data, string what)
    {
        var (samples, rgba, refused) = Whole(data);
        Jpeg2000RowReader reader;
        try
        {
            reader = Jpeg2000RowReader.Open(data);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            e.GetType().ShouldBe(refused, $"{what}: Open refused with {e.Message}");
            return;
        }

        using (reader)
        {
            refused.ShouldBeNull($"{what}: Decode refuses this and Open did not");
            var read = new ushort[reader.Width * reader.Components * reader.Height];
            if (read.Length > 0) reader.ReadRows(read).ShouldBe(reader.Height, what);
            read.ShouldEqualSamples(samples!, what);

            reader.CanReadRgba8.ShouldBe(rgba!.Length > 0 || read.Length == 0, what);
            if (rgba.Length == 0) return;

            using var again = Jpeg2000RowReader.Open(data);
            var pixels = new byte[again.Width * 4 * again.Height];
            again.ReadRowsRgba8(pixels).ShouldBe(again.Height, what);
            pixels.ShouldEqualSamples(rgba, what);
        }
    }

    [Theory]
    [InlineData("jpeg2000", "dwt5-struct64.j2k")]
    [InlineData("jpeg2000", "cblk4-struct64.j2k")]
    [InlineData("jpeg2000", "odd37x23.j2k")]
    [InlineData("jpeg2000", "flat64.j2k")]
    [InlineData("jpeg2000-tiles", "tiles-rgb37x23.j2k")]
    [InlineData("jpeg2000-tiles", "tiles-interleaved.j2k")]
    [InlineData("jpeg2000-tiles", "tiles-origin33x21.j2k")]
    [InlineData("jpeg2000-tiles-lossy", "tiles97-among-53.j2k")]
    public void SingleByteMutations_BehaveAsDecode(string folder, string name)
    {
        var original = File(folder, name);
        for (var offset = 0; offset < original.Length; offset += 7)
        {
            foreach (var xor in new byte[] { 0x01, 0x80, 0xFF })
            {
                var mutated = (byte[])original.Clone();
                mutated[offset] ^= xor;
                ShouldBehaveAsDecode(mutated, $"{name} byte {offset} xor {xor:X2}");
            }
        }
    }

    [Theory]
    [InlineData("jpeg2000", "cblk4-struct64.j2k")]
    [InlineData("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2")]
    [InlineData("jpeg2000-tiles", "tiles-layers-tpl.j2k")]
    [InlineData("jpeg2000-tiles", "tiles-jp2-rgb.jp2")]
    [InlineData("jpeg2000-tiles-lossy", "tiles97-rgb37x23.j2k")]
    public void TruncatedStreams_BehaveAsDecode(string folder, string name)
    {
        var data = File(folder, name);
        for (var tenth = 0; tenth <= 9; tenth++)
            ShouldBehaveAsDecode(data[..(data.Length * tenth / 10)], $"{name} cut at {tenth * 10}%");
    }

    [Theory]
    [InlineData(65536u, 65536u)]
    [InlineData(46341u, 46341u)]
    [InlineData(1u, 2147483647u)]
    [InlineData(2147483647u, 1u)]
    [InlineData(0x80000000u, 64u)]
    [InlineData(64u, 0x80000000u)]
    [InlineData(0xFFFFFFFFu, 0xFFFFFFFFu)]
    public void AHeaderBomb_IsRefusedByOpen_HavingAllocatedLittle(uint width, uint height)
    {
        var hostile = Jpeg2000ResourceLimitTests.WithDeclaredSize("dwt5-struct64", width, height);
        var expected = Should.Throw<Exception>(() => Jpeg2000Decoder.Decode(hostile)).GetType();

        var allocated = AllocationReadings.Least(() =>
            Should.Throw<Exception>(() => Jpeg2000RowReader.Open(hostile)).GetType().ShouldBe(expected));

        allocated.ShouldBeLessThan(1 << 20);
    }
}
