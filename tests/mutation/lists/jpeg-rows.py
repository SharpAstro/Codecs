# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg's JpegRowReader and the resumable engine under it (Codecs #141): the walk at open that picks whole
# planes, the rule that a unit begins only when no row is ready, what has to survive between calls, and the error that
# repeats. Also the restart markers behind padded intervals (Codecs #159): which RSTn the look-ahead takes, the number
# expected after a seek, and the look-ahead itself.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = ('FullyQualifiedName~JpegRowReaderTests|FullyQualifiedName~JpegResumedDecodeTests|'
          'FullyQualifiedName~JpegStripDecodeTests|FullyQualifiedName~JpegRegionDecodeTests|'
          'FullyQualifiedName~JpegRestartPaddingTests')
C = 'src/SharpAstro.Jpeg/JpegCore.cs'
R = 'src/SharpAstro.Jpeg/JpegRowReader.cs'
WALK = ('while (m != 0xd9)\n            {\n                if (m == 0xda)\n                    return true;\n'
        '                if (!WalkMarker(m))')
ZEROS = ('if (Drain(ref sink))\n                return false;\n\n            var u = _s.UnitsPushed;\n'
         '            BeginUnit();\n            for (var k = 0;')
M = [
 ('walk: a further SOS behind the first scan is ignored', C, 'codecs',
  WALK, WALK.replace('return true;', 'break;')),
 ('walk: a colour marker behind the first scan is ignored', C, 'codecs',
  'return _s.Jfif != jfif || _s.App14ColorTransform != app14;', 'return false;'),
 ('walk: does not stop at EOI and looks into a second JPEG behind it', C, 'codecs',
  WALK, WALK.replace('while (m != 0xd9)', 'while (m != -1)')
            .replace('if (!WalkMarker(m))', 'if (m != 0xd9 && m != 0xd8 && !WalkMarker(m))')),
 ('a unit is begun while rows are still ready', C, 'codecs',
  'return _limit < _s.OutEnd && _s.NextOut >= _limit;',
  'return _limit < _s.OutEnd && _s.NextOut >= _limit && !NextRowIsReady();'),
 ('the zero units behind an early end of the scan are lost when a call stops among them', C, 'codecs',
  ZEROS, ZEROS.replace('return false;', 'return true;')),
 ('the rest of the marker loop is skipped after a streamed scan', C, 'codecs',
  '_s.NextMarker = m;\n        _s.Stage = Stage.Markers;',
  '_s.NextMarker = m;\n        _s.Stage = _s.StreamedScan ? Stage.Complete : Stage.Markers;'),
 ('the error of a failed call is not repeated on the next one', R, 'codecs',
  '_error?.Throw();', ''),
 ('restart: the look-ahead takes any RSTn, not the next in the cycle', C, 'codecs',
  'code != 0xD0 + _s.NextRestart', 'code is < 0xD0 or > 0xD7'),
 ('restart: the expected RSTn number is not set after a seek', C, 'codecs',
  '_s.NextRestart = interval & 7;', ''),
 ('restart: bytes before the marker are not looked past', C, 'codecs',
  ' && !(_marker == 0xff && SkipToRestartMarker())', ''),
]
