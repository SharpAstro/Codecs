using System.Buffers.Binary;
using System.Text;
using SharpAstro.Tiff;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// A classic TIFF addresses its bytes with 32-bit offsets, so a file ends within 4,294,967,295 bytes.
/// <see cref="TiffWriter"/> refuses a page that would end past that instead of wrapping the offsets
/// (Codecs #144). Nothing here writes or holds gigabytes: the stream keeps only short writes, and the
/// pages hand the writer slices of one shared array.
/// </summary>
public sealed class TiffWriterFileLimitTests
{
    private const long Limit = uint.MaxValue;
    private const int Chunk = 32 << 20;
    private const int ChunksPerFiller = 32; // 1 GiB
    private const int Fillers = 3;

    private static readonly byte[] Shared = GC.AllocateUninitializedArray<byte>(Chunk);

    [Fact]
    public async Task APageOfOneGiBTooMany_IsRefused_AndTheThreeBeforeItAreKept()
    {
        var stream = new SparseStream();
        uint[][] fillers;
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);

            var page = Enumerable.Repeat(Chunk, ChunksPerFiller).ToArray();
            await ShouldBeRefusedAsync(writer, page);

            // Most of the refused page's strips were written before the one that did not fit.
            stream.HighestEnd.ShouldBeGreaterThan(Limit - (2L * Chunk));
            stream.HighestEnd.ShouldBeLessThanOrEqualTo(Limit);

