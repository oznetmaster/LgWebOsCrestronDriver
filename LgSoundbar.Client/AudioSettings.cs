// Copyright (c) 2026 Neil Colvin.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LgSoundbar.Client;

public sealed partial class SoundbarClient
	{
	private const string SettingsView = "SETTING_VIEW_INFO";
	private const string EqualizerView = "EQ_VIEW_INFO";
	private static readonly Dictionary<SoundbarAudioOption, string[]> OptionFields = new ()
		{
		[SoundbarAudioOption.NightMode] = new[] { "b_night_time", "b_night_mode" },
		[SoundbarAudioOption.DynamicRangeControl] = new[] { "b_drc" },
		[SoundbarAudioOption.AutoVolume] = new[] { "b_auto_vol" },
		[SoundbarAudioOption.NeuralX] = new[] { "b_neuralx" },
		[SoundbarAudioOption.DialogEnhancement] = new[] { "b_enable_dialog" }
		};

	public async Task<SoundbarAudioSettings> ReadAudioSettingsAsync (CancellationToken token)
		 => ReadAudioSettings (await ReadViewAsync (SettingsView, token).ConfigureAwait (false));

	public async Task<SoundbarChannelLevel> SetChannelLevelAsync (string channel, int level, CancellationToken token)
		{
		if (string.IsNullOrWhiteSpace (channel)) throw new ArgumentException ("Enter a reported channel name.", nameof (channel));
		var baseline = await ReadViewAsync (SettingsView, token).ConfigureAwait (false);
		if (!ReadChannels (baseline).TryGetValue (channel, out var range))
			throw new NotSupportedException ($"The soundbar does not report channel '{channel}'.");
		if (level < range.Minimum || level > range.Maximum)
			throw new ArgumentOutOfRangeException (nameof (level));
		var result = await WriteSettingAsync (SettingsView, $"i_{channel}_level", level - range.Minimum, baseline, token).ConfigureAwait (false);
		return ReadChannels (result)[channel];
		}

	public async Task<SoundbarAudioSettings> SetAudioOptionAsync (SoundbarAudioOption option, bool enabled, CancellationToken token)
		{
		if (!OptionFields.TryGetValue (option, out var fields)) throw new ArgumentOutOfRangeException (nameof (option));
		var baseline = await ReadViewAsync (SettingsView, token).ConfigureAwait (false);
		string? field = fields.FirstOrDefault (name => baseline.TryGetValue (name, out var value) && value is bool);
		if (field is null) throw new NotSupportedException ($"The soundbar does not report {option}.");
		return ReadAudioSettings (await WriteSettingAsync (SettingsView, field, enabled, baseline, token).ConfigureAwait (false));
		}

	public async Task<SoundbarAudioSettings> SetAudioDelayAsync (int milliseconds, CancellationToken token)
		{
		if (milliseconds < 0) throw new ArgumentOutOfRangeException (nameof (milliseconds));
		var baseline = await ReadViewAsync (SettingsView, token).ConfigureAwait (false);
		return ReadAudioSettings (await WriteSettingAsync (SettingsView, "i_av_sync", milliseconds, baseline, token).ConfigureAwait (false));
		}

	public async Task<SoundbarEqualizer> ReadEqualizerAsync (CancellationToken token)
		 => ReadEqualizer (await ReadViewAsync (EqualizerView, token).ConfigureAwait (false));

	public async Task<SoundbarEqualizer> SetEqualizerPresetAsync (int preset, CancellationToken token)
		{
		if (preset < 0) throw new ArgumentOutOfRangeException (nameof (preset));
		var baseline = await ReadViewAsync (EqualizerView, token).ConfigureAwait (false);
		var equalizer = ReadEqualizer (baseline);
		if (equalizer.AvailablePresets.Count > 0 && !equalizer.AvailablePresets.Contains (preset))
			throw new ArgumentOutOfRangeException (nameof (preset), "Select a preset reported by the soundbar.");
		return ReadEqualizer (await WriteSettingAsync (EqualizerView, "i_curr_eq", preset, baseline, token).ConfigureAwait (false));
		}

	public async Task<SoundbarEqualizer> SetToneLevelAsync (SoundbarTone tone, int level, CancellationToken token)
		{
		string field = tone switch
			{
			SoundbarTone.Bass => "i_bass",
			SoundbarTone.Treble => "i_treble",
			_ => throw new ArgumentOutOfRangeException (nameof (tone))
			};
		var baseline = await ReadViewAsync (EqualizerView, token).ConfigureAwait (false);
		return ReadEqualizer (await WriteSettingAsync (EqualizerView, field, level, baseline, token).ConfigureAwait (false));
		}

	private Task<Dictionary<string, object>> ReadViewAsync (string view, CancellationToken token)
		 => ExchangeAsync (new Message<Dictionary<string, object>> { Command = "get", Name = view }, token);

	private async Task<Dictionary<string, object>> WriteSettingAsync<T> (string view, string field, T value,
		Dictionary<string, object> baseline, CancellationToken token) where T : struct
		{
		if (!baseline.TryGetValue (field, out var previous) || previous is not T)
			throw new NotSupportedException ($"The soundbar does not report '{field}'.");
		if (Equals (previous, value)) return baseline;
		await ExchangeAsync (new Message<Dictionary<string, object>>
			{
			Command = "set", Name = view, Payload = new () { [field] = value }
			}, token).ConfigureAwait (false);
		for (int attempt = 0; attempt < 8; attempt++)
			{
			var current = await ReadViewAsync (view, token).ConfigureAwait (false);
			if (current.TryGetValue (field, out var observed) && Equals (observed, value)) return current;
			await Task.Delay (250, token).ConfigureAwait (false);
			}
		throw new IOException ($"The soundbar did not confirm '{field}'.");
		}

	private static SoundbarAudioSettings ReadAudioSettings (Dictionary<string, object> values)
		{
		var options = new Dictionary<SoundbarAudioOption, bool> ();
		foreach (var option in OptionFields)
			{
			foreach (string field in option.Value)
				if (values.TryGetValue (field, out var item) && item is bool enabled)
					{
					options.Add (option.Key, enabled);
					break;
					}
			}
		return new SoundbarAudioSettings (ReadChannels (values), options, GetInt (values, "i_av_sync"));
		}

	private static Dictionary<string, SoundbarChannelLevel> ReadChannels (Dictionary<string, object> values)
		{
		var channels = new Dictionary<string, SoundbarChannelLevel> (StringComparer.Ordinal);
		foreach (string field in values.Keys)
			{
			if (field.Length <= 8 || !field.StartsWith ("i_", StringComparison.Ordinal) || !field.EndsWith ("_level", StringComparison.Ordinal))
				continue;
			string channel = field.Substring (2, field.Length - 8);
			if (GetInt (values, field) is int encoded && GetInt (values, $"i_{channel}_min") is int min &&
				GetInt (values, $"i_{channel}_max") is int max && encoded >= 0 && encoded <= (long)max - min)
				channels.Add (channel, new SoundbarChannelLevel (min + encoded, min, max));
			}
		return channels;
		}

	private static SoundbarEqualizer ReadEqualizer (Dictionary<string, object> values)
		{
		var presets = values.TryGetValue ("ai_eq_list", out var list) && list is IEnumerable items
			? items.OfType<int> ().ToArray () : Array.Empty<int> ();
		return new SoundbarEqualizer (GetInt (values, "i_curr_eq"), presets, GetInt (values, "i_bass"), GetInt (values, "i_treble"));
		}

	private static int? GetInt (Dictionary<string, object> values, string name)
		 => values.TryGetValue (name, out var value) && value is int number ? number : null;
	}

