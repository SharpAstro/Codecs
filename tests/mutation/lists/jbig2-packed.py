# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jbig2's packed bitmap, the row ring of the generic decoder and the row calls (Codecs #143).
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jbig2'
P = 'src/SharpAstro.Jbig2/Jbig2PackedBitmap.cs'
D = 'src/SharpAstro.Jbig2/GenericRegionDecoder.cs'
I = 'src/SharpAstro.Jbig2/Jbig2Image.cs'
M = [
 ('fill: black leaves the padding bits set', P, 'codecs',
  'if (!black || (Width & 7) == 0) return;', 'return;'),
 ('combine: XNOR writes the bits outside its range, the padding among them', P, 'codecs',
  'Store(destination, to >> 3, (word & ~mask) | (TOp.Apply(word, bits) & mask));',
  'Store(destination, to >> 3, (word & ~mask) | TOp.Apply(word, bits));'),
 ('clip: one pixel too many is cut on the left', P, 'codecs',
  'var left = Math.Max(0, -(long)x0);\n        var right = Math.Min(width, Width - (long)x0);\n        var top',
  'var left = Math.Max(0, -(long)x0 + 1);\n        var right = Math.Min(width, Width - (long)x0);\n        var top'),
 ('clip: a region row loses its last pixel at the right edge of the page', P, 'codecs',
  'var right = Math.Min(width, Width - (long)x0);\n        if (right > left)',
  'var right = Math.Min(width, Width - (long)x0 - 1);\n        if (right > left)'),
 ('combine: a narrow glyph drops the bits an unaligned x carries into the next byte', P, 'codecs',
  'var mask = ((1UL << count) - 1) << shift;',
  'var mask = (((1UL << count) - 1) << shift) & (count <= 8 ? 0xFFUL : ulong.MaxValue);'),
 ('unpack: the scalar tail stops one pixel short', P, 'codecs',
  '\n        for (; i < destination.Length; i++)\n', '\n        for (; i < destination.Length - 1; i++)\n'),
 ('unpack: grey is inverted in the vector body', P, 'codecs',
  '=> ~black;', '=> black;'),
 ('ring: a reused row is not cleared', D, 'codecs',
  'row.Clear();\n            DecodeRow(', 'DecodeRow('),
 ('ring: one row too short for a moved AT pixel', D, 'codecs',
  'reach = Math.Max(reach, -at[2 * i + 1]);', 'reach = Math.Max(reach, -at[2 * i + 1] - 1);'),
 ('typical prediction: the row above is not repeated', D, 'codecs',
  'if (y > 0) ring.Slice((y - 1) % ringRows * width, width).CopyTo(row);', 'if (y > 0) row.Clear();'),
 ('refinement: a later chunk of the reference is read from the first columns',
  'src/SharpAstro.Jbig2/RefinementRegionDecoder.cs', 'codecs',
  'LoadReferenceRow(reference, (long)y - dy, (long)dx - x0,', 'LoadReferenceRow(reference, (long)y - dy, (long)dx,'),
 ('CopyRows ignores the first row', I, 'codecs',
  '_page.UnpackRow(firstRow + r, 0,', '_page.UnpackRow(r, 0,'),
]
