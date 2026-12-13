# SharpAstro.Jpeg.GainMap

Ultra HDR JPEGs: a normal SDR JPEG with a gain map beside it, which a capable display uses to show HDR (Adobe hdrgm
1.0, Android Ultra HDR). It reads one into its base, gain map and metadata and reconstructs HDR for any display
headroom, and it writes one by fitting a gain map to an HDR and SDR pair and splicing it around any baseline JPEG, so
neither rendition is re-encoded. Files it writes are read by Chromium. Built on [SharpAstro.Jpeg](https://www.nuget.org/packages/SharpAstro.Jpeg) and
[SharpAstro.GainMap](https://www.nuget.org/packages/SharpAstro.GainMap).

```bash
dotnet add package SharpAstro.Jpeg.GainMap
```

## Usage

```csharp
using SharpAstro.Codecs.Abstractions;
using SharpAstro.Jpeg;

if (JpegGainMap.TryRead(File.ReadAllBytes("ultrahdr.jpg"), out GainMapImage? image))
{
    RasterImage hdr = image.ReconstructHdr(image.Metadata.HdrCapacityMax);   // linear floats, 1.0 = SDR white
    RasterImage sdr = image.ReconstructHdr(1.0);                             // exactly the base
}

// Writing: hdrLinear is linear RGB (1.0 = SDR white), sdrRgb your tone-mapped 8-bit rendition of it.
GainMapComputeResult map = JpegGainMap.Compute(hdrLinear, sdrRgb, width, height);
byte[] ultraHdr = JpegGainMap.Assemble(
    JpegEncoder.Encode(sdrRgb, width, height, channels: 3),
    JpegEncoder.Encode(mapAsRgb, map.Width, map.Height, channels: 3),   // map.GainMapGray8 expanded to RGB
    map.Metadata);
```

`TrySplit` finds the two JPEGs without decoding them. Through [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) an Ultra HDR file decodes
transparently: the float tier is the HDR, the 8-bit tier the SDR base.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
