// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using System.Runtime.Serialization;
using System.Text;
using LgWebOs.Client;
using Renci.SshNet;

namespace LgWebOsCrestronDriver;

internal sealed record ProcessorRoomRouteSettings (int LocationId, int DisplayId, string Host, string User, string Password, string Fingerprint)
	{
	public override string ToString () => $"Home room {LocationId}, display {DisplayId}";
	}

internal sealed class ProcessorRoomRouting : IDisposable
	{
	private const int MaximumReplyLength = 1024 * 1024;
	private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds (8);
	private readonly SshClient _ssh;
	private ShellStream? _shell;

	internal ProcessorRoomRouting (ProcessorRoomRouteSettings settings)
		{
		_ssh = new SshClient (settings.Host, settings.User, settings.Password);
		_ssh.ConnectionInfo.Timeout = CommandTimeout;
		_ssh.HostKeyReceived += (_, key) => key.CanTrust = string.Equals (key.FingerPrintSHA256.TrimEnd ('='),
			settings.Fingerprint, StringComparison.Ordinal);
		}

	internal async Task ConnectAsync (CancellationToken token)
		{
		var connect = Task.Run (() => _ssh.Connect ());
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		var delay = Task.Delay (CommandTimeout, deadline.Token);
		if (await Task.WhenAny (connect, delay).ConfigureAwait (false) != connect)
			{
			_ = connect.ContinueWith (fault => _ = fault.Exception, CancellationToken.None,
				TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
			token.ThrowIfCancellationRequested ();
			throw new TimeoutException ("Home SSH connection did not complete.");
			}
		deadline.Cancel ();
		await connect.ConfigureAwait (false);
		_shell = _ssh.CreateShellStream ("xterm", 152, 28, 1024, 768, 65536);
		_shell.WriteLine ("enableprogramcmd");
		}

	internal async Task<int> ReadVideoSourceAsync (int location, CancellationToken token)
		{
		var zones = TvJson.Read<ZoneStatus[]> (await ReadJsonAsync ("ch media list Zones", '[', token).ConfigureAwait (false));
		return zones.Single (zone => zone.LocationId == location).CurrentVideoSourceId;
		}

	internal async Task<string?> ReadDisplayInputAsync (int location, int display, int source, ICollection<string> videoInputs,
		CancellationToken token)
		{
		byte[] data = await ReadJsonAsync ("ch api media list", '{', token).ConfigureAwait (false);
		return ResolveDisplayInput (data, location, display, source, videoInputs);
		}

	internal static string? ResolveDisplayInput (byte[] data, int location, int display, int source, ICollection<string> videoInputs)
		{
		var graph = TvJson.Read<MediaGraph> (data);
		var zone = graph.Zones.SingleOrDefault (candidate => candidate.LocationId == location);
		if (zone == null || !zone.AvailableVideoSourceIds.Contains (source)) return null;
		var videoEndpoints = new HashSet<int> (zone.Endpoints.Where (endpoint => endpoint.Type == "video").Select (endpoint => endpoint.Id));
		if (!graph.Connections.Any (connection => connection.OutputOwnerId == display &&
			connection.OutputNodeId == "display" && videoEndpoints.Contains (connection.InputOwnerId))) return null;
		var mediaSource = graph.Sources.SingleOrDefault (candidate => candidate.Id == source && candidate.Enabled);
		if (mediaSource == null) return null;
		var connections = graph.Connections.ToLookup (connection => connection.OutputOwnerId);
		var inputs = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
		var visited = new HashSet<int> ();
		var pending = new Queue<int> (mediaSource.DeviceIds);
		while (pending.Count != 0)
			{
			int device = pending.Dequeue ();
			if (device == display || !visited.Add (device)) continue;
			foreach (var connection in connections[device])
				if (connection.InputOwnerId != display)
					pending.Enqueue (connection.InputOwnerId);
				else if (connection.InputNodeId is { } node && videoInputs.Contains (node, StringComparer.OrdinalIgnoreCase))
					inputs.Add (node);
			}
		return inputs.Count == 1 ? inputs.Single () : null;
		}

	private async Task<byte[]> ReadJsonAsync (string command, char start, CancellationToken token)
		{
		var shell = _shell ?? throw new InvalidOperationException ("The Home SSH session is closed.");
		if (!_ssh.IsConnected) throw new IOException ("The Home SSH session is disconnected.");
		if (shell.DataAvailable) shell.Read ();
		shell.WriteLine (command);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (CommandTimeout);
		var lines = new StringBuilder ();
		var json = new StringBuilder ();
		int depth = 0;
		bool quoted = false, escaped = false;
		try
			{
			while (true)
				{
				deadline.Token.ThrowIfCancellationRequested ();
				if (!_ssh.IsConnected) throw new IOException ("The Home SSH session closed during the query.");
				if (!shell.DataAvailable)
					{
					await Task.Delay (60, deadline.Token).ConfigureAwait (false);
					continue;
					}
				foreach (char ch in shell.Read ())
					{
					if (json.Length + lines.Length >= MaximumReplyLength) throw new IOException ("Home media reply exceeds the size limit.");
					if (ch != '\n') { lines.Append (ch); continue; }
					string line = lines.ToString ().Trim ();
					lines.Clear ();
					if (line.Length == 0) continue;
					if (json.Length == 0 && (line[0] != start || (start == '[' && line.Length > 1 && line[1] != '{' && line[1] != ']')))
						continue;
					// Console diagnostics may be interleaved among the lines of a pretty-printed reply.
					if (line.IndexOf (" [INFO] ", StringComparison.Ordinal) >= 0 ||
						line.IndexOf (" [ERROR] ", StringComparison.Ordinal) >= 0 ||
						line.IndexOf (" [WARNING] ", StringComparison.Ordinal) >= 0) continue;
					foreach (char value in line)
						{
						json.Append (value);
						if (escaped) { escaped = false; continue; }
						if (quoted && value == '\\') { escaped = true; continue; }
						if (value == '"') { quoted = !quoted; continue; }
						if (quoted) continue;
						if (value is '{' or '[') depth++;
						if ((value is '}' or ']') && --depth == 0)
							return Encoding.UTF8.GetBytes (json.ToString ());
						}
					json.Append ('\n');
					}
				}
			}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
			{
			throw new TimeoutException ("Home did not return a complete media reply over SSH.");
			}
		}

	public void Dispose ()
		{
		_shell?.Dispose ();
		_ssh.Dispose ();
		}

	[DataContract]
	private sealed class ZoneStatus
		{
		[DataMember] public int LocationId { get; set; }
		[DataMember] public int CurrentVideoSourceId { get; set; }
		}

	[DataContract]
	private sealed class MediaGraph
		{
		[DataMember (IsRequired = true)] public MediaZone[] Zones { get; set; } = [];
		[DataMember (IsRequired = true)] public MediaSource[] Sources { get; set; } = [];
		[DataMember (IsRequired = true)] public Connection[] Connections { get; set; } = [];
		}

	[DataContract]
	private sealed class MediaZone
		{
		[DataMember] public int LocationId { get; set; }
		[DataMember (IsRequired = true)] public int[] AvailableVideoSourceIds { get; set; } = [];
		[DataMember (IsRequired = true)] public MediaEndpoint[] Endpoints { get; set; } = [];
		}

	[DataContract]
	private sealed class MediaEndpoint
		{
		[DataMember] public int Id { get; set; }
		[DataMember] public string? Type { get; set; }
		}

	[DataContract]
	private sealed class MediaSource
		{
		[DataMember] public int Id { get; set; }
		[DataMember] public bool Enabled { get; set; }
		[DataMember (IsRequired = true)] public int[] DeviceIds { get; set; } = [];
		}

	[DataContract]
	private sealed class Connection
		{
		[DataMember] public int OutputOwnerId { get; set; }
		[DataMember] public string? OutputNodeId { get; set; }
		[DataMember] public int InputOwnerId { get; set; }
		[DataMember] public string? InputNodeId { get; set; }
		}
	}