public enum SoundbarAudioOption { NightMode, DynamicRangeControl, AutoVolume, NeuralX, DialogEnhancement }
public enum SoundbarTone { Bass, Treble }

public sealed class SoundbarAudioSettings
	{
	internal SoundbarAudioSettings (Dictionary<string, SoundbarChannelLevel> channels,
		Dictionary<SoundbarAudioOption, bool> options, int? delay)
		{
		Channels = new ReadOnlyDictionary<string, SoundbarChannelLevel> (channels);
		Options = new ReadOnlyDictionary<SoundbarAudioOption, bool> (options);
		AudioDelayMilliseconds = delay;
		}
	public IReadOnlyDictionary<string, SoundbarChannelLevel> Channels { get; }
	public IReadOnlyDictionary<SoundbarAudioOption, bool> Options { get; }
	public int? AudioDelayMilliseconds { get; }
	}

public sealed class SoundbarChannelLevel
	{
	internal SoundbarChannelLevel (int level, int minimum, int maximum)
		{
		Level = level;
		Minimum = minimum;
		Maximum = maximum;
		}
	public int Level { get; }
	public int Minimum { get; }
	public int Maximum { get; }
	}

public sealed class SoundbarEqualizer
	{
	internal SoundbarEqualizer (int? preset, int[] availablePresets, int? bass, int? treble)
		{
		Preset = preset;
		AvailablePresets = Array.AsReadOnly (availablePresets);
		Bass = bass;
		Treble = treble;
		}
	public int? Preset { get; }
	public IReadOnlyList<int> AvailablePresets { get; }
	public int? Bass { get; }
	public int? Treble { get; }
	}
