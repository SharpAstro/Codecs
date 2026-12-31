using SharpAstro.Jpeg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="JpegIdct.Idct8x8"/> dispatches to a <c>Vector128</c> kernel wherever the
/// hardware supports it, which is everywhere this ships in practice — so the
/// StbImageSharp golden digests (<c>jpeg-oracle-golden.tsv</c>) only ever exercise
/// <em>one</em> of the two paths on any given machine, and the scalar fallback could rot
/// undetected (or, worse, the digests could be pinning a SIMD path that silently diverged
/// from the reference kernel it claims to reproduce).
///
/// <para>These tests drive both kernels directly and demand byte-for-byte equality. The
/// SIMD path stays in int32 lanes precisely so this can be exact rather than tolerant:
/// there is no "close enough" acceptable here.</para>
///
/// <para>The reduced transforms of the scaled decode are held the same way: the loop
/// (<see cref="JpegIdct.IdctReducedScalar"/>), the kernel for that size
/// (<see cref="JpegIdct.Idct4x4"/> or <see cref="JpegIdct.Idct2x2"/>) and
/// <see cref="JpegIdct.IdctReduced"/> itself, which dispatches between them, must write the
/// same bytes for b = 4 and b = 2.</para>
/// </summary>
public sealed class JpegIdctEquivalenceTests
{
    private const int Stride = 8;

    private static void BothAgree(short[] block, string because)
    {
        block.Length.ShouldBe(64);
        var scalar = new byte[64];
        var simd = new byte[64];

        JpegIdct.Idct8x8Scalar(scalar, 0, Stride, block);
        JpegIdct.Idct8x8Simd(simd, 0, Stride, block);

        for (var i = 0; i < 64; i++)
        {
            simd[i].ShouldBe(scalar[i],
                $"{because}: mismatch at sample {i} (row {i / 8}, col {i % 8}) — scalar={scalar[i]}, simd={simd[i]}");
        }
    }

    [Fact]
    public void DcOnly_TakesTheShortcutInBothPaths()
    {
        // Fires the all-AC-zero path in the scalar kernel (per column) and in the SIMD
        // kernel (per group of four) simultaneously — the one case where the two
        // shortcut granularities coincide.
        foreach (var dc in new short[] { 0, 1, -1, 255, -255, 1024, -1024, short.MaxValue, short.MinValue })
        {
            var block = new short[64];
            block[0] = dc;
            BothAgree(block, $"DC-only block, dc={dc}");
        }
    }

    [Fact]
    public void SingleCoefficient_AtEveryPosition()
    {
        // Isolates each basis function, and (because only one column is non-zero) puts
        // the two kernels' shortcut granularities maximally out of step: the scalar
        // takes the shortcut for 7 of 8 columns, the SIMD path for at most one group.
        for (var pos = 0; pos < 64; pos++)
        {
            foreach (var v in new short[] { 1, -1, 512, -512 })
            {
                var block = new short[64];
                block[0] = 64;
                block[pos] = v;
                BothAgree(block, $"single coefficient {v} at position {pos}");
            }
        }
    }

    [Fact]
    public void ClampBoundaries_AtBothEnds()
    {
        // Large low-frequency coefficients drive samples past 0 and 255 so the branchy
        // scalar Clamp and the branchless Vector128.Min/Max have to agree at the rails.
        foreach (var scale in new short[] { 4000, -4000, 16000, -16000 })
        {
            var block = new short[64];
            block[0] = scale;
            block[1] = (short)(-scale / 2);
            block[8] = (short)(scale / 3);
            block[9] = (short)(-scale / 5);
            BothAgree(block, $"clamp boundary sweep, scale={scale}");
        }
    }

    [Fact]
    public void ExtremeCoefficients_OverflowIdenticallyInBothPaths()
    {
        // short.MinValue/MaxValue coefficients can overflow the int32 intermediates. That
        // is fine and deliberately untested for "correctness" — what matters is that both
        // kernels overflow the SAME way, which they do because the SIMD path keeps int32
        // lanes and the identical operation order rather than packing 16-bit lanes.
        var rnd = new Random(4242);
        for (var iter = 0; iter < 200; iter++)
        {
            var block = new short[64];
            for (var i = 0; i < 64; i++)
                block[i] = (short)(rnd.Next(2) == 0 ? short.MinValue + rnd.Next(64) : short.MaxValue - rnd.Next(64));
            BothAgree(block, $"extreme-coefficient block, iteration {iter}");
        }
    }

