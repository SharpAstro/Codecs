using System.Security.Cryptography;
using System.Text;
using SharpAstro.Jpeg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Some encoders fill up each restart interval with bytes before its RSTn marker (to a multiple of 16, say). libjpeg
/// skips them, and so must <c>JpegDecoder</c>: it used to take three or more of them for the end of the scan and leave
/// the rest of the picture blank (Codecs #159). A damaged file (a marker missing, replaced, or the stream cut short)
/// must still give what it gave before the fix, which the digests below recorded from the unchanged decoder.
/// </summary>
public sealed class JpegRestartPaddingTests
{
    private static readonly JpegScale[] Scales = [JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth];

    private static readonly (string Name, (int H, int V)[] Comps)[] DamagedLayouts =
    [
        ("4:4:4", [(1, 1), (1, 1), (1, 1)]),
        ("4:2:2", [(2, 1), (1, 1), (1, 1)]),
        ("4:2:0", [(2, 2), (1, 1), (1, 1)]),
        ("grey", [(1, 1)]),
    ];

    private static readonly string[] DamageKinds = ["cut", "EOI", "unknown marker", "missing"];

    // ============================================================ 1. damaged streams give what they gave

    /// <summary>SHA-256 over every outcome (size and pixels, or the error message), recorded before the fix.</summary>
    private static readonly Dictionary<string, string> Recorded = new()
    {
        ["4:4:4 cut"] = "16F84EC0FEBBACD1859F7EDF4F9C82A220D9B1C69F2DF80D9C72434673306A8B",
        ["4:4:4 EOI"] = "E04D5249B808C4C83360CAC2EF2251C0BD8518AA6D1A07CA768B78A97DDB1979",
        ["4:4:4 unknown marker"] = "E04D5249B808C4C83360CAC2EF2251C0BD8518AA6D1A07CA768B78A97DDB1979",
        ["4:4:4 missing"] = "E04D5249B808C4C83360CAC2EF2251C0BD8518AA6D1A07CA768B78A97DDB1979",
        ["4:2:2 cut"] = "F195373215A00A57AD980B2431E1137D4CC8700ABC9AA7A05CCFAE405E9B5431",
        ["4:2:2 EOI"] = "C31ED46F608B2BDFC02376C24ECDD18A656ACFCC816C217387765785E8FFA010",
        ["4:2:2 unknown marker"] = "C31ED46F608B2BDFC02376C24ECDD18A656ACFCC816C217387765785E8FFA010",
        ["4:2:2 missing"] = "C31ED46F608B2BDFC02376C24ECDD18A656ACFCC816C217387765785E8FFA010",
        ["4:2:0 cut"] = "AB4D61B2C2F49CF38A6AEC0A9BAC21AE497FEC78650DA3DBBEFB1880DF14917D",
        ["4:2:0 EOI"] = "A6BE7E18C17B42C6BFD3FBF7E268B42FC27D268B4B76BD55BA5DA2F8D3F04FF8",
        ["4:2:0 unknown marker"] = "A6BE7E18C17B42C6BFD3FBF7E268B42FC27D268B4B76BD55BA5DA2F8D3F04FF8",
        ["4:2:0 missing"] = "A6BE7E18C17B42C6BFD3FBF7E268B42FC27D268B4B76BD55BA5DA2F8D3F04FF8",
        ["grey cut"] = "E8DA36F153AB23F5E6B7B197AF228D159188B6D0BE9347FDC9CE6B1C516BA10C",
        ["grey EOI"] = "E94F927E6AFBDAF8683591927B6BE678D4EFE88691F41515EEB5F4FDF9F3176B",
        ["grey unknown marker"] = "E94F927E6AFBDAF8683591927B6BE678D4EFE88691F41515EEB5F4FDF9F3176B",
        ["grey missing"] = "E94F927E6AFBDAF8683591927B6BE678D4EFE88691F41515EEB5F4FDF9F3176B",
    };

    public static IEnumerable<object[]> DamagedMatrix() =>
        from layout in DamagedLayouts
        from kind in DamageKinds
        select new object[] { layout.Name, kind };

    [Theory]
    [MemberData(nameof(DamagedMatrix))]
    public void DamagedStreams_DecodeAsBefore(string layoutName, string kind)
    {
        var comps = DamagedLayouts.Single(l => l.Name == layoutName).Comps;
        var pristine = JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, comps, restartInterval: 3);
        var rsts = JpegStripDecodeTests.RstOffsets(pristine);
        rsts.Count.ShouldBeGreaterThan(3);

