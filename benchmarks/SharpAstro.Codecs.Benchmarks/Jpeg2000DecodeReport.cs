using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text.RegularExpressions;
using SharpAstro.Jpeg2000;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jpeg2000-report [--runs=N]</c>: per (image, reduce) our median decode time over N warm runs after
/// one warm-up, bytes allocated, large-object-heap bytes, and OpenJPEG's <c>opj_decompress</c> beside it.
/// Never fails on numbers; it exits 1 only when an input is missing.
/// </summary>
internal static partial class Jpeg2000DecodeReport
{
    private static readonly (string Name, string File)[] Images =
    [
        ("crop", "ia-crop512.jp2"),
        ("full", "ia-large.jp2"),
    ];

    public static string PathOf(string image)
    {
        var file = Images.First(i => i.Name == image).File;
        return Path.Combine(AppContext.BaseDirectory, "jpeg2000", file);
    }

    /// <summary>
    /// <c>--level=N</c>: sets InverseWavelet.LevelOverride (a thread-static, so on this thread, which does the decoding) to
    /// compare a cut with the newest (6 is the cut before the in-place one). Report-only.
    /// </summary>
    public static void ApplyLevel(string[] args)
    {
        foreach (var a in args)
            if (a.StartsWith("--level=", StringComparison.Ordinal))
                InverseWavelet.LevelOverride = int.Parse(a["--level=".Length..], CultureInfo.InvariantCulture);
    }

