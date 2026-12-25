using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpAstro.Jbig2;

/// <summary>
/// A JBIG2 bilevel bitmap at one bit a pixel, <b>1 = black</b>: how the decoder holds every bitmap it stores, the page,
/// symbols, patterns, text and halftone canvases, intermediate regions and refinement references.
/// <para>
/// Rows are byte aligned (stride <c>(Width + 7) / 8</c>), not word aligned, so a bitmap never takes more than a byte a
/// pixel, even one pixel wide and 2^28 high. Within a byte, pixel x is bit <c>x &amp; 7</c> (least significant first):
/// that is the order <see cref="Vector128.ExtractMostSignificantBits{T}"/> produces, so packing sixteen pixels is one
/// instruction and a little-endian load of eight bytes is the next sixty-four pixels in order. The order is private to
/// this type. The bits past the width in a row's last byte are zero after every operation.
/// </para>
/// </summary>
internal sealed class Jbig2PackedBitmap : IJbig2Pixels
{
    private static readonly Vector128<byte> BitMasks =
        Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128);

    private readonly byte[] _data;

    /// <param name="width">Pixel width (&gt; 0).</param>
    /// <param name="height">Pixel height (&gt; 0).</param>
    public Jbig2PackedBitmap(int width, int height)
    {
        Jbig2Limits.CheckBitmap(width, height);
        Width = width;
        Height = height;
        Stride = (width + 7) / 8;
        _data = new byte[checked(Stride * height)];
    }

    /// <summary>
    /// A 1x1 white placeholder, never written. Symbol dictionaries size their ID alphabet by the symbol count they
    /// declare, so slots past the ones decoded so far need something addressable: naming one is a malformed stream, and
    /// this makes that a clean rejection rather than a null dereference.
    /// </summary>
    public static Jbig2PackedBitmap Empty { get; } = new(1, 1);

    /// <summary>Pixel width.</summary>
    public int Width { get; }

    /// <summary>Pixel height.</summary>
    public int Height { get; }

    /// <summary>Bytes per row.</summary>
    public int Stride { get; }

    /// <summary>The packed rows, for the tests to check the size and the padding bits.</summary>
    internal ReadOnlySpan<byte> Data => _data;

    /// <summary>Reads a pixel, returning 0 for any coordinate outside the bitmap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(int x, int y) =>
        (uint)x < (uint)Width && (uint)y < (uint)Height ? (_data[y * Stride + (x >> 3)] >> (x & 7)) & 1 : 0;

    /// <summary>Sets every pixel to white or black.</summary>
    public void Fill(bool black)
    {
        _data.AsSpan().Fill(black ? (byte)0xFF : (byte)0);
        if (!black || (Width & 7) == 0) return;

        var padded = (byte)((1 << (Width & 7)) - 1);
        for (var y = 0; y < Height; y++) _data[y * Stride + Stride - 1] = padded;
    }

    /// <summary>Packs a whole row of <see cref="Width"/> bytes, any non-zero byte black.</summary>
    public void PackRow(int y, ReadOnlySpan<byte> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(pixels.Length, Width);
        Pack(pixels, _data.AsSpan(y * Stride, Stride));
    }

    /// <summary>Copies row <paramref name="from"/> over row <paramref name="to"/>.</summary>
    public void CopyRow(int from, int to) => _data.AsSpan(from * Stride, Stride).CopyTo(_data.AsSpan(to * Stride, Stride));

    /// <summary>Bytes a buffer for <see cref="Pack"/> and <see cref="CombinePackedRow"/> needs for a row of this width:
    /// eight spare, so the last load of a row is a whole word.</summary>
    public static int PackedRowLength(int width) => (width + 7) / 8 + sizeof(ulong);

    /// <summary>
    /// Combines a packed row of <paramref name="width"/> pixels into row <paramref name="y"/> (inside this bitmap) with its
    /// first pixel at <paramref name="x0"/>, clipping what falls off either side.
    /// </summary>
    public void CombinePackedRow(ReadOnlySpan<byte> packed, int width, int x0, int y, CombinationOperator op)
    {
        // In long: the offset is the stream's, and may sit at either end of int.
        var left = Math.Max(0, -(long)x0);
        var right = Math.Min(width, Width - (long)x0);
        if (right > left) CombineRow(packed, (int)left, y, (int)(x0 + left), (int)(right - left), op);
    }

    /// <summary>Unpacks pixels <paramref name="x"/>.. of row <paramref name="y"/> to bytes of 0 or 1.</summary>
    public void UnpackRow(int y, int x, Span<byte> destination) => Unpack<OneByte>(Row(y, x, destination.Length), x, destination);

    /// <summary>Unpacks pixels <paramref name="x"/>.. of row <paramref name="y"/> to 8-bit grey, black 0 and white 255.</summary>
    public void UnpackRowToGray8(int y, int x, Span<byte> destination) => Unpack<GrayByte>(Row(y, x, destination.Length), x, destination);

    /// <summary>A copy of a rectangle, reading anything outside this one as white. A page refinement takes its reference
    /// this way, before its output rows go over the page.</summary>
    public Jbig2PackedBitmap Crop(int x0, int y0, int width, int height)
    {
        var crop = new Jbig2PackedBitmap(width, height);
        var left = (int)Math.Min(width, Math.Max(0, -(long)x0));
        var right = (int)Math.Max(left, Math.Min(width, Width - (long)x0));
        if (right == left) return crop;

        for (var y = 0; y < height; y++)
        {
            var sourceY = y0 + (long)y;
            if (sourceY < 0 || sourceY >= Height) continue;

            CombineBits<ReplaceBits>(
                crop._data.AsSpan(y * crop.Stride), left, _data.AsSpan((int)sourceY * Stride), (int)(x0 + (long)left),
                right - left);
        }

        return crop;
    }

    /// <summary>
    /// Merges <paramref name="source"/> into this bitmap with its top-left corner at
    /// (<paramref name="x0"/>, <paramref name="y0"/>), clipping anything that falls outside.
    /// </summary>
    public void Combine(Jbig2PackedBitmap source, int x0, int y0, CombinationOperator op)
    {
        // The operator is chosen once, not per row: a text region places thousands of glyphs a few rows high.
        switch (op)
        {
            case CombinationOperator.Or: CombineRows<OrBits>(source, x0, y0); break;
            case CombinationOperator.And: CombineRows<AndBits>(source, x0, y0); break;
            case CombinationOperator.Xor: CombineRows<XorBits>(source, x0, y0); break;
            case CombinationOperator.Xnor: CombineRows<XnorBits>(source, x0, y0); break;
            default: CombineRows<ReplaceBits>(source, x0, y0); break;
        }
    }

    private void CombineRows<TOp>(Jbig2PackedBitmap source, int x0, int y0)
        where TOp : struct, IBitOperator
    {
        var (left, right, top, bottom) = Clip(source.Width, source.Height, x0, y0);
        if (right <= left) return;

        var (x, count) = ((int)(x0 + (long)left), right - left);
        if (count <= NarrowBits)
        {
            CombineNarrowRows<TOp>(source, x, left, (int)(y0 + (long)top), top, bottom - top, count);
            return;
        }

        for (var sy = top; sy < bottom; sy++)
            CombineBits<TOp>(
                _data.AsSpan((int)(y0 + (long)sy) * Stride), x, source._data.AsSpan(sy * source.Stride), left, count);
    }

    /// <summary>The most bits a row can have and still lie inside one 64-bit word at any shift.</summary>
    private const int NarrowBits = 56;

    /// <summary>
    /// <see cref="CombineRows{TOp}"/> for a row of at most <see cref="NarrowBits"/> bits, which is what a glyph is: the
    /// shifts and the mask are the same for every row, so they are worked out once and a row is a load, a merge and a
    /// store.
    /// </summary>
    private void CombineNarrowRows<TOp>(Jbig2PackedBitmap source, int to, int from, int y, int sourceY, int rows, int count)
        where TOp : struct, IBitOperator
    {
        var shift = to & 7;
        var sourceShift = from & 7;
        var mask = ((1UL << count) - 1) << shift;
        var index = y * Stride + (to >> 3);
        var sourceIndex = sourceY * source.Stride + (from >> 3);
        var destination = _data.AsSpan();
        ReadOnlySpan<byte> pixels = source._data;

        // The last place a whole word starts, negative where the array is shorter than a word.
        var lastWord = destination.Length - sizeof(ulong);
        var sourceLastWord = pixels.Length - sizeof(ulong);

        for (var row = 0; row < rows; row++, index += Stride, sourceIndex += source.Stride)
        {
            // Past the last whole word of a small glyph, the word that ends the array holds the same bytes, shifted.
            var bits = sourceIndex <= sourceLastWord ? ReadWord(pixels, sourceIndex)
                : sourceLastWord >= 0 ? ReadWord(pixels, sourceLastWord) >> ((sourceIndex - sourceLastWord) * 8)
                : Load(pixels, sourceIndex);
            bits = (bits >> sourceShift) << shift;

            if (index <= lastWord)
            {
                ref var d = ref destination[index];
                var word = Unsafe.ReadUnaligned<ulong>(ref d);
                if (!BitConverter.IsLittleEndian) word = BinaryPrimitives.ReverseEndianness(word);
                word = (word & ~mask) | (TOp.Apply(word, bits) & mask);
                if (!BitConverter.IsLittleEndian) word = BinaryPrimitives.ReverseEndianness(word);
                Unsafe.WriteUnaligned(ref d, word);
            }
            else
            {
                var word = Load(destination, index);
                Store(destination, index, (word & ~mask) | (TOp.Apply(word, bits) & mask));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadWord(ReadOnlySpan<byte> bytes, int index) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes[index..]);

    /// <summary>The part of a source placed at (x0, y0) that lands on this bitmap, in source coordinates.</summary>
    private (int Left, int Right, int Top, int Bottom) Clip(int width, int height, int x0, int y0)
    {
        // In long: the offsets are the stream's, and may sit at either end of int.
        var left = Math.Max(0, -(long)x0);
        var right = Math.Min(width, Width - (long)x0);
        var top = Math.Max(0, -(long)y0);
        var bottom = Math.Min(height, Height - (long)y0);
        return right <= left || bottom <= top ? default : ((int)left, (int)right, (int)top, (int)bottom);
    }

    private ReadOnlySpan<byte> Row(int y, int x, int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
        if (x < 0 || count > Width - x) throw new ArgumentOutOfRangeException(nameof(x));
        return _data.AsSpan(y * Stride, Stride);
    }

    /// <summary>Packs bytes (non-zero = black) into <paramref name="row"/>, zeroing the padding of the last byte written.</summary>
    public static void Pack(ReadOnlySpan<byte> pixels, Span<byte> row)
    {
        var x = 0;
        ref var p = ref MemoryMarshal.GetReference(pixels);
        for (; x <= pixels.Length - Vector128<byte>.Count; x += Vector128<byte>.Count)
        {
            var white = Vector128.Equals(Vector128.LoadUnsafe(ref p, (nuint)x), Vector128<byte>.Zero);
            BinaryPrimitives.WriteUInt16LittleEndian(row[(x >> 3)..], (ushort)~white.ExtractMostSignificantBits());
        }

        // Eight at a time in a word, and without a branch a pixel: a glyph is often narrower than a vector, and which of its
        // pixels are black is not something a branch predictor can learn.
        for (; x <= pixels.Length - sizeof(ulong); x += sizeof(ulong))
            row[x >> 3] = PackWord(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, x)));

        if (x == pixels.Length) return;

        ulong tail = 0;
        for (var i = pixels.Length - 1; i >= x; i--) tail = (tail << 8) | pixels[i];
        row[x >> 3] = PackWord(tail);
    }

    /// <summary>One packed byte from eight pixels read little-endian, a byte each, any non-zero byte black.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte PackWord(ulong pixels)
    {
        if (!BitConverter.IsLittleEndian) pixels = BinaryPrimitives.ReverseEndianness(pixels);

        // The top bit of each byte that is not zero, then the eight of them gathered into the top byte by one multiply.
        const ulong low = 0x7F7F7F7F7F7F7F7F;
        var black = ((((pixels & low) + low) | pixels) & ~low) >> 7;
        return (byte)((black * 0x0102040810204080) >> 56);
    }

    private static void Unpack<TByte>(ReadOnlySpan<byte> row, int x, Span<byte> destination)
        where TByte : struct, IUnpacked
    {
        var i = 0;

        // To a byte boundary of the row, sixteen at a time from there, then the tail.
        for (; i < destination.Length && ((x + i) & 7) != 0; i++)
            destination[i] = TByte.Of((row[(x + i) >> 3] >> ((x + i) & 7)) & 1);

        ref var d = ref MemoryMarshal.GetReference(destination);
        for (; i <= destination.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            var index = (x + i) >> 3;
            // Each of the two bytes spread over eight lanes by a multiply. Not through Vector64, which x64 does not
            // accelerate: that took seven times as long.
            var bytes = Vector128.Create(row[index] * 0x0101010101010101UL, row[index + 1] * 0x0101010101010101UL).AsByte();
            var black = Vector128.Equals(bytes & BitMasks, BitMasks);
            TByte.Of(black).StoreUnsafe(ref d, (nuint)i);
        }

        for (; i < destination.Length; i++)
            destination[i] = TByte.Of((row[(x + i) >> 3] >> ((x + i) & 7)) & 1);
    }

    /// <summary>What an unpacked pixel is written as.</summary>
    private interface IUnpacked
    {
        static abstract byte Of(int bit);

        /// <summary>From a vector that is all ones where the pixel is black.</summary>
        static abstract Vector128<byte> Of(Vector128<byte> black);
    }

    private readonly struct OneByte : IUnpacked
    {
        public static byte Of(int bit) => (byte)bit;

        public static Vector128<byte> Of(Vector128<byte> black) => black & Vector128<byte>.One;
    }

    private readonly struct GrayByte : IUnpacked
    {
        public static byte Of(int bit) => (byte)(bit - 1);

        public static Vector128<byte> Of(Vector128<byte> black) => ~black;
    }

    // ---- combining ---------------------------------------------------------------

    /// <summary>
    /// Merges <paramref name="count"/> bits of a packed source row, from bit <paramref name="sourceBit"/>, into row
    /// <paramref name="y"/> from pixel <paramref name="x"/>. The range lies inside the row, so the padding is never
    /// written.
    /// </summary>
    private void CombineRow(ReadOnlySpan<byte> source, int sourceBit, int y, int x, int count, CombinationOperator op)
    {
        var destination = _data.AsSpan(y * Stride);
        switch (op)
        {
            case CombinationOperator.Or: CombineBits<OrBits>(destination, x, source, sourceBit, count); break;
            case CombinationOperator.And: CombineBits<AndBits>(destination, x, source, sourceBit, count); break;
            case CombinationOperator.Xor: CombineBits<XorBits>(destination, x, source, sourceBit, count); break;
            case CombinationOperator.Xnor: CombineBits<XnorBits>(destination, x, source, sourceBit, count); break;
            default: CombineBits<ReplaceBits>(destination, x, source, sourceBit, count); break;
        }
    }

    /// <summary>
    /// Both spans run from their row's first byte to the end of their array, so a word may be loaded past the row; the
    /// bits outside the range are written back as they were read.
    /// </summary>
    private static void CombineBits<TOp>(Span<byte> destination, int to, ReadOnlySpan<byte> source, int from, int count)
        where TOp : struct, IBitOperator
    {
        if (((to | from) & 7) == 0)
        {
            // Whole bytes on both sides, a vector at a time: a region at the page's left edge, the usual case.
            var bytes = count >> 3;
            var d = destination.Slice(to >> 3, bytes);
            var s = source.Slice(from >> 3, bytes);
            var i = 0;
            if (Vector.IsHardwareAccelerated)
                for (; i <= bytes - Vector<byte>.Count; i += Vector<byte>.Count)
                    TOp.Apply(new Vector<byte>(d[i..]), new Vector<byte>(s[i..])).CopyTo(d[i..]);

            for (; i < bytes; i++) d[i] = (byte)TOp.Apply(d[i], (ulong)s[i]);

            to += bytes << 3;
            from += bytes << 3;
            count &= 7;
        }

        // Up to 56 bits a step: with a shift of up to 7 they still lie inside one 64-bit word on either side.
        while (count > 0)
        {
            var n = Math.Min(count, 56);
            var shift = to & 7;
            var mask = ((1UL << n) - 1) << shift;
            var word = Load(destination, to >> 3);
            var bits = (Load(source, from >> 3) >> (from & 7)) << shift;
            Store(destination, to >> 3, (word & ~mask) | (TOp.Apply(word, bits) & mask));
            to += n;
            from += n;
            count -= n;
        }
    }

    private static ulong Load(ReadOnlySpan<byte> bytes, int index)
    {
        if (index <= bytes.Length - sizeof(ulong)) return BinaryPrimitives.ReadUInt64LittleEndian(bytes[index..]);

        ulong word = 0;
        for (var i = bytes.Length - 1; i >= index; i--) word = (word << 8) | bytes[i];
        return word;
    }

    private static void Store(Span<byte> bytes, int index, ulong word)
    {
        if (index <= bytes.Length - sizeof(ulong))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[index..], word);
            return;
        }

        for (var i = index; i < bytes.Length; i++, word >>= 8) bytes[i] = (byte)word;
    }

    /// <summary>One combination operator over packed bits, a vector or a word at a time.</summary>
    private interface IBitOperator
    {
        static abstract Vector<byte> Apply(Vector<byte> page, Vector<byte> region);

        static abstract ulong Apply(ulong page, ulong region);
    }

    private readonly struct OrBits : IBitOperator
    {
        public static Vector<byte> Apply(Vector<byte> page, Vector<byte> region) => page | region;

        public static ulong Apply(ulong page, ulong region) => page | region;
    }

    private readonly struct AndBits : IBitOperator
    {
        public static Vector<byte> Apply(Vector<byte> page, Vector<byte> region) => page & region;

        public static ulong Apply(ulong page, ulong region) => page & region;
    }

    private readonly struct XorBits : IBitOperator
    {
        public static Vector<byte> Apply(Vector<byte> page, Vector<byte> region) => page ^ region;

        public static ulong Apply(ulong page, ulong region) => page ^ region;
    }

    private readonly struct XnorBits : IBitOperator
    {
        public static Vector<byte> Apply(Vector<byte> page, Vector<byte> region) => ~(page ^ region);

        public static ulong Apply(ulong page, ulong region) => ~(page ^ region);
    }

    private readonly struct ReplaceBits : IBitOperator
    {
        public static Vector<byte> Apply(Vector<byte> page, Vector<byte> region) => region;

        public static ulong Apply(ulong page, ulong region) => region;
    }
}
