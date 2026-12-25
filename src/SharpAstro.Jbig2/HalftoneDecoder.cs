using System;
using System.IO;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Jbig2;

/// <summary>
/// Pattern dictionaries and halftone regions — ITU-T T.88 §6.6 and §6.7.
/// <para>
/// A halftone region is how JBIG2 stores a <em>photograph</em> in a bilevel
/// format. The page is treated as a coarse grid of cells; each cell holds a small
/// integer, its grey level; and each grey level has a fixed dither pattern in a
/// pattern dictionary. Decoding is therefore two unrelated steps — recover the
/// grid of numbers, then stamp the matching pattern for each — and neither looks
/// anything like the text path.
/// </para>
/// <para>
/// The grid of numbers is itself coded as bilevel images: one generic region per
/// bit of the grey value, most significant first, Gray-coded so that adjacent
/// levels differ in one plane. That is the trick that makes the planes
/// compressible at all — a smooth gradient would otherwise flip every bit of the
/// value at each step.
/// </para>
/// </summary>
internal static class HalftoneDecoder
{
    /// <summary>
    /// AT pixels for a pattern dictionary's collective bitmap (T.88 §6.7.5). A1
    /// reaches back exactly one pattern width, so each pattern is predicted from
    /// the one before it rather than from its own left edge.
    /// </summary>
    public static sbyte[] CollectiveAt(int patternWidth) =>
        [(sbyte)-patternWidth, 0, -3, -1, 2, -2, -2, -2];

    /// <summary>AT pixels for a grey-code bitplane (T.88 §C.5).</summary>
    public static sbyte[] GrayscaleAt(int template) =>
        [(sbyte)(template <= 1 ? 3 : 2), -1, -3, -1, 2, -2, -2, -2];

    /// <summary>
    /// Decodes a pattern dictionary (T.88 §6.7.5): a single wide generic region
    /// holding every pattern side by side, then sliced up.
    /// </summary>
    /// <param name="mq">The arithmetic decoder, positioned at the collective bitmap's data.</param>
    /// <param name="patternWidth">HDPW.</param>
    /// <param name="patternHeight">HDPH.</param>
    /// <param name="maxIndex">GRAYMAX — the dictionary holds one more pattern than this.</param>
    /// <param name="template">HDTEMPLATE.</param>
    /// <param name="budget">The decode's remaining pixel allowance.</param>
    public static Jbig2PackedBitmap[] DecodePatternDictionary(
        ref MqDecoder mq, int patternWidth, int patternHeight, int maxIndex, int template,
        Jbig2PixelBudget budget)
    {
        var count = maxIndex + 1;
        var contexts = new byte[1 << GenericRegionDecoder.ContextBits(template)];

        // Each row of the collective bitmap is cut into the patterns' rows as it is decoded; a halftone region stamps
        // each pattern many times.
        var patterns = new Jbig2PackedBitmap[count];
        var sink = new CollectiveSink(patterns, patternWidth, patternHeight);
        GenericRegionDecoder.Decode(
            ref mq, contexts, count * patternWidth, patternHeight, template,
            typicalPrediction: false, CollectiveAt(patternWidth), budget, ref sink);

        return patterns;
    }

    private readonly struct CollectiveSink(Jbig2PackedBitmap[] patterns, int width, int height) : IJbig2RowSink
    {
        public void Row(int y, ReadOnlySpan<byte> pixels, bool repeated)
        {
            for (var i = 0; i < patterns.Length; i++)
                (patterns[i] ??= new Jbig2PackedBitmap(width, height)).PackRow(y, pixels.Slice(i * width, width));
        }
    }

    /// <summary>Everything §6.6 needs beyond the coded data and the pattern dictionary.</summary>
    /// <param name="Width">HBW, the region width.</param>
    /// <param name="Height">HBH, the region height.</param>
    /// <param name="GridWidth">HGW, cells across.</param>
    /// <param name="GridHeight">HGH, cells down.</param>
    /// <param name="GridX">HGX, the grid origin in 1/256 pixel units.</param>
    /// <param name="GridY">HGY, likewise.</param>
    /// <param name="VectorX">HRX, the grid's step vector in 1/256 pixel units.</param>
    /// <param name="VectorY">HRY, likewise.</param>
    /// <param name="Template">HTEMPLATE, the generic template each bitplane uses.</param>
    /// <param name="DefaultPixel">HDEFPIXEL.</param>
    /// <param name="Combination">HCOMBOP.</param>
    internal readonly record struct HalftoneParameters(
        int Width,
        int Height,
        int GridWidth,
        int GridHeight,
        int GridX,
        int GridY,
        int VectorX,
        int VectorY,
        int Template,
        byte DefaultPixel,
        CombinationOperator Combination);