        var damaged = new List<byte[]>();
        if (kind == "cut")
        {
            for (var tenth = 1; tenth <= 9; tenth++)
                damaged.Add(pristine[..(pristine.Length * tenth / 10)]);
        }
        else
        {
            foreach (var which in new[] { 0, 1, rsts.Count / 2, rsts.Count - 1 })
            {
                var at = rsts[which];
                if (kind == "missing")
                {
                    damaged.Add(JpegStripDecodeTests.Concat(pristine[..at], pristine[(at + 2)..]));
                }
                else
                {
                    var copy = (byte[])pristine.Clone();
                    copy[at + 1] = kind == "EOI" ? (byte)0xD9 : (byte)0x01;
                    damaged.Add(copy);
                }
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var jpeg in damaged)
        {
            foreach (var scale in Scales)
            {
                try
                {
                    var image = JpegDecoder.Decode(jpeg, scale);
                    hash.AppendData(Encoding.UTF8.GetBytes($"{image.Width}x{image.Height};"));
                    hash.AppendData(image.Pixels);
                }
                catch (InvalidDataException e)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes("error: " + e.Message + ";"));
                }
            }
        }

        var key = $"{layoutName} {kind}";
        var actual = Convert.ToHexString(hash.GetHashAndReset());
        actual.ShouldBe(Recorded.GetValueOrDefault(key), $"[\"{key}\"] = \"{actual}\",");
    }

    // ============================================================ 2. padded streams decode as the unpadded one

    /// <summary>
    /// Bytes to put before each RSTn: <paramref name="Count"/> of them, or (Count 0) as many as fill the interval up
    /// to a multiple of 16. With <paramref name="Tail"/> the last interval of each scan is filled too.
    /// </summary>
    private readonly record struct Padding(byte Value, int Count, bool Tail = false)
    {
        public override string ToString() =>
            (Count == 0 ? "to 16 with" : Count.ToString()) + $" x {Value:X2}" + (Tail ? " and behind the last" : "");
    }

    private static readonly Padding[] Paddings =
    [
        .. from value in new byte[] { 0x00, 0x55, 0xFF }
           from count in new[] { 1, 3, 8, 15 }
           select new Padding(value, count),
        new Padding(0x55, 0),
        new Padding(0x55, 0, Tail: true),
        new Padding(0x00, 8, Tail: true),
    ];

    private static readonly string[] Layouts = ["1x1,1x1,1x1", "2x1,1x1,1x1", "2x2,1x1,1x1", "grey"];

    public static IEnumerable<object[]> PaddedMatrix() =>
        from source in Sources()
        from value in new byte[] { 0x00, 0x55, 0xFF }
        select new[] { source[0], source[1], value };

    private static IEnumerable<object[]> Sources()
    {
        foreach (var layout in Layouts)
        {
            foreach (var kind in new[] { "RestartRow", "RestartOdd", "RestartOne", "ProgressiveRestart" })
                yield return [layout, kind];
        }

        foreach (var layout in DamagedLayouts)
            yield return [layout.Name, "scan per component"];

        yield return ["4:2:2", "issue"];
    }

    private static byte[] Source(string layout, string kind)
    {
        if (kind == "scan per component")
        {
            var comps = DamagedLayouts.Single(l => l.Name == layout).Comps;
            return JpegStripDecodeTests.BuildDcOnlyJpeg(83, 61, comps, separateScans: true, restartInterval: 4);
        }

        // The shape of the issue's example: 640x480 4:2:2 with an interval of 4 MCU rows (40 MCUs each).
        if (kind == "issue")
            return JpegStripDecodeTests.BuildDcOnlyJpeg(640, 480, [(2, 1), (1, 1), (1, 1)], restartInterval: 160);

        return JpegRegionDecodeTests.Build(67, 70, JpegRegionDecodeTests.LayoutOf(layout), Enum.Parse<JpegRegionDecodeTests.Kind>(kind));
    }

    /// <summary>The stream with <paramref name="padding"/> in the entropy data of every scan, checked to hold it.</summary>
    private static byte[] Pad(byte[] jpeg, Padding padding)
    {
        var output = new List<byte> { jpeg[0], jpeg[1] };
        var added = 0;
        var tails = 0;
        var pos = 2;

        void Fill(int intervalLength)
        {
            var count = padding.Count != 0 ? padding.Count : -intervalLength & 15;
            output.AddRange(Enumerable.Repeat(padding.Value, count));
            added += count;
        }

        while (jpeg[pos + 1] != 0xD9)
        {
            jpeg[pos].ShouldBe((byte)0xFF, "not at a marker");
            var marker = jpeg[pos + 1];
            var end = pos + 2 + ((jpeg[pos + 2] << 8) | jpeg[pos + 3]);
            output.AddRange(jpeg.AsSpan(pos, end - pos));
            pos = end;
            if (marker != 0xDA)
                continue;

            var from = pos; // where the current interval starts
            var restarts = false;
            while (true)
            {
                var code = jpeg[pos + 1];
                if (jpeg[pos] != 0xFF || code == 0xFF)
                    pos += 1;
                else if (code == 0x00)
                    pos += 2;
                else
                {
                    output.AddRange(jpeg.AsSpan(from, pos - from));
                    if (code is >= 0xD0 and <= 0xD7)
                    {
                        Fill(pos - from);
                        output.AddRange(jpeg.AsSpan(pos, 2));
                        pos += 2;
                        from = pos;
                        restarts = true;
                        continue;
                    }

                    if (padding.Tail && restarts)
                    {
                        Fill(pos - from);
                        tails++;
                    }

                    break;
                }
            }
        }

        output.AddRange(jpeg.AsSpan(pos));

        var rsts = JpegStripDecodeTests.RstOffsets(jpeg).Count;
        rsts.ShouldBeGreaterThan(0);
        (output.Count - jpeg.Length).ShouldBe(added);
        added.ShouldBeGreaterThan(0, $"{padding}: nothing was padded");
        if (padding.Count != 0)
            added.ShouldBe(padding.Count * (rsts + tails), $"{padding}");
        if (padding.Tail)
            tails.ShouldBeGreaterThan(0, $"{padding}");

        return output.ToArray();
    }

    /// <summary>
    /// The whole image, and regions that start a quarter, half and three quarters down: with these sources some
    /// start in an interval whose number is not a multiple of 8.
    /// </summary>
    private static JpegRegion[] Regions(int w, int h) =>
    [
        new(0, 0, w, h),
        new(0, h / 4, w, h - h / 4),
        new(w / 3, h / 2, Math.Max(1, w / 2), h - h / 2),
        new(w / 4, 3 * h / 4, Math.Max(1, w / 2), Math.Max(1, h / 4)),
    ];

    private static byte[] Crop(JpegImage image, JpegRegion r)
    {
        var crop = new byte[r.Width * r.Height * 4];
        for (var row = 0; row < r.Height; row++)
            image.Pixels.AsSpan(((r.Y + row) * image.Width + r.X) * 4, r.Width * 4).CopyTo(crop.AsSpan(row * r.Width * 4));
        return crop;
    }

    private static byte[] ReadInRows(byte[] jpeg, JpegScale scale, int batch)
    {
        using var reader = JpegRowReader.Open(jpeg, scale);
        var stride = reader.Width * 4;
        var pixels = new byte[stride * reader.Height];
        while (reader.NextRow < reader.Height)
        {
            var rows = Math.Min(batch, reader.Height - reader.NextRow);
            reader.ReadRows(pixels.AsSpan(reader.NextRow * stride, rows * stride)).ShouldBe(rows);
        }

        return pixels;
    }

    [Theory]
    [MemberData(nameof(PaddedMatrix))]
    public void PaddedStreams_DecodeAsUnpadded(string layout, string kind, byte value)
    {
        var jpeg = Source(layout, kind);
        var references = Scales.Select(scale => JpegDecoder.Decode(jpeg, scale)).ToArray();
        foreach (var padding in Paddings.Where(p => p.Value == value))
        {
            var padded = Pad(jpeg, padding);
            for (var s = 0; s < Scales.Length; s++)
            {
                var scale = Scales[s];
                var expected = references[s];
                var label = $"{layout} {kind}, {padding} @{scale}";

                JpegDecoder.Decode(padded, scale).Pixels.ShouldEqualSamples(expected.Pixels, label + " Decode");

                var dest = new byte[expected.Pixels.Length];
                JpegDecoder.DecodeTo(padded, dest, scale);
                dest.ShouldEqualSamples(expected.Pixels, label + " DecodeTo");

                JpegDecoder.DecodeWithStats(padded, scale, out var planes, forceWholePlanes: true);
                planes.Pixels.ShouldEqualSamples(expected.Pixels, label + " whole planes");

                foreach (var batch in new[] { 1, 11, int.MaxValue })
                    ReadInRows(padded, scale, batch).ShouldEqualSamples(expected.Pixels, $"{label} rows of {batch}");

                foreach (var region in Regions(expected.Width, expected.Height))
                {
                    var crop = new byte[region.Width * region.Height * 4];
                    JpegDecoder.DecodeRegionTo(padded, region, crop, scale);
                    crop.ShouldEqualSamples(Crop(expected, region), $"{label} region {region}");
                }

                var (tw, th) = (Math.Max(1, expected.Width / 3), Math.Max(1, expected.Height / 3));
                var fitted = new byte[tw * th * 4];
                JpegDecoder.DecodeFittedTo(padded, tw, th, fitted, scale);
                fitted.ShouldEqualSamples(
                    JpegFittedDecodeTests.ReferenceShrink(expected.Pixels, expected.Width, expected.Height, tw, th), label + " fitted");
            }
        }
    }

    [Fact]
    public void ARegionOfAPaddedStream_EntropyDecodesAsManyRows()
    {
        var jpeg = JpegRegionDecodeTests.Build(67, 200, "2x2,1x1,1x1", JpegRegionDecodeTests.Kind.RestartRow);
        var region = new JpegRegion(0, 120, 67, 40);
        var dest = new byte[region.Width * region.Height * 4];
        var plain = JpegDecoder.DecodeRegionToWithStats(jpeg, region, dest);
        plain.EntropyUnits.ShouldBeLessThan(6, "the rows above the region are skipped");

        foreach (var padding in Paddings)
            JpegDecoder.DecodeRegionToWithStats(Pad(jpeg, padding), region, dest).EntropyUnits.ShouldBe(plain.EntropyUnits, $"{padding}");
    }
}
