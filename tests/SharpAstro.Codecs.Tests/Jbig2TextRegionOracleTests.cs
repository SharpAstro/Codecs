using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// Text region placement checked against jbig2dec.
/// <para>
/// This is the layer that establishes the §6.4.5 placement rules are right.
/// <c>Jbig2TextRegionTests</c> builds the same streams and decodes them with our
/// own decoder, which proves the encoder and decoder agree and nothing more —
/// both compute the reference corner the same way, so both would be wrong
/// together. jbig2dec computes it independently.
/// </para>
/// <para>
/// The committed jbig2enc fixtures cannot reach here: jbig2enc emits only
/// bottom-left, untransposed, single-strip regions, so seven of the eight
/// corner/transposed combinations have no third-party bytes anywhere.
/// </para>
/// </summary>
public sealed class Jbig2TextRegionOracleTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _out = output;

    [Theory]
    [MemberData(nameof(Jbig2TextRegionTests.Corners), MemberType = typeof(Jbig2TextRegionTests))]
    public void EveryReferenceCorner_AgreesWithJbig2dec(int corner, bool transposed)
    {
        Jbig2Oracle.RequireOrSkip();

        var (segments, expected) = Jbig2TextRegionTests.BuildSegments((ReferenceCorner)corner, transposed);
        var file = Jbig2StreamBuilder.SequentialFile([.. segments,
            Jbig2StreamBuilder.Segment(9, SegmentType.EndOfPage, 1, [])]);

        var raster = Jbig2Oracle.Decode(file);
        _out.WriteLine($"corner {(ReferenceCorner)corner} transposed {transposed}: {file.Length} bytes");

        ShouldMatch(raster.Bits, expected, $"corner {(ReferenceCorner)corner}, transposed {transposed}");
        ShouldMatch(Jbig2Decoder.DecodeFile(file).Bits, expected, "our own decode");
    }

    /// <summary>
    /// Multi-row strips, which change the coded shape rather than just the
    /// geometry: SBSTRIPS &gt; 1 introduces the IAIT field that a single-strip
    /// region never codes at all.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void MultiRowStrips_AgreeWithJbig2dec(int logStrips)
    {
        Jbig2Oracle.RequireOrSkip();

        var (segments, expected) = Jbig2TextRegionTests.BuildSegments(
            ReferenceCorner.TopLeft, transposed: false, logStrips: logStrips);
        var file = Jbig2StreamBuilder.SequentialFile([.. segments,
            Jbig2StreamBuilder.Segment(9, SegmentType.EndOfPage, 1, [])]);

        ShouldMatch(Jbig2Oracle.Decode(file).Bits, expected, $"SBSTRIPS {1 << logStrips}");
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(0)]
    [InlineData(4)]
    public void DsOffset_AgreesWithJbig2dec(int dsOffset)
    {
        Jbig2Oracle.RequireOrSkip();

        var (segments, expected) = Jbig2TextRegionTests.BuildSegments(
            ReferenceCorner.TopLeft, transposed: false, dsOffset: dsOffset);
        var file = Jbig2StreamBuilder.SequentialFile([.. segments,
            Jbig2StreamBuilder.Segment(9, SegmentType.EndOfPage, 1, [])]);

        ShouldMatch(Jbig2Oracle.Decode(file).Bits, expected, $"SBDSOFFSET {dsOffset}");
    }

    /// <summary>
    /// Only the strip-boundary cut is compared. Cut MID-strip (declared 2 of a strip of 3) jbig2dec
    /// finishes the strip it is in and draws the third instance; we stop at the declared count
    /// (Jbig2TextRegionTests covers that). Finishing the strip would need a bound on a strip that
    /// never ends, which a never-dry MQ decoder makes real, so the exact stop is kept.
    /// </summary>
    [Fact]
    public void MoreInstancesCodedThanDeclared_AgreesWithJbig2dec()
    {
        Jbig2Oracle.RequireOrSkip();

        const int declared = 3;
        var (all, exact) = Jbig2TextRegionTests.OverrunStreams(declared);
        var file = Jbig2StreamBuilder.SequentialFile([.. all, Jbig2StreamBuilder.Segment(9, SegmentType.EndOfPage, 1, [])]);
        var expected = Jbig2Decoder.Decode(Jbig2StreamBuilder.Stream(exact), 24, 16);
        var expectedBitmap = new Jbig2Bitmap(24, 16, 0);
        expected.Bits.CopyTo(expectedBitmap.Data);

        ShouldMatch(Jbig2Oracle.Decode(file).Bits, expectedBitmap, $"declared {declared}");
        ShouldMatch(Jbig2Decoder.DecodeFile(file).Bits, expectedBitmap, "our own decode");
    }

    /// <summary>
    /// Codecs #115 audit: a symbol dictionary whose header disagrees with its coded data. jbig2dec does
    /// NOT recover the right picture from either (measured: a blank page for new-symbol overrun, wrong
    /// glyphs for an exported-count mismatch), so tolerating them would hand out wrong pixels. Both stay
    /// refused here. jbig2dec's answer is written to the test output, not asserted: the test pins our
    /// refusal, and a newer jbig2dec must not be able to turn it red or green.
    /// </summary>
    [Theory]
    [InlineData("newOverrun")]
    [InlineData("exportMismatch")]
    public void SymbolDictionaryCountMismatch_WeRefuse(string kind)
    {
        Jbig2Oracle.RequireOrSkip();

        var alphabet = Jbig2TextRegionTests.Alphabet();
        byte[] File(byte[] dictionary) => Jbig2StreamBuilder.SequentialFile(
            Jbig2StreamBuilder.Segment(0, SegmentType.PageInformation, 1, Jbig2StreamBuilder.PageInformation(24, 16)),
            Jbig2StreamBuilder.Segment(1, SegmentType.SymbolDictionary, 1, dictionary),
            Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateTextRegion, 1,
                Jbig2SymbolBuilder.TextRegionSegment(24, 16, alphabet, [new(0, 0, 0), new(1, 6, 0)]), referredTo: [1]),
            Jbig2StreamBuilder.Segment(9, SegmentType.EndOfPage, 1, []));

        var good = Jbig2Decoder.DecodeFile(File(Jbig2SymbolBuilder.SymbolDictionarySegment(alphabet))).Bits.ToArray();
        var bad = File(kind == "newOverrun"
            ? Jbig2SymbolBuilder.SymbolDictionarySegment(alphabet, declaredNew: 2, declaredExported: 2, exportRun: 2)
            : Jbig2SymbolBuilder.SymbolDictionarySegment(alphabet, declaredExported: 2));

        Should.Throw<InvalidDataException>(() => Jbig2Decoder.DecodeFile(bad));

        string theirs;
        try
        {
            var bits = Jbig2Oracle.Decode(bad).Bits;
            theirs = bits.SequenceEqual(good) ? "the correct picture" : "a different picture";
        }
        catch (InvalidOperationException e) { theirs = "a refusal: " + e.Message; }
        _out.WriteLine($"{kind}: jbig2dec gives {theirs}");
    }

    private static void ShouldMatch(ReadOnlySpan<byte> actual, Jbig2Bitmap expected, string what)
    {
        if (actual.SequenceEqual(expected.Data)) return;

        var first = -1;
        for (var i = 0; i < expected.Data.Length && first < 0; i++)
            if (actual[i] != expected.Data[i])
                first = i;

        throw new Shouldly.ShouldAssertException(
            $"{what}: first difference at ({first % expected.Width},{first / expected.Width})\n" +
            "expected:\n" + string.Join('\n', Jbig2StreamBuilder.ToRows(expected.Width, expected.Height, expected.Data)) +
            "\nactual:\n" + string.Join('\n', Jbig2StreamBuilder.ToRows(expected.Width, expected.Height, actual)));
    }
}
