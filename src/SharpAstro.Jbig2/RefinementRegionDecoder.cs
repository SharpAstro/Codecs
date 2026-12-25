using System;
using System.Runtime.CompilerServices;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Jbig2;

/// <summary>
/// Generic refinement region decoding — ITU-T T.88 §6.3. Reconstructs a bitmap
/// as a set of corrections to a <em>reference</em> bitmap rather than from
/// scratch, which is what lets a lossy page be upgraded to lossless by a second,
/// much cheaper pass.
/// <para>
/// The shape mirrors <see cref="GenericRegionDecoder"/>: one arithmetic decision
/// per pixel, taken against a context built from already-decoded neighbours. The
/// difference is where those neighbours come from — a refinement template reads
/// a few pixels of the bitmap being built <em>and</em> a block of the reference,
/// offset by (<c>GRREFERENCEDX</c>, <c>GRREFERENCEDY</c>). A pixel whose
/// reference neighbourhood is uniform is nearly always the same as the
/// reference, so those decisions cost almost nothing.
/// </para>
/// <para>
/// The same caveat as the generic templates applies, for the same reason: what
/// conformance turns on is <b>which pixels the template reads</b>, not which bit
/// each lands in — permuting the bit positions is a bijection over context
/// values and leaves the coded bytes unchanged. The numbering below still
/// follows T.88 Figures 12-15, because TPGRON's SLTP decision uses hard-coded
/// contexts that name a specific neighbourhood in the spec's numbering.
/// </para>
/// <para>
/// <b>TPGRON is refused.</b> Everything else here is confirmed against jbig2dec
/// — both templates, six reference/target relationships, and moved AT pixels —
/// but with TPGRON on, this decoder and jbig2dec part company. What is known,
/// from measurement rather than assumption:
/// </para>
/// <list type="bullet">
/// <item>GRTEMPLATE 1 never agrees. Sweeping <em>all 1024</em> possible SLTP
/// context values produced no agreeing candidate, so the SLTP constant is not
/// the cause — something about how the skip itself applies is.</item>
/// <item>GRTEMPLATE 0 agrees on five of six relationships and desynchronises
/// part-way down the sixth, which rules out a simple constant just as
/// firmly.</item>
/// <item>jbig2dec emits no diagnostic either way, so there is no evidence about
/// which side is wrong — and no second oracle available to break the tie.</item>
/// </list>
/// <para>
/// So the flag throws. Partial credit is the wrong instinct here: "agrees on
/// five of six" describes a decoder that silently corrupts the sixth, and a
/// caller cannot tell which one it has. TPGRON is an encoder's option, never a
/// requirement, so refusing it costs strictly less than getting it wrong.
/// </para>
/// <para>
/// The reference is a packed bitmap, read through three unpacked rows that cover the region's columns (the rows the
/// template needs, around <c>ry - 1</c> to <c>ry + 1</c>), at most <see cref="ReferenceChunk"/> columns of them at a
/// time: a region one or two rows high and millions of pixels wide must not hold four bytes a pixel. The output rows are decoded in a ring of byte rows and handed
/// to an <see cref="IJbig2RowSink"/>, as <see cref="GenericRegionDecoder"/> does. Each template row is a run of
/// neighbours, so its context bits slide as a shift register. A moved A1 is read from the output ring and a moved A2
/// from the reference by itself. <see cref="Context"/> is the per-pixel formulation the tests hold it against.
/// </para>
/// </summary>
internal static class RefinementRegionDecoder
{
    /// <summary>
    /// Nominal AT offsets for GRTEMPLATE 0 (T.88 §6.3.5.3): A1 in the bitmap
    /// being decoded and A2 in the reference, both at (-1, -1). GRTEMPLATE 1 has
    /// no adaptive pixels at all.
    /// </summary>
    public static ReadOnlySpan<sbyte> NominalAt => [-1, -1, -1, -1];

    /// <summary>
    /// The most columns of the reference unpacked at once, so the three rows take at most 192 KB. A region no wider (any
    /// real page) keeps them from one output row to the next; a wider one unpacks them again a chunk at a time, which
    /// costs little beside its decisions.
    /// </summary>
    internal const int ReferenceChunk = 1 << 16;

    // T.88 §6.3.5.6: the pseudo-context the SLTP decision uses when TPGRON is on.
    private static ReadOnlySpan<ushort> TypicalPredictionContexts => [0x0100, 0x0080];

