namespace SharpAstro.Jpeg;

/// <summary>
/// A decode that is taken in batches of rows: each <see cref="DecodeRows"/> goes on where the last one stopped, so
/// reading the next rows of an image does not decode it from the top again. It is the engine of the one-shot calls,
/// stopped at a row limit and kept between calls (<see cref="JpegCore.State"/>), so the rows are byte for byte
/// theirs.
///
/// <para>Between calls it holds what <see cref="JpegCore"/> holds during a one-shot decode: the strips (or, for the
/// streams that cannot stream, whole planes), line buffers and, for a progressive stream, the coefficients.
/// <see cref="Dispose"/> returns them; so does the call that delivers the last row, and a call that throws. After a
/// throw the decoder cannot go on.</para>
///
/// <para><b>The sink.</b> Rows are the image's own row numbers (a region's start at its <c>Y</c>) and arrive in
/// order, with one exception that <see cref="IJpegRowSink"/> states: a stream that cannot be decoded a few rows at a
/// time (a second scan, or a colour marker after the scan) delivers every row again from the first, overwriting.
/// That happens only in the call that would have delivered the last row, so a sink that keeps each batch's rows and
/// no others sees rows below its batch then. Neither stream is a valid file.</para>
///
/// <para>Not thread safe. The sink is given to each call, and may be a different one each time, but its
/// <see cref="IJpegRowSink.Begin"/> is called by the first call only.</para>
/// </summary>
internal sealed class JpegRowDecoder : IDisposable
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly int _scale;
    private readonly JpegRegion? _region;
    private readonly bool _literalCmyk;
    private readonly bool _refuseRestart;

    private JpegCore.State _state;
    private long _abandonedPeak;
    private bool _restarted, _begun, _faulted, _disposed;

    /// <summary>Reads the frame header; no entropy data is decoded until <see cref="DecodeRows"/>.</summary>
    /// <param name="data">The stream. It is read by later calls, so it must not change while this decoder lives.</param>
    /// <param name="scale">The decode scale.</param>
    /// <param name="region">Decode only this rectangle, in output pixels at <paramref name="scale"/>.</param>
    /// <param name="wholePlanes">Diagnostic: the whole-plane engine, as <see cref="JpegDecoder.DecodeWithStats"/>.</param>
    /// <param name="literalCmyk">A four-component stream's rows carry its CMYK samples.</param>
    /// <param name="refuseRestart">For a caller that keeps only the rows of each call (<see cref="JpegRowReader"/>):
    /// throw, rather than deliver every row again, when a restart is asked for after an earlier call delivered rows.</param>
    /// <exception cref="InvalidDataException">The stream is not a decodable JPEG.</exception>
    /// <exception cref="ArgumentException">The region is empty or not inside the image at this scale.</exception>
    public JpegRowDecoder(ReadOnlyMemory<byte> data, JpegScale scale = JpegScale.Full, JpegRegion? region = null,
        bool wholePlanes = false, bool literalCmyk = false, bool refuseRestart = false)
    {
        _data = data;
        _scale = JpegDecoder.ValidateScale(scale);
        _region = region;
        _literalCmyk = literalCmyk;
        _refuseRestart = refuseRestart;

        var core = JpegCore.Open(data.Span, _scale, wholePlanes, region, literalCmyk);
        _state = core.Save();
        Width = core.OutX;
        Height = core.OutY;
    }

    /// <summary>The image's size at the decode scale, whatever the region.</summary>
    public int Width { get; }

    public int Height { get; }

    /// <summary>The next row to be delivered, in the image's own row numbers.</summary>
    public int NextRow => _state.NextOut;

    /// <summary>One past the last row this decode delivers: <see cref="Height"/>, or the region's end.</summary>
    public int EndRow => _state.OutEnd;

    /// <summary>Every row has been delivered and the rest of the stream has been read.</summary>
    public bool IsDone => _state.Stage == JpegCore.Stage.Done;

    /// <summary>What the decode has held and run so far, as <see cref="JpegDecoder.DecodeWithStats"/> reports it.</summary>
    public JpegDecodeStats Stats
    {
        get
        {
            var stats = new JpegCore(_data.Span, in _state).Stats;
            return stats with { PeakPlaneBytes = Math.Max(_abandonedPeak, stats.PeakPlaneBytes), Restarted = _restarted };
        }
    }

    /// <summary>
    /// Delivers the next <paramref name="rows"/> rows to <paramref name="sink"/> (fewer at the end of the image) and
    /// returns whether rows remain. The call that delivers the last row also reads the rest of the stream, so it
    /// raises what a whole decode would raise after the scan.
    /// </summary>
    /// <exception cref="InvalidDataException">The stream is not a decodable JPEG.</exception>
    /// <exception cref="InvalidOperationException">An earlier call threw.</exception>
    public bool DecodeRows<TSink>(ref TSink sink, int rows)
        where TSink : IJpegRowSink, allows ref struct
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        if (_faulted)
            throw new InvalidOperationException("The decode failed; it cannot go on.");
        if (IsDone)
            return false;

        var limit = (int)Math.Min((long)_state.NextOut + rows, int.MaxValue);
        var core = new JpegCore(_data.Span, in _state);
        try
        {
            if (!_begun)
            {
                sink.Begin(core.OutX, core.OutY);
                _begun = true;
            }

            var outcome = core.DecodeBody(ref sink, limit);
            if (outcome == JpegCore.Outcome.Restart)
            {
                // _state still holds where this call started. From row 0 the rows delivered again are all this call's.
                if (_refuseRestart && _state.NextOut > (_region?.Y ?? 0))
                    throw new InvalidDataException("JPEG: a later scan or colour marker changes rows that were already read");

                _abandonedPeak = core.Stats.PeakPlaneBytes;
                core.ReturnBuffers();
                core = JpegCore.Open(_data.Span, _scale, wholePlanes: true, _region, _literalCmyk);
                _restarted = true;
                outcome = core.DecodeBody(ref sink, limit);
            }

            if (outcome == JpegCore.Outcome.Done)
                core.ReturnBuffers();

            return outcome != JpegCore.Outcome.Done;
        }
        catch
        {
            _faulted = true;
            core.ReturnBuffers();
            throw;
        }
        finally
        {
            _state = core.Save();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        new JpegCore(_data.Span, in _state).ReturnBuffers(); // does nothing for buffers already returned
    }
}
