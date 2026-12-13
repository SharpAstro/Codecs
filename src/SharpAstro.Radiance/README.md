# SharpAstro.Radiance

Radiance RGBE (`.hdr`, `.pic`) reading and writing as scene-linear float RGB: RGBE and XYZE files, new and old
run-length coding, and `EXPOSURE` lines reported (not applied). Values match ImageMagick's both ways.

```bash
dotnet add package SharpAstro.Radiance
```

## Usage

```csharp
using SharpAstro.Radiance;

RadianceImage image = RadianceFile.Read(File.ReadAllBytes("probe.hdr"));
float[] rgb = image.Pixels;                         // R, G, B per pixel, linear
byte[] hdr = RadianceFile.Write(rgb, image.Width, image.Height);
```

`RadianceFile.ReadInfo` reads the header alone. [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) decodes `.hdr` files too, tagging XYZE
so it is never taken for RGB.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