    /// <summary>Number of context bits (hence the context array size) for each GRTEMPLATE.</summary>
    public static int ContextBits(int template) => template switch
    {
        0 => 13,
        1 => 10,
        _ => throw new ArgumentOutOfRangeException(nameof(template), template, "GRTEMPLATE must be 0 or 1."),
    };

    /// <summary>
    /// Decodes a refinement region of <paramref name="width"/> x
    /// <paramref name="height"/> pixels against <paramref name="reference"/>.
    /// </summary>
    /// <param name="mq">The arithmetic decoder, positioned at the coded data.</param>
    /// <param name="contexts">Adaptive context storage, at least <c>1 &lt;&lt; ContextBits(template)</c> bytes.</param>
    /// <param name="width">Region width, GRW.</param>
    /// <param name="height">Region height, GRH.</param>
    /// <param name="template">GRTEMPLATE, 0 or 1.</param>
    /// <param name="reference">GRREFERENCE, the bitmap being refined.</param>
    /// <param name="dx">GRREFERENCEDX: the reference is read shifted by this much horizontally.</param>
    /// <param name="dy">GRREFERENCEDY, likewise vertically.</param>
    /// <param name="typicalPrediction">TPGRON — enables the uniform-neighbourhood shortcut.</param>
    /// <param name="at">A1 and A2 as (x,y) sbyte pairs; ignored for GRTEMPLATE 1.</param>
    /// <param name="budget">
    /// The decode's remaining pixel allowance, charged before anything is allocated.
    /// </param>
    public static Jbig2PackedBitmap Decode(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        int width,
        int height,
        int template,
        Jbig2PackedBitmap reference,
        int dx,
        int dy,
        bool typicalPrediction,
        scoped ReadOnlySpan<sbyte> at,
        Jbig2PixelBudget budget,
        Jbig2RowScratch? scratch = null)
    {
        var sink = new Jbig2PackedSink(width, height);
        Decode(
            ref mq, contexts, width, height, template, reference, dx, dy, typicalPrediction, at, budget, ref sink,
            scratch);
        return sink.Bitmap;
    }

