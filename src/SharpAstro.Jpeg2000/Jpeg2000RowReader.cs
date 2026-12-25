using System;
using System.IO;
using System.Runtime.ExceptionServices;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// Reads a JPEG 2000 image (a raw codestream or a JP2 file) a few rows at a time, top to bottom, at full size or at a
/// lower resolution level. The rows are byte for byte those of <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>
/// (<see cref="ReadRows"/>) and, for an image <see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes,
/// of that (<see cref="ReadRowsRgba8"/>), however the rows are cut into batches and however the two calls alternate.
///
/// <para><b>What is held.</b> One row of code-blocks a subband, a few rows of each resolution level and a strip of a few
/// rows a component, so it follows the image's width and not its height (the code-block bookkeeping, which grows with
/// the number of blocks, is held too). No code-block is decoded twice.</para>
///
/// <para><b>Errors.</b> Everything a whole decode refuses is refused by <see cref="Open"/>, with the same exception
/// type, before any code-block is decoded. After a call has thrown, every later one throws the same.</para>
///
/// <para>A reader is for one thread at a time, and the caller must not change the data while the reader is open.</para>
/// </summary>
public sealed class Jpeg2000RowReader : IDisposable
{
    /// <summary>The rows converted at a time.</summary>
    private const int StripRows = 8;

    private readonly bool _multipleComponentTransform;
    private Engine? _engine;
    private ExceptionDispatchInfo? _error;

    private Jpeg2000RowReader(Jpeg2000Decoder.RowSetup setup)
    {
        var header = setup.Header;
        var top = setup.Components[0];
        var bounds = top.Resolutions[top.DecodedResolutions - 1].Bounds;
        Width = bounds.Width;
        Height = bounds.Height;
        Components = header.Siz.Components.Length;
        BitDepth = header.Siz.Components[0].BitDepth;
        Colour = setup.Colour;
        CanReadRgba8 = setup.CanReadRgba8;
        _multipleComponentTransform = header.MultipleComponentTransform;
        _engine = new Engine(setup, Width);
    }

    /// <summary>
    /// Opens a reader. Reads the headers and the packet headers, refuses what a whole decode refuses, and decodes no
    /// code-block.
    /// </summary>
    /// <param name="data">The image. It is read by later calls, so it must not change while the reader is open.</param>
    /// <param name="reduce">
    /// How many of the finest resolution levels to leave out, as <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>
    /// takes it: clamped to the levels the codestream has.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000RowReader Open(ReadOnlyMemory<byte> data, int reduce = 0) =>
        new(Jpeg2000Decoder.PrepareRows(data, reduce));

    /// <summary>Pixels per row, at the reduction.</summary>
    public int Width { get; }

    /// <summary>Rows of the image, at the reduction.</summary>
    public int Height { get; }

    /// <summary>Samples per pixel.</summary>
    public int Components { get; }

    /// <summary>Bits per sample, the same for every component.</summary>
    public int BitDepth { get; }

    /// <summary>The JP2 colour specification, or null for a raw codestream. See <see cref="Jpeg2000Image.Colour"/>.</summary>
    public Jp2Colour? Colour { get; }

    /// <summary>The row the next call starts at; <see cref="Height"/> once every row is read.</summary>
    public int NextRow { get; private set; }

    /// <summary>
    /// Whether <see cref="ReadRowsRgba8"/> may be called: the image is one
    /// <see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes (8-bit gray or RGB, not sYCC).
    /// </summary>
    public bool CanReadRgba8 { get; }

    /// <summary>Code-blocks decoded so far; tests read it.</summary>
    internal int BlocksDecoded => _engine?.Tier1.BlocksDecoded ?? 0;

    /// <summary>
    /// Writes the next rows as samples, as many whole rows as fit at <c>Width * Components</c> samples each, interleaved
    /// as <see cref="Jpeg2000Image.Samples"/> is, and returns how many it wrote (0 once the image ends). Nothing past them
    /// is written.
    /// </summary>
    /// <exception cref="ArgumentException">Rows remain and the buffer is shorter than one.</exception>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    public int ReadRows(Span<ushort> destination)
    {
        var engine = Check();
        var stride = checked(Width * Components);
        var rows = RowsThatFit(destination.Length, stride, nameof(destination));
        try
        {
            for (var done = 0; done < rows;)
            {
                var count = Math.Min(StripRows, rows - done);
                engine.Fill(count);
                var pixels = count * Width;
                if (_multipleComponentTransform) engine.Transform(pixels);
                Jpeg2000Decoder.LevelShiftInto(
                    engine.Integers, engine.Reals, pixels, BitDepth,
                    destination.Slice(done * stride, count * stride));
                done += count;
            }
        }
        catch (Exception e)
        {
            // The rows of the levels are part-way, so no later row would be right.
            _error = ExceptionDispatchInfo.Capture(e);
            throw;
        }

        NextRow += rows;
        return rows;
    }

