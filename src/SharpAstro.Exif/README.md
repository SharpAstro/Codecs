# SharpAstro.Exif

Reads EXIF metadata from a JPEG (APP1), a TIFF (the Exif sub-IFD) or a PNG (`eXIf`): camera make and model, capture
time, exposure, aperture, ISO, focal length, orientation, GPS, and every raw tag. `ExifWriter.Build` makes the blob
the other way round, for the JPEG encoder or a PNG. Metadata only, no pixels.

```bash
dotnet add package SharpAstro.Exif
```

## Usage

```csharp
using SharpAstro.Exif;
using SharpAstro.Jpeg;

ExifMetadata? exif = ExifReader.FromJpeg(File.ReadAllBytes("IMG_0001.jpg"));   // or FromTiff, FromPng, FromBytes
Console.WriteLine($"{exif?.Make} {exif?.Model}, ISO {exif?.Iso}, taken {exif?.CaptureTime}, GPS {exif?.Gps}");

byte[] blob = ExifWriter.Build(new ExifWriteData(Software: "MyApp 1.0", Artist: "Me"));
byte[] jpeg = JpegEncoder.Encode(rgba, width, height, channels: 4, new JpegEncodeOptions { Exif = blob });
```

`FromBytes` sniffs the container itself. The writer covers `Software`, `ImageDescription`, `Artist`, `DateTime` and
`UserComment`; non-ASCII text in the ASCII fields is refused.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
