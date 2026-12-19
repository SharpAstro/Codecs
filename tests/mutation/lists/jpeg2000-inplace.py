# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's in-place reconstruction (cut 7, Codecs #127): the Mallat plane, the row pass where a row stands,
# the strip column pass and the plane the decode hands it.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jpeg2000'
W = 'src/SharpAstro.Jpeg2000/InverseWavelet.cs'
D = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.cs'
GATHER = 'var p = (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;\n                plane.AsSpan(p * stride + c, width).CopyTo(rows.Slice(y * width, width));\n            }\n\n            '
M = [
 ('9/7 strip: an odd row is gathered from the low half (HL/LH quadrants swapped)', W, 'codecs',
  GATHER + 'for (var t = 0;',
  GATHER.replace('lowRows + (a >> 1) - highY0', '(a >> 1) - below.Y0') + 'for (var t = 0;'),
 ('5/3 strip: an odd row is gathered from the low half', W, 'codecs',
  GATHER + 'FilterColumns(',
  GATHER.replace('lowRows + (a >> 1) - highY0', '(a >> 1) - below.Y0') + 'FilterColumns('),
 ('9/7 strip: the even row ignores the level below\'s origin', W, 'codecs',
  GATHER + 'for (var t = 0;',
  GATHER.replace('(a >> 1) - below.Y0 :', '(a >> 1) :') + 'for (var t = 0;'),
 ('9/7 strip: the pipeline stops three steps after the last row (its tail is never filtered)', W, 'codecs',
  'for (var t = 0; t < height + 4; t++) VerticalStep97(rows, width, height, bounds.Y0, t);',
  'for (var t = 0; t < height + 3; t++) VerticalStep97(rows, width, height, bounds.Y0, t);'),
 ('9/7 strip: the last row of a strip is not written back', W, 'codecs',
  'for (var y = 0; y < height; y++)\n                rows.Slice(y * width, width).CopyTo(plane.AsSpan(y * stride + c, width));\n        }\n    }\n\n    /// <summary><see cref="ReconstructInPlaceIrreversible"/>',
  'for (var y = 0; y < height - 1; y++)\n                rows.Slice(y * width, width).CopyTo(plane.AsSpan(y * stride + c, width));\n        }\n    }\n\n    /// <summary><see cref="ReconstructInPlaceIrreversible"/>'),
 ('9/7 row: the high half is read at half of this level\'s width instead of the level below\'s', W, 'codecs',
  'plane, start + below.Width, bounds.X0 >> 1,',
  'plane, start + (bounds.Width + 1) / 2, bounds.X0 >> 1,'),
 ('5/3 row: an odd sample is read with the low half\'s origin', W, 'codecs',
  'row[lowCount + (m >> 1) - highU0]', 'row[lowCount + (m >> 1) - lowU0]'),
 ('9/7 plane is rented unzeroed (tier-1 writes only the non-zero coefficients)', D, 'codecs',
  'realPlane = arrays!.Reals.Rent(area, zeroed: true);', 'realPlane = arrays!.Reals.Rent(area, zeroed: false);'),
 ('5/3 plane is rented unzeroed', D, 'codecs',
  'integerPlane = arrays!.Integers.Rent(area, zeroed: true);', 'integerPlane = arrays!.Integers.Rent(area, zeroed: false);'),
]
