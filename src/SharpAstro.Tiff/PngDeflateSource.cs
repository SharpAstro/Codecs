using System.Buffers.Binary;
using System.IO.Compression;
using SharpAstro.Png;

namespace SharpAstro.Tiff;

/// <summary>
/// A PNG (8-bit grey, RGB or RGBA, not interlaced) as the source of a TIFF page. The IDAT payloads are read
/// where they lie in the file, and the image is inflated and unfiltered one row at a time, so the page is
/// never held unpacked.
/// <see cref="Create(ReadOnlyMemory{byte}, int)"/> hands out raw strips;
/// <see cref="Create(ReadOnlyMemory{byte})"/> gives one segment compressed as ZLIB.
/// </summary>
public sealed class PngDeflateSource : IImageSource, IDisposable
{
    /// <summary>Deflate cannot expand its input by more than this.</summary>
    private const long MaxDeflateRatio = 1032;

    private readonly ReadOnlyMemory<byte> _pngBytes;
    private readonly List<(int Offset, int Length)> _idat;
    private readonly int _bytesPerPixel;
    private readonly int _rowStride;

    /// <summary>Rows of one raw strip, or 0 for the single compressed segment.</summary>
    private readonly int _rowsPerStrip;

    private ZLibStream? _inflate;
    private int _rowsRead;

    // Raw strips: the one strip buffer, the last row of the strip before it, and which strip the buffer holds.
    private byte[]? _strip;
    private byte[]? _carry;
    private int _heldStrip = -1;

    private byte[]? _cachedResult;

    private PngDeflateSource(ReadOnlyMemory<byte> pngBytes, List<(int Offset, int Length)> idat, int width, int height,
        int bytesPerPixel, TiffPhotometric photometric, int rowsPerStrip)
    {
        _pngBytes = pngBytes;
        _idat = idat;
        Width = width;
        Height = height;
        _bytesPerPixel = bytesPerPixel;
        _rowStride = width * bytesPerPixel;
        _rowsPerStrip = rowsPerStrip;
        Photometric = photometric;
        SegmentCount = rowsPerStrip == 0 ? 1 : (int)((height + (long)rowsPerStrip - 1) / rowsPerStrip);
    }

    /// <summary>
    /// Reads the PNG header and chunk list and creates a source of one segment holding the whole image,
    /// compressed as ZLIB (<see cref="IsPreCompressed"/> is true). Nothing is inflated until the segment is asked for.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// Not a PNG, a width or height that is not positive, an unknown interlace method, a chunk that runs past
    /// the end of the file, no IDAT, or fewer IDAT bytes than the declared size can come from.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// Interlaced (Adam7), a bit depth other than 8, a colour type other than grey, RGB or RGBA, or a row too
    /// long for an array.
    /// </exception>
    public static PngDeflateSource Create(ReadOnlyMemory<byte> pngBytes) => CreateCore(pngBytes, 0);

