namespace SharpAstro.Jbig2;

/// <summary>
/// A bilevel bitmap read a pixel at a time, white (0) outside it, which is what the per-pixel context functions of the
/// generic and refinement templates need. The decoder's bitmaps are <see cref="Jbig2PackedBitmap"/>; the tests also read
/// a byte-a-pixel raster through this.
/// </summary>
internal interface IJbig2Pixels
{
    /// <summary>The pixel at (<paramref name="x"/>, <paramref name="y"/>), 1 for black, 0 for white and outside.</summary>
    int Get(int x, int y);
}