    [Fact]
    public void RandomBlocks_AcrossRealisticSparsity()
    {
        // Zigzag-clustered AC, which is what real quantized JPEG blocks look like: the
        // sparsity level decides how often each kernel's all-zero shortcut fires, so
        // sweeping it covers the interesting divergence between the two granularities.
        int[] zigzag =
        [
             0,  1,  8, 16,  9,  2,  3, 10, 17, 24, 32, 25, 18, 11,  4,  5,
            12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13,  6,  7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
        ];

        var rnd = new Random(1337);
        foreach (var lastNonZero in new[] { 1, 3, 6, 12, 20, 32, 45, 63 })
        {
            for (var iter = 0; iter < 60; iter++)
            {
                var block = new short[64];
                block[0] = (short)rnd.Next(-2048, 2048);
                for (var k = 1; k <= lastNonZero; k++)
                {
                    if (rnd.Next(100) < 70)
                        block[zigzag[k]] = (short)rnd.Next(-400, 400);
                }

                BothAgree(block, $"random block, lastNonZero={lastNonZero}, iteration={iter}");
            }
        }
    }

    [Fact]
    public void WritesRespectOffsetAndStride()
    {
        // The SIMD row pass scatters by stride rather than writing contiguous rows, so a
        // non-trivial offset/stride is where an indexing slip would show up — and it must
        // not touch anything outside its 8x8 window.
        var rnd = new Random(5150);
        var block = new short[64];
        for (var i = 0; i < 16; i++)
            block[i] = (short)rnd.Next(-500, 500);

        const int stride = 37;
        const int offset = 11;
        var scalar = new byte[stride * 8 + offset];
        var simd = new byte[stride * 8 + offset];
        Array.Fill(scalar, (byte)0xAB);
        Array.Fill(simd, (byte)0xAB);

        JpegIdct.Idct8x8Scalar(scalar, offset, stride, block);
        JpegIdct.Idct8x8Simd(simd, offset, stride, block);

        simd.ShouldBe(scalar);

        // The untouched guard bytes must survive in both.
        for (var row = 0; row < 8; row++)
        {
            for (var k = 8; k < stride && offset + row * stride + k < simd.Length; k++)
                simd[offset + row * stride + k].ShouldBe((byte)0xAB, $"row {row} column {k} should be untouched");
        }
    }

    private const int ReducedStride = 4;

    /// <summary>
    /// Runs the loop, the kernel and the dispatcher over one block and compares them. The
    /// message is only built on a mismatch: the random sweeps call this tens of thousands of times.
    /// </summary>
    private static void ReducedAgree(
        ReadOnlySpan<short> block, int b, string what, int number,
        byte[] loop, byte[] kernel, byte[] dispatched, int offset = 0, int stride = ReducedStride)
    {
        JpegIdct.IdctReducedScalar(loop, offset, stride, block, b);
        if (b == 4)
            JpegIdct.Idct4x4(kernel, offset, stride, block);
        else
            JpegIdct.Idct2x2(kernel, offset, stride, block);
        JpegIdct.IdctReduced(dispatched, offset, stride, block, b);

        if (!loop.AsSpan().SequenceEqual(kernel))
            Assert.Fail($"b={b}, {what} {number}: kernel [{string.Join(",", kernel)}] != loop [{string.Join(",", loop)}]");
        if (!loop.AsSpan().SequenceEqual(dispatched))
            Assert.Fail($"b={b}, {what} {number}: IdctReduced [{string.Join(",", dispatched)}] != loop [{string.Join(",", loop)}]");
    }

