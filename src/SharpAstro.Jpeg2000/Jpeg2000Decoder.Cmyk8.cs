using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SharpAstro.Jpeg2000;

/// <summary>An image <see cref="Jpeg2000Decoder.DecodeCmyk8(ReadOnlySpan{byte}, int)"/> decoded straight to four 8-bit components.</summary>
/// <param name="Width">Pixels across, at the reduction asked for.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Cmyk">
/// Row-major pixels, four bytes each: components 0, 1, 2 and 3 in codestream order, as coded. Nothing is inverted
/// and no colour is converted: what the components mean is the PDF's <c>/ColorSpace</c> or the JP2 <c>colr</c> box.
/// </param>
public sealed record Jpeg2000Cmyk8(int Width, int Height, byte[] Cmyk);

public static partial class Jpeg2000Decoder
{
    /// <summary>
    /// Decodes an image of four 8-bit components (the CMYK a PDF's <c>/JPXDecode</c> carries) straight to four bytes a
    /// pixel at <paramref name="reduce"/> levels down (as <see cref="Decode(ReadOnlySpan{byte}, int)"/>), or gives null (also for components that mix 5/3 and 9/7)
    /// for any other image, decided from the header before anything is decoded.
    /// <para>
    /// The bytes are what <see cref="Decode(ReadOnlySpan{byte}, int)"/>'s samples give as bytes, one for one, a
    /// colour transform on components 0 to 2 undone as there. Each sample is rounded, shifted and clamped from the
    /// wavelet's planes and written in one pass, so there is no interleaved <see cref="ushort"/> array (eight bytes a
    /// pixel). Four bytes a pixel is RGBA's size, so a caller can convert to RGBA in place, with no second array.
    /// No inversion and no ICC profile is applied; the colour conversion is the caller's.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    public static Jpeg2000Cmyk8? DecodeCmyk8(ReadOnlySpan<byte> data, int reduce) => DecodeCmyk8(data, reduce, scratch: null);

