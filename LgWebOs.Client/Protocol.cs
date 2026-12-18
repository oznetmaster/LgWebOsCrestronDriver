// Copyright © 2026 Neil Colvin.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;

namespace LgWebOs.Client;

public sealed class TvProtocol : IDisposable
	{
	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds (5);
	private readonly TvSocket _socket;
	private int _requestNumber;
	private bool _alternateAudio;
	private bool _powerQueryUnsupported;
	private string? _soundOutputEndpoint = "com.webos.service.apiadapter/audio/getSoundOutput";

	private TvProtocol (TvSocket socket) => _socket = socket;

	public static async Task<TvProtocol> ConnectAsync (string host, int port, string folder, CancellationToken token, Action<string>? phase = null,
		string appName = "LG webOS Client")
		{
		var connection = new TvConnection (host, port, folder);
		return await connection.ConnectAsync (token, phase, appName).ConfigureAwait (false);
		}

	internal static async Task<(TvProtocol Protocol, Pairing Pairing)> OpenAsync (string host, int port, Pairing? saved,
		CancellationToken token, Action<string>? phase, string appName, bool recovering)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (RequestTimeout);
		phase?.Invoke ("WebSocket upgrade");
		var socket = await TvSocket.ConnectAsync (host, port, saved?.Pin, deadline.Token).ConfigureAwait (false);
		var protocol = new TvProtocol (socket);
		try
			{
			phase?.Invoke ("SSAP registration");
			var registered = await protocol.RegisterAsync (saved?.Key, appName, token, recovering).ConfigureAwait (false);
			return (protocol, new Pairing { Key = registered, Pin = socket.Fingerprint });
			}
		catch
			{
			protocol.Dispose ();
			throw;
			}
		}

	private async Task<string> RegisterAsync (string? key, string appName, CancellationToken token, bool recovering)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (key == null ? TimeSpan.FromSeconds (90) : RequestTimeout);
		const string id = "register";
		var request = new Envelope<Registration>
			{
			Type = "register", Id = id, Payload = new Registration { Key = key, Manifest = new RegistrationManifest (appName) }
			};
		await _socket.SendTextAsync (TvJson.Write (request), deadline.Token).ConfigureAwait (false);
		while (true)
			{
			var response = await ReadAsync (deadline.Token).ConfigureAwait (false);
			if (response.Id != id) continue;
			if (response.Type == "error")
				throw new TvCommandException ("register", response.Error);
			if (response.Type == "registered")
				return response.Payload?.ClientKey is { Length: > 0 } approved ? approved :
					throw new IOException ("The TV did not return a webOS pairing key.");
			if (recovering && response.Type == "response" && response.Payload?.PairingType == "PROMPT")
				throw new IOException ("The TV did not accept the saved webOS pairing at its discovered address.");
			}
		}

	public async Task<TvInput[]> GetHdmiInputsAsync (CancellationToken token)
		=> HdmiInputs ((await RequestAsync ("tv/getExternalInputList", token).ConfigureAwait (false)).Devices ?? Array.Empty<TvInput> ());

	public static TvInput[] HdmiInputs (IEnumerable<TvInput> inputs)
		=> inputs.Where (input => input != null && input.IsHdmi && !string.IsNullOrWhiteSpace (input.AppId))
			.GroupBy (input => input.Id!, StringComparer.OrdinalIgnoreCase)
			.Select (group => group.First ())
			.OrderBy (input => input.Id, StringComparer.OrdinalIgnoreCase)
			.ToArray ();

	public async Task<TvFeedback> ReadFeedbackAsync (CancellationToken token, Action<string>? phase = null)
		{
		phase?.Invoke ("active input read");
		string? app = await ReadForegroundAsync (token).ConfigureAwait (false);
		string? power = null;
		phase?.Invoke ("power state read");
		if (!_powerQueryUnsupported)
			try { power = (await RequestAsync ("com.webos.service.tvpower/power/getPowerState", token).ConfigureAwait (false)).State; }
			catch (TvCommandException) { _powerQueryUnsupported = true; }
		phase?.Invoke ("audio state read");
		(int? volume, bool? mute) = await ReadAudioAsync (token).ConfigureAwait (false);
		return new TvFeedback (app, ParsePower (power, _powerQueryUnsupported && !string.IsNullOrEmpty (app)), volume, mute);
		}

	/// <summary>Reads the active app ID, including the HDMI input app when one is selected.</summary>
	public async Task<string?> ReadForegroundAsync (CancellationToken token)
		{
		try { return (await RequestAsync ("com.webos.applicationManager/getForegroundAppInfo", token).ConfigureAwait (false)).AppId; }
		catch (TvCommandException) { return null; }
		}

	public async Task<(int? Volume, bool? Muted)> ReadAudioAsync (CancellationToken token)
		{
		if (!_alternateAudio)
			try
				{
				TvPayload audio = await RequestAsync ("audio/getStatus", token).ConfigureAwait (false);
				var values = ReadAudioValues (audio);
				if (values.Item1.HasValue && values.Item2.HasValue) return values;
				}
			catch (TvCommandException) { _alternateAudio = true; }
		try { return ReadAudioValues (await RequestAsync ("audio/getVolume", token).ConfigureAwait (false)); }
		catch (TvCommandException) { return (null, null); }
		}

	internal static (int?, bool?) ReadAudioValues (TvPayload payload)
		{
		int? volume = payload.VolumeStatus?.Volume ?? payload.Volume;
		return (volume is >= 0 and <= 100 ? volume : null,
			payload.VolumeStatus?.Muted ?? payload.VolumeStatus?.MuteStatus ?? payload.Muted ?? payload.Mute ?? payload.MuteStatus);
		}

	internal static TvPower? ParsePower (string? response, bool foregroundAvailable)
		=> response?.Trim ().ToUpperInvariant () switch
			{
			"ACTIVE" or "SCREEN OFF" or "SCREEN SAVER" or "SCREENSAVER" => TvPower.On,
			"POWER OFF" or "SUSPEND" or "STANDBY" => TvPower.Off,
			"ACTIVE STANDBY" => null,
			null when foregroundAvailable => TvPower.On,
			_ => null
			};

	public Task SetInputAsync (string input, CancellationToken token)
		=> RequestAsync ("tv/switchInput", token, new () { InputId = input });

	public Task SetVolumeAsync (int volume, CancellationToken token)
		=> RequestAsync ("audio/setVolume", token, new () { Volume = volume });

	public Task ChangeVolumeAsync (bool up, CancellationToken token)
		=> RequestAsync (up ? "audio/volumeUp" : "audio/volumeDown", token);

	public Task SetMuteAsync (bool mute, CancellationToken token)
		=> RequestAsync ("audio/setMute", token, new () { Mute = mute });

	public async Task<string?> GetSoundOutputAsync (CancellationToken token)
		{
		while (_soundOutputEndpoint is string endpoint)
			{
			try { return (await RequestAsync (endpoint, token).ConfigureAwait (false)).SoundOutput; }
			catch (TvCommandException)
				{
				_soundOutputEndpoint = endpoint == "audio/getSoundOutput" ? null : "audio/getSoundOutput";
				}
			}
		return null;
		}

	public async Task SetSoundOutputAsync (string output, CancellationToken token)
		{
		if (string.IsNullOrWhiteSpace (output)) throw new ArgumentException ("Enter a webOS sound output.", nameof (output));
		var arguments = new RequestArguments { Output = output };
		try { await RequestAsync ("com.webos.service.apiadapter/audio/changeSoundOutput", token, arguments).ConfigureAwait (false); }
		catch (TvCommandException) { await RequestAsync ("audio/changeSoundOutput", token, arguments).ConfigureAwait (false); }
		}

	public async Task<bool> TurnOffAsync (CancellationToken token)
		=> (await RequestAsync ("system/turnOff", token).ConfigureAwait (false)).ReturnValue == true;

	private async Task<TvPayload> RequestAsync (string endpoint, CancellationToken token, RequestArguments? arguments = null)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (RequestTimeout);
		string id = (++_requestNumber).ToString (CultureInfo.InvariantCulture);
		var request = new Envelope<RequestArguments>
			{
			Type = "request", Id = id, Uri = "ssap://" + endpoint, Payload = arguments ?? new ()
			};
		await _socket.SendTextAsync (TvJson.Write (request), deadline.Token).ConfigureAwait (false);
		while (true)
			{
			Envelope<TvPayload> response = await ReadAsync (deadline.Token).ConfigureAwait (false);
			if (response.Id != id) continue;
			var payload = response.Payload;
			if (response.Type == "error" || payload?.ReturnValue == false)
				throw new TvCommandException (endpoint, response.Error);
			if (response.Type != "response" || payload == null)
				throw new IOException ("Invalid SSAP reply.");
			return payload;
			}
		}

	private async Task<Envelope<TvPayload>> ReadAsync (CancellationToken token)
		=> TvJson.Read<Envelope<TvPayload>> (await _socket.ReadTextAsync (token).ConfigureAwait (false));

	public static bool TryMac (string text, out byte[] mac)
		{
		mac = new byte[6];
		string digits = text.Trim ().Replace (":", "").Replace ("-", "");
		if (digits.Length != 12) return false;
		for (int i = 0; i < mac.Length; i++)
			if (!byte.TryParse (digits.Substring (i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mac[i]))
				return false;
		return (mac[0] & 1) == 0 && mac.Any (b => b != 0);
		}

	internal static byte[] CreateWakePacket (byte[] mac)
		{
		if (mac.Length != 6) throw new ArgumentException ("Expected six MAC address octets.", nameof (mac));
		byte[] packet = new byte[102];
		for (int i = 0; i < 6; i++) packet[i] = 255;
		for (int i = 6; i < packet.Length; i += 6) Buffer.BlockCopy (mac, 0, packet, i, 6);
		return packet;
		}

	public static async Task WakeAsync (byte[] mac, IPAddress destination, CancellationToken token)
		{
		using var udp = new UdpClient (AddressFamily.InterNetwork) { EnableBroadcast = true };
		byte[] data = CreateWakePacket (mac);
		var endpoint = new IPEndPoint (destination, 9);
		for (int attempt = 0; attempt < 3; attempt++)
			{
			if (attempt != 0) await Task.Delay (250, token).ConfigureAwait (false);
			token.ThrowIfCancellationRequested ();
			await udp.SendAsync (data, data.Length, endpoint).ConfigureAwait (false);
			}
		}

	public void Dispose () => _socket.Dispose ();
	}

