using System.Diagnostics;
using System.Globalization;
using ImageMagick;
using SharpAstro.Codecs;
using SharpAstro.Jpeg2000;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--jpeg2000-alloc-report</c>: bytes allocated per decode by the old route and the new one for each of the three
/// direct paths (a mask: <c>Decode</c> plus a byte loop vs <c>DecodeGray8</c>; four components: <c>Decode</c> plus
/// <c>To8Bit</c> vs <c>DecodeCmyk8</c>; the facade: <c>ToRasterFromSamples(Decode(..))</c> vs <c>TryDecode</c>), each with
/// and without a <see cref="Jpeg2000Scratch"/>, at reduce 0 and 1, on scan-size inputs; then the 4.1 long form: 30 rounds
/// in one process over about 300 MB of small live objects, allocated bytes per round and gen-2 collections.
/// Allocation and collection counts do not move with load; times are printed but not to be relied on.
/// Never fails on numbers; exits 1 only when an input cannot be made.
/// </summary>
internal static class Jpeg2000AllocReport
{
    private sealed record Input(string Name, byte[] Data, int ExpectComponents, int ExpectDepth);

    private sealed record Route(string Name, bool UsesScratch, Func<byte[], int, Jpeg2000Scratch?, object?> Run);

    public static int Run(string[] args)
    {
        Jpeg2000DecodeReport.ApplyLevel(args);
        if (args.Any(a => a == "--six" || a.StartsWith("--six=", StringComparison.Ordinal))) return Jpeg2000SixImageReport.Run(args);
        var scanPath = Jpeg2000DecodeReport.PathOf("full");
        if (!File.Exists(scanPath)) { Console.Error.WriteLine($"{scanPath} not found"); return 1; }
        var scan = File.ReadAllBytes(scanPath);
        var rgb = Jpeg2000Decoder.Decode(scan, 0);
        Console.WriteLine($"JPEG 2000 allocation report; {Environment.OSVersion.VersionString}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} logical processors");
        Console.WriteLine($"Source: IA scan {rgb.Width}x{rgb.Height}, {rgb.Components} components, {rgb.BitDepth} bit. Machine load is not measured here; note it from outside.");
        Console.WriteLine();

        var inputs = new List<(Input Input, Route Old, Route New)>();

        // The facade: the IA scan itself (8-bit RGB 9/7).
        inputs.Add((new Input("facade (IA scan RGB8)", scan, 3, 8),
            new Route("ToRasterFromSamples(Decode)", true, (d, r, s) => Jpeg2000ImageDecoder.ToRasterFromSamples(Jpeg2000Decoder.Decode(d, r, s))),
            new Route("TryDecode/ToRaster", false, (d, r, _) => r == 0 ? FacadeTryDecode(d) : Jpeg2000ImageDecoder.ToRaster(d, r))));

        byte[] rgb8 = new byte[(long)rgb.Width * rgb.Height * 3];
        for (var i = 0; i < rgb8.Length; i++) rgb8[i] = (byte)rgb.Samples[i];

        var made = new List<Input>();
        string how;
        var gray = MakeGray(rgb8, rgb.Width, rgb.Height);
        made.Add(new Input("mask (gray8)", gray, 1, 8));
        var cmyk = MakeCmyk(rgb8, rgb.Width, rgb.Height, out how);
        Console.WriteLine($"Four-component input made {how}.");
        made.Add(new Input("four components (cmyk8)", cmyk, 4, 8));
        var deep = MakeRgb16(rgb8, rgb.Width, rgb.Height);
        made.Add(new Input("facade (RGB16)", deep, 3, 16));

        foreach (var m in made)
        {
            var info = Jpeg2000Decoder.ReadInfo(m.Data);
            var ok = info.Components == m.ExpectComponents && info.BitDepth == m.ExpectDepth;
            Console.WriteLine($"Input {m.Name}: {info.Width}x{info.Height}, {info.Components} components, {info.BitDepth} bit, {m.Data.Length / 1024} KB{(ok ? "" : "  !! NOT the expected " + m.ExpectComponents + " x " + m.ExpectDepth)}");
            if (!ok) return 1;
        }
        Console.WriteLine();

        inputs.Add((made[0],
            new Route("Decode + byte loop", true, (d, r, s) => { var img = Jpeg2000Decoder.Decode(d, r, s); var b = new byte[img.Samples.Length]; for (var i = 0; i < b.Length; i++) b[i] = (byte)img.Samples[i]; return b; }),
            new Route("DecodeGray8", true, (d, r, s) => Jpeg2000Decoder.DecodeGray8(d, r, s))));
        inputs.Add((made[1],
            new Route("Decode + To8Bit", true, (d, r, s) => Jpeg2000Decoder.Decode(d, r, s).To8Bit()),
            new Route("DecodeCmyk8", true, (d, r, s) => Jpeg2000Decoder.DecodeCmyk8(d, r, s))));
        inputs.Add((made[2],
            new Route("ToRasterFromSamples(Decode)", true, (d, r, s) => Jpeg2000ImageDecoder.ToRasterFromSamples(Jpeg2000Decoder.Decode(d, r, s))),
            new Route("TryDecode/ToRaster", false, (d, r, _) => r == 0 ? FacadeTryDecode(d) : Jpeg2000ImageDecoder.ToRaster(d, r))));

        Console.WriteLine("Bytes allocated per decode (one decode after a warm-up; with a scratch, after the scratch was filled by the warm-up)");
        Console.WriteLine($"{"input",-26} {"reduce",6} {"route",-30} {"scratch",8} {"alloc MB",9} {"bytes/px",9} {"ms",8}");
        foreach (var (input, old, @new) in inputs)
        {
            var info = Jpeg2000Decoder.ReadInfo(input.Data);
            for (var reduce = 0; reduce <= 1; reduce++)
            {
                var (w, h) = info.SizeAt(reduce);
                foreach (var route in new[] { old, @new })
                    foreach (var scratch in route.UsesScratch ? new[] { false, true } : new[] { false })
                        Measure(input, route, reduce, scratch, (long)w * h);
            }
        }
        Console.WriteLine("(The facade's new route, TryDecode, takes no scratch: it has no scratch overload; its row is the one without.)");
        Console.WriteLine();

        // The 4.1 long form: 30 rounds over ~300 MB of small live objects.
        Console.WriteLine("30 rounds, reduce 0, over about 300 MB of small live objects (allocated per round; gen-2 collections over the 30)");
        var live = new byte[3_000_000][];
        for (var i = 0; i < live.Length; i++) live[i] = new byte[72];
        GC.Collect();
        Console.WriteLine($"live heap {GC.GetTotalMemory(true) / 1048576.0:F0} MB");
        Console.WriteLine($"{"input",-26} {"route",-30} {"scratch",8} {"alloc MB/round",15} {"gen2",5} {"ms/round",9}");
        foreach (var (input, old, @new) in inputs)
            foreach (var route in new[] { old, @new })
                foreach (var scratch in route.UsesScratch ? new[] { false, true } : new[] { false })
                    Rounds(input, route, scratch);
        GC.KeepAlive(live);
        return 0;
    }

