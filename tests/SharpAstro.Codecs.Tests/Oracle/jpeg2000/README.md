# JPEG 2000 oracle — OpenJPEG's `opj_compress` / `opj_decompress`

The reference implementation `SharpAstro.Jpeg2000` is checked against. Two
scripts here:

| Script | What it does | When you run it |
|---|---|---|
| `fetch.sh` | Downloads the pinned OpenJPEG release build into `dist/` (git-ignored) and proves it runs. | Once per clone; CI runs it every build. |
| `make-fixtures.sh` | Regenerates the fixtures (`Fixtures/jpeg2000*`, the tiled folders included) and verifies each lossless pair. | Only when adding or changing fixtures. |

`make-fixtures.sh` also runs `splice-tiles.py`, which writes the tiled codestreams `opj_compress` cannot (tiles with
their own COD, COC, QCD or QCC, tile-parts interleaved between tiles) from ones it can.

## Licence: binary yes, source no

OpenJPEG is **BSD-2**, which is permissive but *notice-retaining*, and this repo
is Unlicense (public domain). Notice-retaining code cannot be relicensed into
it, so `openjpeg`'s C is **not** a port source — the decoder is clean-room from
ITU-T T.800. Running `opj_decompress` is not linking to it and its output is
just pixels, so as an oracle binary it is fine. Exactly the line already drawn
around jbig2dec (AGPL), jbig2enc (Apache-2.0) and libjpeg's `jidctred.c`.

## Why this one downloads instead of building

`Oracle/build.sh` (jxrlib) and `Oracle/jpegenc/build.sh` (stb) both compile from
source with clang. This one does not, and the reason is not laziness: OpenJPEG
wants CMake, and upstream publishes official per-platform builds covering both
platforms that matter here (Windows x64 dev box, `ubuntu-latest` CI). A verified
download is less machinery *and* a stronger guarantee — dev box and CI run the
same **bytes**, where two local CMake builds would only share the same source.

The version and both archive SHA-256s are pinned in `fetch.sh`, for the reason
`JXRLIB_COMMIT` and `STB_SHA256` are pinned: an oracle upstream can move is an
oracle that can redefine "correct" underneath a green build.

`apt-get install libopenjp2-tools` was the roadmap's guess and was rejected on
this evidence: it is OpenJPEG **2.4.0** on jammy and 2.5.x on noble, so the dev
box and CI would silently disagree about what the reference is.

## Probe results — what the tools actually do

Hazard 7 in `roadmap/jpx.md` says to check the oracle's output conventions
rather than assume them, because the JBIG2 work lost time to ImageMagick's
photometric tag. Checked, on `v2.5.4`:

- **`opj_decompress` picks its writer from the output file extension.** `.pgm`
  for one component, `.ppm` for three; `PBM|PGM|PPM|PNM|PAM|PGX|PNG|BMP|TIF|RAW|YUV|RAWL|TGA`
  are all accepted.
- **It stamps a comment line into the PNM header** — `P5\n#OpenJPEG-2.5.4\n…`.
  So a decoded `.pgm` is *never* byte-identical to the source `.pgm` even when
  every pixel matches. Compare parsed payloads, not files. Both the fixture
  script and `OpenJpegOracle` skip `#` comments when tokenising, and the
  version in that comment is why a committed *expected* PNM would have been a
  bad idea.
- **Above 8 bits it writes 16-bit big-endian samples** with `maxval 65535`,
  which is the PNM spec's own byte order. Round-trips exactly.
- **Reversible (5/3) really is exact**, verified per fixture rather than
  assumed: source payload and decoded payload are equal byte-for-byte at 8 and
  16 bits, greyscale and RGB.
- **`opj_compress` turns RCT on by itself** for three components (`COD` SGcod
  MCT byte = `01`) when the transform is reversible. Rung 2's problem, noted
  here so it is not a surprise.