public sealed class TvCommandException : IOException
	{
	internal TvCommandException (string endpoint, string? error) : base ($"The TV rejected the SSAP {endpoint} command.")
		=> PairingRejected = endpoint == "register" && error != null;
	public bool PairingRejected { get; }
	}

public enum TvPower { Off, On }

public sealed class TvFeedback
	{
	internal TvFeedback (string? foreground, TvPower? power, int? volume, bool? mute)
		{
		Foreground = foreground;
		Power = power;
		Volume = volume;
		Muted = mute;
		}
	public string? Foreground { get; }
	public TvPower? Power { get; }
	public int? Volume { get; }
	public bool? Muted { get; }
	}

public static class TvJson
	{
	private static DataContractJsonSerializer Serializer<T> ()
		=> new (typeof (T), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true, MaxItemsInObjectGraph = 8192 });

	public static T Read<T> (byte[] bytes)
		{
		using var stream = new MemoryStream (bytes, false);
		return (T)(Serializer<T> ().ReadObject (stream) ?? throw new SerializationException ("Empty SSAP record."));
		}
	internal static byte[] Write<T> (T value)
		{
		using var stream = new MemoryStream ();
		Serializer<T> ().WriteObject (stream, value);
		return stream.ToArray ();
		}

	public static void WriteAtomically<T> (string path, T value)
		{
		Directory.CreateDirectory (Path.GetDirectoryName (path)!);
		string temporary = path + "." + Guid.NewGuid ().ToString ("N") + ".tmp";
		byte[] contents = Write (value);
		try
			{
			using (var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
				file.Write (contents, 0, contents.Length);
				file.Flush (true);
				}
			if (File.Exists (path)) File.Replace (temporary, path, null);
			else File.Move (temporary, path);
			}
		finally
			{
			Array.Clear (contents, 0, contents.Length);
			if (File.Exists (temporary)) File.Delete (temporary);
			}
		}
	}

