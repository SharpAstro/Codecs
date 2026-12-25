using SharpAstro.Jpeg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <c>JpegRowDecoder</c> takes a decode in batches of rows, and its contract is exactness: the rows are what
/// <c>Decode</c> gives (a region's, their crop), however they are cut, and no unit is decoded twice. The one-shot
/// calls run on the same code, so their tests (strips, region, fitted, golden digests) are the other half of this.
///
/// <list type="number">
/// <item><b>The sweep</b>: the layouts and kinds of <see cref="JpegRegionDecodeTests"/> at all four scales, the full
/// width and a column range, in batches of one row, a few, one unit and all of them, with the decoder's stats compared
/// with the one-shot decode's (units entropy-decoded and transformed, strip memory).</item>
/// <item><b>The paths that stop somewhere else</b>: a scan that ends early (restart interval run out), truncations,
/// no scan, a second scan and a colour marker after the scan (both decode again with whole planes), and errors after
/// the last row.</item>
/// <item><b>The lifetime</b>: a resumed core allocates nothing, a failed or disposed decoder cannot go on.</item>
/// </list>
/// </summary>
public sealed class JpegResumedDecodeTests
{
    private static readonly JpegScale[] Scales = [JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth];

    private static readonly (int W, int H)[] Sizes = [(37, 23), (67, 70), (130, 7), (7, 130), (33, 33), (1, 1), (16, 16)];

    /// <summary>The batch of "one unit": an MCU row's output rows (a block row's for grey).</summary>
    private static int UnitRows(string? sampling, JpegScale scale)
    {
        var vMax = sampling is null ? 1 : sampling.Split(',').Max(c => int.Parse(c.Split('x')[1]));
        return vMax * (8 / (int)scale);
    }

    // ------------------------------------------------------------ the sink

    /// <summary>Writes each row into a full-size image (a region's into its own), and counts what arrived.</summary>
    private struct ImageSink : IJpegRowSink
    {
        private readonly JpegRegion? _region;

        public ImageSink(JpegRegion? region) => _region = region;

        public byte[] Pixels;
        public int Width;
        public int Begins;
        public int Delivered;
        public List<int> Order;

        public void Begin(int width, int height)
        {
            ++Begins;
            Width = _region?.Width ?? width;
            Pixels = new byte[Width * (_region?.Height ?? height) * 4];
            Order = [];
        }

        public Span<byte> RowBuffer(int row) => Pixels.AsSpan((row - (_region?.Y ?? 0)) * Width * 4, Width * 4);

        public void RowDone(int row)
        {
            ++Delivered;
            Order.Add(row);
        }
    }

    private sealed record Result(byte[] Pixels, JpegDecodeStats Stats, List<int> Order, int Calls);

    /// <summary>Runs the whole decode in batches of <paramref name="batch"/> rows.</summary>
    private static Result InBatches(byte[] jpeg, JpegScale scale, int batch, JpegRegion? region = null, bool wholePlanes = false)
    {
        using var decoder = new JpegRowDecoder(jpeg, scale, region, wholePlanes);
        var sink = new ImageSink(region);
        var calls = 0;
        bool more;
        do
        {
            var before = decoder.NextRow;
            more = decoder.DecodeRows(ref sink, batch);
            ++calls;

            // Each call but the last delivers exactly its batch, so no call runs ahead of what was asked.
            if (more)
                decoder.NextRow.ShouldBe(before + batch);
            decoder.IsDone.ShouldBe(!more);
            calls.ShouldBeLessThan(100_000, "the decode never finished");
        }
        while (more);

        decoder.NextRow.ShouldBe(decoder.EndRow);
        sink.Begins.ShouldBe(1);
        return new Result(sink.Pixels, decoder.Stats, sink.Order, calls);
    }

    private static byte[] Crop(JpegImage full, JpegRegion r)
    {
        var crop = new byte[r.Width * r.Height * 4];
        for (var row = 0; row < r.Height; row++)
            full.Pixels.AsSpan(((r.Y + row) * full.Width + r.X) * 4, r.Width * 4).CopyTo(crop.AsSpan(row * r.Width * 4));
        return crop;
    }

    /// <summary>The one-shot decode of the same thing, with its stats: the reference for both.</summary>
    private static (byte[] Pixels, JpegDecodeStats Stats) OneShot(byte[] jpeg, JpegScale scale, JpegRegion? region, bool wholePlanes)
    {
        if (region is not { } r)
        {
            var stats = JpegDecoder.DecodeWithStats(jpeg, scale, out var image, wholePlanes);
            return (image.Pixels, stats);
        }

        var pixels = new byte[r.Width * r.Height * 4];
        var regionStats = JpegDecoder.DecodeRegionToWithStats(jpeg, r, pixels, scale, wholePlanes);
        return (pixels, regionStats);
    }

