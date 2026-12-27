#region license
/* 
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * SCANtextures - support structure for loading and displaying textures.
 * 
 * Copyright (c)2013 damny;
 * Copyright (c)2014 David Grandy <david.grandy@gmail.com>;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2026 Azrail09 
 * Copyright (c)2026 Miskoltrans <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using KSPTextureLoader;
using SCANsat.SCAN_Map;
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using UnityEngine;
using Log = KSPCommunityLib.Logging.Log;

namespace SCANsat
{
	// Texture type defines the index order for bundled textures stored in a list / array.
	enum TextureType
	{
		Color = 0,
		Height = 1,
		Normal = 2,
		Emissive = 3,
		Total = 4
	}

	/// <summary>
	/// Per-body Visual-map texture sources - every texture one body owns lives here. Reads the body's
	/// SCANSAT_BODY_TEXTURES node (if any) into resolved absolute paths and memory-maps each declared file
	/// through KSPTextureLoader's CPU-texture API (LoadCPUTexture -> CPUTextureHandle/CPUTexture2D): the
	/// handle keeps a read-only mapping of the whole file alive, and the CPUTexture2D inside it describes
	/// every mip level (dimensions, count, format) and exposes all pixel bytes as one NativeArray.
	/// <para>
	/// Nothing is decompressed on the CPU and nothing extra is kept in RAM. To show a map at some width,
	/// the mip that covers it is picked from the mapping's own metadata and that single level - which is
	/// just a contiguous slice of the mapped bytes - is uploaded to the GPU with one LoadRawTextureData
	/// memcpy (see loadMip). A file whose header claims no mip chain (RSS ships most PluginData maps as
	/// one 16K level) instead gets its base level blitted down to a RenderTexture sized for the request,
	/// and that - not the full-size upload - is what stays resident in scaledTextures. The old split
	/// between this class's CPUTexture2D fields and SCANddsHeader's file parsing is gone: SCANddsHeader
	/// used to re-derive from the DDS header exactly what the memory-mapped CPUTexture2D already knows,
	/// and its byte-range checks are now done against the mapped bytes themselves.
	/// </para>
	/// <para>
	/// Biome data (Kopernicus BiomeMap) is not a file and follows the scene rather than a body's Visual
	/// maps: BiomeTextureFor builds it on first ask, caches it for the session and ReleaseBiomeTextures
	/// frees it with the scene - deliberately outside the per-handler lifetime below.
	/// </para>
	/// </summary>
	public class SCANtextures
	{
		public CelestialBody body;

		/*
		 * Resolved absolute paths from a SCANSAT_BODY_TEXTURES node; null when not declared.
		 */
		public static string gameData = Directory.GetParent(KSPUtil.ApplicationRootPath).FullName.Replace("\\", "/") + "/GameData/";
		public string colorMapPath = null;
		public string heightMapPath = null;
		public string normalMapPath = null;
		public string emissiveMapPath = null;

		/* Storage arrays for this body's textures, indexed by TextureType. */

		// The memory maps themselves. A CPUTextureHandle owns its mapping (and the CPUTexture2D that
		// points into it) until disposed exactly once - GetTexture does not acquire a second reference -
		// so the handles are kept here for as long as their textures are read from, and released in Release().
		private CPUTextureHandle[] cpuHandles = new CPUTextureHandle[(int)TextureType.Total];

		// The whole file, mapped: metadata (Width/Height/MipCount/Format) plus every pixel byte of the
		// mip chain as one NativeArray. This is what mip selection and the per-level GPU upload read from.
		private CPUTexture2D[] memoryMappedTextures = new CPUTexture2D[(int)TextureType.Total];

		// What actually goes to the shader: a single-mip Texture2D uploaded out of the mapping, or - for a
		// file with no mip chain whose base level is too big to keep - a RenderTexture holding its GPU downscale.
		private Texture[] scaledTextures = new Texture[(int)TextureType.Total];

		// The mip level each scaledTextures entry holds (-1: nothing yet), so later calls only ever grow it.
		private int[] scaledTextureMipLevels = new int[(int)TextureType.Total];

		// Slots whose file was rejected - unmappable, implausible header, or a level the mapped bytes do not
		// cover. Logged once per handler, never retried: a body in this state falls back like any other.
		private readonly HashSet<int> failedSlots = new HashSet<int>();

		// Biome Map + Fields to read Kopernicus attributes
		private static readonly Dictionary<CelestialBody, Texture2D> biomeTextures = new Dictionary<CelestialBody, Texture2D>();
		private static readonly System.Reflection.FieldInfo mapData = typeof(MapSO).GetField("_data", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapWidth = typeof(MapSO).GetField("_width", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapHeight = typeof(MapSO).GetField("_height", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapRowWidth = typeof(MapSO).GetField("_rowWidth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapBpp = typeof(MapSO).GetField("_bpp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

		private static HashSet<string> configuredBodies;
		private static readonly HashSet<string> failedColorBodies = new HashSet<string>();
		// Declared paths found missing: a body's paths are resolved again each time one of its Visual maps opens, so
		// the warning is given once a session (Sol's Mirage build ships no maps for 22 bodies, by design)
		private static readonly HashSet<string> missingPaths = new HashSet<string>();

		public bool HasConfig
		{
			get { return colorMapPath != null || normalMapPath != null || heightMapPath != null || emissiveMapPath != null; }
		}

		public Texture ColorTexture
		{
			get { return scaledTextures[(int)TextureType.Color]; }
		}
		public Texture HeightTexture
		{
			get { return scaledTextures[(int)TextureType.Height]; }
		}
		public Texture NormalTexture
		{
			get { return scaledTextures[(int)TextureType.Normal]; }
		}
		public Texture EmissiveTexture
		{
			get { return scaledTextures[(int)TextureType.Emissive]; }
		}

		/// <summary>This body's colour map is mapped but its level could not be uploaded: the cfg cannot serve this body's Visual map.</summary>
		public bool ColorFailed
		{
			get { return failedSlots.Contains((int)TextureType.Color); }
		}

		/// <summary>Which normal-map channel carries Y for the shader: 1 = green (DXT5nm, BC5), 0 = blue.</summary>
		public int NormalYChannel
		{
			get
			{
				CPUTexture2D memtex = memoryMappedTextures[(int)TextureType.Normal];
				return memtex == null ? 0 : NormalYChannelFor(memtex.Format);
			}
		}

		public static int NormalYChannelFor(TextureFormat format)
		{
			switch (format)
			{
				case TextureFormat.DXT5:   // DXT5nm: X in alpha, Y in green
				case TextureFormat.BC5:    // X in red, Y in green
					return 1;
				default:
					return 0;              // uncompressed RGB normals: KSP keeps Y in blue
			}
		}

		/* ---- Geometry of a mapped file's mip chain ------------------------------------
		 *
		 * CPUTexture2D.GetRawTextureData() is every pixel byte the loader mapped - from just past the DDS
		 * header to end of file - with the levels running one after another, which is exactly the layout a
		 * DDS stores them in. The helpers below walk that layout from the mapping's own Width/Height/MipCount/Format;
		 * nothing parses the file here any more (that was SCANddsHeader), and loadMip checks each level's range
		 * against the mapped length, so a header claiming more chain than the file holds fails on the level
		 * that runs off the end instead of handing the GPU garbage.
		 */

		public static bool IsBlockCompressed(TextureFormat format)
		{
			switch (format)
			{
				case TextureFormat.DXT1:   // BC1
				case TextureFormat.DXT5:   // BC3
				case TextureFormat.BC4:
				case TextureFormat.BC5:
				case TextureFormat.BC6H:
				case TextureFormat.BC7:
					return true;
				default:
					return false;
			}
		}

		/// <summary>Bytes per 4x4 block of a compressed format.</summary>
		public static int BlockBytes(TextureFormat format)
		{
			return (format == TextureFormat.DXT1 || format == TextureFormat.BC4) ? 8 : 16;
		}

		/// <summary>Bytes per texel of an uncompressed format - the ones planet packs actually ship.</summary>
		public static int BytesPerPixel(TextureFormat format)
		{
			switch (format)
			{
				case TextureFormat.Alpha8:
				case TextureFormat.R8:
					return 1;
				case TextureFormat.ARGB4444:
				case TextureFormat.RGBA4444:
				case TextureFormat.RGB565:
				case TextureFormat.R16:
					return 2;
				case TextureFormat.RGB24:
					return 3;
				default:   // RGBA32, ARGB32, BGRA32, RG16 and friends
					return 4;
			}
		}

		public static int MipWidth(CPUTexture2D memtex, int mip)
		{
			return Math.Max(1, memtex.Width >> mip);
		}

		public static int MipHeight(CPUTexture2D memtex, int mip)
		{
			return Math.Max(1, memtex.Height >> mip);
		}

		/// <summary>Size of one mip level: whole 4x4 blocks when compressed (a level is never smaller than one block), texels otherwise.</summary>
		public static long MipBytes(CPUTexture2D memtex, int mip)
		{
			long width = MipWidth(memtex, mip);
			long height = MipHeight(memtex, mip);

			if (IsBlockCompressed(memtex.Format))
			{
				return ((width + 3) / 4) * ((height + 3) / 4) * BlockBytes(memtex.Format);
			}

			return width * height * BytesPerPixel(memtex.Format);
		}

		/// <summary>Where one mip level starts inside GetRawTextureData()'s array (mip 0 is at index 0).</summary>
		public static long MipOffset(CPUTexture2D memtex, int mip)
		{
			long offset = 0;

			for (int i = 0; i < mip; i++)
			{
				offset += MipBytes(memtex, i);
			}

			return offset;
		}

		/// <summary>Every level of the chain together - what GetRawTextureData() has to hold for an honestly written file.</summary>
		public static long ChainBytes(CPUTexture2D memtex)
		{
			long total = 0;

			for (int i = 0; i < memtex.MipCount; i++)
			{
				total += MipBytes(memtex, i);
			}

			return total;
		}

		/// <summary>Smallest mip (largest index) whose width still covers targetWidth: the coarsest level that is not upscaled.</summary>
		public static int MipForWidth(CPUTexture2D memtex, int targetWidth)
		{
			int mip = 0;

			while (mip + 1 < memtex.MipCount && MipWidth(memtex, mip + 1) >= targetWidth)
			{
				mip++;
			}

			return mip;
		}

		/// <summary>Ceiling on a single resident source texture, compressed or not.</summary>
		private const long TextureBudget = 32L * 1048576;

		/// <summary>
		/// Size of the GPU downscale kept in place of the base level of a file with no mip chain: about
		/// two texels per map pixel, as the mip pick, never wider than the source and never over the same
		/// 32 MiB budget. False when the file has a mip chain, or when the downscale would not be clearly
		/// smaller than the base level and so is not worth the blit.
		/// </summary>
		private static bool downscaleSize(CPUTexture2D memtex, int targetWidth, out int w, out int h)
		{
			w = 0;
			h = 0;

			if (memtex.MipCount != 1)
			{
				return false;
			}

			w = Mathf.Min(memtex.Width, Mathf.NextPowerOfTwo(Mathf.Max(1, targetWidth) * 2));
			h = Mathf.Max(1, (int)((long)w * memtex.Height / memtex.Width));

			// ARGB32, so the budget bites sooner than on a compressed mip: 4096x2048 is exactly 32 MiB.
			while (w > 1 && (long)w * h * 4 > TextureBudget)
			{
				w >>= 1;
				h = Mathf.Max(1, (int)((long)w * memtex.Height / memtex.Width));
			}

			return (long)w * h * 4 * 2 < MipBytes(memtex, 0);
		}

		/// <summary>True when a SCANSAT_BODY_TEXTURES node declares a colorMap for the body and the file is there (cached from GameDatabase).</summary>
		/// Whether the file actually loads is another matter, so the OnDemand paths ask UseConfigFor, not
		/// this. A declared file the install does not have is no source at all: Sol's Mirage build ships
		/// no colour map for the bodies Mirage draws, and those need their ScaledSpace textures paged in
		/// like any other body.
		public static bool HasConfigFor(CelestialBody b)
		{
			if (b == null)
			{
				return false;
			}

			if (configuredBodies == null)
			{
				configuredBodies = new HashSet<string>();

				foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("SCANSAT_BODY_TEXTURES"))
				{
					string name = node.GetValue("name");
					string colorMap = node.GetValue("colorMap");

					if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(colorMap) && File.Exists((gameData + colorMap).Replace("\\", "/")))
					{
						configuredBodies.Add(name);
					}
				}
			}

			return configuredBodies.Contains(b.name);
		}

		/// <summary>
		/// True while the cfg really is this body's Visual source: a node declares a colorMap and that
		/// file has not failed to load. Only then can Kopernicus OnDemand be left alone - once the
		/// declared colour map is unusable the body needs its own ScaledSpace textures like any other.
		/// Static, so it still answers after the body's SCANtextures handler has been released.
		/// </summary>
		public static bool UseConfigFor(CelestialBody b)
		{
			return HasConfigFor(b) && !failedColorBodies.Contains(b.name);
		}

		/// <summary>Records a failed colorMap; true the first time, so the caller logs once per session.</summary>
		public static bool MarkColorFailed(CelestialBody b)
		{
			return b != null && failedColorBodies.Add(b.name);
		}

		public SCANtextures(CelestialBody b)
		{
			body = b;

			for (int i = 0; i < scaledTextureMipLevels.Length; i++)
			{
				scaledTextureMipLevels[i] = -1;
			}

			// Allow cfg definitions for custom planet packs: all paths relative to GameData.
			foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("SCANSAT_BODY_TEXTURES"))
			{
				if (node.GetValue("name") == b.name)
				{
					colorMapPath = resolve(node.GetValue("colorMap"));
					heightMapPath = resolve(node.GetValue("heightMap"));
					normalMapPath = resolve(node.GetValue("normalMap"));
					emissiveMapPath = resolve(node.GetValue("emissiveMap"));
					break;
				}
			}

			MapTextures();
		}

		/* Resolve texture paths */
		private static string resolve(string cfgPath)
		{
			if (string.IsNullOrEmpty(cfgPath))
			{
				return null;
			}

			cfgPath = cfgPath.Replace("\\", "/");
			string path = gameData + cfgPath;
			if (File.Exists(path))
			{
				return path;
			}
			if (missingPaths.Add(path))
			{
				SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_TEXTURES path \"GameData/{cfgPath}\" does not exist.");
			}
			return null;
		}

		/* Map Textures
		 *
		 * Memory-map every declared file once, up front: LoadCPUTexture maps the whole file read-only and
		 * parses just enough of its header to describe the mip chain. Nothing is uploaded or decompressed
		 * here - that happens per level, on demand, in loadMip.
		 */

		private bool MapCPUTexture(TextureType type, string path)
		{
			int slot = (int)type;

			if (path == null)
			{
				return false;
			}

			CPUTextureHandle handle = TextureLoader.LoadCPUTexture(path);

			try
			{
				CPUTexture2D memtex = handle.GetTexture();   // blocks until the file is mapped; rethrows load errors

				if (memtex.Width <= 0 || memtex.Height <= 0 || memtex.MipCount <= 0 || memtex.MipCount > 32)
				{
					throw new Exception($"implausible header: {memtex.Width}x{memtex.Height}, {memtex.MipCount} mip(s), format {memtex.Format}");
				}

				cpuHandles[slot] = handle;   // from here on the mapping is ours to dispose, exactly once, in Release()
				memoryMappedTextures[slot] = memtex;

				SCANUtil.SCANlog($"[{body.name}] {type} map memory-mapped: {path} - {memtex.Width}x{memtex.Height}, "
					+ $"{memtex.MipCount} mip(s), {memtex.Format}, {ChainBytes(memtex) / 1048576f:F1} MiB of pixels");
				return true;
			}
			catch (Exception e)
			{
				handle.Dispose();
				failSlot(slot, path, "could not be memory-mapped: " + e.Message);
				Log.Exception(e);
				return false;
			}
		}

		private void MapTextures()
		{
			string addedMaps = "";
			if (MapCPUTexture(TextureType.Color, colorMapPath)) { addedMaps += "Color, "; }
			if (MapCPUTexture(TextureType.Height, heightMapPath)) { addedMaps += "Height, "; }
			if (MapCPUTexture(TextureType.Normal, normalMapPath)) { addedMaps += "Normal, "; }
			if (MapCPUTexture(TextureType.Emissive, emissiveMapPath)) { addedMaps += "Emissive, "; }

			SCANUtil.SCANlog($"[{body.name}] Memory Mapped textures: {(addedMaps.Length > 0 ? addedMaps.TrimEnd(',', ' ') : "none")}");
		}

		/// <summary>Records a rejected slot once and says why; the colour map additionally tells the static
		/// state, so OnDemand stops trusting the cfg for this body (see UseConfigFor) even after this handler goes.</summary>
		private void failSlot(int slot, string path, string message)
		{
			if (!failedSlots.Add(slot))
			{
				return;
			}

			Log.Error($"[{body.name}] {path}: {message}");

			if ((TextureType)slot == TextureType.Color)
			{
				MarkColorFailed(body);
			}
		}

		/// <summary>
		/// Load, or upgrade to, the mip that covers targetWidth pixels across 360 degrees of longitude.
		/// Only ever grows: a zoom map that zoomed in keeps the larger mip until the body is released.
		/// Blocks on the upload - one level's bytes are memcpy'd from the mapping into GPU memory, at most
		/// TextureBudget worth (mip 3 of a 16K DXT5 map is 2 MiB; its base mip would be 128 MiB).
		/// </summary>
		public bool EnsureLoaded(int targetWidth)
		{
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				resetIfDeviceLost(ref scaledTextures[i], ref scaledTextureMipLevels[i]);
			}

			loadMip(TextureType.Color, colorMapPath, targetWidth);
			loadMip(TextureType.Normal, normalMapPath, targetWidth);

			return scaledTextures[(int)TextureType.Color] != null;
		}

		private void loadMip(TextureType type, string path, int targetWidth)
		{
			int slot = (int)type;
			CPUTexture2D memtex = memoryMappedTextures[slot];

			if (memtex == null || failedSlots.Contains(slot))
			{
				return;   // no file declared for this type, or it already rejected itself once
			}

			// Aim for about two texels per map pixel - bilinear at 1:1 looks soft next to the old full-res
			// CPU sampling - unless that mip costs more than 32 MiB, then settle for a finer one (the zoom
			// map at high magnification lands here, where the fine mips are already small).
			int mip = MipForWidth(memtex, targetWidth * 2);

			while (MipBytes(memtex, mip) > TextureBudget && mip + 1 < memtex.MipCount)
			{
				mip += 1;
			}

			// The width this call would end up holding: the mip's own, or - for a file with no mip
			// chain, where a downscale replaces the base level - the downscale's.
			bool downscale = downscaleSize(memtex, targetWidth, out int dsWidth, out int dsHeight);
			int wantWidth = downscale ? dsWidth : MipWidth(memtex, mip);

			// Only ever grow, and never shrink. The mip compare alone is not enough: a file with one
			// level always picks mip 0, so once loaded every later call - however much wider the map
			// asking - matched "mip >= loadedMip" and returned, and the GPU downscale stayed at whatever
			// the first caller wanted (small map at 360 px -> 1024x512, and then the big map at 1440 and
			// a 4096 export both composited from that).
			Texture tex = scaledTextures[slot];
			int loadedMip = scaledTextureMipLevels[slot];

			if (tex != null && mip >= loadedMip && wantWidth <= tex.width)
			{
				return;   // already holding this mip or a larger one, at this width or wider
			}

			// The level's bytes are a contiguous slice of the mapping - no header parsing, no decompression.
			// A file whose claimed chain runs past what was mapped (a truncated write, a lying dwMipMapCount)
			// is caught here against the mapped length, per level, exactly as SCANddsHeader's range check
			// used to catch it against the file length.
			NativeArray<byte> chain = memtex.GetRawTextureData();   // zero-copy view over the mapped bytes; not ours to dispose
			long offset = MipOffset(memtex, mip);
			long length = MipBytes(memtex, mip);

			if (offset + length > chain.Length || length > int.MaxValue)
			{
				failSlot(slot, path, $"mip {mip} ({MipWidth(memtex, mip)}x{MipHeight(memtex, mip)} {memtex.Format}) needs bytes "
					+ $"{offset} to {offset + length}, but only {chain.Length} are mapped past the header - "
					+ "the file does not hold the mip chain its header claims");
				return;
			}

			float start = Time.realtimeSinceStartup;

			try
			{
				Texture2D loaded = new Texture2D(MipWidth(memtex, mip), MipHeight(memtex, mip), memtex.Format, false)
				{
					name = $"SCANsat {body.name} {type.ToString().ToLowerInvariant()} mip{mip}",
					wrapModeU = TextureWrapMode.Repeat,   // longitude wraps at the seam
					wrapModeV = TextureWrapMode.Clamp,
					filterMode = FilterMode.Bilinear,
				};

				// One memcpy of just this level's blocks/texels out of the mapping and into GPU memory. KSP
				// runs in gamma colour space, so - as in every SCANsat release before the loader integration -
				// the raw bytes are what the shader samples; a runtime Texture2D has no sRGB/linear flag to set here.
				loaded.LoadRawTextureData(chain.GetSubArray((int)offset, (int)length));
				loaded.Apply(false, true);   // upload, then drop any CPU-side copy: the mapping stays for the next mip

				Texture result = loaded;
				string note = "";

				// No mip chain to choose from, so the only level is the full-size one (RSS ships most of
				// its PluginData maps that way: 16K, one level, 128 MiB). When a GPU downscale that covers
				// the request is clearly smaller, keep that instead and release the base level - the
				// transient cost is the same, the resident cost drops from 128 MiB to 2.
				if (downscale)
				{
					long rtBytes = (long)dsWidth * dsHeight * 4;

					RenderTexture rt = new RenderTexture(dsWidth, dsHeight, 0, RenderTextureFormat.ARGB32);
					rt.name = $"SCANsat {body.name} {type.ToString().ToLowerInvariant()} downscale";
					rt.wrapModeU = TextureWrapMode.Repeat;
					rt.wrapModeV = TextureWrapMode.Clamp;
					rt.filterMode = FilterMode.Bilinear;
					rt.useMipMap = false;
					rt.Create();
					Graphics.Blit(loaded, rt);
					UnityEngine.Object.Destroy(loaded);
					result = rt;
					note = $"; no mip chain, kept a {dsWidth}x{dsHeight} GPU downscale ({rtBytes / 1048576f:F1} MiB) and released the base level";
				}

				destroyTexture(tex);

				scaledTextures[slot] = result;
				scaledTextureMipLevels[slot] = mip;

				SCANUtil.SCANlog("[{0}] {1}: mip {2}/{3} ({4}x{5} {6}, {7:F1} MiB at mapped offset {8}) for target width {9}px in {10:F0} ms{11}",
					body.name, type.ToString().ToLowerInvariant() + "Map", mip, memtex.MipCount, MipWidth(memtex, mip), MipHeight(memtex, mip),
					memtex.Format, length / 1048576f, offset, targetWidth, (Time.realtimeSinceStartup - start) * 1000f, note);
			}
			catch (Exception e)
			{
				failSlot(slot, path, $"mip {mip} failed to upload");
				Log.Exception(e);
			}
		}

		/// <summary>A RenderTexture downscale loses its contents on a graphics device reset; rebuild it then.</summary>
		private static void resetIfDeviceLost(ref Texture tex, ref int loadedMip)
		{
			if (tex is RenderTexture rt && !rt.IsCreated())
			{
				destroyTexture(rt);
				tex = null;
				loadedMip = -1;
			}
		}

		/// <summary>Destroy a loaded texture; nil-safe, and releases a downscale RenderTexture first.</summary>
		private static void destroyTexture(Texture t)
		{
			if (t is RenderTexture rt)
			{
				rt.Release();
			}

			UnityEngine.Object.Destroy(t);
		}

		public void Release()
		{
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				destroyTexture(scaledTextures[i]);
				scaledTextures[i] = null;
				scaledTextureMipLevels[i] = -1;

				// Disposing the handle releases the memory map - and with it the CPUTexture2D that pointed
				// into it. Any GPU texture already copied out of a mapping is independent of it and stays valid.
				if (cpuHandles[i] != null)
				{
					cpuHandles[i].Dispose();
					cpuHandles[i] = null;
				}

				memoryMappedTextures[i] = null;
			}

			failedSlots.Clear();
		}

		/* ---- Biome maps ------------------------------------------------------------------
		 *
		 * Not files and not per-body Visual sources: the Kopernicus BiomeMap a data map's biome/height
		 * passes sample, built once per body per session. They outlive individual SCANtextures handlers -
		 * which are released when a body's last Visual map closes - and are freed with the scene instead
		 * (SCANcontroller calls ReleaseBiomeTextures on teardown).
		 */

		internal static Texture2D BiomeTextureFor(CelestialBody body)
		{
			if (biomeTextures.TryGetValue(body, out Texture2D cached))
			{
				return cached;
			}

			Texture2D tex = null;
			try
			{
				CBAttributeMapSO map = body.BiomeMap;
				if (map != null && map.GetType().FullName == "Kopernicus.Components.KopernicusCBAttributeMapSO" && map.Attributes.Length <= 256
					&& mapData != null && SystemInfo.SupportsTextureFormat(TextureFormat.R8))
				{
					byte[] data = mapData.GetValue(map) as byte[];
					int w = (int)mapWidth.GetValue(map), h = (int)mapHeight.GetValue(map);
					if (data != null && (int)mapBpp.GetValue(map) == 1 && (int)mapRowWidth.GetValue(map) == w && data.Length >= w * h
						&& w <= SystemInfo.maxTextureSize && h <= SystemInfo.maxTextureSize)
					{
						tex = new Texture2D(w, h, TextureFormat.R8, false, true)
						{
							name = "SCANsat biome map " + body.name,
							filterMode = FilterMode.Point,
							wrapMode = TextureWrapMode.Clamp,
						};
						global::Unity.Collections.NativeArray<byte> raw = tex.GetRawTextureData<byte>();
						global::Unity.Collections.NativeArray<byte>.Copy(data, raw, w * h);
						tex.Apply(false, true);
						SCANUtil.SCANlog("[{0}] biome map on the GPU: {1}x{2}, {3} biomes", body.bodyName, w, h, map.Attributes.Length);
					}
				}
			}
			catch (Exception e)
			{
				KSPCommunityLib.Logging.Log.Exception(e);
				if (tex != null) { UnityEngine.Object.Destroy(tex); }
				tex = null;
			}

			biomeTextures[body] = tex;
			return tex;
		}

		/// <summary>Free the biome maps the height/biome passes uploaded (SCANcontroller, with the scene).</summary>
		internal static void ReleaseBiomeTextures()
		{
			foreach (Texture2D tex in biomeTextures.Values)
			{
				if (tex != null) { UnityEngine.Object.Destroy(tex); }
			}

			biomeTextures.Clear();
		}
	}

	public class SCANMirageTextures
	{
		public CelestialBody body;

		public string baseMirageFolder = null;
		public uint maxLOD = 0;
		public SCANMirageTextures(CelestialBody b)
		{
			body = b;
			
			ConfigNode[] mirageConfigurations = GameDatabase.Instance.GetConfigNodes("SCANSAT_BODY_MIRAGE_CONFIG");

			for (int i = 0; i < mirageConfigurations.Length; i++)
			{
				ConfigNode node = mirageConfigurations[i];
				if (node.HasValue("name"))
				{
					string bodyName = node.GetValue("name");
					if (bodyName == b.name)
					{
						GetMirageFromConfig(node);
						break;
					}
				}
			}
		}

		private void GetMirageFromConfig(ConfigNode node)
			{
				string mirageFolder = node.GetValue("mirageTextures");

				if (mirageFolder == null)
				{
					return;
				}

				// Allow cfg definitions for custom planet packs: all paths relative to GameData.
				baseMirageFolder = (SCANtextures.gameData + mirageFolder).Replace("\\", "/");

				// WIP scaffold: verifyLOD is handed the folder count rather than a level index, so this only
				// passes while a Level_{count} folder happens to exist - rework when the Mirage file-tree
				// loading lands.
				if (!verifyLOD(Directory.GetDirectories(baseMirageFolder).Length))
				{
					SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_MIRAGE_CONFIG of {body.name} does not contain valid LOD folders.");
					baseMirageFolder = null;
				}
			}

		private bool verifyLOD(int lod)
		{
			bool colorMaps = File.Exists(getColorMapPath(lod)) && File.Exists(getColorIndexPath(lod));
			if (!colorMaps)
			{
				SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_MIRAGE_CONFIG of {body.name} with LOD {lod} contains invalid color textures.");	
			}
			bool normalMaps = File.Exists(getNormalMapPath(lod)) && File.Exists(getNormalIndexPath(lod));
			if (!normalMaps)
			{
				SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_MIRAGE_CONFIG of {body.name} with LOD {lod} contains invalid normal textures.");
			}
			bool heightMaps = File.Exists(getHeightMapPath(lod)) && File.Exists(getHeightIndexPath(lod));
			if (!heightMaps)
			{
				SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_MIRAGE_CONFIG of {body.name} with LOD {lod} contains invalid height textures.");	
			}
			return colorMaps && normalMaps && heightMaps;
		}

		private string getColorMapPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.color.L{lod}.bin";
		}

		private string getColorIndexPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.color.L{lod}.idx";
		}

		private string getNormalMapPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.normal.L{lod}.bin";
		}

		private string getNormalIndexPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.normal.L{lod}.idx";
		}

		private string getHeightMapPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.height.L{lod}.bin";
		}

		private string getHeightIndexPath(int lod)
		{
			return $"{baseMirageFolder}/Level_{lod}/canonical.height.L{lod}.idx";
		}
	}	
}
