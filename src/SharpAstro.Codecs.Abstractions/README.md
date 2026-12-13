# SharpAstro.Codecs.Abstractions

The types every SharpAstro codec shares. `IDecodedImage` is a decoded raster that keeps the source's channels and
sample type (8 or 16-bit integer, or 32-bit float) instead of flattening it to 8-bit RGBA; `RasterImage` is its
general implementation; `IImageDecoder` is what each codec implements so that [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) can sniff a
file and hand it to the right one. It also holds the ITU-T H.273 colour vocabulary (`ColorPrimaries`,
`TransferFunction`, `MatrixCoefficients`) and `ColorEncoding`, which says what the samples mean: sRGB, PQ or HLG HDR,
or linear light. It has no dependencies; every codec package references it, so a consumer rarely adds it by hand.

```bash
dotnet add package SharpAstro.Codecs.Abstractions
```

## Usage

```csharp
using SharpAstro.Codecs;
using SharpAstro.Codecs.Abstractions;

static string Describe(IDecodedImage image) =>
    $"{image.Width} x {image.Height}, {image.Channels} channels of {image.SampleFormat}, {image.ColorEncoding.Transfer}";

if (ImageCodecs.TryDecode(File.ReadAllBytes("photo.jpg"), out var image))
{
    Console.WriteLine(Describe(image));       // e.g. 609 x 406, 4 channels of UInt8, Srgb
    float[] linear = image.ToFloats();        // RGBA float32, whatever the source's depth
    byte[] rgba8 = image.ToRgba8();           // the 8-bit display projection
}
```

`Pixels` is interleaved, row-major and tightly packed in host byte order; `IccProfile` and `ColorEncoding` are
informational and never rescale a sample.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
