using System.Diagnostics.CodeAnalysis;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Raster;

public sealed partial class RgbaImage
{
    /// <summary>
    /// Decodes <paramref name="data"/> straight into a new image: <typeparamref name="TDecoder"/> reads the size from
    /// the header, the image is made at that size, and the decoder writes its 8-bit RGBA into the image's own
    /// <see cref="Pixels"/>, with no second array and no copy. Any <see cref="IImageDecoder"/> serves: one codec's
    /// (<c>RgbaImage.TryDecode&lt;PngImageDecoder&gt;(bytes, out var image)</c>), or the facade's
    /// <c>AnyImageDecoder</c> for whatever the bytes are, which this package does not need to reference.
    /// </summary>
    /// <remarks>
    /// The display tier, as <see cref="IImageDecoder.TryDecodeIntoRgba8"/> is: 8-bit code values with no colour
    /// management, so colour-correct for sRGB-like content. A source's bit depth and ICC profile are on the fidelity
    /// tier, <see cref="IImageDecoder.TryDecode"/>. The buffer starts cleared, so a decoder that leaves a pixel
    /// unwritten leaves it transparent black, never whatever the memory held.
    /// </remarks>
    /// <param name="data">The encoded image.</param>
    /// <param name="image">The decoded image, or null when this returns false.</param>
    /// <typeparam name="TDecoder">The decoder: a codec's, or one that dispatches to the codec that claims the bytes.</typeparam>
    /// <returns>
    /// False when the decoder does not claim the bytes, the header is unreadable, the size is not positive or is too
    /// large for one array, or the payload does not decode.
    /// </returns>
    public static bool TryDecode<TDecoder>(ReadOnlySpan<byte> data, [NotNullWhen(true)] out RgbaImage? image)
        where TDecoder : IImageDecoder
    {
        image = null;
        if (!TDecoder.CanDecode(data) || !TDecoder.TryReadInfo(data, out var info))
            return false;

        // Sized from the header alone, so held to what one array can be before anything is allocated.
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height * 4 > Array.MaxLength)
            return false;

        var decoded = new RgbaImage(info.Width, info.Height);
        if (!TDecoder.TryDecodeIntoRgba8(data, decoded.Pixels))
            return false;

        image = decoded;
        return true;
    }
}
