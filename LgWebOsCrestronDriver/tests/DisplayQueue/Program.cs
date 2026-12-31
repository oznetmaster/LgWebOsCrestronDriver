// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

using LgWebOsCrestronDriver;

using Step = LgWebOsCrestronDriver.WebOsInputSelection.Step;

PowerTests.Run ();
WakeHistoryTests.Run ();
VerifyFirstWake ();
VerifyHdmiStartup ();
await VerifyOrderingAsync ();
await VerifyConcurrentQueueAsync ();

static async Task VerifyConcurrentQueueAsync ()
	{
	const int PRODUCERS = 8;
	const int COMMANDS = 150;
	var queue = new LgCrestronDisplay.Common.DisplayCommandQueue (CancellationToken.None, _ =>
	 {
	 });
	var release = new TaskCompletionSource<bool> (TaskCreationOptions.RunContinuationsAsynchronously);
	Task<bool> first = queue.Enqueue (() => release.Task);
	var expected = new int[PRODUCERS];
	int busy = 0;
	int errors = 0;
	Task<Task<bool>[]>[] producers = Enumerable.Range (0, PRODUCERS).Select (id => Task.Run (() =>
	Enumerable.Range (0, COMMANDS).Select (index => queue.Enqueue (async () =>
	{
		if (Interlocked.Increment (ref busy) != 1 || expected[id]++ != index)
			{
			_ = Interlocked.Increment (ref errors);
			}

		await Task.Yield ();
		_ = Interlocked.Decrement (ref busy);
	})).ToArray ())).ToArray ();
	Task<bool>[][] work = await Task.WhenAll (producers).WaitAsync (TimeSpan.FromSeconds (5));
	if (work.SelectMany (group => group).Any (entry => entry.IsCompleted))
		{
		throw new InvalidOperationException ("Command overtook blocked predecessor.");
		}

	release.SetResult (true);
	bool[] outcomes = await Task.WhenAll (work.SelectMany (group => group).Append (first)).WaitAsync (TimeSpan.FromSeconds (10));
	if (errors != 0 || outcomes.Contains (false) || expected.Any (n => n != COMMANDS))
		{
		throw new InvalidOperationException ("Queue lost, reordered, duplicated or overlapped commands.");
		}

	for (int i = 0; i < 300; i++)
		{
		if (!await queue.Enqueue (() => Task.CompletedTask).WaitAsync (TimeSpan.FromSeconds (2)))
			{
			throw new InvalidOperationException ("Queue owner handoff failed.");
			}
		}

	Console.WriteLine ("Concurrent queue passed 1,200 ordered commands and 300 owner handoffs.");
	}

await VerifyCancellationAsync ();
Console.WriteLine ("Display command queue ordering, failure recovery and session cancellation passed.");
VerifySoundbarVolumeJog ();
Console.WriteLine ("Soundbar volume jog, repeated requests and absolute volume passed.");
VerifyRoomRoutingSelection ();
Console.WriteLine ("Room routing keeps unresolved selections pending and avoids duplicate wake dispatch.");
await VerifySoundbarMuteRetryAsync ();
Console.WriteLine ("Mute retries until confirmation and stops when the request is superseded.");

static void VerifyFirstWake ()
	{
	var cold = new WebOsStartup ();
	if (cold.CanAcceptWake (0, false) || cold.CanAcceptWake (2, true))
		{
		throw new InvalidOperationException ("Missing inputs and rejected pairing must block startup readiness.");
		}

	if (!cold.CanAcceptWake (2, false) || !cold.CanAcceptWake (2, false))
		{
		throw new InvalidOperationException ("An asleep TV with saved inputs must remain ready across connection retries.");
		}

	var power = new WebOsPower ();
	power.Sample (10, true);
	cold.PowerObserved ();
	power.Disconnected (false);
	power.Disconnected (false);
	if (power.Feedback != null || power.Tick (600000) != WebOsPower.Effect.None ||
		!cold.CanAcceptWake (2, false) || cold.CanAcceptWake (0, false) || cold.CanAcceptWake (2, true))
		{
		throw new InvalidOperationException ("A dropped On connection must preserve explicit wake only with valid inputs and pairing.");
		}

	if (power.RequestWake (600001) != WebOsPower.Effect.Wake || power.Tick (660002) != WebOsPower.Effect.WakeExpired)
		{
		throw new InvalidOperationException ("Explicit wake and its timeout must still work after an unexpected disconnect.");
		}

	cold.WakeExpired ();
	if (cold.CanAcceptWake (2, false) || !new WebOsStartup ().CanAcceptWake (2, false))
		{
		throw new InvalidOperationException ("A failed wake must inhibit readiness until feedback or a new session.");
		}

	power.Sample (660003, true);
	cold.PowerObserved ();
	power.Sample (660004, null);
	if (!cold.CanAcceptWake (2, false) || power.Feedback != null)
		{
		throw new InvalidOperationException ("Recovery and unknown feedback must allow the next explicit wake.");
		}

	Console.WriteLine ("First wake, lost On connection, explicit wake, expiry, recovery, missing inventory and pairing passed.");
	}

