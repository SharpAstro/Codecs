# SharpAstro.Jpeg.IccInjector

Splices an ICC colour profile into a JPEG that is already encoded, as APP2 segments, without touching the image data.
Use it to tag the output of any JPEG encoder; [SharpAstro.Color.Icc](https://www.nuget.org/packages/SharpAstro.Color.Icc) has an sRGB profile ready to embed. Not
a codec.

```bash
dotnet add package SharpAstro.Jpeg.IccInjector
```

## Usage

```csharp
using SharpAstro.Color.Icc;
using SharpAstro.Jpeg;

byte[] tagged = JpegIccInjector.EmbedIccProfile(File.ReadAllBytes("photo.jpg"), IccProfiles.SRgbV4);
```

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
