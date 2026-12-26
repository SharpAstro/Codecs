using System.Buffers.Binary;
using ImageMagick;
using SharpAstro.Tiff;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// What <see cref="TiffWriter"/> says of a page beside its picture: which one it is of how many (TIFF 6.0, tags 254 and 297), and how large a
/// pixel is (tags 282 and 283).
/// </summary>
public sealed class TiffPageMarkTests
{
    private static readonly TiffPageOptions Grey = new() { SamplesPerPixel = 1, Photometric = TiffPhotometric.MinIsBlack, Compression = TiffCompression.Uncompressed };

    private static Task AddAsync(TiffWriter writer, TiffPageOptions? options = null) => writer.AddPageAsync(new byte[] { 200 }, 1, 1, options ?? Grey);

    /// <summary>The number of the page, and of how many it is the one, as the file has it; -1 for one without a number. After it whether it is one of several.</summary>
    private static List<(int Page, int Of, bool IsOneOfSeveral)> Marks(ReadOnlySpan<byte> tiff)
    {
        var marks = new List<(int, int, bool)>();
        foreach (var entries in Directories(tiff))
        {
            entries[TiffTag.SubFileType].Type.ShouldBe((TiffFieldType.Long, 1u));
            var isOneOfSeveral = BinaryPrimitives.ReadUInt32LittleEndian(entries[TiffTag.SubFileType].Value) switch { 0 => false, 2 => true, var other => throw new InvalidDataException($"tag 254 is {other}") };
            if (!entries.TryGetValue(TiffTag.PageNumber, out var number))
            {
                marks.Add((-1, -1, isOneOfSeveral));
                continue;
            }
            number.Type.ShouldBe((TiffFieldType.Short, 2u));
            marks.Add((BinaryPrimitives.ReadUInt16LittleEndian(number.Value), BinaryPrimitives.ReadUInt16LittleEndian(number.Value.AsSpan(2)), isOneOfSeveral));
        }
        return marks;
    }