static async Task VerifySoundbarMuteRetryAsync ()
	{
	int attempts = 0;
	var confirmed = await LgCrestronDisplay.Common.SoundbarMuteRetry.RunAsync (() => attempts < 5,
		() => Task.FromResult (++attempts == 3), TimeSpan.Zero, CancellationToken.None);
	if (!confirmed || attempts != 3)
		{
		throw new InvalidOperationException ("An unconfirmed mute request was not retried.");
		}

	attempts = 0;
	confirmed = await LgCrestronDisplay.Common.SoundbarMuteRetry.RunAsync (() => attempts == 0,
		() =>
 {
	 attempts++;
	 return Task.FromResult (false);
 }, TimeSpan.Zero, CancellationToken.None);
	if (confirmed || attempts != 1)
		{
		throw new InvalidOperationException ("A superseded mute request was retried.");
		}
	}

static void VerifyRoomRoutingSelection ()
	{
	var selection = new LgCrestronDisplay.Common.RoomRoutingSelection ();
	Expect (52194, false); // Wait for the first known display power state.
	Expect (52194, false, false); // A retained source must not wake the TV at reload.
	Expect (0, false);
	Expect (52194, true);
	Expect (52194, true); // Home announced the source before the route could be resolved.
	Expect (52188, true);
	selection.Confirm (52194); // An earlier dispatch cannot clear a newer command.
	Expect (52188, true);
	selection.Confirm (52188);
	Expect (52188, false); // Do not wake again when the LG is switched off manually.
	Expect (0, false);
	Expect (52188, true); // The same source can be explicitly selected again from standby.
	var awake = new LgCrestronDisplay.Common.RoomRoutingSelection ();
	if (awake.Observe (52161) || !awake.Observe (52161, true) || !awake.InitialRoute)
		{
		throw new InvalidOperationException ("An awake display must reconcile its first Home route.");
		}

	awake.Confirm (52161);
	if (awake.Observe (52161, true) || !awake.Observe (52194) || awake.InitialRoute)
		{
		throw new InvalidOperationException ("A startup route must run once and yield to later source selections.");
		}

	void Expect (int source, bool pending, bool? displayAwake = null)
		{
		if (selection.Observe (source, displayAwake) != pending)
			{
			throw new InvalidOperationException ($"Expected pending={pending} for Home source {source}.");
			}
		}
	}

static void VerifySoundbarVolumeJog ()
	{
	var control = new LgCrestronDisplay.Common.SoundbarVolumeCommands ();
	Expect (0.49, 20, 40, 19);
	control.Confirm (0.49, 19, 40);
	Expect (0.49, 19, 40, 19);
	Expect (0.485, 19, 40, 20);
	Expect (0.48, 19, 40, 20);
	control.Confirm (0.485, 20, 40);
	Expect (0.485, 20, 40, 20);
	control.Observe (19, 40);
	Expect (0.485, 19, 40, 20);
	Expect (0.496, 20, 40, 20);
	Expect (0.7, 20, 40, 28);
	Expect (0, 20, 40, 0);
	Expect (1, 20, 40, 40);
	Expect (0.49, 50, 100, 49);

	void Expect (double request, int volume, int maximum, int expected)
		{
		int actual = control.GetTarget (request, volume, maximum);
		if (expected != actual)
			{
			throw new InvalidOperationException ($"Volume {request} from {volume}/{maximum} yielded {actual}, expected {expected}.");
			}
		}
	}

static async Task VerifyOrderingAsync ()
	{
	var order = new List<string> ();
	var failures = new List<Exception> ();
	var queue = new LgCrestronDisplay.Common.DisplayCommandQueue (CancellationToken.None, failures.Add);
	var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	Task<bool> wake = queue.Enqueue (async () =>
		{
			order.Add ("wake dispatched");
			started.SetResult ();
			await ready.Task;
			order.Add ("wake completed");
		});
	await started.Task.WaitAsync (TimeSpan.FromSeconds (2));
	Task<bool> route = queue.Enqueue (() => Record ("route"));
	Task<bool> error = queue.Enqueue (() => throw new IOException ("Simulated device command failure."));
	Task<bool> volume = queue.Enqueue (() => Record ("volume"));
	Task<bool> mute = queue.Enqueue (() => Record ("mute"));
	Task<bool> standby = queue.Enqueue (() => Record ("standby"));
	if (route.IsCompleted || standby.IsCompleted)
		{
		throw new InvalidOperationException ("A command advanced while wake was still running.");
		}

	ready.SetResult ();
	_ = await Task.WhenAll (wake, route, error, volume, mute, standby).WaitAsync (TimeSpan.FromSeconds (2));
	if (!order.SequenceEqual (["wake dispatched", "wake completed", "route", "volume", "mute", "standby"]) ||
		failures.Count != 1 || failures[0] is not IOException)
		{
		throw new InvalidOperationException ("The queue changed command order or failed to recover from a command error.");
		}

	Task Record (string command)
		{
		order.Add (command);
		return Task.CompletedTask;
		}
	}

