# SharpAstro.Jxr

JPEG XR (`.jxr`, HD Photo) reading and writing, re-ported table for table from Microsoft's jxrlib: its codestream is
byte-identical to the reference encoder's. 8 and 16-bit integer, 16 and 32-bit float and signed 16 and 32-bit
samples, grey and RGB, lossless or lossy, any dimensions, with tiling and the overlap filters. RGB is written the way
Windows Photos and WIC read it.

```bash
dotnet add package SharpAstro.Jxr
```

## Usage

```csharp
using SharpAstro.Jxr;

byte[] jxr = JxrImageCodec.EncodeRgb24(r, g, b, width, height);         // lossless by default
var (w, h, R, G, B) = JxrImageCodec.DecodeRgb24(File.ReadAllBytes("photo.jxr"));

byte[] hdr = JxrImageCodec.EncodeRgbF16(halfRgb, width, height);
```

One encode and decode pair per format: `EncodeGray8`, `EncodeGray16`, `EncodeRgb48`, `EncodeRgba32`, `EncodeGrayF32`,
`EncodeGray16S` and the rest. The quantisation (`qpDc`, `qpLp`, `qpHp`), overlap and tiling arguments make it lossy.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