- **`-h` exits non-zero.** It is the usage path. Any availability probe that
  pipes it under `set -o pipefail`, or that gates on exit code alone, gets the
  wrong answer.

## The fixtures need no oracle at test time

This is the payoff, and it is a better position than JBIG2 got. A reversible
codestream decodes to its source raster **exactly**, so the committed `.pgm`
*is* the expected output: the test asserts byte equality, with no tolerance and
no subprocess. `make-fixtures.sh` verifies that claim with `opj_decompress`
before it will commit a pair, so a fixture that is somehow not lossless is
refused rather than baked in as a wrong answer.

The live oracle stays for what committed bytes cannot cover — chiefly the lossy
9/7 path, whose expected output is not the input and is only ever "whatever
OpenJPEG computes", and which therefore needs a tolerance sourced from T.803
rather than invented. Keep those two assertions apart: **an exact-match test on
the reversible path is the sharpest tool this format offers, and a global
tolerance throws it away.**

## The tiled fixtures

`Fixtures/jpeg2000-tiles/` holds lossless codestreams of more than one tile or tile-part, each with its source beside
it, asserted exactly. `Fixtures/jpeg2000-tiles-lossy/` holds 9/7 ones, compared with `opj_decompress` at run time
within the tolerance below.

## The fixture matrix

Everything in `Fixtures/jpeg2000/` is lossless — 8-bit unsigned components, one
tile, maximal precincts, LRCP, reversible 5/3 — and varies one thing the
decoder must get right. The first block is rung 1's: one component, one layer,
raw J2K.

| Fixture | Varies | Why it earns its place |
|---|---|---|
| `nodwt-struct32`, `nodwt-noise32` | `-n 1` (zero decomposition levels) | No DWT at all, so a failure is tier-1 or tier-2 and *cannot* be the wavelet. Debug against these first. |
| `dwt1-struct32`, `dwt5-struct64` | `-n 2`, default `-n 6` | Bisects DWT depth once the no-DWT case passes. |
| `flat64` | constant image | No code-block is ever included in a packet. A decoder written only against busy images gets this wrong. |
| `ramp64` | smooth gradient | Where a dropped sign-XOR bit (hazard 4) is visible; on detail it is not. |
| `noise64` | dense high frequency | Every coding pass on every bit-plane. |
| `cblk16-noise64`, `cblk4-struct64` | `-b 16,16`, `-b 4,4` | A *grid* of code-blocks per subband, which is what makes tag trees and inclusion signalling do real work. At the default 64x64 there is one per subband and the tag tree is trivial. |
| `odd37x23`, `odd5x64`, `odd64x5` | non-aligned dimensions | Partial code-blocks, odd-length lifting, and subband sizes that are not a plain halving. |
| `odd1x1` | 1x1 | The degenerate limit. |
| `rgb-struct64`, `rgb-noise64`, `rgb-odd37x23` | three components (`.ppm`) | Rung 2's exact half: opj_compress applies RCT to three reversibly coded components by itself, so these pin RCT, and its integer floor, with no tolerance. |
| `rgb-nomct-struct64` | `-mct 0` | Three components and no transform: each must decode on its own, and a QCC patched onto one of them must change it alone. |
| `layers3-noise64`, `layers3-struct64` | `-r 40,10,1 -b 16,16`, `-r 20,5,1 -b 8,8` | Several quality layers over a grid of code-blocks, ending lossless. Hazard 5: rebuilding the tag trees per packet fails these, where rung 1's corpus could not tell. |
| `rgb-layers2-struct64` | RGB, `-r 10,1 -b 16,16` | The shape of the four lossless images measured in real PDFs: RCT and two layers. |
| `jp2-rgb-struct64.jp2`, `jp2-gray-struct64.jp2` | `.jp2` output | The JP2 file format around a lossless codestream, with an enumerated `colr` box: sRGB, greyscale. |
| `deep12-ramp64` | a PGM with maxval 4095 | Twelve bits, which the facade has to scale into its 16-bit format. |

