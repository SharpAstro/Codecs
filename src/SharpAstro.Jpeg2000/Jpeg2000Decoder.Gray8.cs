using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SharpAstro.Jpeg2000;

/// <summary>An image <see cref="Jpeg2000Decoder.DecodeGray8(ReadOnlySpan{byte}, int)"/> decoded straight to 8-bit gray.</summary>
/// <param name="Width">Pixels across, at the reduction asked for.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Gray">Row-major pixels, one byte each.</param>
public sealed record Jpeg2000Gray8(int Width, int Height, byte[] Gray);

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// Decodes an image of one 8-bit component (a gray picture, or the soft mask a PDF carries as an
    /// <c>/SMask</c> in <c>/JPXDecode</c>) straight to one byte a pixel at <paramref name="reduce"/> levels down (as
    /// <see cref="Decode(ReadOnlySpan{byte}, int)"/>), or gives null for any other image: decode that with
    /// <see cref="Decode(ReadOnlySpan{byte}, int)"/> or <see cref="DecodeRgba8(ReadOnlySpan{byte}, int)"/>.
    /// <para>
    /// The bytes are what <see cref="Decode(ReadOnlySpan{byte}, int)"/>'s samples give as bytes, one for one. What it
    /// saves is everything between the wavelet and the pixels: each sample is rounded, shifted and clamped from the
    /// wavelet's plane and written as its byte in one pass, so there is no interleaved <see cref="ushort"/> sample array
    /// (two bytes a pixel) and no second pass to convert it. No ICC profile is applied.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000Gray8? DecodeGray8(ReadOnlySpan<byte> data, int reduce) => DecodeGray8(data, reduce, scratch: null);

    /// <summary>
    /// As <see cref="DecodeGray8(ReadOnlySpan{byte}, int)"/>, taking its large arrays from <paramref name="scratch"/>
    /// and leaving them there for the next decode (see <see cref="Jpeg2000Scratch"/>): a decode of a size the scratch
    /// has decoded before allocates about the bytes it returns and nothing else large. The bytes are the same, one for
    /// one; null is the same as the overload without it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    /// <exception cref="InvalidOperationException">Another decode is using <paramref name="scratch"/>.</exception>
    public static Jpeg2000Gray8? DecodeGray8(ReadOnlySpan<byte> data, int reduce, Jpeg2000Scratch? scratch)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        using var lease = new ScratchLease(scratch);
        if (!TryReadHeaderForRgba8(data, requireOneComponent: true, out var codestream, out var header)) return null;
        if (header.Tiles.Length > 1)
        {
            var (image, capped) = TiledImage(header, reduce);
            var tiled = new byte[checked(image.Width * image.Height)];
            DecodeTiles(codestream, header, capped, image, 1, WriteGray8, tiled, deferIct: true, kept: lease.Arrays);
            return new Jpeg2000Gray8(image.Width, image.Height, tiled);
        }

        var planes = DecodePlanes(codestream, header, reduce, stats: null, tHeader: 0, deferIct: true, lease.Arrays);

        // Every byte is written below, so the array need not be zeroed first.
        var pixels = checked((int)planes.Bounds.Area);
        var gray = GC.AllocateUninitializedArray<byte>(pixels);
        WriteGray8(planes, gray);
        if (lease.Arrays is { } kept) GiveBack(planes, kept);
        return new Jpeg2000Gray8(planes.Bounds.Width, planes.Bounds.Height, gray);
    }

    /// <summary>
    /// One component's plane as bytes, through <see cref="PixelLevel"/>: <paramref name="destination"/>'s length is
    /// the image's pixel count, and only that many samples are read, since a scratch's plane may be longer.
    /// </summary>
    internal static void WriteGray8(Planes planes, Span<byte> destination)
    {
        var shift = 1 << (planes.BitDepth - 1);
        var maximum = (1 << planes.BitDepth) - 1;
        var pixels = checked((int)planes.Bounds.Area);
        var output = destination[..pixels];
        if (planes.Reals is [{ } real])
        {
            if (real.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
            GrayBytes(real, shift, maximum, output);
        }
        else if (planes.Integers is [{ } integer])
        {
            if (integer.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
            GrayBytes(integer, shift, maximum, output);
        }
        else
        {
            throw new InvalidOperationException("JPEG 2000: the gray8 path was given planes it does not take.");
        }
    }

    /// <summary>The 9/7 plane: round, shift, clamp, and four vectors of samples narrowed to one vector of bytes.</summary>
    internal static void GrayBytes(float[] plane, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            ref var p = ref MemoryMarshal.GetArrayDataReference(plane);
            ref var o = ref MemoryMarshal.GetReference(output);
            var shiftVector = new Vector<float>(shift);
            var upper = new Vector<float>(maximum);
            var width = Vector<float>.Count;

            for (; i <= output.Length - 4 * width; i += 4 * width)
            {
                // floats
                var a = Vector.ConvertToUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)i), shiftVector, upper));
                var b = Vector.ConvertToUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + width)), shiftVector, upper));
                var c = Vector.ConvertToUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + 2 * width)), shiftVector, upper));
                var d = Vector.ConvertToUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + 3 * width)), shiftVector, upper));
                Vector.Narrow(Vector.Narrow(a, b), Vector.Narrow(c, d)).StoreUnsafe(ref o, (nuint)i);
            }
        }

        for (; i < output.Length; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);
    }

    /// <summary>The 5/3 plane: shift, clamp, and four vectors of samples narrowed to one vector of bytes.</summary>
    internal static void GrayBytes(int[] plane, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            ref var p = ref MemoryMarshal.GetArrayDataReference(plane);
            ref var o = ref MemoryMarshal.GetReference(output);
            var shiftVector = new Vector<int>(shift);
            var upper = new Vector<int>(maximum);
            var width = Vector<int>.Count;

            for (; i <= output.Length - 4 * width; i += 4 * width)
            {
                // ints
                var a = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)i), shiftVector, upper));
                var b = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + width)), shiftVector, upper));
                var c = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + 2 * width)), shiftVector, upper));
                var d = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + 3 * width)), shiftVector, upper));
                Vector.Narrow(Vector.Narrow(a, b), Vector.Narrow(c, d)).StoreUnsafe(ref o, (nuint)i);
            }
        }

        for (; i < output.Length; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);
    }
}
