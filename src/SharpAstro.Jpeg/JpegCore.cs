using System.Buffers;
using System.Numerics;

namespace SharpAstro.Jpeg;

/// <summary>
/// The decoder engine: marker parsing, Huffman/entropy decode (baseline +
/// progressive), restart intervals, per-component sample strips, and the
/// upsample + colour-convert pass that feeds a row sink. The full-scale pipeline is a 1:1 port of
/// stb_image's JPEG decoder, so output is byte-exact against StbImageSharp. That
/// port (<c>StbImage.Generated.Jpg.cs</c>) is no longer in this repo — the
/// guarantee now lives as a committed golden digest baseline
/// (<c>Fixtures/jpeg-oracle-golden.tsv</c>, driven by <c>JpegDecoderOracleTests</c>).
///
/// <para><b>Strips, not planes.</b> stb decodes every block into whole-image component planes and only then
/// upsamples and colour-converts. Here the IDCT writes one <i>unit</i> at a time — an MCU row of an interleaved
/// scan, a block row of a single-component scan — into a per-component strip a few rows tall, and every output
/// row whose source rows are complete is assembled and handed to the <see cref="IJpegRowSink"/> straight away.
/// The strip keeps the plane rows the upsampler still needs from the unit above (its "far" row), so the
/// output is the same bytes stb produces, from memory that depends on the image's width and not its height.
/// The assembly keeps stb's per-component row state machine (<c>YStep</c>/<c>Line0</c>/<c>Line1</c>) verbatim;
/// only the rows it points at now live in a strip. Three cases cannot stream and keep whole planes, sized
/// exactly: baseline scans that are not one full scan (several non-interleaved scans), a stream whose
/// colour markers change after the scan, and the restart after either of those is found out late.
/// Progressive streams keep their coefficients whole-image (every scan is needed) and stream the IDCT from
/// those at the end, so their sample planes never exist either.</para>
///
/// <para><b>It can stop after any output row.</b> <see cref="DecodeBody"/> takes a row limit and, when it is reached,
/// returns with everything it needs to go on in <see cref="State"/>: a <c>ref struct</c> over a span cannot be kept,
/// so <see cref="JpegRowDecoder"/> keeps the state and puts it back over the same data. A unit is only begun once
/// every ready row has been emitted, so what waits for the next call is samples in the strips, never an extra unit.
/// The one-shot calls are the same code with the limit at the last row.</para>
///
/// Departures from the reference:
///
/// <list type="bullet">
/// <item>Component strips, progressive coefficient buffers, and line buffers are
/// rented from <see cref="ArrayPool{T}"/> instead of malloc'd — and zeroed, so
/// strip padding is deterministic where stb reads malloc garbage (valid streams
/// never observe either).</item>
/// <item>A scale denominator of 2/4/8 swaps the 8×8 IDCT for the reduced kernel,
/// shrinking planes and output by the square of the factor (the entropy layout —
/// MCU geometry, block counts, coefficient buffers — stays full-resolution, as
/// the bitstream dictates).</item>
/// <item>APP0 JFIF detection follows upstream stb C (<c>"JFIF\0"</c>); the
/// machine-transpiled port reuses the Adobe tag there by mistake, which only
/// diverges for files carrying both JFIF and an Adobe transform-0 marker.</item>
/// <item>Errors throw <see cref="InvalidDataException"/> instead of returning
/// null — except unknown/corrupt markers after the first scan, where stb (and we)
/// salvage what has been decoded.</item>
/// </list>
/// </summary>
internal ref struct JpegCore
{
    private readonly ReadOnlySpan<byte> _data;

    /// <summary>One past the last output row this call may emit: <c>_s.OutEnd</c> for a one-shot decode.</summary>
    private int _limit;

    // --- byte and entropy bit readers (port of stb's code_buffer machinery) ---
    // Fields of the core itself, not of State: through the nested struct the one-shot decode was about 7% slower.
    // Save() copies them into State and the constructor that goes on from one copies them back.
    private int _pos;
    private uint _codeBuffer;
    private int _codeBits;
    private byte _marker;
    private bool _noMore;

    /// <summary>The rest of what the decode has apart from the data span, so that it can be kept between calls.</summary>
    private State _s;

    /// <summary>
    /// The decode's whole state apart from the data it reads, which a <c>ref struct</c> cannot hold on to. It is a
    /// plain value: <see cref="JpegRowDecoder"/> keeps a copy between calls and puts it back into a new
    /// <see cref="JpegCore"/> over the same data. The tables and components are reached through references, so a
    /// copy shares them (nothing is allocated again, and <see cref="ReturnBuffers"/> nulls each buffer once).
    /// </summary>
    internal struct State
    {
        public State(int scale, bool wholePlanes, bool literalCmyk)
        {
            Scale = scale;
            BlockSize = 8 / scale;
            UsePlanes = wholePlanes;
            LiteralCmyk = literalCmyk;
            App14ColorTransform = -1;
            Order = new int[4];
            HuffDc = [new(), new(), new(), new()];
            HuffAc = [new(), new(), new(), new()];
            Dequant = [new ushort[64], new ushort[64], new ushort[64], new ushort[64]];
            FastAc = [new short[512], new short[512], new short[512], new short[512]];
            Comp = [new(), new(), new(), new()];
            Rows = new (byte[], int)[4];
        }

        // --- the core's bit readers, filled by Save() and read back by the constructor ---
        public int Pos;
        public uint CodeBuffer;
        public int CodeBits;
        public byte Marker;
        public bool NoMore;

        // --- frame state ---
        public int ImgX, ImgY, ImgN;
        public int HMax, VMax;
        public int McuX, McuY, McuW, McuH;
        public bool Progressive;
        public bool Jfif;
        public int App14ColorTransform;
        // A four-component stream's output is its CMYK samples, not RGBA (JpegDecoder.DecodeCmykTo).
        public bool LiteralCmyk;
        public int RgbCount;
        public int RestartInterval;
        public int Todo;
        public int NextRestart;         // the number of the RSTn the current interval should end with, modulo 8
        public int EobRun;
        public int OutX, OutY;

        // --- current scan ---
        public int ScanN;
        public int[] Order;
        public int SpecStart, SpecEnd, SuccHigh, SuccLow;

        // --- tables ---
        public JpegHuffman[] HuffDc, HuffAc;
        public ushort[][] Dequant;
        public short[][] FastAc;

        public Component[] Comp;

        // --- scaled decode ---
        public int Scale;     // 1, 2, 4, 8
        public int BlockSize; // 8 / Scale: the IDCT output tile edge

        // --- strip pipeline ---
        public bool UsePlanes;          // whole-image planes instead of strips (forced, or the fallback cases)
        public bool Streaming;          // the scan being decoded streams through strips
        public bool StreamedScan;       // a scan has streamed already (to the end or to a salvaged early end)
        public bool StripsReady, PlanesReady, PipelineReady;
        public bool StreamJfif;         // colour markers when the streamed scan began; see DecodeBody
        public int StreamApp14;
        public bool IsRgb;
        public int NextOut;             // next output row to assemble
        public int TotalUnits;          // MCU rows (interleaved) or block rows (single component)
        public int UnitsPushed;         // units whose samples are in the strips
        public long PeakPlaneBytes;
        public (byte[] Arr, int Off)[] Rows;

        // --- region decode (DecodeRegionTo) ---
        //
        // A full decode is the region that happens to be the whole image: every one of these has its full-image value
        // until SetRegion narrows it, so the assembly below has a single code path and the full decode does not branch.
        public bool Region;
        public int OutEnd;              // one past the last output row to assemble: OutY, or the region's end
        public int CropX, CropW;        // output columns assembled per row: [0, OutX), or the region's
        public int UnitStart, UnitEnd;  // units that get IDCT and assembly: [0, TotalUnits), or the ones the region reads
        public int EntropyUnits, TransformedUnits;

        // --- where a paused decode goes on ---
        public Stage Stage;
        public int NextMarker;          // the marker the loop looks at next
        public int ScanUnit;            // the next unit of the streamed scan
        public int ScanFirstUnit, ScanFirstMcu; // where the streamed scan's entropy decoding began
    }

    /// <summary>Which loop of the decode goes on, when <see cref="DecodeBody"/> is called.</summary>
    internal enum Stage
    {
        Start,       // the first marker after the frame header has not been read
        Markers,     // the marker loop
        Scan,        // inside the streamed baseline scan
        ScanZeros,   // zero units after that scan ended early
        Finish,      // the progressive IDCT, streamed
        Complete,    // whatever rows are left
        Done,
    }

    /// <summary>What one call of <see cref="DecodeBody"/> came to.</summary>
    internal enum Outcome
    {
        Done,        // every output row has been delivered
        Paused,      // the row limit was reached; call again
        Restart,     // the stream will not stream; decode it again with whole planes
    }

    /// <summary>
    /// Extra plane rows a strip holds on top of one unit. After a unit the upsampler's lowest row still
    /// to be read trails the newest decoded row by at most two (a component whose next output row sits one
    /// short of its unit boundary because another component's kernel blends a far row), so a unit plus
    /// two retained rows always fits. <c>BeginUnit</c> checks it rather than trusting this comment.
    /// </summary>
    private const int StripMargin = 2;

    internal int OutX => _s.OutX;
    internal int OutY => _s.OutY;
    internal int NextRow => _s.NextOut;

    /// <summary>What this decode held and which engine ran it (see <see cref="JpegDecodeStats"/>).</summary>
    internal JpegDecodeStats Stats => new(_s.PeakPlaneBytes, _s.UsePlanes, false, _s.StreamedScan ? _s.EntropyUnits : _s.TotalUnits, _s.TransformedUnits);

    public JpegCore(ReadOnlySpan<byte> data, int scale, bool wholePlanes = false, bool literalCmyk = false)
    {
        _data = data;
        _s = new State(scale, wholePlanes, literalCmyk);
        _marker = 0xff;
    }

    /// <summary>Goes on from a state <see cref="Save"/> kept, over the same data.</summary>
    internal JpegCore(ReadOnlySpan<byte> data, in State state)
    {
        _data = data;
        _s = state;
        _pos = state.Pos;
        _codeBuffer = state.CodeBuffer;
        _codeBits = state.CodeBits;
        _marker = state.Marker;
        _noMore = state.NoMore;
    }

    internal readonly State Save()
    {
        var state = _s;
        state.Pos = _pos;
        state.CodeBuffer = _codeBuffer;
        state.CodeBits = _codeBits;
        state.Marker = _marker;
        state.NoMore = _noMore;
        return state;
    }

    internal sealed class Component
    {
        public int Id, H, V, Tq, Hd, Ha;
        public int DcPred;
        public int X, Y;             // full-resolution sample dimensions
        public int W2, H2;           // scaled plane stride / height
        public byte[]? Data;         // strip (a few unit rows) or, in the plane fallback, the whole plane (W2 * H2)
        public bool DataPooled;      // Data came from ArrayPool (strips); whole planes are exact-size arrays
        public int StripBase;        // plane row held at Data's row 0 (always 0 for whole planes)
        public int StripRows;        // Data's capacity in plane rows
        public int Stride;           // Data's row length: W2, or (for a region's strip) just the block columns it reads
        public int ColBase;          // plane column held at Data's column 0 (0 unless a region's strip starts further in)
        public int Avail;            // plane rows decoded so far, counted from row 0; int.MaxValue once complete
        public int UnitBlockRows;    // block rows per unit: V for interleaved scans, 1 for a single component
        public short[]? Coeff;       // pooled coefficient store (progressive only)
        public int CoeffW, CoeffH;   // in 8×8 blocks (full resolution)
        public byte[]? LineBuf;      // pooled upsample row buffer (components that are not 1:1)

        // per-decode resample state (mirrors stb's stbi__resample)
        public int Hs, Vs, YStep, YPos, WLores, YsScaled;
        public int Line0, Line1;     // plane ROW indices (stb keeps offsets); the strip maps them to Data
        public int ResampleKind;
        public bool UsesFar;         // the kernel blends the far row as well as the near one

        // The columns the upsampler is run over, in this component's own samples: [WinA, WinA + WinN). The whole
        // row for a full decode; for a region, its columns plus the neighbour the horizontal kernels read beyond
        // each interior edge. CropOff is where the region's first pixel sits in the kernel's output.
        public int WinA, WinN, CropOff;

        // Block columns that are IDCT'd: everything, or just the ones that hold the window.
        public int BlkLo, BlkHi;
    }

    private enum ScanMode
    {
        Load,
        Header,
    }

    // ============================== public surface ==============================

    /// <summary>Parses SOI → SOF only; allocates nothing, decodes no entropy data.</summary>
    public JpegInfo ParseInfo()
    {
        DecodeHeader(ScanMode.Header);

        // Header-scan mode returns before the frame header computes the sampling
        // maxima, so derive subsampling directly from the component factors here.
        var hMax = 1;
        var vMax = 1;
        for (var i = 0; i < _s.ImgN; ++i)
        {
            hMax = Math.Max(hMax, _s.Comp[i].H);
            vMax = Math.Max(vMax, _s.Comp[i].V);
        }

        var subsampled = false;
        for (var i = 0; i < _s.ImgN; ++i)
        {
            if (_s.Comp[i].H != hMax || _s.Comp[i].V != vMax)
                subsampled = true;
        }

        return new JpegInfo(_s.ImgX, _s.ImgY, _s.ImgN, _s.Progressive) { ChromaSubsampled = subsampled };
    }

    /// <summary>
    /// Decodes <paramref name="data"/> and streams every output row to <paramref name="sink"/>, returning
    /// what the decode held. Owns the engine's lifetime: the buffers are returned on every path, including
    /// exceptions, and a stream that cannot be decoded a few rows at a time is decoded again with whole planes.
    /// </summary>
    /// <param name="forceWholePlanes">Diagnostic: run the whole-plane engine, which is stb's pipeline as it was
    /// before strips. Tests use it as the reference the strip pipeline has to reproduce byte for byte.</param>
    /// <param name="region">Decode only this rectangle of the output (see <see cref="SetRegion"/>); the sink then
    /// receives only its rows, <c>region.Width</c> pixels wide.</param>
    /// <param name="literalCmyk">A four-component stream's rows carry its CMYK samples (see
    /// <see cref="JpegDecoder.DecodeCmykTo"/>) instead of RGBA.</param>
    internal static JpegDecodeStats Run<TSink>(ReadOnlySpan<byte> data, int scale, ref TSink sink, bool forceWholePlanes = false, JpegRegion? region = null,
        bool literalCmyk = false)
        where TSink : IJpegRowSink, allows ref struct
    {
        var core = Open(data, scale, forceWholePlanes, region, literalCmyk);
        long peak;
        try
        {
            sink.Begin(core.OutX, core.OutY);
            if (core.DecodeBody(ref sink) == Outcome.Done)
                return core.Stats;

            peak = core._s.PeakPlaneBytes;
        }
        finally
        {
            core.ReturnBuffers();
        }

        // The stream would not stream (see DecodeBody). The sink has some of its rows already; the whole-plane
        // engine delivers all of them again from row 0.
        var again = Open(data, scale, wholePlanes: true, region, literalCmyk);
        try
        {
            again.DecodeBody(ref sink);
            var stats = again.Stats;
            return stats with { PeakPlaneBytes = Math.Max(peak, stats.PeakPlaneBytes), Restarted = true };
        }
        finally
        {
            again.ReturnBuffers();
        }
    }

    /// <summary>
    /// A core with its header read and any region set, ready for <see cref="DecodeBody"/>. Returns its buffers
    /// itself if that throws; after that they are the caller's to return.
    /// </summary>
    internal static JpegCore Open(ReadOnlySpan<byte> data, int scale, bool wholePlanes, JpegRegion? region, bool literalCmyk)
    {
        var core = new JpegCore(data, scale, wholePlanes, literalCmyk);
        try
        {
            core.ReadHeader();
            if (region is { } r)
                core.SetRegion(r);
            return core;
        }
        catch
        {
            core.ReturnBuffers();
            throw;
        }
    }

    /// <summary>
    /// Parses SOI → SOF and sets up the frame geometry (<see cref="OutX"/>, <see cref="OutY"/>, the MCU grid
    /// and the progressive coefficient stores). Decodes no entropy data and holds no sample memory yet.
    /// </summary>
    public void ReadHeader()
    {
        _s.RestartInterval = 0;
        DecodeHeader(ScanMode.Load);
    }

    /// <summary>
    /// Narrows the decode to a rectangle of the output (pixels at this decode's scale). Call after
    /// <see cref="ReadHeader"/>, before <see cref="DecodeBody"/>. Only the region's rows and columns are assembled
    /// and handed to the sink, which is asked for rows of <c>w * 4</c> bytes; everything else this class does for a
    /// full decode it does for the region, bit for bit (the row state machine is seeded where a full decode would
    /// have it at the region's first row, and the upsamplers see their real image edges only at real image edges).
    /// What decode work is left out is described at <see cref="PlanRows"/>, <see cref="PlanColumns"/> and
    /// <see cref="StreamScan"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The region is empty or not entirely inside the output.</exception>
    public void SetRegion(JpegRegion region)
    {
        var (x, y, w, h) = (region.X, region.Y, region.Width, region.Height);
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x > OutX - w || y > OutY - h)
        {
            throw new ArgumentException(
                $"Region ({x}, {y}) {w}×{h} is empty or not inside the {OutX}×{OutY} image at this scale.", nameof(region));
        }

        _s.Region = true;
        _s.CropX = x;
        _s.CropW = w;
        _s.NextOut = y;
        _s.OutEnd = y + h;
    }

    /// <summary>
    /// Decodes the scans and streams output rows to <paramref name="sink"/> until the image is done or
    /// <paramref name="rowLimit"/> is reached, and can be called again to go on from there (on this value or, over
    /// the same data, on a new one built from <see cref="Save"/>). <see cref="Outcome.Restart"/> says the stream
    /// cannot be decoded a few rows at a time and must be decoded again with whole planes
    /// (<c>Open(data, scale, wholePlanes: true, ...)</c>); the rows already delivered are then overwritten.
    /// That is the case when
    /// <list type="bullet">
    /// <item>a scan follows the one that streamed: today's decoder lets a later scan overwrite the blocks of an
    /// earlier one, and rows already delivered cannot be taken back, or</item>
    /// <item>an Adobe or JFIF marker after the scan changed the colour model: today's decoder converts with the
    /// state at the end of the stream, and the rows streamed used the state at the start of the scan.</item>
    /// </list>
    /// Neither occurs in a valid file; both are cheap to detect and are the only reasons for a restart.
    ///
    /// <para>Nothing after the last row the limit allows is decoded, except when that row is the image's last: then
    /// the rest of the marker loop runs in the same call, so what a whole decode raises after the scan (a DNL that
    /// does not match, a bad SOS) is raised here too.</para>
    /// </summary>
    /// <param name="rowLimit">One past the last output row (the image's own row number) this call may deliver.
    /// At least one more than <see cref="NextRow"/>.</param>
    public Outcome DecodeBody<TSink>(ref TSink sink, int rowLimit = int.MaxValue)
        where TSink : IJpegRowSink, allows ref struct
    {
        _limit = Math.Min(rowLimit, _s.OutEnd);
        if (_s.Stage == Stage.Start)
        {
            _s.NextMarker = GetMarker();
            _s.Stage = Stage.Markers;
        }

        while (true)
        {
            switch (_s.Stage)
            {
                case Stage.Markers:
                    if (!ReadMarkers(ref sink))
                        return Outcome.Restart;
                    break;

                case Stage.Scan:
                    if (!StreamScan(ref sink))
                        return Outcome.Paused;
                    break;

                case Stage.ScanZeros:
                    if (!FlushZeroUnits(ref sink))
                        return Outcome.Paused;
                    AfterScan();
                    break;

                case Stage.Finish:
                    if (!FinishStreamed(ref sink))
                        return Outcome.Paused;
                    _s.Stage = Stage.Complete;
                    break;

                case Stage.Complete:
                    if (_s.StreamedScan && (_s.Jfif != _s.StreamJfif || _s.App14ColorTransform != _s.StreamApp14))
                        return Outcome.Restart;
                    if (!CompleteImage(ref sink))
                        return Outcome.Paused;
                    _s.Stage = Stage.Done;
                    break;

                default:
                    return Outcome.Done;
            }
        }
    }

    /// <summary>
    /// Makes sure every output row has been delivered. Reached after the markers are exhausted, which for a
    /// salvaged stream can be before any scan, or before a progressive stream's <see cref="FinishStreamed"/>: the planes
    /// such a decode leaves are zero, and the same zero rows go through the same assembly as everything else.
    /// Returns false when the row limit stopped it.
    /// </summary>
    private bool CompleteImage<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        if (_s.UsePlanes)
        {
            EnsurePlanes(); // a stream with no scan at all still converts (zero) planes
            EmitAllRows(ref sink);
            return _s.NextOut >= _s.OutEnd;
        }

        if (_s.NextOut >= _s.OutEnd)
            return true;

        EnsureStrips();
        return FlushZeroUnits(ref sink);
    }

    // ============================== sample memory ==============================

    /// <summary>
    /// Per-component resample state, once. This is the setup stb's <c>stbi__resample</c> does before its row loop.
    /// </summary>
    private void PreparePipeline()
    {
        if (_s.PipelineReady)
            return;

        _s.PipelineReady = true;
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            c.Hs = _s.HMax / c.H;
            c.Vs = _s.VMax / c.V;
            c.YStep = c.Vs >> 1;
            c.WLores = (OutX + c.Hs - 1) / c.Hs;
            c.YPos = 0;
            c.Line0 = c.Line1 = 0;
            c.YsScaled = (c.Y + _s.Scale - 1) / _s.Scale;
            c.ResampleKind =
                c.Hs == 1 && c.Vs == 1 ? JpegResample.OneToOne :
                c.Hs == 1 && c.Vs == 2 ? JpegResample.V2 :
                c.Hs == 2 && c.Vs == 1 ? JpegResample.H2 :
                c.Hs == 2 && c.Vs == 2 ? JpegResample.Hv2 :
                JpegResample.Generic;
            c.UsesFar = c.ResampleKind == JpegResample.V2 || c.ResampleKind == JpegResample.Hv2;
            PlanColumns(c);

            // The 1:1 kernel aliases the plane row instead of copying it, so only the others need a buffer.
            if (c.ResampleKind != JpegResample.OneToOne)
                c.LineBuf = ArrayPool<byte>.Shared.Rent(_s.Region ? c.WinN * c.Hs + 3 : OutX + 3);
        }

        _s.IsRgb = ComputeIsRgb();
        if (_s.Region)
            PlanRows();
    }

    /// <summary>
    /// Which of the component's columns the upsampler runs over, and which block columns that needs. A full decode
    /// runs it over the whole row, which is the only place its kernels meet the image's own edges.
    ///
    /// <para>A region's window is its columns widened by one sample on each side wherever the kernel reads a
    /// horizontal neighbour (H2 and Hv2), and clipped to the row. The kernels treat the first and last sample they
    /// are given as the image edge, and their output for those two samples is the edge's, not the interior's. So the
    /// widening is what makes an <i>interior</i> window edge harmless: the samples it spoils are the margin, which
    /// is cropped away, and at a real image edge there is no margin and the kernel's edge rule is the right one.
    /// This is the kernels themselves, run unchanged, on a span of the row; no second copy of their arithmetic.</para>
    /// </summary>
    private void PlanColumns(Component c)
    {
        if (!_s.Region)
        {
            c.WinA = 0;
            c.WinN = c.WLores;
            c.CropOff = 0;
            c.BlkLo = 0;
            c.BlkHi = int.MaxValue;
            return;
        }

        var first = _s.CropX / c.Hs;
        var last = (_s.CropX + _s.CropW - 1) / c.Hs;
        var margin = c.ResampleKind == JpegResample.H2 || c.ResampleKind == JpegResample.Hv2;
        var a = margin ? Math.Max(0, first - 1) : first;
        var b = margin ? Math.Min(c.WLores, last + 2) : last + 1; // exclusive; last < WLores
        c.WinA = a;
        c.WinN = b - a;
        c.CropOff = _s.CropX - a * c.Hs;
        c.BlkLo = a / _s.BlockSize;
        c.BlkHi = (b - 1) / _s.BlockSize;
    }

    /// <summary>
    /// A region's rows. Puts each component's row state where a full decode has it when it reaches the region's
    /// first row (<see cref="SeedRows"/>), then works out which units that and the region's last row read, which
    /// is where the margin the vertical upsamplers need comes from: an output row on a unit boundary blends a
    /// plane row of the unit above (or below) whenever the kernel reads a far row.
    /// </summary>
    private void PlanRows()
    {
        var first = _s.NextOut;
        var last = _s.OutEnd - 1;
        var u0 = int.MaxValue;
        var u1 = 0;
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            var rowsPerUnit = c.UnitBlockRows * _s.BlockSize;
            SeedRows(c, first);
            u0 = Math.Min(u0, PlaneRowsRead(c).Lowest / rowsPerUnit);
            SeedRows(c, last);
            u1 = Math.Max(u1, PlaneRowsRead(c).Deepest / rowsPerUnit);
            SeedRows(c, first);
        }

        _s.UnitStart = u0;
        _s.UnitEnd = Math.Min(u1, _s.TotalUnits - 1) + 1;
        _s.UnitsPushed = u0;
    }

    /// <summary>
    /// Sets the component's row state to what stb's per-row loop leaves it at after <paramref name="j"/> rows,
    /// in closed form (the loop has no data dependence, so it can be jumped). <c>YStep</c> starts at
    /// <c>Vs/2</c> and wraps at <c>Vs</c>; each wrap moves <c>YPos</c> on and, until the plane's last row, moves
    /// <c>Line1</c> down one with <c>Line0</c> trailing it. <c>RegionDecodeTests</c> pins this against the loop itself
    /// by comparing every region with the matching crop of a full decode.
    /// </summary>
    private static void SeedRows(Component c, int j)
    {
        var total = (long)(c.Vs >> 1) + j;
        var wraps = (int)(total / c.Vs);
        c.YStep = (int)(total % c.Vs);
        c.YPos = wraps;
        c.Line1 = Math.Min(wraps, c.YsScaled - 1);
        c.Line0 = wraps == 0 ? 0 : Math.Min(wraps - 1, c.YsScaled - 1);
    }

    /// <summary>
    /// The shallowest and deepest plane rows the next output row reads, given the row state. A kernel that blends
    /// a far row reads both of <c>Line0</c>/<c>Line1</c>; one that does not reads only the near row, which is
    /// <c>Line1</c> in the lower half of a vertical expansion and <c>Line0</c> in the upper (see <see cref="EmitRow"/>).
    /// </summary>
    private static (int Lowest, int Deepest) PlaneRowsRead(Component c)
    {
        var yBot = c.YStep >= (c.Vs >> 1);
        var near = yBot ? c.Line1 : c.Line0;
        return (c.UsesFar ? c.Line0 : near, (c.UsesFar || yBot) ? c.Line1 : c.Line0);
    }

    private bool ComputeIsRgb() => _s.ImgN == 3 && (_s.RgbCount == 3 || (_s.App14ColorTransform == 0 && !_s.Jfif));

    /// <summary>
    /// Rents each component's strip: one unit of rows plus <see cref="StripMargin"/>, zeroed. The size is a
    /// function of the image's width and sampling and nothing else, a few hundred KB for a 5100-wide scan.
    /// The pool's power-of-two rounding can at worst double that, which is the cost of a second strip. It is
    /// not the 64 MiB rent a 33,660,000-byte whole plane costs (issue #28).
    /// </summary>
    private void EnsureStrips()
    {
        if (_s.StripsReady)
            return;

        _s.StripsReady = true;
        PreparePipeline();
        _s.StreamJfif = _s.Jfif;
        _s.StreamApp14 = _s.App14ColorTransform;

        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            c.StripRows = c.UnitBlockRows * _s.BlockSize + StripMargin;

            // A region's strip holds only the block columns it reads, and starts at the first unit it reads: the
            // plane rows and columns above and left of that are never written, and never read.
            c.ColBase = c.BlkLo * _s.BlockSize;
            c.Stride = _s.Region ? (c.BlkHi - c.BlkLo + 1) * _s.BlockSize : c.W2;
            var length = c.StripRows * c.Stride;
            c.Data = ArrayPool<byte>.Shared.Rent(length);
            c.DataPooled = true;
            // Zeroed as the whole plane was, so what a salvaged stream never writes is deterministic.
            c.Data.AsSpan(0, length).Clear();
            c.StripBase = _s.UnitStart * c.UnitBlockRows * _s.BlockSize;
            c.Avail = c.StripBase;
            _s.PeakPlaneBytes += c.Data.Length;
        }
    }

    /// <summary>
    /// Whole-image planes, for the cases that cannot stream (see <see cref="DecodeBody"/>). They are allocated at
    /// their exact size rather than rented: <c>ArrayPool&lt;byte&gt;.Shared</c> rounds a rent up to the next
    /// power of two, and a plane just over one (a 5100×6600 scan's 33,660,000 bytes) rented a 64 MiB array.
    /// A new array is zeroed by the runtime, as the rented planes were cleared.
    /// </summary>
    private void EnsurePlanes()
    {
        if (_s.PlanesReady)
            return;

        _s.PlanesReady = true;
        PreparePipeline();
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            var length = c.W2 * c.H2; // ≤ int.MaxValue, checked with the frame header
            c.Data = new byte[length];
            c.DataPooled = false;
            c.StripBase = 0;
            c.Stride = c.W2; // whole planes, even for a region: only the assembly is cropped
            c.ColBase = 0;
            c.StripRows = c.H2;
            c.Avail = int.MaxValue;
            _s.PeakPlaneBytes += length;
        }
    }

    /// <summary>Returns all pooled buffers. Safe to call multiple times.</summary>
    public void ReturnBuffers()
    {
        for (var i = 0; i < 4; ++i)
        {
            var c = _s.Comp[i];
            if (c.Data != null)
            {
                if (c.DataPooled)
                    ArrayPool<byte>.Shared.Return(c.Data);
                c.Data = null;
            }

            if (c.Coeff != null)
            {
                ArrayPool<short>.Shared.Return(c.Coeff);
                c.Coeff = null;
            }

            if (c.LineBuf != null)
            {
                ArrayPool<byte>.Shared.Return(c.LineBuf);
                c.LineBuf = null;
            }
        }
    }

    // ============================== strips: unit bookkeeping ==============================

    /// <summary>
    /// Before a unit's samples are written: slides each strip down so the plane rows the upsampler has not
    /// finished with sit at its top, and the unit lands after them. <c>Line0</c> is the lowest row any
    /// remaining output row can read (<c>Line1</c> only ever moves up from it), so everything under it is dead.
    /// </summary>
    private void BeginUnit()
    {
        ++_s.TransformedUnits;
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            var low = Math.Min(c.Line0, c.Avail);
            if (low > c.StripBase)
            {
                var keep = c.Avail - low;
                if (keep > 0)
                    c.Data.AsSpan((low - c.StripBase) * c.Stride, keep * c.Stride).CopyTo(c.Data); // memmove: overlap is fine
                c.StripBase = low;
            }

            if (c.Avail - c.StripBase + c.UnitBlockRows * _s.BlockSize > c.StripRows)
                throw new InvalidOperationException("JPEG: strip window overflow (decoder bug)");
        }
    }

    /// <summary>
    /// After a unit's samples are written: marks them available and assembles every output row they complete.
    /// The last unit marks everything available, because nothing will be written after it, and the rows that
    /// the upsampler clamps to the plane's last row are then ready.
    /// </summary>
    private void EndUnit<TSink>(int unit, ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        var last = unit == _s.TotalUnits - 1;
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            c.Avail = last ? int.MaxValue : (unit + 1) * c.UnitBlockRows * _s.BlockSize;
        }

        _s.UnitsPushed = unit + 1;
        EmitReadyRows(ref sink);
    }

    /// <summary>
    /// Zeroes plane columns <paramref name="fromCol"/>.. of the strip rows <paramref name="unit"/> occupies (the
    /// part of that range the strip holds: a region's strip starts at <c>ColBase</c>).
    /// </summary>
    private void ClearUnitColumns(Component c, int unit, int fromCol)
    {
        var from = Math.Clamp(fromCol - c.ColBase, 0, c.Stride);
        var rows = c.UnitBlockRows * _s.BlockSize;
        var first = unit * rows - c.StripBase;
        for (var r = 0; r < rows; ++r)
            c.Data.AsSpan((first + r) * c.Stride + from, c.Stride - from).Clear();
    }

    /// <summary>
    /// Pushes all-zero units through the assembly, from the first one not yet pushed. A zero plane is what today's
    /// decoder leaves wherever a scan did not reach, so a salvaged stream (restart interval run out, no scan,
    /// a bad marker, a progressive stream that never finished) converts the same zeros, blended with the rows
    /// above exactly as the whole planes were. Returns false when the row limit stopped it.
    /// </summary>
    private bool FlushZeroUnits<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        while (_s.UnitsPushed < _s.UnitEnd)
        {
            if (Drain(ref sink))
                return false;

            var u = _s.UnitsPushed;
            BeginUnit();
            for (var k = 0; k < _s.ImgN; ++k)
                ClearUnitColumns(_s.Comp[k], u, 0);
            EndUnit(u, ref sink);
        }

        return !Drain(ref sink);
    }

    // ============================== assembly ==============================

    /// <summary>
    /// Assembles every output row whose source rows are decoded. Whether the next row is ready is a function of
    /// stb's row state: the deepest plane row it reads is <c>Line1</c> (the far row, for kernels that blend
    /// it, and for the near row whenever it is the lower of the pair) or <c>Line0</c>.
    /// </summary>
    private void EmitReadyRows<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        while (_s.NextOut < _limit && NextRowIsReady())
        {
            EmitRow(_s.NextOut, ref sink);
            ++_s.NextOut;
        }
    }

    /// <summary>
    /// Emits the ready rows up to the limit, and says whether the limit stopped it with rows still owed. Every unit
    /// loop asks this before it begins a unit: a unit is only decoded once every ready row has been emitted, which
    /// is what keeps <see cref="StripMargin"/> at 2, and the rows not yet asked for wait in the strip as samples.
    /// </summary>
    private bool Drain<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        EmitReadyRows(ref sink);
        return _limit < _s.OutEnd && _s.NextOut >= _limit;
    }

    private bool NextRowIsReady()
    {
        for (var k = 0; k < _s.ImgN; ++k)
        {
            var c = _s.Comp[k];
            var need = (c.UsesFar || c.YStep >= (c.Vs >> 1)) ? c.Line1 : c.Line0;
            if (need >= c.Avail)
                return false;
        }

        return true;
    }

    /// <summary>The whole-plane engine: every plane is complete, so every row is ready.</summary>
    private void EmitAllRows<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        // Converted with the colour markers as they stand at the end of the stream, as stb does.
        _s.IsRgb = ComputeIsRgb();
        while (_s.NextOut < _limit)
        {
            EmitRow(_s.NextOut, ref sink);
            ++_s.NextOut;
        }
    }

    /// <summary>
    /// Upsamples and colour-converts output row <paramref name="j"/> into the sink: stb's per-row loop body,
    /// unchanged except that <c>Line0</c>/<c>Line1</c> are plane rows and the strip maps them to offsets, and that
    /// the columns are the window <see cref="PlanColumns"/> chose (all of them, for a full decode) cropped to the
    /// <c>_cropW</c> output pixels the sink wants.
    /// </summary>
    private void EmitRow<TSink>(int j, ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        // Current output-resolution row per component: (array, offset) because the
        // 1:1 kernel aliases the plane directly instead of copying.
        var rows = _s.Rows;
        var decodeN = _s.ImgN;
        var width = _s.CropW;

        for (var k = 0; k < decodeN; ++k)
        {
            var c = _s.Comp[k];
            var yBot = c.YStep >= (c.Vs >> 1);
            var inNear = ((yBot ? c.Line1 : c.Line0) - c.StripBase) * c.Stride;
            var inFar = ((yBot ? c.Line0 : c.Line1) - c.StripBase) * c.Stride;
            if (c.ResampleKind == JpegResample.OneToOne)
            {
                rows[k] = (c.Data!, inNear + (_s.CropX - c.ColBase));
            }
            else
            {
                var shift = c.WinA - c.ColBase;
                JpegResample.Row(c.ResampleKind, c.LineBuf, c.Data, inNear + shift, inFar + shift, c.WinN, c.Hs);
                rows[k] = (c.LineBuf!, c.CropOff);
            }

            if (++c.YStep >= c.Vs)
            {
                c.YStep = 0;
                c.Line0 = c.Line1;
                if (++c.YPos < c.YsScaled)
                    ++c.Line1;
            }
        }

        var outRow = sink.RowBuffer(j);
        var y = rows[0].Arr.AsSpan(rows[0].Off);

        if (_s.ImgN == 3)
        {
            if (_s.IsRgb)
            {
                var g = rows[1].Arr.AsSpan(rows[1].Off);
                var b = rows[2].Arr.AsSpan(rows[2].Off);
                for (var i = 0; i < width; ++i)
                {
                    outRow[i * 4 + 0] = y[i];
                    outRow[i * 4 + 1] = g[i];
                    outRow[i * 4 + 2] = b[i];
                    outRow[i * 4 + 3] = 255;
                }
            }
            else
            {
                JpegColor.YCbCrToRgbaRow(outRow, y, rows[1].Arr.AsSpan(rows[1].Off), rows[2].Arr.AsSpan(rows[2].Off), width);
            }
        }
        else if (_s.ImgN == 4)
        {
            var c1 = rows[1].Arr.AsSpan(rows[1].Off);
            var c2 = rows[2].Arr.AsSpan(rows[2].Off);
            var c3 = rows[3].Arr.AsSpan(rows[3].Off);
            if (_s.LiteralCmyk)
            {
                // CMYK as libjpeg's JCS_CMYK output gives it: a YCCK stream (transform 2) converted back, C = 255 - R
                // and so on with K as stored (jdcolor.c ycck_cmyk_convert); every other stream, tagged transform 0
                // or untagged, as stored. Never inverted for the Adobe marker.
                if (_s.App14ColorTransform == 2)
                {
                    JpegColor.YCbCrToRgbaRow(outRow, y, c1, c2, width);
                    for (var i = 0; i < width; ++i)
                    {
                        outRow[i * 4 + 0] = (byte)(255 - outRow[i * 4 + 0]);
                        outRow[i * 4 + 1] = (byte)(255 - outRow[i * 4 + 1]);
                        outRow[i * 4 + 2] = (byte)(255 - outRow[i * 4 + 2]);
                        outRow[i * 4 + 3] = c3[i];
                    }
                }
                else
                {
                    for (var i = 0; i < width; ++i)
                    {
                        outRow[i * 4 + 0] = y[i];
                        outRow[i * 4 + 1] = c1[i];
                        outRow[i * 4 + 2] = c2[i];
                        outRow[i * 4 + 3] = c3[i];
                    }
                }
            }
            else if (_s.App14ColorTransform == 0)
            {
                // Plain Adobe CMYK: fold K into each ink channel.
                for (var i = 0; i < width; ++i)
                {
                    var m = c3[i];
                    outRow[i * 4 + 0] = JpegColor.Blinn8x8(y[i], m);
                    outRow[i * 4 + 1] = JpegColor.Blinn8x8(c1[i], m);
                    outRow[i * 4 + 2] = JpegColor.Blinn8x8(c2[i], m);
                    outRow[i * 4 + 3] = 255;
                }
            }
            else if (_s.App14ColorTransform == 2)
            {
                // YCCK: YCbCr → RGB, invert to CMY, then fold K.
                JpegColor.YCbCrToRgbaRow(outRow, y, c1, c2, width);
                for (var i = 0; i < width; ++i)
                {
                    var m = c3[i];
                    outRow[i * 4 + 0] = JpegColor.Blinn8x8((byte)(255 - outRow[i * 4 + 0]), m);
                    outRow[i * 4 + 1] = JpegColor.Blinn8x8((byte)(255 - outRow[i * 4 + 1]), m);
                    outRow[i * 4 + 2] = JpegColor.Blinn8x8((byte)(255 - outRow[i * 4 + 2]), m);
                }
            }
            else
            {
                // No (or unrecognised) transform tag — stb treats it as YCbCr.
                JpegColor.YCbCrToRgbaRow(outRow, y, c1, c2, width);
            }
        }
        else // grayscale
        {
            for (var i = 0; i < width; ++i)
            {
                var v = y[i];
                outRow[i * 4 + 0] = v;
                outRow[i * 4 + 1] = v;
                outRow[i * 4 + 2] = v;
                outRow[i * 4 + 3] = 255;
            }
        }

        sink.RowDone(j);
    }

    // ============================== byte reader ==============================

    private bool AtEof => _pos >= _data.Length;

    private byte Get8() => _pos < _data.Length ? _data[_pos++] : (byte)0;

    private int Get16()
    {
        int hi = Get8();
        return (hi << 8) | Get8();
    }

    private void Skip(int n) => _pos = Math.Min(_data.Length, _pos + n);

    // ============================== bit reader ==============================

    private static readonly uint[] Bmask =
        { 0, 1, 3, 7, 15, 31, 63, 127, 255, 511, 1023, 2047, 4095, 8191, 16383, 32767, 65535 };

    private static readonly int[] Jbias =
        { 0, -1, -3, -7, -15, -31, -63, -127, -255, -511, -1023, -2047, -4095, -8191, -16383, -32767 };

    private static readonly byte[] Dezigzag =
    {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7,
        14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63,
        // padding so a run can overshoot to k=79 without bounds failure, as in stb
        63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
    };

    private void GrowBuffer()
    {
        do
        {
            var b = _noMore ? 0u : Get8();
            if (b == 0xff)
            {
                int c = Get8();
                while (c == 0xff)
                    c = Get8();

                if (c != 0)
                {
                    // A real marker terminates entropy data; remember it and feed
                    // zero bits from here on (stb's "nomore" mechanism).
                    _marker = (byte)c;
                    _noMore = true;
                    return;
                }
                // 0xFF00 is a stuffed literal 0xFF byte — fall through with b = 0xff.
            }

            _codeBuffer |= b << (24 - _codeBits);
            _codeBits += 8;
        } while (_codeBits <= 24);
    }

    private int HuffDecode(JpegHuffman h)
    {
        if (_codeBits < 16)
            GrowBuffer();

        var c = (int)((_codeBuffer >> (32 - JpegHuffman.FastBits)) & ((1 << JpegHuffman.FastBits) - 1));
        int k = h.Fast[c];
        if (k < 255)
        {
            int s = h.Size[k];
            if (s > _codeBits)
                return -1;
            _codeBuffer <<= s;
            _codeBits -= s;
            return h.Values[k];
        }

        // Slow path: walk the canonical maxcode ladder above FastBits.
        var temp = _codeBuffer >> 16;
        for (k = JpegHuffman.FastBits + 1; ; ++k)
            if (temp < h.MaxCode[k])
                break;

        if (k == 17)
        {
            _codeBits -= 16;
            return -1;
        }

        if (k > _codeBits)
            return -1;
        c = (int)(((_codeBuffer >> (32 - k)) & Bmask[k]) + h.Delta[k]);
        if (c < 0 || c >= 256)
            return -1;
        _codeBits -= k;
        _codeBuffer <<= k;
        return h.Values[c];
    }

    /// <summary>Receives n magnitude bits and sign-extends per the JPEG EXTEND procedure.</summary>
    private int ExtendReceive(int n)
    {
        if (_codeBits < n)
            GrowBuffer();
        if (_codeBits < n)
            return 0; // ran out of bits in a corrupt/truncated stream

        var sgn = (int)(_codeBuffer >> 31);
        var k = BitOperations.RotateLeft(_codeBuffer, n);
        _codeBuffer = k & ~Bmask[n];
        k &= Bmask[n];
        _codeBits -= n;
        return (int)k + (Jbias[n] & (sgn - 1));
    }

    private int GetBits(int n)
    {
        if (_codeBits < n)
            GrowBuffer();
        if (_codeBits < n)
            return 0;

        var k = BitOperations.RotateLeft(_codeBuffer, n);
        _codeBuffer = k & ~Bmask[n];
        k &= Bmask[n];
        _codeBits -= n;
        return (int)k;
    }

    private bool GetBit()
    {
        if (_codeBits < 1)
            GrowBuffer();
        if (_codeBits < 1)
            return false;

        var k = _codeBuffer;
        _codeBuffer <<= 1;
        --_codeBits;
        return (k & 0x80000000) != 0;
    }

    // ============================== block decode ==============================

    private void DecodeBlock(scoped Span<short> data, JpegHuffman hdc, JpegHuffman hac, short[] fac, int b, ushort[] dequant)
    {
        if (_codeBits < 16)
            GrowBuffer();
        var t = HuffDecode(hdc);
        if (t < 0 || t > 15)
            throw Err("bad huffman code");

        data.Clear();
        var diff = t != 0 ? ExtendReceive(t) : 0;
        if (!AddIntsValid(_s.Comp[b].DcPred, diff))
            throw Err("bad delta");
        var dc = _s.Comp[b].DcPred + diff;
        _s.Comp[b].DcPred = dc;
        if (!Mul2ShortsValid(dc, dequant[0]))
            throw Err("can't merge dc and ac");
        data[0] = (short)(dc * dequant[0]);

        var k = 1;
        do
        {
            if (_codeBits < 16)
                GrowBuffer();

            // Fast-AC: run length, value, and code length resolved in one lookup
            // when everything fits in the 9-bit window.
            var c = (int)((_codeBuffer >> (32 - JpegHuffman.FastBits)) & ((1 << JpegHuffman.FastBits) - 1));
            int r = fac[c];
            int s;
            if (r != 0)
            {
                k += (r >> 4) & 15;
                s = r & 15;
                if (s > _codeBits)
                    throw Err("bad huffman code");
                _codeBuffer <<= s;
                _codeBits -= s;
                var zig = Dezigzag[k++];
                data[zig] = (short)((r >> 8) * dequant[zig]);
            }
            else
            {
                var rs = HuffDecode(hac);
                if (rs < 0)
                    throw Err("bad huffman code");
                s = rs & 15;
                r = rs >> 4;
                if (s == 0)
                {
                    if (rs != 0xf0)
                        break; // EOB
                    k += 16;   // ZRL
                }
                else
                {
                    k += r;
                    var zig = Dezigzag[k++];
                    data[zig] = (short)(ExtendReceive(s) * dequant[zig]);
                }
            }
        } while (k < 64);
    }

    private void DecodeBlockProgDc(scoped Span<short> data, JpegHuffman hdc, int b)
    {
        if (_s.SpecEnd != 0)
            throw Err("can't merge dc and ac");
        if (_codeBits < 16)
            GrowBuffer();

        if (_s.SuccHigh == 0)
        {
            // First DC scan: full magnitude at succ_low precision.
            data.Clear();
            var t = HuffDecode(hdc);
            if (t < 0 || t > 15)
                throw Err("can't merge dc and ac");
            var diff = t != 0 ? ExtendReceive(t) : 0;
            if (!AddIntsValid(_s.Comp[b].DcPred, diff))
                throw Err("bad delta");
            var dc = _s.Comp[b].DcPred + diff;
            _s.Comp[b].DcPred = dc;
            if (!Mul2ShortsValid(dc, 1 << _s.SuccLow))
                throw Err("can't merge dc and ac");
            data[0] = (short)(dc * (1 << _s.SuccLow));
        }
        else
        {
            // DC refinement: one bit per block.
            if (GetBit())
                data[0] = (short)(data[0] + (1 << _s.SuccLow));
        }
    }

    private void DecodeBlockProgAc(scoped Span<short> data, JpegHuffman hac, short[] fac)
    {
        if (_s.SpecStart == 0)
            throw Err("can't merge dc and ac");

        if (_s.SuccHigh == 0)
        {
            // First AC scan for this band.
            var shift = _s.SuccLow;
            if (_s.EobRun != 0)
            {
                --_s.EobRun;
                return;
            }

            var k = _s.SpecStart;
            do
            {
                if (_codeBits < 16)
                    GrowBuffer();
                var c = (int)((_codeBuffer >> (32 - JpegHuffman.FastBits)) & ((1 << JpegHuffman.FastBits) - 1));
                int r = fac[c];
                int s;
                if (r != 0)
                {
                    k += (r >> 4) & 15;
                    s = r & 15;
                    if (s > _codeBits)
                        throw Err("bad huffman code");
                    _codeBuffer <<= s;
                    _codeBits -= s;
                    var zig = Dezigzag[k++];
                    data[zig] = (short)((r >> 8) * (1 << shift));
                }
                else
                {
                    var rs = HuffDecode(hac);
                    if (rs < 0)
                        throw Err("bad huffman code");
                    s = rs & 15;
                    r = rs >> 4;
                    if (s == 0)
                    {
                        if (r < 15)
                        {
                            _s.EobRun = 1 << r;
                            if (r != 0)
                                _s.EobRun += GetBits(r);
                            --_s.EobRun;
                            break;
                        }

                        k += 16;
                    }
                    else
                    {
                        k += r;
                        var zig = Dezigzag[k++];
                        data[zig] = (short)(ExtendReceive(s) * (1 << shift));
                    }
                }
            } while (k <= _s.SpecEnd);
        }
        else
        {
            // AC refinement: correction bits for already-nonzero coefficients,
            // newly-significant coefficients placed after `r` zero-history slots.
            var bit = (short)(1 << _s.SuccLow);

            if (_s.EobRun != 0)
            {
                --_s.EobRun;
                for (var k = _s.SpecStart; k <= _s.SpecEnd; ++k)
                {
                    ref var p = ref data[Dezigzag[k]];
                    if (p != 0 && GetBit() && (p & bit) == 0)
                        p = p > 0 ? (short)(p + bit) : (short)(p - bit);
                }
            }
            else
            {
                var k = _s.SpecStart;
                do
                {
                    var rs = HuffDecode(hac);
                    if (rs < 0)
                        throw Err("bad huffman code");
                    var s = rs & 15;
                    var r = rs >> 4;
                    var newCoeff = 0;
                    if (s == 0)
                    {
                        if (r < 15)
                        {
                            _s.EobRun = (1 << r) - 1;
                            if (r != 0)
                                _s.EobRun += GetBits(r);
                            r = 64; // never reaches the newCoeff write below
                        }
                    }
                    else
                    {
                        if (s != 1)
                            throw Err("bad huffman code");
                        newCoeff = GetBit() ? bit : -bit;
                    }

                    while (k <= _s.SpecEnd)
                    {
                        ref var p = ref data[Dezigzag[k++]];
                        if (p != 0)
                        {
                            if (GetBit() && (p & bit) == 0)
                                p = p > 0 ? (short)(p + bit) : (short)(p - bit);
                        }
                        else
                        {
                            if (r == 0)
                            {
                                p = (short)newCoeff;
                                break;
                            }

                            --r;
                        }
                    }
                } while (k <= _s.SpecEnd);
            }
        }
    }

    // ============================== scan orchestration ==============================

    private byte GetMarker()
    {
        byte x;
        if (_marker != 0xff)
        {
            x = _marker;
            _marker = 0xff;
            return x;
        }

        x = Get8();
        if (x != 0xff)
            return 0xff;
        while (x == 0xff)
            x = Get8(); // consume fill bytes (returns 0 at EOF, exiting the loop)

        return x;
    }

    private void Reset()
    {
        _codeBits = 0;
        _codeBuffer = 0;
        _noMore = false;
        _s.Comp[0].DcPred = _s.Comp[1].DcPred = _s.Comp[2].DcPred = _s.Comp[3].DcPred = 0;
        _marker = 0xff;
        _s.Todo = _s.RestartInterval != 0 ? _s.RestartInterval : 0x7fffffff;
        _s.EobRun = 0;
    }

    /// <summary>
    /// Restart-interval bookkeeping after each MCU (or each block in
    /// non-interleaved scans). Returns false when the scan is over: the interval
    /// expired and no RSTn marker follows it (the next marker belongs to the
    /// caller), or the stream ended. Bytes left between the interval's data and its
    /// marker are passed over (<see cref="SkipToRestartMarker"/>).
    /// </summary>
    private bool CheckRestart()
    {
        if (--_s.Todo > 0)
            return true;

        if (_codeBits < 24)
            GrowBuffer();
        // A marker the bit buffer reached is taken whatever its number.
        if (!(_marker >= 0xd0 && _marker <= 0xd7) && !(_marker == 0xff && SkipToRestartMarker()))
            return false;
        _s.NextRestart = (_s.NextRestart + 1) & 7;
        Reset();
        return true;
    }

    /// <summary>
    /// The interval is used up and the bit buffer has not reached a marker: some encoders fill each interval up with a
    /// few bytes before its RSTn. Looks for the next marker and, if it is the RSTn that is next in the RST0..RST7 cycle,
    /// moves behind it, whether the bytes passed over are padding or damage (nothing here can tell). For anything else
    /// (another marker, an RSTn out of the cycle, the end of the data) nothing moves, so the scan ends as if this had not
    /// looked.
    /// </summary>
    private bool SkipToRestartMarker()
    {
        var p = _pos;
        if (!TryFindMarker(ref p, out var code) || code != 0xD0 + _s.NextRestart)
            return false;

        _pos = p + 2;
        return true;
    }

    /// <summary>
    /// Moves <paramref name="p"/> to the <c>0xFF</c> of the next marker in entropy-coded data, and reads its code. Plain
    /// bytes, stuffed <c>FF 00</c> and fill <c>FF</c> are passed over. False when the data ends first.
    /// </summary>
    private readonly bool TryFindMarker(ref int p, out byte code)
    {
        code = 0;
        while (true)
        {
            var ff = _data.Slice(p).IndexOf((byte)0xFF);
            if (ff < 0 || p + ff + 1 >= _data.Length)
                return false;

            p += ff;
            code = _data[p + 1];
            if (code == 0x00)
                p += 2; // a stuffed byte
            else if (code == 0xFF)
                p += 1; // a fill byte: the next 0xFF may start the marker
            else
                return true;
        }
    }

    private void ParseEntropyCodedData()
    {
        Reset();
        _s.NextRestart = 0;
        if (!_s.Progressive)
        {
            Span<short> data = stackalloc short[64];
            if (_s.ScanN == 1)
            {
                // Non-interleaved: this component's own block grid, no MCU padding.
                var n = _s.Order[0];
                var c = _s.Comp[n];
                var w = (c.X + 7) >> 3;
                var h = (c.Y + 7) >> 3;
                for (var j = 0; j < h; ++j)
                {
                    for (var i = 0; i < w; ++i)
                    {
                        DecodeBlock(data, _s.HuffDc[c.Hd], _s.HuffAc[c.Ha], _s.FastAc[c.Ha], n, _s.Dequant[c.Tq]);
                        IdctToPlane(c, i, j, data);
                        if (!CheckRestart())
                            return;
                    }
                }
            }
            else
            {
                // Interleaved: full MCU sweep, h×v blocks per component per MCU.
                for (var j = 0; j < _s.McuY; ++j)
                {
                    for (var i = 0; i < _s.McuX; ++i)
                    {
                        for (var k = 0; k < _s.ScanN; ++k)
                        {
                            var n = _s.Order[k];
                            var c = _s.Comp[n];
                            for (var y = 0; y < c.V; ++y)
                            {
                                for (var x = 0; x < c.H; ++x)
                                {
                                    DecodeBlock(data, _s.HuffDc[c.Hd], _s.HuffAc[c.Ha], _s.FastAc[c.Ha], n, _s.Dequant[c.Tq]);
                                    IdctToPlane(c, i * c.H + x, j * c.V + y, data);
                                }
                            }
                        }

                        if (!CheckRestart())
                            return;
                    }
                }
            }
        }
        else
        {
            if (_s.ScanN == 1)
            {
                var n = _s.Order[0];
                var c = _s.Comp[n];
                var w = (c.X + 7) >> 3;
                var h = (c.Y + 7) >> 3;
                for (var j = 0; j < h; ++j)
                {
                    for (var i = 0; i < w; ++i)
                    {
                        var coeff = c.Coeff.AsSpan(64 * (i + j * c.CoeffW), 64);
                        if (_s.SpecStart == 0)
                            DecodeBlockProgDc(coeff, _s.HuffDc[c.Hd], n);
                        else
                            DecodeBlockProgAc(coeff, _s.HuffAc[c.Ha], _s.FastAc[c.Ha]);
                        if (!CheckRestart())
                            return;
                    }
                }
            }
            else
            {
                // Interleaved progressive scans carry DC only (spec: AC scans are
                // always single-component).
                for (var j = 0; j < _s.McuY; ++j)
                {
                    for (var i = 0; i < _s.McuX; ++i)
                    {
                        for (var k = 0; k < _s.ScanN; ++k)
                        {
                            var n = _s.Order[k];
                            var c = _s.Comp[n];
                            for (var y = 0; y < c.V; ++y)
                            {
                                for (var x = 0; x < c.H; ++x)
                                {
                                    var x2 = i * c.H + x;
                                    var y2 = j * c.V + y;
                                    var coeff = c.Coeff.AsSpan(64 * (x2 + y2 * c.CoeffW), 64);
                                    DecodeBlockProgDc(coeff, _s.HuffDc[c.Hd], n);
                                }
                            }
                        }

                        if (!CheckRestart())
                            return;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Where the streamed scan's entropy decoding starts, and the bit reader set up to go from there.
    /// </summary>
    private void BeginScan()
    {
        // What a full decode does, narrowed to a region: entropy-decode from the unit the region starts in (found
        // through the restart markers, when there are any) to the one it ends in, and IDCT and assemble only the
        // units from _unitStart on. For a full decode _unitStart is 0, _unitEnd the frame's, and the seek is a no-op.
        var firstUnit = 0;
        var firstMcu = 0;
        _s.NextRestart = 0;
        if (_s.Region && _s.RestartInterval != 0)
            SeekToRestartInterval(McusPerUnit(), out firstUnit, out firstMcu);

        Reset();
        _s.ScanFirstUnit = firstUnit;
        _s.ScanFirstMcu = firstMcu;
        _s.ScanUnit = firstUnit;
    }

    // A single component is scanned on its own block grid (no MCU padding) and restarts count blocks; otherwise
    // an MCU is the interleaved h×v blocks of every component. A unit is one row of either.
    private readonly int McusPerUnit() => _s.ImgN == 1 ? (_s.Comp[_s.Order[0]].X + 7) >> 3 : _s.McuX;

    /// <summary>
    /// Baseline, one scan that carries every component (interleaved, or the only component): entropy-decode a
    /// unit, IDCT it into the strips, assemble what that completes, and go on. Same block order, restart handling
    /// and salvage as <see cref="ParseEntropyCodedData"/>; the planes it would leave are what the strips hold at the
    /// time, and what a scan never reaches is zero rows. Returns false when the row limit stopped it, to go on at
    /// the unit it was about to decode.
    /// </summary>
    private bool StreamScan<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        var single = _s.ImgN == 1;
        var mcusPerUnit = McusPerUnit();

        Span<short> data = stackalloc short[64];
        for (; _s.ScanUnit < _s.UnitEnd; ++_s.ScanUnit)
        {
            if (Drain(ref sink))
                return false;

            var j = _s.ScanUnit;

            // Units above the region are decoded only to keep the bit stream in step: no strip rows, no IDCT.
            var emit = j >= _s.UnitStart;
            if (emit)
                BeginUnit();
            ++_s.EntropyUnits;

            for (var i = j == _s.ScanFirstUnit ? _s.ScanFirstMcu : 0; i < mcusPerUnit; ++i)
            {
                if (single)
                {
                    var n = _s.Order[0];
                    var c = _s.Comp[n];
                    DecodeBlock(data, _s.HuffDc[c.Hd], _s.HuffAc[c.Ha], _s.FastAc[c.Ha], n, _s.Dequant[c.Tq]);
                    if (emit && InColumns(c, i))
                        IdctToPlane(c, i, j, data);
                }
                else
                {
                    for (var k = 0; k < _s.ScanN; ++k)
                    {
                        var n = _s.Order[k];
                        var c = _s.Comp[n];
                        for (var y = 0; y < c.V; ++y)
                        {
                            for (var x = 0; x < c.H; ++x)
                            {
                                DecodeBlock(data, _s.HuffDc[c.Hd], _s.HuffAc[c.Ha], _s.FastAc[c.Ha], n, _s.Dequant[c.Tq]);
                                var bx = i * c.H + x;
                                if (emit && InColumns(c, bx))
                                    IdctToPlane(c, bx, j * c.V + y, data);
                            }
                        }
                    }
                }

                if (!CheckRestart())
                {
                    EndScanEarly(j, i + 1, ref sink);
                    return true;
                }
            }

            if (emit)
                EndUnit(j, ref sink);
        }

        if (Drain(ref sink))
            return false;

        // A region stops here, mid-stream: the rest of the scan, and whatever follows it, is not read. The marker
        // loop ends the decode when it finds the entropy data where a marker should be.
        AfterScan();
        return true;
    }

    /// <summary>
    /// The scan stopped after the last whole MCU (block) of <paramref name="unit"/>'s first
    /// <paramref name="doneMcus"/>: its restart interval ran out with no RSTn to go on from, or the stream ended there. That is also how
    /// every scan with a restart interval that divides the image ends (the last interval's RSTn never comes), where
    /// nothing is left to zero. What the scan did not decode is zero in today's planes: the rest of this unit's
    /// rows, and every unit below, which <see cref="Stage.ScanZeros"/> pushes. (A region only has the units it reads
    /// to zero, and none at all when the scan stopped before reaching them.)
    /// </summary>
    private void EndScanEarly<TSink>(int unit, int doneMcus, ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        if (unit >= _s.UnitStart)
        {
            for (var k = 0; k < _s.ImgN; ++k)
            {
                var c = _s.Comp[k];
                var doneBlockCols = _s.ImgN == 1 ? doneMcus : doneMcus * c.H;
                ClearUnitColumns(c, unit, Math.Min(doneBlockCols * _s.BlockSize, c.W2));
            }

            EndUnit(unit, ref sink);
        }

        _s.Stage = Stage.ScanZeros;
    }

    /// <summary>
    /// Moves the byte position to the start of the restart interval that contains the first MCU a region needs,
    /// so that the intervals before it are never entropy-decoded. Interval <c>r</c> starts after the <c>r</c>th
    /// RSTn marker, with its bit reader and DC predictors reset, which is exactly the state <see cref="Reset"/> sets;
    /// so decoding from there is the same decode the full one does from that point on.
    ///
    /// <para>The markers are counted, not trusted: each must be the next one in the RST0..RST7 cycle, and the scan
    /// must not end (EOI, any other marker, end of data) before the interval is reached. If the sequence does not
    /// check out, nothing moves and the decode starts from the top of the scan, as a full decode does, which is
    /// also what reproduces a damaged stream's salvage exactly. What is not checked is the size of the intervals
    /// that are skipped: the full decode takes DRI MCUs per interval and passes over whatever is left before the
    /// marker (padding), and a stream whose intervals hold fewer than that (corrupt, not just truncated) is one a skip
    /// cannot tell from a good one.</para>
    /// </summary>
    /// <param name="unit">The unit the decode starts in: at most the region's first.</param>
    /// <param name="mcu">The MCU of that unit it starts at; 0 unless the interval starts mid-row.</param>
    private void SeekToRestartInterval(int mcusPerUnit, out int unit, out int mcu)
    {
        unit = 0;
        mcu = 0;
        var interval = (int)((long)_s.UnitStart * mcusPerUnit / _s.RestartInterval);
        if (interval == 0 || !TryFindRestartInterval(interval, out var at))
            return;

        _pos = at;
        _s.NextRestart = interval & 7;
        var start = (long)interval * _s.RestartInterval; // the first MCU of that interval; <= the region's first
        unit = (int)(start / mcusPerUnit);
        mcu = (int)(start % mcusPerUnit);
    }

    /// <summary>
    /// The byte position just after the <paramref name="interval"/>th RSTn marker of the entropy-coded data at
    /// the current position (so where interval <paramref name="interval"/> begins), or false when the data does not
    /// have that many markers in sequence. A marker is <c>0xFF</c> then a code that is neither <c>0x00</c> (a stuffed
    /// data byte) nor <c>0xFF</c> (fill, which may precede the code); see <see cref="TryFindMarker"/>.
    /// </summary>
    private bool TryFindRestartInterval(int interval, out int position)
    {
        position = 0;
        var p = _pos;
        for (var r = 0; r < interval; ++r)
        {
            if (!TryFindMarker(ref p, out var code) || code != 0xD0 + (r & 7))
                return false; // EOI, another marker, an RSTn out of sequence, or the end of the data

            p += 2;
        }

        position = p;
        return true;
    }

    /// <summary>
    /// Whether the scan just parsed carries every component exactly once, so that it alone fills the planes and
    /// can stream. A single-component frame qualifies on its own scan. A scan that names a component twice, or
    /// leaves one out, would leave a plane at zero in a way whole planes reproduce trivially, so it keeps them.
    /// </summary>
    private bool ScanCoversEveryComponent()
    {
        if (_s.ImgN == 1)
            return _s.ScanN == 1;
        if (_s.ScanN != _s.ImgN)
            return false;

        var seen = 0;
        for (var i = 0; i < _s.ScanN; ++i)
            seen |= 1 << _s.Order[i];
        return seen == (1 << _s.ImgN) - 1;
    }

    /// <summary>
    /// For a caller that cannot take rows back (<see cref="JpegRowReader"/>): whether this stream, streamed, would later
    /// ask for <see cref="Outcome.Restart"/>. That is a baseline stream whose first scan carries every component, followed
    /// by a further SOS, or by a JFIF or Adobe marker that changes the colour model. Nothing is entropy-decoded: the
    /// bytes of the scan are skipped, and the markers behind it are followed as <see cref="ReadMarkers"/> follows them,
    /// up to the first EOI (a second JPEG behind it, as an Ultra HDR gain map, is not looked at). The walk may look
    /// further than a decode that salvages would, which only costs whole planes; the pixels are the same. An error on
    /// the way is not thrown here: the decode meets it itself.
    /// <para>Call on a core that has decoded nothing, and use it for nothing else. It rents no buffer.</para>
    /// </summary>
    internal bool LaterMarkersNeedWholePlanes()
    {
        try
        {
            DecodeHeader(ScanMode.Header);
            if (_s.Progressive)
                return false;

            var m = (int)GetMarker();
            while (m != 0xda)
            {
                if (m == 0xd9 || !WalkMarker(m))
                    return false;
                m = GetMarker();
            }

            ProcessScanHeader();
            if (!ScanCoversEveryComponent())
                return false; // the engine takes whole planes for this itself

            var jfif = _s.Jfif;
            var app14 = _s.App14ColorTransform;
            if (!SkipEntropyData())
                return false;

            m = GetMarker();
            while (m != 0xd9)
            {
                if (m == 0xda)
                    return true;
                if (!WalkMarker(m))
                    break;
                m = GetMarker();
            }

            return _s.Jfif != jfif || _s.App14ColorTransform != app14;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>One marker segment other than SOS and EOI; false where <see cref="ReadMarkers"/> stops or throws.</summary>
    private bool WalkMarker(int m)
    {
        if (m != 0xdc)
            return ProcessMarker(m);

        var ld = Get16();
        var nl = Get16();
        return ld == 4 && nl == _s.ImgY;
    }

    /// <summary>
    /// Moves to the first marker behind the scan header that is not part of the entropy data: stuffed bytes, fill bytes
    /// and RSTn are passed over. False when the data ends first.
    /// </summary>
    private bool SkipEntropyData()
    {
        var p = _pos;
        while (true)
        {
            var ff = _data.Slice(p).IndexOf((byte)0xFF);
            if (ff < 0 || p + ff + 1 >= _data.Length)
                return false;

            p += ff;
            var code = _data[p + 1];
            if (code == 0x00 || code is >= 0xD0 and <= 0xD7)
                p += 2;
            else if (code == 0xFF)
                p += 1;
            else
            {
                _pos = p;
                return true;
            }
        }
    }

    /// <summary>
    /// Progressive only: dequantize the accumulated coefficients and IDCT every block, a unit at a time, from the
    /// first one not yet pushed. Returns false when the row limit stopped it.
    /// </summary>
    private bool FinishStreamed<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        EnsureStrips();
        Span<short> block = stackalloc short[64];
        while (_s.UnitsPushed < _s.UnitEnd)
        {
            if (Drain(ref sink))
                return false;

            var u = _s.UnitsPushed;
            BeginUnit();
            for (var n = 0; n < _s.ImgN; ++n)
            {
                var c = _s.Comp[n];
                var dequant = _s.Dequant[c.Tq];
                var w = (c.X + 7) >> 3;
                var h = (c.Y + 7) >> 3;

                // Blocks beyond the component's own grid are never IDCT'd, so their samples are zero, as in a
                // zeroed plane. The strip holds the last unit's samples there until cleared.
                ClearUnitColumns(c, u, 0);
                for (var y = 0; y < c.UnitBlockRows; ++y)
                {
                    var by = u * c.UnitBlockRows + y;
                    if (by >= h)
                        break;
                    // Only the block columns the strip holds (all of them, for a full decode).
                    for (var bx = c.BlkLo; bx < w && bx <= c.BlkHi; ++bx)
                    {
                        var coeff = c.Coeff.AsSpan(64 * (bx + by * c.CoeffW), 64);
                        for (var k = 0; k < 64; ++k)
                            block[k] = (short)(coeff[k] * dequant[k]);
                        IdctToPlane(c, bx, by, block);
                    }
                }
            }

            EndUnit(u, ref sink);
        }

        return !Drain(ref sink);
    }

    /// <summary>
    /// Progressive only, whole-plane engine: dequantize the accumulated coefficients and IDCT every block into
    /// the whole planes. This is stb's <c>stbi__jpeg_finish</c>, kept as the reference the streamed
    /// <see cref="FinishStreamed"/> must reproduce.
    /// </summary>
    private void FinishWholePlanes()
    {
        Span<short> block = stackalloc short[64];
        for (var n = 0; n < _s.ImgN; ++n)
        {
            var c = _s.Comp[n];
            var dequant = _s.Dequant[c.Tq];
            var w = (c.X + 7) >> 3;
            var h = (c.Y + 7) >> 3;
            for (var j = 0; j < h; ++j)
            {
                for (var i = 0; i < w; ++i)
                {
                    var coeff = c.Coeff.AsSpan(64 * (i + j * c.CoeffW), 64);
                    for (var k = 0; k < 64; ++k)
                        block[k] = (short)(coeff[k] * dequant[k]);
                    IdctToPlane(c, i, j, block);
                }
            }
        }
    }

    /// <summary>
    /// Writes block (<paramref name="bx"/>, <paramref name="by"/>) of the component's block grid into its plane
    /// rows, which sit at <c>StripBase</c> and below in the strip (the whole plane has <c>StripBase</c> 0).
    /// </summary>
    private void IdctToPlane(Component c, int bx, int by, scoped ReadOnlySpan<short> data)
    {
        var off = (by * _s.BlockSize - c.StripBase) * c.Stride + (bx * _s.BlockSize - c.ColBase);
        if (_s.BlockSize == 8)
            JpegIdct.Idct8x8(c.Data!, off, c.Stride, data);
        else
            JpegIdct.IdctReduced(c.Data!, off, c.Stride, data, _s.BlockSize);
    }

    /// <summary>Whether block column <paramref name="bx"/> is one the strip holds (always, for a full decode).</summary>
    private static bool InColumns(Component c, int bx) => (uint)(bx - c.BlkLo) <= (uint)(c.BlkHi - c.BlkLo);

    // ============================== marker parsing ==============================

    /// <summary>Handles DRI / DQT / DHT / APPn / COM. Returns false on malformed or unknown markers.</summary>
    private bool ProcessMarker(int m)
    {
        int l;
        switch (m)
        {
            case 0xff:
                return false; // expected marker

            case 0xDD: // DRI
                if (Get16() != 4)
                    return false;
                _s.RestartInterval = Get16();
                return true;

            case 0xDB: // DQT
                l = Get16() - 2;
                while (l > 0)
                {
                    int q = Get8();
                    var p = q >> 4;
                    var sixteen = p != 0;
                    var t = q & 15;
                    if (p != 0 && p != 1)
                        return false;
                    if (t > 3)
                        return false;
                    for (var i = 0; i < 64; ++i)
                        _s.Dequant[t][Dezigzag[i]] = (ushort)(sixteen ? Get16() : Get8());
                    l -= sixteen ? 129 : 65;
                }

                return l == 0;

            case 0xC4: // DHT
            {
                l = Get16() - 2;
                Span<int> sizes = stackalloc int[16];
                while (l > 0)
                {
                    int q = Get8();
                    var tc = q >> 4;
                    var th = q & 15;
                    if (tc > 1 || th > 3)
                        return false;
                    var n = 0;
                    for (var i = 0; i < 16; ++i)
                    {
                        sizes[i] = Get8();
                        n += sizes[i];
                    }

                    if (n > 256)
                        return false;
                    l -= 17;

                    var huff = tc == 0 ? _s.HuffDc[th] : _s.HuffAc[th];
                    if (!huff.Build(sizes))
                        return false;
                    for (var i = 0; i < n; ++i)
                        huff.Values[i] = Get8();
                    if (tc != 0)
                        huff.BuildFastAc(_s.FastAc[th]);
                    l -= n;
                }

                return l == 0;
            }
        }

        if ((m >= 0xE0 && m <= 0xEF) || m == 0xFE) // APPn / COM
        {
            l = Get16();
            if (l < 2)
                return false;
            l -= 2;

            if (m == 0xE0 && l >= 5)
            {
                // APP0 JFIF identifier (upstream stb C semantics — see type remarks).
                ReadOnlySpan<byte> tag = "JFIF\0"u8;
                var ok = true;
                for (var i = 0; i < 5; ++i)
                {
                    if (Get8() != tag[i])
                        ok = false;
                }

                l -= 5;
                if (ok)
                    _s.Jfif = true;
            }
            else if (m == 0xEE && l >= 12)
            {
                // APP14 Adobe: "Adobe" + version-hi (0), then version-lo, two
                // 16-bit flag words, and the colour-transform byte.
                ReadOnlySpan<byte> tag = "Adobe\0"u8;
                var ok = true;
                for (var i = 0; i < 6; ++i)
                {
                    if (Get8() != tag[i])
                        ok = false;
                }

                l -= 6;
                if (ok)
                {
                    Get8();  // version low byte
                    Get16(); // flags0
                    Get16(); // flags1
                    _s.App14ColorTransform = Get8();
                    l -= 6;
                }
            }

            Skip(l);
            return true;
        }

        return false; // unknown marker
    }

    private void ProcessScanHeader()
    {
        var ls = Get16();
        _s.ScanN = Get8();
        if (_s.ScanN < 1 || _s.ScanN > 4 || _s.ScanN > _s.ImgN)
            throw Err("bad SOS component count");
        if (ls != 6 + 2 * _s.ScanN)
            throw Err("bad SOS len");

        for (var i = 0; i < _s.ScanN; ++i)
        {
            int id = Get8();
            int q = Get8();
            int which;
            for (which = 0; which < _s.ImgN; ++which)
            {
                if (_s.Comp[which].Id == id)
                    break;
            }

            if (which == _s.ImgN)
                throw Err("bad SOS component id");
            _s.Comp[which].Hd = q >> 4;
            if (_s.Comp[which].Hd > 3)
                throw Err("bad DC huff");
            _s.Comp[which].Ha = q & 15;
            if (_s.Comp[which].Ha > 3)
                throw Err("bad AC huff");
            _s.Order[i] = which;
        }

        _s.SpecStart = Get8();
        _s.SpecEnd = Get8();
        var aa = Get8();
        _s.SuccHigh = aa >> 4;
        _s.SuccLow = aa & 15;
        if (_s.Progressive)
        {
            if (_s.SpecStart > 63 || _s.SpecEnd > 63 || _s.SpecStart > _s.SpecEnd || _s.SuccHigh > 13 || _s.SuccLow > 13)
                throw Err("bad SOS");
        }
        else
        {
            if (_s.SpecStart != 0)
                throw Err("bad SOS");
            if (_s.SuccHigh != 0 || _s.SuccLow != 0)
                throw Err("bad SOS");
            _s.SpecEnd = 63;
        }
    }

    private void ProcessFrameHeader(ScanMode scan)
    {
        var lf = Get16();
        if (lf < 11)
            throw Err("bad SOF len");
        var p = Get8();
        if (p != 8)
            throw Err("only 8-bit JPEG is supported");
        _s.ImgY = Get16();
        if (_s.ImgY == 0)
            throw Err("no header height");
        _s.ImgX = Get16();
        if (_s.ImgX == 0)
            throw Err("0 width");
        if (_s.ImgY > 1 << 24 || _s.ImgX > 1 << 24)
            throw Err("too large");
        var c = Get8();
        if (c != 3 && c != 1 && c != 4)
            throw Err("bad component count");
        _s.ImgN = c;
        if (lf != 8 + 3 * _s.ImgN)
            throw Err("bad SOF len");

        _s.RgbCount = 0;
        ReadOnlySpan<byte> rgbIds = "RGB"u8;
        for (var i = 0; i < _s.ImgN; ++i)
        {
            var comp = _s.Comp[i];
            comp.Id = Get8();
            if (_s.ImgN == 3 && comp.Id == rgbIds[i])
                ++_s.RgbCount;
            var q = Get8();
            comp.H = q >> 4;
            if (comp.H == 0 || comp.H > 4)
                throw Err("bad H");
            comp.V = q & 15;
            if (comp.V == 0 || comp.V > 4)
                throw Err("bad V");
            comp.Tq = Get8();
            if (comp.Tq > 3)
                throw Err("bad TQ");
        }

        if (scan != ScanMode.Load)
            return;

        if ((long)_s.ImgX * _s.ImgY * _s.ImgN > int.MaxValue)
            throw Err("too large");

        var hMax = 1;
        var vMax = 1;
        for (var i = 0; i < _s.ImgN; ++i)
        {
            if (_s.Comp[i].H > hMax)
                hMax = _s.Comp[i].H;
            if (_s.Comp[i].V > vMax)
                vMax = _s.Comp[i].V;
        }

        for (var i = 0; i < _s.ImgN; ++i)
        {
            if (hMax % _s.Comp[i].H != 0)
                throw Err("bad H");
            if (vMax % _s.Comp[i].V != 0)
                throw Err("bad V");
        }

        _s.HMax = hMax;
        _s.VMax = vMax;

        // MCU geometry is dictated by the bitstream and stays full-resolution;
        // only the IDCT output tile (and therefore the planes) shrink with scale.
        _s.McuW = hMax * 8;
        _s.McuH = vMax * 8;
        _s.McuX = (_s.ImgX + _s.McuW - 1) / _s.McuW;
        _s.McuY = (_s.ImgY + _s.McuH - 1) / _s.McuH;

        _s.OutX = (_s.ImgX + _s.Scale - 1) / _s.Scale;
        _s.OutY = (_s.ImgY + _s.Scale - 1) / _s.Scale;

        // A unit is what one pass of the entropy decoder fills before the rows it completes are assembled:
        // an MCU row of an interleaved scan, a block row when the only component is scanned on its own grid.
        _s.TotalUnits = _s.ImgN == 1 ? (_s.ImgY + 7) >> 3 : _s.McuY;

        // The whole image, until SetRegion narrows it.
        _s.UnitStart = 0;
        _s.UnitEnd = _s.TotalUnits;
        _s.OutEnd = OutY;
        _s.CropX = 0;
        _s.CropW = OutX;

        var b = _s.BlockSize;
        for (var i = 0; i < _s.ImgN; ++i)
        {
            var comp = _s.Comp[i];
            comp.X = (_s.ImgX * comp.H + hMax - 1) / hMax;
            comp.Y = (_s.ImgY * comp.V + vMax - 1) / vMax;
            comp.W2 = _s.McuX * comp.H * b;
            comp.H2 = _s.McuY * comp.V * b;
            if ((long)comp.W2 * comp.H2 > int.MaxValue)
                throw Err("too large");

            comp.UnitBlockRows = _s.ImgN == 1 ? 1 : comp.V;

            // No sample memory yet: strips (or, for the cases that cannot stream, whole planes) are
            // allocated when the first scan says which. See EnsureStrips / EnsurePlanes.

            if (_s.Progressive)
            {
                comp.CoeffW = _s.McuX * comp.H;
                comp.CoeffH = _s.McuY * comp.V;
                var coeffLen = (long)comp.CoeffW * comp.CoeffH * 64;
                if (coeffLen > int.MaxValue)
                    throw Err("too large");
                comp.Coeff = ArrayPool<short>.Shared.Rent((int)coeffLen);
                comp.Coeff.AsSpan(0, (int)coeffLen).Clear();
            }
        }
    }

    private void DecodeHeader(ScanMode scan)
    {
        _s.Jfif = false;
        _s.App14ColorTransform = -1;
        _marker = 0xff;
        int m = GetMarker();
        if (m != 0xd8)
            throw Err("no SOI");

        m = GetMarker();
        while (!(m == 0xc0 || m == 0xc1 || m == 0xc2))
        {
            if (!ProcessMarker(m))
                throw Err($"bad or unsupported marker 0x{m:X2} before SOF");
            m = GetMarker();
            while (m == 0xff)
            {
                if (AtEof)
                    throw Err("no SOF");
                m = GetMarker();
            }
        }

        _s.Progressive = m == 0xc2;
        ProcessFrameHeader(scan);
    }

    /// <summary>
    /// Tolerates trailing garbage after entropy data: scans forward for the next
    /// plausible marker byte (stb's stbi__skip_jpeg_junk_at_end).
    /// </summary>
    private byte SkipJunkAtEnd()
    {
        while (!AtEof)
        {
            var x = Get8();
            while (x == 0xff)
            {
                if (AtEof)
                    return 0xff;
                x = Get8();
                if (x != 0x00 && x != 0xff)
                    return x;
            }
        }

        return 0xff;
    }

    /// <summary>
    /// The marker loop after the frame header, from <c>_s.NextMarker</c> until something with a loop of its own
    /// takes over (<see cref="Stage"/> says what). Returns false when the stream turned out not to stream (see
    /// <see cref="DecodeBody"/>); true otherwise, including when a bad marker made it stop early and salvage.
    /// </summary>
    private bool ReadMarkers<TSink>(ref TSink sink)
        where TSink : IJpegRowSink, allows ref struct
    {
        int m = _s.NextMarker;
        while (m != 0xd9) // EOI
        {
            if (m == 0xda) // SOS
            {
                ProcessScanHeader();
                if (_s.StreamedScan)
                    return false; // a later scan overwrites the streamed one's blocks: needs whole planes

                if (!_s.Progressive && !_s.UsePlanes)
                {
                    if (ScanCoversEveryComponent())
                        _s.Streaming = true;
                    else
                        _s.UsePlanes = true; // baseline scans that each carry part of the frame
                }

                if (_s.UsePlanes)
                    EnsurePlanes();

                if (_s.Streaming)
                {
                    _s.StreamedScan = true;
                    EnsureStrips();
                    BeginScan();
                    _s.Stage = Stage.Scan;
                    return true;
                }

                ParseEntropyCodedData();
                AfterScan();
                m = _s.NextMarker;
            }
            else if (m == 0xdc) // DNL
            {
                var ld = Get16();
                var nl = Get16();
                if (ld != 4)
                    throw Err("bad DNL len");
                if (nl != _s.ImgY)
                    throw Err("bad DNL height");
                m = GetMarker();
            }
            else
            {
                // stb salvages the scans decoded so far when a marker goes bad
                // after the header phase; mirror that (note: progressive data
                // that never reaches the finish stays a zeroed plane).
                if (!ProcessMarker(m))
                {
                    _s.Stage = Stage.Complete;
                    return true;
                }

                m = GetMarker();
            }
        }

        if (_s.Progressive && !_s.UsePlanes)
        {
            _s.Stage = Stage.Finish;
            return true;
        }

        if (_s.Progressive)
        {
            EnsurePlanes();
            FinishWholePlanes();
        }

        _s.Stage = Stage.Complete;
        return true;
    }

    /// <summary>After a scan: skips to the next marker and hands the marker loop its first.</summary>
    private void AfterScan()
    {
        if (_marker == 0xff)
            _marker = SkipJunkAtEnd();

        int m = GetMarker();
        if (m >= 0xd0 && m <= 0xd7) // stray RSTn between scans
            m = GetMarker();

        _s.NextMarker = m;
        _s.Stage = Stage.Markers;
    }

    // ============================== helpers ==============================

    private static InvalidDataException Err(string message) => new("JPEG: " + message);

    private static bool AddIntsValid(int a, int b)
    {
        if (a >= 0 != b >= 0)
            return true;
        if (a < 0 && b < 0)
            return a >= int.MinValue - b;
        return a <= int.MaxValue - b;
    }

    private static bool Mul2ShortsValid(int a, int b)
    {
        if (b == 0 || b == -1)
            return true;
        if (a >= 0 == b >= 0)
            return a <= short.MaxValue / b;
        if (b < 0)
            return a <= short.MinValue / b;
        return a >= short.MinValue / b;
    }
}
