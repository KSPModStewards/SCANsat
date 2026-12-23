#region license
/*  [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * ISCAN_ZoomMap - Interface for transfer of zoom map information
 * 
 * Copyright (c)2013 damny;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 DMagic
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using System;
using System.Collections.Generic;
using UnityEngine;

namespace SCANsat.Unity.Interfaces
{
	public interface ISCAN_ZoomMap
	{
		string Version { get; }

		string CurrentMapType { get; set; }

		string CurrentResource { get; set; }

		string ZoomLevelText { get; }

		string MapCenterText { get; }

		string RandomWaypoint { get; }

		bool IsVisible { get; set; }

		bool Rebuilding { get; }

		bool VesselLock { get; set; }

		bool ColorToggle { get; set; }

		bool TerminatorToggle { get; set; }

		bool OrbitToggle { get; set; }

		bool IconsToggle { get; set; }

		bool LegendToggle { get; set; }

		bool LegendAvailable { get; }

		bool ResourceToggle { get; set; }

		bool OrbitAvailable { get; }

		bool ShowOrbit { get; }

		bool ShowWaypoint { get; }

		bool ShowResource { get; }

		bool ShowVessel { get; }

		bool MechJebAvailable { get; }

		bool TooltipsOn { get; }

		bool LegendTooltips { get; }

		bool LockInput { get; set; }

		bool ZoomPersist { get; set; }

		int OrbitSteps { get; }

		int CurrentScene { get; }

		int WindowState { get; set; }

		int MapRefresh { get; set; }

		float Scale { get; }

		Sprite WaypointSprite { get; }

		Canvas MainCanvas { get; }

		Canvas TooltipCanvas { get; }

		Vector2 Position { get; set; }

		Vector2 Size { get; set; }

		Texture2D LegendImage { get; }

		Texture2D ResourceLegendImage { get; }

		Vector2 ResourceLegendLabels { get; }

		IList<string> MapTypes { get; }

		IList<string> Resources { get; }

		IList<string> LegendLabels { get; }

		Dictionary<string, MapLabelInfo> OrbitLabelList { get; }

		IList<MapLabelInfo> FlagInfoList { get; }

		Dictionary<string, MapLabelInfo> AnomalyInfoList { get; }

		IList<MapLabelInfo> ROCInfoList { get; }

		Dictionary<int, MapLabelInfo> WaypointInfoList { get; }

		KeyValuePair<Guid, MapLabelInfo> VesselInfo { get; }

		string MapInfo(Vector2 rectPosition);

		string TooltipText(float xPos);

		void ClampToScreen(RectTransform rect);

		void RefreshMap();

		void Update();

		void VesselSync();

		void MoveMap(int i);

		void ZoomMap(bool zoom);

		void SetWaypoint(string id, Vector2 pos);

		void SetMJWaypoint(Vector2 pos);

		// A click on the map image at pos (a local point of it). Only the middle button acts: recentring there.
		// Left and right clicks used to zoom out / in at the point; the smooth pan and wheel controls replaced them.
		void ClickMap(int button, Vector2 pos);

		// Right-drag pan: the ground point under anchorLocal at PanStart stays pinned to it while the
		// pointer moves (positions are local points of the map image, as ClickMap's). EndPan schedules the
		// authoritative rebuild once the gesture has been quiet.

		void PanStart(Vector2 anchorLocal);

		void PanMove(Vector2 currentLocal);

		void EndPan();

		// Multiplicative zoom keeping the world point under anchorLocal fixed; factor > 1 zooms in.

		void ZoomAt(float factor, Vector2 anchorLocal);

		// True while a pan or zoom gesture is in flight or settling.

		bool Interacting { get; }
		SimpleLabelInfo OrbitInfo(int index);

		MapLabelInfo OrbitIconInfo(string id);

		Vector2 VesselPosition();
	}
}