    private static List<Dictionary<ushort, ((TiffFieldType Kind, uint Count) Type, byte[] Value)>> Directories(ReadOnlySpan<byte> tiff)
    {
        tiff[0].ShouldBe((byte)'I');
        var directories = new List<Dictionary<ushort, ((TiffFieldType, uint), byte[])>>();
        for (var at = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]); at != 0;)
        {
            var entries = new Dictionary<ushort, ((TiffFieldType, uint), byte[])>();
            var (count, last) = (BinaryPrimitives.ReadUInt16LittleEndian(tiff[at..]), 0);
            for (var i = 0; i < count; i++)
            {
                var entry = tiff.Slice(at + 2 + (12 * i), 12);
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(entry);
                ((int)tag).ShouldBeGreaterThan(last, "a directory is in the order of its tags");
                last = tag;
                entries.Add(tag, (((TiffFieldType)BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[4..])), entry[8..].ToArray()));
            }
            directories.Add(entries);
            at = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff[(at + 2 + (12 * count))..]);
        }
        return directories;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task EachPageSaysWhichItIsOfHowMany(int pages)
    {
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file))
            for (var page = 0; page < pages; page++) await AddAsync(writer);

        Marks(file.ToArray()).ShouldBe(Enumerable.Range(0, pages).Select(page => (page, pages, pages > 1)));
        TiffReader.Read(file.ToArray()).Pages.Count.ShouldBe(pages);
    }

    /// <summary>A flush finishes the file as it is then, and so does the next one, when more pages have come.</summary>
    [Fact]
    public async Task APageAddedAfterAFlushCounts()
    {
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file))
        {
            await AddAsync(writer);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
            Marks(file.ToArray()).ShouldBe([(0, 1, false)]);

            await AddAsync(writer);
            await AddAsync(writer);
        }
        Marks(file.ToArray()).ShouldBe([(0, 3, true), (1, 3, true), (2, 3, true)]);
    }

    [Fact]
    public async Task ARefusedPageDoesNotCount()
    {
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file))
        {
            await AddAsync(writer);
            await Should.ThrowAsync<NotSupportedException>(() => AddAsync(writer, Grey with { Compression = TiffCompression.Lzw }));
            await AddAsync(writer);
        }
        Marks(file.ToArray()).ShouldBe([(0, 2, true), (1, 2, true)]);
    }

    /// <summary>
    /// A flush that is stopped part-way is finished by the disposal. What it leaves once its first write is made can be read already, as that
    /// write says where the first page is.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ACancelledFlushIsFinishedLater(int writes)
    {
        using var cancellation = new CancellationTokenSource();
        using var file = new CancellingStream(cancellation);
        await using (var writer = TiffWriter.Create(file))
        {
            await AddAsync(writer);
            await AddAsync(writer);

            file.WritesLeft = writes;
            if (writes == 0) await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => writer.FlushAsync(cancellation.Token));
            if (writes > 0) TiffReader.Read(file.ToArray()).Pages.Count.ShouldBe(2);
        }
        Marks(file.ToArray()).ShouldBe([(0, 2, true), (1, 2, true)]);
    }

    /// <summary>
    /// A disposal whose last writes fail is not tried again by a second one, which an <c>await using</c> makes after a disposal by hand: its
    /// error would take the place of the first.
    /// </summary>
    [Fact]
    public async Task ASecondDisposalAfterAFailedOneDoesNothing()
    {
        using var file = new FailingStream();
        var writer = TiffWriter.Create(file);
        await AddAsync(writer);

        file.Fails = true;
        await Should.ThrowAsync<IOException>(async () => await writer.DisposeAsync());
        await writer.DisposeAsync();
    }

    private sealed class FailingStream : MemoryStream
    {
        public bool Fails { get; set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Fails) throw new IOException("The disk is full.");
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Cancels once <see cref="WritesLeft"/> more writes are made.</summary>
    private sealed class CancellingStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public int WritesLeft { get; set; } = int.MaxValue;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            if (--WritesLeft == 0) cancellation.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The numbers have 16 bits. That there are more pages than those hold is "not available", and a page past them has no number rather than a wrong one.</summary>
    [Fact]
    public async Task MorePagesThanTheirNumbersHold()
    {
        const int pages = ushort.MaxValue + 2;
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file))
            for (var page = 0; page < pages; page++)
            {
                // The first ones are told how many they are while that still fits, and have to be told again.
                if (page == ushort.MaxValue) await writer.FlushAsync(TestContext.Current.CancellationToken);
                await AddAsync(writer);
            }

        var marks = Marks(file.ToArray());
        marks.Count.ShouldBe(pages);
        (marks[0], marks[1], marks[^2], marks[^1]).ShouldBe(((0, 0, true), (1, 0, true), (ushort.MaxValue, 0, true), (-1, -1, true)));
    }

    /// <summary>The simplest fraction that is the number, so a whole one is as it always was.</summary>
    [Theory]
    [InlineData(96, 96, 1)]
    [InlineData(149.6, 748, 5)]
    [InlineData(72.5, 145, 2)]
    [InlineData(100 / 3d, 100, 3)]
    [InlineData(300000 / 1001d, 300000, 1001)]
    [InlineData(0.25, 1, 4)]
    [InlineData(299.9994, 1499997, 5000)] // what a PNG makes of 300, in whole pixels a metre
    [InlineData(3000002 / 3000001d, 3000002, 3000001)] // and not one that comes nearer to what the double is behind its last digit
    [InlineData(699.8720664321734, 3947052396, 5639677)] // a fraction that is it past the convergents which only come near
    [InlineData(3.1622776601683795, 243289797, 76934989)] // and the first step that is it, short of the furthest there is room for
    // What is no resolution, and what has more than there is room for.
    [InlineData(0, 0, 1)]
    [InlineData(-96, 0, 1)]
    [InlineData(double.NaN, 0, 1)]
    [InlineData(1e12, uint.MaxValue, 1)]
    [InlineData(double.PositiveInfinity, uint.MaxValue, 1)]
    [InlineData(1e-12, 0, 1)]
    public async Task TheResolutionIsWrittenAsGiven(double dpi, uint numerator, uint denominator)
    {
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file)) await AddAsync(writer, Grey with { DpiX = dpi, DpiY = 72 });
        var tiff = file.ToArray();
        var entries = Directories(tiff)[0];
        Fraction(TiffTag.XResolution).ShouldBe((numerator, denominator));
        Fraction(TiffTag.YResolution).ShouldBe((72u, 1u));

        (uint, uint) Fraction(ushort tag)
        {
            entries[tag].Type.ShouldBe((TiffFieldType.Rational, 1u));
            var at = tiff.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(entries[tag].Value));
            return (BinaryPrimitives.ReadUInt32LittleEndian(at), BinaryPrimitives.ReadUInt32LittleEndian(at[4..]));
        }
    }

    /// <summary>A number that is no simple fraction is written within a billionth of itself.</summary>
    [Theory]
    [InlineData(Math.PI * 100)]
    [InlineData(1234.5678901234567)]
    [InlineData(1e-5 * Math.E)]
    [InlineData(4294967290.6)]
    public async Task AnyResolutionIsWrittenWithinABillionth(double dpi)
    {
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file)) await AddAsync(writer, Grey with { DpiX = dpi });
        var tiff = file.ToArray();
        var at = tiff.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(Directories(tiff)[0][TiffTag.XResolution].Value));
        var written = (double)BinaryPrimitives.ReadUInt32LittleEndian(at) / BinaryPrimitives.ReadUInt32LittleEndian(at[4..]);
        Math.Abs(written - dpi).ShouldBeLessThanOrEqualTo(Math.Max(1e-9 * dpi, 1e-15));
    }

    /// <summary>libtiff reads the pages, each once and in order, with the resolution given.</summary>
    [Fact]
    public async Task AnotherReaderSeesTheSame()
    {
        double[] resolutions = [149.6, 72.5, 300];
        using var file = new MemoryStream();
        await using (var writer = TiffWriter.Create(file))
            foreach (var dpi in resolutions) await AddAsync(writer, Grey with { DpiX = dpi, DpiY = dpi / 2 });

        using var images = new MagickImageCollection(file.ToArray());
        images.Select(image => (Math.Round(image.Density.X, 3), Math.Round(image.Density.Y, 3))).ShouldBe(resolutions.Select(dpi => (dpi, Math.Round(dpi / 2, 3))));
    }
}
