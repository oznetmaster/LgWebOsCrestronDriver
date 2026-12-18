// Copyright (c) 2026 Neil Colvin.

using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LgSoundbar.Client;

public sealed partial class SoundbarClient
	{
	private const string Speaker = "SPK_LIST_VIEW_INFO";
	private const string Function = "FUNC_VIEW_INFO";
	// LG's fixed protocol material and wire format are documented by python-temescal (Apache-2.0).
	private static readonly byte[] ProtocolKey = Encoding.ASCII.GetBytes ("T^&*J%^7tr~4^%^&I(o%^!jIJ__+a0 k");
	private static readonly byte[] ProtocolIv = Encoding.ASCII.GetBytes ("'%^Ur7gy$~t+f)%@");
	private readonly string _host;

	public SoundbarClient (string host)
		{
		if (host is null)
			throw new ArgumentNullException (nameof (host));
		_host = host.Trim ();
		if (Uri.CheckHostName (_host) == UriHostNameType.Unknown)
			throw new ArgumentException ("Enter a soundbar IP address or hostname.", nameof (host));
		}

	public async Task<string> ReadModelAsync (CancellationToken token)
	 => (await ReadDeviceInfoAsync (token).ConfigureAwait (false)).Model
			  ?? throw new IOException ("The soundbar did not identify its model.");

	public async Task<SoundbarDeviceInfo> ReadDeviceInfoAsync (CancellationToken token)
		{
		var device = await ExchangeAsync (new Message<Parameters> { Command = "get", Name = "PRODUCT_INFO" }, token).ConfigureAwait (false);
		return new SoundbarDeviceInfo (device.Model, device.ModelNumber, device.ModelType);
		}

	public async Task<SoundbarState> ReadStateAsync (CancellationToken token)
		{
		var status = await ExchangeAsync (new Message<Parameters> { Command = "get", Name = Speaker }, token).ConfigureAwait (false);
		if (status.Volume is not int volume || status.Maximum is not int maximum || maximum <= 0 ||
			 volume < 0 || volume > maximum || status.Muted is not bool muted)
			throw new IOException ("The soundbar did not return usable volume and mute feedback.");
		return new SoundbarState (volume, maximum, muted, status.Input);
		}

	public async Task<SoundbarInputs> ReadInputsAsync (CancellationToken token)
		{
		var status = await ExchangeAsync (new Message<Parameters> { Command = "get", Name = Function }, token).ConfigureAwait (false);
		if (status.Input is not int input || input < 0)
			throw new IOException ("The soundbar did not report its current input.");
		return new SoundbarInputs (input, status.Inputs ?? Array.Empty<int> ());
		}

	public async Task<int> SetInputAsync (int input, CancellationToken token, params int[] equivalentInputs)
		{
		if (input < 0) throw new ArgumentOutOfRangeException (nameof (input));
		if (equivalentInputs is null) throw new ArgumentNullException (nameof (equivalentInputs));
		var state = await ReadInputsAsync (token).ConfigureAwait (false);
		if (Matches (state.Current)) return state.Current;
		await ExchangeAsync (new Message<Parameters> { Command = "set", Name = Function, Payload = new Parameters { Input = input } }, token).ConfigureAwait (false);
		for (int attempt = 0; attempt < 8; attempt++)
			{
			state = await ReadInputsAsync (token).ConfigureAwait (false);
			if (Matches (state.Current)) return state.Current;
			await Task.Delay (250, token).ConfigureAwait (false);
			}
		throw new SoundbarInputNotConfirmedException (input, state.Current);

		bool Matches (int current) => current == input || Array.IndexOf (equivalentInputs, current) >= 0;
		}

	public Task<SoundbarState> SetVolumeAsync (SoundbarState previous, int volume, CancellationToken token)
		{
		if (volume < 0 || volume > previous.Maximum)
			throw new ArgumentOutOfRangeException (nameof (volume));
		return previous.Volume == volume ? Task.FromResult (previous) : SetAsync (new Parameters { Volume = volume }, token);
		}

	public Task<SoundbarState> SetMuteAsync (SoundbarState previous, bool muted, CancellationToken token)
		 => previous.Muted == muted ? Task.FromResult (previous) : SetAsync (new Parameters { Muted = muted }, token);

	private async Task<SoundbarState> SetAsync (Parameters requested, CancellationToken token)
		{
		await ExchangeAsync (new Message<Parameters> { Command = "set", Name = Speaker, Payload = requested }, token).ConfigureAwait (false);
		for (int attempt = 0; attempt < 8; attempt++)
			{
			var state = await ReadStateAsync (token).ConfigureAwait (false);
			if ((requested.Volume == null || requested.Volume == state.Volume) &&
				 (requested.Muted == null || requested.Muted == state.Muted))
				return state;
			await Task.Delay (250, token).ConfigureAwait (false);
			}
		throw new IOException ("The soundbar did not confirm the requested audio setting.");
		}

	private async Task<T> ExchangeAsync<T> (Message<T> request, CancellationToken token) where T : class
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (TimeSpan.FromSeconds (4));
		var ct = deadline.Token;
		using var client = new TcpClient ();
		using var cancellation = ct.Register (client.Dispose);
		try
			{
			await client.ConnectAsync (_host, 9741).ConfigureAwait (false);
			using var stream = client.GetStream ();
			using var aes = Aes.Create ();
			aes.Key = ProtocolKey;
			aes.IV = ProtocolIv;
			using var encrypt = aes.CreateEncryptor ();
			byte[] plain = Encode (request);
			byte[] packet = encrypt.TransformFinalBlock (plain, 0, plain.Length);
			byte[] header = { 0x10, (byte)(packet.Length >> 24), (byte)(packet.Length >> 16), (byte)(packet.Length >> 8), (byte)packet.Length };
			await stream.WriteAsync (header, 0, header.Length, ct).ConfigureAwait (false);
			await stream.WriteAsync (packet, 0, packet.Length, ct).ConfigureAwait (false);
			while (true)
				{
				await FillAsync (stream, header, ct).ConfigureAwait (false);
				int size = header[1] << 24 | header[2] << 16 | header[3] << 8 | header[4];
				if (header[0] != 0x10 || size is < 16 or > 32768 || size % 16 != 0)
					throw new IOException ("The soundbar returned an invalid message header.");
				var body = new byte[size];
				await FillAsync (stream, body, ct).ConfigureAwait (false);
				using var decrypt = aes.CreateDecryptor ();
				using var message = new MemoryStream (decrypt.TransformFinalBlock (body, 0, body.Length));
				var response = (Message<T>?)CreateSerializer<T> ().ReadObject (message);
				if (response is null || response.Name != request.Name || response.Command != "notiby" + request.Command)
					continue;
				if (response.Result != "ok" || response.Payload is null)
					throw new IOException ("The soundbar rejected the request.");
				return response.Payload;
				}
			}
		catch (Exception) when (ct.IsCancellationRequested)
			{
			token.ThrowIfCancellationRequested ();
			throw new TimeoutException ("The soundbar did not answer within four seconds.");
			}
		}

	private static DataContractJsonSerializer CreateSerializer<T> () where T : class =>
		new (typeof (Message<T>), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

	private static byte[] Encode<T> (Message<T> message) where T : class
		{
		using var buffer = new MemoryStream ();
		CreateSerializer<T> ().WriteObject (buffer, message);
		return buffer.ToArray ();
		}

	private static async Task FillAsync (Stream stream, byte[] buffer, CancellationToken token)
		{
		int offset = 0;
		while (offset < buffer.Length)
			{
			int read = await stream.ReadAsync (buffer, offset, buffer.Length - offset, token).ConfigureAwait (false);
			if (read == 0)
				throw new EndOfStreamException ("The soundbar closed the connection.");
			offset += read;
			}
		}

	[DataContract]
	private sealed class Message<T> where T : class
		{
		[DataMember (Name = "cmd")]
		public string? Command
			{
			get; set;
			}
		[DataMember (Name = "msg")]
		public string? Name
			{
			get; set;
			}
		[DataMember (Name = "result", EmitDefaultValue = false)]
		public string? Result
			{
			get; set;
			}
		[DataMember (Name = "data", EmitDefaultValue = false)]
		public T? Payload
			{
			get; set;
			}
		}

	[DataContract]
	private sealed class Parameters
		{
		[DataMember (Name = "s_model_name", EmitDefaultValue = false)]
		public string? Model
			{
			get; set;
			}
		[DataMember (Name = "i_model_no", EmitDefaultValue = false)] public int? ModelNumber { get; set; }
		[DataMember (Name = "i_model_type", EmitDefaultValue = false)] public int? ModelType { get; set; }
		[DataMember (Name = "i_vol", EmitDefaultValue = false)]
		public int? Volume
			{
			get; set;
			}
		[DataMember (Name = "i_vol_max", EmitDefaultValue = false)]
		public int? Maximum
			{
			get; set;
			}
		[DataMember (Name = "b_mute", EmitDefaultValue = false)]
		public bool? Muted
			{
			get; set;
			}
		[DataMember (Name = "i_curr_func", EmitDefaultValue = false)] public int? Input { get; set; }
		[DataMember (Name = "ai_func_list", EmitDefaultValue = false)] public int[]? Inputs { get; set; }
		}
	}