    /// <summary>
    /// As <see cref="Decode(ref MqDecoder, Span{byte}, int, int, int, Jbig2PackedBitmap, int, int, bool, ReadOnlySpan{sbyte}, Jbig2PixelBudget, Jbig2RowScratch?)"/>,
    /// but the rows go to <paramref name="sink"/>. The sink must not write to <paramref name="reference"/>: a page
    /// refinement takes a crop first.
    /// </summary>
    public static void Decode<TSink>(
        ref MqDecoder mq,
        scoped Span<byte> contexts,
        int width,
        int height,
        int template,
        Jbig2PackedBitmap reference,
        int dx,
        int dy,
        bool typicalPrediction,
        scoped ReadOnlySpan<sbyte> at,
        Jbig2PixelBudget budget,
        ref TSink sink,
        Jbig2RowScratch? scratch = null)
        where TSink : struct, IJbig2RowSink
    {
        if (template == 0 && at.Length < 4)
            throw new ArgumentException("GRTEMPLATE 0 needs two AT pixels.", nameof(at));
        if (contexts.Length < 1 << ContextBits(template))
            throw new ArgumentException("Context array too small for this GRTEMPLATE.", nameof(contexts));

        // See the class remarks. Refinement without TPGRON is confirmed against
        // jbig2dec on both templates; with it, this decoder disagrees on inputs it
        // cannot explain, so the flag is refused rather than guessed at.
        if (typicalPrediction)
            throw new NotSupportedException(
                "JBIG2: TPGRON (typical prediction) in a refinement region is not implemented — the decoded " +
                "result cannot be reconciled with the reference decoder, and a wrong page is worse than none.");

        budget.Charge(width, height);
        Jbig2Limits.CheckBitmap(width, height);
        scratch ??= new Jbig2RowScratch();

        var moved = template == 0 && !at[..4].SequenceEqual(NominalAt);
        // The current row and the one above, and as far up as a moved A1 reaches.
        var ringRows = Math.Min(height, 1 + Math.Max(1, moved ? -at[1] : 0));
        var ring = scratch.Rows(checked(width * ringRows));

        // Reference rows in region coordinates: element i is reference column x0 + i - 1 - dx, so the template's columns
        // rx - 1 .. rx + 1 for pixel x are elements x - x0 .. x - x0 + 2. A region no wider than a chunk has x0 = 0 only
        // and keeps the three rows, loading one more for each output row.
        var whole = width <= ReferenceChunk;
        var span = Math.Min(width, ReferenceChunk) + 2;
        var rows = scratch.Reference(checked(3 * span));
        if (whole)
        {
            LoadReferenceRow(reference, -(long)dy - 1, dx, rows[..span]);
            LoadReferenceRow(reference, -(long)dy, dx, rows.Slice(span, span));
        }

        for (var y = 0; y < height; y++)
        {
            if (whole) LoadReferenceRow(reference, (long)y - dy + 1, dx, rows.Slice((y + 2) % 3 * span, span));

            // A reused slot holds an earlier row, and A1 at or right of the current pixel must read white.
            var row = ring.Slice(y % ringRows * width, width);
            row.Clear();
            ReadOnlySpan<byte> above = y >= 1 ? ring.Slice((y - 1) % ringRows * width, width) : default;

            Registers registers = default;
            for (var x0 = 0; x0 < width; x0 += ReferenceChunk)
            {
                var (up, mid, down) = whole ? (y % 3, (y + 1) % 3, (y + 2) % 3) : (0, 1, 2);
                if (!whole)
                {
                    LoadReferenceRow(reference, (long)y - dy - 1, (long)dx - x0, rows.Slice(up * span, span));
                    LoadReferenceRow(reference, (long)y - dy, (long)dx - x0, rows.Slice(mid * span, span));
                    LoadReferenceRow(reference, (long)y - dy + 1, (long)dx - x0, rows.Slice(down * span, span));
                }

                ReadOnlySpan<byte> refUp = rows.Slice(up * span, span);
                ReadOnlySpan<byte> refMid = rows.Slice(mid * span, span);
                ReadOnlySpan<byte> refDown = rows.Slice(down * span, span);
                var count = Math.Min(width - x0, ReferenceChunk);

                if (template == 1)
                    DecodeRow1(ref mq, contexts, row, above, refUp, refMid, refDown, x0, count, ref registers);
                else if (!moved)
                    DecodeRow0(ref mq, contexts, row, above, refUp, refMid, refDown, x0, count, ref registers);
                else
                    DecodeMovedRow0(
                        ref mq, contexts, ring, ringRows, width, y, above, refUp, refMid, refDown, reference, dx, dy, at,
                        x0, count, ref registers);
            }

            sink.Row(y, row, repeated: false);
        }
    }

    /// <summary>
    /// Unpacks reference row <paramref name="y"/> into <paramref name="into"/> (element i is column i - 1 - dx), white
    /// where that is outside the reference. Only the region's columns are read, however wide the reference is.
    /// </summary>
    private static void LoadReferenceRow(Jbig2PackedBitmap reference, long y, long dx, Span<byte> into)
    {
        into.Clear();
        if (y < 0 || y >= reference.Height) return;

        var from = Math.Max(0, 1 + dx);
        var to = Math.Min(into.Length, reference.Width + 1 + dx);
        if (to > from) reference.UnpackRow((int)y, (int)(from - 1 - dx), into[(int)from..(int)to]);
    }

    /// <summary>The template windows a row carries from one chunk of columns to the next.</summary>
    private struct Registers
    {
        public int Above, Left, Up, Mid, Down;
    }

    /// <summary>
    /// Columns <paramref name="x0"/> on of a row of GRTEMPLATE 0 with nominal AT pixels, so every part of the context is
    /// a window.
    /// </summary>
    private static void DecodeRow0(
        ref MqDecoder mq, scoped Span<byte> contexts, Span<byte> row, ReadOnlySpan<byte> above,
        ReadOnlySpan<byte> refUp, ReadOnlySpan<byte> refMid, ReadOnlySpan<byte> refDown,
        int x0, int count, ref Registers registers)
    {
        if (x0 == 0)
        {
            registers.Above = Pixel(above, 0);
            registers.Up = (refUp[0] << 1) | refUp[1];
            registers.Mid = (refMid[0] << 1) | refMid[1];
            registers.Down = (refDown[0] << 1) | refDown[1];
        }

        var (w, left, up, mid, down) = (registers.Above, registers.Left, registers.Up, registers.Mid, registers.Down);
        for (var i = 0; i < count; i++)
        {
            var x = x0 + i;
            w = ((w << 1) | Pixel(above, x + 1)) & 7;
            up = ((up << 1) | refUp[i + 2]) & 7;
            mid = ((mid << 1) | refMid[i + 2]) & 7;
            down = ((down << 1) | refDown[i + 2]) & 7;
            left = mq.Decode(contexts, (w << 10) | (left << 9) | (up << 6) | (mid << 3) | down);
            row[x] = (byte)left;
        }

        registers = new Registers { Above = w, Left = left, Up = up, Mid = mid, Down = down };
    }