    private static object? FacadeTryDecode(byte[] d) => Jpeg2000ImageDecoder.TryDecode(d, out var image) ? image : null;

    private static void Measure(Input input, Route route, int reduce, bool withScratch, long pixels)
    {
        var scratch = withScratch ? new Jpeg2000Scratch(1L << 30) : null;
        GC.KeepAlive(route.Run(input.Data, reduce, scratch)); // warm-up (JIT, pools, the scratch's arrays)
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var result = route.Run(input.Data, reduce, scratch);
        var ms = sw.Elapsed.TotalMilliseconds;
        var bytes = GC.GetTotalAllocatedBytes(true) - before;
        GC.KeepAlive(result);
        Console.WriteLine($"{input.Name,-26} {reduce,6} {route.Name,-30} {(withScratch ? "yes" : "no"),8} {bytes / 1048576.0,9:F1} {(double)bytes / pixels,9:F1} {ms,8:F1}");
        scratch?.Release();
    }

    private static void Rounds(Input input, Route route, bool withScratch)
    {
        const int rounds = 30;
        var scratch = withScratch ? new Jpeg2000Scratch(256L << 20) : null;
        GC.KeepAlive(route.Run(input.Data, 0, scratch));
        GC.Collect();
        var gen2 = GC.CollectionCount(2);
        var before = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < rounds; i++) GC.KeepAlive(route.Run(input.Data, 0, scratch));
        var ms = sw.Elapsed.TotalMilliseconds / rounds;
        var perRound = (GC.GetTotalAllocatedBytes(true) - before) / (double)rounds;
        Console.WriteLine($"{input.Name,-26} {route.Name,-30} {(withScratch ? "yes (256 MB)" : "no"),8} {perRound / 1048576.0,15:F1} {GC.CollectionCount(2) - gen2,5} {ms,9:F1}");
        scratch?.Release();
    }

    // ---- inputs, made in-process from the IA scan's samples ----------------------------------------------------

    private static byte[] MakeGray(byte[] rgb8, int w, int h)
    {
        var settings = new MagickReadSettings { Width = (uint)w, Height = (uint)h, Format = MagickFormat.Rgb, Depth = 8 };
        using var img = new MagickImage(rgb8, settings);
        img.ColorType = ColorType.Grayscale;
        img.Format = MagickFormat.Jp2;
        return img.ToByteArray();
    }

    private static byte[] MakeRgb16(byte[] rgb8, int w, int h)
    {
        var settings = new MagickReadSettings { Width = (uint)w, Height = (uint)h, Format = MagickFormat.Rgb, Depth = 8 };
        using var img = new MagickImage(rgb8, settings);
        img.Depth = 16;
        img.Format = MagickFormat.Jp2;
        return img.ToByteArray();
    }

    private static byte[] MakeCmyk(byte[] rgb8, int w, int h, out string how)
    {
        try
        {
            var settings = new MagickReadSettings { Width = (uint)w, Height = (uint)h, Format = MagickFormat.Rgb, Depth = 8 };
            using var img = new MagickImage(rgb8, settings);
            img.TransformColorSpace(ColorProfiles.CoatedFOGRA39, ColorTransformMode.Quantum);
            img.Format = MagickFormat.Jp2;
            var bytes = img.ToByteArray();
            if (Jpeg2000Decoder.ReadInfo(bytes).Components == 4) { how = "through Magick.NET (CMYK, 9/7)"; return bytes; }
        }
        catch (Exception e) when (e is MagickException or NotSupportedException or InvalidDataException) { }

        // Magick.NET would not write four components: opj_compress from raw CMYK, irreversible (-I).
        var dist = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tests", "SharpAstro.Codecs.Tests", "Oracle", "jpeg2000", "dist", "bin", "opj_compress.exe"));
        if (!File.Exists(dist)) throw new InvalidOperationException($"Magick.NET wrote no four-component JP2 and {dist} is missing (run Oracle/jpeg2000/fetch.sh).");
        var dir = Path.Combine(Path.GetTempPath(), "j2k-alloc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var raw = Path.Combine(dir, "in.raw");
            var pixels = (long)w * h;
            var data = new byte[pixels * 4];
            for (long i = 0; i < pixels; i++)
            {
                byte r = rgb8[i * 3], g = rgb8[i * 3 + 1], b = rgb8[i * 3 + 2];
                var k = (byte)(255 - Math.Max(r, Math.Max(g, b)));
                data[i * 4] = (byte)(255 - r - k); data[i * 4 + 1] = (byte)(255 - g - k); data[i * 4 + 2] = (byte)(255 - b - k); data[i * 4 + 3] = k;
            }
            File.WriteAllBytes(raw, data);
            var output = Path.Combine(dir, "out.j2k");
            var psi = new ProcessStartInfo(dist) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-i", raw, "-o", output, "-F", $"{w},{h},4,8,u", "-I", "-r", "20" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("opj_compress did not start");
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit();
            how = "with opj_compress -F ... -I (Magick.NET would not write four components)";
            return File.ReadAllBytes(output);
        }
        finally { Directory.Delete(dir, true); }
    }
}
