# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's in-place reconstruction (cut 7, Codecs #127): the Mallat plane, the row pass where a row stands,
# the 9/7 row pass that also moves rows to natural order, the 5/3 strip column pass and the plane the decode hands it.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jpeg2000'
W = 'src/SharpAstro.Jpeg2000/InverseWavelet.cs'
D = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.cs'
GATHER = 'var p = (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;\n                plane.AsSpan(p * stride + c, width).CopyTo(rows.Slice(y * width, width));\n            }\n\n            '
SRC = 'int SourceRow(int natural)\n        {\n            var a = bounds.Y0 + natural;\n            return (a & 1) == 0 ? (a >> 1) - below.Y0 : lowRows + (a >> 1) - highY0;\n        }\n    }\n\n    /// <summary>\n    /// '
SRC_ROWS = SRC + 'Moves the level'
M = [
 ('9/7 rows: an odd row is read from the low half (HL/LH quadrants swapped)', W, 'codecs',
  SRC_ROWS, SRC_ROWS.replace('lowRows + (a >> 1) - highY0', '(a >> 1) - below.Y0')),
 ('9/7 rows: the even row ignores the level below\'s origin', W, 'codecs',
  SRC_ROWS, SRC_ROWS.replace('(a >> 1) - below.Y0 :', '(a >> 1) :')),
 ('9/7 column pass: the pipeline stops three steps after the last row (its tail is never filtered)', W, 'codecs',
  'for (var t = 0; t < height + 4; t++) VerticalStep97(samples, bounds.Width, stride, height, bounds.Y0, t);',
  'for (var t = 0; t < height + 3; t++) VerticalStep97(samples, bounds.Width, stride, height, bounds.Y0, t);'),
 ('9/7 rows: the high half is read at half of this level\'s width instead of the level below\'s', W, 'codecs',
  'Filter(plane, q * stride, plane, q * stride + below.Width, y);',
  'Filter(plane, q * stride, plane, q * stride + (bounds.Width + 1) / 2, y);'),
 ('9/7 rows: the high half is read with the level\'s origin instead of half of it', W, 'codecs',
  'high, highBase, bounds.X0 >> 1,', 'high, highBase, below.X0,'),
 ('9/7 rows: the row a cycle saved is filtered from the wrong half', W, 'codecs',
  'Filter(temporary, 0, temporary, below.Width, y);', 'Filter(temporary, 0, temporary, below.Width + 1, y);'),
 ('9/7 rows: a row that stays where it is is not filtered', W, 'codecs',
  'done[s] = true;\n                Filter(plane, s * stride, plane, s * stride + below.Width, s);\n                continue;',
  'done[s] = true;\n                continue;'),
 ('5/3 strip: an odd row is gathered from the low half', W, 'codecs',
  GATHER + 'FilterColumns(',
  GATHER.replace('lowRows + (a >> 1) - highY0', '(a >> 1) - below.Y0') + 'FilterColumns('),
 ('5/3 row: an odd sample is read with the low half\'s origin', W, 'codecs',
  'row[lowCount + (m >> 1) - highU0]', 'row[lowCount + (m >> 1) - lowU0]'),
 ('9/7 plane is rented unzeroed (tier-1 writes only the non-zero coefficients)', D, 'codecs',
  'realPlane = free.Reals.Rent(area, zeroed: true);', 'realPlane = free.Reals.Rent(area, zeroed: false);'),
 ('5/3 plane is rented unzeroed', D, 'codecs',
  'integerPlane = free.Integers.Rent(area, zeroed: true);', 'integerPlane = free.Integers.Rent(area, zeroed: false);'),
]
