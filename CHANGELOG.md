# Changelog

Release notes for the whole family: every package in this repo (the `SharpAstro.Codecs` facade plus
`SharpAstro.Tiff` / `.Png` / `.Exif` / `.Color.Icc` / `.Jpeg` / `.Jpeg.GainMap` / `.Jxr` / `.Exr` /
`.Jxl` / `.Jbig2` / `.Jpeg2000` / `.Webp` / `.Radiance` / `.Pnm` / `.Tga` / `.Bmp` / `.Gif` / `.Heif` / `.Vector` / `.Svg` / `.Raster`) ships at the same `Major.Minor` with a shared run-number patch, so one section
covers them all.

The number itself lives in exactly one place, `<VersionMajorMinor>` in `Directory.Build.props`; CI
reads it back and appends the run number. Bumping a release is editing that one line and adding a
section here. Newest first.

This file was created at 3.10 by migrating the note trail out of the two comment blocks that carried
it -- the `env:` block in `.github/workflows/dotnet.yml` (35 lines of prose above a variable that no
longer holds the number) and the header comment in `Directory.Build.props`. Entries below 3.10 are
those notes, verbatim in substance. 3.4 has no recorded note; it was never written down.

## 4.20

**Raster and Jpeg: no function call for a pixel, and a mark pays for the columns it touches (Codecs #164).** One new
method, and no pixel changes.

- `RgbaImage.BlendCoverageRow`, which every flushed `CoverageMask` goes through, blends four pixels at a time. It rounded
  each channel with `MathF.Round`. In a program published ahead of time for any x64 processor that is a function call;
  it is an instruction from SSE4.1 on, and in a build, which is compiled for the machine it runs on, so no benchmark of a
  build shows it.
- `CoverageMask` keeps, a bit for each of up to 64 blocks of columns, what a row holds. Flushing the outline of a large
  box used to blend and clear all of its inside. A window onto the caller's own array keeps none and is flushed as a
  rectangle, as before.
- `CoverageMask.MaxRow` and the inside of a polygon's spans write several columns at a time. New:
  `CoverageMask.MaxRun(y, x0, x1, value)`, the inside of a level line in one call.
- A JPEG decoded at 1/2, 1/4 or 1/8 cuts each sample to a whole number where it floored it. The two differ below 0 only,
  where the clamp makes 0 of both.
- Measured on an Intel i7-10700, programs published ahead of time, the quickest run in microseconds, with the new
  `--raster-report` of the benchmarks:

  | | any x64, 4.19 | any x64, 4.20 | SSE4.2, 4.19 | SSE4.2, 4.20 |
  | --- | ---: | ---: | ---: | ---: |
  | a large fill, opaque | 1,569 | 253 | 1,200 | 246 |
  | a large fill, half clear | 2,427 | 544 | 1,950 | 524 |
  | 400 small boxes | 815 | 620 | 747 | 617 |
  | 400 round shapes of 10 px | 1,560 | 1,350 | 1,500 | 1,368 |
  | 20 outlines of a large box | 37,324 | 5,746 | 31,686 | 5,722 |
  | 400 level lines, pixel by pixel | 2,581 | 1,359 | 2,118 | 1,351 |
  | a photo at 1/2 | 22,763 | 13,443 | 12,917 | 12,558 |

  A photo at 1/4 and 1/8 takes as long as before.

## 4.19

**Jpeg2000: images in more than one tile are read (Codecs #160).** No API change.

- Tiles and tile-parts decode by every whole decode (`Decode`, `DecodeRgba8`, `DecodeGray8`, `DecodeCmyk8`, the facade's
  `TryDecode` and `TryDecodeIntoRgba8`, `ReadInfo`), at full and reduced resolution. Each tile may carry its own COD,
  COC, QCD and QCC in its first tile-part header, so a 9/7 tile may stand beside a 5/3 one. A whole decode holds its
  output and one tile.
- `Jpeg2000RowReader` reads them too, holding one row of tiles at a time and never the image. `Open` still refuses what
  `Decode` refuses, with the same exception type, and decodes no code-block.
- JP2 and JPX files with an empty codestream header box (`jpch`) and an empty compositing layer header box (`jplh`) in
  front of their only codestream decode as the file without them does.
- A resolution level one sample wide or high at an odd coordinate, a lone high-pass sample, is now decoded as T.800
  says, not refused. The edge tiles of a tiled image reach it.
- A resolution that crosses a multiple of 32,768 has more than one precinct and was read as though it had one. It is
  now refused by name (`NotSupportedException`).

## 4.18

**Jpeg: bytes before a restart marker no longer end the picture (Codecs #159).** No API change.

- Some encoders fill up each restart interval with a few bytes before its RSTn marker, for example to a multiple of 16.
  Three or more of them ended the scan at the first interval, so the rest of the picture stayed blank (green), with no
  error. The decoder now looks ahead to the next marker when an interval is used up and, if it is the RSTn that is next
  in the RST0..RST7 cycle, goes on behind it, as libjpeg does with "extraneous bytes before marker". This holds for
  every way of decoding (whole, scaled, region, fitted, `JpegRowReader`), baseline and progressive.
- The decoder cannot tell padding from damage, so a damaged file with bytes left before the RSTn that is next in the
  cycle now goes on behind it too, where the scan used to end there. Another marker, an RSTn out of the cycle, or the end
  of the data still ends the scan where it did. A marker the bit reader had already reached is still taken whatever its
  number.
- `LosslessJpeg` has a reader of its own and is not changed: it still throws on such padding.

## 4.17

**Jpeg: a half-size decode no longer costs more than a full-size one (Codecs #158).** No API change, and no pixel changes.

- The inverse DCT of a reduced decode ran as a plain loop, while the full 8x8 one has a vector kernel. It now runs in
  a `Vector128` kernel for `JpegScale.Half` (4x4 blocks) where the hardware accelerates it, and unrolled for
  `JpegScale.Quarter` (2x2). They add the same float products in the same order as the loop, which stays as the
  fallback and as the reference: `JpegIdctEquivalenceTests` holds all of them to equal bytes.
- Every decode at `JpegScale.Half` or `Quarter` gains without a change on the caller's side. `Full` and `Eighth` do not
  go through this code path.
- Measured with `JpegDecodeBenchmarks` (`Decode420*`, a 2048x1536 4:2:0 q90 image, `--inProcess --job short`), before
  and after on the same machine: Intel i7-10700, Windows 11 x64, .NET SDK 11.0.100, AVX2, each run as a pilot benchmark
  (no other pilot job beside it). The first run started right after other load on the machine ended. A short job is
  noisy, so compare the rows within one run.

  | scale | before ms | before / full | after ms | after / full |
  |---|---|---|---|---|
  | full | 18.38 | 1.00 | 18.94 | 1.00 |
  | half | 22.15 | 1.21 | 10.35 | 0.55 |
  | quarter | 11.12 | 0.61 | 8.76 | 0.46 |
  | eighth | 8.37 | 0.46 | 8.03 | 0.42 |

- The issue measured a 14400 x 10800 4:2:0 q70 image (12.4 MB, .NET 10 x64 AVX2, one thread, CPU seconds, median of
  12) with kernels of this shape: full 1.30, half 1.83 before and 0.56 with them, quarter 0.61 before and 0.42 with
  them. Those numbers were not measured again here.

## 4.16

**TIFF: each page says which one it is of how many, and the resolution is written as given.** No API change.

- **Page marks.** `TiffWriter` writes `NewSubfileType` (254) and `PageNumber` (297) into every page: the first of three is page 0 of 3, and one of several. That is how TIFF 6.0 tells the pages of a document from the smaller copies of one picture; a reader that only follows the chain of directories sees what it saw. How many pages there are is filled in by `FlushAsync` or `DisposeAsync`, so nothing has to be known in advance, and pages may still be added after a flush. More pages than the tag's 16 bits hold are "not available", which TIFF writes as 0.
- **Resolution.** `TiffPageOptions.DpiX` and `DpiY` were rounded to whole pixels an inch: 149.6 became 150, so a sheet of 36 inches came out as 35.9, and 0.4 became 0. They are written as the simplest fraction that is the number given now, 748/5. A whole number is written as before.
- **A cancelled flush.** A `FlushAsync` that was cancelled counted as done, so closing the writer did not finish the file, and no reader found a page in it. `DisposeAsync` makes up for it now, and it closes the file also when its last writes fail; disposing again after that does nothing.

A page's directory is 24 bytes longer than before. A consumer that compares files byte for byte has to renew what it compares with.

## 4.15

**Raster: a band `CoverageMask` can move to another top (Codecs #151).** `CoverageMask.MoveTo(int top)` makes an existing mask hold the rows `top` to `top + Height - 1` of the picture, with its own array kept, so a page drawn band by band needs one mask instead of a new `float[width * height]` for every band. It throws `ArgumentOutOfRangeException` for a negative top or one above `int.MaxValue - Height`, and `InvalidOperationException` while the mask holds coverage that was not flushed. `PolygonRasterizer.FillInto` also no longer allocates on each call for its edge sort, so a warmed-up mask and rasterizer walk a page without allocating per band. Additive: no pixel of an existing call changes.

## 4.14

**JPEG 2000: an image can be read a few rows at a time, without ever holding the whole of it (Codecs #142).** `Jpeg2000RowReader.Open(data, reduce)` takes a raw codestream or a JP2 file and reads it top to bottom: `ReadRows` gives the next rows as the samples `Decode` gives, and `ReadRowsRgba8` as `DecodeRgba8`'s RGBA (`CanReadRgba8` says whether the image is one it takes). `reduce` leaves out the finest resolution levels as `Decode`'s does. The rows are byte for byte the whole decode's, however they are cut into batches. It refuses what `Decode` refuses, with the same exception type, at `Open` and before any code-block is decoded.

What it holds follows the width, not the height: one row of code-blocks a subband, a few rows of each resolution level and a strip of up to eight rows a component. No code-block is decoded twice. The whole decodes give the same pixels as before and take the same time.

**Measured** on a 7,200 x 5,400 RGB 9/7 JP2 of 5,831,816 bytes (the recipe is in `Jpeg2000RowsReport`), `--jpeg2000-rows-report --all --runs=5`, medians. Intel i7-10700, Windows 11 x64, .NET 10, each job limited to 4 logical processors, run as a pilot benchmark (no other pilot job beside it). The rows modes use one buffer of 512 rows. CPU and wall are of the decoding, the peak is the whole process's.

| mode | reduce | CPU s | wall s | peak working set MiB |
|---|---|---|---|---|
| `Decode` | 0 | 2.25 | 2.18 | 714 |
| `DecodeRgba8` | 0 | 2.11 | 2.07 | 639 |
| `ReadRows`, 512 rows | 0 | 2.19 | 2.09 | 84 |
| `ReadRowsRgba8`, 512 rows | 0 | 2.08 | 1.96 | 77 |
| `Decode` | 1 | 1.00 | 0.93 | 212 |
| `DecodeRgba8` | 1 | 0.92 | 0.86 | 194 |
| `ReadRows`, 512 rows | 1 | 0.94 | 0.81 | 64 |
| `ReadRowsRgba8`, 512 rows | 1 | 0.91 | 0.81 | 61 |

The whole decode against the build before this release (`--jpeg2000-report --runs=31`, four alternating pairs, the Internet Archive scan, median of each build's four, new / old): 150.6 / 149.8 ms at full size, 46.1 / 46.1 ms at reduce 1, 16.9 / 17.1 ms at reduce 2, with the same bytes allocated. The level shift and clamp stage alone reads about 2.5% higher at full size and reduce 1, which is inside the spread of the totals.

## 4.13

**JBIG2: the decoded page is held at one bit a pixel, and a caller can copy it out a band of rows at a time (Codecs #143).** `Jbig2Image` has two new methods, `CopyRows(firstRow, rowCount, destination)` (one byte a pixel, 0 or 1) and `CopyRowsToGray8` (black 0, white 255), rows tightly packed at `Width` bytes, zero rows allowed. `Bits` is unchanged to a caller, but it now unpacks the whole page on its first call and keeps the array; `ToGray8`, `ExpandToGray8`, `ToRaster` and the facade's decoder read the packed page and do not. An A0 sheet at 400 dpi is a 31 MB page instead of 248 MB. No pixel changes and nothing removed.

**Generic and halftone regions are decoded a row at a time.** A generic region (arithmetic or MMR) keeps only the byte rows it can still read (the current one and as far up as the template and the AT pixels reach, at most 129 and never more than the region has) and combines each finished row straight into the packed page; an intermediate one is stored packed. A halftone region's canvas and patterns are packed, and its grey planes take one byte a cell instead of five. A 13,244 x 18,724 page made of one full-page generic region now allocates about 31 MB, arithmetic or MMR (it was about 496 MB). No pixel changes, and the same streams are refused with the same exceptions.

**Symbols, text regions and refinement regions are packed too.** Symbols, exported and aggregate symbols, text canvases and intermediate regions are held at one bit a pixel. A refinement region reads a packed reference through three unpacked rows (of at most 65,536 columns, so a region millions of pixels wide and a row high does not hold four bytes a pixel) and writes each finished row out, so a page refinement takes a packed copy of the page under it and goes straight back onto the page. A dictionary or text region reuses one set of rows for all its glyphs. On a 13,244 x 18,724 page: through a text region about 62 MB (it was about 496 MB), through a page-sized symbol about 93 MB (744 MB), and a whole-page refinement about 62 MB (992 MB with the generic region before it). Nothing in the package keeps a whole bitmap at a byte a pixel except the array `Bits` makes on request. No pixel changes, and the same streams are refused with the same exceptions; TPGRON in a refinement is still refused.

**Speed, old against new.** Old is the last build that held a byte a pixel (4.8, commit 9b73f26), new is this one, both running `--jbig2-report` in five alternating pairs on one machine: Intel i7-10700, Windows 11 x64, .NET 10.0.16, the job limited to 4 logical processors. **Other work loaded the machine during the sitting** (some runs took two or three times as long as their neighbours, in both builds, and the CPU read 17% at the start and 91 to 100% at the end), so each cell is the fastest of the five runs' medians, old / new. For the large pages the old column agrees closely with the medians of an earlier sitting on a quiet machine.

Large pages (13,244 x 18,724, one region each) and the Internet Archive scan mask (2461 x 4042), in milliseconds:

| input | decode | decode + `Bits` | decode + `ToGray8` |
|---|---|---|---|
| ia scan mask | 48.3 / 45.4 | 45.8 / 47.2 | 54.1 / 47.0 |
| generic, TPGDON | 1132 / 1138 | 1135 / 1227 | 1375 / 1178 |
| generic | 1217 / 1136 | 1151 / 1199 | 1373 / 1174 |
| halftone | 438 / 216 | 427 / 236 | 651 / 234 |
| MMR | 102.9 / 63.6 | 115.9 / 89.9 | 326 / 86.3 |
| refinement | 5061 / 2352 | 4926 / 2369 | 4979 / 2341 |
| symbol | 1158 / 1085 | 1160 / 1100 | 1355 / 1098 |

The committed fixtures, in microseconds, with `DOTNET_TieredCompilation=0`: a decode this short is otherwise timed while the JIT is still replacing it, which read `sym_tpgd` as four times slower when it is not.

| fixture | decode | decode + `Bits` | decode + `ToGray8` |
|---|---|---|---|
| s (32 x 16) | 13.0 / 13.7 | 13.8 / 14.1 | 14.1 / 14.0 |
| s_tpgd (32 x 16) | 10.8 / 11.2 | 10.6 / 11.2 | 11.6 / 11.4 |
| e (32 x 16) | 13.2 / 14.2 | 13.2 / 14.3 | 14.3 / 14.2 |
| e_tpgd (32 x 16) | 10.3 / 11.3 | 10.3 / 11.2 | 11.1 / 11.5 |
| sym (64 x 40) | 40.5 / 39.7 | 39.7 / 44.6 | 48.7 / 44.0 |
| sym_tpgd (64 x 40) | 39.3 / 43.1 | 39.3 / 43.3 | 48.2 / 44.7 |

**The old build's spread**, to read the two tables against: the lowest and highest of its five runs' medians, in the same units.

| large input, old | decode | decode + `Bits` | decode + `ToGray8` |
|---|---|---|---|
| ia scan mask | 48 to 196 | 46 to 148 | 54 to 174 |
| generic, TPGDON | 1132 to 2739 | 1135 to 1429 | 1375 to 2398 |
| generic | 1217 to 3361 | 1151 to 2812 | 1373 to 3672 |
| halftone | 438 to 1484 | 427 to 1306 | 651 to 1580 |
| MMR | 103 to 181 | 116 to 279 | 326 to 714 |
| refinement | 5061 to 12470 | 4926 to 10270 | 4979 to 12020 |
| symbol | 1158 to 3214 | 1160 to 2894 | 1355 to 3819 |

| fixture, old | decode | decode + `Bits` | decode + `ToGray8` |
|---|---|---|---|
| s | 13.0 to 16.6 | 13.8 to 21.8 | 14.1 to 16.6 |
| s_tpgd | 10.8 to 13.1 | 10.6 to 13.6 | 11.6 to 17.0 |
| e | 13.2 to 13.7 | 13.2 to 16.1 | 14.3 to 20.0 |
| e_tpgd | 10.3 to 14.2 | 10.3 to 16.5 | 11.1 to 11.9 |
| sym | 40.5 to 63.4 | 39.7 to 52.6 | 48.7 to 83.7 |
| sym_tpgd | 39.3 to 53.0 | 39.3 to 44.4 | 48.2 to 53.7 |

**What is slower.** No slowdown here stands clear of that spread. On the tiny fixtures the new fastest medians are up to about 1 microsecond above the old ones on the 32 x 16 files, 4 on `sym_tpgd` decode and 5 on `sym` followed by `Bits`; all but `e` decode (14.2 against 13.2 to 13.7) lie inside the old build's own range, and a second set of five alternating pairs did not repeat the `sym` and `sym_tpgd` ones. On the two large generic pages, decoding and then asking for `Bits` read 4 to 8% (50 to 90 ms) slower, also inside the old range. That one has a known cause: the old decoder already held the array `Bits` returns and the new one unpacks it, which is the price of holding the page packed, and `CopyRows` avoids it.

**Memory** on the 13,244 x 18,724 pages: bytes one decode allocates, and the peak working set of a fresh process that decodes the page once.

| input | allocated MB, old | allocated MB, new | peak working set MiB, old | peak working set MiB, new |
|---|---|---|---|---|
| generic, TPGDON | 496.0 | 31.1 | 503 | 60 |
| generic | 496.0 | 31.1 | 503 | 60 |
| halftone | 531.0 | 66.0 | 534 | 92 |
| MMR | 496.1 | 31.1 | 504 | 61 |
| refinement | 992.0 | 62.2 | 976 | 90 |
| symbol | 744.0 | 93.1 | 740 | 119 |

MB is millions of bytes; MiB is 2^20 bytes, as the report prints the working set.

**What did not change:** the decoded pixels, the resource limits (`Jbig2Limits` and the pixel budget), which streams are refused and with which exceptions (TPGRON in a refinement region included), and what `Bits` returns.

## 4.12

**JPEG: `JpegRowReader` reads the next rows of an image without decoding from the top each time** (Codecs #141). `JpegRowReader.Open(data, scale)`, or `Open(data, x, width, scale)` for a range of columns, then `ReadRows(buffer)` until it returns 0: each call fills as many whole rows as fit, tightly packed RGBA, byte for byte the rows of `JpegDecoder.Decode` (its columns). Before this a viewer walking down a large scan in bands had `DecodeRegionTo`, which on a stream without restart markers entropy-decodes from the top for every band. The reader holds what a decode holds while it runs: a few MCU rows of samples, plus the coefficients of a progressive stream, or whole planes for a stream that cannot be decoded a few rows at a time (found at `Open`, so no row is ever decoded again). Damaged streams give what `Decode` gives, rows or the same `InvalidDataException`. Additive; no pixel of an existing call changes.

Measured on a file of the issue's shape (not the issue's own, which is not in the repository): 14,400 x 10,800 baseline 4:2:0, quality 85, no restart markers, 13,237,446 bytes, written by `JpegEncoder`. Each mode reads the whole image in its own process; medians of 3 alternating runs on an i7-10700 (64 GB, Windows 11 x64, the processes limited to 4 logical processors), with no other build, test or benchmark job running:

| Read the whole image | CPU s | wall s | peak working set MiB |
|---|---|---|---|
| one whole decode | 0.86 | 0.83 | 635 |
| `DecodeRegionTo`, 256 rows a call (43 calls) | 4.78 | 4.70 | 57 |
| `JpegRowReader`, 256 rows a call (43 calls) | **0.89** | 0.86 | **55** |
| `JpegRowReader`, 1,024 rows a call (11 calls) | 0.81 | 0.78 | 98 |

So the reader costs about one decode (3 to 4% more here) in the memory of the banded region calls. Peak memory at 1,024 rows is higher because the caller's buffer is 56 MiB instead of 14. The reader's rows were also checked equal to `DecodeTo`'s over all 10,800 rows. `--jpeg-rows-report` in the benchmarks project makes the file and prints the table.

## 4.11

**`TiffWriter` compresses the strips or tiles of a page in parallel (Codecs #146).** A Deflate or ZlibPkzip page with more than one strip or tile has them deflated on the thread pool, at most one per processor at once. No API change, and every file is byte for byte the one 4.10 wrote.

- **What it holds:** at most `Environment.ProcessorCount` segments, each as a copy of its pixels and their compressed form, in buffers that later segments of the page reuse and that are dropped with the page. 4.10 held one.
- **A source may still reuse its buffer:** the writer copies a segment before it asks for the next, asks for them in order and writes them in order. It may ask for a segment before the ones ahead of it are in the stream, and `IImageSource.GetSegmentAsync` now says so. The source and the stream are never used at the same time.
- **Errors and cancellation come out as before:** when the source fails at a segment, the ones before it are written and the caller gets that same exception. No compression is still running when `AddPageAsync` completes.
- An uncompressed page, a page of one segment and `IsPreCompressed` segments go one at a time, as before. An uncompressed segment is now written from the source's own memory instead of a copy of it.

**Measured: a 19,200 x 4,096 RGB page written with Deflate in strips of 64 rows.** "Drawing" is white paper with a grid, diagonals and flat blocks; "scan" is a paper tone gradient with about 3 bits of noise in every channel. "Before" is 4.10 (commit 2c5b8b0, this branch's merge base) with the same report added. Processors is `DOTNET_PROCESSOR_COUNT`. Each cell is the median of five runs, one process each, before and after alternating, with the lowest and highest in brackets. Peak is the whole process's peak working set; it was 250 MiB before the write started, nearly all of it the page.

| page | processors | wall before | wall after | CPU before / after | peak before / after |
|---|---|---|---|---|---|
| drawing | 1 | 0.201 s (0.200-0.204) | 0.203 s (0.202-0.204) | 0.20 / 0.20 s | 257 / 253 MiB |
| drawing | 4 | 0.201 s (0.200-0.203) | 0.084 s (0.083-0.100) | 0.22 / 0.25 s | 257 / 269 MiB |
| drawing | all (16) | 0.204 s (0.202-0.303) | 0.064 s (0.063-0.097) | 0.20 / 0.44 s | 257 / 314 MiB |
| scan | 1 | 3.92 s (3.90-3.98) | 3.83 s (3.75-3.86) | 3.92 / 3.80 s | 781 / 260 MiB |
| scan | 4 | 3.93 s (3.84-3.98) | 1.04 s (1.03-1.09) | 4.03 / 4.09 s | 782 / 295 MiB |
| scan | all (16) | 3.93 s (3.84-3.95) | 0.47 s (0.42-0.52) | 4.00 / 5.84 s | 782 / 413 MiB |

- **Same bytes.** Both pages, in strips of 64 rows and in 256 x 256 tiles, have the same size and SHA-256 before and after, and after at 1, 4 and 16 processors. So do the single strip and the strips of one row below, and the TIFF of the PNG below.
- **One processor is not slower:** the differences are within the spread of the runs.
- **Memory is what the segments in flight need, and on a scan less than before.** Above the 250 MiB held before the write, the new writer added 10, 45 and 163 MiB for the scan at 1, 4 and 16 processors, and 3, 19 and 64 MiB for the drawing. The old writer added 531 MiB for the scan and 7 MiB for the drawing. It made a new copy and a new compressed array for every strip, where the new one reuses its buffers.
- **256 x 256 tiles (one run each):** drawing 0.27 s before and 0.28 / 0.15 / 0.14 s after at 1 / 4 / 16; scan 2.81 s before and 2.76 / 0.75 / 0.41 s after. Peak: drawing about 480 MiB both ways, scan 728 MiB before and 481 to 492 MiB after.
- **A page of one segment gains no time**, as expected (scan, three runs: 4.0 s before and after, at 1 and at 16 processors). Its peak fell from 778 to 644 MiB. Segments that come compressed (`IsPreCompressed`) are not compressed again, so they gain nothing either.
- **Strips of one row on a small page (1,000 x 1,000, three processes of ten writes each):** the scan went from 86 ms to 40 ms at 16 processors and did not change at 1. The drawing, whose 1,000 strips each compress in microseconds, was the same at 1 and 4 processors, but at 16 its median over those ten writes was 34 ms against 29 ms. A run of 100 writes in one process (16 processors, one process each way) shows that to be the start of a process: writes 51 to 100 had a median of 26 ms before and 21 ms after, writes 4 to 10 had 30 ms before and 35 ms after. It spends more CPU there (about 72 ms a write against 63).

**`AddPngPageAsync`, the 19,200 x 14,400 PNG of the 4.10 table below** (three runs each): 2.4 s before and after at 1 processor; 2.1 s before and 1.1 s after at 4 and at 16. CPU 2.3 to 2.5 s throughout. Peak working set fell from 155 to 65 MiB at 1 processor, from 165 to 84 MiB at 4, and from 165 to 136 MiB at 16.

Machine: Intel Core i7-10700 (8 cores, 16 logical processors), 64 GB, Windows 11 Pro x64, power plan High performance, .NET 10.0. The runs were queued as pilot jobs that run alone, but other programs on the desktop still ran: the CPU was 28% in use when the main measurement began and 9% when it ended. The commands are in the summary comment of `benchmarks/SharpAstro.Codecs.Benchmarks/TiffWriteReport.cs`; the two pages here are not the ones in #146, whose times differ.

## 4.10

**`TiffWriter.AddPngPageAsync` writes a PNG in strips of 64 rows instead of holding the unpacked page three times (Codecs #145).** The IDAT payloads are read where they lie in the file, and each row is inflated and unfiltered as it goes, so what reading a page allocates is one strip and does not grow with the page's height. **A TIFF made by `AddPngPageAsync` now has many strips (`RowsPerStrip` 64) where it had one.** The pixels are the same.

- `PngDeflateSource.Create(png, rowsPerStrip)` (new) hands out raw strips; a segment is valid until the next one is asked for. `Create(png)` still gives one ZLIB segment (`IsPreCompressed`), now deflated row by row so that the unpacked page is never held; the compressed bytes are held, twice for a moment while the result is copied out of the stream they were written to. The scratch file mapping is gone.
- `PngPredictor.UnfilterRow` (SharpAstro.Png) is public: one row, unfiltered in place against the row above.
- **Now refused:** an interlaced (Adam7) PNG (`NotSupportedException`; it used to be read as if it were not interlaced, which gave a wrong picture or an error). An unknown interlace method, a width or height that is not positive, a chunk that runs past the end of the file, no IDAT, data that ends early or runs past the last row (`InvalidDataException`; a short PNG used to give a page with fewer rows than its header says), and a header declaring more than 1032 times the IDAT bytes, which is refused before anything is sized from it. A file that only lacks IEND is still read, and chunk CRCs are still not checked. A page that is refused is not added; strips of it that were already written stay in the file as bytes nothing refers to.

**Measured: a 19,200 x 14,400 RGB page (829,440,000 bytes of pixels, a 32,924,100 byte PNG) added by `AddPngPageAsync`.** "Before" is origin/master (095d74d) with the same report added, run once. "After" is three runs, one process each. The peak is the whole process's peak working set, and it includes the PNG file the caller holds in memory.

| | peak working set | CPU | wall | TIFF bytes |
|---|---|---|---|---|
| before | 2,592 MiB | 4.1 s | 4.1 s | 33,158,630 |
| after | 161 MiB (all three runs) | 4.4 / 4.5 / 4.7 s | 4.5 / 5.2 / 5.6 s | 33,156,066 |

All 14,400 rows (225 strips) of the new TIFF read back equal to the drawing.

**More than 2 GiB of pixels, once:** a 28,800 x 28,800 RGB PNG (2,488,320,000 bytes of pixels, a 93,307,444 byte file) was written in full: a TIFF of 94,380,122 bytes, peak working set 405 MiB, CPU 7.8 s, wall 7.5 s. All 28,800 rows (450 strips) read back equal to the drawing.

Machine: Intel Core i7-10700 (8 cores, 16 logical processors), 64 GB, Windows 11 Pro x64. It was not quiet: other pilot jobs ran at the same time (TianWen, pilot and PDF.Lib builds and tests), and the job queue reported about 3.4 to 4.8 cores in use by work outside pilot, so the CPU and wall times are not clean timings. The commands that repeat these runs are in the summary comment of `benchmarks/SharpAstro.Codecs.Benchmarks/TiffPngPageReport.cs`.

## 4.9

**Raster: a `CoverageMask` can hold a band of rows of a larger picture** (Codecs #148). `new CoverageMask(width, height, top)` holds rows `top` to `top + height - 1`, `Top` says which, and `PolygonRasterizer.FillInto` sweeps only those rows in the picture's own coordinates, so a picture drawn a band at a time has bit for bit the coverage and pixels of the picture drawn whole. `Row`, `MaxRow` and `MaxPixel` take the picture's row number; `FlushTo` composites onto an image holding the same rows. Additive: with `Top` 0 no pixel moves and every earlier member keeps its signature. Code that walks `0..Height - 1` over a mask must add `Top` once it is handed one with a top.

## 4.8

**JPEG 2000 reconstructs in place. At full size (reduce 0, the 2455x4076 IA scan) it is no longer 35-55% slower than 4.7 but is still about 14% slower on the median of the three runs per form (143 against 125 ms, the two forms' ranges overlap: 129-152 against 123-146), while the decode's own stage timers read level (106 against 108 ms); reduce 1 and 2 are equal or a little faster (37.6 against 40.0 ms, 14.4 against 14.9).** In return a 3-component 9/7 decode allocates about 16 bytes a pixel, not 21 (arrays of 85 KB or more: 4, not 40, no band arrays and no spare), and a `Jpeg2000Scratch` keeps about 12 bytes a pixel, not 17. No API change and no pixel changes (byte-identical to 4.7 on every fixture, `Jpeg2000InverseWaveletEquivalenceTests`). It is Codecs #127: a tile-component has one plane, tier-1 writes each subband into its quadrant of it (a Mallat layout, the band is a window into the plane), and every level's wavelet filters where the samples stand, as OpenJPEG does.

**How the 9/7 level runs.** The row pass filters each plane row from where it stands and writes it to its natural row (the plane holds the even rows, then the odd; the rows are moved by following the cycles of that permutation with one saved row, so no separate pass copies rows). The column pass then runs cut 3's vertical pipeline over whole rows in place. The first form of 4.8's cut 7 gathered strips of 32 columns, filtered them and wrote them back; it measured 172.6 ms at reduce 0 (+35% against cut 6), because each strip reads and writes two cache lines in each of 4076 rows. The 5/3 (lossless) path still uses those strips; it was not the subject of #127's measurements and has not been timed against cut 6.

Time, ms, `--jpeg2000-report --runs=7`, three runs of each form (cut 6 is `--level=6`) in separate processes, interleaved, not strictly alternating; SE1, 4 logical processors, shared with other jobs, outside load not measured and none put on deliberately. "Ours" is the report's median column; "stages" the sum of the decode's own stage timers (the last run's), which the machine's load moves less:

| image | reduce | 4.7 (cut 6), ours | 4.8 (cut 7), ours | 4.7 stages | 4.8 stages |
|---|---|---|---|---|---|
| full 2455x4076 | 0 | 123.2 / 125.3 / 146.4 | 129.4 / 143.3 / 151.8 | 102.5-109.3 | 99.2-124.5 |
| full 1228x2038 | 1 | 39.4 / 40.0 / 42.7 | 37.5 / 37.6 / 39.4 | 39.4-41.4 | 36.1-40.0 |
| full 614x1019 | 2 | 14.6 / 14.9 / 15.1 | 13.5 / 14.4 / 14.9 | 14.1-14.7 | 13.7-14.6 |
| crop 128x128 | 2 | 1.7 / 1.7 / 1.8 | 1.8 / 1.8 / 1.8 | | |

Memory, one decode (`--jpeg2000-report`): allocated 220.4 MB to 172.7 MB at reduce 0, 55.8 to 43.9 at reduce 1, 14.6 to 11.6 at reduce 2; band arrays 114.5 MB to none.

The IA scan's six images, 30 rounds at reduce 0 over a 300 MB live heap (`--jpeg2000-alloc-report --six --level=N`, one run of each form, counts do not move with load, CPU and working set do):

| scratch | | alloc MB/round | gen-2 / 30 | CPU ms/round | RetainedBytes MB | peak working set MB |
|---|---|---|---|---|---|---|
| none | 4.7 | 645.1 | 59 | 293 | 0 | 1124 |
| none | 4.8 | 492.4 | 45 | 252 | 0 | 1317 |
| 256 MB | 4.7 | 125.6 | 14 | 209 | 180.3 | 1124 |
| 256 MB | 4.8 | 125.7 | 14 | 212 | 127.3 | 1317 |
| unlimited | 4.7 | 125.6 | 14 | 209 | 180.3 | 1124 |
| unlimited | 4.8 | 125.7 | 14 | 210 | 127.3 | 1317 |

Without a scratch: 24% less allocated, 24% fewer gen-2 collections, 14% less CPU. With a scratch: allocation and CPU unchanged (the RGBA alone is 125 MB), the scratch keeps 53 MB less. The peak working set is the process's, set by the first (no scratch) configuration, and it was higher for 4.8 in this run (1317 against 1124 MB); do not read it as a gain.

`roadmap/jpx.md` ("Reconstruct in place") has each try and its A/B. `tests/mutation/lists/jpeg2000-inplace.py` holds eleven deliberate bugs; three were run locally and caught (the 9/7 high half read at half of the level's width, read with the level's origin, and the previous form's), and the rest have not been run: they run in CI's `Mutation check` when the `mutation` label is on the PR. New fixtures at non-zero image origins (`opj_compress -d`: 5/3 exact against their sources in `Fixtures/jpeg2000`, 9/7 in `Fixtures/jpeg2000-lossy`) cover what every other fixture (origin 0) cannot: the level's `X0`/`Y0` in the row split, the permutation and the Mallat offsets.

The benchmarks gained the four other Internet Archive scan images (`benchmarks/.../jpeg2000-inputs/`), `--level=N` on both reports and the six-image long form.

**Fixed: `TiffWriter` refuses to write past 4 GiB** (Codecs #144). A TIFF's offsets are 32 bits, and the writer cast
its positions to `uint` unchecked, so a file grown past 4,294,967,295 bytes held offsets that had wrapped around and no
error was raised. `AddPageAsync` (and the JPEG and PNG forms) now throws an `InvalidOperationException` naming the
limit before it writes a strip or tile, a directory or a directory's values that would end past it. The pages added
before are kept, and strips of the refused page that were already written stay in the file, unreferenced. A file below
the limit is byte for byte what it was. A run-number patch of 4.8.

## 4.7

**Raster: a `CoverageMask` can be a window onto the caller's own array.** `new CoverageMask(coverage, start, stride,
width, height)` gathers into `coverage`, row `y` starting at `start + y * stride`, so a caller that reads coverage
itself rather than compositing it fills its own picture, or a box of it, at no copy and no second picture. A fill clips to
the window as to any mask's edges, and nothing outside it is written. A pixel is only ever raised, so the caller
clears the window first. `FlushTo` on a window wipes the whole touched rectangle, so a window's caller reads `Row` and
does not flush. `Row` refuses a `y` outside the window. Additive: a mask of its own is as before. It is for SharpAstro.Fonts' `SmoothRasterizer` over this sweep,
whose scene entry point sets the coverage of a path's box on a canvas and touches nothing else.

## 4.6

**Raster: `PolygonRasterizer` takes how many heights of each pixel row it samples.** `new PolygonRasterizer(subSamples)`,
at least 1; `new PolygonRasterizer()` is `DefaultSubSamples`, four, as before, so no pixel changes, and the parameterless constructor is kept as its own member so a binary built against an
earlier version still runs without a rebuild. It is for
SharpAstro.Fonts' `SmoothRasterizer`, which lets its caller choose and is to become an adapter over this sweep: the two
cover the same pixels on the same edges but for 4 in a million, which differ by one level (SharpAstro/Fonts.Lib#53).
The 1.5 times this note first gave for the speed on glyphs was an upper bound, this sweep reused on ready points
against a fresh call of the other; the adapter's benchmark against the old code on the same work is the measure.

## 4.5

**Jpeg: a YCbCr JPEG turns into RGBA sixteen pixels at a time.** No API change, and no pixel changes.

- `JpegColor.YCbCrToRgbaRow` does its blocks of sixteen pixels in 128-bit vectors, in the same fixed-point maths as
  the scalar loop (the same products, the same mask on the green chroma term, the same shift and clamp), and finishes
  the row with the scalar loop. `JpegColorVectorTests` holds it to the scalar loop on all 16,777,216 (Y, Cb, Cr)
  triples and at row lengths either side of a block.
- Measured in pdf-viewer's CPU page renderer (2048 px, SE1 under load, so the times are rough): the images of a
  JPEG-heavy sheet went from 558 to 370 ms under NativeAOT and from 479 to 351 ms under JIT.

## 4.4

**Raster: an ellipse's pixels are those whose centres are inside it, and one span walk for lines and ellipses.**
Additive in API; the ellipses' pixels move (they were half a pixel off their own docs). Lines do not move.

- **`ShapeSpans`** cuts a line (`Line`), a filled ellipse (`FilledEllipse`) or an ellipse outline (`EllipseOutline`)
  into spans of whole pixels and hands each to an **`ISpanSink`** (`Fill(x0, y0, x1, y1)`, half-open, never empty),
  passed by `ref` so a struct sink costs no allocation and no interface call. `RgbaImage` draws its lines and ellipses
  through them, and DIR.Lib's `Renderer` can draw its defaults through them instead of keeping a second copy of the
  same code. The line walk is DIR.Lib's line code unchanged; `RgbaImageDrawingTests` still holds it to the reference
  transcription byte for byte.
- **The ellipses follow one rule:** a pixel is in the ellipse inscribed in `[x0, x1) x [y0, y1)` when its centre is
  inside it (a centre on the edge is outside, so a fill and a 1 px outline stay inside the box),
  and an outline of stroke `w` (truncated to a whole number, at least 1) is the ellipse grown by `w/2` less the one
  shrunk by `w/2`. It is worked in doubled integer coordinates, so it is exact and every ellipse is its own mirror
  image about its box's centre. What the code from DIR.Lib did instead:
  - `FillEllipse` tested a pixel's left edge, not its centre, across the row (its rows were sampled at the centre), so
    a fill sat half a pixel right: a 10 x 10 dot lost part of its left column and gained pixels on its right.
  - The 1 px outline walked around an integer centre, so on an even box it reached one column and one row past the
    box and was lopsided, and it drew eight pixels twice, which a translucent colour showed as darker spots.
  - The thick ring was lopsided on an odd box, and an odd stroke drew a pixel thin (a stroke of 3 was 2 wide).
- Unchanged: a box under 2 px draws no outline, an empty box no fill, and an outline's corners may come in either
  order. A consumer's captures move wherever it draws an ellipse on an `RgbaImage` (DIR.Lib's CPU renderer, the
  plate-solve annotation and focus charts of TianWen.Lib).
- Tests: the reference applies the rule a pixel at a time, and apart from it every ellipse must mirror about its box's
  centre, a fill or a 1 px outline must stay in its box, a translucent one must blend each pixel once and a stroke of 3
  must be 3 wide; those failed on 4.3 first. `ShapeSpansTests` holds what a sink is given: no empty span, a filled row
  one span and an outline row at most two that do not touch, an outline plus the shrunk fill exactly the grown fill.

## 4.3

**JPEG 2000: a soft mask, four components and the facade's raster straight from the wavelet planes.** Additive; no pixel changes.

- **`Jpeg2000Decoder.DecodeGray8(data, reduce[, scratch])`** decodes one 8-bit component to a byte a pixel (a PDF soft
  mask), or gives null for any other input. No interleaved `ushort[]` (2 bytes a pixel) and no byte loop over it.
- **`Jpeg2000Decoder.DecodeCmyk8(data, reduce[, scratch])`** decodes four 8-bit components to four bytes a pixel, in the
  stream's component order, or gives null. The colour conversion stays the caller's. No interleaved `ushort[]`
  (8 bytes a pixel) and no `To8Bit` pass.
- **The facade's `TryDecode`** (`Jpeg2000ImageDecoder`) builds its raster straight from the planes: UInt8 for up to 8 bits,
  host-order UInt16 above, scaled as before, each sample written once. No interleaved `ushort[]` and no second array.
  It has no scratch overload and no reduce (the facade has neither); `ToRaster(data, reduce)` is internal, for the tests
  and the benchmark.
- All four pixel passes (RGBA, grey, CMYK, raster) share one round, shift and clamp, `PixelLevel`, and each reads the
  image's count of samples, never an array's length. The old routes are kept as references
  (`ToRasterFromSamples(Decode(..))`, `LevelShift`) and the new ones must equal them byte for byte.

Measured as 4.1 was, by `dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-alloc-report`:
a 2455 x 4076 scan (the Internet Archive scan, recoded to 1, 4 and 16-bit-RGB inputs; Magick.NET would not write four
components, so that input is made with `opj_compress -F ... -I`; `ReadInfo` confirms each input), bytes allocated by one
decode after a warm-up, then 30 rounds over 347 MB of small live objects. Two runs, each its own process; the machine was
shared with other jobs and its load was not measured, so the times (also in the report) mean little. Bytes were identical
in both runs; gen-2 counts moved by one or two.

| One decode, reduce 0 (MB, bytes a pixel) | old, no scratch | old, scratch | new, no scratch | new, scratch |
|---|---|---|---|---|
| Soft mask: `Decode` + byte loop / `DecodeGray8` | 115.1 (12.1) | 29.2 (3.1) | **96.0 (10.1)** | **10.1 (1.1)** |
| Four components: `Decode` + `To8Bit` / `DecodeCmyk8` | 316.8 (33.2) | 116.4 (12.2) | **240.5 (25.2)** | **40.1 (4.2)** |
| Facade, 8-bit RGB: `ToRasterFromSamples(Decode)` / `TryDecode` | 249.0 (26.1) | 86.8 (9.1) | **191.8 (20.1)** | none |
| Facade, 16-bit RGB | 335.6 (35.2) | 173.4 (18.2) | **221.1 (23.2)** | none |

At reduce 1 the same: mask 29.2 / 7.7 old, 24.4 / 2.9 new; four components 80.6 / 30.5 old, 61.5 / 11.4 new; facade RGB8
63.0 / 22.4 old, 48.6 new; facade RGB16 85.1 / 44.5 old, 56.4 new.

| 30 rounds, reduce 0, gen-2 collections (run 1 / run 2) | old, no scratch | old, 256 MB scratch | new, no scratch | new, 256 MB scratch |
|---|---|---|---|---|
| Soft mask | 12 / 12 | 3 / 3 | 11 / 11 | **0 / 0** |
| Four components | 30 / 30 | 9 / 9 | 29 / 29 | **2 / 2** |
| Facade RGB8 | 19 / 20 | 8 / 8 | 18 / 17 | none |
| Facade RGB16 | 30 / 30 | 11 / 12 | 22 / 22 | none |

What the figures say: without a scratch the new routes save the interleaved array (about 19 MB for the mask's 2 bytes a
pixel, 76 MB for four components, 57 MB for RGB8, 115 MB for RGB16); with a scratch a mask or CMYK decode allocates close
to its output alone (1.1 and 4.2 bytes a pixel). The facade's saving is a quarter to a third; a scratch for it would
save more (the old route with one allocates 9.1 bytes a pixel against 20.1) and is not offered. A 16-bit RGB decode took
about 3.6 s here, nearly all tier-1, which these changes do not touch.

Time of the facade's `TryDecode` on 8-bit RGB at reduce 0, old route against new in one sitting (one run of
`--jpeg2000-alloc-report`, job j14244, one process, the machine shared with other jobs): one decode after a warm-up,
`ToRasterFromSamples(Decode)` 171.2 ms against `TryDecode` 153.8 ms; over the 30 rounds on the live heap, 152.2 against
145.1 ms a round (the old route with a scratch, which the facade does not offer, 127.7). The new route is not slower, so the
raster pass keeps its scalar body for 3 components at depth 8; a vector body would work on a pass that is a small part of a
decode whose time is the wavelet and tier-1.

Mutation record: `tests/mutation/lists/jpeg2000-pixels.py` holds 14 deliberate bugs in the pixel passes (grey: a scalar tail
and a vector loaded twice; `PixelLevel`: truncating instead of rounding, the shift left out, a clamp rail one low;
CMYK: a tail one short, components swapped, the fourth byte left at 255, truncation; the raster: the `+ max / 2` left
out, 16-bit samples scaled, red and green swapped under a pending ICT, a tail one short, UInt16 in the other byte
order), each introduced alone. Each leg ran two locally with `--only` and the tests caught them; the whole list runs in CI's `Mutation check`.
`mutate.py` gained a list-level `FILTER`; its `codecs` tests run in the repository the script sits in, file edits in the list's.

Known gap: `DecodeCmyk8` returns null for four 8-bit components that mix 5/3 and 9/7 (a `COC` can do this), as `DecodeRgba8` does; `Decode` still handles such an image.

## 4.2

**JPEG 2000: a decode's large arrays kept for the next (`Jpeg2000Scratch`).** Additive; no pixel changes.

- **`Jpeg2000Decoder.DecodeRgba8(data, reduce, scratch)` and `Decode(data, reduce, scratch)`** take a `Jpeg2000Scratch`
  the caller owns, one per thread. A decode takes its wavelet planes, band arrays and spare buffer from it and leaves
  them there when it ends, so a later decode of a size it has seen, or a little smaller, allocates about the RGBA it
  returns. Everything a 3-component 9/7 decode allocates beyond its output is scratch, about 17 bytes a pixel against
  the RGBA's 4, all of it on the large object heap.
- **An array serves a request of its length or up to a quarter shorter**, the shortest that fits. So the pages of a
  scan, a few percent apart in size, share one set, and an array never holds more than a quarter beyond its use. For
  that, every reader of a band or a plane now takes the image's count of samples (its bounds' area), never the
  array's length: the level shift, the RGBA writer, both colour transforms and the LL copies.
- **What it keeps between decodes is at most its `maxRetainedBytes`**, trimmed oldest first when a decode ends, never
  during one. `RetainedBytes` says how much it holds (count it in a memory budget), and `Release()` drops it all.
  `Release()` may be called from any thread at any time: a decode holding the scratch empties it as it ends, and a
  decode that starts during a release runs without it. Two decodes on one scratch is a caller bug and throws
  `InvalidOperationException`.
- Within one decode nothing changes: without a scratch the free lists are the decode's own, as in 4.1.

Measured as 4.1 was: the viewer corpus's Internet Archive scan (six 8-bit RGB 9/7 images: three about 2400 x 4000,
three about 800 x 1300), all six decoded to RGBA 30 rounds in one process over 300 MB of small live objects, two
processes each, alternating. Allocation and collection counts do not depend on machine load; the times do.

| Per round | 4.1 `DecodeRgba8` | 4.2, one scratch of 256 MB | 4.2, one scratch, no limit |
|---|---|---|---|
| Allocated | 645 MB | **126 MB** (the RGBA) | 126 MB |
| Gen-2 collections, 30 rounds | 64, 59 | **11, 12** | 5, 4 |
| CPU | 410, 404 ms | **224, 232 ms** | 247, 247 ms |
| What the scratch holds | none | 218 MB | 519 MB |
| Peak working set | 917, 966 MB | 1,446, 1,481 MB | 2,147, 2,430 MB |

The peak working set rises by more than the scratch holds: with a fifth of the collections, the RGBA a caller drops
waits longer to be collected. A first version matched arrays by exact length, and at 256 MB it saved nothing on this
run (645 MB a round): six sizes in turn, each evicted before it came back. Hence the quarter.

## 4.1

**JPEG 2000 straight to RGBA, with a little over half the allocation.** Additive; no pixel changes.

- **`Jpeg2000Decoder.DecodeRgba8(data, reduce)`** decodes an 8-bit grey or RGB image (not sYCC) straight to 8-bit
  RGBA, or gives null for any other (decode that with `Decode` and convert). The pixels are `Decode`'s samples
  widened (grey to R = G = B, alpha 255), byte for byte, but nothing lies between the wavelet and them: one pass
  rounds, shifts and clamps each pixel from the planes and writes it as a 32-bit word, the 9/7 colour transform (ICT)
  applied in the same pass, vectorised (it was a scalar pass of its own). There is no interleaved `ushort[]` (six
  bytes a pixel for RGB) and no second conversion. `Jpeg2000ImageDecoder.TryDecodeIntoRgba8` (so the facade and
  `RgbaImage.TryDecode<Jpeg2000ImageDecoder>`) writes such an image straight into the destination the same way.
- **A decode allocates its band arrays once, not once per component**: a component's band arrays and the wavelet's
  spare buffer go back to a free list of the decode's own once its wavelet has run, and the next component of the same
  size takes them (zeroed again where tier-1 relies on zeros). Nothing outlives the decode: it is not a pool, so an
  idle process holds no decoder memory. Cut 6 of `InverseWavelet.Level`, held equal to cut 5 on every fixture.

Measured on the Internet Archive scan in the viewer's corpus (`ia-mrc-jbig2-smask`: six 8-bit RGB 9/7 images, the
three large ones about 2400 x 4000), decoding all six to RGBA 30 rounds in one process over 300 MB of small live
objects, two processes each, alternating, on a machine under other load. Allocation and collection counts do not
depend on load; the times do.

| Per round | 3.47 + the viewer's conversion | 4.1 `DecodeRgba8` |
|---|---|---|
| Allocated | 1,134 MB | 645 MB |
| Gen-2 collections, 30 rounds | 88 | 49, 50 |
| CPU, collector included | 496, 508 ms | 277, 299 ms |
| Median wall time | 375, 396 ms | 233, 251 ms |
| Peak working set | 1,652 MB | 1,337, 1,365 MB |

What a 3-component 9/7 decode of A pixels still allocates is about 21A bytes: three result planes (12A, the ICT needs
all three), one component's band arrays (4A), the spare buffer (A) and the RGBA (4A).

## 4.0

**One colour type for the stack, and an image decoded straight into an `RgbaImage`.** Breaking: `SharpAstro.Vector`'s
`Rgba32` is gone.

- **`RGBAColor32` moved into `SharpAstro.Codecs.Abstractions`**, which depends on nothing. Its namespace stays
  `SharpAstro.Raster`, so no source that uses it changes (DIR.Lib, TianWen, Console.Lib, the renderers, pilot:
  about 4,300 uses). Raster forwards it there (`TypeForwardedTo`), so a binary built against Raster 3.46 that names
  it, such as DIR.Lib 13.0, still runs with Raster 4.0. **Take Raster and Abstractions at the same major**: a project
  that has Raster 3.46 beside Abstractions 4.0 sees the type twice (CS0433), as nothing makes NuGet raise Raster
  when only Abstractions moves.
- **`SharpAstro.VectorGraphics.Rgba32` is removed**; the scene, SVG and their callers use `RGBAColor32`. The two were
  the same four bytes. What only `Rgba32` had is now `RGBAColor32`'s, with the same results: `Transparent`,
  `WithMultipliedAlpha`, and its interpolation as `LerpTruncated` (t held to 0..1, channels rounded toward zero).
  `Lerp` keeps rounding to the nearest level, so neither side's pixels move. `RGBAColor32`'s alpha defaults to 255,
  as `Rgba32`'s did. Callers rename `.R`/`.G`/`.B`/`.A` to `.Red`/`.Green`/`.Blue`/`.Alpha`, and `Rgba32.Lerp` to
  `RGBAColor32.LerpTruncated`.
- **`SharpAstro.Raster` references `SharpAstro.Codecs.Abstractions`, not `SharpAstro.Vector`** (that reference existed
  only for the implicit conversion to `Rgba32`). `SharpAstro.Vector` references Abstractions, its first dependency.
- **`RgbaImage.TryDecode<TDecoder>(data, out var image)`**: any `IImageDecoder` reads the size, the image is made at
  that size, and the decoder writes its RGBA8 into the image's own pixels, with no second array and no copy. A header
  that names more than one array can hold is refused before anything is allocated. **`AnyImageDecoder`** (facade) is
  `ImageCodecs` as an `IImageDecoder` type, so `RgbaImage.TryDecode<AnyImageDecoder>(bytes, out var image)` takes any
  format the facade knows, without the facade referencing Raster or Raster the facade.

## 3.47

**`SharpAstro.Jbig2`: an arithmetic-coded generic region decodes 3.5x faster.** The three masks of an Internet Archive scan page
(2455x4076, 2303x3857 and 2461x4042, each a page-sized generic region) took 141-183 ms each and now take 40-54 ms (medians of
the second half of 20 decodes, three alternating rounds, on a Snapdragon X with another build running beside it). The output is
byte-identical: the same hash of the decoded bits in every round, on all three.

- **The context slides along the row** instead of being formed from sixteen bounds-checked reads per pixel. With the AT pixels at
  their nominal offsets, each template's cells on one row are a contiguous run of neighbours whose bits sit side by side in the
  context, so a row's window is a shift register that takes one pixel per step (`GenericRegionDecoder.Window`). A moved AT pixel
  is read where it is and written over its nominal cell's bit, as `Context` does. `Context` stays, as the per-pixel form the spec
  figures are read against. `SlidingContext_DecodesWhatThePerPixelContextDecodes` holds the two equal for every template, with
  nominal and moved AT pixels, with and without TPGDON and at widths narrower than a window, over arbitrary coded bytes; breaking
  the window by one pixel, or leaving a moved AT pixel's nominal bit in, fails it.
- **A region is merged into the page a vector at a time** (`Jbig2Bitmap.Combine`), one loop per operator, instead of a
  bounds-checked byte loop: a full-page combine was a third of the decode once the context slid. `Jbig2BitmapCombineTests` holds
  every operator against T.88 §7.4.1.5 pixel by pixel, at placements that clip on every side.
- **Tried and left out:** a pre-expanded MQ state table (one entry per packed context byte, the switch applied) made every mask
  10-15 ms slower in the same alternating runs. The arithmetic decode itself is serial: each decision needs the interval the last
  one left, and each pixel's context holds the pixel before it.

## 3.46

**New package `SharpAstro.Raster`: a CPU RGBA drawing surface and an anti-aliased polygon rasteriser, moved out of DIR.Lib (Codecs #121).**
It holds `RgbaImage`, `RGBAColor32`, `ContentTransform` (with `Rotation90`), `CoverageMask` and `PolygonRasterizer`, taken from SharpAstro/DIR.Lib
commit `2486c72031f8d2f8595109a621f6cd8c713944b8` (branch `perf/coverage-own-pixels`, PR #431, merged since) with the code unchanged,
so every pixel is the same; only the namespace and the doc references to types that stay in DIR.Lib (`Renderer{TSurface}`, `RectInt`) changed.

- **Namespace `SharpAstro.Raster`, no type forwarding** from DIR.Lib: its consumers change their `using`s (SharpAstro/DIR.Lib#432).
- **One reference, `SharpAstro.Vector`**, the one departure from the issue's "zero dependencies": `RGBAColor32` converts implicitly to and from
  `SharpAstro.VectorGraphics.Rgba32`, and C# cannot declare that conversion outside the two types. Vector itself has none.
- **Made public for DIR.Lib:** `RgbaImage.BlendCoverageRow`, the only internal member of the five types, which DIR.Lib's renderer calls.
- **Drawing primitives on `RgbaImage`** (new file `RgbaImage.Drawing.cs`): `DrawLine`, `DrawLineDashed`, `DrawPolyline`, `DrawPolylineDashed`, `DrawEllipse` (thin and thick) and `FillEllipse`, with plain int/float parameters and the arithmetic of DIR.Lib's `RgbaImageRenderer` (same commit), so DIR.Lib can delegate to them and TianWen.Lib can draw with them (tianwen#2826, DIR.Lib#432). `FillEllipse` joined the issue's list because `MetricSampleMap` uses it. Not anti-aliased, as before. `RgbaImageDrawingTests` holds each byte-equal to a transcription of the renderer's code on a plain, a clipped and a quarter-turned image, opaque and translucent.
- **Not here:** fonts, UI, decoders, the facade; drawing a `SharpAstro.Vector` scene is a follow-up. `RasterImage` (decoded) and `RgbaImage` (mutable) stay apart, with no conversion method.
- **Tests moved** into `SharpAstro.Codecs.Tests` with unchanged assertions: `ContentTransformTests`, `CoverageSweepEquivalenceTests`, `PolygonRasterizerTests`,
  `RGBAColor32Tests` (plus a colour-to-`Rgba32`-and-back case), `RgbaImageTests`, `RgbaImageContentTransformTests`. Three cases of the last
  (`ARefusedTransform_LeavesTheRendererUnchanged`, `Renderer_TurnsTheWholeFrame`, `DrawImage_OnAContentMappedSurface_...`) drive DIR.Lib's `RgbaImageRenderer` and stay in DIR.Lib.
- **Name clash:** no consumer in Codecs, DIR.Lib, Fonts.Lib or tianwen uses a type named `Raster` in a way the namespace breaks.

## 3.45

**`SharpAstro.Jpeg2000`: the 9/7 decode of an Internet Archive scan is 2.3-2.7x faster, at OpenJPEG's speed (Codecs #114).** A full
2455x4076 RGB scan decoded in 299 ms and at reduce 1 in 79 ms, against OpenJPEG's 120 and 35; it now takes 112 and 34 ms
(medians of three alternating pairs, one sitting on a Snapdragon X, whole public decode). Output is byte-identical: every cut keeps its
scalar reference and `Jpeg2000InverseWaveletEquivalenceTests` drives both for equal float bits, on rows of every length 0-70 at both origin
parities, on the vertical pass at heights 2-40, on the round/clamp at ties, rails, infinities and NaN, and on whole decodes of every lossy
fixture at reduce 0-2. The inverse wavelet was 81-84% of the decode; tier-1 is 6 ms whatever the size on this scan. What changed:

| | before | after | OpenJPEG |
|---|---|---|---|
| full, reduce 0 | 299.3 ms | 111.9 ms | 120.5 ms |
| full, reduce 1 | 79.2 ms | 34.0 ms | 34.5 ms (target: 1.2x) |
| full, reduce 2 | 26.5 ms | 14.7 ms | 13 ms |
| allocated, full / LOH | 315.9 / 314.5 MB | 315.9 / 314.5 MB | |

- the interleave is folded into the row pass (no clear of the level, no four-band scatter, no per-sample modulo for the mirror);
- the row filter runs on even/odd halves in `Vector<float>` with the row zipped back out;
- the vertical scaling and four lifting steps are one pipelined pass over the rows instead of five sweeps of the plane;
- the round, level shift and clamp are vectorised (ties still to even);
- the DWT planes and the output array are allocated uninitialised (every cell is written first).

Nothing is parallel, so there are no single-thread and parallel figures to keep apart. Memory did not change: the planes are the same size,
and what the 314.5 MB of LOH costs is first-touch page faults, which is what the convert stage now spends its time on. The per-cut A/B, what
was measured on the way, and what was left out (plane pooling, parallel code-block decode) are in `roadmap/jpx.md`.

## 3.44

**`SharpAstro.Jbig2`: a one-symbol dictionary's symbol IDs are zero bits wide, which makes an Internet Archive scan mask decode.**
A text region over a one-symbol dictionary coded its symbol IDs with one bit instead of zero (ceil(log2(1)) = 0, as jbig2dec
and pdfium read it), which desynchronised every later number of the region and surfaced as "more symbol instances than it
declared" (Codecs #115). The scan's 448-byte `/SMask` (IA_addresssettingfo01miss, public domain) is committed with jbig2dec's
raster and compared byte for byte.

Also, a text region that codes more instances than it declares stops at the declared count and returns the region built so
far instead of throwing `InvalidDataException` (jbig2dec agrees at a strip boundary; mid-strip it finishes the strip). That is
covered by synthetic streams, not by the scan mask. A region whose data runs out before the count is decoded from the
0xFF-padded tail, as before, and fails only if that yields an invalid value. The other "more than declared" refusals were
audited against jbig2dec and changed only where it tolerates the same overrun. A run-number patch of 3.44.

**`SharpAstro.Jpeg2000`: the RLCP, RPCL, PCRL and CPRL progression orders; Internet Archive scans decode.** Tier-2 now reads
packets in all five T.800 orders (LRCP, RLCP, RPCL, PCRL, CPRL) as real loop nestings, for the envelope already supported (one
tile, one tile-part, maximal precincts). Internet Archive PDFs store their page scans as RLCP 9/7 JP2 files, which were refused
and drew blank (Codecs #112). OpenJPEG fixtures per order make each nesting matter (lossless exact, 9/7 within the measured
tolerance), and two real scan images from IA_addresssettingfo01miss (public domain) are committed and compared with live
`opj_decompress`. POC, tiles, tile-parts, precincts and SOP/EPH are still refused.

## 3.43

**`SharpAstro.Jpeg`: a CMYK stream's samples as stored.** `JpegDecoder.DecodeCmykTo(data, cmykDestination, scale)`
writes a four-component stream as C, M, Y, K, four bytes a pixel, the way libjpeg's `JCS_CMYK` output gives them: a
YCCK stream (Adobe transform 2) converted back to CMYK, any other stream as stored, and nothing inverted for the Adobe
marker. `DecodeTo` still reads an Adobe CMYK file as Photoshop writes one, inverted, which is right for a standalone
file. A PDF takes the samples literally and inverts only through its `/Decode` array, so a PDF reader needs the
samples themselves: a Ghostscript-written lecture deck stored plain CMYK under the Adobe marker, and the Drawboard PDF
viewer drew its plots as their negatives. A three-component stream is refused rather than handed back as RGBA under
the wrong name. `JpegCmykDecodeTests` ties the two decodes exactly at every scale: `DecodeTo`'s R, G and B are
`Blinn8x8(C, K)`, `Blinn8x8(M, K)` and `Blinn8x8(Y, K)` of these samples.

## 3.42

**`SharpAstro.Jpeg`: decode to one byte a pixel without making the RGBA.** `JpegDecoder.DecodeGrayTo(data,
grayDestination, scale)` writes `width * height` bytes, BT.601 luma `(77 R + 150 G + 29 B + 128) >> 8` of the colour
`DecodeTo` gives. The weights sum to 256, so a single-component stream comes out as exactly its sample, byte for byte
the R of `DecodeTo`. Each row is colour-converted into one row of rented scratch and reduced at once, so a mask or
other grey image no longer costs four times its size in RGBA on the way: the Drawboard PDF viewer decoded a 5100×6600
soft mask to 135 MB of RGBA to keep 34 MB of it. `JpegGrayDecodeTests` holds every sampling layout, restart kind and
scale to the RGBA decode reduced by that formula, and refuses a destination that is too small before writing a byte.

## 3.41

**`SharpAstro.Jpeg2000`: a JPX file holding one Part 1 picture is read; a Part 2 codestream is refused.** The
JP2 reader refused any file whose brand list lacked `jp2 `, so a JPX file (ISO/IEC 15444-2 Annex M) was refused
even when it was only a Part 1 codestream in JPX boxes. The `jpx ` and `jpxb` brands are accepted now, and what
Part 2 adds is refused by name instead: a codestream whose Rsiz sets bit 15 (Part 2 extensions; a raw one used to
decode past their markers with no error), a colour method beyond Part 1's two (as before), and the boxes that
compose a picture from several parts (`ftbl`, `jpch`, `jplh`, `cgrp`, `opct`, `creg`, `comp`). Two JPX sample
fixtures, made from the JP2 ones by `Oracle/jpeg2000/make-jpx-fixtures.py` (brand `jpx `, compatibility `jpx `
and `jpxb`, a reader requirements box), decode exactly as their JP2s, through the facade too; OpenJPEG reads them
as well.

**`SharpAstro.Jxl`: libjxl's lossy (VarDCT) files decode, to libjxl's pixels.** The VarDCT reader used to mirror
only this repo's own encoder (all DCT8, default tables, no filters), so a cjxl or Magick.NET file stopped at its
first custom section. `JxlVarDctDecoder` is a port of jxl-oxide's VarDCT path, cited per routine: local or global MA
trees, custom dequant matrices, custom coefficient orders and HF presets, the HF block context, every DctSelect
transform (DCT2 to DCT256, DCT4x8, Hornuss, AFV) with the low frequencies of a large block taken from the LF image,
LF and HF chroma-from-luma, adaptive LF smoothing, the quant bias, several passes, then the Gabor-like and
edge-preserving filters, and XYB to the file's own colour encoding (sRGB, BT.2020 or P3 primaries; sRGB, PQ,
BT.709, linear or gamma transfer; grey) at its own bit depth, scaled by the intensity target. Against libjxl's own
decode (Magick.NET) of cjxl's 8256x5504 HDR sample pair: the SDR file is within one 16-bit code everywhere
(114.3 dB), the PQ file too except in a channel near black (101.9 dB; PQ is steep there and libjxl converts through
an ICC transform), and both stay as close to their PNG masters as the HEIC encodes (mean error 5.57 and 2.76 10-bit
codes). Magick.NET files from 1x1 to 2100x300 at qualities 10 to 99 (DCT64 at the low end, AFV and Hornuss at the
high) agree to one 16-bit code; 8-bit files agree to one code because libjxl dithers its 8-bit output and this
decoder rounds. An 8256x5504 file takes about 1.6 s on 16 cores and 0.7 GB: the frame lives in one integer plane per
channel that holds a group's coefficients, then its pixels, then the filtered image, then the output samples, and
LF groups and PassGroups decode in parallel. Frame upsampling (libjxl resamples at very low quality), patches,
splines, noise, extra channels, YCbCr and ICC colour are refused by name. `JxlImageDecoder` reports the
codestream's colour encoding for integer images (BT.2020 PQ for the HDR file, not sRGB) and writes 16-bit samples
straight into the raster's bytes, one 272 MB copy fewer for these files. Modular sub-images now read previous-channel
properties, skip empty channels and take NN as N in the first two rows, as jxl-oxide does, and each stream decodes
from its own copy of the entropy state; an LZ77 window grows geometrically instead of by one entry per symbol.
`Jxl_MatchesItsPngMaster` and `JxlOracleTests`' VarDCT cases check all of this. jxl-oxide is MIT OR Apache-2.0 and this
repository takes it under MIT: `THIRD-PARTY-NOTICES.md` carries its notice, the `SharpAstro.Jxl` package ships that
file, every file with ported code says so at its top, and the package description and `CODECS.md` no longer call
the codec clean-room.

**`SharpAstro.Jxl`: a permuted TOC is read (#104).** cjxl writes a large image chunk by chunk (LfGlobal, LfGroup 0
and its PassGroups, LfGroup 1, ...) and codes that order as a Lehmer-coded permutation before the section sizes, which
used to be refused. `JxlToc` now decodes it (8 distributions, ANS final state checked) and gives every section's size
and start in logical order, so the VarDCT reader finds each section wherever the encoder put it. Checked on both cjxl
files of the HDR sample set (byte accounting, the sections tiling the data once, and the chunked layout the permutation
describes); their pair joins CI's cached fetch set, and the cache now restores the previous set so a changed pin list
downloads only what it adds. Their frames still stop at the next VarDCT feature (a global MA tree).

**`SharpAstro.Jxl`: ImageMetadata's `extra_fields` are read (#103).** cjxl sets them for an HDR image (its tone
mapping), so a PQ file used to be refused at the header. Orientation, the intrinsic size, the preview header and the
tone mapping are read; `JxlImageInfo` reports `Orientation` (stored size kept) and `IntensityTarget` (10000 nits on
cjxl's PQ file, 255 by default), and `JxlImageCodec.Decode` returns the image oriented, as libjxl does (all eight
values checked against Magick.NET's AutoOrient of libjxl's decode). A file with a preview frame or an animation is
refused with that reason rather than decoded from the wrong frame. `JxlBitReader.ReadF16` reads an F16 field.
**`SharpAstro.Heif` and `SharpAstro.Tiff`: an ICC profile's `cicp` tag gives the colour when nothing else does.**
A BT.2020 PQ PNG exported from Lightroom Classic carries a "Rec. 2020 PQ" ICC profile whose v4.4 `cicp` tag reads
9/16/0/1. Encoded with libheif's `heif-enc`, the HEIC keeps that profile and gets no `nclx` box and no VUI colour;
converted with ImageMagick, the TIFF keeps it too. Both decoded as BT.709 sRGB, so a PQ image came out flat and dim.
HEIF now takes the colour from `nclx`, then the profile's `cicp` tag (primaries and transfer), then the VUI, then the
sRGB default; the tag's matrix and range describe the profile's RGB, so the Y'CbCr matrix and range still come from
the VUI or the BT.601 full-range default (against the PNG master, BT.601 shifts the HEIC's channel means by 0.12 of a
10-bit code, BT.709 by 2.30 and BT.2020 by 2.74). An integer TIFF page takes primaries, transfer and range from the
tag when it names RGB (matrix 0). `SharpAstro.Codecs.Abstractions.IccCicp.TryRead` reads the tag, beside
`IccProfiles.WithCicp`'s writer. `HdrSampleFormatsTests` checks one photograph as PNG, HEIC, JPEG and TIFF
(aaron-rust/hdr-sample-images, CC0) against its PNG masters; `fetch-hdr-samples.sh` pins the files and CI keeps them
in its cache, so the source repository's Git LFS is read only on a cache miss.

**`SharpAstro.Heif`: the decoded Y'CbCr planes, for a consumer that converts elsewhere.** `HeifDecoder.DecodeYCbCr`
returns a `HeifYCbCrImage`: an item's Y', Cb and Cr planes (a grid's tiles composed, each picture cropped to its declared
size) and how `Decode` would convert them (`Kr`, `Kb`, identity, range, the R'G'B' `ColorEncoding`).
`CodeToLinearTable` is the per-code table `ToLinearRgbaFloat` looks up (refused for HLG, whose OOTF mixes the
channels), and `ToRgb` converts the planes on the CPU, equal to `Decode` sample for sample. An item with `clap`,
`irot` or `imir` is refused, since those apply to R'G'B'. It is what lets a viewer do the colour stage in a shader
(SdlVulkan.Renderer 7.107's `VkTexture.CreateDeferredFromYCbCr`): on a Canon R7 file the processor's part of the
1620x1080 preview goes from 157 to 145 ms and 45 to 15 MiB, and the full 6960x4640 image from 862 to 307 MiB.
`Decode` and `DecodeYCbCr` share one decode; a grid with no tile inside its output, or a tile item the file lacks,
is now `InvalidDataException` rather than a null dereference.

**`SharpAstro.Webp`: the lossless encoder allocates 30 times less (#93, #94, Codecs#92).** Costing every candidate
built heap trees, token lists, canonical codes and per-tile codes that only writing needs, or nothing read: a 256x256
encode at effort 9 went from 4.5 GiB to 152 MiB, 31x7 from 157 to 8.5 MiB. Output is byte-identical (300 encodes over
five kinds of image, six sizes and every effort). Shipped in the 3.40 run numbers after #93 and #94; noted here as the
first release line that carries them.

**`SharpAstro.Webp`: the lossless encoder allocates a further 62% less in the four encoder test classes (Codecs#100).**
Output is byte-identical (`webp-encoder-golden.tsv` untouched). Serial totals, one sitting, master against this
branch: the four classes (`TransformRoundTrip`, `Effort`, `PathologicalInput`, `TransformSize`; 508 tests)
19.85 GiB to 7.51 GiB, the full serial suite 60.34 GiB to 48.48 GiB. The changes: prefix codes are priced without being
built, the clusterer reuses its pair list and tile lists are presized, `Prepare` recycles dropped candidates' pixel
copies, `ChooseCrossColor`'s search takes a struct cost instead of a `Func<int,double>` and closures per tile, and
`ChooseStream`/`BuildStream`/`CheapBits`/`Write` share a pooled colour cache, one distance mapper per width and a
rented copy buffer (returned when the winning stream has no copies). Not changed, judged real work: a winning
stream's own copy buffer (Write needs it) and each candidate's transformed pixel image, which the input images
themselves require. A per-site trace of the remaining 7.51 GiB was not taken. Writing the winning stream
evaluates it a second time to get its codes (a little more CPU for far less allocation), and the test-hook
`BuildStream` path still allocates its own copy buffer. Per-site figures (one thread, `GC.GetAllocatedBytesForCurrentThread`,
nine 384x256 encodes at efforts 3, 6 and 9, warm second encode, MiB, 925.2 before the flight): unkept prefix codes
-35.2, clusterer -39.7, `Prepare` -27.0, `Search` struct cost -35.1, per-call buffers in `ChooseStream` about 0 on this
workload (+1.0), total 789.2. These are a small steady-state corpus, not the test classes' load, so they understate the
test-class cut above. The figures come from a one-thread `GC.GetAllocatedBytesForCurrentThread` probe (not committed), not
from a `dotnet-trace` gc-verbose run as the flight's brief asked; a trace over the test classes would give the per-site
numbers the issue wanted. The `ChooseStream`/`BuildStream`/`CheapBits` buffer saving is therefore unproven per site (it
measures +1.0 MiB on this corpus) and is not separable from the four-class totals.

## 3.40

**`SharpAstro.Svg` rung 6: blend modes and filters.** `mix-blend-mode`, `isolation` and `filter` are read into the scene:
a group can say how it is mixed with what is below it, and can carry a filter as plain steps. Nothing is filtered here
(there is still no rasteriser in this repository); Fonts.Lib 2.0 draws both, and that is where filters are held against
a browser.

- **`SharpAstro.Vector`**: `VectorGroup.Blend` (a `VectorBlendMode`: normal and the fifteen modes of the W3C Compositing
  and Blending specification) and `VectorGroup.Filter` (a `VectorFilter`: an area, a transform, and steps). The steps
  are `FilterBlur`, `FilterOffset`, `FilterFlood`, `FilterComposite`, `FilterMerge`, `FilterColorMatrix`, `FilterBlend`
  and `FilterComponentTransfer`; each has its own area, says whether it works in linear light, and names what it
  works on (`VectorFilterInput`: the layer, the layer's alpha, or an earlier step by index). A group is now: children
  drawn, then the filter, then the clip, then the mask, then opacity, then the blend. **A renderer written for 3.39
  that ignores what it does not know will draw a blended or filtered group plainly.**
- **`mix-blend-mode`** on any element, and **`isolation: isolate`**. A blended element mixes with what is below it in
  the layer it is in; a group (opacity, a clip, a mask, a filter, isolation) is what keeps that inside. Isolation only
  makes a group where something directly inside it blends, so drawings that do not blend read as they did.
- **`filter`** as a reference to one `filter` element, with `filterUnits` and `primitiveUnits` (both kinds), the area
  (a tenth past the box all round unless it says otherwise), and the steps `feGaussianBlur`, `feOffset`, `feFlood`,
  `feComposite` (all operators, `arithmetic` included), `feMerge`, `feColorMatrix` (all four types, resolved to the
  twenty numbers), `feBlend`, `feComponentTransfer` (all five function types) and `feDropShadow` (written out as the
  five steps of its definition). `in`, `in2` and `result` are resolved to indices; `SourceGraphic` and `SourceAlpha`
  are read; `color-interpolation-filters`, `flood-color` and `flood-opacity` are read as properties.
- **Not read, reported, and the element drawn unfiltered**: `feMorphology`, `feConvolveMatrix`, `feTurbulence`,
  `feDisplacementMap`, the two lighting steps, `feImage`, `feTile`; `BackgroundImage`, `BackgroundAlpha`, `FillPaint`
  and `StrokePaint`; an `edgeMode` other than `none`; `href` from one filter to another; CSS's own filter functions
  (`blur()`, `drop-shadow()`) and a list of filters; `plus-lighter`; a filter in the units of a text's bounding box.
- **A filter that gives nothing draws nothing**, as in a browser: no steps, an area with no width or height, or
  bounding-box units on an element whose box has no width or no height (a straight line).
- **`VectorSceneFile` is version 4** and reads versions 1 to 3. A group with no filter and no blend mode is written as
  version 3 wrote it. A step that refers to itself or a later step is refused.
- **`Rgba32` has `Black`, `Transparent`, `WithMultipliedAlpha` and `Lerp`.** They come from Fonts.Lib, which gave up
  its own colour type of the same shape in 2.0 and uses this one.
- **Limits**: a filter's steps are charged like elements, once for every element that is filtered.
- **Tests**: `SvgEffectsTests` (58 cases) for what the scene holds; two browser documents for blend modes
  (`blend-modes`, all sixteen over a gradient, and `blend-layers`, what a mode mixes with and when), drawn by the test
  rasteriser: measured means 0.21 and 0.26 of 255 against Edge. The test rasteriser does not filter and refuses a
  filtered group.
- **Mutation-checked, in CI:** 46 deliberate bugs in the reader's filter and blend code, the scene file and the colour
  (`tests/mutation/lists/svg-effects.py`), one at a time. 45 were caught at once. One was not, for want of a test, now
  written: a scene file whose transfer table has no values was read. The same run was the first time the blend and
  filter documents met Chrome on Linux, here and through Fonts.Lib's tests: they pass there as they are.
- The runner's Fonts.Lib test filter now takes in `SceneEffects` and `SceneRasterizer` as well as `SceneText`, since
  a reader bug in a filter only shows once the filter is drawn.

## 3.39

**`SharpAstro.Svg` rung 5: text.** `text`, `tspan` and `textPath` are read into the scene as what they say: which
characters, in which font, where. Nothing is laid out and no font is known here; Fonts.Lib 1.21 lays it out and draws it
with the caller's fonts, and that is where it is held against a browser.

- **`SharpAstro.Vector`**: new node `VectorText` (spans in reading order, a transform, an optional `TextLength`). A
  `VectorTextSpan` is a string with a `VectorFont` (family names in order, size, weight, slant, stretch), a fill and a
  stroke, `Anchor`, `Baseline`, `BaselineShift`, `ScriptRise`, letter and word spacing, the sets of lines it is under
  (`VectorTextLine`), what the source says about single characters (`VectorTextPosition`: an absolute x or y, shifts, a
  turn) and the path it is set along (`VectorTextPath`). **A renderer written for 3.38 must learn this node**; one that
  refuses what it does not know will refuse a drawing with text in it.
- **White space** is handled by the reader, since it needs no font and decides which characters there are: a tab and a line
  end are a space, runs collapse across elements, the text's ends are trimmed; `xml:space="preserve"` and CSS
  `white-space` keep everything.
- **Fonts**: `font-family` (a list, quotes and generic names as written), `font-size` (lengths, percentages, the keywords),
  `font-weight` (numbers, `bold`, `bolder`, `lighter`), `font-style`, `font-stretch`, and the `font` shorthand.
- **Placing**: `x`, `y`, `dx`, `dy` and `rotate` as lists, one value a character, counted over the characters that are left
  after white space and `display: none`; `text-anchor`; `letter-spacing` and `word-spacing`; `textLength` and
  `lengthAdjust` on a `text`.
- **Baselines**: `dominant-baseline` (eight of them), `alignment-baseline`, `baseline-shift` as a length or a percentage of
  the font size, and `sub` / `super` carried as the size they are for.
- **`text-decoration`**: underline, overline and line-through, as sets of lines in the paints of the element that asked for
  them, shared by every span under them.
- **Paints** on text as on shapes, `paint-order` included. A gradient in bounding-box units is left in the unit square and
  marked (`FillInBox` / `StrokeInBox`), to be placed by whoever knows the box of the laid-out text.
- **`textPath`**: along a `path` or a basic shape (with its transform) or the `textPath`'s own `path` data, with
  `startOffset` as a length or a share of the path, and `side`.
- **`VectorSceneFile` version 3** holds text. Versions 1 and 2 are still read.
- **New limit:** `SvgReadOptions.MaxTextCharacters` (2^24), counted for every instance a `use` makes.
- **Changed:** `text` no longer appears in `SvgDocument.Issues` as an unsupported element. What text can ask for and this
  reader does not give does: vertical and right-to-left text, `font-variant`, `inline-size`, `tref`, a `textLength` on a
  `tspan`, a colour or style of its own for a decoration, a pattern in bounding-box units on text, a clip or a mask in the
  units of a text's box.
- **Changed:** white space between tags is no longer dropped by the XML reader. It is kept only inside `text`, so nothing
  else reads differently.
- **Tests.** `SvgTextTests` holds what the scene says for a document, 60 cases. There is no font in this repository, so
  there are no pixels of text here: the same reader is held against a headless browser in Fonts.Lib
  (`SceneTextBrowserTests`), which is where its white-space rules, position lists and baselines were checked, and where
  four of them were first wrong (the paint and place of a decoration, `dominant-baseline: auto` inside another baseline, a
  `y` for a character on a path, an `x` on a `textPath`).
- **Mutation-checked, in CI:** 40 deliberate bugs in the reader's text code and the scene file, one at a time
  (`tests/mutation/lists/svg-text.py`). 36 were caught at once. Four were not, each for want of a test, now written: a
  position's index counted in characters where it is a UTF-16 offset, `letter-spacing` in ems of 16 where it is ems of
  the element's font size, a scene file whose character positions are out of order, and a scene file that gives every
  span the first text path. One more was found to change nothing (a second check of a flag its caller reads) and was
  replaced. Not run: the text budget switched off, whose test then reads what it was built to refuse (it shut the CI
  runner down for want of memory).
- **Mutation checks are a workflow now** (`.github/workflows/mutation.yml`, `tests/mutation/`): started from the Actions
  tab or by the label `mutation` on a pull request, six shards, never part of CI/CD. Fonts.Lib has its own list and uses
  this repository's runner.

## 3.38

**`SharpAstro.Svg` rung 4: entities, CSS custom properties, and what a font needs to draw the glyphs of an OpenType `SVG `
table.** Nothing about fonts is in the reader: a glyph is asked for through three general options, and Fonts.Lib 1.20 is
what asks.

- **Entities a document declares are expanded** (the internal subset of its DOCTYPE), where 3.37 refused any document that
  used one. Some Adobe Illustrator exports write their namespace and every style as an entity. What entities expand to is
  bounded in total by the new `SvgReadOptions.MaxEntityCharacters` (2^22): ten nested entities of ten ask for 10^10
  characters from 400 bytes and are refused at once.
- **Nothing outside the document is loaded, as before.** An entity kept in another file (`SYSTEM`, `PUBLIC`) is never read:
  it stands for nothing, and the document's issues now say so ("an entity kept in another file"), whether it is used or not.
- **CSS custom properties and `var()`**, for every document: declared in a style sheet or a `style` attribute, inherited,
  used in any property the reader reads (presentation attributes too), with fallbacks that may hold commas and another
  `var()`. A property that leads back to itself is not declared; a `var()` with no value and no fallback leaves the inherited
  value, not the declaration it beat (and is listed as an issue). What `var()` puts into values is bounded by `MaxCharacters`.
- **`SvgReadOptions.CustomProperties`**: custom properties the surroundings define, as an ancestor of the root would.
- **`SvgReadOptions.CurrentColor`**: what `currentColor` is where the document sets no `color`. Black when not given, as
  before.
- **`SvgReadOptions.ElementId`**: draw only the element with this id, as a `use` of it standing alone in the root (its own
  transform and properties, the root's, and nothing from the groups it stands in). This is the OpenType specification's
  definition of a glyph's picture in a document that holds several. The root asked for by its id is the whole document.
- **`SvgReader.Read(ReadOnlyMemory<byte>)`** reads a part of a larger array without copying it.
- **Changed:** a gradient stop's `currentColor` is the `color` it inherits where it stands in the document (its own, its
  gradient's, an ancestor's, the caller's). Before, it was the stop's own `color` or black.
- **Changed:** the geometry properties SVG 2 lets CSS set (`width`, `height`, `x`, `y`, `cx`, `cy`, `r`, `rx`, `ry`) are
  still read as attributes only, but written in a `style` attribute or a sheet they are now listed in `SvgDocument.Issues`
  as unsupported. They were passed over silently.
- **Tests.** A `custom-properties` document joins the browser oracle (38 documents): eighteen cases of `var()`, all as the
  browser draws them on the first run. One element by id is held equal, node for node, to the scene of the document the
  OpenType specification writes out for it. The glyphs themselves are tested in Fonts.Lib, against Firefox and against
  Chrome.
- **Mutation-checked:** 19 deliberate bugs in the reader, one at a time. 17 were caught at once. Two were not, for want of a
  test, and each has one now: a name that only ends in `var(`, and a `symbol` asked for by its id. Not run, deliberately: the
  entity and the `var()` budgets removed, whose tests would then ask for 10^10 and 2^40 characters.

## 3.37

**`SharpAstro.Svg` rung 3: clips, masks, markers, `paint-order`, images and patterns.** The scene model gains what they need,
`VectorSceneFile` moves to version 2 (and still reads version 1), and everything new was held against a headless browser.

- **`SharpAstro.Vector`**: `VectorGroup` gains `Clip` (a `VectorClip`: a union of outlines, each of which may have a clip of its
  own, optionally intersected with another) and `Mask` (a `VectorMask`: a little scene whose luminance or alpha scales the
  layer). New node `VectorImage` (the picture's file bytes or its address, a box, and how it is fitted: `ImageFit` and an
  alignment). New paint `PatternPaint` (a tile's content, the tile, a transform). **A renderer written for 3.36 must learn
  these**: it will meet a node that is not a shape or a group, and a paint that is not a colour or a gradient.
- **`clipPath`**, with `clipPathUnits`, `clip-rule`, a `transform`, several children, `use` of a shape, a `clip-path` on a child
  and on the `clipPath` itself. **The clip of a nested `svg`, a `symbol` and a marker** is now in the scene (it was reported as
  unsupported), and only where content can really reach outside, so an icon sprite reads to the same flat scene as before.
- **`mask`**, with `maskUnits`, `maskContentUnits`, its area, and `mask-type` (luminance or alpha).
- **Markers**: `marker-start`, `marker-mid`, `marker-end` and the `marker` shorthand in style sheets; `orient` (an angle, `auto`,
  `auto-start-reverse`), `markerUnits`, `refX` / `refY`, `viewBox`, `overflow`. A marker is resolved to its content, placed; a
  path command is one vertex however many curves an arc became.
- **`paint-order`**: resolved into the order of the scene's nodes.
- **`image`**: a `data:` URI's bytes are carried as the file they are (base64 or percent-encoded, decoded once an element); a
  picture in another file is named and **never fetched**. Not decoded here: the caller has the codecs.
- **`pattern`**, with both units for the tile and the content, `patternTransform`, `viewBox`, inheritance through `href`, on fills
  and strokes.
- **Limits follow the new ways to repeat.** Markers, masks and clips are counted for every instance; a pattern in user units is
  worked out once and **charged for every use**, since patterns painted with patterns double at every level for whoever draws
  the scene (forty levels in under 8 KB ask for 2^40 tiles, and are refused at once).
- **Changed:** `clip-path`, `mask`, markers, `paint-order`, `pattern` and `image` no longer appear in `SvgDocument.Issues` as
  unsupported, and neither does "clipping to a nested viewport". A `clip-path` or `mask` that is not a reference to an element
  of this document still does. The `marker` shorthand written as an attribute is ignored, as a browser ignores it.
- **`VectorSceneFile`** version 2 holds all of the above. Version 1 files are still read. The reader's checks on untrusted bytes
  cover the new counts (a clip's outlines, an image's bytes).
- **Tests.** The test rasteriser was rewritten as a function from a point to a colour (`SvgPlainRasteriser`) and now draws
  strokes, clips, masks, patterns and images, so the browser oracle holds strokes for the first time. Nine new documents, 37 in
  all. Twelve behaviours the specification leaves open or states in a way that reads two ways were settled by the browser and are
  listed in `roadmap/svg.md` ("What rung 3 settled"). Seven first readings were wrong and were changed to what the browser does:
  the `marker` shorthand as an attribute, a circular `clip-path` or `mask`, a pattern painted with itself, a `mask` on a `mask`,
  `opacity` on a `marker`, and the coordinates of a `clip-path` on a `use` and on a nested `svg`.
- **Mutation-checked:** 37 deliberate bugs, one at a time. 36 were caught at once; the one that was not (a clipped shape's
  bounding box taken from its markers too) had no test, has one now, and fails it.
- **Not in this release:** the rasteriser in Fonts.Lib and `VectorIcon` in DIR.Lib do not draw the new things yet (rung 3f).
  Until they do, Fonts.Lib 1.18 draws a clipped or masked group without its clip or mask, and refuses a scene that holds a
  pattern or an image (`NotSupportedException`, by design: it says what it does not know). Their pins are `3.36.*`, so
  nothing changes for them until they move.

## 3.36

**`SharpAstro.Svg` rung 2: `use`, `symbol`, nested `svg`, gradients and style sheets.** The scene model gains gradient paints,
and everything new was held against a headless browser.

- **`SharpAstro.Vector`** gains `LinearGradientPaint` and `RadialGradientPaint` (two circles, the same model as an OpenType COLR
  radial gradient), `GradientStop`, `GradientExtend`, and `VectorPath.TryGetBounds` (the bounds of the curves, not of their control
  points). A gradient carries its own transform from gradient space to the shape's coordinates.
- **`use`, `symbol` and nested `svg`.** A `use` is expanded where it stands, with `href` or `xlink:href`; what it draws inherits
  from the `use`. `symbol` and nested `svg` are viewports with their own `viewBox` mapping and their own size for percentages.
  Every instance of one `path` shares one `VectorPath`. A `use` that leads back to itself draws nothing and is reported.
- **Gradients.** `linearGradient` and `radialGradient` with bounding-box or user-space units, `gradientTransform`, `spreadMethod`,
  focal point and focal radius, `stop-color` / `stop-opacity`, and inheritance through `href`. The cases that are not a gradient
  come out as what they are: one stop or a zero-length vector is a solid colour, no stops is nothing, and a gradient that cannot be
  applied to a shape (a box with no height, a transform with no inverse) gives way to its fallback colour.
- **Style sheets.** `<style>` is read: type, `*`, class, id and attribute selectors, four structural pseudo-classes, all four
  combinators, specificity, source order and `!important`, in the right order against presentation attributes and the `style`
  attribute. `@media` with plain media types is decided; other selectors and at-rules that could change the picture are reported.
- **Limits follow `use`.** `MaxElements`, `MaxDepth` and `MaxPathVerbs` now count every instance a `use` makes, so a 3 KB document
  of nested `use` elements asking for 2^40 rectangles is refused; `MaxSelectorTests` (new, 2^27) bounds what applying a sheet costs.
- **Breaking against 3.35: the namespace of the `SharpAstro.Vector` package is now `SharpAstro.VectorGraphics`** (the package id is
  unchanged). A namespace called `SharpAstro.Vector` hides `System.Numerics.Vector` from every consumer whose own namespace
  starts with `SharpAstro.`: `Vector.IsHardwareAccelerated` stops compiling the moment the package is referenced, which is what
  happened to Fonts.Lib's SIMD code. Change `using SharpAstro.Vector;` to `using SharpAstro.VectorGraphics;`. 3.35 was the only
  release with the old name.
- **Changed from 3.35:** `<style>`, `use`, nested `svg` and gradient references are no longer reported as unsupported. A paint
  reference to a missing element is now `Invalid` (it was `Unsupported`); the clip of a nested viewport is reported when content
  reaches outside it.
- **`VectorSceneFile`: a scene as binary, for loading without reading SVG.** `Write` / `Read` in `SharpAstro.Vector`. Measured, it
  loads 15 to 50 times faster than the SVG is read (an icon in 0.3 us against 4 to 5, a 2 MB drawing in about 1 ms against 41 to 45)
  and allocates a third to a tenth as much. **It is not reliably smaller**: 0.6 times the SVG's size for a sprite of repeated
  symbols, 1.4 to 1.6 times for an icon or a large drawing. The bytes are checked: counts against the input left, verbs, tags,
  nesting; a truncated or damaged file is an `InvalidDataException`.
- **Reading allocates less than half of what it did.** Measured with the new `SvgReadBenchmarks`, before and after in one sitting:
  an icon 23.9 KB -> 9.8 KB, a 200-symbol sprite 1.82 MB -> 1.00 MB, a 2 MB drawing of 5,000 paths 26.7 MB -> 11.1 MB. Times
  moved less than the benchmark's own error (4 to 5 us, about 1 ms, 41 to 52 ms). `PathBuilder` gains `Clear()`.
- **The clip of a nested viewport is reported only for strokes that really reach it**: a stroke's reach is worked out from the
  corners its path has, where it was half the width times the miter limit everywhere, which flagged every round outline icon.
- **Checked against a browser.** Twelve more documents are compared with headless Chrome or Edge (28 in all): mean difference
  0.00 to 0.80 of 255. Three things were learnt from it and are now what the reader does: a focal point outside the circle is
  kept, not clamped; a gradient transform with no inverse falls back; and of two groups that use each other, each is drawn once
  with the other inside it. ImageMagick's renderer gets ten of these documents wrong, so they are not compared with it.
  Thirty-two deliberate bugs were tried: thirty were caught at once, and the two that were not led to a fix and a test.

## 3.35

**New packages: `SharpAstro.Vector`, a format-neutral vector scene, and `SharpAstro.Svg`, which reads SVG into one.** Neither
draws: there is no rasteriser and no font code here, and SVG is **not** part of the `SharpAstro.Codecs` pixel facade. The caller
renders the scene with what it has. The reasoning, the rungs and the validation are in [`roadmap/svg.md`](roadmap/svg.md).

- **`SharpAstro.Vector`** (no dependencies): `VectorScene`, `VectorShape` (a `VectorPath` with a transform, `VectorFill`,
  `VectorStroke`), `VectorGroup` (children composited as one layer at an opacity), `PathBuilder` / `IPathSink` (absolute move,
  line, quad, cubic, close) and `Rgba32`.
- **`SharpAstro.Svg`**, rung 1, written from the W3C SVG 1.1 and SVG 2 specifications: `SvgReader.Read` / `Parse` return an
  `SvgDocument` with the scene in pixels (the `viewBox` and `preserveAspectRatio` already applied). Read: `g`, `a`, `path` (every
  command; arcs become cubics), `rect`, `circle`, `ellipse`, `line`, `polyline`, `polygon`; `transform`; solid `fill` / `stroke`
  (hex, `rgb()`, `hsl()`, named colours, `currentColor`), `fill-rule`, the opacities and every stroke property; `display`,
  `visibility`; presentation attributes and the `style` attribute with CSS inheritance; all the length units; SVGZ.
- **What is not read is reported, not guessed.** Gradients and patterns, `use`, `image`, `text`, `clip-path`, `mask`, `filter`,
  markers, `<style>` sheets and the rest are left out of the scene and listed in `SvgDocument.Issues` with a count
  (`SvgReadOptions.ThrowOnUnsupported` makes the first one an exception). An empty list means the scene is the whole document.
- **Input is bounded.** DTDs are ignored and no entity is expanded or fetched (a document that uses an entity it declares is
  refused); `SvgReadOptions` limits the characters of XML after gzip, the elements, the nesting depth and the path segments.
- **Checked against renderers that are not ours.** Sixteen documents are also compared with a headless Chrome or Edge, in one
  launch (skipped where there is no browser). Twelve documents are drawn by ImageMagick's SVG renderer and by a plain
  test-only rasteriser over our scene: mean difference 0.08 to 0.44 of 255, no pixel further than 72 off (fills only). Seventeen
  deliberate bugs, one at a time, are all caught by the suite.

**Fixed: `SharpAstro.Tga` no longer reads the TGA 2.0 footer as pixel data** (Codecs #72). `TgaReader.Decode` left the footer
(26 bytes ending in `TRUEVISION-XFILE.\0`) in the pixel span when it checked the data's size, so a raw image up to 26 bytes
short was decoded with footer bytes as its last pixels instead of being refused as truncated. The footer is now trimmed
before the size check, for RLE as well as raw. `ImageCodecs.CanDecode`'s summary now says that TGA is recognised by its
footer, so it needs the whole stream.

## 3.34

**New package: `SharpAstro.GainMap`, the format-independent gain-map core; HEIC gain maps decode as HDR through the facade** (Codecs #70).

- **`SharpAstro.GainMap`** holds what `SharpAstro.Jpeg.GainMap` used to keep to itself: `GainMapMetadata`, the reconstruction maths
  and the sRGB/Rec.709 transfer functions, so the HEIF carrier can use them without depending on JPEG. It adds per-channel
  parameters (`GainMapChannel`; the scalar form is the one-channel case), a reconstruction over a base given as linear floats
  with the map as codes of any bit depth (a 10-bit HEIF base works), and `Iso21496Metadata.Parse`, a clean-room reader for the
  ISO/TS 21496-1 binary metadata (the writer is test-only). `SharpAstro.Jpeg.GainMap` references it and forwards
  `GainMapMetadata` by full name: its public API and outputs are unchanged (byte-identical `ReconstructHdr`).
- **`SharpAstro.Heif` reads gain maps in both carriers.** `HeifFile.GainMapOf` finds an ISO/TS 21496-1 gain map in a `tmap`
  derived-image item (the base is the primary or the `tmap` is) or Apple's auxiliary image (`auxl` + `auxC`
  `urn:com:apple:photo:2020:aux:hdrgainmap`, headroom from the Exif `MakerNote` or XMP, best-effort and from Apple's public article;
  a file with both gives the `tmap`). `HeifGainMap.Decode` reconstructs to linear HDR floats at any display headroom.
- **Through the facade, as for a gain-map JPEG.** For a HEIC whose primary has a gain map `HeifImageDecoder.TryDecodeRgbaFloat` and
  `ImageCodecs.TryDecode(...).ToFloats()` return the reconstruction at the authored headroom (linear, display-referred,
  `1.0` = SDR white = 203 cd/m² as for PQ, the base's primaries; RGBA, alpha 1); `TryDecode` returns a `HeifGainMapDecodedImage`
  (4 Float32 channels) whose `Source` reconstructs at other headrooms and decodes the base. `TryDecodeIntoRgba8` and `ToRgba8`
  still return the SDR base, and a plain HEIF is unchanged. A gain map that cannot be used (malformed or unsupported, the
  backward direction, a base over `HeifLimits.MaxGainMapBasePixels`, damaged HEVC data) leaves the plain base, never an error.
  When the `tmap` is the primary the 8-bit tiers show its base with the `tmap`'s own `clap`/`irot`/`imir`, which they used to refuse.
- **Real files.** `fetch-heif-external.sh` fetches the open-licence iPhone 13 Pro (Apple aux) and Samsung (`tmap`) HEICs and
  `HeifGainMapRealFileTests` runs them (skipping visibly when absent): the gain map is found, the base is within the libheif
  tolerance, the reconstruction is finite and above SDR white, and headroom 1 is the linearised base.

## 3.33

**New package: `SharpAstro.Heif` reads HEIF/HEIC stills, with a clean-room HEVC intra decoder** (Codecs #66). It is
registered with the `SharpAstro.Codecs` facade. Written from ISO/IEC 14496-12, 23008-12, 14496-15 and ITU-T H.265, with
libheif, libde265, ffmpeg, x265 and HM used only as programs (oracles and fixture encoders), never as sources. The plan, the
measured envelope and every mutation check are in [`roadmap/heif.md`](roadmap/heif.md).

- **Container** (`HeifReader.Read`, `HeifFile.Describe`): items, `iloc` (`idat` included), `iref`, properties (`ispe`,
  `colr` nclx/ICC, `pixi`, `irot`, `imir`, `clap`, `hvcC`), grid items, thumbnails (`thmb`) and Exif/XMP. Declared sizes
  are charged against `HeifLimits` before anything is allocated.
- **HEVC intra decode**, bit-exact against ffmpeg:
  - Formats: IDR, CRA, BLA and intra trailing pictures; 4:2:0, 4:2:2, 4:4:4 and monochrome; 8, 10 and 12 bits.
  - Coding tools: CTB 16-64, transforms to 32x32, scaling lists, `cu_qp_delta`, sign data hiding, transform skip, PCM,
    lossless coding units.
  - Picture structure: several slices and dependent slice segments, tiles, wavefronts (WPP).
  - Loop filters: deblocking and SAO.
- **Composition and colour** (`HeifDecoder.Decode`):
  - Grids are composed with their tiles decoded in parallel (`maxDegreeOfParallelism`), and `clap`/`irot`/`imir` are
    applied in file order.
  - YCbCr becomes R'G'B' by H.273, exactly as libheif does for full-range 4:2:2 (the Canon format) and within 2 codes
    elsewhere.
  - `HeifRgbImage.ToLinearRgbaFloat` gives PQ/HLG as linear light, 1.0 = 203 cd/m², the scale PNG's float tier uses. The
    curves now live in `SharpAstro.Codecs.Abstractions` (`HdrTransfer`, formerly `PngHdr`) for both.
- **Facade** (`HeifImageDecoder`): UInt16 R'G'B' with the file's primaries and transfer; RGBA floats through
  `TryDecodeRgbaFloat`; `TryDecodeIntoRgba8` is false for PQ/HLG, as for PNG.
- **Speed**: a Canon R7 6960x4640 grid decodes in about 0.27 s (arm64, 12 cores); a single picture's decode is about twice
  the first cut's speed. Every shortcut keeps its reference form beside it and a test holds the two equal.
- **Validated by**:
  - 25 Canon pictures (fetched, not committed).
  - 33 committed x265 fixtures, each kept only when ffmpeg and libde265 agree (one named exception, where libde265 is
    shown wrong).
  - 34 of 45 JCT-VC conformance streams (fetched by `fetch-hevc-conformance.sh`), first and later random-access pictures.
  - libheif through Magick.NET for the colour conversion.
- **Refused by name, never decoded wrong**: inter (P/B) slices, the HEVC range-extension tools, extended precision and
  16-bit, unequal luma and chroma bit depths, and loop filters kept off tile boundaries. Backlog: Codecs #68.

## 3.32

**`SharpAstro.Webp` gains a lossless (VP8L) encoder** (Codecs #57), measured against `cwebp -lossless`. (3.31 is the GIF
reader's number; this release takes 3.32 so the two do not collide.) The encoder is spec-derived from RFC 9649 alone, with
`cwebp` / `dwebp` 1.6.0 as black-box oracles and no libwebp source read.

- **API:** `WebpEncoder.EncodeLossless` (RGBA8), `EncodeLosslessRgb`, `EncodeLosslessGray`, with an optional stride and
  `WebpEncodeOptions` (`Effort` 0-9, default 6; ICC / EXIF / XMP). The output always decodes to exactly the input pixels, colour
  under transparent pixels included. Dimensions over 16384 or 2^26 pixels are refused before anything is allocated.
- **Three rungs, each chosen per image by exact cost:** literal-only prefix codes (Effort 0); LZ77 backward references with the 2D
  distance codes and a colour cache; the four transforms (subtract green, predictor, cross colour, colour indexing) with meta prefix
  codes, the untransformed image always a candidate from Effort 3.
- **Bounded on hostile input:** chain depth (2-512) and nice length (16-4096) are fixed per effort, and the plan charges its working
  bytes up front against a 1 GiB ceiling (shrinking the window, then dropping backward references). Pinned by
  `WebpLosslessEncoderPathologicalInputTests`: over-size refusal allocates under 64 KiB, and all-distinct, one-colour and
  short-period 1024x1024 images round-trip at efforts 0, 6 and 9 within a timeout and an allocated-bytes-per-pixel bound (the
  all-distinct image, the worst, allocates 14.6 / 859 / 1,375 bytes a pixel over a whole encode at effort 0 / 6 / 9; the bound
  counts cumulative allocation, which is above what is live).
- **Measured in one sitting** (`--webp-encode-report`: every output decoded exactly by our decoder and by `dwebp`; and
  `WebpEncodeBenchmarks`, BenchmarkDotNet). Size in bytes, ratio to `cwebp` at its default in brackets:

  | 1080p image | e0 | e3 | e6 | e9 | cwebp | cwebp -z 9 |
  |---|---:|---:|---:|---:|---:|---:|
  | photo (generated) | 5,764,676 (2.34) | 3,419,704 (1.39) | 2,493,350 (1.01) | 2,442,902 (0.99) | 2,458,700 | 2,420,600 |
  | screenshot (generated) | 1,840,078 (5.23) | 331,212 (0.94) | 295,052 (0.84) | 280,090 (0.80) | 352,006 | 327,912 |
  | lossless-1080p | 1,664,148 (12.69) | 146,992 (1.12) | 147,888 (1.13) | 132,306 (1.01) | 131,186 | 131,752 |
  | lossy-opaque-1080p | 2,054,058 (7.50) | 304,750 (1.11) | 285,248 (1.04) | 282,188 (1.03) | 274,018 | 273,488 |
  | lossy-alpha-1080p | 2,054,058 (7.49) | 316,544 (1.15) | 295,830 (1.08) | 283,060 (1.03) | 274,182 | 273,062 |

  The fifteen corpus images (16x16 to 1080p) are all in `CODECS.md`, at efforts 0, 3, 6 and 9; at effort 6 the small ones are 0.33-1.08 of `cwebp`'s default (`lossless-palette-16`
  0.77 and `lossless-exact-alpha` 0.33, the 17x17 `lossless-near60` 1.08). Encode time, 1080p (BenchmarkDotNet steady state / the report's cold
  single run / `cwebp` default / `cwebp -z 9`):

  | 1080p image | e0 | e3 | e6 | e9 | cwebp | cwebp -z 9 |
  |---|---:|---:|---:|---:|---:|---:|
  | photo | 35.5 ms / 82 ms | 1.19 s / 5.4 s | 6.53 s / 13.8 s | 24.8 s / 55.3 s | 1.1 s | 77.3 s |
  | screenshot | 28.5 ms / 43 ms | 0.82 s / 1.4 s | 4.82 s / 10.7 s | 30.6 s / 41.1 s | 0.61 s | 12.5 s |
  | lossless-1080p | 44.5 ms / 51 ms | 0.92 s / 1.3 s | 6.37 s / 8.5 s | 13.4 s / 22.7 s | 0.75 s | 4.2 s |

  Effort 6 is 1.0-1.1x `cwebp`'s default size on photographic content (1.13 on `lossless-1080p`, where size is not monotone in effort) and smaller on screenshots and palette images, at 6-13x
  its time. Effort 9 is within 1% of `cwebp -z 9` on the photo. Size is not monotone in effort (the photo is 1.39 at effort 3,
  1.29 at 4, 1.02 at 5). BenchmarkDotNet's `Error` at effort 6+ is wider than the gap between neighbouring efforts, so read those
  rows to a factor of about 1.5; the report's first images pay JIT.
- **Allocation, 1080p (BenchmarkDotNet, cumulative):** effort 0 14 MB, effort 3 80-97 MB, effort 6 380-715 MB, effort 9 2.5-5.5 GB.
- **Tools:** `dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --webp-encode-report` (about 11 minutes in
  full; options in `CLAUDE.md`) and `-- --filter '*WebpEncodeBenchmarks*'` (about 18 minutes).

## 3.31

**New package: `SharpAstro.Gif` reads GIF (87a and 89a), stills and animations.** Decode only, by design: there is no GIF
encoder and none is planned. It is registered with the `SharpAstro.Codecs` facade, which returns the first frame composited onto
the logical screen as RGBA8, as it does for animated WebP.

- **Stills and animations.** `GifDecoder.Decode` / `DecodeTo` give frame 0. `GifDecoder.DecodeAnimation` gives every frame as a
  full-canvas, non-premultiplied RGBA8 copy with its raw delay (1/100 s, 0 stays 0: no browser "0 means 100 ms" policy),
  disposal method and the file's loop count, refusing canvas x frames above `DefaultMaximumAnimationPixels` (2^28, or a caller's
  limit) before any canvas is allocated, so a few hundred bytes cannot declare 10 GiB of frames. `GifAnimationDecoder` streams
  through one canvas (plus a copy of one rectangle, only for a frame that asks for disposal 3); its `Current` shares that canvas
  until the next `MoveNext`, as `PngReader.EnumerateFrames` does.
- **Disposal and transparency**, written from GIF89a and settled where the spec is open by observing Magick.NET's `Coalesce()`:
  methods 0, 1 and the reserved 4-7 leave the canvas, 2 clears the frame rectangle to alpha 0 *keeping its RGB* (Coalesce's
  answer), 3 puts back the rectangle's earlier content (on frame 0, the initial canvas); a frame is disposed before the next is
  drawn and the last frame's disposal never applies. A transparent pixel of a later frame leaves the canvas alone, and over an
  already transparent pixel it reads 0,0,0,0. The canvas before frame 0 is the global table's background-index colour (alpha 0 when
  frame 0 has a transparent index; white with no global table). The background index is reported on `GifInfo`; whether to honour it
  (browsers ignore it) is the caller's policy.
- **Checked against Magick.NET frame for frame**, alpha-0 RGB included: ImageMagick-written animations of every disposal method,
  local palettes, transparency, sub-rectangle frames, interlace and odd sizes, plus hand-built files for what Magick will not write
  (reserved disposal values, chains of disposal 2 and 3, a frame 0 smaller than the screen). No install, no skip.
- **Incomplete files decode what is there**: a file or LZW stream that ends inside a frame yields that frame partly drawn with
  `IsTruncated` set, and the frames before it are exactly what a whole file gives. Malformed structure throws `InvalidDataException`.
  A screen above 2^26 pixels and a frame outside the screen are refused before any raster is allocated.
- **LZW moved to `SharpAstro.Codecs.Abstractions`.** `SharpAstro.Tiff`'s internal LZW decoder was generalised over GIF's three
  parameters (bit order, early change, root size) and moved there as one internal decoder TIFF and GIF share. TIFF's behaviour
  is byte-identical (its LZW tests are unchanged).

## 3.30

**New package `SharpAstro.Bmp`: BMP read and write, registered with the facade** (issue #53, stb_image parity). BMP was one
of the stb-only formats the family lost when `SharpAstro.StbImage` was removed; it is back, written from the Microsoft
DIB header documentation rather than ported, and checked pixel by pixel against ImageMagick.

- **`BmpDecoder`** reads 12/16/40/52/56/64/108/124-byte headers; 1/4/8-bit indexed, 16-bit (5-5-5 or any `BI_BITFIELDS`
  masks), 24 and 32-bit pixels; `BI_RGB`, `BI_RLE8`, `BI_RLE4`, `BI_BITFIELDS` and `BI_ALPHABITFIELDS`; bottom-up and
  top-down rows; a V5 embedded ICC profile (reported, never applied). Output is 8-bit RGB, or RGBA when the file has
  alpha. Offsets, palette size and pixel data are checked against the file, a header declaring more than 2^28 pixels is
  refused before allocating, and `BI_JPEG`, `BI_PNG`, `BI_CMYK*`, OS/2 Huffman 1D and RLE24 throw `NotSupportedException`
  by name.
- **Mask channels** of 8 bits or fewer are expanded by bit replication, as stb_image does (a 5-bit 24 reads as 198, a full
  channel of any width as 255); wider ones round to nearest from their top 16 bits, which is ImageMagick's arithmetic. Every
  8-bit and wider channel equals ImageMagick exactly. Below 8 bits ImageMagick departs from replication on a few values (5-bit
  3 and 7, eight values of a 6-bit green) and only shifts other narrow channels (4-bit 15 is 240, 1-bit alpha 1 is 128); the
  tests pin each of those value by value, over every 16-bit pixel word, instead of allowing a tolerance.
- **`BmpEncoder`** (`EncodeRgb24`, `EncodeRgba32`, each with an optional input stride) writes 24-bit BGR with a 40-byte
  `BITMAPINFOHEADER`, and 32-bit BGRA with a 108-byte V4 header whose `BI_BITFIELDS` masks include `0xFF000000` for alpha,
  so alpha survives in readers that honour the masks. Rows are bottom-up and padded to four bytes. Width, height, stride
  and input length are validated before anything is allocated. ImageMagick reads the output back sample for sample, alpha
  included, at odd widths too, and `BmpDecoder` round-trips it exactly.
- **Facade:** `BmpImageDecoder : IImageDecoder` is registered in `ImageCodecs`. It sniffs `BM` plus a DIB header size this
  decoder knows and the zeroed reserved words (two letters alone are too weak a magic), and answers `TryReadInfo`,
  `TryDecode` (RGB8 or RGBA8, ICC passed through) and `TryDecodeIntoRgba8` (opaque images get alpha 255). Refused or
  malformed files answer false rather than throw.

## 3.29

**`SharpAstro.Radiance`: Radiance RGBE (`.hdr` / `.pic`) read and write to scene-linear float, registered with the facade.**
New package, the answer to Codecs #56 (stb_image HDR parity; `SharpAstro.StbImage` was removed in an earlier release and took
its HDR path with it).

- **`RadianceFile.Read` / `Write` / `ReadInfo`.** Magic `#?RADIANCE` or `#?RGBE`; `FORMAT=32-bit_rle_rgbe` and
  `32-bit_rle_xyze`; `EXPOSURE=` lines multiplied and *reported* (`RadianceImage.Exposure`), never applied; new-style RLE, old
  flat and old RLE scanlines on read; new-style RLE on write (flat below width 8 and above 32767). `ReadInfo` parses the header
  only and allocates no pixels. Anything else is refused by name with `InvalidDataException`: another `FORMAT`, an orientation
  other than `-Y h +X w`, a run or literal overflowing its scanline, a width that disagrees with the scanline's own, truncation,
  a repeat with no previous pixel. The pixel ceiling (2^28 by default, a parameter) is charged from the header before anything
  is allocated, because an RLE scanline can describe far more pixels than it has bytes.
- **Value convention, measured not assumed.** `mantissa * 2^(e - 136)`, no `+ 0.5` (Radiance's own `colr_color` adds one;
  ImageMagick and stb_image do not), exponent byte 0 is black. Decoding is exact in `float`, so it is lossless with respect to
  the RGBE bytes. Validated **value-exact in both directions against Magick.NET** with no skips: ImageMagick-written files
  decode to the same floats here, and files written here decode to the same floats in ImageMagick.
- **`RadianceImageDecoder` in the facade.** `ImageCodecs.TryDecode` gives `Float32` x 3 with `Transfer = Linear` and
  `Float = SceneReferred`. An XYZE file is tagged `ColorPrimaries.SMPTE428` (CIE XYZ) and is not converted, so its samples are
  never mistaken for RGB. `TryDecodeIntoRgba8` is always false (projecting scene-referred float to 8 bits is the consumer's
  tone/stretch policy, as for EXR). `TryReadInfo` reads the header only. The adapter refuses a picture over 2^26 pixels, tighter
  than `RadianceFile.Read`, because the facade's raster is a byte array with a copy of the floats; call `RadianceFile.Read`
  directly for larger ones.
- **Mutation-checked**, one deliberate bug at a time, all caught: exponent bias `e - 135`, no new-RLE run overflow check, old-RLE
  shift `+= 4`, no shift reset after a plain pixel, old-RLE shift wrapping mod 32, writer rounding instead of truncating, a
  zero-exponent pixel not advancing the output index.


**New package `SharpAstro.Pnm`: Netpbm (PBM / PGM / PPM / PAM) read and write.** Additive. Written from the Netpbm format
documents and validated against Magick.NET in both directions (stb_image parity: PNM and PAM were the common formats the
family could not read).

- **`PnmReader.Read` / `ReadHeader`** reads every magic `P1`-`P7`, plain and raw, `maxval` 1..65535 (two bytes, big-endian,
  above 255), `#` comments wherever whitespace is allowed, and PAM `BLACKANDWHITE` / `GRAYSCALE` / `RGB` and their `_ALPHA`
  forms, as the file's native samples. A sample above `maxval`, a truncated raster or an out-of-range header throws
  `InvalidDataException`; a declared size over 2^28 samples is refused before anything is allocated.
- **The facade reads it** (`ImageCodecs.TryDecode`, sniffed by `P1`-`P7` plus whitespace), scaling samples to fill UInt8 or
  UInt16 with ImageMagick's rounding. Where ImageMagick departs from the Netpbm documents (raw `maxval` 128..254 and
  32768..65534 read unscaled, a 1-bit grey+alpha PAM's alpha inverted) the documents win, and the tests say so.
- **`PnmWriter.Encode` / `Write`** (to `byte[]` or a `Stream`, from `byte` or `ushort` samples) writes raw `P5` / `P6` and `P7`
  PAM for grey, grey + alpha, RGB and RGB + alpha, at any `maxval` 1..65535, with Netpbm's own header layout. Alpha images are
  always PAM. Samples are native values, never scaled; a short buffer, an unwritable tuple type, a `maxval` out of range or a
  sample above it throws `ArgumentException`.
- **Validated by two readers**: Magick.NET reads our `maxval` 255 and 65535 output to the source pixels exactly for every
  writer variant, and `PnmReader` round-trips them (and odd maxvals such as 1, 15, 1023, 32768) exactly.
**New package `SharpAstro.Tga`: Truevision TGA read and write, and the facade recognises it by its TGA 2.0 footer** (issue #54,
the first step of stb_image parity: the stb port removed earlier took TGA with it).

- **Reader (`TgaReader`).** Image types 1/2/3 and their RLE forms 9/10/11; 8/15/16/24/32-bit pixels; 8/15/16/24/32-bit
  colour-map entries; alpha from 32-bit pixels or the descriptor's attribute bits; both vertical origins and the right-to-left
  bit; image ID skipped; output tightly packed top-down RGBA8. Every pixel is compared against Magick.NET's read of the same
  file. Refused with `InvalidDataException` rather than clamped: truncation, an RLE packet running past the end of the image, an
  RLE stream ending early, unknown types and depths, out-of-map colour indices and more than 2^26 declared pixels (checked
  before anything is allocated).
- **Writer (`TgaWriter`).** 24-bit and 32-bit true colour, raw (type 2) or RLE (type 10), either origin, always followed by the
  TGA 2.0 footer. Read back exactly by Magick.NET and by our reader.
- **Facade: footer only, never a header guess.** `TgaImageDecoder` is registered last in `ImageCodecs`. A TGA has no magic
  number, so its header cannot be told from arbitrary bytes. The adapter claims a stream only when the last 18 bytes are
  `TRUEVISION-XFILE.\0` **and** the header parses as a TGA the reader accepts. A TGA 1.0 file has no footer, so the facade does not
  recognise it (Magick.NET writes such files); it still decodes through `TgaReader.Decode`, and appending the 26-byte footer makes
  it a file the facade takes. A footered but corrupt file is claimed and then declined: the `Try` methods return false, never throw.
  Opaque TGAs decode as RGB8, those with alpha as RGBA8.
- `SharpAstro.Codecs` now references `SharpAstro.Tga`, so TGA is in its description and tags. 3.28 was already on nuget.org, so this
  ships as 3.29.

Tests: `TgaFacadeTests` (footered files through `TryDecode` / `TryReadInfo` / `TryDecodeIntoRgba8` equal `TgaReader`; footerless
files and random bytes are not recognised; corrupt footered files return false), alongside the reader, writer and refusal tests.

## 3.28

**`SharpAstro.Png`'s APNG compositing allocates a fraction of what it did, and is 6-16% faster.** No API change. The
flight that added `PngReader.EnumerateFrames` / `DecodeFrames` shipped no entry of its own, so this block carries its notes
(it was first written under a 3.25 heading, before Adam7, the float projection and the JPEG region decode took 3.25 to 3.27).
It ships with 3.28. An Adam7 interlaced APNG de-interlaces each frame as the IHDR says
(`PngImage.SourceInterlaceMethod`), through the same reused-buffer path.

Measured with BenchmarkDotNet (`ApngCompositeBenchmarks`, `MemoryDiagnoser`, whole decodes through the public API), old and
new code run back to back in one sitting. Eight 1080p frames (a canvas is 7.9 MB of RGBA8), sixty 320x180 sprite frames
on a 640x360 canvas (0.9 MB):

| Fixture | Stream, before | Stream, after | Materialise, before | Materialise, after |
|---|---|---|---|---|
| 1080p x8, OVER, mixed alpha | 361.7 ms, 134.5 MB | **308.3 ms, 23.7 MB** | 374.1 ms, 227.0 MB | 322.6 ms, 87.0 MB |
| 1080p x8, OVER, half partial alpha | 446.4 ms, 134.5 MB | **374.6 ms, 23.7 MB** | 476.5 ms, 235.8 MB | 385.5 ms, 87.0 MB |
| 1080p x8, SOURCE, RGBA8 | 342.4 ms, 134.5 MB | **304.9 ms, 23.7 MB** | 343.0 ms, 227.0 MB | 320.3 ms, 87.0 MB |
| 1080p x8, SOURCE, RGB8 | 432.8 ms (noisy), 118.7 MB | **297.8 ms, 19.8 MB** | 329.9 ms, 206.5 MB | 302.3 ms, 83.1 MB |
| 60 sprite frames, OVER, dispose cycling | 111.1 ms, 28.9 MB | **104.4 ms, 2.2 MB** | 119.3 ms, 88.2 MB | 106.5 ms, 55.0 MB |

What was done, and what each part is worth:

- **Buffers are reused, not allocated per frame.** The old compositor inflated each frame into a fresh sample array and expanded
  it to a second fresh RGBA8 array, per frame (two frame-sized arrays, zeroed, on the large-object heap, hence the Gen2
  collections in every row of the old table). Now one grow-only samples buffer is inflated into
  (`DecodeFrameSamplesInto`), the PREVIOUS snapshot and the row scratch are grow-only too, the unfilter's zero row is
  rented, and `DecodeFrames` drives the compositor from the caller's span instead of copying the input first. Streaming now
  holds the canvas, one samples buffer, the IDAT image `Decode` already produced and a snapshot when a frame disposes to
  PREVIOUS: 23.7 MB for 1080p (three 7.9 MB buffers: canvas, IDAT image, samples) against 134.5 MB, no Gen0/1/2 collection
  recorded, and the 60-frame sprite case is 2.2 MB, which is its four fixed buffers and nothing per frame that the
  allocator rounds up to a measurable figure (the inflater's own managed objects are the only per-frame allocation left).
  `DecodeFrames` costs its frames (canvas x count, exactly what the limit charges) plus the streaming footprint: 60 frames of
  0.88 MB is 55.0 MB where it was 88.2 MB.
- **RGBA8 frames are blended where they lie.** No expanded copy: the inflated samples are the pixels. Other colour types go
  through `PngImage.ExpandRowToRgba8`, one row at a time with the colour type decided once per row rather than once per pixel.
- **OVER over an opaque canvas takes an exact shortcut.** With the canvas alpha at 255 the rational formula reduces to
  `(af*cf + (255-af)*cb + 127) / 255` with the alpha staying 255, so the three divisions by the variable alpha numerator
  become divisions by a constant. `PngApngKernelTests` checks it against the general formula for all 255 x 256 x 256 inputs.
- **A `Vector128` OVER (no arch-specific intrinsics, scalar fallback kept) wins, modestly, and stays.** Four pixels at a
  time: a whole group of opaque source pixels is a copy, a whole group of transparent ones over a canvas with no
  transparent pixel is a no-op, a group over four opaque canvas pixels is blended in 16-bit lanes with an exact division by 255
  (`(t + 1 + (t >> 8)) >> 8`, exact for every t the blend produces), and any other group falls back to the scalar per-pixel
  code. Same file, same sitting, vector against `ForceScalar`: mixed alpha 321.5 -> 307.9 ms (-4.2%), half partial alpha
  410.8 -> 385.4 ms (-6.2%; its error bar overlaps, so read it as about 5%). A small win because a frame's time is
  almost entirely inflate and unfilter (see below); it stays because it is exactly equal to the scalar path and costs 60 lines.
  Over with partial alpha costs about 70 ms more than SOURCE for eight 1080p frames, down from about 104 ms.
- **Checked and left alone:** the SOURCE copy, the BACKGROUND clear and the PREVIOUS snapshot/restore are `Span.CopyTo` / `Clear`
  per row, already memmove; a vector loop cannot beat them. With SOURCE at 305 ms for eight frames, about 38 ms a frame,
  almost all of it is inflate plus unfilter, the part of `PngReader` that the still-image decode shares, not the compositing.
  The RGB, grey and palette expansion to RGBA8 (`ExpandRowToRgba8`) was checked the same way and left scalar: SOURCE RGB8 at 297.8 ms
  against RGBA8 at 304.9 ms for eight 1080p frames shows the expansion is negligible next to inflate.
  `PngPredictor`'s filters were not touched here: Up could be vectorized, but Sub, Average and Paeth are sequential, so it would
  be a still-image decode change with a smaller reach than its effort, and it is not measured.

Tests: `PngApngKernelTests` pins the vector OVER byte-equal to the scalar one (every alpha x colour on an opaque canvas, random rows
of every four-pixel-group class and tail length, random multi-frame animations with every dispose and blend op), runs every Pillow
fixture frame through both paths against the reference digests, checks `ExpandRowToRgba8` against a per-pixel reading of its mapping,
bounds steady-state streaming allocation below a third of a frame per frame, and keeps `DecodeFrames`' limit honoured.

## 3.27

**`SharpAstro.Jpeg` decodes a region, and decodes straight to a target size** (issue #28), and the decoder no longer
holds whole component planes to do either. A 5100x6600 scan used to cost three 64 MiB planes before its first pixel was
converted; every decode now holds about 0.19 MiB of sample memory, whatever the height.

- **`JpegDecoder.DecodeRegionTo(data, JpegRegion region, rgbaDestination, scale)`** decodes one rectangle of the output
  (in pixels at `scale`) into `region.Width * region.Height * 4` bytes. With restart markers (DRI) it entropy-decodes only
  the restart intervals holding the region's MCU rows; without them it decodes from the top of the scan to the region's
  last MCU row and stops; progressive reads every scan but transforms only the region.
- **`JpegDecoder.DecodeFittedTo(data, targetWidth, targetHeight, rgbaDestination, scale, region)`** box-filters to the
  target size inside the row loop, so the full-resolution RGBA never exists. A target larger than the source is an
  `ArgumentException`, not an approximation. With `region` it fits just that rectangle.
- **Exactness.** Both are byte for byte what `Decode` gives (cropped, or box-filtered), at every scale, not "within 1".
  The region is the same engine narrowed (`SetRegion`), not a second one; the fitted decode is a row sink on that engine.
  The filter is the Drawboard viewer's `RgbaBoxDownsample.Shrink`, line for line, with `long` sums where Shrink's are
  `int` (Shrink wraps for a box of more than about 8.4 million pixels, e.g. this scan fitted to 1x1).
- **How it was tested.** `JpegStripDecodeTests` demands byte equality with the retained whole-plane engine on 8 sampling
  layouts, odd sizes, every scale, baseline and progressive, grey, CMYK, hand-built restart streams, truncations and corrupted
  RSTn. `JpegRegionDecodeTests` compares every region against the crop of a full decode, and checks the cost through
  `JpegDecodeStats` (MCU rows entropy-decoded and transformed). `JpegFittedDecodeTests` transcribes `Shrink` and demands
  byte equality at integer and non-integer ratios, with a region, and bounds the allocation. The golden digests still pass
  unchanged. Deliberate bugs, one at a time, were all caught (see CLAUDE.md for the list).
- **Strip pipeline.** `JpegCore` IDCTs one MCU row (a block row for single-component scans) into per-component strips,
  assembles output rows and hands them to a sink. Plane rents no longer double: `ArrayPool` rounds a 33,660,000-byte plane up to
  64 MiB, so three planes held 192 MiB; strips are 0.19 MiB. Whole planes remain only where a stream cannot be streamed
  (a baseline first scan without every component, a second scan, or an Adobe/JFIF marker after the scan), allocated at exact size.
- **A caveat on `DecodeTo`.** The size check now runs against the frame header before the decode, and rows are written as
  they decode, so a stream that turns out corrupt part-way leaves the rows before the failure in the caller's buffer.

**Measured** on the issue's own shape: a 5100x6600 baseline 4:4:4 scan with DRI = 638 (one MCU row), 7.6 MiB (built in the
benchmark's setup from gradients plus noise by libjpeg through Magick.NET; the issue's real scans were 1.1-1.6 MB, so the
entropy-decode share is larger here). BenchmarkDotNet, one run, all cases in one sitting, Snapdragon X (arm64), .NET 10.0.12:

| Case | Mean | vs full | Allocated per call | Destination |
|---|--:|--:|--:|--:|
| `DecodeTo`, whole image | 333.8 ms | 1.00 | 52.6 KB | 128.4 MiB |
| `DecodeRegionTo`, middle third of the height | 111.1 ms | **0.33** | 33.4 KB | 42.8 MiB |
| `DecodeFittedTo`, whole image to 3165x4096 | 526.9 ms | 1.58 | 260.7 KB | 49.5 MiB |
| `DecodeFittedTo`, middle third to 3165x1365 | 151.8 ms | 0.45 | 80.6 KB | 16.5 MiB |
| `Decode` + box filter to 3165x4096 (the path it replaces) | 432.8 ms | 1.30 | 182,283 KB | 177.9 MiB |

- **The region costs one third.** Entropy-decoded and transformed MCU rows are 275 of 825, exactly one third, and its RGBA is
  exactly one third of the full one (42.8 of 128.4 MiB). The time ratio is 0.33 in BenchmarkDotNet; a separate
  five-run report (`--jpeg-scan-report`) on a busy machine read 0.34 to 0.44, so use the BenchmarkDotNet figure.
- **Sample memory is 0.19 MiB in every case** (`JpegDecodeStats.PeakPlaneBytes`), against 3 x 64 MiB = 192 MiB before.
  BenchmarkDotNet's `Allocated` column cannot show that: strips come from `ArrayPool`, so after the first iteration a decode
  "allocates" almost nothing however much it holds. Read the table's `Allocated` for the replaced path, which genuinely
  allocates 178 MiB per call (the full RGBA plus the target), and the strip figure for the rest.
- **The first cut of the fitted decode saved memory, not time.** Fitting the whole image took 527 ms against 433 ms for
  decode-then-shrink, 22% *slower*, and slower than a plain full decode. The performance review below fixed that: it is now
  faster than decode-then-shrink as well. What it removes is the 178 MiB per call: 49.5 MiB of destination is all that is held,
  in place of 128.4 MiB of RGBA plus the target. Fitting a region saves time too, because the cost is the region's.
- Byte equality, checked in the benchmark's report: `DecodeFittedTo` equals `Decode` followed by the box filter, byte for byte.

**Performance review** (same release, after the table above; BenchmarkDotNet `--job short`, so three iterations a case and
a large run-to-run spread on this machine: only same-sitting pairs are compared). It looked at every row loop of the strip
pipeline, `DecodeRegionTo` and the fitted decode for vectorization and for avoidable allocation, and kept two changes:

- **The fitted sink sums in 32-bit vector lanes and divides by multiply-high.** `JpegFittedSink` kept `long` sums per channel
  and did a 64-bit division per output channel. It now adds each source row into per-column `uint` sums with `Vector128<uint>`
  (portable, scalar fallback kept) and divides by a reciprocal multiply (Lemire fastdiv, with `d == 1` as the identity). That is
  exact only while a box sum fits 32 bits, so a box of more than 16,777,215 pixels takes the old 64-bit path; `forceWideSums`
  selects it for tests and for the A/B. Output is byte-identical (`JpegFittedDecodeTests`, 151 cases, now run on both paths and
  with a box just inside the narrow path's range). One sitting, 5100x6600 DRI = 638 scan, new sink against the old one:

  | Case | New sink | Old sink |
  |---|--:|--:|
  | Fitted whole image to 3165x4096 | 396.5 ms | 516.0 ms (**-23%**) |
  | Fitted middle third to 3165x1365 | 134.9 ms | 172.6 ms (**-22%**) |
  | Fitted whole image to 510x660 | 344.9 ms | 361.8 ms (-5%) |

  In the same sitting a full `DecodeTo` was 325.9 ms, `DecodeRegionTo` of the middle third 112.3 ms (0.34), and decode-then-shrink
  431.1 ms. The sink's overhead on a plain decode fell from about 190 ms to about 71 ms, and **the fitted decode (396.5 ms) now
  beats decode-then-shrink (431.1 ms) on time as well as memory.**
- **The chroma upsamplers V2, H2 and Hv2 have a `Vector128` form** (`JpegResample.RowSimd`; the stb transliteration stays as
  `RowScalar`, and is the whole of `Row` where there is no Vector128 hardware). They compute in 16-bit lanes, which the stb sums
  fit exactly (Hv2's `3*t + t' + 8` peaks at 4088), with the two edge samples and the tail done by the scalar formulas. One sitting,
  4:2:0 2048x1536 `DecodeTo`, scalar against vector upsample: **24.7 -> 21.7 ms (0.88)**; a second, much noisier 12-iteration run
  read 41.9 -> 30.6 ms (0.75). The direction agreed both times; trust the first for size. Per row of 2550 samples, 2000 rows,
  in isolation (which over-predicts): V2 3.53 -> 0.35 ms, H2 6.5 -> 0.61 ms, Hv2 6.1 -> 1.3 ms. `JpegResampleEquivalenceTests` pins the
  vector kernels byte-equal to the scalar ones at every width from 1 to 100 and at image widths, at the 16-bit lanes' limits, at non-zero
  row offsets inside a larger plane, and checks the bounds checks still throw.
- **Not vectorized, and why.** `YCbCrToRgbaRow` already has a measured rejection (store-bound; see CLAUDE.md). The grey, RGB-marked
  and CMYK interleave loops are the same shape (four byte stores a pixel, almost no arithmetic) and serve rare inputs, so no vector
  version was tried; they allocate nothing.
- **Memory, checked.** Strips are rented once per decode and reused (about 21 KB allocated per call, whatever the height); there is no full-height intermediate anywhere in the strip pipeline,
  `DecodeRegionTo` or the fitted decode. The peak sample memory on the issue's shape is 0.19 MiB against 3 x 64 MiB for
  whole planes. The narrow sink holds `sourceWidth * 4` `uint` column sums in place of the `long` accumulator.

## 3.26

**`SharpAstro.Png` decodes cICP PQ and HLG files to linear-light floats.** `PngImageDecoder.TryDecodeRgbaFloat` is the HDR
projection the 8-bit paths refuse to make: it starts from `PngReader.TryDecode` (so PQ and HLG are accepted, not refused)
and returns a fresh `float[]` of `width * height * 4` linear-light RGBA the caller owns, plus the `ColorEncoding` and the
`mDCv` / `cLLI` metadata. The transfer maths is the internal `PngHdr` helper, written from ST 2084, BT.2100, IEC 61966-2-1
and H.273.

- **Signature.** `TryDecodeRgbaFloat(data, out rgba, out width, out height, out encoding)`, and an overload with
  `out MdcvChunk? mdcv, out ClliChunk? clli` after `encoding` (the reader's own chunk types, carried as they are).
- **Which curve.** A `cICP` chunk is authoritative, narrow range (`VideoFullRangeFlag = 0`) included: codes expand per
  H.273 section 8.3 (16..235 at 8 bits, 4096..60160 at 16). Without one, `gAMA` 1.0 reads as linear and everything else
  (untagged, `sRGB`, other `gAMA`) as sRGB, the same assumption `IDecodedImage.ColorEncoding` makes. Supported transfers:
  PQ (16), HLG (18), sRGB (13), the BT.709 family (1, 6, 14, 15) and Linear (8).
- **Scale.** PQ and HLG: `1.0` is the 203 cd/m2 HDR reference white of BT.2408. PQ light is absolute (code 1.0 is 10 000
  cd/m2, so 49.26 here); HLG goes through the BT.2100 OOTF for the nominal 1000 cd/m2 display (system gamma 1.2, luminance
  from the cICP primaries), so a 75 % HLG signal is 1.0 and a 100 % one is 4.93. SDR transfers and Linear: `1.0` is SDR
  white, nothing rescaled to 203. Signals are clamped to [0, 1] before a curve (narrow-range footroom and headroom), except
  Linear, which passes through. Alpha is the file's straight 0..1 alpha, `1.0` when absent, and is never ranged or curved.
- **The returned `ColorEncoding`.** The file's primaries (cICP, else BT.709), `Transfer = Linear`, `FullRange = true` (the
  range is already expanded) and `Float = DisplayReferred`: `1.0` is the reference / SDR white and HDR highlights lie above
  it. A Linear-tagged file lands on `DisplayReferred` too, because its full-scale code is 1.0 (the 8-bit display path treats
  it the same way); a caller who knows it is an astro master may re-interpret it.
- **Every colour type and depth the reader reads.** Grey (replicated into R = G = B), grey+alpha, RGB, RGBA, indexed (the
  palette and its `tRNS` alpha linearised once as a table), 8 and 16 bit, and the 1/2/4-bit depths through the reader's
  unpacking to 8 bits.
- **Refused (false, never guessed).** Whatever `PngReader.TryDecode` refuses (not a PNG, corrupt, an unknown interlace method; an Adam7 file decodes since 3.25); a transfer outside
  the list above (BT.470 gammas, SMPTE 240M, the log curves, xvYCC, BT.1361, ST 428, unspecified); a cICP whose matrix
  coefficients are not Identity (PNG carries RGB); a narrow-range grey image under 8 bits (H.273's range equations start at
  8); an indexed pixel past the palette; and a float raster too big for an array.
- **A PNG-specific method, not a facade member (decision).** `IImageDecoder` has no float projection today, and widening a
  static-abstract interface breaks every codec that implements it, so this lives on `PngImageDecoder` beside
  `TryDecodeRgba8`. The facade still reaches the integer code values and the colour signalling through `TryDecode`. The
  `TryDecodeIntoRgba8` / `TryDecodeRgba8` remarks now point PQ / HLG callers at the new method; those two still refuse PQ
  and HLG, unchanged. Folding a float projection into the facade is a separate, interface-level decision.
- **Checked against.** An independent double-precision reference in the test, from the standards: every sample of every
  PQ and HLG fixture in `Fixtures/Cicp` (full and narrow range) within 1e-4 relative, BT.2111 / BT.2408 patches against
  their nominal levels (PQ 58 % grey is about 203 cd/m2, HLG 75 % grey 203, HLG 38 % grey 26, PQ 100 % 10 000 cd/m2, HLG
  100 % 1000 cd/m2), and each SDR fixture against its own `TryDecodeRgba8` output linearised, within 8-bit quantisation.
- **Speed and memory, measured (BenchmarkDotNet 0.15.8, `[MemoryDiagnoser]`, .NET 10.0.12 arm64, Snapdragon X Elite,
  1920x1080, medians of 6, one sitting; `benchmarks/SharpAstro.Codecs.Benchmarks/PngHdr*.cs`).** The float projection is a
  table lookup per colour sample, built with the reference's own arithmetic, so it is bit-identical to the scalar reference
  (`PngFloatFillEquivalenceTests`) rather than within a tolerance. What it costs above the shared inflate + unfilter:

  | 1080p | `PngReader.TryDecode` alone | fill, scalar reference | fill, shipped | whole `TryDecodeRgbaFloat` |
  |---|---|---|---|---|
  | PQ RGB16 | 87.7 ms | 151.4 ms | **5.8 ms** (26x) | 94.1 ms (+7 %) |
  | PQ RGB16 narrow range | same | 146.8 ms | 6.2 ms (24x) | n/a |
  | PQ RGBA16 | same | 158.3 ms | 5.6 ms (28x) | n/a |
  | HLG RGB16 | same | 45.5 ms | 16.3 ms (2.8x) | 105.6 ms (+20 %) |
  | sRGB RGBA8 | n/a | 79.9 ms | 3.1 ms (26x) | 56.3 ms |

  The whole-decode numbers add up (87.7 + 5.8 = 93.6 against 94.1 measured; 87.7 + 16.3 = 104.0 against 105.6), so the
  allocation and the large-object GCs it triggers cost about 0.5-1.5 ms. HLG is the slow one because its OOTF couples the
  three channels (one `pow` per pixel, about 5 ns) on top of a scene-light table. Narrow range is free per pixel: the
  expansion is folded into the table build.
- **Allocation check: exactly one raster plus the reader's pixels, nothing per pixel or per row.** 1080p PQ RGB16
  allocates 43.52 MB (BenchmarkDotNet's MB, 2^20 bytes) = 31.64 MB (the 33 177 600-byte `float[]`) + 11.88 MB (the reader's decoded samples, the same 11.88 MB
  `TryDecode` alone allocates); sRGB RGBA8 39.56 MB, likewise. At 4K UHD (3840x2160) it is 174.05 MB = 126.56 MB `float[]`
  + 47.48 MB pixels. The fill itself allocates 0 B for HLG, RGBA16 and sRGB; the 2-4 KB shown for PQ RGB16 is the 256 KiB
  pooled 16-bit table's first rent spread over 64/128 measured calls (262 144 B / 4096 B = 64), not something that grows
  with the image. 8-bit tables are `stackalloc`. Only the scalar reference (tiny images, and the tests' oracle) allocates a
  row scratch, 34.6 KB once per call. The 4K *timings* are not quoted: with four iterations and a 127 MiB array landing on
  the large-object heap, the run's standard deviation was larger than its mean.
- **In-place and strip conversion are not possible here, and that is measured rather than assumed.** The projection is
  2.7x larger than the pixels it reads (16 B per pixel out, 6 B in for RGB16), so it cannot overwrite the reader's buffer;
  and `PngReader` inflates and unfilters the whole image into one `Pixels` array before anything can be projected, so a
  strip pipeline would first need a streaming reader. The one avoidable cost is the large-object `float[]` itself (about
  0.7 Gen2 collections per 1080p decode, small here because the array holds no references): a caller-supplied destination
  overload would let a caller reuse it, a separate API decision that is not made here.
- **Vector candidates tried and dropped (all portable `Vector128`, all in `PngHdrCandidates`).**
  - *PQ curve in float over `Vector128`* (exp/log, four samples per step): 6.3 ms per 2^20 samples against 24.2 ms for the
    scalar double curve (3.8x), but a 65 536-entry table is **0.86 ms** (28x, 7x faster than the vector curve) and exact,
    where the vector form is 1.1e-4 off in relative terms. The table wins and stays. The only place a vector curve could
    still go is the table *build* (about 1.5 ms, 65 536 scalar evaluations at about 23 ns), and it would give up the
    bit-identical table for about 1 ms of a 94 ms decode.
  - *HLG OOTF gain four pixels at a time*: 17.9 ms against 16.3 ms for the shipped scalar `pow` per pixel (the same-sitting
    A/B in the candidate class read 0.86 +/- 0.14 against a noisy 21.3 ms baseline, so it is no better than noise), and 5.6e-7
    off the reference. Its ceiling is small even if the staging were free: a vector `pow` costs about 3.2 ns per lane in the
    curve benchmark against about 5 ns scalar here, so at most about 4 ms of a 105 ms HLG decode, for a path that is no
    longer bit-identical. Dropped.
  - *One `Vector128` store per pixel for the RGB16 table fill*: 4.97 ms against 5.62 ms, bit-identical, but the 0.65 ms is
    inside the shipped path's own error (+/- 1.8 ms) and is 0.7 % of a 94 ms decode, which no end-to-end run could see. The
    fill is a table-load and store stream, the same shape as the YCbCr row in `CLAUDE.md`. Dropped.
  - *Narrow-range expansion and the RGBA16 alpha division* have no candidate: narrow range is in the table build (6.2 ms
    against 5.8 ms full range, within noise), and RGBA16's per-sample `/ 65535f` costs nothing measurable (5.6 ms against
    5.8 ms for RGB16 with no alpha at all).

  Nothing vector ships, so there is no second kernel for a test to pin to the scalar one. The shipped path is the table, and
  `PngFloatFillEquivalenceTests` pins it bit-for-bit to `FillReference` for every colour type, depth, range and transfer
  (both sides of the table break-even, indexed, and the conformance files).

## 3.25

**`SharpAstro.Png` decodes Adam7 interlaced images.** `PngReader.Decode` (and so `TryDecode`, `PngImageDecoder.TryDecodeRgba8`
and `TryDecodeIntoRgba8`) used to refuse `InterlaceMethod = 1` with `NotSupportedException`, and the `Try` entry points said
false. An interlaced file now decodes into exactly the row-major `PngImage.Pixels` its non-interlaced encoding gives, for every
colour type and depth the reader covers (8/16-bit types 0/2/4/6, 1/2/4/8-bit grey and indexed).

- The seven passes are read in order from the one inflated stream. Each pass is a small image of its own: its rows are filtered
  against the row above them **in the same pass** (all zero for a pass's first row), padded to a whole byte, and their pixels
  scattered straight to where they belong in the result.
- A pass with no pixels (width under 5 has no pass 2, height under 5 no pass 3, and so on down to a 1x1 image, which has only
  pass 1) is not in the stream at all, not even a filter byte, and none is expected.
- The exact-length check stays: a stream a row short or a byte long is `InvalidDataException`, as for a non-interlaced file.
- An `InterlaceMethod` other than 0 or 1 is now `InvalidDataException` (a corrupt header), no longer `NotSupportedException`.
- The non-interlaced path is untouched. Tested against Magick.NET's `Interlace.Png` and `Interlace.NoInterlace` encodings of the
  same random raster at every colour type and depth, at sizes that leave passes empty (`PngAdam7Tests`).

## 3.23

**`SharpAstro.Png` decodes 1-, 2- and 4-bit greyscale and indexed images.** They are the sub-byte depths PNG allows
(colour types 0 and 3), and the reader refused them with `NotSupportedException`, so `TryDecode` and `TryDecodeRgba8` said
false. Emoji fonts store small CBDT bitmaps that way: Noto Color Emoji's U+1F6D1 is a 4-bit indexed PNG. SharpAstro.Fonts
then had no colour bitmap and fell through to an outline the font does not have, and pilot's GUI crashed on Linux.

- A packed row is unfiltered with a one-byte filter step, as PNG section 9.2 sets for depths under 8, then unpacked to one byte per
  sample, most significant bits first, with the row's padding bits skipped.
- An index stays as it is. A grey level is scaled to 0-255 (a 4-bit `0xF` is 255), so the image reads as 8-bit greyscale.
- `PngImage.BitDepth` is therefore 8 for such an image. The new `PngImage.SourceBitDepth` keeps IHDR's own depth, and
  equals `BitDepth` for an image not read from a file.
- Tested against ImageMagick at each depth and both colour types, with an odd width (`PngSubByteDepthTests`).
- Adam7 interlacing is still refused.

## 3.22

**`SharpAstro.Jpeg` writes EXIF and XMP.** `JpegEncodeOptions` gains two options, both off by default; with both
`null` the encoder's bytes are identical to 3.21's. Each is an APP1 segment written in this order: SOI, APP0 (JFIF),
the EXIF APP1, the XMP APP1, then DQT.

- **EXIF.** `SharpAstro.Exif`'s new `ExifWriter.Build(ExifWriteData)` makes the blob and `JpegEncodeOptions.Exif`
  (`ReadOnlyMemory<byte>?`) writes it behind `Exif\0\0`. It takes bytes, not the Exif package's types, so
  `SharpAstro.Jpeg` gains no dependency (Exif pulls in Tiff and Png). The blob is a little-endian TIFF structure with
  IFD0 `ImageDescription` (0x010E), `Software` (0x0131), `DateTime` (0x0132, to the second, no zone) and `Artist`
  (0x013B), plus an ExifIFD pointer (0x8769) to a sub-IFD holding `UserComment` (0x9286); every field is optional.
  IFD0 text is 7-bit ASCII, because that is what the TIFF/EXIF ASCII type is, so a character above U+007F or an
  embedded NUL there is an `ArgumentException` instead of bytes another reader would take for Latin-1.
  **`UserComment` is where text that needs Unicode goes**, with the character code EXIF 2.3 defines: plain 7-bit text
  is `ASCII\0\0\0` + the bytes, anything else `UNICODE\0` + UTF-16 in the blob's byte order (little-endian). An
  unpaired surrogate is refused.
- **XMP.** `JpegEncodeOptions.Xmp` takes a `JpegXmp`: `CreatorTool` (`xmp:CreatorTool`), `Description`
  (`dc:description`) and a caller-owned namespace (`CustomNamespaceUri` + `CustomPrefix`) with `CustomProperties`
  key/value pairs, written as attributes of one `rdf:Description` inside `x:xmpmeta`/`rdf:RDF`, behind
  `http://ns.adobe.com/xap/1.0/\0`. The packet is an escaped string template, the way `GainMapXmp`'s packets are:
  no `XmlSerializer`, no DTD, no namespace-aware writer, so **XMP was kept and the package stays AOT-clean** (a
  clean `--no-incremental` Release build adds no IL2xxx/IL3xxx warnings). `< > & " '` are escaped, tab / newline /
  carriage return are written as character references (a parser would otherwise normalise them to a space), and
  non-ASCII is UTF-8. `JpegXmp.BuildPacket()` returns the packet bytes. There is no `xpacket` wrapper.
- **Refusals**, all an `ArgumentException` (`ParamName` `options`) from `JpegEncoder.Encode` raised before the pixel
  buffer is looked at, so before any output. EXIF: a blob over `JpegEncodeOptions.MaxExifBytes` (65527, the APP1
  limit less the length field and signature), empty, or without a TIFF header (which includes one that already
  carries `Exif\0\0`). XMP: a packet over `JpegEncodeOptions.MaxXmpPacketBytes` (65504, counted in UTF-8 bytes;
  **Extended XMP is not written**, so a larger packet is refused rather than split); a custom key that is not an XML
  NCName (`XmlConvert.VerifyNCName`), is empty or is repeated; custom properties with no prefix or namespace; a
  prefix that is not an NCName, starts with `xml`, or is one the packet uses itself (`x`, `rdf`, `xmp`, `dc`); a
  namespace URI that is one of the packet's own; and text XML 1.0 cannot carry (C0 controls other than tab, LF and
  CR, U+FFFE / U+FFFF, an unpaired surrogate). Both limits are tested at exactly the limit and one over.
- **What external readers confirmed.** Magick.NET 14.13.1 (libjpeg for the container) reads the EXIF profile back:
  `ImageDescription`, `Software`, `Artist` and `DateTime` as written, `UserComment` as the raw UNDEFINED bytes with
  its character code, the `UNICODE\0` case byte for byte; and the XMP profile back as the packet written, whose
  attribute values parse back through `XDocument`, escaped and non-ASCII text included. Our own `ExifReader.FromJpeg`
  and `JpegSegmentScanner` + `XDocument.Parse` read both segments from one file, and the image still decodes.
- **Consumer.** TianWen's `DisplayRasterExport` (the save-as-displayed path, which already encodes a JPEG and splices
  in an sRGB ICC profile) is the intended user, so a saved JPEG can carry the app, target and exposure it came from
  the way a PNG can carry text since 3.21. Adopting it is a change in TianWen, not in this repo.

## 3.21

**`SharpAstro.Png` reads and writes text.** `PngWriteOptions.Text` takes a list of `PngText(Keyword, Text)`, each
written as an `iTXt` chunk after the image data: UTF-8 of any length, deflated past
`PngWriter.TextCompressionThreshold` (1 KiB). A keyword the PNG spec forbids (empty, over 79 characters, outside
Latin-1 printable, or with a leading, trailing or doubled space; `PngText.IsValidKeyword`) is an
`ArgumentException`. `PngImage.Text` reads `tEXt`, `zTXt` and `iTXt` alike, in file order, so text another tool
wrote reads the same way; a malformed text chunk is skipped, never a failed decode. Deflated text stops
inflating at `PngReader.MaxInflatedTextBytes` (8 MiB, libpng's default) and the chunk is skipped, so a few KB of
crafted text cannot ask for gigabytes; an `iCCP` profile gets its own cap, `MaxInflatedIccProfileBytes` (16 MiB),
and past it fails the decode as a malformed `iCCP` already does. For an application's own record
inside the image it saved (TianWen's save-as-displayed writes its rendition this way), checked against Pillow,
which reads the three chunks back, the deflated one included.

## 3.20

`SharpAstro.Jxl`'s lossy VarDCT path **works one 256-px group at a time** and no longer builds
whole-image planes (#39). Its output is **unchanged**: encoded bytes and decoded pixels are
identical to 3.19 across a sweep of sizes from 8x8 to 8192x8192, partial and multi-LF-group grids,
noise and photographic content, and every quantizer setting tried.

- **Why it could.** Every step after entropy coding is local to one 8x8 block: the DCT,
  quantization, chroma-from-luma, and XYB <-> sRGB. The encoder writes neither Gabor nor EPF, and a
  varblock never crosses a 256-px group. So only the LF DC (1/64 of the pixels), the HF symbol
  streams and the caller's output need to span the image. Before this change each stage
  materialized its own whole-image plane, about 58 bytes per pixel in each direction.
- **Measured at 8192x8192**, 3.19 against 3.20, alternating runs:

  | | 3.19 | 3.20 |
  |---|---|---|
  | Encode, allocated | 3,919 MB | **593 MB** |
  | Decode, allocated | 3,931 MB | **862 MB** (768 MB of it is the returned image) |
  | Encode + decode, peak working set | 4.08 GB | **2.08 GB** (1.5 GB of it is the caller's input and output) |
  | Encode / decode time | 7.3-8.0 s / 5.1-5.2 s | **5.6-5.7 s / 3.6-3.7 s** |

- **Visible effect.** The test suite's peak memory came from `JxlVarDctEncoderTests` alone (3.9 GB,
  enough to bring down a 4 GB WSL VM); `BigImage_SelfRoundTrip_8192Square` now peaks at 2.1 GB and
  `BigImage_DecodesInLibjxl_LowRmse` at 0.95 GB, from 4.0 and 2.2.
- `JxlImageCodec.EncodeRgb24Lossy` reads the caller's spans in place instead of copying all three
  planes first (another 768 MB at 8192x8192).

## 3.19

New package: **`SharpAstro.Webp`**, a pure-managed WebP decoder, spec-derived from the prose and tables
of RFC 6386 (VP8) and RFC 9649 (WebP). The RFC 6386 section 20 reference decoder source was not used.
libwebp is used as a binary oracle only.

- **Formats.** VP8 lossy, VP8L lossless, ALPH transparency and animation. ICC / EXIF / XMP payloads are
  preserved. Output is non-premultiplied RGBA8, byte-exact against `dwebp` / `anim_dump`. Encoding is
  not supported.
- **Animation.** `WebpAnimationDecoder` streams full-canvas frames through one canvas and supports random
  seeking. `WebpDecoder.DecodeAnimation` materializes every frame, up to
  `DefaultMaximumAnimationPixels` (canvas × frames, 2^28) unless the caller passes a limit. Each returned
  frame is a full-canvas copy, so without that limit a 3 KB file of one-pixel frames could ask for 4 GiB.
- **Facade.** `WebpImageDecoder` registers `RIFF....WEBP` with `ImageCodecs`. Lossy, lossless and the
  first frame of an animation decode through it.
- **Limits.** Canvases above 67,108,864 pixels are rejected before any raster is allocated. A still
  `VP8X` canvas that disagrees with its bitstream is refused, as libwebp refuses it. The residual cost
  at the limits is measured in `CLAUDE.md`: 1.25 GiB for `DecodeAnimation` at its default limit, and
  512 MiB for `Decode` of an 8192x8192 animation.

## 3.18

`SharpAstro.Png` decodes into the samples and nothing else.

- **`PngReader.Decode` allocates the image once.** It copied every IDAT payload out of the input,
  concatenated the copies, copied that again to wrap it in a stream, inflated into a growing
  `MemoryStream`, copied that out, and unfiltered the copy into a new array. Now the IDAT payloads are
  read where they lie in the input, each row is inflated straight into its place in the result, and
  unfiltered there against the row above (`PngPredictor.UnfilterRow`, internal). A 5100x6600 RGB page
  allocated 514.8 MB to decode and allocates 101.0 MB, its samples; the time is unchanged
  (1.04-1.36 s before, 1.04-1.24 s after, alternated).
- A stream a row short, or running past the last row, is refused as before, with the same
  `InvalidDataException`.

## 3.17

`SharpAstro.Png` reads a PNG into an RGBA8 array in one call (#32).

- **`PngImageDecoder.TryDecodeRgba8(data, out rgba, out width, out height)`** is the reading half
  `PngWriter.Encode(rgba, w, h)` lacked. Callers no longer chain `TryReadInfo`, an allocation and
  `TryDecodeIntoRgba8`, and need not know the size up front. The array is fresh, exactly
  `width * height * 4` bytes and referenced by nothing else, so it can be adopted rather than copied
  (DIR.Lib 11.27's `RgbaImage(width, height, pixels)`). An 8-bit RGBA file's decoded samples are
  returned as they are, with no expansion pass; other colour types, indexed included, expand once.
  It refuses what `TryDecodeIntoRgba8` refuses (cICP PQ/HLG), and returns false rather than throwing
  on a stream the reader cannot decode (Adam7 interlace, sub-byte depths, corrupt data).
- **`PngReader.TryDecode(data, out PngImage? image)`** is `Decode` without the exceptions, and the shared
  first step of every `PngImageDecoder` entry point. It passes cICP PQ/HLG files through untouched: the
  refusal belongs to the RGBA8 projections, so a later float projection starts from it.
- **Fix:** `TryDecodeIntoRgba8` threw `NotSupportedException` on an Adam7 or sub-byte-depth PNG instead of
  returning false. It now goes through `PngReader.TryDecode` like the rest.
- It returns an array, not DIR.Lib's `RgbaImage`, as #32 first asked: DIR.Lib depends on
  `SharpAstro.Fonts`, which depends on `SharpAstro.Png`, so a reference back would be a package cycle.

## 3.16

`SharpAstro.Jpeg2000` gets **faster, decodes at reduced resolution, and joins the facade.**

- **Faster.** On a photo-like 2048x1536 RGB image, against 3.15, alternating runs: lossless 5/3
  1750 → 1115 ms and 291 → 100 MB allocated; lossy 9/7 548 → 276 ms and 187 → 100 MB. The decoded
  samples are byte-identical. Tier-1 keeps a packed flags word per coefficient, so contexts are table
  lookups, and shares one state across code-blocks; the inverse wavelet filters columns a row at a
  time, vectorised, without per-line allocation.
- **Reduced resolution (rung 5).** `Jpeg2000Decoder.Decode(data, reduce)` leaves out the `reduce`
  finest resolution levels, which are never entropy-decoded, and `ReductionFor(width, height,
  minLongEdge)` picks the reduction for a wanted size. It is `opj_decompress -r` and matches it
  (exactly for 5/3, within 1 for 9/7). The 2048x1536 lossless image decodes in 488 / 174 / 79 ms
  at reductions 1 / 2 / 3.
- **Facade.** `Jpeg2000ImageDecoder` registers raw J2K and JP2 with `ImageCodecs`: one component as
  grey, three as RGB, ICC profiles passed through, samples scaled to fill UInt8 or UInt16. Two or
  four components and sYCC are refused rather than presented in the wrong colours.

**Public API additions:** `Jpeg2000Decoder.Decode(ReadOnlySpan<byte>, int)`,
`Jpeg2000Decoder.ReductionFor`, `Jpeg2000Decoder.ReadInfo` with `Jpeg2000Info` (size, components,
depth, the levels a reduction can leave out, the JP2 colour, and `SizeAt(reduce)`, all from the
headers, so a caller can price a decode before running it), `Jpeg2000ImageDecoder`. Nothing removed
or changed.

## 3.15

`SharpAstro.Jpeg2000` **decodes what real PDFs carry.** Rung 1 decoded one component in one layer,
and a probe over 235 PDFs found six `/JPXDecode` images, none of them inside that. All six decode
now: the four lossless ones exactly as `opj_decompress` does, the two lossy ones within 1 of it in
every sample.

- **Several components**, of one precision, interleaved in `Jpeg2000Image.Samples` with
  `Components` saying how many. `ToGray8` refuses more than one; `To8Bit` takes any number.
- **Quality layers**, brought forward from rung 3 because every real image had them. Tag-tree state
  carries across layers, and three layered fixtures now catch it when it does not (hazard 5, which
  rung 1's corpus could not see).
- **COC and QCC** in the main header, applied per component.
- **RCT and ICT**, between the wavelet and the level shift.
- **The 9/7 wavelet** in floats, with scalar dequantisation, expounded or derived, and coefficients
  reconstructed at the middle of their interval (T.800 E.1.1.2). The 5/3 path needed that rule too:
  one real image's last layer was truncated, and without it 1,007 samples came out one off.
- **The JP2 file format.** `Decode` takes a JP2 file as well as a raw codestream (`IsJp2` tells
  them apart) and reports the first colour specification on `Jpeg2000Image.Colour` without applying
  it, since a PDF's `/ColorSpace`, when present, overrides it (ISO 32000-2 8.9.5). Palette,
  component-mapping and channel-definition boxes are refused by name.

The 9/7 tests assert a tolerance measured against OpenJPEG rather than one from T.803: every sample
within 1, at most 1% differing (the fixtures reach 0.32%, the real images 0.15%). They live in a
file of their own, apart from the exact assertions.

**Small public API change:** `Jpeg2000Image` gained `Components` (defaulting to 1, so the old
constructor call still compiles) and `Colour`, and `ToGray8` now throws on a multi-component image
rather than returning something that is not one.

Still refused: tiles, precincts, the other progression orders, POC/PPM/PPT/SOP/EPH, code-block
style flags, subsampling, mixed precisions, signed components. Still not registered with the
`SharpAstro.Codecs` facade: mapping a JP2 colour onto `ColorEncoding` is its own change.

## 3.14

`SharpAstro.Png` can **encode across cores**, via `PngWriteOptions.ParallelFragments`. Deflate is
inherently serial and was the largest single cost in a big encode, so the only way to move it is to
run several of it: each fragment is ended with a SYNC FLUSH rather than a final block, which leaves
it byte-aligned and open-ended, so independently compressed fragments CONCATENATE into one perfectly
ordinary deflate stream. No reader needs to know; there is nothing unusual in the result.

Row filtering is split along the same seams, and that is what makes the whole encode scale instead of
just its compression. A PNG row is predicted from the UNFILTERED row above it, so a band depends on
the source image and not on anything the band before it produced -- no state, no ordering, one
re-read source row at each seam. It is a property of the format rather than an arrangement here.

31.3 MP of 16-bit RGB, same 96 MB file at every setting:

| fragments | time |
|---|---|
| 1 (default) | 5013 ms |
| 4 | 1718 ms |
| 8 | 968 ms |
| 12 | 825 ms |

**The count is the caller's and deliberately not derived from `Environment.ProcessorCount`**, because
a fragment can only back-reference its own data: output is deterministic for a given count and
differs between counts, so deriving it from the machine would make a file's bytes depend on which
machine wrote it, and no golden-file test could survive that. Asking for more fragments than there
are cores is free, so a fixed 8 gets most of the benefit on a big machine and byte-identical output
on a small one. `1` remains the default and remains byte-for-byte the old encoder.

The costs are a join's worth of unexploited redundancy (+0.1% size at 24 fragments) and holding the
compressed fragments in memory while they are assembled, about doubling peak footprint. A request
larger than the image can carry is reduced silently rather than refused.

`PngWriterParallelDeflateTests` pins this by MEANING rather than by bytes, since there are no bytes to
compare against. Each of the three ways the construction fails silently has its own case, because
each produces a file that looks entirely plausible until read: a fragment disposed rather than flushed
carries a final block and truncates the image at the first join; a missing terminating block leaves
the stream unfinished; and a mis-combined Adler-32 sails past our own reader, which does not check it.

`SharpAstro.Png`'s **writer can emit RGB (colour type 2)**, and its 16-bit paths no longer copy the
whole image to swap it. The reader has accepted colour type 2 since it was written; the writer could
only produce 4 and 6, so an opaque render paid for an alpha plane that was a constant `0xFF(FF)` all
the way through filtering, scoring, deflate and the file on disk.

Two ways in, because there are two kinds of caller. `PngWriter.EncodeRgb8` / `EncodeRgb16` take
packed three-channel input. `PngWriteOptions.DiscardAlpha` takes the RGBA a renderer already has and
drops the fourth channel during the per-row gather, so no repacking pass is needed to reach the same
file -- and it IS the same file, byte for byte, which is what `PngWriterRgbTests` pins.

**The whole-image byte-swap buffer is gone.** The 16-bit entry points used to hand the IDAT writer a
second copy of the picture, big-endian, built up front: 250 MB for a 31.3 MP RGBA16 frame, allocated
so it could be read exactly once, sequentially, and dropped. Rows are gathered and swapped one at a
time now, out of a pooled scratch buffer, which is also where dropping alpha becomes free.

**The filter score is computed while filtering, and without a branch.** Row selection used to filter
all five candidates and then re-read all five to total them; worse, it totalled them with
`s < 0 ? -s : s`, a data-dependent branch over essentially unpredictable bytes. `FilterRow` returns
its own score now, computed branchlessly. The branch was the larger half of that by some way.

`PngWriteOptions.CompressionLevel` exposes the deflate level, defaulting to `Optimal` exactly as
before. It is offered rather than re-defaulted because the trade belongs to the caller: an
interactive "save this frame" wants the seconds back, an archival write does not.

Measured on a 31.3 MP synthetic frame (smooth sky, 4000 stars, a noise floor -- random bytes would
have flattered every one of these changes, being incompressible):

| | time | file | allocated |
|---|---|---|---|
| RGBA16, 3.13 | 6462 ms | 107 MB | 603 MB |
| RGBA16, 3.14 (byte-identical output) | 5186 ms | 107 MB | 364 MB |
| RGB16 via `DiscardAlpha` | 4551 ms | 96 MB | 354 MB |
| RGB16 + `CompressionLevel.Fastest` | 3216 ms | 135 MB | 649 MB |

**What did NOT change, having been measured and rejected: the adaptive filter search.** On that
synthetic frame a fixed `Up` filter is 36% faster AND 5% smaller than the five-way minsum search,
which reads as a clear win and is not one -- on a real 9 MP display raster the search gives the
smallest file of any strategy at both depths (10.4 MB against 11.1-11.6 fixed at 8-bit; 12.2 against
12.9-13.5 at 16-bit). The synthetic scene's noise floor is what inverts it. A filter default is not
something to change on one image, and certainly not on a generated one.

## 3.13

`SharpAstro.Tiff` **reads tiled pages**. `TiffLayout.Tiled` had been write-only: the writer could
emit a TIFF this package could not open, which made a tiled export a one-way door and put every
tiled file from any other tool out of reach. `TiffReader` now decodes
`TileWidth`/`TileLength`/`TileOffsets`/`TileByteCounts`, and `TiffPage.TileWidth` / `TileHeight`
report which layout the file used (zero on a stripped page, where `RowsPerStrip` is the meaningful
one).

A tile holds part of a row while the sink's unit is whole rows, so the reader assembles one ROW of
tiles into a band and hands it over exactly as it hands over a strip. One contract for both layouts:
`Read`, `ReadInto` and `TiffImageDecoder` take a tiled page with no caller-visible difference. The
cost is one extra sequential pass over the image, which is the price of that contract; the
zero-copy hand-over of an uncompressed page stays a strip-only promise and now says so.

Strips and tiles are exclusive (TIFF 6.0 p.68), so a page carrying both sets of tags is refused
rather than read as whichever kind the reader happens to look for first, and a tile list too short
to cover the page is refused rather than decoded into a part-blank raster.

**The predictor is the trap this path is built around.** Horizontal differencing restarts at every
row of every TILE, and a tile's row is `TileWidth` wide, not the image's -- invert it at image width
and the picture decodes with no error, correct down its first tile column and drifting across the
rest. Nothing this package writes could catch that, because `TiffWriter` emits no predictor at all,
so the regression fixture is written by **libtiff** with Predictor 2 on and a width that is not a
multiple of the tile width. A round trip could not be the whole test either: writer and reader agree
about tile order by construction, so a consistent transpose would survive one. `TiffTiledReadTests`
therefore checks three independent things -- tiled and stripped writes of one raster decode
identically, a libtiff-written file reads pixel for pixel, and a tiled decode equals the PNG of the
same pixels, which is the golden-comparison shape the read path was wanted for.

Both buffers (the tile scratch and the band) are rented once per page rather than per tile, and both
are sized off `min(TileHeight, Height)`, so a page declaring a tile taller than itself sizes them
from the picture rather than from the declaration and the padding rows below the image are never
decoded.

## 3.12

**New package: `SharpAstro.Jpeg2000`** — a pure-managed, clean-room JPEG 2000 (ITU-T T.800 /
ISO/IEC 15444-1, **Part 1**) decoder, aimed at PDF's `/JPXDecode` filter. This is rung 1 of the five
in [`roadmap/jpx.md`](roadmap/jpx.md), and rung 1 here is unusually large on purpose: JPEG 2000 has
no early pipeline stage that decodes anything on its own, so the rungs stage along *feature* axes
rather than pipeline stages. Rung 1 is the whole pipeline — Annex A markers, tier-2 packet headers
with tag trees, tier-1 EBCOT over the Annex D context tables, the reversible 5/3 inverse DWT, and
the DC level shift — for the simplest legal configuration.

**Envelope:** one 8-to-16-bit unsigned component, one tile, one tile-part, one quality layer,
maximal precincts, LRCP, reversible 5/3, raw J2K. Everything outside it throws
`NotSupportedException` naming the feature **and the rung that owns it** — multiple components,
tiles or layers, the 9/7 irreversible filter and quantisation, COC/QCC/POC/PPM/PPT/SOP/EPH, custom
precincts, code-block style flags, RGN/MAXSHIFT, subsampling, signed components. Never a
plausible-looking wrong raster.

**Not registered with the `SharpAstro.Codecs` facade**, deliberately. Unlike JBIG2 it would fit
perfectly — JP2 and raw J2K both have magic bytes — but the facade would then advertise JPEG 2000
support for a format only this narrow slice of which decodes. Registration lands with colour at
rung 2. Use `Jpeg2000Decoder.Decode` directly until then.

**The reversible path is exact, and is asserted exact.** A lossless 5/3 codestream reconstructs its
encoder's input byte for byte, so each committed `Fixtures/jpeg2000/<name>.pgm` *is* the expected
output for the `<name>.j2k` beside it: 13 fixtures, byte equality, no tolerance and no oracle
process at test time. `Oracle/jpeg2000/make-fixtures.sh` verifies that claim with `opj_decompress`
per fixture before it will commit a pair. When rung 2's 9/7 path arrives it needs a tolerance from
T.803 — that tolerance must not be allowed to leak back over these cases, because an exact-match
test on the reversible path is the sharpest tool this format offers.

The suite was then **mutation-checked**, and all seven deliberate bugs were caught: dropped sign XOR
bit, raster scan instead of 4-row stripes, T.88's context initialisation instead of T.800's, HL
reading the LL/LH table unswapped, no `0xFF` bit-stuffing, truncation instead of floor in the
lifting steps, HOR/VER filter order swapped. An eighth was a control and behaved as predicted:
rebuilding the tag trees per packet is **not** caught, because tag-tree state spans quality layers
and this rung has one. Recorded rather than papered over — rung 3 needs a multi-layer fixture for it.

**Hardened at rung 1 rather than in a follow-up release**, which is the mistake `SharpAstro.Jbig2`
had to correct in 3.8. Declared geometry is charged against a 2^28-sample-per-tile-component
ceiling, a 2^22 code-block ceiling and a total budget scaled to the declared image, all *before*
anything is allocated — because T.800's MQ decoder, exactly like T.88's, reads every byte past the
end of its data as `0xFF` for ever, so running out of input is not a backstop. The limit tests found
a real overflow while being written: the tile-count ceiling division wrapped for an image declaring
an extent near `int.MaxValue`, so a decompression bomb was refused for the wrong reason and with the
wrong exception type.

**`MqDecoder` relocated to `SharpAstro.Codecs.Abstractions`** (still `internal`, now with
`InternalsVisibleTo` for `SharpAstro.Jbig2` and `SharpAstro.Jpeg2000`). T.88 Annex E and T.800
Annex C specify the same arithmetic coder with the same `Qe` table, and two copies could only drift;
`InternalsVisibleTo` cannot cross two shipping packages, and every codec already depends on the
abstractions package, so this adds no dependency edge. **No behaviour change to `SharpAstro.Jbig2`**
— the T.88 Annex H.2 conformance vector still pins the same table in both directions. The coder is
shared but its *initialisation* is not: T.800 Table D.7 seeds three of its nineteen contexts away
from zero where T.88 starts all of them at zero.

**A fourth CI oracle: OpenJPEG.** `Oracle/jpeg2000/fetch.sh` downloads the pinned v2.5.4 release
build, verified by SHA-256, and CI runs it — so `REQUIRE_ORACLES=1` now covers jbig2dec, jxrlib,
jpegenc and OpenJPEG with none able to go silently missing. It is the only oracle here that is
downloaded rather than compiled: OpenJPEG wants CMake, and upstream publishes official builds for
both platforms that matter, so the dev box and CI run the *same bytes* rather than merely the same
source. `apt-get install libopenjp2-tools` was rejected on evidence — it is 2.4.0 on jammy and 2.5.x
on noble, so the two would have quietly disagreed about what the reference is.

Also fixed: `Jbig2Oracle` resolved `wsl.exe -- jbig2dec` as *available* on a machine with no
jbig2dec in WSL, because it probed by searching the combined output for the tool's own name and a
shell says `jbig2dec: command not found`. The substring test matched the very message proving the
tool was absent, turning 75 honest skips into red failures. It checks the exit code first now.

## 3.11

`SharpAstro.Tiff` gains a streaming read: `TiffReader.ReadInto<TSink>(span, ref sink)` hands each
page's metadata over before any pixels are decoded, then each strip's samples, instead of returning
one assembled raster. A caller converting those bytes into its own representation no longer holds
both at once -- 354 MiB of intermediate for a 13228x9354 RGB page.

`Read` is now that same machinery with a sink that concatenates, so there is one decode path and the
existing round-trip suite covers it. `Read`'s behaviour is unchanged.

An uncompressed page that needs no normalisation (no endian swap, `Predictor.None`) is handed over as
a slice of the input, with nothing copied and no scratch rented. That is the case worth having: for
an uncompressed page the decode is a memcpy, so it previously cost a file buffer plus a raster for
bytes already in the required layout. Read from a memory-mapped file through the sink, neither
exists. Since writers emit `II` and hosts are little-endian, no swap is needed at any bit depth in
practice, so 16- and 32-bit uncompressed pages take that path too.

## 3.10

- **`SharpAstro.Tiff` reads LZW (compression 5)**, the other compression a real-world TIFF is likely
  to arrive in -- it is Photoshop's own default, paired with horizontal differencing. Codes are packed
  MSB-first (GIF's LZW packs them LSB-first) and the code width grows on the *early change* schedule,
  stepping up one code before each power of two. Both quirks decode plausibly for a few hundred codes
  and then turn to noise, so getting either wrong yields a picture that starts correct and degrades
  partway down rather than an error. Validated against a real Photoshop-written 16-bit RGB file whose
  2,160,000 bytes match an independent implementation exactly, and round-tripped across every width
  boundary in `TiffLzwTests`. Composes with the predictor below rather than implying it.

## 3.9

- **`SharpAstro.Tiff` applies Predictor 2** (horizontal differencing, tag 317) on read. A ZIP/Deflate
  TIFF written with a predictor stores the row *derivative*, so decoding without one produced a
  structure map rather than the image: 7 of 15 files in a real corpus. Applied after the endian swap,
  since the differencing is per sample, not per byte. **Predictor 3** (floating-point) is refused
  explicitly rather than decoded wrongly.
- Per-strip allocation removed from the read path: strip scratch comes from `ArrayPool<byte>` and the
  destination is pre-sized. Note the ordering this exposed -- `MemoryStream.SetLength` **zero-fills on
  growth**, so it must be called before the strip is copied in, never after; the reverse wipes the
  tail of every strip and is data-dependent enough to pass a smooth test fixture.

## 3.8

- **`SharpAstro.Jbig2` resource limits.** Not foldable into 3.7: the shipped 3.7.651 decoder accepts
  decompression bombs. A region's declared size is attacker-chosen and T.88's MQ decoder never runs
  dry (E.3.4 reads past the end of the data as `0xFF`), so 82 bytes could demand 2 GiB and 20+ seconds
  of CPU, and two symbol-dictionary loops could spin for ever on flat memory. Adds a per-bitmap pixel
  ceiling, a decode budget scaled to the caller's page, and progress guards on both loops.

## 3.7

- **New package `SharpAstro.Jbig2`** -- clean-room ITU-T T.88, for PDF's `/JBIG2Decode`. While 3.7 was
  unshipped it grew from its first rung to every region type T.88 defines (generic + MMR/T.6,
  refinement, symbol dictionary + text region, pattern dictionary + halftone); that all landed in the
  first 3.7, which shipped as 3.7.651, so no further bump was needed.

## 3.6

- **Baseline JPEG encoder** (`JpegEncoder`, a byte-exact `stb_image_write` port) joins
  `SharpAstro.Jpeg`.

## 3.5

- `ColorEncoding` / `ToFloats` plus the TIFF / JXR / EXR / JXL facade adapters. That work first shipped
  as **3.4.49** because only the csprojs were bumped and not the version variable -- the failure that
  motivated collapsing the number to one place.
- **New package `SharpAstro.Jpeg.GainMap`** (Ultra HDR gain-map read/write) joins the family.

## 3.3

- **New package `SharpAstro.Jxl`** -- clean-room JPEG XL: lossless Modular plus lossy VarDCT.

## 3.2

- **New package `SharpAstro.Exr`** -- OpenEXR read + write.

## 3.1

- **Break:** `SharpAstro.Png`'s `CicpChunk` positional arguments switch from raw bytes to H.273 enums.
- `SharpAstro.Color.Icc` gains the `IccProfiles.WithCicp` helper.

## 3.0

- **Break:** `SharpAstro.Tiff`'s `IccProfile` API moves from `byte[]?` to `ReadOnlyMemory<byte>`.
