using System.Buffers.Binary;
using ImageMagick;
using SharpAstro.Png;
using SharpAstro.Tiff;
using Shouldly;
using static SharpAstro.Codecs.Tests.PngRowBuilder;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="TiffWriter.AddPngPageAsync"/> writes a PNG as strips of 64 rows that <see cref="PngDeflateSource"/>
/// reads one row at a time (Codecs #145). A strip's first row is unfiltered against the last row of the strip
/// before, so the heights here sit on both sides of a strip boundary and the filters use the row above.
/// </summary>
public sealed class TiffPngPageTests
{
    private const int Width = 13;
    private const int RowsPerStrip = 64;

    public static TheoryData<int, int, int> ColourTypesFiltersAndHeights()
    {
        var data = new TheoryData<int, int, int>();
        foreach (var colorType in new[] { 0, 2, 6 })
        foreach (var filter in new[] { 0, 1, 2, 3, 4, ChangingFilter })
        foreach (var height in new[] { 1, 63, 64, 65, 150 })
            data.Add(colorType, filter, height);
        return data;
    }

    /// <summary>In place of a filter type: the filter changes on every row.</summary>
    private const int ChangingFilter = 5;

    [Theory]
    [MemberData(nameof(ColourTypesFiltersAndHeights))]
    public async Task EveryFilterAndHeight_DecodesToThePngsPixels_InStripsOf64Rows(int colorType, int filter, int height)
    {
        var (png, samples) = Sample(colorType, height, filter);

        var tiff = await WriteAsync(w => w.AddPngPageAsync(png));

        var page = TiffReader.Read(tiff).Pages.ShouldHaveSingleItem();
        page.Width.ShouldBe(Width);
        page.Height.ShouldBe(height);
        page.SamplesPerPixel.ShouldBe(Channels(colorType));
        page.RowsPerStrip.ShouldBe(RowsPerStrip);
        page.Pixels.ShouldEqualSamples(samples);
        page.Pixels.ShouldEqualSamples(PngReader.Decode(png).Pixels);

        var layout = TiffReader.ReadLayout(tiff);
        layout.SegmentCount.ShouldBe((height + RowsPerStrip - 1) / RowsPerStrip);
        layout.RowsPerStrip.ShouldBe(Math.Min(RowsPerStrip, height));
    }

