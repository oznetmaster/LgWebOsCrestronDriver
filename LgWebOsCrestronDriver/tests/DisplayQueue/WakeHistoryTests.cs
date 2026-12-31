// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using LgWebOsCrestronDriver;

using Phase = LgWebOsCrestronDriver.WebOsPower.Phase;

internal static class WakeHistoryTests
	{
	internal static void Run ()
		{
		int count = 0;
		void Check (bool condition)
			{
			if (!condition)
				{
				throw new InvalidOperationException ($"Wake history check {count + 1} failed");
				}

			count++;
			}

		Check (WebOsWakeTrace.Observation (Phase.Off, Phase.On, true, "hdmi_2") == "On without driver wake input=hdmi_2");
		Check (WebOsWakeTrace.Observation (Phase.Starting, Phase.On, true, null) == "On at initial observation input=none");
		Check (WebOsWakeTrace.Observation (Phase.Waking, Phase.On, true, null) == "On following driver wake input=none");
		Check (WebOsWakeTrace.Observation (Phase.Unavailable, Phase.On, true, null) == "On after uncertain state input=none");
		Check (WebOsWakeTrace.Observation (Phase.Stopping, Phase.On, true, null) == "On after standby request input=none");
		Check (WebOsWakeTrace.Observation (Phase.On, Phase.On, true, null) == null);
		Check (WebOsWakeTrace.Observation (Phase.Waking, Phase.Waking, false, null) == null);
		Check (WebOsWakeTrace.Observation (Phase.Stopping, Phase.Off, null, null) == "Off assumed after standby");
		Check (WebOsWakeTrace.Observation (Phase.Starting, Phase.Off, false, null) == "Off confirmed");
		Check (WebOsWakeTrace.Input ("private title") == "none");
		Check (WebOsWakeTrace.Input ("HDMI1") == "hdmi1");
		string folder = Directory.CreateTempSubdirectory ().FullName;
		string file = Path.Combine (folder, "test.json");
		int errors = 0;
		WebOsWakeHistory Load () => new (file, () => errors++);
		try
			{
			var history = Load ();
			Check (history.Text == "");
			DateTime utc = new (2026, 12, 26, 1, 2, 3, DateTimeKind.Utc);
			for (int i = 0; i < 20; i++)
				{
				history.Append (utc.AddSeconds (i), $"Request RoomRouteWatcher input=hdmi_2 Off->Waking");
				}

			Check (history.Text.Split ('\n').Length == WebOsWakeHistory.CAPACITY);
			Check (history.Text.StartsWith ("2026-12-26T01:02:07.000Z ", StringComparison.Ordinal));
			Check (Load ().Text == history.Text && errors == 0);
			File.WriteAllText (file, "broken");
			history = Load ();
			Check (errors == 1 && !history.Text.Contains ("broken"));
			history.Append (utc, "Session started");
			Check (Load ().Text == "2026-12-26T01:02:03.000Z Session started");
			var blocked = new WebOsWakeHistory (Path.Combine (file, "bad.json"), () => errors++);
			blocked.Append (utc, "Wake-on-LAN sent");
			Check (blocked.Text.Contains ("Storage error") && blocked.Text.Contains ("Wake-on-LAN sent"));
			}
		finally
			{
			File.Delete (file);
			Directory.Delete (folder);
			}

		Console.WriteLine ($"Passed {count} wake history checks.");
		}
	}