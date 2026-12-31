#region license
/*
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 * 
 * SCANmap - makes maps from data
 *
 * Copyright (c)2013 damny;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
*/
#endregion

using System;
using System.Collections.Generic;
using UnityEngine;
using SCANsat.SCAN_Data;
using SCANsat.SCAN_Reflection;
using SCANsat.SCAN_UI.UI_Framework;
using SCANsat.SCAN_Unity;
using palette = SCANsat.SCAN_UI.UI_Framework.SCANcolorUtil;

namespace SCANsat.SCAN_Map
{
	public class SCANmap
	{
		internal SCANmap(CelestialBody Body, mapSource s)
		{
			body = Body;
			mSource = s;
			profile = SCANmapProfile.For(s);
			if (profile.AutoRange)
			{
				useCustomRange = true;   // the pre-pass fills the values in before the first row is revealed
			}
			pqs = SCANUtil.isValidPQSTerrain(body);
			data = SCANUtil.getData(body);
			if (data == null)
			{
				data = new SCANdata(body);
				SCANcontroller.controller.addToBodyData(body, data);
			}
		}

		#region Public Accessors

		public double MapScale
		{
			get { return mapscale; }
			internal set
			{
				if (!profile.GeographicCache && mapscale != value)
				{
					clearWindowCaches();   // pixel-space caches: a new zoom level is a new window
				}
				if (mapscale != value)
				{
					heldRangeValid = false;
				}
				mapscale = value;
				resourceMapScale = mapscale * mapwidth / resourceMapWidth;
			}
		}

		public double Lon_Offset
		{
			get { return lon_offset; }
		}

		public double Lat_Offset
		{
			get { return lat_offset; }
		}

		public double CenteredLong
		{
			get { return centeredLong; }
		}

		public double CenteredLat
		{
			get { return centeredLat; }
		}

		public int MapWidth
		{
			get { return mapwidth; }
		}

		public int MapHeight
		{
			get { return mapheight; }
		}

		public mapType MType
		{
			get { return mType; }
			set
			{
				if (mType != value)
				{
					heldRangeValid = false;
				}
				mType = value;
			}
		}

		/// <summary>true: a window map's fitted palette range only widens from pass to pass, so a height keeps its
		/// colour while the window moves (the zoom map following its vessel); a new scale, mode or body fits afresh.
		/// false: each pass fits its own window.</summary>
		internal bool HoldAutoRange
		{
			get { return holdAutoRange; }
			set
			{
				if (holdAutoRange != value)
				{
					heldRangeValid = false;
				}
				holdAutoRange = value;
			}
		}

		public bool ColorMap
		{
			get { return colorMap; }
			set { colorMap = value; }
		}

		public bool Terminator
		{
			get { return terminator; }
			set { terminator = value; }
		}

		// The active vessel's scanner bitmask, for the small map's "not covered by your active sensors"
		// dimming (SCANUtil.isCoveredByAll). Nothing = off; only mapSource.Data ever sets it.
		public SCANtype SensorMask
		{
			get { return sensorMask; }
			set { sensorMask = value; }
		}

		public mapSource MSource
		{
			get { return mSource; }
		}

		// The texture to display: the RenderTexture the map was composited into, which RawImage.texture
		// and Graphics.Blit both accept. Null until a render has happened. There is no Texture2D copy;
		// PNG export re-composites (renderVisualExport) and SCANmapExporter reads that back.
		public Texture DisplayTexture
		{
			get { return gpuRendered && visualRenderTex != null ? visualRenderTex : null; }
		}

		public bool GpuRendered
		{
			get { return gpuRendered; }
		}

		public RenderTexture VisualRenderTexture
		{
			get { return visualRenderTex; }
		}

		public CelestialBody Body
		{
			get { return body; }
		}

		public SCANresourceGlobal Resource
		{
			get { return resource; }
			set { resource = value; }
		}

		public bool ResourceActive
		{
			get { return resourceActive; }
			set { resourceActive = value; }
		}

		public SCANmapLegend MapLegend
		{
			get { return mapLegend; }
			internal set { mapLegend = value; }
		}

		public MapProjection Projection
		{
			get { return projection; }
			set { projection = value; }
		}

		internal float[,] Big_HeightMap
		{
			get { return big_heightmap; }
		}

		public bool UseCustomRange
		{
			get { return useCustomRange; }
		}

		public float CustomMin
		{
			get { return customMin; }
		}

		public float CustomMax
		{
			get { return customMax; }
		}

		public float CustomRange
		{
			get { return customRange; }
		}

		public float CustomResourceMin
		{
			get { return customResourceMin; }
		}

		public float CustomResourceMax
		{
			get { return customResourceMax; }
		}

		// What the planet overlay changes per selection (see the fields). Everything a map does
		// differently because of its source alone is in the profile.
		internal bool BaseNone
		{
			get { return baseNone; }
			set { baseNone = value; }
		}

		internal float OutputAlpha
		{
			get { return outputAlpha; }
			set { outputAlpha = value; }
		}

		internal float ResGreyBlend
		{
			get { return resGreyBlend; }
			set { resGreyBlend = value; }
		}

		#endregion

		#region Big Map methods and fields

		/* MAP: Big Map height map caching */
		private float[,] big_heightmap;
		// Geographic grids for bodies this map is not currently showing. A body switch used to zero the
		// cache, so coming back re-sampled every covered pixel from PQS - about 1.3 s of CPU on a
		// scanned RSS body at 1440 wide, five seconds of wall clock under the per-frame build budget.
		// Park them instead: terrain does not change at runtime, and zero still means "unsampled", so a
		// grid handed back is never wrong, only incomplete - there is nothing to invalidate. setWidth
		// drops the lot, so every parked grid is always at the current width and the memory budget is
		// just a count of them.
		private readonly Dictionary<int, float[,]> parkedHeightmaps = new Dictionary<int, float[,]>();
		private readonly List<int> parkedOrder = new List<int>();   // least recently parked first

		// Once-per-pass guard for PublishRetainedHeight: buildSlice reaches its stamp block on every frame
		// after completion until the pass finishes. Reset by resetMap with everything else per pass.
		private bool retainedGridPublished;
		// Parked grids outlive a scene change, as the live one does, so this is a standing cost once you
		// have browsed a few bodies. 32 MB is every body in an RSS system at the 720 default (about
		// 1 MB each), seven of them at 1440, and none at all at a width where one grid cannot fit.
		private const long ParkedHeightmapBudget = 32L << 20;
		private double centeredLong, centeredLat;

		// This pass reads the body's prebuilt 360x180 height map instead of sampling PQS - the same grid
		// and values the classic small map and terrain overlay drew from SCANdata.HeightMapValue. Only
		// for a source the profile allows it, at one pixel per degree, once the grid is built. Decided
		// once per pass in resetMap, so a pass never changes source part-way through.
		private bool heightGridPass;

		// Zero is "unsampled" in the cache, so a true 0 m is stored as -0.001, as terrainHeightToArray does.
		private void gridHeightToArray(int ilon, int ilat)
		{
			float alt = data.HeightMapValue(body.flightGlobalsIndex, ilon, ilat);
			if (alt == 0f)
			{
				alt = -0.001f;
			}

			big_heightmap[ilon, ilat] = alt;
		}

		private void terrainHeightToArray(double lon, double lat, int ilon, int ilat)
		{
			passHeightSamples++;
			float alt = 0f;
			// A Mirage body is sampled at the archive level that matches this map's pixel size.
			alt = (float)SCANUtil.getElevation(body, lon, lat, mirageSampleLevel());
			if (alt == 0f)
			{
				alt = -0.001f;
			}

			big_heightmap[ilon, ilat] = alt;
		}

		// SCANmirage.LevelForScale for this map's body and scale, worked out once rather than per pixel. A
		// Mirage body whose height layer is not up yet answers -1: asked again next time, not kept.
		private int sampleLevel = -1;
		private double sampleLevelScale = double.NaN;
		private CelestialBody sampleLevelBody;

		private int mirageSampleLevel()
		{
			if (sampleLevelScale != mapscale || !ReferenceEquals(sampleLevelBody, body))
			{
				sampleLevel = SCANmirage.LevelForScale(body, mapscale);
				if (sampleLevel >= 0 || !SCANmirage.IsMirageBody(body))
				{
					sampleLevelScale = mapscale;
					sampleLevelBody = body;
				}
			}

			return sampleLevel;
		}

		/* MAP: Projection methods for converting planet coordinates to the rectangular texture */
		private MapProjection projection = MapProjection.Rectangular;

		internal void setProjection(MapProjection p)
		{
			if (projection == p)
			{
				return;
			}

			projection = p;
			// A window map's caches are sampled in projected pixel space; a geographic cache is the globe
			// whatever projection is shown, and stays.
			if (!profile.GeographicCache)
			{
				clearWindowCaches();
			}
		}

		internal double projectLongitude(double lon, double lat)
		{
			lon = (lon + 3600 + 180) % 360 - 180;
			lat = (lat + 1800 + 90) % 180 - 90;
			switch (projection)
			{
				case MapProjection.KavrayskiyVII:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					lon = (3.0f * lon / 2.0f / Math.PI) * Math.Sqrt(Math.PI * Math.PI / 3.0f - lat * lat);
					return Mathf.Rad2Deg * lon;
				case MapProjection.Polar:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					if (lat < 0)
					{
						lon = 1.3 * Math.Cos(lat) * Math.Sin(lon) - Math.PI / 2;
					}
					else
					{
						lon = 1.3 * Math.Cos(lat) * Math.Sin(lon) + Math.PI / 2;
					}
					return Mathf.Rad2Deg * lon;
				case MapProjection.Orthographic:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double centerLon = Mathf.Deg2Rad * centeredLong;
					double centerLat = Mathf.Deg2Rad * centeredLat;

					if (Math.Sin(centerLat) * Math.Sin(lat) + Math.Cos(centerLat) * Math.Cos(lat) * Math.Cos(lon - centerLon) < 0)
					{
						return -200;
					}

					lon = 1.5 * Math.Cos(lat) * Math.Sin(lon - centerLon);

					return Mathf.Rad2Deg * lon;
				default:
					return lon;
			}
		}

		internal double projectLatitude(double lon, double lat)
		{
			lon = (lon + 3600 + 180) % 360 - 180;
			lat = (lat + 1800 + 90) % 180 - 90;
			switch (projection)
			{
				case MapProjection.Polar:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					if (lat < 0)
					{
						lat = 1.3 * Math.Cos(lat) * Math.Cos(lon);
					}
					else
					{
						lat = -1.3 * Math.Cos(lat) * Math.Cos(lon);
					}
					return Mathf.Rad2Deg * lat;
				case MapProjection.Orthographic:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double centerLon = Mathf.Deg2Rad * centeredLong;
					double centerLat = Mathf.Deg2Rad * centeredLat;

					if (Math.Sin(centerLat) * Math.Sin(lat) + Math.Cos(centerLat) * Math.Cos(lat) * Math.Cos(lon - centerLon) < 0)
					{
						return -200;
					}

					lat = 1.5 * (Math.Cos(centerLat) * Math.Sin(lat) - Math.Sin(centerLat) * Math.Cos(lat) * Math.Cos(lon - centerLon));

					return Mathf.Rad2Deg * lat;
				default:
					return lat;
			}
		}

		internal double unprojectLongitude(double lon, double lat)
		{
			if (lat > 90)
			{
				lat = 180 - lat;
				lon += 180;
			}
			else if (lat < -90)
			{
				lat = -180 - lat;
				lon += 180;
			}
			lon = (lon + 3600 + 180) % 360 - 180;
			lat = (lat + 1800 + 90) % 180 - 90;
			switch (projection)
			{
				case MapProjection.KavrayskiyVII:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					lon = lon / Math.Sqrt(Mathf.PI * Math.PI / 3.0f - lat * lat) * 2.0f * Math.PI / 3.0f;
					return Mathf.Rad2Deg * lon;
				case MapProjection.Polar:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double lat0 = Math.PI / 2;
					if (lon < 0)
					{
						lon += Math.PI / 2;
						lat0 = -Math.PI / 2;
					}
					else
					{
						lon -= Math.PI / 2;
					}
					lon /= 1.3;
					lat /= 1.3;
					double p = Math.Sqrt(lon * lon + lat * lat);
					double c = Math.Asin(p);
					lon = Math.Atan2((lon * Math.Sin(c)), (p * Math.Cos(lat0) * Math.Cos(c) - lat * Math.Sin(lat0) * Math.Sin(c)));
					lon = (Mathf.Rad2Deg * lon + 180) % 360 - 180;
					if (lon <= -180)
					{
						lon = -180;
					}

					return lon;
				case MapProjection.Orthographic:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double centerLon = Mathf.Deg2Rad * centeredLong;
					double centerLat = Mathf.Deg2Rad * centeredLat;

					double p2 = Math.Sqrt(lon * lon + lat * lat);
					double c2 = Math.Asin(p2 / 1.5);

					if (Math.Cos(c2) < 0)
					{
						return 300;
					}

					lon = centerLon + Math.Atan2(lon * Math.Sin(c2), p2 * Math.Cos(c2) * Math.Cos(centerLat) - lat * Math.Sin(c2) * Math.Sin(centerLat));

					lon = (Mathf.Rad2Deg * lon + 180) % 360 - 180;

					if (lon <= -180)
					{
						lon += 360;
					}

					return lon;
				default:
					return lon;
			}
		}

		internal double unprojectLatitude(double lon, double lat)
		{
			if (lat > 90)
			{
				lat = 180 - lat;
				lon += 180;
			}
			else if (lat < -90)
			{
				lat = -180 - lat;
				lon += 180;
			}
			lon = (lon + 3600 + 180) % 360 - 180;
			lat = (lat + 1800 + 90) % 180 - 90;
			switch (projection)
			{
				case MapProjection.Polar:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double lat0 = Math.PI / 2;
					if (lon < 0)
					{
						lon += Math.PI / 2;
						lat0 = -Math.PI / 2;
					}
					else
					{
						lon -= Math.PI / 2;
					}
					lon /= 1.3;
					lat /= 1.3;
					double p = Math.Sqrt(lon * lon + lat * lat);
					double c = Math.Asin(p);
					lat = Math.Asin(Math.Cos(c) * Math.Sin(lat0) + (lat * Math.Sin(c) * Math.Cos(lat0)) / (p));
					return Mathf.Rad2Deg * lat;
				case MapProjection.Orthographic:
					lon = Mathf.Deg2Rad * lon;
					lat = Mathf.Deg2Rad * lat;
					double centerLat = Mathf.Deg2Rad * centeredLat;

					double p2 = Math.Sqrt(lon * lon + lat * lat);
					double c2 = Math.Asin(p2 / 1.5);

					if (Math.Cos(c2) < 0)
					{
						return 300;
					}

					lat = Math.Asin(Math.Cos(c2) * Math.Sin(centerLat) + (lat * Math.Sin(c2) * Math.Cos(centerLat)) / p2);

					return Mathf.Rad2Deg * lat;
				default:
					return lat;
			}
		}

		/* MAP: scaling, centering (setting origin), translating, etc */
		private double mapscale, lon_offset, lat_offset;
		private int mapwidth, mapheight;
		private bool resourceActive;
		private float[,] resourceCache;
		private int resourceInterpolation = 4;
		private int resourceMapWidth = 4;
		private int resourceMapHeight = 2;
		private double resourceMapScale = 1;
		private bool randomEdges = true;
		private int startLine;
		private int stopLine;
		bool holdAutoRange, heldRangeValid;   // HoldAutoRange, and whether heldMin/heldMax hold a range yet
		float heldMin, heldMax;
		double sunLonCenter;
		double sunLatCenter;
		double gamma;
		Vector4 sunDir;   // the subsolar point as a direction, for the night lights (composite shader pass 2)

		internal void setSize(Vector2 size)
		{
			setSize((int)size.x, (int)size.y);
		}

		internal void setSize(int w, int h, int interpolation = 2, int start = 0, int stop = 0)
		{
			if (w == 0)
			{
				w = 360 * (Screen.width / 360);
			}

			if (w > 360 * 4)
			{
				w = 360 * 4;
			}

			mapwidth = w;
			mapscale = mapwidth / 360f;
			if (h <= 0)
			{
				h = (int)(180 * mapscale);
			}

			mapheight = h;
			startLine = start;
			stopLine = stop == 0 ? mapheight - 1 : stop;
			// Window-map caches, pixel space (see prepRow): the GPU data path fills them per rendered
			// pixel, so the zoom map and RPM render Altimetry/Slope/Biome the way the big map does.
			// Sized by ensureModeCaches on the next reset, for the mode that actually reads them: a
			// window map that only ever shows Altimetry never allocates the biome index.
			big_heightmap = null;
			invalidateGpuDataCache();
			resourceMapWidth = mapwidth;
			resourceMapHeight = mapheight;
			resourceCache = null;   // buildResourceCache sizes it when a resource layer is actually on
			resourceInterpolation = interpolation;
			resourceMapScale = resourceMapWidth / 360f;
			randomEdges = false;
		}

		// reset: false for a caller that resets itself straight after with the real mode - the planet
		// overlay, which would otherwise reset twice per build, the first time with the previous
		// selection's mType and a coverageChecksum over 64,800 cells thrown away two lines later.
		internal void setWidth(int w, bool reset = true)
		{
			if (w == 0)
			{
				w = 360 * (int)(Screen.width / 360);
				if (w > 360 * 4)
				{
					w = 360 * 4;
				}
			}
			if (w < 360)
			{
				w = 360;
			}

			if (mapwidth == w)
			{
				return;
			}

			mapwidth = w;
			resourceMapHeight = SCAN_Settings_Config.Instance.ResourceMapHeight;
			resourceMapWidth = resourceMapHeight * 2;
			resourceInterpolation = SCAN_Settings_Config.Instance.Interpolation;
			resourceMapScale = resourceMapWidth / 360f;
			resourceCache = null;   // buildResourceCache sizes it when a resource layer is actually on
			randomEdges = true;
			mapscale = mapwidth / 360f;
			mapheight = (int)(w / 2);
			startLine = 0;
			stopLine = mapheight - 1;
			/* big map caching: sized per mode by ensureModeCaches on the reset below */
			big_heightmap = null;
			// Every parked grid is at the old width, so none of them can be handed back. Dropping them
			// here is also what lets the budget below be a count: all parked grids share one size.
			parkedHeightmaps.Clear();
			parkedOrder.Clear();
			// Just wiped big_heightmap. mapwidth is part of gpuConfigHash so
			// the stale claim can't match today, but the caches are empty either way - don't leave a
			// "data is complete" flag standing behind them.
			invalidateGpuDataCache();
			if (reset)
			{
				resetMap(resourceActive);
			}
		}

