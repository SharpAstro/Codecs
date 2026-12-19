using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jpeg2000Decoder.DecodeRgba8"/> writes RGBA straight from the wavelet's planes. Held here against what
/// it replaces, <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>'s samples widened to RGBA, byte for
/// byte, on every fixture at three reductions; its pixel pass against the colour transform and level shift on planes
/// built to hit ties, rails and vector tails; and its allocations against Decode's.
/// </summary>
public sealed class Jpeg2000Rgba8Tests
{
    private static readonly string[] Folders = ["jpeg2000", "jpeg2000-lossy"];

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

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryFixture_IsItsSamplesWidened_OrNullWhenNotEightBitGrayOrRgb(string fixture)
    {
        var data = Read(fixture);
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var samples = Jpeg2000Decoder.Decode(data, reduce);
            var direct = Jpeg2000Decoder.DecodeRgba8(data, reduce);

            if (!TakesRgba8(samples))
            {
                direct.ShouldBeNull($"{fixture} at reduce {reduce} is {samples.BitDepth}-bit, {samples.Components} components");
                continue;
            }

            direct.ShouldNotBeNull($"{fixture} at reduce {reduce}");
            (direct.Width, direct.Height).ShouldBe((samples.Width, samples.Height));
            direct.Rgba.ShouldBe(Widened(samples), $"{fixture} at reduce {reduce}");
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void TheFacadesDecodeIntoADestination_IsWhatItWasBefore(string fixture)
    {
        var data = Read(fixture);
        if (!Jpeg2000ImageDecoder.TryDecode(data, out var image)) return;

        var before = new byte[image.Width * image.Height * 4];
        ((RasterImage)image).ExpandToRgba8(before);
        var now = new byte[before.Length];

        Jpeg2000ImageDecoder.TryDecodeIntoRgba8(data, now).ShouldBeTrue(fixture);
        now.ShouldBe(before, fixture);
        Jpeg2000ImageDecoder.TryDecodeIntoRgba8(data, new byte[before.Length - 1]).ShouldBeFalse(fixture);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ReusingArraysAcrossComponents_DecodesTheSameSamples(string fixture)
    {
        var data = Read(fixture);
        var reused = Jpeg2000Decoder.Decode(data);
        Jpeg2000Image fresh;
        InverseWavelet.LevelOverride = 5;
        try { fresh = Jpeg2000Decoder.Decode(data); }
        finally { InverseWavelet.LevelOverride = null; }

        reused.Samples.ShouldBe(fresh.Samples, fixture);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(3, false)]
    public void ThePixelPass_IsTheTransformAndLevelShift_OnFloatPlanes(int components, bool ict)
    {
        // Lengths around every vector width's multiples, so both the vector loop and the scalar tail are reached.
        foreach (var length in new[] { 1, 3, 7, 8, 9, 15, 16, 17, 31, 33, 64, 1000 })
        {
            var random = new Random(length * 31 + components);
            var reals = new float[components][];
            for (var c = 0; c < components; c++) reals[c] = Samples(random, length);

            var expectedPlanes = reals.Select(plane => (float[])plane.Clone()).ToArray();
            if (ict && components == 3) ComponentTransform.InverseIct(expectedPlanes[0], expectedPlanes[1], expectedPlanes[2]);
            var bounds = new Rect(0, 0, length, 1);
            var expected = Jpeg2000Decoder.LevelShift(new int[components][], expectedPlanes, bounds, 8);

            var actual = new byte[length * 4];
            Jpeg2000Decoder.WriteRgba8(
                new Jpeg2000Decoder.Planes(new int[components][], reals, bounds, 8, ict && components == 3), actual);

            actual.ShouldBe(Widened(expected), $"length {length}");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ThePixelPass_IsTheLevelShift_OnIntegerPlanes(int components)
    {
        foreach (var length in new[] { 1, 3, 7, 8, 9, 15, 16, 17, 31, 33, 64, 1000 })
        {
            var random = new Random(length * 17 + components);
            var integers = new int[components][];
            for (var c = 0; c < components; c++)
                integers[c] = Enumerable.Range(0, length).Select(_ => random.Next(-400, 400)).ToArray();

            var bounds = new Rect(0, 0, length, 1);
            var expected = Jpeg2000Decoder.LevelShift(integers, new float[components][], bounds, 8);
            var actual = new byte[length * 4];
            Jpeg2000Decoder.WriteRgba8(new Jpeg2000Decoder.Planes(integers, new float[components][], bounds, 8, false), actual);

            actual.ShouldBe(Widened(expected), $"length {length}");
        }
    }

    [Fact]
    public void TheDirectPath_AllocatesLessThanDecode_ByAtLeastTheSamplesItSkips()
    {
        // The real 9/7 RGB scan crop: three float planes and an ICT, the case this path is for.
        var data = Read(Path.Combine("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2"));
        Jpeg2000Decoder.Decode(data);
        Jpeg2000Decoder.DecodeRgba8(data, 0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var samples = Jpeg2000Decoder.Decode(data);
        var widened = Widened(samples);
        var twoStep = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        var direct = Jpeg2000Decoder.DecodeRgba8(data, 0);
        var oneStep = GC.GetAllocatedBytesForCurrentThread() - before;

        direct.ShouldNotBeNull();
        direct.Rgba.ShouldBe(widened);
        // 16 KB of slack: the records of the two paths (cut 7's per-component row temporaries among them) differ by a few KB.
        (twoStep - oneStep).ShouldBeGreaterThanOrEqualTo((long)samples.Samples.Length * sizeof(ushort) - 16384);
    }

    [Fact]
    public void AThreeComponentDecode_AllocatesItsBandArraysOnce()
    {
        var data = Read(Path.Combine("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2"));
        var image = Jpeg2000Decoder.Decode(data);
        image.Components.ShouldBe(3);
        var planeBytes = (long)image.Width * image.Height * sizeof(float);

        long Allocated(int level)
        {
            InverseWavelet.LevelOverride = level;
            try
            {
                Jpeg2000Decoder.Decode(data);
                var before = GC.GetAllocatedBytesForCurrentThread();
                Jpeg2000Decoder.Decode(data);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            finally { InverseWavelet.LevelOverride = null; }
        }

        // Two components' band arrays (a plane's worth each) are no longer allocated, nor two spare buffers.
        (Allocated(5) - Allocated(6)).ShouldBeGreaterThanOrEqualTo(2 * planeBytes);
    }

    [Fact]
    public void ReconstructingInPlace_AllocatesNoBandArraysAndNoSpare()
    {
        var data = Read(Path.Combine("jpeg2000-lossy", "ia-addresssettingfo01miss-p1-crop512.jp2"));
        var image = Jpeg2000Decoder.Decode(data);
        var planeBytes = (long)image.Width * image.Height * sizeof(float);

        long Allocated(int level)
        {
            InverseWavelet.LevelOverride = level;
            try
            {
                Jpeg2000Decoder.Decode(data);
                var before = GC.GetAllocatedBytesForCurrentThread();
                Jpeg2000Decoder.Decode(data);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            finally { InverseWavelet.LevelOverride = null; }
        }

        // Cut 6 holds one component's band arrays (a plane's worth) and the spare (the level below, a quarter) at
        // once; cut 7 holds neither. 32 KB of slack for the small records that differ (cut 7's one-row temporary and row flags per tile-component).
        (Allocated(6) - Allocated(7)).ShouldBeGreaterThanOrEqualTo(planeBytes + planeBytes / 4 - 32768);
    }

    private static bool TakesRgba8(Jpeg2000Image image) =>
        image.BitDepth == 8 && image.Components is 1 or 3
        && image.Colour is not { EnumeratedColourSpace: Jp2EnumeratedColourSpace.Sycc };

    /// <summary>What a display path does with 8-bit samples: each a byte, gray to R = G = B, alpha 255.</summary>
    private static byte[] Widened(Jpeg2000Image image)
    {
        var pixels = image.Width * image.Height;
        var rgba = new byte[pixels * 4];
        for (var i = 0; i < pixels; i++)
        {
            for (var c = 0; c < 3; c++)
                rgba[i * 4 + c] = (byte)image.Samples[i * image.Components + (image.Components == 3 ? c : 0)];
            rgba[i * 4 + 3] = 255;
        }

        return rgba;
    }

    /// <summary>Samples across and beyond the 8-bit range after the shift, with exact ties to check the rounding.</summary>
    private static float[] Samples(Random random, int length) =>
        Enumerable.Range(0, length).Select(i => (i % 5) switch
        {
            0 => random.Next(-140, 140) + 0.5f,
            1 => (float)(random.NextDouble() * 600 - 300),
            2 => random.Next(-129, 129),
            3 => i % 2 == 0 ? 1e9f : -1e9f,
            _ => (float)(random.NextDouble() * 2 - 1),
        }).ToArray();
}
