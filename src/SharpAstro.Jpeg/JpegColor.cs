using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpAstro.Jpeg;

/// <summary>
/// Colour-conversion row kernels — 1:1 ports of stb_image's fixed-point
/// <c>stbi__YCbCr_to_RGB_row</c> (CCIR 601 coefficients in 12.4-shifted-to-20
/// fixed point) and the Blinn 8×8 byte multiply used for Adobe CMYK / YCCK.
/// </summary>
internal static class JpegColor
{
    /// <summary>Converts one row of Y/Cb/Cr samples to packed RGBA (alpha = 255).</summary>
    public static void YCbCrToRgbaRow(Span<byte> dst, ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, int count)
    {
        var done = Vector128.IsHardwareAccelerated ? YCbCrToRgbaVectors(dst, y, cb, cr, count) : 0;
        var o = done * 4;
        for (var i = done; i < count; ++i)
        {
            var yFixed = (y[i] << 20) + (1 << 19);
            var crv = cr[i] - 128;
            var cbv = cb[i] - 128;
            var r = yFixed + crv * ((int)(1.40200f * 4096.0f + 0.5f) << 8);
            var g = yFixed + crv * -((int)(0.71414f * 4096.0f + 0.5f) << 8) +
                    ((cbv * -((int)(0.34414f * 4096.0f + 0.5f) << 8)) & unchecked((int)0xffff0000));
            var b = yFixed + cbv * ((int)(1.77200f * 4096.0f + 0.5f) << 8);
            r >>= 20;
            g >>= 20;
            b >>= 20;
            if ((uint)r > 255)
                r = r < 0 ? 0 : 255;
            if ((uint)g > 255)
                g = g < 0 ? 0 : 255;
            if ((uint)b > 255)
                b = b < 0 ? 0 : 255;

            dst[o + 0] = (byte)r;
            dst[o + 1] = (byte)g;
            dst[o + 2] = (byte)b;
            dst[o + 3] = 255;
            o += 4;
        }
    }

    /// <summary>
    /// <see cref="YCbCrToRgbaRow"/> sixteen pixels at a time, in the same fixed point: each byte widened to a 32-bit
    /// lane, the same products, the same mask on the green chroma term, the same shift and clamp, then one pixel a lane
    /// packed as R | G &lt;&lt; 8 | B &lt;&lt; 16 | 0xFF &lt;&lt; 24, which is the RGBA byte order on a little-endian machine.
    /// Returns the pixels done; the caller finishes the row with the scalar loop.
    /// </summary>
    private static int YCbCrToRgbaVectors(Span<byte> dst, ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr, int count)
    {
        if (!BitConverter.IsLittleEndian) return 0;
        var n = Math.Min(count, Math.Min(y.Length, Math.Min(cb.Length, cr.Length)));
        n = Math.Min(n, dst.Length / 4);
        var blocks = n / 16;
        if (blocks == 0) return 0;

        var output = MemoryMarshal.Cast<byte, int>(dst);
        for (var b = 0; b < blocks; b++)
        {
            var at = b * 16;
            var (y0, y1) = Vector128.Widen(Vector128.Create(y.Slice(at, 16)));
            var (cb0, cb1) = Vector128.Widen(Vector128.Create(cb.Slice(at, 16)));
            var (cr0, cr1) = Vector128.Widen(Vector128.Create(cr.Slice(at, 16)));
            var (y00, y01) = Vector128.Widen(y0);
            var (y10, y11) = Vector128.Widen(y1);
            var (cb00, cb01) = Vector128.Widen(cb0);
            var (cb10, cb11) = Vector128.Widen(cb1);
            var (cr00, cr01) = Vector128.Widen(cr0);
            var (cr10, cr11) = Vector128.Widen(cr1);
            Quarter(y00, cb00, cr00).CopyTo(output.Slice(at, 4));
            Quarter(y01, cb01, cr01).CopyTo(output.Slice(at + 4, 4));
            Quarter(y10, cb10, cr10).CopyTo(output.Slice(at + 8, 4));
            Quarter(y11, cb11, cr11).CopyTo(output.Slice(at + 12, 4));
        }
        return blocks * 16;
    }

    /// <summary>Four pixels of <see cref="YCbCrToRgbaVectors"/>: the scalar loop's arithmetic, a pixel a lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Quarter(Vector128<uint> yq, Vector128<uint> cbq, Vector128<uint> crq)
    {
        var yFixed = (yq.AsInt32() << 20) + Vector128.Create(1 << 19);
        var crc = crq.AsInt32() - Vector128.Create(128);
        var cbc = cbq.AsInt32() - Vector128.Create(128);
        var r = Vector128.ShiftRightArithmetic(yFixed + crc * Vector128.Create((int)(1.40200f * 4096.0f + 0.5f) << 8), 20);
        var g = Vector128.ShiftRightArithmetic(yFixed + crc * Vector128.Create(-((int)(0.71414f * 4096.0f + 0.5f) << 8))
            + ((cbc * Vector128.Create(-((int)(0.34414f * 4096.0f + 0.5f) << 8))) & Vector128.Create(unchecked((int)0xffff0000))), 20);
        var b = Vector128.ShiftRightArithmetic(yFixed + cbc * Vector128.Create((int)(1.77200f * 4096.0f + 0.5f) << 8), 20);
        var max = Vector128.Create(255);
        r = Vector128.Min(Vector128.Max(r, Vector128<int>.Zero), max);
        g = Vector128.Min(Vector128.Max(g, Vector128<int>.Zero), max);
        b = Vector128.Min(Vector128.Max(b, Vector128<int>.Zero), max);
        return r | (g << 8) | (b << 16) | Vector128.Create(unchecked((int)0xFF000000));
    }

    /// <summary>
    /// Blinn's accurate byte multiply: round(x * y / 255) without a divide.
    /// Used to fold the K plane into CMY (and the alpha-style inversion for YCCK).
    /// </summary>
    public static byte Blinn8x8(byte x, byte y)
    {
        var t = (uint)(x * y + 128);
        return (byte)((t + (t >> 8)) >> 8);
    }
}
