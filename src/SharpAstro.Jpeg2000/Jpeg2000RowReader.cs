using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// Reads a JPEG 2000 image (a raw codestream or a JP2 file) a few rows at a time, top to bottom, at full size or at a
/// lower resolution level. The rows are byte for byte those of <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>
/// (<see cref="ReadRows"/>) and, for an image <see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes,
/// of that (<see cref="ReadRowsRgba8"/>), however the rows are cut into batches and however the two calls alternate.
///
/// <para><b>What is held.</b> One row of code-blocks a subband, a few rows of each resolution level and a strip of a few
/// rows a component, so it follows the image's width and not its height (the code-block bookkeeping, which grows with
/// the number of blocks, is held too). Of an image in more than one tile, that is for one row of tiles at a time, built
/// when its first row is asked for and dropped after its last, so it follows the width and the tiles' height and never
/// the number of rows of tiles; the parsed headers of every tile are kept. No code-block is decoded twice.</para>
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

    private readonly CodestreamHeader _header;
    private readonly ReadOnlyMemory<byte> _codestream;
    private readonly Rect _image;
    private readonly int _reduce;
    private readonly Tier1BlockRows _tier1;

    /// <summary>The geometry of an image of one tile, from <see cref="Open"/>, until its engine is built.</summary>
    private TileComponent[]? _onlyTile;

    /// <summary>The engines of the current row of tiles, left to right; empty between rows of tiles.</summary>
    private Tile[] _row = [];

    /// <summary>A tile's strip of pixels on its way to its columns, for an image of more than one column of tiles.</summary>
    /// <remarks>A <c>ushort[]</c> or a <c>byte[]</c>, as the last call asked for samples or RGBA.</remarks>
    private Array _pixels = Array.Empty<byte>();

    private int _nextTileRow;

    /// <summary>The image row the current row of tiles ends before.</summary>
    private int _rowEnd;

    private bool _disposed;
    private ExceptionDispatchInfo? _error;

    private Jpeg2000RowReader(Jpeg2000Decoder.RowSetup setup)
    {
        _header = setup.Header;
        _codestream = setup.Codestream;
        _image = setup.Image;
        _reduce = setup.Reduce;
        _onlyTile = setup.OnlyTile;
        _tier1 = new Tier1BlockRows(setup.Codestream, new BlockState());
        Width = _image.Width;
        Height = _image.Height;
        Components = _header.Siz.Components.Length;
        BitDepth = _header.Siz.Components[0].BitDepth;
        Colour = setup.Colour;
        CanReadRgba8 = setup.CanReadRgba8;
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
    internal int BlocksDecoded => _tier1.BlocksDecoded;

    /// <summary>The bytes of the arrays held for the current row of tiles, strips included; tests read it.</summary>
    internal long HeldBytes
    {
        get
        {
            long held = Buffer.ByteLength(_pixels);
            foreach (var tile in _row) held += tile.HeldBytes;
            return held;
        }
    }

    /// <summary>The code-blocks whose bookkeeping is held for the current row of tiles; tests read it.</summary>
    internal int HeldCodeBlocks
    {
        get
        {
            var held = 0;
            foreach (var tile in _row) held += tile.CodeBlocks;
            return held;
        }
    }

    /// <summary>
    /// Writes the next rows as samples, as many whole rows as fit at <c>Width * Components</c> samples each, interleaved
    /// as <see cref="Jpeg2000Image.Samples"/> is, and returns how many it wrote (0 once the image ends). Nothing past them
    /// is written.
    /// </summary>
    /// <exception cref="ArgumentException">Rows remain and the buffer is shorter than one.</exception>
    /// <exception cref="ObjectDisposedException">The reader was disposed.</exception>
    public int ReadRows(Span<ushort> destination)
    {
        Check();
        return Read(destination, Components, rgba: false);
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
        Check();
        if (!CanReadRgba8)
            throw new InvalidOperationException("JPEG 2000: this image is not 8-bit gray or RGB, so it has no RGBA8 rows.");

        return Read(destination, 4, rgba: true);
    }

    /// <summary>Drops what is held. Safe to call more than once.</summary>
    public void Dispose()
    {
        _disposed = true;
        _row = [];
        _onlyTile = null;
        _pixels = Array.Empty<byte>();
    }

    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _error?.Throw();
    }

    /// <summary>
    /// The next rows into <paramref name="destination"/>, <paramref name="perPixel"/> values a pixel: a strip at a time,
    /// which ends where the row of tiles does, each tile's part of it converted by the whole decode's pixel passes.
    /// </summary>
    private int Read<T>(Span<T> destination, int perPixel, bool rgba) where T : unmanaged
    {
        var stride = checked(Width * perPixel);
        var rows = RowsThatFit(destination.Length, stride, nameof(destination));
        try
        {
            for (var done = 0; done < rows;)
            {
                var y = NextRow + done;
                while (y >= _rowEnd) NextTileRow();

                var count = Math.Min(StripRows, Math.Min(rows - done, _rowEnd - y));
                var strip = destination.Slice(done * stride, count * stride);
                foreach (var tile in _row) Write(tile, count, strip, perPixel, rgba);
                done += count;

                // Its last row is out: nothing of this row of tiles is read again.
                if (y + count == _rowEnd) _row = [];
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
    /// The next <paramref name="count"/> rows of <paramref name="tile"/> into its columns of <paramref name="strip"/>,
    /// the image's pixels of those rows, <paramref name="perPixel"/> values each. A tile as wide as the image writes
    /// straight into it. Everything is counted in values, since a strip of samples can be more bytes than a span holds.
    /// </summary>
    private void Write<T>(Tile tile, int count, Span<T> strip, int perPixel, bool rgba) where T : unmanaged
    {
        tile.Fill(count);
        var pixels = count * tile.Width;
        var whole = tile.Width == Width;
        var row = tile.Width * perPixel;
        var target = whole ? strip : Scratch<T>(row * count, row * Math.Min(StripRows, tile.Height));

        if (rgba)
        {
            // The reversible transform is applied to the strips; the irreversible one is fused into the pixel pass.
            var ictPending = tile.ComponentTransform && tile.Irreversible;
            if (tile.ComponentTransform && !ictPending) tile.Transform(pixels);
            Jpeg2000Decoder.WriteRgba8(
                new Jpeg2000Decoder.Planes(
                    tile.Integers, tile.Reals, new Rect(0, 0, tile.Width, count), BitDepth, ictPending),
                MemoryMarshal.Cast<T, byte>(target));
        }
        else
        {
            if (tile.ComponentTransform) tile.Transform(pixels);
            Jpeg2000Decoder.LevelShiftInto(
                tile.Integers, tile.Reals, pixels, BitDepth, MemoryMarshal.Cast<T, ushort>(target));
        }

        if (whole) return;

        var imageRow = Width * perPixel;
        for (var y = 0; y < count; y++)
            target.Slice(y * row, row).CopyTo(strip.Slice(y * imageRow + tile.X * perPixel, row));
    }

    /// <summary>
    /// The first <paramref name="length"/> values of the buffer a tile narrower than the image is converted in, which is
    /// made <paramref name="capacity"/> long when it is too short or holds the other call's type.
    /// </summary>
    private Span<T> Scratch<T>(int length, int capacity)
    {
        if (_pixels is not T[] pixels || pixels.Length < length) _pixels = pixels = new T[capacity];
        return pixels.AsSpan(0, length);
    }

    /// <summary>
    /// Builds the engines of the next row of tiles. A tile with no sample at the reduction has none, and a row of tiles
    /// with no rows ends where it began. The budget was charged by <see cref="Open"/>, so is not charged again.
    /// </summary>
    private void NextTileRow()
    {
        _row = [];
        var wide = _header.Tiles.Length > 1 ? (int)_header.Siz.TilesWide : 1;
        var first = _nextTileRow * wide;
        _nextTileRow++;

        // Every tile of a row of tiles has the same rows.
        var rows = Jpeg2000Decoder.AtReduction(_header.Tiles[first].Bounds, _reduce);
        _rowEnd = rows.Y1 - _image.Y0;
        if (rows.Height == 0) return;

        var tiles = new List<Tile>(wide);
        for (var t = first; t < first + wide; t++)
        {
            var header = _header.Tiles[t];
            var place = Jpeg2000Decoder.AtReduction(header.Bounds, _reduce);
            if (place.Width == 0) continue;

            var components = _onlyTile ?? Jpeg2000Decoder.PrepareTile(
                _codestream.Span, _header, header, _reduce, Jpeg2000SampleBudget.Unmetered());
            tiles.Add(new Tile(components, header.MultipleComponentTransform, place, place.X0 - _image.X0, _tier1.Load));
        }

        _onlyTile = null;
        _row = [.. tiles];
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
    /// One tile's components' rows and the strips they are copied into. The colour transform and the pixel passes work
    /// on the strips, so they never touch a row the wavelet still reads.
    /// </summary>
    private sealed class Tile
    {
        private readonly ComponentRows<int>?[] _integerRows;
        private readonly ComponentRows<float>?[] _realRows;

        public Tile(TileComponent[] components, bool componentTransform, Rect place, int x, BlockRowLoader load)
        {
            var count = components.Length;
            X = x;
            Width = place.Width;
            Height = place.Height;
            ComponentTransform = componentTransform;
            _integerRows = new ComponentRows<int>?[count];
            _realRows = new ComponentRows<float>?[count];
            Integers = new int[count][];
            Reals = new float[count][];

            // No taller than the tile: for a very wide one a few rows high, fixed strips would be many times its samples.
            var strip = Width * Math.Min(StripRows, Height);
            for (var c = 0; c < count; c++)
            {
                var tile = components[c];
                if (tile.Irreversible)
                {
                    _realRows[c] = ComponentRows.Irreversible(tile, tile.DecodedResolutions, load);
                    Reals[c] = new float[strip];
                    HeldBytes += _realRows[c]!.HeldBytes + strip * sizeof(float);
                }
                else
                {
                    _integerRows[c] = ComponentRows.Reversible(tile, tile.DecodedResolutions, load);
                    Integers[c] = new int[strip];
                    HeldBytes += _integerRows[c]!.HeldBytes + strip * sizeof(int);
                }

                foreach (var resolution in tile.Resolutions)
                {
                    foreach (var band in resolution.Bands) CodeBlocks += band.Blocks.Length;
                }
            }

            // The transform's three components share one wavelet, which the reader of the headers has checked.
            Irreversible = components[0].Irreversible;
        }

        /// <summary>The image column the tile starts at.</summary>
        public int X { get; }

        /// <summary>The tile's samples across, at the reduction.</summary>
        public int Width { get; }

        /// <summary>The tile's rows, at the reduction.</summary>
        public int Height { get; }

        /// <summary>Whether the tile's components 0 to 2 are transformed.</summary>
        public bool ComponentTransform { get; }

        /// <summary>The bytes of the arrays held.</summary>
        public long HeldBytes { get; }

        /// <summary>The code-blocks of the tile's bookkeeping.</summary>
        public int CodeBlocks { get; }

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
                    if (_integerRows[c] is { } integers) integers.NextRow().CopyTo(Integers[c].AsSpan(y * Width));
                    else if (_realRows[c] is { } reals) reals.NextRow().CopyTo(Reals[c].AsSpan(y * Width));
                }
            }
        }

        /// <summary>T.800 G.1.2's inverse component transform over the strips' first <paramref name="pixels"/> samples.</summary>
        public void Transform(int pixels)
        {
            if (Irreversible) SharpAstro.Jpeg2000.ComponentTransform.InverseIct(Reals[0]!, Reals[1]!, Reals[2]!, pixels);
            else SharpAstro.Jpeg2000.ComponentTransform.InverseRct(Integers[0]!, Integers[1]!, Integers[2]!, pixels);
        }
    }
}
