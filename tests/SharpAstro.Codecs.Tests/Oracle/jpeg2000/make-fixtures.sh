#!/usr/bin/env bash
# Generate the committed JPEG 2000 fixtures under Fixtures/jpeg2000/.
#
# Run this ONLY to add or regenerate fixtures; the tests do not need it, and
# they do not need OpenJPEG either. That is the point. A reversible (5/3)
# codestream decodes to its source raster EXACTLY -- verified below, per
# fixture, before anything is committed -- so the committed .pgm IS the
# expected output and the assertion is byte equality with no tolerance and no
# oracle process. Same shape as the committed jbig2enc fixtures, but stronger:
# there the expected raster had to come from jbig2dec because symbol matching
# is lossy, and here the encoder's own input is the answer.
#
# The live oracle (OpenJpegOracle) still exists, and covers what committed
# bytes cannot: the lossy 9/7 path, whose reference output is whatever
# OpenJPEG computes.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
BIN="$HERE/dist/bin"
OUT="$HERE/../../Fixtures/jpeg2000"
LOSSY_OUT="$HERE/../../Fixtures/jpeg2000-lossy"

# Windows dev boxes here have `python` (3.x) and no `python3`; ubuntu-latest has
# `python3` and no bare `python`. Probe by RUNNING each candidate: Windows ships
# a python3.exe App Execution Alias that resolves on PATH but only opens the
# Microsoft Store. Same probe as Oracle/build.sh -- keep them in step.
PY=""
for candidate in python3 python; do
    if command -v "$candidate" > /dev/null 2>&1 && "$candidate" -c "" > /dev/null 2>&1; then
        PY="$candidate"; break
    fi
done
[ -n "$PY" ] || { echo "[jpeg2000 fixtures] ERROR: need python 3.x on PATH." >&2; exit 1; }

COMPRESS="$BIN/opj_compress"
[ -x "$COMPRESS" ] || COMPRESS="$BIN/opj_compress.exe"
[ -x "$COMPRESS" ] || { echo "[jpeg2000 fixtures] ERROR: run fetch.sh first." >&2; exit 1; }
DECOMPRESS="$BIN/opj_decompress"
[ -x "$DECOMPRESS" ] || DECOMPRESS="$BIN/opj_decompress.exe"
export LD_LIBRARY_PATH="$HERE/dist/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"

mkdir -p "$OUT"
SCRATCH="$(mktemp -d)"
# evidence: SCRATCH is the directory mktemp -d made on the line above, so this removes only what this run wrote.
trap 'rm -rf "$SCRATCH"' EXIT

