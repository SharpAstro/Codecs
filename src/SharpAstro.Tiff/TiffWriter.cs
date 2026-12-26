using System.IO.Compression;
using System.Runtime.ExceptionServices;

namespace SharpAstro.Tiff;

/// <summary>
/// Writes multi-page TIFF files with strip or tiled layout.
/// Supports JPEG passthrough, Deflate compression, and raw pixel input.
/// </summary>
/// <remarks>
/// A page of several strips or tiles that the writer deflates has them compressed on the thread pool, at most
/// <see cref="Environment.ProcessorCount"/> at once. The writer holds no more segments than that: it copies each
/// one as the source hands it out, and writes them in order. The source and the stream are only ever used by the
/// flow of <see cref="AddPageAsync(IImageSource, TiffPageOptions?, CancellationToken)"/> itself, never at the
/// same time, so neither has to be thread safe.
/// <para>Each page says which one it is of how many (tags 254 and 297). How many there are is written when the file
/// is flushed or disposed.</para>
/// </remarks>
public sealed class TiffWriter : IAsyncDisposable
{
    private readonly TiffFileTarget _target;
    private int _pageCount;
    // Where each page says that it is one of several, and of how many: written again once their number is known.
    private readonly List<(long SubFileType, long PageCount)> _marks = [];
    private long _prevNextIfdPatchOffset = -1;
    private long _firstIfdOffset = -1;
    private bool _headerWritten;
    private bool _flushed;
    private bool _disposed;

