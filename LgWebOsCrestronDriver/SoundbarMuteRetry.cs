// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

internal static class SoundbarMuteRetry
	{
	internal static async Task<bool> RunAsync (Func<bool> stillRequested, Func<Task<bool>> tryConfirm,
		TimeSpan interval, CancellationToken token)
		{
		while (stillRequested ())
			{
			token.ThrowIfCancellationRequested ();
			if (await tryConfirm ().ConfigureAwait (false)) return true;
			await Task.Delay (interval, token).ConfigureAwait (false);
			}
		return false;
		}
	}