[DataContract]
internal sealed class Envelope<T>
	{
	[DataMember (Name = "type", EmitDefaultValue = false)] internal string? Type { get; set; }
	[DataMember (Name = "id", EmitDefaultValue = false)] internal string? Id { get; set; }
	[DataMember (Name = "uri", EmitDefaultValue = false)] internal string? Uri { get; set; }
	[DataMember (Name = "error", EmitDefaultValue = false)] internal string? Error { get; set; }
	[DataMember (Name = "payload", EmitDefaultValue = false)] internal T? Payload { get; set; }
	}

[DataContract]
internal sealed class Pairing
	{
	[DataMember (Name = "key")] internal string? Key { get; set; }
	[DataMember (Name = "pin")] internal string? Pin { get; set; }
	[DataMember (Name = "lastAddress", EmitDefaultValue = false)] internal string? LastAddress { get; set; }
	}

[DataContract]
internal sealed class Registration
	{
	[DataMember (Name = "client-key", EmitDefaultValue = false)] internal string? Key { get; set; }
	[DataMember (Name = "pairingType")] internal string PairingType { get; private set; } = "PROMPT";
	[DataMember (Name = "forcePairing")] internal bool ForcePairing { get; private set; }
	[DataMember (Name = "manifest")] internal RegistrationManifest? Manifest { get; set; }
	}

