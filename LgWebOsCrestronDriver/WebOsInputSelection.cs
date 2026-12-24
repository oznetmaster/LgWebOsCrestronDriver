// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause. See LICENSE.

namespace LgWebOsCrestronDriver;

// All operations run under the session I/O lock. Time is monotonic, in milliseconds.
// Only a requested route can start a correction. A saved input at boot is not a request.
internal sealed class WebOsInputSelection
	{
	internal enum Step
		{
		Publish, Wait, Select, Retry, GiveUp
		}

	internal const long WAKE_WINDOW = 9000;
	private const long RETRY_DELAY = 2000;
	private long _wakeEnd;
	private long _end;
	private long _nextWrite;
	private int _writes;
	private bool _waking;
	private bool _matched;

	internal string? Target
		{
		get;
		private set;
		}

	internal void Wake ()
		{
		_waking = true;
		_wakeEnd = 0;
		}

	internal void Request (string input)
		{
		if (Target == input)
			{
			return; // Home can dispatch matching video and audio separately.
			}

		ClearTarget ();
		Target = input;
		}

	// The room recovery path may find its new source already active. Cancel any
	// outstanding correction for a previous source without another TV command.
	internal void AlreadySelected (string input, long now)
		{
		if (now >= _wakeEnd)
			{
			ClearTarget ();
			}
		else
			{
			Request (input);
			_matched = true;
			}
		}

	internal void Stop ()
		{
		_waking = false;
		_wakeEnd = 0;
		ClearTarget ();
		}

	private void ClearTarget ()
		{
		Target = null;
		_end = _nextWrite = 0;
		_writes = 0;
		_matched = false;
		}

	// Called once per awake feedback sample, even when the route arrives after power-on.
	internal Step Observe (long now, string? source)
		{
		if (_waking)
			{
			_waking = false;
			_wakeEnd = now + WAKE_WINDOW;
			}

		if (Target == null)
			{
			return Step.Publish;
			}

		if (_end == 0)
			{
			_end = now + WAKE_WINDOW;
			}

		if (_matched && now >= _wakeEnd)
			{
			ClearTarget ();
			return Step.Publish;
			}

		if (source == Target)
			{
			_matched = true;
			// A first matching HDMI app can be the previous session's foreground.
			if (now >= _wakeEnd || now >= _end)
				{
				ClearTarget ();
				}

			return Step.Publish;
			}

		if (now >= _end)
			{
			ClearTarget ();
			return Step.GiveUp;
			}

		if (now < _nextWrite)
			{
			return Step.Wait;
			}

		if (_writes == 2)
			{
			ClearTarget ();
			return Step.GiveUp;
			}

		_nextWrite = now + RETRY_DELAY;
		return ++_writes == 1 ? Step.Select : Step.Retry;
		}
	}