using System;
using System.IO;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Jbig2;

/// <summary>Where a symbol's placement coordinate sits on the symbol (T.88 §6.4.5, REFCORNER).</summary>
internal enum ReferenceCorner
{
    BottomLeft = 0,
    TopLeft = 1,
    BottomRight = 2,
    TopRight = 3,
}

/// <summary>Everything §6.4 needs that is not the coded data itself.</summary>
/// <param name="Width">SBW, the region width.</param>
/// <param name="Height">SBH, the region height.</param>
/// <param name="Instances">SBNUMINSTANCES — how many symbol placements the region holds.</param>
/// <param name="Strips">SBSTRIPS, the vertical quantisation of the T coordinate.</param>
/// <param name="DefaultPixel">SBDEFPIXEL, the colour the region starts as.</param>
/// <param name="Combination">SBCOMBOP, how each symbol merges into the region.</param>
/// <param name="Corner">SBREFCORNER.</param>
/// <param name="Transposed">SBTRANSPOSED — strips run down the page rather than across.</param>
/// <param name="DsOffset">SBDSOFFSET, added to every inter-symbol gap.</param>
/// <param name="Refine">SBREFINE — instances may carry a per-placement refinement.</param>
/// <param name="RefinementTemplate">SBRTEMPLATE.</param>
internal readonly record struct TextRegionParameters(
    int Width,
    int Height,
    int Instances,
    int Strips,
    byte DefaultPixel,
    CombinationOperator Combination,
    ReferenceCorner Corner,
    bool Transposed,
    int DsOffset,
    bool Refine,
    int RefinementTemplate);

/// <summary>
/// Text region decoding — ITU-T T.88 §6.4. A text region is a <em>layout</em>:
/// it carries no pixels of its own, only instructions for stamping symbols from
/// a dictionary onto a blank region.
/// <para>
/// The layout is coded as horizontal strips. Each strip has a T coordinate
/// (vertical, quantised by SBSTRIPS) and then a run of symbols along S
/// (horizontal), each given as a delta from the last. That is the whole trick
/// behind JBIG2's compression of scanned text: a page of prose becomes a
/// dictionary of a few hundred glyph bitmaps plus a few thousand small integers.
/// </para>
/// <para>
/// Every number here comes from an <see cref="ArithIntDecoder"/> — one per field,
/// as T.88 names them (IADT, IAFS, IADS, IAIT, IARI, IARDW…), because each
/// field's values have their own distribution and sharing contexts between them
/// would cost compression.
/// </para>
/// </summary>
internal static class TextRegionDecoder
{
    /// <summary>The per-field integer decoders a text region needs, kept together so a symbol dictionary can share them.</summary>
    internal sealed class Fields
    {
        public ArithIntDecoder Dt { get; } = new();
        public ArithIntDecoder Fs { get; } = new();
        public ArithIntDecoder Ds { get; } = new();
        public ArithIntDecoder It { get; } = new();
        public ArithIntDecoder Ri { get; } = new();
        public ArithIntDecoder Rdw { get; } = new();
        public ArithIntDecoder Rdh { get; } = new();
        public ArithIntDecoder Rdx { get; } = new();
        public ArithIntDecoder Rdy { get; } = new();
    }

    /// <summary>
    /// The number of bits a symbol ID occupies (T.88 §6.4.5): just enough to
    /// count the dictionary. A one-symbol dictionary is ZERO bits, so its ID codes nothing
    /// (ceil(log2(1)) = 0, as jbig2dec and pdfium read it): an Internet Archive scan mask
    /// codes its text regions that way, and reading one bit instead desynchronised every
    /// later number (Codecs #115). The Huffman variants, which are refused, are the ones
    /// that need at least one bit.
    /// </summary>
    public static int SymbolCodeLength(int symbolCount)
    {
        var bits = 0;
        while (1 << bits < symbolCount) bits++;
        return bits;
    }

