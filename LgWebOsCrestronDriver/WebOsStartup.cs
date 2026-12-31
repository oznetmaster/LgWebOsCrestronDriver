// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

// A session is created only after validating the wake configuration. Its initial
// graph contains inputs only when the saved TV endpoint matches this session.
internal sealed class WebOsStartup
	{
	private bool _wakeExpired;

	// An uncommanded standby can look exactly like a broken connection. Home
	// must still be able to request a wake. Never synthesize Off or send WOL
	// on a disconnect. Require fresh feedback after a failed wake.
	internal bool CanAcceptWake (int inputCount, bool pairingRejected) =>
		!_wakeExpired && inputCount > 0 && !pairingRejected;

	internal void PowerObserved () => _wakeExpired = false;
	internal void WakeExpired () => _wakeExpired = true;
	}