		// Free the Unity objects this map owns. Texture2D/RenderTexture/Material are NOT GC-managed
		// and are NOT auto-destroyed on scene load, so an orphaned SCANmap (the bigmap/spotmap
		// wrappers are re-created per scene) leaks them - SCANmap is a plain class with no finalizer.
		// The owning window's OnDestroy calls this. Safe to call more than once.
		internal void Destroy()
		{
			// Visual mode registers this body's textures with the controller (refreshVisualMapTexture) and
			// nothing releases them when the owner simply goes away - an IVA exit, a vessel switch, a scene
			// change. A stale claim also blocks every other map from freeing that body (the shared-body guard
			// in UnloadMapTexture), so release this source's claim here too. Idempotent: the per-source
			// slot is nulled first, then the guard, then the dictionary lookup, so an owner that already
			// released (big map, zoom map, main map) just no-ops.
			if (SCANcontroller.controller != null && body != null)
			{
				SCANcontroller.controller.UnloadMapTexture(body, mSource);
			}

			if (coverageFlags != null) { UnityEngine.Object.Destroy(coverageFlags); coverageFlags = null; }
			if (compositeMaterial != null) { UnityEngine.Object.Destroy(compositeMaterial); compositeMaterial = null; }
			if (heightMaterial != null) { UnityEngine.Object.Destroy(heightMaterial); heightMaterial = null; }
			if (heightTex != null) { heightTex.Release(); UnityEngine.Object.Destroy(heightTex); heightTex = null; }
			if (heightColumns != null) { UnityEngine.Object.Destroy(heightColumns); heightColumns = null; }
			if (heightRows != null) { UnityEngine.Object.Destroy(heightRows); heightRows = null; }
			if (visualRenderTex != null) { visualRenderTex.Release(); UnityEngine.Object.Destroy(visualRenderTex); visualRenderTex = null; }
			if (exporter != null) { UnityEngine.Object.Destroy(exporter.gameObject); exporter = null; }
			if (elevationTex != null) { UnityEngine.Object.Destroy(elevationTex); elevationTex = null; }
			elevationUpload.Release();
			if (resourceTex != null) { UnityEngine.Object.Destroy(resourceTex); resourceTex = null; }
			if (paletteLUT != null) { UnityEngine.Object.Destroy(paletteLUT); paletteLUT = null; }
			if (biomeLUT != null) { UnityEngine.Object.Destroy(biomeLUT); biomeLUT = null; }

			// The GPU data cache just went away with those textures, so its bookkeeping must go too.
			// bigmap/spotmap are STATIC: the SCANmap outlives this Destroy and gets reused next scene.
			// Leaving dataTexKey stamped means resetMap's instant-recolour path matches on
			// the next open with the same body+mode+projection+zoom, skips the whole sample sweep, and
			// re-Blits from elevationTex that are now null - a blank map until you switch
			// body (which changes the hash) and back.
			invalidateGpuDataCache();

			// Clear resourceCache to free memory
			resourceCache = null;
		}

		private void ensureModeCaches()
		{
			if (mapwidth <= 0 || mapheight <= 0)
			{
				return;
			}

			// baseNone: the resource-only planet overlay, which resetMap leaves with nothing to build.
			bool wantElev = !baseNone && pqs
				&& (mType == mapType.Altimetry || mType == mapType.Slope || (mType == mapType.Biome && profile.BiomeUnderlay));

			if (wantElev && (big_heightmap == null || big_heightmap.GetLength(0) != mapwidth || big_heightmap.GetLength(1) != mapheight))
			{
				// The body's SCANtextures may still hold a completed CPU-sampled grid at exactly this size
				// (TrySeedRetainedHeight): start from it and sample only the cells still missing, instead of
				// re-sampling the globe. A parked grid wins over both - this only runs when no right-sized
				// cache is held already.
				big_heightmap = TrySeedRetainedHeight() ?? new float[mapwidth, mapheight];
			}
		}

		// The last rung of the source ladder for a geographic elevation pass: when this body's SCANtextures
		// keeps a completed CPU-sampled grid at exactly this map's size - published by an earlier Altimetry or
		// Slope pass (PublishRetainedHeight) - that grid stands in for a fresh zero cache, so prepRow PQS-
		// samples only the cells still missing (new coverage since it was published) and the pass stages its
		// rows in one frame instead of re-sampling the globe. Null when nothing is retained at this size, or
		// for the prebuilt 1-degree grid pass, whose cells would otherwise mix two sources in one cache. The
		// zero "unsampled" sentinel survives the copy, so a seeded cell is never re-sampled and a missing one
		// always is - coverage growth since publication picks itself up per pixel, as ever.
		private float[,] TrySeedRetainedHeight()
		{
			if (!profile.GeographicCache || heightGridPass || !pqs || body == null)
			{
				return null;
			}

			// GetTextures hands back null with VisibleMapsActive off (and the controller is gone between scenes):
			// nothing retained to seed from, as ever.
			SCANtextures t = SCANcontroller.controller != null ? SCANcontroller.controller.GetTextures(body) : null;

			if (t == null || !t.TryGetCpuElevation(mapwidth, mapheight, out float[,] grid))
			{
				SCANUtil.SCANlog("[{0}] {1}: no retained CPU elevation grid at {2}x{3} - not seeded", body.bodyName, mType, mapwidth, mapheight);
				return null;
			}

			long sampled = 0;
			for (int y = 0; y < mapheight; y++)
			{
				for (int x = 0; x < mapwidth; x++)
				{
					if (grid[x, y] != 0f) { sampled++; }
				}
			}

			SCANUtil.SCANlog("[{0}] {1} seeded its {2}x{3} elevation cache from the grid retained in SCANtextures ({4:N0} cells already sampled - no full PQS re-sample)",
				body.bodyName, mType, mapwidth, mapheight, sampled);

			return grid;
		}

		// Hand this pass's completed geographic elevation grid to the body's SCANtextures for later maps at
		// the same size (TrySeedRetainedHeight). Once per pass - buildSlice reaches its stamp block on every
		// frame after completion until the pass finishes, and a recolour sweep never gets here at all. Only
		// the two modes whose whole job is elevation publish: Biome's underlay grid and the prebuilt 1-degree
		// pass are derived or cheap to rebuild, and a planet overlay samples no PQS of its own account.
		private void PublishRetainedHeight()
		{
			if (retainedGridPublished)
			{
				return;
			}

			retainedGridPublished = true;

			if (!profile.GeographicCache || heightGridPass || !pqs || big_heightmap == null || body == null)
			{
				return;
			}

			if (mType != mapType.Altimetry && mType != mapType.Slope)
			{
				return;
			}

			SCANtextures t = SCANcontroller.controller != null ? SCANcontroller.controller.GetTextures(body) : null;

			if (t == null)
			{
				return;   // nothing to publish into
			}

			t.PublishCpuElevation(big_heightmap, mapwidth, mapheight);
		}

		/// <summary>
		/// Drop the claims that say the GPU already holds usable work, without touching the work itself.
		/// Anything that destroys or reallocates the data textures, the LUTs or the CPU caches behind
		/// them must call this, or resetMap will trust a cache that isn't there.
		///
		/// The resource grid and its texture are deliberately NOT dropped here, and a new cache belongs
		/// here only if its key cannot tell the difference. resourceGridKey says which FIELD was sampled
		/// - body, resource, window, grid size, biome locks - and a reset or a resize changes none of
		/// that, so a grid that still matches its key is still correct, and re-sampling it is the most
		/// expensive thing a pass can do (see buildResourceCache). The callers that really do invalidate
		/// the grid null resourceCache itself, which buildResourceCache catches by size.
		/// </summary>
		private void invalidateGpuDataCache()
		{
			dataTexKey.Invalidate();
			gpuRendered = false;
			gpuRecolorSweep = false;
			biomeLUTCount = 0;
			biomeLUTKey.Invalidate();
			paletteLUTKey.Invalidate();
			// Not a claim on anything, just this pass's memo of the resource key: the grid keeps its own.
			resourceConfigKey = 0;
		}

		internal void centerAround(double lon, double lat)
		{
			double oldLonOffset = lon_offset, oldLatOffset = lat_offset;
			double oldCenteredLong = centeredLong, oldCenteredLat = centeredLat;

			centeredLong = lon;
			centeredLat = lat;

			if (projection == MapProjection.Orthographic)
			{
				double lo = projectLongitude(lon, lat);
				double la = projectLatitude(lon, lat);
				lon_offset = 180 + lo - (mapwidth / mapscale) / 2;
				lat_offset = 90 + la - (mapheight / mapscale) / 2;
			}
			else
			{
				lon_offset = 180 + lon - (mapwidth / mapscale) / 2;
				lat_offset = 90 + lat - (mapheight / mapscale) / 2;
			}

			// A window map's caches are pixel space, so a moved window invalidates them. Same window
			// (the zoom map re-centres on every reset) keeps them, which is what makes a refresh warm.
			if (!profile.GeographicCache && (lon_offset != oldLonOffset || lat_offset != oldLatOffset || centeredLong != oldCenteredLong || centeredLat != oldCenteredLat))
			{
				clearWindowCaches();
			}
		}

		internal double scaleLatitude(double lat)
		{
			lat -= lat_offset;
			lat *= 180f / (mapheight / mapscale);
			return lat;
		}

		internal double scaleLongitude(double lon)
		{
			if (lon_offset < 0 && Math.Abs(lon_offset) < lon)
			{
				lon -= 360;
			}
			else if (lon_offset > 0 && Math.Abs(lon_offset) > lon)
			{
				lon += 360;
			}

			lon -= lon_offset;
			lon *= 360f / (mapwidth / mapscale);
			return lon;
		}

		private double unScaleLatitude(double lat)
		{
			lat -= lat_offset;
			lat += 90;
			lat *= mapscale;
			return lat;
		}

		private double unScaleLongitude(double lon)
		{
			lon -= lon_offset;
			lon += 180;
			lon *= mapscale;
			return lon;
		}

		private double fixUnscale(double value, int size)
		{
			if (value < 0)
			{
				value = 0;
			}
			else if (value >= (size - 0.5f))
			{
				value = size - 1;
			}

			return value;
		}

		/* MAP: internal state */
		private mapType mType;
		private mapSource mSource;
		private readonly SCANmapProfile profile;   // the fixed per-source behaviour; see SCANmapProfile
		private CelestialBody body = null; // all refs are below
		private SCANresourceGlobal resource;
		private SCANdata data;
		private SCANmapLegend mapLegend;
		private int mapstep; // all refs are below
		private bool pqs;
		private float customMin;
		private float customMax;
		private float customRange;
		private float customResourceMin;
		private float customResourceMax;
		private bool useCustomRange;
		private bool colorMap;
		private bool terminator;
		private SCANtype sensorMask = SCANtype.Nothing;

		/* GPU Visual-mode compositing: renders the Visual map on the GPU sampling the body's
		   original ScaledSpace textures, so no readable CPU copy is needed. Dormant until the
		   composite shader is present in the bundle; otherwise the CPU renderer below runs. */
		private RenderTexture visualRenderTex;
		private Material compositeMaterial;
		private Texture2D coverageFlags;
		private Color32[] coverageFlagsBuf;   // reused CPU buffer for coverageFlags (no per-frame alloc)
		private bool coverageFlagsDirty = true;   // set each resetMap; rebuild the coverage texture once per pass, not per sweep row
		private bool gpuRendered;      // the render target exists at the map's size and DisplayTexture hands it out
			// GPU data textures for the non-Visual modes (all-modes port). Elevation/resource
			// upload from the CPU caches (big_heightmap / resourceCache); a 1-D palette
			// LUT baked from heightToColor colourizes altimetry (legend parity). Shader branches _MapMode.
			private Texture2D elevationTex;
			private Texture2D resourceTex;
			private Texture2D paletteLUT;   // 1024x2: row 0 (v = 0.25) the colour ramp, row 1 (v = 0.75) the grey one for LoRes-only altimetry - one sampler slot for both
			private Texture2D biomeLUT;         // biome mapColors
			private int biomeLUTCount;          // how many entries it holds; also added to the shader _BiomeMapSize
			private CacheKey biomeLUTKey;       // the body and biome count it was baked for
			private int passHeightSamples;
			private int passBuildFrames;
			private float passBuildStart = -1f;
			private float passBuildMs;
			private double passSlowestBuildMs, passSlowestCompositeMs;   // the longest frame's two halves

			// A Mirage body's heights for a data pass, drawn from Mirage's height tiles by the composite shader's
			// height pass and read back into big_heightmap, instead of sampled pixel by pixel on the CPU
			// (pumpGpuHeights). Off: the CPU samples them, as for every other body. Filling: the read-back texels
			// go into the caches a few rows a frame, under the build budget - a big map's million in one frame
			// took 25-35 ms.
			private enum GpuHeights { Off, Binding, Reading, Filling, Done }
			private GpuHeights gpuHeights;
			private float[] heightTexels;   // the readback's texels, kept while Filling (the request's own array is the frame's only)
			private int heightFillRow;      // Filling: the next row to fill
			private bool heightFillRange;   // Filling: the auto-range pre-pass is fitted from the texels too
			private Material heightMaterial;
			private RenderTexture heightTex;
			private Texture2D heightColumns, heightRows;   // setHeightCoordinates
			private UnityEngine.Rendering.AsyncGPUReadbackRequest heightRead;
			// The harness turns it off to hold the GPU's heights against the CPU's
			internal static bool GpuHeightsAllowed = true;
			private readonly RowUploader elevationUpload = new RowUploader();
			private CacheKey resourceGridKey;   // the field resourceCache was sampled from
			private CacheKey resourceTexKey;    // the grid resourceTex was uploaded from
			private CacheKey paletteLUTKey;
			private CacheKey dataTexKey;        // the pass config elevationTex were fully sampled for
			private int pendingDataKey;         // the key the build now in flight will stamp on dataTexKey when it finishes
			// resourceConfigHash walks the body's biomes under BiomeLock and the composite runs every
			// frame of the sweep, so the key is taken once a pass and both resource caches compare
			// against that. 0 = not taken yet this pass.
			private int resourceConfigKey;
			private bool gpuRecolorSweep;   // cosmetic re-sweep in progress: re-Blit cached data with a new LUT (no re-sample)
		// The GPU compositor draws the whole Visual map in one Blit; the scanline is a purely cosmetic
		// reveal (in the CPU path's row order) so it matches the CPU modes' look. Visual and the
		// recolour re-sweep have their end state on the first Blit, so their line is paced by wall-clock
		// time (the scanline setting) rather than by pump calls: a pass takes the same time on any map
		// size, frame rate or map generation budget. The data modes build row by row, so their line tracks
		// mapstep instead. passComplete gates isMapComplete so the pump keeps re-compositing until the
		// reveal finishes.
		private bool passComplete = true;   // the fully revealed composite happened, or nothing renders this map; true until a reset starts a pass, so an unsized map is never pumped
		private float sweepStart = -1f;   // realtimeSinceStartup at this pass's first composite; -1 until then
		private float sweepDuration = BaseSweepDuration;   // this pass's sweep length; taken when its clock starts
		private const float BaseSweepDuration = 1f;        // the sweep at 1x - the scanline setting scales this
		private float noiseSeed;          // per-pass seed for the shader's no-data static (re-rolled in resetMap like the CPU's Random.value per pass)

		// What the planet overlay changes per selection, through the properties above. The fixed
		// per-source switches are the profile's.
		private bool baseNone;               // true: no base layer, only the resource pass over clear (resource planet overlay)
		private float outputAlpha = 1f;      // final multiplier on the composite (terrain planet overlay: 0.9)
		private float resGreyBlend = 0.3f;   // resourceToColor32's Transparency argument for below-range cells
		private int rangeRow = -1;           // autoRange pre-pass cursor: -1 not started, >= mapheight done
		private int rangeCol;                // ... and its column within rangeRow
		private int rowCol;                  // prepRow's column within row mapstep
		// TEMP heightmap diagnostics - strip with the rest of these once the underfill is verified in game.
		private bool diagStaleCleared;
		private bool diagPreviewShown;
		// A window map's caches were dropped under the current view (clearWindowCaches: pan step, zoom level,
		// re-centre): _ElevationTex still holds the previous window's samples. See clearElevationTexForView.
		private bool elevationTexStale;
		// buildSlice returned false with the auto-range pre-pass unfinished (getPartialMap may preview over it).
		private bool rangePrePassPending;
		// This composite is a full-frame underfill preview while the pre-pass runs: reveal forced to 1 and
		// passComplete left alone, so the pump stays open for the rows that follow. See getPartialMap.
		private bool heightPreviewComposite;
		// Time a building map always gets each frame, however much of the shared budget the builders before it
		// spent: every map makes progress, none waits for the others to finish, and none makes a long frame.
		// A whole row was the floor, tens of milliseconds where PQS is slow.
		private const double MinSliceMs = 0.5;
		private float rangeMin, rangeMax;
		private int rangeSamples;

		/* MAP: nearly trivial functions */
		public void setBody(CelestialBody b)
		{
			SCANcontroller.controller.unloadPQS(body, mSource);

			bool bodyChanged = body != b;
			int outgoingBody = body != null ? body.flightGlobalsIndex : -1;   // `body` is reassigned below
			if (bodyChanged)
			{
				heldRangeValid = false;
			}

			if (bodyChanged)
			{
				SCANcontroller.controller.UnloadMapTexture(body, mSource);
				body = b;
			}

			// Visual textures are registered per body and loaded lazily at the needed mip; only for that mode.
			refreshVisualMapTexture();

			data = SCANUtil.getData(body);

			SCANcontroller.controller.loadPQS(body, mSource);
			pqs = SCANUtil.isValidPQSTerrain(body);

			// The height and resource caches are per body: terrain and resources do not change at
			// runtime, and new coverage is picked up per pixel by the "unsampled" checks. So they
			// survive same-body calls (the big map calls setBody on every open), and on a real body
			// change the height grid is parked rather than zeroed - see swapParkedHeightmap.
			if (profile.GeographicCache && bodyChanged)
			{
				swapParkedHeightmap(outgoingBody, body.flightGlobalsIndex);
			}

			if (SCANconfigLoader.GlobalResource)
			{
				if (resource != null)
				{
					resource.CurrentBodyConfig(body.bodyName);
				}
			}
		}

