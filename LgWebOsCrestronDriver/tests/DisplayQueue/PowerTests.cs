// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause. See LICENSE.

using LgCrestronDisplay.Common;

using LgWebOsCrestronDriver;

using Effect = LgWebOsCrestronDriver.WebOsPower.Effect;
using Phase = LgWebOsCrestronDriver.WebOsPower.Phase;

internal static class PowerTests
	{
	private enum Event
		{
		Wake, Off, Accepted, Tick, Up, Down, Unknown, Lost, Reject
		}

	private readonly record struct Row (long Ms, Event Input, Phase Expected, Effect Action = Effect.None);

	private static void StartupMute ()
		{
		var guard = new WebOsStartupMute ();
		int count = 0;

		void Check (bool condition, string message)
			{
			if (!condition)
				{
				throw new InvalidOperationException (message);
				}

			count++;
			}

		// Recorded wake. Home requested Mute at +2 s, then completed HDMI 1
		// and requested Unmute at +5 s. The startup mute option was off.
		guard.Waking ();
		guard.OnFeedback (100, false);
		Check (guard.Allow (true, 2100), "Forward discrete Mute");
		guard.OnFeedback (5100, true);
		guard.OnFeedback (5200, false);
		Check (!guard.Allow (false, 5300), "Ignore the routing Unmute");
		Check (guard.Allow (false, 5400), "Consume only one Unmute");
		guard.Waking ();
		guard.OnFeedback (6000, true);
		Check (guard.Allow (false, 6050), "Default startup allows Unmute");
		_ = guard.Allow (true, 6100);
		guard.OnFeedback (6150, false);
		Check (guard.Allow (false, 6200), "No new HDMI feedback allows immediate Unmute");
		guard.Waking ();
		_ = guard.Allow (true, 6300);
		guard.OnFeedback (10100, true);
		Check (!guard.Allow (false, 10300), "Deferred Mute survives first input confirmation");
		_ = guard.Allow (true, 10400);
		guard.OnFeedback (10500, true);
		guard.Cancel ();
		Check (guard.Allow (false, 10600), "Toggle always cancels the pending guard");
		_ = guard.Allow (true, 10800);
		guard.OnFeedback (11000, true);
		Check (guard.Allow (false, 12500), "A stale completion cannot block a later Unmute");
		_ = guard.Allow (true, 18000);
		guard.OnFeedback (19000, true);
		Check (guard.Allow (false, 19100), "Never extend past wake settling");
		_ = guard.Allow (true, 20000);
		guard.OnFeedback (20100, true);
		Check (guard.Allow (false, 20200), "Source changes after wake retain normal controls");
		guard.Waking ();
		_ = guard.Allow (true, 21000);
		guard.OnFeedback (21500, true);
		guard.Reset ();
		Check (guard.Allow (false, 21600), "Standby cancels stale protection");
		guard.OnFeedback (22000, false);
		_ = guard.Allow (true, 22100);
		guard.OnFeedback (22300, true);
		Check (guard.Allow (false, 22400), "Attaching to a running TV is not a wake");
		Console.WriteLine ($"Passed {count} startup mute checks.");
		}

	internal static void Run ()
		{
		StartupMute ();
		int count = 0;
		void Replay (string test, params Row[] rows)
			{
			var machine = new WebOsPower ();
			foreach (Row r in rows)
				{
				Phase prior = machine.State;
				Effect action = Effect.None;
				switch (r.Input)
					{
					case Event.Wake:
						action = machine.RequestWake (r.Ms);
						break;
					case Event.Off:
						action = machine.RequestOff ();
						break;
					case Event.Accepted:
						machine.StandbyAccepted (r.Ms);
						break;
					case Event.Tick:
						action = machine.Tick (r.Ms);
						break;
					case Event.Up:
						action = machine.Sample (r.Ms, true);
						break;
					case Event.Down:
						action = machine.Sample (r.Ms, false);
						break;
					case Event.Unknown:
						action = machine.Sample (r.Ms, null);
						break;
					case Event.Lost:
						machine.Disconnected (false);
						break;
					case Event.Reject:
						machine.Disconnected (true);
						break;
					}

				if (machine.State != r.Expected || action != r.Action)
					{
					throw new Exception ($"{test} at {r.Ms}ms {prior} + {r.Input} gave {machine.State}/{action}, expected {r.Expected}/{r.Action}");
					}

				count++;
				}
			}

		Replay ("Late LG shutdown feedback",
			new (0, Event.Up, Phase.On),
			new (10, Event.Off, Phase.On, Effect.Standby),
			new (20, Event.Accepted, Phase.Stopping),
			new (5020, Event.Up, Phase.Stopping),
			new (8720, Event.Up, Phase.Stopping),
			new (9000, Event.Off, Phase.Stopping),
			new (13000, Event.Lost, Phase.Off),
			new (14000, Event.Lost, Phase.Off),
			new (15000, Event.Wake, Phase.Waking, Effect.Wake),
			new (16000, Event.Up, Phase.On));

		Replay ("Late unknown standby retains native wake after disconnect",
			new (0, Event.Up, Phase.On),
			new (1000, Event.Off, Phase.On, Effect.Standby),
			new (1000, Event.Accepted, Phase.Stopping),
			new (15999, Event.Unknown, Phase.Stopping),
			new (16000, Event.Unknown, Phase.Off),
			new (17000, Event.Unknown, Phase.Off),
			new (379000, Event.Lost, Phase.Off),
			new (21600000, Event.Wake, Phase.Waking, Effect.Wake),
			new (21606000, Event.Up, Phase.On));
		Replay ("A later definite On supersedes inferred standby",
			new (0, Event.Accepted, Phase.Stopping),
			new (16000, Event.Unknown, Phase.Off),
			new (19000, Event.Up, Phase.On));
		Replay ("Unrequested loss stays unknown",
			new (0, Event.Up, Phase.On),
			new (16000, Event.Unknown, Phase.Unavailable),
			new (17000, Event.Lost, Phase.Unavailable));
		Replay ("An acknowledged command cannot hide a TV that stayed on",
			new (0, Event.Accepted, Phase.Stopping),
			new (14999, Event.Up, Phase.Stopping),
			new (15000, Event.Up, Phase.On));
		Replay ("New request during cooldown followed by cancellation",
			new (0, Event.Accepted, Phase.Stopping),
			new (1000, Event.Wake, Phase.WakeQueued),
			new (1200, Event.Lost, Phase.WakeQueued),
			new (1300, Event.Off, Phase.Stopping),
			new (5001, Event.Tick, Phase.Stopping),
			new (5200, Event.Down, Phase.Off));
		Replay ("Wake exactly once after cooldown",
			new (0, Event.Accepted, Phase.Stopping),
			new (1, Event.Down, Phase.Off),
			new (2, Event.Wake, Phase.WakeQueued),
			new (4999, Event.Tick, Phase.WakeQueued),
			new (5000, Event.Tick, Phase.Waking, Effect.Wake),
			new (5001, Event.Wake, Phase.Waking),
			new (5250, Event.Down, Phase.Waking),
			new (5750, Event.Up, Phase.On));
		Replay ("Power off arrives while starting",
			new (0, Event.Lost, Phase.Starting),
			new (100, Event.Wake, Phase.Waking, Effect.Wake),
			new (500, Event.Off, Phase.CancelWake),
			new (8100, Event.Tick, Phase.CancelWake),
			new (8200, Event.Up, Phase.On, Effect.Standby),
			new (8500, Event.Accepted, Phase.Stopping),
			new (8700, Event.Lost, Phase.Off));
		Replay ("New wake supersedes cancel",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (10, Event.Off, Phase.CancelWake),
			new (20, Event.Wake, Phase.Waking),
			new (30, Event.Up, Phase.On));
		Replay ("One retry and bounded timeout",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (1000, Event.Unknown, Phase.Waking),
			new (7999, Event.Tick, Phase.Waking),
			new (8000, Event.Tick, Phase.Waking, Effect.RetryWake),
			new (50000, Event.Tick, Phase.Waking),
			new (60000, Event.Tick, Phase.Unavailable, Effect.WakeExpired),
			new (60001, Event.Lost, Phase.Unavailable),
			new (61000, Event.Down, Phase.Off));
		Replay ("Transient loss and pairing refusal",
			new (0, Event.Up, Phase.On),
			new (1000, Event.Lost, Phase.Unavailable),
			new (2000, Event.Up, Phase.On),
			new (3000, Event.Reject, Phase.Rejected),
			new (4000, Event.Wake, Phase.Rejected),
			new (5000, Event.Tick, Phase.Rejected));
		Replay ("Lab Off during startup still on after 15 seconds",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (18, Event.Off, Phase.CancelWake),
			new (3400, Event.Up, Phase.On, Effect.Standby),
			new (3500, Event.Accepted, Phase.Stopping),
			new (12200, Event.Up, Phase.Stopping),
			new (19000, Event.Up, Phase.On, Effect.RetryStandby),
			new (19100, Event.Accepted, Phase.Stopping),
			new (30000, Event.Lost, Phase.Off));
		Replay ("A second failed standby ends the retry budget",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (2300, Event.Up, Phase.On),
			new (2900, Event.Accepted, Phase.Stopping),
			new (18000, Event.Up, Phase.On, Effect.RetryStandby),
			new (18100, Event.Accepted, Phase.Stopping),
			new (33500, Event.Up, Phase.On));
		Replay ("A newer wake cancels pending standby",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (2100, Event.Up, Phase.On),
			new (2300, Event.Accepted, Phase.Stopping),
			new (2400, Event.Wake, Phase.WakeQueued),
			new (7300, Event.Tick, Phase.Waking, Effect.Wake),
			new (7600, Event.Up, Phase.On),
			new (20000, Event.Up, Phase.On));
		Replay ("No delayed standby on reconnection",
			new (0, Event.Wake, Phase.Waking, Effect.Wake),
			new (2100, Event.Up, Phase.On),
			new (2300, Event.Accepted, Phase.Stopping),
			new (2700, Event.Lost, Phase.Off),
			new (23000, Event.Up, Phase.On));
		Console.WriteLine ($"Passed {count} webOS power transitions.");
		}
	}