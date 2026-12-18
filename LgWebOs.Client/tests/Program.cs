// Copyright © 2026 Neil Colvin.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

using LgWebOs.Client;

const string sampleKey = "dGhlIHNhbXBsZSBub25jZQ==";
const string sampleAccept = "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=";
const string header = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\nSec-WebSocket-Accept: " + sampleAccept + "\r\n\r\n";
TvSocket.ValidateUpgrade (header, sampleKey);
CheckThrows<IOException> (() => TvSocket.ValidateUpgrade (header, "wrong-key"));
CheckThrows<IOException> (() => TvSocket.ValidateUpgrade (header.Replace ("Upgrade: websocket", "Upgrade: something"), sampleKey));
Check (TvProtocol.TryMac ("02:12:34:56:78:9a", out byte[] mac), "MAC parsing");
byte[] wake = TvProtocol.CreateWakePacket (mac);
Check (wake.Length == 102 && wake.Take (6).All (b => b == 255) && Enumerable.Range (0, 16).All (i => wake.Skip (6 + i * 6).Take (6).SequenceEqual (mac)), "Wake-on-LAN bytes");
Check (!TvProtocol.TryMac ("ff:ff:ff:ff:ff:ff", out _) && !TvProtocol.TryMac ("00:00:00:00:00:00", out _), "invalid MACs");
var neighbors = TvMacDiscovery.FromLinux (new[]
	{
	"IP address       HW type     Flags       HW address            Mask     Device",
	"192.0.2.119    0x1         0x0         02:12:34:56:78:9a     *        eth0",
	"192.0.2.145    0x1         0x2         02:12:34:56:78:9b     *        eth0",
	"192.0.2.200    0x1         0x2         02:12:34:56:78:9a     *        eth0"
	}, mac);
Check (neighbors.SequenceEqual (new[] { IPAddress.Parse ("192.0.2.200") }), "ignore unresolved entries and match only the TV MAC");
var targets = TvMacDiscovery.ProbeTargets (IPAddress.Parse ("192.0.2.249"), 0xffffff00, IPAddress.Parse ("192.0.2.120"));
Check (targets.Count == 252 && targets.Contains (IPAddress.Parse ("192.0.2.200")) &&
	!targets.Contains (IPAddress.Parse ("192.0.2.255")), "bounded local subnet includes the new static address");
Check (TvMacDiscovery.ProbeTargets (IPAddress.Parse ("192.0.2.249"), 0xffffff00, IPAddress.Parse ("198.51.100.120")).Count == 0,
	"no active discovery outside the local subnet");
Check (TvProtocol.ParsePower ("not a state", false) == null && TvProtocol.ParsePower (null, false) == null &&
	TvProtocol.ParsePower ("Active", false) == TvPower.On && TvProtocol.ParsePower ("Suspend", true) == TvPower.Off, "power state interpretation");

