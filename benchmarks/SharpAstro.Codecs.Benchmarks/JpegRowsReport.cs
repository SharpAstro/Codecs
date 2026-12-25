using System.Diagnostics;
using System.Globalization;
using SharpAstro.Jpeg;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jpeg-rows-report</c>: what reading a large JPEG a band of rows at a time costs (Codecs #141). One mode a
/// process, so the peak working set is that mode's alone:
/// <list type="bullet">
/// <item><c>--make=a.jpg</c> writes a drawing-like baseline 4:2:0 JPEG with no restart markers (14400x10800,
/// about 12 MB; <c>--size=WxH</c> and <c>--noise=N</c> change it: one 256x256 tile in N is noise).</item>
/// <item><c>--file=a.jpg --mode=M</c> measures one of <c>whole</c> (<see cref="JpegDecoder.DecodeTo"/>),
/// <c>region256</c> (<see cref="JpegDecoder.DecodeRegionTo"/> in 256-row bands), <c>rows256</c> and <c>rows1024</c>
/// (<see cref="JpegRowReader"/>), and prints CPU and wall time of the decoding and the process's peak working set.
/// <c>--mode=verify</c> compares the reader's rows with <c>DecodeTo</c>.</item>
/// <item><c>--file=a.jpg --all [--runs=N]</c> runs the four modes in turn, N times (default 3), each in a process of
/// its own, one after the other, and prints the medians.</item>
/// </list>
/// <code>
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg-rows-report --make=D:\scratch\a.jpg
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg-rows-report --file=D:\scratch\a.jpg --all
/// </code>
/// Exits 1 on a mismatch, a missing file or bad arguments, never on a number.
/// </summary>
internal static class JpegRowsReport
{
    private static readonly string[] Modes = ["whole", "region256", "rows256", "rows1024"];

    public static int Run(string[] args)
    {
        if (Value(args, "--make=") is { } make)
        {
            var size = (Value(args, "--size=") ?? "14400x10800").Split('x');
            var noise = int.Parse(Value(args, "--noise=") ?? "16", CultureInfo.InvariantCulture);
            return Make(make, int.Parse(size[0], CultureInfo.InvariantCulture), int.Parse(size[1], CultureInfo.InvariantCulture), noise);
        }

        var file = Value(args, "--file=");
        if (file is null || !File.Exists(file))
        {
            Console.Error.WriteLine("Use --make=<jpg>, --file=<jpg> --mode=<mode> or --file=<jpg> --all.");
            return 1;
        }

        if (args.Contains("--all"))
            return All(file, int.Parse(Value(args, "--runs=") ?? "3", CultureInfo.InvariantCulture));

        return Value(args, "--mode=") switch
        {
            "verify" => Verify(file),
            { } mode when Modes.Contains(mode) => Measure(file, mode),
            _ => Fail($"--mode= takes {string.Join(", ", Modes)} or verify."),
        };
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static string? Value(string[] args, string prefix) =>
        args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    // ---- make -----------------------------------------------------------------------------------------

    private static int Make(string path, int width, int height, int noise)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 3));
        for (var y = 0; y < height; y++)
            DrawRow(y, noise, pixels.AsSpan(y * width * 3, width * 3));

        var jpeg = JpegEncoder.Encode(pixels, width, height, 3,
            new JpegEncodeOptions { Quality = 85, Subsampling = JpegSubsampling.Chroma420 });
        File.WriteAllBytes(path, jpeg);

        var segments = JpegSegmentScanner.Scan(jpeg);
        var restarts = segments.Any(s => s.Marker == 0xDD);
        Console.WriteLine($"Made {path}: {width} x {height} baseline 4:2:0 q85, "
            + $"{jpeg.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes "
            + $"({(jpeg.Length / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)} MiB), "
            + (restarts ? "WITH restart markers" : "no restart markers"));
        return restarts ? 1 : 0;
    }

    /// <summary>
    /// Row <paramref name="y"/> of the drawing, three bytes a pixel: white paper with a grid, diagonals and flat
    /// blocks of colour, and one 256x256 tile in <paramref name="noiseEvery"/> of noise (a placed photograph), which
    /// is what gives the file its size.
    /// </summary>
    private static void DrawRow(int y, int noiseEvery, Span<byte> row)
    {
        var width = row.Length / 3;
        for (var x = 0; x < width; x++)
        {
            var tile = Hash((uint)(x >> 8), (uint)(y >> 8));
            byte r = 255, g = 255, b = 255;

            if (tile % (uint)noiseEvery == 0)
            {
                var noise = Hash((uint)x, (uint)y);
                (r, g, b) = ((byte)noise, (byte)(noise >> 8), (byte)(noise >> 16));
            }
            else if ((tile >> 4) % 16 == 0)
            {
                (r, g, b) = ((byte)(tile >> 8), (byte)(tile >> 16), (byte)(tile >> 24));
            }

            if (x % 500 < 3 || y % 500 < 3)
                (r, g, b) = (0, 0, 0);
            else if ((x + y) % 1733 < 2 || Math.Abs(x - y) % 2311 < 2)
                (r, g, b) = (40, 60, 160);

            row[x * 3] = r;
            row[x * 3 + 1] = g;
            row[x * 3 + 2] = b;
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

    // ---- measure --------------------------------------------------------------------------------------

    private static int Measure(string path, string mode)
    {
        var data = File.ReadAllBytes(path);
        var info = JpegDecoder.ReadInfo(data);
        int width = info.Width, height = info.Height;
        var rowsPerCall = mode switch { "whole" => height, "rows1024" => 1024, _ => 256 };
        var buffer = new byte[checked(width * 4 * rowsPerCall)];

        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        var calls = 0;

        switch (mode)
        {
            case "whole":
                JpegDecoder.DecodeTo(data, buffer);
                calls = 1;
                break;
            case "region256":
                for (var y = 0; y < height; y += rowsPerCall, calls++)
                    JpegDecoder.DecodeRegionTo(data, new JpegRegion(0, y, width, Math.Min(rowsPerCall, height - y)), buffer);
                break;
            default:
                using (var reader = JpegRowReader.Open(data))
                {
                    while (reader.ReadRows(buffer) > 0)
                        calls++;
                }
                break;
        }

        clock.Stop();
        process.Refresh();
        var cpu = process.TotalProcessorTime - cpuBefore;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"result {mode} calls={calls} cpu={cpu.TotalSeconds:F2} wall={clock.Elapsed.TotalSeconds:F2} peak={process.PeakWorkingSet64 / 1048576.0:F1}"));
        return 0;
    }

    private static int Verify(string path)
    {
        var data = File.ReadAllBytes(path);
        var info = JpegDecoder.ReadInfo(data);
        var stride = info.Width * 4;
        var whole = new byte[checked(stride * info.Height)];
        JpegDecoder.DecodeTo(data, whole);

        using var reader = JpegRowReader.Open(data);
        var buffer = new byte[stride * 256];
        var row = 0;
        for (int rows; (rows = reader.ReadRows(buffer)) > 0; row += rows)
        {
            if (!buffer.AsSpan(0, rows * stride).SequenceEqual(whole.AsSpan(row * stride, rows * stride)))
                return Fail($"The reader's rows {row}..{row + rows - 1} are not DecodeTo's.");
        }

        if (row != info.Height)
            return Fail($"The reader handed out {row} rows of {info.Height}.");

        Console.WriteLine($"All {row} rows of the reader equal DecodeTo's ({info.Width} x {info.Height}).");
        return 0;
    }

    // ---- all ------------------------------------------------------------------------------------------

    private static int All(string path, int runs)
    {
        var results = Modes.ToDictionary(m => m, _ => new List<(double Cpu, double Wall, double Peak)>());
        var host = Environment.ProcessPath!;
        var viaDotnet = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var done = 0;

        for (var run = 0; run < runs; run++)
        {
            foreach (var mode in Modes)
            {
                var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
                if (viaDotnet)
                    start.ArgumentList.Add(typeof(JpegRowsReport).Assembly.Location);
                foreach (var argument in (string[])["--jpeg-rows-report", $"--file={path}", $"--mode={mode}"])
                    start.ArgumentList.Add(argument);

                using var child = Process.Start(start)!;
                var output = child.StandardOutput.ReadToEnd();
                child.WaitForExit();
                var line = output.Split('\n').FirstOrDefault(l => l.StartsWith("result ", StringComparison.Ordinal));
                if (child.ExitCode != 0 || line is null)
                    return Fail($"{mode} failed with exit code {child.ExitCode}: {output}");

                Console.WriteLine(line.TrimEnd());
                var values = line.Split(' ').Where(p => p.Contains('=')).Select(p => p.Split('='))
                    .ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
                results[mode].Add((values["cpu"], values["wall"], values["peak"]));
                Console.WriteLine($"pilot: progress {++done}/{runs * Modes.Length} runs: {mode}");
                Console.Out.Flush();
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Medians of {runs} runs, {new FileInfo(path).Length.ToString("N0", CultureInfo.InvariantCulture)} byte file, "
            + $"{Environment.ProcessorCount} logical processors:");
        Console.WriteLine("| mode | CPU s | wall s | peak working set MiB |");
        Console.WriteLine("|---|---|---|---|");
        foreach (var mode in Modes)
        {
            var r = results[mode];
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {mode} | {Median(r.Select(x => x.Cpu)):F2} | {Median(r.Select(x => x.Wall)):F2} | {Median(r.Select(x => x.Peak)):F0} |"));
        }

        return 0;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
}
