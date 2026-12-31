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
	private void TraceTransition (Session session, string reason)
		{
		WebOsPower.Phase state = session.Power.State;
		if (session.LastPhase == state)
			{
			return;
			}

		_logger.Debug ($"LG power {session.LastPhase} -> {state} ({reason}) at {session.Clock.ElapsedMilliseconds}ms");
		session.LastPhase = state;
		}

	private void RecordWake (Session session, string message)
		{
		if (_disposed || session != _session)
			{
			return;
			}

		DateTime utc = DateTime.UtcNow;
		_wakeWriter.Post (() =>
			{
			string before = WakeHistory;
			_wakeHistory.Append (utc, message);
			string after = WakeHistory;
			FeedbackChanged (() => NotifyPropertyChanged ("wakeHistory", new DriverEntityValue (before), new DriverEntityValue (after)));
			});
		}

	private Task WakeAsync (Session session, WakeOrigin origin, string? input = null)
		{
		var before = session.Power.State;
		var effect = session.Power.RequestWake (session.Clock.ElapsedMilliseconds);
		RecordWake (session, $"Request {origin} input={WebOsWakeTrace.Input (input)} {before}->{session.Power.State}");
		return ApplyPowerEffectAsync (session, effect);
		}

	private Task PowerOffAsync (Session session)
		{
		_ = Interlocked.Increment (ref session._volumeRamp);
		_ = Interlocked.Increment (ref _muteGeneration);
		ClearPending (session);
		return ApplyPowerEffectAsync (session, session.Power.RequestOff ());
		}

	private static void ClearPending (Session session)
		{
		session.Input.Stop ();
		session.PendingSoundOutput = null;
		session.DeferredAudio.Clear ();
		}

	private void PublishPower (Session session) =>
		Update (session, state =>
			{
				DevicePowerState? power = session.Power.Feedback;
				bool available = state.Graph.Inputs.Count > 0
					&& (power is DevicePowerState.Off or DevicePowerState.PoweringOn or DevicePowerState.PoweringOff
						|| CanRouteWithoutPowerFeedback (session, state.Graph));
				return state with
					{
					Online = available,
					Ready = available,
					Power = power
					};
			});

	private async Task ApplyPowerEffectAsync (Session session, WebOsPower.Effect effect)
		{
		if (session.LastPhase != session.Power.State)
			{
			TraceTransition (session, effect.ToString ());
			}

		switch (effect)
			{
			case WebOsPower.Effect.Wake:
			case WebOsPower.Effect.RetryWake:
				session.Phase = effect == WebOsPower.Effect.Wake ? "Wake-on-LAN" : "Wake-on-LAN retry";
				if (effect == WebOsPower.Effect.Wake)
					{
					session.Input.Wake ();
					session.StartupAudio.WakeRequested ();

					PublishPower (session);
					}

				try
					{
					await TvProtocol.WakeAsync (session.Mac, session.WakeAddress, session.Token).ConfigureAwait (false);
					}
				catch
					{
					RecordWake (session, session.Phase + " failed");
					throw;
					}

				RecordWake (session, effect == WebOsPower.Effect.Wake ? "Wake-on-LAN sent" : "Wake-on-LAN retry sent");
				session.ReconnectAfter = 0;
				break;
			case WebOsPower.Effect.Standby:
			case WebOsPower.Effect.RetryStandby:
				if (session.Protocol is not { } protocol)
					{
					return;
					}

				session.Phase = effect == WebOsPower.Effect.Standby ? "TV standby" : "TV standby retry";
				if (effect == WebOsPower.Effect.RetryStandby)
					{
					_logger.Warning ("LG still on after standby during startup. Retrying standby once.");
					}

				if (await protocol.TurnOffAsync (session.Token).ConfigureAwait (false))
					{
					session.Power.StandbyAccepted (session.Clock.ElapsedMilliseconds);
					TraceTransition (session, "standby accepted");
					RecordWake (session, "Standby accepted");
					session.StartupAudio.Reset ();

					PublishPower (session);
					}
				else
					{
					_logger.Warning ("webOS did not accept standby.");
					}

				break;
			case WebOsPower.Effect.WakeExpired:
				RecordWake (session, "Wake expired");
				ClearPending (session);
				session.Startup.WakeExpired ();
				session.StartupAudio.Reset ();

				PublishPower (session);
				_logger.Warning ("LG wake timed out. Pending input and audio discarded.");
				break;
			case WebOsPower.Effect.None:
				if (session.Power.Feedback != Current.Power && session.Power.Feedback != DevicePowerState.On)
					{
					PublishPower (session);
					}

				break;
			}
		}
	}