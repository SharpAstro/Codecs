# SharpAstro.Raster

A CPU drawing surface and an anti-aliased polygon rasteriser, for software renderers: a PDF page service,
plate-solve annotations, pixel UI tests.

- `RgbaImage`: a mutable 8-bit RGBA surface with clear, rectangle fill, blending, a clip rectangle and
  quarter-turn content mapping (`ContentTransform`, `Rotation90`). `RGBAColor32` is its colour.
- `PolygonRasterizer` and `CoverageMask`: anti-aliased scanline fill, nonzero and even-odd, with the coverage
  unioned per operation. `RgbaImage.BlendCoverageRow` is public so a caller can flush a mask itself.

## What it is not

No fonts or text, no UI, no decoders or encoders. It is not in the `SharpAstro.Codecs` facade, and it does not
draw a `SharpAstro.Vector` scene yet.

## One dependency

It references `SharpAstro.Vector` and nothing else. That is the one departure from "zero dependencies": `RGBAColor32`
converts implicitly to and from `SharpAstro.VectorGraphics.Rgba32`, the stack's one colour type, and C# cannot
declare that conversion outside the two types. `SharpAstro.Vector` itself has no dependencies.

## RasterImage and RgbaImage

`SharpAstro.Codecs.Abstractions.RasterImage` is a decoded, codec-neutral raster; `RgbaImage` is a mutable surface.
They are kept apart. The adopting constructor, `new RgbaImage(width, height, pixels)`, wraps a decoded RGBA8 array
at no cost. There is no conversion method, because it would make this package depend on Abstractions.

## Example

```csharp
using SharpAstro.Raster;

var image = new RgbaImage(64, 64);
image.Clear(new RGBAColor32(255, 255, 255, 255));
// fill a polygon through PolygonRasterizer, or a rectangle directly
image.FillRect(8, 8, 56, 56, new RGBAColor32(200, 30, 30, 255));
```