            await AddPageAsync(writer, [999]);
        }

        ShouldHaveTheFillers(stream, fillers);
        TiffReader.ReadLayout(stream, Fillers - 1).Offsets[0].ShouldBeGreaterThan((uint)int.MaxValue);
        TiffReader.ReadLayout(stream, Fillers).ByteCounts.ShouldBe([999u]);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers + 1));
    }

    [Fact]
    public async Task AFileEndingExactlyAtTheLimit_IsWritten_AndReadsBack()
    {
        var stream = new SparseStream();
        int[] strips;
        long start;
        uint[][] fillers;
        const string software = "limit!"; // seven bytes with the NUL: the directory's size is odd, as the limit is
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);
            start = stream.HighestEnd;
            var directory = await DirectorySizeAsync(StripCount(start), software);
            strips = StripsEndingAt(start, Limit - directory);
            await AddPageAsync(writer, strips, software);
        }

        stream.HighestEnd.ShouldBe(Limit);
        stream.Length.ShouldBe(Limit);

        var layout = TiffReader.ReadLayout(stream, Fillers);
        layout.Offsets.ShouldBe(OffsetsFrom(start, strips));
        layout.ByteCounts.ShouldBe(strips.Select(s => (uint)s));
        layout.SamplesPerPixel.ShouldBe(3);
        layout.BitsPerSample.ShouldBe(8);
        layout.SampleFormat.ShouldBe(TiffSampleFormat.Uint);
        ShouldHaveTheFillers(stream, fillers);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers + 1));

        // The values that do not fit in an entry, where they were put: all of them past 2 GiB.
        var entries = stream.Directory(Fillers);
        foreach (var tag in new[] { TiffTag.BitsPerSample, TiffTag.StripOffsets, TiffTag.StripByteCounts,
                     TiffTag.XResolution, TiffTag.YResolution, TiffTag.Software, TiffTag.SampleFormat })
        {
            entries[tag].Value.ShouldBeGreaterThan((uint)int.MaxValue, $"tag {tag}");
        }
        Encoding.ASCII.GetString(stream.Bytes(entries[TiffTag.Software].Value, software.Length)).ShouldBe(software);
        stream.Rational(entries[TiffTag.XResolution].Value).ShouldBe((96u, 1u));
        stream.Rational(entries[TiffTag.YResolution].Value).ShouldBe((72u, 1u));
    }

    [Fact]
    public async Task OneByteMoreOfValues_RefusesTheDirectory_WhoseEntriesStillFit()
    {
        var stream = new SparseStream();
        long stripsEnd;
        uint[][] fillers;
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);
            var start = stream.HighestEnd;
            var directory = await DirectorySizeAsync(StripCount(start), "limit!");
            var strips = StripsEndingAt(start, Limit - directory);
            stripsEnd = Limit - directory;

            // The same page as the one that ends exactly at the limit, with a Software string one byte longer.
            await ShouldBeRefusedAsync(writer, strips, "limit!!");
        }

        stream.HighestEnd.ShouldBe(stripsEnd, "no byte of the refused directory is written");
        ShouldHoldOnlyTheFillers(stream, fillers);
    }

    [Fact]
    public async Task AStripThatWouldEndPastTheLimit_IsNotWritten()
    {
        var stream = new SparseStream();
        long before;
        uint[][] fillers;
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);
            var start = stream.HighestEnd;

            // Every strip but the last fits; the last one ends one byte past the limit.
            var strips = StripsEndingAt(start, Limit + 1);
            before = Limit + 1 - strips[^1];
            await ShouldBeRefusedAsync(writer, strips);
        }

        stream.HighestEnd.ShouldBe(before);
        ShouldHoldOnlyTheFillers(stream, fillers);
    }

    [Fact]
    public async Task ADirectoryThatWouldNotFit_IsNotBegun()
    {
        var stream = new SparseStream();
        const long stripsEnd = Limit - 11; // even, and too close to the limit even for the entries
        uint[][] fillers;
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);
            await ShouldBeRefusedAsync(writer, StripsEndingAt(stream.HighestEnd, stripsEnd));
        }

        stream.HighestEnd.ShouldBe(stripsEnd);
        ShouldHoldOnlyTheFillers(stream, fillers);
    }

    [Fact]
    public async Task WhenOnlyTheAlignmentByteWouldCrossTheLimit_NothingIsWritten()
    {
        var stream = new SparseStream();
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, stream, Fillers);
            var start = stream.HighestEnd;
            var directory = await DirectorySizeAsync(StripCount(start), "limit!");
            await AddPageAsync(writer, StripsEndingAt(start, Limit - directory), "limit!");

            // The file ends at the limit, an odd position: the pad byte before anything else is one too many,
            // even before an empty strip.
            await ShouldBeRefusedAsync(writer, [0]);
        }

        stream.HighestEnd.ShouldBe(Limit);
        TiffReader.ReadLayout(stream, Fillers).Offsets.Length.ShouldBeGreaterThan(1);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers + 1));
    }

    [Fact]
    public async Task ATiledPageEndingExactlyAtTheLimit_IsWritten_AndReadsBack()
    {
        var stream = new SparseStream();
        int[] tiles;
        long start;
        const string software = "limit!";
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, stream, Fillers);
            start = stream.HighestEnd;
            var directory = await DirectorySizeAsync(StripCount(start), software, TiffLayout.Tiled);
            tiles = StripsEndingAt(start, Limit - directory);
            await AddPageAsync(writer, tiles, software, TiffLayout.Tiled);
        }

        stream.HighestEnd.ShouldBe(Limit);
        var layout = TiffReader.ReadLayout(stream, Fillers);
        layout.IsTiled.ShouldBeTrue();
        layout.Offsets.ShouldBe(OffsetsFrom(start, tiles));
        layout.ByteCounts.ShouldBe(tiles.Select(t => (uint)t));
    }

    [Fact]
    public async Task ATileThatWouldEndPastTheLimit_IsNotWritten()
    {
        var stream = new SparseStream();
        long before;
        uint[][] fillers;
        await using (var writer = TiffWriter.Create(stream))
        {
            fillers = await AddFillersAsync(writer, stream, Fillers);
            var tiles = StripsEndingAt(stream.HighestEnd, Limit + 1);
            before = Limit + 1 - tiles[^1];
            var refused = await ShouldBeRefusedAsync(writer, tiles, layout: TiffLayout.Tiled);
            refused.Message.ShouldStartWith("A tile");
        }

        stream.HighestEnd.ShouldBe(before);
        ShouldHoldOnlyTheFillers(stream, fillers);
    }

    private static async Task<InvalidOperationException> ShouldBeRefusedAsync(TiffWriter writer, int[] strips,
        string? software = null, TiffLayout layout = TiffLayout.Strip)
    {
        var refused = await Should.ThrowAsync<InvalidOperationException>(
            () => AddPageAsync(writer, strips, software, layout));
        refused.Message.ShouldContain("4 GiB");
        refused.Message.ShouldContain("4,294,967,295");
        return refused;
    }

    private static void ShouldHaveTheFillers(SparseStream stream, uint[][] offsets)
    {
        for (var i = 0; i < offsets.Length; i++)
        {
            var layout = TiffReader.ReadLayout(stream, i);
            layout.Offsets.ShouldBe(offsets[i]);
            layout.ByteCounts.ShouldBe(Enumerable.Repeat((uint)Chunk, ChunksPerFiller));
        }
    }

    private static void ShouldHoldOnlyTheFillers(SparseStream stream, uint[][] offsets)
    {
        ShouldHaveTheFillers(stream, offsets);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers));
    }

    /// <summary>Adds the filler pages and returns where each one's strips must lie.</summary>
    private static async Task<uint[][]> AddFillersAsync(TiffWriter writer, SparseStream stream, int count)
    {
        var offsets = new uint[count][];
        for (var i = 0; i < count; i++)
        {
            var strips = Enumerable.Repeat(Chunk, ChunksPerFiller).ToArray();
            // The first page's strips follow the 8-byte header, which is written with it.
            offsets[i] = OffsetsFrom(Math.Max(stream.HighestEnd, 8), strips);
            await AddPageAsync(writer, strips);
        }
        return offsets;
    }

    private static Task AddPageAsync(TiffWriter writer, int[] strips, string? software = null,
        TiffLayout layout = TiffLayout.Strip) =>
        writer.AddPageAsync(new SliceSource(strips), new TiffPageOptions
        {
            Compression = TiffCompression.Uncompressed,
            Layout = layout,
            RowsPerStrip = 1,
            TileWidth = 16,
            TileHeight = 1, // one tile a row, as with the strips
            DpiX = 96,
            DpiY = 72, // not X's, so the two cannot stand in for each other
            Software = software,
        });

    /// <summary>Strips from <paramref name="start"/> whose last one ends at <paramref name="end"/>: an odd first one, then whole chunks.</summary>
    private static int[] StripsEndingAt(long start, long end)
    {
        const int first = 1001;
        var strips = new List<int> { first };
        var position = start + (start & 1) + first + 1;
        while (end - position > Chunk)
        {
            strips.Add(Chunk);
            position += Chunk;
        }
        strips.Add((int)(end - position));
        return [.. strips];
    }

    /// <summary>How many strips <see cref="StripsEndingAt"/> gives for an end a few hundred bytes under the limit.</summary>
    private static int StripCount(long start) => StripsEndingAt(start, Limit - 512).Length;

    private static uint[] OffsetsFrom(long start, int[] strips)
    {
        var offsets = new uint[strips.Length];
        var position = start;
        for (var i = 0; i < strips.Length; i++)
        {
            position += position & 1;
            offsets[i] = checked((uint)position);
            position += strips[i];
        }
        return offsets;
    }

    /// <summary>The bytes of the directory and its values, measured on a small file holding a page of the same shape.</summary>
    private static async Task<long> DirectorySizeAsync(int stripCount, string software,
        TiffLayout layout = TiffLayout.Strip)
    {
        var stream = new SparseStream();
        await using (var writer = TiffWriter.Create(stream))
            await AddPageAsync(writer, Enumerable.Repeat(2, stripCount).ToArray(), software, layout);
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(HostToLittle(stream.Bytes(4, 4)));
        return stream.Length - directoryOffset;
    }

    /// <summary>The writer writes in the host's byte order.</summary>
    private static byte[] HostToLittle(byte[] bytes)
    {
        if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return bytes;
    }

    /// <summary>A page one pixel wide with one strip a row, each a slice of <see cref="Shared"/>.</summary>
    private sealed class SliceSource(int[] lengths) : IImageSource
    {
        public int Width => 1;
        public int Height => lengths.Length;
        public int SegmentCount => lengths.Length;
        public TiffCompression Compression => TiffCompression.Uncompressed;
        public TiffPhotometric Photometric => TiffPhotometric.Rgb;
        public bool IsPreCompressed => true;

        public ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(Shared.AsMemory(0, lengths[index]));
    }

    /// <summary>
    /// A writable, seekable stream that keeps the bytes of short writes and only remembers where long ones
    /// were. Reading a byte that was not kept throws.
    /// </summary>
    private sealed class SparseStream : Stream
    {
        private const int KeptBelow = 1 << 16;
        private const int PageSize = 4096;

        private readonly Dictionary<long, byte[]> _pages = [];
        private readonly List<(long Start, long End)> _dropped = [];

        /// <summary>One past the highest byte ever written.</summary>
        public long HighestEnd { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => HighestEnd;
        public override long Position { get; set; }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length >= KeptBelow)
            {
                _dropped.Add((Position, Position + buffer.Length));
                Position += buffer.Length;
            }
            else
            {
                foreach (var value in buffer)
                {
                    if (!_pages.TryGetValue(Position / PageSize, out var page))
                        _pages[Position / PageSize] = page = new byte[PageSize];
                    page[Position % PageSize] = value;
                    Position++;
                }
            }

            if (buffer.Length > 0) HighestEnd = Math.Max(HighestEnd, Position);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Clamp(Length - Position, 0, buffer.Length);
            if (_dropped.Any(d => Position < d.End && Position + count > d.Start))
                throw new InvalidOperationException($"Byte {Position} was written but not kept");
            for (var i = 0; i < count; i++, Position++)
                buffer[i] = _pages.TryGetValue(Position / PageSize, out var page) ? page[Position % PageSize] : (byte)0;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public byte[] Bytes(long offset, int count)
        {
            var bytes = new byte[count];
            Position = offset;
            ReadExactly(bytes);
            return bytes;
        }

        public (uint Numerator, uint Denominator) Rational(long offset) =>
            (BinaryPrimitives.ReadUInt32LittleEndian(HostToLittle(Bytes(offset, 4))),
                BinaryPrimitives.ReadUInt32LittleEndian(HostToLittle(Bytes(offset + 4, 4))));

        /// <summary>The entries of one page's directory: the count and the value (or the offset of the values).</summary>
        public Dictionary<ushort, (uint Count, uint Value)> Directory(int pageIndex)
        {
            uint U32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(HostToLittle(Bytes(at, 4)));
            ushort U16(long at) => BinaryPrimitives.ReadUInt16LittleEndian(HostToLittle(Bytes(at, 2)));

            long directory = U32(4);
            for (var i = 0; i < pageIndex; i++)
                directory = U32(directory + 2 + (U16(directory) * 12));

            var entries = new Dictionary<ushort, (uint, uint)>();
            for (var i = 0; i < U16(directory); i++)
            {
                var entry = directory + 2 + (i * 12);
                entries[U16(entry)] = (U32(entry + 4), U32(entry + 8));
            }
            return entries;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
