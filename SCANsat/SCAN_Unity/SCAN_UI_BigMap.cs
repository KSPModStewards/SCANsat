#region license
/* 
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * SCAN_UI_BigMap - UI control object for SCANsat big map
 * 
 * Copyright (c)2014 David Grandy <david.grandy@gmail.com>;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;
using SCANsat.SCAN_Toolbar;
using SCANsat.Unity.Interfaces;
using SCANsat.Unity;
using SCANsat.Unity.Unity;
using SCANsat.SCAN_Data;
using SCANsat.SCAN_Map;
using SCANsat.SCAN_UI.UI_Framework;
using Contracts;
using KSP.UI;
using KSP.Localization;
using FinePrint;
using FinePrint.Utilities;
using palette = SCANsat.SCAN_UI.UI_Framework.SCANcolorUtil;
using KSPAchievements;

namespace SCANsat.SCAN_Unity
{
	public class SCAN_UI_BigMap : ISCAN_BigMap
	{
		//private const string HI = "HI ";
		//private const string LO = "LO ";
		//private const string MULTI = "MULTI";

		private bool _isVisible;

		private static SCANmap bigmap;
		private static CelestialBody body;
		private SCANdata data;
		private Vessel vessel;
		private bool updateMap;
		private bool legendStale;   // a pass ran since the legend was drawn: the biome legend lists what the finished pass shows
		private List<CBAttributeMapSO.MapAttribute> biomes = new List<CBAttributeMapSO.MapAttribute>();
		private StringBuilder infoString = new StringBuilder();
		private System.Random gen;
		private bool _inputLock;
		private const string controlLock = "SCANsatBig";
		private byte scanStatus;

		private SCANresourceGlobal currentResource;
		private List<SCANresourceGlobal> resources;

		private List<Vessel> mapFlags = new List<Vessel>();

		private SCAN_BigMap uiElement;

		private const int orbitSteps = 80;
		private List<SimpleLabelInfo> orbitLabels = new List<SimpleLabelInfo>();
		private Dictionary<string, MapLabelInfo> orbitMapLabels = new Dictionary<string, MapLabelInfo>();
		private const string Aplabel = "Ap";
		private const string Pelabel = "Pe";
		private const string Escapelabel = "Escape";
		private const string Encounterlabel = "Encounter";
		private const string Manlabel = "Man";
		private const string ManAplabel = "ManAp";
		private const string ManPelabel = "ManPe";
		private const string ManEscapelabel = "ManEscape";
		private const string ManEncounterlabel = "ManEncounter";

		private static Texture2D eqMap;
		private static bool[] eq_an;
		private static bool[] eq_dn;
		private static Color32[] eq_pix;
		private const int eq_height = 20;
		private const int eq_count = 100;
		private const int eq_update = 4;
		private int eq_timer;
		private Color32 c_dn = palette.CB_orange;
		private Color32 c_an = palette.CB_skyBlue;
		private Texture2D clearMap;
		private Texture2D gridMap;   // the graticule for the UI's grid layer, rendered by SCANmap.renderGrid
		private Vector2 gridPixelSize;   // the map's on-screen size the grid was last rendered for
		private Vector2 gridPendingSize;   // the size seen last frame, waiting to hold still before a re-render
		private int gridDeferredFrames;    // frames the layer has been clear waiting for that
		private const int GridSettleLimit = 30;   // render anyway after this many, so a size that never quite stops moving still gets a grid
		private bool clearMapSet;


		private Texture2D resourceLegend;
		private const int RESOURCELEGENDWIDTH = 90;

		private static SCAN_UI_BigMap instance;

		public static SCAN_UI_BigMap Instance
		{
			get { return instance; }
		}

		public static CelestialBody Body
		{
			get { return body; }
		}

		public SCAN_UI_BigMap()
		{
			instance = this;

			resources = SCANcontroller.setLoadedResourceList();

			GameEvents.onVesselChange.Add(vesselChange);
			GameEvents.onVesselWasModified.Add(vesselChange);
			GameEvents.onVesselSOIChanged.Add(soiChange);

			gen = new System.Random(Environment.TickCount.GetHashCode());

			initializeMap();

			if (HighLogic.LoadedSceneIsFlight && SCANcontroller.controller.bigMapVisible)
			{
				if (WaypointToggle)
				{
					SCANcontroller.controller.StartCoroutine(WaitForWaypoints());
				}
				else
				{
					Open();
				}
			}
		}

		private IEnumerator WaitForWaypoints()
		{
			while (!ContractSystem.loaded)
			{
				yield return null;
			}

			Open();
		}

		bool vesselChanged = false;

		private void vesselChange(Vessel V)
		{
			vessel = FlightGlobals.ActiveVessel;

			if (!_isVisible)
			{
				return;
			}

			vesselChanged = true;
		}

		private void soiChange(GameEvents.HostedFromToAction<Vessel, CelestialBody> action)
		{
			if (!_isVisible)
			{
				return;
			}

			RefreshIcons();

			updateMap = true;
		}

		public void Open()
		{
			if (uiElement != null)
			{
				uiElement.gameObject.SetActive(false);
				MonoBehaviour.DestroyImmediate(uiElement.gameObject);
			}

			uiElement = GameObject.Instantiate(SCAN_UI_Loader.BigMapPrefab).GetComponent<SCAN_BigMap>();

			if (uiElement == null)
			{
				return;
			}

			uiElement.transform.SetParent(UIMasterController.Instance.dialogCanvas.transform, false);

			// Hold a control lock while the cursor is over this window so game controls do not fall through it.
			SCAN_InputLocks.AttachWindow(uiElement.gameObject);

			_isVisible = true;

			if (OrbitToggle && ShowOrbit)
			{
				Orbit o = vessel.orbit;

				orbitLabels.Clear();

				for (int i = 0; i < orbitSteps * 3; i++)
				{
					orbitLabels.Add(new SimpleLabelInfo(10, SCAN_UI_Loader.PlanetIcon));
				}

				if (!vessel.LandedOrSplashed)
				{
					UpdateOrbitIcons(o);
				}
			}

			uiElement.setMap(this);

			SetGridLines();

			SetTitle();

			uiElement.UpdateEQMapTexture(clearMap);
			clearMapSet = true;

			updateMap = true;

			if (HighLogic.LoadedSceneIsFlight)
			{
				SCANcontroller.controller.bigMapVisible = true;
			}

			if (SCAN_Settings_Config.Instance.StockToolbar)
			{
				if (HighLogic.LoadedSceneIsFlight)
				{
					if (SCAN_Settings_Config.Instance.ToolbarMenu)
					{
						if (SCANappLauncher.Instance != null && SCANappLauncher.Instance.UIElement != null)
						{
							SCANappLauncher.Instance.UIElement.SetBigMapToggle(true);
						}
					}
				}
				else
				{
					if (SCANappLauncher.Instance != null && SCANappLauncher.Instance.SCANAppButton != null)
					{
						SCANappLauncher.Instance.SCANAppButton.SetTrue(false);
					}
				}
			}
		}

		public void Close()
		{
			_isVisible = false;

			// Free the readable ScaledSpace copy on window close (only present if this map was
			// in Visual mode). Without this it would persist for the whole session. The
			// controller's shared-body guard keeps it alive if the zoom map still shows it.
			if (bigmap != null && SCANcontroller.controller != null)
			{
				SCANcontroller.controller.UnloadVisualMapTexture(bigmap.Body, mapSource.BigMap);
				// Also page out the body's OnDemand ScaledSpace (loaded in SCANmap.setBody). Guarded
				// against evicting a body the zoom map still shows; only unloads when this window closes.
				SCANcontroller.controller.unloadOnDemandScaledSpace(bigmap.Body, mapSource.BigMap);
			}

			if (uiElement == null)
			{
				return;
			}

			uiElement.FadeOut();

			if (SCAN_Settings_Config.Instance.StockToolbar)
			{
				if (HighLogic.LoadedSceneIsFlight)
				{
					if (SCAN_Settings_Config.Instance.ToolbarMenu)
					{
						if (SCANappLauncher.Instance != null && SCANappLauncher.Instance.UIElement != null)
						{
							SCANappLauncher.Instance.UIElement.SetBigMapToggle(false);
						}
					}
				}
				else
				{
					if (SCANappLauncher.Instance != null && SCANappLauncher.Instance.SCANAppButton != null)
					{
						SCANappLauncher.Instance.SCANAppButton.SetFalse(false);
					}
				}
			}

			if (HighLogic.LoadedSceneIsFlight)
			{
				SCANcontroller.controller.bigMapVisible = false;
			}

			uiElement = null;
		}

		public void RefreshIcons()
		{
			if (!_isVisible || uiElement == null)
			{
				return;
			}

			uiElement.RefreshIcons();
		}

		private void initializeMap()
		{
			if (HighLogic.LoadedSceneIsFlight)
			{
				vessel = FlightGlobals.ActiveVessel;
			}

			if (body == null)
			{
				for (int i = FlightGlobals.Bodies.Count - 1; i >= 0; i--)
				{
					CelestialBody b = FlightGlobals.Bodies[i];

					if (b.bodyName != SCANcontroller.controller.bigMapBody)
					{
						continue;
					}

					body = b;
					break;
				}

				if (body == null)
				{
					if (vessel == null)
					{
						body = FlightGlobals.Bodies[1];
					}
					else
					{
						body = vessel.mainBody;
					}
				}
			}

			data = SCANUtil.getData(body);

			if (data == null)
			{
				data = new SCANdata(body);
				SCANcontroller.controller.addToBodyData(body, data);
			}

			if (bigmap == null)
			{
				bigmap = new SCANmap(body, mapSource.BigMap);

				MapProjection p = MapProjection.Rectangular;
				mapType t = mapType.Altimetry;

				try
				{
					p = (MapProjection)Enum.Parse(typeof(MapProjection), SCANcontroller.controller.bigMapProjection, true);
					t = (mapType)Enum.Parse(typeof(mapType), SCANcontroller.controller.bigMapType, true);
				}
				catch (Exception e)
				{
					SCANUtil.SCANlog("Error in parsing map projection and/or type\n{0}", e);

					p = MapProjection.Rectangular;
					t = mapType.Altimetry;
				}

				bigmap.Projection = p;
				bigmap.MType = t;
				bigmap.ResourceActive = SCANcontroller.controller.bigMapResourceOn;
				bigmap.ColorMap = SCANcontroller.controller.bigMapColor;
				bigmap.Terminator = SCANcontroller.controller.bigMapTerminator;

				if (SCAN_Settings_Config.Instance.BigMapWidth % 2 != 0)
				{
					SCAN_Settings_Config.Instance.BigMapWidth += 1;
				}

				bigmap.setWidth(SCAN_Settings_Config.Instance.BigMapWidth);
			}

			bigmap.setBody(body);

			currentResource = AssignResource(SCANcontroller.controller.bigMapResource);

			if (currentResource != null)
			{
				bigmap.Resource = currentResource;
			}

			if (eqMap == null)
			{
				RefreshEQMap();
			}

			AddOrbitMapLabels();

			clearMap = new Texture2D(1, 1, TextureFormat.ARGB32, false);

			clearMap.SetPixel(0, 0, palette.clear);
			clearMap.Apply();

			bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);
		}

		private void AddOrbitMapLabels()
		{
			orbitMapLabels.Add(Aplabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.APMarker,
				pos = new Vector2(),
				baseColor = palette.cb_skyBlue,
				flash = false,
				width = 28,
				show = false
			});

			orbitMapLabels.Add(Pelabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.PEMarker,
				pos = new Vector2(),
				baseColor = palette.cb_skyBlue,
				flash = false,
				width = 28,
				show = false
			});

			orbitMapLabels.Add(Escapelabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.ExitMarker,
				pos = new Vector2(),
				baseColor = palette.cb_skyBlue,
				flash = false,
				width = 26,
				show = false
			});

			orbitMapLabels.Add(Encounterlabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.EncounterMarker,
				pos = new Vector2(),
				baseColor = palette.cb_skyBlue,
				flash = false,
				width = 26,
				show = false
			});

			orbitMapLabels.Add(Manlabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.ManeuverMarker,
				pos = new Vector2(),
				baseColor = palette.cb_reddishPurple,
				flash = false,
				width = 24,
				show = false
			});

			orbitMapLabels.Add(ManEscapelabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.ExitMarker,
				pos = new Vector2(),
				baseColor = palette.cb_reddishPurple,
				flash = false,
				width = 26,
				show = false
			});

			orbitMapLabels.Add(ManEncounterlabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.EncounterMarker,
				pos = new Vector2(),
				baseColor = palette.cb_reddishPurple,
				flash = false,
				width = 26,
				show = false
			});

			orbitMapLabels.Add(ManAplabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.APMarker,
				pos = new Vector2(),
				baseColor = palette.cb_reddishPurple,
				flash = false,
				width = 28,
				show = false
			});

			orbitMapLabels.Add(ManPelabel, new MapLabelInfo()
			{
				label = "",
				image = SCAN_UI_Loader.PEMarker,
				pos = new Vector2(),
				baseColor = palette.cb_reddishPurple,
				flash = false,
				width = 28,
				show = false
			});
		}

		public void OnDestroy()
		{
			GameEvents.onVesselChange.Remove(vesselChange);
			GameEvents.onVesselWasModified.Remove(vesselChange);
			GameEvents.onVesselSOIChanged.Remove(soiChange);

			if (uiElement != null)
			{
				uiElement.gameObject.SetActive(false);
				MonoBehaviour.Destroy(uiElement.gameObject);
			}

			if (resourceLegend != null)
			{
				GameObject.Destroy(resourceLegend);
				resourceLegend = null;
			}

			if (eqMap != null)
			{
				GameObject.Destroy(eqMap);
				eqMap = null;
			}

			if (gridMap != null)
			{
				GameObject.Destroy(gridMap);
				gridMap = null;
			}

			SCANcontroller.controller.unloadPQS(bigmap.Body, mapSource.BigMap);
			// Scene change doesn't call Close(), so free the OnDemand ScaledSpace + this map's Unity
			// objects here too (otherwise the SCANmap is orphaned per scene and leaks its textures/RT).
			SCANcontroller.controller.unloadOnDemandScaledSpace(bigmap.Body, mapSource.BigMap);
			SCANcontroller.controller.UnloadVisualMapTexture(bigmap.Body, mapSource.BigMap);
			bigmap.Destroy();
			SCANUtil.SCANdebugLog("[SCANmem] BigMap OnDestroy texMem={0:F1}MB", UnityEngine.Texture.currentTextureMemory / 1048576f);
		}

		public void SetScale(float scale)
		{
			if (uiElement != null)
			{
				uiElement.SetScale(scale);
			}
		}

		public void ProcessTooltips()
		{
			if (uiElement != null)
			{
				uiElement.ProcessTooltips();
			}
		}

		public void Update()
		{
			if (vesselChanged)
			{
				RefreshIcons();
				vesselChanged = false;
			}

			if (!_isVisible || data == null || bigmap == null)
			{
				return;
			}

			if (uiElement == null)
			{
				return;
			}

			// The grid texture is rendered for the map's on-screen size, and renderGrid does a GPU
			// readback, so it cannot run on every frame of a resize. Watch the size every frame instead
			// - the check is two WorldToScreenPoint calls - and render once it has held still for a
			// frame. The layer is cleared the moment the size stops matching what was rendered, so a
			// grid built for one size is never stretched over another while the layout settles after an
			// open or the window is being dragged.
			if (GridToggle)
			{
				Vector2 px = uiElement.MapPixelSize();

				if ((px - gridPixelSize).sqrMagnitude > 1f)
				{
					if (gridPixelSize != Vector2.zero)
					{
						gridPixelSize = Vector2.zero;
						uiElement.UpdateGridTexture(clearMap);
					}

					if (px.x >= 2f && ((px - gridPendingSize).sqrMagnitude <= 1f || ++gridDeferredFrames > GridSettleLimit))
					{
						renderGridLines();
					}

					gridPendingSize = px;
				}
			}

			if (!bigmap.isMapComplete())
			{
				bigmap.getPartialMap();   // one call per frame; the map generation budget caps what it spends
				legendStale = true;
			}
			else if (legendStale)
			{
				legendStale = false;

				if (bigmap.MType == mapType.Biome)
				{
					uiElement.SetLegends(LegendToggle);
				}
			}

			if (OrbitToggle && ShowOrbit)
			{
				if (vessel != null && vessel.mainBody == body && !vessel.LandedOrSplashed)
				{
					Orbit o = vessel.orbit;

					UpdateOrbitIcons(o);

					if (o.PeA < 0)
					{
						if (!clearMapSet)
						{
							clearMapSet = true;
							uiElement.UpdateEQMapTexture(clearMap);
						}
					}
					else if (clearMapSet)
					{
						clearMapSet = false;
						if (bigmap.Projection != MapProjection.Polar)
						{
							uiElement.UpdateEQMapTexture(eqMap);
						}
					}

					if (eq_timer >= eq_update)
					{
						UpdateEQMap(o);
					}

					eq_timer++;

					if (eq_timer > eq_update)
					{
						eq_timer = 0;
					}
				}
			}

			if (updateMap)
			{
				updateMap = false;
				uiElement.UpdateMapTexture(bigmap.DisplayTexture);

				if (OrbitToggle && ShowOrbit && bigmap.Projection != MapProjection.Polar && vessel.orbit.PeA > 0)
				{
					uiElement.UpdateEQMapTexture(eqMap);
				}
				else
				{
					uiElement.UpdateEQMapTexture(clearMap);
				}
			}
		}

		private void UpdateOrbitIcons(Orbit o)
		{
			double startUT = Planetarium.GetUniversalTime();
			double UT = startUT;
			Color col;

			for (int i = 0; i < orbitSteps * 2; i++)
			{
				SimpleLabelInfo info = orbitLabels[i];

				if (info == null)
				{
					continue;
				}

				int k = i - orbitSteps;

				if (k < 0)
				{
					UT = startUT - (orbitSteps + k) * (o.period / orbitSteps);
				}
				else
				{
					UT = startUT + k * o.period * (1f / orbitSteps);
				}

				if (double.IsNaN(UT))
				{
					info.show = false;
					continue;
				}

				if (UT < o.StartUT && o.StartUT != startUT)
				{
					info.show = false;
					continue;
				}

				if (UT > o.EndUT)
				{
					info.show = false;
					continue;
				}

				if (double.IsNaN(o.getObtAtUT(UT)))
				{
					info.show = false;
					continue;
				}

				Vector3d pos = o.getPositionAtUT(UT);

				double rotation = 0;

				if (body.rotates)
				{
					rotation = (360 * ((UT - startUT) / body.rotationPeriod)) % 360;
				}

				double alt = body.GetAltitude(pos);

				if (alt < 0)
				{
					if (k < 0)
					{
						for (int j = k; j < 0; j++)
						{
							orbitLabels[j + orbitSteps].show = false;
						}

						i = orbitSteps;
						continue;
					}

					for (int j = k; j < orbitSteps; j++)
					{
						orbitLabels[j + orbitSteps].show = false;
					}

					break;
				}

				double lo = body.GetLongitude(pos) - rotation;
				double la = body.GetLatitude(pos);

				double lon = (bigmap.projectLongitude(lo, la) + 180) % 360;
				double lat = (bigmap.projectLatitude(lo, la) + 90) % 180;

				lon = bigmap.scaleLongitude(lon);
				lat = bigmap.scaleLatitude(lat);

				if (lat < 0 || lon < 0 || lat > 180 || lon > 360)
				{
					info.show = false;
					continue;
				}

				lon = lon * bigmap.MapWidth / 360;
				lat = lat * bigmap.MapHeight / 180;

				if (k < 0)
				{
					col = palette.cb_orange;
				}
				else
				{
					if (body.atmosphere && body.atmosphereDepth >= alt)
					{
						col = palette.cb_reddishPurple;
					}
					else
					{
						col = palette.cb_skyBlue;
					}
				}

				info.show = true;
				info.color = col;
				info.pos = new Vector2((float)lon, (float)lat);
			}

			MapLabelInfo Ap = orbitMapLabels[Aplabel];

			Vector2 labelPos;

			if (o.ApA > 0 && mapPosAtT(o, o.timeToAp, startUT, out labelPos))
			{
				Ap.show = true;
				Ap.pos = labelPos;
				Ap.label = o.ApA.ToString("N0");
			}
			else
			{
				Ap.show = false;
			}

			orbitMapLabels[Aplabel] = Ap;

			MapLabelInfo Pe = orbitMapLabels[Pelabel];

			if (o.PeA > 0 && mapPosAtT(o, o.timeToPe, startUT, out labelPos))
			{
				Pe.show = true;
				Pe.pos = labelPos;
				Pe.label = o.PeA.ToString("N0");
			}
			else
			{
				Pe.show = false;
			}

			orbitMapLabels[Pelabel] = Pe;

			if (o.patchEndTransition == Orbit.PatchTransitionType.ESCAPE && mapPosAtT(o, o.EndUT, startUT, out labelPos))
			{
				MapLabelInfo Esc = orbitMapLabels[Escapelabel];

				Esc.show = true;
				Esc.pos = labelPos;

				orbitMapLabels[Escapelabel] = Esc;
			}
			else if (o.patchEndTransition == Orbit.PatchTransitionType.ENCOUNTER && mapPosAtT(o, o.EndUT, startUT, out labelPos))
			{
				MapLabelInfo Enc = orbitMapLabels[Encounterlabel];

				Enc.show = true;
				Enc.pos = labelPos;

				orbitMapLabels[Encounterlabel] = Enc;
			}
			else
			{
				MapLabelInfo Esc = orbitMapLabels[Escapelabel];
				Esc.show = false;
				orbitMapLabels[Escapelabel] = Esc;

				MapLabelInfo Enc = orbitMapLabels[Encounterlabel];
				Enc.show = false;
				orbitMapLabels[Encounterlabel] = Enc;
			}

			if (vessel.patchedConicSolver != null)
			{
				if (vessel.patchedConicSolver.maneuverNodes.Count > 0)
				{
					ManeuverNode n = vessel.patchedConicSolver.maneuverNodes[0];

					if (n.patch == o && n.nextPatch != null && n.nextPatch.activePatch && n.UT > startUT - o.period && mapPosAtT(o, n.UT - startUT, startUT, out labelPos))
					{
						MapLabelInfo Man = orbitMapLabels[Manlabel];

						Man.show = true;
						Man.pos = labelPos;

						orbitMapLabels[Manlabel] = Man;

						Orbit next = n.nextPatch;

						for (int i = 0; i < orbitSteps; i++)
						{
							SimpleLabelInfo info = orbitLabels[orbitSteps * 2 + i];

							double T = n.UT - startUT + i * next.period / orbitSteps;

							if (T + startUT > next.EndUT)
							{
								for (int j = i; j < orbitSteps; j++)
								{
									orbitLabels[orbitSteps * 2 + j].show = false;
								}

								info.show = false;

								break;
							}

							if (mapPosAtT(next, T, startUT, out labelPos))
							{
								info.color = palette.cb_reddishPurple;
								info.show = true;
								info.pos = labelPos;
							}
							else
							{
								info.show = false;
								continue;
							}
						}

						if (next.patchEndTransition == Orbit.PatchTransitionType.ESCAPE)
						{
							MapLabelInfo ManEsc = orbitMapLabels[ManEscapelabel];

							ManEsc.show = true;
							ManEsc.pos = labelPos;

							orbitMapLabels[ManEscapelabel] = ManEsc;
						}
						else if (next.patchEndTransition == Orbit.PatchTransitionType.ENCOUNTER)
						{
							MapLabelInfo ManEnc = orbitMapLabels[ManEncounterlabel];

							ManEnc.show = true;
							ManEnc.pos = labelPos;

							orbitMapLabels[ManEncounterlabel] = ManEnc;
						}
						else
						{
							MapLabelInfo ManEsc = orbitMapLabels[ManEscapelabel];
							ManEsc.show = false;
							orbitMapLabels[ManEscapelabel] = ManEsc;

							MapLabelInfo ManEnc = orbitMapLabels[ManEncounterlabel];
							ManEnc.show = false;
							orbitMapLabels[ManEncounterlabel] = ManEnc;
						}

						MapLabelInfo ManAp = orbitMapLabels[ManAplabel];

						if (next.timeToAp > 0 && n.UT + next.timeToAp < next.EndUT && mapPosAtT(next, n.UT - startUT + next.timeToAp, startUT, out labelPos))
						{
							ManAp.show = true;
							ManAp.pos = labelPos;
						}
						else
						{
							ManAp.show = false;
						}

						orbitMapLabels[ManAplabel] = ManAp;

						MapLabelInfo ManPe = orbitMapLabels[ManPelabel];

						if (next.timeToPe > 0 && n.UT + next.timeToPe < next.EndUT && mapPosAtT(next, n.UT - startUT + next.timeToPe, startUT, out labelPos))
						{
							ManPe.show = true;
							ManPe.pos = labelPos;
						}
						else
						{
							ManPe.show = false;
						}

						orbitMapLabels[ManPelabel] = ManPe;

					}
					else
					{
						MapLabelInfo Man = orbitMapLabels[Manlabel];
						Man.show = false;
						orbitMapLabels[Manlabel] = Man;

						MapLabelInfo ManEsc = orbitMapLabels[ManEscapelabel];
						ManEsc.show = false;
						orbitMapLabels[ManEscapelabel] = ManEsc;

						MapLabelInfo ManEnc = orbitMapLabels[ManEncounterlabel];
						ManEnc.show = false;
						orbitMapLabels[ManEncounterlabel] = ManEnc;

						MapLabelInfo ManAp = orbitMapLabels[ManAplabel];
						ManAp.show = false;
						orbitMapLabels[ManAplabel] = ManAp;

						MapLabelInfo ManPe = orbitMapLabels[ManPelabel];
						ManPe.show = false;
						orbitMapLabels[ManPelabel] = ManPe;

						for (int i = 0; i < orbitSteps; i++)
						{
							SimpleLabelInfo info = orbitLabels[orbitSteps * 2 + i];
							info.show = false;
						}
					}

				}
				else
				{
					MapLabelInfo Man = orbitMapLabels[Manlabel];
					Man.show = false;
					orbitMapLabels[Manlabel] = Man;

					MapLabelInfo ManEsc = orbitMapLabels[ManEscapelabel];
					ManEsc.show = false;
					orbitMapLabels[ManEscapelabel] = ManEsc;

					MapLabelInfo ManEnc = orbitMapLabels[ManEncounterlabel];
					ManEnc.show = false;
					orbitMapLabels[ManEncounterlabel] = ManEnc;

					MapLabelInfo ManAp = orbitMapLabels[ManAplabel];
					ManAp.show = false;
					orbitMapLabels[ManAplabel] = ManAp;

					MapLabelInfo ManPe = orbitMapLabels[ManPelabel];
					ManPe.show = false;
					orbitMapLabels[ManPelabel] = ManPe;

					for (int i = 0; i < orbitSteps; i++)
					{
						SimpleLabelInfo info = orbitLabels[orbitSteps * 2 + i];
						info.show = false;
					}
				}

			}
		}

		private void UpdateEQMap(Orbit o)
		{
			if (o.PeA < 0)
			{
				return;
			}

			if (bigmap.Projection == MapProjection.Polar)
			{
				return;
			}

			for (int i = eq_an.Length - 1; i >= 0; i--)
			{
				eq_an[i] = false;
				eq_dn[i] = false;
			}

			double startUT = Planetarium.GetUniversalTime();

			double TAAN = 360f - o.argumentOfPeriapsis; // true anomaly at ascending node
			double TADN = (TAAN + 180) % 360;           // true anomaly at descending node
			double MAAN = meanForTrue(TAAN, o.eccentricity);
			double MADN = meanForTrue(TADN, o.eccentricity);
			double tAN = (((MAAN - o.meanAnomaly * Mathf.Rad2Deg + 360) % 360) / 360f * o.period + startUT);
			double tDN = (((MADN - o.meanAnomaly * Mathf.Rad2Deg + 360) % 360) / 360f * o.period + startUT);

			for (int i = 0; i < 100; i++)
			{
				double UTAN = tAN + o.period * i;
				double UTDN = tDN + o.period * i;

				if (double.IsNaN(UTAN) || double.IsNaN(UTDN))
				{
					continue;
				}

				Vector3d pAN = o.getPositionAtUT(UTAN);
				Vector3d pDN = o.getPositionAtUT(UTDN);

				double rotAN = 0;
				double rotDN = 0;

				if (body.rotates)
				{
					rotAN = ((360 * ((UTAN - startUT) / body.rotationPeriod)) % 360);
					rotDN = ((360 * ((UTDN - startUT) / body.rotationPeriod)) % 360);
				}

				double loAN = body.GetLongitude(pAN) - rotAN;
				double loDN = body.GetLongitude(pDN) - rotDN;

				int lonAN = (int)(((bigmap.projectLongitude(loAN, 0) + 180) % 360) * eq_an.Length / 360f);
				int lonDN = (int)(((bigmap.projectLongitude(loDN, 0) + 180) % 360) * eq_dn.Length / 360f);

				if (lonAN >= 0 && lonAN < eq_an.Length)
				{
					eq_an[lonAN] = true;
				}

				if (lonDN >= 0 && lonDN < eq_dn.Length)
				{
					eq_dn[lonDN] = true;
				}
			}

			for (int y = 0; y < eq_height; y++)
			{
				bool down = y < eq_height / 2;
				Color32 lc = palette.Clear;

				for (int x = 0; x < eq_an.Length; x++)
				{
					bool cross;
					Color32 c = palette.Clear;

					if (down)
					{
						cross = eq_dn[x];
					}
					else
					{
						cross = eq_an[x];
					}

					if (cross)
					{
						if (y == 0 || y == eq_height - 1)
						{
							c = palette.Black;
						}
						else
						{
							if (lc.r == palette.Clear.r)
							{
								eq_pix[y * eq_an.Length + x - 1] = palette.Black;
							}

							c = down ? c_dn : c_an;
						}
					}
					else
					{
						if (lc.r != palette.Clear.r && lc.r != palette.Black.r)
						{
							c = palette.Black;
						}
					}

					eq_pix[y * eq_an.Length + x] = c;
					lc = c;
				}
			}

			eqMap.SetPixels32(eq_pix);
			eqMap.Apply();
		}

		private double meanForTrue(double TA, double e)
		{
			TA = TA * Mathf.Deg2Rad;

			double EA = Math.Acos((e + Math.Cos(TA)) / (1 + e * Math.Cos(TA)));

			if (TA > Math.PI)
			{
				EA = 2 * Math.PI - EA;
			}

			double MA = EA - e * Math.Sin(EA);

			// the mean anomaly isn't really an angle, but I'm a simple person
			return MA * Mathf.Rad2Deg;
		}

		private bool mapPosAtT(Orbit o, double dT, double startUT, out Vector2 labelPos)
		{
			labelPos = new Vector2();

			double UT = startUT + dT;

			if (double.IsNaN(UT))
			{
				return false;
			}

			try
			{
				if (double.IsNaN(o.getObtAtUT(UT)))
				{
					return false;
				}

				Vector3d pos = o.getPositionAtUT(UT);
				double rotation = 0;

				if (body.rotates)
				{
					rotation = (360 * (dT / vessel.mainBody.rotationPeriod)) % 360;
				}

				double lo = (body.GetLongitude(pos) - rotation);
				double la = (body.GetLatitude(pos));

				double lon = (bigmap.projectLongitude(lo, la) + 180) % 360;
				double lat = (bigmap.projectLatitude(lo, la) + 90) % 180;

				lat = bigmap.scaleLatitude(lat);
				lon = bigmap.scaleLongitude(lon);

				if (lat < 0 || lon < 0 || lat > 180 || lon > 360)
				{
					return false;
				}

				lon = lon * bigmap.MapWidth / 360;
				lat = lat * bigmap.MapHeight / 180;

				labelPos = new Vector2((float)lon, (float)lat);

				return true;
			}
			catch (Exception)
			{
				return false;
			}
		}

		private void RefreshEQMap()
		{
			if (eqMap == null || eqMap.width != bigmap.MapWidth)
			{
				eqMap = new Texture2D(bigmap.MapWidth, eq_height, TextureFormat.ARGB32, false);
			}

			eq_an = new bool[bigmap.MapWidth];
			eq_dn = new bool[bigmap.MapWidth];
			eq_pix = new Color32[bigmap.MapWidth * eq_height];

			for (int i = eq_pix.Length - 1; i >= 0; i--)
			{
				eq_pix[i] = palette.Clear;
			}

			eqMap.SetPixels32(eq_pix);
			eqMap.Apply();
		}

		/// <summary>
		/// Invalidate the graticule: clear the layer and let Update render it once the map's on-screen
		/// size has settled. Rendering here instead would use whatever size the layout happens to hold
		/// at this instant, and every caller runs before that is final - the open at Startup, a
		/// projection change, the grid toggle, a resize. At open that is the pre-layout size, and the
		/// grid built for it was stretched across the map for the whole 0.3 s fade-in.
		/// </summary>
		private void SetGridLines()
		{
			if (uiElement == null)
			{
				return;
			}

			gridPixelSize = Vector2.zero;
			gridPendingSize = new Vector2(-1f, -1f);   // no match next frame: one settle frame before the render
			gridDeferredFrames = 0;
			uiElement.UpdateGridTexture(clearMap);
		}

		// Same dotted graticule on the same UI layer as before (was the CPU GenerateGridMap), but
		// rendered at the map's on-screen pixel size, so a dot is one screen pixel whatever the window
		// size and UI scale instead of a map texel resampled by the UI. Only Update calls this, and only
		// once the size has stopped moving.
		private void renderGridLines()
		{
			if (uiElement == null || bigmap == null)
			{
				return;
			}

			Vector2 px = uiElement.MapPixelSize();

			if (px.x < 2f)
			{
				gridPixelSize = Vector2.zero;
				uiElement.UpdateGridTexture(clearMap);
				return;
			}

			int w = Mathf.Clamp(Mathf.RoundToInt(px.x), 2, 8192);
			int h = Mathf.Max(1, Mathf.RoundToInt(w * (float)bigmap.MapHeight / bigmap.MapWidth));
			gridPixelSize = px;
			gridDeferredFrames = 0;
			gridMap = bigmap.renderGrid(gridMap, w, h);
			uiElement.UpdateGridTexture(gridMap != null ? gridMap : clearMap);
		}

		public void SetMapSize()
		{
			if (!_isVisible || uiElement == null)
			{
				return;
			}

			uiElement.SetSize(Size);
		}

		private void SetTitle()
		{
			if (uiElement == null || bigmap == null)
			{
				return;
			}

			uiElement.UpdateTitle(string.Format("S.C.A.N. {0} Map of {1}", bigmap.MType, body.displayName.LocalizeBodyName()));
		}

		public string Version
		{
			get { return SCANmainMenuLoader.SCANsatVersion; }
		}

		public string CurrentProjection
		{
			get { return SCANcontroller.controller.bigMapProjection; }
			set
			{
				MapProjection p;

				try
				{
					p = (MapProjection)Enum.Parse(typeof(MapProjection), value, true);

					SCANcontroller.controller.bigMapProjection = value;
					bigmap.Projection = p;

					SetGridLines();

					bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);

					updateMap = true;
				}
				catch (Exception e)
				{
					SCANUtil.SCANlog("Error in parsing map projection type\n{0}", e);
				}
			}
		}

		public string CurrentMapType
		{
			get { return SCANcontroller.controller.bigMapType; }
			set
			{
				mapType t;

				try
				{
					t = (mapType)Enum.Parse(typeof(mapType), value, true);

					SCANcontroller.controller.bigMapType = value;
					bigmap.MType = t;
					bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);
					// DisplayTexture changes object identity between the CPU Texture2D and the GPU
					// Visual RenderTexture across modes. The RawImage is only re-pointed when updateMap
					// is set, so without this a switch out of Visual stays frozen on the stale GPU
					// texture (the CPU path gets away with it by mutating one Texture2D in place).
					updateMap = true;
				}
				catch (Exception e)
				{
					SCANUtil.SCANlog("Error in parsing map type\n{0}", e);
				}

				SetTitle();
			}
		}

		public string CurrentResource
		{
			get { return SCANUtil.displayNameFromResource(SCANcontroller.controller.bigMapResource); }
			set
			{
				SCANcontroller.controller.bigMapResource = SCANUtil.resourceFromDisplayName(value);

				currentResource = AssignResource(SCANcontroller.controller.bigMapResource);

				if (currentResource == null)
				{
					bigmap.Resource = null;
				}
				else
				{
					bigmap.Resource = currentResource;
				}
			}
		}

		private SCANresourceGlobal AssignResource(string resource)
		{
			SCANresourceGlobal r = currentResource;

			if (r == null || r.Name != resource)
			{
				for (int i = resources.Count - 1; i >= 0; i--)
				{
					SCANresourceGlobal res = resources[i];

					if (res.Name != resource)
					{
						continue;
					}

					r = res;
					break;
				}
			}

			if (r == null)
			{
				r = SCANcontroller.GetFirstResource;
			}

			if (r != null)
			{
				r.CurrentBodyConfig(body.bodyName);
			}

			return r;
		}

		public string CurrentCelestialBody
		{
			get { return SCANUtil.displayNameFromBodyName(SCANcontroller.controller.bigMapBody); }
			set
			{
				string b = SCANUtil.bodyFromDisplayName(value);

				SCANdata bodyData = SCANUtil.getData(b);

				if (bodyData != null)
				{
					data = bodyData;
					body = data.Body;
					bigmap.setBody(body);

					if (OrbitToggle && ShowOrbit)
					{
						Orbit o = vessel.orbit;

						orbitLabels.Clear();

						for (int i = 0; i < orbitSteps * 3; i++)
						{
							orbitLabels.Add(new SimpleLabelInfo(10, SCAN_UI_Loader.PlanetIcon));
						}

						if (!vessel.LandedOrSplashed)
						{
							UpdateOrbitIcons(o);
						}
					}

					bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);

					SCANcontroller.controller.bigMapBody = b;

					if (currentResource != null)
					{
						currentResource.CurrentBodyConfig(body.bodyName);
					}

					updateMap = true;
				}

				SetTitle();
			}
		}

		public string RandomWaypoint
		{
			get { return StringUtilities.GenerateSiteName(gen.Next(), body, false, true); }
		}

		public bool IsVisible
		{
			get { return _isVisible; }
			set
			{
				_isVisible = value;

				if (!value)
				{
					Close();
				}
			}
		}

		public bool ColorToggle
		{
			get { return SCANcontroller.controller.bigMapColor; }
			set
			{
				SCANcontroller.controller.bigMapColor = value;

				bigmap.ColorMap = value;
				bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);
			}
		}

		public bool TerminatorToggle
		{
			get { return SCANcontroller.controller.bigMapTerminator; }
			set
			{
				SCANcontroller.controller.bigMapTerminator = value;

				bigmap.Terminator = value;
				bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);
			}
		}

		public bool GridToggle
		{
			get { return SCANcontroller.controller.bigMapGrid; }
			set
			{
				SCANcontroller.controller.bigMapGrid = value;

				SetGridLines();
			}
		}

		public bool OrbitToggle
		{
			get { return SCANcontroller.controller.bigMapOrbit; }
			set
			{
				SCANcontroller.controller.bigMapOrbit = value;

				if (value && ShowOrbit)
				{
					Orbit o = vessel.orbit;

					orbitLabels.Clear();

					for (int i = 0; i < orbitSteps * 3; i++)
					{
						orbitLabels.Add(new SimpleLabelInfo(10, SCAN_UI_Loader.PlanetIcon));
					}

					if (!vessel.LandedOrSplashed)
					{
						UpdateOrbitIcons(o);
					}
				}

				updateMap = true;
			}
		}

		public bool WaypointToggle
		{
			get { return SCANcontroller.controller.bigMapWaypoint; }
			set
			{
				SCANcontroller.controller.bigMapWaypoint = value;

			}
		}

		public bool AnomalyToggle
		{
			get { return SCANcontroller.controller.bigMapAnomaly; }
			set
			{
				SCANcontroller.controller.bigMapAnomaly = value;

			}
		}

		public bool FlagToggle
		{
			get { return SCANcontroller.controller.bigMapFlag; }
			set
			{
				SCANcontroller.controller.bigMapFlag = value;

			}
		}

		public bool LegendToggle
		{
			get { return SCANcontroller.controller.bigMapLegend; }
			set { SCANcontroller.controller.bigMapLegend = value; }
		}

		public bool LegendAvailable
		{
			get
			{
				switch (bigmap.MType)
				{
					case mapType.Altimetry:
						return SCANUtil.isValidPQSTerrain(body);
					case mapType.Biome:
						return body.BiomeMap != null && SCAN_Settings_Config.Instance.LegendTooltips;
				}

				return false;
			}
		}

		public bool ResourceToggle
		{
			get { return SCANcontroller.controller.bigMapResourceOn; }
			set
			{
				SCANcontroller.controller.bigMapResourceOn = value;

				bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);
				// Toggling resources in Visual mode swaps DisplayTexture between the GPU RenderTexture
				// and the CPU copy; re-push it so the RawImage doesn't stay on the old one.
				updateMap = true;
			}
		}

		public bool OrbitAvailable
		{
			get { return HighLogic.LoadedSceneIsFlight; }
		}

		public bool ShowOrbit
		{
			get
			{
				return HighLogic.LoadedSceneIsFlight
				&& vessel != null
				&& body != null
				&& vessel.mainBody == body
				&& GameVariables.Instance.GetOrbitDisplayMode(
					ScenarioUpgradeableFacilities.GetFacilityLevel(
					SpaceCenterFacility.TrackingStation)
					) == GameVariables.OrbitDisplayMode.PatchedConics;
			}
		}

		public bool ShowWaypoint
		{
			get { return HighLogic.LoadedScene != GameScenes.SPACECENTER; }
		}

		public bool ShowResource
		{
			get { return SCANcontroller.MasterResourceCount > 1; }
		}

		public bool MechJebAvailable
		{
			get { return SCANmainMenuLoader.MechJebLoaded && SCAN_Settings_Config.Instance.MechJebTarget && SCANcontroller.controller.MechJebLoaded; }
		}

		public bool LockInput
		{
			get { return _inputLock; }
			set
			{
				_inputLock = value;

				if (_inputLock)
				{
					InputLockManager.SetControlLock(controlLock);
				}
				else
				{
					InputLockManager.RemoveControlLock(controlLock);
				}
			}
		}

		public bool TooltipsOn
		{
			get { return SCAN_Settings_Config.Instance.WindowTooltips; }
		}

		public bool LegendTooltips
		{
			get { return SCAN_Settings_Config.Instance.LegendTooltips; }
		}

		public int OrbitSteps
		{
			get { return orbitSteps * 3; }
		}

		public int CurrentScene
		{
			get
			{
				switch (HighLogic.LoadedScene)
				{
					case GameScenes.FLIGHT:
						return 0;
					case GameScenes.TRACKSTATION:
						return 1;
					case GameScenes.SPACECENTER:
						return 2;
					default:
						return -1;
				}
			}
		}

		public float Scale
		{
			get { return SCAN_Settings_Config.Instance.UIScale; }
		}

		public float LoAltScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.AltimetryLoRes); }
		}

		public float HiAltScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.AltimetryHiRes); }
		}

		public float MultiScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.Biome); }
		}

		public float LoVisScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.VisualLoRes); }
		}

		public float HiVisScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.VisualHiRes); }
		}

		public float AnomalyScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.Anomaly); }
		}

		public float LoResScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.ResourceLoRes); }
		}

		public float HiResScan
		{
			get { return (float)SCANUtil.getCoveragePercentage(data, SCANtype.ResourceHiRes); }
		}

		public byte ScanStatus
		{
			get { return scanStatus; }
		}

		public Sprite WaypointSprite
		{
			get { return SCAN_UI_Loader.WaypointIcon; }
		}

		public Canvas MainCanvas
		{
			get { return UIMasterController.Instance.dialogCanvas; }
		}

		public Canvas TooltipCanvas
		{
			get { return UIMasterController.Instance.tooltipCanvas; }
		}

		public Vector2 Position
		{
			get { return SCAN_Settings_Config.Instance.BigMapPosition; }
			set { SCAN_Settings_Config.Instance.BigMapPosition = value; }
		}

		public Vector2 Size
		{
			get
			{
				float width = SCAN_Settings_Config.Instance.BigMapWidth;
				float height = width / 2;

				return new Vector2(width, height);
			}
			set
			{
				SCAN_Settings_Config.Instance.BigMapWidth = (int)value.x;

				bigmap.setWidth(SCAN_Settings_Config.Instance.BigMapWidth);

				SetGridLines();

				RefreshEQMap();

				updateMap = true;
			}
		}

		public Texture2D LegendImage
		{
			get
			{
				if (bigmap.MapLegend == null)
				{
					bigmap.MapLegend = new SCANmapLegend();
				}

				if (data == null)
				{
					return null;
				}

				switch (bigmap.MType)
				{
					case mapType.Altimetry:
						return bigmap.MapLegend.getLegend(SCANcontroller.controller.bigMapColor, SCANUtil.getTerrainConfig(data));
					case mapType.Biome:
						if (body != null && body.BiomeMap != null && body.BiomeMap.Attributes != null)
						{
							// Only the biomes the map shows - those of its scanned pixels, so an unscanned body gives
							// none away. None until the body's first Biome pass has built rows (the previous legend
							// may be another mode's); the pass's end draws it again.
							biomes = bigmap.BiomesInView() ?? new List<CBAttributeMapSO.MapAttribute>();

							return bigmap.MapLegend.getLegend(data, SCANcontroller.controller.bigMapColor, biomes.ToArray());
						}
						else
						{
							return null;
						}
				}

				return null;
			}
		}

		public Texture2D ResourceLegendImage
		{
			get
			{
				if (resourceLegend == null)
				{
					resourceLegend = new Texture2D(RESOURCELEGENDWIDTH, 1, TextureFormat.RGB24, false);
				}

				if (currentResource == null)
				{
					return null;
				}

				Color32[] pix = new Color32[RESOURCELEGENDWIDTH];

				for (int i = 0; i < RESOURCELEGENDWIDTH; i++)
				{
					float val = (i * 1f) / (RESOURCELEGENDWIDTH * 1f);
					pix[i] = palette.lerp(currentResource.MinColor32, currentResource.MaxColor32, val);
				}

				resourceLegend.SetPixels32(pix);
				resourceLegend.Apply();

				return resourceLegend;
			}
		}

		public Vector2 ResourceLegendLabels
		{
			get
			{
				if (currentResource != null)
				{
					SCANresourceBody resBody = currentResource.getBodyConfig(body.bodyName);

					if (resBody != null)
					{
						return new Vector2(resBody.MinValue / 100f, resBody.MaxValue / 100f);
					}

					return new Vector2(currentResource.DefaultMinValue / 100f, currentResource.DefaultMaxValue / 100f);
				}

				return new Vector2(0, 0.1f);
			}
		}

		public IList<string> Projections
		{
			get { return new List<string>(3) { "Rectangular", "KavrayskiyVII", "Polar" }; }
		}

		public IList<string> MapTypes
		{
			get { return new List<string>(3) { "Altimetry", "Slope", "Biome", "Visual" }; }
		}

		public IList<string> Resources
		{
			get
			{
				List<string> rList = new List<string>();

				bool threshold;

				if (!SCAN_Settings_Config.Instance.HideZeroResources)
				{
					threshold = SCANUtil.getCoveragePercentage(data, SCANtype.ResourceLoRes) > (SCAN_Settings_Config.Instance.StockTreshold * 100) || SCANUtil.getCoveragePercentage(data, SCANtype.ResourceHiRes) > (SCAN_Settings_Config.Instance.StockTreshold * 100);
				}
				else
				{
					threshold = true;
				}

				for (int i = 0; i < resources.Count; i++)
				{
					SCANresourceGlobal res = resources[i];

					if (threshold)
					{
						SCANresourceBody resBody = res.getBodyConfig(body.bodyName);

						if (resBody != null)
						{
							if (resBody.DefaultZero)
							{
								continue;
							}
						}
						else if (res.DefaultZero)
						{
							continue;
						}
					}

					rList.Add(res.DisplayName);
				}

				return rList;
				//return new List<string>(resources.Select(r => r.DisplayName));
			}
		}

		public IList<string> CelestialBodies
		{
			get
			{

				var bodies = FlightGlobals.Bodies.Where(b => b.referenceBody == Planetarium.fetch.Sun && b.referenceBody != b);
				var orderedBodies = bodies.OrderBy(b => b.orbit.semiMajorAxis).ToList();

				List<string> bodyList = SCANUtil.RecursiveCelestialBodies(orderedBodies);

				bool missingHome = true;

				for (int i = bodyList.Count - 1; i >= 0; i--)
				{
					string b = bodyList[i];

					if (b == FlightGlobals.GetHomeBody().displayName.LocalizeBodyName())
					{
						missingHome = false;
						break;
					}
				}

				if (missingHome)
				{
					List<string> missingHomeBodies = SCANUtil.RecursiveCelestialBodies(new List<CelestialBody>() { FlightGlobals.GetHomeBody() });

					bodyList.InsertRange(0, missingHomeBodies);
				}

				if (HighLogic.LoadedSceneIsFlight)
				{
					for (int i = bodyList.Count - 1; i >= 0; i--)
					{
						string b = bodyList[i];

						if (b != FlightGlobals.currentMainBody.displayName.LocalizeBodyName())
						{
							continue;
						}

						bodyList.RemoveAt(i);
						bodyList.Insert(0, b);
						break;
					}
				}

				SCANdata sun = SCANcontroller.controller.getData(Planetarium.fetch.Sun.bodyName);

				if (sun != null)
				{
					bodyList.Add(sun.Body.displayName.LocalizeBodyName());
				}

				return bodyList;
			}
		}

		public IList<string> LegendLabels
		{
			get
			{
				return SCANmapLegend.LegendLabels(SCANUtil.getTerrainConfig(body));
			}
		}

		public SimpleLabelInfo OrbitInfo(int index)
		{
			if (index < 0 || index >= orbitLabels.Count)
			{
				return null;
			}

			return orbitLabels[index];
		}

		public MapLabelInfo OrbitIconInfo(string id)
		{
			MapLabelInfo info;

			if (OrbitLabelList.TryGetValue(id, out info))
			{
				return info;
			}

			return new MapLabelInfo();
		}

		public Vector2 VesselPosition()
		{
			if (vessel == null)
			{
				return new Vector2();
			}

			return VesselPosition(vessel);
		}

		public Vector2 VesselPosition(Guid id)
		{
			Vessel v = null;

			for (int i = FlightGlobals.Vessels.Count - 1; i >= 0; i--)
			{
				v = FlightGlobals.Vessels[i];

				if (v.id == id)
				{
					break;
				}
			}

			return VesselPosition(v);
		}

		public Vector2 VesselPosition(Vessel v)
		{
			if (v == null)
			{
				return new Vector2();
			}

			double lat = SCANUtil.fixLat(bigmap.projectLatitude(v.longitude, v.latitude));
			double lon = SCANUtil.fixLon(bigmap.projectLongitude(v.longitude, v.latitude));
			lat = bigmap.scaleLatitude(lat);
			lon = bigmap.scaleLongitude(lon);

			lon = lon * bigmap.MapWidth / 360;
			lat = lat * bigmap.MapHeight / 180;

			return new Vector2((float)lon, (float)lat);
		}

		public Vector2 MapPosition(double lat, double lon)
		{
			double Lat = SCANUtil.fixLat(bigmap.projectLatitude(lon, lat));
			double Lon = SCANUtil.fixLon(bigmap.projectLongitude(lon, lat));
			Lat = bigmap.scaleLatitude(Lat);
			Lon = bigmap.scaleLongitude(Lon);

			Lon = Lon * bigmap.MapWidth / 360;
			Lat = Lat * bigmap.MapHeight / 180;

			return new Vector2((float)Lon, (float)Lat);
		}

		public Dictionary<string, MapLabelInfo> OrbitLabelList
		{
			get { return orbitMapLabels; }
		}

		public IList<MapLabelInfo> FlagInfoList
		{
			get
			{
				List<MapLabelInfo> vessels = new List<MapLabelInfo>();
				mapFlags.Clear();

				for (int i = FlightGlobals.Vessels.Count - 1; i >= 0; i--)
				{
					Vessel v = FlightGlobals.Vessels[i];

					if (v == null)
					{
						continue;
					}

					if (v.vesselType != VesselType.Flag)
					{
						continue;
					}

					if (v.mainBody != body)
					{
						continue;
					}

					mapFlags.Add(v);

					vessels.Add(new MapLabelInfo()
					{
						label = "",
						image = SCAN_UI_Loader.FlagIcon,
						pos = VesselPosition(v.id),
						baseColor = ColorToggle ? palette.cb_yellow : palette.cb_skyBlue,
						flash = false,
						width = 32,
						show = true
					});
				}

				return vessels;
			}
		}

		public Dictionary<string, MapLabelInfo> AnomalyInfoList
		{
			get
			{
				Dictionary<string, MapLabelInfo> anomalies = new Dictionary<string, MapLabelInfo>();

				if (data != null)
				{
					for (int i = data.Anomalies.Length - 1; i >= 0; i--)
					{
						SCANanomaly a = data.Anomalies[i];

						if (a == null)
						{
							continue;
						}

						if (!a.Known)
						{
							continue;
						}

						if (anomalies.ContainsKey(a.Name))
						{
							continue;
						}

						anomalies.Add(a.Name, new MapLabelInfo()
						{
							label = "",
							image = SCAN_UI_Loader.AnomalyIcon,
							pos = MapPosition(a.Latitude, a.Longitude),
							baseColor = a.Detail ? (ColorToggle ? palette.cb_yellow : palette.cb_skyBlue) : palette.xkcd_LightGrey,
							flash = false,
							width = 20,
							alignBottom = 8,
							show = true
						});
					}
				}

				return anomalies;
			}
		}

		public Dictionary<int, MapLabelInfo> WaypointInfoList
		{
			get
			{
				Dictionary<int, MapLabelInfo> waypoints = new Dictionary<int, MapLabelInfo>();

				if (data != null)
				{
					for (int i = data.Waypoints.Count - 1; i >= 0; i--)
					{
						SCANwaypoint w = data.Waypoints[i];

						if (w == null)
						{
							continue;
						}

						Vector2 wayPos = MapPosition(w.Latitude, w.Longitude);

						if (w.LandingTarget)
						{
							if (waypoints.ContainsKey(w.Seed))
							{
								continue;
							}

							waypoints.Add(w.Seed, new MapLabelInfo()
							{
								label = "",
								image = SCAN_UI_Loader.MechJebIcon,
								pos = wayPos,
								baseColor = palette.red,
								flash = false,
								width = 20,
								alignBottom = 0,
								show = true
							});
						}
						else
						{
							if (waypoints.ContainsKey(w.Seed))
							{
								continue;
							}

							waypoints.Add(w.Seed, new MapLabelInfo()
							{
								label = "",
								image = SCAN_UI_Loader.WaypointIcon,
								pos = wayPos,
								baseColor = palette.white,
								flash = false,
								width = 20,
								alignBottom = 10,
								show = true
							});
						}
					}
				}

				return waypoints;
			}
		}

		public KeyValuePair<Guid, MapLabelInfo> VesselInfo
		{
			get
			{
				if (vessel == null || vessel.mainBody != body)
				{
					return new KeyValuePair<Guid, MapLabelInfo>(new Guid(), new MapLabelInfo() { label = "null" });
				}

				return new KeyValuePair<Guid, MapLabelInfo>(vessel.id, new MapLabelInfo()
				{
					label = "",
					image = SCAN_UI_Loader.VesselIcon(vessel.vesselType),
					pos = VesselPosition(vessel),
					baseColor = ColorToggle ? palette.white : palette.cb_skyBlue,
					flashColor = palette.cb_yellow,
					flash = true,
					width = 28,
					show = true
				});
			}
		}

		private Vector2d MousePosition(Vector2 pos)
		{
			float mx = pos.x;
			float my = pos.y * -1f;

			double mlo = (mx * 360 / bigmap.MapWidth) - 180;
			double mla = 90 - (my * 180 / bigmap.MapHeight);

			double mlon = bigmap.unprojectLongitude(mlo, mla);
			double mlat = bigmap.unprojectLatitude(mlo, mla);

			return new Vector2d(mlon, mlat);
		}

		public string MapInfo(Vector2 mapPos)
		{
			scanStatus = 0;

			Vector2d pos = MousePosition(mapPos);

			double mlon = pos.x;
			double mlat = pos.y;

			if (mlon >= -180 && mlon <= 180 && mlat >= -90 && mlat <= 90)
			{
				return mouseOverInfo(mlon, mlat);
			}
			else
			{
				return "";
			}
		}

		private string mouseOverInfo(double lon, double lat)
		{
			if (infoString == null)
			{
				infoString = new StringBuilder();
			}

			infoString.Length = 0;

			bool altimetry = SCANUtil.isCovered(lon, lat, data, SCANtype.Altimetry);
			bool hires = SCANUtil.isCovered(lon, lat, data, SCANtype.AltimetryHiRes);

			scanStatus |= altimetry ? (byte)(1 << 0) : (byte)0;
			scanStatus |= hires ? (byte)(1 << 1) : (byte)0;

			if (altimetry)
			{
				infoString.Append(" Terrain Height: ");
				SCANuiUtil.getMouseOverElevation(infoString, lon, lat, data, 2, hires);

				if (hires)
				{
					double circum = body.Radius * 2 * Math.PI;
					double eqDistancePerDegree = circum / 360;
					double degreeOffset = 5 / eqDistancePerDegree;

					infoString.AppendFormat(" Slope: {0}°", SCANUtil.slope(SCANUtil.getElevation(body, lon, lat), body, lon, lat, degreeOffset).ToString("F1"));
				}
			}

			if (SCANUtil.isCovered(lon, lat, data, SCANtype.Biome))
			{
				if (body.BiomeMap != null)
				{
					infoString.Append(" Biome: ");
					SCANUtil.getBiomeDisplayName(infoString, body, lon, lat);
				}
				scanStatus |= (byte)(1 << 2);
			}

			if (SCANUtil.isCovered(lon, lat, data, SCANtype.VisualLoRes))
			{
				scanStatus |= (byte)(1 << 3);
			}

			if (SCANUtil.isCovered(lon, lat, data, SCANtype.VisualHiRes))
			{
				scanStatus |= (byte)(1 << 4);
			}

			if (SCANUtil.isCovered(lon, lat, data, SCANtype.Anomaly))
			{
				scanStatus |= (byte)(1 << 5);
			}

			if (SCANconfigLoader.GlobalResource && bigmap.Resource != null)
			{
				bool resourcesLo = SCANUtil.isCovered(lon, lat, data, SCANtype.ResourceLoRes);
				bool resourcesHi = SCANUtil.isCovered(lon, lat, data, SCANtype.ResourceHiRes);

				scanStatus |= resourcesLo ? (byte)(1 << 6) : (byte)0;
				scanStatus |= resourcesHi ? (byte)(1 << 7) : (byte)0;

				if (resourcesHi)
				{
					infoString.AppendFormat(" {0}", SCANuiUtil.getResourceAbundance(bigmap.Body, lat, lon, false, bigmap.Resource));
				}
				else if (resourcesLo)
				{
					infoString.AppendFormat(" {0}", SCANuiUtil.getResourceAbundance(bigmap.Body, lat, lon, true, bigmap.Resource));
				}
			}

			infoString.AppendLine();
			SCANuiUtil.toDMS(infoString, lat, lon);
			infoString.AppendFormat(" (lat: {0}° lon: {1}°)", lat.ToString("F2"), lon.ToString("F2"));

			double range = ContractDefs.Survey.MaximumTriggerRange;

			if (SCANcontroller.controller.bigMapWaypoint)
			{
				for (int i = data.Waypoints.Count - 1; i >= 0; i--)
				{
					SCANwaypoint p = data.Waypoints[i];

					if (!p.LandingTarget)
					{
						if (p.Root != null)
						{
							if (p.Root.ContractState != Contract.State.Active)
							{
								continue;
							}
						}
						if (p.Param != null)
						{
							if (p.Param.State != ParameterState.Incomplete)
							{
								continue;
							}
						}

						if (SCANUtil.mapLabelDistance(lat, lon, p.Latitude, p.Longitude, body) <= range)
						{
							infoString.AppendFormat(" Waypoint: {0}", p.Name);
							break;
						}
					}
					else if (SCANUtil.mapLabelDistance(lat, lon, p.Latitude, p.Longitude, body) <= range)
					{
						infoString.Append(" MechJect Target: ");
						SCANuiUtil.toDMS(infoString, p.Latitude, p.Longitude);
						break;
					}
				}
			}

			if (SCANcontroller.controller.bigMapAnomaly)
			{
				for (int i = data.Anomalies.Length - 1; i >= 0; i--)
				{
					SCANanomaly a = data.Anomalies[i];

					if (a.Known)
					{
						if (SCANUtil.mapLabelDistance(lat, lon, a.Latitude, a.Longitude, body) <= range)
						{
							if (a.Detail)
							{
								infoString.Append(" Anomaly: ");
								infoString.Append(a.Name);
							}
							else
							{
								infoString.Append(" Anomaly: Unknown");
							}
							break;
						}
					}
				}
			}

			if (SCANcontroller.controller.bigMapFlag)
			{
				for (int i = mapFlags.Count - 1; i >= 0; i--)
				{
					Vessel flag = mapFlags[i];

					if (SCANUtil.mapLabelDistance(lat, lon, flag.latitude, flag.longitude, body) <= range)
					{
						infoString.Append(" Flag: ");
						infoString.Append(flag.vesselName);
						break;
					}
				}
			}

			return infoString.ToString();
		}

		public string TooltipText(float xPos)
		{
			switch (bigmap.MType)
			{
				case mapType.Biome:
					if (body.BiomeMap == null || body.BiomeMap.Attributes == null)
					{
						return "";
					}

					int count = biomes.Count;

					if (count == 0)
					{
						return "";
					}

					// Same block boundaries the legend texture is drawn with (256 / count texels each);
					// the old truncated block size drifted off by one towards the right end.
					int current = Mathf.Clamp((int)(xPos * count), 0, count - 1);

					return Localizer.Format(biomes[current].displayname);
				case mapType.Altimetry:
					float terrain = xPos * SCANUtil.getTerrainConfig(data).TerrainRange + SCANUtil.getTerrainConfig(data).MinTerrain;

					return string.Format("{0}m", terrain.ToString("N0"));
			}

			return "";
		}

		public void SetWaypoint(string id, Vector2 pos)
		{
			if (string.IsNullOrEmpty(id))
			{
				id = RandomWaypoint;
			}

			pos.y -= bigmap.MapHeight;

			Vector2d mapPos = MousePosition(pos);

			if (mapPos.x < -180 || mapPos.x > 180 || mapPos.y < -90 || mapPos.y > 90)
			{
				return;
			}

			Waypoint w = new Waypoint();

			w.name = id;
			w.isExplored = true;
			w.isNavigatable = true;
			w.isOnSurface = true;
			w.celestialName = body.GetName();
			w.latitude = mapPos.y;
			w.longitude = mapPos.x;
			w.seed = gen.Next(0, int.MaxValue);
			w.navigationId = new Guid();

			ScenarioCustomWaypoints.AddWaypoint(w);

			data.addCustomWaypoint(w);
		}

		public void SetMJWaypoint(Vector2 pos)
		{
			pos.y -= bigmap.MapHeight;

			Vector2d mapPos = MousePosition(pos);

			if (mapPos.x < -180 || mapPos.x > 180 || mapPos.y < -90 || mapPos.y > 90)
			{
				return;
			}

			SCANcontroller.controller.MJTargetSet.Invoke(mapPos, body);

			SCANwaypoint w = new SCANwaypoint(mapPos.y, mapPos.x, "MechJeb Landing Target");
			data.addToWaypoints(w);
		}

		public void ClickMap(Vector2 pos)
		{
			Vector2d mapPos = MousePosition(pos);

			if (SCANcontroller.controller.zoomMapVesselLock)
			{
				return;
			}

			if (SCAN_UI_ZoomMap.Instance == null)
			{
				return;
			}

			if (SCAN_UI_ZoomMap.Instance.IsVisible)
			{
				SCAN_UI_ZoomMap.Instance.Close();
			}

			SCAN_UI_ZoomMap.Instance.Open(false, mapPos.y, mapPos.x, bigmap);
		}

		public void RefreshMap()
		{
			bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);

			uiElement.SetLegends(LegendToggle);
		}

		public void OpenMainMap()
		{
			if (SCAN_UI_MainMap.Instance.IsVisible)
			{
				SCAN_UI_MainMap.Instance.Close();
			}
			else
			{
				SCAN_UI_MainMap.Instance.Open();
			}
		}

		public void OpenZoomMap()
		{
			if (SCAN_UI_ZoomMap.Instance.IsVisible)
			{
				SCAN_UI_ZoomMap.Instance.Close();
			}
			else
			{
				SCAN_UI_ZoomMap.Instance.Open(true);
			}
		}

		public void OpenOverlay()
		{
			if (SCAN_UI_Overlay.Instance.IsVisible)
			{
				SCAN_UI_Overlay.Instance.Close();
			}
			else
			{
				SCAN_UI_Overlay.Instance.Open();
			}
		}

		public void OpenInstruments()
		{
			if (SCAN_UI_Instruments.Instance.IsVisible)
			{
				SCAN_UI_Instruments.Instance.Close();
			}
			else
			{
				SCAN_UI_Instruments.Instance.Open();
			}
		}

		public void OpenSettings()
		{
			if (SCAN_UI_Settings.Instance.IsVisible)
			{
				SCAN_UI_Settings.Instance.Close();
			}
			else
			{
				SCAN_UI_Settings.Instance.Open();
			}
		}

		public void IncreaseResourceCutoff()
		{
			if (currentResource != null)
			{
				SCANresourceBody resBody = currentResource.getBodyConfig(body.bodyName);

				if (resBody != null)
				{
					float divisor = resBody.MaxValue / 10f;
					float min = resBody.MinValue;

					float current = min / divisor;
					float floor = Mathf.Floor(current);

					floor += 1;

					resBody.MinValue = floor * divisor;

					if (floor * divisor >= resBody.MaxValue)
					{
						resBody.MinValue = resBody.MaxValue - divisor;
					}
				}

				bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);


				if (SCAN_UI_ZoomMap.Instance != null && SCAN_UI_ZoomMap.Instance.IsVisible && SCAN_UI_ZoomMap.Instance.ResourceToggle)
				{
					SCAN_UI_ZoomMap.Instance.RefreshMap();
				}

				if (SCANcontroller.controller.overlaySelection == 2 && SCAN_UI_Overlay.Instance != null && SCAN_UI_Overlay.Instance.DrawOverlay)
				{
					SCAN_UI_Overlay.Instance.Refresh();
				}
			}
		}

		public void DecreaseResourceCutoff()
		{
			if (currentResource != null)
			{
				SCANresourceBody resBody = currentResource.getBodyConfig(body.bodyName);

				if (resBody != null)
				{
					float divisor = resBody.MaxValue / 10f;
					float min = resBody.MinValue;

					float current = min / divisor;
					float floor = Mathf.Floor(current);

					if (Mathf.FloorToInt(floor * 100) == Mathf.FloorToInt(current * 100))
					{
						floor -= 1;
					}

					resBody.MinValue = floor * divisor;

					if (floor * divisor >= resBody.MaxValue)
					{
						resBody.MinValue = resBody.MaxValue - divisor;
					}
				}

				bigmap.resetMap(SCANcontroller.controller.bigMapResourceOn);

				if (SCAN_UI_ZoomMap.Instance != null && SCAN_UI_ZoomMap.Instance.IsVisible && SCAN_UI_ZoomMap.Instance.ResourceToggle)
				{
					SCAN_UI_ZoomMap.Instance.RefreshMap();
				}

				if (SCANcontroller.controller.overlaySelection == 2 && SCAN_UI_Overlay.Instance != null && SCAN_UI_Overlay.Instance.DrawOverlay)
				{
					SCAN_UI_Overlay.Instance.Refresh();
				}
			}
		}

		public void OpenResourceSettings()
		{
			if (SCAN_UI_Settings.Instance.IsVisible)
			{
				if (SCAN_UI_Settings.Instance.Page == 4)
				{
					if (SCAN_UI_Settings.Instance.IsCurrentResource(body.bodyName, currentResource.DisplayName))
					{
						SCAN_UI_Settings.Instance.Close();
					}
					else
					{
						SCAN_UI_Settings.Instance.Close();
						ISCAN_Color col = SCAN_UI_Settings.Instance.ColorInterface;
						col.ResourcePlanet = body.bodyName;
						col.ResourceCurrent = currentResource.DisplayName;
						SCAN_UI_Settings.Instance.Open(4, true, true);
					}
				}
				else
				{
					SCAN_UI_Settings.Instance.Close();
					ISCAN_Color col = SCAN_UI_Settings.Instance.ColorInterface;
					col.ResourcePlanet = body.bodyName;
					col.ResourceCurrent = currentResource.DisplayName;
					SCAN_UI_Settings.Instance.Open(4, true, true);
				}
			}
			else
			{
				ISCAN_Color col = SCAN_UI_Settings.Instance.ColorInterface;
				col.ResourcePlanet = body.bodyName;
				col.ResourceCurrent = currentResource.DisplayName;
				SCAN_UI_Settings.Instance.Open(4, false, true);
			}
		}

		public void ExportMap()
		{
			if (bigmap.isMapComplete())
			{
				bigmap.exportPNG();
			}
		}

		public void setMapWidth(int width)
		{
			if (bigmap == null)
			{
				return;
			}

			bigmap.setWidth(width);
			SCAN_Settings_Config.Instance.BigMapWidth = bigmap.MapWidth;
		}

		public void ResetPosition()
		{
			SCAN_Settings_Config.Instance.BigMapPosition = new Vector2(400, -400);

			if (uiElement != null)
			{
				uiElement.SetPosition(SCAN_Settings_Config.Instance.BigMapPosition);
			}
		}

	}
}
