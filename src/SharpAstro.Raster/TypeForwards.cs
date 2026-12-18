using System.Runtime.CompilerServices;

// RGBAColor32 was declared in this assembly up to 3.46 and is in SharpAstro.Codecs.Abstractions since 4.0, under the
// same namespace. DIR.Lib 13.0 was built against Raster 3.46 and names it here ([SharpAstro.Raster]SharpAstro.Raster.
// RGBAColor32); this forward lets such a binary run with Raster 4.0 without a rebuild. A source build never sees it.
[assembly: TypeForwardedTo(typeof(SharpAstro.Raster.RGBAColor32))]
