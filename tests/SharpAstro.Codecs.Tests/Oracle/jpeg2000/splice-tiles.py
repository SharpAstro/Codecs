"""Tiled codestreams that opj_compress cannot write, put together from ones it can.

Written from ITU-T T.800 Annex A: a codestream is a main header, then tile-parts, each
an SOT marker segment (12 bytes, with the tile's number Isot and the part's length
Psot), its header segments, SOD and data, then EOC. So a tile-part can be moved, or
taken from another opj_compress run over the same source and tile grid, and marker
segments can be put after its SOT as long as Psot is corrected. make-fixtures.sh
runs this and then verifies each result with opj_decompress.

  splice-tiles.py interleave <in> <out>
      The same tile-parts, all of tile-part 0 first, then all of tile-part 1, and so on.

  splice-tiles.py graft <main> <donor> <tile> <out>
      Tile <tile>'s tile-parts from <donor>, whose first one gets the donor's COD, QCD and
      any QCC of its main header, so they hold for that tile only.

  splice-tiles.py graft-components <main> <donor> <tile> <out>
      The same, but the tile's COD and QCD are <main>'s own (which do not fit the donor's
      data) and the donor's styles come as a COC and a QCC for every component, so only a
      decoder that lets the COC and QCC win reads the tile right.
"""
import struct
import sys

SOT, SOD, EOC, COD, COC, QCD, QCC, SIZ = 0xFF90, 0xFF93, 0xFFD9, 0xFF52, 0xFF53, 0xFF5C, 0xFF5D, 0xFF51


def segment(marker, body):
    return struct.pack(">HH", marker, len(body) + 2) + body


def parse(data):
    """The main header as (marker, body) pairs, and the tile-parts as dicts."""
    assert data[:2] == b"\xff\x4f", "not a raw codestream"
    main, parts, at = [], [], 2
    while at < len(data):
        marker = struct.unpack_from(">H", data, at)[0]
        if marker == EOC:
            break
        if marker == SOT:
            _, isot, psot, tpsot, tnsot = struct.unpack_from(">HHIBB", data, at + 2)
            end = at + psot if psot else len(data) - 2
            parts.append({"tile": isot, "part": tpsot, "count": tnsot, "rest": data[at + 12:end]})
            at = end
            continue
        length = struct.unpack_from(">H", data, at + 2)[0]
        main.append((marker, data[at + 4:at + 2 + length]))
        at += 2 + length
    return main, parts


def build(main, parts):
    out = bytearray(b"\xff\x4f")
    for marker, body in main:
        out += segment(marker, body)
    for part in parts:
        out += struct.pack(">HHHIBB", SOT, 10, part["tile"], 12 + len(part["rest"]), part["part"], part["count"])
        out += part["rest"]
    out += struct.pack(">H", EOC)
    return bytes(out)


def read(path):
    with open(path, "rb") as fh:
        return parse(fh.read())


def body_of(main, marker):
    return next(body for m, body in main if m == marker)


def qcc_bodies(main, components):
    """Each component's quantization in <main>, as a QCC body: its QCC, or its QCD restated for it."""
    own = {body[0]: body for marker, body in main if marker == QCC}
    return [own.get(c, bytes([c]) + body_of(main, QCD)) for c in range(components)]


def graft(main_path, donor_path, tile, extra):
    main, parts = read(main_path)
    donor, donor_parts = read(donor_path)
    assert body_of(main, SIZ) == body_of(donor, SIZ), "the donor has another grid or source shape"

    mine = [p for p in donor_parts if p["tile"] == tile]
    assert mine, "the donor has no part for that tile"
    first = dict(mine[0])
    first["rest"] = b"".join(segment(m, b) for m, b in extra(main, donor)) + first["rest"]
    mine[0] = first

    out, done = [], False
    for part in parts:
        if part["tile"] != tile:
            out.append(part)
        elif not done:
            out.extend(mine)
            done = True
    return build(main, out)


def donor_styles(main, donor):
    return [(COD, body_of(donor, COD)), (QCD, body_of(donor, QCD))] + [(m, b) for m, b in donor if m == QCC]


def component_styles(main, donor):
    components = struct.unpack_from(">H", body_of(donor, SIZ), 34)[0]
    cod = body_of(donor, COD)
    # Scoc carries only the precinct bit of Scod, and SPcoc is COD's SPcod.
    coc = [(COC, bytes([c, cod[0] & 1]) + cod[5:]) for c in range(components)]
    qcc = [(QCC, body) for body in qcc_bodies(donor, components)]
    return [(COD, body_of(main, COD)), (QCD, body_of(main, QCD))] + coc + qcc


def write(path, data):
    with open(path, "wb") as fh:
        fh.write(data)


if __name__ == "__main__":
    mode = sys.argv[1]
    if mode == "interleave":
        main, parts = read(sys.argv[2])
        write(sys.argv[3], build(main, sorted(parts, key=lambda p: (p["part"], p["tile"]))))
    elif mode == "graft":
        write(sys.argv[5], graft(sys.argv[2], sys.argv[3], int(sys.argv[4]), donor_styles))
    elif mode == "graft-components":
        write(sys.argv[5], graft(sys.argv[2], sys.argv[3], int(sys.argv[4]), component_styles))
    else:
        sys.exit("unknown mode " + mode)
