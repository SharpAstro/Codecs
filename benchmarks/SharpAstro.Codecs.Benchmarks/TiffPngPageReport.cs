using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using SharpAstro.Tiff;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--tiff-png-report</c>: what <see cref="TiffWriter.AddPngPageAsync"/> costs in memory on a PNG of any size
/// (Codecs #145). One mode a process, so the peak working set is that mode's alone:
/// <list type="bullet">
/// <item><c>--make=a.png --size=19200x14400</c> writes a drawing-like RGB PNG a row at a time, using all five filters.</item>
/// <item><c>--write=a.png --out=a.tif</c> reads the file, adds it as a page and prints sizes, wall and CPU time and
/// the peak working set. It uses only API that already existed, so it builds against older code too.</item>
/// <item><c>--verify=a.tif</c> compares every strip with the pattern <c>--make</c> draws.</item>
/// </list>
/// The three lines that repeat the measurement of the CHANGELOG, with files outside the repository:
/// <code>
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-png-report --make=D:\scratch\a.png --size=19200x14400
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-png-report --write=D:\scratch\a.png --out=D:\scratch\a.tif
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-png-report --verify=D:\scratch\a.tif
/// </code>
/// Exits 1 on a mismatch, a missing file or bad arguments, never on a number.
/// </summary>
internal static class TiffPngPageReport
{
    private const int Channels = 3;

    public static int Run(string[] args)
    {
        var make = Value(args, "--make=");
        var write = Value(args, "--write=");
        var verify = Value(args, "--verify=");

        if (make is not null && TryParseSize(Value(args, "--size="), out var width, out var height))
            return Make(make, width, height);
        if (write is not null && Value(args, "--out=") is { } output)
            return Write(write, output).GetAwaiter().GetResult();
        if (verify is not null)
            return Verify(verify);

        Console.Error.WriteLine("Use --make=<png> --size=WxH, --write=<png> --out=<tif> or --verify=<tif>.");
        return 1;
    }

    private static string? Value(string[] args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static bool TryParseSize(string? text, out int width, out int height)
    {
        width = height = 0;
        var parts = text?.Split('x');
        return parts is { Length: 2 }
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out height)
            && width > 0 && height > 0 && (long)width * Channels < Array.MaxLength;
    }

    // ---- the drawing ----------------------------------------------------------------------------------

    /// <summary>
    /// Row <paramref name="y"/> of the drawing, three bytes a pixel: white paper with a grid, diagonals and
    /// flat blocks of colour, and in about one 256x256 tile of 32 a patch of noise (a placed photograph), which
    /// is what gives the PNG a realistic size.
    /// </summary>
    private static void DrawRow(int y, Span<byte> row)
    {
        var width = row.Length / Channels;
        for (var x = 0; x < width; x++)
        {
            var tile = Hash((uint)(x >> 8), (uint)(y >> 8));
            byte r = 255, g = 255, b = 255;

            if (tile % 32 == 0)
            {
                var noise = Hash((uint)x, (uint)y);
                (r, g, b) = ((byte)noise, (byte)(noise >> 8), (byte)(noise >> 16));
            }
            else if (tile % 32 < 4)
            {
                (r, g, b) = ((byte)(tile >> 8), (byte)(tile >> 16), (byte)(tile >> 24));
            }

            if (x % 500 < 3 || y % 500 < 3)
                (r, g, b) = (0, 0, 0);
            else if ((x + y) % 1733 < 2 || Math.Abs(x - y) % 2311 < 2)
                (r, g, b) = (40, 60, 160);

            row[x * Channels] = r;
            row[x * Channels + 1] = g;
            row[x * Channels + 2] = b;
        }
    }

    private static uint Hash(uint x, uint y)
    {
        var h = x * 0x9E3779B1u ^ y * 0x85EBCA77u;
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        h *= 0x297A2D39u;
        return h ^ (h >> 15);
    }

    // ---- make -----------------------------------------------------------------------------------------

    private static int Make(string path, int width, int height)
    {
        var stride = width * Channels;
        var row = new byte[stride];
        var above = new byte[stride]; // all zero above the first row
        var filtered = new byte[stride + 1];

        using (var file = File.Create(path))
        {
            file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
            ihdr[8] = 8;  // bit depth
            ihdr[9] = 2;  // RGB
            ihdr[10..].Clear();
            WriteChunk(file, "IHDR"u8, ihdr);

            var idat = new IdatWriter(file);
            using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            {
                for (var y = 0; y < height; y++)
                {
                    DrawRow(y, row);
                    Filter((byte)(y % 5), row, above, filtered);
                    z.Write(filtered);
                    (row, above) = (above, row);
                    if ((y + 1) % 1000 == 0) Progress(y + 1, height, "rows", "making the PNG");
                }
            }
            idat.Complete();
            WriteChunk(file, "IEND"u8, []);
        }

        Console.WriteLine($"Made {path}: {width} x {height} RGB, {N((long)stride * height)} bytes of pixels, "
            + $"PNG {N(new FileInfo(path).Length)} bytes");
        return 0;
    }