# name | pattern | w | h | extra opj_compress args
#
# Every entry is lossless and inside the decoder's envelope -- 8-bit unsigned
# components, one tile, maximal precincts, LRCP, reversible 5/3, raw J2K -- and
# varies one thing the decoder must get right. The first block is rung 1's: one
# component, one layer. Anything lossy goes in LOSSY below, since its expected
# output is not its source; anything needing a second tile or 9/7 belongs to a
# later rung.
FIXTURES=(
    # The DWT is switched off entirely (-n 1 = zero decomposition levels), so a
    # failure here is tier-1 or tier-2 and cannot be the wavelet. This is the
    # first fixture that should pass and the one to debug against.
    "nodwt-struct32|struct|32|32|-n 1"
    "nodwt-noise32|noise|32|32|-n 1"
    # One lifting stage, then the default five. Bisects DWT depth.
    "dwt1-struct32|struct|32|32|-n 2"
    "dwt5-struct64|struct|64|64|"
    # Degenerate content. flat = no code-block is ever included in a packet;
    # ramp = smooth, where a dropped sign XOR bit shows up.
    "flat64|flat|64|64|"
    "ramp64|ramp|64|64|"
    "noise64|noise|64|64|"
    # Code-blocks smaller than the subband, so a subband holds a GRID of them:
    # this is what makes the tag trees and the inclusion signalling do work.
    # At 64x64 default they are one-per-subband and the tag tree is trivial.
    "cblk16-noise64|noise|64|64|-b 16,16"
    "cblk4-struct64|struct|64|64|-b 4,4"
    # Dimensions divisible by nothing: partial code-blocks, odd-length lifting,
    # and subbands whose size is not what a halving would predict.
    "odd37x23|struct|37|23|-n 3"
    "odd1x1|struct|1|1|-n 1"
    "odd5x64|struct|5|64|-n 2"
    "odd64x5|struct|64|5|-n 2"

    # Rung 2's exact half: three components. opj_compress applies RCT to three
    # reversibly coded components unless told -mct 0, so these are RCT except
    # the one that says otherwise, which pins that components decode
    # independently when no transform is signalled.
    "rgb-struct64|rgbstruct|64|64|"
    "rgb-noise64|rgbnoise|64|64|"
    "rgb-nomct-struct64|rgbstruct|64|64|-mct 0"
    "rgb-odd37x23|rgbstruct|37|23|-n 3"

    # Quality layers, brought forward from rung 3. The last layer's ratio of 1
    # makes the codestream lossless, so the source is still the answer, but
    # every code-block's passes arrive split across layers. The code-block grid
    # is what gives the tag trees state to carry from one layer to the next:
    # hazard 5, which a single-layer fixture cannot see.
    "layers3-noise64|noise|64|64|-r 40,10,1 -b 16,16"
    "layers3-struct64|struct|64|64|-r 20,5,1 -b 8,8"
    # The shape of the four reversible images measured in real PDFs: RGB, RCT,
    # two layers.
    "rgb-layers2-struct64|rgbstruct|64|64|-r 10,1 -b 16,16"

    # The four other progression orders (T.800 B.12.1), each on three components with three
    # layers, a code-block grid (so tag trees carry state) and the default five levels, so the
    # orders visit the packets in different sequences. Lossless RCT: the source is the answer.
    # opj_compress has no switch for a COC (per-component levels), so no fixture here gives one
    # component fewer levels under a resolution-major order; Jpeg2000ProgressionOrderTests says so.
    "rgb-rlcp-layers3|rgbstruct|64|64|-p RLCP -r 20,5,1 -b 8,8"
    "rgb-rpcl-layers3|rgbstruct|64|64|-p RPCL -r 20,5,1 -b 8,8"
    "rgb-pcrl-layers3|rgbstruct|64|64|-p PCRL -r 20,5,1 -b 8,8"
    "rgb-cprl-layers3|rgbstruct|64|64|-p CPRL -r 20,5,1 -b 8,8"

    # The JP2 file format around a lossless codestream, which is what a .jp2
    # output name makes opj_compress write: signature, file type, a header with
    # an enumerated colour specification (sRGB for three components, greyscale
    # for one), then the codestream.
    "jp2-rgb-struct64|rgbstruct|64|64|"
    "jp2-gray-struct64|struct|64|64|"

    # A non-zero image origin (opj_compress -d x,y): every resolution then has X0/Y0 that are not
    # zero, odd and even, which is what moves the low/high split of each level and the Mallat offsets of the
    # in-place reconstruction (Codecs #127). Every other fixture sits at origin 0.
    "origin1x1-struct37|struct|37|23|-n 3 -d 1,1"
    "origin1x0-struct33|struct|33|17|-n 2 -d 1,0"
    "origin0x1-struct33|struct|33|17|-n 2 -d 0,1"
    "rgb-origin3x5|rgbstruct|40|30|-n 3 -d 3,5"
    "origin7x2-noise64|noise|64|48|-d 7,2"

    # A level one sample wide or high at an odd coordinate: a lone high-pass sample, which T.800 halves and the edge
    # tiles of a tiled image reach. Odd origins (-d) are what opj_compress has for making one. It only makes one at the
    # top level: -n 3 needs a source 4 wide, which leaves no level one sample wide (the tests' synthetic geometries do).
    "lone-origin1x0-struct1x16|struct|1|16|-n 2 -d 1,0"
    "lone-origin0x1-struct16x1|struct|16|1|-n 2 -d 0,1"
    "lone-origin1x1-struct1x1|struct|1|1|-n 2 -d 1,1"
    "lone-origin1x0-noise1x64|noise|1|64|-n 2 -d 1,0"
    "lone-origin0x1-noise64x1|noise|64|1|-n 2 -d 0,1"
    "rgb-lone-origin1x0|rgbstruct|1|16|-n 2 -d 1,0"

    # Twelve bits, from a PGM whose maxval is 4095: the depth past 8 at which
    # the facade has to scale samples into its 16-bit format.
    "deep12-ramp64|ramp12|64|64|"
)

