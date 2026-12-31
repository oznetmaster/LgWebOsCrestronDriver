// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using System.Globalization;
using System.Text.RegularExpressions;

using LgCrestronDisplay.Common;

using Phase = LgWebOsCrestronDriver.WebOsPower.Phase;

namespace LgWebOsCrestronDriver;

internal enum WakeOrigin
	{
	PowerOn, Toggle, WakeForRoom, MediaRoute, RoomRouteWatcher
	}

// Only a change of state is interesting. The first sample after a reload and
// a reconnect after a dropped socket cannot prove a new physical wake.
internal static class WebOsWakeTrace
	{
	internal static string Input (string? value) =>
		value != null && Regex.IsMatch (value, @"\Ahdmi_?[1-9][0-9]?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
			? value.ToLowerInvariant () : "none";

	internal static string? Observation (Phase before, Phase after, bool? sample, string? input)
		{
		if (before == after)
			{
			return null;
			}

		if (after == Phase.Off)
			{
			return sample == false ? "Off confirmed" : "Off assumed after standby";
			}

		if (after != Phase.On || sample != true)
			{
			return null;
			}

		string reason = before switch
			{
			Phase.Off => "On without driver wake",
			Phase.Waking => "On following driver wake",
			Phase.Starting => "On at initial observation",
			Phase.Stopping => "On after standby request",
			_ => "On after uncertain state"
			};
		return reason + " input=" + Input (input);
		}
	}

// Called by a single ordered writer, separate from the TV command queue.
// Persist a bounded set of fixed-format messages, never protocol responses.
internal sealed class WebOsWakeHistory
	{
	internal const int CAPACITY = 16;
	private const int MAX_LENGTH = 120;
	private readonly string _path;
	private readonly Action _warn;
	private volatile string[] _events = [];
	private volatile bool _storageError;

	internal WebOsWakeHistory (string path, Action warn)
		{
		_path = path;
		_warn = warn;
		try
			{
			var file = new FileInfo (path);
			if (!file.Exists)
				{
				return;
				}

			if (file.Length > 8192)
				{
				throw new InvalidDataException ();
				}

			string[] saved = DriverJson.Read<string[]> (File.ReadAllBytes (path));
			if (saved == null || saved.Length > CAPACITY || saved.Any (line =>
				line == null || line.Length > MAX_LENGTH || !Regex.IsMatch (line, @"\A[0-9T:.Z-]{24} [a-zA-Z0-9= _.>-]+\z")))
				{
				throw new InvalidDataException ();
				}

			_events = saved;
			}
		catch (Exception)
			{
			StorageFailure ();
			}
		}

	private void StorageFailure ()
		{
		if (!_storageError)
			{
			_storageError = true;
			_warn ();
			}
		}

	internal string Text => (_storageError ? "Storage error. Recent entries may be volatile.\n" : "") + string.Join ("\n", _events);

	internal void Append (DateTime utc, string message)
		{
		string line = utc.ToString ("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + " " + message;
		if (line.Length > MAX_LENGTH)
			{
			return;
			}

		var old = _events;
		var updated = new string[Math.Min (old.Length + 1, CAPACITY)];
		Array.Copy (old, old.Length - updated.Length + 1, updated, 0, updated.Length - 1);
		updated[updated.Length - 1] = line;
		_events = updated;
		try
			{
			DriverJson.WriteAtomically (_path, updated);
			_storageError = false;
			}
		catch (Exception)
			{
			StorageFailure ();
			}
		}
	}