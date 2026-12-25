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

It references `SharpAstro.Codecs.Abstractions` and nothing else (since 4.0; before, `SharpAstro.Vector`).
Abstractions depends on nothing and holds `RGBAColor32`, the stack's one colour type, which the vector scene uses
too, so neither package references the other for it.

## Decoding straight into an RgbaImage

`RgbaImage.TryDecode<TDecoder>(data, out var image)` reads the size from any `IImageDecoder`, makes the image and
has the decoder write its RGBA8 into the image's own buffer: no second array, no copy. One format:
`RgbaImage.TryDecode<PngImageDecoder>(bytes, out var image)`. Whatever the bytes are:
`RgbaImage.TryDecode<AnyImageDecoder>(bytes, out var image)` (`AnyImageDecoder` is in the `SharpAstro.Codecs`
facade, which this package does not reference). This is the display tier: 8-bit code values, no ICC applied, so
it is colour-correct for sRGB-like content.

`SharpAstro.Codecs.Abstractions.RasterImage`, the fidelity tier, keeps the source's bit depth and channels and stays
a separate type. The adopting constructor, `new RgbaImage(width, height, pixels)`, wraps an RGBA8 array such as its
`ToRgba8()` at no cost.

## Drawing

`RgbaImage` draws lines and ellipses with plain parameters (whole-pixel boxes are half-open, like `FillRect`):

- `DrawLine(x0, y0, x1, y1, color, thickness = 1)` and `DrawLineDashed(..., dashLength, gapLength, thickness = 1)`
- `DrawPolyline(points, color, thickness = 1)` and `DrawPolylineDashed(points, color, dashLength, gapLength, thickness = 1)`
- `DrawEllipse(x0, y0, x1, y1, color, strokeWidth = 1f)` and `FillEllipse(x0, y0, x1, y1, color)`

They are what DIR.Lib's `RgbaImageRenderer` draws with (DIR.Lib#432 makes the renderer delegate to them) and what
TianWen.Lib draws with. Every write goes through `FillRect`, so the clip and the content transform apply. Lines and
ellipses are **not anti-aliased**, as the renderer's were not; only `PolygonRasterizer` anti-aliases.

An ellipse follows one rule (since 4.4): a pixel is drawn when its centre is inside the ellipse inscribed in the box
(a centre on the edge is outside). An
outline of stroke `w` is the ellipse grown by `w/2` less the ellipse shrunk by `w/2`, so the stroke is centred on the
edge and a stroke of 1 stays inside the box. Every ellipse is its own mirror image about the box's centre, and no
pixel is written twice, so a translucent colour blends evenly.

## Shapes for any surface

`ShapeSpans` cuts the same lines and ellipses into spans of whole pixels and hands each to an `ISpanSink`
(`Fill(x0, y0, x1, y1)`, a half-open box, never empty): `Line`, `FilledEllipse` and `EllipseOutline`. `RgbaImage`
draws through them, and from DIR.Lib 14.2 so does DIR.Lib's `Renderer` where a backend has no drawing of its own (until
then it keeps its own ellipse code), so a surface that can fill a rectangle can draw the same pixels as `RgbaImage`. The sink is passed by `ref`, so a struct sink costs no
allocation and no interface call.

## A picture a band at a time

A picture too large for one bitmap can be drawn a band of rows at a time: `new CoverageMask(width, height, top)` holds
rows `top` to `top + height - 1`, and `FlushTo` composites them onto a band-sized image. `MoveTo(top)` gives a flushed
mask other rows, so one mask serves every band. Hand every band the same points,
in the picture's coordinates. Subtracting `top` from them first rounds `float`s differently and can move an edge pixel.

```csharp
var rasterizer = new PolygonRasterizer();
var band = new RgbaImage(width, bandHeight);
var mask = new CoverageMask(width, bandHeight);
for (var top = 0; top < pictureHeight; top += bandHeight)
{
    mask.MoveTo(top);
    band.Clear(white);
    rasterizer.FillInto(mask, points, [], evenOdd: false);
    mask.FlushTo(band, color);
    // write out the first min(bandHeight, pictureHeight - top) rows of band
}
```

## Example

```csharp
using SharpAstro.Raster;

var image = new RgbaImage(64, 64);
image.Clear(new RGBAColor32(255, 255, 255, 255));
// fill a polygon through PolygonRasterizer, or a rectangle directly
image.FillRect(8, 8, 56, 56, new RGBAColor32(200, 30, 30, 255));
```
