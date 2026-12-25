using System;
using System.Runtime.CompilerServices;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Jbig2;

/// <summary>
/// Generic region decoding procedure — ITU-T T.88 §6.2, arithmetic variant
/// (<c>MMR = 0</c>). Reconstructs a bilevel bitmap one pixel at a time, each
/// decision taken against a context formed from already-decoded neighbours.
/// <para>
/// The context templates are T.88 Figures 4-7 (GBTEMPLATE 0-3). Bit numbering
/// follows those figures: the template cells are numbered in raster order over
/// the <em>nominal</em> layout, MSB first, and each adaptive pixel keeps the bit
/// position of the nominal cell it replaces however far its AT offset moves it.
/// </para>
/// <para>
/// What conformance actually turns on is <b>which pixels a template reads</b> —
/// the set, AT offsets included — not which bit each one lands in. A context
/// value is only an index into adaptive-state slots that all start identical, so
/// permuting the bit positions is a bijection over context values: it preserves
/// which pixels share a slot, and the coded bytes come out unchanged. Verified
/// against jbig2dec, which keeps agreeing with us when two template bits are
/// swapped and disagrees immediately when one template pixel's <em>coordinate</em>
/// changes.
/// </para>
/// <para>
/// The numbering is still written to match the figures exactly, for one real
/// reason beyond tidiness: TPGDON's SLTP decision uses a <em>hard-coded</em>
/// context (0x9B25 and friends below). Those constants name a specific
/// neighbourhood in the spec's numbering, so permuting the real contexts changes
/// which neighbourhood collides with the SLTP slot — a genuine conformance
/// difference, even though it only surfaces on images where that particular
/// neighbourhood occurs.
/// </para>
/// <para>
/// <see cref="Context"/> is the straightforward per-pixel formulation, written to
/// be read against the figures: it re-reads every template neighbour for every
/// pixel. The decode itself slides the context along the row instead
/// (<see cref="DecodeRow"/>): with the nominal AT pixels, each template's cells
/// on one row are a contiguous run of neighbours whose bits sit side by side in
/// the context, MSB on the left, so a row's window is a shift register that
/// takes one new pixel per step. A non-nominal AT pixel is read where it is and
/// written over its nominal cell's bit. The two agree bit for bit
/// (<c>Jbig2GenericRegionTests</c> holds the sliding context against
/// <see cref="Context"/> for every template, nominal and moved AT pixels).
/// </para>
/// <para>
/// The decode keeps only the rows it can still read, in a ring of byte rows, and hands each finished row to an
/// <see cref="IJbig2RowSink"/>: the row itself and as many above as the template and the AT pixels reach, never more
/// than the region has.
/// </para>
/// </summary>
internal static class GenericRegionDecoder
{
    /// <summary>Nominal AT pixel offsets for GBTEMPLATE 0 (T.88 §6.2.5.3): A1..A4 as (x,y) pairs.</summary>
    public static ReadOnlySpan<sbyte> NominalAtTemplate0 => [3, -1, -3, -1, 2, -2, -2, -2];

    /// <summary>Nominal A1 offset for GBTEMPLATE 1.</summary>
    public static ReadOnlySpan<sbyte> NominalAtTemplate1 => [3, -1];

    /// <summary>Nominal A1 offset for GBTEMPLATE 2.</summary>
    public static ReadOnlySpan<sbyte> NominalAtTemplate2 => [2, -1];

    /// <summary>Nominal A1 offset for GBTEMPLATE 3.</summary>
    public static ReadOnlySpan<sbyte> NominalAtTemplate3 => [2, -1];

    // The pseudo-pixel context each template uses for its SLTP decision when
    // TPGDON is on (T.88 §6.2.5.7). These are fixed values, not neighbourhoods:
    // the SLTP bit shares the region's context array but occupies a slot the
    // real templates rarely reach.
    private static ReadOnlySpan<ushort> TypicalPredictionContexts => [0x9B25, 0x0795, 0x00E5, 0x0195];

