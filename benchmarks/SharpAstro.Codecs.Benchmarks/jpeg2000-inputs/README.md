# JPEG 2000 benchmark inputs

Four of the six 8-bit RGB 9/7 JP2 images of the Internet Archive scan IA_addresssettingfo01miss (1861, public
domain): 768x1286, 2303x3857, 821x1348 and 2461x4042. They are the JPXDecode streams of a PDF made from that scan,
cut out at the JP2 signature and unchanged. The other two (819x1359 and 2455x4076) are the committed fixtures
`Fixtures/jpeg2000-lossy/ia-addresssettingfo01miss-p1.jp2` and `-p1-large.jp2`, the same scan.

They are used by `--jpeg2000-alloc-report --six` (six images, sustained decoding), copied to the output directory
beside the others under `jpeg2000/`. They are not test fixtures.
