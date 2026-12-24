// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause. See LICENSE.

namespace LgWebOsCrestronDriver;

// Home sends the same discrete Unmute for a completed route and a user request.
// Only protect an explicit Mute that preceded new HDMI feedback during wake.
// The session serialises notifications and audio admission under its lifecycle gate.
internal sealed class WebOsStartupMute
	{
	private const long ROUTE_REPLY_MS = 1500;
	private long _wakeEnd;
	private long _replyEnd;
	private bool _waitingForOn;
	private bool _requested;

	internal void Waking ()
		{
		Reset ();
		_waitingForOn = true;
		}

	internal void Reset ()
		{
		_waitingForOn = false;
		_wakeEnd = 0;
		Cancel ();
		}

	internal void Cancel ()
		{
		_requested = false;
		_replyEnd = 0;
		}

	internal void OnFeedback (long now, bool changedInput)
		{
		if (_waitingForOn)
			{
			_waitingForOn = false;
			_wakeEnd = now + WebOsInputSelection.WAKE_WINDOW;
			}

		if (changedInput && _requested && now < _wakeEnd)
			{
			_replyEnd = Math.Min (_wakeEnd, now + ROUTE_REPLY_MS);
			}
		}

	internal bool Allow (bool mute, long now)
		{
		if (mute)
			{
			_requested = _waitingForOn || now < _wakeEnd;
			return true;
			}

		bool allow = now >= _replyEnd;
		Cancel ();
		return allow;
		}
	}