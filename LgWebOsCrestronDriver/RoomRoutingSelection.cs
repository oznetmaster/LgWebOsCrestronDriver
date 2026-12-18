// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

internal sealed class RoomRoutingSelection
	{
	private int? _source;
	private bool _pending;
	internal bool InitialRoute { get; private set; }

	internal bool Observe (int source, bool? displayAwake = null)
		{
		if (_source == source) return _pending;
		// Wait for power feedback at startup. Reconcile an awake display without waking one
		// that the user left in standby while Home retained an old source.
		if (!_source.HasValue && source > 0 && !displayAwake.HasValue) return false;
		InitialRoute = !_source.HasValue && source > 0;
		_pending = source > 0 && (!InitialRoute || displayAwake == true);
		_source = source;
		return _pending;
		}

	internal void Confirm (int source)
		{
		if (_source == source) _pending = false;
		}
	}
