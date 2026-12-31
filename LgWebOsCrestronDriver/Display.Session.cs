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
	private async Task PollAsync (Session session)
		{
		try
			{
			while (!session.Token.IsCancellationRequested)
				{
				// Only one outstanding tick. User commands and room recovery share this FIFO.
				_ = await session.Commands.Enqueue (() => RunIoAsync (session, RefreshAsync)).ConfigureAwait (false);
				TimeSpan interval = session.Power.StartingWake ? _wakePollInterval : _pollInterval;
				await Task.Delay (interval, session.Token).ConfigureAwait (false);
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
			{
			}
		finally
			{
			await _io.WaitAsync ().ConfigureAwait (false);
			try
				{
				session.Protocol?.Dispose ();
				session.Protocol = null;
				}
			finally
				{
				_ = _io.Release ();
				}
			}
		}

	private static string PowerDiagnostic (TvFeedback observed)
		{
		if (observed.PowerRejection != null)
			{
			return "query rejected, foreground fallback";
			}

		string? state = observed.RawPowerState;
		if (state == null)
			{
			return "state missing";
			}

		if (state.Length > 64 || state.Any (c => c < ' ' || c > '~' || c == '"' || c == '\\'))
			{
			return $"unusual state withheld ({state.Length} characters)";
			}

		return $"state=\"{state}\"";
		}

	private async Task RefreshAsync (Session session)
		{
		if (session.Power.State == WebOsPower.Phase.Rejected)
			{
			return;
			}

		long now = session.Clock.ElapsedMilliseconds;
		await ApplyPowerEffectAsync (session, session.Power.Tick (now)).ConfigureAwait (false);
		if (session.Power.State == WebOsPower.Phase.WakeQueued || now < session.ReconnectAfter)
			{
			return;
			}

		if (session.Protocol == null)
			{
			session.Protocol = await session.Connection.ConnectAsync (session.Token,
				phase => session.Phase = phase, "Crestron Home LG webOS").ConfigureAwait (false);
			session.RefreshInputsAfter = 0;
			}

		DisplayMediaGraph graph = await ReadInventoryAsync (session, session.Protocol).ConfigureAwait (false);
		TvFeedback observed = await session.Protocol.ReadFeedbackAsync (session.Token, phase => session.Phase = phase).ConfigureAwait (false);
		long sampleAt = session.Clock.ElapsedMilliseconds;
		bool stopping = session.Power.State == WebOsPower.Phase.Stopping;
		if (observed.PowerRejection != null && !session.PowerRejectionLogged)
			{
			session.PowerRejectionLogged = true;
			_logger.Warning ("LG power query rejected. Using foreground feedback when available for this connection.");
			}

		if (stopping && observed.Power == null && !session.UnknownStandbyLogged)
			{
			session.UnknownStandbyLogged = true;
			_logger.Warning ($"LG standby pending at {session.Power.StandbyElapsed (sampleAt)} ms, {PowerDiagnostic (observed)}.");
			}
		else if (!stopping)
			{
			session.UnknownStandbyLogged = false;
			}
		var previousPower = session.Power.State;
		bool? sample = observed.Power switch
				{
					TvPower.On => true,
					TvPower.Off => false,
					_ => null
					};
		WebOsPower.Effect effect = session.Power.Sample (sampleAt, sample);
		if (previousPower != session.Power.State)
			{
			string? input = graph.Inputs.FirstOrDefault (pair => pair.Value.AppId == observed.Foreground).Key;
			string? observation = WebOsWakeTrace.Observation (previousPower, session.Power.State, sample, input);
			if (observation != null)
				{
				RecordWake (session, observation);
				}
			}

		if (stopping && observed.Power == null && session.Power.State == WebOsPower.Phase.Off)
			{
			_logger.Warning ($"LG standby acknowledged, {PowerDiagnostic (observed)} after {session.Power.StandbyElapsed (sampleAt)} ms. Assuming Off and retaining wake readiness.");
			}

		TraceTransition (session, "feedback");
		if (effect != WebOsPower.Effect.None)
			{
			await ApplyPowerEffectAsync (session, effect).ConfigureAwait (false);
			if (session.Power.State == WebOsPower.Phase.Stopping)
				{
				return;
				}
			}

		DisplayState before = Current;
		DevicePowerState? power = session.Power.Feedback;
		if (power == DevicePowerState.PoweringOff)
			{
			return;
			}

		if (observed.Power.HasValue)
			{
			session.Startup.PowerObserved ();
			}

		if (power == DevicePowerState.Off)
			{
			ClearPending (session);
			}

		if (_session != session || _disposed)
			{
			return;
			}

		PowerOnAudioSettings settings = _audioSettings;
		PowerOnAudioSettings? startup = session.StartupAudio.Observe (power, settings, DateTime.UtcNow) ? settings : null;

		var volume = observed.Volume;
		var muted = observed.Muted;
		if (startup != null)
			{
			session.Phase = "power-on audio";
			try
				{
				await ApplyPowerOnAudioAsync (session, session.Protocol, startup).ConfigureAwait (false);
				if (session.Soundbar == null)
					{
					(volume, muted) = await session.Protocol.ReadAudioAsync (session.Token).ConfigureAwait (false);
					}
				}
			catch (Exception error) when (!session.Token.IsCancellationRequested)
				{
				_logger.Warning ($"LG power-on audio unavailable ({error.GetType ().Name}).");
				}
			}
		if (power == DevicePowerState.On && (startup != null || muted != before.Muted || volume != before.Volume))
			{
			RecordWake (session, $"Poll muted={muted} volume={volume}");
			}

		// webOS may report a blank foreground while entering or leaving standby.
		// Retain the last known route until there is an awake display to read it from.
		string? source = power == DevicePowerState.On
			? graph.Inputs.FirstOrDefault (pair => !string.IsNullOrEmpty (observed.Foreground) && pair.Value.AppId == observed.Foreground).Key
			: before.Source;
		if (power == DevicePowerState.On)
			{
			(bool Publish, string? Input) route = await ConfirmInputAsync (session, session.Protocol, graph, source).ConfigureAwait (false);
			if (!route.Publish)
				{
				// Power is confirmed independently of the pending HDMI write.
				Update (session, latest => latest with { Online = true, Ready = graph.Inputs.Count > 0, Power = power });
				return;
				}

			source = route.Input;
			}

		string? soundOutput = power == DevicePowerState.On
			? await session.Protocol.GetSoundOutputAsync (session.Token).ConfigureAwait (false)
			: before.SoundOutput;
		if (soundOutput == null && graph.AudioModes.Count == 1)
			{
			soundOutput = SpeakerMode;
			}

		IDictionary<string, ActiveRoute> routes = before.Source == source && before.SoundOutput == soundOutput && ReferenceEquals (graph, before.Graph)
			? before.ActiveRoutes : graph.GetActiveRoutes (source, soundOutput);
		Update (session, latest => new DisplayState
			{
			Online = true,
			Ready = graph.Inputs.Count != 0 && (power.HasValue || CanRouteWithoutPowerFeedback (session, graph)),
			Power = power,
			Graph = graph,
			Source = source,
			SoundOutput = soundOutput,
			ActiveRoutes = routes,
			Volume = session.Soundbar == null ? volume : latest.Volume,
			Muted = session.Soundbar == null ? muted : latest.Muted,
			VolumeMaximum = latest.VolumeMaximum
			});
		session.LastFailure = null;
		if (power == DevicePowerState.On && session.PendingSoundOutput is string nextSoundOutput)
			{
			session.PendingSoundOutput = null;
			if (soundOutput != nextSoundOutput)
				{
				session.Phase = "sound output selection";
				await session.Protocol.SetSoundOutputAsync (nextSoundOutput, session.Token).ConfigureAwait (false);
				}
			}
		}

	private async Task<DisplayMediaGraph> ReadInventoryAsync (Session session, TvProtocol protocol)
		{
		DisplayMediaGraph graph = Current.Graph;
		if (session.Clock.ElapsedMilliseconds >= session.RefreshInputsAfter)
			{
			session.Phase = "HDMI inventory";
			DisplayInput[] inputs =
				[
				.. (await protocol.GetHdmiInputsAsync (session.Token).ConfigureAwait (false))
					.Select (input => new DisplayInput { Id = input.Id, AppId = input.AppId, Label = input.Label })
				];
			if (inputs.Length != 0 && !graph.Matches (inputs))
				{
				graph = WebOsMediaGraph.Create (inputs, session.ArcInput, session.OpticalOutput);
				RememberTopology (session, inputs);
				}

			session.RefreshInputsAfter = session.Clock.ElapsedMilliseconds + 30000;
			}

		return graph;
		}

	private async Task<(bool Publish, string? Input)> ConfirmInputAsync (Session session, TvProtocol protocol,
		DisplayMediaGraph graph, string? source)
		{
		string? target = session.Input.Target;
		WebOsInputSelection.Step step = session.Input.Observe (session.Clock.ElapsedMilliseconds, source);
		if (target != null)
			{
			_logger.Debug ($"HDMI at {session.Clock.ElapsedMilliseconds}ms target={target} observed={source ?? "unmapped"} action={step}");
			}

		switch (step)
			{
			case WebOsInputSelection.Step.Publish:
				return (true, source);
			case WebOsInputSelection.Step.Wait:
				return (false, null);
			case WebOsInputSelection.Step.GiveUp:
				_logger.Warning ($"HDMI selection {target} unconfirmed. Foreground input {source ?? "unknown"}. Stopping retries.");
				return (true, source);
			case WebOsInputSelection.Step.Select:
			case WebOsInputSelection.Step.Retry:
				if (target == null || !graph.Inputs.TryGetValue (target, out DisplayInput? input))
					{
					session.Input.Stop ();
					return (true, source);
					}

				session.Phase = step == WebOsInputSelection.Step.Select ? "HDMI selection" : "HDMI selection retry";
				await protocol.SetInputAsync (input.Id!, session.Token).ConfigureAwait (false);
				session.Phase = "confirming HDMI selection";
				string? foreground = await protocol.ReadForegroundAsync (session.Token).ConfigureAwait (false);
				bool matched = !string.IsNullOrEmpty (foreground) && foreground == input.AppId;
				_logger.Debug ($"HDMI {target} switchInput reply at {session.Clock.ElapsedMilliseconds}ms, foreground matched={matched}");
				if (!matched)
					{
					return (false, null);
					}

				_ = session.Input.Observe (session.Clock.ElapsedMilliseconds, target);
				return (true, target);
			default:
				throw new InvalidOperationException ("Unknown HDMI selection step.");
			}
		}

	private void Dispatch (Func<Session, Task> action)
		{
		if (_session is { } session)
			{
			_ = session.Commands.Enqueue (() => RunIoAsync (session, action));
			}
		}

	private async Task RunIoAsync (Session session, Func<Session, Task> action)
		{
		bool entered = false;
		try
			{
			// The queue orders this session. The semaphore fences a retiring session.
			await _io.WaitAsync (session.Token).ConfigureAwait (false);
			entered = true;
			await action (session).ConfigureAwait (false);
			}
		catch (Exception) when (session.Token.IsCancellationRequested)
			{
			}
		catch (TvCommandException error)
			{
			if (error.PairingRejected)
				{
				Disconnect (session, rejected: true);
				}

			_logger.Warning (error.Message);
			}
		catch (Exception error) when (IsOfflineError (error))
			{
			Disconnect (session);
			string detail = error is IOException io && (io.Message.StartsWith ("The TV", StringComparison.Ordinal) ||
				io.Message.StartsWith ("Invalid SSAP", StringComparison.Ordinal)) ? " " + io.Message : "";
			string failure = $"webOS connection unavailable during {session.Phase} ({error.GetType ().Name}, 0x{error.HResult:X8}).{detail}";
			if (session.LastFailure != failure)
				{
				_logger.Warning (failure);
				}

			session.LastFailure = failure;
			}
		catch (Exception error)
			{
			// webOS may accept TCP while TLS or SSAP is still starting. Keep the
			// short retry interval during a requested wake, even on an unexpected error.
			Disconnect (session, TimeSpan.FromSeconds (30));
			string failure = $"webOS operation failed during {session.Phase} ({error.GetType ().Name}, 0x{error.HResult:X8}).";
			if (session.LastFailure != failure)
				{
				_logger.Error (failure);
				}

			session.LastFailure = failure;
			}
		finally
			{
			if (entered)
				{
				_ = _io.Release ();
				}
			}

		if (session.Power.State == WebOsPower.Phase.On && Current.Power == DevicePowerState.On &&
			session.DeferredAudio.Count > 0 && !session.Token.IsCancellationRequested)
			{
			Func<Task>[] pending = [.. session.DeferredAudio];
			session.DeferredAudio.Clear ();
			foreach (Func<Task> send in pending)
				{
				if (session.Token.IsCancellationRequested || session.Power.State != WebOsPower.Phase.On)
					{
					break;
					}

				await send ().ConfigureAwait (false);
				}
			}
		}

	private static bool IsOfflineError (Exception error) =>
		error is IOException or SocketException or OperationCanceledException or ObjectDisposedException or AuthenticationException or SerializationException;
	}
