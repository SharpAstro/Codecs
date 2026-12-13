# SharpAstro.Png

PNG reading and writing. The reader takes every colour type and bit depth (palettes and 1, 2 and 4-bit samples
unpacked), Adam7 interlacing, and APNG animation composited frame by frame; the writer does 8 and 16-bit grey, RGB and
RGBA with adaptive filtering and can encode on several cores. Both sides carry ICC profiles, `sRGB`, `gAMA`, `cHRM`,
`eXIf` and the PNG 3 HDR chunks (`cICP`, `mDCv`, `cLLI`).

```bash
dotnet add package SharpAstro.Png
```

## Usage

```csharp
using SharpAstro.Png;

byte[] png = PngWriter.Encode(rgba, width, height);                  // 8-bit RGBA
PngImage image = PngReader.Decode(File.ReadAllBytes("image.png"));
Console.WriteLine($"{image.Width} x {image.Height}, {image.BitDepth}-bit, colour type {image.ColorType}");
byte[] samples = image.Pixels;

foreach (PngFrame frame in PngReader.EnumerateFrames(File.ReadAllBytes("anim.png")))
{
    // each APNG frame composited onto the full canvas as RGBA8, with its delay
}
```

`EncodeRgb8`, `EncodeGray8`, `EncodeGray16` and `EncodeRgba16` cover the other layouts, and `PngWriteOptions` sets the
deflate level, parallel encoding and the colour chunks.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
