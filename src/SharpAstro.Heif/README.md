# SharpAstro.Heif

A clean-room HEIF and HEIC still-image decoder with its own HEVC intra decoder: phone HEIC and Canon `.HIF` files,
8, 10 or 12-bit, 4:2:0, 4:2:2 or 4:4:4, grid images, thumbnails, `clap`, `irot` and `imir`, ICC and nclx colour, and
PQ or HLG HDR as linear-light floats. Its HEVC output is bit-exact against ffmpeg on the test pictures. What it cannot
decode it refuses by name (the HEVC range extensions, 16 bits, inter frames); AVIF is not HEIF here. Gain maps,
ISO/TS 21496-1 or Apple's, reconstruct through [SharpAstro.GainMap](https://www.nuget.org/packages/SharpAstro.GainMap).

```bash
dotnet add package SharpAstro.Heif
```

## Usage

```csharp
using SharpAstro.Heif;

HeifRgbImage image = HeifDecoder.Decode(File.ReadAllBytes("IMG_0001.HEIC"));
Console.WriteLine($"{image.Width} x {image.Height}, {image.BitDepth}-bit, {image.ColorEncoding.Transfer}");
ushort[] rgb = image.Samples;   // R, G, B per pixel, row-major, 0 .. 2^BitDepth - 1
```

`HeifReader.Read` and `HeifFile` describe a file's items without decoding them; `HeifDecoder.DecodeYCbCr` returns the
planes without colour conversion. [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) decodes HEIC through this package, HDR included.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
