# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# What SharpAstro.Tiff's TiffWriter says of a page beside its picture: which one it is of how many (filled in at the end), and its
# resolution as a fraction.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = 'FullyQualifiedName~TiffPageMarkTests'
W = 'src/SharpAstro.Tiff/TiffWriter.cs'
B = 'src/SharpAstro.Tiff/IfdBuilder.cs'
M = [
 ('pages: how many there are is never filled in', W, 'codecs', 'if (pageCount > 0) await', 'if (pageCount < 0) await'),
 ('pages: more than 16 bits hold wrap around', W, 'codecs', '_pageCount <= ushort.MaxValue ? _pageCount : 0', '_pageCount'),
 ('pages: a total an earlier flush wrote stays', W, 'codecs', 'if (pageCount > 0) await', 'if (pageCount > 0 && _pageCount <= ushort.MaxValue) await'),
 ('pages: a stopped flush is taken as done', W, 'codecs', 'if (_flushed) return;', 'if (_flushed) return; _flushed = true;'),
 ('pages: the one past the last number has the first one again', W, 'codecs', 'var isNumbered = _pageCount <= ushort.MaxValue;', 'var isNumbered = true;'),
 ('pages: a single one is one of several', W, 'codecs', 'if (_pageCount > 1) await', 'if (_pageCount > 0) await'),
 ('pages: those added after a flush are not finished', W, 'codecs', '_flushed = false; // there is something new to finish', ''),
 ('pages: the place of a mark is that of the entry behind it', B, 'codecs', '_entries.Keys.Count(key => key < tag)', '_entries.Keys.Count(key => key <= tag)'),
 ('resolution: whole pixels an inch only', B, 'codecs', 'if (!(value is > 0 and < uint.MaxValue))', 'if (!(value is > 0 and < uint.MaxValue) || value > 0)'),
 ('resolution: convergents only', B, 'codecs', 'while (low < high)', 'while (low < 0)'),
 ('resolution: does not stop at the number given', B, 'codecs', 'return (double)numerator / denominator == value;', 'return false;'),
 ('resolution: a step forgets the one before', B, 'codecs', '(before, last) = (last, Step(high));', 'last = Step(high);'),
 ('resolution: a denominator there is no room for is taken', B, 'codecs', 'if (last.Denominator > 0) room', 'if (last.Denominator < 0) room'),
]