public sealed class SoundbarDeviceInfo
	{
	internal SoundbarDeviceInfo (string? model, int? modelNumber, int? modelType)
		{
		Model = model;
		ModelNumber = modelNumber;
		ModelType = modelType;
		}
	public string? Model { get; }
	public int? ModelNumber { get; }
	public int? ModelType { get; }
	}

public sealed class SoundbarInputs
	{
	internal SoundbarInputs (int current, int[] available)
		{
		Current = current;
		Available = Array.AsReadOnly (available);
		}
	public int Current { get; }
	public System.Collections.Generic.IReadOnlyList<int> Available { get; }
	}

public sealed class SoundbarInputNotConfirmedException : IOException
	{
	internal SoundbarInputNotConfirmedException (int requested, int current)
		: base ($"The soundbar reported input {current} after requesting {requested}.")
		{
		Requested = requested;
		Current = current;
		}
	public int Requested { get; }
	public int Current { get; }
	}

public sealed class SoundbarState
	{
	internal SoundbarState (int volume, int maximum, bool muted, int? input)
		{
		Volume = volume;
		Maximum = maximum;
		Muted = muted;
		Input = input;
		}

	public int Volume
		{
		get;
		}
	public int Maximum
		{
		get;
		}
	public bool Muted
		{
		get;
		}
	public int? Input { get; }
	}