# Lossy codestreams: the 5/3 filter with a rate that stops short of lossless,
# so code-blocks lose their last passes and the source raster is NOT the
# answer. These go to their own directory without a source raster, and their
# tests compare against opj_decompress at run time. Their expected output is a
# reconstruction rule (T.800 E.1.1.2's midpoint), not the encoder's input.
LOSSY=(
    "lossy53-struct64|struct|64|64|-r 6"
    "lossy53-rgb-layers2|rgbstruct|64|64|-r 20,6 -b 16,16"

    # The 9/7 wavelet (-I). Lossy by construction, even with every pass kept,
    # because its coefficients are quantized; with three components opj_compress
    # pairs it with ICT unless told -mct 0. Its expected output is OpenJPEG's
    # float arithmetic, so these are compared within a tolerance, in their own
    # test file, and never alongside the exact cases.
    "lossy97-struct64|struct|64|64|-I"
    "lossy97-noise64|noise|64|64|-I -r 4"
    "lossy97-odd37x23|struct|37|23|-I -n 3"
    "lossy97-rgb-struct64|rgbstruct|64|64|-I"
    "lossy97-rgb-nomct-struct64|rgbstruct|64|64|-I -mct 0"
    # The same origins through the 9/7 filter (Codecs #127), gray and RGB with ICT.
    "lossy97-origin1x1-struct37|struct|37|23|-I -n 3 -d 1,1"
    "lossy97-origin1x0-struct33|struct|33|17|-I -n 2 -d 1,0"
    "lossy97-origin0x1-struct33|struct|33|17|-I -n 2 -d 0,1"
    # Lone high-pass samples (see the lossless ones above). The 5/3 pair are truncated. The 512x1 one has odd negative
    # values in halved positions, which is what pins that they are rounded toward zero.
    "lossy53-lone-origin1x0-noise1x64|noise|1|64|-n 2 -d 1,0 -r 2"
    "lossy53-lone-origin0x1-noise512x1|noise|512|1|-n 2 -d 0,1 -r 1.07"
    "lossy97-lone-origin1x0-struct1x16|struct|1|16|-I -n 2 -d 1,0"
    "lossy97-lone-origin0x1-struct16x1|struct|16|1|-I -n 2 -d 0,1"
    "lossy97-lone-origin1x1-struct1x1|struct|1|1|-I -n 2 -d 1,1"
    "lossy97-lone-origin1x0-noise1x64|noise|1|64|-I -n 2 -d 1,0"
    "lossy97-lone-origin0x1-noise64x1|noise|64|1|-I -n 2 -d 0,1"
    "lossy97-rgb-lone-origin1x0|rgbstruct|1|16|-I -n 2 -d 1,0"
    "lossy97-rgb-origin3x5|rgbstruct|40|30|-I -n 3 -d 3,5"
    "lossy97-origin7x2-noise64|noise|64|48|-I -d 7,2"
    # The shape of the two 9/7 images measured in real PDFs: RGB, ICT, several
    # layers.
    "lossy97-rgb-layers3|rgbstruct|64|64|-I -r 40,20,8 -b 16,16"
    # The other progression orders, 9/7 with ICT and three layers.
    "lossy97-rgb-rlcp-layers3|rgbstruct|64|64|-I -p RLCP -r 40,20,8 -b 16,16"
    "lossy97-rgb-rpcl-layers3|rgbstruct|64|64|-I -p RPCL -r 40,20,8 -b 16,16"
    "lossy97-rgb-pcrl-layers3|rgbstruct|64|64|-I -p PCRL -r 40,20,8 -b 16,16"
    "lossy97-rgb-cprl-layers3|rgbstruct|64|64|-I -p CPRL -r 40,20,8 -b 16,16"
)