    private static void ReducedAgree(ReadOnlySpan<short> block, int b, string what, int number)
        => ReducedAgree(block, b, what, number, new byte[16], new byte[16], new byte[16]);

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void Reduced_DcOnly(int b)
    {
        var block = new short[64];
        foreach (var dc in new short[] { 0, 1, -1, 4, -4, 255, -255, 1020, -1024, 2047, short.MaxValue, short.MinValue })
        {
            block[0] = dc;
            ReducedAgree(block, b, "DC", dc);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void Reduced_SingleCoefficient_AtEveryPosition(int b)
    {
        for (var pos = 0; pos < 64; pos++)
        {
            foreach (var v in new short[] { 1, -1, 512, -512, short.MaxValue, short.MinValue })
            {
                var block = new short[64];
                block[pos] = v;
                ReducedAgree(block, b, $"coefficient {v} at position", pos);

                // Only the top-left b x b coefficients reach the output.
                if (pos % 8 >= b || pos / 8 >= b)
                {
                    var samples = new byte[b * b];
                    JpegIdct.IdctReduced(samples, 0, b, block, b);
                    samples.ShouldAllBe(s => s == 128, $"b={b}, position {pos} is outside the block read");
                }
            }
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void Reduced_ClampBoundaries_AtBothEnds(int b)
    {
        // Every DC step across both rails, then the same with AC terms pulling samples apart.
        var block = new short[64];
        for (var dc = -1100; dc <= 1100; dc++)
        {
            block[0] = (short)dc;
            ReducedAgree(block, b, "clamp DC", dc);
        }

        foreach (var scale in new short[] { 1000, -1000, 4000, -4000, 16000, -16000 })
        {
            block = new short[64];
            block[0] = scale;
            block[1] = (short)(-scale / 2);
            block[8] = (short)(scale / 3);
            block[9] = (short)(-scale / 5);
            ReducedAgree(block, b, "clamp scale", scale);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void Reduced_ExtremeCoefficients(int b)
    {
        // Far outside the byte range on both sides, where the kernel's saturating narrows
        // have to agree with Clamp.
        var rnd = new Random(2468);
        var block = new short[64];
        for (var iter = 0; iter < 2000; iter++)
        {
            for (var i = 0; i < 64; i++)
                block[i] = (short)(rnd.Next(2) == 0 ? short.MinValue + rnd.Next(64) : short.MaxValue - rnd.Next(64));
            ReducedAgree(block, b, "extreme block", iter);
        }
    }

    [Theory]
    [InlineData(4, short.MinValue, short.MaxValue)]
    [InlineData(2, short.MinValue, short.MaxValue)]
    [InlineData(4, -300, 300)]
    [InlineData(2, -300, 300)]
    public void Reduced_RandomBlocks(int b, int low, int high)
    {
        // Over the whole short range nearly every sample clamps; the small range is the one
        // that exercises the rounding of samples inside 0..255.
        var rnd = new Random(8086);
        var block = new short[64];
        byte[] loop = new byte[16], kernel = new byte[16], dispatched = new byte[16];
        for (var iter = 0; iter < 20_000; iter++)
        {
            for (var i = 0; i < 64; i++)
                block[i] = (short)rnd.Next(low, high + 1);
            ReducedAgree(block, b, "random block", iter, loop, kernel, dispatched);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public void Reduced_WritesRespectOffsetAndStride(int b)
    {
        const int stride = 37;
        const int offset = 11;
        var rnd = new Random(5150);
        var block = new short[64];
        for (var i = 0; i < 64; i++)
            block[i] = (short)rnd.Next(-500, 500);

        // The last row ends at the last sample written, so a write past it throws or shows.
        var length = offset + (b - 1) * stride + b;
        var loop = new byte[length + 8];
        var kernel = new byte[length + 8];
        var dispatched = new byte[length + 8];
        Array.Fill(loop, (byte)0xAB);
        Array.Fill(kernel, (byte)0xAB);
        Array.Fill(dispatched, (byte)0xAB);

        ReducedAgree(block, b, "offset and stride", 0, loop, kernel, dispatched, offset, stride);

        for (var i = 0; i < loop.Length; i++)
        {
            var at = i - offset;
            var inside = at >= 0 && at / stride < b && at % stride < b;
            if (!inside)
                loop[i].ShouldBe((byte)0xAB, $"b={b}: byte {i} is outside the tile");
        }
    }

    /// <summary>
    /// A sample is cut to a whole number where it used to be floored. The two part below 0 only, and there both are
    /// clamped to 0. The reduced transforms' loop and kernels all go through this, so none of them can show it.
    /// </summary>
    [Fact]
    public void Reduced_ASampleIsWhatItsFloorWas()
    {
        for (var i = -4000; i <= 4000; i++)
        {
            foreach (var v in (float[])[i / 8f, MathF.BitIncrement(i / 8f), MathF.BitDecrement(i / 8f), i / 8f + 0.03f, i * 131.07f])
            {
                var floored = (byte)Math.Clamp((int)MathF.Floor(v + 128.5f), 0, 255);
                if (JpegIdct.Sample(v) != floored) JpegIdct.Sample(v).ShouldBe(floored, $"the sample of {v:R}");
            }
        }
    }

    [Fact]
    public void Idct4x4_RefusesSpansItCannotRead()
    {
        // The kernel loads and stores unchecked after these two checks.
        Should.Throw<IndexOutOfRangeException>(() => JpegIdct.Idct4x4(new byte[16], 0, 4, new short[63]));
        Should.Throw<ArgumentOutOfRangeException>(() => JpegIdct.Idct4x4(new byte[15], 0, 4, new short[64]));
        Should.Throw<ArgumentOutOfRangeException>(() => JpegIdct.Idct4x4(new byte[16], 1, 4, new short[64]));
    }
}