		/// <summary>
		/// Visual mode's texture sources are per-body (the controller's TextureAtlas of SCANtextures handlers): the
		/// SCANSAT_BODY_TEXTURES paths and the GPU textures loaded from them. Claim the body for this
		/// map source the first time this map shows Visual, and hold that claim while the map stays on
		/// the body - a mode toggle does NOT release it. Releasing on every non-Visual mode meant
		/// Visual -> Altimetry -> Visual destroyed the body's textures and read them again, and for a
		/// file with no mip chain (most RSS colour maps: 16384x8192 DXT5, one level) that is the whole
		/// 128 MiB off disk, about 85 ms on the main thread, per toggle - twice, with the normal map.
		/// The claim is released where the body really goes away: setBody on a body change, the window's
		/// Close, this map's Destroy, and the controller's own scene teardown. Nothing is held for a map
		/// that never shows Visual.
		/// </summary>
		private void refreshVisualMapTexture()
		{
			if (SCANcontroller.controller == null || body == null)
			{
				return;
			}

			if (mType == mapType.Visual)
			{
				SCANcontroller.controller.LoadVisualMapTexture_Renamed(body, mSource);
			}
		}

		public void setCustomRange(float min, float max, float rMin, float rMax)
		{
			useCustomRange = true;
			customMin = min;
			customMax = max;
			customRange = max - min;
			customResourceMin = rMin;
			customResourceMax = rMax;
		}

		// A pass holds "incomplete" until its cosmetic sweep finishes, so the pump keeps re-compositing
		// the advancing scanline; a map nothing renders completes on its first pump.
		internal bool isMapComplete()
		{
			return passComplete;
		}

		// A gesture - a right-drag pan, a wheel zoom - moves the view without restarting a pass: every
		// step marks the view changed and refreshView re-composites the settled state once (the same data
		// textures at new offsets and scale), so the window tracks the pointer with no sweep animation and
		// no re-sample. While Mirage tiles stream in for the new view, the pass is held open so the pump
		// keeps re-compositing as they land; the authoritative pass - a real resetMap - runs once the
		// gesture settles (SCAN_UI_ZoomMap), re-sampling data modes at the final view.
		private bool viewDirty;
		private bool lastCompositeMirageLoading;

		internal bool ViewDirty
		{
			get { return viewDirty; }
		}

		internal void markViewChanged()
		{
			viewDirty = true;
		}

		internal void refreshView()
		{
			if (!viewDirty)
			{
				return;
			}

			viewDirty = false;

			// An unfinished pass is already composited every frame by the pump; a gesture over one needs no
			// extra draw. Nothing rendered at all (no shader, Visual maps off) has nothing to move.
			if (data == null || !gpuRendered || !passComplete || !willRenderGPU(mType))
			{
				return;
			}

			// A gesture over a dropped window cache: zero the stale samples first so this composite stands in from
			// _HeightMap at the new offsets instead of reading the previous window's data glued to the screen.
			consumeElevationStale();

			composite();

			// Tiles of the new view still landing: hold the pass open so getPartialMap keeps re-compositing
			// until they have - a gesture must not strand the map at the coarse fallback level.
			if (lastCompositeMirageLoading)
			{
				passComplete = false;
			}
		}
		public void resetMap(bool resourceOn, bool setRes = true)
		{
			passComplete = false;

			// A gesture's held Mirage detail level ends here: this pass plans afresh at the settled view, so the window
			// atlas is made - or rebuilt once - for the scale the map has come to rest at.
			if (mirageWindow != null)
			{
				mirageWindow.heldDetailLevel = -1;
			}
			gpuRecolorSweep = false;   // a recolour in flight ends here; the decision below is made afresh. Left set, a mode switch mid-sweep re-Blit the new mode from textures never built for it.
			sweepStart = -1f;
			rangeRow = -1;
			rowCol = 0;
			gpuHeights = GpuHeights.Off;
			// An auto-range map on a body with no terrain to fit (the Sun, a gas giant) never runs the pre-pass, and
			// the empty range it starts with divided by zero in the palette, every frame: it takes the body's
			// configured range instead, the one its legend already shows
			if (profile.AutoRange && !pqs)
			{
				SCANterrainConfig tc = SCANUtil.getTerrainConfig(data);
				customMin = tc.MinTerrain;
				customMax = Math.Max(tc.MaxTerrain, tc.MinTerrain + 1f);
				customRange = customMax - customMin;
			}

			noiseSeed = UnityEngine.Random.value;
			passHeightSamples = 0;
			passBuildFrames = 0;
			passBuildStart = -1f;
			passBuildMs = 0f;
			diagStaleCleared = false;   // TEMP heightmap diagnostics
			diagPreviewShown = false;
			retainedGridPublished = false;   // a new pass may publish its completed grid again (PublishRetainedHeight)
			passSlowestBuildMs = passSlowestCompositeMs = 0;
			resourceConfigKey = 0;       // new pass: take the resource key again (the field may have changed under us)
			coverageFlagsDirty = true;   // new pass: refresh the GPU coverage stencil once from live coverage
			resourceActive = resourceOn;
			heightGridPass = profile.HeightGrid && data != null && data.Built && mapwidth == 360 && mapheight == 180 && projection == MapProjection.Rectangular;
			ensureModeCaches();   // this pass's caches, and only this pass's
			if (SCANconfigLoader.GlobalResource && setRes)
			{ //Make sure that a resource is initialized if necessary
				if (resource != null && body != null)
				{
					resource.CurrentBodyConfig(body.bodyName);
				}

				resetResourceMap();
			}

			if (terminator)
			{
				double sunLon = body.GetLongitude(Planetarium.fetch.Sun.position, false);
				double sunLat = body.GetLatitude(Planetarium.fetch.Sun.position, false);

				sunLatCenter = SCANUtil.fixLatShift(sunLat);

				if (sunLatCenter >= 0)
				{
					sunLonCenter = SCANUtil.fixLonShift(sunLon + 90);
				}
				else
				{
					sunLonCenter = SCANUtil.fixLonShift(sunLon - 90);
				}

				gamma = Math.Abs(sunLatCenter) < 0.55 ? 100 : Math.Tan(Mathf.Deg2Rad * (90 - Math.Abs(sunLatCenter)));

				double rlat = sunLat * Mathf.Deg2Rad, rlon = sunLon * Mathf.Deg2Rad;
				sunDir = new Vector4((float)(Math.Cos(rlat) * Math.Cos(rlon)), (float)Math.Sin(rlat), (float)(Math.Cos(rlat) * Math.Sin(rlon)), 0f);
			}

			// mType is set (via MType or the resetMap(mode,...) overload) before every call
			// here, so this covers map-type switches that don't go through setBody.
			refreshVisualMapTexture();

			// What this pass has to build. Visual has nothing: its end state is one composite of the body's
			// textures. A body without PQS or without a biome map has nothing either (the shader draws
			// its static), nor has the resource-only overlay (the composite builds its cache lazily). A
			// data mode whose cache is already fully sampled for this exact config - a colourisation-only
			// change (palette, clamp, terminator) leaves the config hash the same - re-Blits the cached
			// data with the rebuilt LUT under a new sweep, no re-sample. Everything else builds from row 0.
			mapstep = mapheight;
			bool dataMode = mType == mapType.Altimetry || mType == mapType.Slope || mType == mapType.Biome;

			if (dataMode && !gpuNoData() && !baseNone && willRenderGPU(mType))
			{
				// The config hash includes a coverage checksum. A cell scanned after its row was sampled
				// is in the next pass's stencil but not in the data (it uploads as 0 m and draws black),
				// so a build is stamped with the coverage it STARTED from, never the coverage at its end:
				// any growth during the pass fails this compare and forces a rebuild, which samples
				// exactly the new cells.
				int configHash = gpuConfigHash();

				// A resource layer used to force the full prep here, because resetResourceMap wiped the
				// abundance grid on every reset. It keeps the grid now (resourceConfigHash decides when to
				// re-sample), so a resource map takes this shortcut like any other: the composite's lazy
				// buildResourceCache finds the grid it already has.
				if (dataTexKey.Valid(configHash))
				{
					// dataTexKey stays the build's: a recolour adds no samples, so it must not claim
					// coverage that arrived during it.
					gpuRecolorSweep = true;
				}
				else
				{
					// A full data build starts now and overwrites the data textures row by row. Until it
					// completes (buildSlice stamps the key again) they hold a mix of passes, so a reset in
					// the meantime must not take the shortcut above.
					dataTexKey.Invalidate();
					pendingDataKey = configHash;
					mapstep = 0;
					if (wantsGpuHeights())
					{
						gpuHeights = GpuHeights.Binding;
					}
				}
			}
		}

		public void resetMap(mapType mode, bool resourceOn, bool setRes = true)
		{
			mType = mode;
			resetMap(resourceOn, setRes);
		}

		public void resetResourceMap()
		{
			if (profile.ResourceGridFromSettings)
			{
				if (SCAN_Settings_Config.Instance.ResourceMapHeight != resourceMapHeight)
				{
					resourceMapHeight = SCAN_Settings_Config.Instance.ResourceMapHeight;
					resourceMapWidth = resourceMapHeight * 2;
					resourceMapScale = resourceMapWidth / 360f;
					resourceCache = null;   // the new size is buildResourceCache's to allocate, if a layer asks
				}

				if (SCAN_Settings_Config.Instance.Interpolation != resourceInterpolation)
				{
					resourceInterpolation = SCAN_Settings_Config.Instance.Interpolation;
				}
			}

			// The grid itself is kept. Stock abundance is a static field: it does not change with scan
			// coverage (the shader masks the layer with the live coverage texture), with the cutoff, or with
			// the layer's colours - those are all shader uniforms. buildResourceCache re-samples only when
			// its config key says the grid is stale, and clears it itself when it does. Wiping it here made
			// every reset - a refresh, a cutoff nudge, a colour change - pay for a full re-sample.
		}

		/* MAP: export: PNG file */
		private SCANmapExporter exporter;

		internal void exportPNG()
		{
			if (exporter == null)
			{
				UnityEngine.GameObject obj = new GameObject();

				exporter = obj.gameObject.AddComponent<SCANmapExporter>();
			}

			if (exporter.Exporting)
			{
				return;
			}

			exporter.exportPNG(this, data);
		}

		#endregion

		#region Big Map Texture Generator

		// Pixels this map needs across 360 degrees of longitude at its current scale - what the Visual
		// source has to cover: the big map's width, or the zoom map's scale times 360.
		private int visualTargetWidth()
		{
			return Mathf.Max(1, Mathf.CeilToInt((float)(mapscale * 360.0)));
		}

		// True when the GPU compositor can render this map at all: the composite shader loaded, the map
		// has a body and data, and either Visual maps are switched on or the mode is one of the data
		// modes with a size. getPartialMap draws nothing when this is false.
		private bool willRenderGPU(mapType m)
		{
			if (SCAN_UI_Loader.VisualCompositeShader == null || body == null || data == null || SCANcontroller.controller == null)
			{
				return false;
			}
			switch (m)
			{
				// The setting disables Visual maps outright (the CPU path only honoured it by accident). A
				// body without a source texture still renders on the GPU: the shader draws unscanned (_HasSource).
				case mapType.Visual: return SCAN_Settings_Config.Instance.VisibleMapsActive;
				// The data modes need a size: geographic for the big map (setWidth), pixel space for a
				// window map (setSize). ensureModeCaches allocates the mode's own cache in resetMap, so an
				// array is not the test here - a lazily sized map would fail it and fall through to "no
				// renderer", a blank window. A body without PQS map still renders on the
				// GPU: the shader draws the CPU renderers' black-white static there (_NoData).
				case mapType.Altimetry:
				case mapType.Slope:
				case mapType.Biome: return mapwidth > 0 && mapheight > 0;
				default: return false;
			}
		}

