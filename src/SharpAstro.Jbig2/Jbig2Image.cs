using System;
using System.Threading;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Jbig2;

/// <summary>
/// A decoded JBIG2 page: a bilevel raster, held packed at one bit a pixel.
/// <para>
/// <b>Polarity is T.88's, not PDF's.</b> In <see cref="Bits"/> a <c>1</c> means
/// <em>black</em> (T.88 §3.1 defines the foreground that way, and every coding
/// procedure in the spec is written around it). PDF then layers its own reading
/// on top through <c>/Decode</c> and <c>ImageMask</c>, which can invert it
/// conditionally — but that is a property of the image dictionary, not of the
/// codestream, so this decoder emits one documented polarity and leaves the
/// inversion to the PDF layer. Same line the facade draws when it refuses to
/// tone-map HDR float.
/// </para>
/// <para>
/// There is no 1-bit <see cref="SampleFormat"/>, and adding one would change the
/// stride contract for every codec in the family, so the packing stays inside:
/// <see cref="CopyRows"/> and <see cref="CopyRowsToGray8"/> copy out a band of
/// rows at a byte a pixel, and the grey projections (<see cref="ToGray8"/>,
/// <see cref="ToRaster"/>) map black to 0 and white to 255, which is the
/// conventional visual reading and what a display consumer wants. None of them
/// makes the byte-a-pixel copy of the whole page that <see cref="Bits"/> does. A
/// consumer implementing <c>ImageMask</c> should read the rows it needs and skip
/// the grey expansion.
/// </para>
/// </summary>
public sealed class Jbig2Image
{
    private readonly Jbig2PackedBitmap _page;
    private byte[]? _bits;

    internal Jbig2Image(Jbig2PackedBitmap page) => _page = page;

    /// <summary>Pixel width.</summary>
    public int Width => _page.Width;

    /// <summary>Pixel height.</summary>
    public int Height => _page.Height;

    /// <summary>
    /// Row-major pixels, one byte per pixel, each 0 (white) or 1 (black). The
    /// row stride is <see cref="Width"/> with no padding.
    /// <para>
    /// The first call unpacks the whole page into an array of <c>Width * Height</c>
    /// bytes, which the image keeps. <see cref="CopyRows"/> reads rows without
    /// that array.
    /// </para>
    /// </summary>
    public ReadOnlySpan<byte> Bits
    {
        get
        {
            var bits = Volatile.Read(ref _bits);
            if (bits is null)
            {
                var made = GC.AllocateUninitializedArray<byte>(Width * Height);
                CopyRows(0, Height, made);
                // Two callers may both unpack; both then see the one that got there first.
                bits = Interlocked.CompareExchange(ref _bits, made, null) ?? made;
            }

            return bits;
        }
    }

    /// <summary>Whether <see cref="Bits"/> has been asked for, for the tests.</summary>
    internal bool HasUnpackedBits => Volatile.Read(ref _bits) is not null;

    /// <summary>
    /// Copies <paramref name="rowCount"/> rows from <paramref name="firstRow"/> into
    /// <paramref name="destination"/>, tightly packed at <see cref="Width"/> bytes a
    /// row, each byte 0 (white) or 1 (black).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The rows are not all on the page.</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than the rows.</exception>
    public void CopyRows(int firstRow, int rowCount, Span<byte> destination)
    {
        CheckRows(firstRow, rowCount, destination.Length);
        for (var r = 0; r < rowCount; r++)
            _page.UnpackRow(firstRow + r, 0, destination.Slice(r * Width, Width));
    }

    /// <summary>
    /// As <see cref="CopyRows"/>, as 8-bit greyscale: black 0 and white 255.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The rows are not all on the page.</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than the rows.</exception>
    public void CopyRowsToGray8(int firstRow, int rowCount, Span<byte> destination)
    {
        CheckRows(firstRow, rowCount, destination.Length);
        for (var r = 0; r < rowCount; r++)
            _page.UnpackRowToGray8(firstRow + r, 0, destination.Slice(r * Width, Width));
    }

    private void CheckRows(int firstRow, int rowCount, int destinationLength)
    {
        // Unsigned comparisons take the negatives, and subtracting rather than adding cannot overflow.
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)firstRow, (uint)Height, nameof(firstRow));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)rowCount, (uint)(Height - firstRow), nameof(rowCount));
        if (destinationLength < (long)rowCount * Width)
            throw new ArgumentException($"Destination too small for {rowCount} rows of {Width} bytes.", "destination");
    }

    /// <summary>
    /// Projects to a freshly-allocated 8-bit greyscale raster, one byte per
    /// pixel: black becomes 0, white becomes 255.
    /// </summary>
    public byte[] ToGray8()
    {
        var gray = GC.AllocateUninitializedArray<byte>(Width * Height);
        CopyRowsToGray8(0, Height, gray);
        return gray;
    }

    /// <summary>
    /// Expands into a caller-provided 8-bit greyscale destination (row-major, one
    /// byte per pixel, black 0 / white 255) — the allocation-free form of
    /// <see cref="ToGray8"/>. <paramref name="destination"/> must hold at least
    /// <c>Width * Height</c> bytes.
    /// </summary>
    public void ExpandToGray8(Span<byte> destination) => CopyRowsToGray8(0, Height, destination);

    /// <summary>
    /// Wraps the grey projection as a codec-neutral <see cref="RasterImage"/>
    /// (1 channel, <see cref="SampleFormat.UInt8"/>) for the
    /// <c>SharpAstro.Codecs</c> facade's fidelity tier.
    /// </summary>
    public RasterImage ToRaster() =>
        new(Width, Height, 1, SampleFormat.UInt8, ToGray8());
}