# ONLY="name name ..." writes just those fixtures (names without extension), so adding one does
# not rewrite the rest: opj_compress output is deterministic, but a pinned-version change is not.
selected() {
    [ -z "${ONLY:-}" ] && return 0
    case " $ONLY " in *" $1 "*) return 0 ;; esac
    return 1
}

source_extension() {
    case "$1" in
        rgb*) echo ppm ;;
        *) echo pgm ;;
    esac
}

# Fails unless opj_decompress gives back the PGM or PPM source byte for byte.
verify_pnm() {
    local ext="${2##*.}"
    "$DECOMPRESS" -i "$1" -o "$SCRATCH/rt.$ext" > /dev/null 2>&1
    "$PY" - "$2" "$SCRATCH/rt.$ext" <<'PYEOF'
import sys

def payload(path):
    b = open(path, 'rb').read()
    i, toks = 0, []
    while len(toks) < 4:
        while i < len(b) and b[i:i + 1].isspace():
            i += 1
        if b[i:i + 1] == b'#':          # opj stamps "#OpenJPEG-2.5.4" here,
            while i < len(b) and b[i] != 0x0A:   # so the HEADERS never match
                i += 1                  # even when every pixel does.
            continue
        j = i
        while j < len(b) and not b[j:j + 1].isspace():
            j += 1
        toks.append(b[i:j]); i = j
    return toks[1], toks[2], b[i + 1:]

a, b_ = payload(sys.argv[1]), payload(sys.argv[2])
if a != b_:
    sys.exit("    NOT LOSSLESS -- refusing to commit this fixture")
PYEOF
}

echo "[jpeg2000 fixtures] writing to $OUT"
for spec in "${FIXTURES[@]}"; do
    IFS='|' read -r name pattern w h extra <<< "$spec"
    selected "$name" || continue
    ext="$(source_extension "$pattern")"
    src="$OUT/$name.$ext"
    # opj_compress picks its container from the output name: .jp2 wraps the
    # codestream in the JP2 file format, .j2k writes it bare.
    container=j2k
    case "$name" in jp2-*) container=jp2 ;; esac
    j2k="$OUT/$name.$container"

    "$PY" "$HERE/gen-sources.py" "$src" "$pattern" "$w" "$h"
    # shellcheck disable=SC2086 -- $extra is a deliberate argument list.
    "$COMPRESS" -i "$src" -o "$j2k" $extra > /dev/null 2>&1

    # Verify the lossless claim rather than trusting the flag. If OpenJPEG's
    # own decoder does not reproduce the source byte-for-byte then the fixture
    # is not a valid expected-output pair, and committing it would bake a wrong
    # answer into a test that asserts exact equality.
    verify_pnm "$j2k" "$src"
    printf '  %-24s %6s bytes  %s\n' "$name.$container" "$(wc -c < "$j2k")" "${extra:-(defaults)}"
done

echo "[jpeg2000 fixtures] done -- $(ls "$OUT"/*.j2k "$OUT"/*.jp2 | wc -l) files, each verified lossless"

mkdir -p "$LOSSY_OUT"
echo "[jpeg2000 fixtures] writing lossy codestreams to $LOSSY_OUT"
for spec in "${LOSSY[@]}"; do
    IFS='|' read -r name pattern w h extra <<< "$spec"
    selected "$name" || continue
    src="$SCRATCH/$name.$(source_extension "$pattern")"
    j2k="$LOSSY_OUT/$name.j2k"

    "$PY" "$HERE/gen-sources.py" "$src" "$pattern" "$w" "$h" > /dev/null
    # shellcheck disable=SC2086 -- $extra is a deliberate argument list.
    "$COMPRESS" -i "$src" -o "$j2k" $extra > /dev/null 2>&1
    printf '  %-24s %6s bytes  %s\n' "$name.j2k" "$(wc -c < "$j2k")" "$extra"