    /// <summary>Decodes a halftone region (T.88 §6.6.5).</summary>
    /// <param name="mq">The arithmetic decoder, positioned at the grey-scale bitplanes.</param>
    /// <param name="p">The region parameters, read from the segment header.</param>
    /// <param name="patterns">The dither patterns from the pattern dictionary this region names.</param>
    /// <param name="budget">The decode's remaining pixel allowance.</param>
    public static Jbig2PackedBitmap DecodeHalftoneRegion(
        ref MqDecoder mq, HalftoneParameters p, Jbig2PackedBitmap[] patterns, Jbig2PixelBudget budget)
    {
        if (patterns.Length == 0)
            throw new InvalidDataException("JBIG2: halftone region refers to an empty pattern dictionary.");

        budget.Charge(p.Width, p.Height);
        var region = new Jbig2PackedBitmap(p.Width, p.Height);
        if (p.DefaultPixel != 0) region.Fill(black: true);
        var grey = DecodeGrayscale(ref mq, p.GridWidth, p.GridHeight, patterns.Length, p.Template, budget);

        for (var m = 0; m < p.GridHeight; m++)
        {
            for (var n = 0; n < p.GridWidth; n++)
            {
                // §6.6.5.1. The grid is a lattice, not a rectangle: (HRX, HRY) is
                // a vector, so a dither grid can be rotated or sheared relative to
                // the page. Coordinates are in 1/256 pixel units throughout, hence
                // the shift rather than a division.
                var x = p.GridX + m * p.VectorY + n * p.VectorX;
                var y = p.GridY + m * p.VectorX - n * p.VectorY;

                var level = grey[m * p.GridWidth + n];
                if ((uint)level >= (uint)patterns.Length)
                    throw new InvalidDataException(
                        $"JBIG2: halftone grey level {level} exceeds the {patterns.Length}-pattern dictionary.");

                region.Combine(patterns[level], x >> 8, y >> 8, p.Combination);
            }
        }

        return region;
    }

    /// <summary>
    /// The grey-scale image decoding procedure of T.88 Annex C.5: one generic
    /// region per bitplane, most significant first, each XOR-ed with the plane
    /// above it to undo the Gray coding.
    /// </summary>
    /// <returns>One byte a cell: GRAYMAX is at most 255, so there are at most eight planes.</returns>
    private static byte[] DecodeGrayscale(
        ref MqDecoder mq, int width, int height, int levels, int template, Jbig2PixelBudget budget)
    {
        var planes = 0;
        while (1 << planes < levels) planes++;
        planes = Math.Max(planes, 1);

        var contexts = new byte[1 << GenericRegionDecoder.ContextBits(template)];
        var at = GrayscaleAt(template);
        var ringRows = GenericRegionDecoder.RingRows(height, template, at);

        // The caller has already bounded the grid by Jbig2Limits.MaxHalftoneGridCells,
        // which is what keeps this product inside int and the array (one byte a cell)
        // proportionate. The planes share one ring of rows.
        var values = new byte[checked(width * height)];
        var ring = new byte[checked(width * ringRows)];

        for (var bit = planes - 1; bit >= 0; bit--)
        {
            budget.Charge(width, height);
            var sink = new GrayPlaneSink(values, width, bit);
            GenericRegionDecoder.DecodeRows(
                ref mq, contexts, width, height, template, typicalPrediction: false, at, ring, ringRows, ref sink);
        }

        return values;
    }

    /// <summary>
    /// Adds one plane's row to the cells. C.5: every plane but the first is coded relative to the one above, and that
    /// one's decoded bit is the bit of the cell above this plane's (zero for the first plane), so the XOR with it is what
    /// turns Gray code back into binary.
    /// </summary>
    private struct GrayPlaneSink(byte[] values, int width, int bit) : IJbig2RowSink
    {
        public readonly void Row(int y, ReadOnlySpan<byte> pixels, bool repeated)
        {
            var cells = values.AsSpan(y * width, width);
            for (var i = 0; i < cells.Length; i++)
                cells[i] |= (byte)((pixels[i] ^ ((cells[i] >> (bit + 1)) & 1)) << bit);
        }
    }
}
