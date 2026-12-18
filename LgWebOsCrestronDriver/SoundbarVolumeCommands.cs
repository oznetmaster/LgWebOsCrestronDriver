// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

internal sealed class SoundbarVolumeCommands
	{
	private (double Request, int Volume, int Maximum)? _lastJog;

	internal int GetTarget (double value, int volume, int maximum)
		{
		if (_lastJog == (value, volume, maximum)) return volume;

		int target = RoundToStep (value, maximum);
		double currentPercent = 100.0 * volume / maximum;
		double requestedPercent = value * 100;
		int direction = Math.Sign (requestedPercent - currentPercent);
		if (target != volume || direction == 0) return target;

		// Home can jog by 1% using the exact feedback or a whole-percent display value.
		bool homeJog = SamePercent (requestedPercent, currentPercent + direction) ||
			SamePercent (requestedPercent, Math.Floor (currentPercent + 1e-7) + direction) ||
			SamePercent (requestedPercent, Math.Ceiling (currentPercent - 1e-7) + direction);
		return homeJog ? volume + direction : target;
		}

	internal void Confirm (double value, int volume, int maximum)
		=> _lastJog = RoundToStep (value, maximum) == volume ? null : (value, volume, maximum);

	internal void Observe (int volume, int maximum)
		{
		if (_lastJog is { } last && (last.Volume != volume || last.Maximum != maximum)) _lastJog = null;
		}

	private static int RoundToStep (double value, int maximum) =>
		(int)Math.Round (value * maximum, MidpointRounding.AwayFromZero);

	private static bool SamePercent (double first, double second) => Math.Abs (first - second) < 1e-7;
	}
