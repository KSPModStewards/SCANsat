#region license
/* 
 * [Scientific Committee on Advanced Navigation]
 * 			S.C.A.N. Satellite
 *
 * SCAN_InputBlocker - Script for reporting pointer enter/exit over a window so the plugin side can hold an input lock
 * 
 * Copyright (c)2014 David Grandy <david.grandy@gmail.com>;
 * Copyright (c)2014 technogeeky <technogeeky@gmail.com>;
 * Copyright (c)2014 (Your Name Here) <your email here>; see LICENSE.txt for licensing details.
 */
#endregion

using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace SCANsat.Unity
{
	/// <summary>
	/// Attach to a SCANsat window's root object. Reports pointer enter/exit so the plugin side (which owns the KSP
	/// assembly references) can hold an InputLockManager control lock while the mouse is over the window: without it,
	/// keyboard and gamepad input falls through the UI to the vessel even with the cursor on a map or panel. The lock
	/// state is always released on exit and on destruction, so a window that dies under the cursor - closed while
	/// hovered, destroyed by a scene change - can never leave a stale control lock behind.
	/// </summary>
	public class SCAN_InputBlocker : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
	{
		private bool _locked;

		/// <summary>Invoked with true when the pointer enters the window and false when it leaves or the window is destroyed.</summary>
		public Action<bool> OnLockChanged;

		public void OnPointerEnter(PointerEventData eventData)
		{
			SetLocked(true);
		}

		public void OnPointerExit(PointerEventData eventData)
		{
			SetLocked(false);
		}

		private void OnDestroy()
		{
			SetLocked(false);
		}

		private void SetLocked(bool locked)
		{
			if (_locked == locked)
			{
				return;
			}

			_locked = locked;

			if (OnLockChanged != null)
			{
				OnLockChanged.Invoke(locked);
			}
		}
	}
}
