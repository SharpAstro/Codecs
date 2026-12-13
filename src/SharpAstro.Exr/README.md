# SharpAstro.Exr

OpenEXR (`.exr`) reading and writing for HDR floats: single-part scanline images, HALF, FLOAT and UINT channels, grey
or RGB, with the lossless NONE, RLE, ZIP, ZIPS and PIZ compressions. Values go in and out verbatim (scene-linear,
never normalised), and both directions are checked value-exact against OpenEXR. Tiled, multi-part and deep images
and the lossy PXR24, B44 and DWA schemes are out of scope.

```bash
dotnet add package SharpAstro.Exr
```

## Usage

```csharp
using SharpAstro.Exr;

byte[] exr = ExrImageCodec.EncodeRgbFloat(rgb, width, height);                 // ZIP unless told otherwise
var (w, h, pixels) = ExrImageCodec.DecodeRgbFloat(File.ReadAllBytes("render.exr"));

byte[] small = ExrImageCodec.EncodeRgbHalf(halfRgb, width, height, ExrCompression.Piz);
```

Also `EncodeMonoFloat`, `EncodeMonoHalf` and their `Decode` pairs. [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) decodes EXR too, as an
`IDecodedImage` of float samples.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