		// The render target, at the map's size, filled with the map background when created - as the CPU
		// path filled a fresh Texture2D. Creation and resize only: a pass overwrites rows under the
		// scanline and leaves the rest standing (the shader discards ahead of the sweep), which is how
		// every map behaved on the CPU. First thing in every pump, so DisplayTexture already hands the
		// target out on the frame the window consumes it - the first composite may be frames away (a
		// cold build, the range pre-pass) and the window is only re-pointed when its updateMap flag says.
		private void ensureRenderTex()
		{
			if (visualRenderTex == null || visualRenderTex.width != mapwidth || visualRenderTex.height != mapheight)
			{
				if (visualRenderTex != null)
				{
					// Release() frees the GPU surface but not the RT object; Destroy the wrapper too
					// or the old RenderTexture leaks until finalization on every resize.
					visualRenderTex.Release();
					UnityEngine.Object.Destroy(visualRenderTex);
				}

				visualRenderTex = new RenderTexture(mapwidth, mapheight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
				visualRenderTex.wrapMode = TextureWrapMode.Clamp;

				RenderTexture prev = RenderTexture.active;
				RenderTexture.active = visualRenderTex;
				Color bg = SCAN_Settings_Config.Instance.MapBackgroundColor;
				bg.a *= SCAN_Settings_Config.Instance.BackgroundTransparency;
				GL.Clear(false, true, bg);
				RenderTexture.active = prev;
			}

			gpuRendered = true;
		}

		// One composite of this map into its render target: every uniform from the map's current state,
		// the mode's data textures and LUTs (setModeUniforms), and the reveal. Rows ahead of the line
		// keep the previous pass (shader discard), the frontier is the redline. The line is paced by
		// wall-clock time (timedSweepFraction) but never runs ahead of the rows built: Visual and a
		// recolour have their end state at once (resetMap left nothing to build), so they always get
		// the full timed sweep; a data pass shows the line at the real sampling pace when that is
		// slower. The fully revealed composite completes the pass.
		private void composite()
		{
			Shader shader = SCAN_UI_Loader.VisualCompositeShader;

			if (compositeMaterial == null || compositeMaterial.shader != shader)
			{
				compositeMaterial = new Material(shader);
			}

			Texture colorTex = null, normalTex = null, gasRamp = null;
			int normalYChannel = 0;
			// Only Visual draws from the body's own textures. Asked for in every mode, they cost a body with
			// Parallax's scaled shader a reload of its textures on every composite of the pass: Parallax
			// unloads an off-screen body's at once, ~200 ms a frame on Sol's Venus.
			bool mirage = bindMirage(visualTargetWidth(), false, out bool mirageShaded, out bool mirageLights, out bool mirageLoading);

			// Altimetry on a Mirage body draws its heights live from the body's height tiles (the shader's
			// mirageHeight) instead of the window's elevation texture: every composite - including a gesture's
			// refreshView - re-reads them at the new offsets, so the map tracks the pointer with no re-sample and
			// no settle. The bind shares the readback pass's atlas and window (same Layers, same level key),
			// displayOnly planning at the best level the slots hold; tiles still landing stand in at the whole-body
			// level and hold the pass open like Visual's do. The readback itself is untouched - it still fills the
			// height cache for the palette range, the legend, Slope and Biome's underlay. Every other mode leaves
			// leaves the shader's _UseMirage flag at 0 and reads _ElevationTex as before.
			bool heightLoading = false;
			bool heightMirage = mType == mapType.Altimetry && SCANmirage.IsMirageBody(body) && !profile.GeographicCache
				&& SCANmirageAtlas.BindHeights(compositeMaterial, body, mirageSampleLevel(), mirageWindowFor(), out heightLoading, true);

			// One flag for the shader's single Mirage source: Visual draws its colour from the atlases and
			// Altimetry its heights through mirageHeight, and the two modes are exclusive per composite, so
			// "bound a Mirage atlas" is all the shader needs to know (see _UseMirage).
			compositeMaterial.SetFloat("_UseMirage", mirage || heightMirage ? 1f : 0f);

			lastCompositeMirageLoading = mirageLoading || heightLoading;   // refreshView holds the pass open while tiles stream in for a moved view
			if (!mirage && mType == mapType.Visual)
			{
				SCANcontroller.controller.getVisualSource(body, visualTargetWidth(), out colorTex, out normalTex, out normalYChannel, out gasRamp);
			}

			updateCoverageFlags();

			compositeMaterial.SetTexture("_ScaledColor", colorTex);
			compositeMaterial.SetTexture("_ScaledNormal", normalTex);
			compositeMaterial.SetTexture("_GasRamp", gasRamp);
			compositeMaterial.SetTexture("_CoverageFlags", coverageFlags);

			compositeMaterial.SetFloat("_MapWidth", mapwidth);
			compositeMaterial.SetFloat("_MapHeight", mapheight);
			compositeMaterial.SetFloat("_MapScale", (float)mapscale);
			compositeMaterial.SetFloat("_LonOffset", (float)lon_offset);
			compositeMaterial.SetFloat("_LatOffset", (float)lat_offset);
			compositeMaterial.SetFloat("_Projection", (float)(int)projection);
			setOrthoBasis(compositeMaterial);   // the shader's high-precision pixel-space ortho unproject reads these
			compositeMaterial.SetFloat("_ColorMode", colorMap ? 1f : 0f);
			compositeMaterial.SetFloat("_HasNormal", normalTex != null || mirageShaded ? 1f : 0f);
			compositeMaterial.SetFloat("_NormalYChannel", normalYChannel);
			// A gas giant hands over a cloud pattern rather than a colour map; the shader colours it
			// through the body's own gradient (SCANcontroller.GetVisualMapTexturesForBody).
			compositeMaterial.SetFloat("_GasGiant", gasRamp != null ? 1f : 0f);
			compositeMaterial.SetFloat("_Terminator", terminator ? 1f : 0f);
			compositeMaterial.SetFloat("_SunLonCenter", (float)sunLonCenter);
			compositeMaterial.SetFloat("_SunLatCenter", (float)sunLatCenter);
			compositeMaterial.SetFloat("_Gamma", (float)gamma);

			// Data-texture addressing, one rule for the two data textures (elevation,
			// resource - the shader's dataUVAt), and the classic-renderer details the shader reproduces. A
			// source with GeographicCache (the big map, the planet overlay) caches them over the globe, so
			// the shader reads them through the unprojected lon/lat and a projection change or a
			// re-centring keeps them; every other source caches its own window in pixel space, filled per
			// rendered pixel, and the shader reads them by pixel uv.
			compositeMaterial.SetFloat("_PixelSpace", profile.GeographicCache ? 0f : 1f);
			compositeMaterial.SetFloat("_RowMin", startLine);
			compositeMaterial.SetFloat("_RowMax", stopLine);
			compositeMaterial.SetFloat("_Grid", profile.GridDots ? 1f : 0f);
			compositeMaterial.SetFloat("_HasSource", colorTex != null || mirage ? 1f : 0f);
			compositeMaterial.SetFloat("_NoData", gpuNoData() ? 1f : 0f);
			compositeMaterial.SetFloat("_NoiseSeed", noiseSeed);
			compositeMaterial.SetFloat("_SweepBand", 2f);
			compositeMaterial.SetFloat("_BaseNone", baseNone ? 1f : 0f);
			compositeMaterial.SetFloat("_PlanetUV", profile.PlanetUV ? 1f : 0f);
			compositeMaterial.SetFloat("_OutputAlpha", outputAlpha);
			compositeMaterial.SetFloat("_ResGreyBlend", resGreyBlend);

			Color unscanned;
			switch (profile.Unscanned)
			{
				case SCANmapProfile.UnscannedFill.Grey:
					unscanned = palette.Grey;
					unscanned.a = 1f;
					break;
				case SCANmapProfile.UnscannedFill.Clear:
					unscanned = palette.Clear;
					break;
				default:
					unscanned = SCAN_Settings_Config.Instance.UnscannedColor;
					unscanned.a *= SCAN_Settings_Config.Instance.UnscannedTransparency;
					break;
			}
			compositeMaterial.SetColor("_UnscannedColor", unscanned);
			compositeMaterial.SetColor("_ClearColor", palette.Clear);
			Color greyCol = palette.Grey; greyCol.a = 1f;
			compositeMaterial.SetColor("_GreyColor", greyCol);

			// Mode select + the non-Visual data textures / LUTs / overlay uniforms.
			compositeMaterial.SetFloat("_MapMode", (float)(int)mType);
			setModeUniforms();

			// Slope on a Mirage body read their data from pass 1's per-pixel output rendered for this
			// frame instead of the window's CPU caches, so a gesture re-colours at once (renderLiveHeights). The
			// binding replaces _ElevationTex after setModeUniforms has set it.
			bool liveData = renderLiveHeights(out bool liveLoading);
			lastCompositeMirageLoading |= liveLoading;   // tiles still landing: re-composite as they do for Altimetry
			if (liveData)
			{
				compositeMaterial.SetTexture("_ElevationTex", heightTex);
			}

			// Re-compositing each frame with a new reveal fraction animates the RawImage - already pointed
			// at visualRenderTex - in place. A source without a sweep (the planet overlay) composites once,
			// fully revealed, when its build is done.
			float reveal = 1f;
			if (profile.Sweep && mapheight > 0)
			{
				reveal = Mathf.Min(timedSweepFraction(), Mathf.Clamp01(mapstep / (float)mapheight));
				
				// A pre-pass preview frame shows the whole window at once: no row is staged yet, and a sweep that discarded
				// them all would leave the previous pass on screen through the rebuild - the freeze this exists to remove.
				if (heightPreviewComposite)
				{
					reveal = 1f;
				}
			}

			compositeMaterial.SetColor("_RedlineColor", palette.Red);
			compositeMaterial.SetFloat("_SweepY", reveal);

			Graphics.Blit(null, visualRenderTex, compositeMaterial, 0);   // pass 0 only: with no pass given Blit draws every pass, the height pass over the map
			drawLights(visualRenderTex, mirageLights);

			// That Blit was the fully revealed one (no redline). Mirage tiles still streaming in hold the pass
			// open, so the pump composites again as they land.
			// A preview frame must not complete the pass: the pump stays open for the pre-pass and the rows that follow.
			if (reveal >= 1f && !mirageLoading && !heightPreviewComposite)
			{
				passComplete = true;
			}
		}

		// A Visual map of a body Mirage has colour tiles for draws from them (SCANmirageAtlas): such bodies
		// ship no equirect colour map, and their ScaledSpace is Mirage's too. That takes in Jupiter and Saturn,
		// which have tiles but no Mirage terrain (IsMirageBody, heights): their scaled material's _MainTex is
		// not their colour. Binds them for a map needing targetWidth pixels across 360 degrees; false for any
		// other body or mode. loading: some tiles are still to land. shaded: its normals are bound too. lights:
		// its night lights. wait: block until they have (a one-off render).
		private bool bindMirage(int targetWidth, bool wait, out bool shaded, out bool lights, out bool loading)
		{
			shaded = lights = loading = false;
			bool bound = mType == mapType.Visual
				&& SCANmirageAtlas.BindVisual(compositeMaterial, body, targetWidth, mirageWindowFor(), wait, out shaded, out lights, out loading);
			return bound;   // composite() folds this into the shader's single _UseMirage flag
		}

		// The harness turns them off to hold a map with them against one without
		internal static bool LightsAllowed = true;

		// A Mirage body's night lights over its Visual map, just drawn into target by pass 0: the composite
		// shader's pass 2 adds them, with the terminator on, lit as the body's own material lights them (night
		// only for Earth, always for Io's lava). A shader bundle from before the pass has two.
		private void drawLights(RenderTexture target, bool lights)
		{
			if (!lights || !LightsAllowed || !terminator || mType != mapType.Visual || profile.PlanetUV || compositeMaterial.passCount < 3)
			{
				return;
			}

			compositeMaterial.SetVector("_SunDir", sunDir);
			Graphics.Blit(null, target, compositeMaterial, 2);
		}

		// The ground a window map shows, for the Mirage atlas to fetch the tiles under it at the map's scale:
		// every 8th pixel of every 8th row and the last row and column, closer than a tile at any level the
		// scale picks. Null for a map of the whole body. Rebuilt when the framing changes.
		private SCANmirageAtlas.Window mirageWindow;
		private readonly double[] mirageWindowFraming = new double[8];

		private SCANmirageAtlas.Window mirageWindowFor()
		{
			if (profile.GeographicCache || mapwidth <= 0 || mapheight <= 0)
			{
				return null;
			}

			double[] framing = { mapwidth, mapheight, mapscale, lon_offset, lat_offset, (int)projection, centeredLong, centeredLat };
			bool same = mirageWindow != null;
			for (int k = 0; k < framing.Length; k++)
			{
				same &= framing[k] == mirageWindowFraming[k];
				mirageWindowFraming[k] = framing[k];
			}

			if (!same)
			{
				List<Vector2d> points = new List<Vector2d>();
				for (int row = 0; row < mapheight + 7; row += 8)
				{
					for (int i = 0; i < mapwidth + 7; i += 8)
					{
						if (pixelLonLat(Math.Min(i, mapwidth - 1), Math.Min(row, mapheight - 1), out double lon, out double lat))
						{
							points.Add(new Vector2d(lon, lat));
						}
					}
				}

				// Re-pointed rather than replaced: the window's motion state carries across framings, so a pan's velocity -
				// and the look-ahead it drives - survives every step of the gesture.
				if (mirageWindow == null)
				{
					mirageWindow = new SCANmirageAtlas.Window(points, this);
				}
				else
				{
					mirageWindow.UpdatePoints(points);
				}
			}

			// Every bind asks for the motion state, changed framing or not: a view that has stopped moving reports zero
			// velocity here and the look-ahead falls back to the tiles under it.
			mirageWindow.UpdateMotion(centeredLong, centeredLat);

			return mirageWindow;
		}

		// A window map's pixel (column, row from the bottom) to the lon/lat it shows: where its data caches are
		// sampled (prepRow, preSampleRangeRow) and its Mirage window's tiles are fetched, so the one formula
		// serves all three. False off the map (outside a projection's disc).
		internal bool pixelLonLat(int i, int row, out double lon, out double lat)
		{
			double rawLon = (i * 1.0f / mapscale) - 180f + lon_offset;
			double rawLat = (row * 1.0f / mapscale) - 90f + lat_offset;
			lat = unprojectLatitude(rawLon, rawLat);
			lon = unprojectLongitude(rawLon, rawLat);
			return !(double.IsNaN(lat) || double.IsNaN(lon) || lat < -90 || lat > 90 || lon < -180 || lon > 180);
		}

		// The big map's graticule as a texture for the UI's grid layer, which sits above the map with
		// the layer's own colour and alpha exactly as before. Same pattern, same placement as the old
		// CPU GenerateGridMap: every 2 degrees along each 30-degree meridian and parallel, the lattice
		// point is projected with this map's own projection, truncated to a pixel, and that pixel is
		// white with a black pixel on each of its four sides - here as GL quads rasterised by the GPU
		// into a RenderTexture, then read back once into a Texture2D (reused when the size fits). The
		// caller re-renders on projection and size changes. Rectangular, Kavrayskiy and Polar only,
		// the projections the big map offers.
		internal Texture2D renderGrid(Texture2D reuse)
		{
			return renderGrid(reuse, mapwidth, mapheight);
		}

		// w x h is the texture size: the map's own size gives the classic texture; the map's on-screen
		// pixel size gives one texel per screen pixel, so the dots are not resampled by the UI's
		// scaling and come out uniform (the caller re-renders when the on-screen size changes).
		internal Texture2D renderGrid(Texture2D reuse, int w, int h)
		{
			if (w <= 0 || h <= 0)
			{
				return null;
			}

			Material mat = gridMaterial();

			if (mat == null)
			{
				return null;
			}

			double sx = w / 360.0;   // the big map covers the globe with no offset: pixels per projected degree
			double sy = h / 180.0;

			RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
			RenderTexture prev = RenderTexture.active;
			RenderTexture.active = rt;

			GL.Clear(false, true, palette.clear);
			GL.PushMatrix();
			GL.LoadPixelMatrix(0, w, 0, h);   // pixel (x, y), row 0 at the bottom like Texture2D.SetPixels
			mat.SetPass(0);
			GL.Begin(GL.QUADS);

			for (double lat = -90; lat < 90; lat += 2)
			{
				for (double lon = -180; lon < 180; lon += 2)
				{
					if (lat % 30 != 0 && lon % 30 != 0)
					{
						continue;
					}

					double px = sx * ((projectLongitude(lon, lat) + 180) % 360);
					double py = sy * ((projectLatitude(lon, lat) + 90) % 180);

					if (double.IsNaN(px) || double.IsNaN(py))
					{
						continue;
					}

					int x = (int)px;
					int y = (int)py;

					if (x < 0 || x >= w || y < 0 || y >= h)
					{
						continue;
					}

					gridPixel(x, y, palette.white);

					if (x < w - 1) { gridPixel(x + 1, y, palette.black); }
					if (x > 0) { gridPixel(x - 1, y, palette.black); }
					if (y < h - 1) { gridPixel(x, y + 1, palette.black); }
					if (y > 0) { gridPixel(x, y - 1, palette.black); }
				}
			}

			GL.End();
			GL.PopMatrix();

			Texture2D tex = reuse;

			if (tex == null || tex.width != w || tex.height != h)
			{
				if (tex != null)
				{
					UnityEngine.Object.Destroy(tex);
				}
				tex = new Texture2D(w, h, TextureFormat.ARGB32, false);
			}

			tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
			tex.Apply();
			RenderTexture.active = prev;
			RenderTexture.ReleaseTemporary(rt);

			return tex;
		}

		// Vertex-colour material for the grid quads. Unity's built-in Internal-Colored writes all four
		// channels; the KSP particle shader RPM uses for its trails masks alpha out, which left the
		// read-back grid texture fully transparent. Opaque overwrite, like the CPU's array writes.
		private static Material gridMat;

		private static Material gridMaterial()
		{
			if (gridMat != null)
			{
				return gridMat;
			}

			Shader s = Shader.Find("Hidden/Internal-Colored");

			if (s == null)
			{
				s = Shader.Find("UI/Default");
			}

			if (s == null)
			{
				return null;
			}

			gridMat = new Material(s);
			gridMat.hideFlags = HideFlags.HideAndDontSave;
			gridMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
			gridMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.Zero);
			gridMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
			gridMat.SetInt("_ZWrite", 0);
			gridMat.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
			return gridMat;
		}

		// One map pixel as a GL quad (pixel matrix: x, y in pixels).
		private static void gridPixel(int x, int y, Color c)
		{
			GL.Color(c);
			GL.Vertex3(x, y, 0f);
			GL.Vertex3(x + 1, y, 0f);
			GL.Vertex3(x + 1, y + 1, 0f);
			GL.Vertex3(x, y + 1, 0f);
		}

		// Wall-clock reveal fraction for a sweep whose end state is already rendered. The clock starts
		// at the pass's first composite, not at resetMap, so a map reset while hidden still plays its
		// sweep when shown. Real time: physics warp scales Time.deltaTime, and the UI runs while paused.
		private float timedSweepFraction()
		{
			float now = Time.realtimeSinceStartup;
			if (sweepStart < 0f)
			{
				sweepStart = now;
				sweepDuration = profile.TimedSweep ? configuredSweepDuration() : 0f;
			}

			if (sweepDuration <= 0f)
			{
				return 1f;   // Instant: no reveal, the pass shows whatever it has
			}
			return Mathf.Clamp01((now - sweepStart) / sweepDuration);
		}

		// The scanline setting is a speed multiplier on the one second sweep, 0 meaning Instant. Taken
		// once per pass rather than read per frame: moving the slider mid-sweep would otherwise rescale
		// the elapsed fraction and run the line back up over rows it had already revealed.
		private static float configuredSweepDuration()
		{
			float speed = SCAN_Settings_Config.Instance.ScanlineSpeed;
			return speed > 0f ? BaseSweepDuration / speed : 0f;
		}

		/// <summary>
		/// Render this Visual map again at up to <paramref name="width"/> pixels wide into a fresh
		/// RenderTexture (caller releases it), for PNG export. Only Visual is texture-backed, so only
		/// Visual gains anything from a larger render; the source mip is raised to match. Returns null
		/// when that does not apply or the request is not larger than the on-screen map.
		/// </summary>
		internal RenderTexture renderVisualExport(int width)
		{
			if (mType != mapType.Visual || !gpuRendered || compositeMaterial == null || body == null || SCANcontroller.controller == null)
			{
				return null;
			}

			int w = Mathf.Min(width, 16384);

			if (w <= mapwidth || mapwidth <= 0)
			{
				return null;
			}

			double k = (double)w / mapwidth;
			int h = Mathf.Max(1, Mathf.RoundToInt((float)(mapheight * k)));
			int sourceWidth = Mathf.CeilToInt((float)(mapscale * k * 360.0));

			Texture colorTex = null, normalTex = null, gasRamp = null;
			int normalYChannel = 0;
			bool mirageShaded = false, mirageLights = false;
			if (!bindMirage(sourceWidth, true, out mirageShaded, out mirageLights, out _)
				&& !SCANcontroller.controller.getVisualSource(body, sourceWidth, out colorTex, out normalTex, out normalYChannel, out gasRamp))
			{
				return null;
			}

			RenderTexture rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
			rt.wrapMode = TextureWrapMode.Clamp;
			rt.Create();

			// Same window, k times the pixels: scale the size and the pixels-per-degree together. Every
			// other uniform is still set from the last on-screen render; the next composite resets
			// all of them, so nothing here needs restoring.
			compositeMaterial.SetTexture("_ScaledColor", colorTex);
			compositeMaterial.SetTexture("_ScaledNormal", normalTex);
			compositeMaterial.SetTexture("_GasRamp", gasRamp);
			compositeMaterial.SetFloat("_HasNormal", normalTex != null || mirageShaded ? 1f : 0f);
			compositeMaterial.SetFloat("_NormalYChannel", normalYChannel);
			compositeMaterial.SetFloat("_GasGiant", gasRamp != null ? 1f : 0f);
			setFramingUniforms(w, h, mapscale * k);

			Graphics.Blit(null, rt, compositeMaterial, 0);
			drawLights(rt, mirageLights);

			SCANUtil.SCANlog("[{0}] Visual export rendered at {1}x{2} (on-screen {3}x{4})", body.bodyName, w, h, mapwidth, mapheight);
			return rt;
		}

		// Set Map Texture + Map Texture Size Properties
		private void applyMapToMaterial(Material mat, string parameter, Texture tex, int z)
		{
			mat.SetTexture(parameter, tex);
			int w = tex != null ? tex.width : 1, h = tex != null ? tex.height : 1;
			mat.SetVector(parameter + "Size", new Vector4(w, h, z, tex != null ? 1f : 0f));
		}

		// The body's memory-mapped Height map - SCANSAT_BODY_TEXTURES' heightMap, loaded at the mip that covers
		// this map (EnsureHeightLoaded only ever grows) - bound as _HeightMap with its size vector, w = 1 when one
		// is bound and every shader read gating on it. False clears the binding instead: Biome underfills from the
		// Height map alone only when its source's settings ask for an underlay (see setModeUniforms). The shader
		// decodes it through the palette's own terrain range (_TerrainMin / _TerrainRange): the Height DDS files
		// SCANsat's patches ship are normalised 0..1 over exactly that span (Parallax's min/maxTerrainAltitude for
		// the body), so the underfill shades with the right colours - it just misses PQS noise and any deformation
		// applied on top, which is what makes it good enough to settle a pan or zoom against while the accurate
		// elevation rows fill in.
		private void bindHeightMap(Material mat, bool underfill)
		{
			applyMapToMaterial(mat, "_HeightMap", underfill ? memoryMappedHeight() : null, 0);
		}

		// The Height map itself, or - when this body declares no usable height file (no handler, no cfg node, or
		// the slot rejected its mapping) - the CPU-sampled PQS elevation map that stands in for one (pqsSampledHeight).
		// Cheap once loaded: LoadMip early-outs while the level it holds still covers visualTargetWidth.
		private Texture memoryMappedHeight()
		{
			SCANtextures t = SCANcontroller.controller != null ? SCANcontroller.controller.GetTextures(body) : null;

			if (t == null)
			{
				return null;   // no map has claimed this body: nothing to underfill from, as ever
			}

			t.EnsureHeightLoaded(visualTargetWidth());

			if (t.HeightTexture != null)
			{
				return t.HeightTexture;
			}

			return pqsSampledHeight(t);
		}

