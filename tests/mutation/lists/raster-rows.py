# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Raster's rows and SharpAstro.Jpeg's reduced transforms without a function call for a pixel: the blend four
# pixels at a time, the larger of two rows, a run given at once, the blocks of columns a mask remembers, and rounding by
# adding 2^23 or by cutting the fraction off.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = ('FullyQualifiedName~CoverageSweepEquivalenceTests|FullyQualifiedName~CoverageMaskBandTests|'
          'FullyQualifiedName~PolygonRasterizerTests|FullyQualifiedName~JpegIdctEquivalenceTests')
I = 'src/SharpAstro.Raster/RgbaImage.cs'
C = 'src/SharpAstro.Raster/CoverageMask.cs'
P = 'src/SharpAstro.Raster/PolygonRasterizer.cs'
J = 'src/SharpAstro.Jpeg/JpegIdct.cs'
M = [
 ('blend: the pixels of the fours are blended a second time by the rest', I, 'codecs',
  '? BlendFours(row, coverage, color, opaque) : 0', '? 0 * BlendFours(row, coverage, color, opaque) : 0'),
 ('blend: a share that is no number, or below none, is not nothing', I, 'codecs',
  'part = Vector128.ConditionalSelect(Vector128.GreaterThan(part, Vector128<float>.Zero), part, Vector128<float>.Zero);', ''),
 ('blend: a share above one is more than all of the colour', I, 'codecs',
  'part = Vector128.ConditionalSelect(Vector128.GreaterThan(part, Vector128<float>.One), Vector128<float>.One, part);', ''),
 ('blend: a see-through colour is opaque where all of a four is covered', I, 'codecs',
  'if (solid && Vector128.GreaterThanOrEqualAll', 'if (Vector128.GreaterThanOrEqualAll'),
 ('blend: the alpha of a four is rounded down', I, 'codecs',
  'part * alpha + Vector128.Create(RoundingBias)', 'part * alpha + Vector128.Create(RoundingBias - 0.5f)'),
 ('blend: the alpha of a single pixel is rounded down', I, 'codecs',
  'alpha * coverage + RoundingBias)', 'alpha * coverage + (RoundingBias - 0.5f))'),
 ('blend: an opacity of 256 wraps round to 0', I, 'codecs',
  'Vector128.Min(alpha + under - ((under * alpha) >>> 8), Vector128.Create((short)255))',
  '(alpha + under - ((under * alpha) >>> 8)) & Vector128.Create((short)255)'),
 ('blend: the upper two pixels of a four take the alphas of the lower two', I, 'codecs',
  'Vector128.Create(2, 2, 3, 3)', 'Vector128.Create(0, 0, 1, 1)'),
 ('row: a smaller share takes the place of a larger one', C, 'codecs',
  'Vector128.GreaterThan(v, Vector128<float>.Zero) & Vector128.GreaterThan(v, h)', 'Vector128.GreaterThan(v, Vector128<float>.Zero)'),
 ('row: only the first column of a row is remembered', C, 'codecs',
  'Touch(x0 + first, x0 + last, held);', 'Touch(x0 + first, x0 + first, held);'),
 ('run: a smaller share takes the place of a larger one', C, 'codecs',
  'Vector128.ConditionalSelect(Vector128.GreaterThan(v, h), v, h)', 'v'),
 ('run: the columns past the right edge are not left out', C, 'codecs',
  'x1 = Math.Min(x1, Width);', ''),
 ('run: its last column is not remembered', C, 'codecs',
  'Touch(x0, x1 - 1, held);', 'Touch(x0, Math.Max(x0, x1 - 2), held);'),
 ('blocks: half as many columns to a block as 64 of them need', C, 'codecs',
  '(uint)(width - 1)) - 6)', '(uint)(width - 1)) - 7)'),
 ('blocks: the block a span ends in is forgotten', C, 'codecs',
  '(ulong.MaxValue >> (63 - (right >> shift)))', '(ulong.MaxValue >> (63 - (left >> shift)))'),
 ('blocks: what lies behind a gap in a row is forgotten', C, 'codecs',
  'blocks = end < 64 ? blocks & (ulong.MaxValue << end) : 0;', 'blocks = 0;'),
 ('flush: what lies past the edge of a narrower image stays in the mask', C, 'codecs',
  'run.Clear();', 'if (seen > 0) run[..seen].Clear();'),
 ('sweep: a span ends at the nearest pixel', P, 'codecs',
  'var ib = (int)xb;', 'var ib = (int)(xb + 0.5f);'),
 ('sweep: the last of the whole pixels of a span is left out', P, 'codecs',
  'AddTo(coverage[(ia + 1)..ib], weight);', 'AddTo(coverage[(ia + 1)..Math.Max(ia + 1, ib - 1)], weight);'),
 ('jpeg: a sample of a reduced decode is rounded down', J, 'codecs',
  'Clamp((int)(v + 128.5f))', 'Clamp((int)(v + 128f))'),
]
