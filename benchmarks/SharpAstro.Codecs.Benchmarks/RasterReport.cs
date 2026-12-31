using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using SharpAstro.Jpeg;
using SharpAstro.Raster;

namespace SharpAstro.Codecs.Benchmarks;

/// <summary>
/// <c>--raster-report</c>: what marks cost that are drawn through a <see cref="CoverageMask"/>, and a photo decoded at a
/// reduced size. For each part the time of its quickest run, and a number that stands for its pixels, so that two
/// versions of the library can be seen to draw the same.
/// <code>
/// dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --raster-report
/// </code>
/// That is a build, compiled for the processor at hand while it runs. A program published ahead of time for any x64
/// processor is another matter, because there every number that is rounded is a function call. To time one, publish a
/// program with this file compiled into it that calls <see cref="Run"/>: <c>PublishAot</c>, and for processors with
/// SSE4.2 <c>-p:IlcInstructionSet=x86-64-v2</c>.
/// </summary>
internal static class RasterReport
{
    private const int Width = 1200, Height = 900;

    public static int Run()
    {
        Console.WriteLine($"SSE4.1 {Sse41.IsSupported}, AVX2 {Avx2.IsSupported}, FMA {Fma.IsSupported}, "
            + (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is null ? "published ahead of time" : "a build"));

        var fill = new PolygonRasterizer();
        var random = new Random(5);
        var dark = new RGBAColor32(20, 30, 60, 255);
        var large = Box(10.3f, 10.2f, 1190.6f, 200.7f);
        foreach (byte alpha in (byte[])[255, 128])
        {
            Draw(alpha == 255 ? "a large fill, opaque" : "a large fill, half clear", (image, mask) =>
            {
                fill.FillInto(mask, large, default, false);
                mask.FlushTo(image, new RGBAColor32(200, 30, 60, alpha));
            });
        }

        var small = Enumerable.Range(0, 400).Select(_ =>
        {
            var (x, y) = (random.NextSingle() * 1100, random.NextSingle() * 800);
            return Box(x, y, x + 2 + random.NextSingle() * 20, y + 2 + random.NextSingle() * 12);
        }).ToArray();
        Draw("400 small boxes", (image, mask) => FillEach(small, image, mask));

        var round = Enumerable.Range(0, 400).Select(_ =>
        {
            var (x, y) = (random.NextSingle() * 1100, random.NextSingle() * 800);
            return Enumerable.Range(0, 24).SelectMany(k => new[] { x + 5 * MathF.Cos(k * MathF.PI / 12), y + 6 * MathF.Sin(k * MathF.PI / 12) }).ToArray();
        }).ToArray();
        Draw("400 round shapes of 10 px", (image, mask) => FillEach(round, image, mask));

        var frames = Enumerable.Range(0, 20).Select(i =>
        {
            float x0 = 20 + i, y0 = 15 + i, x1 = 1170 - i, y1 = 880 - i;
            return (float[])[.. Box(x0, y0, x1, y0 + 1.3f), .. Box(x0, y1, x1, y1 + 1.3f), .. Box(x0, y0, x0 + 1.3f, y1), .. Box(x1, y0, x1 + 1.3f, y1)];
        }).ToArray();
        Draw("20 outlines of a large box", (image, mask) =>
        {
            foreach (var frame in frames)
            {
                fill.FillInto(mask, frame, [0, 4, 8, 12], false);
                mask.FlushTo(image, dark);
            }
        });

        Draw("400 level lines, pixel by pixel", (image, mask) =>
        {
            for (var i = 0; i < 400; i++)
            {
                for (var x = 100; x < 400; x++)
                {
                    mask.MaxPixel(x, 2 * i + 10, 0.7f);
                    mask.MaxPixel(x, 2 * i + 11, 0.3f);
                }
                mask.FlushTo(image, dark);
            }
        });

        var photo = Photo(2048, 1536);
        foreach (var scale in (JpegScale[])[JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth])
        {
            Quickest($"a photo at 1/{(int)scale}", () => JpegDecoder.Decode(photo, scale), () => Of(JpegDecoder.Decode(photo, scale).Pixels));
        }
        return 0;

        void FillEach(float[][] shapes, RgbaImage image, CoverageMask mask)
        {
            foreach (var shape in shapes)
            {
                fill.FillInto(mask, shape, default, false);
                mask.FlushTo(image, dark);
            }
        }
    }

    private static float[] Box(float x0, float y0, float x1, float y1) => [x0, y0, x1, y0, x1, y1, x0, y1];

    private static void Draw(string name, Action<RgbaImage, CoverageMask> draw)
    {
        var image = new RgbaImage(Width, Height);
        var mask = new CoverageMask(Width, Height);
        Quickest(name, () => draw(image, mask), () =>
        {
            image.Clear(new RGBAColor32(255, 255, 255, 255));
            draw(image, mask);
            return Of(image.Pixels);
        });
    }

    private static void Quickest(string name, Action run, Func<ulong> result)
    {
        // A build compiles what runs often a second time, so it is given the time for that first.
        for (var warm = Stopwatch.StartNew(); warm.ElapsedMilliseconds < 500;) run();
        var least = double.MaxValue;
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1000;)
        {
            var start = Stopwatch.GetTimestamp();
            run();
            least = Math.Min(least, Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }
        Console.WriteLine(FormattableString.Invariant($"{name,-34} {least,10:0.0} us  {result():x16}"));
    }

    private static byte[] Photo(int width, int height)
    {
        var random = new Random(3);
        var pixels = new byte[width * height * 3];
        for (int y = 0, i = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[i++] = (byte)(118 + 90 * MathF.Sin(x / 37f + y / 91f) + random.Next(20));
                pixels[i++] = (byte)(118 + 80 * MathF.Cos(x / 61f - y / 29f) + random.Next(20));
                pixels[i++] = (byte)(118 + 70 * MathF.Sin((x + y) / 83f) + random.Next(20));
            }
        }
        return JpegEncoder.Encode(pixels, width, height, 3, new JpegEncodeOptions { Quality = 90, Subsampling = JpegSubsampling.Chroma420 });
    }

    private static ulong Of(byte[] bytes)
    {
        var hash = 0UL;
        foreach (var value in MemoryMarshal.Cast<byte, ulong>(bytes)) hash = BitOperations.RotateLeft(hash ^ value, 27) * 0x9E3779B97F4A7C15UL;
        return hash;
    }
}
