# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Svg's limit tests (#126): they bound a read's work with SvgReadCounts and the pinned defaults, never a clock.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# Tests: 'codecs' = the SVG and scene tests of Codecs.
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
D = 'src/SharpAstro.Svg/SvgDocument.cs'
B = 'src/SharpAstro.Svg/SvgSceneBuilder.cs'
P = 'src/SharpAstro.Svg/SvgSceneBuilder.Paint.cs'
S = 'src/SharpAstro.Svg/SvgSceneBuilder.Style.cs'
R = 'src/SharpAstro.Svg/SvgReader.cs'
M = [
 ('the default element limit is doubled', D, 'codecs',
  'public int MaxElements { get; init; } = 1 << 21;',
  'public int MaxElements { get; init; } = 1 << 22;'),
 ('a pattern used again is walked again, not charged from the cache', P, 'codecs',
  'if (_patterns.TryGetValue(server, out var cached) && cached.Box == box && cached.Viewport == viewport)',
  'if (false && _patterns.TryGetValue(server, out var cached) && cached.Box == box && cached.Viewport == viewport)'),
 ('the element charge allows a thousand more than the limit', B, 'codecs',
  'if (++_visits > options.MaxElements)',
  'if (++_visits > options.MaxElements + 1000)'),
 ("the var() budget is 2^24 characters, not the option's", S, 'codecs',
  'if ((_substitution -= found.Length) < 0)',
  'if ((_substitution -= found.Length) < -(1L << 24))'),
 ('the default entity limit is 2^40', D, 'codecs',
  'public long MaxEntityCharacters { get; init; } = 1L << 22;',
  'public long MaxEntityCharacters { get; init; } = 1L << 40;'),
 ("the caller's entity limit is not handed to the XML reader", R, 'codecs',
  'MaxCharactersFromEntities = options.MaxEntityCharacters,',
  'MaxCharactersFromEntities = 0,'),
]