string scratch = Path.Combine (Path.GetTempPath (), "LgWebOsTests-" + Guid.NewGuid ().ToString ("N"));
using var cancel = new CancellationTokenSource (TimeSpan.FromSeconds (40));
var listener = new TcpListener (IPAddress.Loopback, 0);
listener.Start ();
try
	{
	using RSA rsa = RSA.Create (2048);
	var request = new CertificateRequest ("CN=SSAP Offline Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
	using var created = request.CreateSelfSigned (DateTimeOffset.Now.AddMinutes (-2), DateTimeOffset.Now.AddMinutes (2));
	using var certificate = X509CertificateLoader.LoadPkcs12 (created.Export (X509ContentType.Pfx, "local-test"), "local-test");
	int port = ((IPEndPoint)listener.LocalEndpoint).Port;
	Task firstDevice = FakeTvAsync (listener, certificate, false, cancel.Token);
	using (var protocol = await ConnectToFakeAsync (firstDevice, port))
		{
		var inputs = await protocol.GetHdmiInputsAsync (cancel.Token);
		Check (inputs.Select (i => i.Id).SequenceEqual (new[] { "HDMI_1", "HDMI_7" }), "dynamic HDMI list without fixed socket count");
		var first = await protocol.ReadFeedbackAsync (cancel.Token);
		Check (first.Power == TvPower.On && first.Foreground == "first-hdmi-app" && first.Volume == 12 && first.Muted == true, "initial confirmed state");
		await protocol.SetInputAsync ("HDMI_7", cancel.Token);
		await protocol.SetVolumeAsync (27, cancel.Token);
		await protocol.SetMuteAsync (false, cancel.Token);
		var after = await protocol.ReadFeedbackAsync (cancel.Token);
		Check (after.Foreground == "different-input-app" && after.Volume == 27 && after.Muted == false, "confirmation from input and audio readback");
		Check (await protocol.GetSoundOutputAsync (cancel.Token) == "tv_speaker", "built-in speaker mode");
		foreach (string output in new[] { "external_arc", "external_optical", "tv_speaker" })
			{
			await protocol.SetSoundOutputAsync (output, cancel.Token);
			Check (await protocol.GetSoundOutputAsync (cancel.Token) == output, "confirmed sound output " + output);
			}
		await protocol.TurnOffAsync (cancel.Token);
		}
	await firstDevice;
	Task oldDevice = FakeTvAsync (listener, certificate, true, cancel.Token);
	using (var protocol = await ConnectToFakeAsync (oldDevice, port))
		{
		var legacy = await protocol.ReadFeedbackAsync (cancel.Token);
		Check (legacy.Power == TvPower.On && legacy.Volume == 12 && legacy.Muted == true, "fallback on missing power and audio status endpoints");
		Check (await protocol.GetSoundOutputAsync (cancel.Token) == "tv_speaker", "legacy sound-output endpoint");
		}
	await oldDevice;
	using RSA otherKey = RSA.Create (2048);
	using var otherCreated = new CertificateRequest ("CN=Other mock", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
		.CreateSelfSigned (DateTimeOffset.Now.AddMinutes (-2), DateTimeOffset.Now.AddMinutes (2));
	using var unexpectedCertificate = X509CertificateLoader.LoadPkcs12 (otherCreated.Export (X509ContentType.Pfx, "local-test"), "local-test");
	var wrong = await Task.WhenAll (RejectConnection (), FakeTvAsync (listener, unexpectedCertificate, true, cancel.Token, expectRejected: true));
	Check (wrong.All (v => v), "saved certificate rejects change before SSAP registration");

	listener.Stop ();
	var movedAddress = IPAddress.Parse ("127.0.0.2");
	var staleAddress = IPAddress.Parse ("127.0.0.3");
	var moved = new TcpListener (movedAddress, port);
	var stale = new TcpListener (staleAddress, port);
	moved.Start ();
	stale.Start ();
	try
		{
		int lookups = 0;
		Task<IReadOnlyList<IPAddress>> Discover (IPAddress seed, int candidatePort, CancellationToken token)
			{
			Check (seed.Equals (IPAddress.Loopback) && candidatePort == port, "discovery uses the failed endpoint");
			lookups++;
			return Task.FromResult<IReadOnlyList<IPAddress>> (new[] { staleAddress, movedAddress });
			}
		string pairingFile = Directory.GetFiles (scratch, "*.json").Single ();
		var initialPairing = TvJson.Read<Pairing> (File.ReadAllBytes (pairingFile));
		var reconnect = new TvConnection ("127.0.0.1", port, scratch, Discover);
		try
			{
			using var unused = await reconnect.ConnectAsync (cancel.Token);
			throw new InvalidOperationException ("Expected the old address to be unreachable.");
			}
		catch (SocketException) { }
		Check (lookups == 0, "one failed connection does not trigger discovery");

		Task<bool> wrongDevice = FakeTvAsync (stale, unexpectedCertificate, true, cancel.Token, expectRejected: true);
		Task<bool> movedDevice = FakeTvAsync (moved, certificate, true, cancel.Token, registrationOnly: true);
		using (await reconnect.ConnectAsync (cancel.Token)) { }
		Check (await wrongDevice && await movedDevice && lookups == 1, "MAC candidates are accepted only with the saved TV certificate");
		Check (Directory.GetFiles (scratch, "*.json").Single () == pairingFile, "address changes retain the existing pairing record");
		var retained = TvJson.Read<Pairing> (File.ReadAllBytes (pairingFile));
		Check (retained.Key == initialPairing.Key && retained.Pin == initialPairing.Pin && retained.LastAddress == movedAddress.ToString (),
			"persist the verified address and preserve the existing key and certificate");

		Task<bool> afterRestart = FakeTvAsync (moved, certificate, true, cancel.Token, registrationOnly: true);
		var restarted = new TvConnection ("127.0.0.1", port, scratch, Discover);
		using (await restarted.ConnectAsync (cancel.Token)) { }
		Check (await afterRestart && lookups == 1, "a restarted driver reconnects to the verified address without rediscovery");

		string unpaired = Path.Combine (scratch, "unpaired");
		var withoutPin = new TvConnection ("127.0.0.1", port, unpaired, Discover);
		for (int attempt = 0; attempt < 2; attempt++)
			{
			try
				{
				using var unused = await withoutPin.ConnectAsync (cancel.Token);
				throw new InvalidOperationException ("Expected the unpaired configured address to be unreachable.");
				}
			catch (SocketException) { }
			}
		Check (lookups == 1 && !Directory.Exists (unpaired), "no MAC fallback or pairing without an existing certificate pin");
		}
	finally
		{
		moved.Stop ();
		stale.Stop ();
		}

	async Task<TvProtocol> ConnectToFakeAsync (Task server, int port)
		{
		try { return await TvProtocol.ConnectAsync ("127.0.0.1", port, scratch, cancel.Token); }
		catch
			{
			if (server.IsCompleted) await server;
			throw;
			}
		}

	async Task<bool> RejectConnection ()
		{
		try
			{
			using var protocol = await TvProtocol.ConnectAsync ("127.0.0.1", port, scratch, cancel.Token);
			return false;
			}
		catch (AuthenticationException) { return true; }
		}
	}
finally
	{
	listener.Stop ();
	if (Directory.Exists (scratch))
		{
		foreach (string path in Directory.EnumerateFiles (scratch, "*.json")) File.Delete (path);
		Directory.Delete (scratch);
		}
	}
Console.WriteLine ("Passed SSAP pairing/reuse, pinned TLS, MAC rediscovery across an IP change and restart, dynamic HDMI, audio feedback, legacy fallback and Wake-on-LAN.");

static async Task<bool> FakeTvAsync (TcpListener listener, X509Certificate2 certificate, bool returning, CancellationToken token,
	bool expectRejected = false, bool registrationOnly = false)
	{
	using var peer = await listener.AcceptTcpClientAsync (token);
	using var tls = new SslStream (peer.GetStream ());
	try
		{
		await tls.AuthenticateAsServerAsync (new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
		string upgrade = await ReadUpgradeAsync (tls, token);
		Check (!expectRejected, "certificate change must never upgrade HTTP");
		string key = upgrade.Split ("\r\n").Single (s => s.StartsWith ("Sec-WebSocket-Key:")).Split (':')[1].Trim ();
		string accept = Convert.ToBase64String (SHA1.HashData (Encoding.ASCII.GetBytes (key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
		await tls.WriteAsync (Encoding.ASCII.GetBytes ($"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
		using var socket = WebSocket.CreateFromStream (tls, true, null, Timeout.InfiniteTimeSpan);
		JsonElement registration = await ReceiveAsync (socket, token);
		var options = registration.GetProperty ("payload");
		Check (options.GetProperty ("pairingType").GetString () == "PROMPT", "registration type");
		Check (options.GetProperty ("manifest").GetProperty ("permissions").EnumerateArray ().Any (p => p.GetString () == "CONTROL_DISPLAY"), "pairing scope");
		Check (options.TryGetProperty ("client-key", out var saved) == returning && (!returning || saved.GetString () == "test-only-key"), "persistence on reconnect");
		await ReplyAsync (socket, "register", new Dictionary<string, object> { ["client-key"] = "test-only-key" }, token, "registered");
		if (registrationOnly) return true;

		int volume = 12;
		bool muted = true;
		string foreground = "first-hdmi-app";
		string soundOutput = "tv_speaker";
		for (int i = 0; i < (returning ? 6 : 18); i++)
			{
			JsonElement next = await ReceiveAsync (socket, token);
			string id = next.GetProperty ("id").GetString ()!;
			var arguments = next.GetProperty ("payload");
			string endpoint = next.GetProperty ("uri").GetString ()!;
			if (returning && endpoint is "ssap://com.webos.service.tvpower/power/getPowerState" or "ssap://audio/getStatus" or "ssap://com.webos.service.apiadapter/audio/getSoundOutput")
				{
				await ReplyAsync (socket, id, new { returnValue = false }, token, "error");
				continue;
				}
			object reply = endpoint switch
				{
				"ssap://tv/getExternalInputList" => new
					{
					returnValue = true, devices = new[]
						{
						new { id = "HDMI_1", appId = "first-hdmi-app", label = "Laptop" },
						new { id = "HDMI_7", appId = "different-input-app", label = "Game" },
						new { id = "AV_1", appId = "composite", label = "Composite" }
						}
					},
				"ssap://com.webos.applicationManager/getForegroundAppInfo" => new { returnValue = true, appId = foreground },
				"ssap://com.webos.service.tvpower/power/getPowerState" => new { returnValue = true, state = "Active" },
				"ssap://audio/getStatus" => new { returnValue = true, volumeStatus = new { volume, muteStatus = muted } },
				"ssap://audio/getVolume" => new { returnValue = true, volume, muted },
				"ssap://audio/getSoundOutput" or "ssap://com.webos.service.apiadapter/audio/getSoundOutput" => new { returnValue = true, soundOutput },
				"ssap://com.webos.service.apiadapter/audio/changeSoundOutput" => new { returnValue = (soundOutput = arguments.GetProperty ("output").GetString ()!).Length != 0 },
				"ssap://tv/switchInput" when arguments.GetProperty ("inputId").GetString () == "HDMI_7" => new { returnValue = (foreground = "different-input-app") != "" },
				"ssap://audio/setVolume" => new { returnValue = (volume = arguments.GetProperty ("volume").GetInt32 ()) >= 0 },
				"ssap://audio/setMute" => Mute (arguments.GetProperty ("mute").GetBoolean ()),
				"ssap://system/turnOff" => new { returnValue = true },
				_ => throw new InvalidOperationException ("Unexpected mock input " + endpoint)
				};
			await ReplyAsync (socket, id, reply, token);
			}
		return true;

		object Mute (bool value) { muted = value; return new { returnValue = true }; }
		}
	catch (Exception error) when (expectRejected && error is AuthenticationException or IOException) { return true; }
	}

static async Task<string> ReadUpgradeAsync (Stream stream, CancellationToken token)
	{
	var text = new StringBuilder ();
	var one = new byte[1];
	while (text.Length < 4096)
		{
		await stream.ReadExactlyAsync (one, token);
		text.Append ((char)one[0]);
		if (text.Length >= 4 && text.ToString (text.Length - 4, 4) == "\r\n\r\n") return text.ToString ();
		}
	throw new IOException ("Mock upgrade was too long.");
	}

static async Task<JsonElement> ReceiveAsync (WebSocket socket, CancellationToken token)
	{
	byte[] data = new byte[2048];
	using var message = new MemoryStream ();
	WebSocketReceiveResult response;
	do
		{
		response = await socket.ReceiveAsync (new ArraySegment<byte> (data), token);
		Check (response.MessageType == WebSocketMessageType.Text, "request framing");
		message.Write (data, 0, response.Count);
		} while (!response.EndOfMessage);
	using var document = JsonDocument.Parse (message.ToArray ());
	return document.RootElement.Clone ();
	}

static async Task ReplyAsync (WebSocket socket, string id, object payload, CancellationToken token, string type = "response")
	{
	byte[] bytes = JsonSerializer.SerializeToUtf8Bytes (new { type, id, payload });
	await socket.SendAsync (bytes.AsMemory (0, 5), WebSocketMessageType.Text, false, token);
	await socket.SendAsync (bytes.AsMemory (5), WebSocketMessageType.Text, true, token);
	}

static void Check (bool okay, string label)
	{
	if (!okay) throw new InvalidOperationException ("Offline test failed: " + label);
	}

static void CheckThrows<T> (Action action) where T : Exception
	{
	try { action (); }
	catch (T) { return; }
	throw new InvalidOperationException ("Expected exception " + typeof (T).Name);
	}

