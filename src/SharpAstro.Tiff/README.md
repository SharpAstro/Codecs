# SharpAstro.Tiff

TIFF reading and writing: multi-page, 8, 16 and 32-bit integer and float samples, strips or tiles, either byte order,
with ICC profiles and the sample range kept. It reads uncompressed, Deflate, LZW and PackBits pages and writes
uncompressed or Deflate ones. The reader can stream a page strip by strip so a caller never holds the whole raster,
the writer asks for a page one strip or tile at a time, and a JPEG page goes in without being re-encoded. A deflated
page of several strips or tiles is compressed on the thread pool, at most one per processor at once; they are asked for
and written in order. That is also the most strips or tiles the writer holds, so a page cut into no more of them than
that (one strip, the default, included) can be held whole.
An 8-bit grey, RGB or RGBA PNG goes in through `AddPngPageAsync`, read a row at a time and written in strips of 64 rows;
an interlaced PNG and one whose data ends early are refused.
Each page says which one it is of how many (`NewSubfileType` and `PageNumber`), and its resolution is written as given, 149.6
as 748/5, not rounded to whole pixels an inch.
It writes classic TIFF only, not BigTIFF, so a file ends within 4 GiB (4,294,967,295 bytes): a page that would not fit
is refused with an `InvalidOperationException`, and the pages added before it are kept.

```bash
dotnet add package SharpAstro.Tiff
```

## Usage

```csharp
using SharpAstro.Tiff;

await using (var writer = TiffWriter.Create("out.tif"))
{
    await writer.AddPageAsync(rgba, width, height,
        new TiffPageOptions { SamplesPerPixel = 4, ExtraSamples = TiffExtraSamples.UnassociatedAlpha });
}

TiffDocument tiff = TiffReader.Read(File.ReadAllBytes("out.tif"));
TiffPage page = tiff.Pages[0];
Console.WriteLine($"{page.Width} x {page.Height}, {page.SamplesPerPixel} x {page.BitsPerSample}-bit, {page.Compression}");
```

`TiffPageOptions` sets the compression (Deflate by default), the sample format and depth, and strips or tiles;
`TiffReader.ReadInto` streams a page into your own sink.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