		// No memory-mapped Height file for this body: the handler's CPU-sampled PQS elevation map (SCANtextures'
		// R16 build) is the same shape and encoding - normalised 0..1 over one terrain span, heightCoords layout -
		// so it drops into _HeightMap wherever a shipped Height DDS would. The samples cost real time on a globe,
		// so the request only queues the build (sized off visualTargetWidth's mip rule, capped by MaxTextureSize)
		// and SCANcontroller.pumpPqsElevation feeds it across frames under the shared build budget; until one has
		// finished this returns null and the map runs on its own sampled rows alone, exactly as a body with no
		// Height file did before. The span passed is setModeUniforms' own decode rule for this map, so texels land
		// in metres; a window whose range changes after a build finished queues a replacement at the new span.
		private Texture pqsSampledHeight(SCANtextures t)
		{
			if (!pqs || data == null)
			{
				return t.PqsElevationTexture;   // nothing to sample (gas giant, no data yet): serve whatever finished before, if anything
			}

			float min, range;

			if (useCustomRange) { min = customMin; range = customRange; }
			else { SCANterrainConfig tc = SCANUtil.getTerrainConfig(data); min = tc.MinTerrain; range = tc.MaxTerrain - tc.MinTerrain; }

			if (range <= 0f) { range = 1f; }

			t.RequestPqsElevation(visualTargetWidth(), min, range);
			return t.PqsElevationTexture;
		}

		private void applyBiomeToMaterial(Material mat)
		{
			// Get biomes from Kopernicus's biome map texture. GetTextures hands back null with VisibleMapsActive off
			// (and the controller is gone between scenes), and a body without a usable biome grid has no texture to
			// build: bind nothing rather than throw - the mode draws its no-data fill anyway, and the toggles below
			// do not depend on any of it.
			SCANtextures t = SCANcontroller.controller != null ? SCANcontroller.controller.GetTextures(body) : null;

			Texture biomeTex = null;
			int lutCount = 1;

			if (t != null && body.BiomeMap != null)
			{
				t.EnsureBiomeLoaded();
				buildBiomeLUT();
				biomeTex = t.BiomeTexture;
				lutCount = biomeTex != null ? biomeLUTCount : 1;
			}

			mat.SetTexture("_BiomeLUT", biomeLUT);
			applyMapToMaterial(mat, "_BiomeMap", biomeTex, lutCount);

			// Per-source toggles: the owning window's own settings block (see SCANmapProfile.BiomeToggles).
			profile.BiomeToggles(out bool border, out float biomeTransparency);
			mat.SetFloat("_BiomeTransparency", biomeTransparency);
			mat.SetFloat("_BiomeBorder", border ? 1f : 0f);
		}

		// Per-mode data textures + uniforms for composite. Visual's ScaledSpace textures are set by
		// the caller; here we upload the CPU-cache data for Altimetry/Slope/Biome + the resource overlay.
		private void setModeUniforms()
		{
			if (mType == mapType.Altimetry || mType == mapType.Slope)
			{
				compositeMaterial.SetTexture("_ElevationTex", elevationTex);   // uploaded incrementally per row in getPartialMap
				bindHeightMap(compositeMaterial, true);   // the memory-mapped Height map stands in wherever a cell is not sampled yet (shader elevAt)

				float tMin, tRange;
				if (useCustomRange) { tMin = customMin; tRange = customRange; }
				else { SCANterrainConfig tc = SCANUtil.getTerrainConfig(data); tMin = tc.MinTerrain; tRange = tc.MaxTerrain - tc.MinTerrain; }
				if (tRange <= 0f) { tRange = 1f; }
				compositeMaterial.SetFloat("_TerrainMin", tMin);
				compositeMaterial.SetFloat("_TerrainRange", tRange);

				if (mType == mapType.Altimetry)
				{
					buildPaletteLUT(tMin, tRange);
					compositeMaterial.SetTexture("_PaletteLUT", paletteLUT);
				}
				else
				{
					compositeMaterial.SetFloat("_SlopeCutoff", SCAN_Settings_Config.Instance.SlopeCutoff);
					compositeMaterial.SetColor("_SlopeLoColorOne", SCANcontroller.controller.lowSlopeColorOne32);
					compositeMaterial.SetColor("_SlopeHiColorOne", SCANcontroller.controller.highSlopeColorOne32);
					compositeMaterial.SetColor("_SlopeLoColorTwo", SCANcontroller.controller.lowSlopeColorTwo32);
					compositeMaterial.SetColor("_SlopeHiColorTwo", SCANcontroller.controller.highSlopeColorTwo32);
				}
			}
			else if (mType == mapType.Biome)
			{
				applyBiomeToMaterial(compositeMaterial);

				// Elevation underlay: biome blends its colour with grey elevation by BiomeTransparency.
				// With a memory-mapped Height map bound (bindHeightMap below, and only when the source's settings
				// ask for an underlay) the shader underfills from that alone - no PQS sampling and no altimetry-
				// coverage gate - so panning and zooming never wait on rows or scans; prepRow skips this mode's
				// elevation entirely to match. Without one it is as before: _ElevationTex where sampled, grey
				// elsewhere (_HasElevation 0 - no PQS, or a source that samples no elevation at all - what the CPU
				// renderer did). The range is the window-fitted one wherever the map fits its own (zoom map, RPM -
				// their Altimetry already uses it), the body's terrain config otherwise.
				compositeMaterial.SetTexture("_ElevationTex", elevationTex);
				bindHeightMap(compositeMaterial, profile.BiomeUnderlay);   // Biome underfills from the Height map alone when its settings ask for an underlay (shader biome branch)
				compositeMaterial.SetFloat("_HasElevation", (pqs && profile.BiomeUnderlay) ? 1f : 0f);
				float bMin, bRange;
				if (useCustomRange) { bMin = customMin; bRange = customRange; }
				else { SCANterrainConfig tc = SCANUtil.getTerrainConfig(data); bMin = tc.MinTerrain; bRange = tc.MaxTerrain - tc.MinTerrain; }
				if (bRange <= 0f) { bRange = 1f; }
				compositeMaterial.SetFloat("_TerrainMin", bMin);
				compositeMaterial.SetFloat("_TerrainRange", bRange);
			}

			bool resOn = resourceActive && SCANconfigLoader.GlobalResource && resource != null;
			compositeMaterial.SetFloat("_ResourceActive", resOn ? 1f : 0f);
			if (resOn)
			{
				// Both caches are keyed, so calling them every frame of the sweep is a key compare and a
				// return. The key itself is not free - under BiomeLock it walks the body's biomes - so it
				// is taken once a pass and handed to both.
				if (resourceConfigKey == 0)
				{
					resourceConfigKey = resourceConfigHash();
				}

				buildResourceCache(resourceConfigKey);
				uploadResourceTexture();
				compositeMaterial.SetTexture("_ResourceTex", resourceTex);
				float minR = useCustomRange ? customResourceMin : resource.CurrentBody.MinValue;
				float maxR = useCustomRange ? customResourceMax : resource.CurrentBody.MaxValue;
				compositeMaterial.SetColor("_ResMinColor", resource.MinColor32);
				compositeMaterial.SetColor("_ResMaxColor", resource.MaxColor32);
				compositeMaterial.SetFloat("_ResMinRange", minR);
				compositeMaterial.SetFloat("_ResMaxRange", maxR);
				compositeMaterial.SetFloat("_ResTransparency", resource.Transparency / 100f);
			}
		}

		/// <summary>
		/// One piece of cached GPU work and the config key it was built for. Valid(key) answers "is what
		/// I am holding still what you are asking for", Stamp(key) claims it once the work is done, and
		/// Invalidate() drops the claim without touching the work itself. Key 0 means "nothing valid
		/// here", so every key builder in this class ends with seal().
		///
		/// Not every cache here is one of these, and the two that are not are not oversights: the biome
		/// row flags are per row and the elevation grid uses a per-cell "unsampled" sentinel, because
		/// both are filled a row at a time and are useful half-built. These are all-or-nothing.
		/// </summary>
		private struct CacheKey
		{
			private int key;

			/// <summary>The key this was stamped with; 0 when nothing valid is held.</summary>
			internal int Key
			{
				get { return key; }
			}

			internal bool Valid(int wanted)
			{
				return key != 0 && key == wanted;
			}

			internal void Stamp(int wanted)
			{
				key = wanted;
			}

			internal void Invalidate()
			{
				key = 0;
			}
		}

		// Every config key below is folded the same way, so that none of them is quietly weaker than its
		// neighbours and a new one is written by copying an old one. seal keeps 0 for CacheKey's
		// "nothing valid here", so a key that happens to fold to zero is nudged off it.
		private static int mix(int h, int v)
		{
			return h * 31 + v;
		}

		private static int seal(int h)
		{
			return h == 0 ? 1 : h;
		}

		// Config key (body/mode/projection/size/offsets). If it matches the value cached when the data
		// finished sampling, the change was colourisation-only (palette/clamp/terminator) and we can
		// instant-recolour from the cached data textures instead of re-sweeping the whole map.
		private int gpuConfigHash()
		{
			int h = body != null ? body.flightGlobalsIndex : -1;
			h = mix(h, (int)mType);
			h = mix(h, (int)projection);
			h = mix(h, mapwidth);
			h = mix(h, mapheight);
			h = mix(h, mapscale.GetHashCode());   // a window map's zoom level
			h = mix(h, lon_offset.GetHashCode());
			h = mix(h, lat_offset.GetHashCode());
			h = mix(h, centeredLat.GetHashCode());
			h = mix(h, centeredLong.GetHashCode());
			// Coverage growth (live scanning) must defeat the instant-recolour shortcut: the cached data
			// textures hold no samples for newly covered pixels - they upload as 0 m, which the LoRes
			// grey ramp draws nearly black. A real pass samples just the new pixels. 64,800 shorts, per reset.
			h = mix(h, coverageChecksum());
			return seal(h);
		}

		/// <summary>
		/// Config key for resourceCache: everything generateResourceCache and the interpolation passes
		/// read. Deliberately NOT coverage - the shader masks the layer with the live coverage texture, so
		/// newly scanned ground reveals from the grid that is already there - and not the cutoff, the
		/// range or the layer's colours, which are shader uniforms the composite sets every frame.
		/// </summary>
		private int resourceConfigHash()
		{
			int h = body != null ? body.flightGlobalsIndex : -1;
			h = mix(h, resource != null && resource.Name != null ? resource.Name.GetHashCode() : 0);
			h = mix(h, SCAN_Settings_Config.Instance.BiomeLock ? 1 : 0);   // ResourceOverlay's CheckForLock
			h = mix(h, resourceMapWidth);
			h = mix(h, resourceMapHeight);
			h = mix(h, resourceInterpolation);
			// A window map's grid covers its own window, not the globe, unprojected per cell: it re-samples
			// when the window moves, zooms or changes projection. A geographic grid is the globe whatever
			// projection is shown.
			if (!profile.GeographicCache)
			{
				h = mix(h, (int)projection);
				h = mix(h, lon_offset.GetHashCode());
				h = mix(h, lat_offset.GetHashCode());
				h = mix(h, centeredLat.GetHashCode());
				h = mix(h, centeredLong.GetHashCode());
			}
			// The interpolated cells are noise: randomEdges picks the lerp per cell, the zoom map's hard
			// edges mirror where a globe wraps, and the sequence is seeded from the save's resource seed.
			h = mix(h, randomEdges ? 1 : 0);
			h = mix(h, (int)mSource);
			h = mix(h, ResourceScenario.Instance != null ? ResourceScenario.Instance.gameSettings.Seed : 0);

			// The one part of the field that play can change. With the lock on, stock hands back the biome's
			// average until a surface scan unlocks that biome, so landing a scanner has to re-sample - which
			// is what happened for free when every reset re-sampled. A few dozen lookups per reset.
			if (SCAN_Settings_Config.Instance.BiomeLock && ResourceMap.Instance != null
				&& body != null && body.BiomeMap != null && body.BiomeMap.Attributes != null)
			{
				CBAttributeMapSO.MapAttribute[] atts = body.BiomeMap.Attributes;

				for (int i = 0; i < atts.Length; i++)
				{
					if (atts[i] == null)
					{
						continue;
					}

					h = mix(h, ResourceMap.Instance.IsBiomeUnlocked(body.flightGlobalsIndex, atts[i].name) ? i + 1 : 0);
				}
			}

			return seal(h);
		}

		private int coverageChecksum()
		{
			if (data == null || data.Coverage == null)
			{
				return 0;
			}

			Int16[,] cov = data.Coverage;
			int sum = 0;

			for (int x = 0; x < 360; x++)
			{
				for (int y = 0; y < 180; y++)
				{
					sum = unchecked(sum + cov[x, y]);
				}
			}

			return sum;
		}

		// Ensure the mode's R-float data texture exists (cleared to 0). Rows are then staged by a
		// RowUploader as the prep fills the cache and uploaded once per frame (buildSlice).
		// A new Texture2D's contents are undefined, so the fresh texture is zeroed through its own raw
		// CPU buffer - GetRawTextureData<float> is a view over storage Unity has already allocated, not
		// a copy. The full-size Color[] mirror this replaced cost 16 bytes a pixel, 16 MB standing per
		// 1440x720 map, to clear each texture once.
		// point: no filtering - the biome index is a label, and a geographic cache is read at arbitrary
		// points under a non-rectangular projection, where a bilinear blend of two labels is a third biome.
		private void ensureDataTex(ref Texture2D tex, bool point = false)
		{
			if (tex != null && tex.width == mapwidth && tex.height == mapheight) { return; }
			if (tex != null) { UnityEngine.Object.Destroy(tex); }
			tex = new Texture2D(mapwidth, mapheight, TextureFormat.RFloat, false);
			tex.wrapMode = TextureWrapMode.Clamp;
			tex.filterMode = point ? FilterMode.Point : FilterMode.Bilinear;
			// TextureFormat.RFloat is one float per pixel, so this view is exactly mapwidth * mapheight
			// long. global:: because this namespace is SCANsat.SCAN_Map, where a bare "Unity" binds to
			// SCANsat.Unity rather than to UnityEngine's Unity.Collections.
			// Cleared a block at a time: a million single writes through the NativeArray indexer were most of a new
			// big map's first build frame (14-17 ms)
			global::Unity.Collections.NativeArray<float> raw = tex.GetRawTextureData<float>();
			for (int i = 0; i < raw.Length; i += zeroBlock.Length)
			{
				global::Unity.Collections.NativeArray<float>.Copy(zeroBlock, 0, raw, i, Math.Min(zeroBlock.Length, raw.Length - i));
			}
			tex.Apply(false);
		}

		private static readonly float[] zeroBlock = new float[4096];

		// A window map's caches were dropped under the current view (clearWindowCaches): _ElevationTex still holds the
		// previous window's samples, and read by pixel uv they are glued to the screen - the elevation layer does not move
		// with the pointer until rows re-stage. Zero it once - 0 is the cache's "unsampled" sentinel, a true 0 m being
		// stored as -0.001 - so elevAt stands in from _HeightMap at each pixel's geographic point instead: the window tracks
		// the gesture, and the settle pass sweeps accurate altitudes back over it row by row. Only called when a Height map
		// can underfill (consumeElevationStale): without one there is nothing to stand in with, and the old behaviour stands.
		// Geographic maps never get here - their caches survive a re-centre and their textures are whole-globe data that stays valid.
		private void clearElevationTexForView()
		{
			ensureDataTex(ref elevationTex);   // missing or resized: allocated already zeroed ("unsampled")

			global::Unity.Collections.NativeArray<float> raw = elevationTex.GetRawTextureData<float>();

			for (int i = 0; i < raw.Length; i += zeroBlock.Length)
			{
				global::Unity.Collections.NativeArray<float>.Copy(zeroBlock, 0, raw, i, Math.Min(zeroBlock.Length, raw.Length - i));
			}

			elevationTex.Apply(false);

			if (!diagStaleCleared)
			{
				diagStaleCleared = true;
				SCANUtil.SCANlog("[TEMP heightmap] [{0}] {1}: window caches dropped under the view - _ElevationTex zeroed, _HeightMap stands in until rows re-stage", body != null ? body.bodyName : "?", mType);
			}
		}

		// Consume the elevationTexStale flag clearWindowCaches raised: zero _ElevationTex once so elevAt stands in from
		// _HeightMap until rows re-stage. Called from getPartialMap BEFORE buildSlice stages (clearing after staging would
		// wipe the fresh rows of this frame) and from refreshView before its composite. Without a Height map to stand in with
		// there is nothing to show, so the flag waits - the old behaviour (stale samples until rows re-stage) stands.
		private void consumeElevationStale()
		{
			if (!elevationTexStale || mapwidth <= 0 || memoryMappedHeight() == null)   // unsized: nothing to clear, the flag waits for a real view
			{
				return;
			}

			elevationTexStale = false;
			clearElevationTexForView();
		}

		/// <summary>
		/// One data texture's rows on their way to the GPU. Texture2D.Apply re-uploads the whole texture - 4 MB
		/// for a 1440x720 RFloat map - and a build applied its data textures every frame: the big map's Biome
		/// frames (two textures) ran to 16-17 ms on a 4 ms budget, Altimetry's (one) to 10 ms. A frame's rows go
		/// into a strip of StripRows rows instead, which is applied - a few hundred KB - and copied into place on
		/// the GPU. Without CopyTexture the rows go straight into the texture and it is applied whole, as before.
		/// The texture's CPU-side copy goes stale; nothing applies it whole again but ensureDataTex's clear,
		/// which comes before any row is staged.
		/// </summary>
		private sealed class RowUploader
		{
			private const int StripRows = 32;
			private static readonly bool canCopy = (SystemInfo.copyTextureSupport & UnityEngine.Rendering.CopyTextureSupport.Basic) != 0;
			private Texture2D strip;
			private Texture2D target;
			private int first, count;
			private Color[] rowBuf;   // without CopyTexture: SetPixels straight into the texture

