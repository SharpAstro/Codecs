using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="Jpeg2000Scratch"/> keeps a decode's large arrays for the next. Held here: every decode through one scratch,
/// across sizes, reductions, wavelets and the two outputs, gives what a decode without one gives, byte for byte; a
/// repeat of a size, or of one a little smaller, allocates about its RGBA and no more, and an array never serves a
/// request more than a quarter shorter than itself; what it keeps between decodes is within its limit and
/// <see cref="Jpeg2000Scratch.Release"/> empties it, even when asked while a decode holds it; and two decodes never
/// share one.
/// </summary>
public sealed class Jpeg2000ScratchTests
{
    private const string IaCrop = "jpeg2000-lossy/ia-addresssettingfo01miss-p1-crop512.jp2";

    /// <summary>The IA scan's page 1 background, 819 x 1359: at reduce 1 it is 410 x 680, 6% more pixels than the crop.</summary>
    private const string IaPage = "jpeg2000-lossy/ia-addresssettingfo01miss-p1.jp2";

    private static byte[] Read(string fixture) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));

    /// <summary>Every fixture of both folders, in a fixed order: many are 64 x 64, so a reused array is common.</summary>
    private static string[] AllFixtures() =>
        new[] { "jpeg2000", "jpeg2000-lossy" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder))
                .Where(path => Path.GetExtension(path) is ".j2k" or ".jp2" or ".jpx")
                .Select(path => Path.Combine(folder, Path.GetFileName(path))))
            .Order(StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void EveryDecodeThroughOneScratch_IsTheDecodeWithoutIt()
    {
        // One scratch for the whole walk, as one viewer thread would hold it: each fixture at two reductions, twice
        // each, through both outputs, so arrays go from one image to the next of the same size with other content.
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: 64L << 20);
        var decodes = 0;
        foreach (var fixture in AllFixtures())
        {
            var data = Read(fixture);
            for (var reduce = 0; reduce <= 1; reduce++)
            {
                Jpeg2000Image? expected;
                try { expected = Jpeg2000Decoder.Decode(data, reduce); }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { expected = null; }

                for (var pass = 0; pass < 2; pass++)
                {
                    if (expected is null)
                    {
                        Should.Throw<Exception>(() => Jpeg2000Decoder.Decode(data, reduce, scratch));
                        continue;
                    }

                    var samples = Jpeg2000Decoder.Decode(data, reduce, scratch);
                    samples.Samples.ShouldBe(expected.Samples, $"{fixture} at reduce {reduce}, pass {pass}");

                    var direct = Jpeg2000Decoder.DecodeRgba8(data, reduce);
                    var reused = Jpeg2000Decoder.DecodeRgba8(data, reduce, scratch);
                    (reused?.Rgba).ShouldBe(direct?.Rgba, $"{fixture} at reduce {reduce}, pass {pass}");
                    decodes++;
                }
            }
        }

        decodes.ShouldBeGreaterThan(40);
        scratch.RetainedBytes.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void ARepeatOfASize_AllocatesAboutItsRgba()
    {
        // The real 9/7 RGB scan crop: three float planes (the bands are windows into them), about 12 bytes a pixel of scratch.
        var data = Read(IaCrop);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: 64L << 20);
        Jpeg2000Decoder.DecodeRgba8(data, 0);
        Jpeg2000Decoder.DecodeRgba8(data, 0, scratch);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var fresh = Jpeg2000Decoder.DecodeRgba8(data, 0);
        var withoutScratch = GC.GetAllocatedBytesForCurrentThread() - before;

        before = GC.GetAllocatedBytesForCurrentThread();
        var repeat = Jpeg2000Decoder.DecodeRgba8(data, 0, scratch);
        var withScratch = GC.GetAllocatedBytesForCurrentThread() - before;

        fresh.ShouldNotBeNull();
        repeat.ShouldNotBeNull();
        repeat.Rgba.ShouldBe(fresh.Rgba);

        // What is left is the RGBA it returns and the small things (headers, packets, code-block state): no plane.
        var rgbaBytes = (long)fresh.Rgba.Length;
        var planeBytes = (long)fresh.Width * fresh.Height * sizeof(float);
        withScratch.ShouldBeLessThan(rgbaBytes + planeBytes / 2, $"{withScratch:N0} bytes with the scratch, {withoutScratch:N0} without");
        // Without one it allocates the RGBA and its three planes (a rented plane is a new array of exactly its length).
        withoutScratch.ShouldBeGreaterThan(rgbaBytes + 3 * planeBytes);
    }

    [Fact]
    public void AnImageALittleSmaller_TakesTheLastDecodesArrays()
    {
        // The page at reduce 1 (278,800 pixels) and then the crop (262,144): each of the crop's large arrays finds one of
        // the page's at most a quarter longer, as a scan's next page, a few percent smaller, would.
        var page = Read(IaPage);
        var crop = Read(IaCrop);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: 64L << 20);
        var fresh = Jpeg2000Decoder.DecodeRgba8(crop, 0);
        fresh.ShouldNotBeNull();
        Jpeg2000Decoder.DecodeRgba8(page, 1, scratch).ShouldNotBeNull();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var reused = Jpeg2000Decoder.DecodeRgba8(crop, 0, scratch);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        reused.ShouldNotBeNull();
        reused.Rgba.ShouldBe(fresh.Rgba);
        var planeBytes = (long)fresh.Width * fresh.Height * sizeof(float);
        allocated.ShouldBeLessThan(fresh.Rgba.Length + planeBytes / 2, $"{allocated:N0} bytes");
    }

    [Fact]
    public void AnArrayServesARequestUpToAQuarterShorter_TheShortestThatFits()
    {
        // The rule the scratch's reuse rests on, on the free list itself: an array of 1,000 serves 800 to 1,000 and
        // nothing else, and of two that fit the shorter is taken.
        var arrays = new DecodeArrays();
        var thousand = new float[1000];
        arrays.Reals.Return(thousand);

        arrays.Reals.Rent(1001, zeroed: false).ShouldNotBeSameAs(thousand, "too short");
        arrays.Reals.Rent(799, zeroed: false).ShouldNotBeSameAs(thousand, "more than a quarter too long");
        arrays.Reals.Rent(800, zeroed: false).ShouldBeSameAs(thousand);

        var nineHundred = new float[900];
        arrays.Reals.Return(thousand);
        arrays.Reals.Return(nineHundred);
        arrays.Reals.Rent(850, zeroed: false).ShouldBeSameAs(nineHundred);

        // A zeroed rent clears what the caller asked for; the rest is never read.
        thousand.AsSpan().Fill(7f);
        var zeroed = arrays.Reals.Rent(820, zeroed: true);
        zeroed.ShouldBeSameAs(thousand);
        zeroed.AsSpan(0, 820).ContainsAnyExcept(0f).ShouldBeFalse();
        arrays.Bytes.ShouldBe(0);
    }

    [Fact]
    public void BetweenDecodes_ItKeepsNoMoreThanItsLimit_AndReleaseEmptiesIt()
    {
        var data = Read(IaCrop);

        var unlimited = new Jpeg2000Scratch(maxRetainedBytes: long.MaxValue);
        Jpeg2000Decoder.DecodeRgba8(data, 0, unlimited);
        var everything = unlimited.RetainedBytes;
        // Reconstructed in place (Codecs #127), a decode keeps exactly its three planes: no band arrays, no spare.
        everything.ShouldBe(3L * 512 * 512 * sizeof(float));

        var limit = everything / 2;
        var limited = new Jpeg2000Scratch(limit);
        Jpeg2000Decoder.DecodeRgba8(data, 0, limited);
        limited.RetainedBytes.ShouldBeInRange(1, limit);

        var none = new Jpeg2000Scratch(maxRetainedBytes: 0);
        Jpeg2000Decoder.DecodeRgba8(data, 0, none);
        none.RetainedBytes.ShouldBe(0);

        unlimited.Release();
        unlimited.RetainedBytes.ShouldBe(0);
        unlimited.Arrays.Bytes.ShouldBe(0);
    }

    [Fact]
    public void AReleaseAskedWhileADecodeHoldsIt_EmptiesItWhenTheDecodeEnds()
    {
        var data = Read(IaCrop);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: long.MaxValue);
        Jpeg2000Decoder.DecodeRgba8(data, 0, scratch);
        scratch.RetainedBytes.ShouldBeGreaterThan(0);

        using (var decode = new ScratchLease(scratch))
        {
            decode.Arrays.ShouldNotBeNull();
            scratch.Release();
            scratch.Arrays.Bytes.ShouldBeGreaterThan(0, "a release never takes the arrays from under a decode");
        }

        scratch.RetainedBytes.ShouldBe(0);
        scratch.Arrays.Bytes.ShouldBe(0);
    }

    [Fact]
    public void TwoDecodesAtOnce_AreRefused_AndTheScratchServesAgainAfterwards()
    {
        var data = Read(IaCrop);
        var scratch = new Jpeg2000Scratch(maxRetainedBytes: long.MaxValue);

        using (new ScratchLease(scratch))
        {
            Should.Throw<InvalidOperationException>(() => Jpeg2000Decoder.DecodeRgba8(data, 1, scratch))
                .Message.ShouldContain("one decode at a time");
        }

        Jpeg2000Decoder.DecodeRgba8(data, 1, scratch).ShouldNotBeNull();
        scratch.RetainedBytes.ShouldBeGreaterThan(0);
    }
}