[DataContract]
internal sealed class RegistrationManifest
	{
	internal RegistrationManifest (string appName) => Names = new () { [""] = appName };
	[DataMember (Name = "manifestVersion")] internal int Version { get; private set; } = 1;
	[DataMember (Name = "appVersion")] internal string AppVersion { get; private set; } = "1.0";
	[DataMember (Name = "localizedAppNames")] internal Dictionary<string, string> Names { get; private set; }
	[DataMember (Name = "permissions")] internal string[] Permissions { get; private set; } =
		new[] { "READ_RUNNING_APPS", "READ_CURRENT_CHANNEL", "READ_INPUT_DEVICE_LIST", "CONTROL_INPUT_TV", "CONTROL_DISPLAY", "LAUNCH",
		 "READ_POWER_STATE", "CONTROL_POWER", "CONTROL_AUDIO" };
	}

[DataContract]
internal sealed class RequestArguments
	{
	[DataMember (Name = "inputId", EmitDefaultValue = false)] internal string? InputId { get; set; }
	[DataMember (Name = "volume", EmitDefaultValue = false)] internal int? Volume { get; set; }
	[DataMember (Name = "mute", EmitDefaultValue = false)] internal bool? Mute { get; set; }
	[DataMember (Name = "output", EmitDefaultValue = false)] internal string? Output { get; set; }
	}

[DataContract]
internal sealed class TvPayload
	{
	[DataMember (Name = "pairingType")] internal string? PairingType { get; set; }
	[DataMember (Name = "returnValue")] internal bool? ReturnValue { get; set; }
	[DataMember (Name = "client-key")] internal string? ClientKey { get; set; }
	[DataMember (Name = "appId")] internal string? AppId { get; set; }
	[DataMember (Name = "state")] internal string? State { get; set; }
	[DataMember (Name = "volume")] internal int? Volume { get; set; }
	[DataMember (Name = "muted")] internal bool? Muted { get; set; }
	[DataMember (Name = "mute")] internal bool? Mute { get; set; }
	[DataMember (Name = "muteStatus")] internal bool? MuteStatus { get; set; }
	[DataMember (Name = "volumeStatus")] internal TvVolume? VolumeStatus { get; set; }
	[DataMember (Name = "devices")] internal TvInput[]? Devices { get; set; }
	[DataMember (Name = "soundOutput")] internal string? SoundOutput { get; set; }
	}

[DataContract]
internal sealed class TvVolume
	{
	[DataMember (Name = "volume")] internal int? Volume { get; set; }
	[DataMember (Name = "muted")] internal bool? Muted { get; set; }
	[DataMember (Name = "muteStatus")] internal bool? MuteStatus { get; set; }
	}

[DataContract]
public sealed class TvInput
	{
	[DataMember (Name = "id")] public string? Id { get; internal set; }
	[DataMember (Name = "appId")] public string? AppId { get; internal set; }
	[DataMember (Name = "label")] public string? Label { get; internal set; }

	internal bool IsHdmi => Id != null && Id.StartsWith ("HDMI", StringComparison.OrdinalIgnoreCase) &&
		Id.Length <= 16 && Id.All (c => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_');
	}
