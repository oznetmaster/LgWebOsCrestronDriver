// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

// A session is created only after validating the wake configuration. Its initial
// graph contains inputs only when the saved TV endpoint matches this session.
internal sealed class WebOsStartup
	{
	private bool _waitingForFirstPower = true;

	// Home must be able to deliver its first native wake while webOS is asleep.
	// This advertises command readiness only. It does not infer a power state.
	internal bool CanAcceptWake (int inputCount, bool pairingRejected) =>
		_waitingForFirstPower && inputCount > 0 && !pairingRejected;

	// Once the TV responds or a requested wake expires, use normal feedback only.
	internal void Finish () => _waitingForFirstPower = false;
	}