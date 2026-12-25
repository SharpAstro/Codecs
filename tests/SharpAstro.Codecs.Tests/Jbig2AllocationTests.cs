using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// What a large page costs: every bitmap the decoder keeps at one bit a pixel and a few rows of bytes, never a region,
/// symbol or reference at a byte a pixel (Codecs #143).
/// </summary>
public sealed class Jbig2AllocationTests
{
    // An A0 sheet at 400 dpi: 248 MB at a byte a pixel, 31 MB packed.
    private const int Width = 13_244, Height = 18_724;
    private const long Bound = 40_000_000;

    // A quarter of that each way, for the two cases that code every pixel through the test's encoder: 15.5 Mpx, 15.5 MB
    // at a byte a pixel and 1.9 MB packed.
    private const int SmallWidth = Width / 4, SmallHeight = Height / 4;

    [Fact]
    public void AFullPageArithmeticRegion_AllocatesThePageAndAFewRows()
    {
        // Two patterns of a row, swapping every 1500 rows, so nearly every row is a TPGDON typical row and the stream is
        // cheap to make and to decode.
        static void Fill(Span<byte> row, int y)
        {
            row.Clear();
            var (from, length) = (y / 1500 & 1) == 0 ? (100, 100) : (500, 400);
            row.Slice(from, length).Fill(1);
        }

        var at = GenericRegionDecoder.NominalAt(0).ToArray();
        var encoder = new Jbig2MqEncoder();
        var contexts = new byte[1 << GenericRegionDecoder.ContextBits(0)];
        var sltp = GenericRegionDecoder.TypicalPredictionContext(0);
        var window = new Jbig2Bitmap(Width, 3);
        var ltp = 0;
        for (var y = 0; y < Height; y++)
        {
            var typical = y > 0 && y % 1500 != 0;
            var toggle = typical != (ltp == 1);
            encoder.Encode(contexts, sltp, toggle ? 1 : 0);
            if (toggle) ltp ^= 1;
            if (ltp == 1) continue;

            // Rows y-2, y-1 and y as the decoder has them when it codes row y.
            for (var i = 0; i < 3; i++)
            {
                var row = window.Data.AsSpan(i * Width, Width);
                if (y - 2 + i < 0) row.Clear();
                else Fill(row, y - 2 + i);
            }

            for (var x = 0; x < Width; x++)
                encoder.Encode(contexts, GenericRegionDecoder.Context(window, x, 2, 0, at), window.Data[2 * Width + x]);
        }

        byte[] data = [.. RegionInfo(Width, Height), 0x08, .. at.Select(v => (byte)v), .. encoder.Flush()];
        AssertDecodes(data, Fill);
    }

    [Fact]
    public void AFullPageMmrRegion_AllocatesThePageAndAFewRows()
    {
        static void Fill(Span<byte> row, int y)
        {
            row.Clear();
            row.Slice(100, 100).Fill(1);
        }

        // T.6: the first row codes white 100 and black 100 (horizontal mode), then V0 to the margin; every row after it
        // is V0 to each of the two changing elements of the row above, then V0 to the margin.
        var bits = "001" + Run(0, 64) + Run(0, 36) + Run(1, 64) + Run(1, 36) + "1" + new string('1', 3 * (Height - 1));
        var coded = new byte[(bits.Length + 7) / 8];
        for (var i = 0; i < bits.Length; i++)
            if (bits[i] == '1') coded[i >> 3] |= (byte)(0x80 >> (i & 7));

        AssertDecodes([.. RegionInfo(Width, Height), 0x01, .. coded], Fill);

        static string Run(int colour, int length) => MmrCodes.TableFor(colour).Single(c => c.Run == length).Bits;
    }

    [Fact]
    public void AVeryWideRegionOneRowHigh_HoldsOneRow_HoweverFarUpItsAtPixelPoints()
    {
        const int width = 1 << 22;
        byte[] data = [.. RegionInfo(width, 1), 0x00, unchecked((byte)-100), unchecked((byte)-128), 3, 0xFF, 2, 0xFE, 0xFE, 0xFE, 0, 0];
        var stream = Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateGenericRegion, 1, data);

