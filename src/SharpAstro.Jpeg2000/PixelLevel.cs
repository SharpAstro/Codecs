using System;
using System.Numerics;

namespace SharpAstro.Jpeg2000;

/// <summary>
/// The one round, shift and clamp every pixel pass shares (T.800 G.1.2): <see cref="Jpeg2000Decoder.LevelShift"/>,
/// <c>ConvertReal</c> and every pass of the RGBA8 and gray8 writers call these, scalar or vector, so no pass can
/// drift from another. The scalar forms are the reference of the vector ones.
/// </summary>
internal static class PixelLevel
{
    /// <summary>A 5/3 sample: shifted and clamped to 0..<paramref name="maximum"/>.</summary>
    internal static int Level(int sample, int shift, int maximum) => Math.Clamp(sample + shift, 0, maximum);

    /// <summary>
    /// A 9/7 sample: rounded to nearest (ties to even), shifted and clamped, the clamp done as a float so a value no
    /// <see cref="int"/> can hold still lands on a rail.
    /// </summary>
    internal static int Level(float sample, int shift, int maximum) =>
        (int)Math.Clamp(MathF.Round(sample) + shift, 0f, maximum);

    /// <summary><see cref="Level(int, int, int)"/> on a vector of samples.</summary>
    internal static Vector<int> Level(Vector<int> samples, Vector<int> shift, Vector<int> maximum) =>
        Vector.Max(Vector.Min(samples + shift, maximum), Vector<int>.Zero);

    /// <summary><see cref="Level(float, int, int)"/> on a vector of samples; the result holds whole numbers 0..maximum.</summary>
    internal static Vector<float> Level(Vector<float> samples, Vector<float> shift, Vector<float> maximum) =>
        Vector.Max(Vector.Min(Vector.Round(samples, MidpointRounding.ToEven) + shift, maximum), Vector<float>.Zero);
}
