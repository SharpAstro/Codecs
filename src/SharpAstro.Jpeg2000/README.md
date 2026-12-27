# SharpAstro.Jpeg2000

A clean-room JPEG 2000 Part 1 decoder, written for PDF's `/JPXDecode` filter: raw J2K codestreams and JP2 files, 1 to
16-bit unsigned components, the reversible 5/3 and irreversible 9/7 wavelets, every progression order and any number
of quality layers, in any number of tiles and tile-parts. It can decode at reduced resolution without decoding the
finest levels at all. Anything outside what it handles (custom precincts, signed components and more) throws `NotSupportedException` naming the feature,
never a plausible wrong picture. Decode only.

```bash
dotnet add package SharpAstro.Jpeg2000
```

## Usage

```csharp
using SharpAstro.Jpeg2000;

byte[] jp2 = File.ReadAllBytes("image.jp2");
Jpeg2000Image image = Jpeg2000Decoder.Decode(jp2);
Console.WriteLine($"{image.Width} x {image.Height}, {image.Components} components at {image.BitDepth} bits");
ushort[] samples = image.Samples;     // interleaved components
byte[] eightBit = image.To8Bit();     // shifted down to 8 bits, not rescaled

Jpeg2000Image half = Jpeg2000Decoder.Decode(jp2, reduce: 1);   // each side halved, finest level never decoded

// For a display: 8-bit grey or RGB straight to RGBA (null for anything else), with no interleaved samples between.
if (Jpeg2000Decoder.DecodeRgba8(jp2, reduce: 1) is { } rgba)
    Upload(rgba.Rgba, rgba.Width, rgba.Height);

// For a soft mask (/SMask in /JPXDecode): one 8-bit component straight to bytes, null for anything else.
// No interleaved ushort[] and no second pass; pass a Jpeg2000Scratch as a third argument to reuse planes.
if (Jpeg2000Decoder.DecodeGray8(jp2, reduce: 1) is { } mask)
    Apply(mask.Gray, mask.Width, mask.Height);

// The facade (SharpAstro.Codecs / Jpeg2000ImageDecoder.TryDecode) does the same for grey and RGB: its raster
// (UInt8 up to 8 bits, UInt16 above) is built straight from the planes, each sample written once.

// For CMYK: four 8-bit components straight to four bytes a pixel in codestream order, as coded (null for anything
// else). No inversion or colour conversion: that is the caller's (the PDF's /ColorSpace or the JP2 colr box says
// what the components mean). Four bytes a pixel is RGBA's size, so convert in place, with no second array.
if (Jpeg2000Decoder.DecodeCmyk8(jp2, reduce: 1) is { } cmyk)
{
    var pixels = cmyk.Cmyk;
    for (var i = 0; i < pixels.Length; i += 4)
    {
        var k = pixels[i + 3];
        // Simple conversion; use a profile-based one for real colour.
        var r = (byte)(pixels[i] * k / 255);
        var g = (byte)(pixels[i + 1] * k / 255);
        var b = (byte)(pixels[i + 2] * k / 255);
        (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (r, g, b, 255);
    }

    Upload(pixels, cmyk.Width, cmyk.Height);
}

// Many decodes on one thread: one scratch keeps the planes and band arrays, so a repeat of a size allocates
// about its RGBA alone. One per thread; RetainedBytes says what it holds, Release() drops it.
var scratch = new Jpeg2000Scratch(maxRetainedBytes: 256L << 20);
var again = Jpeg2000Decoder.DecodeRgba8(jp2, reduce: 1, scratch);
scratch.Release();
```

`ReadInfo` reads the header alone. [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) decodes grey and RGB JPEG 2000 too.

## Reading a few rows at a time

`Jpeg2000RowReader` goes down an image in order and holds memory that follows the width, not the height. The rows are
`Decode`'s (and `DecodeRgba8`'s), byte for byte, at full or reduced resolution. Of a tiled image it holds one row of
tiles at a time, so its memory follows the width and the tiles' height.

```csharp
using var reader = Jpeg2000RowReader.Open(jp2, reduce: 0);

// 256 rows a call. ReadRows(Span<ushort>) takes Width * Components samples a row, for any image.
if (reader.CanReadRgba8)
{
    var band = new byte[reader.Width * 4 * 256];
    int rows;
    while ((rows = reader.ReadRowsRgba8(band)) > 0)
        Upload(band.AsSpan(0, rows * reader.Width * 4), reader.NextRow - rows);
}
```

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