    private static void ShouldMatchOneShot(byte[] jpeg, JpegScale scale, int batch, JpegRegion? region, bool wholePlanes, string label)
    {
        var (expected, stats) = OneShot(jpeg, scale, region, wholePlanes);
        var actual = InBatches(jpeg, scale, batch, region, wholePlanes);
        label = $"{label} batch {batch} region {region}";

        actual.Pixels.ShouldEqualSamples(expected, label);
        actual.Stats.EntropyUnits.ShouldBe(stats.EntropyUnits, $"{label}: each unit entropy-decoded once");
        actual.Stats.TransformedUnits.ShouldBe(stats.TransformedUnits, $"{label}: each unit transformed once");
        actual.Stats.PeakPlaneBytes.ShouldBeLessThanOrEqualTo(stats.PeakPlaneBytes, $"{label}: no more sample memory than one shot");
        actual.Stats.WholePlanes.ShouldBe(stats.WholePlanes, label);
        actual.Stats.Restarted.ShouldBe(stats.Restarted, label);
    }

    // ============================================================ 1. the sweep

    [Theory]
    [MemberData(nameof(JpegRegionDecodeTests.Matrix), MemberType = typeof(JpegRegionDecodeTests))]
    public void Batches_GiveWhatDecodeGives(string layoutName, object kindObject)
    {
        var kind = (JpegRegionDecodeTests.Kind)kindObject;
        var sampling = JpegRegionDecodeTests.LayoutOf(layoutName);
        var wholePlanes = kind == JpegRegionDecodeTests.Kind.WholePlanes;
        foreach (var (w, h) in Sizes)
        {
            var jpeg = JpegRegionDecodeTests.Build(w, h, sampling, kind);
            foreach (var scale in Scales)
            {
                var full = JpegDecoder.Decode(jpeg, scale);
                var label = $"{layoutName} {kind} {w}x{h} @{scale}";

                // A column range, and a region that begins and ends inside the image.
                JpegRegion?[] regions =
                [
                    null,
                    new JpegRegion(full.Width / 3, 0, Math.Max(1, full.Width / 2), full.Height),
                    new JpegRegion(full.Width / 4, full.Height / 3, Math.Max(1, full.Width / 2), Math.Max(1, full.Height / 2)),
                ];

                foreach (var region in regions)
                {
                    foreach (var batch in new[] { 1, 3, UnitRows(sampling, scale), int.MaxValue })
                    {
                        ShouldMatchOneShot(jpeg, scale, batch, region, wholePlanes, label);
                    }

                    var expected = region is { } r ? Crop(full, r) : full.Pixels;
                    var rows = InBatches(jpeg, scale, 3, region, wholePlanes);
                    rows.Pixels.ShouldEqualSamples(expected, label);
                    rows.Order.SequenceEqual(Enumerable.Range(region?.Y ?? 0, region?.Height ?? full.Height))
                        .ShouldBeTrue($"{label} {region}: every row once, in order");
                }
            }
        }
    }

    [Fact]
    public void BatchesThatChangeSize_GiveWhatDecodeGives()
    {
        foreach (var kind in Enum.GetValues<JpegRegionDecodeTests.Kind>())
        {
            var jpeg = JpegRegionDecodeTests.Build(67, 70, "2x2,1x1,1x1", kind);
            var full = JpegDecoder.Decode(jpeg);
            using var decoder = new JpegRowDecoder(jpeg, wholePlanes: kind == JpegRegionDecodeTests.Kind.WholePlanes);
            var sink = new ImageSink(null);
            var batch = 1;
            while (decoder.DecodeRows(ref sink, batch))
                batch = batch % 23 + 2;

            sink.Pixels.ShouldEqualSamples(full.Pixels, kind.ToString());
            sink.Delivered.ShouldBe(full.Height, kind.ToString());
        }
    }

    [Fact]
    public void Cmyk_BatchesGiveWhatTheCmykDecodeGives()
    {
        var jpeg = JpegDecoderOracleTests.EncodeJpeg(JpegStripDecodeTests.Pattern(37, 23), 37, 23, 88, null, false, false, cmyk: true);
        var expected = new byte[37 * 23 * 4];
        JpegDecoder.DecodeCmykTo(jpeg, expected);

        using var decoder = new JpegRowDecoder(jpeg, literalCmyk: true);
        var sink = new ImageSink(null);
        while (decoder.DecodeRows(ref sink, 4))
        {
        }

        sink.Pixels.ShouldEqualSamples(expected);
    }

    // ============================================================ 2. the paths that stop somewhere else

