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
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);

            var page = Enumerable.Repeat(Chunk, ChunksPerFiller).ToArray();
            await ShouldBeRefusedAsync(writer, page);

            // Most of the refused page's strips were written before the one that did not fit.
            stream.HighestEnd.ShouldBeGreaterThan(Limit - (2L * Chunk));
            stream.HighestEnd.ShouldBeLessThanOrEqualTo(Limit);

            await AddPageAsync(writer, [999]);
        }

        for (var i = 0; i < Fillers; i++)
            TiffReader.ReadLayout(stream, i).Offsets.Length.ShouldBe(ChunksPerFiller);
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
        const string software = "limit!"; // seven bytes with the NUL: the directory's size is odd, as the limit is
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);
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
        for (var i = 0; i < Fillers; i++)
            TiffReader.ReadLayout(stream, i).Offsets.Length.ShouldBe(ChunksPerFiller);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers + 1));

        // The values that do not fit in an entry, where they were put: all of them past 2 GiB.
        var entries = stream.Directory(Fillers);
        foreach (var tag in new[] { TiffTag.BitsPerSample, TiffTag.StripOffsets, TiffTag.StripByteCounts,
                     TiffTag.XResolution, TiffTag.YResolution, TiffTag.Software, TiffTag.SampleFormat })
        {
            entries[tag].Value.ShouldBeGreaterThan((uint)int.MaxValue, $"tag {tag}");
        }
        Encoding.ASCII.GetString(stream.Bytes(entries[TiffTag.Software].Value, software.Length)).ShouldBe(software);
        BinaryPrimitives.ReadUInt32LittleEndian(HostToLittle(stream.Bytes(entries[TiffTag.XResolution].Value, 4)))
            .ShouldBe(96u);
    }

    [Fact]
    public async Task OneByteMoreOfValues_RefusesTheDirectory_WhoseEntriesStillFit()
    {
        var stream = new SparseStream();
        long stripsEnd;
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);
            var start = stream.HighestEnd;
            var directory = await DirectorySizeAsync(StripCount(start), "limit!");
            var strips = StripsEndingAt(start, Limit - directory);
            stripsEnd = Limit - directory;

            // The same page as the one that ends exactly at the limit, with a Software string one byte longer.
            await ShouldBeRefusedAsync(writer, strips, "limit!!");
        }

        stream.HighestEnd.ShouldBe(stripsEnd, "no byte of the refused directory is written");
        ShouldHoldOnlyTheFillers(stream);
    }

    [Fact]
    public async Task AStripThatWouldEndPastTheLimit_IsNotWritten()
    {
        var stream = new SparseStream();
        long before;
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);
            var start = stream.HighestEnd;

            // Every strip but the last fits; the last one ends one byte past the limit.
            var strips = StripsEndingAt(start, Limit + 1);
            before = Limit + 1 - strips[^1];
            await ShouldBeRefusedAsync(writer, strips);
        }

        stream.HighestEnd.ShouldBe(before);
        ShouldHoldOnlyTheFillers(stream);
    }

    [Fact]
    public async Task ADirectoryThatWouldNotFit_IsNotBegun()
    {
        var stream = new SparseStream();
        const long stripsEnd = Limit - 11; // even, and too close to the limit even for the entries
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);
            await ShouldBeRefusedAsync(writer, StripsEndingAt(stream.HighestEnd, stripsEnd));
        }

        stream.HighestEnd.ShouldBe(stripsEnd);
        ShouldHoldOnlyTheFillers(stream);
    }

    [Fact]
    public async Task WhenOnlyTheAlignmentByteWouldCrossTheLimit_NothingIsWritten()
    {
        var stream = new SparseStream();
        await using (var writer = TiffWriter.Create(stream))
        {
            await AddFillersAsync(writer, Fillers);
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

    private static async Task ShouldBeRefusedAsync(TiffWriter writer, int[] strips, string? software = null)
    {
        var refused = await Should.ThrowAsync<InvalidOperationException>(() => AddPageAsync(writer, strips, software));
        refused.Message.ShouldContain("4 GiB");
        refused.Message.ShouldContain("4,294,967,295");
    }

    private static void ShouldHoldOnlyTheFillers(SparseStream stream)
    {
        for (var i = 0; i < Fillers; i++)
            TiffReader.ReadLayout(stream, i).Offsets.Length.ShouldBe(ChunksPerFiller);
        Should.Throw<ArgumentOutOfRangeException>(() => TiffReader.ReadLayout(stream, Fillers));
    }

    private static async Task AddFillersAsync(TiffWriter writer, int count)
    {
        for (var i = 0; i < count; i++)
            await AddPageAsync(writer, Enumerable.Repeat(Chunk, ChunksPerFiller).ToArray());
    }

    private static Task AddPageAsync(TiffWriter writer, int[] strips, string? software = null) =>
        writer.AddPageAsync(new SliceSource(strips), new TiffPageOptions
        {
            Compression = TiffCompression.Uncompressed,
            RowsPerStrip = 1,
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
    private static async Task<long> DirectorySizeAsync(int stripCount, string software)
    {
        var stream = new SparseStream();
        await using (var writer = TiffWriter.Create(stream))
            await AddPageAsync(writer, Enumerable.Repeat(2, stripCount).ToArray(), software);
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
