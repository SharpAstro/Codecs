# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's Jpeg2000RowReader and the row engine under it (Codecs #142): when a ring row is released, the
# block-row windows, the rows a level takes from its bands, the mirrors at the edges and the reader's strips.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jpeg2000RowReaderTests|FullyQualifiedName~Jpeg2000ComponentRowsTests'
C = 'src/SharpAstro.Jpeg2000/ComponentRows.cs'
R = 'src/SharpAstro.Jpeg2000/Jpeg2000RowReader.cs'
S = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Rows.cs'
M = [
 # Two steps: the step `lag` rows on only reads the row, so releasing it one step early changes nothing.
 ('a row is released before its last step has written it', C, 'codecs',
  'var last = height == 1 ? y : y + _lag;', 'var last = height == 1 ? y : y + _lag - 2;'),
 ('the 9/7 ring is one row short', C, 'codecs',
  'source, hl, lh, hh, lag: 5)', 'source, hl, lh, hh, lag: 4)'),
 ('the block-row window is not cleared', C, 'codecs',
  'Array.Clear(_window);', ''),
 ('the LH row is off by one at an odd origin', C, 'codecs',
  '_lh.Row(v - (Bounds.Y0 >> 1))', '_lh.Row(v - ((Bounds.Y0 + 1) >> 1))'),
 ('the HL row is off by one at an odd origin', C, 'codecs',
  '_hl.Row(v - Below.Y0)', '_hl.Row(v - (Bounds.Y0 >> 1))'),
 ('the bottom mirror of a 9/7 step is dropped', C, 'codecs',
  'RingRow(InverseWavelet.MirrorRow(j + 1, height)), c);', 'RingRow(Math.Min(j + 1, height - 1)), c);'),
 ('a block row is decoded twice', C, 'codecs',
  '_load(_band, _blockRow);', '_load(_band, _blockRow);\n        _load(_band, _blockRow);'),
 ('the last, short strip loses its last row', R, 'codecs',
  'for (var y = 0; y < count; y++)\n            {', 'for (var y = 0; y < count - (count < StripRows ? 1 : 0); y++)\n            {'),
 ('the RGBA path applies the irreversible colour transform twice', R, 'codecs',
  'if (tile.ComponentTransform && !ictPending) tile.Transform(pixels);',
  'if (tile.ComponentTransform) tile.Transform(pixels);'),
 ('the strips are eight rows high however low the image is', R, 'codecs',
  'var strip = Width * Math.Min(StripRows, ', 'var strip = Width * Math.Max(StripRows, '),
 ('the reduction is not capped to the levels there are', S, 'codecs',
  ': CapReduce(header, reduce);', ': reduce;'),
 ('every image is said to have RGBA8 rows', S, 'codecs',
  '!IsSycc(colour) && TakesRgba8(header)', 'true'),
]