    /// <summary>Batched and one-shot agree at every scale: the same pixels and stats, or the same error.</summary>
    private static int ShouldAgreeInBatches(byte[] jpeg, string label)
    {
        var decoded = 0;
        foreach (var scale in Scales)
        {
            JpegImage full;
            try
            {
                full = JpegDecoder.Decode(jpeg, scale);
            }
            catch (InvalidDataException e)
            {
                foreach (var batch in new[] { 1, 5 })
                    Should.Throw<InvalidDataException>(() => InBatches(jpeg, scale, batch), $"{label} @{scale}").Message.ShouldBe(e.Message);
                continue;
            }

            var regions = new JpegRegion?[] { null, new JpegRegion(full.Width / 4, full.Height / 3, Math.Max(1, full.Width / 2), Math.Max(1, full.Height / 2)) };
            foreach (var region in regions)
            {
                // A region stops reading early, so it may salvage or not see what the full decode does.
                byte[] ignored;
                try
                {
                    ignored = OneShot(jpeg, scale, region, false).Pixels;
                }
                catch (InvalidDataException)
                {
                    continue;
                }

                foreach (var batch in new[] { 1, 5, 16 })
                    ShouldMatchOneShot(jpeg, scale, batch, region, false, $"{label} @{scale}");
                decoded++;
            }
        }

        return decoded;
    }