    /// <summary>Number of context bits (hence the context array size) for each GBTEMPLATE.</summary>
    public static int ContextBits(int template) => template switch
    {
        0 => 16,
        1 => 13,
        2 or 3 => 10,
        _ => throw new ArgumentOutOfRangeException(nameof(template), template, "GBTEMPLATE must be 0..3."),
    };

    /// <summary>The nominal AT offsets for a template, used when a caller has none of its own.</summary>
    public static ReadOnlySpan<sbyte> NominalAt(int template) => template switch
    {
        0 => NominalAtTemplate0,
        1 => NominalAtTemplate1,
        2 => NominalAtTemplate2,
        3 => NominalAtTemplate3,
        _ => throw new ArgumentOutOfRangeException(nameof(template), template, "GBTEMPLATE must be 0..3."),
    };

    /// <summary>
    /// Decodes a generic region of <paramref name="width"/> x <paramref name="height"/>
    /// pixels out of <paramref name="mq"/>.
    /// </summary>
    /// <param name="mq">The region's arithmetic decoder, positioned at the start of its coded data.</param>
    /// <param name="contexts">
    /// Adaptive context storage, at least <c>1 &lt;&lt; ContextBits(template)</c> bytes. Supplied by
    /// the caller because T.88 lets a decoder retain contexts across segments.
    /// </param>
    /// <param name="width">Region width in pixels.</param>
    /// <param name="height">Region height in pixels.</param>
    /// <param name="template">GBTEMPLATE, 0..3.</param>
    /// <param name="typicalPrediction">TPGDON — enables the per-row "same as the row above" shortcut.</param>
    /// <param name="at">
    /// AT pixel offsets as (x,y) sbyte pairs: four pairs for GBTEMPLATE 0, one for 1..3.
    /// </param>
    /// <param name="budget">
    /// The decode's remaining pixel allowance, charged before anything is allocated.
    /// </param>
    public static Jbig2PackedBitmap Decode(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        int width,
        int height,
        int template,
        bool typicalPrediction,
        scoped ReadOnlySpan<sbyte> at,
        Jbig2PixelBudget budget,
        Jbig2RowScratch? scratch = null)
    {
        var sink = new Jbig2PackedSink(width, height);
        Decode(ref mq, contexts, width, height, template, typicalPrediction, at, budget, ref sink, scratch);
        return sink.Bitmap;
    }

    /// <summary>
    /// As <see cref="Decode(ref MqDecoder, Span{byte}, int, int, int, bool, ReadOnlySpan{sbyte}, Jbig2PixelBudget, Jbig2RowScratch?)"/>,
    /// but the rows go to <paramref name="sink"/> from a small ring of byte rows.
    /// </summary>
    public static void Decode<TSink>(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        int width,
        int height,
        int template,
        bool typicalPrediction,
        scoped ReadOnlySpan<sbyte> at,
        Jbig2PixelBudget budget,
        ref TSink sink,
        Jbig2RowScratch? scratch = null)
        where TSink : struct, IJbig2RowSink
    {
        CheckArguments(contexts, template, at);
        budget.Charge(width, height);
        Jbig2Limits.CheckBitmap(width, height);

        var ringRows = RingRows(height, template, at);
        var length = checked(width * ringRows);
        DecodeRows(
            ref mq, contexts, width, height, template, typicalPrediction, at,
            scratch is null ? new byte[length] : scratch.Rows(length), ringRows, ref sink);
    }

    /// <summary>
    /// The rows a decode has to keep: the current one and as many above it as the template's cells and its AT pixels
    /// reach, never more than the region has.
    /// </summary>
    internal static int RingRows(int height, int template, scoped ReadOnlySpan<sbyte> at)
    {
        var reach = template == 3 ? 1 : 2;
        for (var i = 0; i < (template == 0 ? 4 : 1); i++) reach = Math.Max(reach, -at[2 * i + 1]);
        return Math.Min(height, reach + 1);
    }

    private static void CheckArguments(scoped Span<byte> contexts, int template, scoped ReadOnlySpan<sbyte> at)
    {
        var expectedAt = template == 0 ? 8 : 2;
        if (at.Length < expectedAt)
            throw new ArgumentException($"GBTEMPLATE {template} needs {expectedAt / 2} AT pixel(s).", nameof(at));
        if (contexts.Length < 1 << ContextBits(template))
            throw new ArgumentException("Context array too small for this GBTEMPLATE.", nameof(contexts));
    }

