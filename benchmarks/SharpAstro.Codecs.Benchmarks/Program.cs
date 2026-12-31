using BenchmarkDotNet.Running;

namespace SharpAstro.Codecs.Benchmarks;

internal static class Program
{
    // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --filter '*'
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--profile-webp-lossy")
        {
            WebpProfileRunner.RunLossyOpaque();
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --webp-encode-report
        // (optional: --efforts=0,3,6,9  --only=name  --no-corpus  --no-1080p)
        if (args.Length > 0 && args[0] == "--webp-encode-report")
        {
            Environment.Exit(WebpEncodeReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg-scan-report
        if (args.Length > 0 && args[0] == "--jpeg-scan-report")
        {
            JpegScanReport.Run();
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg-rows-report --make=a.jpg
        // then --jpeg-rows-report --file=a.jpg --all (see JpegRowsReport)
        if (args.Length > 0 && args[0] == "--jpeg-rows-report")
        {
            Environment.Exit(JpegRowsReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-rows-report --file=a.jp2 --all
        // (see Jpeg2000RowsReport)
        if (args.Length > 0 && args[0] == "--jpeg2000-rows-report")
        {
            Environment.Exit(Jpeg2000RowsReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --heif-report [--runs=N]
        if (args.Length > 0 && args[0] == "--heif-report")
        {
            Environment.Exit(HeifDecodeReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-report [--runs=N]
        if (args.Length > 0 && args[0] == "--jpeg2000-report")
        {
            Environment.Exit(Jpeg2000DecodeReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-alloc-report
        if (args.Length > 0 && args[0] == "--jpeg2000-alloc-report")
        {
            Environment.Exit(Jpeg2000AllocReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jbig2-report
        // (optional: --runs=N  --large=<dir>  --once=<file>)
        if (args.Length > 0 && args[0] == "--jbig2-report")
        {
            Environment.Exit(Jbig2DecodeReport.Run(args));
            return;
        }

        // --profile-jpeg2000 <reduce> [seconds]: single-thread decode loop of the IA scan, for a CPU sampler (dotnet-trace).
        if (args.Length > 1 && args[0] == "--profile-jpeg2000")
        {
            var data = File.ReadAllBytes(Jpeg2000DecodeReport.PathOf("full"));
            var reduce = int.Parse(args[1]);
            var seconds = args.Length > 2 ? int.Parse(args[2]) : 10;
            var end = DateTime.UtcNow.AddSeconds(seconds);
            var n = 0;
            while (DateTime.UtcNow < end) { SharpAstro.Jpeg2000.Jpeg2000Decoder.Decode(data, reduce); n++; }
            Console.WriteLine($"{n} decodes at reduce {reduce}");
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-png-report --write=a.png --out=a.tif
        // (also --make=a.png --size=19200x14400 and --verify=a.tif; see TiffPngPageReport)
        if (args.Length > 0 && args[0] == "--tiff-png-report")
        {
            Environment.Exit(TiffPngPageReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --tiff-write-report --page=drawing --size=19200x4096 --rows-per-strip=64 --out=a.tif
        if (args.Length > 0 && args[0] == "--tiff-write-report")
        {
            Environment.Exit(TiffWriteReport.Run(args));
            return;
        }

        // dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --raster-report
        if (args.Length > 0 && args[0] == "--raster-report")
        {
            Environment.Exit(RasterReport.Run());
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