    /// <summary>
    /// Columns <paramref name="x0"/> on of a row of GRTEMPLATE 0 with AT pixels elsewhere: the windows without A1's and
    /// A2's bits, A1 read from the output ring and A2 from the reference.
    /// </summary>
    private static void DecodeMovedRow0(
        ref MqDecoder mq, scoped Span<byte> contexts, Span<byte> ring, int ringRows, int width, int y,
        ReadOnlySpan<byte> above, ReadOnlySpan<byte> refUp, ReadOnlySpan<byte> refMid, ReadOnlySpan<byte> refDown,
        Jbig2PackedBitmap reference, int dx, int dy, scoped ReadOnlySpan<sbyte> at,
        int x0, int count, ref Registers registers)
    {
        var row = ring.Slice(y % ringRows * width, width);
        // A1 reads white above the top and below the current row (not decoded yet).
        var sourceY = y + at[1];
        var a1Row = at[1] <= 0 && sourceY >= 0 ? sourceY % ringRows * width : -1;

        if (x0 == 0)
        {
            registers.Above = Pixel(above, 0);
            registers.Up = (refUp[0] << 1) | refUp[1];
            registers.Mid = (refMid[0] << 1) | refMid[1];
            registers.Down = (refDown[0] << 1) | refDown[1];
        }

        var (w, left, up, mid, down) = (registers.Above, registers.Left, registers.Up, registers.Mid, registers.Down);
        for (var i = 0; i < count; i++)
        {
            var x = x0 + i;
            w = ((w << 1) | Pixel(above, x + 1)) & 7;
            up = ((up << 1) | refUp[i + 2]) & 7;
            mid = ((mid << 1) | refMid[i + 2]) & 7;
            down = ((down << 1) | refDown[i + 2]) & 7;

            var context = (((w << 10) | (left << 9) | (up << 6) | (mid << 3) | down) & ~((1 << 12) | (1 << 8)))
                | (reference.Get(x - dx + at[2], y - dy + at[3]) << 8);
            var atX = x + at[0];
            if (a1Row >= 0 && (uint)atX < (uint)width) context |= ring[a1Row + atX] << 12;

            left = mq.Decode(contexts, context);
            row[x] = (byte)left;
        }

        registers = new Registers { Above = w, Left = left, Up = up, Mid = mid, Down = down };
    }

    /// <summary>Columns <paramref name="x0"/> on of a row of GRTEMPLATE 1, which has no AT pixels.</summary>
    private static void DecodeRow1(
        ref MqDecoder mq, scoped Span<byte> contexts, Span<byte> row, ReadOnlySpan<byte> above,
        ReadOnlySpan<byte> refUp, ReadOnlySpan<byte> refMid, ReadOnlySpan<byte> refDown,
        int x0, int count, ref Registers registers)
    {
        if (x0 == 0)
        {
            registers.Above = Pixel(above, 0);
            registers.Mid = (refMid[0] << 1) | refMid[1];
            registers.Down = refDown[1];
        }

        var (w, left, mid, down) = (registers.Above, registers.Left, registers.Mid, registers.Down);
        for (var i = 0; i < count; i++)
        {
            var x = x0 + i;
            w = ((w << 1) | Pixel(above, x + 1)) & 7;
            mid = ((mid << 1) | refMid[i + 2]) & 7;
            down = ((down << 1) | refDown[i + 2]) & 3;
            left = mq.Decode(contexts, (w << 7) | (left << 6) | (refUp[i + 1] << 5) | (mid << 2) | down);
            row[x] = (byte)left;
        }

        registers = new Registers { Above = w, Left = left, Mid = mid, Down = down };
    }

