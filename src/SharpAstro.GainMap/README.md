# SharpAstro.GainMap

The format-independent half of gain-map HDR: the per-channel metadata (Adobe hdrgm 1.0 and ISO/TS 21496-1), the
display-adaptive reconstruction of HDR from an SDR base and a gain map, the sRGB and Rec. 709 transfer functions, and
an ISO/TS 21496-1 binary metadata reader. It does not find a gain map in a file: [SharpAstro.Jpeg.GainMap](https://www.nuget.org/packages/SharpAstro.Jpeg.GainMap)
(Ultra HDR JPEG) and [SharpAstro.Heif](https://www.nuget.org/packages/SharpAstro.Heif) do, and both build on this package, so most callers want one of those
or the [SharpAstro.Codecs](https://www.nuget.org/packages/SharpAstro.Codecs) facade instead.

```bash
dotnet add package SharpAstro.GainMap
```

## Usage

```csharp
using SharpAstro.Codecs.Abstractions;
using SharpAstro.GainMap;
using SharpAstro.Jpeg;   // GainMapMetadata

RasterImage hdr = GainMapReconstructor.ReconstructFromSrgb8(
    sdrRgb, width, height, baseChannels: 3,
    gainMap, mapWidth, mapHeight, mapChannels: 1,
    metadata, displayHeadroom: metadata.HdrCapacityMax);   // linear RGB floats, 1.0 = SDR white

GainMapMetadata fromHeif = Iso21496Metadata.Parse(tmapPayload);
```

A display headroom of 1.0 gives back the SDR base; `HdrCapacityMax` gives the full HDR the file was authored with.
`ReconstructFromLinear` takes a base of any bit depth as linear floats. Malformed or out-of-range metadata throws
`InvalidDataException`.

Pure managed, AOT compatible, `net10.0`, released in lockstep with the other SharpAstro codecs. Public domain ([Unlicense](https://github.com/SharpAstro/Codecs/blob/master/UNLICENSE)). What each codec does and does not support is in [CODECS.md](https://github.com/SharpAstro/Codecs/blob/master/CODECS.md); more in the [Codecs repository](https://github.com/SharpAstro/Codecs).
