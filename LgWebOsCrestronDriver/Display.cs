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

public sealed partial class Display : LgDisplayEntity
	{
	private const string ROUTE_COMMAND = "mediaDevice:route";
	private const string ENABLE_ROOM_COMMAND_WORKAROUND_SETTING = "EnableRoomCommandWorkaround";
	private static readonly TimeSpan _pollInterval = TimeSpan.FromSeconds (3);
	private static readonly TimeSpan _wakePollInterval = TimeSpan.FromMilliseconds (750);
	private readonly HomeMediaAvailability.OrderedCallbacks _effects;

	private void FeedbackChanged (Action publish) => _effects.Post (() =>
	{
		if (!_disposed)
			{
			publish ();
			}
	});

	private readonly object _lifecycle = new ();
	private readonly SemaphoreSlim _io = new (1, 1);
	private readonly IComponentLogger _logger;
	private readonly string _dataFolder;
	private readonly string _topologyFile;
	private readonly WebOsWakeHistory _wakeHistory;
	private readonly HomeMediaAvailability.OrderedCallbacks _wakeWriter;

	[EntityProperty (Id = "wakeHistory")]
	public string WakeHistory => _wakeHistory.Text;
	private volatile string? _topologyTarget;
	private volatile Session? _session;
	private volatile PowerOnAudioSettings _audioSettings = new ();
	private DisplayState _state = new () { Graph = WebOsMediaGraph.Create ([]) };
	private volatile bool _disposed;
	private readonly RoomStartup _roomStartup;
	private volatile bool _roomCommandWorkaroundEnabled = true;

	[EntityProperty (Id = "roomQueueChecks")]
	public long RoomQueueChecks => 0L;

	[EntityProperty (Id = "roomQueueStatus")]
	public string RoomQueueStatus
		{
		get;
		private set;
		} = "Disabled";

	private string _roomRoutingPath = "";
	private string _processorSshHost = "";
	private string _processorSshUser = "";
	private string _processorSshPassword = "";
	private string _processorSshFingerprint = "";
	private int _muteGeneration;

	internal DataDrivenConfigurationController Configuration
		{
		get;
		}

	internal Display (DriverControllerCreationArgs args, DriverImplementationResources resources) : base (DriverController.RootControllerId)
		{
		_logger = resources.Logger.GetComponentLogger (LoggingConstants.ComponentTypeOther, "webOS");
		_effects = new (error => _logger.Warning ("Feedback callback failed (" + error.GetType ().Name + ")."));

		string filesystem = Crestron.SimplSharp.CrestronIO.Directory.GetApplicationRootDirectory ()?.TrimEnd ('/', '\\') ?? "";
		_dataFolder = filesystem + "/user/Data/ThirdParty/NeilColvin/LgWebOs";
		_roomStartup = new RoomStartup (Path.Combine (_dataFolder, "Startup"), args.DriverId);
		using var sha = SHA256.Create ();
		string identity = BitConverter.ToString (sha.ComputeHash (Encoding.UTF8.GetBytes (args.DriverId))).Replace ("-", "");
		_topologyFile = Path.Combine (_dataFolder, "Topology", identity + ".json");
		_wakeWriter = new (_ => _logger.Warning ("Wake history update failed."));
		_wakeHistory = new (Path.Combine (_dataFolder, "WakeHistory", identity + ".json"),
			() => _logger.Warning ("LG wake history storage unavailable."));
		LoadTopology ();
		var configuration = DataDrivenConfigurationControllerArgs.FromResources (args, resources, ControllerId);
		Configuration = new DelegateDataDrivenConfigurationController (configuration, ApplyConfiguration, null, null);
		InstallRouteCommand (TryRequestRoute, () => _logger.Warning ("webOS received an unsupported HDMI source or audio destination selection."));
		}

	private DisplayState Current => Volatile.Read (ref _state);

	[EntityProperty (Id = "deviceInformation:manufacturer")]
	public string Manufacturer => "LG";

	[EntityProperty (Id = "deviceInformation:model")]
	public string Model => "LG webOS TV";

	[EntityProperty (Id = "deviceInformation:uxCategory")]
	public string Category => "Flat Panel Display";

	[EntityProperty (Id = "onlineIndicator:isOnline")]
	public bool Online => Current.Online;

	[EntityProperty (Id = "readyIndicator:isReady")]
	public bool Ready => Current.Ready;

	[EntityProperty (Id = "devicePower:state")]
	public DevicePowerState? Power => Current.Power;

	[EntityProperty (Id = "devicePower:readyTimeAfterPowerOn")]
	public long ReadyTimeOn => 35000;

	[EntityProperty (Id = "devicePower:readyTimeAfterPowerOff")]
	public long ReadyTimeOff => WebOsPower.COOLDOWN_MS;

	[EntityProperty (Id = "mediaContentContext:speaker")]
	public ContentSuitability Speaker => ContentSuitability.Secondary;

	[EntityProperty (Id = "mediaContentContext:videoDisplay")]
	public ContentSuitability VideoDisplay => ContentSuitability.Primary;

	[EntityProperty (Id = "mediaDevice:nodes")]
	public IDictionary<string, MediaNode> Nodes => Current.Graph.Nodes;

	[EntityProperty (Id = "mediaDevice:connectors")]
	public IDictionary<string, MediaConnector> Connectors => Current.Graph.Connectors;

	[EntityProperty (Id = "arcConnectionStatus")]
	public string ArcConnectionStatus => _session?.ArcInput is { } configured
		? Current.Graph.Connectors.ContainsKey ("earc-output") ? $"Enabled on {configured}" : $"Waiting for {configured}"
		: "Disabled";

	[EntityProperty (Id = "mediaDevice:availableRoutes")]
	public IDictionary<string, AvailableRoute> AvailableRoutes => Current.Graph.Available;

	[EntityProperty (Id = "mediaDevice:activeRoutes")]
	public IDictionary<string, ActiveRoute> ActiveRoutes => Current.ActiveRoutes;

	[EntityProperty (Id = "roomRoutingFallbackEnabled")]
	public bool RoomRoutingFallbackEnabled => _session?.RecoveryActive == true;

	[EntityProperty (Id = "roomRoutingFallbackStatus")]
	public string RoomRoutingFallbackStatus => _session?._roomRoutingStatus ?? "Disabled";

	[EntityProperty (Id = "audioLevel:relative", RangeMinimum = 0, RangeMaximum = 1, RelativeRangeProperty = "audioLevel:relativeRange")]
	public double? Volume => Current.RelativeAudioLevel;

	[EntityProperty (Id = "audioLevel:relativeRange")]
	public DriverEntityValueRelativeRange VolumeRange => Current.AudioRange;

	[EntityProperty (Id = "audioLevel:isMuted")]
	public bool? Muted => Current.Muted;

	[EntityCommand (Id = "devicePower:on")]
	public void PowerOn () => Dispatch (session => WakeAsync (session, WakeOrigin.PowerOn));

	[EntityCommand (Id = "wakeForRoom", FriendlyName = "Wake for Room", NameLocalizationKey = "wakeForRoom")]
	[EntityCommandMetadata (Programmable = true)]
	public void WakeForRoom () => RoomPowerRequest (true);

	[EntityCommand (Id = "standbyForRoom", FriendlyName = "Standby for Room")]
	[EntityCommandMetadata (Programmable = true)]
	public void StandbyForRoom () => RoomPowerRequest (false);

	[EntityCommand (Id = "devicePower:off")]
	public void PowerOff () => Dispatch (PowerOffAsync);

	[EntityCommand (Id = "devicePower:toggle")]
	public void TogglePower () =>
		Dispatch (async session =>
			{
				if (Current.Power is DevicePowerState.On or DevicePowerState.PoweringOn)
					{
					await PowerOffAsync (session).ConfigureAwait (false);
					}
				else if (Current.Power == DevicePowerState.Off)
					{
					await WakeAsync (session, WakeOrigin.Toggle).ConfigureAwait (false);
					}
			});

	[EntityCommand (Id = ROUTE_COMMAND)]
	public void Route ([EntityParameter] IDictionary<string, ActiveRoute> routes) => TryRequestRoute (routes);

	private bool TryRequestRoute (IDictionary<string, ActiveRoute> routes)
		{
		if (routes == null || SelectRoute (Current.Graph, routes) is not { } selection)
			{
			return false;
			}

		RequestRoute (selection);
		return true;
		}

	private void RequestRoute (RouteSelection selection) => Dispatch (session => ApplyRouteAsync (session, selection, WakeOrigin.MediaRoute));

	private async Task ApplyRouteAsync (Session session, RouteSelection selection, WakeOrigin origin)
		{
		if (session.Token.IsCancellationRequested || !Current.Graph.Inputs.ContainsKey (selection.Source))
			{
			return;
			}

		session.Input.Request (selection.Source);
		if (selection.SoundOutput != null)
			{
			session.PendingSoundOutput = selection.SoundOutput;
			}

		DisplayRouteAction next = session.Power.State == WebOsPower.Phase.CancelWake
			? DisplayRouteAction.Wake : DisplayPowerPolicy.RouteAction (Current);
		switch (next)
			{
			case DisplayRouteAction.Select:
				await RefreshAsync (session).ConfigureAwait (false);
				break;
			case DisplayRouteAction.Wake:
				await WakeAsync (session, origin, selection.Source).ConfigureAwait (false);
				break;
			case DisplayRouteAction.WaitForPower:
				break;
			}
		}

	private void LoadTopology ()
		{
		try
			{
			if (!File.Exists (_topologyFile))
				{
				return;
				}

			HdmiInventory saved = DriverJson.Read<HdmiInventory> (File.ReadAllBytes (_topologyFile));
			DisplayInput[] inputs = DisplayInput.Filter (saved.Inputs ?? []);
			if (saved.Target is { Length: > 0 } target && inputs.Length != 0)
				{
				_topologyTarget = target;
				_state = new DisplayState { Graph = WebOsMediaGraph.Create (inputs) };
				}
			}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or SerializationException)
			{
			_logger.Warning ("Could not read the saved webOS HDMI inventory.");
			}
		}

	private void RememberTopology (Session session, DisplayInput[] inputs)
		{
		// The I/O queue already serializes topology writes across sessions.
		if (!ReferenceEquals (_session, session) || _disposed)
			{
			return;
			}

		try
			{
			DriverJson.WriteAtomically (_topologyFile, new HdmiInventory { Target = session.Target, Inputs = inputs });
			if (ReferenceEquals (_session, session))
				{
				_topologyTarget = session.Target;
				}
			}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or SerializationException)
			{
			_logger.Warning ("Could not save the reported webOS HDMI inventory.");
			}
		}

	private void Disconnect (Session session, TimeSpan? idleRetryDelay = null, bool rejected = false)
		{
		session.Protocol?.Dispose ();
		session.Protocol = null;
		var previousPower = session.Power.State;
		session.Power.Disconnected (rejected);
		if (previousPower != session.Power.State && session.Power.State == WebOsPower.Phase.Off)
			{
			RecordWake (session, "Off inferred from standby disconnect");
			}
		else if (previousPower == WebOsPower.Phase.On && session.Power.State == WebOsPower.Phase.Unavailable)
			{
			RecordWake (session, "Disconnected while On. Power unknown");
			}
		if (!session.Power.StartingWake)
			{
			ClearPending (session);
			}

		TimeSpan delay = session.Power.StartingWake ? _wakePollInterval : idleRetryDelay ?? _pollInterval;
		session.ReconnectAfter = session.Clock.ElapsedMilliseconds + (long)delay.TotalMilliseconds;
		PublishPower (session);
		}

	private static bool CanRouteWithoutPowerFeedback (Session session, DisplayMediaGraph graph) =>
		session.Startup.CanAcceptWake (graph.Inputs.Count, session.Power.State == WebOsPower.Phase.Rejected);

	private ConfigurationItemErrors? ApplyConfiguration (DataDrivenConfigurationController.ApplyConfigurationAction action,
		string step, IDictionary<string, DriverEntityValue?> values)
		{
		Session? retired = null;
		try
			{
			return ApplySettings (action, step, values, ref retired);
			}
		finally
			{
			// Cancellation callbacks can re-enter this driver. Release the lifecycle guard first.
			retired?.Lifetime.Cancel ();
			}
		}

	private ConfigurationItemErrors? ApplySettings (DataDrivenConfigurationController.ApplyConfigurationAction action,
		string step, IDictionary<string, DriverEntityValue?> values, ref Session? retired)
		{
		lock (_lifecycle)
			{
			if (_disposed)
				{
				return null;
				}

			if (action == DataDrivenConfigurationController.ApplyConfigurationAction.ClearValues)
				{
				_audioSettings = new ();
				string oldRoutingStatus = RoomRoutingFallbackStatus;
				_roomCommandWorkaroundEnabled = true;
				_roomRoutingPath = _processorSshHost = _processorSshUser = _processorSshPassword = _processorSshFingerprint = "";
				DetachSession (Current.Graph, out retired);
				SetQueueStatus ("Disabled");
				NotifyRoomRoutingStatus (oldRoutingStatus);
				return null;
				}

			string host = ReadString (values, "_Host_") ?? _session?.Host ?? "";
			long port = values.TryGetValue ("_Port_", out DriverEntityValue? portValue) && portValue.HasValue && portValue.Value.TryGetValue (out long p) ? p : _session?.Port ?? 3001;
			string macText = ReadString (values, "mac") ?? _session?.MacText ?? "";
			string broadcast = ReadString (values, "wakeAddress") ?? _session?.WakeAddress.ToString () ?? "";
			string? soundbarHost = values.ContainsKey ("soundbarHost") ? ReadString (values, "soundbarHost") : _session?.SoundbarHost;
			if (soundbarHost?.Length == 0)
				{
				soundbarHost = null;
				}

			string? arcPort = ReadString (values, "arcPort");
			string? arcInput = values.ContainsKey ("arcPort") ? null : _session?.ArcInput;
			bool opticalOutput = values.TryGetValue ("opticalOutput", out DriverEntityValue? optical)
				? optical.HasValue && optical.Value.TryGetValue (out bool enabled) && enabled
				: _session?.OpticalOutput == true;
			var errors = new Dictionary<string, string> ();
			bool roomCommandWorkaround = _roomCommandWorkaroundEnabled;
			if (values.TryGetValue (ENABLE_ROOM_COMMAND_WORKAROUND_SETTING, out DriverEntityValue? fallbackValue))
				{
				roomCommandWorkaround = true;
				if (fallbackValue.HasValue && !fallbackValue.Value.TryGetValue (out roomCommandWorkaround))
					{
					errors[ENABLE_ROOM_COMMAND_WORKAROUND_SETTING] = "Select whether to enable the room command workaround.";
					}
				}

			string roomPath = ReadString (values, "RoomRoutingPath") ?? _roomRoutingPath;
			string sshHost = ReadString (values, "ProcessorSshHost") ?? _processorSshHost;
			string sshUser = ReadString (values, "ProcessorSshUserName") ?? _processorSshUser;
			string sshPassword = values.TryGetValue ("ProcessorSshPassword", out DriverEntityValue? credential) && credential.HasValue &&
				credential.Value.TryGetValue (out string password) ? password : _processorSshPassword;
			string fingerprint = ReadString (values, "ProcessorSshFingerprint") ?? _processorSshFingerprint;
			ProcessorRoomRouteSettings? routing = roomCommandWorkaround && roomPath.Length != 0
				? ProcessorRoomRouteSettings.Parse (roomPath, sshHost, sshUser, sshPassword, fingerprint, errors) : null;
			if (Uri.CheckHostName (host) == UriHostNameType.Unknown)
				{
				errors["_Host_"] = "Enter the TV's IP address or hostname.";
				}

			if (soundbarHost != null && Uri.CheckHostName (soundbarHost) == UriHostNameType.Unknown)
				{
				errors["soundbarHost"] = "Enter the LG soundbar's IP address or hostname.";
				}

			if (port is not (3000 or 3001))
				{
				errors["_Port_"] = "Choose port 3001 or 3000.";
				}

			if (!TvProtocol.TryMac (macText, out byte[] mac))
				{
				errors["mac"] = "Enter a valid TV MAC address.";
				}

			if (!string.IsNullOrEmpty (arcPort))
				{
				if (int.TryParse (arcPort, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0)
					{
					arcInput = "hdmi_" + number.ToString (CultureInfo.InvariantCulture);
					}
				else
					{
					errors["arcPort"] = "Enter the HDMI port number printed beside ARC or eARC.";
					}
				}

			IPAddress wakeAddress = IPAddress.Broadcast;
			if (broadcast.Length != 0)
				{
				if (IPAddress.TryParse (broadcast, out IPAddress candidate) && candidate.AddressFamily == AddressFamily.InterNetwork)
					{
					wakeAddress = candidate;
					}
				else
					{
					errors["wakeAddress"] = "Enter an IPv4 broadcast address or leave blank.";
					}
				}

			PowerOnAudioSettings audioSettings = _audioSettings.Read (values, errors);
			if (errors.Count != 0)
				{
				return new ConfigurationItemErrors (errors, null);
				}

			_audioSettings = audioSettings;
			if (!audioSettings.Mute)
				{
				_session?.StartupAudio.CancelProtection ();
				}

			_roomCommandWorkaroundEnabled = roomCommandWorkaround;
			_roomRoutingPath = roomPath;
			_processorSshHost = sshHost;
			_processorSshUser = sshUser;
			_processorSshPassword = sshPassword;
			_processorSshFingerprint = fingerprint;
			if (_session is { } existing && existing.Host == host && existing.Port == port &&
				existing.Mac.SequenceEqual (mac) && existing.WakeAddress.Equals (wakeAddress) && existing.ArcInput == arcInput &&
				existing.OpticalOutput == opticalOutput && string.Equals (existing.SoundbarHost, soundbarHost, StringComparison.OrdinalIgnoreCase) &&
				existing.RoomRouting == routing && existing.Power.State != WebOsPower.Phase.Rejected)
				{
				return null;
				}

			bool oldFallback = RoomRoutingFallbackEnabled;
			string previousRoutingStatus = RoomRoutingFallbackStatus;
			var connection = new TvConnection (host, (int)port, Path.Combine (_dataFolder, "Pairings"), mac);
			var session = new Session (host, (int)port, macText, mac, wakeAddress, arcInput, opticalOutput, soundbarHost, routing, connection,
				new CancellationTokenSource (), error => _logger.Error ($"LG display command failed ({error.GetType ().Name})."));
			DisplayMediaGraph graph = session.Target == _topologyTarget
				? WebOsMediaGraph.WithAudioOutputs (Current.Graph, arcInput, opticalOutput)
				: WebOsMediaGraph.Create ([], arcInput, opticalOutput);
			DetachSession (graph, out retired);
			_session = session;
			RecordWake (session, "Session started");
			if (CanRouteWithoutPowerFeedback (session, Current.Graph))
				{
				Update (session, state => state with { Online = true, Ready = true });
				}

			if (oldFallback != RoomRoutingFallbackEnabled)
				{
				bool fallbackEnabled = RoomRoutingFallbackEnabled;
				FeedbackChanged (() => NotifyPropertyChanged ("roomRoutingFallbackEnabled", new DriverEntityValue (oldFallback), new DriverEntityValue (fallbackEnabled)));
				}

			NotifyRoomRoutingStatus (previousRoutingStatus);
			_ = Task.Run (() => PollAsync (session));
			if (session.Soundbar is { } bar)
				{
				_ = Task.Run (() => PollSoundbarAsync (session, bar));
				}

			SetQueueStatus (routing == null ? "Disabled" : "Checking processor startup");
			if (routing != null)
				{
				_ = Task.Run (() => WatchConfiguredRoomAsync (session, routing));
				}

			return null;
			}
		}

	private void RoomPowerRequest (bool on)
		{
		lock (_lifecycle)
			{
			if (_disposed || !_roomCommandWorkaroundEnabled || _session is not { RecoveryActive: true })
				{
				return;
				}

			Dispatch (on ? session => WakeAsync (session, WakeOrigin.WakeForRoom) : PowerOffAsync);
			}
		}

	private void SetQueueStatus (string status)
		{
		if (RoomQueueStatus == status)
			{
			return;
			}

		string old = RoomQueueStatus;
		RoomQueueStatus = status;
		FeedbackChanged (() => NotifyPropertyChanged ("roomQueueStatus", new DriverEntityValue (old), new DriverEntityValue (status)));
		}

	private async Task WatchConfiguredRoomAsync (Session session, ProcessorRoomRouteSettings settings)
		{
		try
			{
			var decision = await _roomStartup.GetAsync (settings).ConfigureAwait (false);
			if (ApplyActivation (session, decision))
				{
				await WatchRoomRouteAsync (session, settings).ConfigureAwait (false);
				}
			}
		catch (Exception) when (session.Token.IsCancellationRequested)
			{
			}
		catch (Exception error)
			{
			_logger.Warning ($"LG room observation stopped ({error.GetType ().Name}).");
			}
		}

	private bool ApplyActivation (Session session, RoomActivation decision)
		{
		lock (_lifecycle)
			{
			if (_disposed || !ReferenceEquals (_session, session) || session.Token.IsCancellationRequested)
				{
				return false;
				}

			string previous = RoomRoutingFallbackStatus;
			session.RecoveryActive = decision.Active;
			session._roomRoutingStatus = decision.Status;
			SetQueueStatus (decision.Status);
			if (decision.Active)
				{
				FeedbackChanged (() => NotifyPropertyChanged ("roomRoutingFallbackEnabled", new DriverEntityValue (false), new DriverEntityValue (true)));
				}

			NotifyRoomRoutingStatus (previous);
			return decision.Active;
			}
		}

	private Task WatchRoomRouteAsync (Session session, ProcessorRoomRouteSettings settings) =>
		RoomRouteWatcher.WatchAsync (settings,
			() => DisplayPowerPolicy.Awake (Current),
			() => Current.Graph.Inputs.Keys,
			async (request, stillSelected) =>
				{
					RoomRouteOutcome outcome = RoomRouteOutcome.Pending;
					_ = await session.Commands.Enqueue (async () =>
						{
							if (!await stillSelected ().ConfigureAwait (false))
								{
								return;
								}

							await RunIoAsync (session, async active =>
							{
								if (request.InitialRoute && Current.Power != DevicePowerState.On)
									{
									if (Current.Power == DevicePowerState.Off || active.Power.BlockingAudio)
										{
										outcome = RoomRouteOutcome.Ignored;
										}

									return;
									}

								if (active.Power.BlockingAudio || Current.Power == DevicePowerState.PoweringOff)
									{
									return;
									}

								if (Current.Power != DevicePowerState.On || !string.Equals (Current.Source, request.Input, StringComparison.OrdinalIgnoreCase))
									{
									await ApplyRouteAsync (active, new (request.Input, null), WakeOrigin.RoomRouteWatcher).ConfigureAwait (false);
									}
								else
									{
									active.Input.AlreadySelected (request.Input, active.Clock.ElapsedMilliseconds);
									}

								if ((Current.Power is DevicePowerState.On or DevicePowerState.PoweringOn) &&
								(string.Equals (Current.Source, request.Input, StringComparison.OrdinalIgnoreCase) ||
								 string.Equals (active.Input.Target, request.Input, StringComparison.OrdinalIgnoreCase)))
									{
									outcome = RoomRouteOutcome.Dispatched;
									}
							}).ConfigureAwait (false);
						}).ConfigureAwait (false);
					return outcome;
				}, status => PublishRoomRoutingStatus (session, status), null, session.Token);

	private void PublishRoomRoutingStatus (Session session, string status)
		{
		lock (_lifecycle)
			{
			if (!ReferenceEquals (_session, session) || _disposed || session._roomRoutingStatus == status)
				{
				return;
				}

			string previous = RoomRoutingFallbackStatus;
			session._roomRoutingStatus = status;
			NotifyRoomRoutingStatus (previous);
			}
		}

	private void NotifyRoomRoutingStatus (string previous)
		{
		string current = RoomRoutingFallbackStatus;
		if (current != previous)
			{
			FeedbackChanged (() => NotifyPropertyChanged ("roomRoutingFallbackStatus", new DriverEntityValue (previous), new DriverEntityValue (current)));
			}
		}

	private static string? ReadString (IDictionary<string, DriverEntityValue?> values, string id) =>
		values.TryGetValue (id, out DriverEntityValue? item) && item.HasValue && item.Value.TryGetValue (out string text) ? text?.Trim () : null;

	private void DetachSession (DisplayMediaGraph graph, out Session? previous)
		{
		previous = _session;
		_session = null;
		if (previous != null)
			{
			_ = Interlocked.Increment (ref previous._volumeRamp);
			}

		Publish (new DisplayState { Graph = graph });
		}

	private void Update (Session session, Func<DisplayState, DisplayState> update)
		{
		lock (_lifecycle)
			{
			if (ReferenceEquals (_session, session) && !_disposed)
				{
				Publish (update (Current));
				}
			}
		}

	private void Publish (DisplayState state)
		{
		DisplayState before = Current;
		// Arm before notifying Home. A route notification can trigger Unmute immediately.
		if (_session is { } session)
			{
			if (state.Power == DevicePowerState.PoweringOn && before.Power != state.Power)
				{
				session.StartupMute.Waking ();
				}
			else if (state.Power == DevicePowerState.On)
				{
				session.StartupMute.OnFeedback (session.Clock.ElapsedMilliseconds, state.Source != null && state.Source != before.Source);
				}
			else if (state.Power != DevicePowerState.PoweringOn)
				{
				session.StartupMute.Reset ();
				}
			}

		Volatile.Write (ref _state, state);
		FeedbackChanged (() => NotifyDisplayChanges (before, state));
		}

	public override void Dispose ()
		{
		Session? previous;
		lock (_lifecycle)
			{
			if (_disposed)
				{
				return;
				}

			_disposed = true;
			previous = _session;
			_session = null;
			}

		if (previous != null)
			{
			_ = Interlocked.Increment (ref previous._volumeRamp);
			previous.Lifetime.Cancel ();
			}

		base.Dispose ();
		}

	private sealed class Session (string host, int port, string macText, byte[] mac, IPAddress wakeAddress, string? arcInput, bool opticalOutput,
		string? soundbarHost, ProcessorRoomRouteSettings? roomRouting, TvConnection connection, CancellationTokenSource lifetime, Action<Exception> reportCommandError)
		{
		internal int _volumeRamp;

		internal string Host
			{
			get;
			} = host;

		internal int Port
			{
			get;
			} = port;

		internal string Target => $"{Host.ToLowerInvariant ()}:{Port}";

		internal string MacText
			{
			get;
			} = macText;

		internal byte[] Mac
			{
			get;
			} = mac;

		internal IPAddress WakeAddress
			{
			get;
			} = wakeAddress;

		internal string? ArcInput
			{
			get;
			} = arcInput;

		internal bool OpticalOutput
			{
			get;
			} = opticalOutput;

		internal string? SoundbarHost
			{
			get;
			} = soundbarHost;

		internal ProcessorRoomRouteSettings? RoomRouting
			{
			get;
			} = roomRouting;

		internal volatile bool RecoveryActive;

		internal volatile string? _roomRoutingStatus = roomRouting is null ? null : "Checking processor startup";

		internal SoundbarClient? Soundbar
			{
			get;
			} = soundbarHost == null ? null : new SoundbarClient (soundbarHost);

		internal SoundbarVolumeCommands SoundbarVolume
			{
			get;
			} = new ();

		internal SemaphoreSlim SoundbarIo
			{
			get;
			} = new (1, 1);

		internal string? LastSoundbarFailure
			{
			get;
			set;
			}

		internal CancellationTokenSource Lifetime
			{
			get;
			} = lifetime;

		internal CancellationToken Token => Lifetime.Token;

		internal DisplayCommandQueue Commands
			{
			get;
			} = new (lifetime.Token, reportCommandError);

		internal TvConnection Connection
			{
			get;
			} = connection;

		internal TvProtocol? Protocol
			{
			get;
			set;
			}

		internal WebOsInputSelection Input
			{
			get;
			} = new ();

		internal System.Diagnostics.Stopwatch Clock
			{
			get;
			} = System.Diagnostics.Stopwatch.StartNew ();

		internal string? PendingSoundOutput
			{
			get;
			set;
			}

		internal bool PowerRejectionLogged
			{
			get;
			set;
			}

		internal bool UnknownStandbyLogged
			{
			get;
			set;
			}

		internal WebOsPower Power
			{
			get;
			} = new ();

		internal WebOsPower.Phase LastPhase
			{
			get;
			set;
			} = WebOsPower.Phase.Starting;

		internal Queue<Func<Task>> DeferredAudio
			{
			get;
			} = new ();

		internal long ReconnectAfter
			{
			get;
			set;
			}

		internal long RefreshInputsAfter
			{
			get;
			set;
			}

		internal WebOsStartup Startup
			{
			get;
			} = new ();

		internal WebOsStartupMute StartupMute
			{
			get;
			} = new ();

		internal PowerOnAudio StartupAudio
			{
			get;
			} = new ();

		internal string Phase
			{
			get;
			set;
			} = "starting connection";

		internal string? LastFailure
			{
			get;
			set;
			}
		}
	}
