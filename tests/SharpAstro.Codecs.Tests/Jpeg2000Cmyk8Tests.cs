using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jpeg2000Decoder.DecodeCmyk8(ReadOnlySpan{byte}, int)"/> writes four bytes a pixel straight from the
/// wavelet's planes. Held against <see cref="Jpeg2000Decoder.Decode(ReadOnlySpan{byte}, int)"/>'s samples as bytes on
/// every fixture at three reductions with and without a scratch; its pixel pass against
/// <see cref="Jpeg2000Decoder.LevelShift"/> on planes built to hit ties, rails, vector tails and a longer plane; and its
/// allocations against Decode's.
/// </summary>
public sealed class Jpeg2000Cmyk8Tests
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

    private static bool IsFourEightBitComponents(Jpeg2000Image image) => image.BitDepth == 8 && image.Components == 4;

    private static byte[] AsBytes(Jpeg2000Image image)
    {
        var bytes = new byte[image.Width * image.Height * image.Components];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)image.Samples[i];
        return bytes;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryFixture_IsItsSamplesAsBytes_OrNullWhenNotFourEightBitComponents(string fixture)
    {
        var data = Read(fixture);
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var samples = Jpeg2000Decoder.Decode(data, reduce);
            var direct = Jpeg2000Decoder.DecodeCmyk8(data, reduce);

            if (!IsFourEightBitComponents(samples))
            {
                direct.ShouldBeNull($"{fixture} at reduce {reduce} is {samples.BitDepth}-bit, {samples.Components} components");
                continue;
            }

            direct.ShouldNotBeNull($"{fixture} at reduce {reduce}");
            (direct.Width, direct.Height).ShouldBe((samples.Width, samples.Height));
            direct.Cmyk.ShouldBe(AsBytes(samples), $"{fixture} at reduce {reduce}");
        }
    }

    [Theory]
    [InlineData("jpeg2000-raw/cmyk16.j2k")]
    [InlineData("jpeg2000-raw/cmyk64-97.j2k")]
    public void TheCmykFixtures_AreTaken(string fixture)
    {
        Jpeg2000Decoder.DecodeCmyk8(Read(fixture), 0).ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ThroughOneScratch_DecodedTwice_IsTheSameBytes(string fixture)
    {
        var data = Read(fixture);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: 64L << 20);
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            var plain = Jpeg2000Decoder.DecodeCmyk8(data, reduce);
            for (var round = 0; round < 2; round++)
            {
                var kept = Jpeg2000Decoder.DecodeCmyk8(data, reduce, scratch);
                if (plain is null)
                {
                    kept.ShouldBeNull($"{fixture} at reduce {reduce}, round {round}");
                    continue;
                }

                kept.ShouldNotBeNull($"{fixture} at reduce {reduce}, round {round}");
                (kept.Width, kept.Height).ShouldBe((plain.Width, plain.Height));
                kept.Cmyk.ShouldBe(plain.Cmyk, $"{fixture} at reduce {reduce}, round {round}");
            }
        }
    }

    [Fact]
    public void ThePixelPass_IsTheLevelShift_OnFloatPlanes()
    {
        foreach (var length in Lengths)
        {
            var random = new Random(length * 31);
            // The planes are longer than the image, as a scratch's can be: what follows the image is not read.
            float[][] planes = [Samples(random, length + 5), Samples(random, length + 5), Samples(random, length + 5), Samples(random, length + 5)];
            var bounds = new Rect(0, 0, length, 1);
            var expected = Jpeg2000Decoder.LevelShift(new int[4][], planes, bounds, 8);

            var actual = new byte[length * 4];
            Jpeg2000Decoder.WriteCmyk8(new Jpeg2000Decoder.Planes(new int[4][], planes, bounds, 8, false), actual);

            actual.ShouldBe(AsBytes(expected), $"length {length}");
        }
    }

    [Fact]
    public void ThePixelPass_IsTheLevelShift_OnIntegerPlanes()
    {
        foreach (var length in Lengths)
        {
            var random = new Random(length * 17);
            int[] Plane() => Enumerable.Range(0, length + 5).Select(i => (i % 7) switch
            {
                0 => int.MinValue / 2,
                1 => int.MaxValue / 2,
                2 => -128,
                3 => 127,
                4 => 128,
                _ => random.Next(-400, 400),
            }).ToArray();
            int[][] planes = [Plane(), Plane(), Plane(), Plane()];
            var bounds = new Rect(0, 0, length, 1);
            var expected = Jpeg2000Decoder.LevelShift(planes, new float[4][], bounds, 8);

            var actual = new byte[length * 4];
            Jpeg2000Decoder.WriteCmyk8(new Jpeg2000Decoder.Planes(planes, new float[4][], bounds, 8, false), actual);

            actual.ShouldBe(AsBytes(expected), $"length {length}");
        }
    }

    [Fact]
    public void TheDirectPath_AllocatesLessThanDecode_ByAtLeastTheSamplesItSkips()
    {
        var data = Read("jpeg2000-raw/cmyk64-97.j2k");
        Jpeg2000Decoder.Decode(data);
        Jpeg2000Decoder.DecodeCmyk8(data, 0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var samples = Jpeg2000Decoder.Decode(data);
        var bytes = AsBytes(samples);
        var twoStep = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        var direct = Jpeg2000Decoder.DecodeCmyk8(data, 0);
        var oneStep = GC.GetAllocatedBytesForCurrentThread() - before;

        direct.ShouldNotBeNull();
        direct.Cmyk.ShouldBe(bytes);
        // The interleaved ushort[] is eight bytes a pixel, and the byte conversion of it is another array. The slack
        // covers the few dozen bytes of object headers and records that differ between the two paths.
        (twoStep - oneStep).ShouldBeGreaterThanOrEqualTo(8L * samples.Width * samples.Height - 1024);
    }

    private static readonly int[] Lengths = [1, 3, 7, 8, 9, 15, 16, 17, 31, 33, 64, 1000];

    /// <summary>Samples across and beyond the 8-bit range after the shift, with exact ties and both rails.</summary>
    private static float[] Samples(Random random, int length) =>
        Enumerable.Range(0, length).Select(i => (i % 6) switch
        {
            0 => random.Next(-140, 140) + 0.5f,
            1 => (float)(random.NextDouble() * 600 - 300),
            2 => random.Next(-129, 129),
            3 => i % 2 == 0 ? 1e9f : -1e9f,
            4 => i % 4 == 0 ? 127.5f : -128.5f,
            _ => (float)(random.NextDouble() * 2 - 1),
        }).ToArray();
}
