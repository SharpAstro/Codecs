using System.Diagnostics;
using System.Globalization;
using SharpAstro.Jbig2;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jbig2-report [--runs=N] [--large=&lt;dir&gt;] [--once=&lt;file&gt;]</c>: per input, after a warm-up, the median and
/// minimum milliseconds over N runs of a decode, of a decode followed by <c>Bits</c>, and of a decode followed by
/// <c>ToGray8</c>, plus the bytes one decode allocates. It uses only the public API of 4.8, so the same file builds
/// against the old decoder and the new one. The committed fixtures are copied next to the program; <c>--large</c> adds
/// every <c>.jb2</c> file of a folder (see Jbig2LargePageInputs in the tests). <c>--once</c> decodes one file, once,
/// and prints the process's peak working set. Never fails on numbers; it exits 1 only when an input is missing.
/// </summary>
internal static class Jbig2DecodeReport
{
    private sealed record Input(string Name, byte[] Data, int Width, int Height)
    {
        /// <summary>A zero width means a standalone file; otherwise an embedded stream of that size.</summary>
        public Jbig2Image Decode() => Width == 0 ? Jbig2Decoder.DecodeFile(Data) : Jbig2Decoder.Decode(Data, Width, Height);
    }

    // The committed fixtures. nonterminating-symbol-dict.jb2 is left out: it is refused by design.
    private static readonly (string File, int Width, int Height)[] Fixtures =
    [
        ("s.jb2", 0, 0),
        ("s_tpgd.jb2", 0, 0),
        ("e.jb2", 32, 16),
        ("e_tpgd.jb2", 32, 16),
        ("sym.jb2", 0, 0),
        ("sym_tpgd.jb2", 0, 0),
        ("ia-addresssettingfo01miss-p12-smask.jb2", 2461, 4042),
    ];

    public static int Run(string[] args)
    {
        var runs = 5;
        string? large = null, once = null;
        foreach (var a in args)
        {
            if (a.StartsWith("--runs=", StringComparison.Ordinal))
                runs = Math.Max(1, int.Parse(a["--runs=".Length..], CultureInfo.InvariantCulture));
            else if (a.StartsWith("--large=", StringComparison.Ordinal)) large = a["--large=".Length..];
            else if (a.StartsWith("--once=", StringComparison.Ordinal)) once = a["--once=".Length..];
        }

        return once is not null ? Once(once) : Report(runs, large);
    }

    private static int Once(string path)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"{path} not found");
            return 1;
        }

        var data = File.ReadAllBytes(path);
        var watch = Stopwatch.StartNew();
        var page = Jbig2Decoder.DecodeFile(data);
        var ms = watch.Elapsed.TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        Console.WriteLine(
            $"{Path.GetFileName(path)} {page.Width}x{page.Height}: {ms:F0} ms, peak working set " +
            $"{process.PeakWorkingSet64 / 1048576.0:F1} MB");
        return 0;
    }

    private static int Report(int runs, string? large)
    {
        var inputs = new List<Input>();
        foreach (var (file, width, height) in Fixtures)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "jbig2", file);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"{path} not found");
                return 1;
            }

            inputs.Add(new Input(file, File.ReadAllBytes(path), width, height));
        }

        if (large is not null)
        {
            var files = Directory.Exists(large) ? Directory.GetFiles(large, "*.jb2") : [];
            if (files.Length == 0)
            {
                Console.Error.WriteLine($"{large} holds no .jb2 file");
                return 1;
            }

            foreach (var path in files.Order(StringComparer.Ordinal))
                inputs.Add(new Input(Path.GetFileName(path), File.ReadAllBytes(path), 0, 0));
        }

        Console.WriteLine(
            $"JBIG2 decode, {runs} warm runs, ms per operation (median / min); {Environment.OSVersion.VersionString}, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, " +
            $"{Environment.ProcessorCount} logical processors");
        Console.WriteLine();
        Console.WriteLine(
            $"{"input",-42} {"size",12} {"decode",19} {"decode+Bits",19} {"decode+ToGray8",19} {"alloc bytes",14}");

        foreach (var input in inputs)
        {
            // Warm-up, and it sizes the inner loop: a tiny fixture is decoded often enough per run to be timed.
            var page = input.Decode();
            var watch = Stopwatch.StartNew();
            input.Decode();
            var loops = (int)Math.Clamp(50 / Math.Max(watch.Elapsed.TotalMilliseconds, 0.001), 1, 5000);
            for (var i = 0; i < loops; i++) input.Decode();

            var decode = Time(runs, loops, () => input.Decode());
            var bits = Time(runs, loops, () => _ = input.Decode().Bits.Length);
            var gray = Time(runs, loops, () => input.Decode().ToGray8());

            var before = GC.GetTotalAllocatedBytes(true);
            input.Decode();
            var allocated = GC.GetTotalAllocatedBytes(true) - before;

            Console.WriteLine(
                $"{input.Name,-42} {page.Width + "x" + page.Height,12} {decode,19} {bits,19} {gray,19} {allocated,14:N0}");
        }

        return 0;
    }

    private static string Time(int runs, int loops, Action action)
    {
        var times = new double[runs];
        for (var r = 0; r < runs; r++)
        {
            GC.Collect();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < loops; i++) action();
            times[r] = watch.Elapsed.TotalMilliseconds / loops;
        }

        Array.Sort(times);
        var median = runs % 2 == 1 ? times[runs / 2] : (times[runs / 2 - 1] + times[runs / 2]) / 2;
        var format = median < 1 ? "F4" : "F1";
        return median.ToString(format, CultureInfo.InvariantCulture) + " / " + times[0].ToString(format, CultureInfo.InvariantCulture);
    }
}
