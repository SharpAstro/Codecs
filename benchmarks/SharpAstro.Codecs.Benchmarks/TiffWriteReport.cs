using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using SharpAstro.Tiff;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--tiff-write-report</c>: what <see cref="TiffWriter.AddPageAsync(ReadOnlyMemory{byte}, int, int, TiffPageOptions?, CancellationToken)"/>
/// costs in time and memory on a large RGB page, and which bytes it writes (Codecs #146). Run one page and one layout
/// a process, so the peak working set is that run's alone.
/// <list type="bullet">
/// <item><c>--page=drawing</c>: white paper with lines and flat blocks of colour, which compresses well.
/// <c>--page=scan</c>: paper tone with a gradient and sensor noise in every channel, which does not.</item>
/// <item><c>--size=19200x4096</c>, <c>--rows-per-strip=64</c> (0 is one strip) or <c>--tile=256</c> (square tiles).</item>
/// <item><c>--runs=N</c> writes the page N times (default 1). <c>--out=file.tif</c> is where; the file is left behind.</item>
/// </list>
/// The page is drawn into memory before the clock starts. Prints for each run the wall and CPU time, and at the end
/// the peak working set (which includes the page in memory), the file size and the file's SHA-256. It uses only API
/// that 4.10 had, so the same file builds against the old writer. The commands that repeat the CHANGELOG's table,
/// with files outside the repository, <c>DOTNET_PROCESSOR_COUNT</c> set to 1, 4 or not at all, and the same commands
/// run against a build of the merge base with origin/master:
/// <code>
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-write-report --page=drawing --size=19200x4096 --rows-per-strip=64 --out=D:\scratch\d.tif
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-write-report --page=scan --size=19200x4096 --rows-per-strip=64 --out=D:\scratch\s.tif
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-write-report --page=scan --size=19200x4096 --tile=256 --out=D:\scratch\t.tif
/// </code>
/// Exits 1 on bad arguments or a failed write, never on a number.
/// </summary>
internal static class TiffWriteReport
{
    private const int Channels = 3;

    private const string Usage =
        "Use --page=drawing|scan --size=WxH (--rows-per-strip=N | --tile=N) [--runs=N] --out=<tif>.";

    public static int Run(string[] args)
    {
        var page = Value(args, "--page=");
        var output = Value(args, "--out=");
        var rowsText = Value(args, "--rows-per-strip=");
        var tileText = Value(args, "--tile=");
        var runsText = Value(args, "--runs=");
        var runs = 1;
        var rows = 0;
        var tile = 0;

        if (page is not ("drawing" or "scan") || output is null
            || !TryParseSize(Value(args, "--size="), out var width, out var height)
            || (rowsText is null) == (tileText is null)
            || (rowsText is not null && !TryParse(rowsText, out rows))
            || (tileText is not null && (!TryParse(tileText, out tile) || tile == 0 || tile % 16 != 0))
            || (runsText is not null && (!TryParse(runsText, out runs) || runs == 0)))
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var options = new TiffPageOptions
        {
            SamplesPerPixel = Channels,
            BitsPerSample = 8,
            Compression = TiffCompression.Deflate,
            Layout = tile > 0 ? TiffLayout.Tiled : TiffLayout.Strip,
            RowsPerStrip = rows,
            TileWidth = tile > 0 ? tile : 256,
            TileHeight = tile > 0 ? tile : 256,
        };

        try
        {
            return Write(page, width, height, options, runs, output).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> Write(string page, int width, int height, TiffPageOptions options, int runs,
        string output)
    {
        var pixels = new byte[width * Channels * height];
        for (var y = 0; y < height; y++)
        {
            var row = pixels.AsSpan(y * width * Channels, width * Channels);
            if (page == "drawing") DrawingRow(y, row);
            else ScanRow(y, height, row);
        }

        var layout = options.Layout == TiffLayout.Tiled
            ? $"tiles of {options.TileWidth} x {options.TileHeight}"
            : options.RowsPerStrip == 0 ? "one strip" : $"strips of {options.RowsPerStrip} rows";
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        Console.WriteLine($"{page} {width} x {height} RGB, {layout}, {Environment.ProcessorCount} processors, "
            + $"peak working set before the writes {Mib(process.PeakWorkingSet64)} MiB");

        for (var run = 1; run <= runs; run++)
        {
            var cpu = process.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            await using (var writer = TiffWriter.Create(output))
                await writer.AddPageAsync(pixels, width, height, options);
            clock.Stop();
            process.Refresh();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"run {run}: wall {clock.Elapsed.TotalSeconds:F3} s, CPU {(process.TotalProcessorTime - cpu).TotalSeconds:F3} s"));
        }

        process.Refresh();
        await using var file = File.OpenRead(output);
        Console.WriteLine($"peak working set {Mib(process.PeakWorkingSet64)} MiB, file {file.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes, "
            + $"SHA-256 {Convert.ToHexString(await SHA256.HashDataAsync(file))}");
        return 0;
    }

    private static string Mib(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("F0", CultureInfo.InvariantCulture);

    private static string? Value(string[] args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static bool TryParse(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool TryParseSize(string? text, out int width, out int height)
    {
        width = height = 0;
        var parts = text?.Split('x');
        return parts is { Length: 2 } && TryParse(parts[0], out width) && TryParse(parts[1], out height)
            && width > 0 && height > 0 && (long)width * height <= Array.MaxLength / Channels;
    }

    // ---- the pages ------------------------------------------------------------------------------------

    /// <summary>White paper with a grid, diagonals and flat blocks of colour.</summary>
    private static void DrawingRow(int y, Span<byte> row)
    {
        var width = row.Length / Channels;
        for (var x = 0; x < width; x++)
        {
            var block = Hash((uint)(x >> 8), (uint)(y >> 8));
            byte r = 255, g = 255, b = 255;

            if (block % 16 == 0)
                (r, g, b) = ((byte)(block >> 8), (byte)(block >> 16), (byte)(block >> 24));

            if (x % 500 < 3 || y % 500 < 3)
                (r, g, b) = (0, 0, 0);
            else if ((x + y) % 1733 < 2 || Math.Abs(x - y) % 2311 < 2)
                (r, g, b) = (40, 60, 160);

            row[x * Channels] = r;
            row[x * Channels + 1] = g;
            row[x * Channels + 2] = b;
        }
    }

    /// <summary>Paper tone that darkens across and down the page, with about 3 bits of noise in every channel.</summary>
    private static void ScanRow(int y, int height, Span<byte> row)
    {
        var width = row.Length / Channels;
        for (var x = 0; x < width; x++)
        {
            var shade = (int)((long)x * 24 / width + (long)y * 16 / height);
            var noise = Hash((uint)x, (uint)y);
            row[x * Channels] = (byte)(236 - shade + (int)(noise & 7));
            row[x * Channels + 1] = (byte)(228 - shade + (int)((noise >> 8) & 7));
            row[x * Channels + 2] = (byte)(208 - shade + (int)((noise >> 16) & 7));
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
}
