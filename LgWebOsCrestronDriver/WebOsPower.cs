// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause. See LICENSE.
using LgCrestronDisplay.Common;

namespace LgWebOsCrestronDriver;

// One instance per session. Only the command queue writes this state. Deadlines
// use the session stopwatch, never wall-clock time. The adapter performs I/O.
internal sealed class WebOsPower
	{
	internal enum Phase
		{
		Starting, Unavailable, Off, WakeQueued, Waking, CancelWake, On, Stopping, Rejected
		}

	internal enum Effect
		{
		None, Wake, RetryWake, Standby, RetryStandby, WakeExpired
		}

	internal const int COOLDOWN_MS = 5000;
	private const int WAKE_MS = 60000;
	private const int RETRY_MS = 8000;
	private const int STOP_MS = 15000;
	private long _wakeDeadline;
	private long _retryAt;
	private long _cooldownEnd;
	private long _stopDeadline;
	// A standby accepted during startup may not take effect. Only arm a
	// single retry for that request on this uninterrupted connection.
	private long _earlyOffUntil;
	private bool _retryStandby;
	private volatile Phase _phase = Phase.Starting;

	internal Phase State => _phase;

	internal long StandbyElapsed (long now) => now - _stopDeadline + STOP_MS;

	internal bool BlockingAudio => _phase is Phase.Stopping or Phase.CancelWake or Phase.Rejected;

	internal bool StartingWake => _phase is Phase.WakeQueued or Phase.Waking or Phase.CancelWake;

	internal DevicePowerState? Feedback => _phase switch
		{
			Phase.On => DevicePowerState.On,
			Phase.Off => DevicePowerState.Off,
			Phase.Stopping => DevicePowerState.PoweringOff,
			Phase.Waking or Phase.CancelWake or Phase.WakeQueued => DevicePowerState.PoweringOn,
			_ => null
			};

	internal Effect RequestWake (long now)
		{
		_retryStandby = false;
		switch (_phase)
			{
			case Phase.On:
			case Phase.Rejected:
			case Phase.WakeQueued:
				return Effect.None;
			case Phase.Waking:
			case Phase.CancelWake:
				_phase = Phase.Waking;
				if (now >= _wakeDeadline)
					{
					return BeginWake (now);
					}

				return Tick (now);
			default:
				if (now >= _cooldownEnd)
					{
					return BeginWake (now);
					}

				_phase = Phase.WakeQueued;
				return Effect.None;
			}
		}

	private Effect BeginWake (long now)
		{
		_phase = Phase.Waking;
		_wakeDeadline = now + WAKE_MS;
		_earlyOffUntil = now + STOP_MS;
		_retryAt = now + RETRY_MS;
		return Effect.Wake;
		}

	internal Effect RequestOff ()
		{
		switch (_phase)
			{
			case Phase.WakeQueued:
				_phase = Phase.Stopping;
				return Effect.None;
			case Phase.Waking:
				_phase = Phase.CancelWake;
				return Effect.None;
			case Phase.On:
			case Phase.Starting:
			case Phase.Unavailable:
				return Effect.Standby;
			default:
				return Effect.None;
			}
		}

	internal void StandbyAccepted (long now)
		{
		_phase = Phase.Stopping;
		// The five-second delay permits a deliberate new wake. It does not
		// prove standby. The old socket can still report On after 8.7 seconds.
		_cooldownEnd = now + COOLDOWN_MS;
		_stopDeadline = now + STOP_MS;
		_retryStandby = now < _earlyOffUntil;
		_earlyOffUntil = 0;
		}

	internal Effect Tick (long now)
		{
		if (_phase == Phase.WakeQueued && now >= _cooldownEnd)
			{
			return BeginWake (now);
			}

		if (_phase is not (Phase.Waking or Phase.CancelWake))
			{
			return Effect.None;
			}

		if (now >= _wakeDeadline)
			{
			return ExpireWake ();
			}

		if (_phase != Phase.Waking || now < _retryAt)
			{
			return Effect.None;
			}

		_retryAt = long.MaxValue;
		return Effect.RetryWake;
		}

	private Effect ExpireWake ()
		{
		_phase = Phase.Unavailable;
		return Effect.WakeExpired;
		}

	internal Effect Sample (long now, bool? on)
		{
		// Each row maps the current phase and one observed sample to the
		// next phase and an optional I/O action. Specific cases come first.
		(_phase, Effect action) = (_phase, on) switch
			{
				(Phase.Rejected or Phase.WakeQueued, _) => (_phase, Effect.None),
				(Phase.Stopping, false) => (Phase.Off, Effect.None),
				(Phase.Stopping, _) when now < _stopDeadline => (Phase.Stopping, Effect.None),
				// Acknowledged standby can outlive the final usable power reply.
				// Resolve unknown feedback like a lost socket at the same deadline.
				// A positive On sample still wins, including on the next poll.
				(Phase.Stopping, null) when _stopDeadline > 0 => (Phase.Off, Effect.None),
				(Phase.Stopping, true) when _retryStandby => (Phase.On, Effect.RetryStandby),
				(Phase.CancelWake, true) => (Phase.On, Effect.Standby),
				(_, true) => (Phase.On, Effect.None),
				(Phase.Waking or Phase.CancelWake, _) when now < _wakeDeadline => (_phase, Effect.None),
				(Phase.Waking or Phase.CancelWake, false) => (Phase.Off, Effect.WakeExpired),
				(Phase.Waking or Phase.CancelWake, null) => (Phase.Unavailable, Effect.WakeExpired),
				(_, false) => (Phase.Off, Effect.None),
				(Phase.Starting or Phase.Off, null) => (_phase, Effect.None),
				_ => (Phase.Unavailable, Effect.None)
				};
		if (_phase != Phase.Stopping)
			{
			_retryStandby = false;
			}

		if (_phase == Phase.Off)
			{
			_earlyOffUntil = 0;
			}

		return action;
		}

	internal void Disconnected (bool rejected)
		{
		_phase = (_phase, rejected) switch
			{
				(_, true) => Phase.Rejected,
				(Phase.Stopping, _) => Phase.Off,
				(Phase.On, _) => Phase.Unavailable,
				_ => _phase
				};
		_retryStandby = false;
		if (!StartingWake)
			{
			_earlyOffUntil = 0;
			}
		}
	}