			// Row y=row of src (columns x) into the texture, uploaded at the next Flush
			internal void Stage(Texture2D tex, float[,] src, int row, int width)
			{
				if (!canCopy)
				{
					if (rowBuf == null || rowBuf.Length != width)
					{
						rowBuf = new Color[width];
					}

					for (int x = 0; x < width; x++)
					{
						rowBuf[x] = new Color(src[x, row], 0f, 0f, 0f);
					}

					tex.SetPixels(0, row, width, 1, rowBuf);
					target = tex;
					count = 1;
					return;
				}

				if (count > 0 && (target != tex || count == StripRows || row != first + count || strip.width != width))
				{
					Flush();
				}

				if (strip == null || strip.width != width)
				{
					Release();
					strip = new Texture2D(width, StripRows, TextureFormat.RFloat, false);
				}

				if (count == 0)
				{
					target = tex;
					first = row;
				}

				// RFloat: one float per texel, rows of width from the bottom, as SetPixels addresses them
				global::Unity.Collections.NativeArray<float> texels = strip.GetRawTextureData<float>();
				int o = count * width;
				for (int x = 0; x < width; x++)
				{
					texels[o + x] = src[x, row];
				}

				count++;
			}

			// The staged rows onto the GPU: once per build frame, and whenever the strip fills
			internal void Flush()
			{
				if (count == 0 || target == null)
				{
					count = 0;
					return;
				}

				if (canCopy)
				{
					strip.Apply(false);
					Graphics.CopyTexture(strip, 0, 0, 0, 0, strip.width, count, target, 0, 0, 0, first);
				}
				else
				{
					target.Apply(false);
				}

				count = 0;
			}

			internal void Release()
			{
				if (strip != null)
				{
					UnityEngine.Object.Destroy(strip);
					strip = null;
				}

				count = 0;
				target = null;
			}
		}

		// Build resourceCache (stock abundance). Nothing else builds it - a pass's first composite calls
		// this, whatever the mode - so this is where the cost lives. Sampling is the most expensive thing
		// left in a pass: the grid takes (2H/N)x(H/N) calls into stock GetAbundance, each carrying a
		// biome-map lookup, so at the settings' ceiling (map height 1024, interpolation 2) it is 524,288
		// of them - about a second, in one frame, with no way to spend it under the build budget. Hence
		// the config key: the grid outlives the reset that used to wipe it, and only a different body /
		// resource / window / grid actually re-samples. key is this pass's resourceConfigHash.
		private void buildResourceCache(int key)
		{
			bool sized = resourceCache != null && resourceCache.GetLength(0) == resourceMapWidth && resourceCache.GetLength(1) == resourceMapHeight;

			if (sized && resourceGridKey.Valid(key))
			{
				// The same field, already sampled. The auto-range fit is re-run because the windows' own UI
				// (setCustomRange) may have overwritten the range since; interpolation never rewrites the
				// sampled cells that fit reads, so a reused grid fits to exactly what a fresh one would.
				if (profile.AutoRange)
				{
					applyAutoResourceRange();
				}

				return;
			}

			// The one owner of this array's size: generateResourceCache writes into it and never
			// allocates, and nothing else in the class does now - a map with no resource layer keeps none.
			if (!sized)
			{
				resourceCache = new float[resourceMapWidth, resourceMapHeight];
			}
			else
			{
				// A grid whose width or height is not a whole number of steps has cells that neither the
				// sampling nor the interpolation passes write; they must not keep the old config's values.
				System.Array.Clear(resourceCache, 0, resourceCache.Length);
			}

			resourceGridKey.Invalidate();   // a throw mid-build must not leave a half-sampled grid stamped valid

			SCANuiUtil.generateResourceCache(ref resourceCache, resourceMapHeight, resourceMapWidth, resourceInterpolation, resourceMapScale, this, !profile.GeographicCache);
			if (profile.AutoRange)
			{
				applyAutoResourceRange();   // from the sampled cells, before interpolation fills the gaps
			}
			System.Random rr = new System.Random(ResourceScenario.Instance.gameSettings.Seed);
			for (int i = resourceInterpolation / 2; i >= 1; i /= 2)
			{
				SCANuiUtil.interpolate(resourceCache, resourceMapHeight, resourceMapWidth, i, i, i, rr, randomEdges, profile.ResourceHardEdges);
				SCANuiUtil.interpolate(resourceCache, resourceMapHeight, resourceMapWidth, 0, i, i, rr, randomEdges, profile.ResourceHardEdges);
				SCANuiUtil.interpolate(resourceCache, resourceMapHeight, resourceMapWidth, i, 0, i, rr, randomEdges, profile.ResourceHardEdges);
			}

			resourceGridKey.Stamp(key);
		}

		// Upload resourceCache (geographic resW x resH) as an R-float abundance texture (fraction 0..1).
		private void uploadResourceTexture()
		{
			if (resourceCache == null) { return; }
			if (resourceTex == null || resourceTex.width != resourceMapWidth || resourceTex.height != resourceMapHeight)
			{
				if (resourceTex != null) { UnityEngine.Object.Destroy(resourceTex); }
				resourceTex = new Texture2D(resourceMapWidth, resourceMapHeight, TextureFormat.RFloat, false);
				resourceTex.wrapMode = TextureWrapMode.Clamp;
				resourceTexKey.Invalidate();
			}
			else if (resourceTexKey.Valid(resourceGridKey.Key))
			{
				return;   // this texture already holds this grid
			}

			// Written through the raw texture data rather than SetPixels: RFloat is one float per pixel in
			// the same bottom-up row order, so the Color[] mirror SetPixels wants was 16 bytes a pixel of
			// pure garbage - 33 MB on the large object heap per upload at the 2048x1024 ceiling, thrown
			// away again on every reset. Same pattern as ensureDataTex. global:: because a bare "Unity"
			// binds to SCANsat.Unity in this namespace.
			global::Unity.Collections.NativeArray<float> raw = resourceTex.GetRawTextureData<float>();
			for (int y = 0; y < resourceMapHeight; y++)
			{
				int row = y * resourceMapWidth;
				for (int x = 0; x < resourceMapWidth; x++)
				{
					raw[row + x] = resourceCache[x, y] / 100f;
				}
			}
			resourceTex.Apply(false);
			// Keyed by the grid, not by the pass: a grid that failed to finish sampling holds key 0, and
			// stamping that here leaves the texture just as invalid as the grid behind it.
			resourceTexKey.Stamp(resourceGridKey.Key);
		}

		// Bake heightToColor across [min, min+range] into a 1-D LUT so the shader is a plain fetch and
		// the map matches the legend (which calls the same heightToColor) by construction.
		// 1-D LUT of the body's stock biome mapColors, indexed by the biome fraction. Cached per body.
		private void buildBiomeLUT()
		{
			if (body == null || body.BiomeMap == null)
			{
				return;   // nothing to bake: the caller binds a stale-or-null LUT and _BiomeMapSize.w = 1 with no texture
			}

			int n = body.BiomeMap.Attributes.Length;
			// The body index rather than the body itself: these maps are static and outlive a scene, so
			// holding the CelestialBody here kept the last browsed body's object alive for the session.
			int key = seal(mix(mix(0, body.flightGlobalsIndex), n));
			if (biomeLUT != null && biomeLUTKey.Valid(key)) { return; }
			if (biomeLUT != null) { UnityEngine.Object.Destroy(biomeLUT); }
			int w = Mathf.Max(n, 1);
			biomeLUT = new Texture2D(w, 1, TextureFormat.RGBA32, false);
			biomeLUT.filterMode = FilterMode.Point;
			biomeLUT.wrapMode = TextureWrapMode.Clamp;
			Color[] c = new Color[w];
			for (int i = 0; i < n; i++)
			{
				c[i] = SCANUtil.getBiomeDisplayColor(body, i);   // one colour source for map, legend and tooltips (grayscale-encoded biome maps get a generated palette)
			}
			biomeLUT.SetPixels(c);
			biomeLUT.Apply(false);
			biomeLUTCount = n;
			biomeLUTKey.Stamp(key);
		}

		private void buildPaletteLUT(float min, float range)
		{
			SCANterrainConfig tc = SCANUtil.getTerrainConfig(data);
			// Folded, not XOR-combined as this one used to be: XOR is order-free and the two flags below
			// sit in the same low bits, so they could cancel against the palette's hash and hand back a
			// LUT baked for the other colour mode.
			int key = mix(0, tc.ColorPal.Hash);
			key = mix(key, colorMap ? 1 : 0);
			key = mix(key, min.GetHashCode());
			key = mix(key, range.GetHashCode());
			key = seal(mix(key, useCustomRange ? 1 : 0));
			if (paletteLUT != null && paletteLUTKey.Valid(key))
			{
				return;
			}
				if (paletteLUT == null)
				{
					// One Nx2 texture for both ramps - the map pass's sampler slots are all taken (16 on D3D11 and Metal),
					// so _HeightMap could not get one of its own without giving a slot back: row 0 the colour ramp, row 1
					// the grey one. The shader picks a row per pixel with an explicit lod-0 sample at the row's centre
					// (v = 0.25 / 0.75), which keeps the horizontal interpolation tex2D gave it.
					paletteLUT = new Texture2D(1024, 2, TextureFormat.RGBA32, false);
					paletteLUT.wrapMode = TextureWrapMode.Clamp;
				}
			Color[] lut = new Color[1024];
			Color[] grey = new Color[1024];
			for (int x = 0; x < 1024; x++)
			{
				float val = min + (x / 1023f) * range;
				lut[x] = useCustomRange
					? (Color)palette.heightToColor(val, colorMap, tc, customMin, customMax, customRange, true)
					: (Color)palette.heightToColor(val, colorMap, tc);
				grey[x] = useCustomRange
					? (Color)palette.heightToColor(val, false, tc, customMin, customMax, customRange, true)
					: (Color)palette.heightToColor(val, false, tc);
			}
			// SetPixels addresses rows bottom-up: row 0 (v = 0.25, the colour ramp) first, then row 1 (v = 0.75).
			Color[] both = new Color[2048];
			Array.Copy(lut, 0, both, 0, 1024);
			Array.Copy(grey, 0, both, 1024, 1024);
			paletteLUT.SetPixels(both);
			paletteLUT.Apply(false);
			paletteLUTKey.Stamp(key);
		}

		private void updateCoverageFlags()
		{
			bool created = false;
			if (coverageFlags == null)
			{
				coverageFlags = new Texture2D(360, 180, TextureFormat.RGBA32, false);
				coverageFlags.filterMode = FilterMode.Point;
				coverageFlags.wrapMode = TextureWrapMode.Clamp;
				created = true;
			}

			// Coverage only changes between render passes (resetMap sets coverageFlagsDirty), never
			// within the per-row sweep - so rebuild + GPU-upload once per pass instead of on every
			// composite. The CPU buffer is a reused member, so the sweep allocates nothing.
			if (!created && !coverageFlagsDirty)
			{
				return;
			}

			if (coverageFlagsBuf == null)
			{
				coverageFlagsBuf = new Color32[360 * 180];
			}

			Int16[,] cov = data.Coverage;

			for (int x = 0; x < 360; x++)
			{
				for (int y = 0; y < 180; y++)
				{
					// Pack the raw 16-bit coverage: R = low byte, G = high byte. The shader decodes
					// cov = round(R*255) + 256*round(G*255) and tests any SCANtype bit (covHas). This
					// exposes every bit (Altimetry 0/1, VisualLoRes 2, Biome 3, VisualHiRes 6,
					// Resource 7/8) with one texture, vs the old 4-bit RGBA pack.
					int c = cov[x, y];
					coverageFlagsBuf[y * 360 + x] = new Color32((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), 0, 255);
				}
			}

			coverageFlags.SetPixels32(coverageFlagsBuf);
			coverageFlags.Apply(false);
			coverageFlagsDirty = false;
		}

		// Per-frame CPU budget for building a GPU data pass: the setting is the budget, in milliseconds.
		// It replaced the one-row-per-call cadence for the GPU data modes; the CPU renderer still goes by
		// rows per call. The slider offers 2/4/8/16; the clamp is for a hand-edited settings file.
		private static double gpuBuildBudgetMs()
		{
			return Mathf.Clamp(SCAN_Settings_Config.Instance.MapGenerationBudgetMs, 1, 50);
		}

		/// <summary>
		/// A body change on a geographic map (the big map): park the grid we are leaving and take back
		/// the one we are going to, if it is still parked and still the right size. Everything parked is
		/// at the current width, so the byte budget reduces to a count - and at a width where a single
		/// grid does not fit, that count is zero and this degrades to the old clear-and-resample.
		/// </summary>
		private void swapParkedHeightmap(int outgoing, int incoming)
		{
			if (big_heightmap != null && outgoing >= 0)
			{
				parkedHeightmaps[outgoing] = big_heightmap;
				parkedOrder.Remove(outgoing);
				parkedOrder.Add(outgoing);
			}

			big_heightmap = null;   // ensureModeCaches allocates on the reset that follows setBody

			// The size check is the guard, not the key: a grid parked before a resize is dead weight.
			if (parkedHeightmaps.TryGetValue(incoming, out float[,] grid)
				&& grid.GetLength(0) == mapwidth && grid.GetLength(1) == mapheight)
			{
				big_heightmap = grid;
				parkedHeightmaps.Remove(incoming);
				parkedOrder.Remove(incoming);
			}

			long gridBytes = (long)mapwidth * mapheight * sizeof(float);
			int maxParked = gridBytes > 0 ? (int)(ParkedHeightmapBudget / gridBytes) : 0;

			while (parkedOrder.Count > maxParked)
			{
				parkedHeightmaps.Remove(parkedOrder[0]);
				parkedOrder.RemoveAt(0);
			}
		}

		// A window map's elevation caches (no GeographicCache) are in pixel space, valid for
		// one window: body, size, projection, centre and zoom. Any of those changing drops them.
		private void clearWindowCaches()
		{
			if (big_heightmap != null)
			{
				Array.Clear(big_heightmap, 0, big_heightmap.Length);
			}
			dataTexKey.Invalidate();
			// The GPU texture holds the dropped window's samples; a composite before rows re-stage would read them as if they were accurate at these offsets (elevAt takes any non-zero for one). Flagged so setModeUniforms can zero it once and let _HeightMap stand in - see clearElevationTexForView.
			elevationTexStale = true;
		}

		// One row of the auto-range pre-pass: every 4th pixel of row rangeRow, sampled at its unprojected
		// coordinate into the cache (the build skips those pixels later), min/max accumulated. Same
		// stride and coordinates as the windows' old calcTerrainLimits, coverage ignored as there.
		// Returns false when the budget ran out part-way: the row goes on from rangeCol next frame.
		private bool preSampleRangeRow(long start, long budget)
		{
			if (rangeRow < 0)
			{
				rangeRow = 0;
				rangeCol = 0;
				rangeMin = float.MaxValue;
				rangeMax = float.MinValue;
				rangeSamples = 0;
			}

			int row = rangeRow;

			if (row < mapheight && row >= startLine && row <= stopLine && big_heightmap != null)
			{
				for (int done = 0; rangeCol < mapwidth; rangeCol += 4, done++)
				{
					if (done > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget)
					{
						return false;
					}

					int i = rangeCol;
					if (!pixelLonLat(i, row, out double lon, out double lat))
					{
						continue;
					}

					float v = big_heightmap[i, row];

					if (v == 0f)
					{
						terrainHeightToArray(lon, lat, i, row);
						v = big_heightmap[i, row];
					}

					if (v == -0.001f)
					{
						v = 0f;   // the cache's stand-in for a true 0 m
					}

					if (v < rangeMin) { rangeMin = v; }
					if (v > rangeMax) { rangeMax = v; }
					rangeSamples++;
				}
			}

			rangeRow += 4;
			rangeCol = 0;
			return true;
		}

		// calcTerrainLimits' guards, then the range the palette LUT and the legend use.
		private void applyAutoTerrainRange()
		{
			if (rangeSamples == 0)
			{
				return;
			}

			float min = rangeMin, max = rangeMax;

			if (min >= max)
			{
				min = max - 1f;
			}

			// Held: the range so far, widened to this window's
			if (holdAutoRange)
			{
				if (heldRangeValid)
				{
					min = Math.Min(min, heldMin);
					max = Math.Max(max, heldMax);
				}

				heldMin = min;
				heldMax = max;
				heldRangeValid = true;
			}

			useCustomRange = true;
			customMin = min;
			customMax = max;
			customRange = max - min;
		}

		// The resource range over the window from the cells generateResourceCache just sampled, with
		// calcTerrainLimits' guards (never outside the body's configured range, never empty).
		private void applyAutoResourceRange()
		{
			if (resource == null || resource.CurrentBody == null || resourceCache == null)
			{
				return;
			}

			int step = Math.Max(1, resourceInterpolation);
			float min = 100f, max = 0f;
			bool any = false;

			for (int j = 0; j < resourceMapHeight; j += step)
			{
				for (int i = 0; i < resourceMapWidth; i += step)
				{
					float v = resourceCache[i, j];
					if (v < min) { min = v; }
					if (v > max) { max = v; }
					any = true;
				}
			}

			if (!any)
			{
				min = 0f;
				max = 100f;
			}

			if (min < resource.CurrentBody.MinValue) { min = resource.CurrentBody.MinValue; }
			if (min >= max) { max = min + 1f; }
			if (min < 0f) { min = 0f; }
			if (max > resource.CurrentBody.MaxValue) { max = resource.CurrentBody.MaxValue; }
			if (min >= max) { min = max - 1f; }

			useCustomRange = true;
			customResourceMin = min;
			customResourceMax = max;
		}

		// The body's biome palette entries that are visible on this map, for its legend - memoised on everything
		// that changes what is in view (framing plus the coverage checksum), so repeated queries between passes cost
		// nothing. Null while no biome cell is scanned yet or the body has no readable biome grid: the callers keep
		// their previous list until there is something to say, as ever.
		private int biomesKey;
		private bool biomesCacheValid;
		private List<CBAttributeMapSO.MapAttribute> biomesCache;

