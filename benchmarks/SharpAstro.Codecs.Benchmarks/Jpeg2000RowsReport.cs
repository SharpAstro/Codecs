using System.Diagnostics;
using System.Globalization;
using SharpAstro.Jpeg2000;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jpeg2000-rows-report</c>: what reading a large JPEG 2000 image a few hundred rows at a time costs (Codecs #142).
/// One mode a process, so the peak working set is that mode's alone:
/// <list type="bullet">
/// <item><c>--file=a.jp2 --mode=M [--reduce=0|1]</c> measures one of <c>whole</c> (<see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>),
/// <c>whole-rgba</c> (<see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/>), <c>rows512</c> and
/// <c>rows512-rgba</c> (<see cref="Jpeg2000RowReader"/> into one buffer of 512 rows), and prints CPU and wall time of the
/// decoding and the process's peak working set. <c>--mode=verify</c> compares the reader's rows with both whole decodes
/// at reduce 0 and 1.</item>
/// <item><c>--file=a.jp2 --all [--runs=N] [--reduce=0|1]</c> runs the four modes in turn, N times (default 3), each in a
/// process of its own, one after the other, and prints the medians.</item>
/// </list>
/// <para><b>The input</b> is not committed. It is the Internet Archive scan fixture made large, with Pillow 12.3
/// (OpenJPEG 2.5.4) and numpy 2.5. The scan is smooth, so resized alone it saves as only 1.7 MB; noise of sigma 2 with a
/// fixed seed brings it to the rate's 5,831,816 bytes:</para>
/// <code>
/// import numpy as np
/// from PIL import Image
/// Image.MAX_IMAGE_PIXELS = None
/// im = Image.open("tests/SharpAstro.Codecs.Tests/Fixtures/jpeg2000-lossy/ia-addresssettingfo01miss-p1-large.jp2")
/// base = np.asarray(im.convert("RGB").resize((7200, 5400), Image.LANCZOS), dtype=np.int16)
/// rng = np.random.default_rng(142)
/// noise = np.rint(rng.standard_normal(base.shape, dtype=np.float32) * 2.0).astype(np.int16)
/// Image.fromarray(np.clip(base + noise, 0, 255).astype(np.uint8)).save(
///     "a.jp2", quality_mode="rates", quality_layers=[20], irreversible=True)
/// </code>
/// <para>Then:</para>
/// <code>
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-rows-report --file=D:\scratch\a.jp2 --mode=verify
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-rows-report --file=D:\scratch\a.jp2 --all
/// </code>
/// Exits 1 on a mismatch, a missing file or bad arguments, never on a number.
/// </summary>
internal static class Jpeg2000RowsReport
{
    private const int BandRows = 512;

    private static readonly string[] Modes = ["whole", "whole-rgba", "rows512", "rows512-rgba"];

    public static int Run(string[] args)
    {
        var file = Value(args, "--file=");
        if (file is null || !File.Exists(file))
        {
            Console.Error.WriteLine("Use --file=<jp2> --mode=<mode> [--reduce=0|1] or --file=<jp2> --all [--runs=N].");
            return 1;
        }

        var reduce = int.Parse(Value(args, "--reduce=") ?? "0", CultureInfo.InvariantCulture);
        if (args.Contains("--all"))
            return All(file, int.Parse(Value(args, "--runs=") ?? "3", CultureInfo.InvariantCulture), reduce);

        return Value(args, "--mode=") switch
        {
            "verify" => Verify(file),
            { } mode when Modes.Contains(mode) => Measure(file, mode, reduce),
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

    // ---- measure --------------------------------------------------------------------------------------

    private static int Measure(string path, string mode, int reduce)
    {
        var data = File.ReadAllBytes(path);

        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        var calls = 0;

        switch (mode)
        {
            case "whole":
                Jpeg2000Decoder.Decode(data, reduce);
                calls = 1;
                break;
            case "whole-rgba":
                Jpeg2000Decoder.DecodeRgba8(data, reduce);
                calls = 1;
                break;
            case "rows512":
                using (var reader = Jpeg2000RowReader.Open(data, reduce))
                {
                    var buffer = new ushort[checked(reader.Width * reader.Components * BandRows)];
                    while (reader.ReadRows(buffer) > 0)
                        calls++;
                }
                break;
            default:
                using (var reader = Jpeg2000RowReader.Open(data, reduce))
                {
                    var buffer = new byte[checked(reader.Width * 4 * BandRows)];
                    while (reader.ReadRowsRgba8(buffer) > 0)
                        calls++;
                }
                break;
        }

        clock.Stop();
        process.Refresh();
        var cpu = process.TotalProcessorTime - cpuBefore;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"result {mode} reduce={reduce} calls={calls} cpu={cpu.TotalSeconds:F2} wall={clock.Elapsed.TotalSeconds:F2} peak={process.PeakWorkingSet64 / 1048576.0:F1}"));
        return 0;
    }

    // ---- verify ---------------------------------------------------------------------------------------

    private static int Verify(string path)
    {
        var data = File.ReadAllBytes(path);
        for (var reduce = 0; reduce <= 1; reduce++)
        {
            var samples = Jpeg2000Decoder.Decode(data, reduce);
            using (var reader = Jpeg2000RowReader.Open(data, reduce))
            {
                if (reader.Width != samples.Width || reader.Height != samples.Height)
                    return Fail($"The reader is {reader.Width} x {reader.Height}, Decode {samples.Width} x {samples.Height}.");

                var stride = reader.Width * reader.Components;
                var buffer = new ushort[checked(stride * BandRows)];
                var row = 0;
                for (int rows; (rows = reader.ReadRows(buffer)) > 0; row += rows)
                {
                    if (!buffer.AsSpan(0, rows * stride).SequenceEqual(samples.Samples.AsSpan(row * stride, rows * stride)))
                        return Fail($"reduce {reduce}: the reader's rows {row}..{row + rows - 1} are not Decode's.");
                }

                if (row != samples.Height)
                    return Fail($"reduce {reduce}: the reader handed out {row} rows of {samples.Height}.");
            }

            if (Jpeg2000Decoder.DecodeRgba8(data, reduce) is not { } rgba)
                return Fail($"reduce {reduce}: DecodeRgba8 does not take this image.");

            using (var reader = Jpeg2000RowReader.Open(data, reduce))
            {
                var stride = reader.Width * 4;
                var buffer = new byte[checked(stride * BandRows)];
                var row = 0;
                for (int rows; (rows = reader.ReadRowsRgba8(buffer)) > 0; row += rows)
                {
                    if (!buffer.AsSpan(0, rows * stride).SequenceEqual(rgba.Rgba.AsSpan(row * stride, rows * stride)))
                        return Fail($"reduce {reduce}: the reader's RGBA rows {row}..{row + rows - 1} are not DecodeRgba8's.");
                }

                if (row != samples.Height)
                    return Fail($"reduce {reduce}: the reader handed out {row} RGBA rows of {samples.Height}.");
            }

            Console.WriteLine($"reduce {reduce}: all {samples.Height} rows of the reader equal Decode's and DecodeRgba8's "
                + $"({samples.Width} x {samples.Height} x {samples.Components}).");
        }

        return 0;
    }

    // ---- all ------------------------------------------------------------------------------------------

    private static int All(string path, int runs, int reduce)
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
                    start.ArgumentList.Add(typeof(Jpeg2000RowsReport).Assembly.Location);
                foreach (var argument in (string[])["--jpeg2000-rows-report", $"--file={path}", $"--mode={mode}", $"--reduce={reduce}"])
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
        Console.WriteLine($"Medians of {runs} runs, reduce {reduce}, {new FileInfo(path).Length.ToString("N0", CultureInfo.InvariantCulture)} byte file, "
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
