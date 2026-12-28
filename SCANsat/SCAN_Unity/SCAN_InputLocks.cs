#region license
/* 
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * SCAN_InputLocks - Wires a window's pointer enter/exit to per-window InputLockManager control locks
 * 
 * Copyright (c)2014 David Grandy <david.grandy@gmail.com>;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using UnityEngine;
using SCANsat.Unity;

namespace SCANsat.SCAN_Unity
{
	/// <summary>
	/// The window MonoBehaviours live in SCANsat.Unity, which deliberately carries no KSP assembly references, so the
	/// InputLockManager calls cannot happen there. Each window root gets a SCAN_InputBlocker attached when it is opened;
	/// this helper wires its enter/exit reports to control locks named per window instance ("SCANsat UI &lt;instanceID&gt;"),
	/// which keeps two open windows from cancelling each other's lock and leaves the existing waypoint/text-input locks
	/// (a separate name, set through the ISCAN_* interfaces) untouched. The lock mask is ControlTypes.All rather than the
	/// ALLBUTCAMERAS it might naively be: that stock preset deliberately leaves CAMERACONTROLS/CAMERAMODES unlocked, so a
	/// right-drag over a window would keep rotating KSP's view around the vessel instead of being swallowed by the UI. All
	/// covers every control bit except the high ControlTypes.UI flags (UI is defined as ~All, so the two never overlap),
	/// which keeps stock UI input working while the cursor is over a window. The lock is removed on pointer exit and again
	/// when the window is destroyed (the blocker reports destruction as an exit), so no lock can outlive its window.
	/// </summary>
	internal static class SCAN_InputLocks
	{
		internal static void AttachWindow(GameObject window)
		{
			if (window == null || window.GetComponent<SCAN_InputBlocker>() != null)
			{
				return;
			}

			string lockName = "SCANsat UI " + window.GetInstanceID();

			SCAN_InputBlocker blocker = window.AddComponent<SCAN_InputBlocker>();

			blocker.OnLockChanged = locked =>
			{
				if (locked)
				{
					InputLockManager.SetControlLock(ControlTypes.All, lockName);
				}
				else
				{
					InputLockManager.RemoveControlLock(lockName);
				}
			};
		}
	}
}