		internal List<CBAttributeMapSO.MapAttribute> BiomesInView()
		{
			if (body == null || data == null)
			{
				return null;
			}

			int key = gpuConfigHash();   // body, mode, projection, size, scale, offsets and the coverage checksum
			key = unchecked(key * 397 + startLine);
			key = unchecked(key * 397 + stopLine);
			if (biomesCacheValid && biomesKey == key)
			{
				return biomesCache;
			}

			CBAttributeMapSO.MapAttribute[] atts = body.BiomeMap != null ? body.BiomeMap.Attributes : null;

			if (atts == null || atts.Length == 0)
			{
				return null;
			}

			bool[] seen = new bool[atts.Length];
			int found = 0;

			// Biome coverage per 1-degree cell, read once: a pixel can only carry biomes where the Biome scanner has
			// reported cells - the shader gates its biome branch on the same bits.
			Int16[,] cov = data.Coverage;
			bool[] covered = new bool[360 * 180];
			int coveredCells = 0;
			for (int i = 0; i < 360; ++i)
			{
				for (int j = 0; j < 180; ++j)
				{
					if ((cov[i, j] & (Int16)SCANtype.Biome) != 0)
					{
						covered[i * 180 + j] = true;
						coveredCells++;
					}
				}
			}

			biomesCacheValid = false;   // nothing to memoise until a scan says otherwise
			if (coveredCells == 0)
			{
				return null;   // no biome data at all yet: the legend keeps its previous list
			}

			bool everywhere = coveredCells >= covered.Length;

			// The indices come off the map's own CPU bytes with Kopernicus' blend rule - not off _BiomeMap itself,
			// which is Kopernicus' full-resolution data (16384x8192 for Earth) and walking it texel by texel from
			// the CPU both missed what this window shows and cost minutes per legend refresh. The scan below walks
			// the map's own pixels instead - what the player actually sees - under the same rules the composite
			// renders them: the geographic grid for a retained cache, pixelLonLat for a window, rows outside the RPM
			// reserve skipped as drawn-clear.
			byte[] grid;
			int gw, gh;

			if (!SCANtextures.TryGetBiomeGrid(body, out grid, out gw, out gh))
			{
				return null;   // no readable biome grid: nothing this scan could say that matches the drawn map
			}

			for (int row = Mathf.Max(0, startLine), rowEnd = Mathf.Min(mapheight - 1, stopLine); row <= rowEnd && found < atts.Length; ++row)
			{
				for (int col = 0; col < mapwidth && found < atts.Length; ++col)
				{
					double lon, lat;
					if (profile.GeographicCache)
					{
						lon = ((double)col / mapscale) - 180.0 + lon_offset;   // a geographic cache's grid, as prepRow samples it
						lat = ((double)row / mapscale) - 90.0 + lat_offset;
					}
					else if (!pixelLonLat(col, row, out lon, out lat))
					{
						continue;   // off the projection's disc: drawn clear, not visible
					}

					if (!everywhere)
					{
						int ilon = ((int)(lon + 360 + 180)) % 360;
						int ilat = ((int)(lat + 180 + 90)) % 180;
						if (ilon < 0 || ilat < 0 || !covered[ilon * 180 + ilat])
						{
							continue;
						}
					}

					int idx = biomeIndexAt(grid, gw, gh, lon, lat);
					if (idx < 0 || idx >= atts.Length || seen[idx])
					{
						continue;
					}

					seen[idx] = true;
					found++;
				}
			}

			CBAttributeMapSO.MapAttribute[] pal = SCANUtil.GetOrBuildPalette(body);
			List<CBAttributeMapSO.MapAttribute> list = new List<CBAttributeMapSO.MapAttribute>();
			for (int idx = 0; idx < atts.Length; idx++)
			{
				if (seen[idx])
				{
					list.Add(pal != null && idx < pal.Length && pal[idx] != null ? pal[idx] : atts[idx]);
				}
			}

			biomesKey = key;
			biomesCache = list;
			biomesCacheValid = true;
			return list;
		}

		// The raw biome index byte under a longitude/latitude, picked exactly as Kopernicus' GetPixelBiome - and the
		// composite shader's biomeAt - picks it: blend the four surrounding texels' indices bilinearly and take the
		// one nearest the blend, ties to the first in (b1, b2, b3, b4) order. Column 0 sits at 90 E with longitude
		// decreasing westward and row 0 is the south pole - biomeCoords' turn written out for a CPU scan. The caller
		// has validated the grid's shape (TryGetBiomeGrid).
		private static int biomeIndexAt(byte[] data, int w, int h, double lon, double lat)
		{
			double turn = (lon - 90.0) / 360.0;
			turn -= Math.Floor(turn);
			double x = 1.0 - turn;
			x = Math.Abs(x - Math.Floor(x));
			double y = lat / 180.0 + 0.5;
			if (y >= 1.0) { y = 0.99999994; }   // Utility.BitDecrement(1.0), as biomeCoords does for the pole
			else if (y < 0.0) { y = 0.0; }

			double cx = x * w;
			double cy = y * h;
			int minX = (int)Math.Floor(cx);
			int minY = (int)Math.Floor(cy);
			if (minX < 0 || minX >= w || minY < 0 || minY >= h)
			{
				return -1;   // a precision edge at the dateline wrap or a pole: nothing sane to read there
			}

			float midX = (float)(cx - minX);
			float midY = (float)(cy - minY);
			int maxX = (minX + 1 >= w) ? 0 : minX + 1;
			int maxY = Math.Min(minY + 1, h - 1);

			byte b1 = data[minY * w + minX];
			byte b2 = data[minY * w + maxX];
			byte b3 = data[maxY * w + minX];
			byte b4 = data[maxY * w + maxY];
			if (b1 == b2 && b1 == b3 && b1 == b4)
			{
				return b1;
			}

			double rowA = b1 + (b2 - b1) * midX;
			double rowB = b3 + (b4 - b3) * midX;
			double blend = rowA + (rowB - rowA) * midY;

			int best = b1;
			double bestd = (b1 - blend) * (b1 - blend);
			double d2 = (b2 - blend) * (b2 - blend);
			if (d2 < bestd) { best = b2; bestd = d2; }
			d2 = (b3 - blend) * (b3 - blend);
			if (d2 < bestd) { best = b3; bestd = d2; }
			d2 = (b4 - blend) * (b4 - blend);
			if (d2 < bestd) { best = b4; }
			return best;
		}

		// Composite this map once more at w x h into a fresh RenderTexture (the caller releases it). The
		// planet overlay renders its geographic data at the overlay's own size this way. Every other
		// uniform is the last composite's; the next composite resets them all.
		internal RenderTexture renderAt(int w, int h)
		{
			if (!gpuRendered || compositeMaterial == null || mapwidth <= 0)
			{
				return null;
			}

			RenderTexture rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
			rt.wrapMode = TextureWrapMode.Clamp;
			rt.Create();

			setFramingUniforms(w, h, mapscale * w / mapwidth);

			Graphics.Blit(null, rt, compositeMaterial, 0);
			return rt;
		}

		// Re-frame the last composite's uniforms for a one-off render at w x h: the same geographic
		// window, more pixels. Everything the shader expresses in map pixels has to move together -
		// the size, the pixels-per-degree, and the row window, which is what the on-screen composite
		// set from startLine/stopLine and would otherwise clip the render to the on-screen height.
		// A one-off render is never mid-sweep, so the reveal is complete.
		private void setFramingUniforms(int w, int h, double scale)
		{
			compositeMaterial.SetFloat("_MapWidth", w);
			compositeMaterial.SetFloat("_MapHeight", h);
			compositeMaterial.SetFloat("_MapScale", (float)scale);
			compositeMaterial.SetFloat("_RowMin", 0f);
			compositeMaterial.SetFloat("_RowMax", h - 1);
			compositeMaterial.SetFloat("_SweepY", 1f);
		}

		// Bodies the CPU renderers drew as black-white static: no PQS for Altimetry/Slope, no biome
		// map for Biome. The shader does the same (_NoData); there is nothing to build for them.
		private bool gpuNoData()
		{
			if (mType == mapType.Biome)
			{
				// Ask whether the body can have a _BiomeMap at all, not whether one has been built yet: reading
				// the handler's BiomeTexture answered "no data" for a fresh pass whose texture simply had not
				// been built yet (the first composite builds it), which skipped the pass's build setup entirely -
				// mapstep already == mapheight - and drew static noise over an unbuilt cache. It also went through
				// GetTextures, which hands back null with VisibleMapsActive off and threw on that.
				return !SCANtextures.HasBiomeMapSource(body);
			}

			return (mType == mapType.Altimetry || mType == mapType.Slope) && !pqs;
		}

		// One CPU budget per frame shared by every map that is building (the big map, the zoom map and
		// the small map can all be open at once): each takes what is left, and always at least one
		// step, so all of them progress and together they cost what the setting says.
		private static int budgetFrame = -1;
		private static long budgetUsedTicks;

		// The same budget for builders outside this class (SCANcontroller.pumpHeightMap): claim what is
		// left of this frame's allowance, run at least one step however long that takes, then report
		// what was spent so the next builder this frame sees it.
		internal static long claimBuildBudget()
		{
			if (budgetFrame != Time.frameCount)
			{
				budgetFrame = Time.frameCount;
				budgetUsedTicks = 0;
			}

			return (long)(gpuBuildBudgetMs() * System.Diagnostics.Stopwatch.Frequency / 1000.0) - budgetUsedTicks;
		}

		internal static void reportBuildBudgetUsed(long ticks)
		{
			budgetUsedTicks += ticks;
		}

		// The CPU sampling for one map row: elevation into big_heightmap where the cache has none.
		// buildSlice stages the results into the data
		// textures; the shader does all the colourising, and reads its own neighbouring texels for the
		// slope and the biome borders, so no row needs another row sampled first. Returns false when the
		// budget ran out part-way: the row goes on from rowCol next frame.
		private bool prepRow(int row, long start, long budget)
		{
			// RPM reserved rows: the shader draws them clear, so nothing is sampled for them.
			if (row < startLine || row > stopLine)
			{
				return true;
			}

			// The planet overlay's elevation comes only from the body's prebuilt height grid (the terrain
			// overlay never samples PQS on its own account). Every data mode but Visual samples into
			// big_heightmap - Altimetry and Slope colour straight from it, so confining CPU sampling to Biome's
			// underlay left those maps with an all-zero cache and nothing but the approximate _HeightMap
			// underfill beneath them. Biome alone skips sampling when a memory-mapped Height map already
			// underfills it (the shader's biome branch reads _HeightMap, never the elevation cache), so no pass
			// for that case stalls on rows that have not been sampled yet.
			bool wantElev = mType != mapType.Visual && (mType != mapType.Biome || profile.BiomeUnderlay)
				&& (!profile.PlanetUV || heightGridPass) && pqs && big_heightmap != null
				&& !(mType == mapType.Biome && memoryMappedHeight() != null);

			if (!wantElev)
			{
				return true;
			}

			double rawLat = (row * 1.0f / mapscale) - 90f + lat_offset;

			for (int done = 0; rowCol < mapwidth; rowCol++, done++)
			{
				if (done > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget)
				{
					return false;
				}

				int i = rowCol;
				// Column i's longitude on the map's raw grid. (A planet overlay's pixels run the planet's
				// way, but its caches are geographic: the shader maps each pixel back to the true longitude
				// and reads them there, so nothing here needs the planet's layout.)
				double rawLon = (i * 1.0f / mapscale) - 180f + lon_offset;

				if (wantElev && big_heightmap[i, row] == 0f)
				{
					// The big map's cache is geographic: its raw grid is the globe, so the raw coords are the
					// sample coords and the shader reads it through the unprojected lon/lat. A window map's
					// cache is pixel space: sample at this pixel's unprojected coordinate, which is where the
					// shader (pixel uv) expects it.
					double sampleLon = rawLon, sampleLat = rawLat;
					bool onMap = true;

					if (!profile.GeographicCache)
					{
						onMap = pixelLonLat(i, row, out sampleLon, out sampleLat);
					}

					if (onMap)
					{
						// The prebuilt grid has every cell, so fill them all: the shader stencils by coverage
						// anyway, and a map that is upsampled from this texture (the terrain overlay, 4 output
						// pixels per texel) would otherwise blend real heights with the zeros of uncovered
						// neighbours into dark fringes along every coverage edge. PQS is sampled for covered
						// pixels only, as ever.
						if (heightGridPass)
						{
							gridHeightToArray(i, row);   // one pixel per degree: the body's prebuilt height map, no PQS
						}
						else if (SCANUtil.isCovered(sampleLon, sampleLat, data, SCANtype.Altimetry))
						{
							terrainHeightToArray(sampleLon, sampleLat, i, row);
						}
					}
				}
			}

			rowCol = 0;
			return true;
		}

		// Whether a data pass about to build takes its heights from the GPU: a Mirage body, a mode that samples
		// elevation the way prepRow does (not the prebuilt 1-degree grid), and a shader with the height pass
		private bool wantsGpuHeights()
		{
			bool wantElev = mType == mapType.Altimetry || mType == mapType.Slope || (mType == mapType.Biome && profile.BiomeUnderlay);
			if (!GpuHeightsAllowed || !wantElev || !pqs || big_heightmap == null || heightGridPass || profile.PlanetUV
				|| !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat))
			{
				return false;
			}

			Shader shader = SCAN_UI_Loader.VisualCompositeShader;
			if (shader == null)
			{
				return false;
			}

			if (heightMaterial == null || heightMaterial.shader != shader)
			{
				if (heightMaterial != null) { UnityEngine.Object.Destroy(heightMaterial); }
				heightMaterial = new Material(shader);
			}

			return heightMaterial.passCount > 1;   // a shader bundle from before the height pass has one
		}

		// Slope and Biome on a Mirage body draw their data from pass 1's per-pixel output rendered for this
		// frame - heights in .r, the biome index fraction in .b - bound as _ElevationTex by composite() instead of
		// the window's CPU-composited textures: every composite re-reads them at the new offsets and scale, so a
		// gesture tracks the pointer with no re-sample and no settle, exactly as Altimetry's live heights do. The
		// bind shares the readback pass's atlas and window (same Layers, same level key), displayOnly planning at
		// the best level the slots hold; tiles still landing stand in at the whole-body level and report loading,
		// so refreshView holds the pass open until they have. False - and the CPU textures stand for this frame -
		// when there are no height tiles to read, GPU heights are off, Biome has no biome map to look up (pass 1
		// would write index 0 into every pixel's .b), or a readback is in flight: re-blitting into heightTex while
		// AsyncGPUReadback owns it would corrupt the cache fill.
		private bool renderLiveHeights(out bool loading)
		{
			loading = false;

			if (!GpuHeightsAllowed || profile.GeographicCache
				|| (mType != mapType.Slope && mType != mapType.Biome)
				// Biome with a memory-mapped Height map underfills from it alone - the live GPU heights would be
				// work no pixel reads (prepRow samples no elevation for this mode either).
				|| (mType == mapType.Biome && profile.BiomeUnderlay && memoryMappedHeight() != null))
			{
				return false;
			}

			Shader shader = SCAN_UI_Loader.VisualCompositeShader;

			if (shader == null || !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat))
			{
				return false;
			}

			if (heightMaterial == null || heightMaterial.shader != shader)
			{
				if (heightMaterial != null) { UnityEngine.Object.Destroy(heightMaterial); }
				heightMaterial = new Material(shader);
			}

			// A shader bundle from before the height pass has one; a readback in flight owns heightTex.
			if (heightMaterial.passCount < 2 || gpuHeights == GpuHeights.Binding || gpuHeights == GpuHeights.Reading)
			{
				return false;
			}

			if (!SCANmirageAtlas.BindHeights(heightMaterial, body, mirageSampleLevel(), mirageWindowFor(), out loading, true))
			{
				loading = false;
				return false;
			}

