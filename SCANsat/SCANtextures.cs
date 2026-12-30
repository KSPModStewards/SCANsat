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

	public class TextureAtlas
	{
		public static string gameData = Directory.GetParent(KSPUtil.ApplicationRootPath).FullName.Replace("\\", "/") + "/GameData/";

		private Dictionary<CelestialBody, SCANtextures> bodyTextures = new Dictionary<CelestialBody, SCANtextures>();

		public TextureAtlas()
		{
			foreach (CelestialBody body in FlightGlobals.Bodies)
			{
				ConfigNode bodyNode = null;
				foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("SCANSAT_BODY_TEXTURES"))
				{
					if (node.GetValue("name") == body.name)
					{
						bodyNode = node;
						SCANUtil.SCANlog($"[{body.name}] SCANSAT_BODY_TEXTURES config detected.");
						break;
					}
				}
				bodyTextures.Add(body, new SCANtextures(body, bodyNode, gameData));
			}
		}
	}

	/// <summary>
	/// Per-body Visual-map texture sources. If body has a SCANSAT_BODY_TEXTURES node, textures are memory-mapped
	/// through KSPTextureLoader's CPU-texture, otherwise fall back to ScaledSpace material textures.
	/// </summary>
	public class SCANtextures
	{
		public CelestialBody body;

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

		public SCANtextures(CelestialBody b, ConfigNode node, string gameDataFolder)
		{
			body = b;

			// Allow cfg definitions for custom planet packs: all paths relative to GameData.
			if (node != null) {
				if (node.GetValue("name") != b.name)
				{
					throw new FormatException($"Cannot assign {node.GetValue("name")} to CelestialBody {b.name}");
				}
				MapTextures(node, gameDataFolder);
			}
		}

		/* Resolve texture paths */
		private bool resolve(TextureType textype, string gameDataFolder, string cfgPath)
		{
			if (string.IsNullOrEmpty(cfgPath))
			{
				return false;
			}

			cfgPath = cfgPath.Replace("\\", "/");
			string path = gameDataFolder + cfgPath;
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

		private void MapTextures(ConfigNode node, string gameDataFolder)
		{
			string addedMaps = "";
			if (resolve(TextureType.Color, gameDataFolder, node.GetValue("colorMap"))) { addedMaps += "Color, "; }
			if (resolve(TextureType.Height, gameDataFolder, node.GetValue("heightMap"))) { addedMaps += "Height, "; }
			if (resolve(TextureType.Normal, gameDataFolder, node.GetValue("normalMap"))) { addedMaps += "Normal, "; }
			if (resolve(TextureType.Emissive, gameDataFolder, node.GetValue("emissiveMap"))) { addedMaps += "Emissive, "; }
			if (resolve(TextureType.CloudPattern, gameDataFolder, node.GetValue("cloudPatternMap"))) { addedMaps += "Cloud Pattern, "; }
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
				return scaledTextures[(int)TextureType.Biome];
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
				srcFormat = memtex.Format;
				newMipLevel = mip;
			}
			else if (tex == null && !failedTextures.Contains(type))
			{
				// No memory-mapped file - get ScaledSpace material texture instead
				if (!getScaledSpaceTexture(type, out Texture src) || src == null)
				{
					failSlot(type, $"has no ScaledSpace {type.ToString().ToLowerInvariant()} texture.");
					return;   // nothing serves this type at all, or the material only holds a 1x1 OnDemand placeholder
				}

				// Material textures are always Texture2D in practice; format lives there rather than on Texture.
				result = src;
				srcFormat = (src as Texture2D)?.format ?? TextureFormat.ARGB32;
				getDownscaleSize(src.width, src.height, BytesPerPixel(srcFormat), targetWidth, out width, out height);
			}
			else
			{
				return;   // already holding a ScaledSpace copy, and its width is governed by targetWidth alone
			}

			try
			{
				destroyTexture(tex);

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
					destroyTexture(result);
				}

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
		internal bool getScaledSpaceTexture(TextureType type, out Texture tex)
		{
			tex = null;
			GetVisualMapTexturesForBody(out Material material, out string gasRampTextureName, out string colorMapTextureName, out string normalMapTextureName);

			if (material == null)
			{
				return false;
			}

			bool valid_map = false;
			if (colorMapTextureName != null && type == TextureType.Color)
			{
				tex = material.GetTexture(colorMapTextureName);
				valid_map = true;
			}

			if (normalMapTextureName != null && type == TextureType.Normal)
			{
				tex = material.GetTexture(normalMapTextureName);
				valid_map = true;
			}

			// Non-null only for a gas giant, whose "colour map" is a cloud pattern (see
			// GetVisualMapTexturesForBody): the gradient the composite looks that pattern up in.
			if (gasRampTextureName != null && type == TextureType.CloudPattern)
			{
				tex = material.GetTexture(gasRampTextureName);
				valid_map = true;
			}

			if (valid_map)
			{
				// The property existing says nothing about the texture being loaded: an OnDemand body whose
				// ScaledSpace has not been paged in (or already unloaded again) reads null or a 1x1 placeholder.
				return tex != null && tex.width > 1 && tex.height > 1;
			}

			return false;
		}

		/// <summary>A RenderTexture downscale loses its contents on a graphics device reset; rebuild it then.</summary>
		private void resetIfDeviceLost(TextureType type)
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

		public void ReleaseAll()
		{
			for (int i = 0; i < (int)TextureType.Total; i++)
			{
				destroyTexture(scaledTextures[i]);
				scaledTextures[i] = null;
				scaledTextureMipLevels[i] = -1;

				// Disposing the handle releases the memory map - and with it the CPUTexture2D that pointed
				// into it. Any GPU texture already copied out of a mapping is independent of it and stays valid.
				if (textureHandles[i] != null)
				{
					textureHandles[i].Dispose();
					textureHandles[i] = null;
				}

				memoryMappedTextures[i] = null;
			}

			retainedHeightGrid = null;   // the grid goes with the handler that published it (see PublishCpuElevation)

			failedTextures.Clear();
		}

		// Release the visual, normal, emissivity and cloud maps
		public void ReleaseVisual()
		{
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

		/* ---- Biome maps ------------------------------------------------------------------
		 *
		 * Not files and not per-body Visual sources: the Kopernicus BiomeMap a data map's biome/height passes
		 * samples, built once for this body on first ask. EnsureBiomeTexture caches it in this handler and - because
		 * handlers are released while another map may still be showing the body - in the session table above, which
		 * ReleaseBiomeTextures frees with the scene (SCANcontroller calls it on teardown).
		 */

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