    [Fact]
    public void RestartIntervalRunsOut_BatchesMatch()
    {
        // The scan ends early and the rest of the image is pushed as zero units, which is its own place to stop.
        foreach (var layout in new (int H, int V)[][] { [(1, 1), (1, 1), (1, 1)], [(2, 2), (1, 1), (1, 1)], [(1, 1)] })
        {
            var pristine = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, layout, restartInterval: 3);
            var rsts = JpegStripDecodeTests.RstOffsets(pristine);
            foreach (var which in new[] { 0, 1, rsts.Count / 2, rsts.Count - 1 })
            {
                var at = rsts[which];
                var eoi = (byte[])pristine.Clone();
                eoi[at + 1] = 0xD9;
                var unknown = (byte[])pristine.Clone();
                unknown[at + 1] = 0x01;
                var missing = JpegStripDecodeTests.Concat(pristine[..at], pristine[(at + 2)..]);

                foreach (var (kind, jpeg) in new[] { ("EOI", eoi), ("unknown marker", unknown), ("missing", missing) })
                    ShouldAgreeInBatches(jpeg, $"RST #{which} -> {kind}").ShouldBeGreaterThan(0);
            }
        }
    }

    [Fact]
    public void TruncatedStreams_BatchesMatch()
    {
        var sources = new Dictionary<string, byte[]>
        {
            ["baseline 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline),
            ["restart 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.RestartRow),
            ["baseline grey"] = JpegRegionDecodeTests.Build(61, 47, null, JpegRegionDecodeTests.Kind.Baseline),
            ["progressive 4:2:0"] = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive),
        };

        foreach (var (name, jpeg) in sources)
        {
            var compared = 0;
            for (var tenth = 1; tenth <= 9; tenth++)
                compared += ShouldAgreeInBatches(jpeg[..(jpeg.Length * tenth / 10)], $"{name} cut at {tenth * 10}%");
            compared.ShouldBeGreaterThan(0, name);
        }
    }

    [Fact]
    public void NoScanAndBadMarkers_BatchesMatch()
    {
        var jpeg = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive);
        var sos = JpegStripDecodeTests.FirstSos(jpeg);
        ShouldAgreeInBatches(JpegStripDecodeTests.Concat(jpeg[..sos], [0xFF, 0xD9]), "no scan").ShouldBeGreaterThan(0);
        ShouldAgreeInBatches(JpegStripDecodeTests.Concat(jpeg[..^2], [0xFF, 0x02]), "bad marker after the scans").ShouldBeGreaterThan(0);
    }

    [Fact]
    public void SeparateScans_BatchesMatch()
    {
        var separate = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, [(2, 2), (1, 1), (1, 1)], separateScans: true);
        ShouldAgreeInBatches(separate, "one scan per component").ShouldBeGreaterThan(0);
    }

    [Fact]
    public void ASecondScan_DeliversEveryRowAgain_InTheCallThatWouldHaveEnded()
    {
        // The scan twice: the first call that reaches the last row finds the second SOS, and the whole-plane engine
        // delivers the rows from 0 again (see IJpegRowSink). Earlier batches are as they were.
        var jpeg = JpegRegionDecodeTests.Build(61, 47, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var sos = JpegStripDecodeTests.FirstSos(jpeg);
        var scan = jpeg[sos..^2];
        var twice = JpegStripDecodeTests.Concat(jpeg[..sos], scan, scan, [0xFF, 0xD9]);

        ShouldAgreeInBatches(twice, "scan twice");

        var full = JpegDecoder.Decode(twice);
        var result = InBatches(twice, JpegScale.Full, batch: 10);
        result.Stats.Restarted.ShouldBeTrue();
        result.Pixels.ShouldEqualSamples(full.Pixels);
        result.Order.SequenceEqual(Enumerable.Range(0, 47).Concat(Enumerable.Range(0, 47)))
            .ShouldBeTrue("the last call delivers the rows left, finds the second scan, and delivers all of them again");
    }

    [Fact]
    public void AnAdobeMarkerAfterTheScan_BatchesMatch()
    {
        var source = JpegRegionDecodeTests.Build(37, 23, "1x1,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        var sos = JpegStripDecodeTests.FirstSos(source);
        var after = JpegStripDecodeTests.Concat(
            JpegStripDecodeTests.HeaderWithoutJfif(source), source[sos..^2], JpegStripDecodeTests.AdobeSegment(0), [0xFF, 0xD9]);

        ShouldAgreeInBatches(after, "Adobe after scan");
        InBatches(after, JpegScale.Full, 4).Stats.Restarted.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0x18)] // a DNL whose height does not match
    [InlineData(0x00)] // a SOS with no component
    public void AnErrorAfterTheScan_IsRaisedByTheCallThatDeliversTheLastRow(int what)
    {
        var source = JpegRegionDecodeTests.Build(37, 23, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Baseline);
        byte[] tail = what == 0x18
            ? [0xFF, 0xDC, 0x00, 0x04, 0x00, 0x18, 0xFF, 0xD9]
            : [0xFF, 0xDA, 0x00, 0x06, 0x00, 0x00, 0x3F, 0x00, 0xFF, 0xD9];
        var jpeg = JpegStripDecodeTests.Concat(source[..^2], tail);
        var error = Should.Throw<InvalidDataException>(() => JpegDecoder.Decode(jpeg)).Message;

        using var decoder = new JpegRowDecoder(jpeg);
        var sink = new ImageSink(null);
        decoder.DecodeRows(ref sink, 22).ShouldBeTrue("every row but the last decodes without reading past the scan");
        Should.Throw<InvalidDataException>(() => { var s = sink; decoder.DecodeRows(ref s, 1); }).Message.ShouldBe(error);
        Should.Throw<InvalidOperationException>(() => { var s = sink; decoder.DecodeRows(ref s, 1); });
    }

    // ============================================================ 3. the lifetime

    [Theory]
    [InlineData(JpegRegionDecodeTests.Kind.Baseline)]
    [InlineData(JpegRegionDecodeTests.Kind.RestartRow)]
    [InlineData(JpegRegionDecodeTests.Kind.Progressive)]
    [InlineData(JpegRegionDecodeTests.Kind.WholePlanes)]
    public void AResumedCall_AllocatesNothing(object kindObject)
    {
        var kind = (JpegRegionDecodeTests.Kind)kindObject;
        var jpeg = JpegRegionDecodeTests.Build(130, 130, "2x2,1x1,1x1", kind);
        var destination = new byte[130 * 130 * 4];

        // The first pass warms the pool and the JIT; the second is measured, without its first call.
        var allocated = 0L;
        for (var pass = 0; pass < 2; pass++)
        {
            using var decoder = new JpegRowDecoder(jpeg, wholePlanes: kind == JpegRegionDecodeTests.Kind.WholePlanes);
            var sink = new JpegDestinationSink(destination);
            decoder.DecodeRows(ref sink, 2);
            var before = GC.GetAllocatedBytesForCurrentThread();
            while (decoder.DecodeRows(ref sink, 2))
            {
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        allocated.ShouldBeLessThan(512, "the tables, components and buffers of the first call are reused");
        destination.ShouldEqualSamples(JpegDecoder.Decode(jpeg).Pixels);
    }

    [Fact]
    public void ADisposedOrFinishedDecoder_DoesNotGoOn()
    {
        var jpeg = JpegRegionDecodeTests.Build(37, 23, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.Progressive);

        var finished = new JpegRowDecoder(jpeg);
        var sink = new ImageSink(null);
        finished.DecodeRows(ref sink, int.MaxValue).ShouldBeFalse();
        finished.DecodeRows(ref sink, 1).ShouldBeFalse("nothing is left, and nothing is delivered again");
        sink.Delivered.ShouldBe(23);
        finished.Dispose();
        finished.Dispose();

        var halfway = new JpegRowDecoder(jpeg);
        halfway.DecodeRows(ref sink, 5).ShouldBeTrue();
        halfway.Dispose();
        Should.Throw<ObjectDisposedException>(() => { var s = sink; halfway.DecodeRows(ref s, 5); });

        using var decoder = new JpegRowDecoder(jpeg);
        Should.Throw<ArgumentOutOfRangeException>(() => { var s = sink; decoder.DecodeRows(ref s, 0); });
        Should.Throw<ArgumentException>(() => new JpegRowDecoder(jpeg, JpegScale.Full, new JpegRegion(0, 0, 38, 1)));
    }
}