    /// <summary>
    /// As <see cref="Create(ReadOnlyMemory{byte})"/>, but the segments are raw (uncompressed) strips of
    /// <paramref name="rowsPerStrip"/> rows, the last one only the rows left, so the writer compresses them like
    /// those of any other source. All strips are read into one buffer: a segment is valid until the next call of
    /// <see cref="GetSegmentAsync"/>. The page's <see cref="TiffPageOptions.RowsPerStrip"/> must be the same number.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rowsPerStrip"/> is below 1.</exception>
    /// <exception cref="NotSupportedException">As the other overload, or a strip too long for an array.</exception>
    public static PngDeflateSource Create(ReadOnlyMemory<byte> pngBytes, int rowsPerStrip)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rowsPerStrip, 1);
        return CreateCore(pngBytes, rowsPerStrip);
    }

    private static PngDeflateSource CreateCore(ReadOnlyMemory<byte> pngBytes, int rowsPerStrip)
    {
        var span = pngBytes.Span;

        // Validate PNG signature: 137 80 78 71 13 10 26 10
        if (span.Length < 33 || span[0] != 137 || span[1] != 80 || span[2] != 78 || span[3] != 71)
            throw new InvalidDataException("Not a valid PNG file");

        // IHDR chunk starts at byte 8 (4 length + 4 type at byte 8)
        // IHDR data starts at byte 16
        var ihdrLength = BinaryPrimitives.ReadInt32BigEndian(span[8..]);
        if (ihdrLength < 13)
            throw new InvalidDataException("IHDR chunk too short");

        var width = BinaryPrimitives.ReadInt32BigEndian(span[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(span[20..]);
        var bitDepth = span[24];
        var colorType = span[25];
        var interlace = span[28];

        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"PNG dimensions must be positive, got {width}x{height}");

        if (bitDepth != 8)
            throw new NotSupportedException($"Only 8-bit PNG is supported, got {bitDepth}-bit");

        var (bytesPerPixel, photometric) = colorType switch
        {
            2 => (3, TiffPhotometric.Rgb),      // TrueColor
            6 => (4, TiffPhotometric.Rgb),      // TrueColorWithAlpha
            0 => (1, TiffPhotometric.MinIsBlack), // Grayscale
            _ => throw new NotSupportedException($"PNG color type {colorType} not supported"),
        };

        if (interlace == 1)
            throw new NotSupportedException("An interlaced (Adam7) PNG is not supported");
        if (interlace > 1)
            throw new InvalidDataException($"Unsupported PNG interlace method {interlace} (PNG only defines 0 and 1)");

        var idat = FindIdat(span, out var idatBytes);

        var rowBytes = (long)width * bytesPerPixel;
        if (rowBytes > Array.MaxLength)
            throw new NotSupportedException($"A PNG row of {rowBytes} bytes is too long for an array");

        // Each row is inflated with its filter byte in front. With the row held to an array's length, the
        // product stays well inside a long.
        var inflatedBytes = (rowBytes + 1) * height;
        if (inflatedBytes > MaxDeflateRatio * idatBytes)
            throw new InvalidDataException(
                $"PNG data ends early: {idatBytes} bytes of IDAT cannot hold the {inflatedBytes} bytes of a {width}x{height} image");

        if (rowsPerStrip > 0)
        {
            var stripBytes = Math.Min(rowsPerStrip, height) * rowBytes;
            if (stripBytes > Array.MaxLength)
                throw new NotSupportedException($"A PNG strip of {stripBytes} bytes is too long for an array");
        }

        return new PngDeflateSource(pngBytes, idat, width, height, bytesPerPixel, photometric, rowsPerStrip);
    }

    /// <summary>
    /// Where each IDAT's payload lies, by the rule <see cref="PngReader"/> walks chunks: every chunk up to IEND
    /// lies wholly inside the file, and a file that only lacks IEND is still read. CRCs are not checked.
    /// </summary>
    private static List<(int Offset, int Length)> FindIdat(ReadOnlySpan<byte> png, out long totalBytes)
    {
        var idat = new List<(int Offset, int Length)>();
        totalBytes = 0;
        long offset = 8; // skip PNG signature

        while (offset < png.Length)
        {
            if (offset + 8 > png.Length)
                throw new InvalidDataException($"Truncated PNG chunk header at byte {offset}");

            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(png[(int)offset..]);
            if (chunkLength > int.MaxValue || offset + 12 + chunkLength > png.Length) // 12: length, type, CRC
                throw new InvalidDataException($"PNG chunk at byte {offset} extends past the end of the file");

            var chunkType = png.Slice((int)offset + 4, 4);
            if (chunkType.SequenceEqual("IEND"u8))
                break;

            if (chunkType.SequenceEqual("IDAT"u8))
            {
                idat.Add(((int)offset + 8, (int)chunkLength));
                totalBytes += chunkLength;
            }

            offset += 12 + (long)chunkLength;
        }

        if (idat.Count == 0)
            throw new InvalidDataException("No IDAT chunks found");
        return idat;
    }

    public int Width { get; }
    public int Height { get; }
    public int SegmentCount { get; }
    public TiffCompression Compression => TiffCompression.Deflate;
    public TiffPhotometric Photometric { get; }
    public bool IsPreCompressed => _rowsPerStrip == 0; // the one segment is ZLIB-framed already; strips are raw

    /// <summary>
    /// The next strip is read on from the last; an earlier one, or any call after one that threw, reads the
    /// image again from the top.
    /// </summary>
    /// <exception cref="InvalidDataException">The image data ends early or runs past the last row.</exception>
    public ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default)
    {
        if ((uint)index >= (uint)SegmentCount) throw new ArgumentOutOfRangeException(nameof(index));
        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult(_rowsPerStrip == 0 ? CompressWholeImage(ct) : ReadStrip(index, ct));
    }

    private ReadOnlyMemory<byte> ReadStrip(int index, CancellationToken ct)
    {
        _strip ??= new byte[Math.Min(_rowsPerStrip, Height) * _rowStride];
        _carry ??= new byte[_rowStride];

        if (index != _heldStrip)
        {
            if (_inflate is null || index < _heldStrip)
                Restart();

            try
            {
                while (_heldStrip < index)
                {
                    var rows = Math.Min(_rowsPerStrip, Height - _rowsRead);
                    ReadOnlySpan<byte> above = _carry;
                    for (var y = 0; y < rows; y++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var row = _strip.AsSpan(y * _rowStride, _rowStride);
                        ReadRow(row, above);
                        above = row;
                    }

                    // The buffer is about to be overwritten by the next strip, which unfilters against this row.
                    above.CopyTo(_carry);
                    _heldStrip++;
                }
            }
            catch
            {
                Release();
                throw;
            }
        }

        var held = Math.Min(_rowsPerStrip, Height - (long)index * _rowsPerStrip);
        return _strip.AsMemory(0, (int)held * _rowStride);
    }

    private ReadOnlyMemory<byte> CompressWholeImage(CancellationToken ct)
    {
        if (_cachedResult is not null)
            return _cachedResult;

        Restart();
        try
        {
            using var compressed = new MemoryStream();
            using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                var row = new byte[_rowStride];
                var above = new byte[_rowStride]; // all zero above the first row
                for (var y = 0; y < Height; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    ReadRow(row, above);
                    z.Write(row);
                    (row, above) = (above, row);
                }
            }

            return _cachedResult = compressed.ToArray();
        }
        finally
        {
            Release();
        }
    }

    private void Restart()
    {
        Release();
        _inflate = new ZLibStream(new IdatStream(_pngBytes, _idat), CompressionMode.Decompress);
        _rowsRead = 0;
        _carry?.AsSpan().Clear();
    }

    /// <summary>
    /// Inflates the next row into <paramref name="row"/> and unfilters it there against <paramref name="above"/>.
    /// The last row is also the end of the stream: a byte past it is refused.
    /// </summary>
    private void ReadRow(Span<byte> row, ReadOnlySpan<byte> above)
    {
        Span<byte> filterType = stackalloc byte[1];
        var inflate = _inflate!;
        if (inflate.ReadAtLeast(filterType, 1, throwOnEndOfStream: false) < 1
            || inflate.ReadAtLeast(row, row.Length, throwOnEndOfStream: false) < row.Length)
        {
            throw new InvalidDataException($"PNG data ends early, in row {_rowsRead} of {Height}");
        }

        PngPredictor.UnfilterRow(filterType[0], row, above, _bytesPerPixel);

        if (++_rowsRead == Height && inflate.Read(filterType) != 0)
            throw new InvalidDataException($"PNG data runs past the last of {Height} rows");
    }

    private void Release()
    {
        _inflate?.Dispose();
        _inflate = null;
        _heldStrip = -1;
    }

    /// <summary>Releases the inflater.</summary>
    public void Dispose() => Release();

    /// <summary>
    /// The IDAT payloads in order, as one read-only stream over the PNG, so the zlib stream they make up
    /// together is inflated without first being copied into one array.
    /// </summary>
    private sealed class IdatStream(ReadOnlyMemory<byte> png, List<(int Offset, int Length)> chunks) : Stream
    {
        private int _chunk;
        private int _offsetInChunk;

        public override int Read(Span<byte> buffer)
        {
            while (_chunk < chunks.Count)
            {
                var (offset, length) = chunks[_chunk];
                var left = length - _offsetInChunk;
                if (left == 0)
                {
                    _chunk++;
                    _offsetInChunk = 0;
                    continue;
                }

                var n = Math.Min(left, buffer.Length);
                png.Span.Slice(offset + _offsetInChunk, n).CopyTo(buffer);
                _offsetInChunk += n;
                return n;
            }
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
