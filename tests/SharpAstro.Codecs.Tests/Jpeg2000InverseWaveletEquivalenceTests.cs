using SharpAstro.Jpeg2000;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// The 9/7 inverse wavelet exists in more than one form: the reference (interleave a whole level,
/// then filter in place, scalar) and the restructured forms that decode IA scans faster (Codecs #114).
/// A machine runs one of them, so the fixtures alone cannot catch the other rotting. These drive
/// both and demand identical floats, not a tolerance: every form does the same operations on every
/// sample in the same order, which is what keeps the decoded bytes where they were.
/// </summary>
public class Jpeg2000InverseWaveletEquivalenceTests
{
    private static float[] Noise(int count, int seed)
    {
        var random = new Random(seed);
        var values = new float[count];
        for (var i = 0; i < count; i++) values[i] = (float)((random.NextDouble() - 0.5) * 4000.0);
        return values;
    }

    /// <summary>
    /// A row built from its band rows equals the interleaved row filtered, in the scalar form and the
    /// vector one, for every length from 0 to 70 (through the lengths a mirror reflects more than once,
    /// and the vector body, tail and zip) at even and odd origins.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARowFromItsBandRows_EqualsTheInterleavedRowFiltered(bool vector)
    {
        for (var i0 = 0; i0 < 10; i0++)
        {
            for (var length = 0; length <= 70; length++)
            {
                var i1 = i0 + length;
                if (length == 1 && (i0 & 1) == 1) continue; // refused, not filtered

                var low = Noise(length / 2 + 2, 1000 + i0 * 100 + length);
                var high = Noise(length / 2 + 2, 5000 + i0 * 100 + length);

                var expected = InverseWavelet.FilterRow97ReferenceForTests(low, high, i0, i1);
                var actual = InverseWavelet.FilterRow97ForTests(low, high, i0, i1, vector);

                actual.Length.ShouldBe(expected.Length);
                for (var i = 0; i < expected.Length; i++)
                    BitConverter.SingleToInt32Bits(actual[i]).ShouldBe(
                        BitConverter.SingleToInt32Bits(expected[i]), $"origin {i0}, length {length}, sample {i}, vector {vector}");
            }
        }
    }

    /// <summary>
    /// The fused vertical pass is the five sweeps: every height from 2 to 40 (the pipeline's fill and
    /// drain, and the mirror at both edges), at both row parities, over widths that leave a vector tail.
    /// </summary>
    [Fact]
    public void TheFusedVerticalPass_EqualsTheFiveSweeps()
    {
        foreach (var width in new[] { 1, 3, 4, 7, 16, 21 })
        {
            for (var height = 2; height <= 40; height++)
            {
                for (var y0 = 0; y0 < 2; y0++)
                {
                    var plane = Noise(width * height, width * 1000 + height * 10 + y0);
                    var expected = InverseWavelet.Vertical97ForTests(plane, width, height, y0, fused: false);
                    var actual = InverseWavelet.Vertical97ForTests(plane, width, height, y0, fused: true);

                    for (var i = 0; i < expected.Length; i++)
                        BitConverter.SingleToInt32Bits(actual[i]).ShouldBe(
                            BitConverter.SingleToInt32Bits(expected[i]), $"width {width}, height {height}, y0 {y0}, sample {i}");
                }
            }
        }
    }

