# SharpAstro.Jbig2

A clean-room JBIG2 (ITU-T T.88) decoder for bilevel images, written for PDF's `/JBIG2Decode` filter. It covers every
region type T.88 defines on the arithmetic path: generic regions (including MMR, the Group 4 fax coding), refinement,
symbol dictionaries and text regions, pattern dictionaries and halftone regions. The Huffman-coded variants are
refused rather than guessed at. Decode only.

```bash
dotnet add package SharpAstro.Jbig2
```

## Usage

```csharp
using SharpAstro.Jbig2;

// A PDF stream has no header: pass its /JBIG2Globals stream and the image dictionary's size.
Jbig2Image page = Jbig2Decoder.Decode(embedded, globals, width, height);
ReadOnlySpan<byte> bits = page.Bits;   // one byte per pixel, 1 = black
byte[] gray = page.ToGray8();          // black 0, white 255

// The page is held at one bit a pixel; Bits and ToGray8 make a byte-a-pixel copy of all of it. To draw a large page
// without one, take it a band of rows at a time (CopyRows gives the same bands as 0 and 1).
var band = new byte[page.Width * 64];
for (var y = 0; y < page.Height; y += 64)
{
    var rows = Math.Min(64, page.Height - y);
    page.CopyRowsToGray8(y, rows, band);
    DrawBand(y, rows, band);   // your drawing code; rows are page.Width bytes, tightly packed
}

// A standalone .jb2 file carries its own signature and size.
Jbig2Image file = Jbig2Decoder.DecodeFile(File.ReadAllBytes("scan.jb2"));
```

[SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) also decodes standalone `.jb2` files; a PDF stream can only come through
`Jbig2Decoder.Decode`.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
