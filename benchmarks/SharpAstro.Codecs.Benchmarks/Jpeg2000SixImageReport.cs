using System.Diagnostics;
using SharpAstro.Jpeg2000;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jpeg2000-alloc-report --six[=none|256|unlimited] [--level=N]</c>: the 4.2 long form on the Internet Archive scan's six
/// images (819x1359, 2455x4076, 768x1286, 2303x3857, 821x1348, 2461x4042): all six decoded to RGBA with
/// <c>DecodeRgba8</c>, 30 rounds at reduce 0 over about 300 MB of small live objects. Per configuration it prints allocated MB per
/// round, gen-2 collections over the 30, CPU ms per round, the scratch's RetainedBytes after the rounds and the process's peak
/// working set. With no value all three configurations run in this process, so the peak is then the largest of them; name one to
/// get that run's own peak. Never fails on numbers.
/// </summary>
internal static class Jpeg2000SixImageReport
{
    private static readonly string[] Files =
    [
        "ia-819x1359.jp2", "ia-large.jp2", "ia-768x1286.jp2", "ia-2303x3857.jp2", "ia-821x1348.jp2", "ia-2461x4042.jp2",
    ];

    private static readonly (string Name, long? Limit)[] Configs =
    [
        ("none", null), ("256", 256L << 20), ("unlimited", long.MaxValue),
    ];

    public static int Run(string[] args)
    {
        var only = args.FirstOrDefault(a => a.StartsWith("--six=", StringComparison.Ordinal))?["--six=".Length..];
        var images = new List<(string Name, byte[] Data)>();
        foreach (var f in Files)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "jpeg2000", f);
            if (!File.Exists(path)) { Console.Error.WriteLine($"{path} not found"); return 1; }
            var data = File.ReadAllBytes(path);
            var info = Jpeg2000Decoder.ReadInfo(data);
            Console.WriteLine($"{f}: {info.Width}x{info.Height}, {info.Components} components, {info.BitDepth} bit");
            images.Add((f, data));
        }
        Console.WriteLine($"six-image long form, level {(InverseWavelet.LevelOverride is { } l ? l.ToString() : "default")}; {Environment.OSVersion.VersionString}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} logical processors. Machine load is not measured here; note it from outside.");

        var live = new byte[3_000_000][];
        for (var i = 0; i < live.Length; i++) live[i] = new byte[72];
        GC.Collect();
        Console.WriteLine($"live heap {GC.GetTotalMemory(true) / 1048576.0:F0} MB");
        Console.WriteLine($"{"scratch",-10} {"alloc MB/round",15} {"gen2/30",8} {"cpu ms/round",13} {"retained MB",12} {"peak WS MB",11}");
        foreach (var (name, limit) in Configs)
        {
            if (only is not null && only != name) continue;
            const int rounds = 30;
            var scratch = limit is { } lim ? new Jpeg2000Scratch(lim) : null;
            foreach (var (_, d) in images) GC.KeepAlive(Jpeg2000Decoder.DecodeRgba8(d, 0, scratch)); // warm-up
            GC.Collect();
            var gen2 = GC.CollectionCount(2);
            var before = GC.GetTotalAllocatedBytes(true);
            var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
            for (var i = 0; i < rounds; i++)
                foreach (var (_, d) in images) GC.KeepAlive(Jpeg2000Decoder.DecodeRgba8(d, 0, scratch));
            var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / rounds;
            var perRound = (GC.GetTotalAllocatedBytes(true) - before) / (double)rounds;
            var g2 = GC.CollectionCount(2) - gen2;
            var retained = scratch?.RetainedBytes ?? 0;
            var peak = Process.GetCurrentProcess().PeakWorkingSet64;
            Console.WriteLine($"{name,-10} {perRound / 1048576.0,15:F1} {g2,8} {cpu,13:F0} {retained / 1048576.0,12:F1} {peak / 1048576.0,11:F0}");
            scratch?.Release();
        }
        GC.KeepAlive(live);
        return 0;
    }
}
