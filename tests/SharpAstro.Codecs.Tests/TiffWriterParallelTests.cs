using System.IO.Compression;
using SharpAstro.Tiff;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="TiffWriter"/> compresses several strips or tiles of a page at once (Codecs #146), and every file
/// stays the one the writer made when it did them one at a time. The reference is made here, by compressing
/// each segment as the writer's <c>DeflateZlib</c> does (one <see cref="ZLibStream"/> at
/// <see cref="CompressionLevel.Optimal"/>, one write) and handing the results to the writer as segments that are
/// compressed already, whose path does not change. No digest of deflate output is committed: it would depend
/// on the platform's zlib.
/// <para>
/// A degree is <c>TiffWriter.SegmentsAtOnce</c>; 0 leaves the writer's own. Nothing here sleeps or measures
/// time: what is running is held back through <c>TiffWriter.RunCompression</c>, and a wait has a deadline so
/// that a writer that hangs fails the test.
/// </para>
/// </summary>
public sealed class TiffWriterParallelTests
{
    private const int Width = 137;
    private const int Height = 101;
    private const int RowsPerStrip = 16; // six full strips and one of five rows

    private static readonly int[] Degrees = [1, 2, 3, 16]; // 16 is more than there are segments of either layout
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<TiffLayout, TiffCompression, int> LayoutsCompressionsAndDegrees()
    {
        var data = new TheoryData<TiffLayout, TiffCompression, int>();
        foreach (var layout in new[] { TiffLayout.Strip, TiffLayout.Tiled })
        foreach (var compression in new[] { TiffCompression.Deflate, TiffCompression.ZlibPkzip, TiffCompression.Uncompressed })
        foreach (var degree in Degrees.Prepend(0))
            data.Add(layout, compression, degree);
        return data;
    }

    public static TheoryData<int, int> FailuresAndDegrees()
    {
        var data = new TheoryData<int, int>();
        foreach (var failAt in new[] { 0, 1, 3, 6 })
        foreach (var degree in Degrees)
            data.Add(failAt, degree);
        return data;
    }

    public static TheoryData<int, bool, int> CancellationsAndDegrees()
    {
        var data = new TheoryData<int, bool, int>();
        foreach (var cancelAt in new[] { 0, 3, 6 })
        foreach (var sourceThrows in new[] { true, false })
        foreach (var degree in Degrees)
            data.Add(cancelAt, sourceThrows, degree);
        return data;
    }

    [Theory]
    [MemberData(nameof(LayoutsCompressionsAndDegrees))]
    public async Task TheFile_IsTheOneMadeOneSegmentAtATime(TiffLayout layout, TiffCompression compression, int degree)
    {
        var options = Options(layout, compression);
        var first = Segments(options, seed: 1);
        var second = Segments(options, seed: 2);
        if (compression != TiffCompression.Uncompressed)
        {
            // An odd compressed length is followed by a pad byte, so the files have to hold one.
            first.Concat(second).Select(s => Compress(s).Length).ShouldContain(length => length % 2 == 1);
        }

        var expected = await ReferenceFileAsync(options, first, second);
        var actual = await WriteFileAsync(async writer =>
        {
            await writer.AddPageAsync(new ArraySource(first, options), options, Token);
            await writer.AddPageAsync(new ArraySource(second, options), options, Token);
        }, degree);

        ShouldBeTheSameFile(actual, expected);
    }

    [Theory]
    [MemberData(nameof(LayoutsCompressionsAndDegrees))]
    public async Task ASourceThatHandsOutOneBuffer_GivesTheRightPixels(TiffLayout layout, TiffCompression compression,
        int degree)
    {
        var options = Options(layout, compression);
        var pixels = Pixels(seed: 3);
        var segments = Segments(options, seed: 3);

        var actual = await WriteFileAsync(writer =>
            writer.AddPageAsync(new ReusingSource(segments, options), options, Token), degree);

        ShouldBeTheSameFile(actual, await ReferenceFileAsync(options, segments));
        TiffReader.Read(actual).Pages.ShouldHaveSingleItem().Pixels.ShouldEqualSamples(pixels);
    }

    [Theory]
    [MemberData(nameof(FailuresAndDegrees))]
    public async Task ASourceError_ComesOutAfterTheSegmentsBeforeIt(int failAt, int degree)
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var segments = Segments(options, seed: 4);
        var good = Segments(options, seed: 5);
        var error = new IOException("the source gave up");

        var actual = await WriteFileAsync(async writer =>
        {
            var source = new ArraySource(segments, options) { FailAt = failAt, Error = error };
            var thrown = await Should.ThrowAsync<IOException>(() => writer.AddPageAsync(source, options, Token));
            thrown.ShouldBeSameAs(error);
            await writer.AddPageAsync(new ArraySource(good, options), options, Token);
        }, degree);

        var expected = await WriteFileAsync(async writer =>
        {
            var source = new ArraySource(segments.Select(Compress).ToArray(), options)
            {
                IsPreCompressed = true, FailAt = failAt, Error = error,
            };
            await Should.ThrowAsync<IOException>(() => writer.AddPageAsync(source, options, Token));
            await writer.AddPageAsync(Precompressed(good, options), options, Token);
        });
        ShouldBeTheSameFile(actual, expected);
    }

    [Theory]
    [MemberData(nameof(CancellationsAndDegrees))]
    public async Task ACancellation_ComesOutAfterTheSegmentsBeforeIt(int cancelAt, bool sourceThrows, int degree)
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var segments = Segments(options, seed: 6);
        var good = Segments(options, seed: 7);

        Task<byte[]> Run(Func<CancellationTokenSource, IImageSource> source, IImageSource next) =>
            WriteFileAsync(async writer =>
            {
                using var cancel = new CancellationTokenSource();
                await Should.ThrowAsync<OperationCanceledException>(
                    () => writer.AddPageAsync(source(cancel), options, cancel.Token));
                await writer.AddPageAsync(next, options, Token);
            }, degree);

        var actual = await Run(
            cancel => new ArraySource(segments, options)
            {
                CancelAt = cancelAt, Cancel = cancel, ThrowWhenCancelled = sourceThrows,
            },
            new ArraySource(good, options));
        var expected = await Run(
            cancel => new ArraySource(segments.Select(Compress).ToArray(), options)
            {
                IsPreCompressed = true, CancelAt = cancelAt, Cancel = cancel, ThrowWhenCancelled = sourceThrows,
            },
            Precompressed(good, options));

        ShouldBeTheSameFile(actual, expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(16)]
    public async Task TheSource_RunsNoFurtherAhead_ThanTheDegree_AndNeverWhileTheStreamIsInUse(int degree)
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var segments = Segments(options, seed: 8);
        var usage = new Usage();
        var stream = new WatchedStream(usage);
        var source = new WatchedSource(segments, options, usage, stream);

        await using (var writer = TiffWriter.Create(stream))
        {
            writer.SegmentsAtOnce = degree;
            await writer.AddPageAsync(source, options, Token).WaitAsync(Deadline, Token);
        }

        source.Asked.ShouldBe(Enumerable.Range(0, segments.Length));
        source.FurthestAhead.ShouldBe(Math.Min(degree, segments.Length) - 1);
        usage.Overlapped.ShouldBeFalse("the source and the stream were in use at the same time");
    }

    [Fact]
    public async Task SegmentsThatFinishLastFirst_AreWrittenInOrder_FromCopiesOfTheSource()
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var segments = Segments(options, seed: 9);
        var held = new HeldCompressions(inlineBelow: 0);

        var actual = await WriteFileAsync(async writer =>
        {
            writer.RunCompression = held.Run;
            var adding = writer.AddPageAsync(new ReusingSource(segments, options), options, Token);
            held.Started.ShouldBe(segments.Length, "every segment is asked for before any is compressed");
            held.ReleaseLastFirst();
            await adding.WaitAsync(Deadline, Token);
        }, degree: segments.Length + 1);

        ShouldBeTheSameFile(actual, await ReferenceFileAsync(options, segments));
    }

    /// <summary>
    /// The first two compressions run at once and the later ones are held back, so a call that is over while
    /// they are held has left work running.
    /// </summary>
    [Theory]
    [InlineData(Failure.Stream)]
    [InlineData(Failure.Source)]
    [InlineData(Failure.Cancellation)]
    [InlineData(Failure.CancellationTheSourceIgnores)]
    [InlineData(Failure.Compression)]
    public async Task AFailedPage_IsNotOver_WhileACompressionRuns(Failure failure)
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var segments = Segments(options, seed: 10);
        var error = new IOException("gave up");
        using var cancel = new CancellationTokenSource();
        var held = new HeldCompressions(inlineBelow: 2);
        var usage = new Usage();
        var stream = new WatchedStream(usage) { Yields = false, Error = failure == Failure.Stream ? error : null };
        var source = new ArraySource(segments, options)
        {
            FailAt = failure == Failure.Source ? 4 : -1,
            Error = error,
            CancelAt = failure is Failure.Cancellation or Failure.CancellationTheSourceIgnores ? 4 : -1,
            Cancel = cancel,
            ThrowWhenCancelled = failure == Failure.Cancellation,
        };

        await using var writer = TiffWriter.Create(stream);
        // Four at once fills up before the fifth segment, where the stream and the compression fail.
        writer.SegmentsAtOnce = failure is Failure.Stream or Failure.Compression ? 4 : 8;
        writer.RunCompression = failure == Failure.Compression
            ? (i, compress) => i == 1 ? Task.FromException(error) : held.Run(i, compress)
            : held.Run;

        var adding = writer.AddPageAsync(source, options, cancel.Token);
        adding.IsCompleted.ShouldBeFalse("compressions are still running");
        held.ReleaseLastFirst();
        var thrown = await Should.ThrowAsync<Exception>(() => adding.WaitAsync(Deadline, Token));

        if (failure is Failure.Cancellation or Failure.CancellationTheSourceIgnores)
            thrown.ShouldBeAssignableTo<OperationCanceledException>();
        else
            thrown.ShouldBeSameAs(error);
        held.Ended.ShouldBe(held.Started);
    }

    [Fact]
    public async Task ASegmentPastTheFileLimit_IsRefused_OnceNoCompressionRuns()
    {
        const int chunk = 32 << 20;
        const int left = 1_000_000;
        var shared = GC.AllocateUninitializedArray<byte>(chunk);
        // 127 chunks of 32 MiB and one a million bytes short of another leave a little over a million.
        var filler = Enumerable.Repeat(chunk, 127).Append(chunk - left).ToArray();
        var options = Options(TiffLayout.Strip, TiffCompression.Deflate);
        var random = new Random(11);
        var segments = Enumerable.Range(0, 30).Select(_ =>
        {
            var noise = new byte[1 << 16]; // does not compress, so the sixteenth is one too many
            random.NextBytes(noise);
            return noise;
        }).ToArray();
        var held = new HeldCompressions(inlineBelow: 16);
        Task AddFillerAsync(TiffWriter to) => to.AddPageAsync(new SliceSource(shared, filler),
            new TiffPageOptions { Compression = TiffCompression.Uncompressed }, Token);

        // What one segment at a time leaves in the stream when it refuses the same page.
        var sequential = new DiscardingStream();
        await using (var one = TiffWriter.Create(sequential))
        {
            await AddFillerAsync(one);
            one.SegmentsAtOnce = 1;
            await Should.ThrowAsync<InvalidOperationException>(
                () => one.AddPageAsync(new ArraySource(segments, options), options, Token));
        }

        var stream = new DiscardingStream();
        await using var writer = TiffWriter.Create(stream);
        await AddFillerAsync(writer);
        writer.SegmentsAtOnce = 4;
        writer.RunCompression = held.Run;

        var adding = writer.AddPageAsync(new ArraySource(segments, options), options, Token);
        adding.IsCompleted.ShouldBeFalse("compressions are still running");
        held.ReleaseLastFirst();
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => adding.WaitAsync(Deadline, Token));

        thrown.Message.ShouldStartWith("A strip");
        thrown.Message.ShouldContain("4 GiB");
        held.Ended.ShouldBe(held.Started);
        stream.Length.ShouldBe(sequential.Length, "the strips before the refused one stay in the file");

        // The writer takes the next page, in the few thousand bytes that are left.
        byte[][] small = [new byte[100], new byte[100]];
        await writer.AddPageAsync(new ArraySource(small, options), options, Token);
        stream.Length.ShouldBeGreaterThan(sequential.Length);
        stream.Length.ShouldBeLessThanOrEqualTo(uint.MaxValue);
    }

    [Fact]
    public async Task ACompressionTheWriterCannotApply_IsRefused_AfterTheFirstSegment()
    {
        var options = Options(TiffLayout.Strip, TiffCompression.Lzw);
        var segments = Segments(Options(TiffLayout.Strip, TiffCompression.Uncompressed), seed: 12);
        var stream = new MemoryStream();
        var source = new WatchedSource(segments, options, new Usage(), new WatchedStream(new Usage()));
        await using var writer = TiffWriter.Create(stream);
        writer.SegmentsAtOnce = 4;

        var thrown = await Should.ThrowAsync<NotSupportedException>(() => writer.AddPageAsync(source, options, Token));

        thrown.Message.ShouldStartWith("TiffWriter cannot encode Lzw");
        source.Asked.ShouldBe([0]);
        stream.Length.ShouldBe(8, "only the header");
    }

    // ---- pages ----

    private static TiffPageOptions Options(TiffLayout layout, TiffCompression compression) => new()
    {
        Layout = layout,
        Compression = compression,
        RowsPerStrip = RowsPerStrip,
        TileWidth = 48, // 137 x 101 is three tiles by four, the last column and row partly filled
        TileHeight = 32,
        Software = "parallel",
    };

    /// <summary>RGB pixels that compress, but not to nothing: noise over a gradient.</summary>
    private static byte[] Pixels(int seed)
    {
        var random = new Random(seed);
        var pixels = new byte[Width * Height * 3];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i / (Width * 3)) + random.Next(8));
        return pixels;
    }

    private static byte[][] Segments(TiffPageOptions options, int seed)
    {
        var source = new PixelSource(Pixels(seed), Width, Height, options);
        return Enumerable.Range(0, source.SegmentCount)
            .Select(i => source.GetSegmentAsync(i).Result.ToArray()) // PixelSource completes at once
            .ToArray();
    }

    private static byte[] Compress(byte[] segment)
    {
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(segment);
        return compressed.ToArray();
    }

    private static ArraySource Precompressed(byte[][] segments, TiffPageOptions options) =>
        new(options.Compression == TiffCompression.Uncompressed ? segments : segments.Select(Compress).ToArray(), options)
        {
            IsPreCompressed = true,
        };

    private static Task<byte[]> ReferenceFileAsync(TiffPageOptions options, params byte[][][] pages) =>
        WriteFileAsync(async writer =>
        {
            foreach (var page in pages)
                await writer.AddPageAsync(Precompressed(page, options), options, Token);
        });

    private static async Task<byte[]> WriteFileAsync(Func<TiffWriter, Task> write, int degree = 0)
    {
        var stream = new MemoryStream();
        await using (var writer = TiffWriter.Create(stream))
        {
            if (degree > 0) writer.SegmentsAtOnce = degree;
            await write(writer);
        }

        return stream.ToArray();
    }

    private static void ShouldBeTheSameFile(byte[] actual, byte[] expected)
    {
        // Not ShouldBe on the arrays: a failure would print both files.
        actual.Length.ShouldBe(expected.Length);
        actual.AsSpan().CommonPrefixLength(expected).ShouldBe(expected.Length, "first differing byte");
    }

    /// <summary>A page whose segments are the arrays given, which can fail or cancel at one of them.</summary>
    private sealed class ArraySource(byte[][] segments, TiffPageOptions options) : IImageSource
    {
        public int Width => TiffWriterParallelTests.Width;
        public int Height => TiffWriterParallelTests.Height;
        public int SegmentCount => segments.Length;
        public TiffCompression Compression => options.Compression;
        public TiffPhotometric Photometric => options.Photometric;
        public bool IsPreCompressed { get; init; }

        public int FailAt { get; init; } = -1;
        public Exception? Error { get; init; }
        public int CancelAt { get; init; } = -1;
        public CancellationTokenSource? Cancel { get; init; }
        public bool ThrowWhenCancelled { get; init; }

        public ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default)
        {
            if (index == FailAt) throw Error!;
            if (index == CancelAt)
            {
                Cancel!.Cancel();
                if (ThrowWhenCancelled) ct.ThrowIfCancellationRequested();
            }

            return ValueTask.FromResult<ReadOnlyMemory<byte>>(segments[index]);
        }
    }

    /// <summary>Hands out one buffer, overwritten on every call.</summary>
    private sealed class ReusingSource(byte[][] segments, TiffPageOptions options) : IImageSource
    {
        private readonly byte[] _buffer = new byte[segments.Max(s => s.Length)];

        public int Width => TiffWriterParallelTests.Width;
        public int Height => TiffWriterParallelTests.Height;
        public int SegmentCount => segments.Length;
        public TiffCompression Compression => options.Compression;
        public TiffPhotometric Photometric => options.Photometric;
        public bool IsPreCompressed => false;

        public ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default)
        {
            _buffer.AsSpan().Fill(0xA5);
            segments[index].CopyTo(_buffer, 0);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(_buffer.AsMemory(0, segments[index].Length));
        }
    }

    public enum Failure
    {
        Stream,
        Source,
        Cancellation,
        CancellationTheSourceIgnores,
        Compression,
    }

    /// <summary>
    /// Stands in for the thread pool: compressions of segments below <paramref name="inlineBelow"/> are done at
    /// once, the others when the test releases them.
    /// </summary>
    private sealed class HeldCompressions(int inlineBelow)
    {
        private readonly List<(Action Compress, TaskCompletionSource Done)> _held = [];

        public int Started { get; private set; }
        public int Ended { get; private set; }

        public Task Run(int index, Action compress)
        {
            Started++;
            if (index < inlineBelow)
            {
                compress();
                Ended++;
                return Task.CompletedTask;
            }

            var done = new TaskCompletionSource();
            _held.Add((compress, done));
            return done.Task;
        }

        /// <summary>Finishes what is held, and what gets started from here on finishes before what was held.</summary>
        public void ReleaseLastFirst()
        {
            inlineBelow = int.MaxValue;
            for (var i = _held.Count - 1; i >= 0; i--)
            {
                _held[i].Compress();
                Ended++;
                _held[i].Done.SetResult();
            }

            _held.Clear();
        }
    }

    /// <summary>Records whether two users were ever inside at once.</summary>
    private sealed class Usage
    {
        private int _inside;

        public bool Overlapped { get; private set; }

        public void Enter()
        {
            if (Interlocked.Increment(ref _inside) != 1) Overlapped = true;
        }

        public void Leave() => Interlocked.Decrement(ref _inside);
    }

    /// <summary>A stream that counts the segments written to it, and can yield or fail on one.</summary>
    private sealed class WatchedStream(Usage usage) : MemoryStream
    {
        public bool Yields { get; init; } = true;
        public Exception? Error { get; init; }

        /// <summary>Writes longer than the header and the pad byte: the segments, until the directory is written.</summary>
        public int LongWrites { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Error is not null && buffer.Length > 16) throw Error;
            usage.Enter();
            if (Yields) await Task.Yield();
            Write(buffer.Span);
            if (buffer.Length > 16) LongWrites++;
            usage.Leave();
        }
    }

    /// <summary>A source that yields, and records what it was asked for and how far ahead of the written that was.</summary>
    private sealed class WatchedSource(byte[][] segments, TiffPageOptions options, Usage usage, WatchedStream stream)
        : IImageSource
    {
        public List<int> Asked { get; } = [];
        public int FurthestAhead { get; private set; }

        public int Width => TiffWriterParallelTests.Width;
        public int Height => TiffWriterParallelTests.Height;
        public int SegmentCount => segments.Length;
        public TiffCompression Compression => options.Compression;
        public TiffPhotometric Photometric => options.Photometric;
        public bool IsPreCompressed => false;

        public async ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default)
        {
            usage.Enter();
            Asked.Add(index);
            FurthestAhead = Math.Max(FurthestAhead, index - stream.LongWrites);
            await Task.Yield();
            usage.Leave();
            return segments[index];
        }
    }

    /// <summary>Uncompressed strips that are slices of one array, to fill a file without holding it.</summary>
    private sealed class SliceSource(byte[] shared, int[] lengths) : IImageSource
    {
        public int Width => 1;
        public int Height => lengths.Length;
        public int SegmentCount => lengths.Length;
        public TiffCompression Compression => TiffCompression.Uncompressed;
        public TiffPhotometric Photometric => TiffPhotometric.Rgb;
        public bool IsPreCompressed => true;

        public ValueTask<ReadOnlyMemory<byte>> GetSegmentAsync(int index, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(shared.AsMemory(0, lengths[index]));
    }

    /// <summary>A seekable stream that keeps nothing.</summary>
    private sealed class DiscardingStream : Stream
    {
        private long _length;

        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get; set; }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => _length + offset,
        };

        public override void Write(byte[] buffer, int offset, int count) => Skip(count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Skip(buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Skip(int count)
        {
            Position += count;
            _length = Math.Max(_length, Position);
        }
    }
}
