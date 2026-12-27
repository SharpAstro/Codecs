using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SharpAstro.Jpeg2000;

/// <summary>An image <see cref="Jpeg2000Decoder.DecodeRgba8(ReadOnlySpan{byte}, int)"/> decoded straight to 8-bit RGBA.</summary>
/// <param name="Width">Pixels across, at the reduction asked for.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Rgba">Row-major pixels, four bytes each: red, green, blue, and alpha, which is 255.</param>
public sealed record Jpeg2000Rgba8(int Width, int Height, byte[] Rgba);

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// Decodes an image a display takes as its samples are, 8-bit gray or RGB (not sYCC), straight to 8-bit RGBA at
    /// <paramref name="reduce"/> levels down (as <see cref="Decode(ReadOnlySpan{byte}, int)"/>), or gives null for
    /// any other image: decode that with <see cref="Decode(ReadOnlySpan{byte}, int)"/> and convert its samples.
    /// <para>
    /// The pixels are what <see cref="Decode(ReadOnlySpan{byte}, int)"/>'s samples give widened to RGBA (gray to
    /// R = G = B, alpha 255), byte for byte. What it saves is everything between the wavelet and the pixels: each
    /// pixel is rounded, shifted and clamped from the wavelet's planes and written as RGBA in one pass, the 9/7 colour
    /// transform in the same pass, so there is no interleaved sample array (six bytes a pixel for RGB) and no
    /// conversion of it. No ICC profile is applied, as no 8-bit display path here applies one.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000Rgba8? DecodeRgba8(ReadOnlySpan<byte> data, int reduce) => DecodeRgba8(data, reduce, scratch: null);

    /// <summary>
    /// As <see cref="DecodeRgba8(ReadOnlySpan{byte}, int)"/>, taking its large arrays from <paramref name="scratch"/>
    /// and leaving them there for the next decode (see <see cref="Jpeg2000Scratch"/>): a decode of a size the scratch
    /// has decoded before allocates about the RGBA it returns and nothing else large. The pixels are the same, byte for
    /// byte; null is the same as the overload without it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    /// <exception cref="InvalidOperationException">Another decode is using <paramref name="scratch"/>.</exception>
    public static Jpeg2000Rgba8? DecodeRgba8(ReadOnlySpan<byte> data, int reduce, Jpeg2000Scratch? scratch)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        using var lease = new ScratchLease(scratch);
        if (!TryReadHeaderForRgba8(data, requireOneComponent: false, out var codestream, out var header)) return null;
        if (header.Tiles.Length > 1)
        {
            var (image, capped) = TiledImage(header, reduce);
            var pixels = new byte[checked(image.Width * image.Height * 4)];
            DecodeTiles(codestream, header, capped, image, 4, WriteRgba8, pixels, deferIct: true, kept: lease.Arrays);
            return new Jpeg2000Rgba8(image.Width, image.Height, pixels);
        }

        var planes = DecodePlanes(codestream, header, reduce, stats: null, tHeader: 0, deferIct: true, lease.Arrays);

        // Every byte is written below, so the array need not be zeroed first.
        var rgba = GC.AllocateUninitializedArray<byte>(checked(planes.Bounds.Width * planes.Bounds.Height * 4));
        WriteRgba8(planes, rgba);
        if (lease.Arrays is { } kept) GiveBack(planes, kept);
        return new Jpeg2000Rgba8(planes.Bounds.Width, planes.Bounds.Height, rgba);
    }

    /// <summary>
    /// The full-size image into <paramref name="destination"/>: true when written, false when the destination is short
    /// of its pixels, null when the image is not one <see cref="DecodeRgba8(ReadOnlySpan{byte}, int)"/> takes (the caller converts samples).
    /// </summary>
    internal static bool? TryDecodeRgba8Into(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (!TryReadHeaderForRgba8(data, requireOneComponent: false, out var codestream, out var header)) return null;
        if (header.Tiles.Length > 1)
        {
            var (image, capped) = TiledImage(header, reduce: 0);
            if (destination.Length < image.Area * 4) return false;

            DecodeTiles(codestream, header, capped, image, 4, WriteRgba8, destination, deferIct: true);
            return true;
        }

        var planes = DecodePlanes(codestream, header, reduce: 0, stats: null, tHeader: 0, deferIct: true);
        if (destination.Length < planes.Bounds.Area * 4) return false;

        WriteRgba8(planes, destination);
        return true;
    }

    /// <summary>
    /// The codestream and its header when the image is 8-bit gray or RGB (with <paramref name="requireOneComponent"/>,
    /// 8-bit gray), decided before a coded byte is decoded; false otherwise.
    /// </summary>
    private static bool TryReadHeaderForRgba8(
        ReadOnlySpan<byte> data, bool requireOneComponent, out ReadOnlySpan<byte> codestream, out CodestreamHeader header)
    {
        codestream = data;
        header = null!;
        if (Jp2Reader.LooksLikeJp2(data))
        {
            var layout = Jp2Reader.Read(data);
            if (IsSycc(layout.Colour)) return false;
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
        }

        header = CodestreamReader.Read(codestream);
        if (!TakesRgba8(header)) return false;
        return !requireOneComponent || header.Siz.Components.Length == 1;
    }

    /// <summary>Whether a JP2 colour says the samples are YCbCr, which no RGBA path converts.</summary>
    private static bool IsSycc(Jp2Colour? colour) => colour is { EnumeratedColourSpace: Jp2EnumeratedColourSpace.Sycc };

    /// <summary>
    /// Whether a codestream is 8-bit gray or RGB with one wavelet in each tile, so that a tile's planes are all
    /// integers or all floats.
    /// The reader has already refused signed, subsampled and mixed-precision components, so component 0's depth is
    /// every component's.
    /// </summary>
    private static bool TakesRgba8(CodestreamHeader header)
    {
        var components = header.Siz.Components;
        if (components.Length is not (1 or 3) || components[0].BitDepth != 8) return false;

        return EachTileSharesAWavelet(header);
    }

    /// <summary>
    /// <see cref="LevelShift"/> and the widening to RGBA in one pass, with a pending 9/7 colour transform applied in
    /// it: per pixel, each component rounded (a 9/7 one to nearest, ties to even), shifted, clamped and written as a
    /// byte of an RGBA pixel. The operations on each sample are <see cref="ComponentTransform.InverseIct"/>'s and
    /// <see cref="LevelShift"/>'s, scalar or vector, so the bytes are those of the samples.
    /// </summary>
    internal static void WriteRgba8(Planes planes, Span<byte> destination)
    {
        var pixels = checked((int)planes.Bounds.Area);
        var shift = 1 << (planes.BitDepth - 1);
        var maximum = (1 << planes.BitDepth) - 1;
        foreach (var plane in planes.Integers)
        {
            if (plane is not null && plane.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
        }

        foreach (var plane in planes.Reals)
        {
            if (plane is not null && plane.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
        }

        var output = destination[..(pixels * 4)];
        if (planes.Reals is [{ } y0, { } y1, { } y2]) RgbFromReals(y0, y1, y2, planes.IctPending, shift, maximum, output);
        else if (planes.Integers is [{ } r, { } g, { } b]) RgbFromIntegers(r, g, b, shift, maximum, output);
        else if (planes.Reals is [{ } grayReal]) GrayFromReals(grayReal, shift, maximum, output);
        else if (planes.Integers is [{ } gray]) GrayFromIntegers(gray, shift, maximum, output);
        else throw new InvalidOperationException("JPEG 2000: the RGBA8 path was given planes it does not take.");
    }

    /// <summary>True where a pixel can be written as one <see cref="uint"/> in R, G, B, A byte order.</summary>
    private static bool PixelsAsWords => BitConverter.IsLittleEndian && Vector.IsHardwareAccelerated;

    private static void RgbFromReals(
        float[] y0, float[] y1, float[] y2, bool ict, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var a = ref MemoryMarshal.GetArrayDataReference(y0);
            ref var b = ref MemoryMarshal.GetArrayDataReference(y1);
            ref var c = ref MemoryMarshal.GetArrayDataReference(y2);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<float>(shift);
            var upper = new Vector<float>(maximum);
            var alpha = new Vector<uint>(0xFF000000u);
            var crToRed = new Vector<float>(ComponentTransform.CrToRed);
            var cbToGreen = new Vector<float>(ComponentTransform.CbToGreen);
            var crToGreen = new Vector<float>(ComponentTransform.CrToGreen);
            var cbToBlue = new Vector<float>(ComponentTransform.CbToBlue);

            for (; i <= words.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                var first = Vector.LoadUnsafe(ref a, (nuint)i);
                var second = Vector.LoadUnsafe(ref b, (nuint)i);
                var third = Vector.LoadUnsafe(ref c, (nuint)i);
                Vector<float> red, green, blue;
                if (ict)
                {
                    red = first + crToRed * third;
                    green = first - cbToGreen * second - crToGreen * third;
                    blue = first + cbToBlue * second;
                }
                else
                {
                    (red, green, blue) = (first, second, third);
                }

                (Level(red) | Vector.ShiftLeft(Level(green), 8) | Vector.ShiftLeft(Level(blue), 16) | alpha)
                    .StoreUnsafe(ref o, (nuint)i);
            }

            Vector<uint> Level(Vector<float> samples) =>
                Vector.ConvertToUInt32(PixelLevel.Level(samples, shiftVector, upper));
        }

        for (; i < output.Length / 4; i++)
        {
            float red = y0[i], green = y1[i], blue = y2[i];
            if (ict)
            {
                var (y, cb, cr) = (red, green, blue);
                red = y + ComponentTransform.CrToRed * cr;
                green = y - ComponentTransform.CbToGreen * cb - ComponentTransform.CrToGreen * cr;
                blue = y + ComponentTransform.CbToBlue * cb;
            }

            var o = i * 4;
            output[o] = Level(red, shift, maximum);
            output[o + 1] = Level(green, shift, maximum);
            output[o + 2] = Level(blue, shift, maximum);
            output[o + 3] = 255;
        }
    }

    private static void RgbFromIntegers(int[] r, int[] g, int[] b, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var a = ref MemoryMarshal.GetArrayDataReference(r);
            ref var m = ref MemoryMarshal.GetArrayDataReference(g);
            ref var c = ref MemoryMarshal.GetArrayDataReference(b);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<int>(shift);
            var upper = new Vector<int>(maximum);
            var alpha = new Vector<uint>(0xFF000000u);

            for (; i <= words.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                (Level(Vector.LoadUnsafe(ref a, (nuint)i))
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref m, (nuint)i)), 8)
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref c, (nuint)i)), 16)
                 | alpha).StoreUnsafe(ref o, (nuint)i);
            }

            Vector<uint> Level(Vector<int> samples) =>
                Vector.AsVectorUInt32(PixelLevel.Level(samples, shiftVector, upper));
        }

        for (; i < output.Length / 4; i++)
        {
            var o = i * 4;
            output[o] = Level(r[i], shift, maximum);
            output[o + 1] = Level(g[i], shift, maximum);
            output[o + 2] = Level(b[i], shift, maximum);
            output[o + 3] = 255;
        }
    }

    private static void GrayFromReals(float[] plane, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var p = ref MemoryMarshal.GetArrayDataReference(plane);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<float>(shift);
            var upper = new Vector<float>(maximum);
            var alpha = new Vector<uint>(0xFF000000u);

            for (; i <= words.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                var level = Vector.ConvertToUInt32(
                    PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)i), shiftVector, upper));
                Gray(level, alpha).StoreUnsafe(ref o, (nuint)i);
            }
        }

        for (; i < output.Length / 4; i++) WriteGray(output, i, Level(plane[i], shift, maximum));
    }

    private static void GrayFromIntegers(int[] plane, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var p = ref MemoryMarshal.GetArrayDataReference(plane);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<int>(shift);
            var upper = new Vector<int>(maximum);
            var alpha = new Vector<uint>(0xFF000000u);

            for (; i <= words.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                var level = Vector.AsVectorUInt32(
                    PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)i), shiftVector, upper));
                Gray(level, alpha).StoreUnsafe(ref o, (nuint)i);
            }
        }

        for (; i < output.Length / 4; i++) WriteGray(output, i, Level(plane[i], shift, maximum));
    }

    private static Vector<uint> Gray(Vector<uint> level, Vector<uint> alpha) =>
        level | Vector.ShiftLeft(level, 8) | Vector.ShiftLeft(level, 16) | alpha;

    private static void WriteGray(Span<byte> output, int pixel, byte level)
    {
        var o = pixel * 4;
        output[o] = output[o + 1] = output[o + 2] = level;
        output[o + 3] = 255;
    }

    /// <summary><see cref="ConvertRealScalar"/>'s round, shift and clamp of one 9/7 sample.</summary>
    private static byte Level(float sample, int shift, int maximum) =>
        (byte)PixelLevel.Level(sample, shift, maximum);

    /// <summary><see cref="LevelShift"/>'s shift and clamp of one 5/3 sample.</summary>
    private static byte Level(int sample, int shift, int maximum) => (byte)PixelLevel.Level(sample, shift, maximum);
}
