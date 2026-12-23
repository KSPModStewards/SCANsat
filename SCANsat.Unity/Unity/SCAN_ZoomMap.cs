#region license
/* 
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * SCAN_ZoomMap - Script for controlling the zoom map UI
 * 
 * Copyright (c)2014 David Grandy <david.grandy@gmail.com>;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using System;
using System.Collections.Generic;
using System.Linq;
using SCANsat.Unity.Interfaces;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace SCANsat.Unity.Unity
{
	public class SCAN_ZoomMap : CanvasFader, IDragHandler, IBeginDragHandler, IEndDragHandler, IPointerDownHandler, IScrollHandler
	{
		[SerializeField]
		private float m_MaxWidth = 520;
		[SerializeField]
		private float m_MaxHeight = 440;
		[SerializeField]
		private TextHandler m_Version = null;
		[SerializeField]
		private Transform m_MapTypeMenu = null;
		[SerializeField]
		private Transform m_ResourceMenu = null;
		[SerializeField]
		private ToggleGroup m_DropDownToggles = null;
		[SerializeField]
		private GameObject m_DropDownPrefab = null;
		[SerializeField]
		private GameObject m_MapMoveObject = null;
		[SerializeField]
		private GameObject m_TobBarObject = null;
		[SerializeField]
		private GameObject m_TobBarSecondObject = null;
		[SerializeField]
		private GameObject m_ToggleBarObject = null;
		[SerializeField]
		private GameObject m_ReadoutBar = null;
		[SerializeField]
		private GameObject m_LegendBar = null;
		[SerializeField]
		private GameObject m_WaypointBar = null;
		[SerializeField]
		private GameObject m_MechJebButton = null;
		[SerializeField]
		private TextHandler m_Title = null;
		[SerializeField]
		private TextHandler m_ZoomLevel = null;
		[SerializeField]
		private GameObject m_OrbitObject = null;
		[SerializeField]
		private SCAN_Toggle m_OrbitToggle = null;
		[SerializeField]
		private SCAN_Toggle m_ColorToggle = null;
		[SerializeField]
		private SCAN_Toggle m_TerminatorToggle = null;
		[SerializeField]
		private SCAN_Toggle m_LegendToggle = null;
		[SerializeField]
		private SCAN_Toggle m_ResourceToggle = null;
		[SerializeField]
		private SCAN_Toggle m_IconsToggle = null;
		[SerializeField]
		private TextHandler m_ReadoutText = null;
		[SerializeField]
		private RawImage m_ZoomImage = null;
		[SerializeField]
		private LayoutElement m_MapLayout = null;
		[SerializeField]
		private GameObject m_ResourceBar = null;
		[SerializeField]
		private RawImage m_ResourceLegendImage = null;
		[SerializeField]
		private TextHandler m_ResourceLegendLabelOne = null;
		[SerializeField]
		private TextHandler m_ResourceLegendLabelTwo = null;
		[SerializeField]
		private RawImage m_LegendImage = null;
		[SerializeField]
		private TextHandler m_LegendLabelOne = null;
		[SerializeField]
		private TextHandler m_LegendLabelTwo = null;
		[SerializeField]
		private TextHandler m_LegendLabelThree = null;
		[SerializeField]
		private GameObject m_MapLabelPrefab = null;
		[SerializeField]
		private InputHandler m_WaypointInput = null;
		[SerializeField]
		private GameObject m_VesselSyncButton = null;
		[SerializeField]
		private GameObject m_VesselLockButton = null;
		[SerializeField]
		private Image m_VesselLockImage = null;
		[SerializeField]
		private Sprite m_VesselLock = null;
		[SerializeField]
		private Sprite m_VesselUnlock = null;
		[SerializeField]
		private Image m_ZoomPersistImage = null;
		[SerializeField]
		private Sprite m_ZoomPersistSprite = null;
		[SerializeField]
		private Sprite m_ZoomForgetSprite = null;
		[SerializeField]
		private Image m_WindowState = null;
		[SerializeField]
		private Sprite m_WindowMax = null;
		[SerializeField]
		private Sprite m_WindowMed = null;
		[SerializeField]
		private Sprite m_WindowMin = null;
		[SerializeField]
		private Image m_AutoRefresh = null;
		[SerializeField]
		private GameObject m_TooltipPrefab = null;

		private VerticalLayoutGroup windowLayout;
		private RectTransform rect;
		private Vector2 mouseStart;
		private Vector3 windowStart;
		private Vector2 resizeStart;
		private bool resizing;
		private bool loaded;
		private bool inMap;
		private bool waypointSelecting;
		private string waypoint;
		private Vector2 rectPos = new Vector2();

		private float nextRefresh;
		private const float refreshTimeOne = 8f;
		private const float refreshTimeTwo = 4f;

		private bool tooltipOn;
		private bool mapPanning;          // a right-drag over the map is panning it, not moving the window
		private bool suppressMapClick;    // the pointer-up that ends such a drag must not also zoom
		private float suppressMapClickAt; // when that suppression was set - stale ones expire so a later click survives
		private bool pollPanning;         // right-button map pan driven from raw input (see PollMapInput)
		private Vector2 pollPressPos;     // where that gesture began, for the drag-vs-click threshold
		private int lastWheelZoomFrame = int.MinValue;   // ugui scroll and polled wheel must not both zoom once per notch
		private bool wasInteracting;      // last frame's gesture state, for the readout refresh at its end
		private SCAN_Tooltip _tooltip;

		private SCAN_DropDown dropDown;

		private List<SCAN_SimpleLabel> orbitLabels = new List<SCAN_SimpleLabel>();
		private List<SCAN_MapLabel> orbitIconLabels = new List<SCAN_MapLabel>();
		private List<SCAN_MapLabel> anomalyLabels = new List<SCAN_MapLabel>();
		private List<SCAN_MapLabel> rocLabels = new List<SCAN_MapLabel>();
		private List<SCAN_MapLabel> waypointLabels = new List<SCAN_MapLabel>();
		private List<SCAN_MapLabel> flagLabels = new List<SCAN_MapLabel>();
		private SCAN_MapLabel vesselLabel;
		private SCAN_MapLabel tempWaypointLabel;
		private SCAN_MapLabel hoverWaypointLabel;

		private ISCAN_ZoomMap zoomInterface;

		private readonly Color WHITE_REFRESH = new Color(0.68f, 0.68f, 0.68f);
		private readonly Color YELLOW_REFRESH = new Color(0.92f, 0.55f, 0.03f);
		private readonly Color GREEN_REFRESH = new Color(0.64f, 0.91f, 0.26f);

		protected override void Awake()
		{
			base.Awake();

			rect = GetComponent<RectTransform>();
			windowLayout = GetComponent<VerticalLayoutGroup>();

			Alpha(0);
		}

		private void Update()
		{
			if (zoomInterface == null || !zoomInterface.IsVisible)
			{
				return;
			}

			if (zoomInterface.LockInput)
			{
				if (m_WaypointInput != null && !m_WaypointInput.IsFocused)
				{
					zoomInterface.LockInput = false;
				}
			}

			PollMapInput();

			if (suppressMapClick && Time.time - suppressMapClickAt > 0.25f)
			{
				suppressMapClick = false;   // no click followed the drag that set it; do not eat the next one
			}

			zoomInterface.Update();

			// A pan or zoom gesture just began or ended: refresh the readouts at the change - during the
			// gesture itself OnDrag and OnScroll keep them current.
			if (wasInteracting != zoomInterface.Interacting)
			{
				bool interacting = zoomInterface.Interacting;

				wasInteracting = interacting;

				if (!interacting)
				{
					ResetText();

					UpdateDynamicIconPositions();   // one last slide at the settled view
				}
			}

			// While a gesture is under way - and until it settles - the map moves beneath these labels with no
			// RefreshIcons event to follow: slide them onto their live positions every frame so flags, anomalies,
			// ROCs and waypoints track the view instead of snapping into place once it stops.
			if (zoomInterface.Interacting)
			{
				UpdateDynamicIconPositions();
			}
			if (vesselLabel != null)
			{
				Vector2 pos = zoomInterface.VesselPosition();

				if (pos.x < 0 || pos.y < 0)
				{
					vesselLabel.UpdateActive(false);
				}
				else
				{
					vesselLabel.UpdateActive(true);
					vesselLabel.UpdatePosition(pos);
				}
			}

			if (inMap && m_ZoomImage != null && m_ReadoutText != null)
			{
				RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, Input.mousePosition, zoomInterface.MainCanvas.worldCamera, out rectPos);

				m_ReadoutText.OnTextUpdate.Invoke(zoomInterface.MapInfo(rectPos));

				if (waypointSelecting)
				{
					if (hoverWaypointLabel != null)
					{
						Vector2 mapPos = new Vector2(rectPos.x, rectPos.y + zoomInterface.Size.y);

						hoverWaypointLabel.UpdateActive(true);

						hoverWaypointLabel.UpdatePosition(mapPos);
					}
				}
			}
			else if (waypointSelecting)
			{
				if (hoverWaypointLabel != null)
				{
					hoverWaypointLabel.UpdateActive(false);
				}
			}

			if (tooltipOn)
			{
				RectTransformUtility.ScreenPointToLocalPointInRectangle(m_LegendImage.rectTransform, Input.mousePosition, zoomInterface.MainCanvas.worldCamera, out rectPos);

				float halfWidth = m_LegendImage.rectTransform.rect.width / 2;

				float legendXPos = (rectPos.x + halfWidth) / m_LegendImage.rectTransform.rect.width;

				if (_tooltip != null)
				{
					_tooltip.UpdateText(zoomInterface.TooltipText(legendXPos));
				}
			}

			if (zoomInterface.OrbitToggle && zoomInterface.ShowOrbit)
			{
				for (int i = orbitLabels.Count - 1; i >= 0; i--)
				{
					SCAN_SimpleLabel label = orbitLabels[i];

					label.UpdateIcon(zoomInterface.OrbitInfo(i));
				}

				for (int i = orbitIconLabels.Count - 1; i >= 0; i--)
				{
					SCAN_MapLabel label = orbitIconLabels[i];

					label.UpdatePositionActivation(zoomInterface.OrbitIconInfo(label.StringID));
				}
			}

			if (zoomInterface.MapRefresh > 0 && !resizing && !zoomInterface.Rebuilding)
			{
				if (Time.realtimeSinceStartup > nextRefresh)
				{
					RefreshMap();
				}
			}
		}

		public void ResetRefresh()
		{
			if (zoomInterface.MapRefresh > 0)
			{
				float time = Time.realtimeSinceStartup;

				if (zoomInterface.MapRefresh == 1)
				{
					nextRefresh = time + refreshTimeOne;
				}
				else
				{
					nextRefresh = time + refreshTimeTwo;
				}
			}
		}

		public void setMap(ISCAN_ZoomMap map)
		{
			if (map == null)
			{
				return;
			}

			zoomInterface = map;

			if (m_Version != null)
			{
				m_Version.OnTextUpdate.Invoke(map.Version);
			}

			if (m_ColorToggle != null)
			{
				m_ColorToggle.isOn = map.ColorToggle;
			}

			if (m_TerminatorToggle != null)
			{
				m_TerminatorToggle.isOn = map.TerminatorToggle;
			}

			if (m_OrbitToggle != null)
			{
				m_OrbitToggle.isOn = map.OrbitToggle;
			}

			if (m_IconsToggle != null)
			{
				m_IconsToggle.isOn = map.IconsToggle;
			}

			if (m_LegendToggle != null)
			{
				m_LegendToggle.isOn = map.LegendToggle;
			}

			if (m_ResourceToggle != null)
			{
				m_ResourceToggle.isOn = map.ResourceToggle;
			}

			if (m_ResourceBar != null)
			{
				m_ResourceBar.SetActive(map.ResourceToggle);
			}

			if (!map.OrbitAvailable && m_OrbitObject != null)
			{
				m_OrbitObject.SetActive(false);
			}

			if (!map.ShowResource && m_ResourceMenu != null)
			{
				m_ResourceMenu.gameObject.SetActive(false);
			}

			if (map.VesselLock && m_MapMoveObject != null)
			{
				m_MapMoveObject.SetActive(false);
			}

			if (m_VesselLockImage != null && m_VesselLock != null && m_VesselUnlock != null)
			{
				m_VesselLockImage.sprite = map.VesselLock ? m_VesselLock : m_VesselUnlock;
			}

			if (m_ZoomPersistImage != null && m_ZoomPersistSprite != null && m_ZoomForgetSprite != null)
			{
				m_ZoomPersistImage.sprite = map.ZoomPersist ? m_ZoomPersistSprite : m_ZoomForgetSprite;
			}

			if (!map.ShowVessel)
			{
				if (m_VesselLockButton != null)
				{
					m_VesselLockButton.SetActive(false);
				}

				if (m_VesselSyncButton != null)
				{
					m_VesselSyncButton.SetActive(false);
				}
			}

			SetLegend(map.LegendToggle);

			if (map.ResourceToggle)
			{
				SetResourceLegend();
			}

			SetWindowState(map.WindowState);

			SetRefreshState(map.MapRefresh);

			SetScale(map.Scale);

			SetPosition(map.Position);

			SetSize(map.Size);

			ClearIcons();

			SetIcons();

			ProcessTooltips();

			ResetText();

			FadeIn();

			loaded = true;
		}

		public void FadeIn()
		{
			Fade(1, true);
		}

		public void FadeOut()
		{
			Fade(0, false, Kill, false);
		}

		private void Kill()
		{
			gameObject.SetActive(false);
			Destroy(gameObject);
		}

		public void Close()
		{
			if (zoomInterface != null)
			{
				zoomInterface.IsVisible = false;
			}
		}

		public void ProcessTooltips()
		{
			if (zoomInterface == null)
			{
				return;
			}

			TooltipHandler[] handlers = gameObject.GetComponentsInChildren<TooltipHandler>(true);

			if (handlers == null)
			{
				return;
			}

			for (int j = 0; j < handlers.Length; j++)
			{
				ProcessTooltip(handlers[j], zoomInterface.TooltipsOn, zoomInterface.TooltipCanvas, zoomInterface.Scale);
			}
		}

		private void ProcessTooltip(TooltipHandler handler, bool isOn, Canvas c, float scale)
		{
			if (handler == null)
			{
				return;
			}

			handler.IsActive = isOn && !handler.HelpTip;
			handler._Canvas = c;
			handler.Scale = scale;
		}

		public void SetScale(float scale)
		{
			rect.localScale = Vector3.one * scale;
		}

		public void SetPosition(Vector2 pos)
		{
			if (rect == null)
			{
				return;
			}

			rect.anchoredPosition = new Vector3(pos.x, pos.y, 0);
		}

		private void SetSize(Vector2 size)
		{
			if (m_MapLayout == null)
			{
				return;
			}

			if (size.x + 8 < m_MapLayout.minWidth)
			{
				size.x = m_MapLayout.minWidth - 8;
			}
			else if (size.x + 8 > m_MaxWidth)
			{
				size.x = m_MaxWidth - 8;
			}

			if (size.y + 8 < m_MapLayout.minHeight)
			{
				size.y = m_MapLayout.minHeight - 8;
			}
			else if (size.y + 8 > m_MaxHeight)
			{
				size.y = m_MaxHeight - 8;
			}

			if (size.x % 2 != 0)
			{
				size.x += 1;
			}

			if (size.y % 2 != 0)
			{
				size.y += 1;
			}

			if (size.x % 4 != 0)
			{
				size.x += 2;
			}

			if (size.y % 4 != 0)
			{
				size.y += 2;
			}

			m_MapLayout.preferredWidth = size.x + 8;
			m_MapLayout.preferredHeight = size.y + 8;
		}

		private void SetWindowState(int i)
		{
			switch (i)
			{
				case 0:
					if (m_WindowState != null && m_WindowMax != null)
					{
						m_WindowState.sprite = m_WindowMax;
					}

					if (m_TobBarObject != null)
					{
						m_TobBarObject.SetActive(true);
					}

					if (m_TobBarSecondObject != null)
					{
						m_TobBarSecondObject.SetActive(true);
					}

					if (m_ToggleBarObject != null)
					{
						m_ToggleBarObject.SetActive(true);
					}

					SetLegend(zoomInterface.LegendToggle);

					if (windowLayout != null)
					{
						RectOffset padding = windowLayout.padding;

						windowLayout.padding = new RectOffset(padding.left, 14, padding.top, 6);
					}

					break;
				case 1:
					if (m_WindowState != null && m_WindowMed != null)
					{
						m_WindowState.sprite = m_WindowMed;
					}

					if (m_TobBarObject != null)
					{
						m_TobBarObject.SetActive(true);
					}

					if (m_TobBarSecondObject != null)
					{
						m_TobBarSecondObject.SetActive(true);
					}

					if (m_ToggleBarObject != null)
					{
						m_ToggleBarObject.SetActive(false);
					}

					if (m_LegendBar != null)
					{
						m_LegendBar.SetActive(false);
					}

					if (windowLayout != null)
					{
						RectOffset padding = windowLayout.padding;

						windowLayout.padding = new RectOffset(padding.left, 18, padding.top, 18);
					}

					break;
				case 2:
					if (m_WindowState != null && m_WindowMin != null)
					{
						m_WindowState.sprite = m_WindowMin;
					}

					if (m_TobBarObject != null)
					{
						m_TobBarObject.SetActive(false);
					}

					if (m_TobBarSecondObject != null)
					{
						m_TobBarSecondObject.SetActive(false);
					}

					if (m_ToggleBarObject != null)
					{
						m_ToggleBarObject.SetActive(false);
					}

					if (m_LegendBar != null)
					{
						m_LegendBar.SetActive(false);
					}

					if (windowLayout != null)
					{
						RectOffset padding = windowLayout.padding;

						windowLayout.padding = new RectOffset(padding.left, 18, padding.top, 18);
					}

					break;
			}
		}

		private void SetRefreshState(int i)
		{
			switch (i)
			{
				case 0:
					if (m_AutoRefresh != null)
					{
						m_AutoRefresh.color = WHITE_REFRESH;
					}

					break;
				case 1:
					if (m_AutoRefresh != null)
					{
						m_AutoRefresh.color = YELLOW_REFRESH;
					}

					break;
				case 2:
					if (m_AutoRefresh != null)
					{
						m_AutoRefresh.color = GREEN_REFRESH;
					}

					break;
			}

			ResetRefreshState(i);
		}

		private void ResetRefreshState(int i)
		{
			if (zoomInterface.Rebuilding)
			{
				nextRefresh = float.MaxValue;
			}
			else
			{
				switch (i)
				{
					case 0:
						nextRefresh = float.MaxValue;
						break;
					case 1:
						nextRefresh = Time.realtimeSinceStartup + refreshTimeOne;
						break;
					case 2:
						nextRefresh = Time.realtimeSinceStartup + refreshTimeTwo;
						break;
				}
			}
		}

		public void SetLegends(bool isOn)
		{
			SetLegend(isOn);

			if (zoomInterface.ResourceToggle)
			{
				SetResourceLegend();
			}
		}

		private void SetLegend(bool isOn)
		{
			if (m_LegendBar == null)
			{
				return;
			}

			if (zoomInterface.LegendAvailable)
			{
				m_LegendBar.SetActive(isOn);
			}
			else
			{
				m_LegendBar.SetActive(false);
				return;
			}

			if (!isOn)
			{
				return;
			}

			if (m_LegendImage != null)
			{
				m_LegendImage.texture = zoomInterface.LegendImage;
			}

			if (zoomInterface.CurrentMapType == "Biome")
			{
				if (m_LegendLabelOne != null)
				{
					m_LegendLabelOne.gameObject.SetActive(false);
				}

				if (m_LegendLabelTwo != null)
				{
					m_LegendLabelTwo.gameObject.SetActive(false);
				}

				if (m_LegendLabelThree != null)
				{
					m_LegendLabelThree.gameObject.SetActive(false);
				}
			}
			else
			{
				IList<string> labels = zoomInterface.LegendLabels;

				if (labels == null || labels.Count != 3)
				{
					return;
				}

				if (m_LegendLabelOne != null)
				{
					m_LegendLabelOne.gameObject.SetActive(true);
					m_LegendLabelOne.OnTextUpdate.Invoke(labels[0]);
				}

				if (m_LegendLabelTwo != null)
				{
					m_LegendLabelTwo.gameObject.SetActive(true);
					m_LegendLabelTwo.OnTextUpdate.Invoke(labels[1]);
				}

				if (m_LegendLabelThree != null)
				{
					m_LegendLabelThree.gameObject.SetActive(true);
					m_LegendLabelThree.OnTextUpdate.Invoke(labels[2]);
				}
			}
		}

		public void SetResourceLegend()
		{
			if (m_ResourceLegendImage != null)
			{
				m_ResourceLegendImage.texture = zoomInterface.ResourceLegendImage;
			}

			Vector2 res = zoomInterface.ResourceLegendLabels;

			if (m_ResourceLegendLabelOne != null)
			{
				m_ResourceLegendLabelOne.OnTextUpdate.Invoke(res.x.ToString(res.x < 0.1 ? "P1" : "P0"));
			}

			if (m_ResourceLegendLabelTwo != null)
			{
				m_ResourceLegendLabelTwo.OnTextUpdate.Invoke(res.y.ToString(res.y < 0.1 ? "P1" : "P0"));
			}
		}

		private void SetFlagIcons(IList<MapLabelInfo> flags)
		{
			if (flags == null)
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < flags.Count; i++)
			{
				MapLabelInfo info = flags[i];

				createFlag(info);
			}
		}

		private void createFlag(MapLabelInfo info)
		{
			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(info);

			flagLabels.Add(mapLabel);
		}

		private void SetAnomalyIcons(Dictionary<string, MapLabelInfo> anomalies)
		{
			if (anomalies == null)
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < anomalies.Count; i++)
			{
				string id = anomalies.ElementAt(i).Key;

				MapLabelInfo info;

				if (!anomalies.TryGetValue(id, out info))
				{
					continue;
				}

				createAnomaly(id, info);
			}
		}

		private void createAnomaly(string id, MapLabelInfo info)
		{
			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(id, info);

			anomalyLabels.Add(mapLabel);
		}

		private void SetROCIcons(IList<MapLabelInfo> rocs)
		{
			if (rocs == null)
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < rocs.Count; i++)
			{
				MapLabelInfo info = rocs[i];

				createROC(info);
			}
		}

		private void createROC(MapLabelInfo info)
		{
			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(info);

			rocLabels.Add(mapLabel);
		}

		private void SetWaypointIcons(Dictionary<int, MapLabelInfo> waypoints)
		{
			if (waypoints == null)
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < waypoints.Count; i++)
			{
				int id = waypoints.ElementAt(i).Key;

				MapLabelInfo info;

				if (!waypoints.TryGetValue(id, out info))
				{
					continue;
				}

				createWaypoint(id, info);
			}
		}

		private SCAN_MapLabel createWaypoint(int id, MapLabelInfo info, bool temp = false)
		{
			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return null;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(id, info);

			if (!temp)
			{
				waypointLabels.Add(mapLabel);
			}

			return mapLabel;
		}

		private void SetVesselIcon(KeyValuePair<Guid, MapLabelInfo> vessel)
		{
			if (vessel.Value.label == "null")
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(vessel.Key, vessel.Value);

			vesselLabel = mapLabel;
		}

		private void SetOrbitIcons(int count)
		{
			if (zoomInterface == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < count; i++)
			{
				SimpleLabelInfo info = zoomInterface.OrbitInfo(i);

				CreateOrbitIcon(info);
			}
		}

		private void CreateOrbitIcon(SimpleLabelInfo info)
		{
			GameObject labelObj = new GameObject("SCAN_SimpleLabel");

			SCAN_SimpleLabel label = labelObj.AddComponent<SCAN_SimpleLabel>();

			if (label == null)
			{
				return;
			}

			label.transform.SetParent(m_ZoomImage.transform, false);

			label.Setup(info);

			orbitLabels.Add(label);
		}

		private void SetOrbitMapIcons(Dictionary<string, MapLabelInfo> orbitLabels)
		{
			if (orbitLabels == null)
			{
				return;
			}

			if (m_MapLabelPrefab == null || m_ZoomImage == null)
			{
				return;
			}

			for (int i = 0; i < orbitLabels.Count; i++)
			{
				string id = orbitLabels.ElementAt(i).Key;

				MapLabelInfo info;

				if (!orbitLabels.TryGetValue(id, out info))
				{
					continue;
				}

				CreateOrbitMapIcon(id, info);
			}
		}

		private void CreateOrbitMapIcon(string id, MapLabelInfo info)
		{
			SCAN_MapLabel mapLabel = Instantiate(m_MapLabelPrefab).GetComponent<SCAN_MapLabel>();

			if (mapLabel == null)
			{
				return;
			}

			mapLabel.transform.SetParent(m_ZoomImage.transform, false);

			mapLabel.Setup(id, info);

			orbitIconLabels.Add(mapLabel);
		}

		private void ClearIcons()
		{
			for (int i = waypointLabels.Count - 1; i >= 0; i--)
			{
				SCAN_MapLabel m = waypointLabels[i];

				m.gameObject.SetActive(false);
				Destroy(m.gameObject);
			}

			for (int i = anomalyLabels.Count - 1; i >= 0; i--)
			{
				SCAN_MapLabel m = anomalyLabels[i];

				m.gameObject.SetActive(false);
				Destroy(m.gameObject);
			}

			for (int i = rocLabels.Count - 1; i >= 0; i--)
			{
				SCAN_MapLabel m = rocLabels[i];

				m.gameObject.SetActive(false);
				Destroy(m.gameObject);
			}

			for (int i = flagLabels.Count - 1; i >= 0; i--)
			{
				SCAN_MapLabel m = flagLabels[i];

				m.gameObject.SetActive(false);
				Destroy(m.gameObject);
			}

			for (int i = orbitLabels.Count - 1; i >= 0; i--)
			{
				SCAN_SimpleLabel s = orbitLabels[i];

				s.gameObject.SetActive(false);
				Destroy(s.gameObject);
			}

			for (int i = orbitIconLabels.Count - 1; i >= 0; i--)
			{
				SCAN_MapLabel m = orbitIconLabels[i];

				m.gameObject.SetActive(false);
				Destroy(m.gameObject);
			}

			if (vesselLabel != null)
			{
				vesselLabel.gameObject.SetActive(false);
				Destroy(vesselLabel.gameObject);
			}

			DestroyWaypoint(tempWaypointLabel);

			flagLabels.Clear();
			anomalyLabels.Clear();
			rocLabels.Clear();
			waypointLabels.Clear();
			orbitLabels.Clear();
			orbitIconLabels.Clear();
			vesselLabel = null;
		}

		public void RefreshIcons()
		{
			ClearIcons();

			SetIcons();
		}

		private void SetIcons()
		{
			if (zoomInterface == null)
			{
				return;
			}

			if (zoomInterface.IconsToggle)
			{
				SetFlagIcons(zoomInterface.FlagInfoList);

				SetAnomalyIcons(zoomInterface.AnomalyInfoList);

				SetROCIcons(zoomInterface.ROCInfoList);

				if (zoomInterface.ShowWaypoint)
				{
					SetWaypointIcons(zoomInterface.WaypointInfoList);
				}
			}

			if (zoomInterface.OrbitToggle && zoomInterface.ShowOrbit)
			{
				SetOrbitIcons(zoomInterface.OrbitSteps);
				SetOrbitMapIcons(zoomInterface.OrbitLabelList);
			}

			SetVesselIcon(zoomInterface.VesselInfo);
		}

		// A pan or wheel gesture moves the view without a pass restart, so no RefreshIcons event follows it:
		// these labels would hold their pre-gesture anchoredPositions until some later toggle rebuilt them.
		// While the logic layer reports itself interacting - and once more on the frame it settles - re-query
		// the same info lists (their positions come from the live projection) and slide the existing labels onto
		// them. Nothing is created or destroyed here: a list whose membership changed mid-gesture is skipped,
		// and the next full RefreshIcons reconciles it.
		private void UpdateDynamicIconPositions()
		{
			if (zoomInterface == null)
			{
				return;
			}

			if (zoomInterface.IconsToggle)
			{
				UpdateFlagPositions(zoomInterface.FlagInfoList);

				UpdateAnomalyPositions(zoomInterface.AnomalyInfoList);

				UpdateROCPositions(zoomInterface.ROCInfoList);

				if (zoomInterface.ShowWaypoint)
				{
					UpdateWaypointPositions(zoomInterface.WaypointInfoList);
				}
			}
		}

		private void UpdateFlagPositions(IList<MapLabelInfo> flags)
		{
			if (flags == null || flags.Count != flagLabels.Count)
			{
				return;   // membership changed under the gesture: leave it to the next RefreshIcons
			}

			for (int i = 0; i < flags.Count; i++)
			{
				flagLabels[i].UpdatePositionActivation(flags[i]);
			}
		}

		private void UpdateAnomalyPositions(Dictionary<string, MapLabelInfo> anomalies)
		{
			if (anomalies == null)
			{
				return;
			}

			for (int i = 0; i < anomalyLabels.Count; i++)
			{
				SCAN_MapLabel label = anomalyLabels[i];

				MapLabelInfo info;

				if (label != null && !string.IsNullOrEmpty(label.StringID) && anomalies.TryGetValue(label.StringID, out info))
				{
					label.UpdatePositionActivation(info);
				}
			}
		}

		private void UpdateROCPositions(IList<MapLabelInfo> rocs)
		{
			if (rocs == null || rocs.Count != rocLabels.Count)
			{
				return;   // membership changed under the gesture: leave it to the next RefreshIcons
			}

			for (int i = 0; i < rocs.Count; i++)
			{
				rocLabels[i].UpdatePositionActivation(rocs[i]);
			}
		}

		private void UpdateWaypointPositions(Dictionary<int, MapLabelInfo> waypoints)
		{
			if (waypoints == null)
			{
				return;
			}

			for (int i = 0; i < waypointLabels.Count; i++)
			{
				SCAN_MapLabel label = waypointLabels[i];

				MapLabelInfo info;

				if (label != null && waypoints.TryGetValue(label.IntID, out info))
				{
					label.UpdatePositionActivation(info);
				}
			}
		}

		private void ResetText()
		{
			if (zoomInterface == null)
			{
				return;
			}

			if (m_ZoomLevel != null)
			{
				m_ZoomLevel.OnTextUpdate.Invoke(zoomInterface.ZoomLevelText);
			}

			if (m_Title != null)
			{
				m_Title.OnTextUpdate.Invoke(zoomInterface.MapCenterText);
			}
		}

		public void OnEnterLegend(BaseEventData eventData)
		{
			if (zoomInterface == null || !zoomInterface.LegendToggle || !zoomInterface.LegendTooltips)
			{
				return;
			}

			if (_tooltip != null)
			{
				CloseTooltip();
			}

			tooltipOn = true;
			OpenTooltip();
		}

		public void OnExitLegend(BaseEventData eventData)
		{
			if (zoomInterface == null || !zoomInterface.LegendToggle || !zoomInterface.LegendTooltips)
			{
				return;
			}

			tooltipOn = false;
			CloseTooltip();
		}

		private void OpenTooltip()
		{
			if (m_TooltipPrefab == null || zoomInterface.TooltipCanvas == null)
			{
				return;
			}

			_tooltip = Instantiate(m_TooltipPrefab).GetComponent<SCAN_Tooltip>();

			if (_tooltip == null)
			{
				return;
			}

			_tooltip.transform.SetParent(zoomInterface.TooltipCanvas.transform, false);
			_tooltip.transform.SetAsLastSibling();

			_tooltip.Setup(zoomInterface.TooltipCanvas, "_", zoomInterface.Scale);
		}

		private void CloseTooltip()
		{
			if (_tooltip == null)
			{
				return;
			}

			_tooltip.gameObject.SetActive(false);
			Destroy(_tooltip.gameObject);
			_tooltip = null;
		}

		public void OnEnterMap(BaseEventData eventData)
		{
			inMap = true;

			if (m_ReadoutBar != null)
			{
				m_ReadoutBar.SetActive(true);
			}
		}

		public void OnExitMap(BaseEventData eventData)
		{
			inMap = false;

			if (m_ReadoutBar != null)
			{
				m_ReadoutBar.SetActive(false);
			}

			if (m_ReadoutText != null)
			{
				m_ReadoutText.OnTextUpdate.Invoke("");
			}
		}

		public void OnClickMap(BaseEventData eventData)
		{
			if (!inMap || zoomInterface == null || m_ZoomImage == null || !(eventData is PointerEventData))
			{
				return;
			}

			if (suppressMapClick && Time.time - suppressMapClickAt < 0.25f)
			{
				suppressMapClick = false;   // the pointer-up that ends a pan drag is not a zoom click

				return;
			}

			OnPointerDown((PointerEventData)eventData);

			Vector2 pos;

			RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, Input.mousePosition, zoomInterface.MainCanvas.worldCamera, out pos);

			if (waypointSelecting)
			{
				DestroyWaypoint(tempWaypointLabel);

				SetWaypoint(pos);
			}
			else
			{
				zoomInterface.ClickMap((int)((PointerEventData)eventData).button, pos);

				UpdateMapData(true);
			}
		}

		private void SetWaypoint(Vector2 p)
		{
			Vector2 mapPos = new Vector2(p.x, p.y + zoomInterface.Size.y);

			MapLabelInfo info = new MapLabelInfo()
			{
				label = "",
				image = zoomInterface.WaypointSprite,
				pos = mapPos,
				baseColor = Color.white,
				flash = false,
				width = 20,
				alignBottom = 10,
				show = true
			};

			tempWaypointLabel = createWaypoint(0, info, true);
		}

		public void OnBeginDrag(PointerEventData eventData)
		{
			if (rect == null)
			{
				return;
			}

			mouseStart = eventData.position;
			windowStart = rect.position;
			mapPanning = false;
			suppressMapClick = false;

			// Right-drag over the map pans it: the ground point under the cursor is grabbed and pinned to
			// the pointer. Any other drag - or a right-drag off the map itself - still moves the window.
			if (eventData.button == PointerEventData.InputButton.Right && !waypointSelecting && m_ZoomImage != null && zoomInterface != null)
			{
				Camera cam = zoomInterface.MainCanvas != null ? zoomInterface.MainCanvas.worldCamera : null;
				Vector2 local;

				if (RectTransformUtility.RectangleContainsScreenPoint(m_ZoomImage.rectTransform, eventData.position, cam)
					&& RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, eventData.position, cam, out local))
				{
					EnsureMapUnlocked();

					mapPanning = true;
					zoomInterface.PanStart(local);
				}
			}
		}

		public void OnDrag(PointerEventData eventData)
		{
			if (rect == null)
			{
				return;
			}

			if (mapPanning && zoomInterface != null)
			{
				Camera cam = zoomInterface.MainCanvas != null ? zoomInterface.MainCanvas.worldCamera : null;
				Vector2 local;

				if (RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, eventData.position, cam, out local))
				{
					zoomInterface.PanMove(local);

					// Past a few pixels this is a drag, not the click that follows it: the map's own click
					// handler must not also zoom.
					if (!suppressMapClick && (eventData.position - mouseStart).sqrMagnitude > 25f)
					{
						suppressMapClick = true;
						suppressMapClickAt = Time.time;
					}

					ResetText();
				}

				return;
			}
			rect.position = windowStart + (Vector3)(eventData.position - mouseStart);

			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.ClampToScreen(rect);
		}

		public void OnEndDrag(PointerEventData eventData)
		{
			if (rect == null || zoomInterface == null)
			{
				return;
			}

			if (mapPanning)
			{
				mapPanning = false;
				zoomInterface.EndPan();
				ResetText();

				return;   // the window did not move with this drag; its position stands
			}
			zoomInterface.Position = new Vector2(rect.anchoredPosition.x, rect.anchoredPosition.y);
		}

		public void OnStartResize(BaseEventData eventData)
		{
			if (m_MapLayout == null)
			{
				return;
			}

			if (!(eventData is PointerEventData))
			{
				return;
			}

			resizing = true;

			mouseStart = ((PointerEventData)eventData).position;
			resizeStart = new Vector2(m_MapLayout.preferredWidth, m_MapLayout.preferredHeight);

			ClearIcons();
		}

		public void OnResize(BaseEventData eventData)
		{
			if (m_MapLayout == null)
			{
				return;
			}

			if (!(eventData is PointerEventData))
			{
				return;
			}

			float width = resizeStart.x + (((PointerEventData)eventData).position.x - mouseStart.x);
			float height = resizeStart.y - (((PointerEventData)eventData).position.y - mouseStart.y);

			if (width < m_MapLayout.minWidth)
			{
				width = m_MapLayout.minWidth;
			}
			else if (width > m_MaxWidth)
			{
				width = m_MaxWidth;
			}

			if (height < m_MapLayout.minHeight)
			{
				height = m_MapLayout.minHeight;
			}
			else if (height > m_MaxHeight)
			{
				height = m_MaxHeight;
			}

			if (width % 2 != 0)
			{
				width += 1;
			}

			if (width % 4 != 0)
			{
				width += 2;
			}

			if (height % 2 != 0)
			{
				height += 1;
			}

			if (height % 4 != 0)
			{
				height += 2;
			}

			m_MapLayout.preferredWidth = width;
			m_MapLayout.preferredHeight = height;
		}

		public void OnEndResize(BaseEventData eventData)
		{
			if (m_MapLayout == null || zoomInterface == null)
			{
				return;
			}

			resizing = false;

			zoomInterface.Size = new Vector2(m_MapLayout.preferredWidth - 8, m_MapLayout.preferredHeight - 8);

			UpdateMapData(true);
		}

		public void OnScroll(PointerEventData eventData)
		{
			if (zoomInterface == null || waypointSelecting || dropDown != null || m_ZoomImage == null || !(eventData is PointerEventData))
			{
				return;
			}

			float delta = ((PointerEventData)eventData).scrollDelta.y;

			if (Mathf.Approximately(delta, 0f))
			{
				return;
			}

			TryWheelZoom(delta);
		}

		// Wheel zoom over the map image, anchored at the cursor. Both this frame's ugui scroll dispatch and the polled
		// wheel in PollMapInput funnel through here; the frame stamp keeps one notch from being applied twice.
		private void TryWheelZoom(float delta)
		{
			if (Time.frameCount == lastWheelZoomFrame || zoomInterface == null || m_ZoomImage == null)
			{
				return;
			}

			// Only over the map itself: a wheel elsewhere in the window leaves the controls alone.
			Camera cam = zoomInterface.MainCanvas != null ? zoomInterface.MainCanvas.worldCamera : null;
			Vector3 mouse = Input.mousePosition;

			if (!RectTransformUtility.RectangleContainsScreenPoint(m_ZoomImage.rectTransform, mouse, cam))
			{
				return;
			}

			lastWheelZoomFrame = Time.frameCount;

			EnsureMapUnlocked();

			Vector2 local;

			if (RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, mouse, cam, out local))
			{
				// Proportional to the wheel - a notch mouse steps 1, a smooth-scroll wheel fractions - and
				// anchored at the cursor; the logic layer settles with one authoritative pass when it quiets.
				zoomInterface.ZoomAt(Mathf.Pow(1.25f, Mathf.Clamp(delta, -4f, 4f)), local);

				ResetText();
			}
		}

		// KSP's patched EventTrigger - the one this prefab wires for map clicks and legend hovers - also implements the
		// drag and scroll interfaces, so a pointer drag or wheel over the map is consumed by it before those events can
		// bubble up to this window. Right-drag panning and wheel zooming are therefore driven from raw input while the
		// pointer is over the map image; clicks still arrive through the prefab's own wiring (OnClickMap), whose suppress
		// flag keeps a pan gesture's trailing pointer-up from snapping or zooming the map afterwards. Nothing here is
		// forwarded to anything below: the window's graphics take the raycast first, and the polled gestures only ever
		// move this map.
		private void PollMapInput()
		{
			if (zoomInterface == null || m_ZoomImage == null)
			{
				return;
			}

			Camera cam = zoomInterface.MainCanvas != null ? zoomInterface.MainCanvas.worldCamera : null;
			Vector3 mouse = Input.mousePosition;

			bool overMap = RectTransformUtility.RectangleContainsScreenPoint(m_ZoomImage.rectTransform, mouse, cam);

			if (overMap && !waypointSelecting && dropDown == null)
			{
				float wheel = Input.mouseScrollDelta.y;

				if (!Mathf.Approximately(wheel, 0f))
				{
					TryWheelZoom(wheel);
				}
			}

			if (Input.GetMouseButtonDown(1))
			{
				pollPressPos = mouse;
				suppressMapClick = false;   // a fresh gesture starts from a clean slate

				if (overMap && !waypointSelecting)
				{
					Vector2 local;

					if (RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, mouse, cam, out local))
					{
						EnsureMapUnlocked();

						zoomInterface.PanStart(local);

						pollPanning = true;
					}
				}
			}

			if (!pollPanning)
			{
				return;
			}

			if (!Input.GetMouseButton(1))
			{
				EndPanGesture();

				return;
			}

			Vector2 pos;

			if (RectTransformUtility.ScreenPointToLocalPointInRectangle(m_ZoomImage.rectTransform, mouse, cam, out pos))
			{
				zoomInterface.PanMove(pos);

				// Past a few pixels this is a drag, not the click that follows it: the map's own click handler must
				// not also snap or zoom.
				if (!suppressMapClick && ((Vector2)mouse - pollPressPos).sqrMagnitude > 25f)
				{
					suppressMapClick = true;
					suppressMapClickAt = Time.time;
				}

				ResetText();
			}
		}

		private void EndPanGesture()
		{
			pollPanning = false;

			if (zoomInterface != null)
			{
				zoomInterface.EndPan();
			}

			suppressMapClickAt = Time.time;   // bound how long the trailing click stays suppressed

			ResetText();
		}

		// A pan or a wheel zoom is a deliberate move away from the vessel: release the lock first so
		// follow-mode does not fight it, with the same sprite and toolbar bookkeeping LockVessel does.
		private void EnsureMapUnlocked()
		{
			if (zoomInterface != null && zoomInterface.VesselLock)
			{
				LockVessel();
			}
		}
		public void OnPointerDown(PointerEventData eventData)
		{
			transform.SetAsLastSibling();

			if (dropDown == null)
			{
				return;
			}

			RectTransform r = dropDown.GetComponent<RectTransform>();

			if (r == null)
			{
				return;
			}

			if (RectTransformUtility.RectangleContainsScreenPoint(r, eventData.position, eventData.pressEventCamera))
			{
				return;
			}

			dropDown.FadeOut();
			dropDown = null;

			if (m_DropDownToggles != null)
			{
				m_DropDownToggles.SetAllTogglesOff();
			}
		}

		public void UpdateTitle(string text)
		{
			if (m_Title == null)
			{
				return;
			}

			m_Title.OnTextUpdate.Invoke(text);
		}

		public void UpdateMapTexture(Texture map)
		{
			if (m_ZoomImage == null)
			{
				return;
			}

			m_ZoomImage.texture = map;
		}

		public void UpdateMapData(bool text)
		{
			if (text || zoomInterface.VesselLock)
			{
				ResetText();
			}

			ResetRefreshState(zoomInterface.MapRefresh);

			RefreshIcons();

			if (zoomInterface.ResourceToggle)
			{
				SetResourceLegend();
			}

			SetLegend(zoomInterface.LegendToggle);
		}

		public void ToggleWindowState()
		{
			if (zoomInterface == null)
			{
				return;
			}

			int i = zoomInterface.WindowState + 1;

			if (i > 2)
			{
				i = 0;
			}

			zoomInterface.WindowState = i;

			SetWindowState(i);
		}

		public void ToggleZoomMapRefresh()
		{
			if (zoomInterface == null)
			{
				return;
			}

			int i = zoomInterface.MapRefresh + 1;

			if (i > 2)
			{
				i = 0;
			}

			zoomInterface.MapRefresh = i;

			SetRefreshState(i);
		}

		public void ToggleTypeSelection(bool isOn)
		{
			if (dropDown != null)
			{
				dropDown.FadeOut(true);
				dropDown = null;
			}

			if (!isOn)
			{
				return;
			}

			if (zoomInterface == null || m_DropDownPrefab == null || m_MapTypeMenu == null)
			{
				return;
			}

			dropDown = Instantiate(m_DropDownPrefab).GetComponent<SCAN_DropDown>();

			if (dropDown == null)
			{
				return;
			}

			dropDown.transform.SetParent(m_MapTypeMenu, false);

			dropDown.Setup(zoomInterface.MapTypes, zoomInterface.CurrentMapType);

			dropDown.OnSelectUpdate.AddListener(new UnityEngine.Events.UnityAction<string>(SetType));
		}

		private void SetType(string selection)
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.CurrentMapType = selection;

			dropDown.FadeOut();
			dropDown = null;

			if (m_DropDownToggles != null)
			{
				m_DropDownToggles.SetAllTogglesOff();
			}

			UpdateMapData(false);
		}

		public void ToggleResourceSelection(bool isOn)
		{
			if (dropDown != null)
			{
				dropDown.FadeOut(true);
				dropDown = null;
			}

			if (!isOn)
			{
				return;
			}

			if (zoomInterface == null || m_DropDownPrefab == null || m_ResourceMenu == null)
			{
				return;
			}

			dropDown = Instantiate(m_DropDownPrefab).GetComponent<SCAN_DropDown>();

			if (dropDown == null)
			{
				return;
			}

			dropDown.transform.SetParent(m_ResourceMenu, false);

			dropDown.Setup(zoomInterface.Resources, zoomInterface.CurrentResource);

			dropDown.OnSelectUpdate.AddListener(new UnityEngine.Events.UnityAction<string>(SetResource));
		}

		private void SetResource(string selection)
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.CurrentResource = selection;

			loaded = false;
			if (m_ResourceToggle != null)
			{
				m_ResourceToggle.isOn = true;
			}

			loaded = true;

			zoomInterface.ResourceToggle = true;

			dropDown.FadeOut();
			dropDown = null;

			if (m_DropDownToggles != null)
			{
				m_DropDownToggles.SetAllTogglesOff();
			}

			UpdateMapData(false);
		}

		public void RefreshMap()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.RefreshMap();

			UpdateMapData(false);
		}

		public void ToggleColor(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.ColorToggle = isOn;

			UpdateMapData(false);
		}

		public void ToggleTerminator(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.TerminatorToggle = isOn;

			UpdateMapData(false);
		}

		public void ToggleOrbit(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.OrbitToggle = isOn;

			RefreshIcons();
		}

		public void ToggleIcons(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.IconsToggle = isOn;

			RefreshIcons();
		}

		public void ToggleLegend(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.LegendToggle = isOn;

			SetLegend(isOn);
		}

		public void ToggleResource(bool isOn)
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.ResourceToggle = isOn;

			if (m_ResourceBar != null)
			{
				m_ResourceBar.SetActive(isOn);
			}

			UpdateMapData(false);
		}

		public void SyncVessel()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.VesselSync();

			UpdateMapData(false);
		}

		public void LockVessel()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.VesselLock = !zoomInterface.VesselLock;

			if (m_VesselLockImage != null && m_VesselLock != null && m_VesselUnlock != null)
			{
				m_VesselLockImage.sprite = zoomInterface.VesselLock ? m_VesselLock : m_VesselUnlock;
			}

			if (m_MapMoveObject != null)
			{
				m_MapMoveObject.SetActive(!zoomInterface.VesselLock);
			}

			UpdateMapData(false);
		}

		public void ToggleZoomPersist()
		{
			if (!loaded || zoomInterface == null)
			{
				return;
			}

			zoomInterface.ZoomPersist = !zoomInterface.ZoomPersist;

			if (m_ZoomPersistImage != null && m_ZoomPersistSprite != null && m_ZoomForgetSprite != null)
			{
				m_ZoomPersistImage.sprite = zoomInterface.ZoomPersist ? m_ZoomPersistSprite : m_ZoomForgetSprite;
			}
		}

		public void ZoomOut()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.ZoomMap(false);

			UpdateMapData(true);
		}

		public void ZoomIn()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.ZoomMap(true);

			UpdateMapData(true);
		}

		public void MoveLeft()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.MoveMap(0);

			UpdateMapData(true);
		}

		public void MoveRight()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.MoveMap(1);

			UpdateMapData(true);
		}

		public void MoveUp()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.MoveMap(2);

			UpdateMapData(true);
		}

		public void MoveDown()
		{
			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.MoveMap(3);

			UpdateMapData(true);
		}

		public void GenerateWaypoint()
		{
			waypointSelecting = !waypointSelecting;

			DestroyWaypoint(tempWaypointLabel);
			DestroyWaypoint(hoverWaypointLabel);

			if (zoomInterface == null)
			{
				return;
			}

			zoomInterface.LockInput = false;

			if (m_WaypointBar != null)
			{
				m_WaypointBar.SetActive(waypointSelecting);
			}

			if (waypointSelecting)
			{
				HoverWaypoint();

				if (m_MechJebButton != null)
				{
					m_MechJebButton.SetActive(zoomInterface.MechJebAvailable);
				}

				if (m_WaypointInput != null)
				{
					if (string.IsNullOrEmpty(waypoint))
					{
						m_WaypointInput.OnTextUpdate.Invoke(zoomInterface.RandomWaypoint);
					}
					else
					{
						m_WaypointInput.OnTextUpdate.Invoke(waypoint);
					}
				}
			}
		}

		private void HoverWaypoint()
		{
			MapLabelInfo info = new MapLabelInfo()
			{
				label = "",
				image = zoomInterface.WaypointSprite,
				pos = new Vector2(),
				baseColor = Color.white,
				flashColor = Color.red,
				flash = true,
				width = 20,
				alignBottom = 10,
				show = false
			};

			hoverWaypointLabel = createWaypoint(0, info, true);
		}

		public void OnInputClick(BaseEventData eventData)
		{
			if (!(eventData is PointerEventData) || zoomInterface == null)
			{
				return;
			}

			if (((PointerEventData)eventData).button != PointerEventData.InputButton.Left)
			{
				return;
			}

			zoomInterface.LockInput = true;
		}

		public void RefreshWaypoint()
		{
			DestroyWaypoint(tempWaypointLabel);

			if (zoomInterface == null || m_WaypointInput == null)
			{
				return;
			}

			m_WaypointInput.OnTextUpdate.Invoke(zoomInterface.RandomWaypoint);

			waypoint = "";
		}

		public void SetWaypoint()
		{
			if (zoomInterface == null || m_WaypointInput == null)
			{
				return;
			}

			waypoint = "";

			if (tempWaypointLabel != null)
			{
				zoomInterface.SetWaypoint(m_WaypointInput.Text, tempWaypointLabel.Info.pos);
			}

			GenerateWaypoint();

			RefreshIcons();

			waypointSelecting = false;
		}

		public void CancelWaypoint()
		{
			GenerateWaypoint();

			RefreshIcons();

			waypointSelecting = false;
		}

		public void MechJebLanding()
		{
			if (zoomInterface == null)
			{
				return;
			}

			waypoint = "";

			if (tempWaypointLabel != null)
			{
				zoomInterface.SetMJWaypoint(tempWaypointLabel.Info.pos);
			}

			GenerateWaypoint();

			RefreshIcons();

			waypointSelecting = false;
		}

		private void DestroyWaypoint(SCAN_MapLabel waypoint)
		{
			if (waypoint != null)
			{
				waypoint.gameObject.SetActive(false);
				Destroy(waypoint.gameObject);
				waypoint = null;
			}
		}
	}
}
