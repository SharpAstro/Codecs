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
/// </summary>
public sealed class TiffWriterParallelTests
{
    private const int Width = 137;
    private const int Height = 101;
    private const int RowsPerStrip = 16; // six full strips and one of five rows

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<TiffLayout, TiffCompression> LayoutsAndCompressions()
    {
        var data = new TheoryData<TiffLayout, TiffCompression>();
        foreach (var layout in new[] { TiffLayout.Strip, TiffLayout.Tiled })
        foreach (var compression in new[] { TiffCompression.Deflate, TiffCompression.ZlibPkzip, TiffCompression.Uncompressed })
            data.Add(layout, compression);
        return data;
    }

    [Theory]
    [MemberData(nameof(LayoutsAndCompressions))]
    public async Task TheFile_IsTheOneMadeOneSegmentAtATime(TiffLayout layout, TiffCompression compression)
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
        });

        ShouldBeTheSameFile(actual, expected);
    }

    [Theory]
    [MemberData(nameof(LayoutsAndCompressions))]
    public async Task ASourceThatHandsOutOneBuffer_GivesTheRightPixels(TiffLayout layout, TiffCompression compression)
    {
        var options = Options(layout, compression);
        var pixels = Pixels(seed: 3);
        var segments = Segments(options, seed: 3);

        var actual = await WriteFileAsync(writer =>
            writer.AddPageAsync(new ReusingSource(segments, options), options, Token));

        ShouldBeTheSameFile(actual, await ReferenceFileAsync(options, segments));
        TiffReader.Read(actual).Pages.ShouldHaveSingleItem().Pixels.ShouldEqualSamples(pixels);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    public async Task ASourceError_ComesOutAfterTheSegmentsBeforeIt(int failAt)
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
        });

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
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(6, true)]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(6, false)]
    public async Task ACancellation_ComesOutAfterTheSegmentsBeforeIt(int cancelAt, bool sourceThrows)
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
            });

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

    private static async Task<byte[]> WriteFileAsync(Func<TiffWriter, Task> write)
    {
        var stream = new MemoryStream();
        await using (var writer = TiffWriter.Create(stream))
            await write(writer);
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
}