done

# Internet Archive crop (Codecs #114): a 512x512 piece of the large IA scan (title text and the
# smear around it), re-encoded with the original's features so the decode benchmark has a CI-sized
# input. The original (marker dump) is JP2, RLCP, 9/7 + ICT, 5 levels (-n 6), one tile, one layer,
# 64x64 code-blocks, 2 guard bits, a QCC for components 1 and 2.
IA_CROP=ia-addresssettingfo01miss-p1-crop512
IA_LARGE="$LOSSY_OUT/ia-addresssettingfo01miss-p1-large.jp2"
IA_CROP_X=600   # offset into the decoded large scan; "AN ADDRESS" sits at about x 540-1800, y 360-480
IA_CROP_Y=300
if selected "$IA_CROP"; then
    "$DECOMPRESS" -i "$IA_LARGE" -o "$SCRATCH/ia-large.ppm" > /dev/null 2>&1
    "$PY" - "$SCRATCH/ia-large.ppm" "$SCRATCH/ia-crop.ppm" "$IA_CROP_X" "$IA_CROP_Y" <<'PYEOF'
import re, sys
b = open(sys.argv[1], 'rb').read()
m = re.match(rb'P6\s+(?:#[^\n]*\n\s*)?(\d+)\s+(\d+)\s+255\s', b)
w, h = int(m.group(1)), int(m.group(2))
px = b[len(b) - w * h * 3:]
x0, y0, n = int(sys.argv[3]), int(sys.argv[4]), 512
rows = b''.join(px[((y0 + y) * w + x0) * 3:((y0 + y) * w + x0 + n) * 3] for y in range(n))
open(sys.argv[2], 'wb').write(b'P6\n%d %d\n255\n' % (n, n) + rows)
PYEOF
    crop="$LOSSY_OUT/$IA_CROP.jp2"
    "$COMPRESS" -i "$SCRATCH/ia-crop.ppm" -o "$crop" -I -p RLCP -n 6 -b 64,64 -r 40 > /dev/null 2>&1
    # opj_compress has no switch for a QCC, and the original carries one per chroma component.
    # So the main header is patched: after the QCD, a QCC for component 1 and one for 2 that
    # restate the QCD (Lqcc = Lqcd + 1, Cqcc, then Sqcc and the steps unchanged), which decodes
    # identically. The QCCs therefore change nothing: they only put the marker in the file, and the real
    # IA originals and the COC/QCC fixtures are what test QCC handling.
    "$PY" - "$crop" <<'PYEOF'
import struct, sys
p = sys.argv[1]
b = open(p, 'rb').read()
# Look from the jp2c payload on: a bare search would take the first FF 5C anywhere, JP2 header boxes included.
j = b.index(b'jp2c') - 4
i = b.index(b'\xff\x5c', j + 8)
ln = struct.unpack('>H', b[i + 2:i + 4])[0]
body = b[i + 4:i + 2 + ln]
qcc = b''.join(b'\xff\x5d' + struct.pack('>HB', ln + 1, c) + body for c in (1, 2))
end = i + 2 + ln
b = b[:end] + qcc + b[end:]
# The jp2c box (its length is the first 4 bytes before the tag) grows by the patch; the patch lies after j.
old = struct.unpack('>I', b[j:j + 4])[0]
b = b[:j] + struct.pack('>I', old + len(qcc)) + b[j + 4:]
open(p, 'wb').write(b)
PYEOF
    "$DECOMPRESS" -i "$crop" -o "$SCRATCH/ia-crop-rt.ppm" > /dev/null 2>&1 || { echo "    patched QCC crop does not decode" >&2; exit 1; }
    printf '  %-24s %6s bytes\n' "$IA_CROP.jp2" "$(wc -c < "$crop")"
fi


