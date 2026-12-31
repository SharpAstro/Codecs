using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SharpAstro.Raster;

/// <summary>
/// Simple RGBA pixel buffer (row-major, 4 bytes per pixel).
/// </summary>
public sealed partial class RgbaImage
{
    public byte[] Pixels { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    // The region every write is clamped to. Defaults to the whole image, which is why a clip costs
    // nothing: each primitive below already tested its bounds against 0/0/Width/Height, and a clip
    // only changes what those four numbers are.
    private int _clipX0, _clipY0, _clipX1, _clipY1;

    // The content→device transform, decomposed to exact integers. A GPU backend folds this into its
    // projection and every vertex follows it for free; there is no projection here, so the mapping has
    // to happen where the pixels are written -- which is affordable only because the transform is
    // CONSTRAINED. A quarter turn maps an axis-aligned rect to an axis-aligned rect, so a rectangle
    // fill stays one rectangle fill, and a glyph blit stays a pixel permutation: no resampling, no
    // holes, and no second buffer.
    //
    // Held as quarter-turns plus an integer offset rather than as a matrix, so the map is exact --
    // every content pixel lands on exactly one device pixel, and text stays on the pixel grid.
    private int _rot;      // clockwise quarter turns, 0..3
    private int _tx, _ty;  // integer translation, applied after the rotation
    private bool _mapped;  // false = identity: every write below takes exactly its original path

    public RgbaImage(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
        ResetClip();
    }

    /// <summary>
    /// Wraps an existing RGBA8 buffer (row-major, 4 bytes per pixel, top-down) without copying it:
    /// the image takes ownership of <paramref name="pixels"/>, so the caller must not keep writing to
    /// it. This is how a decoded image becomes an <see cref="RgbaImage"/> at no cost, e.g. the array
    /// SharpAstro.Png's <c>PngImageDecoder.TryDecodeRgba8</c> returns.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> is not exactly <c>width * height * 4</c> bytes.</exception>
    public RgbaImage(int width, int height, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (pixels.Length != (long)width * height * 4)
            throw new ArgumentException($"Expected {(long)width * height * 4} bytes for {width}x{height} RGBA8, got {pixels.Length}.", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = pixels;
        ResetClip();
    }

    public void Resize(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
        ResetClip();
    }

    /// <summary>
    /// Restricts every subsequent write to the intersection of this rect and the image. Absolute, not
    /// a stack: a second call replaces the first. Nesting is the job of a renderer's clip stack (<c>PushClip</c>) and
    /// it hands this the already-intersected region.
    /// </summary>
    public void SetClip(int x0, int y0, int x1, int y1)
    {
        // Mapped like any other rect: the caller clips in content space, the pixels it guards are in
        // device space. A clip left unmapped would trim the wrong edge of a rotated frame.
        (x0, y0, x1, y1) = MapRect(x0, y0, x1, y1);
        _clipX0 = Math.Clamp(Math.Min(x0, x1), 0, Width);
        _clipY0 = Math.Clamp(Math.Min(y0, y1), 0, Height);
        _clipX1 = Math.Clamp(Math.Max(x0, x1), 0, Width);
        _clipY1 = Math.Clamp(Math.Max(y0, y1), 0, Height);
    }

    /// <summary>
    /// Whether writes are being remapped — false for the identity, where every primitive takes the
    /// same path it always did. Read by the one text path that writes <see cref="Pixels"/> directly
    /// and therefore has to map for itself.
    /// </summary>
    public bool IsContentMapped => _mapped;

    /// <summary>
    /// Sets the content→device transform every subsequent write is mapped through, so a caller can
    /// keep drawing in content coordinates while the finished image comes out rotated — the software
    /// equivalent of folding the transform into a GPU projection. Text turns with everything else,
    /// because a glyph's pixels are mapped individually rather than its box being moved.
    /// <para><b>Scale must be 1.</b> This is the POST-layout application, and a post-layout scale is
    /// the one component that cannot be done here without resampling: it would have to invent pixels a
    /// rotation never does. A transform that should reflow — DPI, zoom — belongs in the measure
    /// context, applied to design units before layout resolves them. That ordering rule is why this
    /// refuses rather than quietly blurring.</para>
    /// </summary>
    /// <exception cref="NotSupportedException">The transform carries a scale other than 1.</exception>
    public void SetContentTransform(ContentTransform transform)
    {
        if (Math.Abs(transform.Scale - 1f) > 1e-6f)
        {
            throw new NotSupportedException(
                $"RgbaImage can apply a rotation and a translation, but not a scale of {transform.Scale}. " +
                "A scale is a reflowing transform and belongs in the measure context, applied to design " +
                "units before layout resolves them — not to the finished pixels.");
        }

        _rot = (int)transform.Rotation & 3;
        _tx = (int)MathF.Round(transform.Tx);
        _ty = (int)MathF.Round(transform.Ty);
        _mapped = _rot != 0 || _tx != 0 || _ty != 0;
    }

    // Content coordinate -> device coordinate, straight off ContentTransform.ToMatrix3x2() with
    // cos/sin reduced to the {-1, 0, 1} a quarter turn allows:
    //   dx = x*cos - y*sin + Tx,  dy = x*sin + y*cos + Ty.
    private (int X, int Y) MapCorner(int x, int y) => _rot switch
    {
        1 => (_tx - y, _ty + x),   // 90° clockwise
        2 => (_tx - x, _ty - y),   // 180°
        3 => (_tx + y, _ty - x),   // 270° clockwise
        _ => (_tx + x, _ty + y),
    };

    /// <summary>
    /// Maps a half-open content rect to the device rect it covers. Both corners are mapped and then
    /// re-sorted, which is what keeps the interval half-open under a reflection: content [x0, x1)
    /// under a 180° turn is (Tx−x1, Tx−x0], and taking min/max turns that back into [Tx−x1, Tx−x0).
    /// </summary>
    public (int X0, int Y0, int X1, int Y1) MapRect(int x0, int y0, int x1, int y1)
    {
        if (!_mapped)
        {
            return (x0, y0, x1, y1);
        }

        var (ax, ay) = MapCorner(x0, y0);
        var (bx, by) = MapCorner(x1, y1);
        return (Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
    }

    /// <summary>
    /// The inverse of <see cref="MapRect"/>: the half-open content rect that lands on a half-open device rect. Lets a
    /// primitive that walks content pixels bound its walk by the clip, which is a device rect.
    /// </summary>
    public (int X0, int Y0, int X1, int Y1) UnmapRect(int x0, int y0, int x1, int y1)
    {
        if (!_mapped)
        {
            return (x0, y0, x1, y1);
        }

        var (ax, ay) = UnmapCorner(x0, y0);
        var (bx, by) = UnmapCorner(x1, y1);
        return (Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
    }

    private (int X, int Y) UnmapCorner(int dx, int dy) => _rot switch
    {
        1 => (dy - _ty, _tx - dx),
        2 => (_tx - dx, _ty - dy),
        3 => (_ty - dy, dx - _tx),
        _ => (dx - _tx, dy - _ty),
    };

    /// <summary>
    /// Maps one content PIXEL to the device pixel it becomes. Distinct from <see cref="MapRect"/> by
    /// exactly the off-by-one that makes rotation look right: a pixel is the box [x, x+1), so under a
    /// 180° turn pixel x becomes device pixel Tx−x−1, not Tx−x. Mapping the box and taking its lower
    /// corner gets that right for all four turns without four special cases.
    /// </summary>
    public (int X, int Y) MapPixel(int x, int y)
    {
        if (!_mapped)
        {
            return (x, y);
        }

        var (mx, my, _, _) = MapRect(x, y, x + 1, y + 1);
        return (mx, my);
    }

    /// <summary>Opens the clip back up to the whole image.</summary>
    public void ResetClip()
    {
        _clipX0 = 0;
        _clipY0 = 0;
        _clipX1 = Width;
        _clipY1 = Height;
    }

    /// <summary>Whether a <see cref="SetClip"/> is narrowing writes right now.</summary>
    public bool IsClipped => _clipX0 != 0 || _clipY0 != 0 || _clipX1 != Width || _clipY1 != Height;

    /// <summary>
    /// The half-open region writes are confined to — the whole image unless <see cref="SetClip"/> has
    /// narrowed it. Exposed for the paths that write <see cref="Pixels"/> directly rather than through
    /// the primitives here; those bypass the clip otherwise, which is how a glyph blit went on painting
    /// outside one while every fill respected it.
    /// </summary>
    public (int X0, int Y0, int X1, int Y1) ClipBounds => (_clipX0, _clipY0, _clipX1, _clipY1);

    public void Clear(RGBAColor32 color)
    {
        var packed = (uint)color.Red | ((uint)color.Green << 8) | ((uint)color.Blue << 16) | ((uint)color.Alpha << 24);
        var span = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Pixels.AsSpan());
        if (!IsClipped)
        {
            span.Fill(packed);
            return;
        }

        // Clipped: clear the clip region only, and still by OVERWRITING -- a clear replaces what is
        // there, where FillRect would blend a translucent colour into it.
        for (var y = _clipY0; y < _clipY1; y++)
        {
            span.Slice(y * Width + _clipX0, _clipX1 - _clipX0).Fill(packed);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void FillRect(int x0, int y0, int x1, int y1, RGBAColor32 color)
    {
        // A quarter turn takes an axis-aligned rect to an axis-aligned rect, so the whole fill below
        // is unchanged -- only the four numbers bounding it move.
        if (_mapped)
        {
            (x0, y0, x1, y1) = MapRect(x0, y0, x1, y1);
        }

        // Clamp to the clip region, which IS the image unless one was set.
        if (x0 < _clipX0) x0 = _clipX0;
        if (y0 < _clipY0) y0 = _clipY0;
        if (x1 > _clipX1) x1 = _clipX1;
        if (y1 > _clipY1) y1 = _clipY1;
        if (x0 >= x1 || y0 >= y1) return;

        var pixels = Pixels;
        var w = Width;
        var a = color.Alpha;

        if (a == 255)
        {
            // Pack RGBA into a single uint32 for fast single-write
            var packed = (uint)color.Red | ((uint)color.Green << 8) | ((uint)color.Blue << 16) | 0xFF000000u;

            // Single-pixel fast path: skip inner loop overhead
            if (x1 - x0 == 1 && y1 - y0 == 1)
            {
                var i = (y0 * w + x0) * 4;
                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref pixels[i], packed);
                return;
            }

            // Opaque span path: cast to uint span and Fill per row (memset-like)
            for (var y = y0; y < y1; y++)
            {
                var byteOffset = (y * w + x0) * 4;
                var spanWidth = x1 - x0;
                System.Runtime.InteropServices.MemoryMarshal
                    .Cast<byte, uint>(pixels.AsSpan(byteOffset, spanWidth * 4))
                    .Fill(packed);
            }
        }
        else if (a > 0)
        {
            // Alpha blend: out = src*a/256 + dst*(256-a)/256
            // SIMD path: process Vector<byte>.Count bytes per iteration (16/32/64 depending on HW).
            // Each pixel is 4 bytes (RGBA), so we blend Count/4 pixels per vector op.
            var spanWidth = x1 - x0;
            var rowBytes = spanWidth * 4;

            // Build source vector: repeated RGBA pattern across the full vector width
            var vecCount = System.Numerics.Vector<byte>.Count;
            Span<byte> srcPattern = stackalloc byte[vecCount];
            for (var j = 0; j < vecCount; j += 4)
            {
                srcPattern[j] = color.Red;
                srcPattern[j + 1] = color.Green;
                srcPattern[j + 2] = color.Blue;
                srcPattern[j + 3] = color.Alpha;
            }
            var srcVec = new System.Numerics.Vector<byte>(srcPattern);

            // Alpha and inverse-alpha as ushort vectors for 16-bit multiply
            // Use (a+1) and (256-a) so that (x*(a+1))>>8 gives correct blend for a=255
            Span<ushort> alphaPattern = stackalloc ushort[System.Numerics.Vector<ushort>.Count];
            Span<ushort> invAlphaPattern = stackalloc ushort[System.Numerics.Vector<ushort>.Count];
            var alpha16 = (ushort)(a + 1);
            var invAlpha16 = (ushort)(256 - a);
            alphaPattern.Fill(alpha16);
            invAlphaPattern.Fill(invAlpha16);
            var alphaVec = new System.Numerics.Vector<ushort>(alphaPattern);
            var invAlphaVec = new System.Numerics.Vector<ushort>(invAlphaPattern);

            for (var y = y0; y < y1; y++)
            {
                var byteOffset = (y * w + x0) * 4;
                var rowSpan = pixels.AsSpan(byteOffset, rowBytes);
                var pos = 0;

                // SIMD loop: blend vecCount bytes at a time
                while (pos + vecCount <= rowBytes)
                {
                    var dstVec = new System.Numerics.Vector<byte>(rowSpan.Slice(pos, vecCount));

                    // Widen src and dst to ushort for 16-bit arithmetic
                    System.Numerics.Vector.Widen(srcVec, out var srcLo, out var srcHi);
                    System.Numerics.Vector.Widen(dstVec, out var dstLo, out var dstHi);

                    // Blend: (src * alpha + dst * invAlpha) >> 8
                    var blendLo = (srcLo * alphaVec + dstLo * invAlphaVec) >>> 8;
                    var blendHi = (srcHi * alphaVec + dstHi * invAlphaVec) >>> 8;

                    // Narrow back to byte
                    var result = System.Numerics.Vector.Narrow(blendLo, blendHi);
                    result.CopyTo(rowSpan.Slice(pos, vecCount));

                    // Fix up alpha channel with Porter-Duff "over" compositing. The SIMD blend above
                    // applied the RGB formula to the alpha byte too, so EVERY alpha lane is wrong and
                    // every one has to be rewritten -- matching BlendPixel, which is the reference.
                    //
                    // This used to be guarded by `if (dstVec[3] != 0xFF)`, which was wrong twice: it
                    // read the alpha of only the FIRST pixel in the vector and applied that verdict to
                    // all Count/4 of them, and when it did skip it left the RGB-formula value behind
                    // rather than the 255 it claimed. Blending 50% white onto opaque black left alpha
                    // at (128*129 + 255*128) >> 8 = 192. It hid because it only shows where a span is
                    // split between the SIMD body and the scalar tail, and where that falls depends on
                    // Vector<byte>.Count -- so the same fill is self-consistent on a 16-byte vector and
                    // visibly seamed on a 32-byte one.
                    for (var k = pos + 3; k < pos + vecCount; k += 4)
                    {
                        var origDa = dstVec[k - pos];
                        rowSpan[k] = (byte)Math.Min(255, a + origDa - (origDa * a >> 8));
                    }

                    pos += vecCount;
                }

                // Scalar tail for remaining pixels
                while (pos + 4 <= rowBytes)
                {
                    BlendPixel(pixels, byteOffset + pos, color.Red, color.Green, color.Blue, a);
                    pos += 4;
                }
            }
        }
    }

    public void DrawHLine(int x0, int x1, int y, RGBAColor32 color)
        => FillRect(x0, y, x1, y + 1, color);

    public void DrawVLine(int x, int y0, int y1, RGBAColor32 color)
        => FillRect(x, y0, x + 1, y1, color);

    public void BlitRgba(int dstX, int dstY, byte[] src, int srcW, int srcH)
        => BlitRgba(dstX, dstY, src, srcW, srcH, opacity: 255);

    /// <summary>
    /// <see cref="BlitRgba(int, int, byte[], int, int)"/> with every source pixel's alpha scaled by
    /// <paramref name="opacity"/>. It is how a COLOUR glyph, which keeps its own RGB and is never tinted,
    /// still fades with the text around it: the rule SdlVulkan.Renderer's <c>tex.frag</c> applies on the GPU
    /// (<c>pc.color.a * texel.a</c>). Without it a label drawn at half alpha kept its emoji at full strength
    /// on this renderer alone.
    /// </summary>
    /// <remarks>A separate overload rather than an optional parameter on the one above, because adding a
    /// parameter to a public method is a binary break for every caller compiled against the old one.</remarks>
    public void BlitRgba(int dstX, int dstY, byte[] src, int srcW, int srcH, byte opacity)
    {
        if (opacity == 0)
        {
            return;
        }

        var pixels = Pixels;
        var w = Width;

        // Under a turn the destination is no longer row-contiguous, so each source pixel is placed
        // individually. That is what rotates the IMAGE rather than just moving its box -- a glyph comes
        // out turned, which is the whole point of applying the transform down here.
        if (_mapped)
        {
            for (var sy = 0; sy < srcH; sy++)
            {
                for (var sx = 0; sx < srcW; sx++)
                {
                    var si = (sy * srcW + sx) * 4;
                    var sa = ScaleAlpha(src[si + 3], opacity);
                    if (sa == 0)
                    {
                        continue;
                    }

                    BlendPixelAt(dstX + sx, dstY + sy,
                        new RGBAColor32(src[si], src[si + 1], src[si + 2], sa));
                }
            }
            return;
        }

        for (var sy = 0; sy < srcH; sy++)
        {
            var dy = dstY + sy;
            if (dy < _clipY0 || dy >= _clipY1) continue;

            var srcRow = sy * srcW * 4;
            var dstRow = dy * w * 4;

            for (var sx = 0; sx < srcW; sx++)
            {
                var dx = dstX + sx;
                if (dx < _clipX0 || dx >= _clipX1) continue;

                var si = srcRow + sx * 4;
                var di = dstRow + dx * 4;
                var sa = ScaleAlpha(src[si + 3], opacity);

                if (sa == 255)
                {
                    pixels[di] = src[si];
                    pixels[di + 1] = src[si + 1];
                    pixels[di + 2] = src[si + 2];
                    pixels[di + 3] = 255;
                }
                else if (sa > 0)
                {
                    BlendPixel(pixels, di, src[si], src[si + 1], src[si + 2], sa);
                }
            }
        }
    }

    // Rounded, and an identity at full opacity, so the one-argument BlitRgba stays byte-identical.
    private static byte ScaleAlpha(byte alpha, byte opacity)
        => opacity == 255 ? alpha : (byte)((alpha * opacity + 127) / 255);

    /// <summary>
    /// Alpha-blends a color onto the pixel at (x, y). Safe for out-of-bounds coordinates, and for
    /// ones outside the current <see cref="SetClip"/>.
    /// </summary>
    public void BlendPixelAt(int x, int y, RGBAColor32 color)
    {
        if (_mapped)
        {
            (x, y) = MapPixel(x, y);
        }

        if (x < _clipX0 || x >= _clipX1 || y < _clipY0 || y >= _clipY1) return;
        var i = (y * Width + x) * 4;
        BlendPixel(Pixels, i, color.Red, color.Green, color.Blue, color.Alpha);
    }

    /// <summary>
    /// Blends <paramref name="color"/> along row <paramref name="y"/> from column <paramref name="x0"/>, each
    /// pixel at the alpha its coverage gives it: <c>color.Alpha</c> times the coverage clamped to 1, rounded,
    /// and nothing where that comes to zero. The same pixels as <see cref="BlendPixelAt"/> called for each,
    /// with the clip and the mapping settled once for the row, and a pixel at full alpha written rather than
    /// blended, which over-compositing makes the same: <see cref="BlendPixel"/> at 255 keeps the source
    /// colour and alpha 255 exactly. <see cref="CoverageMask.FlushTo"/> is the caller; a page of large fills
    /// spent a fifth of its render in the per-pixel checks this hoists.
    /// </summary>
    public void BlendCoverageRow(int y, int x0, ReadOnlySpan<float> coverage, RGBAColor32 color)
    {
        var alpha = color.Alpha;
        if (alpha == 0) return;

        if (_mapped)
        {
            // A quarter turn sends a row to a column: per pixel, through the mapping, as before.
            for (var i = 0; i < coverage.Length; i++)
            {
                var a = CoverageAlpha(alpha, coverage[i]);
                if (a != 0) BlendPixelAt(x0 + i, y, new RGBAColor32(color.Red, color.Green, color.Blue, a));
            }
            return;
        }

        if (y < _clipY0 || y >= _clipY1) return;
        var from = Math.Max(x0, _clipX0);
        var to = Math.Min(x0 + coverage.Length, _clipX1);
        if (from >= to) return;

        var pixels = Pixels;
        var start = y * Width + from;
        var row = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan()).Slice(start, to - from);
        coverage = coverage.Slice(from - x0, to - from);
        var opaque = (uint)color.Red | ((uint)color.Green << 8) | ((uint)color.Blue << 16) | 0xFF000000u;

        for (var i = Vector128.IsHardwareAccelerated ? BlendFours(row, coverage, color, opaque) : 0; i < row.Length; i++)
        {
            var a = CoverageAlpha(alpha, coverage[i]);
            if (a == 0) continue;
            if (a == 255)
            {
                row[i] = opaque;
                continue;
            }
            BlendPixel(pixels, (start + i) * 4, color.Red, color.Green, color.Blue, a);
        }
    }

    /// <summary>
    /// <see cref="BlendCoverageRow"/> four pixels at a time, for as many whole fours as the row has; returns how many
    /// pixels that is. Every pixel gets the bytes that <see cref="CoverageAlpha"/> and <see cref="BlendPixel"/> give
    /// it: the same float product, rounded the same way, and the same integers after it.
    /// </summary>
    private static int BlendFours(Span<uint> row, ReadOnlySpan<float> coverage, RGBAColor32 color, uint opaque)
    {
        ref var pixels = ref MemoryMarshal.GetReference(row);
        ref var covered = ref MemoryMarshal.GetReference(coverage);
        var solid = color.Alpha == 255;
        var alpha = Vector128.Create((float)color.Alpha);
        var source = Vector128.Create(color.Red, color.Green, color.Blue, 0, color.Red, color.Green, color.Blue, 0).AsInt16();

        var i = 0;
        for (; i <= row.Length - 4; i += 4)
        {
            var part = Vector128.LoadUnsafe(ref covered, (nuint)i);
            if (Vector128.LessThanOrEqualAll(part, Vector128<float>.Zero)) continue;
            if (solid && Vector128.GreaterThanOrEqualAll(part, Vector128<float>.One))
            {
                Vector128.Create(opaque).StoreUnsafe(ref pixels, (nuint)i);
                continue;
            }

            // Nothing where there is no coverage or none that is a number, and at most all of it.
            part = Vector128.ConditionalSelect(Vector128.GreaterThan(part, Vector128<float>.Zero), part, Vector128<float>.Zero);
            part = Vector128.ConditionalSelect(Vector128.GreaterThan(part, Vector128<float>.One), Vector128<float>.One, part);
            var alphas = (part * alpha + Vector128.Create(RoundingBias)).AsInt32() & Vector128.Create(0xFF);

            // Each pixel's alpha in all four of its 16-bit lanes.
            alphas |= alphas << 16;
            var under = Vector128.LoadUnsafe(ref pixels, (nuint)i).AsByte();
            var low = Over(source, Vector128.WidenLower(under).AsInt16(), Vector128.Shuffle(alphas, Vector128.Create(0, 0, 1, 1)).AsInt16());
            var high = Over(source, Vector128.WidenUpper(under).AsInt16(), Vector128.Shuffle(alphas, Vector128.Create(2, 2, 3, 3)).AsInt16());
            Vector128.Narrow(low.AsUInt16(), high.AsUInt16()).AsUInt32().StoreUnsafe(ref pixels, (nuint)i);
        }
        return i;
    }

    /// <summary><see cref="BlendPixel"/> on two pixels. The sum of a colour's two products is at most 255 * 257, all that
    /// 16 bits hold, and is shifted as the unsigned number it is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Over(Vector128<short> source, Vector128<short> under, Vector128<short> alpha)
    {
        var colour = (source * (alpha + Vector128<short>.One) + under * (Vector128.Create((short)256) - alpha)) >>> 8;
        var opacity = Vector128.Min(alpha + under - ((under * alpha) >>> 8), Vector128.Create((short)255));
        return Vector128.ConditionalSelect(Vector128.Create(0, 0, 0, -1, 0, 0, 0, -1), opacity, colour);
    }

    /// <summary>
    /// A number from 0 to 255 added to this leaves no bits for a fraction: the sum is rounded to a whole number, to the
    /// even one at a tie, as <see cref="MathF.Round(float)"/> does, and its lowest byte is that number. Rounding itself
    /// is an instruction only on x64 processors with SSE4.1: a program compiled ahead of time for any of them calls a
    /// function for it, for every pixel of every mark.
    /// </summary>
    private const float RoundingBias = 1 << 23;

    /// <summary>The alpha a pixel covered by <paramref name="coverage"/> takes: coverage scales the source
    /// alpha, which is what makes a half-covered pixel a half-strength mark rather than a differently
    /// coloured one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte CoverageAlpha(byte alpha, float coverage)
    {
        if (coverage <= 0f) return 0;
        if (coverage > 1f) coverage = 1f;
        return (byte)BitConverter.SingleToInt32Bits(alpha * coverage + RoundingBias);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void BlendPixel(byte[] pixels, int i, byte sr, byte sg, byte sb, byte sa)
    {
        // Branch-free blend matching the SIMD path.
        // RGB: (src * (a+1) + dst * (256-a)) >> 8
        // Alpha: srcA + dstA - (dstA * srcA >> 8) (standard Porter-Duff "over" compositing)
        var a = sa + 1;
        var inv = 256 - sa;
        pixels[i] = (byte)((sr * a + pixels[i] * inv) >> 8);
        pixels[i + 1] = (byte)((sg * a + pixels[i + 1] * inv) >> 8);
        pixels[i + 2] = (byte)((sb * a + pixels[i + 2] * inv) >> 8);
        pixels[i + 3] = (byte)Math.Min(255, sa + pixels[i + 3] - (pixels[i + 3] * sa >> 8));
    }
}
