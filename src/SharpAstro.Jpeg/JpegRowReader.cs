using System.Runtime.ExceptionServices;

namespace SharpAstro.Jpeg;

/// <summary>
/// Reads an image a few rows at a time: <see cref="ReadRows"/> hands out the next rows as RGBA, and goes on where the
/// last call stopped instead of decoding from the top again. The rows are byte for byte those of
/// <see cref="JpegDecoder.Decode"/> at the same scale (its columns <c>x</c> to <c>x + width - 1</c>, when a range was
/// given to <see cref="Open(ReadOnlyMemory{byte}, int, int, JpegScale)"/>), however the rows are cut into batches.
///
/// <para><b>What is held.</b> Between calls the reader keeps what a decode holds while it runs: a few MCU rows of
/// samples (whose size depends on the width, not the height) and, for a progressive stream, its coefficients. A stream
/// that cannot be decoded a few rows at a time (a baseline one with a scan per component, or with a further scan or a
/// changed JFIF or Adobe marker after the first scan) holds whole-image planes instead; which it is, is found at
/// <see cref="Open(ReadOnlyMemory{byte}, JpegScale)"/>, so a row that was handed out is never decoded again.</para>
///
/// <para><b>Errors.</b> A damaged or cut-off stream gives the rows <see cref="JpegDecoder.Decode"/> gives, or throws the
/// <see cref="InvalidDataException"/> it throws, by the time its rows have been read: the call that delivers the last row
/// also reads what follows the scan. After a throw the buffers are returned and every later <see cref="ReadRows"/>
/// throws the same error.</para>
///
/// <para>A reader is for one thread at a time, and the caller must not change the data while the reader is open.</para>
/// </summary>
public sealed class JpegRowReader : IDisposable
{
    private readonly JpegRowDecoder _decoder;
    private readonly int _x;
    private ExceptionDispatchInfo? _error;
    private bool _disposed;

    private JpegRowReader(JpegRowDecoder decoder, int x, int width)
    {
        _decoder = decoder;
        _x = x;
        Width = width;
        Height = decoder.Height;
    }

    /// <summary>
    /// Opens a reader over the whole width of the image. Reads the headers and, for a baseline stream, walks the
    /// markers behind the first scan; it decodes nothing.
    /// </summary>
    /// <param name="data">The JPEG stream. It is read by later calls, so it must not change while the reader is open.</param>
    /// <param name="scale">The decode scale.</param>
    /// <exception cref="InvalidDataException">The stream's headers are not those of a decodable JPEG.</exception>
    public static JpegRowReader Open(ReadOnlyMemory<byte> data, JpegScale scale = JpegScale.Full)
    {
        var decoder = NewDecoder(data, scale, region: null);
        return new JpegRowReader(decoder, 0, decoder.Width);
    }

    /// <summary>
    /// Opens a reader over a range of columns: every row it hands out holds the pixels <paramref name="x"/> to
    /// <c>x + width - 1</c> of the image at <paramref name="scale"/>. All rows of the image are read, and every one of
    /// them is entropy-decoded; only the columns asked for are transformed and converted.
    /// </summary>
    /// <param name="data">The JPEG stream. It is read by later calls, so it must not change while the reader is open.</param>
    /// <param name="x">Left column, in output pixels at <paramref name="scale"/>.</param>
    /// <param name="width">Columns per row, at least 1.</param>
    /// <param name="scale">The decode scale.</param>
    /// <exception cref="InvalidDataException">The stream's headers are not those of a decodable JPEG.</exception>
    /// <exception cref="ArgumentException">The range is empty or not inside the image at this scale.</exception>
    public static JpegRowReader Open(ReadOnlyMemory<byte> data, int x, int width, JpegScale scale = JpegScale.Full)
    {
        JpegDecoder.ValidateScale(scale);
        var (imageWidth, imageHeight) = JpegDecoder.ReadInfo(data.Span).ScaledSize(scale);
        if (x < 0 || width <= 0 || x > imageWidth - width)
        {
            throw new ArgumentException(
                $"Columns {width} from {x} are empty or not inside the {imageWidth}×{imageHeight} image at this scale.",
                x < 0 || x >= imageWidth ? nameof(x) : nameof(width));
        }

        var region = x == 0 && width == imageWidth ? (JpegRegion?)null : new JpegRegion(x, 0, width, imageHeight);
        return new JpegRowReader(NewDecoder(data, scale, region), x, width);
    }

    private static JpegRowDecoder NewDecoder(ReadOnlyMemory<byte> data, JpegScale scale, JpegRegion? region)
    {
        JpegDecoder.ValidateScale(scale);
        var wholePlanes = new JpegCore(data.Span, 1).LaterMarkersNeedWholePlanes();
        return new JpegRowDecoder(data, scale, region, wholePlanes, refuseRestart: true);
    }

    /// <summary>Pixels per row handed out: the image's width at the decode scale, or the column range's.</summary>
    public int Width { get; }

    /// <summary>The image's height at the decode scale.</summary>
    public int Height { get; }

    /// <summary>The row the next <see cref="ReadRows"/> starts at; <see cref="Height"/> once every row is read.</summary>
    public int NextRow { get; private set; }

    /// <summary>What the decode has held and run so far; tests read it.</summary>
    internal JpegDecodeStats Stats => _decoder.Stats;

    /// <summary>
    /// Writes the next rows into <paramref name="rgbaDestination"/>, as many whole rows as fit, tightly packed at
    /// <c>Width * 4</c> bytes each, and returns how many it wrote (0 once the image ends). Nothing past them is written.
    /// </summary>
    /// <exception cref="ArgumentException">Rows remain and the buffer is shorter than one.</exception>
    /// <exception cref="InvalidDataException">The stream is not a decodable JPEG. The rows before the failure may be in
    /// the buffer; every later call throws the same error.</exception>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    public int ReadRows(Span<byte> rgbaDestination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _error?.Throw();

        var remaining = Height - NextRow;
        if (remaining == 0)
            return 0;

        var stride = Width * 4;
        var rows = Math.Min(rgbaDestination.Length / stride, remaining);
        if (rows == 0)
        {
            throw new ArgumentException(
                $"Destination needs at least {stride} bytes for one row of {Width} pixels, got {rgbaDestination.Length}.",
                nameof(rgbaDestination));
        }

        var sink = new JpegRegionSink(rgbaDestination, new JpegRegion(_x, NextRow, Width, rows));
        try
        {
            _decoder.DecodeRows(ref sink, rows);
        }
        catch (Exception e)
        {
            // The decoder has returned its buffers.
            _error = ExceptionDispatchInfo.Capture(e);
            throw;
        }

        NextRow += rows;
        return rows;
    }

    /// <summary>Returns the buffers. Safe to call more than once.</summary>
    public void Dispose()
    {
        _disposed = true;
        _decoder.Dispose();
    }
}
