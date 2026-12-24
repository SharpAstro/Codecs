namespace SharpAstro.Tiff;

/// <summary>
/// Provides pre-compressed or raw image data for a single TIFF page.
/// Segments are strips or tiles depending on the page layout.
/// </summary>
public interface IImageSource
{
    int Width { get; }
    int Height { get; }
    int SegmentCount { get; }
    TiffCompression Compression { get; }
    TiffPhotometric Photometric { get; }

    /// <summary>True if segment bytes are already compressed and should be written verbatim.</summary>
    bool IsPreCompressed { get; }

    /// <summary>The bytes of one segment.</summary>
    /// <remarks>
    /// The memory only has to stay valid until the next call, so a source may hand out the same buffer every time.
    /// Calls come one at a time and in order, the next one not before the last has completed, but they may run
    /// ahead of what is written: <see cref="TiffWriter"/> compresses several segments at once.
    /// </remarks>
    ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default);
}