# Tiled codestreams (Codecs #160), in folders of their own: the tests that walk the folders above assume one tile.
# Each of the exact ones keeps its source beside it and is verified lossless here. opj_compress's switches: -t w,h
# the tile size, -T x,y the tile grid's origin, -d x,y the image origin, -TP R|L|C tile-parts.
TILES_OUT="$HERE/../../Fixtures/jpeg2000-tiles"
TILES_LOSSY_OUT="$HERE/../../Fixtures/jpeg2000-tiles-lossy"
mkdir -p "$TILES_OUT" "$TILES_LOSSY_OUT"
echo "[jpeg2000 fixtures] writing tiled codestreams to $TILES_OUT"

# name | pattern | w | h | extra opj_compress args
TILES=(
    # Does not divide evenly: the right and bottom tiles are narrower.
    "tiles-gray37x23|struct|37|23|-t 16,16 -n 3"
    "tiles-rgb37x23|rgbstruct|37|23|-t 16,16 -n 3"
    # Image and tile grid origins, so tiles start at odd coordinates.
    "tiles-origin33x21|struct|33|21|-t 11,7 -n 3 -d 3,5 -T 1,2"
    # The last tile is one sample wide at an odd coordinate, and its lower levels are empty.
    "tiles-lone12x16|struct|12|16|-t 11,8 -n 3"
    "tiles-layers-tpl|noise|64|64|-t 32,32 -TP L -p RPCL -b 8,8 -r 10,1"
    "tiles-tpr37x23|struct|37|23|-t 16,16 -n 3 -TP R"
    "tiles-jp2-rgb|rgbstruct|64|64|-t 32,32"
)
for spec in "${TILES[@]}"; do
    IFS='|' read -r name pattern w h extra <<< "$spec"
    selected "$name" || continue
    src="$TILES_OUT/$name.$(source_extension "$pattern")"
    case "$name" in tiles-jp2-*) container=jp2 ;; *) container=j2k ;; esac
    out="$TILES_OUT/$name.$container"
    "$PY" "$HERE/gen-sources.py" "$src" "$pattern" "$w" "$h" > /dev/null
    # shellcheck disable=SC2086 -- $extra is a deliberate argument list.
    "$COMPRESS" -i "$src" -o "$out" $extra > /dev/null 2>&1
    verify_pnm "$out" "$src"
    printf '  %-28s %6s bytes  %s\n' "$name.$container" "$(wc -c < "$out")" "$extra"
done

# Four components, planar, as a .raw (see below).
if selected tiles-planar4; then
    "$PY" "$HERE/gen-sources.py" "$TILES_OUT/tiles-planar4.raw" planar4 40 24 > /dev/null
    "$COMPRESS" -i "$TILES_OUT/tiles-planar4.raw" -o "$TILES_OUT/tiles-planar4.j2k" -F 40,24,4,8,u -mct 0 -t 16,16 -n 3 > /dev/null 2>&1
    "$DECOMPRESS" -i "$TILES_OUT/tiles-planar4.j2k" -o "$SCRATCH/rt.raw" > /dev/null 2>&1
    cmp -s "$TILES_OUT/tiles-planar4.raw" "$SCRATCH/rt.raw" || { echo "    tiles-planar4 NOT LOSSLESS -- refusing to commit it" >&2; exit 1; }
    printf '  %-28s %6s bytes\n' tiles-planar4.j2k "$(wc -c < "$TILES_OUT/tiles-planar4.j2k")"
fi