    /// <summary>
    /// The vector round/shift/clamp equals the scalar one on every kind of sample: ties both ways (the
    /// even rule is the point), values either side of both rails, enormous values, infinities and NaN,
    /// at counts that leave a block tail, into any one of the interleaved slots.
    /// </summary>
    [Theory]
    [InlineData(8, 1)]
    [InlineData(8, 3)]
    [InlineData(12, 3)]
    [InlineData(16, 4)]
    public void TheVectorConversionOfAComponent_EqualsTheScalarOne(int bitDepth, int components)
    {
        var shift = 1 << (bitDepth - 1);
        var maximum = (1 << bitDepth) - 1;
        var random = new Random(bitDepth * 10 + components);

        foreach (var count in new[] { 0, 1, 5, 255, 256, 257, 511, 1000, 4099 })
        {
            var real = new float[count];
            for (var i = 0; i < count; i++)
            {
                real[i] = (i % 11) switch
                {
                    0 => (float)(random.Next(-3 * shift, 3 * shift)) + 0.5f,
                    1 => (float)(random.Next(-3 * shift, 3 * shift)) - 0.5f,
                    2 => float.NaN,
                    3 => float.PositiveInfinity,
                    4 => float.NegativeInfinity,
                    5 => (random.NextSingle() - 0.5f) * 1e30f,
                    6 => -shift - 0.5f,
                    7 => maximum - shift + 0.5f,
                    _ => (random.NextSingle() - 0.5f) * 4f * shift,
                };
            }

            for (var component = 0; component < components; component++)
            {
                var expected = new ushort[count * components];
                var actual = new ushort[count * components];
                Jpeg2000Decoder.ConvertRealScalar(real, expected, component, components, shift, maximum);
                Jpeg2000Decoder.ConvertReal(real, actual, component, components, shift, maximum);

                actual.AsSpan().SequenceEqual(expected).ShouldBeTrue(
                    $"{bitDepth}-bit, {components} components, count {count}, component {component}");
            }
        }
    }

    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        var directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg2000-lossy");
        foreach (var path in Directory.GetFiles(directory, "*.j2k").Concat(Directory.GetFiles(directory, "*.jp2")).OrderBy(p => p))
            data.Add(Path.GetFileName(path));

