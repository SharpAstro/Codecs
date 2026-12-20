# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's pixel passes: the shared round/shift/clamp (PixelLevel) and DecodeGray8's pass.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~Jpeg2000Raster|FullyQualifiedName~Jpeg2000Gray8|FullyQualifiedName~Jpeg2000Cmyk8|FullyQualifiedName~Jpeg2000Rgba8|FullyQualifiedName~Jpeg2000ReducedResolution'
G = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Gray8.cs'
C = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Cmyk8.cs'
L = 'src/SharpAstro.Jpeg2000/PixelLevel.cs'
R = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Raster.cs'
M = [
 ('gray8: the scalar tail stops one pixel short', G, 'codecs',
  'for (; i < output.Length; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);\n    }\n}',
  'for (; i < output.Length - 1; i++) output[i] = (byte)PixelLevel.Level(plane[i], shift, maximum);\n    }\n}'),
 ('gray8: the vector body loads one vector twice', G, 'codecs',
  'var c = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + 2 * width)), shiftVector, upper));',
  'var c = Vector.AsVectorUInt32(PixelLevel.Level(Vector.LoadUnsafe(ref p, (nuint)(i + width)), shiftVector, upper));'),
 ('9/7 samples are truncated instead of rounded to even', L, 'codecs',
  'Vector.Round(samples, MidpointRounding.ToEven) + shift',
  'Vector.Truncate(samples) + shift'),
 ('the shift is left out of the 5/3 scalar form', L, 'codecs',
  'Math.Clamp(sample + shift, 0, maximum);',
  'Math.Clamp(sample, 0, maximum);'),
 ('the upper rail of the shared 5/3 vector clamp is maximum - 1', L, 'codecs',
  'Vector.Max(Vector.Min(samples + shift, maximum), Vector<int>.Zero)',
  'Vector.Max(Vector.Min(samples + shift, maximum - Vector<int>.One), Vector<int>.Zero)'),
 ('cmyk8: the scalar integer tail stops one pixel short', C, 'codecs',
  'for (; i < output.Length / 4; i++)\n        {\n            var o = i * 4;\n            output[o] = Level(p0[i], shift, maximum);\n            output[o + 1] = Level(p1[i], shift, maximum);\n            output[o + 2] = Level(p2[i], shift, maximum);\n            output[o + 3] = Level(p3[i], shift, maximum);\n        }\n    }\n}',
  'for (; i < output.Length / 4 - 1; i++)\n        {\n            var o = i * 4;\n            output[o] = Level(p0[i], shift, maximum);\n            output[o + 1] = Level(p1[i], shift, maximum);\n            output[o + 2] = Level(p2[i], shift, maximum);\n            output[o + 3] = Level(p3[i], shift, maximum);\n        }\n    }\n}'),
 ('cmyk8: components 0 and 1 swapped in the integer word', C, 'codecs',
  '(Level(Vector.LoadUnsafe(ref a, (nuint)i))\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref b, (nuint)i)), 8)\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref c, (nuint)i)), 16)\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref d, (nuint)i)), 24)).StoreUnsafe(ref o, (nuint)i);\n            }\n\n            Vector<uint> Level(Vector<int>',
  '(Level(Vector.LoadUnsafe(ref b, (nuint)i))\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref a, (nuint)i)), 8)\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref c, (nuint)i)), 16)\n                 | Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref d, (nuint)i)), 24)).StoreUnsafe(ref o, (nuint)i);\n            }\n\n            Vector<uint> Level(Vector<int>'),
 ('cmyk8: the fourth byte of a float pixel is left at 255', C, 'codecs',
  '| Vector.ShiftLeft(Level(Vector.LoadUnsafe(ref d, (nuint)i)), 24)).StoreUnsafe(ref o, (nuint)i);\n            }\n\n            Vector<uint> Level(Vector<float>',
  '| Vector.Create(0xFF000000u)).StoreUnsafe(ref o, (nuint)i);\n            }\n\n            Vector<uint> Level(Vector<float>'),
 ('cmyk8: the float scalar tail truncates instead of rounding', C, 'codecs',
  'output[o] = Level(p0[i], shift, maximum);\n            output[o + 1] = Level(p1[i], shift, maximum);\n            output[o + 2] = Level(p2[i], shift, maximum);\n            output[o + 3] = Level(p3[i], shift, maximum);\n        }\n    }\n\n    internal static void CmykFromIntegers',
  'output[o] = Level((float)Math.Truncate(p0[i]), shift, maximum);\n            output[o + 1] = Level((float)Math.Truncate(p1[i]), shift, maximum);\n            output[o + 2] = Level((float)Math.Truncate(p2[i]), shift, maximum);\n            output[o + 3] = Level((float)Math.Truncate(p3[i]), shift, maximum);\n        }\n    }\n\n    internal static void CmykFromIntegers'),
 ('raster: the + max / 2 is left out of the 8-bit scale', R, 'codecs',
  '(level * 255 + maximum / 2) / maximum', '(level * 255) / maximum'),
 # Not 'every depth goes through the scale': at 16 bits it is (level * 65535 + 32767) / 65535, which is level for every
 # level 0..65535, so that bug changes no sample and no test can see it (it was MISSED). What the test of the depth
 # decides is which samples skip the scale; taking 9 to 15 bits for 16 sends them out unscaled.
 ('raster: samples of 9 to 15 bits are taken for 16-bit and left unscaled', R, 'codecs',
  'depth == 16 ? level : (level * 65535L', 'depth > 8 ? level : (level * 65535L'),
 ('raster: red and green swapped in the pending-ICT pass', R, 'codecs',
  'Put(bytes, words, wide, depth, maximum, i * 3, PixelLevel.Level(red, shift, maximum));\n                Put(bytes, words, wide, depth, maximum, i * 3 + 1, PixelLevel.Level(green, shift, maximum));',
  'Put(bytes, words, wide, depth, maximum, i * 3, PixelLevel.Level(green, shift, maximum));\n                Put(bytes, words, wide, depth, maximum, i * 3 + 1, PixelLevel.Level(red, shift, maximum));'),
 ('raster: the integer tail stops one pixel short', R, 'codecs',
  'for (int i = 0, o = c; i < pixels; i++, o += components) Put(bytes, words, wide, depth, maximum, o, PixelLevel.Level(integer[i]',
  'for (int i = 0, o = c; i < pixels - 1; i++, o += components) Put(bytes, words, wide, depth, maximum, o, PixelLevel.Level(integer[i]'),
 ('raster: UInt16 is written in the other byte order', R, 'codecs',
  'words[slot] = (ushort)(depth == 16 ? level : (level * 65535L + maximum / 2) / maximum);',
  'words[slot] = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)(depth == 16 ? level : (level * 65535L + maximum / 2) / maximum));'),
]