    /// <summary>A pixel of a row, white past either end of it (T.88 §6.2.5.2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pixel(ReadOnlySpan<byte> row, int x) => (uint)x < (uint)row.Length ? row[x] : 0;

    /// <summary>
    /// True when the 3x3 patch of <paramref name="reference"/> centred on
    /// (<paramref name="rx"/>, <paramref name="ry"/>) is all white or all black,
    /// in which case <paramref name="value"/> is that colour.
    /// </summary>
    private static bool TryTypicalPixel<TPixels>(TPixels reference, int rx, int ry, out byte value)
        where TPixels : IJbig2Pixels
    {
        var sum = reference.Get(rx - 1, ry - 1) + reference.Get(rx, ry - 1) + reference.Get(rx + 1, ry - 1)
                + reference.Get(rx - 1, ry) + reference.Get(rx, ry) + reference.Get(rx + 1, ry)
                + reference.Get(rx - 1, ry + 1) + reference.Get(rx, ry + 1) + reference.Get(rx + 1, ry + 1);

        value = (byte)(sum == 9 ? 1 : 0);
        return sum is 0 or 9;
    }

    /// <summary>
    /// Forms the CONTEXT value for one pixel — T.88 Figures 12-15. Coordinates
    /// outside either bitmap read as white, the same rule §6.2.5.2 sets for the
    /// generic templates.
    /// </summary>
    /// <remarks>
    /// Internal so the tests can pin each template's cells directly. As with the
    /// generic templates, a round-trip through our own encoder cannot check any
    /// of this — both sides call in here — so the external oracle is what
    /// establishes the pixel set is right.
    /// </remarks>
    internal static int Context<TBitmap, TReference>(
        TBitmap b, int x, int y,
        TReference r, int rx, int ry,
        int template, ReadOnlySpan<sbyte> at)
        where TBitmap : IJbig2Pixels
        where TReference : IJbig2Pixels => template switch
    {
        // Figure 12 + 13. Current: A1 and the two cells above, plus the one to
        // the left. Reference: the full 3x3, with A2 standing in for its
        // top-left corner.
        0 => (b.Get(x + at[0], y + at[1]) << 12)
           | (b.Get(x, y - 1) << 11)
           | (b.Get(x + 1, y - 1) << 10)
           | (b.Get(x - 1, y) << 9)
           | (r.Get(rx + at[2], ry + at[3]) << 8)
           | (r.Get(rx, ry - 1) << 7)
           | (r.Get(rx + 1, ry - 1) << 6)
           | (r.Get(rx - 1, ry) << 5)
           | (r.Get(rx, ry) << 4)
           | (r.Get(rx + 1, ry) << 3)
           | (r.Get(rx - 1, ry + 1) << 2)
           | (r.Get(rx, ry + 1) << 1)
           | r.Get(rx + 1, ry + 1),

        // Figure 14 + 15 — no adaptive pixels, and a reference patch trimmed to
        // its diamond.
        1 => (b.Get(x - 1, y - 1) << 9)
           | (b.Get(x, y - 1) << 8)
           | (b.Get(x + 1, y - 1) << 7)
           | (b.Get(x - 1, y) << 6)
           | (r.Get(rx, ry - 1) << 5)
           | (r.Get(rx - 1, ry) << 4)
           | (r.Get(rx, ry) << 3)
           | (r.Get(rx + 1, ry) << 2)
           | (r.Get(rx, ry + 1) << 1)
           | r.Get(rx + 1, ry + 1),

        _ => throw new ArgumentOutOfRangeException(nameof(template), template, "GRTEMPLATE must be 0 or 1."),
    };

    /// <summary>The SLTP pseudo-context a template uses when TPGRON is on (T.88 §6.3.5.6).</summary>
    internal static int TypicalPredictionContext(int template) => TypicalPredictionContexts[template];

    /// <summary>
    /// True when the pixel at (<paramref name="rx"/>, <paramref name="ry"/>) of <paramref name="reference"/> would
    /// be skipped by TPGRON — exposed so a test encoder can make the same
    /// decision the decoder will.
    /// </summary>
    internal static bool IsTypical<TPixels>(TPixels reference, int rx, int ry, out byte value)
        where TPixels : IJbig2Pixels =>
        TryTypicalPixel(reference, rx, ry, out value);
}
