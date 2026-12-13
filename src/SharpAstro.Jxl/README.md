# SharpAstro.Jxl

JPEG XL (ISO/IEC 18181) reading and writing. The encoder writes lossless Modular images (8 and 16-bit integer, 16 and
32-bit float, grey or RGB) and lossy VarDCT for 8-bit RGB with libjxl's `distance` quality knob. The decoder reads
both, lossy files from cjxl and libjxl of any size included, and converts to the file's own colour encoding. Checked
in both directions against libjxl. Features it does not decode (patches, splines, noise, extra channels, recompressed
JPEG) are refused by name.

```bash
dotnet add package SharpAstro.Jxl
```

## Usage

```csharp
using SharpAstro.Jxl;

byte[] lossless = JxlImageCodec.EncodeRgb24(r, g, b, width, height);           // one int per sample, 0..255
byte[] lossy = JxlImageCodec.EncodeRgb24Lossy(r, g, b, width, height, distance: 1.0);
var (w, h, R, G, B) = JxlImageCodec.DecodeRgb24(lossless);

JxlImage any = JxlImageCodec.Decode(File.ReadAllBytes("photo.jxl"));          // Modular or VarDCT
Console.WriteLine($"{any.Width} x {any.Height}, {any.ColorChannels} channels, {any.BitsPerSample}-bit");
```

Also `EncodeGray8`, `EncodeRgb48`, `EncodeGray16` and the float forms `EncodeGrayF32`, `EncodeRgbF16`, `EncodeRgbF32`,
each with its `Decode` pair. Parts of the lossy decoder are ported from jxl-oxide (MIT); see THIRD-PARTY-NOTICES.md.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
