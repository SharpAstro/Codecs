using System;
using System.Diagnostics.CodeAnalysis;
using SharpAstro.Codecs.Abstractions;

namespace SharpAstro.Codecs;

/// <summary>
/// The facade as an <see cref="IImageDecoder"/>: every member sniffs the bytes and hands them to the codec that
/// claims them, exactly as <see cref="ImageCodecs"/> does. It exists for code that takes a decoder <em>type</em>,
/// which a static class cannot be: <c>RgbaImage.TryDecode&lt;AnyImageDecoder&gt;(bytes, out var image)</c> decodes
/// any format the facade knows straight into a <c>SharpAstro.Raster.RgbaImage</c>, and neither package references
/// the other for it.
/// </summary>
public sealed class AnyImageDecoder : IImageDecoder
{
    private AnyImageDecoder()
    {
    }

    /// <summary>The most leading bytes any registered codec's sniff needs (TGA's, header and footer, among them).</summary>
    public static int SignatureLength => ImageCodecs.LongestSignature;

    /// <inheritdoc cref="ImageCodecs.CanDecode"/>
    public static bool CanDecode(ReadOnlySpan<byte> header) => ImageCodecs.CanDecode(header);

    /// <inheritdoc cref="ImageCodecs.TryReadInfo"/>
    public static bool TryReadInfo(ReadOnlySpan<byte> data, out ImageInfo info) => ImageCodecs.TryReadInfo(data, out info);

    /// <inheritdoc cref="ImageCodecs.TryDecode"/>
    public static bool TryDecode(ReadOnlySpan<byte> data, [NotNullWhen(true)] out IDecodedImage? image) =>
        ImageCodecs.TryDecode(data, out image);

    /// <inheritdoc cref="ImageCodecs.TryDecodeIntoRgba8"/>
    public static bool TryDecodeIntoRgba8(ReadOnlySpan<byte> data, Span<byte> rgbaDestination) =>
        ImageCodecs.TryDecodeIntoRgba8(data, rgbaDestination);
}
