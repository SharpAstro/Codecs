using System.Diagnostics.CodeAnalysis;
using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg;
using SharpAstro.Png;
using SharpAstro.Raster;
using Shouldly;

namespace SharpAstro.Codecs.Tests;

/// <summary>
/// <see cref="RgbaImage.TryDecode{TDecoder}"/> decodes straight into an image's own pixels. Held here against the
/// facade's own two-step path (read the size, decode into a buffer) for one codec's decoder and for
/// <see cref="AnyImageDecoder"/>, and for what it must refuse before allocating anything.
/// </summary>
public sealed class RgbaImageDecodeTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public void OneCodecsDecoder_GivesWhatTheFacadeDecodes()
    {
        var png = Png(37, 11);

        RgbaImage.TryDecode<PngImageDecoder>(png, out var image).ShouldBeTrue();

        (image.Width, image.Height).ShouldBe((37, 11));
        image.Pixels.ShouldBe(FacadeRgba8(png));
    }

    [Fact]
    public void AnyImageDecoder_TakesWhateverTheBytesAre()
    {
        var png = Png(5, 9);
        var jpeg = File.ReadAllBytes(Path.Combine(Fixtures, "DockPanes.jpg"));

        RgbaImage.TryDecode<AnyImageDecoder>(png, out var fromPng).ShouldBeTrue();
        RgbaImage.TryDecode<AnyImageDecoder>(jpeg, out var fromJpeg).ShouldBeTrue();

        fromPng.Pixels.ShouldBe(FacadeRgba8(png));
        fromJpeg.Pixels.ShouldBe(FacadeRgba8(jpeg));
        ImageCodecs.TryReadInfo(jpeg, out var info).ShouldBeTrue();
        (fromJpeg.Width, fromJpeg.Height).ShouldBe((info.Width, info.Height));
    }

    [Fact]
    public void BytesNoDecoderClaims_AreRefused()
    {
        byte[] noise = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

        RgbaImage.TryDecode<AnyImageDecoder>(noise, out var any).ShouldBeFalse();
        RgbaImage.TryDecode<JpegImageDecoder>(Png(2, 2), out var jpeg).ShouldBeFalse();

        any.ShouldBeNull();
        jpeg.ShouldBeNull();
    }

    [Fact]
    public void AHeaderNamingMoreThanOneArrayHolds_IsRefusedBeforeAllocating()
    {
        // 50000 x 50000 x 4 bytes is past Array.MaxLength; the decoder would be asked for nothing.
        HugeDecoder.DecodeCalls = 0;

        RgbaImage.TryDecode<HugeDecoder>([0], out var image).ShouldBeFalse();

        image.ShouldBeNull();
        HugeDecoder.DecodeCalls.ShouldBe(0);
    }

    [Fact]
    public void APayloadThatDoesNotDecode_IsRefused()
    {
        var png = Png(8, 8);
        var truncated = png.AsSpan(0, png.Length / 2).ToArray();

        RgbaImage.TryDecode<PngImageDecoder>(truncated, out var image).ShouldBeFalse();

        image.ShouldBeNull();
    }

    [Fact]
    public void AnyImageDecoder_SniffsAsFarAsTheHungriestCodec()
    {
        // HEIF looks furthest into a stream's leading bytes (64); TGA's header and footer are less.
        AnyImageDecoder.SignatureLength.ShouldBeGreaterThanOrEqualTo(64);
        AnyImageDecoder.SignatureLength.ShouldBeGreaterThanOrEqualTo(SharpAstro.Tga.TgaImageDecoder.SignatureLength);
    }

    private static byte[] Png(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i * 37 + 11);
        return PngWriter.Encode(rgba, width, height);
    }

    private static byte[] FacadeRgba8(byte[] data)
    {
        ImageCodecs.TryReadInfo(data, out var info).ShouldBeTrue();
        var rgba = new byte[info.Width * info.Height * 4];
        ImageCodecs.TryDecodeIntoRgba8(data, rgba).ShouldBeTrue();
        return rgba;
    }

    /// <summary>A decoder whose header claims a picture no array can hold, and which counts decodes asked of it.</summary>
    private sealed class HugeDecoder : IImageDecoder
    {
        public static int DecodeCalls;

        public static int SignatureLength => 1;

        public static bool CanDecode(ReadOnlySpan<byte> header) => true;

        public static bool TryReadInfo(ReadOnlySpan<byte> data, out ImageInfo info)
        {
            info = new ImageInfo(50_000, 50_000, 4, SampleFormat.UInt8);
            return true;
        }

        public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IDecodedImage? image)
        {
            image = null;
            return false;
        }

        public static bool TryDecodeIntoRgba8(ReadOnlySpan<byte> data, Span<byte> rgbaDestination)
        {
            DecodeCalls++;
            return false;
        }
    }
}