    public static int Run(string[] args)
    {
        ApplyLevel(args);
        var runs = 5;
        foreach (var a in args)
            if (a.StartsWith("--runs=", StringComparison.Ordinal)) runs = Math.Max(1, int.Parse(a["--runs=".Length..], CultureInfo.InvariantCulture));

        var opj = ResolveOpjDecompress(out var opjWhy);
        Console.WriteLine($"JPEG 2000 decode, median of {runs} warm runs; {Environment.OSVersion.VersionString}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} logical processors");
        Console.WriteLine($"InverseWavelet level: {(InverseWavelet.LevelOverride is { } lv ? lv.ToString() : "default")}");
        Console.WriteLine($"OpenJPEG: {(opj is null ? "n/a (" + opjWhy + ")" : opj)}");
        Console.WriteLine();
        Console.WriteLine($"{"image",-6} {"reduce",6} {"size",11} {"ours ms",9} {"alloc MB",9} {"LOH MB",8} {"opj ms",9}  opj basis");

        using var loh = new LohListener();
        foreach (var (name, _) in Images)
        {
            var path = PathOf(name);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"{path} not found");
                return 1;
            }
            var data = File.ReadAllBytes(path);
            for (var reduce = 0; reduce <= 2; reduce++)
            {
                var image = Jpeg2000Decoder.Decode(data, reduce); // warm-up (JIT, tiering, pools)
                var times = new List<double>();
                var allocs = new List<long>();
                var lohs = new List<long>();
                loh.Take();
                for (var r = 0; r < runs; r++)
                {
                    var before = GC.GetTotalAllocatedBytes(true);
                    var sw = Stopwatch.StartNew();
                    Jpeg2000Decoder.Decode(data, reduce);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    allocs.Add(GC.GetTotalAllocatedBytes(true) - before);
                    lohs.Add(loh.Take());
                }

                string opjMs = "n/a", basis = opjWhy;
                if (opj is not null) (opjMs, basis) = RunOpj(opj, path, reduce, runs);
                Console.WriteLine($"{name,-6} {reduce,6} {image.Width + "x" + image.Height,11} {Median(times),9:F1} {Median(allocs) / 1048576.0,9:F1} {Median(lohs) / 1048576.0,8:F1} {opjMs,9}  {basis}");
                PrintBreakdown(data, reduce, runs, image);
            }
        }
        return 0;
    }

    /// <summary>
    /// The per-stage breakdown (Jpeg2000DecodeStats): each stage's median over <paramref name="runs"/> runs, and the
    /// sizes of the big arrays. Also checks the instrumented decode equals the plain one, sample for sample.
    /// </summary>
    private static void PrintBreakdown(byte[] data, int reduce, int runs, Jpeg2000Image plain)
    {
        var all = new List<Jpeg2000DecodeStats>();
        for (var r = 0; r < runs; r++)
        {
            var s = new Jpeg2000DecodeStats();
            var img = Jpeg2000Decoder.DecodeWithStats(data, reduce, s);
            if (r == 0 && !img.Samples.AsSpan().SequenceEqual(plain.Samples))
                Console.WriteLine("       !! DecodeWithStats output differs from Decode");
            all.Add(s);
        }

        double M(Func<Jpeg2000DecodeStats, double> f) => Median(all.Select(f).ToList());
        var total = M(s => s.TotalMs);
        var stages = new (string Name, double Ms)[]
        {
            ("header", M(s => s.HeaderMs)), ("setup+alloc", M(s => s.SetupMs)), ("tier-2", M(s => s.Tier2Ms)),
            ("tier-1 passes", M(s => s.Tier1PassesMs)), ("write-out/dequant", M(s => s.WriteOutMs)),
            ("inverse DWT", M(s => s.WaveletMs)), ("ICT/RCT", M(s => s.ComponentTransformMs)), ("convert", M(s => s.ConvertMs)),
        };
        Console.WriteLine("       " + string.Join("  ", stages.Select(s => $"{s.Name} {s.Ms:F1} ms ({100 * s.Ms / total:F0}%)")) + $"  | total {total:F1} ms");
        var f = all[0];
        const double mb = 1048576.0;
        Console.WriteLine($"       blocks {f.Blocks}; band arrays {f.BandArrayBytes / mb:F1} MB (0 when the bands are windows into the planes); DWT result planes {f.WaveletBufferBytes / mb:F1} MB (+ ~25% ping-pong each below Level 7); output {f.OutputBytes / mb:F1} MB; largest array {f.LargestArrayBytes / mb:F1} MB; arrays >= 85 KB: {f.LohArrays}");
    }

    private static double Median(List<double> v) { var s = v.Order().ToList(); return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2; }
    private static double Median(List<long> v) => Median(v.Select(x => (double)x).ToList());

    /// <summary>
    /// Large-object-heap bytes, counted from the runtime's GC AllocationTick events (kind 1 = large) through an
    /// in-process EventListener. Limits: the events are delivered on another thread, so <see cref="Take"/> waits
    /// 100 ms for the queue to drain (a late event lands in the next run's count); if the runtime batches ticks the
    /// figure is a sample, not an exact sum. Pooled arrays count once, at first allocation, so a warm run reads
    /// near zero for them.
    /// </summary>
    private sealed class LohListener : EventListener
    {
        private long _bytes;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC keyword
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName is null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload is null || e.PayloadNames is null) return;
            long kind = -1, amount = 0, amount64 = 0;
            for (var i = 0; i < e.PayloadNames.Count; i++)
            {
                switch (e.PayloadNames[i])
                {
                    case "AllocationKind": kind = Convert.ToInt64(e.Payload[i], CultureInfo.InvariantCulture); break;
                    case "AllocationAmount": amount = Convert.ToInt64(e.Payload[i], CultureInfo.InvariantCulture); break;
                    case "AllocationAmount64": amount64 = Convert.ToInt64(e.Payload[i], CultureInfo.InvariantCulture); break;
                }
            }
            if (kind == 1) Interlocked.Add(ref _bytes, amount64 != 0 ? amount64 : amount);
        }

        /// <summary>Returns the bytes counted since the last call.</summary>
        public long Take()
        {
            Thread.Sleep(100);
            return Interlocked.Exchange(ref _bytes, 0);
        }
    }

    // ---- OpenJPEG -------------------------------------------------------------------------------------------

    private static string? ResolveOpjDecompress(out string why)
    {
        why = "opj_decompress not found; run tests/SharpAstro.Codecs.Tests/Oracle/jpeg2000/fetch.sh";
        var names = new[] { "opj_decompress", "opj_decompress.exe" };
        var prefixes = new List<string>();
        var home = Environment.GetEnvironmentVariable("OPJ_HOME");
        if (!string.IsNullOrWhiteSpace(home)) prefixes.Add(home);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            prefixes.Add(Path.Combine(dir.FullName, "tests", "SharpAstro.Codecs.Tests", "Oracle", "jpeg2000", "dist"));
        foreach (var p in prefixes)
            foreach (var n in names)
            {
                var c = Path.Combine(p, "bin", n);
                if (File.Exists(c)) return c;
            }
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
            {
                var c = Path.Combine(d, n);
                if (File.Exists(c)) return c;
            }
        return null;
    }

    [GeneratedRegex(@"decode time:\s*(\d+)\s*ms", RegexOptions.IgnoreCase)]
    private static partial Regex DecodeTime();

    /// <summary>Median of the decode time opj_decompress prints; else wall time, labelled as including process start and the PPM write.</summary>
    private static (string Ms, string Basis) RunOpj(string exe, string input, int reduce, int runs)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "sharpastro-opj-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(scratch);
        try
        {
            var inJp2 = Path.Combine(scratch, "in.jp2");
            File.Copy(input, inJp2);
            var output = Path.Combine(scratch, "out.ppm");
            var printed = new List<double>();
            var wall = new List<double>();
            for (var r = 0; r < runs + 1; r++) // first run is a warm-up (file cache)
            {
                var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
                foreach (var a in new[] { "-i", inJp2, "-o", output, "-r", reduce.ToString(CultureInfo.InvariantCulture) }) info.ArgumentList.Add(a);
                var lib = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(exe)!)!, "lib");
                if (Directory.Exists(lib)) info.Environment["LD_LIBRARY_PATH"] = lib;
                var sw = Stopwatch.StartNew();
                using var p = Process.Start(info)!;
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(120_000)) { try { p.Kill(true); } catch { } return ("n/a", "opj_decompress timed out"); }
                var elapsed = sw.Elapsed.TotalMilliseconds;
                if (p.ExitCode != 0) return ("n/a", $"opj_decompress exit {p.ExitCode}");
                if (r == 0) continue;
                wall.Add(elapsed);
                var m = DecodeTime().Match(so.Result + se.Result);
                if (m.Success) printed.Add(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            }
            if (printed.Count == runs) return (Median(printed).ToString("F1", CultureInfo.InvariantCulture), "opj printed 'decode time' (whole ms)");
            return (Median(wall).ToString("F1", CultureInfo.InvariantCulture), "wall time incl. process start and PPM write");
        }
        catch (Exception ex) { return ("n/a", ex.GetType().Name + ": " + ex.Message); }
        finally { try { Directory.Delete(scratch, true); } catch { } }
    }
}