        return data;
    }

    /// <summary>
    /// Whole decodes of every lossy fixture (9/7 and the 5/3 ones, which must not care), the Internet
    /// Archive crop included, at every reduction, are sample-for-sample what the reference form gives.
    /// </summary>
    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryFormOfALevel_DecodesTheSameSamples_AsTheReference(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "jpeg2000-lossy", name));
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            Jpeg2000Image reference;
            InverseWavelet.LevelOverride = 0;
            try { reference = Jpeg2000Decoder.Decode(bytes, reduce); }
            finally { InverseWavelet.LevelOverride = null; }

            var current = Jpeg2000Decoder.Decode(bytes, reduce);

            current.Width.ShouldBe(reference.Width);
            current.Height.ShouldBe(reference.Height);
            current.Samples.AsSpan().SequenceEqual(reference.Samples).ShouldBeTrue($"{name} at reduce {reduce}");
        }
    }
    private static int[] NoiseInts(int count, int seed)
    {
        var random = new Random(seed);
        var values = new int[count];
        for (var i = 0; i < count; i++) values[i] = random.Next(-3000, 3000);
        return values;
    }

    /// <summary>
    /// Cut 7: the in-place 9/7 row filter (the row as low ++ high in one array, the result written over it)
    /// equals the interleaved row filtered by the reference, for every length 0 to 70 at origins 0 to 9.
    /// </summary>
    [Fact]
    public void TheInPlace97RowFilter_EqualsTheReference()
    {
        for (var i0 = 0; i0 < 10; i0++)
        {
            for (var length = 0; length <= 70; length++)
            {
                var i1 = i0 + length;
                if (length == 1 && (i0 & 1) == 1) continue; // refused, not filtered

                var low = Noise(((i1 + 1) >> 1) - ((i0 + 1) >> 1), 1000 + i0 * 100 + length);
                var high = Noise((i1 >> 1) - (i0 >> 1), 5000 + i0 * 100 + length);

                var expected = InverseWavelet.FilterRow97ReferenceForTests(low, high, i0, i1);
                var actual = InverseWavelet.FilterRowInPlace97ForTests(low, high, i0, i1);

                actual.Length.ShouldBe(expected.Length);
                for (var i = 0; i < expected.Length; i++)
                    BitConverter.SingleToInt32Bits(actual[i]).ShouldBe(
                        BitConverter.SingleToInt32Bits(expected[i]), $"origin {i0}, length {length}, sample {i}");
            }
        }
    }

    /// <summary>The in-place 5/3 row filter (halves in one row, result over it) equals <c>Filter</c> on the interleaved row.</summary>
    [Fact]
    public void TheInPlace53RowFilter_EqualsTheReference()
    {
        for (var i0 = 0; i0 < 10; i0++)
        {
            for (var length = 0; length <= 70; length++)
            {
                if (length == 1 && (i0 & 1) == 1) continue;

                var row = NoiseInts(length, 20000 + i0 * 100 + length);
                var expected = InverseWavelet.FilterForTests(row, i0, i0 + length);
                var actual = InverseWavelet.FilterRowInPlace53ForTests(row, i0, i0 + length);
                actual.ShouldBe(expected, $"origin {i0}, length {length}");
            }
        }
    }

    /// <summary>
    /// The strip vertical passes (rows gathered from Mallat order, filtered, written back) equal the five
    /// sweeps (9/7) and <c>FilterColumns</c> (5/3), for widths from 1 to three strips plus one (so a tail strip
    /// of every width), heights 1 to 40, and both row parities.
    /// </summary>
    [Fact]
    public void TheStripVerticalPasses_EqualTheReferenceSweeps()
    {
        var strip = InverseWavelet.StripWidth;
        for (var width = 1; width <= 3 * strip + 1; width += width < 20 ? 1 : 7)
        {
            for (var height = 1; height <= 40; height++)
            {
                for (var y0 = 0; y0 < 2; y0++)
                {
                    if (height == 1 && y0 == 1) continue; // refused, not filtered

                    var plane = Noise(width * height, width * 1000 + height * 10 + y0);
                    var expected = InverseWavelet.Vertical97ForTests(plane, width, height, y0, fused: false);
                    var actual = InverseWavelet.VerticalStrips97ForTests(plane, width, height, y0);
                    for (var i = 0; i < expected.Length; i++)
                        BitConverter.SingleToInt32Bits(actual[i]).ShouldBe(
                            BitConverter.SingleToInt32Bits(expected[i]), $"9/7 width {width}, height {height}, y0 {y0}, sample {i}");

                    var ints = NoiseInts(width * height, width * 1000 + height * 10 + y0);
                    InverseWavelet.VerticalStrips53ForTests(ints, width, height, y0)
                        .ShouldBe(InverseWavelet.Vertical53ForTests(ints, width, height, y0), $"5/3 width {width}, height {height}, y0 {y0}");
                }
            }
        }
    }

    public static TheoryData<string> AllFixtures()
    {
        var data = new TheoryData<string>();
        foreach (var folder in new[] { "jpeg2000", "jpeg2000-lossy", "jpeg2000-raw" })
        {
            foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder)).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (Path.GetExtension(path) is ".j2k" or ".jp2" or ".jpx") data.Add(Folder(folder, path));
            }
        }

        return data;

        static string Folder(string folder, string path) => Path.Combine(folder, Path.GetFileName(path));
    }

    private static T? AtLevel<T>(int level, Func<T?> decode)
    {
        InverseWavelet.LevelOverride = level;
        try { return decode(); }
        finally { InverseWavelet.LevelOverride = null; }
    }

    /// <summary>
    /// Cut 7 against cut 6 (separate band arrays and a spare): every fixture of all three folders, at reduce 0 to 2,
    /// gives the same samples through Decode (or the same refusal) and the same RGBA through DecodeRgba8.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void ReconstructingInPlace_DecodesWhatTheBandArraysDecode(string fixture)
    {
        var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        for (var reduce = 0; reduce <= 2; reduce++)
        {
            Jpeg2000Image? six = null, seven = null;
            Exception? sixFailed = null, sevenFailed = null;
            try { six = AtLevel(6, () => Jpeg2000Decoder.Decode(data, reduce)); } catch (Exception ex) { sixFailed = ex; }
            try { seven = AtLevel(7, () => Jpeg2000Decoder.Decode(data, reduce)); } catch (Exception ex) { sevenFailed = ex; }

            sevenFailed?.GetType().ShouldBe(sixFailed?.GetType(), $"{fixture} at reduce {reduce}");
            if (six is not null && seven is not null)
            {
                seven.Width.ShouldBe(six.Width);
                seven.Height.ShouldBe(six.Height);
                seven.Samples.AsSpan().SequenceEqual(six.Samples).ShouldBeTrue($"{fixture} at reduce {reduce}: samples");
            }

            if (sixFailed is not null) continue;

            var rgbaSix = AtLevel(6, () => Jpeg2000Decoder.DecodeRgba8(data, reduce));
            var rgbaSeven = AtLevel(7, () => Jpeg2000Decoder.DecodeRgba8(data, reduce));
            (rgbaSeven is null).ShouldBe(rgbaSix is null, $"{fixture} at reduce {reduce}");
            if (rgbaSix is not null && rgbaSeven is not null)
                rgbaSeven.Rgba.AsSpan().SequenceEqual(rgbaSix.Rgba).ShouldBeTrue($"{fixture} at reduce {reduce}: RGBA");
        }
    }
}
