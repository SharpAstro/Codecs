# SharpAstro.Jpeg

A clean-room JPEG decoder and a baseline encoder. The decoder reads baseline and progressive JPEGs with any chroma
subsampling, grey, YCbCr, RGB and Adobe CMYK or YCCK, and it can decode straight to 1/2, 1/4 or 1/8 size, or to one
region or a fitted size, without the full-resolution image ever existing; a big scan decodes to a thumbnail in a
fraction of the time and memory. The encoder writes baseline JPEGs with EXIF and XMP. Lossless JPEG (T.81 Annex H)
is `LosslessJpeg`.

```bash
dotnet add package SharpAstro.Jpeg
```

## Usage

```csharp
using SharpAstro.Jpeg;

byte[] file = File.ReadAllBytes("photo.jpg");
JpegImage image = JpegDecoder.Decode(file);                       // RGBA, Width * Height * 4 bytes
JpegImage thumb = JpegDecoder.Decode(file, JpegScale.Quarter);    // 1/4 of each side, decoded small

var rgba = new byte[image.Width * image.Height * 4];
JpegDecoder.DecodeTo(file, rgba);                                 // into your own buffer

byte[] jpeg = JpegEncoder.Encode(image.Pixels, image.Width, image.Height, channels: 4,
    new JpegEncodeOptions { Quality = 85 });
```

To read a large image a band at a time, without decoding it from the top for each band:

```csharp
using var reader = JpegRowReader.Open(file);                      // or Open(file, x, width) for some columns
var band = new byte[reader.Width * 4 * 256];
for (int rows; (rows = reader.ReadRows(band)) > 0;)               // the next rows each time, 0 at the end
    Show(band.AsSpan(0, rows * reader.Width * 4));
```

`ReadInfo` reads the header alone; `DecodeGrayTo`, `DecodeCmykTo`, `DecodeRegionTo` and `DecodeFittedTo` cover the
rest. Ultra HDR (gain-map) JPEGs are [SharpAstro.Jpeg.GainMap](https://www.nuget.org/packages/SharpAstro.Jpeg.GainMap); an ICC profile goes in with
[SharpAstro.Jpeg.IccInjector](https://www.nuget.org/packages/SharpAstro.Jpeg.IccInjector).

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