    [Theory]
    [InlineData(0, "R")] // grey: ImageMagick's red channel is the grey one
    [InlineData(2, "RGB")]
    [InlineData(6, "RGBA")]
    public async Task LibTiffReadsThePage(int colorType, string mapping)
    {
        var (png, samples) = Sample(colorType, 150, ChangingFilter);

        var tiff = await WriteAsync(w => w.AddPngPageAsync(png));

        using var oracle = new MagickImage(tiff);
        oracle.Width.ShouldBe((uint)Width);
        oracle.Height.ShouldBe(150u);
        using var pixels = oracle.GetPixels();
        pixels.ToByteArray(mapping).ShouldEqualSamples(samples);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    public async Task AZlibStreamSplitOverManyIdats_DecodesTheSame(int idatBytes)
    {
        var (png, samples) = Sample(2, 150, 4, idatBytes);

        var tiff = await WriteAsync(w => w.AddPngPageAsync(png));

        TiffReader.Read(tiff).Pages[0].Pixels.ShouldEqualSamples(samples);
    }

    [Fact]
    public async Task APngThatOnlyLacksIend_IsStillRead()
    {
        var (png, samples) = Sample(2, 150, ChangingFilter);

        var tiff = await WriteAsync(w => w.AddPngPageAsync(png.AsMemory(0, png.Length - 12)));

        TiffReader.Read(tiff).Pages[0].Pixels.ShouldEqualSamples(samples);
    }

    [Fact]
    public async Task CreateWithoutRowsPerStrip_IsOneCompressedSegment_ThatLandsInOneStrip()
    {
        var (png, samples) = Sample(6, 150, ChangingFilter);
        using var source = PngDeflateSource.Create(png);

        source.SegmentCount.ShouldBe(1);
        source.IsPreCompressed.ShouldBeTrue();
        var first = await source.GetSegmentAsync(0, TestContext.Current.CancellationToken);
        var again = await source.GetSegmentAsync(0, TestContext.Current.CancellationToken);
        again.Span.SequenceEqual(first.Span).ShouldBeTrue();

        var tiff = await WriteAsync(w => w.AddPageAsync(source, new TiffPageOptions
        {
            SamplesPerPixel = 4,
            ExtraSamples = TiffExtraSamples.UnassociatedAlpha,
            Software = "caller",
        }));

        TiffReader.ReadLayout(tiff).SegmentCount.ShouldBe(1);
        TiffReader.Read(tiff).Pages[0].Pixels.ShouldEqualSamples(samples);
        using var oracle = new MagickImage(tiff);
        oracle.GetAttribute("tiff:software").ShouldBe("caller");
    }

    [Fact]
    public void AnInterlacedPng_IsRefusedByName_ByBothOverloads()
    {
        var png = PngFile(Width, 8, 2, 8, new byte[(Width * 3 + 1) * 8], interlace: 1);

        Should.Throw<NotSupportedException>(() => PngDeflateSource.Create(png)).Message.ShouldContain("interlaced");
        Should.Throw<NotSupportedException>(() => PngDeflateSource.Create(png, RowsPerStrip)).Message.ShouldContain("interlaced");
    }

    [Fact]
    public void AHeaderThatMakesNoSense_IsRefused()
    {
        var raw = new byte[(Width * 3 + 1) * 8];

        Should.Throw<InvalidDataException>(() => PngDeflateSource.Create(PngFile(Width, 8, 2, 8, raw, interlace: 2)));
        Should.Throw<InvalidDataException>(() => PngDeflateSource.Create(PngFile(0, 8, 2, 8, raw)));
        Should.Throw<InvalidDataException>(() => PngDeflateSource.Create(PngFile(Width, -8, 2, 8, raw)));
        Should.Throw<ArgumentOutOfRangeException>(() => PngDeflateSource.Create(PngFile(Width, 8, 2, 8, raw), 0));
    }

    [Fact]
    public void ARowOrStripTooLongForAnArray_IsRefusedByName()
    {
        Should.Throw<NotSupportedException>(() => PngDeflateSource.Create(PngFile(int.MaxValue, 1, 6, 8, [0])))
            .Message.ShouldContain("row");

        // 40 MB a row and 64 rows of it, with enough IDAT bytes that the size is not refused as data ending early.
        using var file = new MemoryStream();
        file.Write(PngFile(10_000_000, 64, 6, 8, []).AsSpan(0, 33));
        WriteChunk(file, "IDAT"u8, new byte[3 << 20]);
        var png = file.ToArray();

        Should.Throw<NotSupportedException>(() => PngDeflateSource.Create(png, RowsPerStrip)).Message.ShouldContain("strip");
        using var whole = PngDeflateSource.Create(png); // the one segment needs no strip buffer
    }

    [Theory]
    [InlineData(Damage.RowsMissing)]
    [InlineData(Damage.CutInsideAnIdat)]
    [InlineData(Damage.LastIdatMissing)]
    [InlineData(Damage.NoIdat)]
    [InlineData(Damage.BytesPastTheLastRow)]
    public async Task ADamagedPng_Throws_AndLeavesThePagesBeforeAndAfter(Damage damage)
    {
        var (good, samples) = Sample(2, 150, ChangingFilter);
        var damaged = Damaged(damage);

        var tiff = await WriteAsync(async writer =>
        {
            await writer.AddPngPageAsync(good);
            await Should.ThrowAsync<InvalidDataException>(() => writer.AddPngPageAsync(damaged));
            await writer.AddPngPageAsync(good);
        });

        var pages = TiffReader.Read(tiff).Pages;
        pages.Count.ShouldBe(2);
        foreach (var page in pages)
            page.Pixels.ShouldEqualSamples(samples);
    }

    public enum Damage
    {
        RowsMissing,
        CutInsideAnIdat,
        LastIdatMissing,
        NoIdat,
        BytesPastTheLastRow,
    }

    private static byte[] Damaged(Damage damage)
    {
        const int height = 150;
        var samples = Samples(2, height);
        var raw = Filtered(samples, Width * 3, height, 3, 4);
        var png = PngFile(Width, height, 2, 8, raw, idatBytes: 1000);
        return damage switch
        {
            // A whole zlib stream, twenty rows short of the header.
            Damage.RowsMissing => PngFile(Width, height, 2, 8, raw[..^(20 * (Width * 3 + 1))]),
            Damage.CutInsideAnIdat => png[..(png.Length / 2)],
            Damage.LastIdatMissing => WithoutLastIdat(png),
            Damage.NoIdat => [.. png.AsSpan(0, 33), .. png.AsSpan(png.Length - 12)],
            Damage.BytesPastTheLastRow => PngFile(Width, height, 2, 8, [.. raw, 0]),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
    }

    private static byte[] WithoutLastIdat(byte[] png)
    {
        var last = (Start: 0, Length: 0);
        var idats = 0;
        for (var at = 8; at < png.Length;)
        {
            var length = 12 + (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            if (png.AsSpan(at + 4, 4).SequenceEqual("IDAT"u8))
            {
                last = (at, length);
                idats++;
            }

            at += length;
        }

        idats.ShouldBeGreaterThan(1);
        return [.. png.AsSpan(0, last.Start), .. png.AsSpan(last.Start + last.Length)];
    }

    [Fact]
    public async Task ATinyPngDeclaringAHugeHeight_IsRefused_BeforeAnythingIsSizedFromIt()
    {
        var png = PngFile(1, 2_000_000_000, 0, 8, new byte[2]);
        png.Length.ShouldBeLessThan(100);

        using var writer = new MemoryStream();
        await using var tiff = TiffWriter.Create(writer);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var refused = tiff.AddPngPageAsync(png, ct: TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Should.ThrowAsync<InvalidDataException>(() => refused);
        allocated.ShouldBeLessThan(1 << 20);
    }

    [Fact]
    public async Task StripsAskedForOutOfOrder_AreTheSameStrips()
    {
        var (png, samples) = Sample(2, 150, 4);
        using var source = PngDeflateSource.Create(png, RowsPerStrip);
        source.SegmentCount.ShouldBe(3);
        source.IsPreCompressed.ShouldBeFalse();

        foreach (var index in new[] { 2, 0, 1, 1, 2, 0 })
        {
            var strip = await source.GetSegmentAsync(index, TestContext.Current.CancellationToken);
            strip.ToArray().ShouldEqualSamples(StripOf(samples, 3, 150, index), $"strip {index}");
        }

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await source.GetSegmentAsync(3));
    }

    [Fact]
    public async Task OneSourceAddedToTwoPages_GivesTheSamePageTwice()
    {
        var (png, samples) = Sample(2, 150, ChangingFilter);
        using var source = PngDeflateSource.Create(png, RowsPerStrip);
        var options = new TiffPageOptions { RowsPerStrip = RowsPerStrip };

        var tiff = await WriteAsync(async writer =>
        {
            await writer.AddPageAsync(source, options);
            await writer.AddPageAsync(source, options);
        });

        var pages = TiffReader.Read(tiff).Pages;
        pages.Count.ShouldBe(2);
        foreach (var page in pages)
            page.Pixels.ShouldEqualSamples(samples);
    }

    [Fact]
    public async Task ASourceUsedAgainAfterItThrew_StartsAgainFromTheTop()
    {
        const int height = 150;
        var samples = Samples(2, height);
        var raw = Filtered(samples, Width * 3, height, 3, 4);
        using var source = PngDeflateSource.Create(PngFile(Width, height, 2, 8, raw[..^(Width * 3 + 1)]), RowsPerStrip);
        var ct = TestContext.Current.CancellationToken;

        await source.GetSegmentAsync(1, ct);
        await Should.ThrowAsync<InvalidDataException>(async () => await source.GetSegmentAsync(2, ct));

        (await source.GetSegmentAsync(1, ct)).ToArray().ShouldEqualSamples(StripOf(samples, 3, height, 1));
        await Should.ThrowAsync<InvalidDataException>(async () => await source.GetSegmentAsync(2, ct));
        (await source.GetSegmentAsync(0, ct)).ToArray().ShouldEqualSamples(StripOf(samples, 3, height, 0));
    }

    [Fact]
    public async Task ACancelledToken_IsHonoured()
    {
        var (png, _) = Sample(2, 150, 4);
        using var source = PngDeflateSource.Create(png, RowsPerStrip);

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await source.GetSegmentAsync(0, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void ReadingTheStrips_AllocatesTheSame_WhateverTheHeight()
    {
        var low = ReadingAllStrips(Sample(6, 256, 4).Png);
        var high = ReadingAllStrips(Sample(6, 2048, 4).Png);

        Math.Abs(high - low).ShouldBeLessThan(4096, $"256 rows allocate {low:N0} bytes, 2048 rows {high:N0}");
    }

    private static long ReadingAllStrips(byte[] png) => AllocationReadings.Least(() =>
    {
        using var source = PngDeflateSource.Create(png, RowsPerStrip);
        for (var i = 0; i < source.SegmentCount; i++)
        {
            var strip = source.GetSegmentAsync(i);
            if (!strip.IsCompletedSuccessfully)
                throw new InvalidOperationException("The source reads synchronously");
        }
    });

    private static int Channels(int colorType) => colorType switch { 0 => 1, 2 => 3, _ => 4 };

    /// <summary>Noise, so that every filter has something to undo and the zlib stream is long.</summary>
    private static byte[] Samples(int colorType, int height)
    {
        var samples = new byte[Width * height * Channels(colorType)];
        new Random(colorType * 1000 + height).NextBytes(samples);
        return samples;
    }

    private static (byte[] Png, byte[] Samples) Sample(int colorType, int height, int filter, int idatBytes = int.MaxValue)
    {
        var bpp = Channels(colorType);
        var samples = Samples(colorType, height);
        var raw = Filtered(samples, Width * bpp, height, bpp,
            y => (byte)(filter == ChangingFilter ? (y + 1) % 5 : filter));
        return (PngFile(Width, height, colorType, 8, raw, idatBytes), samples);
    }

    private static byte[] StripOf(byte[] samples, int channels, int height, int index)
    {
        var rowBytes = Width * channels;
        var rows = Math.Min(RowsPerStrip, height - index * RowsPerStrip);
        return samples.AsSpan(index * RowsPerStrip * rowBytes, rows * rowBytes).ToArray();
    }

    private static async Task<byte[]> WriteAsync(Func<TiffWriter, Task> add)
    {
        using var stream = new MemoryStream();
        await using (var writer = TiffWriter.Create(stream))
            await add(writer);
        return stream.ToArray();
    }
}