    /// <summary>
    /// The one decode loop. Row <c>y</c> lives in slot <c>y % ringRows</c> of <paramref name="ring"/>, so
    /// <paramref name="ringRows"/> must be at least <see cref="RingRows"/> (or the height). Arguments are checked and the
    /// budget is charged by the caller.
    /// </summary>
    internal static void DecodeRows<TSink>(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        int width,
        int height,
        int template,
        bool typicalPrediction,
        scoped ReadOnlySpan<sbyte> at,
        Span<byte> ring,
        int ringRows,
        ref TSink sink)
        where TSink : struct, IJbig2RowSink
    {
        var expectedAt = template == 0 ? 8 : 2;
        var sltpContext = TypicalPredictionContexts[template];
        var ltp = 0;
        var window = Window.Of(template);
        var nominal = at[..expectedAt].SequenceEqual(NominalAt(template));

        // Scratch for a moved AT pixel's row offsets. Allocated here rather than stackalloc'd in DecodeRow: a method with a
        // localloc is not eligible for on-stack replacement, so the JIT compiles the hot loop without profile data.
        var atRows = nominal ? null : new int[4];

        for (var y = 0; y < height; y++)
        {
            var row = ring.Slice(y % ringRows * width, width);

            if (typicalPrediction)
            {
                // SLTP toggles LTP rather than setting it, so a run of identical
                // rows costs one bit at each end of the run and nothing between.
                if (mq.Decode(contexts, sltpContext) != 0) ltp ^= 1;

                if (ltp == 1)
                {
                    // "Typical" row: an exact copy of the one above, with no
                    // pixel decisions coded at all. Row 0 has nothing above it,
                    // so it stays white.
                    if (y > 0) ring.Slice((y - 1) % ringRows * width, width).CopyTo(row);
                    else row.Clear();

                    sink.Row(y, row, repeated: y > 0);
                    continue;
                }
            }

            // A reused slot holds an earlier row, and an AT pixel at or right of the current one must read white.
            row.Clear();
            DecodeRow(ref mq, contexts, ring, ringRows, width, y, window, nominal ? default : at[..expectedAt], atRows);
            sink.Row(y, row, repeated: false);
        }
    }

    /// <summary>
    /// Where a template's cells sit, with its AT pixels at their nominal places: on
    /// the row two above, the neighbours <c>x - Left2 .. x + Right2</c>, whose bits
    /// start at <c>Shift2</c>; on the row above, <c>x - Left1 .. x + Right1</c> from
    /// <c>Shift1</c>; on the current row, the <c>Count0</c> pixels left of x from
    /// bit 0. <c>AtBits</c> are the bits the AT pixels own, in A1, A2, A3, A4 order.
    /// </summary>
    internal readonly record struct Window(
        int Left2, int Right2, int Shift2, int Left1, int Right1, int Shift1, int Count0, int[] AtBits)
    {
        private static readonly Window[] Templates =
        [
            // Figure 4: row -2 is A4 (-2), -1..+1, A3 (+2); row -1 is A2 (-3), -2..+2, A1 (+3).
            new(2, 2, 11, 3, 3, 4, 4, [4, 10, 11, 15]),
            // Figure 5: row -2 is -1..+2; row -1 is -2..+2 then A1 (+3).
            new(1, 2, 9, 2, 3, 3, 3, [3]),
            // Figure 6: row -2 is -1..+1; row -1 is -2..+1 then A1 (+2).
            new(1, 1, 7, 2, 2, 2, 2, [2]),
            // Figure 7: no row -2; row -1 is -3..+1 then A1 (+2).
            new(0, -1, 0, 3, 2, 4, 4, [4]),
        ];

        /// <summary>The window of GBTEMPLATE <paramref name="template"/>, 0..3.</summary>
        public static Window Of(int template) => Templates[template];
    }

