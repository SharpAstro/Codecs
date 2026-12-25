using System.Buffers.Binary;
using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jbig2;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The refinement and text regions decode and compose at one bit a pixel (Codecs #143); these hold them against the
/// per-pixel formulations over a byte-a-pixel raster, on random coded data and random placements.
/// </summary>
public sealed class Jbig2PackedRegionTests
{
    // ---- refinement --------------------------------------------------------------

    private static sbyte[][] AtSets(int template) => template == 1
        ? [[.. RefinementRegionDecoder.NominalAt]]
        :
        [
            [.. RefinementRegionDecoder.NominalAt],
            [1, -1, 0, 0],
            [-3, 0, 2, -2],
            [4, -2, -128, 127],
            [-1, -128, 3, 1],
            [0, 0, -1, -1],
            [2, 1, 1, 1],
        ];

    /// <summary>
    /// Over arbitrary coded bytes, for both templates, nominal and moved AT pixels, offsets of either sign (and at the
    /// ends of <c>int</c>) and references narrower, wider, shorter and taller than the region, the row decode gives what
    /// the per-pixel context gives.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Decode_MatchesThePerPixelContext(int template)
    {
        (int Width, int Height)[] sizes = [(1, 1), (2, 7), (7, 3), (8, 8), (31, 12), (64, 5), (65, 40), (3, 140), (130, 6)];
        var random = new Random(77 + template);
        foreach (var at in AtSets(template))
            foreach (var (width, height) in sizes)
                foreach (var (refWidth, refHeight) in ((int, int)[])[(width, height), (1, 1), (width + 9, height + 4), (Math.Max(1, width - 3), Math.Max(1, height - 2))])
                    foreach (var (dx, dy) in ((int, int)[])[(0, 0), (1, 1), (-2, -3), (5, -1), (-7, 4), (width + 2, height + 2), (-refWidth - 3, -refHeight - 3), (int.MinValue, 0), (0, int.MaxValue), (int.MaxValue, int.MinValue)])
                    {
                        var reference = Noise(random, refWidth, refHeight, random.Next(1, 4));
                        var coded = new byte[width * height / 3 + 32];
                        random.NextBytes(coded);

                        var expected = PerPixel(coded, width, height, template, reference, dx, dy, at);
                        var contexts = new byte[1 << RefinementRegionDecoder.ContextBits(template)];
                        var mq = new MqDecoder(coded);
                        var actual = RefinementRegionDecoder.Decode(
                            ref mq, contexts, width, height, template, reference.Pack(), dx, dy,
                            typicalPrediction: false, at, Jbig2PixelBudget.Unmetered());

                        actual.ToBytes().AsSpan().SequenceEqual(expected.Data).ShouldBeTrue(
                            $"template {template}, AT [{string.Join(",", at)}], {width}x{height} from {refWidth}x{refHeight}, ({dx},{dy})");
                    }
    }

    /// <summary>
    /// A region wider than a chunk of reference columns unpacks them a chunk at a time and carries its template windows
    /// across the joins, so widths on and either side of one and two chunks give what the per-pixel context gives.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Decode_AcrossReferenceChunks_MatchesThePerPixelContext(int template)
    {
        const int chunk = RefinementRegionDecoder.ReferenceChunk;
        var random = new Random(91 + template);
        foreach (var at in AtSets(template).Take(2))
            foreach (var width in (int[])[chunk, chunk + 1, 2 * chunk, 2 * chunk + 37])
                foreach (var (dx, dy) in ((int, int)[])[(0, 0), (3, -1), (-5, 1), (chunk + 1, 0)])
                {
                    var reference = Noise(random, width + 9, 4, random.Next(1, 4));
                    var coded = new byte[width];
                    random.NextBytes(coded);

                    var expected = PerPixel(coded, width, 3, template, reference, dx, dy, at);
                    var contexts = new byte[1 << RefinementRegionDecoder.ContextBits(template)];
                    var mq = new MqDecoder(coded);
                    var actual = RefinementRegionDecoder.Decode(
                        ref mq, contexts, width, 3, template, reference.Pack(), dx, dy,
                        typicalPrediction: false, at, Jbig2PixelBudget.Unmetered());

                    actual.ToBytes().AsSpan().SequenceEqual(expected.Data).ShouldBeTrue(
                        $"template {template}, AT [{string.Join(",", at)}], width {width}, ({dx},{dy})");
                }
    }

    private static Jbig2Bitmap PerPixel(
        byte[] coded, int width, int height, int template, Jbig2Bitmap reference, int dx, int dy, sbyte[] at)
    {
        var contexts = new byte[1 << RefinementRegionDecoder.ContextBits(template)];
        var mq = new MqDecoder(coded);
        var bitmap = new Jbig2Bitmap(width, height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.Data[y * width + x] = (byte)mq.Decode(
                    contexts, RefinementRegionDecoder.Context(bitmap, x, y, reference, x - dx, y - dy, template, at));
        return bitmap;
    }

    /// <summary>
    /// A refinement segment over the page (the reference is what lies under the region) and over an intermediate region
    /// smaller or larger than it, composed with each operator at places that hang off the page; and one that goes to an
    /// intermediate region which a second refinement then corrects.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RefinementSegment_FromThePageOrAnIntermediateRegion(int operatorCode)
    {
        const int pageWidth = 45, pageHeight = 30;
        var op = (CombinationOperator)operatorCode;
        var random = new Random(200 + operatorCode);
        foreach (var template in (int[])[0, 1])
            foreach (var (x, y) in ((int, int)[])[(0, 0), (3, 5), (-6, -4), (38, 22), (100, 2)])
            {
                var background = Noise(random, pageWidth, pageHeight, 2);
                const int width = 17, height = 11;
                var at = (sbyte[])[.. RefinementRegionDecoder.NominalAt];
                var coded = new byte[80];
                random.NextBytes(coded);
                var setUp = Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateGenericRegion, 1,
                    Jbig2StreamBuilder.GenericRegionSegment(background, op: CombinationOperator.Replace));

                // The page under the region, read before anything is written over it.
                var crop = new Jbig2Bitmap(width, height);
                for (var row = 0; row < height; row++)
                    for (var column = 0; column < width; column++)
                        crop.Data[row * width + column] = (byte)background.Get(x + column, y + row);

                Check(
                    [setUp, Refinement(1, SegmentType.ImmediateRefinementRegion, width, height, x, y, op, template, coded)],
                    background, PerPixel(coded, width, height, template, crop, 0, 0, at), x, y, "page");

                foreach (var (iw, ih) in ((int, int)[])[(9, 6), (30, 20)])
                {
                    var intermediate = Noise(random, iw, ih, 2);
                    Check(
                        [
                            setUp,
                            Jbig2StreamBuilder.Segment(1, SegmentType.IntermediateGenericRegion, 1,
                                Jbig2StreamBuilder.GenericRegionSegment(intermediate)),
                            Refinement(2, SegmentType.ImmediateRefinementRegion, width, height, x, y, op, template, coded, [1u]),
                        ],
                        background, PerPixel(coded, width, height, template, intermediate, 0, 0, at), x, y,
                        $"intermediate {iw}x{ih}");

                    var second = new byte[80];
                    random.NextBytes(second);
                    var first = PerPixel(coded, width, height, template, intermediate, 0, 0, at);
                    Check(
                        [
                            setUp,
                            Jbig2StreamBuilder.Segment(1, SegmentType.IntermediateGenericRegion, 1,
                                Jbig2StreamBuilder.GenericRegionSegment(intermediate)),
                            Refinement(2, SegmentType.IntermediateRefinementRegion, width, height, x, y, op, template, coded, [1u]),
                            Refinement(3, SegmentType.ImmediateRefinementRegion, width, height, x, y, op, template, second, [2u]),
                        ],
                        background, PerPixel(second, width, height, template, first, 0, 0, at), x, y, $"twice from {iw}x{ih}");
                }

                void Check(byte[][] segments, Jbig2Bitmap under, Jbig2Bitmap region, int px, int py, string what)
                {
                    var expected = new Jbig2Bitmap(pageWidth, pageHeight);
                    under.Data.CopyTo(expected.Data, 0);
                    expected.Combine(region, px, py, op);
                    var page = Jbig2Decoder.Decode(Jbig2StreamBuilder.Stream(segments), pageWidth, pageHeight);
                    page.Bits.SequenceEqual(expected.Data).ShouldBeTrue($"{what}, {op}, template {template}, ({x},{y})");
                }
            }
    }

    private static byte[] Refinement(
        uint number, SegmentType type, int width, int height, int x, int y, CombinationOperator op, int template,
        byte[] coded, uint[]? referredTo = null)
    {
        var info = new byte[17];
        BinaryPrimitives.WriteInt32BigEndian(info, width);
        BinaryPrimitives.WriteInt32BigEndian(info.AsSpan(4), height);
        BinaryPrimitives.WriteInt32BigEndian(info.AsSpan(8), x);
        BinaryPrimitives.WriteInt32BigEndian(info.AsSpan(12), y);
        info[16] = (byte)op;
        byte[] at = template == 0 ? [.. RefinementRegionDecoder.NominalAt.ToArray().Select(v => (byte)v)] : [];
        return Jbig2StreamBuilder.Segment(number, type, 1, [.. info, (byte)template, .. at, .. coded], referredTo);
    }

    // ---- text regions ------------------------------------------------------------

    /// <summary>
    /// Every reference corner, transposed or not, every symbol operator, both default pixels, strips, symbols hanging off
    /// every side of the region and per-instance refinement, composed onto a noisy page with each external operator,
    /// against the same composition written out here.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void TextRegion_MatchesTheByteAPixelComposition(int cornerCode, bool transposed)
    {
        var corner = (ReferenceCorner)cornerCode;
        var random = new Random(cornerCode * 2 + (transposed ? 1 : 0));
        var symbols = Glyphs(random, 7);
        const int pageWidth = 90, pageHeight = 61, regionX = 3, regionY = 2;
        var background = Noise(random, pageWidth, pageHeight, 3);

        foreach (var symbolOp in (CombinationOperator[])[CombinationOperator.Or, CombinationOperator.And, CombinationOperator.Xor, CombinationOperator.Xnor])
            foreach (byte defaultPixel in (byte[])[0, 1])
            {
                var width = random.Next(20, 85);
                var height = random.Next(15, 55);
                var refine = random.Next(2) == 0;
                var external = (CombinationOperator)random.Next(5);
                var logStrips = random.Next(3) == 0 ? 2 : 0;

                var placements = new List<Jbig2SymbolBuilder.Placement>();
                for (var i = 0; i < 40; i++)
                {
                    var id = random.Next(symbols.Length);
                    var refined = refine && random.Next(3) == 0
                        ? Noise(random, symbols[id].Width, symbols[id].Height, 2)
                        : null;
                    // S runs along the strip and T across it: well past both ends, so symbols hang off every side.
                    var (sEnd, tEnd) = transposed ? (height, width) : (width, height);
                    placements.Add(new(id, random.Next(-45, sEnd + 45), random.Next(-15, tEnd + 15), refined));
                }

                var expected = new Jbig2Bitmap(width, height, defaultPixel);
                foreach (var group in placements.GroupBy(p => p.T / (1 << logStrips) * (1 << logStrips)).OrderBy(g => g.Key))
                    foreach (var p in group)
                    {
                        var symbol = p.Refined ?? symbols[p.Id];
                        var right = corner is ReferenceCorner.TopRight or ReferenceCorner.BottomRight;
                        var bottom = corner is ReferenceCorner.BottomLeft or ReferenceCorner.BottomRight;
                        var (sx, sy) = transposed ? (p.T, p.S) : (p.S, p.T);
                        expected.Combine(symbol, right ? sx - symbol.Width + 1 : sx, bottom ? sy - symbol.Height + 1 : sy, symbolOp);
                    }

                var page = new Jbig2Bitmap(pageWidth, pageHeight);
                background.Data.CopyTo(page.Data, 0);
                page.Combine(expected, regionX, regionY, external);

                var text = Jbig2SymbolBuilder.TextRegionSegment(
                    width, height, symbols, [.. placements], corner, transposed, logStrips,
                    combination: symbolOp, defaultPixel: defaultPixel, x: regionX, y: regionY, external: external);
                var stream = Jbig2StreamBuilder.Stream(
                    Jbig2StreamBuilder.Segment(0, SegmentType.ImmediateGenericRegion, 1,
                        Jbig2StreamBuilder.GenericRegionSegment(background, op: CombinationOperator.Replace)),
                    Jbig2StreamBuilder.Segment(1, SegmentType.SymbolDictionary, 1,
                        Jbig2SymbolBuilder.SymbolDictionarySegment(symbols)),
                    Jbig2StreamBuilder.Segment(2, SegmentType.ImmediateTextRegion, 1, text, referredTo: [1]));

                Jbig2Decoder.Decode(stream, pageWidth, pageHeight).Bits.SequenceEqual(page.Data).ShouldBeTrue(
                    $"{corner}, transposed {transposed}, {symbolOp} default {defaultPixel}, external {external}, refine {refine}");
            }
    }

    /// <summary>A dictionary whose symbols are composed from several instances, some of them refined, then stamped.</summary>
    [Fact]
    public void AggregateSymbols_AreComposedAndRefinedAsTheByteComposition()
    {
        var random = new Random(9);
        var imported = Glyphs(random, 5);
        var alphabet = new List<Jbig2Bitmap>(imported);
        var aggregates = new List<Jbig2SymbolBuilder.Aggregate>();
        foreach (var height in (int[])[4, 9, 9, 17, 17])
        {
            var width = random.Next(3, 40);
            var parts = new List<Jbig2SymbolBuilder.Placement>();
            for (var i = 0; i < random.Next(2, 7); i++)
            {
                var id = random.Next(alphabet.Count);
                var refined = random.Next(3) == 0 ? Noise(random, alphabet[id].Width, alphabet[id].Height, 2) : null;
                parts.Add(new(id, random.Next(-8, width + 3), random.Next(-5, height + 3), refined));
            }

            var symbol = new Jbig2Bitmap(width, height);
            foreach (var part in parts.OrderBy(p => p.T))
                symbol.Combine(part.Refined ?? alphabet[part.Id], part.S, part.T, CombinationOperator.Or);
            alphabet.Add(symbol);
            aggregates.Add(new(width, height, [.. parts]));
        }

        var made = alphabet.Skip(imported.Length).ToArray();
        const int pageWidth = 200, pageHeight = 40;
        var expected = new Jbig2Bitmap(pageWidth, pageHeight);
        var placements = new List<Jbig2SymbolBuilder.Placement>();
        for (var i = 0; i < made.Length; i++)
        {
            placements.Add(new(i, i * 40, 3));
            expected.Combine(made[i], i * 40, 3, CombinationOperator.Or);
        }

        var stream = Jbig2StreamBuilder.Stream(
            Jbig2StreamBuilder.Segment(1, SegmentType.SymbolDictionary, 1,
                Jbig2SymbolBuilder.SymbolDictionarySegment(imported)),
            Jbig2StreamBuilder.Segment(2, SegmentType.SymbolDictionary, 1,
                Jbig2SymbolBuilder.AggregateSymbolDictionarySegment(imported, [.. aggregates]), referredTo: [1]),
            Jbig2StreamBuilder.Segment(3, SegmentType.ImmediateTextRegion, 1,
                Jbig2SymbolBuilder.TextRegionSegment(pageWidth, pageHeight, made, [.. placements]), referredTo: [2]));

        Jbig2Decoder.Decode(stream, pageWidth, pageHeight).Bits.SequenceEqual(expected.Data).ShouldBeTrue();
    }

    private static Jbig2Bitmap[] Glyphs(Random random, int count) =>
    [
        .. Enumerable.Range(0, count)
            .Select(_ => Noise(random, random.Next(1, 40), random.Next(1, 13), 2))
            .OrderBy(g => g.Height),
    ];

    /// <summary>A raster with about one pixel in <paramref name="oneIn"/> black.</summary>
    private static Jbig2Bitmap Noise(Random random, int width, int height, int oneIn)
    {
        var bitmap = new Jbig2Bitmap(width, height);
        for (var i = 0; i < bitmap.Data.Length; i++) bitmap.Data[i] = (byte)(random.Next(oneIn) == 0 ? 1 : 0);
        return bitmap;
    }
}
