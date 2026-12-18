// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using Crestron.DeviceDrivers.EntityModel;
using Crestron.DeviceDrivers.EntityModel.Data;
using Crestron.DeviceDrivers.SDK;
using Crestron.DeviceDrivers.SDK.EntityModel;
using Crestron.DeviceDrivers.SDK.EntityModel.Attributes;
using LgSoundbar.Client;
using LgWebOs.Client;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

using DisplayEntry = LgWebOsCrestronDriver.EntryPoint;

[assembly: DriverAssemblyEntryPoint (typeof (DisplayEntry))]

namespace LgWebOsCrestronDriver;

public sealed class EntryPoint : DriverAssemblyEntryPoint
	{
	public override DriverController CreateDriverControllerInstance (DriverControllerCreationArgs args)
		{
		var resources = DriverImplementationResources.FromCreationArgs (args, typeof (EntryPoint));
		var display = new Display (args, resources);
		return new DispatchingDeviceController (new ConfigurableDriverEntity (display.ControllerId, display, display.Configuration), args, null);
		}
	}

public sealed class Display : ReflectedAttributeDriverEntity
	{
	private const string Output = "display";
	private const string Speakers = "speakers";
	private const string ArcOutput = "earc";
	private const string OpticalOutput = "optical";
	private const string SpeakerMode = "tv_speaker";
	private const string ArcMode = "external_arc";
	private const string OpticalMode = "external_optical";
	private const string RouteCommand = "mediaDevice:route";
	private const string EnableRoomCommandWorkaroundSetting = "EnableRoomCommandWorkaround";
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds (3);
	private static readonly TimeSpan WakePollInterval = TimeSpan.FromMilliseconds (750);
	private static readonly TimeSpan WakeTimeout = TimeSpan.FromSeconds (60);
	private static readonly TimeSpan WakeRetryDelay = TimeSpan.FromSeconds (8);
	private readonly object _lifecycle = new ();
	private readonly SemaphoreSlim _io = new (1, 1);
	private readonly IComponentLogger _logger;
	private readonly string _dataFolder;
	private readonly string _topologyFile;
	private string? _topologyTarget;
	private Session? _session;
	private DisplayState _state = new ();
	private bool _disposed;
	private volatile bool _roomCommandWorkaroundEnabled = true;
	private string _roomRoutingPath = "", _processorSshHost = "", _processorSshUser = "", _processorSshPassword = "", _processorSshFingerprint = "";
	private int _volumeRamp;
	private int _muteGeneration;

	internal DataDrivenConfigurationController Configuration { get; }

	internal Display (DriverControllerCreationArgs args, DriverImplementationResources resources) : base (DriverController.RootControllerId)
		{
		_logger = resources.Logger.GetComponentLogger (LoggingConstants.ComponentTypeOther, "webOS");
		string filesystem = Crestron.SimplSharp.CrestronIO.Directory.GetApplicationRootDirectory ()?.TrimEnd ('/', '\\') ?? "";
		_dataFolder = filesystem + "/user/Data/ThirdParty/NeilColvin/LgWebOs";
		using var sha = SHA256.Create ();
		string identity = BitConverter.ToString (sha.ComputeHash (Encoding.UTF8.GetBytes (args.DriverId))).Replace ("-", "");
		_topologyFile = Path.Combine (_dataFolder, "Topology", identity + ".json");
		LoadTopology ();
		var configuration = DataDrivenConfigurationControllerArgs.FromResources (args, resources, ControllerId);
		Configuration = new DelegateDataDrivenConfigurationController (configuration, ApplyConfiguration, null, null);
		var route = GetCommand (RouteCommand).Item;
		RemoveCommand (RouteCommand);
		AddCommand (this, RouteCommand, new DelegateCommandInstance (RouteCommand, route.Definition,
			route.Metadata, ExecuteRoute, route.ParameterOrder));
		}

	private DisplayState Current => Volatile.Read (ref _state);

	[EntityProperty (Id = "deviceInformation:manufacturer")] public string Manufacturer => "LG";
	[EntityProperty (Id = "deviceInformation:model")] public string Model => "LG webOS TV";
	[EntityProperty (Id = "deviceInformation:uxCategory")] public string Category => "Flat Panel Display";
	[EntityProperty (Id = "onlineIndicator:isOnline")] public bool Online => Current.Online;
	[EntityProperty (Id = "readyIndicator:isReady")] public bool Ready => Current.Ready;
	[EntityProperty (Id = "devicePower:state")] public DevicePowerState? Power => Current.Power;
	[EntityProperty (Id = "devicePower:readyTimeAfterPowerOn")] public long ReadyTimeOn => 35000;
	[EntityProperty (Id = "devicePower:readyTimeAfterPowerOff")] public long ReadyTimeOff => 5000;
	[EntityProperty (Id = "mediaContentContext:speaker")] public ContentSuitability Speaker => ContentSuitability.Secondary;
	[EntityProperty (Id = "mediaContentContext:videoDisplay")] public ContentSuitability VideoDisplay => ContentSuitability.Primary;

	[EntityProperty (Id = "mediaDevice:nodes")] public IDictionary<string, MediaNode> Nodes => Current.Graph.Nodes;
	[EntityProperty (Id = "mediaDevice:connectors")] public IDictionary<string, MediaConnector> Connectors => Current.Graph.Connectors;
	[EntityProperty (Id = "arcConnectionStatus")]
	public string ArcConnectionStatus => _session?.ArcInput is { } configured
		? Current.Graph.Connectors.ContainsKey ("earc-output") ? $"Enabled on {configured}" : $"Waiting for {configured}"
		: "Disabled";
	[EntityProperty (Id = "mediaDevice:availableRoutes")] public IDictionary<string, AvailableRoute> AvailableRoutes => Current.Graph.Available;
	[EntityProperty (Id = "mediaDevice:activeRoutes")] public IDictionary<string, ActiveRoute> ActiveRoutes => Current.ActiveRoutes;
	[EntityProperty (Id = "roomRoutingFallbackEnabled")] public bool RoomRoutingFallbackEnabled => _session?.RoomRouting != null;
	[EntityProperty (Id = "roomRoutingFallbackStatus")]
	public string RoomRoutingFallbackStatus => _session?.RoomRoutingStatus ?? "Disabled";

	[EntityProperty (Id = "audioLevel:relative", RangeMinimum = 0, RangeMaximum = 1, RelativeRangeProperty = "audioLevel:relativeRange")]
	public double? Volume => Current.RelativeAudioLevel;
	[EntityProperty (Id = "audioLevel:relativeRange")] public DriverEntityValueRelativeRange VolumeRange => Current.AudioRange;
	[EntityProperty (Id = "audioLevel:isMuted")] public bool? Muted => Current.Muted;

	[EntityCommand (Id = "devicePower:on")] public void PowerOn () => Dispatch (WakeAsync);

	[EntityCommand (Id = "wakeForRoom", FriendlyName = "Wake for Room", NameLocalizationKey = "wakeForRoom")]
	[EntityCommandMetadata (Programmable = true)]
	public void WakeForRoom () => Dispatch (session => _roomCommandWorkaroundEnabled ? WakeAsync (session) : Task.CompletedTask);

	[EntityCommand (Id = "standbyForRoom", FriendlyName = "Standby for Room")]
	[EntityCommandMetadata (Programmable = true)]
	public void StandbyForRoom () => Dispatch (session => _roomCommandWorkaroundEnabled ? PowerOffAsync (session) : Task.CompletedTask);

	[EntityCommand (Id = "devicePower:off")] public void PowerOff () => Dispatch (PowerOffAsync);

	[EntityCommand (Id = "devicePower:toggle")]
	public void TogglePower () =>
		Dispatch (async session =>
			{
			if (Current.Power is DevicePowerState.On or DevicePowerState.PoweringOn)
				await PowerOffAsync (session).ConfigureAwait (false);
			else if (Current.Power == DevicePowerState.Off)
				await WakeAsync (session).ConfigureAwait (false);
			});

	[EntityCommand (Id = RouteCommand)]
	public void Route ([EntityParameter] IDictionary<string, ActiveRoute> routes)
		{
		if (routes != null && SelectRoute (Current.Graph, routes) is { } selection)
			RequestRoute (selection);
		}

	private void ExecuteRoute (string command, object instance, IDictionary<string, DriverEntityValue> args,
		EntityTypeLookup lookup, Action<DriverEntityCommandResult> completed)
		{
		if (!FindValue (args, "routes", out DriverEntityValue requested) || ReadRoutes (requested) is not { } routes ||
			SelectRoute (Current.Graph, routes) is not { } selection)
			{
			_logger.Warning ("webOS received an unsupported HDMI source or audio destination selection.");
			completed?.Invoke (DriverEntityCommandResult.Failure);
			return;
			}
		RequestRoute (selection);
		completed?.Invoke (DriverEntityCommandResult.Completed);
		}

	private static IDictionary<string, ActiveRoute>? ReadRoutes (DriverEntityValue requested)
		{
		if (requested.TryGetValue (out DriverEntityValueDictionary routes) && routes != null)
			{
			var decoded = new Dictionary<string, ActiveRoute> (StringComparer.OrdinalIgnoreCase);
			foreach (var item in routes)
				{
				if (!item.Value.TryGetValue (out DriverEntityValueDictionary route) || route == null ||
					decoded.ContainsKey (item.Key)) return null;
				decoded.Add (item.Key, new (RouteSource (route, "audio"), RouteSource (route, "video")));
				}
			return decoded;
			}

		// The Home 4.12 configuration command endpoint carries this nested
		// parameter as text. Native typed commands continue to use the dictionary.
		if (!requested.TryGetValue (out string encoded) || string.IsNullOrEmpty (encoded) || encoded.Length > 4096)
			return null;
		try
			{
			return TvJson.Read<Dictionary<string, ActiveRoute>> (Encoding.UTF8.GetBytes (encoded));
			}
		catch (SerializationException) { return null; }
		catch (System.Xml.XmlException) { return null; }
		}

	private static string? RouteSource (DriverEntityValueDictionary route, string name) =>
		FindValue (route, name, out DriverEntityValue value) && value.TryGetValue (out string source) ? source : null;

	private static bool FindValue (IEnumerable<KeyValuePair<string, DriverEntityValue>> values, string name, out DriverEntityValue value)
		{
		foreach (var item in values)
			if (item.Key.Equals (name, StringComparison.OrdinalIgnoreCase))
				{
				value = item.Value;
				return true;
				}
		value = default;
		return false;
		}

	private sealed record RouteSelection (string Source, string? SoundOutput);

	private static RouteSelection? SelectRoute (InputGraph graph, IEnumerable<KeyValuePair<string, ActiveRoute>> routes)
		{
		string? source = null;
		string? soundOutput = null;
		foreach (var output in routes)
			{
			bool display = output.Key.Equals (Output, StringComparison.OrdinalIgnoreCase);
			if (!display && !graph.AudioModes.TryGetValue (output.Key, out _)) return null;
			var route = output.Value;
			if (route == null || route.Video == null && route.Audio == null) continue;
			if (!display && route.Video != null) return null;
			string requestedSource = route.Video ?? route.Audio!;
			if (route.Video != null && route.Audio != null && !route.Video.Equals (route.Audio, StringComparison.OrdinalIgnoreCase))
				return null;
			if (source != null && !source.Equals (requestedSource, StringComparison.OrdinalIgnoreCase)) return null;
			source = requestedSource;
			if (display) continue;
			string mode = graph.AudioModes[output.Key];
			if (soundOutput != null && soundOutput != mode) return null;
			soundOutput = mode;
			}
		string? input = source?.ToLowerInvariant ();
		return input != null && graph.Inputs.ContainsKey (input) ? new (input, soundOutput) : null;
		}

	private void RequestRoute (RouteSelection selection) => Dispatch (session => ApplyRouteAsync (session, selection));

	private async Task ApplyRouteAsync (Session session, RouteSelection selection)
		{
		if (session.Token.IsCancellationRequested || !Current.Graph.Inputs.ContainsKey (selection.Source)) return;
		session.StandbyAfterWake = false;
		session.PendingInput = selection.Source;
		if (selection.SoundOutput != null) session.PendingSoundOutput = selection.SoundOutput;
		if (Current.Power == DevicePowerState.On)
			await RefreshAsync (session).ConfigureAwait (false);
		else if (Current.Power != DevicePowerState.PoweringOn)
			await WakeAsync (session).ConfigureAwait (false);
		}

	[EntityCommand (Id = "audioLevel:setRelative")]
	public void SetVolume ([EntityParameter (RangeMinimum = 0, RangeMaximum = 1, RelativeRangeProperty = "audioLevel:relativeRange")] double value)
		{
		if (double.IsNaN (value) || value < 0 || value > 1) return;
		DispatchAudio ((socket, token) => socket.SetVolumeAsync ((int)Math.Round (value * 100, MidpointRounding.AwayFromZero), token),
			async (session, bar, state, token) =>
				{
				int target = session.SoundbarVolume.GetTarget (value, state.Volume, state.Maximum);
				var confirmed = await bar.SetVolumeAsync (state, target, token).ConfigureAwait (false);
				session.SoundbarVolume.Confirm (value, confirmed.Volume, confirmed.Maximum);
				return confirmed;
				});
		}

	[EntityCommand (Id = "audioLevel:raise")] public void VolumeUp ([EntityParameter] CommandFunction action) => StepVolume (true, action);
	[EntityCommand (Id = "audioLevel:lower")] public void VolumeDown ([EntityParameter] CommandFunction action) => StepVolume (false, action);
	[EntityCommand (Id = "audioLevel:mute")] public void Mute () => SetMute (true);
	[EntityCommand (Id = "audioLevel:unmute")] public void Unmute () => SetMute (false);
	[EntityCommand (Id = "audioLevel:toggleMute")]
	public void ToggleMute ()
		{
		lock (_lifecycle)
			{
			Interlocked.Increment (ref _muteGeneration);
			DispatchAudio (async (socket, token) =>
				{
				var (_, mute) = await socket.ReadAudioAsync (token).ConfigureAwait (false);
				if (mute.HasValue) await socket.SetMuteAsync (!mute.Value, token).ConfigureAwait (false);
				}, (_, bar, state, token) => bar.SetMuteAsync (state, !state.Muted, token));
			}
		}

	private void SetMute (bool value)
		{
		lock (_lifecycle)
			{
			int generation = Interlocked.Increment (ref _muteGeneration);
			if (_session is not { } session) return;
			if (session.Soundbar is not { } bar)
				DispatchAudio ((socket, token) => socket.SetMuteAsync (value, token),
					(_, speaker, state, token) => speaker.SetMuteAsync (state, value, token));
			else
				_ = ConfirmSoundbarMuteAsync (session, bar, value, generation);
			}
		}

	private async Task ConfirmSoundbarMuteAsync (Session session, SoundbarClient bar, bool muted, int generation)
		{
		DateTime deadline = DateTime.UtcNow.AddSeconds (18);
		bool CurrentRequest () => Volatile.Read (ref _muteGeneration) == generation &&
			!session.Token.IsCancellationRequested && !session.StandbyAfterWake &&
			Current.Power != DevicePowerState.PoweringOff && DateTime.UtcNow < deadline;
		try
			{
			bool confirmed = await SoundbarMuteRetry.RunAsync (CurrentRequest, async () =>
				{
				SoundbarState? feedback = null;
				await session.Commands.Enqueue (async () =>
					{
					if (CurrentRequest () && Current.Power == DevicePowerState.On)
						feedback = await RunSoundbarAsync (session, bar, (speaker, state, token) =>
							CurrentRequest () ? speaker.SetMuteAsync (state, muted, token) : Task.FromResult (state)).ConfigureAwait (false);
					}).ConfigureAwait (false);
				return feedback?.Muted == muted;
				}, TimeSpan.FromMilliseconds (700), session.Token).ConfigureAwait (false);
			if (!confirmed && Volatile.Read (ref _muteGeneration) == generation && !session.Token.IsCancellationRequested && Current.Power == DevicePowerState.On)
				_logger.Warning ($"LG soundbar did not confirm {(muted ? "Mute" : "Unmute")}.");
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
		}

	private void StepVolume (bool up, CommandFunction action)
		{
		Task TvStep (TvProtocol socket, CancellationToken token) => socket.ChangeVolumeAsync (up, token);
		Task<SoundbarState> BarStep (SoundbarClient bar, SoundbarState state, CancellationToken token) =>
			bar.SetVolumeAsync (state, Math.Min (state.Maximum, Math.Max (0, state.Volume + (up ? 1 : -1))), token);
		if (action is not (CommandFunction.Pulse or CommandFunction.High or CommandFunction.Low)) return;
		lock (_lifecycle)
			{
			int generation = Interlocked.Increment (ref _volumeRamp);
			if (_session is not { } session) return;
			if (action == CommandFunction.Pulse)
				_ = session.Commands.Enqueue (() => RunAudioAsync (session, TvStep, BarStep));
			if (action == CommandFunction.High)
				_ = RampAsync (session, generation, Current.Power == DevicePowerState.On, TvStep, BarStep);
			}
		}

	private async Task RampAsync (Session session, int generation, bool pressedWhileAwake, Func<TvProtocol, CancellationToken, Task> television,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		try
			{
			for (int i = 0; i < 30 && Volatile.Read (ref _volumeRamp) == generation; i++)
				{
				// While awake, release stops a hold from repeating and preserves the tap already queued.
				bool preserveTap = i == 0 && pressedWhileAwake;
				bool ShouldStep () => preserveTap || Volatile.Read (ref _volumeRamp) == generation;
				await session.Commands.Enqueue (() => ShouldStep ()
					? RunAudioAsync (session,
						(socket, token) => ShouldStep () ? television (socket, token) : Task.CompletedTask,
						(bar, state, token) => ShouldStep () ? soundbar (bar, state, token) : Task.FromResult (state))
					: Task.CompletedTask).ConfigureAwait (false);
				await Task.Delay (350, session.Token).ConfigureAwait (false);
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
		}

	private void DispatchAudio (Func<TvProtocol, CancellationToken, Task> television,
		Func<Session, SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		lock (_lifecycle)
			if (_session is { } session)
				_ = session.Commands.Enqueue (() => RunAudioAsync (session, television, (bar, state, token) => soundbar (session, bar, state, token)));
		}

	private async Task RunAudioAsync (Session session, Func<TvProtocol, CancellationToken, Task> television,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>> soundbar)
		{
		if (session.StandbyAfterWake || Current.Power == DevicePowerState.PoweringOff) return;
		if (session.Soundbar is not { } bar)
			{
			await RunIoAsync (session, active => AudioCommandAsync (active, television), false).ConfigureAwait (false);
			return;
			}
		if (Current.Power == DevicePowerState.PoweringOn)
			await RunIoAsync (session, async active => { await GetAwakeProtocolAsync (active).ConfigureAwait (false); }, false).ConfigureAwait (false);
		if (Current.Power == DevicePowerState.On)
			await RunSoundbarAsync (session, bar, soundbar).ConfigureAwait (false);
		}

	private async Task<SoundbarState?> RunSoundbarAsync (Session session, SoundbarClient bar,
		Func<SoundbarClient, SoundbarState, CancellationToken, Task<SoundbarState>>? command)
		{
		bool entered = false;
		try
			{
			entered = await session.SoundbarIo.WaitAsync (command == null ? 0 : 6000, session.Token).ConfigureAwait (false);
			if (!entered || command == null && Current.Power != DevicePowerState.On) return null;
			var feedback = await bar.ReadStateAsync (session.Token).ConfigureAwait (false);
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
		catch (Exception) when (session.Token.IsCancellationRequested) { }
		catch (Exception error) when (IsOfflineError (error) || error is TimeoutException)
			{
			string failure = $"LG soundbar audio unavailable ({error.GetType ().Name}).";
			if (session.LastSoundbarFailure != failure) _logger.Warning (failure);
			session.LastSoundbarFailure = failure;
			Update (session, state => state.With (null, null, state.VolumeMaximum));
			}
		finally { if (entered) session.SoundbarIo.Release (); }
		return null;
		}

	private async Task PollSoundbarAsync (Session session, SoundbarClient bar)
		{
		try
			{
				while (true)
					{
					await RunSoundbarAsync (session, bar, null).ConfigureAwait (false);
					await Task.Delay (PollInterval, session.Token).ConfigureAwait (false);
					}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
		}

	private async Task AudioCommandAsync (Session session, Func<TvProtocol, CancellationToken, Task> command)
		{
		var socket = await GetAwakeProtocolAsync (session).ConfigureAwait (false);
		if (socket == null) return;
		await command (socket, session.Token).ConfigureAwait (false);
		var audio = await socket.ReadAudioAsync (session.Token).ConfigureAwait (false);
		Update (session, state => state.With (volume: audio.Item1, muted: audio.Item2));
		}

	private async Task WakeAsync (Session session)
		{
		session.StandbyAfterWake = false;
		if (Current.Power == DevicePowerState.On || DateTime.UtcNow < session.WakeUntil) return;
		TimeSpan shutdownRemaining = session.ShuttingDownUntil - DateTime.UtcNow;
		if (shutdownRemaining > TimeSpan.Zero) await Task.Delay (shutdownRemaining, session.Token).ConfigureAwait (false);
		session.ShuttingDownUntil = DateTime.MinValue;
		session.Phase = "Wake-on-LAN";
		await TvProtocol.WakeAsync (session.Mac, session.WakeAddress, session.Token).ConfigureAwait (false);
		DateTime wakeSent = DateTime.UtcNow;
		session.WakeUntil = wakeSent + WakeTimeout;
		session.WakeRetryAt = wakeSent + WakeRetryDelay;
		session.ReconnectAfter = DateTime.MinValue;
		Update (session, state => state with
			{
			Power = DevicePowerState.PoweringOn,
			Online = !session.PairingRejected && state.Graph.Inputs.Count != 0,
			Ready = !session.PairingRejected && state.Graph.Inputs.Count != 0
			});
		}

	private async Task PowerOffAsync (Session session)
		{
		Interlocked.Increment (ref _volumeRamp);
		Interlocked.Increment (ref _muteGeneration);
		session.PendingInput = null;
		session.PendingSoundOutput = null;
		if (Current.Power == DevicePowerState.PoweringOn && DateTime.UtcNow < session.WakeUntil)
			{
			session.StandbyAfterWake = true;
			return;
			}
		if (session.Protocol is { } protocol && Current.Power != DevicePowerState.Off)
			await SendStandbyAsync (session, protocol).ConfigureAwait (false);
		}

	private async Task<bool> SendStandbyAsync (Session session, TvProtocol protocol)
		{
		session.Phase = "TV standby";
		if (!await protocol.TurnOffAsync (session.Token).ConfigureAwait (false)) return false;
		session.WakeUntil = DateTime.MinValue;
		session.StandbyAfterWake = false;
		session.ShuttingDownUntil = DateTime.UtcNow.AddSeconds (5);
		Update (session, state => state with { Power = DevicePowerState.PoweringOff });
		return true;
		}

	private async Task<TvProtocol?> GetAwakeProtocolAsync (Session session)
		{
		if (Current.Power == DevicePowerState.On) return session.Protocol;
		while (DateTime.UtcNow < session.WakeUntil)
			{
			try { await RefreshAsync (session).ConfigureAwait (false); }
			catch (Exception error) when (IsOfflineError (error) && !session.Token.IsCancellationRequested)
				{
				Disconnect (session);
				}
			if (Current.Power == DevicePowerState.On) return session.Protocol;
			await Task.Delay (WakePollInterval, session.Token).ConfigureAwait (false);
			}
		return null;
		}

	private async Task PollAsync (Session session)
		{
		try
			{
			while (!session.Token.IsCancellationRequested)
				{
				await RunIoAsync (session, RefreshAsync, true).ConfigureAwait (false);
				var interval = Current.Power == DevicePowerState.PoweringOn ? WakePollInterval : PollInterval;
				await Task.Delay (interval, session.Token).ConfigureAwait (false);
				}
			}
		catch (OperationCanceledException) when (session.Token.IsCancellationRequested) { }
		finally
			{
			await _io.WaitAsync ().ConfigureAwait (false);
			try { session.Protocol?.Dispose (); session.Protocol = null; }
			finally { _io.Release (); }
			}
		}

	private async Task RefreshAsync (Session session)
		{
		if (session.PairingRejected) return;
		DateTime now = DateTime.UtcNow;
		if (!session.StandbyAfterWake && session.WakeRetryAt != DateTime.MinValue && now >= session.WakeRetryAt && now < session.WakeUntil)
			{
			session.WakeRetryAt = DateTime.MinValue;
			session.Phase = "Wake-on-LAN retry";
			await TvProtocol.WakeAsync (session.Mac, session.WakeAddress, session.Token).ConfigureAwait (false);
			}
		if (now < session.ReconnectAfter) return;
		if (session.Protocol == null)
			{
			session.Protocol = await session.Connection.ConnectAsync (session.Token,
				phase => session.Phase = phase, "Crestron Home LG webOS").ConfigureAwait (false);
			session.RefreshInputsAfter = DateTime.MinValue;
			}
		InputGraph graph = Current.Graph;
		if (DateTime.UtcNow >= session.RefreshInputsAfter)
			{
			session.Phase = "HDMI inventory";
			TvInput[] inputs = await session.Protocol.GetHdmiInputsAsync (session.Token).ConfigureAwait (false);
			if (inputs.Length != 0 && !graph.Matches (inputs))
				{
				graph = new InputGraph (inputs, session.ArcInput, session.OpticalOutput);
				RememberTopology (session, inputs);
				}
			session.RefreshInputsAfter = DateTime.UtcNow.AddSeconds (30);
			}
		TvFeedback observed = await session.Protocol.ReadFeedbackAsync (session.Token, phase => session.Phase = phase).ConfigureAwait (false);
		if (observed.Power == TvPower.On && session.StandbyAfterWake && DateTime.UtcNow < session.WakeUntil)
			{
			if (await SendStandbyAsync (session, session.Protocol).ConfigureAwait (false)) return;
			session.StandbyAfterWake = false;
			}
		session.Phase = "publishing confirmed TV state";
		var before = Current;
		DevicePowerState? power = observed.Power switch
			{
			TvPower.On when DateTime.UtcNow < session.ShuttingDownUntil => DevicePowerState.PoweringOff,
			TvPower.On => DevicePowerState.On,
			TvPower.Off when DateTime.UtcNow < session.WakeUntil => DevicePowerState.PoweringOn,
			TvPower.Off => DevicePowerState.Off,
			_ when DateTime.UtcNow < session.WakeUntil => DevicePowerState.PoweringOn,
			_ when before.Power is DevicePowerState.PoweringOff or DevicePowerState.Off => DevicePowerState.Off,
			_ => null,
			};
		// webOS may report a blank foreground while entering or leaving standby.
		// Retain the last known route until there is an awake display to read it from.
		string? source = power == DevicePowerState.On
			? graph.Inputs.FirstOrDefault (pair => pair.Value.AppId == observed.Foreground).Key
			: before.Source;
		bool selectingInput = power == DevicePowerState.On && session.PendingInput is string pending &&
			!string.Equals (source, pending, StringComparison.Ordinal) && graph.Inputs.ContainsKey (pending);
		if (selectingInput && session.RoomRouting != null && DateTime.UtcNow < session.WakeUntil &&
			session.PendingInput is string wakeInput && graph.Inputs.TryGetValue (wakeInput, out TvInput wakeTarget))
			{
			// Keep the selected Home source through wake. Reporting the previous HDMI input
			// alongside Ready/On lets Home reconcile the room against that stale input.
			session.Phase = "HDMI selection during wake";
			await session.Protocol.SetInputAsync (wakeTarget.Id!, session.Token).ConfigureAwait (false);
			string? foreground = await session.Protocol.ReadForegroundAsync (session.Token).ConfigureAwait (false);
			if (!string.Equals (foreground, wakeTarget.AppId, StringComparison.Ordinal)) return;
			source = wakeInput;
			selectingInput = false;
			}
		if (power == DevicePowerState.On)
			{
			session.WakeUntil = DateTime.MinValue;
			session.StandbyAfterWake = false;
			}
		else ClearTimedOutWake (session);
		if (observed.Power.HasValue) session.HasConfirmedPower = true;
		string? soundOutput = power == DevicePowerState.On
			? await session.Protocol.GetSoundOutputAsync (session.Token).ConfigureAwait (false)
			: before.SoundOutput;
		if (soundOutput == null && graph.AudioModes.Count == 1) soundOutput = SpeakerMode;
		IDictionary<string, ActiveRoute> routes = before.Source == source && before.SoundOutput == soundOutput && ReferenceEquals (graph, before.Graph)
			? before.ActiveRoutes : graph.GetActiveRoutes (source, soundOutput);
		Update (session, latest => new DisplayState
			{
			Online = true, Ready = graph.Inputs.Count != 0 && (power.HasValue || CanRouteBeforeFirstPowerFeedback (session, graph)), Power = power,
			Graph = graph, Source = source, SoundOutput = soundOutput, ActiveRoutes = routes,
			Volume = session.Soundbar == null ? observed.Volume : latest.Volume,
			Muted = session.Soundbar == null ? observed.Muted : latest.Muted,
			VolumeMaximum = latest.VolumeMaximum
			});
		session.LastFailure = null;
		if (power == DevicePowerState.On && session.PendingInput is string requested)
			{
			if (!selectingInput || !graph.Inputs.TryGetValue (requested, out TvInput input))
				session.PendingInput = null;
			else
				{
				session.Phase = "HDMI selection";
				await session.Protocol.SetInputAsync (input.Id!, session.Token).ConfigureAwait (false);
				session.Phase = "confirming HDMI selection";
				string? foreground = await session.Protocol.ReadForegroundAsync (session.Token).ConfigureAwait (false);
				if (foreground != null && string.Equals (foreground, input.AppId, StringComparison.Ordinal))
					{
					Update (session, latest => latest with
						{
						Source = requested, ActiveRoutes = graph.GetActiveRoutes (requested, latest.SoundOutput)
						});
					session.PendingInput = null;
					}
				return;
				}
			}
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

	private void Dispatch (Func<Session, Task> action)
		{
		lock (_lifecycle)
			if (_session is { } session) _ = session.Commands.Enqueue (() => RunIoAsync (session, action, false));
		}

	private async Task RunIoAsync (Session session, Func<Session, Task> action, bool polling)
		{
		bool entered = false;
		try
			{
			entered = await _io.WaitAsync (polling ? 0 : 6000, session.Token).ConfigureAwait (false);
			if (!entered) return;
			await action (session).ConfigureAwait (false);
			}
		catch (Exception) when (session.Token.IsCancellationRequested) { }
		catch (TvCommandException error)
			{
			if (error.PairingRejected)
				{
				session.PairingRejected = true;
				Disconnect (session);
				}
			_logger.Warning (error.Message);
			}
		catch (Exception error) when (IsOfflineError (error))
			{
			Disconnect (session);
			string detail = error is IOException io && (io.Message.StartsWith ("The TV", StringComparison.Ordinal) ||
				io.Message.StartsWith ("Invalid SSAP", StringComparison.Ordinal)) ? " " + io.Message : "";
			string failure = $"webOS connection unavailable during {session.Phase} ({error.GetType ().Name}, 0x{error.HResult:X8}).{detail}";
			if (session.LastFailure != failure) _logger.Warning (failure);
			session.LastFailure = failure;
			}
		catch (Exception error)
			{
			// webOS may accept TCP while TLS or SSAP is still starting. Keep the
			// short retry interval during a requested wake, even on an unexpected error.
			Disconnect (session, TimeSpan.FromSeconds (30));
			string failure = $"webOS operation failed during {session.Phase} ({error.GetType ().Name}, 0x{error.HResult:X8}).";
			if (session.LastFailure != failure) _logger.Error (failure);
			session.LastFailure = failure;
			}
		finally { if (entered) _io.Release (); }
		}

	private static bool IsOfflineError (Exception error) =>
		error is IOException or SocketException or OperationCanceledException or ObjectDisposedException or AuthenticationException or SerializationException;

	private void LoadTopology ()
		{
		try
			{
			if (!File.Exists (_topologyFile)) return;
			var saved = TvJson.Read<HdmiInventory> (File.ReadAllBytes (_topologyFile));
			TvInput[] inputs = TvProtocol.HdmiInputs (saved.Inputs ?? []);
			if (saved.Target is { Length: > 0 } target && inputs.Length != 0)
				{
				_topologyTarget = target;
				_state = new DisplayState { Graph = new InputGraph (inputs) };
				}
			}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or SerializationException)
			{
			_logger.Warning ("Could not read the saved webOS HDMI inventory.");
			}
		}

	private void RememberTopology (Session session, TvInput[] inputs)
		{
		lock (_lifecycle)
			{
			if (!ReferenceEquals (_session, session) || _disposed) return;
			try
				{
				TvJson.WriteAtomically (_topologyFile, new HdmiInventory { Target = session.Target, Inputs = inputs });
				_topologyTarget = session.Target;
				}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or SerializationException)
				{
				_logger.Warning ("Could not save the reported webOS HDMI inventory.");
				}
			}
		}

	private void Disconnect (Session session, TimeSpan? idleRetryDelay = null)
		{
		session.Protocol?.Dispose ();
		session.Protocol = null;
		DateTime now = DateTime.UtcNow;
		session.ReconnectAfter = now + (now < session.WakeUntil ? WakePollInterval : idleRetryDelay ?? PollInterval);
		ClearTimedOutWake (session);
		Update (session, state =>
			{
			DevicePowerState? power = DateTime.UtcNow < session.WakeUntil ? DevicePowerState.PoweringOn :
				state.Power is DevicePowerState.PoweringOff or DevicePowerState.Off ? DevicePowerState.Off : null;
			// The display can accept a queued route during a bounded wake, even before webOS accepts connections.
			bool acceptsCommands = ((power is DevicePowerState.Off or DevicePowerState.PoweringOn) &&
				!session.PairingRejected && state.Graph.Inputs.Count != 0) || CanRouteBeforeFirstPowerFeedback (session, state.Graph);
			return state with { Online = acceptsCommands, Ready = acceptsCommands, Power = power };
			});
		}

	// The queued-command workaround can accept a new route and send Wake-on-LAN while
	// webOS is asleep. Keep power unknown until we have TV feedback.
	private static bool CanRouteBeforeFirstPowerFeedback (Session session, InputGraph graph) =>
		session.RoomRouting != null && !session.HasConfirmedPower && !session.PairingRejected && graph.Inputs.Count != 0;

	private static void ClearTimedOutWake (Session session)
		{
		if (session.WakeUntil == DateTime.MinValue || DateTime.UtcNow < session.WakeUntil) return;
		session.WakeUntil = DateTime.MinValue;
		session.StandbyAfterWake = false;
		session.PendingInput = null;
		session.PendingSoundOutput = null;
		}

	private ConfigurationItemErrors? ApplyConfiguration (DataDrivenConfigurationController.ApplyConfigurationAction action,
		string step, IDictionary<string, DriverEntityValue?> values)
		{
		lock (_lifecycle)
			{
			if (_disposed) return null;
			if (action == DataDrivenConfigurationController.ApplyConfigurationAction.ClearValues)
				{
				string oldRoutingStatus = RoomRoutingFallbackStatus;
				_roomCommandWorkaroundEnabled = true;
				_roomRoutingPath = _processorSshHost = _processorSshUser = _processorSshPassword = _processorSshFingerprint = "";
				StopSession (Current.Graph);
				NotifyRoomRoutingStatus (oldRoutingStatus);
				return null;
				}
			string host = ReadString (values, "_Host_") ?? _session?.Host ?? "";
			long port = values.TryGetValue ("_Port_", out var portValue) && portValue.HasValue && portValue.Value.TryGetValue (out long p) ? p : _session?.Port ?? 3001;
			string macText = ReadString (values, "mac") ?? _session?.MacText ?? "";
			string broadcast = ReadString (values, "wakeAddress") ?? _session?.WakeAddress.ToString () ?? "";
			string? soundbarHost = values.ContainsKey ("soundbarHost") ? ReadString (values, "soundbarHost") : _session?.SoundbarHost;
			if (soundbarHost?.Length == 0) soundbarHost = null;
			string? arcPort = ReadString (values, "arcPort");
			string? arcInput = values.ContainsKey ("arcPort") ? null : _session?.ArcInput;
			bool opticalOutput = values.TryGetValue ("opticalOutput", out var optical)
				? optical.HasValue && optical.Value.TryGetValue (out bool enabled) && enabled
				: _session?.OpticalOutput == true;
			var errors = new Dictionary<string, string> ();
			bool roomCommandWorkaround = _roomCommandWorkaroundEnabled;
			if (values.TryGetValue (EnableRoomCommandWorkaroundSetting, out var fallbackValue))
				{
				roomCommandWorkaround = true;
				if (fallbackValue.HasValue && !fallbackValue.Value.TryGetValue (out roomCommandWorkaround))
					errors[EnableRoomCommandWorkaroundSetting] = "Select whether to enable the room command workaround.";
				}
			string roomPath = ReadString (values, "RoomRoutingPath") ?? _roomRoutingPath;
			string sshHost = ReadString (values, "ProcessorSshHost") ?? _processorSshHost;
			string sshUser = ReadString (values, "ProcessorSshUserName") ?? _processorSshUser;
			string sshPassword = values.TryGetValue ("ProcessorSshPassword", out var credential) && credential.HasValue &&
				credential.Value.TryGetValue (out string password) ? password : _processorSshPassword;
			string fingerprint = ReadString (values, "ProcessorSshFingerprint") ?? _processorSshFingerprint;
			var routing = roomCommandWorkaround && roomPath.Length != 0
				? ReadRoomRoutingSettings (roomPath, sshHost, sshUser, sshPassword, fingerprint, errors) : null;
			if (Uri.CheckHostName (host) == UriHostNameType.Unknown) errors["_Host_"] = "Enter the TV's IP address or hostname.";
			if (soundbarHost != null && Uri.CheckHostName (soundbarHost) == UriHostNameType.Unknown)
				errors["soundbarHost"] = "Enter the LG soundbar's IP address or hostname.";
			if (port is not (3000 or 3001)) errors["_Port_"] = "Choose port 3001 or 3000.";
			if (!TvProtocol.TryMac (macText, out byte[] mac)) errors["mac"] = "Enter a valid TV MAC address.";
			if (!string.IsNullOrEmpty (arcPort))
				{
				if (int.TryParse (arcPort, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0)
					arcInput = "hdmi_" + number.ToString (CultureInfo.InvariantCulture);
				else errors["arcPort"] = "Enter the HDMI port number printed beside ARC or eARC.";
				}
			IPAddress wakeAddress = IPAddress.Broadcast;
			if (broadcast.Length != 0)
				{
				if (IPAddress.TryParse (broadcast, out IPAddress candidate) && candidate.AddressFamily == AddressFamily.InterNetwork)
					wakeAddress = candidate;
				else errors["wakeAddress"] = "Enter an IPv4 broadcast address or leave blank.";
				}
			if (errors.Count != 0) return new ConfigurationItemErrors (errors, null);
			_roomCommandWorkaroundEnabled = roomCommandWorkaround;
			_roomRoutingPath = roomPath;
			_processorSshHost = sshHost;
			_processorSshUser = sshUser;
			_processorSshPassword = sshPassword;
			_processorSshFingerprint = fingerprint;
			if (_session is { } existing && existing.Host == host && existing.Port == port &&
				existing.Mac.SequenceEqual (mac) && existing.WakeAddress.Equals (wakeAddress) && existing.ArcInput == arcInput &&
				existing.OpticalOutput == opticalOutput && string.Equals (existing.SoundbarHost, soundbarHost, StringComparison.OrdinalIgnoreCase) &&
				existing.RoomRouting == routing && !existing.PairingRejected)
				return null;
			bool oldFallback = RoomRoutingFallbackEnabled;
			string previousRoutingStatus = RoomRoutingFallbackStatus;
			var connection = new TvConnection (host, (int)port, Path.Combine (_dataFolder, "Pairings"), mac);
			var session = new Session (host, (int)port, macText, mac, wakeAddress, arcInput, opticalOutput, soundbarHost, routing, connection,
				new CancellationTokenSource (), error => _logger.Error ($"LG display command failed ({error.GetType ().Name})."));
			var graph = session.Target == _topologyTarget ? Current.Graph : DisplayState.EmptyGraph;
			StopSession (graph.WithAudioOutputs (arcInput, opticalOutput));
			_session = session;
			if (CanRouteBeforeFirstPowerFeedback (session, Current.Graph))
				Update (session, state => state with { Online = true, Ready = true });
			if (oldFallback != RoomRoutingFallbackEnabled)
				NotifyPropertyChanged ("roomRoutingFallbackEnabled", new DriverEntityValue (oldFallback), new DriverEntityValue (RoomRoutingFallbackEnabled));
			NotifyRoomRoutingStatus (previousRoutingStatus);
			_ = Task.Run (() => PollAsync (session));
			if (session.Soundbar is { } bar) _ = Task.Run (() => PollSoundbarAsync (session, bar));
			if (routing != null) _ = Task.Run (() => WatchRoomRouteAsync (session, routing));
			return null;
			}
		}

	private static ProcessorRoomRouteSettings? ReadRoomRoutingSettings (string path, string host, string user,
		string password, string fingerprint, IDictionary<string, string> errors)
		{
		string[] ids = path.Split ('/');
		int location = 0, display = 0;
		if (ids.Length != 2 || !int.TryParse (ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out location) ||
			!int.TryParse (ids[1], NumberStyles.None, CultureInfo.InvariantCulture, out display) || location <= 0 || display <= 0)
			errors["RoomRoutingPath"] = "Enter a room ID and display device ID separated by a slash.";
		if (host.Length != 0 && Uri.CheckHostName (host) == UriHostNameType.Unknown) errors["ProcessorSshHost"] = "Enter a host name or IP address.";
		if (user.Length == 0) errors["ProcessorSshUserName"] = "Enter the processor SSH user name.";
		if (password.Length == 0) errors["ProcessorSshPassword"] = "Enter the processor SSH password.";
		if (fingerprint.StartsWith ("SHA256:", StringComparison.OrdinalIgnoreCase)) fingerprint = fingerprint.Substring (7);
		fingerprint = fingerprint.TrimEnd ('=');
		try
			{
			if (fingerprint.Length != 43 || Convert.FromBase64String (fingerprint + "=").Length != 32)
				errors["ProcessorSshFingerprint"] = "Enter a verified SHA-256 SSH host key fingerprint.";
			}
		catch (FormatException) { errors["ProcessorSshFingerprint"] = "Enter a verified SHA-256 SSH host key fingerprint."; }
		return errors.Count == 0 ? new (location, display, host, user, password, fingerprint) : null;
		}

	private async Task WatchRoomRouteAsync (Session session, ProcessorRoomRouteSettings settings)
		{
		// The enabled workaround takes source selections from Home even when native display callbacks stop.
		var token = session.Token;
		var selection = new RoomRoutingSelection ();
		while (!token.IsCancellationRequested)
			{
			try
				{
				PublishRoomRoutingStatus (session, "Connecting to Home");
				string host = settings.Host.Length != 0 ? settings.Host : Dns.GetHostEntry (Dns.GetHostName ()).AddressList
					.First (address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback (address)).ToString ();
				using var home = new ProcessorRoomRouting (settings with { Host = host });
				await home.ConnectAsync (token).ConfigureAwait (false);
				while (!token.IsCancellationRequested)
					{
					int source = await home.ReadVideoSourceAsync (settings.LocationId, token).ConfigureAwait (false);
					bool? displayAwake = Current.Power switch
						{
						DevicePowerState.On => true,
						DevicePowerState.Off => false,
						_ => null
						};
					if (selection.Observe (source, displayAwake))
						{
						string? input = await home.ReadDisplayInputAsync (settings.LocationId, settings.DisplayId, source,
							Current.Graph.Inputs.Keys, token).ConfigureAwait (false);
						if (input == null)
							PublishRoomRoutingStatus (session, $"Waiting for Home route for source {source}");
						else
							{
							PublishRoomRoutingStatus (session, $"Dispatching {input} for source {source}");
							bool delivered = false;
							await session.Commands.Enqueue (async () =>
								{
								int currentSource = await home.ReadVideoSourceAsync (settings.LocationId, token).ConfigureAwait (false);
								if (currentSource != source)
									{
									selection.Observe (currentSource);
									return;
									}
								await RunIoAsync (session, async active =>
									{
									if (selection.InitialRoute && Current.Power != DevicePowerState.On)
										{
										if (Current.Power == DevicePowerState.Off || active.StandbyAfterWake)
											selection.Confirm (source);
										return;
										}
									if (active.StandbyAfterWake || Current.Power == DevicePowerState.PoweringOff) return;
									if (Current.Power != DevicePowerState.On || !string.Equals (Current.Source, input, StringComparison.OrdinalIgnoreCase))
										await ApplyRouteAsync (active, new (input, null)).ConfigureAwait (false);
									delivered = (Current.Power is DevicePowerState.On or DevicePowerState.PoweringOn) &&
										(string.Equals (Current.Source, input, StringComparison.OrdinalIgnoreCase) ||
										 string.Equals (active.PendingInput, input, StringComparison.OrdinalIgnoreCase));
									}, false).ConfigureAwait (false);
								}).ConfigureAwait (false);
							if (delivered)
								{
								selection.Confirm (source);
								PublishRoomRoutingStatus (session, $"Dispatched {input} for source {source}");
								}
							else
								PublishRoomRoutingStatus (session, $"Waiting to dispatch {input} for source {source}");
							}
						}
					else if (source <= 0 || session.RoomRoutingStatus == "Connecting to Home")
						PublishRoomRoutingStatus (session, "Watching Home for a source selection");
					await Task.Delay (TimeSpan.FromSeconds (2), token).ConfigureAwait (false);
					}
				}
			catch (Exception) when (token.IsCancellationRequested) { return; }
			catch (Exception error)
				{
				string type = error.GetType ().Name;
				PublishRoomRoutingStatus (session, $"Retrying Home media lookup ({type})");
				try { await Task.Delay (TimeSpan.FromSeconds (8), token).ConfigureAwait (false); }
				catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
				}
			}
		}

	private void PublishRoomRoutingStatus (Session session, string status)
		{
		lock (_lifecycle)
			{
			if (!ReferenceEquals (_session, session) || _disposed || session.RoomRoutingStatus == status) return;
			string previous = RoomRoutingFallbackStatus;
			session.RoomRoutingStatus = status;
			NotifyRoomRoutingStatus (previous);
			}
		}

	private void NotifyRoomRoutingStatus (string previous)
		{
		string current = RoomRoutingFallbackStatus;
		if (current != previous)
			NotifyPropertyChanged ("roomRoutingFallbackStatus", new DriverEntityValue (previous), new DriverEntityValue (current));
		}

	private static string? ReadString (IDictionary<string, DriverEntityValue?> values, string id) =>
		values.TryGetValue (id, out var item) && item.HasValue && item.Value.TryGetValue (out string text) ? text?.Trim () : null;

	private void StopSession (InputGraph graph)
		{
		Interlocked.Increment (ref _volumeRamp);
		var previous = _session;
		_session = null;
		previous?.Lifetime.Cancel ();
		Publish (new DisplayState { Graph = graph });
		}

	private void Update (Session session, Func<DisplayState, DisplayState> update)
		{
		lock (_lifecycle)
			if (ReferenceEquals (_session, session) && !_disposed)
				Publish (update (Current));
		}

	private void Publish (DisplayState state)
		{
		var before = Current;
		Volatile.Write (ref _state, state);
		if (!ReferenceEquals (before.Graph, state.Graph))
			{
			NotifyPropertyChanged ("mediaDevice:nodes", CreateValueForEntries (state.Graph.Nodes));
			NotifyPropertyChanged ("mediaDevice:connectors", CreateValueForEntries (state.Graph.Connectors));
			NotifyPropertyChanged ("mediaDevice:availableRoutes", CreateValueForEntries (state.Graph.Available));
			}
		using (PropertyChangeTracker.StartBatchedUpdate (false))
			{
			NotifyPropertyChanged ("onlineIndicator:isOnline", new DriverEntityValue (before.Online), new DriverEntityValue (state.Online));
			NotifyPropertyChanged ("readyIndicator:isReady", new DriverEntityValue (before.Ready), new DriverEntityValue (state.Ready));
			NotifyPropertyChanged ("devicePower:state", CreateValueForObject (before.Power), CreateValueForObject (state.Power));
			if (before.VolumeMaximum != state.VolumeMaximum)
				NotifyPropertyChanged ("audioLevel:relativeRange", new DriverEntityValue (before.AudioRange), new DriverEntityValue (state.AudioRange));
			NotifyPropertyChanged ("audioLevel:relative", VolumeValue (before), VolumeValue (state));
			NotifyPropertyChanged ("audioLevel:isMuted", MuteValue (before.Muted), MuteValue (state.Muted));
			if (!ReferenceEquals (before.ActiveRoutes, state.ActiveRoutes))
				{
				var previousRoutes = CreateValueForEntries (before.ActiveRoutes);
				var currentRoutes = CreateValueForEntries (state.ActiveRoutes);
				if (!previousRoutes.Equals (currentRoutes))
					NotifyPropertyChanged ("mediaDevice:activeRoutes", currentRoutes);
				}
			}
		}

	private static DriverEntityValue VolumeValue (DisplayState state) =>
		state.RelativeAudioLevel is double level ? new DriverEntityValue (level) : default;

	private static DriverEntityValue MuteValue (bool? muted) =>
		muted is bool active ? new DriverEntityValue (active) : default;

	public override void Dispose ()
		{
		lock (_lifecycle)
			{
			if (_disposed) return;
			_disposed = true;
			Interlocked.Increment (ref _volumeRamp);
			_session?.Lifetime.Cancel ();
			_session = null;
			}
		base.Dispose ();
		}

	private sealed class Session (string host, int port, string macText, byte[] mac, IPAddress wakeAddress, string? arcInput, bool opticalOutput,
		string? soundbarHost, ProcessorRoomRouteSettings? roomRouting, TvConnection connection, CancellationTokenSource lifetime, Action<Exception> reportCommandError)
		{
		internal string Host { get; } = host;
		internal int Port { get; } = port;
		internal string Target => $"{Host.ToLowerInvariant ()}:{Port}";
		internal string MacText { get; } = macText;
		internal byte[] Mac { get; } = mac;
		internal IPAddress WakeAddress { get; } = wakeAddress;
		internal string? ArcInput { get; } = arcInput;
		internal bool OpticalOutput { get; } = opticalOutput;
		internal string? SoundbarHost { get; } = soundbarHost;
		internal ProcessorRoomRouteSettings? RoomRouting { get; } = roomRouting;
		internal volatile string? RoomRoutingStatus = roomRouting is null ? null : "Starting Home media lookup";
		internal SoundbarClient? Soundbar { get; } = soundbarHost == null ? null : new SoundbarClient (soundbarHost);
		internal SoundbarVolumeCommands SoundbarVolume { get; } = new ();
		internal SemaphoreSlim SoundbarIo { get; } = new (1, 1);
		internal string? LastSoundbarFailure { get; set; }
		internal CancellationTokenSource Lifetime { get; } = lifetime;
		internal CancellationToken Token => Lifetime.Token;
		internal DisplayCommandQueue Commands { get; } = new (lifetime.Token, reportCommandError);
		internal TvConnection Connection { get; } = connection;
		internal TvProtocol? Protocol { get; set; }
		internal string? PendingInput { get; set; }
		internal string? PendingSoundOutput { get; set; }
		internal bool StandbyAfterWake { get; set; }
		internal DateTime WakeUntil { get; set; }
		internal DateTime WakeRetryAt { get; set; }
		internal DateTime ShuttingDownUntil { get; set; }
		internal DateTime ReconnectAfter { get; set; }
		internal DateTime RefreshInputsAfter { get; set; }
		internal bool PairingRejected { get; set; }
		internal bool HasConfirmedPower { get; set; }
		internal string Phase { get; set; } = "starting connection";
		internal string? LastFailure { get; set; }
		}

	private sealed record DisplayState
		{
		internal static readonly InputGraph EmptyGraph = new ([]);
		internal bool Online { get; init; }
		internal bool Ready { get; init; }
		internal DevicePowerState? Power { get; init; }
		internal InputGraph Graph { get; init; } = EmptyGraph;
		internal IDictionary<string, ActiveRoute> ActiveRoutes { get; init; } = new Dictionary<string, ActiveRoute> ();
		internal string? Source { get; init; }
		internal string? SoundOutput { get; init; }
		internal int? Volume { get; init; }
		internal int VolumeMaximum { get; init; } = 100;
		internal DriverEntityValueRelativeRange AudioRange => new (1.0 / VolumeMaximum);
		internal double? RelativeAudioLevel => Volume / (double)VolumeMaximum;
		internal bool? Muted { get; init; }
		internal DisplayState With (int? volume, bool? muted, int maximum = 100) => this with { Volume = volume, VolumeMaximum = maximum, Muted = muted };
		}

	private sealed class InputGraph
		{
		private static readonly ContentAttribute[] AudioVideo = [ContentAttribute.Audio, ContentAttribute.Video, ContentAttribute.StereoAudio];
		private static readonly ContentAttribute[] Stereo = [ContentAttribute.Audio, ContentAttribute.StereoAudio];
		private static readonly ContentAttribute[] ArcAudio = [ContentAttribute.Audio, ContentAttribute.StereoAudio, ContentAttribute.MultichannelAudio];
		private const string ArcGroup = "hdmi-arc";
		private readonly TvInput[] _inputs;
		private readonly string? _arcInput;
		private readonly bool _opticalOutput;

		internal Dictionary<string, TvInput> Inputs { get; }
		internal IDictionary<string, MediaNode> Nodes { get; }
		internal IDictionary<string, MediaConnector> Connectors { get; }
		internal IDictionary<string, AvailableRoute> Available { get; }
		internal IReadOnlyDictionary<string, string> AudioModes { get; }

		internal InputGraph (TvInput[] inputs, string? arcInput = null, bool opticalOutput = false)
			{
			_inputs = inputs;
			_arcInput = arcInput;
			_opticalOutput = opticalOutput;
			Inputs = inputs.ToDictionary (input => input.Id!.ToLowerInvariant (), StringComparer.Ordinal);
			Nodes = Inputs.ToDictionary (pair => pair.Key, pair => new MediaNode (pair.Value.Label ?? pair.Value.Id!, AudioVideo));
			Nodes.Add (Output, new MediaNode ("TV screen and room audio", AudioVideo, DriverController.RootControllerId));
			Nodes.Add (Speakers, new MediaNode ("TV speakers", Stereo, DriverController.RootControllerId));
			Connectors = Inputs.ToDictionary (pair => pair.Key + "-connector",
				pair => new MediaConnector (pair.Value.Id!.Replace ("_", " "), pair.Key, ConnectorType.Hdmi, AudioVideo, pair.Key == arcInput ? ArcGroup : null));
			Connectors.Add ("built-in-display", new MediaConnector ("TV screen and room audio", Output, ConnectorType.Generic, AudioVideo));
			var audioModes = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase) { [Speakers] = SpeakerMode };
			string[] sources = Inputs.Keys.ToArray ();
			Available = new Dictionary<string, AvailableRoute>
				{
				[Output] = new (sources, sources, true),
				[Speakers] = new (sources, [], arcInput == null && !opticalOutput)
				};
			if (arcInput is not null)
				{
				Nodes.Add (ArcOutput, new MediaNode ("HDMI ARC/eARC", ArcAudio));
				Connectors.Add ("earc-output", new MediaConnector ("HDMI ARC/eARC output", ArcOutput, ConnectorType.Arc, ArcAudio, ArcGroup));
				Available.Add (ArcOutput, new (sources, [], false));
				audioModes.Add (ArcOutput, ArcMode);
				}
			if (opticalOutput)
				{
				Nodes.Add (OpticalOutput, new MediaNode ("Optical audio", ArcAudio));
				Connectors.Add ("optical-output", new MediaConnector ("Optical audio output", OpticalOutput, ConnectorType.OpticalAudio, ArcAudio));
				Available.Add (OpticalOutput, new (sources, [], false));
				audioModes.Add (OpticalOutput, OpticalMode);
				}
			AudioModes = audioModes;
			}

		internal InputGraph WithAudioOutputs (string? arcInput, bool opticalOutput) =>
			arcInput == _arcInput && opticalOutput == _opticalOutput ? this : new InputGraph (_inputs, arcInput, opticalOutput);

		internal IDictionary<string, ActiveRoute> GetActiveRoutes (string? source, string? soundOutput)
			{
			var routes = new Dictionary<string, ActiveRoute> ();
			if (source == null) return routes;
			routes.Add (Output, new (source, source));
			foreach (var destination in AudioModes)
				if (destination.Value == soundOutput || soundOutput == "tv_speaker_external_arc" && destination.Key is Speakers or ArcOutput)
					routes.Add (destination.Key, new (source, null));
			return routes;
			}

		internal bool Matches (TvInput[] inputs) => inputs.Length == _inputs.Length &&
			inputs.Zip (_inputs, (a, b) => a.Id == b.Id && a.AppId == b.AppId && a.Label == b.Label).All (same => same);
		}
	}
