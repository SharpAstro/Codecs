namespace SharpAstro.Jbig2;

/// <summary>
/// A JBIG2 bilevel bitmap at one byte a pixel holding 0 or 1, <b>1 = black</b>: the raster the test builders and the
/// per-pixel references use. The decoder itself stores <see cref="Jbig2PackedBitmap"/> only (Codecs #143).
/// </summary>
internal sealed class Jbig2Bitmap : IJbig2Pixels
{
    /// <param name="width">Pixel width (&gt; 0).</param>
    /// <param name="height">Pixel height (&gt; 0).</param>
    /// <param name="fill">Initial value for every pixel: 0 (white) or 1 (black).</param>
    public Jbig2Bitmap(int width, int height, byte fill = 0)
    {
        Jbig2Limits.CheckBitmap(width, height);

        Width = width;
        Height = height;
        Data = new byte[checked(width * height)];
        if (fill != 0) Data.AsSpan().Fill(1);
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Row-major pixels, one byte each, 0 (white) or 1 (black).</summary>
    public byte[] Data { get; }

    /// <summary>Reads a pixel, returning 0 for any coordinate outside the bitmap (T.88 §6.2.5.2).</summary>
    public int Get(int x, int y) =>
        (uint)x < (uint)Width && (uint)y < (uint)Height ? Data[y * Width + x] : 0;

    /// <summary>
    /// Merges <paramref name="source"/> into this bitmap with its top-left corner at (<paramref name="x0"/>,
    /// <paramref name="y0"/>), a pixel at a time, clipping what falls outside.
    /// </summary>
    public void Combine(Jbig2Bitmap source, int x0, int y0, CombinationOperator op)
    {
        for (var sy = 0; sy < source.Height; sy++)
        {
            var y = y0 + (long)sy;
            if (y < 0 || y >= Height) continue;

            for (var sx = 0; sx < source.Width; sx++)
            {
                var x = x0 + (long)sx;
                if (x < 0 || x >= Width) continue;

                ref var d = ref Data[y * Width + x];
                var s = source.Data[sy * source.Width + sx];
                d = op switch
                {
                    CombinationOperator.Or => (byte)(d | s),
                    CombinationOperator.And => (byte)(d & s),
                    CombinationOperator.Xor => (byte)(d ^ s),
                    CombinationOperator.Xnor => (byte)(d == s ? 1 : 0),
                    _ => s,
                };
            }
        }
    }
}

/// <summary>Between the test raster and the decoder's packed bitmap.</summary>
internal static class Jbig2BitmapConversions
{
    public static Jbig2PackedBitmap Pack(this Jbig2Bitmap source)
    {
        var packed = new Jbig2PackedBitmap(source.Width, source.Height);
        for (var y = 0; y < source.Height; y++)
            packed.PackRow(y, source.Data.AsSpan(y * source.Width, source.Width));
        return packed;
    }

    public static byte[] ToBytes(this Jbig2PackedBitmap packed)
    {
        var bytes = new byte[packed.Width * packed.Height];
        for (var y = 0; y < packed.Height; y++)
            packed.UnpackRow(y, 0, bytes.AsSpan(y * packed.Width, packed.Width));
        return bytes;
    }
}
