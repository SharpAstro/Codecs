# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's pixel passes: the shared round/shift/clamp (PixelLevel) and DecodeGray8's pass.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jpeg2000Gray8|FullyQualifiedName~Jpeg2000Rgba8|FullyQualifiedName~Jpeg2000ReducedResolution'
G = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Gray8.cs'
L = 'src/SharpAstro.Jpeg2000/PixelLevel.cs'
M = [
 ('gray8: the scalar tail stops one pixel short', G, 'codecs',
  'for (; i < output.Length; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);\n    }\n}',
  'for (; i < output.Length - 1; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);\n    }\n}'),
 ('gray8: the vector body stops one vector short', G, 'codecs',
  'for (; i <= output.Length - 4 * width; i += 4 * width)\n        {\n            // ints',
  'for (; i <= output.Length - 5 * width; i += 4 * width)\n        {\n            // ints'),
 ('9/7 samples are truncated instead of rounded to even', L, 'codecs',
  'Vector.Round(samples, MidpointRounding.ToEven) + shift',
  'Vector.Truncate(samples) + shift'),
 ('the shift is left out of the 5/3 scalar form', L, 'codecs',
  'Math.Clamp(sample + shift, 0, maximum);',
  'Math.Clamp(sample, 0, maximum);'),
 ('the upper rail of the shared 5/3 vector clamp is maximum - 1', L, 'codecs',
  'Vector.Max(Vector.Min(samples + shift, maximum), Vector<int>.Zero)',
  'Vector.Max(Vector.Min(samples + shift, maximum - Vector<int>.One), Vector<int>.Zero)'),
]
