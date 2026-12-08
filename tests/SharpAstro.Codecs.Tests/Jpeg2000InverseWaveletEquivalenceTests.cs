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
}