    /// <summary>
    /// How many segments of a page are compressed at once, which is also how many the writer holds. 1 is the
    /// sequential path. Per writer, for the tests.
    /// </summary>
    internal int SegmentsAtOnce { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Starts the compression of one segment (its index, and the work), on the flow that writes the page. The
    /// tests replace it to hold a compression back, to count them and to fail one.
    /// </summary>
    internal Func<int, Action, Task> RunCompression { get; set; } = static (_, compress) => Task.Run(compress);

    private TiffWriter(TiffFileTarget target)
    {
        _target = target;
    }

    /// <summary>Create a TiffWriter that writes to a file path.</summary>
    public static TiffWriter Create(string filePath) =>
        new(TiffFileTarget.FromFile(filePath));

    /// <summary>Create a TiffWriter over any writable+seekable stream.</summary>
    public static TiffWriter Create(Stream stream) =>
        new(TiffFileTarget.FromStream(stream));

    /// <summary>Add a page from a custom image source.</summary>
    /// <exception cref="InvalidOperationException">
    /// The page would end past 4,294,967,295 bytes, the 4 GiB limit of a TIFF's 32-bit offsets (classic TIFF
    /// only; BigTIFF is not written). Thrown before the strip, tile or directory that would not fit is
    /// written. The pages added before are kept and the writer can still be used. Strips or tiles of the
    /// refused page that were already written stay in the file as bytes nothing refers to; the stream is not
    /// truncated.
    /// </exception>
    public async Task AddPageAsync(IImageSource source, TiffPageOptions? options = null,
        CancellationToken ct = default)
    {
        await EnsureHeaderAsync(ct).ConfigureAwait(false);
        options ??= TiffPageOptions.Default;

        // Write segment data
        var offsets = new uint[source.SegmentCount];
        var byteCounts = new uint[source.SegmentCount];

        var segmentName = options.Layout == TiffLayout.Tiled ? "A tile" : "A strip";

        if (SegmentsAtOnce > 1 && source.SegmentCount > 1 && !source.IsPreCompressed
            && options.Compression is TiffCompression.Deflate or TiffCompression.ZlibPkzip)
        {
            await CompressAtOnceAsync(source, offsets, byteCounts, segmentName, ct).ConfigureAwait(false);
        }
        else
        {
            await WriteOneAtATimeAsync(source, options, offsets, byteCounts, segmentName, ct).ConfigureAwait(false);
        }

        // Build IFD
        var ifd = BuildIfd(source, options, offsets, byteCounts);
        var isNumbered = _pageCount <= ushort.MaxValue;
        ifd.SetLong(TiffTag.SubFileType, 0);
        // The first page is 0. That there are 0 of them is TIFF's word for a number that is not known.
        if (isNumbered) ifd.SetShortArray(TiffTag.PageNumber, [(ushort)_pageCount, 0]);

        // Checked whole, so a directory is never half written; the chain is patched only after it is.
        _target.ThrowIfPastLimit(ifd.ByteLength, "The page's directory and its values");

        // Capture IFD start position
        await _target.AlignAsync(ct).ConfigureAwait(false);
        var ifdOffset = _target.Position;

        var nextIfdPatchOffset = await ifd.WriteAsync(_target, ct).ConfigureAwait(false);

        // Chain: patch previous page's NextIFD to point here
        if (_prevNextIfdPatchOffset >= 0)
            await _target.PatchUInt32Async(_prevNextIfdPatchOffset, (uint)ifdOffset, ct).ConfigureAwait(false);

        if (_firstIfdOffset < 0)
            _firstIfdOffset = ifdOffset;

        _prevNextIfdPatchOffset = nextIfdPatchOffset;
        _marks.Add((ifdOffset + ifd.ValueOffset(TiffTag.SubFileType), isNumbered ? ifdOffset + ifd.ValueOffset(TiffTag.PageNumber) + sizeof(ushort) : 0));
        _pageCount++;
        _flushed = false; // there is something new to finish
    }

    private async Task WriteOneAtATimeAsync(IImageSource source, TiffPageOptions options,
        uint[] offsets, uint[] byteCounts, string segmentName, CancellationToken ct)
    {
        // Used again for each segment of this page, and dropped with it.
        MemoryStream? compressed = null;

        for (var i = 0; i < source.SegmentCount; i++)
        {
            var data = await source.GetSegmentAsync(i, ct).ConfigureAwait(false);

            if (!source.IsPreCompressed)
            {
                // Refuse a compression this writer cannot APPLY, rather than falling through to the
                // raw bytes. The IFD is stamped with options.Compression regardless (see BuildIfd), so
                // the fall-through produced a file whose data and label disagreed -- uncompressed bytes
                // announced as LZW. Nothing reports that: the writer succeeds, the file is the right
                // size, and the reader dutifully LZW-decodes raw bytes into garbage that still has the
                // correct dimensions. It cost two test suites their meaning before it was noticed,
                // because a reader and a streaming reader decode the same garbage identically, so an
                // equivalence test over it passes while asserting nothing.
                //
                // Uncompressed is the only compression whose "encoder" is legitimately the identity.
                data = options.Compression switch
                {
                    TiffCompression.Deflate or TiffCompression.ZlibPkzip =>
                        DeflateZlib(data.Span, compressed ??= new MemoryStream()),
                    TiffCompression.Uncompressed => data,
                    var unsupported => throw new NotSupportedException(
                        $"TiffWriter cannot encode {unsupported}; writing the bytes uncompressed while "
                        + "labelling them otherwise would produce a file no reader can decode. "
                        + "Supported: Uncompressed, Deflate, ZlibPkzip."),
                };
            }

            await WriteSegmentAsync(data, i, offsets, byteCounts, segmentName, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks the source for the segments in order, copies each one (the source may hand out the same memory every
    /// time), starts its compression and writes the finished ones in order.
    /// </summary>
    private async Task CompressAtOnceAsync(IImageSource source, uint[] offsets, uint[] byteCounts,
        string segmentName, CancellationToken ct)
    {
        var atOnce = SegmentsAtOnce;
        // The buffers of a segment that has been written take a later one. All of them are kept until the page
        // is done, so a writer between pages holds none.
        var held = new Queue<SegmentCompression>();
        var spare = new Stack<SegmentCompression>();
        ExceptionDispatchInfo? sourceError = null;

        async Task WriteOldestAsync(CancellationToken writeCt)
        {
            var oldest = held.Peek();
            await oldest.Task.ConfigureAwait(false);
            await WriteSegmentAsync(oldest.Output, oldest.Index, offsets, byteCounts, segmentName, writeCt)
                .ConfigureAwait(false);
            spare.Push(held.Dequeue());
        }

        try
        {
            for (var i = 0; i < source.SegmentCount; i++)
            {
                if (held.Count == atOnce)
                    await WriteOldestAsync(ct).ConfigureAwait(false);

                ReadOnlyMemory<byte> data;
                try
                {
                    data = await source.GetSegmentAsync(i, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Thrown again below, once the segments before this one are written.
                    sourceError = ExceptionDispatchInfo.Capture(ex);
                    break;
                }

                var segment = spare.Count > 0 ? spare.Pop() : new SegmentCompression();
                segment.Take(i, data.Span);

                // Cancelled while the source worked. One at a time, the segments before this one would be in
                // the file by now, and the stream would be left to refuse this one, with no later one asked for.
                var cancelled = ct.IsCancellationRequested;
                while (cancelled && held.Count > 0)
                    await WriteOldestAsync(CancellationToken.None).ConfigureAwait(false);

                segment.Task = RunCompression(i, segment.Compress);
                held.Enqueue(segment);

                if (cancelled)
                    await WriteOldestAsync(ct).ConfigureAwait(false);
            }

            // After a source error the segments before it go out even if the token is cancelled by now, for
            // the same reason.
            var drainCt = sourceError is not null && ct.IsCancellationRequested ? CancellationToken.None : ct;
            while (held.Count > 0)
                await WriteOldestAsync(drainCt).ConfigureAwait(false);

            sourceError?.Throw();
        }
        finally
        {
            // Only an error leaves any here. No compression outlives the call, and none fails unobserved.
            foreach (var segment in held)
            {
                await segment.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _ = segment.Task.Exception;
            }
        }
    }

    private async Task WriteSegmentAsync(ReadOnlyMemory<byte> data, int index, uint[] offsets, uint[] byteCounts,
        string segmentName, CancellationToken ct)
    {
        // The bytes are final here, so the check comes before the first one of them, the pad byte included.
        _target.ThrowIfPastLimit(data.Length, segmentName);
        await _target.AlignAsync(ct).ConfigureAwait(false);
        offsets[index] = (uint)_target.Position;
        await _target.WriteAsync(data, ct).ConfigureAwait(false);
        byteCounts[index] = (uint)data.Length;
    }

    private static IfdBuilder BuildIfd(IImageSource source, TiffPageOptions options,
        uint[] offsets, uint[] byteCounts)
    {
        var ifd = new IfdBuilder();

        ifd.SetLong(TiffTag.ImageWidth, (uint)source.Width);
        ifd.SetLong(TiffTag.ImageLength, (uint)source.Height);
        ifd.SetShort(TiffTag.Compression, (ushort)(source.IsPreCompressed ? source.Compression : options.Compression));
        ifd.SetShort(TiffTag.PhotometricInterp, (ushort)source.Photometric);
        ifd.SetShort(TiffTag.SamplesPerPixel, (ushort)options.SamplesPerPixel);
        ifd.SetShort(TiffTag.PlanarConfig, (ushort)TiffPlanarConfig.Contig);

        var bps = new ushort[options.SamplesPerPixel];
        Array.Fill(bps, (ushort)options.BitsPerSample);
        ifd.SetShortArray(TiffTag.BitsPerSample, bps);

        // SampleFormat (tag 339): one value per sample. Always emitted so float32 pixels
        // aren't misread as uint by readers that honour the tag (Magick.NET, libtiff, PIL).
        var sampleFormats = new ushort[options.SamplesPerPixel];
        Array.Fill(sampleFormats, (ushort)options.SampleFormat);
        ifd.SetShortArray(TiffTag.SampleFormat, sampleFormats);

        ifd.SetRational(TiffTag.XResolution, options.DpiX);
        ifd.SetRational(TiffTag.YResolution, options.DpiY);
        ifd.SetShort(TiffTag.ResolutionUnit, (ushort)TiffResolutionUnit.Inch);

        if (options.Layout == TiffLayout.Tiled)
        {
            ifd.SetLong(TiffTag.TileWidth, (uint)options.TileWidth);
            ifd.SetLong(TiffTag.TileLength, (uint)options.TileHeight);
            ifd.SetLongArray(TiffTag.TileOffsets, offsets);
            ifd.SetLongArray(TiffTag.TileByteCounts, byteCounts);
        }
        else
        {
            var rowsPerStrip = options.RowsPerStrip > 0 ? options.RowsPerStrip : source.Height;
            ifd.SetLong(TiffTag.RowsPerStrip, (uint)rowsPerStrip);
            ifd.SetLongArray(TiffTag.StripOffsets, offsets);
            ifd.SetLongArray(TiffTag.StripByteCounts, byteCounts);
        }

        if (options.SMinSampleValue is { } smin)
        {
            var values = new float[options.SamplesPerPixel];
            Array.Fill(values, smin);
            ifd.SetFloatArray(TiffTag.SMinSampleValue, values);
        }
        if (options.SMaxSampleValue is { } smax)
        {
            var values = new float[options.SamplesPerPixel];
            Array.Fill(values, smax);
            ifd.SetFloatArray(TiffTag.SMaxSampleValue, values);
        }

        if (options.ExtraSamples.HasValue)
            ifd.SetShortArray(TiffTag.ExtraSamples, [(ushort)options.ExtraSamples.Value]);
        if (!string.IsNullOrEmpty(options.Artist))
            ifd.SetAscii(TiffTag.Artist, options.Artist);
        if (!string.IsNullOrEmpty(options.Software))
            ifd.SetAscii(TiffTag.Software, options.Software);
        if (!options.IccProfile.IsEmpty)
            ifd.SetUndefined(TiffTag.IccProfile, options.IccProfile.ToArray());

        return ifd;
    }

    /// <summary>Add a page from raw pixel data.</summary>
    /// <exception cref="InvalidOperationException">
    /// The page would end past the 4 GiB (4,294,967,295 bytes) limit of a TIFF's 32-bit offsets; the pages
    /// added before are kept. See <see cref="AddPageAsync(IImageSource, TiffPageOptions?, CancellationToken)"/>.
    /// </exception>
    public Task AddPageAsync(ReadOnlyMemory<byte> pixels, int width, int height,
        TiffPageOptions? options = null, CancellationToken ct = default)
    {
        options ??= TiffPageOptions.Default;
        var source = new PixelSource(pixels, width, height, options);
        return AddPageAsync(source, options, ct);
    }

    /// <summary>Add a JPEG page (passthrough, no re-encoding).</summary>
    /// <exception cref="InvalidOperationException">
    /// The page would end past the 4 GiB (4,294,967,295 bytes) limit of a TIFF's 32-bit offsets; the pages
    /// added before are kept. See <see cref="AddPageAsync(IImageSource, TiffPageOptions?, CancellationToken)"/>.
    /// </exception>
    public Task AddJpegPageAsync(ReadOnlyMemory<byte> jpegBytes, int width, int height,
        double dpi = 96, CancellationToken ct = default)
    {
        var source = new JpegPassthroughSource(jpegBytes, width, height);
        var options = new TiffPageOptions
        {
            SamplesPerPixel = 3,
            BitsPerSample = 8,
            Photometric = TiffPhotometric.YCbCr,
            Compression = TiffCompression.Jpeg,
            DpiX = dpi, DpiY = dpi,
        };
        return AddPageAsync(source, options, ct);
    }

    /// <summary>
    /// Add a PNG page (8-bit grey, RGB or RGBA). The page is written in strips of 64 rows, which are read,
    /// inflated, unfiltered and deflated one after the other, so the unpacked page is never held whole.
    /// </summary>
    /// <remarks>
    /// Refused: what <see cref="PngDeflateSource.Create(ReadOnlyMemory{byte})"/> refuses (an interlaced PNG among
    /// them), and image data that ends early or runs past the last row. Some of that is only found while the
    /// strips are read. The page is then not added, the pages before are kept and the writer can still be used;
    /// strips of the refused page that were already written stay in the file as bytes nothing refers to.
    /// </remarks>
    /// <exception cref="InvalidDataException">Not a readable PNG, or its data ends early or runs on.</exception>
    /// <exception cref="NotSupportedException">A PNG of a kind that is not taken, such as an interlaced one.</exception>
    /// <exception cref="InvalidOperationException">
    /// The page would end past the 4 GiB (4,294,967,295 bytes) limit of a TIFF's 32-bit offsets; the pages
    /// added before are kept. See <see cref="AddPageAsync(IImageSource, TiffPageOptions?, CancellationToken)"/>.
    /// </exception>
    public async Task AddPngPageAsync(ReadOnlyMemory<byte> pngBytes,
        double dpi = 96, CancellationToken ct = default)
    {
        const int rowsPerStrip = 64;
        using var source = PngDeflateSource.Create(pngBytes, rowsPerStrip);
        var samplesPerPixel = source.Photometric == TiffPhotometric.Rgb ? 3 : 1;
        var hasAlpha = pngBytes.Span[25] == 6; // color type 6 = RGBA
        if (hasAlpha) samplesPerPixel = 4;

        var options = new TiffPageOptions
        {
            SamplesPerPixel = samplesPerPixel,
            BitsPerSample = 8,
            Photometric = source.Photometric,
            Compression = TiffCompression.Deflate,
            ExtraSamples = hasAlpha ? TiffExtraSamples.UnassociatedAlpha : null,
            DpiX = dpi, DpiY = dpi,
            RowsPerStrip = rowsPerStrip,
        };
        await AddPageAsync(source, options, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Flush the TIFF header, finalize the IFD chain and say in each page how many there are. Pages can be added
    /// after it, and are finished by the next one or by <see cref="DisposeAsync"/>.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_flushed) return;

        if (!_headerWritten || _firstIfdOffset < 0)
        {
            _flushed = true;
            return;
        }

        // Patch TIFF header: bytes 4-7 = offset to first IFD. Before the marks, so that a flush that stops among
        // them leaves a file that can be read.
        await _target.PatchUInt32Async(4, (uint)_firstIfdOffset, ct).ConfigureAwait(false);

        const uint pageOfSeveral = 2; // bit 1 of tag 254
        foreach (var (subFileType, pageCount) in _marks)
        {
            if (_pageCount > 1) await _target.PatchUInt32Async(subFileType, pageOfSeveral, ct).ConfigureAwait(false);
            // More than 16 bits hold are unknown, 0: also in a page that an earlier flush gave a number of them.
            if (pageCount > 0) await _target.PatchUInt16Async(pageCount, (ushort)(_pageCount <= ushort.MaxValue ? _pageCount : 0), ct).ConfigureAwait(false);
        }

        // Last page's NextIFD is already 0 (written by IfdBuilder)
        await _target.FlushAsync(ct).ConfigureAwait(false);
        _flushed = true; // only once it is all written, so that DisposeAsync finishes a flush that was stopped
    }

    public async ValueTask DisposeAsync()
    {
        // Once only, also when it failed: the file is closed then, and a second try would throw about that
        // instead of letting the first error be seen.
        if (_disposed) return;
        _disposed = true;

        try
        {
            await FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            // Also when the flush fails, so that a file is not left open.
            await _target.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task EnsureHeaderAsync(CancellationToken ct)
    {
        if (_headerWritten) return;
        _headerWritten = true;

        // TIFF header: byte order tag (II=LE / MM=BE) + magic 42 + offset to
        // first IFD (patched later). We always declare the file's byte order
        // to match the host so multi-byte tag values can be written verbatim
        // from native memory — no swap step on the write path, just a verbatim
        // copy. TiffReader will honour whichever order it sees in the header.
        var orderByte = (byte)(BitConverter.IsLittleEndian ? 'I' : 'M');
        var magicBytes = BitConverter.GetBytes((ushort)42); // host byte order
        byte[] header = [orderByte, orderByte, magicBytes[0], magicBytes[1], 0x00, 0x00, 0x00, 0x00];
        await _target.WriteAsync(header, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deflate data with ZLIB framing, using BCL ZLibStream. The result is the content of
    /// <paramref name="into"/>, good until the next use of it. The level and the single write decide the bytes.
    /// </summary>
    private static ReadOnlyMemory<byte> DeflateZlib(ReadOnlySpan<byte> data, MemoryStream into)
    {
        into.SetLength(0);
        using (var z = new ZLibStream(into, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return into.GetBuffer().AsMemory(0, (int)into.Length);
    }

    /// <summary>One segment on its way through <see cref="CompressAtOnceAsync"/>: a copy of it, and its compressed form.</summary>
    private sealed class SegmentCompression
    {
        private readonly MemoryStream _compressed = new();
        private byte[] _raw = [];
        private int _length;

        public SegmentCompression() => Compress = () => Output = DeflateZlib(_raw.AsSpan(0, _length), _compressed);

        public int Index { get; private set; }
        public Action Compress { get; }
        public Task Task { get; set; } = Task.CompletedTask;
        public ReadOnlyMemory<byte> Output { get; private set; }

        public void Take(int index, ReadOnlySpan<byte> data)
        {
            Index = index;
            if (_raw.Length < data.Length)
                _raw = GC.AllocateUninitializedArray<byte>(data.Length);
            data.CopyTo(_raw);
            _length = data.Length;
        }
    }
}
