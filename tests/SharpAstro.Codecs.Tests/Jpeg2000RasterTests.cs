using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The facade's raster, built straight from the wavelet's planes (<c>Jpeg2000ImageDecoder.ToRaster</c>), against the
/// conversion of <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>'s interleaved samples it replaces
/// (<c>ToRasterFromSamples</c>, kept unchanged as the reference): every fixture at three reductions, the pixel pass on
/// planes built at every depth, and the allocation it saves.
/// </summary>
public sealed class Jpeg2000RasterTests
{
    private static readonly string[] Folders = ["jpeg2000", "jpeg2000-lossy", "jpeg2000-raw"];

    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var folder in Folders)
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder)))
            {
                if (Path.GetExtension(path) is ".j2k" or ".jp2" or ".jpx") data.Add(Path.Combine(folder, Path.GetFileName(path)));
            }
        }

        return data;
    }

    private static byte[] Read(string fixture) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));

    private static void ShouldBeSame(RasterImage? actual, RasterImage? expected, string what)
    {
        if (expected is null)
        {
            actual.ShouldBeNull(what);
            return;
        }

        actual.ShouldNotBeNull(what);
        (actual.Width, actual.Height, actual.Channels, actual.SampleFormat).ShouldBe(
            (expected.Width, expected.Height, expected.Channels, expected.SampleFormat), what);
        actual.Pixels.ToArray().ShouldBe(expected.Pixels.ToArray(), what);
        actual.IccProfile.ToArray().ShouldBe(expected.IccProfile.ToArray(), what);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryFixture_DirectRaster_IsTheRasterOfItsSamples(string fixture)
    {
        var data = Read(fixture);
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var expected = Jpeg2000ImageDecoder.ToRasterFromSamples(Jpeg2000Decoder.Decode(data, reduce));
            ShouldBeSame(Jpeg2000ImageDecoder.ToRaster(data, reduce), expected, $"{fixture} at reduce {reduce}");

            if (reduce != 0) continue;
            if (expected is null)
            {
                Jpeg2000ImageDecoder.TryDecode(data, out _).ShouldBeFalse(fixture);
                continue;
            }

            Jpeg2000ImageDecoder.TryDecode(data, out var facade).ShouldBeTrue(fixture);
            ShouldBeSame(facade as RasterImage, expected, $"{fixture} through TryDecode");
        }
    }

    public static TheoryData<int, int, bool, bool> PassCases()
    {
        var data = new TheoryData<int, int, bool, bool>();
        for (var depth = 1; depth <= 16; depth++)
        {
            foreach (var components in new[] { 1, 3 })
            {
                data.Add(depth, components, false, false);
                data.Add(depth, components, true, false);
                if (components == 3) data.Add(depth, components, true, true);
            }
        }

        return data;
    }

    private static readonly int[] Lengths = [1, 3, 7, 8, 9, 15, 16, 17, 31, 33, 64, 1000];

    [Theory]
    [MemberData(nameof(PassCases))]
    public void ThePixelPass_IsTheScaledLevelShift_OnBuiltPlanes(int depth, int components, bool floats, bool ict)
    {
        foreach (var length in Lengths)
        {
            var random = new Random(length * 31 + depth);
            var shift = 1 << (depth - 1);
            var bounds = new Rect(0, 0, length, 1);
            var integers = new int[components][];
            var reals = new float[components][];
            for (var c = 0; c < components; c++)
            {
                // Longer than the image, as a scratch's plane can be: what follows it is not read.
                if (floats) reals[c] = FloatSamples(random, length + 5, shift);
                else integers[c] = IntSamples(random, length + 5, shift);
            }

            Jpeg2000Image reference;
            if (ict)
            {
                var copy = reals.Select(r => (float[])r.Clone()).ToArray();
                ComponentTransform.InverseIct(copy[0], copy[1], copy[2], length);
                reference = Jpeg2000Decoder.LevelShift(new int[components][], copy, bounds, depth);
            }
            else
            {
                reference = Jpeg2000Decoder.LevelShift(integers, reals, bounds, depth);
            }

            var expected = Jpeg2000ImageDecoder.ToRasterFromSamples(reference);
            expected.ShouldNotBeNull();
            var actual = Jpeg2000Decoder.RasterPixels(
                new Jpeg2000Decoder.Planes(integers, reals, bounds, depth, ict));
            actual.ShouldBe(expected.Pixels.ToArray(), $"depth {depth}, {components} components, floats {floats}, ict {ict}, length {length}");
        }
    }

    [Fact]
    public void OnTheIaCrop_TheDirectRaster_AllocatesTwoBytesASampleLess()
    {
        var data = Read("jpeg2000-lossy/ia-addresssettingfo01miss-p1-crop512.jp2");
        Jpeg2000ImageDecoder.ToRasterFromSamples(Jpeg2000Decoder.Decode(data));
        Jpeg2000ImageDecoder.ToRaster(data, 0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = Jpeg2000Decoder.Decode(data);
        var expected = Jpeg2000ImageDecoder.ToRasterFromSamples(image);
        var twoStep = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        var direct = Jpeg2000ImageDecoder.ToRaster(data, 0);
        var oneStep = GC.GetAllocatedBytesForCurrentThread() - before;

        expected.ShouldNotBeNull();
        ShouldBeSame(direct, expected, "ia crop");
        (twoStep - oneStep).ShouldBeGreaterThanOrEqualTo(2L * image.Samples.Length - 4096);
    }

    private static float[] FloatSamples(Random random, int length, int shift) =>
        Enumerable.Range(0, length).Select(i => (i % 6) switch
        {
            0 => random.Next(-shift - 10, shift + 10) + 0.5f,
            1 => (float)(random.NextDouble() * 4 * shift - 2 * shift),
            2 => random.Next(-shift - 1, shift + 1),
            3 => i % 2 == 0 ? 1e9f : -1e9f,
            4 => i % 4 == 0 ? shift - 0.5f : -shift - 0.5f,
            _ => (float)(random.NextDouble() * 2 - 1),
        }).ToArray();

    private static int[] IntSamples(Random random, int length, int shift) =>
        Enumerable.Range(0, length).Select(i => (i % 7) switch
        {
            0 => int.MinValue / 2,
            1 => int.MaxValue / 2,
            2 => -shift,
            3 => shift - 1,
            4 => shift,
            _ => random.Next(-2 * shift, 2 * shift),
        }).ToArray();
}
