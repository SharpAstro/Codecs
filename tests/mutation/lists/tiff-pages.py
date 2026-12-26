# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# What SharpAstro.Tiff's TiffWriter says of a page beside its picture: which one it is of how many (filled in at the end), and its
# resolution as a fraction.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~TiffPageMarkTests'
W = 'src/SharpAstro.Tiff/TiffWriter.cs'
B = 'src/SharpAstro.Tiff/IfdBuilder.cs'
M = [
 ('pages: how many there are is never filled in', W, 'codecs', 'if (pageCount > 0 && _pageCount <= ushort.MaxValue)', 'if (pageCount < 0)'),
 ('pages: more than 16 bits hold wrap around', W, 'codecs', 'if (pageCount > 0 && _pageCount <= ushort.MaxValue)', 'if (pageCount > 0)'),
 ('pages: the one past the last number has the first one again', W, 'codecs', 'var isNumbered = _pageCount <= ushort.MaxValue;', 'var isNumbered = true;'),
 ('pages: a single one is one of several', W, 'codecs', 'if (_pageCount > 1) await', 'if (_pageCount > 0) await'),
 ('pages: those added after a flush are not finished', W, 'codecs', '_flushed = false; // there is something new to finish', ''),
 ('pages: the place of a mark is that of the entry behind it', B, 'codecs', '_entries.Keys.Count(key => key < tag)', '_entries.Keys.Count(key => key <= tag)'),
 ('resolution: whole pixels an inch only', B, 'codecs', 'while (value is > 0 and < uint.MaxValue && ', 'while (value < 0 && '),
 ('resolution: does not stop at the number given', B, 'codecs', 'numerator / denominator != value', 'denominator > 0'),
 ('resolution: a step forgets the one before', B, 'codecs', 'before = (numerator, denominator);', ''),
 ('resolution: a denominator there is no room for is taken', B, 'codecs', 'next.Numerator <= uint.MaxValue && next.Denominator <= uint.MaxValue', 'next.Numerator <= uint.MaxValue'),
]