			if (heightTex == null || heightTex.width != mapwidth || heightTex.height != mapheight)
			{
				if (heightTex != null) { heightTex.Release(); UnityEngine.Object.Destroy(heightTex); }
				heightTex = new RenderTexture(mapwidth, mapheight, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
				{
					filterMode = FilterMode.Point,
					wrapMode = TextureWrapMode.Clamp,
				};
				heightTex.Create();
			}

			if (mType == mapType.Biome)
			{
				applyBiomeToMaterial(heightMaterial);
			}

			updateCoverageFlags();
			heightMaterial.SetTexture("_CoverageFlags", coverageFlags);
			heightMaterial.SetFloat("_MapWidth", mapwidth);
			heightMaterial.SetFloat("_MapHeight", mapheight);
			heightMaterial.SetFloat("_MapScale", (float)mapscale);
			heightMaterial.SetFloat("_LonOffset", (float)lon_offset);
			heightMaterial.SetFloat("_LatOffset", (float)lat_offset);
			heightMaterial.SetFloat("_Projection", (float)(int)projection);
			heightMaterial.SetFloat("_PixelSpace", profile.GeographicCache ? 0f : 1f);
			// The tables and the ortho basis follow the view: every pan step rebuilds them, as the readback's own
			// bind does once per pass.
			setHeightCoordinates();
			setOrthoBasis(heightMaterial);
			Graphics.Blit(null, heightTex, heightMaterial, 1);

			return true;
		}
		// One frame of the GPU height pass. True once the heights are in big_heightmap, or once it has handed
		// them back to the CPU (Off): no height tiles the GPU can read, or not at the level the CPU would sample.
		private bool pumpGpuHeights(long start, long budget)
		{
			if (gpuHeights == GpuHeights.Binding)
			{
				// At the level the CPU would sample, or not at all: nothing is read for a level the GPU cannot match
				if (!SCANmirageAtlas.BindHeights(heightMaterial, body, mirageSampleLevel(), mirageWindowFor(), out bool loading))
				{
					gpuHeights = GpuHeights.Off;
					return true;
				}

				if (loading)
				{
					return false;   // tiles still landing
				}

				if (heightTex == null || heightTex.width != mapwidth || heightTex.height != mapheight)
				{
					if (heightTex != null) { heightTex.Release(); UnityEngine.Object.Destroy(heightTex); }
					heightTex = new RenderTexture(mapwidth, mapheight, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
					{
						filterMode = FilterMode.Point,
						wrapMode = TextureWrapMode.Clamp,
					};
					heightTex.Create();
				}

				if (mType == mapType.Biome)
				{
					applyBiomeToMaterial(heightMaterial);
				}

				updateCoverageFlags();
				heightMaterial.SetTexture("_CoverageFlags", coverageFlags);
				heightMaterial.SetFloat("_MapWidth", mapwidth);
				heightMaterial.SetFloat("_MapHeight", mapheight);
				heightMaterial.SetFloat("_MapScale", (float)mapscale);
				heightMaterial.SetFloat("_LonOffset", (float)lon_offset);
				heightMaterial.SetFloat("_LatOffset", (float)lat_offset);
				heightMaterial.SetFloat("_Projection", (float)(int)projection);
				heightMaterial.SetFloat("_PixelSpace", profile.GeographicCache ? 0f : 1f);
				setHeightCoordinates();
				setOrthoBasis(heightMaterial);
				Graphics.Blit(null, heightTex, heightMaterial, 1);

				if (!SystemInfo.supportsAsyncGPUReadback)
				{
					// Read it back at once instead: a stall of a few milliseconds, once a pass
					Texture2D read = new Texture2D(mapwidth, mapheight, TextureFormat.RGBAFloat, false, true);
					RenderTexture prev = RenderTexture.active;
					RenderTexture.active = heightTex;
					read.ReadPixels(new Rect(0, 0, mapwidth, mapheight), 0, 0, false);
					RenderTexture.active = prev;
					beginHeightFill(read.GetRawTextureData<float>());
					UnityEngine.Object.Destroy(read);
					return fillHeightRows(start, budget);
				}

				heightRead = UnityEngine.Rendering.AsyncGPUReadback.Request(heightTex);
				gpuHeights = GpuHeights.Reading;
				return false;
			}

			if (gpuHeights == GpuHeights.Reading)
			{
				if (!heightRead.done)
				{
					return false;
				}

				if (heightRead.hasError)
				{
					gpuHeights = GpuHeights.Off;
					return true;
				}

				beginHeightFill(heightRead.GetData<float>());
			}

			if (gpuHeights == GpuHeights.Filling)
			{
				return fillHeightRows(start, budget);
			}

			return true;
		}

		// Where the height pass's pixels are, worked out here in double as prepRow does: the GPU's own sin, cos
		// and inverse trig put a steep slope's heights tenths of a texel out. Each column's raw longitude and
		// each row's raw latitude, with their cos and sin (and for a column which of |cos| and |sin| is larger,
		// for the cube-face tie the float direction loses), and an orthographic window's centre and the east
		// and north there, which turn its plane points into directions with no trig at all.
		private void setHeightCoordinates()
		{
			// A table's first row the coordinate itself, its second the biome map's
			Color[] columns = new Color[mapwidth];
			for (int i = 0; i < mapwidth; i++)
			{
				double raw = (i * 1.0f / mapscale) - 180f + lon_offset;
				double r = Mathf.Deg2Rad * raw;
				double c = Math.Cos(r), s = Math.Sin(r);
				columns[i] = new Color((float)c, (float)s, (float)raw, Math.Abs(c) >= Math.Abs(s) ? 1f : 0f);
			}

			Color[] rows = new Color[mapheight];
			for (int j = 0; j < mapheight; j++)
			{
				double raw = (j * 1.0f / mapscale) - 90f + lat_offset;
				double r = Mathf.Deg2Rad * raw;
				rows[j] = new Color((float)Math.Cos(r), (float)Math.Sin(r), (float)raw, 0f);
			}

			heightMaterial.SetTexture("_HeightColumns", coordinateTable(ref heightColumns, columns));
			heightMaterial.SetTexture("_HeightRows", coordinateTable(ref heightRows, rows));
		}

		// An orthographic window's centre and the east and north there, which turn its plane points into
		// directions with no trig at all - SCANVisualComposite's unproject (pass 0) takes this path for a
		// pixel-space ortho window instead of normalizeRaw + the general formula, so the rendered biome,
		// the height pass's cached one and the night lights agree near the projection centre where deep
		// zoom magnifies every border. Set on both materials from the same centredLong/centeredLat; a
		// re-framed one-off render (renderAt / the Visual export) keeps the last composite's, which is
		// the same window at more pixels.
		private void setOrthoBasis(Material mat)
		{
			double lon0 = Mathf.Deg2Rad * centeredLong, lat0 = Mathf.Deg2Rad * centeredLat;
			mat.SetFloat("_CenteredLon", (float)centeredLong);
			mat.SetVector("_OrthoCentre", new Vector4((float)(Math.Cos(lat0) * Math.Cos(lon0)), (float)Math.Sin(lat0), (float)(Math.Cos(lat0) * Math.Sin(lon0)), 0f));
			mat.SetVector("_OrthoEast", new Vector4((float)-Math.Sin(lon0), 0f, (float)Math.Cos(lon0), 0f));
			mat.SetVector("_OrthoNorth", new Vector4((float)(-Math.Sin(lat0) * Math.Cos(lon0)), (float)Math.Cos(lat0), (float)(-Math.Sin(lat0) * Math.Sin(lon0)), 0f));
			mat.SetVector("_OrthoMeridian", new Vector4((float)Math.Cos(lon0), 0f, (float)Math.Sin(lon0), 0f));
		}

		// A table texture: its texels in rows of the map's width (or height)
		private static Texture2D coordinateTable(ref Texture2D table, Color[] texels)
		{
			// One texel per map column (or row), and as wide as the array: at Length/2 the single logical row split
			// across both rows of a half-width texture - SetPixels fills row-major, so the shader's coordinate read
			// (v = 0.25) saw one contiguous half of the longitudes stretched over the whole map, every height sample
			// came out at a compressed and shifted longitude (the window projection doubled in size and off-origin),
			// and its v = 0.75 "biome table" read got coordinate data instead. That second row has had no consumer
			// since the biome-index cache went away - pass 1's .b output is read by nothing now - but it is still
			// sampled, so it stays defined zeros rather than a fresh texture's undefined contents.
			int width = texels.Length;
			if (table == null || table.width != width)
			{
				if (table != null) { UnityEngine.Object.Destroy(table); }
				table = new Texture2D(width, 2, TextureFormat.RGBAFloat, false, true)
				{
					filterMode = FilterMode.Point,
					wrapMode = TextureWrapMode.Clamp,
				};
			}

			Color[] bothRows = new Color[width * 2];   // row 0: the coordinates; row 1: zeros (see above)
			texels.CopyTo(bothRows, 0);
			table.SetPixels(bothRows);
			table.Apply(false);
			return table;
		}

		// The height pass's texels (height, scanned, biome) into big_heightmap as the CPU would have left it:
		// where Altimetry is scanned (prepRow), and at the auto-range pre-pass's every 4th pixel of every 4th row,
		// scanned or not (preSampleRangeRow) - whose range is fitted here too, from those pixels, as there. Off
		// the map stays 0. The biomes into biome_indexmap, every pixel of every row, as prepRow does them.
		// Copied out of the readback first, then filled a few rows a frame (fillHeightRows).
		private void beginHeightFill(global::Unity.Collections.NativeArray<float> texels)
		{
			if (heightTexels == null || heightTexels.Length != texels.Length)
			{
				heightTexels = new float[texels.Length];
			}

			texels.CopyTo(heightTexels);
			heightFillRow = Math.Max(0, startLine);
			heightFillRange = profile.AutoRange && (mType == mapType.Altimetry || mType == mapType.Biome) && rangeRow < mapheight;
			if (heightFillRange)
			{
				rangeMin = float.MaxValue;
				rangeMax = float.MinValue;
				rangeSamples = 0;
			}

			gpuHeights = GpuHeights.Filling;
		}

		// Rows of the read-back texels into the caches, at least one, then while the budget lasts. True once
		// every row is in (Done).
		private bool fillHeightRows(long start, long budget)
		{
			if (heightTexels == null || heightTexels.Length < 4 * mapwidth * mapheight)
			{
				gpuHeights = GpuHeights.Off;   // the map changed size under the readback: the CPU samples instead
				return true;
			}

			float[] texels = heightTexels;
			int lastRow = Math.Min(stopLine, mapheight - 1);
			for (int filled = 0; heightFillRow <= lastRow; heightFillRow++, filled++)
			{
				if (filled > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget)
				{
					return false;
				}

				int row = heightFillRow;
				for (int i = 0; i < mapwidth; i++)
				{
					int k = 4 * (row * mapwidth + i);
					float h = texels[k], scanned = texels[k + 1];

					bool rangeCell = heightFillRange && scanned > -0.5f && (row & 3) == 0 && (i & 3) == 0;
					if (scanned > 0.5f || rangeCell)
					{
						big_heightmap[i, row] = h;
						passHeightSamples++;
					}

					if (rangeCell)
					{
						float v = h == -0.001f ? 0f : h;
						if (v < rangeMin) { rangeMin = v; }
						if (v > rangeMax) { rangeMax = v; }
						rangeSamples++;
					}
				}
			}

			if (heightFillRange)
			{
				rangeRow = mapheight;
				applyAutoTerrainRange();
			}

			gpuHeights = GpuHeights.Done;
			return true;
		}

		// One frame's slice of a data pass (Altimetry / Slope / Biome): rows sampled under the per-frame
		// CPU budget shared by every building map, staged into the data textures, each texture uploaded
		// once. Only called with rows left to build. Returns false while the auto-range pre-pass is
		// still running, when there is nothing to show yet. The resource cache is not built here: the
		// first composite builds it lazily (setModeUniforms -> buildResourceCache), as for Visual.
		private bool buildSlice()
		{
			long start = System.Diagnostics.Stopwatch.GetTimestamp();
			long budget = Math.Max(claimBuildBudget(), (long)(MinSliceMs * System.Diagnostics.Stopwatch.Frequency / 1000.0));

			if (passBuildStart < 0f)
			{
				passBuildStart = Time.realtimeSinceStartup;
			}
			passBuildFrames++;
			rangePrePassPending = false;   // only the auto-range hold below raises it (getPartialMap previews over that, not over a gpuHeights pump wait)

			// A Mirage body's heights come off the GPU and into the caches over a few frames; nothing to show until they are in
			if (gpuHeights != GpuHeights.Off && gpuHeights != GpuHeights.Done && !pumpGpuHeights(start, budget))
			{
				reportBuildBudgetUsed(System.Diagnostics.Stopwatch.GetTimestamp() - start);
				return false;
			}

			// Auto range (zoom map, RPM): before any row is built or revealed, sample every 4th pixel of
			// the window into the cache and fit the palette range to what is there - what the windows'
			// calcTerrainLimits did synchronously before each reset, now under the budget. Rows start only
			// once the range is final, so the first revealed row already has the right colours.
			if (profile.AutoRange && pqs && rangeRow < mapheight && (mType == mapType.Altimetry || mType == mapType.Biome)
			&& !(mType == mapType.Biome && memoryMappedHeight() != null))   // Biome's Height-map underfill decodes through the terrain config's range: no PQS pre-pass to wait on before the first row shows
			{
				while (rangeRow < mapheight)
				{
					if (!preSampleRangeRow(start, budget))
					{
						break;   // part-way through a row: the rest next frame
					}

					if (rangeRow >= mapheight)
					{
						applyAutoTerrainRange();
						break;
					}

					if (System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget)
					{
						break;
					}
				}

				if (rangeRow < mapheight)
				{
					reportBuildBudgetUsed(System.Diagnostics.Stopwatch.GetTimestamp() - start);
					rangePrePassPending = true;   // getPartialMap composites a full-frame _HeightMap preview over this instead of holding the last pass on screen
					return false;
				}
			}

			// At least MinSliceMs of pixels per frame, then as many as fit the budget; a row the budget cuts
			// short goes on next frame. Row mapstep is staged once it is all sampled; the shader reads
			// neighbouring rows itself.
			while (mapstep < mapheight)
			{
				if (!prepRow(mapstep, start, budget))
				{
					break;
				}

				// Only a mode that samples elevation gets an elevation texture. A Biome map with no
				// underlay (the small map, the biome planet overlay) staged a full row of zeros per row
				// into an RFloat texture the shader never reads (_HasElevation 0) - 2 MB and a full
				if (big_heightmap != null)
				{
					ensureDataTex(ref elevationTex);
					elevationUpload.Stage(elevationTex, big_heightmap, mapstep, mapwidth);
				}

				mapstep++;
				if (mapstep >= mapheight)
				{
					break;
				}
				if (System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget)
				{
					break;
				}
			}

			elevationUpload.Flush();

			reportBuildBudgetUsed(System.Diagnostics.Stopwatch.GetTimestamp() - start);

			if (mapstep >= mapheight)
			{
				dataTexKey.Stamp(pendingDataKey);   // fully sampled, for the coverage this build started from (see resetMap)
				passBuildMs = (Time.realtimeSinceStartup - passBuildStart) * 1000f;
				PublishRetainedHeight();   // hand the completed geographic grid to SCANtextures for later maps at this size
			}

			return true;
		}

		/* MAP: build: one pump call per frame while !isMapComplete. Every pass is the same sequence,
		   whatever the mode or the source: make sure the render target exists, build a slice of the
		   data under the shared CPU budget (nothing at all for Visual, a recolour or a body with no
		   data - resetMap left those with no rows to build), then composite once with the reveal at
		   the smaller of the timed sweep and the rows built. */
		internal void getPartialMap()
		{
			if (data == null)
			{
				return;
			}

			// Before any staging: a window-cache drop since the last composite must zero _ElevationTex first, or this
			// frame's fresh rows would be wiped by the clear (see consumeElevationStale).
			consumeElevationStale();

			if (!willRenderGPU(mType))
			{
				// Nothing renders this map: the composite shader is missing or unsupported on this graphics
				// device (SCAN_UI_Loader logged which), or Visual maps are disabled in the settings. There is
				// no CPU renderer any more, so the pass is over, said once per pass, and DisplayTexture
				// stays null.
				if (!passComplete)
				{
					passComplete = true;
					SCANUtil.SCANlog("[{0}] {1} map not rendered: composite shader unavailable{2}", body.bodyName, mType,
						mType == mapType.Visual && !SCAN_Settings_Config.Instance.VisibleMapsActive ? " (or Visual maps disabled)" : "");
				}

				return;
			}

			ensureRenderTex();

			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			bool built = mapstep >= mapheight || buildSlice();
			passSlowestBuildMs = Math.Max(passSlowestBuildMs, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
				// The auto-range pre-pass is still sampling PQS for the window's fitted palette range (Altimetry).
				// When a memory-mapped Height map can underfill, composite anyway - one full-frame preview at the
				// current view (_HeightMap wherever cells are unsampled; clearElevationTexForView zeroed the stale ones)
				// instead of holding the last pass on screen through the rebuild: pan and zoom keep tracking the pointer
				// while the pre-pass runs, and applyAutoTerrainRange plus row staging sweep accurate altitudes back over it.
				// Without a Height map there is nothing to show mid-pass (the pre-pass's own contract), so the old hold stands.
				// A false from the gpuHeights pump never raises rangePrePassPending: those frames have their own live-height path.
				heightPreviewComposite = !built && rangePrePassPending && memoryMappedHeight() != null;
				if (!built && heightPreviewComposite && !diagPreviewShown)
				{
					diagPreviewShown = true;
					SCANUtil.SCANlog("[TEMP heightmap] [{0}] {1}: auto-range pre-pass sampling - compositing full-frame _HeightMap underfill previews instead of holding the last pass on screen", body.bodyName, mType);
				}

				if (!built && !heightPreviewComposite)
				{
					return;   // nothing to show yet, the target keeps the previous pass
				}

			if (!profile.Sweep && mapstep < mapheight)
			{
				return;   // no reveal (the planet overlay): nothing is shown mid-build, one composite when it is done
			}

			t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			composite();
			passSlowestCompositeMs = Math.Max(passSlowestCompositeMs, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

			if (!passComplete)
			{
				return;
			}

			if (gpuRecolorSweep)
			{
				gpuRecolorSweep = false;
				SCANUtil.SCANlog("[{0}] {1} GPU recolour pass {2}x{3}: no re-sample, sweep {4:F2} s", body.bodyName, mType, mapwidth, mapheight, Time.realtimeSinceStartup - sweepStart);
			}
			else if (passBuildStart >= 0f)
			{
				SCANUtil.SCANlog("[{0}] {1} GPU pass {2}x{3}: build {4} frames / {5:F0} ms ({6} height samples{11}), pass total {7:F2} s, longest build {8:F1} ms, longest composite {9:F1} ms",
					body.bodyName, mType, mapwidth, mapheight, passBuildFrames, passBuildMs, passHeightSamples, Time.realtimeSinceStartup - passBuildStart,
					passSlowestBuildMs, passSlowestCompositeMs, gpuHeights == GpuHeights.Done ? " from the GPU" : "");
				passBuildStart = -1f;   // one line per pass
			}
		}

		/* Calculates the terrain elevation based on scanning coverage; fetches data from elevation cache if possible */
		private float terrainElevation(double Lon, double Lat, int w, int h, float[,] heightMap, bool c, SCANdata Data, out bool NowColor, bool exporting = false)
		{
			float elevation = 0f;
			NowColor = colorMap;
			if (SCANUtil.isCovered(Lon, Lat, Data, SCANtype.AltimetryHiRes))
			{
				if (c)
				{
					double lon = fixUnscale(unScaleLongitude(Lon), w);
					double lat = fixUnscale(unScaleLatitude(Lat), h);

					int ilon = Mathf.RoundToInt((float)lon);
					int ilat = Mathf.RoundToInt((float)lat);

					if (ilon >= w)
					{
						ilon = w - 1;
					}

					if (ilat >= h)
					{
						ilat = h - 1;
					}

					elevation = heightMap[ilon, ilat];
					if (elevation == 0f && !exporting)
					{
						elevation = (float)SCANUtil.getElevation(body, Lon, Lat);
					}
				}
				else
				{
					elevation = (float)SCANUtil.getElevation(body, Lon, Lat);
				}
			}
			else
			{
				if (c)
				{
					double lon = fixUnscale(unScaleLongitude(Lon), w);
					double lat = fixUnscale(unScaleLatitude(Lat), h);

					int ilon = ((int)(lon * 5)) / 5;
					int ilat = ((int)(lat * 5)) / 5;

					if (ilon >= w)
					{
						ilon = w - 1;
					}

					if (ilat >= h)
					{
						ilat = h - 1;
					}

					elevation = heightMap[ilon, ilat];
					if (elevation == 0f && !exporting)
					{
						elevation = (float)SCANUtil.getElevation(body, ((int)(Lon * 5)) / 5, ((int)(Lat * 5)) / 5);
					}
				}
				else
				{
					elevation = (float)SCANUtil.getElevation(body, ((int)(Lon * 5)) / 5, ((int)(Lat * 5)) / 5);
				}

				NowColor = false;
			}

			return elevation;
		}

		public float terrainElevation(double Lon, double Lat, int W, int H, float[,] heightMap, SCANdata Data, bool export = false)
		{
			bool c = true;

			return terrainElevation(Lon, Lat, W, H, heightMap, true, Data, out c, export);
		}


		#endregion

	}
}