    /// <summary>
    /// Decodes a text region into a fresh bitmap (T.88 §6.4.5). Decoding stops once
    /// SBNUMINSTANCES instances are placed: a region that codes more than it declared
    /// stops at the declared count and its extra data is ignored (Codecs #115). jbig2dec
    /// agrees when the count ends at a strip boundary; mid-strip it finishes the strip.
    /// </summary>
    /// <param name="mq">The arithmetic decoder, positioned at the region's coded data.</param>
    /// <param name="p">The region parameters, read from the segment header.</param>
    /// <param name="symbols">SBSYMS, the dictionary this region draws from.</param>
    /// <param name="fields">Per-field integer decoders; a caller may reuse them across calls that share state.</param>
    /// <param name="idContexts">Adaptive contexts for the symbol ID tree (A.3).</param>
    /// <param name="refinementContexts">Adaptive contexts for per-instance refinement, when SBREFINE is set.</param>
    /// <param name="refinementAt">SBRAT, the refinement AT pixels.</param>
    /// <param name="budget">
    /// The decode's remaining pixel allowance, charged for the region canvas and
    /// again by each per-instance refinement.
    /// </param>
    public static Jbig2PackedBitmap Decode(
        ref MqDecoder mq,
        TextRegionParameters p,
        Jbig2PackedBitmap[] symbols,
        Fields fields,
        scoped Span<byte> idContexts,
        scoped Span<byte> refinementContexts,
        scoped ReadOnlySpan<sbyte> refinementAt,
        Jbig2PixelBudget budget,
        Jbig2RowScratch? scratch = null)
    {
        budget.Charge(p.Width, p.Height);
        var region = new Jbig2PackedBitmap(p.Width, p.Height);
        if (p.DefaultPixel != 0) region.Fill(black: true);
        if (p.Refine) scratch ??= new Jbig2RowScratch();
        var codeLength = SymbolCodeLength(symbols.Length);

        // §6.4.5 step 1: the first strip's T is coded as a negative offset, so
        // that a region whose content starts at the top costs nothing to say.
        var stript = -Require(fields.Dt.Decode(ref mq), "IADT") * p.Strips;
        var firsts = 0;
        var instances = 0;

        while (instances < p.Instances)
        {
            stript += Require(fields.Dt.Decode(ref mq), "IADT") * p.Strips;

            // The first symbol of a strip is placed relative to the previous
            // strip's first symbol, the rest relative to their left neighbour.
            firsts += Require(fields.Fs.Decode(ref mq), "IAFS");
            var curs = firsts;

            while (true)
            {
                // With one strip there is no room for a within-strip offset, so
                // T.88 skips coding it entirely rather than coding a zero.
                var curt = p.Strips == 1 ? 0 : Require(fields.It.Decode(ref mq), "IAIT");
                var t = stript + curt;

                var id = ArithIntDecoder.DecodeId(ref mq, idContexts, codeLength);
                if ((uint)id >= (uint)symbols.Length)
                    throw new InvalidDataException($"JBIG2: text region names symbol {id} of {symbols.Length}.");

                var symbol = symbols[id];
                if (p.Refine && fields.Ri.Decode(ref mq) is var ri and not 0)
                {
                    if (ri == ArithIntDecoder.OutOfBand)
                        throw new InvalidDataException("JBIG2: unexpected OOB in a text region refinement flag.");

                    symbol = RefineInstance(ref mq, p, fields, symbol, refinementContexts, refinementAt, budget, scratch!);
                }

                curs = PlaceSymbol(region, symbol, p, curs, t);
                instances++;

                // Codecs #115: a region may code more instances than SBNUMINSTANCES
                // declares. Stop at the declared count and keep the region built so far
                // (jbig2dec agrees at a strip boundary). A region whose data runs out
                // BEFORE the count is decoded from the 0xFF-padded tail, as before, and
                // fails only if that yields an invalid value.
                if (instances >= p.Instances) return region;

                // OOB on IADS is how a strip says it has no more symbols.
                var ids = fields.Ds.Decode(ref mq);
                if (ids == ArithIntDecoder.OutOfBand) break;

                curs += ids + p.DsOffset;
            }
        }

        return region;
    }

    /// <summary>
    /// §6.4.11: one instance may carry its own refinement, correcting the
    /// dictionary symbol for this placement only. The size delta is split across
    /// both edges, which is why the reference offset picks up half of it.
    /// </summary>
    private static Jbig2PackedBitmap RefineInstance(
        ref MqDecoder mq,
        TextRegionParameters p,
        Fields fields,
        Jbig2PackedBitmap symbol,
        scoped Span<byte> refinementContexts,
        scoped ReadOnlySpan<sbyte> refinementAt,
        Jbig2PixelBudget budget,
        Jbig2RowScratch scratch)
    {
        var rdw = Require(fields.Rdw.Decode(ref mq), "IARDW");
        var rdh = Require(fields.Rdh.Decode(ref mq), "IARDH");
        var rdx = Require(fields.Rdx.Decode(ref mq), "IARDX");
        var rdy = Require(fields.Rdy.Decode(ref mq), "IARDY");

        var width = symbol.Width + rdw;
        var height = symbol.Height + rdh;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"JBIG2: refined text instance has non-positive size {width}x{height}.");

        return RefinementRegionDecoder.Decode(
            ref mq, refinementContexts, width, height, p.RefinementTemplate, symbol,
            FloorHalf(rdw) + rdx, FloorHalf(rdh) + rdy,
            typicalPrediction: false, refinementAt, budget, scratch);
    }

    /// <summary>
    /// Stamps one symbol and returns the advanced S coordinate (§6.4.5 step 3c).
    /// <para>
    /// The order matters and is easy to get subtly wrong: for a right-hand
    /// reference corner S advances <em>before</em> the symbol is placed, so that S
    /// names the symbol's right edge; for a left-hand corner it advances after.
    /// Either way the next symbol's gap is measured from the edge just passed.
    /// </para>
    /// </summary>
    private static int PlaceSymbol(Jbig2PackedBitmap region, Jbig2PackedBitmap symbol, TextRegionParameters p, int curs, int t)
    {
        var w = symbol.Width;
        var h = symbol.Height;

        // Transposed strips run down the page, so S measures vertically and the
        // symbol's height is what advances it.
        var extent = p.Transposed ? h : w;
        var advanceFirst = p.Transposed
            ? p.Corner is ReferenceCorner.BottomLeft or ReferenceCorner.BottomRight
            : p.Corner is ReferenceCorner.TopRight or ReferenceCorner.BottomRight;

        if (advanceFirst) curs += extent - 1;

        var s = curs;
        var (x, y) = p.Transposed
            ? (p.Corner is ReferenceCorner.TopRight or ReferenceCorner.BottomRight ? t - w + 1 : t,
               p.Corner is ReferenceCorner.BottomLeft or ReferenceCorner.BottomRight ? s - h + 1 : s)
            : (p.Corner is ReferenceCorner.TopRight or ReferenceCorner.BottomRight ? s - w + 1 : s,
               p.Corner is ReferenceCorner.BottomLeft or ReferenceCorner.BottomRight ? t - h + 1 : t);

        region.Combine(symbol, x, y, p.Combination);

        return advanceFirst ? curs : curs + extent - 1;
    }

    /// <summary>Floor division by two that keeps working for negative deltas, which <c>/ 2</c> does not.</summary>
    private static int FloorHalf(int value) => value >> 1;

    private static int Require(int value, string field) => value != ArithIntDecoder.OutOfBand
        ? value
        : throw new InvalidDataException($"JBIG2: unexpected OOB decoding {field} in a text region.");
}