# What opj_compress cannot write, spliced from its runs by splice-tiles.py (T.800 Annex A), then verified like
# the rest. Name, pattern, width, height, the main run's arguments, the donor run's ('-' for none), splice mode,
# and the tile grafted.
SPLICED=(
    # The -TP R file with its tile-parts interleaved across the tiles.
    "tiles-interleaved|struct|37|23|-t 16,16 -n 3 -TP R|-|interleave|-"
    # Tile 1 has a COD and QCD of its own: fewer levels, smaller code-blocks, two layers.
    "tiles-own-cod|struct|37|23|-t 16,16 -n 3|-t 16,16 -n 2 -b 8,8 -r 4,1|graft|1"
    # Tile 1's COD and QCD are the main header's, and a COC and QCC per component say what its data really is.
    "tiles-own-coc-qcc|rgbstruct|37|23|-t 16,16 -n 3|-t 16,16 -n 2 -b 8,8|graft-components|1"
    # Tile 1 has no component transform; the others have RCT.
    "tiles-mct-mix|rgbstruct|37|23|-t 16,16 -n 3|-t 16,16 -n 3 -mct 0|graft|1"
    # One tile whose own COD and QCD differ from the main header's: nothing about it is tiled but the overrides.
    "tiles-single-own-cod|struct|37|23|-n 3|-n 2 -b 8,8 -r 4,1|graft|0"
)
for spec in "${SPLICED[@]}"; do
    IFS='|' read -r name pattern w h extra donor mode tile <<< "$spec"
    selected "$name" || continue
    src="$TILES_OUT/$name.$(source_extension "$pattern")"
    out="$TILES_OUT/$name.j2k"
    "$PY" "$HERE/gen-sources.py" "$src" "$pattern" "$w" "$h" > /dev/null
    # shellcheck disable=SC2086
    "$COMPRESS" -i "$src" -o "$SCRATCH/main.j2k" $extra > /dev/null 2>&1
    if [ "$mode" = interleave ]; then
        "$PY" "$HERE/splice-tiles.py" interleave "$SCRATCH/main.j2k" "$out"
    else
        # shellcheck disable=SC2086
        "$COMPRESS" -i "$src" -o "$SCRATCH/donor.j2k" $donor > /dev/null 2>&1
        "$PY" "$HERE/splice-tiles.py" "$mode" "$SCRATCH/main.j2k" "$SCRATCH/donor.j2k" "$tile" "$out"
    fi
    verify_pnm "$out" "$src"
    printf '  %-28s %6s bytes  %s\n' "$name.j2k" "$(wc -c < "$out")" "$mode"
done

echo "[jpeg2000 fixtures] writing lossy tiled codestreams to $TILES_LOSSY_OUT"

# name | pattern | w | h | extra. Lossy, so no source is committed and the tests compare with opj_decompress.
TILES_LOSSY=(
    "tiles97-gray37x23|struct|37|23|-I -t 16,16 -n 3"
    "tiles97-rgb37x23|rgbstruct|37|23|-I -t 16,16 -n 3"
)
for spec in "${TILES_LOSSY[@]}"; do
    IFS='|' read -r name pattern w h extra <<< "$spec"
    selected "$name" || continue
    src="$SCRATCH/$name.$(source_extension "$pattern")"
    out="$TILES_LOSSY_OUT/$name.j2k"
    "$PY" "$HERE/gen-sources.py" "$src" "$pattern" "$w" "$h" > /dev/null
    # shellcheck disable=SC2086
    "$COMPRESS" -i "$src" -o "$out" $extra > /dev/null 2>&1
    "$DECOMPRESS" -i "$out" -o "$SCRATCH/$name.rt.${src##*.}" > /dev/null 2>&1 || { echo "    $name does not decode" >&2; exit 1; }
    printf '  %-28s %6s bytes  %s\n' "$name.j2k" "$(wc -c < "$out")" "$extra"
done

if selected tiles97-planar4; then
    "$PY" "$HERE/gen-sources.py" "$SCRATCH/planar4-97.raw" planar4 40 24 > /dev/null
    "$COMPRESS" -i "$SCRATCH/planar4-97.raw" -o "$TILES_LOSSY_OUT/tiles97-planar4.j2k" -F 40,24,4,8,u -I -t 16,16 -n 3 > /dev/null 2>&1
    "$DECOMPRESS" -i "$TILES_LOSSY_OUT/tiles97-planar4.j2k" -o "$SCRATCH/planar4-97.rt.raw" > /dev/null 2>&1 || { echo "    tiles97-planar4 does not decode" >&2; exit 1; }
    printf '  %-28s %6s bytes\n' tiles97-planar4.j2k "$(wc -c < "$TILES_LOSSY_OUT/tiles97-planar4.j2k")"
