# SharpAstro.Color.Icc

A bundled sRGB ICC v4 profile (588 bytes, loaded on first use) to embed in the PNG, JPEG and TIFF files the SharpAstro
codecs write, so an image says what its numbers mean. `IccProfiles.WithCicp` copies a profile and adds an H.273
`cicp` tag (primaries, transfer, matrix) for HDR signalling. It is not a codec.

```bash
dotnet add package SharpAstro.Color.Icc
```

## Usage

```csharp
using SharpAstro.Color.Icc;
using SharpAstro.Jpeg;
using SharpAstro.Png;

byte[] png = PngWriter.Encode(rgba, width, height, IccProfiles.SRgbV4.Span);
byte[] jpeg = JpegIccInjector.EmbedIccProfile(JpegEncoder.Encode(rgba, width, height, channels: 4), IccProfiles.SRgbV4);
```

The JPEG line uses [SharpAstro.Jpeg](https://www.nuget.org/packages/SharpAstro.Jpeg) and [SharpAstro.Jpeg.IccInjector](https://www.nuget.org/packages/SharpAstro.Jpeg.IccInjector); the PNG one
[SharpAstro.Png](https://www.nuget.org/packages/SharpAstro.Png).

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
