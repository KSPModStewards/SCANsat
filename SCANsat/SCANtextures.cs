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

using CommNet.Network;
using KSPTextureLoader;
using SCANsat.SCAN_Map;
using SCANsat.SCAN_Reflection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Log = KSPCommunityLib.Logging.Log;

namespace SCANsat
{
	// Texture type defines the index order for bundled textures stored in a list / array.
	enum TextureType
	{
		Color,
		Height,
		Normal,
		Emissive,
		CloudPattern,
		Biome,
		Total
	}

	/// <summary>
	/// The session's table of per-body texture handlers: one SCANtextures per CelestialBody that any map has
	/// claimed, created on first ask and released together with the scene (SCANcontroller.OnDestroy). Handlers
	/// outlive the claim that made them - a body's memory maps, retained elevation grid and CPU-sampled PQS
	/// elevation stay put while another map may still be reading them - so loading is per context through the
	/// handler's Ensure*Loaded methods, and unloading comes in two flavours: ReleaseVisual when a Visual claim
	/// goes away but the body stays registered, and ReleaseAll for the whole session.
	/// </summary>
	public class TextureAtlas
	{
		private readonly Dictionary<CelestialBody, SCANtextures> bodyTextures = new Dictionary<CelestialBody, SCANtextures>();

		/// <summary>This body's handler, or null when no map has claimed it yet.</summary>
		public SCANtextures Get(CelestialBody b)
		{
			if (b == null)
			{
				return null;
			}
			EnsureLoaded(b);
			return bodyTextures.GetValueOrDefault(b);
		}

		/// <summary>This body's handler, created on first ask: its SCANSAT_BODY_TEXTURES node (if any) is looked
		/// up inside the constructor. Never null for a non-null body.</summary>
		public void EnsureLoaded(CelestialBody b)
		{
			if (b == null)
			{
				return;
			}

			if (!bodyTextures.ContainsKey(b))
			{
				bodyTextures.Add(b, new SCANtextures(b));
			}
		}

		/// <summary>Every handler this session has created, for the per-frame pumps (SCANcontroller.pumpPqsElevation).</summary>
		public IEnumerable<SCANtextures> Handlers
		{
			get { return bodyTextures.Values; }
		}

		/// <summary>Release all stored textures, but keep config in condition to reinitialize.</summary>
		public void ReleaseAll()
		{
			foreach (SCANtextures t in bodyTextures.Values)
			{
				t.ReleaseAll();
			}
		}

		public void Destroy(CelestialBody b)
		{
			if (bodyTextures.ContainsKey(b))
			{
				bodyTextures[b].Destroy();
				bodyTextures.Remove(b);
			}
		}

		public void DestroyAll()
		{
			foreach (SCANtextures t in bodyTextures.Values)
			{
				t.Destroy();
			}

			bodyTextures.Clear();
		}
	}

	/// <summary>
	/// Per-body Visual-map texture sources. If body has a SCANSAT_BODY_TEXTURES node, textures are memory-mapped
	/// through KSPTextureLoader's CPU-texture, otherwise fall back to ScaledSpace material textures.
	/// </summary>
	public class SCANtextures
	{
		public CelestialBody body;

		/* Resolved absolute paths from a SCANSAT_BODY_TEXTURES node are relative to GameData. */
		public static string gameData = Directory.GetParent(KSPUtil.ApplicationRootPath).FullName.Replace("\\", "/") + "/GameData/";

		// The memory maps themselves. A CPUTextureHandle owns its mapping (and the CPUTexture2D that
		// points into it) until disposed exactly once - GetTexture does not acquire a second reference -
		// so the handles are kept here for as long as their textures are read from, and released in Release().
		private CPUTextureHandle[] textureHandles = new CPUTextureHandle[(int)TextureType.Total];
		private CPUTexture2D[] memoryMappedTextures = new CPUTexture2D[(int)TextureType.Total];

		// What actually goes to the shader: either downscaled textures from memory mapping or a blitted ScaledSpace copy
		// Also store the format since Render Textures don't...
		private Texture[] scaledTextures = new Texture[(int)TextureType.Total];
		private TextureFormat[] scaledTextureFormats = new TextureFormat[(int)TextureType.Total];

		// The mip level each scaledTextures entry holds (-1: nothing yet, or a ScaledSpace copy whose growth is
		// governed by width alone), so later calls only ever grow it.
		private int[] scaledTextureMipLevels = Enumerable.Repeat(-1, (int)TextureType.Total).ToArray();

		// Invalid textures
		private readonly HashSet<TextureType> failedTextures = new HashSet<TextureType>();

		// A completed CPU-sampled elevation grid retained for later maps at exactly its size (PublishCpuElevation).
		private float[,] retainedHeightGrid;