    /// <summary>
    /// As <see cref="DecodeCmyk8(ReadOnlySpan{byte}, int)"/>, taking its large arrays from <paramref name="scratch"/>
    /// and leaving them there for the next decode (see <see cref="Jpeg2000Scratch"/>). The bytes are the same, one for
    /// one; null is the same as the overload without it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reduce"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, truncated or over the resource limits.</exception>
    /// <exception cref="NotSupportedException">It is well-formed but uses a feature this decoder does not implement.</exception>
    /// <exception cref="InvalidOperationException">Another decode is using <paramref name="scratch"/>.</exception>
    public static Jpeg2000Cmyk8? DecodeCmyk8(ReadOnlySpan<byte> data, int reduce, Jpeg2000Scratch? scratch)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reduce);
        using var lease = new ScratchLease(scratch);

        var codestream = data;
        if (Jp2Reader.LooksLikeJp2(data))
        {
            var layout = Jp2Reader.Read(data);
            codestream = data.Slice(layout.CodestreamStart, layout.CodestreamLength);
        }

        // Decided from the header, before a coded byte is decoded.
        var header = CodestreamReader.Read(codestream);
        var components = header.Siz.Components;
        if (components.Length != 4 || components[0].BitDepth != 8) return null;

        // A tile's planes are all integers or all floats, as for RGBA8.
        if (!EachTileSharesAWavelet(header)) return null;
        if (header.Tiles.Length > 1)
        {
            var (image, capped) = TiledImage(header, reduce);
            var tiled = new byte[checked(image.Width * image.Height * 4)];
            DecodeTiles(codestream, header, capped, image, 4, WriteCmyk8, tiled, deferIct: false, kept: lease.Arrays);
            return new Jpeg2000Cmyk8(image.Width, image.Height, tiled);
        }

        var planes = DecodePlanes(codestream, header, reduce, stats: null, tHeader: 0, deferIct: false, lease.Arrays);

        // Every byte is written below, so the array need not be zeroed first.
        var pixels = checked((int)planes.Bounds.Area);
        var cmyk = GC.AllocateUninitializedArray<byte>(checked(pixels * 4));
        WriteCmyk8(planes, cmyk);
        if (lease.Arrays is { } kept) GiveBack(planes, kept);
        return new Jpeg2000Cmyk8(planes.Bounds.Width, planes.Bounds.Height, cmyk);
    }

    /// <summary>
    /// Four planes as one 32-bit word a pixel, through <see cref="PixelLevel"/>: <paramref name="destination"/> holds
    /// four bytes for each pixel of the image, and only that many samples are read, since a scratch's plane may be longer.
    /// </summary>
    internal static void WriteCmyk8(Planes planes, Span<byte> destination)
    {
        var shift = 1 << (planes.BitDepth - 1);
        var maximum = (1 << planes.BitDepth) - 1;
        var pixels = checked((int)planes.Bounds.Area);
        var output = destination[..checked(pixels * 4)];
        if (planes.Reals is [{ } r0, { } r1, { } r2, { } r3])
        {
            foreach (var plane in new[] { r0, r1, r2, r3 })
            {
                if (plane.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
            }

            CmykFromReals(r0, r1, r2, r3, shift, maximum, output);
        }
        else if (planes.Integers is [{ } i0, { } i1, { } i2, { } i3])
        {
            foreach (var plane in new[] { i0, i1, i2, i3 })
            {
                if (plane.Length < pixels) throw new InvalidDataException("JPEG 2000: a component's samples do not cover the image.");
            }

            CmykFromIntegers(i0, i1, i2, i3, shift, maximum, output);
        }
        else
        {
            throw new InvalidOperationException("JPEG 2000: the CMYK8 path was given planes it does not take.");
        }
    }

    internal static void CmykFromReals(
        float[] p0, float[] p1, float[] p2, float[] p3, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var a = ref MemoryMarshal.GetArrayDataReference(p0);
            ref var b = ref MemoryMarshal.GetArrayDataReference(p1);
            ref var c = ref MemoryMarshal.GetArrayDataReference(p2);
            ref var d = ref MemoryMarshal.GetArrayDataReference(p3);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<float>(shift);
            var upper = new Vector<float>(maximum);

            for (; i <= words.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                (Level(Vector.LoadUnsafe(ref a, (nuint)i))
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref b, (nuint)i)), 8)
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref c, (nuint)i)), 16)
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref d, (nuint)i)), 24)).StoreUnsafe(ref o, (nuint)i);
            }

            Vector<uint> Level(Vector<float> samples) =>
                Vector.ConvertToUInt32(PixelLevel.Level(samples, shiftVector, upper));
        }

        for (; i < output.Length / 4; i++)
        {
            var o = i * 4;
            output[o] = Level(p0[i], shift, maximum);
            output[o + 1] = Level(p1[i], shift, maximum);
            output[o + 2] = Level(p2[i], shift, maximum);
            output[o + 3] = Level(p3[i], shift, maximum);
        }
    }

    internal static void CmykFromIntegers(
        int[] p0, int[] p1, int[] p2, int[] p3, int shift, int maximum, Span<byte> output)
    {
        var i = 0;
        if (PixelsAsWords)
        {
            var words = MemoryMarshal.Cast<byte, uint>(output);
            ref var a = ref MemoryMarshal.GetArrayDataReference(p0);
            ref var b = ref MemoryMarshal.GetArrayDataReference(p1);
            ref var c = ref MemoryMarshal.GetArrayDataReference(p2);
            ref var d = ref MemoryMarshal.GetArrayDataReference(p3);
            ref var o = ref MemoryMarshal.GetReference(words);
            var shiftVector = new Vector<int>(shift);
            var upper = new Vector<int>(maximum);

            for (; i <= words.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                (Level(Vector.LoadUnsafe(ref a, (nuint)i))
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref b, (nuint)i)), 8)
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref c, (nuint)i)), 16)
                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref d, (nuint)i)), 24)).StoreUnsafe(ref o, (nuint)i);
            }

            Vector<uint> Level(Vector<int> samples) =>
                Vector.AsVectorUInt32(PixelLevel.Level(samples, shiftVector, upper));
        }

        for (; i < output.Length / 4; i++)
        {
            var o = i * 4;
            output[o] = Level(p0[i], shift, maximum);
            output[o + 1] = Level(p1[i], shift, maximum);
            output[o + 2] = Level(p2[i], shift, maximum);
            output[o + 3] = Level(p3[i], shift, maximum);
        }
    }
}
