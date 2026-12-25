using SharpAstro.Jpeg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <c>JpegRowReader</c> hands out an image a few rows at a time, and its contract is that the rows are
/// <c>Decode</c>'s (its columns, for a range), however they are cut, and that a row handed out is never decoded again.
/// The expected side is always <c>Decode</c> itself.
///
/// <list type="number">
/// <item><b>Exact rows</b>: the layouts, kinds and scales of <see cref="JpegRegionDecodeTests"/>, in even and uneven
/// batches, full width and column ranges, plus CMYK and RGB-marked streams.</item>
/// <item><b>Damage</b>: every salvage case of the strip and region tests, compared with what <c>Decode</c> gives: the
/// same pixels, or the same message.</item>
/// <item><b>Cost</b>: by count (units, strip bytes, whole planes, allocation), never by clock.</item>
/// </list>
/// </summary>
public sealed class JpegRowReaderTests
{
    private static readonly JpegScale[] Scales = [JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth];

    private static readonly (int W, int H)[] Sizes = [(37, 23), (67, 70), (130, 7), (7, 130), (1, 1)];

    /// <summary>Rows per call, used in turn: one row, a few, uneven ones, and more than any image has.</summary>
    private static readonly int[][] Batches = [[1], [3], [8], [1, 5, 2, 17, 4], [int.MaxValue]];

    // ------------------------------------------------------------ reading

    private sealed record Read(byte[] Pixels, int Width, int Height, JpegDecodeStats Stats);

    /// <summary>Reads a whole image through the reader, each call with a buffer of the next batch's rows.</summary>
    private static Read ReadAll(JpegRowReader reader, int[] batches)
    {
        var stride = reader.Width * 4;
        var pixels = new byte[stride * reader.Height];
        var calls = 0;
        while (true)
        {
            var rows = Math.Min(batches[calls % batches.Length], reader.Height);
            var before = reader.NextRow;

            // Three spare bytes, which no call may write: a buffer need not be a whole number of rows.
            var buffer = new byte[rows * stride + 3];
            Array.Fill(buffer, (byte)0xAB);
            var got = reader.ReadRows(buffer);

            got.ShouldBe(Math.Min(rows, reader.Height - before));
            reader.NextRow.ShouldBe(before + got);
            buffer.AsSpan(got * stride).IndexOfAnyExcept((byte)0xAB).ShouldBe(-1, "wrote past its rows");
            if (got == 0)
                break;

            buffer.AsSpan(0, got * stride).CopyTo(pixels.AsSpan(before * stride));
            (++calls).ShouldBeLessThan(100_000, "the reader never ended");
        }

        reader.NextRow.ShouldBe(reader.Height);
        reader.ReadRows([]).ShouldBe(0, "at the end any buffer gives 0");
        return new Read(pixels, reader.Width, reader.Height, reader.Stats);
    }

    private static Read ReadAll(byte[] jpeg, JpegScale scale, (int X, int Width)? columns, int[] batches)
    {
        using var reader = columns is { } c
            ? JpegRowReader.Open(jpeg, c.X, c.Width, scale)
            : JpegRowReader.Open(jpeg, scale);
        return ReadAll(reader, batches);
    }

    private static byte[] Columns(JpegImage full, (int X, int Width)? columns)
    {
        if (columns is not { } c)
            return full.Pixels;

        var crop = new byte[c.Width * full.Height * 4];
        for (var row = 0; row < full.Height; row++)
            full.Pixels.AsSpan((row * full.Width + c.X) * 4, c.Width * 4).CopyTo(crop.AsSpan(row * c.Width * 4));
        return crop;
    }

    private static (int X, int Width)?[] Ranges(int width) =>
    [
        null,
        (0, width),
        (width / 3, Math.Max(1, width / 2)),
        (0, 1),
        (width - 1, 1),
        (width > 2 ? 1 : 0, width > 2 ? width - 2 : width),
    ];

    private static void ShouldReadAsDecode(byte[] jpeg, string label)
    {
        foreach (var scale in Scales)
        {
            var full = JpegDecoder.Decode(jpeg, scale);
            foreach (var columns in Ranges(full.Width))
            {
                var expected = Columns(full, columns);
                foreach (var batches in Batches)
                {
                    var read = ReadAll(jpeg, scale, columns, batches);
                    var what = $"{label} @{scale} columns {columns} batches {string.Join('/', batches)}";
                    read.Height.ShouldBe(full.Height, what);
                    read.Width.ShouldBe(columns?.Width ?? full.Width, what);
                    read.Pixels.ShouldEqualSamples(expected, what);
                    read.Stats.Restarted.ShouldBeFalse(what);
                }
            }
        }
    }