		// Map Fields to read Kopernicus attributes
		private static readonly System.Reflection.FieldInfo mapData = typeof(MapSO).GetField("_data", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapWidth = typeof(MapSO).GetField("_width", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapHeight = typeof(MapSO).GetField("_height", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapRowWidth = typeof(MapSO).GetField("_rowWidth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
		private static readonly System.Reflection.FieldInfo mapBpp = typeof(MapSO).GetField("_bpp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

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
		public Texture CloudPatternTexture
		{
			get { return scaledTextures[(int)TextureType.CloudPattern]; }
		}
		public Texture BiomeTexture
		{
			get { return scaledTextures[(int)TextureType.Biome]; }
		}

		/// <summary>Which normal-map channel carries Y for the shader: 1 = green (DXT5nm, BC5), 0 = blue. The mapped
		/// file decides when one was declared; otherwise whatever the ScaledSpace fallback blitted from does.</summary>
		public int NormalYChannel
		{
			get { return NormalYChannelFor(scaledTextureFormats[(int)TextureType.Normal]); }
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
		 * nothing parses the file here any more (that was SCANddsHeader), and LoadMip checks each level's range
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
			long msize = getDownscaleSize(memtex.Width, memtex.Height, BytesPerPixel(memtex.Format), targetWidth, out w, out h);
			return msize < MipBytes(memtex, 0);
		}

		private static bool downscaleSize(Texture2D tex, int targetWidth, out int w, out int h)
		{
			return getDownscaleSize(tex.width, tex.height, BytesPerPixel(tex.format), targetWidth, out w, out h) > 0;
		}

		private static long getDownscaleSize(int width, int height, int bpp, int targetWidth, out int w, out int h)
		{
			w = Mathf.Min(width, Mathf.NextPowerOfTwo(Mathf.Max(1, targetWidth) * 2));
			h = Mathf.Max(1, (int)((long)w * height / width));

			// ARGB32, so the budget bites sooner than on a compressed mip: 4096x2048 is exactly 32 MiB.
			while (w > 1 && (long)w * h * bpp > TextureBudget)
			{
				w >>= 1;
				h = Mathf.Max(1, (int)((long)w * height / width));
			}

			w = Mathf.Min(w, SystemInfo.maxTextureSize);
			h = Mathf.Min(h, SystemInfo.maxTextureSize);

			return (long)w * h * bpp;
		}

		/// <summary>The handler TextureAtlas.Ensure creates: this body's own SCANSAT_BODY_TEXTURES node, if the install declares one.</summary>
		public SCANtextures(CelestialBody b) : this(b, FindBodyNode(b)) {}

		private static ConfigNode FindBodyNode(CelestialBody b)
		{
			if (b == null || GameDatabase.Instance == null)
			{
				return null;
			}

			foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("SCANSAT_BODY_TEXTURES"))
			{
				if (node.GetValue("name") == b.name)
				{
					SCANUtil.SCANlog($"[{b.name}] SCANSAT_BODY_TEXTURES config detected.");
					return node;
				}
			}

			return null;
		}

		public SCANtextures(CelestialBody b, ConfigNode node)
		{
			body = b;

			// Allow cfg definitions for custom planet packs: all paths relative to GameData. A body with no
			// SCANSAT_BODY_TEXTURES node of its own is the ordinary case - every source then falls back to its
			// ScaledSpace textures - so a missing node leaves the handler empty rather than throwing: this
			// constructor runs on first ask for any claimed body, and an exception here killed Visual (and the
			// biome/height paths that go through GetTextures) for every body without a cfg of its own.
			if (node == null)
			{
				node = FindBodyNode(b);
			}

			if (node != null)
			{
				if (node.GetValue("name") != b.name)
				{
					throw new FormatException($"Cannot assign {node.GetValue("name")} to CelestialBody {b.name}");
				}
				MapTextures(node);
			}
		}

		/* Resolve texture paths */
		private bool resolve(TextureType textype, string cfgPath)
		{
			if (string.IsNullOrEmpty(cfgPath))
			{
				return false;
			}

			cfgPath = cfgPath.Replace("\\", "/");
			string path = gameData + cfgPath;
			if (!File.Exists(path))
			{
				SCANUtil.SCANlog($"[WARNING] SCANSAT_BODY_TEXTURES path \"GameData/{cfgPath}\" does not exist.");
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

				textureHandles[(int)textype] = handle;   // from here on the mapping is ours to dispose, exactly once, in Release()
				memoryMappedTextures[(int)textype] = memtex;

				SCANUtil.SCANlog($"[{body.name}] {textype} map memory-mapped: {path} - {memtex.Width}x{memtex.Height}, "
					+ $"{memtex.MipCount} mip(s), {memtex.Format}, {ChainBytes(memtex) / 1048576f:F1} MiB of pixels");
				return true;
			}
			catch (Exception e)
			{
				handle.Dispose();																				
				failSlot(textype, $"{path}: could not be memory-mapped - {e.Message}");
				Log.Exception(e);
				return false;
			}
		}

		private void MapTextures(ConfigNode node)
		{
			string addedMaps = "";
			if (resolve(TextureType.Color, node.GetValue("colorMap"))) { addedMaps += "Color, "; }
			if (resolve(TextureType.Height, node.GetValue("heightMap"))) { addedMaps += "Height, "; }
			if (resolve(TextureType.Normal, node.GetValue("normalMap"))) { addedMaps += "Normal, "; }
			if (resolve(TextureType.Emissive, node.GetValue("emissiveMap"))) { addedMaps += "Emissive, "; }
			if (resolve(TextureType.CloudPattern, node.GetValue("cloudPatternMap"))) { addedMaps += "Cloud Pattern, "; }
			// Biome maps are always built from the Kopernicus R8 texture in ScaledSpace. No cfg path.

			SCANUtil.SCANlog($"[{body.name}] Memory Mapped textures: {(addedMaps.Length > 0 ? addedMaps.TrimEnd(',', ' ') : "none")}");
		}

		/// <summary>Records a rejected slot once and says why; the colour map additionally tells the static state,
		/// so OnDemand stops trusting the cfg for this body (see UseConfigFor) even after this handler goes.</summary>
		private void failSlot(TextureType type, string message)
		{
			if (!failedTextures.Add(type))
			{
				return;
			}

			Log.Error($"[{body.name}] {message}");
		}

		/// <summary>
		/// Load, or upgrade to, the mip that covers targetWidth pixels across 360 degrees of longitude.
		/// Only ever grows: a zoom map that zoomed in keeps the larger mip until the body is released.
		/// Blocks on the upload - one level's bytes are memcpy'd from the mapping into GPU memory, at most
		/// TextureBudget worth (mip 3 of a 16K DXT5 map is 2 MiB; its base mip would be 128 MiB).
		/// </summary>
		public void EnsureAllLoaded(int targetWidth)
		{
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				resetIfDeviceLost((TextureType)i);
				LoadMip((TextureType)i, targetWidth);
			}
		}

		public bool EnsureVisualLoaded(int targetWidth)
		{
			TextureType[] types = { TextureType.Color, TextureType.Normal, TextureType.CloudPattern, TextureType.Emissive };
			foreach (TextureType type in types)
			{
				resetIfDeviceLost(type);
				LoadMip(type, targetWidth);
			}

			return ColorTexture != null;
		}

		public bool EnsureHeightLoaded(int targetWidth)
		{
			resetIfDeviceLost(TextureType.Height);
			LoadMip(TextureType.Height, targetWidth);
			return HeightTexture != null;
		}

		public bool EnsureBiomeLoaded()  // Biome map R8 and smaller - no need to downscale
		{
			if (scaledTextures[(int)TextureType.Biome] != null)
			{
				return scaledTextures[(int)TextureType.Biome] != null;
			}

			BuildBiomeTexture();
			return BiomeTexture != null;
		}

		// Load / upgrade the texture type up to the available MaxTextureSize. Utilize mip levels if available
		private void LoadMip(TextureType type, int targetWidth)
		{
			int slot = (int)type;
			CPUTexture2D memtex = memoryMappedTextures[slot];
			Texture tex = scaledTextures[slot];
			TextureFormat srcFormat = TextureFormat.ARGB32;
			int loadedMip = scaledTextureMipLevels[slot];

			float start = Time.realtimeSinceStartup;
			int width = 0;
			int height = 0;
			bool blitTexture = true;
			int newMipLevel = -1;   // what scaledTextureMipLevels holds once this call's copy is in place (-1: a ScaledSpace copy, governed by width alone)
			Texture result;
			bool ownsSource = false;   // whether `result` is a texture this handler made (a mapped level), safe to destroy once blitted out

			if (memtex != null && !failedTextures.Contains(type))
			{
				// Aim for ~ two texels per map pixel if possible - bilinear at 1:1 looks soft. Settle for a coarser
				// level than that only when this one costs more than TextureBudget (the zoom map at high magnification
				// lands here, where the fine mips are already small).
				int mip = MipForWidth(memtex, targetWidth * 2);
				while (MipBytes(memtex, mip) > TextureBudget && mip + 1 < memtex.MipCount) { mip += 1; }

				// The width this call would end up holding: the mip's own, or - for a file with no mip chain, where
				// a GPU downscale replaces the base level - the downscale's.
				blitTexture = downscaleSize(memtex, targetWidth, out width, out height);
				int wantWidth = blitTexture ? width : MipWidth(memtex, mip);

				if (tex != null && mip >= loadedMip && wantWidth <= tex.width)
				{
					return;   // already holding this mip or a larger one, at this width or wider
				}

				// The mip level's bytes are a contiguous slice of the mapping - no header parsing, no decompression.
				// A file whose claimed chain runs past what was mapped (a truncated write, a lying dwMipMapCount) is
				// caught here against the mapped length, per level, exactly as SCANddsHeader's range check used to.
				NativeArray<byte> chain = memtex.GetRawTextureData();   // zero-copy view over the mapped bytes; not ours to dispose
				long offset = MipOffset(memtex, mip);
				long length = MipBytes(memtex, mip);

				if (offset + length > chain.Length || length > int.MaxValue)
				{
					throw new InvalidOperationException($"[{body.name}] {type} mip {mip} ({MipWidth(memtex, mip)}x{MipHeight(memtex, mip)} {memtex.Format}) needs bytes "
						+ $"{offset} to {offset + length}, but only {chain.Length} are mapped past the header - "
						+ "the file does not hold the mip chain its header claims");   // serious file corruption: fail loudly rather than hand the GPU garbage
				}

				Texture2D loaded = new Texture2D(MipWidth(memtex, mip), MipHeight(memtex, mip), memtex.Format, false)
				{
					name = $"SCANsat {body.name} {type.ToString().ToLowerInvariant()} mip{mip}",
					wrapModeU = TextureWrapMode.Repeat,   // longitude wraps at the seam
					wrapModeV = TextureWrapMode.Clamp,
					filterMode = FilterMode.Bilinear,
				};

				// One memcpy of just this level's blocks/texels out of the mapping and into GPU memory. KSP runs in
				// gamma colour space, so - as in every SCANsat release before the loader integration - the raw bytes
				// are what the shader samples; a runtime Texture2D has no sRGB/linear flag to set here.
				loaded.LoadRawTextureData(chain.GetSubArray((int)offset, (int)length));
				loaded.Apply(false, true);   // upload, then drop any CPU-side copy: the mapping stays for the next mip

				result = loaded;
				ownsSource = true;   // `loaded` is this handler's own texture
				srcFormat = memtex.Format;
				newMipLevel = mip;
			}
			else if (tex == null && !failedTextures.Contains(type))
			{
				// No memory-mapped file - get ScaledSpace material texture instead. Not ready is not failed: an
				// OnDemand or Parallax body's textures may simply not be paged in yet, and poisoning the slot here
				// kept Visual dark for the rest of the session after one frame before they were (the old handler
				// retried every composite). Ask once for the load, then retry on later composites; a type this
				// body's material does not have at all is dropped quietly - there is nothing to ask for.
				ScaledSpaceSource state = getScaledSpaceTexture(type, out Texture src);
				if (state != ScaledSpaceSource.Ready)
				{
					if (state == ScaledSpaceSource.NotReady)
					{
						RequestPagedScaledSpace();
					}

					return;
				}

				result = src;   // the material's own texture: never destroyed here, only blitted out of

				// Material textures are always Texture2D in practice; format lives there rather than on Texture.

				srcFormat = (src as Texture2D)?.format ?? TextureFormat.ARGB32;
				getDownscaleSize(src.width, src.height, BytesPerPixel(srcFormat), targetWidth, out width, out height);
			}
			else
			{
				return;   // already holding a ScaledSpace copy, and its width is governed by targetWidth alone
			}

			try
			{
				if (blitTexture)  // Resize the texture by blitting to a downscaled render texture
				{
					RenderTextureFormat rtf = GraphicsFormatUtility.GetRenderTextureFormat(GraphicsFormatUtility.GetGraphicsFormat(srcFormat, false));
					RenderTexture rt = new RenderTexture(width, height, 0, rtf)
					{
						name = $"SCANsat {body.name} {type.ToString().ToLowerInvariant()} downscale",
						wrapModeU = TextureWrapMode.Repeat,
						wrapModeV = TextureWrapMode.Clamp,
						filterMode = FilterMode.Bilinear,
						useMipMap = false,
					};
					rt.Create();
					Graphics.Blit(result, rt);

					// The blit's output is what gets kept. `result` is either a texture this handler made - a mapped
					// level whose bytes are now on the GPU, safe to drop once copied out - or the body material's own
					// ScaledSpace texture, which belongs to KSP/Parallax and must not be destroyed from under them.
					// Storing `result` instead of `rt` bound a destroyed (fake-null) object as _ScaledColor/_ScaledNormal:
					// the Visual map's source read as null everywhere and drew nothing at all.
					if (ownsSource)
					{
						destroyTexture(result);
					}

					result = rt;
				}

				destroyTexture(tex);   // the copy being replaced, once its replacement exists
				scaledTextures[slot] = result;
				scaledTextureFormats[slot] = srcFormat;
				scaledTextureMipLevels[slot] = newMipLevel;

				string source = memtex != null ? $"mapped {memtex.Width}x{memtex.Height}, mip {newMipLevel}" : "ScaledSpace";
				SCANUtil.SCANlog($"[{body.name}]: loaded {type} Map from {source} for target width {targetWidth}px in { (Time.realtimeSinceStartup - start) * 1000f:F0} ms.");
			}
			catch (Exception e)
			{
				failSlot(type, $"{type} map could not be uploaded to the GPU");
				Log.Exception(e);
			}
		}

		// CPU Texture Selection
		void GetVisualMapTexturesForBody(out Material material, out string gasRampTextureName, out string colorMapTextureName, out string normalMapTextureName)
		{
			material = null;
			colorMapTextureName = null;
			normalMapTextureName = null;
			gasRampTextureName = null;

			if (body.scaledBody == null)
			{
				return;
			}

			MeshRenderer scaledMesh = body.scaledBody.GetComponent<MeshRenderer>();

			if (scaledMesh == null)
			{
				return;
			}

			material = scaledMesh.sharedMaterial; // TODO: what if there are multiple materials?  do we need to check all of them?
			string shaderName = material.shader.name;

			// Some Gas Giants (eg. Jool) builds their colour maps by looking a cloud PATTERN up in a 1-D
			// gradient. Jool's _CloudColorMap is a 2x4096 ramp of greens - and both patterns are masks:
			//    _CloudPatternTexture keeps one cloud layer in red and another in green,
			//     _DetailCloudPatternTexture is a single-channel BC4 detail that the shader TILES.
			// Hand the shader the un-tiled pattern plus the ramp instead (SCANVisualComposite's _GasGiant branch).
			// Decided by what the material actually has, not by the shader's name, so a stripped or
			// re-shadered gas giant (Kopernicus, planet packs) is judged on its own textures; KSP's
			// low-quality gas giant material has a real _MainTex and falls through to the checks below.
			if (material.HasProperty("_CloudPatternTexture") && material.HasProperty("_CloudColorMap"))
			{
				colorMapTextureName = "_CloudPatternTexture";
				gasRampTextureName = "_CloudColorMap";
			}
			else if (shaderName.Contains("ParallaxScaled") || shaderName.Contains("HapkeScaled"))
			{
				// Parallax unloads an off-screen body's textures as soon as it looks away from them, and its own
				// scaled material is what carries the maps: ask for them back (the shared tail below then finds
				// _BumpMap/_NormalMap on it). Until the first load succeeds this runs per composite, exactly as
				// getVisualSource did before the handler took over ScaledSpace loading.
				SCANparallaxContinued.LoadParallax(body, ref material);
				colorMapTextureName = "_ColorMap";
			}
			else if (material.HasProperty("_ColorMap"))
			{
				colorMapTextureName = "_ColorMap";
			}
			else if (material.HasProperty("_MainTex"))
			{
				colorMapTextureName = "_MainTex";
			}

			if (material.HasProperty("_BumpMap"))
			{
				normalMapTextureName = "_BumpMap";
			}
			else if (material.HasProperty("_NormalMap"))
			{
				normalMapTextureName = "_NormalMap";
			}
		}
		private ScaledSpaceSource getScaledSpaceTexture(TextureType type, out Texture tex)
		{
			tex = null;
			GetVisualMapTexturesForBody(out Material material, out string gasRampTextureName, out string colorMapTextureName, out string normalMapTextureName);

			if (material == null)
			{
				return ScaledSpaceSource.NotReady;   // no scaled mesh or material yet: the scene may still bring one
			}

			bool valid_map = false;
			if (colorMapTextureName != null && type == TextureType.Color)
			{
				tex = material.GetTexture(colorMapTextureName);
				valid_map = true;
			}
			else if (normalMapTextureName != null && type == TextureType.Normal)
			{
				tex = material.GetTexture(normalMapTextureName);
				valid_map = true;
			}
			else if (gasRampTextureName != null && type == TextureType.CloudPattern)
			{
				tex = material.GetTexture(gasRampTextureName);   // gas giants: the gradient ramp stands in for the cloud pattern slot
				valid_map = true;
			}

			if (!valid_map)
			{
				return ScaledSpaceSource.Absent;   // this body's material has no such texture type at all - permanent, and quiet about it
			}

			// A null or 1x1 is the OnDemand placeholder, not a texture: NotReady, so the caller can ask for the
			// load once and retry on later composites rather than losing the slot for good.
			if (tex == null || tex.width <= 1 || tex.height <= 1)
			{
				return ScaledSpaceSource.NotReady;
			}

			return ScaledSpaceSource.Ready;
		}

		// What asking this body's ScaledSpace material for one texture type can answer. Ready hands back a usable
		// texture; NotReady means the slot exists but is empty or still a 1x1 OnDemand placeholder - ask again on
		// a later composite, after RequestPagedScaledSpace has asked for the load; Absent means this body's material
		// has no such texture at all (a non-gas giant has no cloud pattern), which is permanent and quiet.
		private enum ScaledSpaceSource { Ready, NotReady, Absent }
		// Whether this handler has already asked whatever pages ScaledSpace textures in to load this body's. The
		// ask logs and cancels a pending unload, so it is once per release - ReleaseVisual and ReleaseAll clear the
		// flag, and a map reopened after its copies were dropped can ask again. Retrying the read itself stays cheap
		// (a material property check per composite); only this request is one-shot. Parallax bodies are asked for
		// inside GetVisualMapTexturesForBody instead - LoadParallax hands back the material that carries their maps.
		private bool pagingRequested;

		private void RequestPagedScaledSpace()
		{
			if (pagingRequested || body == null)
			{
				return;
			}

			pagingRequested = true;
			SCANkopernicus.LoadOnDemand(body);   // a no-op unless the scaled body carries an OnDemand component
		}

		/// <summary>A RenderTexture downscale loses its contents on a graphics device reset; rebuild it then.</summary>
		void resetIfDeviceLost(TextureType type)
		{
			int i = (int)type;
			Texture tex = scaledTextures[i];
			if (tex is RenderTexture rt && !rt.IsCreated())
			{
				destroyTexture(rt);
				scaledTextures[i] = null;
				scaledTextureMipLevels[i] = -1;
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

		public void Destroy()
		{
			ReleaseAll();
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				// Disposing the handle releases the memory map - and with it the CPUTexture2D that pointed
				// into it. Any GPU texture already copied out of a mapping is independent of it and stays valid.
				if (textureHandles[i] != null)
				{
					textureHandles[i].Dispose();
					textureHandles[i] = null;
				}

				memoryMappedTextures[i] = null;
			}
		}

		public void ReleaseAll()
		{
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				destroyTexture(scaledTextures[i]);
				scaledTextures[i] = null;
				scaledTextureMipLevels[i] = -1;
			}

			retainedHeightGrid = null;   // the grid goes with the handler that published it (see PublishCpuElevation)

			// The CPU-sampled PQS elevation map and any build in flight go with the session too. Its PQS claim,
			// if a build was mid-flight, is dropped here rather than released: SCANcontroller.OnDestroy unloads
			// every data-body PQS afterwards anyway (the same catch-all generateHeightMap's builds rely on).
			if (pqsElevationTexture != null)
			{
				destroyTexture(pqsElevationTexture);
				pqsElevationTexture = null;
			}

			pqsElevationSamples = null;
			pqsBuilding = pqsFailed = false;
			pqsWidth = pqsHeight = pqsRow = pqsCol = 0;
			haveWidth = 0;
			haveMin = haveRange = 0f;

			pagingRequested = false;

			failedTextures.Clear();
		}

		// Release the visual, normal, emissivity and cloud maps
		public void ReleaseVisual()
		{
			pagingRequested = false;   // a map reopened after this drop may need the paging ask again
			TextureType[] types = { TextureType.Color, TextureType.Normal, TextureType.CloudPattern, TextureType.Emissive };
			foreach (TextureType type in types)
			{
				int i = (int)type;
				destroyTexture(scaledTextures[i]);
				scaledTextures[i] = null;
				scaledTextureMipLevels[i] = -1;

				// Memory mapped textures do not take up resources, so leave in place in case another map is desired.
			}
		}

		public void ReleaseHeight()
		{
			int i = (int)TextureType.Height;
			destroyTexture(scaledTextures[i]);
			scaledTextures[i] = null;
			scaledTextureMipLevels[i] = -1;

			retainedHeightGrid = null;   // the grid goes with the handler that published it (see PublishCpuElevation)

			// The CPU-sampled PQS elevation map and any build in flight go with the session too. Its PQS claim,
			// if a build was mid-flight, is dropped here rather than released: SCANcontroller.OnDestroy unloads
			// every data-body PQS afterwards anyway (the same catch-all generateHeightMap's builds rely on).
			if (pqsElevationTexture != null)
			{
				destroyTexture(pqsElevationTexture);
				pqsElevationTexture = null;
			}

			pqsElevationSamples = null;
			pqsBuilding = pqsFailed = false;
			pqsWidth = pqsHeight = pqsRow = pqsCol = 0;
			haveWidth = 0;
			haveMin = haveRange = 0f;
		}

		public void ReleaseBiome()
		{
			int i = (int)TextureType.Biome;
			destroyTexture(scaledTextures[i]);
			scaledTextures[i] = null;
			scaledTextureMipLevels[i] = -1;
		}

		/* ---- Retained CPU elevation grid -------------------------------------------------
		 *
		 * A completed geographic height cache (SCANmap's big_heightmap) handed over by the Altimetry/Slope pass
		 * that sampled it, so a later map of this body at exactly the same size seeds from it instead of re-sampling
		 * the globe (see SCANmap.PublishRetainedHeight / TrySeedRetainedHeight). Held by reference and mutated in
		 * place by whoever seeded from it: the zero "unsampled" sentinel survives, so coverage growth since
		 * publication is picked up per pixel either way. One grid per handler - the last completed pass wins - and
		 * it goes with Release() like everything else this body owns.
		 */

		/// <summary>Retain a completed geographic elevation grid for later maps at exactly width x height.</summary>
		internal void PublishCpuElevation(float[,] grid, int width, int height)
		{
			if (grid == null || grid.GetLength(0) != width || grid.GetLength(1) != height)
			{
				return;
			}

			retainedHeightGrid = grid;
			SCANUtil.SCANdebugLog("[{0}] retained CPU elevation grid {1}x{2} for later maps at this size", body.bodyName, width, height);
		}

		/// <summary>The retained grid when this handler holds one at exactly width x height; false otherwise.</summary>
		internal bool TryGetCpuElevation(int width, int height, out float[,] grid)
		{
			grid = retainedHeightGrid;
			return grid != null && grid.GetLength(0) == width && grid.GetLength(1) == height;
		}

		/* ---- CPU-sampled PQS elevation (R16) ------------------------------------------------
		 *
		 * A body with no SCANSAT_BODY_TEXTURES heightMap still gets an underfill source shaped exactly like a
		 * memory-mapped Height DDS would resolve to: an R16 equirect map, row 0 at the south pole and column 0
		 * at 90 E with longitude decreasing westward (the KSP planet-pack layout SCANVisualComposite's
		 * heightCoords reads), every texel normalised 0..1 over one terrain span so the shader decodes it
		 * through _TerrainMin / _TerrainRange exactly as it does a shipped Height file. The samples come from
		 * the body's PQS - the same GetSurfaceHeight call SCANUtil.getElevation makes, minus its per-sample
		 * rounding - so this is accurate terrain, not the approximated DDS: it just costs sampling time.
		 *
		 * That cost is why the build is queued rather than done on ask: RequestPqsElevation picks the size and
		 * claims PQS, then SCANcontroller.pumpPqsElevation feeds rows to PumpPqsElevation a frame-slice at a
		 * time under the same shared CPU budget the map builds use (SCANmap.claimBuildBudget), so a globe of
		 * samples spreads over as many frames as it needs and no single frame stalls on it. The cursor is per
		 * row AND column, so even one very wide row never makes a long frame. A completed map keeps serving
		 * while a larger one builds (the mip rule's grow-only semantics); the old texture dies at completion.
		 */

		private Texture2D pqsElevationTexture;   // the held build: newest COMPLETED map, or null before the first finishes
		private ushort[] pqsElevationSamples;    // staging buffer for the build in flight - row 0 = south pole (v = 0), as Unity's raw data lays out
		private int pqsWidth, pqsHeight;         // size of the build in flight
		private int pqsRow, pqsCol;              // its cursor: the next texel to sample
		private float pqsMin, pqsRange;          // the span the build in flight encodes over (metres)
		private bool pqsBuilding, pqsFailed;     // failed: no PQS or no R16 support - never ask again this session
		private float pqsRequestedAt;            // when the build in flight was requested, for its completion log

		// What the held texture is: its width and encoded span, valid while pqsElevationTexture != null. A request
		// at the same size and span (the common case - one body, one terrain config) is a no-op; anything finer or
		// differently scaled queues a rebuild that replaces it on completion.
		private int haveWidth;
		private float haveMin, haveRange;

		/// <summary>The completed CPU-sampled PQS elevation map, or null while none has finished (or the body cannot have one).</summary>
		public Texture2D PqsElevationTexture
		{
			get { return pqsElevationTexture; }
		}

		/// <summary>A build is queued and waiting on SCANcontroller.pumpPqsElevation.</summary>
		public bool PqsElevationPending
		{
			get { return pqsBuilding; }
		}

		/// <summary>Queue this body's PQS elevation map at the size a memory-mapped Height file would load for
		/// targetWidth pixels across 360 degrees - two texels per map pixel, MipForWidth's rule - capped by the
		/// device's MaxTextureSize, equirect 2:1. Idempotent: a no-op while one is building, once failed for good,
		/// or when the held map already covers this size at this span. terrainMin/terrainRange are the metres the
		/// texels normalise over - pass the same span the consumer will decode with (_TerrainMin / _TerrainRange).</summary>
		public void RequestPqsElevation(int targetWidth, float terrainMin, float terrainRange)
		{
			if (body == null || pqsBuilding || pqsFailed)
			{
				return;
			}

			if (!SCANUtil.isValidPQSTerrain(body))
			{
				pqsFailed = true;   // gas giants and every other PQS-less body: nothing to sample, say so once
				return;
			}

			if (!SystemInfo.SupportsTextureFormat(TextureFormat.R16))
			{
				Log.Error($"[{body.bodyName}] device has no R16 support - no CPU-sampled PQS elevation map");
				pqsFailed = true;
				return;
			}

			int maxSide = SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : 2048;
			int want = Mathf.Min(Mathf.Max(64, targetWidth * 2), maxSide);

			if (pqsElevationTexture != null && haveWidth >= want
				&& terrainMin == haveMin && terrainRange == haveRange)
			{
				return;   // already holding this fine, at this span
			}

			pqsWidth = want;
			pqsHeight = Mathf.Max(1, want / 2);
			pqsMin = terrainMin;
			pqsRange = terrainRange > 0f ? terrainRange : 1f;
			pqsElevationSamples = new ushort[pqsWidth * pqsHeight];   // zeros: an elevation below the span's floor encodes as 0, like a shipped Height DDS clamps
			pqsRow = pqsCol = 0;
			pqsBuilding = true;
			pqsRequestedAt = Time.realtimeSinceStartup;

			// PQS must be resident to sample it - the same refcounted Data claim SCANdata.generateHeightMap takes.
			if (SCANcontroller.controller != null)
			{
				SCANcontroller.controller.loadPQS(body);
			}

			string replacing = pqsElevationTexture != null ? $" (replacing {pqsElevationTexture.width}px at span [{haveMin:F0}, +{haveRange:F0}])" : "";
			SCANUtil.SCANlog($"[{body.bodyName}] sampling PQS elevation into a {pqsWidth}x{pqsHeight} R16 map over [{terrainMin:F0}, +{terrainRange:F0}] m, queued across frames{replacing}");
		}

		/// <summary>Sample the build in flight until deadlineTicks (a System.Diagnostics.Stopwatch timestamp),
		/// resuming mid-row where it stopped. Always takes at least one 256-column chunk so a starling budget can
		/// never stall the queue; completes the map - uploads the R16 texture, releases the PQS claim - on the last row.</summary>
		internal void PumpPqsElevation(long deadlineTicks)
		{
			if (!pqsBuilding || pqsElevationSamples == null)
			{
				return;
			}

			PQS controller = body != null ? body.pqsController : null;

			if (controller == null)
			{
				FailPqsElevation("the body's PQS went away mid-build");   // scene change under a queued build: drop it, not crash the pump
				return;
			}

			double radius = controller.radius;
			int rowStride = pqsWidth;

			while (pqsRow < pqsHeight)
			{
				// Row y is latitude -90 + 180 * (y + 0.5) / height: row 0 straddles the south pole, as v = 0 does.
				double rlat = Mathf.Deg2Rad * (-90.0 + 180.0 * (pqsRow + 0.5) / pqsHeight);
				double cosLat = Math.Cos(rlat), sinLat = Math.Sin(rlat);

				for (; pqsCol < pqsWidth; pqsCol++)
				{
					// heightCoords' layout: column 0 at 90 E, longitude decreasing westward (SCANVisualComposite).
					double rlon = Mathf.Deg2Rad * (90.0 - 360.0 * (pqsCol + 0.5) / pqsWidth);
					Vector3d dir = new Vector3d(cosLat * Math.Cos(rlon), sinLat, cosLat * Math.Sin(rlon));

					float elev;

					try
					{
						elev = (float)(controller.GetSurfaceHeight(dir) - radius);
					}
					catch (Exception e)
					{
						// generateHeightMap probes one sample before it starts for the same reason: a body whose
						// PQS throws under sampling must not take the pump - and with it every frame - down.
						FailPqsElevation($"GetSurfaceHeight threw at lon {90.0 - 360.0 * (pqsCol + 0.5) / pqsWidth:F1}, lat {-90.0 + 180.0 * (pqsRow + 0.5) / pqsHeight:F1} - {e.Message}");
						return;
					}

					// Normalised 0..1 over one terrain span, as a shipped Height DDS is: the shader decodes _TerrainMin + v * _TerrainRange.
					// (Dividing by the range twice here - once in the fraction, once in the scale - collapsed every sample onto the span's minimum.)
					pqsElevationSamples[pqsRow * rowStride + pqsCol] = (ushort)(Mathf.Clamp01((elev - pqsMin) / pqsRange) * 65535f + 0.5f);

					// Budget check every 256 columns, and never before a chunk is done: one wide row splits across
					// pumps rather than making a long frame of itself.
					if ((pqsCol & 0xFF) == 0xFF && System.Diagnostics.Stopwatch.GetTimestamp() >= deadlineTicks)
					{
						return;
					}
				}

				pqsRow++;
				pqsCol = 0;
			}

			CompletePqsElevation();
		}

		// Give up on the build in flight: drop its samples and its PQS claim, log once, never ask again this session.
		private void FailPqsElevation(string reason)
		{
			pqsBuilding = false;
			pqsFailed = true;
			pqsElevationSamples = null;

			if (SCANcontroller.controller != null && body != null)
			{
				SCANcontroller.controller.unloadPQS(body);   // the Data claim RequestPqsElevation took, given back
			}

			Log.Error($"[{(body != null ? body.bodyName : "?")}] CPU-sampled PQS elevation build abandoned: {reason}");
		}

		private void CompletePqsElevation()
		{
			pqsBuilding = false;

			try
			{
				Texture2D tex = new Texture2D(pqsWidth, pqsHeight, TextureFormat.R16, false, true)
				{
					name = $"SCANsat {body.name} PQS elevation",
					wrapModeU = TextureWrapMode.Repeat,   // longitude wraps at the seam, as every other source here does
					wrapModeV = TextureWrapMode.Clamp,
					filterMode = FilterMode.Bilinear,
				};

				// R16 texels are little-endian on every platform Unity runs here, so the staging buffer's bytes
				// are the texture's bytes as-is (this Unity version's LoadRawTextureData takes byte[] only).
				byte[] raw = new byte[pqsElevationSamples.Length * 2];
				Buffer.BlockCopy(pqsElevationSamples, 0, raw, 0, raw.Length);
				tex.LoadRawTextureData(raw);
				tex.Apply(false, true);   // upload, then drop the CPU-side copy - the samples' only other use is gone

				pqsElevationSamples = null;
				haveWidth = pqsWidth;
				haveMin = pqsMin;
				haveRange = pqsRange;

				if (pqsElevationTexture != null)
				{
					destroyTexture(pqsElevationTexture);   // the map this replaces: only now is it safe to drop
				}

				pqsElevationTexture = tex;
				SCANUtil.SCANlog($"[{body.bodyName}] PQS elevation map completed: {pqsWidth}x{pqsHeight} R16, uploaded in {(Time.realtimeSinceStartup - pqsRequestedAt) * 1000f:F0} ms since the request");
			}
			catch (Exception e)
			{
				pqsFailed = true;
				pqsElevationSamples = null;
				failSlot(TextureType.Height, $"CPU-sampled PQS elevation map could not be uploaded for {body.name}");
				Log.Exception(e);
			}
			finally
			{
				if (SCANcontroller.controller != null)
				{
					SCANcontroller.controller.unloadPQS(body);   // the Data claim RequestPqsElevation took; refcounted, so an open map's own claim stands
				}
			}
		}

		// Whether this body can have the _BiomeMap GPU texture at all - BuildBiomeTexture's acceptance, answerable
		// without building it. gpuNoData asks per reset and per composite: reading the handler's BiomeTexture there
		// both threw through GetTextures' null (VisibleMapsActive off) and answered "no data" for a fresh pass whose
		// texture simply had not been built yet, which skipped that pass's build setup entirely.
		internal static bool HasBiomeMapSource(CelestialBody b)
		{
			if (b == null || mapData == null || !SystemInfo.SupportsTextureFormat(TextureFormat.R8))
			{
				return false;
			}

			CBAttributeMapSO map = b.BiomeMap;
			return map != null && map.GetType().FullName == "Kopernicus.Components.KopernicusCBAttributeMapSO"
				&& map.Attributes != null && map.Attributes.Length <= 256;
		}

		/// <summary>The biome grid's raw CPU bytes - the same single-byte-per-cell layout _BiomeMap is copied from,
		/// column 0 at 90 E with longitude decreasing westward and row 0 the south pole - for BiomesInView's scan of
		/// the map's own pixels. False when the body has no such grid (see HasBiomeMapSource) or its shape is not a
		/// plain one-byte-per-cell one.</summary>
		internal static bool TryGetBiomeGrid(CelestialBody b, out byte[] data, out int width, out int height)
		{
			data = null;
			width = 0;
			height = 0;

			if (!HasBiomeMapSource(b))
			{
				return false;
			}

			CBAttributeMapSO map = b.BiomeMap;
			try
			{
				byte[] bytes = mapData.GetValue(map) as byte[];
				int w = (int)mapWidth.GetValue(map), h = (int)mapHeight.GetValue(map);
				if (bytes == null || w <= 0 || h <= 0 || (int)mapBpp.GetValue(map) != 1 || (int)mapRowWidth.GetValue(map) != w || bytes.Length < w * h)
				{
					return false;
				}

				data = bytes;
				width = w;
				height = h;
				return true;
			}
			catch (Exception e)
			{
				Log.Exception(e);   // a pack that changed its map layout: quiet for the legend, loud in the log
				return false;
			}
		}

		private void BuildBiomeTexture()
		{
			if (failedTextures.Contains(TextureType.Biome) || scaledTextures[(int)TextureType.Biome] != null)
			{
				return;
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
						NativeArray<byte> raw = tex.GetRawTextureData<byte>();
						NativeArray<byte>.Copy(data, raw, w * h);
						tex.Apply(false, true);

						scaledTextures[(int)TextureType.Biome] = tex;
						scaledTextureFormats[(int)TextureType.Biome] = tex.format;
						SCANUtil.SCANlog("[{0}] biome map on the GPU: {1}x{2}, {3} biomes", body.bodyName, w, h, map.Attributes.Length);
					}
				}
			}
			catch (Exception e)
			{
				Log.Exception(e);
				failSlot(TextureType.Biome, $"biome map could not be built for {body.name}");
				if (tex != null) { destroyTexture(tex); }
			}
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