    /// <summary>
    /// Decodes row <paramref name="y"/> into its slot of <paramref name="ring"/>, sliding the
    /// template's context along it. With <paramref name="movedAt"/> empty the AT
    /// pixels are nominal and sit inside the windows; otherwise each is read at its
    /// own offset and replaces its nominal cell's bit, as <see cref="Context"/> does.
    /// </summary>
    private static void DecodeRow(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        Span<byte> ring,
        int ringRows,
        int width,
        int y,
        Window window,
        scoped ReadOnlySpan<sbyte> movedAt,
        int[]? atRows)
    {
        var row = ring.Slice(y % ringRows * width, width);
        // A row above the top, or a template that reads no row two above, reads as white.
        ReadOnlySpan<byte> up1 = y >= 1 ? ring.Slice((y - 1) % ringRows * width, width) : default;
        ReadOnlySpan<byte> up2 = y >= 2 && window.Right2 >= 0 ? ring.Slice((y - 2) % ringRows * width, width) : default;

        var mask2 = (1 << (window.Left2 + window.Right2 + 1)) - 1;
        var mask1 = (1 << (window.Left1 + window.Right1 + 1)) - 1;
        var mask0 = (1 << window.Count0) - 1;
        var (right2, right1, shift2, shift1) = (window.Right2, window.Right1, window.Shift2, window.Shift1);

        // Prime each window as it stands one step left of x = 0: everything left of
        // the region is white, so only the pixels from 0 to Right - 1 go in.
        var w2 = 0;
        for (var k = 0; k < right2; k++) w2 = (w2 << 1) | Pixel(up2, k);
        var w1 = 0;
        for (var k = 0; k < right1; k++) w1 = (w1 << 1) | Pixel(up1, k);
        var w0 = 0;

        if (movedAt.IsEmpty)
        {
            for (var x = 0; x < row.Length; x++)
            {
                w2 = ((w2 << 1) | Pixel(up2, x + right2)) & mask2;
                w1 = ((w1 << 1) | Pixel(up1, x + right1)) & mask1;
                var bit = mq.Decode(contexts, (w2 << shift2) | (w1 << shift1) | w0);
                row[x] = (byte)bit;
                w0 = ((w0 << 1) | bit) & mask0;
            }

            return;
        }

        // Where each AT pixel's row starts in the ring, or -1 when it reads white: above the top, or below the current
        // row (not decoded yet; only an invalid stream points there). On the current row the pixels from x on are still
        // the cleared slot's zeros.
        var atBits = window.AtBits;
        var keep = -1;
        for (var i = 0; i < atBits.Length; i++)
        {
            keep &= ~(1 << atBits[i]);
            var sourceY = y + movedAt[2 * i + 1];
            atRows![i] = movedAt[2 * i + 1] <= 0 && sourceY >= 0 ? sourceY % ringRows * width : -1;
        }

        for (var x = 0; x < row.Length; x++)
        {
            w2 = ((w2 << 1) | Pixel(up2, x + right2)) & mask2;
            w1 = ((w1 << 1) | Pixel(up1, x + right1)) & mask1;
            var context = ((w2 << shift2) | (w1 << shift1) | w0) & keep;
            for (var i = 0; i < atBits.Length; i++)
            {
                var atX = x + movedAt[2 * i];
                if (atRows![i] >= 0 && (uint)atX < (uint)width) context |= ring[atRows[i] + atX] << atBits[i];
            }

            var bit = mq.Decode(contexts, context);
            row[x] = (byte)bit;
            w0 = ((w0 << 1) | bit) & mask0;
        }
    }

    /// <summary>A pixel of a row, white past either end of it (T.88 §6.2.5.2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pixel(ReadOnlySpan<byte> row, int x) => (uint)x < (uint)row.Length ? row[x] : 0;

