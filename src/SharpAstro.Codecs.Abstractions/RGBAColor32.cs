namespace SharpAstro.Raster;

/// <summary>
/// An sRGB colour, 8 bits a channel, alpha not premultiplied: the one colour type of the SharpAstro stack, for the
/// drawing surface (<c>SharpAstro.Raster</c>), the vector scene and SVG (<c>SharpAstro.Vector</c>,
/// <c>SharpAstro.Svg</c>), the font stack and the UI above them. Four bytes, R, G, B, A in that order.
/// <para>
/// It lives in this package, which depends on nothing, so that every package that needs a colour can take it
/// without taking another's work: the scene and the drawing surface no longer reference each other for it. Its
/// namespace stays <c>SharpAstro.Raster</c>, where it was introduced (3.46), so no source that already uses it
/// changes. Until 4.0 the scene had its own <c>SharpAstro.VectorGraphics.Rgba32</c> with the same four bytes;
/// its <c>Transparent</c>, <see cref="WithMultipliedAlpha"/> and its interpolation (as
/// <see cref="LerpTruncated"/>) are here, unchanged, so nothing it drew changes either.
/// </para>
/// </summary>
/// <param name="Red">The red channel, 0 to 255.</param>
/// <param name="Green">The green channel, 0 to 255.</param>
/// <param name="Blue">The blue channel, 0 to 255.</param>
/// <param name="Alpha">The alpha channel, 0 (clear) to 255 (opaque); opaque when left out.</param>
public readonly record struct RGBAColor32(byte Red, byte Green, byte Blue, byte Alpha = 255)
{
    public byte Luminance => (byte)Math.Clamp(Math.Round(0.299f * Red + 0.587f * Green + 0.114f * Blue), 0, 0xff);

    /// <summary>Red channel as a normalised float in 0..1.</summary>
    public float RedF => Red / 255f;

    /// <summary>Green channel as a normalised float in 0..1.</summary>
    public float GreenF => Green / 255f;

    /// <summary>Blue channel as a normalised float in 0..1.</summary>
    public float BlueF => Blue / 255f;

    /// <summary>Alpha channel as a normalised float in 0..1.</summary>
    public float AlphaF => Alpha / 255f;

    /// <summary>
    /// Linearly interpolates between two colors by factor t (0..1).
    /// </summary>
    public static RGBAColor32 Lerp(RGBAColor32 a, RGBAColor32 b, float t) => new(
        (byte)Math.Round(a.Red + (b.Red - a.Red) * t),
        (byte)Math.Round(a.Green + (b.Green - a.Green) * t),
        (byte)Math.Round(a.Blue + (b.Blue - a.Blue) * t),
        (byte)Math.Round(a.Alpha + (b.Alpha - a.Alpha) * t));

    /// <summary>Opaque black, the far end an ink is moved toward when no palette colour reads on a fill.</summary>
    public static RGBAColor32 Black => new(0, 0, 0, 255);

    /// <summary>Opaque white, the far end an ink is moved toward when no palette colour reads on a fill.</summary>
    public static RGBAColor32 White => new(255, 255, 255, 255);

    /// <summary>
    /// Mixes <paramref name="b"/> into <paramref name="a"/>: <paramref name="fraction"/> 0 is exactly <paramref name="a"/>,
    /// 1 is exactly <paramref name="b"/>, in between is the per-channel (alpha included) linear blend. The fraction is
    /// clamped to 0..1.
    /// </summary>
    public static RGBAColor32 Mix(RGBAColor32 a, RGBAColor32 b, float fraction)
    {
        if (fraction <= 0f) return a;
        if (fraction >= 1f) return b;
        return Lerp(a, b, fraction);
    }

    /// <summary>Relative luminance (WCAG 2.x) of the colour's RGB, 0 (black) to 1 (white); alpha is ignored.</summary>
    public float RelativeLuminance
    {
        get
        {
            static float Lin(byte c)
            {
                var s = c / 255f;
                return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
            }
            return 0.2126f * Lin(Red) + 0.7152f * Lin(Green) + 0.0722f * Lin(Blue);
        }
    }

    /// <summary>The WCAG contrast ratio between two colours (alpha ignored), 1 to 21.</summary>
    public static float ContrastRatio(RGBAColor32 a, RGBAColor32 b)
    {
        var la = a.RelativeLuminance;
        var lb = b.RelativeLuminance;
        return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    }

    /// <summary>
    /// Creates an <see cref="RGBAColor32"/> from float RGBA components (0..1 each).
    /// </summary>
    public static RGBAColor32 FromFloat(float r, float g, float b, float a) => new(
        (byte)MathF.Min(MathF.FusedMultiplyAdd(r, 255f, 0.5f), 255f),
        (byte)MathF.Min(MathF.FusedMultiplyAdd(g, 255f, 0.5f), 255f),
        (byte)MathF.Min(MathF.FusedMultiplyAdd(b, 255f, 0.5f), 255f),
        (byte)MathF.Min(MathF.FusedMultiplyAdd(a, 255f, 0.5f), 255f));

    /// <summary>
    /// Returns this color with alpha premultiplied by the given mask alpha.
    /// </summary>
    public RGBAColor32 WithAlpha(byte maskAlpha) =>
        new(Red, Green, Blue, (byte)((Alpha * maskAlpha + 127) / 255));

    /// <summary>Nothing: every channel zero.</summary>
    public static RGBAColor32 Transparent => new(0, 0, 0, 0);

    /// <summary>
    /// The colour with its alpha multiplied by <paramref name="multiplier"/> (0 to 1), rounded to the nearest level
    /// and held to 0..255. How a scene applies an opacity to a colour.
    /// </summary>
    public RGBAColor32 WithMultipliedAlpha(float multiplier)
        => new(Red, Green, Blue, (byte)Math.Clamp((int)MathF.Round(Alpha * multiplier), 0, 255));

    /// <summary>
    /// The colour a share <paramref name="t"/> of the way from <paramref name="a"/> to <paramref name="b"/>, channel by
    /// channel and rounded toward zero: <paramref name="a"/> at 0 or below, <paramref name="b"/> at 1 or above. How a
    /// scene and a COLR gradient interpolate; <see cref="Lerp"/> rounds to the nearest level and does not hold
    /// <paramref name="t"/>, and the two are kept apart so neither's pixels move.
    /// </summary>
    public static RGBAColor32 LerpTruncated(RGBAColor32 a, RGBAColor32 b, float t)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        return new RGBAColor32(
            (byte)(a.Red + (b.Red - a.Red) * t),
            (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t),
            (byte)(a.Alpha + (b.Alpha - a.Alpha) * t));
    }
}