`Fixtures/jpeg2000-raw/cmyk16.j2k` has four components, which no PNM carries, so
its source is the planar `cmyk16.raw` opj_compress read (`-F 16,16,4,8,u -mct 0`),
verified lossless the same way. It is what the facade refuses (an extra channel
that could be alpha or black) and the decoder reads exactly.

`Fixtures/jpeg2000-lossy/` holds codestreams with no committed expected output,
because their expected output is not their source. Their tests decode them with
`opj_decompress` at run time.

| Fixture | Varies | Asserted |
|---|---|---|
| `lossy53-struct64`, `lossy53-rgb-layers2` | 5/3 with a rate (`-r 6`; `-r 20,6`) | **Exactly**, since nothing irrational happens on the 5/3 path. Pins T.800 E.1.1.2's midpoint reconstruction of coefficients whose low bits were cut. |
| `lossy97-struct64`, `lossy97-noise64`, `lossy97-odd37x23` | `-I` (9/7), one component | Within the measured tolerance: every sample within 1, at most 1% differing. |
| `lossy97-rgb-struct64`, `lossy97-rgb-nomct-struct64` | `-I`, three components, with and without ICT | The same. |
| `lossy97-rgb-layers3` | `-I -r 40,20,8 -b 16,16` | The shape of the two 9/7 images measured in real PDFs: ICT and several layers. |
| `ia-addresssettingfo01miss-p1-crop512` | `-I -p RLCP -n 6 -b 64,64 -r 40`, QCC patched in | A 512x512 crop of the large IA scan (see below), within the same tolerance. |

Sources are regenerated by `gen-sources.py` from closed-form functions of
`(x, y)` and one fixed LCG — no library PRNG, no floating point — so a
regeneration on another machine or Python version reproduces the same bytes.

### Internet Archive scan (Codecs #112)

`Fixtures/jpeg2000-lossy/ia-addresssettingfo01miss-p1.jp2` (819x1359) and `...-p1-large.jp2` (2455x4076) are the two
JPXDecode streams of page 1 of the Internet Archive item `addresssettingfo01miss` ("An address, setting forth the
declaration of the immediate causes which induce and justify the secession of Mississippi from the Federal Union",
1861, public domain), taken byte for byte from the PDF by `extract-ia-scan.py` (`python -I extract-ia-scan.py
<source.pdf> <out-dir>`). Each is RLCP, one layer, ICT, 5 levels, 9/7, with a QCC, no SOP/EPH.
`Jpeg2000InternetArchiveScanTests` compares them with live `opj_decompress` within the 9/7 tolerance.

#### The 512x512 crop (Codecs #114)

`ia-addresssettingfo01miss-p1-crop512.jp2` (about 6 KB) is a CI-sized input with the large scan's features, for the decode
benchmark. Source: `...-p1-large.jp2` decoded by `opj_decompress` to a PPM, cropped to 512x512 at offset x=600, y=300 (the
"AN ADDRESS" title and the smear around it; pure python slicing in `make-fixtures.sh`), then

    opj_compress -i crop.ppm -o crop.jp2 -I -p RLCP -n 6 -b 64,64 -r 40

(`-n 6` is 5 levels, `-b 64,64` the original's code-block size; one tile, one layer, 2 guard bits and ICT are opj's defaults
with `-I`). `opj_compress` has no switch for a QCC, and the original carries one for each of components 1 and 2, so the script
patches two QCC markers into the main header after the QCD, restating the QCD's body (Lqcc = Lqcd + 1; they change nothing, so the crop does not test QCC handling, the real IA originals and the COC/QCC fixtures do) and growing the `jp2c`
box to match; `opj_decompress` still decodes the patched file (checked by the script). Regenerate with
`ONLY=ia-addresssettingfo01miss-p1-crop512 bash make-fixtures.sh`. Both originals are untouched.
