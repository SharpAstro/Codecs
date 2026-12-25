# SharpAstro.Codecs

[![NuGet](https://img.shields.io/nuget/v/SharpAstro.Codecs)](https://www.nuget.org/packages/SharpAstro.Codecs/)
[![CI/CD](https://github.com/SharpAstro/Codecs/actions/workflows/dotnet.yml/badge.svg)](https://github.com/SharpAstro/Codecs/actions/workflows/dotnet.yml)

A family of **pure-managed, AOT-compatible** image-codec packages for .NET 10 — no native binaries.
Each format ships as an independent NuGet, and **`SharpAstro.Codecs`** is a thin facade that sniffs a
byte stream by its magic bytes and dispatches to the right decoder, so a consumer can reference one
package instead of cherry-picking codecs.

| Format | Decode | Encode | Notes |
|---|:---:|:---:|---|
| **PNG** | ✅ | ✅ | 8/16-bit RGBA/Gray, ICC + HDR chunks (`cICP` / `mDCv` / `cLLI`) |
| **JPEG** | ✅ | ✅ | baseline + progressive; **scaled 1/2–1/8 LOD decode**; baseline encode. Plus lossless JPEG (T.81 Annex H) as a separate decoder |
| **Ultra HDR** | ✅ | ✅ | gain-map JPEG; decodes transparently through the facade — float path is HDR, 8-bit path the SDR base |
| **TIFF** | ✅ | ✅ | multi-page, 8/16/32-bit uint + float, Deflate/Zlib/LZW, Predictor 2 |
| **JPEG XR** | ✅ | ✅ | jxrlib-exact — codestream byte-identical to the reference encoder |
| **OpenEXR** | ✅ | ✅ | scanline, HALF/FLOAT/UINT, NONE/RLE/ZIP/ZIPS/PIZ |
| **Radiance RGBE** | ✅ | ✅ | `.hdr` / `.pic` to scene-linear float RGB; RGBE and XYZE, new/old RLE, EXPOSURE reported; value-exact vs Magick.NET both ways |
| **JPEG XL** | ✅ | ✅ | clean-room; lossless Modular + lossy VarDCT |
| **JBIG2** | ✅ | — | bilevel, for PDF's `/JBIG2Decode`. Every region type T.88 defines, on the arithmetic path |
| **PNM / PAM** | ✅ | ✅ | Netpbm P1–P7 read; writes P5/P6 and P7 (grey, RGB, ± alpha) at 8 and 16 bit |
| **WebP** | ✅ | — | VP8 lossy, VP8L lossless, ALPH, animation + seek, ICC/EXIF/XMP metadata |
| **BMP** | ✅ | ✅ | Windows + OS/2 DIB, 1–32 bpp, RLE4/RLE8, bit-field masks, V5 ICC; writes 24-bit BGR and 32-bit BGRA with alpha |
| **GIF** | ✅ (stills + animation frames) | — | GIF87a/GIF89a, global/local palettes, interlace, transparency, disposal; composited full-canvas frames; LZW shared with TIFF |
| **TGA** | ✅ | ✅ | types 1/2/3 + RLE 9/10/11, 8–32-bit; writes 24/32-bit raw or RLE. The facade recognises it **only by the TGA 2.0 footer** (`TRUEVISION-XFILE.`): TGA has no magic number, so footerless files decode via `SharpAstro.Tga.TgaReader` directly |
| **HEIF / HEIC** | ✅ (HEVC stills, grids, previews) | — | clean-room HEVC intra decoder, bit-exact against ffmpeg; Canon .HIF HDR PQ and phone HEIC; `clap`/`irot`/`imir`; PQ/HLG as linear floats. The HEVC range extensions are refused by name ([#68](https://github.com/SharpAstro/Codecs/issues/68)) |
| **EXIF** | ✅ | — | metadata only, from JPEG / TIFF / PNG |

See **[CODECS.md](CODECS.md)** for the full per-package matrix, what each codec does and does not
support, and how to pick the right one. A bundled **sRGB ICC** profile ships in
`SharpAstro.Color.Icc` for embedding.

**`SharpAstro.Raster`** (3.46) is a CPU RGBA drawing surface (`RgbaImage`) and an anti-aliased polygon rasteriser, for software renderers; it has no fonts, no UI and no decoders, and is not part of the facade.

**SVG is read, not rasterised.** `SharpAstro.Svg` resolves an SVG document into a `SharpAstro.Vector` scene
(paths, fills, strokes, gradients and patterns, clips and masks, images carried as files) and leaves drawing to the caller, so it is not part of
the facade. See [`roadmap/svg.md`](roadmap/svg.md) for what it reads so far.

The facade decodes WebP still images and frame 0 of animated WebP. Use
`SharpAstro.Webp.WebpDecoder.DecodeAnimation` or `WebpAnimationDecoder` to access animation frames
and seek through the timeline.

Likewise the facade returns frame 0 of a GIF. `SharpAstro.Gif.GifDecoder.DecodeAnimation` returns every
frame as a full-canvas RGBA8 copy (disposal applied, raw 1/100 s delays, loop count), and
`GifAnimationDecoder` streams them through one canvas. GIF is decode-only, by design.

All packages target `net10.0`, are `IsAotCompatible`, ship SourceLink debugging, and publish in
lockstep (shared Major.Minor + CI run-number patch).

## NuGet

```
# One facade for sniff-and-decode (PNG, JPEG incl. Ultra HDR, TIFF, JXR, EXR, JXL, WebP, GIF, HEIF/HEIC, Radiance .hdr, Netpbm, BMP, TGA with footer, .jb2):
dotnet add package SharpAstro.Codecs

# ...or reference just the format(s) you need:
dotnet add package SharpAstro.Png
dotnet add package SharpAstro.Jxr
dotnet add package SharpAstro.Webp
dotnet add package SharpAstro.Gif
dotnet add package SharpAstro.Heif
```

Every package has its own README on its nuget.org page, with an example.

## Usage

Decode any supported still image through the facade — sniff the header, size a buffer, decode into it:

```csharp
using SharpAstro.Codecs;

var bytes = File.ReadAllBytes(path);
if (ImageCodecs.TryReadInfo(bytes, out var info))
{
    var rgba = new byte[info.Width * info.Height * 4];
    ImageCodecs.TryDecodeIntoRgba8(bytes, rgba);      // zero-copy into your buffer
    // ...or ImageCodecs.TryDecode(bytes, out IDecodedImage img) for the full-fidelity raster.
}
```

Each codec is also usable directly — e.g. `PngReader` / `PngWriter`, `JpegDecoder.Decode` / `DecodeTo`,
`TiffReader` / `TiffWriter`, `JxrImageCodec`, `ExrImageCodec`, `JxlImageCodec`. See CODECS.md.

JBIG2 is the one format whose main entry point is *not* the facade. A PDF-embedded JBIG2 stream has
no file header to sniff, keeps its shared segment dictionaries in a separate `/JBIG2Globals` stream,
and takes its dimensions from the image dictionary — so those callers pass all three explicitly:

```csharp
using SharpAstro.Jbig2;

// `embedded` / `globals` are the PDF streams; width/height come from the image dictionary.
var page = Jbig2Decoder.Decode(embedded, globals, width, height);
var bits = page.Bits;        // one byte per pixel, 1 = black (T.88 polarity)
var gray = page.ToGray8();   // ...or the 8-bit projection, black 0 / white 255

// Both hold the whole page at a byte a pixel. The page itself is held at one bit a pixel, so a large one
// is better drawn a band of rows at a time (CopyRows gives the same bands as 0 and 1).
var band = new byte[page.Width * 64];
for (var y = 0; y < page.Height; y += 64)
{
    var rows = Math.Min(64, page.Height - y);
    page.CopyRowsToGray8(y, rows, band);
    DrawBand(y, rows, band);   // your drawing code; rows are page.Width bytes, tightly packed
}
```

Standalone `.jb2` files do have a signature, and decode through the facade like anything else —
generic, symbol-coded and halftone pages alike.

JBIG2 covers every region type T.88 defines on the arithmetic path: generic regions (both the
template coder and MMR / ITU-T T.6, the Group 4 fax coding), refinement regions, symbol dictionaries
and text regions, and pattern dictionaries with halftone regions. The Huffman-coded variants
(SDHUFF / SBHUFF) are refused rather than guessed at — no available encoder emits them, so an
implementation would have nothing to validate itself against.

## Building from source

```
git clone https://github.com/SharpAstro/Codecs
cd Codecs
dotnet build Codecs.JustTests.sln -c Release
dotnet test  Codecs.JustTests.sln -c Release
```

Requires the .NET 10 SDK.

## License

[Unlicense](UNLICENSE) (public domain).

## Credits

This repository began as a fork of [StbSharp/StbImageSharp](https://github.com/StbSharp/StbImageSharp)
(Roman Shapiro's C# port of Sean Barrett's [`stb_image.h`](https://github.com/nothings/stb), via the
[Hebron](https://github.com/rds1983/Hebron) C-to-C# transpiler). `SharpAstro.Jpeg`'s decoder was
ported from and validated byte-exact against that reference decoder before the stb port itself was
retired from the repo.
