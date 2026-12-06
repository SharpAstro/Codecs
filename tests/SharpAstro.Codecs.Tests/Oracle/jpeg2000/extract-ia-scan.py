#!/usr/bin/env python
"""Pull the raw /JPXDecode stream bytes of page 1's images out of an Internet Archive PDF.

usage: python -I extract-ia-scan.py <source.pdf> <out-dir>

Written for Codecs #112 (IA_addresssettingfo01miss). The streams carry no other filter, so the
bytes between `stream` and `endstream` -- /Length of them -- are a JP2 file as it stands. The
first two JPXDecode images are page 1's (the small one, then the large one); they are written
as ia-addresssettingfo01miss-p1.jp2 (small) and ...-p1-large.jp2.
"""
import os
import re
import sys


def main():
    pdf, out = sys.argv[1], sys.argv[2]
    data = open(pdf, "rb").read()
    os.makedirs(out, exist_ok=True)
    found = []
    for m in re.finditer(rb"/Length (\d+)", data):
        header = data[max(0, m.start() - 300):m.end() + 60]
        if b"/JPXDecode" not in header:
            continue
        s = data.find(b"stream", m.end(), m.end() + 400)
        if s < 0:
            continue
        s += len(b"stream")
        if data[s:s + 2] == b"\r\n":
            s += 2
        elif data[s:s + 1] in (b"\n", b"\r"):
            s += 1
        n = int(m.group(1))
        found.append(data[s:s + n])
        if len(found) == 2:
            break
    names = ["ia-addresssettingfo01miss-p1.jp2", "ia-addresssettingfo01miss-p1-large.jp2"]
    # Page 1's two images: sort so the smaller is the plain name.
    found.sort(key=len)
    for name, blob in zip(names, found):
        assert blob[4:8] == b"jP  ", "not a JP2 file"
        with open(os.path.join(out, name), "wb") as f:
            f.write(blob)
        print(name, len(blob))


if __name__ == "__main__":
    main()
