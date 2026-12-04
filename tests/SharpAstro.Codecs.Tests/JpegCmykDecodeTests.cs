using SharpAstro.Jpeg;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <c>JpegDecoder.DecodeCmykTo</c> hands back a four-component stream's CMYK samples as libjpeg's <c>JCS_CMYK</c>
/// output gives them, never inverted for the Adobe marker, so a container that takes the samples literally (a PDF)
/// can convert them itself. <c>DecodeTo</c> reads the same samples as Photoshop writes them, inverted, folding K into
/// each ink by <c>Blinn8x8</c>; so the two are tied exactly: DecodeTo's R, G, B are <c>Blinn8x8(C, K)</c>,
/// <c>Blinn8x8(M, K)</c>, <c>Blinn8x8(Y, K)</c> of DecodeCmykTo's samples, at every scale. That holds for a YCCK
/// stream too, whose CMYK is <c>255 - RGB</c> of its YCbCr where DecodeTo folds <c>255 - RGB</c> with K.
/// </summary>
public sealed class JpegCmykDecodeTests
{
    private static readonly JpegScale[] Scales = [JpegScale.Full, JpegScale.Half, JpegScale.Quarter, JpegScale.Eighth];

    [Theory]
    [InlineData(1, 1)]
    [InlineData(17, 9)]
    [InlineData(37, 23)]
    public void TheRgbaDecodeIsTheCmykSamplesFolded(int w, int h)
    {
        var jpeg = JpegDecoderOracleTests.EncodeJpeg(JpegStripDecodeTests.Pattern(w, h), w, h, 88, null, false, false, cmyk: true);
        JpegDecoder.ReadInfo(jpeg).Components.ShouldBe(4);
        foreach (var scale in Scales)
        {
            var (sw, sh) = JpegDecoder.ReadInfo(jpeg).ScaledSize(scale);
            var rgba = new byte[sw * sh * 4];
            var cmyk = new byte[sw * sh * 4];
            JpegDecoder.DecodeTo(jpeg, rgba, scale).ShouldBe((sw, sh));
            JpegDecoder.DecodeCmykTo(jpeg, cmyk, scale).ShouldBe((sw, sh));
            for (var p = 0; p < sw * sh; p++)
            {
                var k = cmyk[p * 4 + 3];
                for (var c = 0; c < 3; c++)
                    rgba[p * 4 + c].ShouldBe(JpegColor.Blinn8x8(cmyk[p * 4 + c], k), $"{w}x{h} {scale} pixel {p} channel {c}");
            }
        }
    }

    /// <summary>Not every stream is CMYK, and a caller that asks for CMYK of one that is not is told so rather
    /// than handed RGBA under the wrong name.</summary>
    [Fact]
    public void AStreamOfThreeComponentsIsRefused()
    {
        var jpeg = JpegDecoderOracleTests.EncodeJpeg(JpegStripDecodeTests.Pattern(8, 8), 8, 8, 88, null);
        Should.Throw<ArgumentException>(() => JpegDecoder.DecodeCmykTo(jpeg, new byte[8 * 8 * 4]));
    }

    [Fact]
    public void ADestinationTooSmallIsRefusedBeforeAnythingIsWritten()
    {
        var jpeg = JpegDecoderOracleTests.EncodeJpeg(JpegStripDecodeTests.Pattern(9, 9), 9, 9, 88, null, false, false, cmyk: true);
        var tooSmall = new byte[9 * 9 * 4 - 1];
        Array.Fill(tooSmall, (byte)0xAB);
        Should.Throw<ArgumentException>(() => JpegDecoder.DecodeCmykTo(jpeg, tooSmall));
        tooSmall.ShouldAllBe(b => b == 0xAB);
    }
}
