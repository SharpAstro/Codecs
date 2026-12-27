# Roadmap: JPEG 2000 (PDF's `/JPXDecode`)

> **Status: rungs 1, 2 and 5 shipped, rung 1 in 3.12, rung 2 in 3.15 and rung 5 in 3.16, with
> the two parts of rungs 3 and 4 that real PDFs need brought forward: quality layers, main-header
> COC/QCC, and the JP2 container without palette, component mapping or channel definition.** All
> six `/JPXDecode` images measured in real PDFs decode (see "What PDF files actually need"), at
> full or reduced resolution, and 3.16 registers the format with the `SharpAstro.Codecs` facade.
> **4.19 (Codecs #160) reads images in any number of tiles and tile-parts**, whole, reduced and by
> rows. Of rung 3, precincts, POC, PPM/PPT and SOP/EPH are left.
>
> This file was written on 2026-09-03 as an
> uncommitted working note, offering itself to be committed, folded into
> [`roadmap/pdf-codecs.md`](pdf-codecs.md) or deleted once the work started.
> The work started, so it is committed, and it is now kept current: the rung table
> below carries what landed, and the hazard list records which hazards the
> implementation actually met and which the tests are measurably blind to.
>
> The package is **`SharpAstro.Jpeg2000`**, not `SharpAstro.Jpx` — see "Open decisions"
> below, all four of which are now settled or narrowed.

## Where the gate actually stands

`roadmap/pdf-codecs.md` sets the gate as: JBIG2 shipped, **and** the PDF-embedded-stream
API shape has survived contact with a real consumer. The first half is met. The second is
not, and it is worth knowing precisely why, because closing it is small:

- The wiring exists. `PdfLibDocumentView`'s image path in drawboard/pdf-viewer calls
  `Jbig2ImageDecode.TryDecode` on the draw path, and `PDF.Lib` carries the out-of-band
  pieces (`PdfObjectResolver.GetJbig2Globals` into `ImageData.Jbig2Globals`). Since
  2026-10-07 the CPU thumbnail path calls it too, as `TryDecode(data, maxDim)`, which averages
  the decoded bits straight into the thumbnail rather than expanding them to full-size RGBA.
- No document has ever gone through it. `src/PDF.Lib.Tests/Assets/` holds no JBIG2
  fixture, and the only JBIG2 tests there are negative ones (non-JBIG2 bytes return null)
  plus a disk-cache round trip. So the API has been exercised by synthetic byte arrays
  and never by a scanned page.

**Closing it: put one real scanned JBIG2 PDF in `PDF.Lib.Tests/Assets/`.** That directory
auto-enrols into the render corpus, so the fixture pays for itself twice. It is hours of
work, and it is the only remaining evidence that the embedded-stream contract this whole
family now depends on is right.

> **Still open.** The note said to do this *before* JPEG 2000 rather than alongside it, and
> that is not what happened — rungs 0 and 1 landed first, by explicit decision, and this
> gate is recorded as open rather than quietly treated as closed. It lives in a different
> repository (`drawboard/pdf-viewer`) with a different commit identity, which is most of why
> it slipped. It is still worth doing before rung 4, which is where this decoder grows its
> own PDF entry point and would otherwise be the *second* unvalidated embedded-stream
> contract in the family.

> **Update 2026-10-07: real streams have now been through it, though not as a fixture.** Every
> JBIG2 image on the first six pages of the pdf-viewer's local corpus documents that use JBIG2
> decoded through `Jbig2ImageDecode.TryDecode`: five images in three documents (building
> drawings and a thesis), each 0.1 to 0.4 megapixels, marks and stamps rather than page scans.
> Those are client documents, so the committed fixture the gate asks for is still missing, and
> the gate stays open. What changed is that the contract has met real streams and held.

## What already exists and transfers

Four things are done that were open when JBIG2 started, and they are most of the reason
JPX is a smaller standing start than its LOC count suggests.

- **The MQ coder is built, and it is the right one.** T.88 Annex E and T.800 Annex C
  specify the same coder with the same `Qe` table, pinned to the published T.88 Annex H.2
  conformance vector in both directions. Its own comment used to say it was kept `internal`
  "until a second consumer"; JPEG 2000 is that consumer, so it now lives in
  **`SharpAstro.Codecs.Abstractions/MqDecoder.cs`**, shared by both codecs. See hazard 2:
  sharing the coder is not the same as sharing its initialisation.
- **The oracle pattern is established and CI-proven.** `tests/SharpAstro.Codecs.Tests/Oracle/`
  clones an upstream reference at a pinned commit and clang-builds it, with no CMake and
  no MSVC toolset (`build.sh` does this for jxrlib). Three sub-harnesses sit beside it
  already: `jbig2`, `jpegenc`, `probe`. `OracleGate` skips visibly when a binary is
  missing, and CI sets `REQUIRE_ORACLES=1` so a missing oracle reddens the build instead
  of quietly passing.
- **The licence question is settled.** Clean-room from ITU-T T.800. OpenJPEG is BSD-2, so
  it is a notice-retaining licence and cannot be a port source into an Unlicense repo,
  but `opj_compress` / `opj_decompress` are ideal oracle binaries. PDFium and pdf.js are
  the same: binaries yes, source no. The MQ patents expired long ago.
- **The API contract question does not recur.** It dominated JBIG2 planning and JPEG 2000
  is the easy case: JP2 and raw J2K both have magic bytes, so it *can* register in the
  `ImageCodecs` facade like any other codec. JP2 signature box
  `00 00 00 0C 6A 50 20 20 0D 0A 87 0A`; raw codestream SOC+SIZ `FF 4F FF 51`.
  (Rung 1 nonetheless does **not** register — being able to and being ready to are
  different questions, and a facade entry would advertise more than one rung delivers.)

## The thing that does not transfer: JBIG2's staging strategy

This is the most important paragraph here. JBIG2's rung 1 was "MQ decoder plus generic
region", and it decoded real PDFs on its own, because JBIG2's region types are genuinely
independent of one another. **JPEG 2000 has no such slice.** Producing a single correct
pixel requires marker parsing, tier-2 packet headers, tier-1 EBCOT block decoding, the
inverse DWT and the DC level shift, all working together. There is no ordering of the
pipeline stages in which an early stop produces an image.

So the rungs below stage along **feature axes, not pipeline stages**: rung 1 builds the
entire pipeline but only for the simplest legal configuration, and later rungs widen what
that pipeline accepts. Do not try to reproduce JBIG2's shape here. It leads to four rungs
that each decode nothing, with no way to tell which of them is wrong.

The practical consequence: rung 1 is large and its first passing end-to-end test comes
late. Budget for that, and lean harder on layer-1 component tests (below) than JBIG2
needed to, because they are the only signal available until the whole core closes.

## The rungs

Calibration against what this repo has actually shipped: `SharpAstro.Exif` 558 LOC,
`SharpAstro.Png` 1554, `SharpAstro.Jbig2` **3354** (against an estimate of 3300 to 4000
across its five rungs, so the estimating method here is calibrated), `SharpAstro.Jxr`
10949.

| Rung | Scope | Est. LOC | Actual |
|---|---|---|---|
| 0 | **Oracle and corpus, no decoder code.** Get `opj_decompress` and `opj_compress` running and committed fixtures generated, before a line of decoder exists. | ~150 (scripts + harness) | ✅ **~370** — `Oracle/jpeg2000/{fetch.sh,make-fixtures.sh,gen-sources.py,README.md}`, `OpenJpegOracle`, `Pnm`, 13 fixtures. Over estimate because the fixtures verify themselves lossless before committing, and because the README records the probe answers. |
| 1 | **The irreducible core, constrained.** Markers SOC/SIZ/COD/QCD/SOT/SOD/EOC; tier-2 for one tile, one quality layer, maximal precincts, LRCP, with tag trees; tier-1 EBCOT (three passes per bit-plane, the context tables, MQ); 5/3 reversible inverse DWT; DC level shift. Restricted to: single tile, single layer, no subsampling, one component, 8-bit unsigned, raw J2K with no JP2 box. | ~3000-4500 | ✅ **2400** — under estimate, and the reason is worth knowing: the constrained envelope removes more than it looks like. One tile, one layer and one precinct means no precinct iteration, no progression-order machinery and no cross-layer state, which is most of what makes tier-2 big. Rung 3 gets that back. 16-bit came free, so the envelope is 8-**to-16**-bit. |
| 2 | **Colour and the lossy path.** RCT and ICT component transforms, the 9/7 irreversible DWT, dequantisation from QCD (exponent/mantissa, guard bits), multiple components. Most JPX inside real PDFs is 9/7 plus ICT, so this is the rung that makes the package useful rather than merely correct. | ~800-1200 | ✅ **about 600**, in 3.15, of a 2400 → 3260 line package whose other 260 are rung 4's JP2 reader. Multiple components with one precision, RCT, ICT, the 9/7 wavelet in floats, expounded and derived quantization, and the midpoint reconstruction of E.1.1.2, which the reversible path turned out to need as well (see "What PDF files actually need"). Mixed precisions and subsampling are still refused. |
| 3 | **Tier-2 in full.** Multiple tiles and tile-parts, precincts, multiple quality layers, all five progression orders (LRCP/RLCP/RPCL/PCRL/CPRL), POC, packed headers (PPM/PPT), SOP/EPH, and the COC/QCC per-component overrides. This is where real encoder output stops resembling rung 1's constrained case. | ~1200-1800 | 🟡 **Partly, in 3.15**: multiple quality layers in LRCP, and COC/QCC in the main header, which is what real PDFs needed. **Tiles, tile-parts and the COD/COC/QCD/QCC of a tile's first tile-part header are read since 4.19** (Codecs #160), with fixtures from OpenJPEG. Custom precincts, POC, PPM/PPT and SOP/EPH are still refused, and a resolution that crosses a multiple of 32,768 (more than one default precinct) is refused by name. **The other four orders (RLCP, RPCL, PCRL, CPRL) shipped in 3.44** (Codecs #112), with OpenJPEG fixtures per order, and an Internet Archive scan (RLCP, 9/7, ICT, QCC) now decodes. |
| 4 | **JP2 container and the PDF rules.** Box parsing (`jP  `, `ftyp`, `jp2h` with `ihdr`/`colr`/`pclr`/`cmap`/`cdef`, `jp2c`), palette, channel definition and alpha. Then PDF's own two: `SMaskInData`, and the image dictionary's `/ColorSpace`, which when present makes the decoder ignore the JPEG 2000 colour specification (ISO 32000-2 8.9.5; this row used to say the codestream overrides the dictionary, which is backwards). | ~500-800 | 🟡 **Partly, in 3.15**: the boxes, with the first `colr` box reported on `Jpeg2000Image.Colour` and never applied. `pclr`, `cmap` and `cdef` are refused by name. The two PDF rules are the caller's, since only it holds the dictionary. |
| 5 | **Resolution-level decode (free 1/2^n LOD).** Stop tier-2 at resolution level *r* and run that many DWT levels. Mostly a matter of not doing work. | ~200-400 | ✅ **about 100**, in 3.16: `Decode(data, reduce)` and `ReductionFor`. Under estimate because rung 2 had already made the wavelet take a level count. Tier-2 does not stop early (the packet headers of the levels left out sit between the ones that matter in LRCP), but tier-1 and the wavelet never touch those levels, and their subbands get no storage. |

Refused, and say so in the package the way `SharpAstro.Jbig2` refuses SDHUFF: **encoding**
(a non-goal for the whole family), **ROI, the RGN marker and MAXSHIFT**, **JPEG 2000
part 2 (JPX proper, JPM)**, and **component bit depths above 16 or signed components**
until something asks. PDF requires only part 1. (A JPX *file* holding one Part 1 picture is
read since 3.41: the `jpx ` brand is accepted, while a Part 2 codestream (Rsiz bit 15), a colour
method beyond Part 1's two, and the boxes that compose a picture from several (`ftbl`, `cgrp`,
`opct`, `creg`, `comp`) are refused by name. One codestream header box (`jpch`) and one layer header
box (`jplh`) in front of the only codestream are passed over, unless they hold a box that changes the
picture; a second of either, or anything further that composes a picture, is refused.) Throw `NotSupportedException` naming the
feature rather than returning a plausible raster, which is the discipline that has held
across this repo.

Note the sum (about 5700 to 8700) lands below the 8 to 15k headline in
`roadmap/pdf-codecs.md`. The difference is the refusals above, mostly ROI and part 2. If
those come back, so does the headline number.

## What PDF files actually need (measured 2026-10-07)

`JpxCorpusProbe` in drawboard/pdf-viewer reads the codestream markers of every `/JPXDecode`
image on page 1 of a local corpus of 235 PDFs, without going through the decoder. It found six
images in two documents, a user's manual and a floor-plan set, from 306x263 to 381x540:

| | Manual (4 images) | Floor plans (2 images) |
|---|---|---|
| Container | bare codestream | JP2, `colr` sRGB, no palette or channel boxes |
| Components | 3, 8 bit | 3, 8 bit |
| Wavelet and component transform | **5/3 with RCT**, lossless | 9/7 with ICT |
| Quantization | none | expounded, with a QCC for each chroma component |
| Quality layers | 2 | 20 |
| Tiles, order, precincts | one tile, LRCP, maximal | one tile, LRCP, maximal |

> **Correction.** This section first said all six were 9/7. The probe read COD's code-block
> style byte, always 0 here, where the wavelet byte is, one byte later, so every image read as
> 9/7. `opj_dump` and the bytes themselves say four are 5/3. Fixed in the probe.

What followed from it, as built:

- **Neither half of rung 2 alone decodes any of them**, because every one has more than one
  quality layer. Nothing else of rung 3 appears: no tiles or tile-parts, no precincts, no other
  progression order, no POC, packed headers or SOP/EPH. So layers were pulled forward out of rung
  3, and the COC/QCC overrides with them, since the 9/7 pair carries a QCC per chroma component.
  Rebuilding the tag trees per packet, hazard 5, now fails all three layered fixtures.
- **Rung 2's exact half was worth more than it looked.** Components, RCT and layers decode the
  manual's four images, exactly as `opj_decompress` does, with no tolerance. Exact only once the
  decoder also put each coefficient whose low bits a layer cut off at the middle of the range
  those bits leave open (E.1.1.2's r = 1/2): the encoder had truncated the last layer of one
  image, and without the rule 1,007 of its 458,955 samples came out one below OpenJPEG's.
- **"Most JPX inside real PDFs is 9/7 plus ICT" is half true here**: two of six. The 9/7 pair
  decodes within 1 of `opj_decompress` in every sample, 0.05% and 0.15% of samples differing.
- **The JP2 container is on the critical path for one of the two documents**, and that document
  needs only the colour box, which says sRGB. A survey of the same kind in August (221 files)
  found four images, all bare codestreams.

## Rung 5 deserves a note

`roadmap/pdf-codecs.md` calls the LOD property "the single most attractive property of the
format" for the pdf-viewer use case, and it is right: resolution levels fall out of the
codestream structure, where `SharpAstro.Jpeg`'s scaled decode had to be bolted onto the
transform as DCT-domain decimation. But it is last in the table on purpose. Tier-2 already
iterates resolution levels for rung 3; rung 5 is the flag that makes it stop early, and
implementing it before tier-2 is complete means writing the iteration twice.

**A consumer is now waiting on it.** Since 2026-10-07 drawboard/pdf-viewer draws every sidebar
thumbnail on the CPU (its GPU thumbnail path wedged an Adreno driver), with images drawn at the
size the thumbnail needs: JPEG through `SharpAstro.Jpeg`'s scaled decode, raw samples read only
at the pixels kept, JBIG2 averaged into the thumbnail as it is decoded. JPX is the one format
still decoded whole there, so the viewer caps it at 16 megapixels a thumbnail and leaves a larger
image out. An entry point shaped like the JPEG one, `Decode(data, maxDim)` returning the size it
actually produced, is what would lift that cap.

With rungs 1 and 2 in, the reason for waiting has thinned: tier-2 now iterates every layer,
resolution and component, and of rung 3's iteration only precincts and the other orders remain.
It is still a separate change, and the images that have reached it so far are small enough that
the cap has not bitten.

> **Shipped in 3.16**, as `Decode(data, reduce)` (opj_decompress's `-r`) rather than
> `Decode(data, maxDim)`: the primitive is the level count, which is what the codestream knows and
> what the oracle takes, and `ReductionFor(width, height, minLongEdge)` turns a wanted size into
> one. The note's guess about tier-2 was half right. It cannot stop early, because in LRCP the
> packets of the levels left out are interleaved with the ones kept, and their headers must be read
> to be skipped; what it buys is that tier-1 and the wavelet never touch those levels. On a
> 2048x1536 lossless image that is 1110 ms in full and 488 / 174 / 79 ms at reductions 1 / 2 / 3,
> and the reduced decodes are identical to `opj_decompress -r` (within 1 on the 9/7 path). A test
> overwrites every coded byte of the finest level and checks a reduced decode does not notice,
> which no comparison of outputs could show.

## Validation plan

The repo's three-layer discipline (`CLAUDE.md`), with one change forced by the format and
one opportunity JBIG2 did not have.

1. **Golden-vector component tests.** T.800 ships worked examples; bake them in, the way
   the T.88 Annex H.2 sequence is baked in today. Spec-derived, so no licence
   contamination. This layer matters more here than it did for JBIG2, because it is the
   only signal that exists before rung 1's core closes. Target at minimum: the MQ context
   initialisation table, the tier-1 context assignment for each of the three passes, the
   tag-tree decoder, and one hand-computed 5/3 lifting row.
   → **Done, all four**, in `Jpeg2000ComponentTests`. One refinement learned in the doing:
   the context tests pin *which neighbours a context reads*, and deliberately not *what
   number it is given* — contexts are indices into adaptive slots that all start identical
   bar three, so a permutation of the numbering is invisible to the coded bytes. That is
   the JBIG2 template-numbering finding, transferred.
2. **Self round-trip is unavailable** (decode-only), so property tests on synthetic
   codestreams stand in, the `Jbig2StreamBuilder` / `LosslessJpegTests` pattern. Carry
   forward the caveat learned there: a synthetic builder that forms its contexts using the
   decoder's own code validates integration, scan order and the packet layer, and never
   validates the tables.
3. **Oracle pixel-match against `opj_decompress`.** Here is the change from JBIG2: that
   package's bilevel output allowed exact match with no tolerance, and JPEG 2000 does not —
   though rung 1 turned out to get the exact case for free, because a lossless codestream's
   expected output is the encoder's own input and needs no oracle at test time at all.
   **5/3 reversible is exact and must be asserted exact.** 9/7 irreversible is
   irrational-coefficient lifting, so it is a tolerance, and the tolerance should come
   from T.803 (part 4) conformance rather than being invented. Splitting the assertion
   this way is not a detail: an exact-match test on the reversible path is the sharpest
   tool available on this format, and burying it under a global tolerance throws it away.
   → **Split as planned, but the tolerance is measured, not from T.803**, which is not to
   hand. `Jpeg2000IrreversibleTests` asserts what OpenJPEG and this decoder were measured to
   agree to, and says so: every sample within 1, and at most 1% of samples differing, where
   the six 9/7 fixtures reach 0.32% and the two real 9/7 images 0.15%. The share is the half
   that has teeth. A wrong rounding rule or a missing reconstruction offset can stay inside
   a peak of 1 everywhere and still move a third of the samples. The lossy *reversible*
   fixtures are asserted exact against `opj_decompress`, since nothing irrational happens on
   that path.
4. **Foreign-encoder bytes, and this time they are plentiful.** JBIG2 was constrained by
   jbig2enc emitting only GBTEMPLATE 0 with nominal AT, which is why a fourth layer had
   to be invented out of libtiff. `opj_compress` has no such limit: it takes progression
   order (`-p`), tiles (`-t`), precincts (`-c`), code-block size (`-b`), decomposition
   levels (`-n`), quality layers (`-r`) and reversible/irreversible (`-I`) as options.
   Generate the matrix rather than hoping fixtures cover it. This is the single biggest
   validation advantage JPX has over JBIG2.

**Remember what the JBIG2 oracle actually taught**, because it applies directly. Breaking
a context template's bit *numbering* left jbig2dec still agreeing, while moving one
template *pixel coordinate* diverged immediately: contexts are only indices into adaptive
slots that all start identical, so a permutation is invisible. Expect the same here, and
design the tier-1 tests to pin which coefficients a context reads rather than what number
the context is given.

## Hazards, recorded before they cost a day each — and what they actually cost

Each was written down before rung 1 began. The verdicts are what happened.

1. **The MQ coder is shared; its initialisation is not.** T.800 uses 19 contexts with its
   own initial-index table (context 0 starts at index 4, RUNLENGTH at 3, UNIFORM at 46),
   which is not T.88's setup. Same `Qe` table, different starting state. Getting this
   wrong decodes the first code-block plausibly and then drifts, which is the worst
   possible failure signature.
   → **Paid off.** Implemented right first time *because* it was written down here, and
   now pinned by `Jpeg2000ComponentTests.MqTable_IsSharedBetweenT88AndT800`. The mutation
   check confirms the suite catches the T.88 initialisation: 12 fixtures fail.

2. **Decide where `MqDecoder` lives before rung 1, not during.**
   → **Settled first, as instructed.** It moved to `SharpAstro.Codecs.Abstractions`,
   `internal`, with `InternalsVisibleTo` for the two codec assemblies. The third option
   the note did not consider — a linked `<Compile Include>` into both csprojs — turns out
   to be worse than it looks: two assemblies would export the same type name to the test
   assembly, and CS0433 cannot be fixed by qualifying, only by `extern alias`.

3. **Code-block scan order is stripes of four rows, column-major within the stripe.**
   → **Paid off**, and the suite has teeth on it: forcing a raster scan fails 10 fixtures.

4. **Sign decoding needs a context and an XOR bit**, both from the same lookup.
   → **Paid off.** Dropping the XOR fails 11 fixtures. The `ramp64` fixture exists
   specifically because the note predicted this would be invisible on detail and obvious
   on a gradient.

5. **Tag trees are stateful across packets of the same precinct.** Re-initialising per
   packet decodes quality layer 0 correctly and everything after it wrongly, so a
   single-layer fixture cannot catch it.
   → **Confirmed exactly, by measurement.** Rebuilding the trees on every packet was
   introduced deliberately and **the entire corpus still passes**. This is the one hazard
   rung 1 is provably blind to. Rung 3 must add a multi-layer fixture *for this specific
   reason*, and must not treat multi-layer support as merely "more of the same".
   → **Closed when layers arrived, in 3.15.** Three layered fixtures, each over a grid of
   code-blocks so the trees have state to carry (`layers3-noise64`, `layers3-struct64`,
   `rgb-layers2-struct64`), and the same deliberate rebuild now fails all three. The rest of
   that change's mutation check: dropping later layers' segments, leaving out RCT, dividing
   instead of shifting in it, swapping its U and V, dropping the midpoint reconstruction,
   nesting the packets component-outside-resolution, and ignoring COC or QCC each fail the
   suite. For the 9/7 path: swapping K and 1/K, reconstructing at r = 0, the wrong band gain,
   ignoring the mantissa, swapping ICT's chroma coefficients, truncating instead of
   rounding, misordering the lifting steps, a margin of 2, and inverting the derived rule
   each fail it. Rounding halves away from zero rather than to even does not, and cannot be
   made to: float arithmetic all but never lands on an exact half.

6. **Harden from day one, not in a follow-up release.**
   → **Done at rung 1** (`Jpeg2000Limits`, `Jpeg2000SampleBudget`), and it earned its keep
   immediately: writing the limit tests exposed a genuine overflow in `SizMarker`'s
   tile-count ceiling division, which wrapped for a declared extent near `int.MaxValue` and
   so refused a decompression bomb for the wrong reason with the wrong exception type.
   The residual JBIG2 documents applies here mirrored: a raw J2K codestream carries its own
   dimensions, so the budget is anchored to what the stream declares. Rung 4's PDF entry
   point gets the tighter anchor, from the image dictionary.

7. **Probe the oracle's output format, do not assume it.**
   → **Paid off, and there was something to find.** `opj_decompress` stamps a comment line
   into the PNM header it writes (`P5\n#OpenJPEG-2.5.4\n…`), so a decoded `.pgm` is *never*
   byte-identical to the source `.pgm` even when every pixel matches — comparisons are on
   parsed payloads. Also: `-h` exits **non-zero** (it is the usage path), so an availability
   probe gating on the exit code alone reports a working oracle as missing, and one piping
   it under `set -o pipefail` fails outright. Full probe results are recorded beside the
   harness in `Oracle/jpeg2000/README.md`, as the note asked.

An eighth, not anticipated here, is worth adding for whoever writes the next oracle:
**never probe for a tool by searching its output for its own name.** A shell that cannot
find a program says `<name>: command not found`, so the substring test matches the very
message proving absence. This was found in the existing `Jbig2Oracle` while cloning its
pattern, and it had been turning 75 honest skips into red failures on any machine without
jbig2dec in WSL. Check the exit code first.

## Open decisions — all four now settled or narrowed

- **Package name.** → **`SharpAstro.Jpeg2000`.** The short-name convention (`Jxr`, `Jxl`,
  `Jbig2`) argued for `SharpAstro.Jpx`, and PDF's filter name agreed. The decider was that
  "JPX" *also* names Part 2, which is exactly what the package refuses: a package id naming
  the thing it does not do is a trap for whoever reads the NuGet listing rather than the
  csproj. Uglier, unambiguous, and it stays honest while Part 2 keeps not arriving. The
  reasoning is in the csproj, as the note asked.

- **Facade plus a PDF entry point, or facade alone.** → **Narrowed, not closed.** Rung 1
  registers with the facade *not at all*, which the note did not offer as an option: the
  facade would otherwise advertise JPEG 2000 support for a format only this slice of which
  decodes. Registration lands with colour at rung 2. The real question underneath — whether
  the decoder should *report* what the codestream said about colour rather than silently
  applying or ignoring it — is untouched and still must be settled before rung 4.
  → **Settled in 3.15: it reports.** The component transform, which is how the samples were
  coded, is undone; the JP2 `colr` box, which is what the samples mean, comes back on
  `Jpeg2000Image.Colour` and is applied by nobody here. PDF settles it the same way from the
  other side: when the image dictionary has a `/ColorSpace`, the JPEG 2000 colour
  specification is ignored (ISO 32000-2 8.9.5), so a decoder that applied it would be wrong for
  every such image. **Facade registration did not land with it**, and is now the only part of
  this decision left: the facade promises colour-signalled RGBA, and mapping `Jp2Colour` onto
  `ColorEncoding` (sYCC, ICC, a raw codestream that names no colour at all) deserves a change of
  its own rather than a corner of this one.
  → **Registered in 3.16**, for what the facade's contract can carry: one component as grey,
  three as RGB, a restricted ICC profile passed through, samples scaled to fill UInt8 or UInt16.
  Two or four components (alpha or black, and nothing to say which without `cdef`) and sYCC
  (still YCbCr) are refused, so `TryDecode` answers false rather than wrong colours.

- **Is `opj_decompress` apt-installable?** → **Yes, and it was the wrong answer.**
  `libopenjp2-tools` is in the Ubuntu repo, but it is OpenJPEG **2.4.0** on jammy and 2.5.x
  on noble, so an apt line would have left this dev box and CI quietly disagreeing about
  what the reference is. What shipped instead is better than either option the note
  considered: upstream publishes **official prebuilt binaries** for linux-x86_64 and
  windows-x64, so `Oracle/jpeg2000/fetch.sh` downloads v2.5.4 pinned by version *and*
  SHA-256. No CMake, no sudo, and the dev box and CI execute the *same bytes* rather than
  merely the same source — which is a stronger guarantee than the clang-build pattern gives
  for jxrlib.

- **Are the T.803 conformance codestreams committable?** → **Still open, and now less
  urgent.** The reversible path turned out to need no external fixture at all: a lossless
  5/3 codestream reconstructs its encoder's input exactly, so the committed source raster
  *is* the expected output. T.803 matters for rung 2, where the 9/7 tolerance has to come
  from somewhere principled.
  → **Still open after rung 2.** The 9/7 tolerance came from measurement against OpenJPEG
  instead (see "Validation plan"), which is honest about what it is and weaker than a
  conformance bound.

## What rung 2 should do first

Not the 9/7 filter. Take the two cheap wins that widen the envelope without new maths:

1. **Multiple components without a component transform.** The plumbing is one loop; what
   stops it today is that `TileComponent.Build` and the decoder assume component 0. This
   makes the package useful for multi-band scientific data before any colour question is
   answered.
2. **RCT** (the reversible colour transform), which is integer and therefore still *exact* —
   so it extends the no-tolerance assertion to colour rather than surrendering it. Generate
   the fixtures with `opj_compress` on a `.ppm`; it turns RCT on by itself for three
   components when the transform is reversible (`COD` SGcod MCT byte = `01`), verified
   during rung 0's probe.

Only then the 9/7 filter and dequantisation, which is where the tolerance arrives and where
the test suite stops being able to say "exact". Keep those tests in their own file.

**For PDF, though, neither cheap win decodes a single real image** (see "What PDF files actually
need"): all six in the measured corpus are 9/7 with ICT and several quality layers. The order
above is still the right one for keeping the suite exact. Just know that the PDF payoff arrives
only once 9/7, ICT and multiple layers are all in, and plan rung 2's end to include layers.

> **What happened.** The order held, and the paragraph above was wrong about the payoff: it was
> written from a probe that misread the wavelet byte, and four of the six images are 5/3 with
> RCT. The two cheap wins plus layers decoded those four exactly, before the 9/7 filter existed.

## Speed on the Internet Archive scan (Codecs #114)

**Baseline, the "before" for the legs that follow.** Measured 2026-12-08 on SE1 (Snapdragon X, win-arm64, 4 logical processors), .NET 10.0.15, Release: `dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --jpeg2000-report --runs=7` (one warm-up, then the median of 7 runs per case). OpenJPEG is the pinned 2.5.4 `opj_decompress` (x64 Windows build, so emulated on this machine); its column is the whole-millisecond "decode time" it prints with `-r <reduce>`, so it is coarse for the small cases.

| image | reduce | size | ours ms | allocated MB | LOH MB | OpenJPEG ms |
|---|---|---|---|---|---|---|
| crop | 0 | 512x512 | 29.7 | 8.4 | 7.5 | 5 |
| crop | 1 | 256x256 | 4.1 | 2.2 | 1.1 | 2 |
| crop | 2 | 128x128 | 2.2 | 0.6 | 0.2 | 1 |
| full | 0 | 2455x4076 | 322.4 | 315.9 | 314.5 | 141 |
| full | 1 | 1228x2038 | 97.3 | 79.7 | 78.3 | 35 |
| full | 2 | 614x1019 | 23.4 | 20.6 | 19.2 | 13 |

- The full scan at reduce 0 is about 2.3x OpenJPEG here, and nearly all of what it allocates is large-object-heap (314.5 of 315.9 MB). Run-to-run noise is large (a 3-run sitting read the crop at reduce 1 as 14.8 ms against 4.1 here): compare only cases from one run.
- LOH bytes come from the runtime GC AllocationTick events (large kind) through an in-process `EventListener`; its limits are in `Jpeg2000DecodeReport.LohListener`. Allocation is `GC.GetTotalAllocatedBytes(true)` deltas.
- `Jpeg2000DecodeBenchmarks` (BenchmarkDotNet, 6 cases: image x reduce) needs `--inProcess --job short` while pilot worktrees exist. `.github/workflows/jpeg2000-bench.yml` runs the report on demand only and never fails on numbers.

### Where the time goes (leg `profile-stages`)

Measured 2026-12-08 on the same SE1, one sitting, `--jpeg2000-report --runs=5` (the machine was at about 40% from other processes, so the totals read differently from the baseline above: 74.8 ms at reduce 1 against 97.3 there, 359 against 322 at full. Read the shares, not the milliseconds). The stage times come from `Jpeg2000DecodeStats` through the internal `Jpeg2000Decoder.DecodeWithStats` (a `Stopwatch` timestamp per stage and component, one per code-block only for the tier-1 write-out; the public `Decode` passes no stats and pays nothing), printed under each report row. The report checks the instrumented output equals the plain decode's.

| stage | full ms | share | reduce 1 ms | share | reduce 2 ms | share |
|---|---|---|---|---|---|---|
| header | 0.0 | 0% | 0.0 | 0% | 0.0 | 0% |
| setup + band array allocation | 1.7 | 0% | 0.4 | 0% | 0.2 | 1% |
| tier-2 (packet headers) | 0.1 | 0% | 0.1 | 0% | 0.1 | 0% |
| tier-1 passes (MQ, pass logic) | 6.2 | 2% | 6.0 | 6% | 6.0 | 21% |
| tier-1 write-out / dequantisation | 0.5 | 0% | 0.5 | 1% | 0.5 | 2% |
| **inverse 9/7 DWT** (incl. its buffer allocation) | **300.4** | **84%** | **77.4** | **81%** | 18.1 | 64% |
| inverse ICT | 8.8 | 2% | 1.6 | 2% | 0.6 | 2% |
| convert (level shift, round, clamp, interleave to ushort) | 37.7 | 11% | 9.5 | 10% | 2.7 | 9% |
| total (the stats runs' median) | 356.9 | | 95.5 | | 28.5 | |
| OpenJPEG ("decode time", whole ms) | 131 | | 35 | | 13 | |
| ours / OpenJPEG (the report row's median: 359.5, 74.8, 28.5) | 2.7x | | 2.1x | | 2.2x | |

(The stats runs and the row's runs are separate sets, so their totals differ by a few ms; shares are within a column.)

**Target.** 1.2x OpenJPEG at reduce 1 is 42 ms against OpenJPEG's 35, so reduce 1 has to lose about 44% from 74.8 ms, roughly 33 ms. The issue's figure for the gap was about 1.6x; this sitting reads 2.1x at reduce 1 and 2.7x at full, so noise is larger than a decision should lean on: re-measure in one sitting before and after each cut.

**The scan is almost entirely wavelet.** It has only 136 code-blocks with passes (about 130 at reduce 2) and a small codestream, so tier-1 is 6 ms at every size and tier-2 is nothing. Nothing in tier-1 (MQ decoding, pass logic, `BlockState`, write-out) or tier-2 is worth a cut on this file: together at most 8% at reduce 1, 2% at full. They matter on the photo-like fixtures (about 90% of a lossless decode), not here.

**Sampling profile.** `dotnet-trace collect --profile dotnet-sampled-thread-time --format Speedscope` (about 100 Hz; `cpu-sampling` is a Linux-only profile) over an 8 s single-thread loop of `Decode` at reduce 0 and 1, run through `Program --profile-jpeg2000 <reduce> [seconds]`. The traces are kept out of the repo. Inclusive share of the loop:

| frame | reduce 0 | reduce 1 |
|---|---|---|
| `Jpeg2000Decoder.Decode` / `DecodeCodestream` | 99.6% | 99.7% |
| `InverseWavelet.ReconstructIrreversible` | 80.4% | 77.2% |
| `InverseWavelet.LiftIrreversible` (interleave + row filter + column filter) | 65.4% | 19.5% |
| `InverseWavelet.Interleave` (clear + `Scatter` x4) | 25.5% | 21.0% |
| `Buffer.ZeroMemoryInternal` (new large arrays, `Span.Clear`) | 6.3% | 6.4% |
| `Scatter` (as its own frame) | 4.3% | |
| `Filter97` (the row filter, as its own frame) | 3.2% | 3.3% |
| `BlockDecoder.DecodePasses` | 3.1% | 7.9% |
| `BlockDecoder.Decode` | 2.3% | 5.0% |
| `InverseWavelet.Buffers` (allocating the planes) | 1.9% | |
| `MagnitudeRefinementPass` / `BlockState.Reset` | | 3.2% / 2.3% |

Limits, stated rather than hidden: the sampler puts 93-95% of leaf time on a synthetic `CPU_TIME` frame, because the hot loops are inlined and no managed frame is reported for them, so there is **no usable exclusive-time ranking by method**. The inclusive rows are the evidence: the wavelet is 77-80% of the loop at both sizes and the interleave a fifth to a quarter of it. `LiftIrreversible` reading 65% at full but 19.5% at reduce 1 beside an `Interleave` of 21% cannot both be true of one call tree; that is where the inliner put the frames and the sampling resolution (10 ms over a 75 ms decode), so the split of the DWT between row pass, column pass and interleave comes from the code and the stage numbers, not from this table.

**The suspects, with numbers.**

- *Whole-image float planes per component.* Confirmed, and they are the memory. At full: band arrays 114.5 MB, the DWT's result planes another 114.5 MB (plus the ping-pong partner, about a quarter more), the ushort output 57.3 MB. Largest single array 57.3 MB; 40 arrays are 85 KB or more. That is 316 MB allocated per decode, 314.5 MB of it large-object heap, which is why a decode pays 6% in `ZeroMemoryInternal`.
- *Does reduce 1 touch full-size arrays?* No. Band arrays 28.6 MB, planes 28.6 MB, output 14.3 MB, largest array 14.3 MB, 31 arrays over 85 KB, 79.7 MB allocated: a quarter of full. The finest level's bands get no storage. Memory is not the reduce-1 problem; the DWT's arithmetic and passes over memory are.
- *Per-block allocations in `BlockDecoder`.* None that matter: one `BlockState` serves the decode (flags, magnitude and lowest-plane arrays grow and are reused, `Gather` rents from the pool). `BlockState.Reset` is 2.3% of the reduce-1 loop, `DecodePasses` 3-8%.
- *MQ decoder per-decision cost.* Not measurable here: tier-1 passes total 6 ms for 136 blocks. Not a cut for this scan; look at it against a photo-like fixture.
- *Is the 9/7 vertical pass cache-hostile?* Probably, but the numbers cannot confirm it alone. `FilterColumns97` scales and then runs each of the four lifting steps as a separate sweep over every row, so a 40 MB plane is read and written five times per level. The horizontal pass is the other way round and is not vectorised at all: `Filter97` copies each row into scratch through a `Mirror` call per sample, scales by parity, runs four strided scalar lifts, and copies back. The first job of the next leg is to time the row and column passes apart (two timestamps in `LiftIrreversible`) before choosing between cuts 2 and 3.
- *ICT and conversion as separate passes.* Yes: ICT 8.8 ms (2%) and convert 37.7 ms (11%) at full, each a full pass over three planes, the convert reading three float planes and writing one interleaved ushort array through a per-sample round, shift and clamp. Together 12-13%.

**Ranked cuts, with the gain each could earn at reduce 1 (74.8 ms, to 42 ms).** Estimates from the shares above, none tried; the repo's rule stands (an isolated kernel over-predicts, the end-to-end number decides) and every cut must leave the output byte-identical.

1. **Fuse the interleave into the row pass and drop the clear.** `Interleave` is 21-26% of the loop plus about 6% of zeroing: it clears the whole level, scatters four bands with a per-sample bounds test and a `Func<Subband,T[]>` delegate per band, and then the row filter copies each row again. Reading each row's low- and high-pass samples straight into the scratch line (mirrored at the ends), filtering and writing the row once removes the clear, the scatter and a copy of the plane per level. Expected 15-20 points of the 75 ms. The largest cut and the least risky: the arithmetic does not change.
2. **Vectorise the row filter.** With the line held as separate low and high halves, the lifting steps become contiguous `Vector<float>` operations with a shifted load instead of strided scalar loops with a per-sample `Mirror`. Expected 10-20 points. Each sample's operation order must stay, or the floats change.
3. **Fuse the vertical lifting steps.** One sweep over a cache-resident window of rows applying scale, delta, gamma, beta and alpha, instead of five sweeps over the plane. Expected 5-10 points; if the column pass is already near memory speed it buys little, hence the timing split first.
4. **Fuse ICT, level shift, round, clamp and interleave into one pass over the final level.** Expected 5-8 points (12% is the ceiling).
5. **Cut the allocation.** Reuse the band arrays and DWT buffers across components (one plane is dead before the next component needs one) and stop clearing arrays that are fully overwritten. Ceiling 6% (`ZeroMemoryInternal`) plus 1.9% (`Buffers`); at full it is also 314 MB of large-object heap per decode. Expected 3-6 points, more under memory pressure.
6. **Nothing in tier-1 or tier-2 for this scan**: at most 8% at reduce 1 even if they were free.

Cuts 1 to 3 together are worth 30-48 points against the 33 needed, so 1.2x at reduce 1 needs the interleave fusion and at least one filter cut, with cut 4 as margin. Full size has the same shape (84% wavelet, convert 11%), so the same cuts apply; at 2.7x it will not reach 1.2x on these alone.

### What the cuts did (leg `decode-cuts`, 3.45)

Five cuts landed, each its own commit with its A/B in the message, each byte-identical to what it replaced (the kept reference forms
are driven by `Jpeg2000InverseWaveletEquivalenceTests`, which demands equal float bits, not a tolerance). The full 9/7 decode went from
2.3-2.5x to about 1.0x OpenJPEG at reduce 1 and to 0.9x at full size, so **the 1.2x target is met at every size, with no parallelism**.

**Before and after, one sitting** (SE1, `--jpeg2000-report --runs=7`, the original code path and the final one alternating, three pairs
back to back, medians of the three; the original path is `InverseWavelet.LevelOverride = 0` in the tests, kept as the reference):

| image | reduce | before ms | after ms | speed-up | allocated MB | LOH MB | OpenJPEG ms | after / OpenJPEG | before / OpenJPEG |
|---|---|---|---|---|---|---|---|---|---|
| crop 512x512 | 0 | 23.6 | 16.4 | 1.4x | 8.4 | 7.5 | 4 | | |
| crop 256x256 | 1 | 3.9 | 2.8 | 1.4x | 2.2 | 1.1 | 2 | | |
| crop 128x128 | 2 | 2.1 | 1.8 | 1.2x | 0.6 | 0.2 | 1 | | |
| full 2455x4076 | 0 | 299.3 | 111.9 | **2.7x** | 315.9 | 314.5 | 120.5 | **0.93x** | 2.5x |
| full 1228x2038 | 1 | 79.2 | 34.0 | **2.3x** | 79.7 | 78.3 | 34.5 | **0.99x** (target 1.2x) | 2.3x |
| full 614x1019 | 2 | 26.5 | 14.7 | 1.8x | 20.6 | 19.2 | 13 | 1.13x | 2.0x |

(The crops are 5-17 ms and OpenJPEG prints whole milliseconds, so no ratio is given for them. OpenJPEG's own column swung 34-40 ms at
reduce 1 across the six runs; the ratios use the median of those six. Reduce 2 swung 11.8-18.3 ms after and 22.4-29.4 before: the small
cases are the noisiest, read them as "about 1.1-1.2x".) **Allocation did not change**: the arrays are the same size, 315.9 MB per full
decode and 314.5 MB of it large-object heap. Cut 5 only stops the runtime zeroing planes that are written before they are read; it does not
shrink them. Single-thread and parallel are not kept apart because nothing here is parallel.

| cut | commit message's A/B (reduce 1, ms, alternating pairs) | what it is |
|---|---|---|
| 1. interleave folded into the row pass; no clear, no per-sample modulo mirror | 90.5 / 61.1 and 85.3 / 73.8 | `FilterRow97` reads a row's low and high halves straight from the bands into its scratch |
| 2. vector row filter over even/odd halves | 82.4 / 69.9 and 84.5 / 46.8 | `FilterRowVector97`: `Vector<float>` lifts with unaligned loads, zip back out (`AdvSimd.Arm64.ZipLow/High`, `Sse.Unpack`) |
| 3. vertical scaling and lifting as one pipeline | 51.9 / 39.4 and 66.3 / 43.4 | `VerticalStep97`: as row t is filtered, scale t, then D on t-1, G on t-2, B on t-3, A on t-4; one sweep, not five |
| 4. vector round / shift / clamp | 53.6 / 50.2 and 41.2 / 39.2 | `ConvertReal`; small, within noise, same direction every time; convert stage 9.5 to 7.8 ms at reduce 1, none at full |
| 5. uninitialised planes | 43.5 / 40.1 and 46.6 / 37.7 | `GC.AllocateUninitializedArray` for the DWT buffers and the output |

What was measured on the way, which the next person will want:

- **The row pass was 65-75% of the DWT, not the column pass.** Timing them apart (skipping the column pass in a throwaway build) read the
  DWT at reduce 1 as 41.8 and 48.8 ms with the columns and 31.3 and 30.8 without. That settled the order: the row filter before the
  vertical fusion. The sampling profile's inference that the interleave was "21-26% of the loop" was about right; the row filter's per-sample
  `Mirror` call (an integer modulo per sample) was not visible in it because the inliner hides leaf frames.
- **Cut 1 alone, before any vector code, took reduce 1 from about 88 to about 67 ms.** It removed three things together, and the A/B does not
  separate them: the level's clear, the four-band scatter with its per-sample bounds test and delegate, and the row filter's `Mirror` call (an
  integer modulo) per sample, which is now eight calls a row.
- **Rounding stays ties-to-even and every float is bit-identical**, which is why none of the vector forms use a fused multiply-add (the .NET
  JIT does not contract `x - c * (a + b)` on its own; the vector code writes the multiply and the subtract as two operations, as the scalar does).
- **What is left at reduce 1** (stage run of the final code, 32.4 ms): tier-1 passes 5.9 ms (18%, the fixed cost of 136 blocks), inverse DWT
  13.8 (43%), ICT 1.6 (5%), convert 10.3 (32%), setup 1.3 (4%). At full size the convert is 41 ms of 136 (30%): it is bound by first touch of a
  fresh 57 MB output array (page faults) and by dealing three components out at stride 3, not by arithmetic, which is why cut 4 barely moved it.
  A single fused ICT + convert pass that wrote each pixel's three ushorts together would touch the three float planes once less (about 1.6 ms at
  reduce 1) and is not worth a kernel of its own at this ratio.
- **Not done, and why.** Pooling the DWT planes and band arrays across components was dropped: `ArrayPool` rents round a 33.7 MB plane up to
  64 MiB (the JPEG strip engine already learned that), and a static cache would hold 100 MB for the life of the process. The saving it could earn
  is the first-touch page faults of 315 MB at full size, which is where the convert stage's cost is; it would need the planes dropped after each
  decode, which is the same cost. Parallel code-block decode was judged and left out: tier-1 is 6 ms of the 34 at reduce 1, so four cores could
  take 4.5 ms at most, from a decode that is already at 1.0x. Parallelising the three components' wavelets (about 14 ms at reduce 1) is the
  larger lever if a later scan needs it, and would be bit-identical because the components are independent; it is the order to take them in.
- **Next lever for LOH churn (issue #114 ask 4, reported and not reduced).** A full decode still allocates 315.9 MB, 314.5 MB of it on the LOH.
  Reusing memory *inside one decode* is untried: the band arrays (about 114.5 MB) are dead once a component's wavelet has run, so the next
  component could reuse that space or the previous component's DWT planes, with no pool and no memory held after the decode. It sits beside
  the parallel-wavelet idea above, and the two conflict (parallel components need separate memory), so choose by what the viewer needs: less
  LOH churn, or less time.
- **The A/B method.** An environment variable selected the form for each A/B (`SHARPASTRO_J2K_DWT_LEVEL`, removed); each cut ran as two pairs
  back to back from one build, with the whole public decode timed by `--jpeg2000-report --runs=7`. The machine was at 30-40% from other
  processes throughout and the same form read differently between its two runs by up to 30% (cut 4's A/B: the form before it read 155 and 166 ms at
  full, cut 4 read 144 and 148), so the table above is the final three-pair sitting and the per-cut numbers are the evidence of direction, not of size.

## Reconstruct in place (Codecs #127)

Cut 7 of `InverseWavelet.Level`, 4.8. Each tile-component holds one plane; tier-1 writes every subband into its Mallat quadrant
(`MallatLayout`, bands are windows). A 9/7 level runs `RowsInPlace97`, which filters each plane row from where it stands and writes
it to its natural row (cycles of the even-then-odd permutation, one saved row per cycle, no copy pass), then `ColumnsInPlace97`, cut 3's
`VerticalStep97` pipeline over whole rows in place (it takes a stride). The 5/3 path (`RowInPlace53`, `ColumnsInPlace53`) still gathers strips
of `StripWidth` columns. Byte-identical to cut 6 on every fixture at reduce 0-2.

**What it bought:** allocation per full decode 220.4 to 172.7 MB, arrays of 85 KB or more 40 to 4, no band arrays, a 3-component 9/7 decode
~16 bytes a pixel (was ~21), a scratch ~12 (was ~17); six images over a 300 MB live heap: no scratch 645 to 492 MB a round, gen-2 59 to 45,
CPU 293 to 252 ms; with a scratch retained 180.3 to 127.3 MB, allocation and CPU unchanged. Tables are in the 4.8 CHANGELOG entry.

**What it cost, and what was done about it.** The first form (strips for the 9/7 too) was 35-55% slower at reduce 0 (IA scan: 106.6 / 165.2 ms
in the first sitting, 127.7 / 172.6 in the review's). Timed: the strip column pass was ~55-60 ms against ~30 for cut 6's whole-row pass,
because a strip of 32 floats touches two cache lines in each of 4076 rows at a 9,820-byte stride, twice (gather, write-back). The tries:

| try | full image, whole decode, ms | kept |
|---|---|---|
| strip 8 / 16 / 32 / 64 columns | 196, 166, 159-171, 170 | no; 32 by a hair, all slower than cut 6 |
| gather each strip row just before its pipeline step | 161-191 | no, no help |
| rows permuted by cycles in a separate pass, then the whole-row pipeline | stages 128.5 against 108.1 (cut 6) | superseded |
| **rows permuted inside the row pass (each natural row is the filter of its source row), whole-row pipeline** | stages 99-125 against 102-109; ours median 143 against 125 | **yes** |

The separate permutation pass cost ~8 ms more than the fused one (one extra read and write of the plane); the fused form's inverse DWT is
46-58 ms against cut 6's 55-58. What is left of the 14% on the median of "ours" is not in the stage timers: it sits between them (the plane's
zeroing and first touch, the RGBA output), and was not resolved. Not tried: the same fusion for the 5/3 path (it needs a strided `FilterColumns`),
page-wide strips, running the three components' column passes on separate threads.

**Mutation list:** `tests/mutation/lists/jpeg2000-inplace.py`, eleven bugs. Run locally with `--only` and caught: the high half read at half of the
level's width (14 tests), read with the level's origin (36 tests). The other nine have not been run; they run in CI's `Mutation check`.
The old 9/7 "high half read at half of the width" entry was invisible at origin 0 (the two widths agree there); the fixtures at non-zero origins
(`origin*`, `rgb-origin3x5`, `lossy97-*origin*`) are what lets the origin-dependent entries be seen.

## Rows (Codecs #142)

`Jpeg2000RowReader`, 4.14. It goes down an image in order on `ComponentRows`, and the whole decode is its reference (every row byte for byte).

**What is held:** one row of code-blocks a subband, a ring of rows a resolution level (6 for the 9/7, 4 for the 5/3), a strip of up to eight rows a
component and the code-block bookkeeping. So it follows the width, not the height. The file itself and the caller's buffer come on top.

**Measured** on the issue's shape, 7,200 x 5,400 RGB 9/7, 5,831,816 bytes (recipe in `Jpeg2000RowsReport`), five runs a mode, one process each,
medians; i7-10700, Windows 11 x64, .NET 10, 4 logical processors, run as a pilot benchmark (no other pilot job beside it):

| mode | reduce | CPU s | wall s | peak working set MiB |
|---|---|---|---|---|
| whole | 0 | 2.25 | 2.18 | 714 |
| whole-rgba | 0 | 2.11 | 2.07 | 639 |
| rows512 | 0 | 2.19 | 2.09 | 84 |
| rows512-rgba | 0 | 2.08 | 1.96 | 77 |
| whole | 1 | 1.00 | 0.93 | 212 |
| whole-rgba | 1 | 0.92 | 0.86 | 194 |
| rows512 | 1 | 0.94 | 0.81 | 64 |
| rows512-rgba | 1 | 0.91 | 0.81 | 61 |

The issue's bounds were a peak under 220 MiB and at most 1.2 times the CPU of a whole decode; full size reads 84 MiB and 0.97 times (RGBA 0.99).
`--mode=verify` found every row equal to `Decode`'s and `DecodeRgba8`'s at reduce 0 and 1.

**What was tried and dropped:** nothing at measurement. The reader met both bounds as first written. Review then found that the strips were
eight rows high however low the image was, so a very wide image a row high cost several times a whole decode; they are now no taller than
the image, and the row filters' scratch is one a component. The table is of the reader after that change. It runs on one thread.
One false lead: with 9 warm runs the whole decode at reduce 2 read 1.4 ms slower than the build before; with 31 it did not.