    // ============================================================ 1. exact rows

    [Theory]
    [MemberData(nameof(JpegRegionDecodeTests.Matrix), MemberType = typeof(JpegRegionDecodeTests))]
    public void Rows_AreThoseOfDecode(string layoutName, object kindObject)
    {
        var kind = (JpegRegionDecodeTests.Kind)kindObject;
        if (kind == JpegRegionDecodeTests.Kind.WholePlanes)
            return; // forced through a diagnostic the reader does not have; see the scan-per-component cases

        var sampling = JpegRegionDecodeTests.LayoutOf(layoutName);
        foreach (var (w, h) in Sizes)
            ShouldReadAsDecode(JpegRegionDecodeTests.Build(w, h, sampling, kind), $"{layoutName} {kind} {w}x{h}");
    }

    [Fact]
    public void CmykAndRgbMarked_RowsAreThoseOfDecode()
    {
        var cmyk = JpegDecoderOracleTests.EncodeJpeg(JpegStripDecodeTests.Pattern(37, 23), 37, 23, 88, null, false, false, cmyk: true);
        ShouldReadAsDecode(cmyk, "cmyk");
        ShouldReadAsDecode(RgbMarked(37, 23), "rgb ids");
    }

    /// <summary>Component ids 'R', 'G', 'B', patched into the SOF and the SOS.</summary>
    private static byte[] RgbMarked(int w, int h)
    {
        var jpeg = JpegRegionDecodeTests.Build(w, h, "1x1,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var pos = 2;
        ReadOnlySpan<byte> ids = "RGB"u8;
        while (jpeg[pos + 1] != 0xDA)
        {
            if (jpeg[pos + 1] is 0xC0)
                for (var i = 0; i < 3; i++)
                    jpeg[pos + 10 + 3 * i] = ids[i];
            pos += 2 + ((jpeg[pos + 2] << 8) | jpeg[pos + 3]);
        }

        for (var i = 0; i < 3; i++)
            jpeg[pos + 5 + 2 * i] = ids[i];
        return jpeg;
    }

    // ------------------------------------------------------------ the arguments and the lifetime

    [Fact]
    public void BadColumnsAndShortBuffers_AreRefused()
    {
        var jpeg = JpegRegionDecodeTests.Build(67, 45, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        foreach (var (x, width) in new[] { (-1, 1), (0, 0), (0, -1), (0, 68), (67, 1), (1, 67), (int.MaxValue, 1), (1, int.MaxValue) })
            Should.Throw<ArgumentException>(() => JpegRowReader.Open(jpeg, x, width), $"{x},{width}");

        // The range is in output pixels at the scale.
        Should.Throw<ArgumentException>(() => JpegRowReader.Open(jpeg, 60, 7, JpegScale.Eighth));
        Should.Throw<ArgumentOutOfRangeException>(() => JpegRowReader.Open(jpeg, (JpegScale)3));
        Should.Throw<ArgumentOutOfRangeException>(() => JpegRowReader.Open(jpeg, 0, 1, (JpegScale)3));
        Should.Throw<InvalidDataException>(() => JpegRowReader.Open(new byte[] { 1, 2, 3 }));

        using var reader = JpegRowReader.Open(jpeg, 60, 7);
        (reader.Width, reader.Height, reader.NextRow).ShouldBe((7, 45, 0));
        Should.Throw<ArgumentException>(() => reader.ReadRows(new byte[27])).ParamName.ShouldBe("rgbaDestination");
        Should.Throw<ArgumentException>(() => reader.ReadRows([]));

        // Refusing a buffer is not a failure of the stream.
        reader.ReadRows(new byte[28]).ShouldBe(1);
    }

    [Fact]
    public void ADisposedReader_Throws_AndDisposesTwice()
    {
        var jpeg = JpegRegionDecodeTests.Build(37, 23, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive);
        var reader = JpegRowReader.Open(jpeg);
        reader.ReadRows(new byte[37 * 4 * 5]).ShouldBe(5);
        reader.Dispose();
        reader.Dispose();
        Should.Throw<ObjectDisposedException>(() => reader.ReadRows(new byte[37 * 4]));
    }

    [Theory]
    [InlineData(JpegRegionDecodeTests.Kind.Baseline)]
    [InlineData(JpegRegionDecodeTests.Kind.RestartRow)]
    [InlineData(JpegRegionDecodeTests.Kind.Progressive)]
    public void Open_DecodesNothing(object kindObject)
    {
        var jpeg = JpegRegionDecodeTests.Build(130, 130, "2x2,1x1,1x1", (JpegRegionDecodeTests.Kind)kindObject);
        var twice = ScanTwice(JpegRegionDecodeTests.Build(130, 130, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline));
        foreach (var stream in new[] { jpeg, twice })
        {
            using var reader = JpegRowReader.Open(stream);
            reader.Stats.TransformedUnits.ShouldBe(0);
            reader.Stats.PeakPlaneBytes.ShouldBe(0, "no sample memory until rows are asked for");
        }
    }

    // ============================================================ 2. damage

    private readonly record struct Outcome(byte[]? Pixels, string? Error);

    private static Outcome Decoded(byte[] jpeg, JpegScale scale)
    {
        try
        {
            return new Outcome(JpegDecoder.Decode(jpeg, scale).Pixels, null);
        }
        catch (InvalidDataException e)
        {
            return new Outcome(null, e.Message);
        }
    }

    /// <summary>
    /// The reader against <c>Decode</c> at every scale, full width and a column range, in small and uneven batches: the
    /// same pixels, or the same message from Open or from a call. An error is thrown again by every later call.
    /// Returns how many reads gave pixels.
    /// </summary>
    private static int ShouldBehaveAsDecode(byte[] jpeg, string label)
    {
        var read = 0;
        foreach (var scale in Scales)
        {
            var expected = Decoded(jpeg, scale);

            var width = 0;
            try
            {
                width = JpegDecoder.ReadInfo(jpeg).ScaledSize(scale).Width;
            }
            catch (InvalidDataException)
            {
                // The headers are damaged: Open refuses, below.
            }

            (int X, int Width)?[] ranges = width == 0 ? [null] : [null, (width / 3, Math.Max(1, width / 2))];
            foreach (var columns in ranges)
            {
                foreach (var batches in new int[][] { [1], [1, 5, 2, 17] })
                {
                    var what = $"{label} @{scale} columns {columns} batches {string.Join('/', batches)}";
                    if (expected.Error is null)
                    {
                        var image = JpegDecoder.Decode(jpeg, scale);
                        var actual = ReadAll(jpeg, scale, columns, batches);
                        actual.Pixels.ShouldEqualSamples(Columns(image, columns), what);
                        actual.Stats.Restarted.ShouldBeFalse(what);
                        read++;
                    }
                    else
                    {
                        ReadError(jpeg, scale, columns, batches, what).ShouldBe(expected.Error, what);
                    }
                }
            }
        }

        return read;
    }

    private static string ReadError(byte[] jpeg, JpegScale scale, (int X, int Width)? columns, int[] batches, string label)
    {
        JpegRowReader reader;
        try
        {
            reader = columns is { } c ? JpegRowReader.Open(jpeg, c.X, c.Width, scale) : JpegRowReader.Open(jpeg, scale);
        }
        catch (InvalidDataException e)
        {
            return e.Message;
        }

        using (reader)
        {
            var buffer = new byte[reader.Width * 4 * 17];
            var calls = 0;
            InvalidDataException? error = null;
            while (error is null)
            {
                try
                {
                    var rows = batches[calls++ % batches.Length];
                    reader.ReadRows(buffer.AsSpan(0, rows * reader.Width * 4))
                        .ShouldBeGreaterThan(0, $"{label}: every row was read and nothing was thrown");
                }
                catch (InvalidDataException e)
                {
                    error = e;
                }
            }

            Should.Throw<InvalidDataException>(() => reader.ReadRows(buffer), label).Message.ShouldBe(error.Message);
            return error.Message;
        }
    }

    [Fact]
    public void TruncatedStreams_BehaveAsDecode()
    {
        var sources = new Dictionary<string, byte[]>
        {
            ["baseline 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline),
            ["baseline 4:4:4"] = JpegRegionDecodeTests.Build(61, 47, "1x1,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline),
            ["restart 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.RestartRow),
            ["baseline grey"] = JpegRegionDecodeTests.Build(61, 47, null, JpegRegionDecodeTests.Kind.Baseline),
            ["progressive 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive),
            ["hand-built restart 4:2:0"] = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, [(2, 2), (1, 1), (1, 1)], restartInterval: 3),
        };

        foreach (var (name, jpeg) in sources)
        {
            var read = 0;
            for (var tenth = 1; tenth <= 9; tenth++)
                read += ShouldBehaveAsDecode(jpeg[..(jpeg.Length * tenth / 10)], $"{name} cut at {tenth * 10}%");
            read.ShouldBeGreaterThan(0, name);
            ShouldBehaveAsDecode(jpeg[..(JpegStripDecodeTests.FirstSos(jpeg) + 3)], $"{name} cut inside SOS");
        }
    }

    [Fact]
    public void RestartMarkersMissingWrongOrOutOfOrder_BehaveAsDecode()
    {
        // EOI or an unknown marker where an RSTn should be, or no marker (the interval runs out), and two swapped.
        foreach (var layout in new (int H, int V)[][] { [(1, 1), (1, 1), (1, 1)], [(2, 2), (1, 1), (1, 1)], [(2, 1), (1, 1), (1, 1)], [(1, 1)] })
        {
            var pristine = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, layout, restartInterval: 3);
            var rsts = JpegStripDecodeTests.RstOffsets(pristine);
            rsts.Count.ShouldBeGreaterThan(3);
            ShouldBehaveAsDecode(pristine, "pristine").ShouldBeGreaterThan(0);

            foreach (var which in new[] { 0, 1, rsts.Count / 2, rsts.Count - 1 })
            {
                var at = rsts[which];
                var eoi = (byte[])pristine.Clone();
                eoi[at + 1] = 0xD9;
                var unknown = (byte[])pristine.Clone();
                unknown[at + 1] = 0x01;
                var missing = JpegStripDecodeTests.Concat(pristine[..at], pristine[(at + 2)..]);

                foreach (var (kind, jpeg) in new[] { ("EOI", eoi), ("unknown marker", unknown), ("missing", missing) })
                    ShouldBehaveAsDecode(jpeg, $"RST #{which} -> {kind}").ShouldBeGreaterThan(0);
            }

            var swapped = (byte[])pristine.Clone();
            (swapped[rsts[1] + 1], swapped[rsts[2] + 1]) = (swapped[rsts[2] + 1], swapped[rsts[1] + 1]);
            ShouldBehaveAsDecode(swapped, "markers swapped").ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public void NoScanAndAProgressiveStreamThatNeverFinishes_BehaveAsDecode()
    {
        foreach (var kind in new[] { JpegRegionDecodeTests.Kind.Baseline, JpegRegionDecodeTests.Kind.Progressive })
        {
            var jpeg = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", kind);
            var sos = JpegStripDecodeTests.FirstSos(jpeg);
            ShouldBehaveAsDecode(JpegStripDecodeTests.Concat(jpeg[..sos], [0xFF, 0xD9]), $"{kind}, no scan").ShouldBeGreaterThan(0);
            ShouldBehaveAsDecode(JpegStripDecodeTests.Concat(jpeg[..^2], [0xFF, 0x02]), $"{kind}, bad marker at the end").ShouldBeGreaterThan(0);
        }

        var progressive = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive);
        var second = JpegStripDecodeTests.FirstSos(progressive) + 4;
        while (progressive[second] != 0xFF || progressive[second + 1] != 0xDA)
            second++;
        ShouldBehaveAsDecode(JpegStripDecodeTests.Concat(progressive[..second], [0xFF, 0x02]), "progressive, never finishes")
            .ShouldBeGreaterThan(0);
    }

    [Fact]
    public void AScanPerComponent_BehavesAsDecode_WithWholePlanes()
    {
        foreach (var layout in new (int H, int V)[][] { [(1, 1), (1, 1), (1, 1)], [(2, 2), (1, 1), (1, 1)], [(1, 2), (1, 1), (1, 1)] })
        {
            foreach (var interval in new[] { 0, 4 })
            {
                var separate = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, layout, separateScans: true, restartInterval: interval);
                ShouldBehaveAsDecode(separate, $"separate scans DRI {interval}").ShouldBeGreaterThan(0);
                ReadAll(separate, JpegScale.Full, null, [1]).Stats.WholePlanes.ShouldBeTrue();
            }
        }
    }

    /// <summary>The same stream with its scan twice.</summary>
    private static byte[] ScanTwice(byte[] jpeg)
    {
        var sos = JpegStripDecodeTests.FirstSos(jpeg);
        var scan = jpeg[sos..^2];
        return JpegStripDecodeTests.Concat(jpeg[..sos], scan, scan, [0xFF, 0xD9]);
    }

    /// <summary>A further scan or a changed colour marker: whole planes from the start, and no restart.</summary>
    private static void ShouldUseWholePlanes(byte[] jpeg, string label)
    {
        foreach (var batches in new int[][] { [1], [10], [int.MaxValue] })
        {
            var stats = ReadAll(jpeg, JpegScale.Full, null, batches).Stats;
            stats.WholePlanes.ShouldBeTrue(label);
            stats.Restarted.ShouldBeFalse(label);
        }
    }

    [Fact]
    public void ASecondScan_EqualOrDifferent_BehavesAsDecode_WithWholePlanes()
    {
        foreach (var kind in new[] { JpegRegionDecodeTests.Kind.Baseline, JpegRegionDecodeTests.Kind.RestartRow })
        {
            var twice = ScanTwice(JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", kind));
            ShouldBehaveAsDecode(twice, $"{kind} scan twice").ShouldBeGreaterThan(0);
            ShouldUseWholePlanes(twice, $"{kind} scan twice");
        }

        var a = JpegRegionDecodeTests.Build(61, 47, "1x1,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var inverted = JpegStripDecodeTests.Pattern(61, 47);
        for (var i = 0; i < inverted.Length; i++)
            inverted[i] = (byte)(255 - inverted[i]);
        var b = JpegDecoderOracleTests.EncodeJpeg(inverted, 61, 47, 88, "1x1,1x1,1x1");
        var mixed = JpegStripDecodeTests.Concat(a[..^2], b[JpegStripDecodeTests.FirstSos(b)..^2], [0xFF, 0xD9]);
        ShouldBehaveAsDecode(mixed, "differing second scan");

        // A second scan that is itself bad: the decode throws, and so does the reader.
        var bad = JpegStripDecodeTests.Concat(a[..^2], [0xFF, 0xDA, 0x00, 0x06, 0x00, 0x00, 0x3F, 0x00, 0xFF, 0xD9]);
        Decoded(bad, JpegScale.Full).Error.ShouldNotBeNull();
        ShouldBehaveAsDecode(bad, "bad second scan");
    }

    [Fact]
    public void AColourMarkerAfterTheScan_BehavesAsDecode_WithWholePlanes()
    {
        var source = JpegRegionDecodeTests.Build(37, 23, "1x1,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var header = JpegStripDecodeTests.HeaderWithoutJfif(source);
        var scan = source[JpegStripDecodeTests.FirstSos(source)..^2];
        byte[] jfif = [0xFF, 0xE0, 0x00, 0x07, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00];

        var adobeAfter = JpegStripDecodeTests.Concat(header, scan, JpegStripDecodeTests.AdobeSegment(0), [0xFF, 0xD9]);
        ShouldBehaveAsDecode(adobeAfter, "Adobe after scan").ShouldBeGreaterThan(0);
        ShouldUseWholePlanes(adobeAfter, "Adobe after scan");

        var jfifAfter = JpegStripDecodeTests.Concat(header, JpegStripDecodeTests.AdobeSegment(0), scan, jfif, [0xFF, 0xD9]);
        ShouldBehaveAsDecode(jfifAfter, "JFIF after scan").ShouldBeGreaterThan(0);
        ShouldUseWholePlanes(jfifAfter, "JFIF after scan");

        // A marker that changes nothing keeps the strips.
        var same = JpegStripDecodeTests.Concat(source[..^2], jfif, [0xFF, 0xFE, 0x00, 0x04, 0x41, 0x42], [0xFF, 0xD9]);
        ShouldBehaveAsDecode(same, "JFIF repeated").ShouldBeGreaterThan(0);
        ReadAll(same, JpegScale.Full, null, [1]).Stats.WholePlanes.ShouldBeFalse();
    }

    [Theory]
    [InlineData(23)] // the height of the frame
    [InlineData(24)]
    public void Dnl_BehavesAsDecode(int height)
    {
        var source = JpegRegionDecodeTests.Build(37, 23, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var jpeg = JpegStripDecodeTests.Concat(source[..^2], [0xFF, 0xDC, 0x00, 0x04, 0x00, (byte)height, 0xFF, 0xD9]);
        (Decoded(jpeg, JpegScale.Full).Error is null).ShouldBe(height == 23);
        ShouldBehaveAsDecode(jpeg, $"DNL {height}");
    }

    [Fact]
    public void ARestartTheWalkMissed_IsRefused_NotHandedOut()
    {
        // Unreachable through JpegRowReader, which selects whole planes for this stream at Open; this is the guard
        // behind that walk, reached by driving the decoder without it.
        var twice = ScanTwice(JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline));
        using var decoder = new JpegRowDecoder(twice, refuseRestart: true);
        var destination = new byte[61 * 47 * 4];
        var sink = new JpegDestinationSink(destination);
        decoder.DecodeRows(ref sink, 10).ShouldBeTrue();

        // The same sink, which only the first call begins; a ref struct cannot go into a Should.Throw lambda.
        InvalidDataException? refused = null;
        try
        {
            decoder.DecodeRows(ref sink, int.MaxValue);
        }
        catch (InvalidDataException e)
        {
            refused = e;
        }

        refused.ShouldNotBeNull();
    }

    // ============================================================ 3. cost, by count

    private const int CostW = 640;

    private static byte[] CostImage(int height, JpegRegionDecodeTests.Kind kind = JpegRegionDecodeTests.Kind.Baseline) =>
        JpegRegionDecodeTests.Build(CostW, height, "2x2,1x1,1x1", kind);

    [Theory]
    [InlineData(JpegRegionDecodeTests.Kind.Baseline)]
    [InlineData(JpegRegionDecodeTests.Kind.RestartRow)]
    public void SmallBatches_EntropyDecodeEachUnitOnce(object kindObject)
    {
        var jpeg = CostImage(480, (JpegRegionDecodeTests.Kind)kindObject);
        const int units = 480 / 16;
        foreach (var batches in new int[][] { [1], [7, 2] })
        {
            foreach (var columns in new (int X, int Width)?[] { null, (100, 200) })
            {
                var stats = ReadAll(jpeg, JpegScale.Full, columns, batches).Stats;
                stats.EntropyUnits.ShouldBe(units);
                stats.TransformedUnits.ShouldBe(units);
            }
        }
    }

    [Fact]
    public void StripMemory_DoesNotDependOnTheHeight()
    {
        var small = ReadAll(CostImage(128), JpegScale.Full, null, [5]).Stats;
        var tall = ReadAll(CostImage(1280), JpegScale.Full, null, [5]).Stats;
        small.WholePlanes.ShouldBeFalse();
        tall.WholePlanes.ShouldBeFalse();
        tall.PeakPlaneBytes.ShouldBe(small.PeakPlaneBytes);
    }

    [Fact]
    public void AJpegBehindTheEndOfImage_DoesNotCostThePlanes()
    {
        // An Ultra HDR gain map is a second JPEG after the first one's EOI.
        var first = CostImage(128);
        var second = CostImage(64);
        // The second image carries an Adobe marker in front of its frame header, which a walk that ran past EOI would
        // take for a change of the first image's colour model. Without it the walk stops at that header unnoticed.
        var appended = JpegStripDecodeTests.Concat(first, second[..2], JpegStripDecodeTests.AdobeSegment(0), second[2..]);
        var stats = ReadAll(appended, JpegScale.Full, null, [5]).Stats;
        stats.WholePlanes.ShouldBeFalse();
        ReadAll(appended, JpegScale.Full, null, [5]).Pixels.ShouldEqualSamples(JpegDecoder.Decode(first).Pixels);
    }

    [Theory]
    [InlineData(JpegRegionDecodeTests.Kind.Baseline)]
    [InlineData(JpegRegionDecodeTests.Kind.Progressive)]
    public void ASteadyStateCall_AllocatesNextToNothing(object kindObject)
    {
        var jpeg = CostImage(480, (JpegRegionDecodeTests.Kind)kindObject);
        using var reader = JpegRowReader.Open(jpeg);
        var buffer = new byte[CostW * 4 * 3];
        reader.ReadRows(buffer).ShouldBe(3); // the first call takes the buffers

        var allocated = AllocationReadings.Least(() => reader.ReadRows(buffer));

        allocated.ShouldBeLessThan(512);
        reader.NextRow.ShouldBe(12);
    }
}