    /// <summary>
    /// Writes the next rows as RGBA, as many whole rows as fit at <c>Width * 4</c> bytes each, and returns how many it
    /// wrote (0 once the image ends). Nothing past them is written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The image is not one <see cref="CanReadRgba8"/> allows.</exception>
    /// <exception cref="ArgumentException">Rows remain and the buffer is shorter than one.</exception>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    public int ReadRowsRgba8(Span<byte> destination)
    {
        var engine = Check();
        if (!CanReadRgba8)
            throw new InvalidOperationException("JPEG 2000: this image is not 8-bit gray or RGB, so it has no RGBA8 rows.");

        var stride = checked(Width * 4);
        var rows = RowsThatFit(destination.Length, stride, nameof(destination));
        try
        {
            for (var done = 0; done < rows;)
            {
                var count = Math.Min(StripRows, rows - done);
                engine.Fill(count);
                var pixels = count * Width;

                // The reversible transform is applied to the strips; the irreversible one is fused into the pixel pass.
                var ictPending = _multipleComponentTransform && engine.Irreversible;
                if (_multipleComponentTransform && !ictPending) engine.Transform(pixels);
                Jpeg2000Decoder.WriteRgba8(
                    new Jpeg2000Decoder.Planes(
                        engine.Integers, engine.Reals, new Rect(0, 0, Width, count), BitDepth, ictPending),
                    destination.Slice(done * stride, count * stride));
                done += count;
            }
        }
        catch (Exception e)
        {
            _error = ExceptionDispatchInfo.Capture(e);
            throw;
        }

        NextRow += rows;
        return rows;
    }

    /// <summary>Drops what is held. Safe to call more than once.</summary>
    public void Dispose() => _engine = null;

    private Engine Check()
    {
        ObjectDisposedException.ThrowIf(_engine is null, this);
        _error?.Throw();
        return _engine;
    }

    /// <summary>The whole rows the buffer takes, or 0 at the end of the image.</summary>
    private int RowsThatFit(int length, int stride, string parameter)
    {
        var remaining = Height - NextRow;
        if (remaining == 0) return 0;

        // A level with no columns has rows of nothing, which all fit.
        var rows = stride == 0 ? remaining : Math.Min(length / stride, remaining);
        if (rows == 0)
        {
            throw new ArgumentException(
                $"Destination needs at least {stride} values for one row of {Width} pixels, got {length}.", parameter);
        }

        return rows;
    }

    /// <summary>
    /// The components' rows and the strips they are copied into. The colour transform and the pixel passes work on the
    /// strips, so they never touch a row the wavelet still reads.
    /// </summary>
    private sealed class Engine
    {
        private readonly ComponentRows<int>?[] _integerRows;
        private readonly ComponentRows<float>?[] _realRows;
        private readonly int _width;

        public Engine(Jpeg2000Decoder.RowSetup setup, int width)
        {
            var count = setup.Components.Length;
            _width = width;
            _integerRows = new ComponentRows<int>?[count];
            _realRows = new ComponentRows<float>?[count];
            Integers = new int[count][];
            Reals = new float[count][];

            Tier1 = new Tier1BlockRows(setup.TilePart, new BlockState());
            BlockRowLoader load = Tier1.Load;
            // No taller than the image: for a very wide one a few rows high, fixed strips would be many times its samples.
            var strip = width * Math.Min(StripRows, setup.Components[0].Resolutions[setup.Components[0].DecodedResolutions - 1].Bounds.Height);
            for (var c = 0; c < count; c++)
            {
                var tile = setup.Components[c];
                if (tile.Irreversible)
                {
                    _realRows[c] = ComponentRows.Irreversible(tile, tile.DecodedResolutions, load);
                    Reals[c] = new float[strip];
                }
                else
                {
                    _integerRows[c] = ComponentRows.Reversible(tile, tile.DecodedResolutions, load);
                    Integers[c] = new int[strip];
                }
            }

            // The transform's three components share one wavelet, which the reader of the headers has checked.
            Irreversible = setup.Components[0].Irreversible;
        }

        /// <summary>The tier-1 the components' rows decode with.</summary>
        public Tier1BlockRows Tier1 { get; }

        /// <summary>Each reversible component's strip, null for an irreversible one.</summary>
        public int[]?[] Integers { get; }

        /// <summary>Each irreversible component's strip, null for a reversible one.</summary>
        public float[]?[] Reals { get; }

        /// <summary>Whether components 0 to 2 use the 9/7.</summary>
        public bool Irreversible { get; }

        /// <summary>The next <paramref name="count"/> rows of every component into its strip, packed.</summary>
        public void Fill(int count)
        {
            for (var y = 0; y < count; y++)
            {
                for (var c = 0; c < _integerRows.Length; c++)
                {
                    if (_integerRows[c] is { } integers) integers.NextRow().CopyTo(Integers[c].AsSpan(y * _width));
                    else if (_realRows[c] is { } reals) reals.NextRow().CopyTo(Reals[c].AsSpan(y * _width));
                }
            }
        }

        /// <summary>T.800 G.1.2's inverse component transform over the strips' first <paramref name="pixels"/> samples.</summary>
        public void Transform(int pixels)
        {
            if (Irreversible) ComponentTransform.InverseIct(Reals[0]!, Reals[1]!, Reals[2]!, pixels);
            else ComponentTransform.InverseRct(Integers[0]!, Integers[1]!, Integers[2]!, pixels);
        }
    }
}
