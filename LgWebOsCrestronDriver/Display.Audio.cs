// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

using Crestron.DeviceDrivers.EntityModel;
using Crestron.DeviceDrivers.EntityModel.Data;
using Crestron.DeviceDrivers.SDK;
using Crestron.DeviceDrivers.SDK.EntityModel;
using Crestron.DeviceDrivers.SDK.EntityModel.Attributes;

using LgCrestronDisplay.Common;

using LgSoundbar.Client;

using LgWebOs.Client;

using static LgCrestronDisplay.Common.DisplayMediaGraph;
using static LgCrestronDisplay.Common.HomeDisplayRoute;

namespace LgWebOsCrestronDriver;

public sealed partial class Display
	{
	[EntityCommand (Id = "audioLevel:setRelative")]
	public void SetVolume ([EntityParameter (RangeMinimum = 0, RangeMaximum = 1, RelativeRangeProperty = "audioLevel:relativeRange")] double value)
		{
		if (double.IsNaN (value) || value < 0 || value > 1)
			{
			return;
			}

		DispatchAudio ((socket, token) => socket.SetVolumeAsync (DisplayAudio.RoundRelative (value, 100), token),
			async (session, bar, state, token) =>
				{
					int target = session.SoundbarVolume.GetTarget (value, state.Volume, state.Maximum);
					SoundbarState confirmed = await bar.SetVolumeAsync (state, target, token).ConfigureAwait (false);
					session.SoundbarVolume.Confirm (value, confirmed.Volume, confirmed.Maximum);
					return confirmed;
				});
		}

	[EntityCommand (Id = "audioLevel:raise")]
	public void VolumeUp ([EntityParameter] CommandFunction action) => StepVolume (true, action);

	[EntityCommand (Id = "audioLevel:lower")]
	public void VolumeDown ([EntityParameter] CommandFunction action) => StepVolume (false, action);

	[EntityCommand (Id = "audioLevel:mute")]
	public void Mute () => SetMute (true);

	[EntityCommand (Id = "audioLevel:unmute")]
	public void Unmute () => SetMute (false);

	[EntityCommand (Id = "audioLevel:toggleMute")]
	public void ToggleMute ()
		{
		lock (_lifecycle)
			{
			_session?.StartupAudio.CancelProtection ();
			_session?.StartupMute.Cancel ();
			_ = Interlocked.Increment (ref _muteGeneration);
			DispatchAudio (async (socket, token) =>
				{
					(_, bool? mute) = await socket.ReadAudioAsync (token).ConfigureAwait (false);
					if (mute.HasValue)
						{
						await socket.SetMuteAsync (!mute.Value, token).ConfigureAwait (false);
						if (_session is { } active)
							{
							RecordWake (active, $"Toggle sent mute={!mute.Value}");
							}
						}
				}, (_, bar, state, token) => bar.SetMuteAsync (state, !state.Muted, token));
			}
		}

	private void SetMute (bool value)
		{
		Session session;
		int generation;
		lock (_lifecycle)
			{
			if (_session is not { } active)
				{
				return;
				}

			session = active;
			RecordWake (session, $"Audio request mute={value} phase={session.Power.State}");
			bool configured = session.StartupAudio.AllowMuteCommand (value, DateTime.UtcNow);
			bool requested = session.StartupMute.Allow (value, session.Clock.ElapsedMilliseconds);
			if (!configured || !requested)
				{
				_logger.Debug ("LG preserved startup mute on routing Unmute.");
				return;
				}

			generation = Interlocked.Increment (ref _muteGeneration);
			}

		if (session.Soundbar is not { } bar)
			{
			_ = session.Commands.Enqueue (() => RunAudioAsync (session, async (socket, token) =>
				{
				RecordWake (session, $"Send setMute={value}");
				try
					{
					await socket.SetMuteAsync (value, token).ConfigureAwait (false);
					RecordWake (session, $"Reply setMute={value}");
					}
				catch (Exception error)
					{
					RecordWake (session, $"Failure setMute={value} type={error.GetType ().Name}");
					throw;
					}
				},
			(speaker, state, token) => speaker.SetMuteAsync (state, value, token)));
			}
		else
			{
			_ = ConfirmSoundbarMuteAsync (session, bar, value, generation);
			}
		}

	private async Task ConfirmSoundbarMuteAsync (Session session, SoundbarClient bar, bool muted, int generation)
		{
		DateTime deadline = DateTime.UtcNow.AddSeconds (18);
		bool CurrentRequest () => Volatile.Read (ref _muteGeneration) == generation &&
			!session.Token.IsCancellationRequested && !session.Power.BlockingAudio &&
			Current.Power != DevicePowerState.PoweringOff && DateTime.UtcNow < deadline;
		try
			{
			bool confirmed = await SoundbarMuteRetry.RunAsync (CurrentRequest, async () =>
				{
					SoundbarState? feedback = null;
					_ = await session.Commands.Enqueue (async () =>
						{
							if (CurrentRequest () && Current.Power == DevicePowerState.On)
								{
								feedback = await RunSoundbarAsync (session, bar, (speaker, state, token) =>
								CurrentRequest () ? speaker.SetMuteAsync (state, muted, token) : Task.FromResult (state)).ConfigureAwait (false);
								}
						}).ConfigureAwait (false);
					return feedback?.Muted == muted;
				}, TimeSpan.FromMilliseconds (700), session.Token).ConfigureAwait (false);
			if (!confirmed && Volatile.Read (ref _muteGeneration) == generation && !session.Token.IsCancellationRequested && Current.Power == DevicePowerState.On)
				{
				_logger.Warning ($"LG soundbar did not confirm {(muted ? "Mute" : "Unmute")}.");
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
			{
			}
		}

	private void StepVolume (bool up, CommandFunction action)
		{
		Task TvStep (TvProtocol socket, CancellationToken token) => socket.ChangeVolumeAsync (up, token);
		Task<SoundbarState> BarStep (SoundbarClient bar, SoundbarState state, CancellationToken token) =>
			bar.SetVolumeAsync (state, DisplayAudio.Step (state.Volume, up ? 1 : -1, state.Maximum), token);
		if (action is not (CommandFunction.Pulse or CommandFunction.High or CommandFunction.Low))
			{
			return;
			}

		if (_session is not { } session)
			{
			return;
			}
		// The Low edge invalidates only this session's repeat loop. Pulse retains its queued tap.
		int generation = Interlocked.Increment (ref session._volumeRamp);
		if (action == CommandFunction.Pulse)
			{
			_ = session.Commands.Enqueue (() => RunAudioAsync (session, TvStep, BarStep));
			}

		if (action == CommandFunction.High)
			{
			_ = RampAsync (session, generation, Current.Power == DevicePowerState.On, TvStep, BarStep);
			}
		}

	private async Task RampAsync (Session session, int generation, bool pressedWhileAwake, Func<TvProtocol, CancellationToken, Task> television,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		try
			{
			for (int i = 0; i < 30 && Volatile.Read (ref session._volumeRamp) == generation; i++)
				{
				// While awake, release stops a hold from repeating and preserves the tap already queued.
				bool preserveTap = i == 0 && pressedWhileAwake;
				bool ShouldStep () => preserveTap || Volatile.Read (ref session._volumeRamp) == generation;
				_ = await session.Commands.Enqueue (() => ShouldStep ()
					? RunAudioAsync (session,
						(socket, token) => ShouldStep () ? television (socket, token) : Task.CompletedTask,
						(bar, state, token) => ShouldStep () ? soundbar (bar, state, token) : Task.FromResult (state))
					: Task.CompletedTask).ConfigureAwait (false);
				await Task.Delay (350, session.Token).ConfigureAwait (false);
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
			{
			}
		}

	private void DispatchAudio (Func<TvProtocol, CancellationToken, Task> television,
		Func<Session, SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		if (_session is { } session)
			{
			_ = session.Commands.Enqueue (() => RunAudioAsync (session, television, (bar, state, token) => soundbar (session, bar, state, token)));
			}
		}

	private async Task RunAudioAsync (Session session, Func<TvProtocol, CancellationToken, Task> television,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		if (session.Power.BlockingAudio)
			{
			return;
			}

		if (session.Power.StartingWake)
			{
			// A held key must not accumulate a minute of volume changes.
			if (session.DeferredAudio.Count < 8)
				{
				session.DeferredAudio.Enqueue (() => RunAudioAsync (session, television, soundbar));
				}

			return;
			}

		if (session.Power.State != WebOsPower.Phase.On)
			{
			return;
			}

		if (session.Soundbar is not { } bar)
			{
			await RunIoAsync (session, active => AudioCommandAsync (active, television)).ConfigureAwait (false);
			return;
			}

		if (Current.Power == DevicePowerState.On)
			{
			_ = await RunSoundbarAsync (session, bar, soundbar).ConfigureAwait (false);
			}
		}

	private async Task<SoundbarState?> RunSoundbarAsync (Session session, SoundbarClient bar,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>>? command)
		{
		bool entered = false;
		try
			{
			entered = await session.SoundbarIo.WaitAsync (command == null ? 0 : 6000, session.Token).ConfigureAwait (false);
			if (!entered || (command == null && Current.Power != DevicePowerState.On))
				{
				return null;
				}

			SoundbarState feedback = await bar.ReadStateAsync (session.Token).ConfigureAwait (false);
			session.SoundbarVolume.Observe (feedback.Volume, feedback.Maximum);
			if (command != null)
				{
				feedback = await command (bar, feedback, session.Token).ConfigureAwait (false);
				session.SoundbarVolume.Observe (feedback.Volume, feedback.Maximum);
				}

			session.LastSoundbarFailure = null;
			Update (session, state => state.With (feedback.Volume, feedback.Muted, feedback.Maximum));
			return feedback;
			}
		catch (Exception) when (session.Token.IsCancellationRequested)
			{
			}
		catch (Exception error) when (IsOfflineError (error) || error is TimeoutException)
			{
			string failure = $"LG soundbar audio unavailable ({error.GetType ().Name}).";
			if (session.LastSoundbarFailure != failure)
				{
				_logger.Warning (failure);
				}

			session.LastSoundbarFailure = failure;
			Update (session, state => state.With (null, null, state.VolumeMaximum));
			}
		finally
			{
			if (entered)
				{
				_ = session.SoundbarIo.Release ();
				}
			}

		return null;
		}

	private async Task PollSoundbarAsync (Session session, SoundbarClient bar)
		{
		try
			{
			while (true)
				{
				_ = await RunSoundbarAsync (session, bar, null).ConfigureAwait (false);
				await Task.Delay (_pollInterval, session.Token).ConfigureAwait (false);
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
			{
			}
		}

	private async Task AudioCommandAsync (Session session, Func<TvProtocol, CancellationToken, Task> command)
		{
		TvProtocol? socket = session.Protocol;
		if (socket == null)
			{
			return;
			}

		await command (socket, session.Token).ConfigureAwait (false);
		(int? Volume, bool? Muted) audio = await socket.ReadAudioAsync (session.Token).ConfigureAwait (false);
		RecordWake (session, $"Audio read muted={audio.Muted} volume={audio.Volume}");
		Update (session, state => state.With (volume: audio.Volume, muted: audio.Muted));
		}

	// RefreshAsync already owns TV I/O. Never enqueue a nested TV command here.
	private async Task ApplyPowerOnAudioAsync (Session session, TvProtocol socket, PowerOnAudioSettings settings)
		{
		if (session.Soundbar is { } bar)
			{
			_ = await RunSoundbarAsync (session, bar, async (speaker, state, token) =>
				{
					if (settings.Mute && !state.Muted)
						{
						state = await speaker.SetMuteAsync (state, true, token).ConfigureAwait (false);
						}

					if (settings.SetVolume)
						{
						state = await speaker.SetVolumeAsync (state, settings.Target (state.Maximum), token).ConfigureAwait (false);
						}

					return settings.Mute && !state.Muted
						? await speaker.SetMuteAsync (state, true, token).ConfigureAwait (false) : state;
				}).ConfigureAwait (false);
			return;
			}

		if (settings.Mute)
			{
			await socket.SetMuteAsync (true, session.Token).ConfigureAwait (false);
			}

		if (!settings.SetVolume)
			{
			return;
			}

		await socket.SetVolumeAsync (settings.Volume, session.Token).ConfigureAwait (false);
		RecordWake (session, $"Startup volume={settings.Volume} applied");
		// A volume write can release mute on some models.
		if (settings.Mute)
			{
			await socket.SetMuteAsync (true, session.Token).ConfigureAwait (false);
			}
		}
	}