    private static void Filter(byte type, ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, Span<byte> filtered)
    {
        filtered[0] = type;
        var output = filtered[1..];
        for (var i = 0; i < row.Length; i++)
        {
            int a = i >= Channels ? row[i - Channels] : 0;
            int b = above[i];
            int c = i >= Channels ? above[i - Channels] : 0;
            var predicted = type switch
            {
                1 => a,
                2 => b,
                3 => (a + b) / 2,
                4 => Paeth(a, b, c),
                _ => 0,
            };
            output[i] = (byte)(row[i] - predicted);
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~Crc(Crc(uint.MaxValue, type), data));
        stream.Write(word);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Cuts what the compressor writes into IDAT chunks of 64 KiB.</summary>
    private sealed class IdatWriter(Stream file) : Stream
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _held;

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                var n = Math.Min(data.Length, _buffer.Length - _held);
                data[..n].CopyTo(_buffer.AsSpan(_held));
                _held += n;
                data = data[n..];
                if (_held == _buffer.Length) Complete();
            }
        }

        /// <summary>Writes what is held as the last chunk so far.</summary>
        public void Complete()
        {
            if (_held > 0) WriteChunk(file, "IDAT"u8, _buffer.AsSpan(0, _held));
            _held = 0;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // ---- write ----------------------------------------------------------------------------------------

    private static async Task<int> Write(string pngPath, string tiffPath)
    {
        if (!File.Exists(pngPath)) { Console.Error.WriteLine($"{pngPath} not found"); return 1; }

        var clock = Stopwatch.StartNew();
        var png = await File.ReadAllBytesAsync(pngPath);
        await using (var writer = TiffWriter.Create(tiffPath))
            await writer.AddPngPageAsync(png);
        clock.Stop();

        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PNG {N(png.Length)} bytes, TIFF {N(new FileInfo(tiffPath).Length)} bytes");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"wall {clock.Elapsed.TotalSeconds:F1} s, CPU {process.TotalProcessorTime.TotalSeconds:F1} s, peak working set {process.PeakWorkingSet64 / (1024.0 * 1024.0):F0} MiB"));
        return 0;
    }

    // ---- verify ---------------------------------------------------------------------------------------

    private static int Verify(string tiffPath)
    {
        if (!File.Exists(tiffPath)) { Console.Error.WriteLine($"{tiffPath} not found"); return 1; }

        var layout = TiffReader.ReadLayout(tiffPath);
        if (layout.IsTiled || layout.SamplesPerPixel != Channels || layout.BitsPerSample != 8)
        {
            Console.Error.WriteLine($"Not a stripped 8-bit RGB page: tiled {layout.IsTiled}, "
                + $"{layout.SamplesPerPixel} samples of {layout.BitsPerSample} bits");
            return 1;
        }

        var stride = layout.Width * Channels;
        var expected = new byte[stride];
        var strip = new byte[layout.SegmentBytes(0)];
        var rows = 0;
        for (var i = 0; i < layout.SegmentCount; i++)
        {
            var rect = TiffReader.ReadSegment(tiffPath, layout, i, strip);
            if (rect.Y != rows || rect.Width != layout.Width)
            {
                Console.Error.WriteLine($"Strip {i} covers {rect}, expected to start at row {rows}");
                return 1;
            }

            for (var y = 0; y < rect.Height; y++, rows++)
            {
                DrawRow(rows, expected);
                var actual = strip.AsSpan(y * stride, stride);
                var same = actual.CommonPrefixLength(expected);
                if (same != stride)
                {
                    Console.Error.WriteLine($"Mismatch in row {rows}, byte {same}: {actual[same]} for {expected[same]}");
                    return 1;
                }
            }
            if ((i + 1) % 32 == 0) Progress(rows, layout.Height, "rows", "verifying");
        }

        if (rows != layout.Height)
        {
            Console.Error.WriteLine($"Compared {rows} rows of {layout.Height}");
            return 1;
        }

        Console.WriteLine($"Verified {N(rows)} rows of {N(layout.Height)} in {N(layout.SegmentCount)} strips, "
            + $"{N((long)stride * rows)} bytes of pixels equal to the drawing");
        return 0;
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static void Progress(int done, int total, string unit, string state)
    {
        Console.WriteLine($"pilot: progress {done}/{total} {unit}: {state}");
        Console.Out.Flush();
    }
}