        // One row of bytes (4 MB), the packed page and row (0.5 MB each) and the contexts. A ring of the 129 rows the AT
        // pixel reaches would be 540 MB.
        AllocationReadings.Least(() => Jbig2Decoder.Decode(stream, width, 1)).ShouldBeLessThan(6_000_000);
    }

    [Fact]
    public void AVeryWideRefinementOneRowHigh_UnpacksItsReferenceAChunkAtATime()
    {
        const int width = 1 << 22;
        byte[] data = [.. RegionInfo(width, 1), 0x00, .. RefinementRegionDecoder.NominalAt.ToArray().Select(v => (byte)v), 0, 0];
        var stream = Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateRefinementRegion, 1, data);

        // One row of bytes (4 MB), the packed page, crop and row (0.5 MB each) and the contexts. Three unpacked reference
        // rows as wide as the region would be 12 MB more.
        AllocationReadings.Least(() => Jbig2Decoder.Decode(stream, width, 1)).ShouldBeLessThan(6_500_000);
    }

    // The text, symbol and refinement cases. Before these were packed (and before generic regions were), a decode held a
    // byte a pixel for the page and again for the region, the symbol or the crop: about 496 MB, 744 MB and 992 MB
    // on an A0 page. An eighth of that is the packed pair or triple, plus row padding and the contexts.

    [Fact]
    public void AnA0PageThroughATextRegion_AllocatesThePageAndTheRegionPacked()
    {
        var symbol = new Jbig2Bitmap(32, 32, 1);
        var placements = new List<Jbig2SymbolBuilder.Placement>();
        for (var row = 0; row < 16; row++)
            for (var column = 0; column < 12; column++)
                placements.Add(new(0, 100 + column * 1000, 200 + row * 1100));

        byte[][] segments =
        [
            Jbig2StreamBuilder.Segment(1, SegmentType.SymbolDictionary, 1, Jbig2SymbolBuilder.SymbolDictionarySegment([symbol])),
            Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateTextRegion, 1,
                Jbig2SymbolBuilder.TextRegionSegment(Width, Height, [symbol], [.. placements]), referredTo: [1]),
        ];

        AssertStreamDecodes(Jbig2StreamBuilder.Stream(segments), 66_000_000, (row, y) =>
        {
            row.Clear();
            var r = (y - 200) / 1100;
            if (y < 200 || r >= 16 || y - 200 - r * 1100 >= 32) return;
            for (var column = 0; column < 12; column++) row.Slice(100 + column * 1000, 32).Fill(1);
        });
    }

    [Fact]
    public void APageSymbol_IsHeldPackedInTheDictionary()
    {
        // A few black runs on a page-sized symbol; every other row is all white, which codes in context 0.
        const int width = SmallWidth, height = SmallHeight;
        static void Fill(Span<byte> row, int y)
        {
            row.Clear();
            if (y is 100 or 101 or 2000 or SmallHeight - 1) row.Slice(1200, 500).Fill(1);
        }

        var symbol = new Jbig2Bitmap(width, height);
        for (var y = 0; y < height; y++) Fill(symbol.Data.AsSpan(y * width, width), y);

        var at = GenericRegionDecoder.NominalAt(0).ToArray();
        var mq = new Jbig2MqEncoder();
        var dh = new Jbig2SymbolBuilder.IntEncoder();
        var dw = new Jbig2SymbolBuilder.IntEncoder();
        var ex = new Jbig2SymbolBuilder.IntEncoder();
        var contexts = new byte[1 << GenericRegionDecoder.ContextBits(0)];
        dh.Encode(mq, height);
        dw.Encode(mq, width);
        for (var y = 0; y < height; y++)
        {
            var white = IsWhite(symbol, y - 2, y);
            for (var x = 0; x < width; x++)
                mq.Encode(contexts, white ? 0 : GenericRegionDecoder.Context(symbol, x, y, 0, at), symbol.Data[y * width + x]);
        }

        dw.EncodeOob(mq);
        ex.Encode(mq, 0);
        ex.Encode(mq, 1);

        byte[] dictionary = [0, 0, .. at.Select(v => (byte)v), 0, 0, 0, 1, 0, 0, 0, 1, .. mq.Flush()];
        byte[][] segments =
        [
            Jbig2StreamBuilder.Segment(1, SegmentType.SymbolDictionary, 1, dictionary),
            Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateTextRegion, 1,
                Jbig2SymbolBuilder.TextRegionSegment(width, height, [symbol], [new(0, 0, 0)]), referredTo: [1]),
        ];

        // The page, the symbol and the text canvas are 1.9 MB each packed; a byte a pixel they would be 46 MB.
        AssertStreamDecodes(Jbig2StreamBuilder.Stream(segments), 12_000_000, Fill, width, height);
    }

    [Fact]
    public void APageRefinement_AllocatesThePageAndACropPacked()
    {
        const int width = SmallWidth, height = SmallHeight;
        static void Fill(Span<byte> row, int y)
        {
            row.Clear();
            if (y is 100 or 101 or 2000 or SmallHeight - 1) row.Slice(1200, 500).Fill(1);
        }

        var target = new Jbig2Bitmap(width, height);
        for (var y = 0; y < height; y++) Fill(target.Data.AsSpan(y * width, width), y);

        // The reference is the page as it stands: all white.
        var reference = new Jbig2PackedBitmap(width, height);
        var at = RefinementRegionDecoder.NominalAt.ToArray();
        var mq = new Jbig2MqEncoder();
        var contexts = new byte[1 << RefinementRegionDecoder.ContextBits(0)];
        for (var y = 0; y < height; y++)
        {
            var white = IsWhite(target, y - 1, y);
            for (var x = 0; x < width; x++)
                mq.Encode(contexts,
                    white ? 0 : RefinementRegionDecoder.Context(target, x, y, reference, x, y, 0, at),
                    target.Data[y * width + x]);
        }

        byte[] data = [.. RegionInfo(width, height), 0x00, .. at.Select(v => (byte)v), .. mq.Flush()];
        // The page and the crop under the region are 1.9 MB each packed; with the region, a byte a pixel would be 46 MB.
        AssertStreamDecodes(
            Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateRefinementRegion, 1, data), 8_000_000, Fill, width, height);
    }

    private static bool IsWhite(Jbig2Bitmap bitmap, int from, int to)
    {
        for (var y = Math.Max(0, from); y <= to; y++)
            if (bitmap.Data.AsSpan(y * bitmap.Width, bitmap.Width).IndexOf((byte)1) >= 0) return false;
        return true;
    }

    private static void AssertDecodes(byte[] segmentData, Action<Span<byte>, int> expected) =>
        AssertStreamDecodes(
            Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateGenericRegion, 1, segmentData), Bound, expected, readings: 3);

    private static void AssertStreamDecodes(
        byte[] stream, long bound, Action<Span<byte>, int> expected, int width = Width, int height = Height, int readings = 1)
    {
        Jbig2Image? page = null;
        var allocated = AllocationReadings.Least(() => page = Jbig2Decoder.Decode(stream, width, height), readings);
        allocated.ShouldBeLessThan(bound);

        const int band = 512;
        var actual = new byte[width * band];
        var row = new byte[width];
        for (var first = 0; first < height; first += band)
        {
            var rows = Math.Min(band, height - first);
            page!.CopyRows(first, rows, actual);
            for (var y = 0; y < rows; y++)
            {
                expected(row, first + y);
                actual.AsSpan(y * width, width).SequenceEqual(row).ShouldBeTrue($"row {first + y}");
            }
        }
    }

    /// <summary>A region information field at the page's corner, operator OR (T.88 §7.4.1).</summary>
    private static byte[] RegionInfo(int width, int height)
    {
        var info = new byte[17];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(info, (uint)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(4), (uint)height);
        return info;
    }
}