static async Task VerifyCancellationAsync ()
	{
	using var lifetime = new CancellationTokenSource ();
	var oldQueue = new LgCrestronDisplay.Common.DisplayCommandQueue (lifetime.Token, _ => throw new InvalidOperationException ());
	var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	Task<bool> active = oldQueue.Enqueue (async () =>
		{
			started.SetResult ();
			await Task.Delay (Timeout.Infinite, lifetime.Token);
		});
	await started.Task.WaitAsync (TimeSpan.FromSeconds (2));
	bool staleCommandRan = false;
	Task<bool> pending = oldQueue.Enqueue (() =>
		{
			staleCommandRan = true;
			return Task.CompletedTask;
		});
	lifetime.Cancel ();
	try
		{
		_ = await Task.WhenAll (active, pending).WaitAsync (TimeSpan.FromSeconds (2));
		}
	catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
		{
		}

	if (staleCommandRan || !active.IsCanceled || !pending.IsCanceled)
		{
		throw new InvalidOperationException ("An unloaded session ran pending work.");
		}
	}

static void VerifyHdmiStartup ()
	{
	const string APPLE = "hdmi_3";
	const string FETCH = "hdmi_4";
	var route = new WebOsInputSelection ();
	int checks = 0;
	void Expect (long time, string? foreground, Step expected, string? target)
		{
		Step actual = route.Observe (time, foreground);
		if (actual != expected || route.Target != target)
			{
			throw new Exception ($"At {time}: {actual} target {route.Target}, expected {expected} target {target}");
			}

		checks++;
		}

	// No request at reload, then Home dispatches audio and video just after On.
	Expect (0, APPLE, Step.Publish, null);
	route.Wake ();
	Expect (2000, APPLE, Step.Publish, null);
	route.Request (APPLE);
	Expect (2001, APPLE, Step.Publish, APPLE);
	route.Request (APPLE);
	Expect (2002, APPLE, Step.Publish, APPLE);
	Expect (5000, FETCH, Step.Select, APPLE);
	Expect (5010, APPLE, Step.Publish, APPLE);
	Expect (8000, APPLE, Step.Publish, APPLE);
	Expect (11000, APPLE, Step.Publish, null);
	Expect (12000, FETCH, Step.Publish, null); // manual change after settling

	// A normal start with the correct foreground never writes.
	route.Wake ();
	route.Request (APPLE);
	Expect (20000, APPLE, Step.Publish, APPLE);
	Expect (23000, APPLE, Step.Publish, APPLE);
	Expect (26000, APPLE, Step.Publish, APPLE);
	Expect (30000, FETCH, Step.Publish, null); // no poll exactly at expiry

	// A cold route can wait for the TV, then use at most two writes.
	route.Wake ();
	route.Request (APPLE);
	Expect (80000, null, Step.Select, APPLE);
	route.Request (APPLE);
	Expect (80200, FETCH, Step.Wait, APPLE);
	Expect (81999, FETCH, Step.Wait, APPLE);
	Expect (83000, FETCH, Step.Retry, APPLE);
	route.Request (APPLE);
	Expect (83500, null, Step.Wait, APPLE);
	Expect (86000, FETCH, Step.GiveUp, null);
	Expect (89000, FETCH, Step.Publish, null);

	// A newer selection replaces the older one. Off cancels the outstanding retry.
	route.Wake ();
	route.Request (APPLE);
	Expect (91000, FETCH, Step.Select, APPLE);
	route.Request (FETCH);
	Expect (91010, APPLE, Step.Select, FETCH);
	route.Stop ();
	Expect (94000, APPLE, Step.Publish, null);
	route.Request (APPLE);
	Expect (95000, APPLE, Step.Publish, null);
	Expect (96000, FETCH, Step.Publish, null);
	route.Request (FETCH);
	Expect (97000, null, Step.Select, FETCH);
	Expect (107000, null, Step.GiveUp, null);
	Expect (110000, null, Step.Publish, null);
	route.Wake ();
	Expect (120000, FETCH, Step.Publish, null);
	route.Request (APPLE);
	Expect (120100, FETCH, Step.Select, APPLE);
	route.AlreadySelected (FETCH, 120200);
	Expect (123000, FETCH, Step.Publish, FETCH);
	Expect (126000, APPLE, Step.Select, FETCH);
	Expect (129100, FETCH, Step.Publish, null);
	route.Request (APPLE);
	route.AlreadySelected (FETCH, 130000);
	Expect (131000, APPLE, Step.Publish, null);
	Console.WriteLine ($"Passed {checks} webOS input checks including stale wake, no-op, missing feedback, retry limits, source change and Off.");
	}