# Deliberate bugs for tests/mutation/mutate.py, one at a time.
# SharpAstro.Jpeg2000's decode of tiled images (Codecs #160): the tile headers' precedence, packets across tile-parts
# and empty resolutions, a tile's geometry and place, what is kept from one tile to the next, and the refusals.
# An entry: (what the bug is, the file, which tests must see it, the text to find exactly once, what to put there).
# When the code under a bug changes, the run says NOT APPLIED and fails: update the entry, do not delete it.
FILTER = ('FullyQualifiedName~Jpeg2000TileTests|FullyQualifiedName~Jpeg2000TileHeaderTests'
          '|FullyQualifiedName~Jpeg2000RowReaderTests')
R = 'src/SharpAstro.Jpeg2000/CodestreamReader.cs'
G = 'src/SharpAstro.Jpeg2000/Geometry.cs'
T = 'src/SharpAstro.Jpeg2000/Tier2.cs'
L = 'src/SharpAstro.Jpeg2000/Jpeg2000Decoder.Tiles.cs'
W = 'src/SharpAstro.Jpeg2000/Jpeg2000RowReader.cs'
M = [
 ('an empty resolution has a packet', T, 'codecs',
  'if (resolution.Bounds.IsEmpty) return;', ''),
 ('packets do not go on into the next tile-part', T, 'codecs',
  'while (Offset >= End && _part + 1 < _parts.Length)', 'while (Offset < 0)'),
 ('the tile COD wins over the tile COC', R, 'codecs',
  'own.Coc.GetValueOrDefault(c) ?? own.Cod?.Style ?? header.ComponentCoding[c]',
  'own.Cod?.Style ?? own.Coc.GetValueOrDefault(c) ?? header.ComponentCoding[c]'),
 ('the reduction is capped by the first tile alone', R, 'codecs',
  'foreach (var tile in Tiles)\n', 'foreach (var tile in Tiles[..1])\n'),
 ('a tile is built as the whole image', G, 'codecs',
  'var region = tile ?? new Rect(', 'var region = new Rect('),
 ('a resolution over one precinct is read', G, 'codecs',
  'RefuseSeveralPrecincts(resolutions);\n\n', ''),
 ('the first tile\'s styles are used for every tile', L, 'codecs',
  'header.ForTile(tile), tile, reduce', 'header.ForTile(header.Tiles[0]), tile, reduce'),
 ('a tile\'s place at a reduction is rounded down', L, 'codecs',
  'TileOffset(place, image, elementsPerPixel)',
  'TileOffset(new Rect(tile.Bounds.X0 >> reduce, place.Y0, place.X1, place.Y1), image, elementsPerPixel)'),
 ('a tile\'s planes are not handed to the next', L, 'codecs',
  'GiveBack(planes, arrays);', ''),
 ('only the first tile must share a wavelet', L, 'codecs',
  'foreach (var tile in header.Tiles)\n        {\n            var transform',
  'foreach (var tile in header.Tiles[..1])\n        {\n            var transform'),
 ('the resolution levels of the tiles are not bounded', L, 'codecs',
  'if (resolutions > Jpeg2000Limits.MaxResolutions)', 'if (resolutions < 0)'),
 ('a row reader\'s strip crosses a tile row', W, 'codecs',
  'Math.Min(StripRows, Math.Min(rows - done, _rowEnd - y))', 'Math.Min(StripRows, rows - done)'),
 ('a row reader writes every tile to the first columns', W, 'codecs',
  'strip.Slice(y * imageRow + tile.X * perPixel', 'strip.Slice(y * imageRow'),
 ('a row reader uses one tile\'s transform for its neighbour', W, 'codecs',
  'new Tile(components, header.MultipleComponentTransform', 'new Tile(components, _header.Tiles[first].MultipleComponentTransform'),
]