    /// <summary>
    /// Forms the CONTEXT value for the pixel at (<paramref name="x"/>,
    /// <paramref name="y"/>) — T.88 Figures 4-7. Pixels above row 0 or outside
    /// the horizontal bounds read as white.
    /// </summary>
    /// <remarks>
    /// Internal rather than private so the tests can pin each template's bit
    /// assignment directly against the spec figures. An encode/decode round-trip
    /// cannot check any of this — both sides call straight into here, so they
    /// share whatever mistake is made. The external jbig2dec oracle is what
    /// catches a wrong pixel <em>set</em>; the one-hot tests are what pin the
    /// literal spec numbering that TPGDON's hard-coded SLTP contexts depend on.
    /// </remarks>
    internal static int Context<TPixels>(TPixels b, int x, int y, int template, ReadOnlySpan<sbyte> at)
        where TPixels : IJbig2Pixels => template switch
    {
        // Figure 4. Row -2: A4, (-1,0,+1), A3.  Row -1: A2, (-2..+2), A1.  Row 0: (-4..-1).
        0 => (b.Get(x + at[6], y + at[7]) << 15)
           | (b.Get(x - 1, y - 2) << 14)
           | (b.Get(x, y - 2) << 13)
           | (b.Get(x + 1, y - 2) << 12)
           | (b.Get(x + at[4], y + at[5]) << 11)
           | (b.Get(x + at[2], y + at[3]) << 10)
           | (b.Get(x - 2, y - 1) << 9)
           | (b.Get(x - 1, y - 1) << 8)
           | (b.Get(x, y - 1) << 7)
           | (b.Get(x + 1, y - 1) << 6)
           | (b.Get(x + 2, y - 1) << 5)
           | (b.Get(x + at[0], y + at[1]) << 4)
           | (b.Get(x - 4, y) << 3)
           | (b.Get(x - 3, y) << 2)
           | (b.Get(x - 2, y) << 1)
           | b.Get(x - 1, y),

        // Figure 5. Row -2: (-1..+2).  Row -1: (-2..+2), A1.  Row 0: (-3..-1).
        1 => (b.Get(x - 1, y - 2) << 12)
           | (b.Get(x, y - 2) << 11)
           | (b.Get(x + 1, y - 2) << 10)
           | (b.Get(x + 2, y - 2) << 9)
           | (b.Get(x - 2, y - 1) << 8)
           | (b.Get(x - 1, y - 1) << 7)
           | (b.Get(x, y - 1) << 6)
           | (b.Get(x + 1, y - 1) << 5)
           | (b.Get(x + 2, y - 1) << 4)
           | (b.Get(x + at[0], y + at[1]) << 3)
           | (b.Get(x - 3, y) << 2)
           | (b.Get(x - 2, y) << 1)
           | b.Get(x - 1, y),

        // Figure 6. Row -2: (-1..+1).  Row -1: (-2..+1), A1.  Row 0: (-2..-1).
        2 => (b.Get(x - 1, y - 2) << 9)
           | (b.Get(x, y - 2) << 8)
           | (b.Get(x + 1, y - 2) << 7)
           | (b.Get(x - 2, y - 1) << 6)
           | (b.Get(x - 1, y - 1) << 5)
           | (b.Get(x, y - 1) << 4)
           | (b.Get(x + 1, y - 1) << 3)
           | (b.Get(x + at[0], y + at[1]) << 2)
           | (b.Get(x - 2, y) << 1)
           | b.Get(x - 1, y),

        // Figure 7 — a single row of history. Row -1: (-3..+1), A1.  Row 0: (-4..-1).
        3 => (b.Get(x - 3, y - 1) << 9)
           | (b.Get(x - 2, y - 1) << 8)
           | (b.Get(x - 1, y - 1) << 7)
           | (b.Get(x, y - 1) << 6)
           | (b.Get(x + 1, y - 1) << 5)
           | (b.Get(x + at[0], y + at[1]) << 4)
           | (b.Get(x - 4, y) << 3)
           | (b.Get(x - 3, y) << 2)
           | (b.Get(x - 2, y) << 1)
           | b.Get(x - 1, y),

        _ => throw new ArgumentOutOfRangeException(nameof(template), template, "GBTEMPLATE must be 0..3."),
    };

    /// <summary>The SLTP pseudo-context a template uses when TPGDON is on (T.88 §6.2.5.7).</summary>
    internal static int TypicalPredictionContext(int template) => TypicalPredictionContexts[template];
}