fi

# A 9/7 tile among 5/3 tiles: tile 1 of the 9/7 run, with its COD and QCD, in the 5/3 file.
if selected tiles97-among-53; then
    "$PY" "$HERE/gen-sources.py" "$SCRATCH/mix.pgm" struct 37 23 > /dev/null
    "$COMPRESS" -i "$SCRATCH/mix.pgm" -o "$SCRATCH/main.j2k" -t 16,16 -n 3 > /dev/null 2>&1
    "$COMPRESS" -i "$SCRATCH/mix.pgm" -o "$SCRATCH/donor.j2k" -I -t 16,16 -n 3 > /dev/null 2>&1
    "$PY" "$HERE/splice-tiles.py" graft "$SCRATCH/main.j2k" "$SCRATCH/donor.j2k" 1 "$TILES_LOSSY_OUT/tiles97-among-53.j2k"
    "$DECOMPRESS" -i "$TILES_LOSSY_OUT/tiles97-among-53.j2k" -o "$SCRATCH/mix.rt.pgm" > /dev/null 2>&1 || { echo "    tiles97-among-53 does not decode" >&2; exit 1; }
    printf '  %-28s %6s bytes\n' tiles97-among-53.j2k "$(wc -c < "$TILES_LOSSY_OUT/tiles97-among-53.j2k")"
fi

# Four components, which no PNM carries, so the source is a planar .raw (what
# opj_compress reads with -F) and lives in a directory of its own beside the
# codestream. It is lossless with no component transform, so the raw is the
# expected output, verified here the same way as the PNM fixtures.
RAW_OUT="$HERE/../../Fixtures/jpeg2000-raw"
mkdir -p "$RAW_OUT"
echo "[jpeg2000 fixtures] writing raw-sourced codestreams to $RAW_OUT"
if selected cmyk16; then
"$PY" "$HERE/gen-sources.py" "$RAW_OUT/cmyk16.raw" planar4 16 16 > /dev/null
"$COMPRESS" -i "$RAW_OUT/cmyk16.raw" -o "$RAW_OUT/cmyk16.j2k" -F 16,16,4,8,u -mct 0 -n 3 > /dev/null 2>&1
"$DECOMPRESS" -i "$RAW_OUT/cmyk16.j2k" -o "$SCRATCH/rt.raw" > /dev/null 2>&1
cmp -s "$RAW_OUT/cmyk16.raw" "$SCRATCH/rt.raw" || { echo "    cmyk16 NOT LOSSLESS -- refusing to commit it" >&2; exit 1; }
printf '  %-24s %6s bytes  %s\n' "cmyk16.j2k" "$(wc -c < "$RAW_OUT/cmyk16.j2k")" "-F 16,16,4,8,u -mct 0 -n 3"
fi

# Four components through the 9/7 wavelet (-I). Lossy, so the raw source is not the answer and goes to the
# scratch folder; opj_compress keeps its default MCT on components 0 to 2, which puts a colour transform
# (ICT) on a four-component image.
if selected cmyk64-97; then
    "$PY" "$HERE/gen-sources.py" "$SCRATCH/cmyk64-97.raw" planar4 64 64 > /dev/null
    "$COMPRESS" -i "$SCRATCH/cmyk64-97.raw" -o "$RAW_OUT/cmyk64-97.j2k" -F 64,64,4,8,u -I > /dev/null 2>&1
    "$DECOMPRESS" -i "$RAW_OUT/cmyk64-97.j2k" -o "$SCRATCH/rt97.raw" > /dev/null 2>&1 || { echo "    cmyk64-97 does not decode" >&2; exit 1; }
    printf '  %-24s %6s bytes  %s\n' "cmyk64-97.j2k" "$(wc -c < "$RAW_OUT/cmyk64-97.j2k")" "-F 64,64,4,8,u -I"
fi
