// SCANsat map compositing on the GPU (all modes).
//
// A full-screen Blit shader that reproduces SCANmap.getPartialMap on the GPU. Originally the
// Visual mode only (so SCANsat no longer needs a CPU-readable copy of each body's ScaledSpace
// textures - the RSS RAM hog); now branches on _MapMode to also draw Altimetry / Slope / Biome,
// plus the resource overlay. The point for the non-Visual modes is latency/UX (instant recolour
// on palette / clamp / setting changes, no per-frame CPU scanline loop), NOT RAM.
//
// Data flow: the C# side (SCANmap.tryRenderGPU) uploads the mode's already-computed CPU data as a
// texture - elevation (big_heightmap), biome index (biome_indexmap), resource abundance
// (resourceCache) - plus 1-D palette LUTs baked by SCANcolorUtil.heightToColor (so map + legend
// stay pixel-consistent). The shader does the coverage mask + LUT/colorize + overlay + terminator.
//
// Coverage stencil is now the raw 16-bit SCANdata.coverage, packed R=low byte / G=high byte.
//
// NOTE: rebuild the scan_shaders asset bundles (SCANsat -> Build All Bundles, Unity 2019.4.18f1)
// after any change here; the C# side sets every uniform below each frame, and a uniform the loaded
// bundle does not know is silently ignored, so DLL and bundle can be updated independently.
// Data-texture ORIENTATION (the geo UV mappings below) is the main thing to verify in-game - if a
// mode is mirrored/flipped, adjust geoUVOf / biomeCoords (same class of fix as Visual's
// `fLon = 1 - fLon`). _BiomeMap does not read geoUVOf at all: it is Kopernicus/stock
// CBAttributeMapSO data whose layout GetAtt defines, so it reads biomeCoords / biomeAt instead.
Shader "Hidden/SCANsat/VisualComposite"
{
	Properties
	{
		_ScaledColor ("Scaled Color", 2D) = "gray" {}
		_ScaledNormal ("Scaled Normal", 2D) = "bump" {}
		_NormalYChannel ("Normal Y channel (0 = blue, 1 = green)", Float) = 0
		_GasRamp ("Gas Giant Colour Ramp", 2D) = "gray" {}
		_GasGiant ("Scaled Color Is A Cloud Pattern", Float) = 0
		_CoverageFlags ("Coverage Flags", 2D) = "black" {}
		_ElevationTex ("Elevation", 2D) = "black" {}
		_HeightMap ("Memory-Mapped Height Map (underfill)", 2D) = "black" {}
		_ResourceTex ("Resource Abundance", 2D) = "black" {}
		_PaletteLUT ("Palette LUT", 2D) = "white" {}
		// Cosmetic sweep reveal. Defaults render the whole map (SweepY >= 1) so a fresh
		// Material is fully revealed even if the C# side never sets these (bundle/DLL skew).
		_SweepY ("Sweep Reveal", Float) = 1
		_SweepBand ("Sweep Band (rows)", Float) = 2
		_MapMode ("Map Mode", Float) = 3
		_RedlineColor ("Redline", Color) = (1,0,0,1)
		// Defaults that keep an unset material drawing the whole map the classic way.
		_RowMin ("Row Min", Float) = 0
		_RowMax ("Row Max", Float) = 1000000
		_HasSource ("Has Visual Source", Float) = 1
		_UseMirage ("Drawn From Mirage Tiles (Visual colour or Altimetry height)", Float) = 0
		_MirageTiles ("Mirage Colour Tiles", 2D) = "gray" {}
		_MirageNormals ("Mirage Normal Tiles", 2D) = "gray" {}
		_MirageIndirection ("Mirage Tile Slots", 2D) = "black" {}
		_MirageDetail ("Mirage Window Bound", Float) = 0
		_MirageDetailTiles ("Mirage Window Colour Tiles", 2D) = "gray" {}
		_MirageDetailNormals ("Mirage Window Normal Tiles", 2D) = "gray" {}
		_MirageDetailIndirection ("Mirage Window Tile Slots", 2D) = "black" {}
		_MirageEmissive ("Mirage Night Light Tiles", 2D) = "black" {}
		_MirageDetailEmissive ("Mirage Window Night Light Tiles", 2D) = "black" {}
		_EmissiveColor ("Night Light Tint", Color) = (1,1,1,1)
		_EmissiveLightMode ("Night Light Mode (-1 night, 0 always, 1 day)", Float) = -1
		_HasElevation ("Has Elevation", Float) = 1
		_OutputAlpha ("Output Alpha", Float) = 1
		_ResGreyBlend ("Resource Below-Range Or Empty Grey Blend", Float) = 0.3
	}
	SubShader
	{
		Cull Off ZWrite Off ZTest Always

		// Uniforms and helpers of both passes. A pass compiles only what it uses, so the height pass's few
		// samplers do not count against the map pass's limit (16 on D3D11 and Metal - taken in full: the two palette ramps share one Nx2 LUT so _HeightMap has a slot).
		CGINCLUDE
			#include "UnityCG.cginc"

			sampler2D _ScaledColor;
			sampler2D _ScaledNormal;
			sampler2D _GasRamp;         // 1-D (2xN) colour gradient a gas giant's cloud pattern is looked up in
			sampler2D _CoverageFlags;   // 360x180, point-sampled. R=low byte, G=high byte of SCANdata.coverage Int16
			sampler2D _ElevationTex;    // mapW x mapH, R = raw elevation (metres); from big_heightmap. Addressed per _PixelSpace; elevAt() underfills its unsampled cells from _HeightMap
			sampler2D _ResourceTex;     // resW x resH, R = abundance fraction [0,1]; from resourceCache. Addressed per _PixelSpace
			sampler2D _PaletteLUT;      // 1024x2 ramps baked from heightToColor: row 0 (v = 0.25) the colour one, row 1 (v = 0.75) grey for LoRes-only altimetry - one slot for both
			sampler2D _BiomeLUT;        // 1-D (biomeCount x1) stock biome mapColors, indexed by biome fraction

			// Projection / map framing (mirror SCANmap fields)
			float _MapWidth;
			float _MapHeight;
			float _MapScale;
			float _LonOffset;
			float _LatOffset;
			float _Projection;      // 0 Rectangular, 1 KavrayskiyVII, 2 Polar, 3 Orthographic

			float _MapMode;         // 0 Altimetry, 1 Slope, 2 Biome, 3 Visual (mapType enum)

			// Visual layer
			float _ColorMode;       // 1 colour, 0 grayscale
			float _HasNormal;       // 1 if a normal map is bound
			float _NormalYChannel;  // 1: Y in green (DXT5nm, BC5); 0: Y in blue (uncompressed RGB normals)
			float _GasGiant;        // 1: _ScaledColor is a cloud pattern, not a colour map (see gasColor)

			// Drawn from a Mirage body's tiles instead of the CPU-side sources (SCANmirageAtlas): one cube
			// level of the whole body in an atlas of slots (a tile and its border), level 0's six in slots 0-5.
			// 1: Visual samples the colour atlases (mirageUV) and Altimetry reads its heights live from the
			// height tiles through mirageHeight - the two modes are exclusive per composite, so this one flag
			// says which source the map draws from for both. No new sampler: the map pass already references
			// these for its Visual branch.
			float _UseMirage;
			sampler2D _MirageTiles;       // colour, bilinear: a slot's border keeps the filter seamless across tiles
			sampler2D _MirageNormals;     // normals in the same slots, BC5: r = 0.5 - 0.5 east, g = 0.5 - 0.5 north. Bound when _HasNormal
			sampler2D _MirageIndirection; // per tile of the level, point-sampled at (tx, face * n + ty): rg = slot column and row / 255, a = 1 once landed
			float4 _MirageU[6];           // per dominant axis (+X, -X, +Y, -Y, +Z, -Z): u = (d.U / |d.N| + 1) / 2; w = Mirage's face index
			float4 _MirageV[6];           // the same for v
			float4 _MirageTile;           // x = tiles per face edge at the level (2^level), y = tile px, z = border px, w = slot px
			float4 _MirageAtlas;          // x = slots per atlas row, y = 1 / atlas px
			// A window map's own tiles at a deeper level (the zoom map), over the whole-body ones above: the same
			// slot geometry (_MirageTile.yzw), its own level, atlas and indirection, holding only the tiles
			// under the window
			float _MirageDetail;                 // 1: a window is bound
			sampler2D _MirageDetailTiles;
			sampler2D _MirageDetailNormals;
			sampler2D _MirageDetailIndirection;
			float _MirageDetailLevel;            // tiles per face edge at the window's level
			float4 _MirageDetailAtlas;           // x = slots per atlas row, y = 1 / atlas px
			// Night lights (pass 2): Mirage's emissive tiles in the colour tiles' slots, one channel (BC4), tinted and
			// lit as the body's own material has them - _EmissiveLightMode -1 at night, 0 always, 1 by day
			sampler2D _MirageEmissive;
			sampler2D _MirageDetailEmissive;
			float4 _EmissiveColor;
			float _EmissiveLightMode;
			float4 _SunDir;   // the subsolar point as a direction, the way mirageLocate makes one from a lon/lat
			// The height pass binds a body's height atlases to the same names; a tile holds fractions of the
			// PQSMod's span: offset + scale * h metres
			float _MirageHeightScale;
			float _MirageHeightOffset;

			// Where the height pass's pixels are, from SCANmap in double: each column's and row's raw coordinate
			// (r cos, g sin, b degrees; a column's a: 1 where |cos| beats |sin|, for the face tie), and an
			// orthographic window's centre, east and north. The GPU's own trig is tenths of a texel out. A table's
			// second row: the biome map texel the column's longitude (r) or the row's latitude (r) falls on, and
			// for a row past a pole (g = 1) the longitude half the map round.
			sampler2D _HeightColumns;
			sampler2D _HeightRows;

			// Orthogonal projection indicators
			float _CenteredLon;
			float4 _OrthoCentre;
			float4 _OrthoEast;
			float4 _OrthoNorth;
			float4 _OrthoMeridian;   // the equator under the centre: (cos lon, 0, sin lon)

			// Altimetry / Slope / Biome underlay
			sampler2D _HeightMap;    // the body's memory-mapped Height DDS (SCANSAT_BODY_TEXTURES heightMap), equirect in the KSP planet-pack layout heightCoords reads; R = terrain fraction 0..1 over [_TerrainMin, _TerrainRange]. Every read gates on _HeightMapSize.w
			float4 _HeightMapSize;   // x = width, y = height, z = unused, w = 1 when a Height map is bound, else 0
			float _TerrainMin;      // LUT domain min (metres)
			float _TerrainRange;    // LUT domain range (metres)
			float _SlopeCutoff;
			float4 _SlopeLoColorOne;
			float4 _SlopeHiColorOne;
			float4 _SlopeLoColorTwo;
			float4 _SlopeHiColorTwo;

			// Kopernicus's Biome Map.
			// Stored as an R8 texture with each texel storing the raw biome index (.r = index/255 - NOT a fraction).
			// CBAttributeMapSO.GetAtt reads (column 0 at 90 E, longitude decreasing westward; row 0 south pole):
			// see biomeCoords / biomeAt for the lookup and SCANmap.biomeTexture for the copy.
			sampler2D _BiomeMap;
			float4 _BiomeMapSize;  // Biome Map Dimensions: x = width, y = height, z = number of biomes, w = 1 if biomes are present else 0
			float _BiomeTransparency;
			float _BiomeBorder;     // 1 draw white biome borders
			float _HasElevation;    // 1 when the body has terrain to sample for the underlay (the map's pqs flag); 0 keeps it grey

			// Resource overlay
			float _ResourceActive;  // 1 apply resource overlay on top of the base colour
			float4 _ResMinColor;
			float4 _ResMaxColor;
			float _ResMinRange;     // 0..100
			float _ResMaxRange;     // 0..100
			float _ResTransparency; // 0..1 (config /100)

			// Terminator
			float _Terminator;      // 1 on
			float _SunLonCenter;
			float _SunLatCenter;
			float _Gamma;

			float4 _UnscannedColor;
			float4 _ClearColor;
			float4 _GreyColor;      // palette.Grey (for below-range or empty resource)

			// Cosmetic sweep reveal (matches the CPU modes' line-by-line render look).
			float _SweepY;                 // revealed fraction in texture-row space (uv.y). >=1 = done, no redline.
			float _SweepBand;              // redline thickness in rows
			float4 _RedlineColor;          // the advancing scanline colour

			// Data-texture addressing, one rule for the two cached data textures (elevation, resource):
			// 0 = geographic, the texture is an equirect grid of the whole globe, read at the pixel's
			// unprojected lon/lat (the big map, the planet overlay - their caches survive a projection
			// change or a re-centring); 1 = pixel space, the texture is the map's own window, filled per
			// rendered pixel and read at the pixel uv (the zoom map, RPM, the small map). Biome reads no
			// cached texture: _BiomeMap is the body's Kopernicus map whatever the source, so it always
			// goes through biomeCoords / biomeIndexAtScreen - geographic in both spaces.
			float _PixelSpace;

			// Rows outside [_RowMin, _RowMax] (map rows, inclusive) draw _ClearColor: RPM props reserve
			// screen rows this way (SCANmap.startLine/stopLine, the CPU path's mapHidden).
			float _RowMin;
			float _RowMax;

			float _Grid;        // 1: the small map's dotted 30-degree graticule
			float _HasSource;   // Visual: 0 when there is no colour texture for the body -> whole map _UnscannedColor (the old CPU fallback)
			float _BaseNone;    // 1: no base layer at all, every pixel starts as _UnscannedColor (the resource-only planet overlay)
			float _PlanetUV;    // 1: columns in the planet's ScaledSpace UV layout (u = 0 at 90 E, longitude decreasing) - the planet overlays
			float _OutputAlpha; // final multiplier on the whole colour (the terrain planet overlay is 90 percent)
			float _ResGreyBlend;   // resource overlay: blend toward grey for below-range or empty cells (resourceToColor32's Transparency argument)
			float _NoData;      // 1: no terrain (Altimetry/Slope on a body without PQS) or no biome map (Biome): black-white static like the CPU renderers
			float _NoiseSeed;   // re-rolled per pass by the C# side, so the static changes between passes rather than every frame

			static const float SCAN_PI = 3.14159265358979;
			static const float DEG2RAD = 0.0174532925199433;
			static const float RAD2DEG = 57.2957795130823;

			// Ensure lat / lon always in the range [-90.0, 90.0] and [-180.0, 180.0] respectively.
			// Supports rotations over the poles. Keeps float precision where possible.
			void normalizeRaw(inout float lon, inout float lat)
			{
				if (lat > 90.0) { lat = 90.0 - fmod(90.0 + lat, 180.0); lon += 180.0; }
				else if (lat < -90.0) { lat = -90.0 + fmod(90.0 - lat, 180.0); lon += 180.0; }
				lon = fmod(lon + 180.0, 360.0) - 180.0;  // Ensures lon > 180.0 is brought back in bounds.
				if (lon < -180.0) { lon = 180.0 - fmod(180.0 - lon, 360.0); }
			}

			// Pixel raw coords -> geographic lon/lat (degrees). Returns 0.0 for out-of-disc pixels, else 1.0.
			// A float, not a bool: FXC folds a bool return across the projection branches into a movc that
			// merges a bool with a float, and HLSLcc's Vulkan cross-compile fails on that ("ERROR missing
			// components in GetBitcastOp()"); which way FXC folds it depends on unrelated code below.
			float unproject(float lonRaw, float latRaw, out float lon, out float lat)
			{
				normalizeRaw(lonRaw, latRaw);
				lon = lonRaw;
				lat = latRaw;

				if (_Projection < 0.5)			// Rectangular
				{
					// Projection is 1:1 and normalize always forces values to be on-sphere
				}
				else if (_Projection < 1.5)			// KavrayskiyVII (lat unchanged)
				{
					float lonr = DEG2RAD * lonRaw;
					float latr = DEG2RAD * latRaw;
					lon = RAD2DEG * (lonr / sqrt(SCAN_PI * SCAN_PI / 3.0 - latr * latr) * 2.0 * SCAN_PI / 3.0);
					lat = latRaw;
				}
				else if (_Projection < 2.5)		// Polar
				{
					float lonr = DEG2RAD * lonRaw;
					float latr = DEG2RAD * latRaw;
					float lat0 = SCAN_PI / 2.0;
					if (lonr < 0.0) { lonr += SCAN_PI / 2.0; lat0 = -SCAN_PI / 2.0; }
					else { lonr -= SCAN_PI / 2.0; }
					lonr /= 1.3;
					latr /= 1.3;
					float p = sqrt(lonr * lonr + latr * latr);
					float c = asin(p);
					float gl = atan2(lonr * sin(c), p * cos(lat0) * cos(c) - latr * sin(lat0) * sin(c));
					gl = fmod(RAD2DEG * gl + 180.0, 360.0) - 180.0;
					if (gl <= -180.0) { gl = -180.0; }
					lon = gl;
					lat = RAD2DEG * asin(cos(c) * sin(lat0) + (latr * sin(c) * cos(lat0)) / p);
				}
				else							// Orthographic (plane distance 1.5)
				{
					float x = lonRaw * DEG2RAD / 1.5;
					float y = latRaw * DEG2RAD / 1.5;
					float c = x * x + y * y;  // c > 1 represents a point off the disk
					if (c > 1.0)
					{
						return 0.0;  // Value outside the projection.
					}

					float3 d = sqrt(1.0 - c) * _OrthoCentre.xyz + x * _OrthoEast.xyz + y * _OrthoNorth.xyz;
					float along = dot(d, _OrthoMeridian.xyz);
					float east = dot(d, _OrthoEast.xyz);
					lon = _CenteredLon + atan2(east, along) * RAD2DEG;
					lat = atan2(d.y, sqrt(along * along + east * east)) * RAD2DEG;
					normalizeRaw(lon, lat);
				}

				// Every comparison with NaN is false, so return value also checks for this.
				return (lat >= -90.0 && lat <= 90.0 && lon >= -180.0 && lon <= 180.0) ? 1.0 : 0.0;
			}

			// SCANcolorUtil.ConvertToGrayscale weights.
			float3 grayscale(float3 c)
			{
				float l = saturate(c.r * 0.2126 + c.g * 0.7152 + c.b * 0.0722);
				return float3(l, l, l);
			}

			float3 rgb2hsl(float3 c)
			{
				float mn = min(min(c.r, c.g), c.b);
				float mx = max(max(c.r, c.g), c.b);
				float l = (mn + mx) * 0.5;
				float h = 0.0, s = 0.0;
				if (mn != mx)
				{
					float d = mx - mn;
					s = l < 0.5 ? d / (mx + mn) : d / (2.0 - mx - mn);
					if (mx == c.r)      h = (c.g - c.b) / d + (c.g < c.b ? 6.0 : 0.0);
					else if (mx == c.g) h = (c.b - c.r) / d + 2.0;
					else                h = (c.r - c.g) / d + 4.0;
					h /= 6.0;
				}
				return float3(h, s, l);
			}

			float hue2rgb(float p, float q, float t)
			{
				if (t < 0.0) t += 1.0;
				if (t > 1.0) t -= 1.0;
				if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
				if (t < 1.0 / 2.0) return q;
				if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
				return p;
			}

			float3 hsl2rgb(float3 hsl)
			{
				if (hsl.y == 0.0) return float3(hsl.z, hsl.z, hsl.z);
				float q = hsl.z < 0.5 ? hsl.z * (1.0 + hsl.y) : hsl.z + hsl.y - hsl.z * hsl.y;
				float p = 2.0 * hsl.z - q;
				return float3(hue2rgb(p, q, hsl.x + 1.0 / 3.0), hue2rgb(p, q, hsl.x), hue2rgb(p, q, hsl.x - 1.0 / 3.0));
			}

			// A gas giant has no colour map: KSP's Terrain/Gas Giant builds the body's colour by looking a
			// cloud PATTERN up in a 1-D gradient (Jool's _CloudColorMap is a 2x4096 ramp of greens), and
			// the pattern is a mask with the cloud layers in red and green and nothing in blue - drawn as a
			// colour it is pure red, which is what Jool's Visual map used to be. _ScaledColor holds that
			// pattern for such a body (SCANcontroller.GetVisualMapTexturesForBody) and the lookup happens
			// here. Explicit LOD: the ramp is a gradient, its mip chain is of no use, and this is called
			// from inside the coverage branches where derivatives are not to be relied on.
			float3 gasColor(float3 pattern)
			{
				float3 c = pattern;
				if (_GasGiant > 0.5)
					c = tex2Dlod(_GasRamp, float4(0.5, pattern.r, 0.0, 0.0)).rgb;
				return c;
			}

			// The slot of an atlas holding the tile under a face UV, at n tiles per face edge, and the point's
			// place in the tile; returns 0 when the tile has not landed in that atlas.
			float mirageSlot(sampler2D indirection, float n, float face, float2 uv, out float2 slot, out float2 f)
			{
				float2 tile = min(floor(uv * n), n - 1.0);
				f = uv * n - tile;
				float4 slotInfo = tex2Dlod(indirection, float4((tile.x + 0.5) / n, (face * n + tile.y + 0.5) / (6.0 * n), 0.0, 0.0));
				slot = floor(slotInfo.rg * 255.0 + 0.5);
				return slotInfo.a > 0.5 ? 1.0 : 0.0;
			}

			// Where a Mirage body's tiles hold a lon/lat in degrees: the atlas UV, and in z 1 for the window's
			// atlases, 0 for the whole body's. The direction is KSP's (the one SCANUtil hands PQS);
			// its dominant axis picks the cube face, and the gnomonic ratios against that axis give the face UV
			// the tiles are stored in - Mirage's own mapping, measured by SCANmirage.TryMeasureCubeBasis. The
			// indirection textures name the tile's slot, the window's first; a pixel neither holds reads level
			// 0's whole-face tile. LOD 0: the level already matches the map's scale (no mips to pick).
			// Float flags instead of bools, as in unproject.
			// The same from a direction. xTie settles an exact |x| = |z| tie the way the CPU's double-precision
			// direction does (1: x, 0: z), where float has rounded the difference away; -1: by Mirage's order.
			float mirageLocateDir(float3 d, float xTie, out float2 slot, out float2 f)
			{
				slot = float2(0.0, 0.0);
				f = float2(0.0, 0.0);
				float3 ad = abs(d);

				// Mirage's tie order: X, then Y, then Z
				float xOverZ = (xTie >= 0.0 && ad.x == ad.z) ? xTie : step(ad.z, ad.x);
				float xMajor = step(ad.y, ad.x) * xOverZ;
				float yMajor = (1.0 - xMajor) * step(ad.z, ad.y);
				float zMajor = 1.0 - xMajor - yMajor;
				float axis = xMajor * (1.0 - step(0.0, d.x)) + yMajor * (3.0 - step(0.0, d.y)) + zMajor * (5.0 - step(0.0, d.z));
				int ai = (int)(axis + 0.5);
				float major = max(ad.x, max(ad.y, ad.z));

				float4 bu = _MirageU[ai];
				float2 uv = saturate(float2(dot(d, bu.xyz), dot(d, _MirageV[ai].xyz)) / major * 0.5 + 0.5);
				float face = bu.w;

				if (_MirageDetail > 0.5)
				{
					if (mirageSlot(_MirageDetailIndirection, _MirageDetailLevel, face, uv, slot, f) > 0.5)
						return 1.0;
				}

				if (mirageSlot(_MirageIndirection, _MirageTile.x, face, uv, slot, f) < 0.5)
				{
					slot = float2(fmod(face, _MirageAtlas.x), floor(face / _MirageAtlas.x));
					f = uv;
				}

				return 0.0;
			}

			float mirageLocate(float lon, float lat, out float2 slot, out float2 f)
			{
				float rlat = lat * DEG2RAD;
				float rlon = lon * DEG2RAD;
				return mirageLocateDir(float3(cos(rlat) * cos(rlon), sin(rlat), cos(rlat) * sin(rlon)), -1.0, slot, f);
			}

			float3 mirageUV(float lon, float lat)
			{
				float2 slot, f;
				float window = mirageLocate(lon, lat, slot, f);
				float texel = window > 0.5 ? _MirageDetailAtlas.y : _MirageAtlas.y;
				return float3((slot * _MirageTile.w + _MirageTile.z + f * _MirageTile.y) * texel, window);
			}

			// The Mitchell-Netravali cubic with B = C = 1/3 (Mitchell and Netravali, 1988): the weights of four
			// samples one apart, for a point a fraction t past the second. A tap at distance x < 1 weighs
			// (7/6)x^3 - 2x^2 + 8/9, one at 1 <= x < 2 weighs -(7/18)x^3 + 2x^2 - (10/3)x + 16/9.
			float4 mitchellWeights(float t)
			{
				float4 x = float4(1.0 + t, t, 1.0 - t, 2.0 - t);
				float4 near = ((7.0 / 6.0) * x - 2.0) * x * x + 8.0 / 9.0;
				float4 far = ((-(7.0 / 18.0) * x + 2.0) * x - 10.0 / 3.0) * x + 16.0 / 9.0;
				return float4(far.x, near.y, near.z, far.w);
			}

			// A Mirage body's height at a lon/lat, as a fraction of its PQSMod's span, the way Mirage's CPU
			// sample reads it (SCANmirage.TryGetElevation): 4x4 texels through the Mitchell-Netravali cubic, a
			// slot's texel i centred on position border + (tile fraction) * tile px = i, every tap clamped to the
			// slot (its border keeps them inside the tile's neighbourhood). The atlas is point-sampled.
			float mirageHeight(float3 d, float xTie)
			{
				float2 slot, f;
				float window = mirageLocateDir(d, xTie, slot, f);
				float texel = window > 0.5 ? _MirageDetailAtlas.y : _MirageAtlas.y;
				float2 p = _MirageTile.z + f * _MirageTile.y;
				float2 p0 = floor(p);
				float4 wx = mitchellWeights(p.x - p0.x);
				float4 wy = mitchellWeights(p.y - p0.y);
				float2 origin = slot * _MirageTile.w;
				float last = _MirageTile.w - 1.0;
				float h = 0.0;
				[unroll]
				for (int j = 0; j < 4; j++)
				{
					float y = clamp(p0.y + j - 1.0, 0.0, last);
					float row = 0.0;
					[unroll]
					for (int k = 0; k < 4; k++)
					{
						float2 uv = (origin + float2(clamp(p0.x + k - 1.0, 0.0, last), y) + 0.5) * texel;
						float s = window > 0.5 ? tex2Dlod(_MirageDetailTiles, float4(uv, 0.0, 0.0)).r : tex2Dlod(_MirageTiles, float4(uv, 0.0, 0.0)).r;
						row += wx[k] * s;
					}

					h += wy[j] * row;
				}

				return h;
			}

			// One layer of a Mirage body at a mirageUV result: the window's atlas or the whole body's
			float4 mirageSample(sampler2D window, sampler2D whole, float3 m)
			{
				if (m.z > 0.5)
					return tex2Dlod(window, float4(m.xy, 0.0, 0.0));
				return tex2Dlod(whole, float4(m.xy, 0.0, 0.0));
			}

			// Which channel of the normal map holds Y depends on its format (DXT5nm and BC5 keep it in
			// green, uncompressed RGB in blue); SCANtextures decides and passes _NormalYChannel.
			float normalY(float4 n)
			{
				return _NormalYChannel > 0.5 ? n.g : n.b;
			}

			// Modulate lightness by the normal map's Y channel (the CPU renderer used to do this per pixel).
			float3 normalSoftLight(float3 rgb, float lumOver)
			{
				float3 hsl = rgb2hsl(rgb);
				float lum = hsl.z;
				float opacity = 0.8;
				if (lum > 0.5)
					lum = opacity * (1.0 - (1.0 - (2.0 * (lumOver - 0.5))) * (1.0 - lum)) + (1.0 - opacity) * lum;
				else
					lum = opacity * (2.0 * lumOver * lum) + (1.0 - opacity) * lum;
				return hsl2rgb(float3(hsl.x, hsl.y, lum));
			}

			// Decode the packed 16-bit coverage cell (R=low byte, G=high byte) and test a bit.
			float decodeCoverage(float2 geoStencilUV)
			{
				float2 f = tex2D(_CoverageFlags, geoStencilUV).rg;
				return floor(f.r * 255.0 + 0.5) + 256.0 * floor(f.g * 255.0 + 0.5);
			}
			bool covHas(float cov, float bit)  // bit = SCANtype exponent (AltLo=0,AltHi=1,VisLo=2,Biome=3,VisHi=6,ResLo=7,ResHi=8)
			{
				return fmod(floor(cov / exp2(bit)), 2.0) >= 0.5;
			}

			// Per-pixel black-white static for bodies with no data (the CPU renderers drew
			// palette.lerp(Black, White, Random.value) there; the seed changes per pass like their re-roll).
			float4 staticNoise(float2 px)
			{
				float2 p = frac((px + _NoiseSeed * 17.0) * float2(0.1031, 0.1030));
				p += dot(p, p.yx + 33.33);
				float n = frac((p.x + p.y) * p.x);
				return float4(n, n, n, 1.0);
			}

			// Screen pixel -> raw map coordinate (degrees, before unprojection). A planet overlay texture is
			// laid out the way the body's ScaledSpace UVs read it: u = 0 at 90 degrees east and longitude
			// decreasing with u - the inverse of Visual's fLon, and what the old CPU overlays' fixLon did per
			// column.
			float rawLonAt(float u)
			{
				return _PlanetUV > 0.5 ? 90.0 - (u * _MapWidth / _MapScale) : (u * _MapWidth / _MapScale) - 180.0 + _LonOffset;
			}

			float rawLatAt(float v)
			{
				return (v * _MapHeight / _MapScale) - 90.0 + _LatOffset;
			}

			// Equirect uv of a lon/lat, for a geographic data texture.
			// NOTE verify orientation in-game; mirror like Visual's fLon if a mode comes out flipped.
			float2 geoUVOf(float lon, float lat)
			{
				return float2(saturate((lon + 180.0) / 360.0), saturate((lat + 90.0) / 180.0));
			}

			// ---- The Kopernicus/stock GetAtt biome lookup, written out once for every pass ----
			//
			// How KSP answers "which biome is at lon/lat" (CelestialBody.BiomeMap.GetAtt - what the hover tip and
			// SCANUtil.getBiomeIndexFraction call), decompiled from KopernicusCBAttributeMapSO to get it right.
			// GetPixelBiome(x, y), x/y as GetBilinearCoordinates makes them (biomeCoords below):
			//
			//   b1..b4 = the four surrounding texels' raw biome index bytes - (minX,minY), (maxX,minY), (minX,maxY),
			//            (maxX,maxY); maxX wraps to 0 at the dateline, maxY clamps at the pole
			//   if all four are equal: that index. Otherwise blend them as numbers -
			//            v = lerp(lerp(b1,b2,midX), lerp(b3,b4,midY), midY) - and take the index nearest v, first in
			//            (b1, b2, b3, b4) order on a tie (each comparison is a strict <).
			//
			// So GetAtt does NOT simply return the texel under the point: near a border the blended value can sit
			// closer to a neighbouring texel's index than its own, and the selection flips part-way INTO a texel -
			// the boundary within a texel moves with midX/midY. A nearest-texel read (one point sample) therefore
			// disagrees with GetAtt along every biome border by up to half a texel; at deep zoom one texel spans many
			// screen pixels, so against the hover tip - and against anything that sampled GetAtt per pixel (the old
			// CPU renderer, the legend) - the disagreement is plainly visible. Both passes now go through
			// biomeAt/biomeCoords below: pass 0's Biome branch included, which used to point-sample a single texel
			// while pass 1 blended all four.
			//
			// (Stock CBAttributeMapSO.GetAtt, for the record, blends differently: it bilinearly blends the four corner
			// COLORS and returns the attribute whose mapColor is nearest that blend - with a notNear filter over
			// attributes absent from all four corners. SCANmap.biomeTexture only accepts Kopernicus maps into
			// _BiomeMap, so this shader never meets one; were it ever to, the colour-space rule would be what to
			// implement instead.)

			// One texel of _BiomeMap's raw index byte as a number. R8 stores index/255; an explicit LOD-0 fetch on
			// the point-filtered, mip-less texture, so no derivative of the mirrored, wrapped uv can reach the
			// sampler and bend what it returns (the old tex2D's screen-space derivatives made driver state part of
			// the read - see SCANVisualComposite.BiomeNotes.md).
			float biomeTexel(float x, float y)
			{
				return floor(tex2Dlod(_BiomeMap, float4((x + 0.5) / _BiomeMapSize.x, (y + 0.5) / _BiomeMapSize.y, 0.0, 0.0)).r * 255.0 + 0.5);
			}

			// The biome at a point of the biome map, in texels, exactly as GetPixelBiome picks it (see above), as a
			// fraction of the biome count - what getBiomeIndexFraction stored and the LUT is indexed by.
			float biomeAt(float cx, float cy)
			{
				float minX = floor(cx);
				float minY = floor(cy);
				float midX = cx - minX;
				float midY = cy - minY;
				float maxX = minX + 1.0 >= _BiomeMapSize.x ? 0.0 : minX + 1.0;
				float maxY = min(minY + 1.0, _BiomeMapSize.y - 1.0);
				float b1 = biomeTexel(minX, minY);
				float b2 = biomeTexel(maxX, minY);
				float b3 = biomeTexel(minX, maxY);
				float b4 = biomeTexel(maxX, maxY);
				float b = b1;
				if (!(b1 == b2 && b1 == b3 && b1 == b4))
				{
					float rowA = b1 + (b2 - b1) * midX;
					float rowB = b3 + (b4 - b3) * midX;
					float blend = rowA + (rowB - rowA) * midY;
					float best = (b1 - blend) * (b1 - blend);
					float d2 = (b2 - blend) * (b2 - blend);
					if (d2 < best) { best = d2; b = b2; }
					d2 = (b3 - blend) * (b3 - blend);
					if (d2 < best) { best = d2; b = b3; }
					d2 = (b4 - blend) * (b4 - blend);
					if (d2 < best) { b = b4; }
				}

				return b / max(_BiomeMapSize.z, 1.0);
			}

			// A lon/lat in degrees to biome map texels, as GetAtt and GetBilinearCoordinates make them (in degrees,
			// which loses less than radians would: the turn from 90 E, then the map's x). Column 0 of the map sits at
			// 90 degrees east with columns increasing westward (KSP's planet-texture layout) and row 0 is the south
			// pole - mirrored in x and shifted against an equirect (lon+180)/360 grid, which is why _BiomeMap reads
			// this turn where every other geographic texture reads geoUVOf. The y clamp at 0.99999994 is
			// Utility.BitDecrement(1.0), Kopernicus's "less than one" for the pole; floor() then lands on exactly the
			// texel GetBilinearCoordinates' minX/minY would index, wraps at the dateline like its maxX = 0 does, and
			// clamps at the poles as its maxY clamp does.
			float2 biomeCoords(float lon, float lat)
			{
				float turn = (lon - 90.0) / 360.0;
				turn -= floor(turn);
				float x = 1.0 - turn;
				x = abs(x - floor(x));
				float y = lat / 180.0 + 0.5;
				y = y >= 1.0 ? 0.99999994 : max(y, 0.0);
				return float2(x * _BiomeMapSize.x, y * _BiomeMapSize.y);
			}

			// A lon/lat in degrees to Height-map texels, as _HeightMap reads it: the KSP planet-pack layout -
			// column 0 at 90 E with longitude decreasing westward (the turn from 90 E), row 0 at the south pole -
			// the same convention biomeCoords uses for _BiomeMap and that the pack's colour maps follow. Verify in-
			// game against a known feature if a mode comes out mirrored (see the NOTE above geoUVOf).
			float2 heightCoords(float lon, float lat)
			{
				float turn = (lon - 90.0) / 360.0;
				turn -= floor(turn);
				float x = 1.0 - turn;
				x = abs(x - floor(x));
				float y = lat / 180.0 + 0.5;
				y = y >= 1.0 ? 0.99999994 : max(y, 0.0);
				return float2(x * _HeightMapSize.x, y * _HeightMapSize.y);
			}

			// The elevation a pixel draws in metres: _ElevationTex's CPU-sampled accurate altitude where its cell
			// has been sampled, else - while rows are still filling under the build budget - the body's memory-
			// mapped Height map at this uv's geographic point, rescaled through the palette's terrain range. The
			// cache is RFloat and unsampled cells are exactly 0 (a true 0 m is stored as -0.001), so 0 selects the
			// underfill; with no Height map bound (_HeightMapSize.w = 0) this is exactly the old read, 0 where
			// unsampled. The Height DDS files SCANsat's patches ship are normalised 0..1 over that same span
			// (Parallax's min/maxTerrainAltitude), so the underfill shades with the right colours - it just misses
			// PQS noise and any deformation applied on top, which is fine for settling a pan or zoom against.
			float elevAt(float2 dUV)
			{
				float e = tex2D(_ElevationTex, dUV).r;

				if (_HeightMapSize.w > 0.5 && e == 0.0)
				{
					float lon, lat;

					if (_PixelSpace > 0.5)
					{
						// The data texture is the map's own window: its uv is the screen uv. Off a projection's disc
						// unproject keeps the normalised raw angles, which heightCoords wraps or clamps.
						unproject(rawLonAt(dUV.x), rawLatAt(dUV.y), lon, lat);
					}
					else
					{
						// Geographic cache: dUV is geoUVOf's equirect uv of the whole globe, inverted - and these two
						// assignments are where lon/lat come from at all in this branch; leaving them uninitialised read
						// whatever the register held, so every underfilled cell on a geographic-cache map sampled
						// _HeightMap at a random longitude (Slope's neighbours and Biome's height underlay came out wrong).
						lon = dUV.x * 360.0 - 180.0;
						lat = dUV.y * 180.0 - 90.0;
					}

					float v = tex2Dlod(_HeightMap, float4(heightCoords(lon, lat) / _HeightMapSize.xy, 0.0, 0.0)).r;
					e = _TerrainMin + v * _TerrainRange;
				}

				return e;
			}

			// The GetAtt-interpolated biome fraction at a SCREEN pixel p: unproject to lon/lat, then the rule above.
			// A neighbour is always the neighbouring SCREEN pixel put through this same rule - never a step in
			// _BiomeMap's own uv space, which is mirrored and wrapped against the screen - so a biome border stays one
			// screen pixel wide under every projection, in geographic and pixel-space maps alike (there is no window
			// cache of the Kopernicus map to read by pixel uv), and follows GetAtt's selection curves rather than the
			// texel grid. Returns -1.0 when p is off the map (outside a projection's disc) - a fraction is never
			// negative, so it doubles as the flag; no out parameter for the call sites' sake (HEAD's biomeUVAt passed
			// one through uninitialized locals and was fine). This shader's FXC emits false "potentially uninitialized
			// variable" warnings on unproject/mirageLocateDir/mirageSample once anything is added to these units -
			// bisection-verified, see BiomeNotes.md section 5; they are not about this code.
			float biomeIndexAtScreen(float2 p)
			{
				float lon, lat;
				if (unproject(rawLonAt(p.x), rawLatAt(p.y), lon, lat) < 0.5)
					return -1.0;
				float2 c = biomeCoords(lon, lat);
				return biomeAt(c.x, c.y);
			}

		ENDCG

		// Pass 0: the map
		Pass
		{
			CGPROGRAM
			#pragma vertex vert_img
			#pragma fragment frag
			// tex2Dgrad / tex2Dlod below: shader model 3.0. Without this Unity assumes 2.5
			// (D3D11 ps_4_0_level_9_3), which has neither.
			#pragma target 3.0

			fixed4 frag(v2f_img i) : SV_Target
			{
				// Cosmetic sweep reveal first, before any work: rows ahead of the scanline are discarded (the
				// RenderTexture keeps the previous pass there, as the CPU path overwrote its Texture2D row by
				// row without clearing it first) and the frontier is a redline, full width like the CPU's.
				if (_SweepY < 1.0)
				{
					if (i.uv.y > _SweepY)
						discard;
					if (i.uv.y > _SweepY - _SweepBand / _MapHeight)
						return _RedlineColor;
				}

				float2 pixUV = float2(i.uv.x, i.uv.y);
				float2 pix = floor(pixUV * float2(_MapWidth, _MapHeight));

				// Row window (RPM reserved rows) = the CPU path's mapHidden -> palette.Clear.
				if (pix.y < _RowMin || pix.y > _RowMax)
					return _ClearColor;

				// Pixel -> raw coord, then unproject (rawLonAt: a planet overlay's columns run the planet's way).
				float lon, lat;
				if (unproject(rawLonAt(i.uv.x), rawLatAt(i.uv.y), lon, lat) < 0.5)
					return _ClearColor;

				// Coverage stencil lookup (SCANUtil.icLON/icLAT -> Coverage[ilon,ilat]).
				float ilon = fmod(floor(lon + 540.0), 360.0);
				float ilat = fmod(floor(lat + 270.0), 180.0);
				float cov = decodeCoverage(float2((ilon + 0.5) / 360.0, (ilat + 0.5) / 180.0));

				// Where this pixel reads the two cached data textures (geographic rule, with the lon/lat in
				// hand; biome does not read these - see biomeCoords).
				float2 dUV = _PixelSpace > 0.5 ? pixUV : geoUVOf(lon, lat);

				// Base ScaledSpace UV for Visual (SCANmap.cs:1183-1199).
				float fLat = saturate((lat + 90.0) / 180.0);
				float fLon = (lon + 270.0) / 360.0;
				if (fLon < 0.0) fLon += 1.0;
				if (fLon > 1.0) fLon -= 1.0;
				fLon = saturate(1.0 - fLon);

				// Explicit gradients for the two Visual samples. fLon wraps at 90 E, so on the pixel quad
				// straddling the wrap ddx(fLon) is about +-1 and the hardware picks the coarsest mip for
				// that quad - a 1-2 px blurred vertical seam at 90 E on any mipmapped source (a body with
				// no SCANSAT_BODY_TEXTURES node, drawn from its ScaledSpace textures; the cfg path loads a
				// single mip level, so nothing on RSS shows it). Fold the +-1 step back out of the
				// derivative, and take it HERE - once, before the coverage branches - so the samples do not
				// rely on helper-lane derivatives inside divergent flow.
				float2 visUV = float2(fLon, fLat);
				float2 visDX = ddx(visUV);
				float2 visDY = ddy(visUV);
				visDX.x -= floor(visDX.x + 0.5);   // floor(x+0.5), not round(): plainest thing FXC/HLSLcc can fold
				visDY.x -= floor(visDY.x + 0.5);

				float4 col = _UnscannedColor;

				// The CPU small map drew these dots on unfilled areas of each map
				if (_Grid > 0.5 && _NoData < 0.5)
				{
					// A white dot every 3rd pixel along each 30-degree row and column, before the terminator,
					// as there. (The big map's graticule is a separate texture drawn point by point: SCANmap.renderGrid.)
					if ((fmod(pix.y, 30.0) < 0.5 && fmod(pix.x, 3.0) < 0.5) || (fmod(pix.x, 30.0) < 0.5 && fmod(pix.y, 3.0) < 0.5))
						col = float4(1.0, 1.0, 1.0, 1.0);
				}

				if (_BaseNone > 0.5)            // ---- no base layer: the resource-only planet overlay ----
				{
					// col stays _UnscannedColor (clear); the resource pass below draws on it
				}
				else if (_NoData > 0.5)  // Skip map logic if there is no data for it
				{
					col = staticNoise(pix);
				}
				else if (_MapMode < 0.5)        // ---- Altimetry ----
				{
					if (covHas(cov, 0.0) || covHas(cov, 1.0))
					{
						// A Mirage body's Altimetry reads its heights live from the height tiles (SCANmap.composite
						// binds them and sets _UseMirage), not from the window's elevation texture: every composite -
						// including a gesture's refreshView - re-reads at the new offsets, so the map tracks the pointer
						// with no re-sample and no settle. The metres are the same PQS span rescale pass 1 applies to
						// this function; xTie -1 locates as mirageUV does for colour, and a tile still landing stands in
						// at the whole-body level. Every other source - and Slope, and Biome's underlay - reads
						// _ElevationTex through elevAt, which stands in from the body's memory-mapped Height map
						// wherever a cell is not sampled yet.
						float elev;
						if (_UseMirage > 0.5)
						{
							float rlat = lat * DEG2RAD;
							float rlon = lon * DEG2RAD;
							float3 d = float3(cos(rlat) * cos(rlon), sin(rlat), cos(rlat) * sin(rlon));
							elev = _MirageHeightOffset + _MirageHeightScale * mirageHeight(d, -1.0);
						}
						else
						{
							elev = elevAt(dUV);   // the Height-map underfill stands in until this cell is sampled (see elevAt)
						}
						float t = _TerrainRange > 0.0 ? saturate((elev - _TerrainMin) / _TerrainRange) : 0.5;
						// HiRes -> colour ramp; LoRes-only -> grey ramp (matches CPU nowColor).
						col = covHas(cov, 1.0) ? tex2Dlod(_PaletteLUT, float4(t, 0.25, 0.0, 0.0)) : tex2Dlod(_PaletteLUT, float4(t, 0.75, 0.0, 0.0));   // one Nx2 LUT: row 0 colour ramp, row 1 grey (LoRes-only)
						col.a = 1.0;
					}
				}
				else if (_MapMode < 1.5)        // ---- Slope ----
				{
					if (covHas(cov, 0.0) || covHas(cov, 1.0))
					{
						// The elevation gradient over ONE MAP TEXEL OF ARC in every direction, at every
						// latitude. A texel column is a meridian on a geographic texture and on a rectangular
						// window (RPM), so along a row the texels close up by cos(lat) toward the poles: the
						// east and west samples are taken 1/cos(lat) texels out, which keeps them one texel of
						// ground apart, and nothing is divided by cos(lat). (The old lonRun did divide by it,
						// and turned the polar rows into cliffs: at 89 degrees on a 1440-wide map of Earth the
						// neighbouring texels are 500 m apart, and real relief over 500 m is steep at the
						// map's scale.) The zoom map is Orthographic in pixel space, where a pixel step is one
						// ground step already. Central differences and the gradient magnitude, so a slope
						// reads the same whichever way it faces, in the CPU renderer's unit: metres of rise
						// per degree of arc, over 1000, clamped to 0..2 (getPartialMap's |dh| / (1000 / mapscale);
						// a texel is 1/_MapScale degrees whatever the map's size or zoom, and the body's radius
						// never enters). A neighbour at exactly 0 was never sampled (uncovered cells stay 0 on
						// the PQS path; a true 0 m is stored as -0.001) and drops out, leaving a one-sided
						// difference, so a coverage edge is not a cliff down to 0 m. The widened step wraps at
						// the dateline on a geographic texture (frac) and clamps at a window's edge (the
						// texture's wrap mode); it is capped at half the texture, so the last texel beside a
						// pole, where 1/cos(lat) explodes, reads its north-south slope only. With a Height map bound (elevAt), an unsampled cell stands in from it instead of dropping out - the gradient then shades from the approximate terrain until the accurate rows land.
						float2 tx = float2(1.0 / _MapWidth, 1.0 / _MapHeight);
						float meridians = (_PixelSpace < 0.5 || _Projection < 0.5) ? 1.0 : 0.0;
						float su = meridians > 0.5 ? min(tx.x / max(cos(lat * DEG2RAD), 0.000001), 0.5) : tx.x;
						float uE = dUV.x + su;
						float uW = dUV.x - su;
						if (_PixelSpace < 0.5)
						{
							uE = frac(uE);
							uW = frac(uW);
						}
						float e  = elevAt(dUV);
						float eE = elevAt(float2(uE, dUV.y));
						float eW = elevAt(float2(uW, dUV.y));
						float eN = elevAt(dUV + float2(0, tx.y));
						float eS = elevAt(dUV - float2(0, tx.y));
						float hasE = abs(eE) > 0.0 ? 1.0 : 0.0;
						float hasW = abs(eW) > 0.0 ? 1.0 : 0.0;
						float hasN = abs(eN) > 0.0 ? 1.0 : 0.0;
						float hasS = abs(eS) > 0.0 ? 1.0 : 0.0;
						float dx = hasE * hasW > 0.5 ? (eE - eW) * 0.5 : (hasE > 0.5 ? eE - e : (hasW > 0.5 ? e - eW : 0.0));
						float dy = hasN * hasS > 0.5 ? (eN - eS) * 0.5 : (hasN > 0.5 ? eN - e : (hasS > 0.5 ? e - eS : 0.0));
						float v = min(sqrt(dx * dx + dy * dy) / (1000.0 / _MapScale), 2.0);
						if (_ColorMode <= 0.5)
						{
							// Greyscale (SCANmap.getPartialMap: palette.lerp(Black, White, v / 2)). The
							// cutoff and the four slope colours are not consulted.
							float g = v * 0.5;
							col = float4(g, g, g, 1.0);
						}
						else if (v < _SlopeCutoff)
							col = lerp(_SlopeLoColorOne, _SlopeHiColorOne, v / _SlopeCutoff);
						else
							col = lerp(_SlopeLoColorTwo, _SlopeHiColorTwo, (v - _SlopeCutoff) / (2.0 - _SlopeCutoff));
						col.a = 1.0;
					}
				}
				else if (_MapMode < 2.5)        // ---- Biome ----
				{
					if (covHas(cov, 3.0))
					{
						// _BiomeMap is Kopernicus's own byte data copied verbatim into an R8 texture: each texel
						// holds its cell's raw biome index, so .r = index/255 - NOT the fraction of the count the old
						// _BiomeIndexTex held. Reading it as a fraction is what put every colour one LUT entry off (and
						// only looked right on bodies whose count happened to suit the wrong scale); biomeAt recovers
						// the index and turns it back into a fraction, exactly as getBiomeIndexFraction stored it -
						// picking it the way Kopernicus's GetPixelBiome does (shared helpers above: blend the four
						// surrounding texels' indices, take the one nearest the blend). This branch used to point-sample
						// a single texel - nearest selection - while pass 1 blended all four, so the map's borders sat on
						// texel edges and disagreed with GetAtt (the hover tip, the CPU caches, the legend) by up to half
						// a texel along every border; at deep zoom one texel spans many screen pixels, so that showed.
						float2 biomeTexels = biomeCoords(lon, lat);
						float zCount = max(_BiomeMapSize.z, 1.0);
						float bIdx = biomeAt(biomeTexels.x, biomeTexels.y);   // the fraction of the count, as before
						// Border: differs from the SCREEN pixel to the left or the row below (the CPU's mapline
						// compare), each neighbour through biomeIndexAtScreen - unproject, then this same GetAtt rule,
						// never a step in _BiomeMap's own uv space, which is mirrored and wrapped against the screen.
						// Borders therefore follow GetAtt's selection curves rather than the texel grid, and stay one
						// screen pixel wide under every projection. A neighbour off the map (outside a projection's
						// disc) is no border.
						float2 tx = float2(1.0 / _MapWidth, 1.0 / _MapHeight);
						float bL = biomeIndexAtScreen(pixUV - float2(tx.x, 0));
						float bD = biomeIndexAtScreen(pixUV - float2(0, tx.y));
						bL = bL < 0.0 ? bIdx : bL;   // a neighbour off the map (outside a projection's disc) is no border
						bD = bD < 0.0 ? bIdx : bD;
						// A float flag, not a bool: keep boolean results out of anything FXC can fold into a
						// movc (see unproject). Two indices are a hair apart or a whole biome apart - 0.0001 tells
						// them apart at any count up to the 256 a byte can hold.
						float edge = (abs(bIdx - bL) > 0.0001 || abs(bIdx - bD) > 0.0001) ? 1.0 : 0.0;
						if (_ColorMode <= 0.5)
						{
							// Greyscale (SCANmap.getPartialMap: palette.lerp(Black, White, biome index)),
							// with no elevation underlay - the fraction of the count, as _BiomeIndexTex held it.
							float g = (edge > 0.5 && _BiomeBorder > 0.5) ? 1.0 : bIdx;
							col = float4(g, g, g, 1.0);
						}
						else if (_BiomeBorder > 0.5 && edge > 0.5)
						{
							col = float4(1.0, 1.0, 1.0, 1.0);   // palette.White border
						}
						else
						{
							// stock mapColor from the LUT, + grey elevation underlay. The LUT holds one texel per
							// biome, so entry k's centre is (k + 0.5)/count - the old `bIdx + 0.5 / count` with bIdx
							// the fraction; any other scaling of .r lands between entries and colours biomes with a
							// neighbour's.
							float4 g = tex2D(_BiomeLUT, float2(bIdx + 0.5 / zCount, 0.5));
							// The underlay: with a memory-mapped Height map bound (SCANmap.bindHeightMap, whenever
							// this source's settings ask for an underlay) it comes from that alone - no altimetry-coverage
							// gate and no _ElevationTex read - so the biome map pans and zooms smoothly with no scan
							// overwrite, prepRow sampling no PQS for this mode at all. The Height DDS is normalised 0..1
							// over the terrain range, which is exactly what eg holds. Without one it is as before: grey
							// (palette.Grey, 0.5) unless the body has terrain and this pixel's altimetry is scanned - what
							// the CPU renderer did. An unsampled cell is 0 in the cache, so shading it anyway drags the
							// biome colour toward black; coverage test as in the Altimetry branch (LoRes | HiRes).
							float eg = 0.5;
							if (_HeightMapSize.w > 0.5)
							{
								float v = tex2Dlod(_HeightMap, float4(heightCoords(lon, lat) / _HeightMapSize.xy, 0.0, 0.0)).r;
								eg = saturate(v);
							}
							else if (_HasElevation > 0.5 && (covHas(cov, 0.0) || covHas(cov, 1.0)))
							{
								float belev = tex2D(_ElevationTex, dUV).r;
								eg = _TerrainRange > 0.0 ? saturate((belev - _TerrainMin) / _TerrainRange) : 0.5;
							}
							col = lerp(g, float4(eg, eg, eg, 1.0), _BiomeTransparency);
							col.a = 1.0;
						}
					}
				}
				else if (_HasSource < 0.5)      // ---- Visual (3) without a source texture: unscanned everywhere (the old CPU fallback)
				{
					col = staticNoise(pix);
				}
				else                            // ---- Visual (3) ----
				{
					bool visHi = covHas(cov, 6.0);
					bool visLo = covHas(cov, 2.0);
					if (visHi)
					{
						float3 mUV = float3(0.0, 0.0, 0.0);
						if (_UseMirage > 0.5)
						{
							mUV = mirageUV(lon, lat);
							col = mirageSample(_MirageDetailTiles, _MirageTiles, mUV);
						}
						else
							col = tex2Dgrad(_ScaledColor, visUV, visDX, visDY);
						col.rgb = gasColor(col.rgb);
						if (_ColorMode > 0.5)
						{
							if (_HasNormal > 0.5)
							{
								// Mirage keeps the north component in green, as BC5 sources do here, and with the same
								// sign as the equirect normal maps (measured: SCANautoTest's shading check)
								float ny;
								if (_UseMirage > 0.5)
									ny = mirageSample(_MirageDetailNormals, _MirageNormals, mUV).g;
								else
									ny = normalY(tex2Dgrad(_ScaledNormal, visUV, visDX, visDY));
								col.rgb = normalSoftLight(col.rgb, ny);
							}
						}
						else
						{
							col.rgb = grayscale(col.rgb);
						}
						col.a = 1.0;
					}
					else if (visLo)
					{
						float2 q = float2(floor(fLon * 512.0) / 512.0, floor(fLat * 256.0) / 256.0);
						// The floor() step makes the derivative spike at every block edge, which would pick a
						// coarse mip there. Level 0 is what the CPU did (GetPixelBilinear on the base level).
						if (_UseMirage > 0.5)
							col = mirageSample(_MirageDetailTiles, _MirageTiles, mirageUV((1.0 - q.x) * 360.0 - 270.0, q.y * 180.0 - 90.0));   // q back to lon/lat (fLon/fLat above)
						else
							col = tex2Dlod(_ScaledColor, float4(q, 0.0, 0.0));
						col.rgb = gasColor(col.rgb);
						if (_ColorMode <= 0.5)
							col.rgb = grayscale(col.rgb);
						col.a = 1.0;
					}
				}

				// Resource overlay on top of the base colour (SCANmap.cs:1496-1518, resourceToColor32).
				if (_ResourceActive > 0.5)
				{
					bool resHi = covHas(cov, 8.0);
					bool resLo = covHas(cov, 7.0);
					if (resHi || resLo)
					{
						float ab = tex2D(_ResourceTex, dUV).r * 100.0;   // stored as fraction, *100 -> percent
						if (resLo && !resHi && ab > 0.0)
							ab = floor(ab / 5.0) * 5.0 + 2.5;              // LoRes 5% buckets (a true zero stays zero, as resourceToColor32)
						// resourceToColor32 zeroes a below-range abundance and only then tests Abundance == 0,
						// so a scanned cell with nothing in it takes the "scanned, empty" grey blend whatever
						// the range minimum is - including a minimum of 0, where ab < _ResMinRange never fires.
						if (ab <= 0.0 || ab < _ResMinRange)
							col = lerp(col, _GreyColor, _ResGreyBlend);
						else
						{
							float rt = _ResMaxRange > _ResMinRange ? (ab - _ResMinRange) / (_ResMaxRange - _ResMinRange) : 0.0;
							col = lerp(lerp(_ResMinColor, _ResMaxColor, saturate(rt)), col, _ResTransparency);
						}
					}
				}

				// Terminator day/night darkening (SCANmap.cs:1342-1360).
				if (_Terminator > 0.5)
				{
					float crossingLat = atan(_Gamma * sin(DEG2RAD * lon - DEG2RAD * _SunLonCenter)) * RAD2DEG;
					bool night = _SunLatCenter >= 0.0 ? (lat < crossingLat) : (lat > crossingLat);
					if (night)
						col.rgb = lerp(col.rgb, float3(0.0, 0.0, 0.0), 0.5);
				}

				return col * _OutputAlpha;   // 1 for the windows; the terrain planet overlay fades to 90 percent (lerp toward clear)
			}
			ENDCG
		}

		// Pass 1: a Mirage body's heights for the map, one texel per map pixel, which SCANmap reads back into
		// its height cache instead of sampling them on the CPU. r: the height in metres as
		// SCANUtil.getElevation gives it (rounded to 0.1 m), a true 0 m as -0.001 since 0 means unsampled;
		// g: 1 where Altimetry is scanned, 0 where not, -1 off the map; b: the biome as
		// SCANUtil.getBiomeIndexFraction gives it, when _BiomeMapSize.w is set. A pixel's coordinate is the CPU
		// cache's: the raw grid itself for a geographic cache (the big map), unprojected for a pixel-space
		// one, at the pixel's index rather than its centre.
		Pass
		{
			CGPROGRAM
			#pragma vertex vert_img
			#pragma fragment fragHeights
			#pragma target 3.0

			float4 fragHeights(v2f_img i) : SV_Target
			{
				float4 column = tex2Dlod(_HeightColumns, float4(i.uv.x, 0.25, 0.0, 0.0));
				float4 row = tex2Dlod(_HeightRows, float4(i.uv.y, 0.25, 0.0, 0.0));
				float2 biomeAtTables = float2(-1.0, -1.0);
				float rawLon = column.b;
				float rawLat = row.b;
				float lon = rawLon;
				float lat = rawLat;
				float3 d;
				float xTie = -1.0;
				if (_PixelSpace > 0.5 && _Projection > 2.5)
				{
					// Orthographic: the plane point (in units of 1.5 radians) straight to its direction
					normalizeRaw(rawLon, rawLat);
					float x = rawLon * DEG2RAD / 1.5;
					float y = rawLat * DEG2RAD / 1.5;
					float rho2 = x * x + y * y;
					if (!(rho2 <= 1.0))
						return float4(0.0, -1.0, 0.0, 0.0);
					d = sqrt(1.0 - rho2) * _OrthoCentre.xyz + x * _OrthoEast.xyz + y * _OrthoNorth.xyz;
					// Its longitude as an angle from the centre's, small, so atan2 keeps it to float precision
					// (the biome map's borders need it), and its latitude against the distance from the axis
					float along = dot(d, _OrthoMeridian.xyz);
					float east = dot(d, _OrthoEast.xyz);
					lon = _CenteredLon + atan2(east, along) * RAD2DEG;
					lat = atan2(d.y, sqrt(along * along + east * east)) * RAD2DEG;
					if (lon >= 180.0)
						lon -= 360.0;
					else if (lon < -180.0)
						lon += 360.0;
				}
				else if (_PixelSpace > 0.5 && _Projection > 0.5)
				{
					// The other window projections, not drawn by any window today: the general (coarser) way
					if (unproject(column.b, row.b, lon, lat) < 0.5)
						return float4(0.0, -1.0, 0.0, 0.0);
					float rlat = lat * DEG2RAD;
					float rlon = lon * DEG2RAD;
					d = float3(cos(rlat) * cos(rlon), sin(rlat), cos(rlat) * sin(rlon));
				}
				else
				{
					// Rectangular, or the geographic grid: raw angles straight from the tables. Past a pole the raw
					// direction is the right one as it stands; only the coverage cell needs them normalised.
					d = float3(row.r * column.r, row.g, row.r * column.g);
					xTie = column.a;
					normalizeRaw(lon, lat);
					float4 columnBiome = tex2Dlod(_HeightColumns, float4(i.uv.x, 0.75, 0.0, 0.0));
					float4 rowBiome = tex2Dlod(_HeightRows, float4(i.uv.y, 0.75, 0.0, 0.0));
					biomeAtTables = float2(rowBiome.g > 0.5 ? fmod(columnBiome.r + _BiomeMapSize.x * 0.5, _BiomeMapSize.x) : columnBiome.r, rowBiome.r);
				}

				float ilon = fmod(floor(lon + 540.0), 360.0);
				float ilat = fmod(floor(lat + 270.0), 180.0);
				float cov = decodeCoverage(float2((ilon + 0.5) / 360.0, (ilat + 0.5) / 180.0));
				float scanned = (covHas(cov, 0.0) || covHas(cov, 1.0)) ? 1.0 : 0.0;

				float m = round((_MirageHeightOffset + _MirageHeightScale * mirageHeight(d, xTie)) * 10.0) * 0.1;
				if (m == 0.0)
					m = -0.001;

				float biome = 0.0;
				if (_BiomeMapSize.w > 0.5)
				{
					float2 c = biomeAtTables.x >= 0.0 ? biomeAtTables : biomeCoords(lon, lat);
					biome = biomeAt(c.x, c.y);
				}

				return float4(m, scanned, biome, 0.0);
			}
			ENDCG
		}

		// Pass 2: night lights over a Mirage body's Visual map, added after pass 0 (SCANmap.composite) while the
		// terminator is on: its emissive tiles where Visual is scanned, at the detail pass 0 draws that coverage
		// with, tinted and lit as the body's own material has them. At night they fade in over civil twilight, the
		// sun 0 to 6 degrees below the horizon, inside the terminator pass 0 darkens. A pass of its own, so its
		// few samplers do not count against pass 0's 16.
		Pass
		{
			Blend One One

			CGPROGRAM
			#pragma vertex vert_img
			#pragma fragment fragLights
			#pragma target 3.0

			fixed4 fragLights(v2f_img i) : SV_Target
			{
				// Rows pass 0 has not revealed yet, its redline, and RPM's reserved rows stay as they are
				if (_SweepY < 1.0 && i.uv.y > _SweepY - _SweepBand / _MapHeight)
					discard;

				float2 pix = floor(i.uv * float2(_MapWidth, _MapHeight));
				if (pix.y < _RowMin || pix.y > _RowMax)
					discard;

				float lon, lat;
				if (unproject(rawLonAt(i.uv.x), rawLatAt(i.uv.y), lon, lat) < 0.5)
					discard;

				float rlat = lat * DEG2RAD;
				float rlon = lon * DEG2RAD;
				float sunSin = dot(float3(cos(rlat) * cos(rlon), sin(rlat), cos(rlat) * sin(rlon)), _SunDir.xyz);   // sine of the sun's elevation
				float light = 1.0;
				if (_EmissiveLightMode < -0.5)
					light = saturate(-sunSin / 0.104528);   // sin 6 degrees
				else if (_EmissiveLightMode > 0.5)
					light = saturate(sunSin / 0.104528);
				if (light <= 0.0)
					discard;

				// Visual's coverage, as pass 0 reads it: HiRes at full detail, LoRes in its 512 x 256 blocks
				float ilon = fmod(floor(lon + 540.0), 360.0);
				float ilat = fmod(floor(lat + 270.0), 180.0);
				float cov = decodeCoverage(float2((ilon + 0.5) / 360.0, (ilat + 0.5) / 180.0));
				float3 mUV = float3(0.0, 0.0, 0.0);
				if (covHas(cov, 6.0))
					mUV = mirageUV(lon, lat);
				else if (covHas(cov, 2.0))
				{
					float fLat = saturate((lat + 90.0) / 180.0);
					float fLon = (lon + 270.0) / 360.0;
					if (fLon < 0.0) fLon += 1.0;
					if (fLon > 1.0) fLon -= 1.0;
					fLon = saturate(1.0 - fLon);
					float2 q = float2(floor(fLon * 512.0) / 512.0, floor(fLat * 256.0) / 256.0);
					mUV = mirageUV((1.0 - q.x) * 360.0 - 270.0, q.y * 180.0 - 90.0);
				}
				else
					discard;

				float3 rgb = mirageSample(_MirageDetailEmissive, _MirageEmissive, mUV).r * light * _EmissiveColor.rgb;
				if (_ColorMode <= 0.5)
					rgb = grayscale(rgb);
				return fixed4(rgb, 0.0);
			}
			ENDCG
		}
	}
	Fallback Off
}
