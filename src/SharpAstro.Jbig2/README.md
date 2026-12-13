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

// A standalone .jb2 file carries its own signature and size.
Jbig2Image file = Jbig2Decoder.DecodeFile(File.ReadAllBytes("scan.jb2"));
```

[SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) also decodes standalone `.jb2` files; a PDF stream can only come through
`Jbig2Decoder.Decode`.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
