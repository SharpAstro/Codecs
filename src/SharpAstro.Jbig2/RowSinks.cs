using System;

namespace SharpAstro.Jbig2;

/// <summary>
/// Where a region decoder hands each row as it finishes it, one byte a pixel (0 or 1). A decoder takes the sink as a
/// generic argument constrained to this interface, so a struct sink costs no interface call per row.
/// </summary>
internal interface IJbig2RowSink
{
    /// <summary>
    /// Row <paramref name="y"/> of the region. The span is only good for this call: the decoder reuses it.
    /// <paramref name="repeated"/> says the row is identical to the one handed over just before it (a TPGDON
    /// typical row), so a sink that keeps what it made of the last one need not make it again.
    /// </summary>
    void Row(int y, ReadOnlySpan<byte> pixels, bool repeated);
}

/// <summary>
/// The byte rows a region decode works in, kept from one decode to the next: a symbol dictionary or a text region decodes
/// thousands of small bitmaps. Grow-only. One decode uses it at a time, and nothing in it outlives that decode.
/// </summary>
internal sealed class Jbig2RowScratch
{
    private byte[] _rows = [];
    private byte[] _reference = [];

    /// <summary>The ring of rows being decoded. Holds what the last decode left.</summary>
    public Span<byte> Rows(int length) => Grow(ref _rows, length);

    /// <summary>A refinement's unpacked reference rows. Holds what the last decode left.</summary>
    public Span<byte> Reference(int length) => Grow(ref _reference, length);

    private static Span<byte> Grow(ref byte[] buffer, int length)
    {
        if (buffer.Length < length) buffer = new byte[length];
        return buffer.AsSpan(0, length);
    }
}

/// <summary>
/// Combines each row into the packed page at a region's place, with the region's operator, clipped. Rows off the page
/// are dropped here (they are still decoded). Nothing is allocated until the first row that lands on the page, which is
/// after the decoder has charged its budget and checked the size.
/// </summary>
internal struct Jbig2ComposeSink(Jbig2PackedBitmap page, RegionInfo region) : IJbig2RowSink
{
    private byte[]? _packed;
    private bool _packedIsCurrent;

    public void Row(int y, ReadOnlySpan<byte> pixels, bool repeated)
    {
        if (!repeated) _packedIsCurrent = false;

        // In long: the offset is the stream's, and may sit at either end of int.
        var pageY = region.Y + (long)y;
        if (pageY < 0 || pageY >= page.Height) return;

        _packed ??= new byte[Jbig2PackedBitmap.PackedRowLength(pixels.Length)];
        if (!_packedIsCurrent)
        {
            Jbig2PackedBitmap.Pack(pixels, _packed);
            _packedIsCurrent = true;
        }

        page.CombinePackedRow(_packed, pixels.Length, region.X, (int)pageY, region.Operator);
    }
}

/// <summary>Packs each row into a bitmap of the region's own size, allocated at the first row.</summary>
internal struct Jbig2PackedSink(int width, int height) : IJbig2RowSink
{
    private Jbig2PackedBitmap? _bitmap;

    /// <summary>The region, once a row has been decoded (every region has at least one).</summary>
    public readonly Jbig2PackedBitmap Bitmap => _bitmap!;

    public void Row(int y, ReadOnlySpan<byte> pixels, bool repeated)
    {
        _bitmap ??= new Jbig2PackedBitmap(width, height);
        if (repeated) _bitmap.CopyRow(y - 1, y);
        else _bitmap.PackRow(y, pixels);
    }
}
