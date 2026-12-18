// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

await VerifyOrderingAsync ();
await VerifyCancellationAsync ();
Console.WriteLine ("Display command queue ordering, failure recovery and session cancellation passed.");
VerifySoundbarVolumeJog ();
Console.WriteLine ("Soundbar volume jog, repeated requests and absolute volume passed.");
VerifyRoomRoutingSelection ();
Console.WriteLine ("Room routing keeps unresolved selections pending and avoids duplicate wake dispatch.");
await VerifySoundbarMuteRetryAsync ();
Console.WriteLine ("Mute retries until confirmation and stops when the request is superseded.");

static async Task VerifySoundbarMuteRetryAsync ()
	{
	int attempts = 0;
	var confirmed = await LgWebOsCrestronDriver.SoundbarMuteRetry.RunAsync (() => attempts < 5,
		() => Task.FromResult (++attempts == 3), TimeSpan.Zero, CancellationToken.None);
	if (!confirmed || attempts != 3) throw new InvalidOperationException ("An unconfirmed mute request was not retried.");

	attempts = 0;
	confirmed = await LgWebOsCrestronDriver.SoundbarMuteRetry.RunAsync (() => attempts == 0,
		() => { attempts++; return Task.FromResult (false); }, TimeSpan.Zero, CancellationToken.None);
	if (confirmed || attempts != 1) throw new InvalidOperationException ("A superseded mute request was retried.");
	}

static void VerifyRoomRoutingSelection ()
	{
	var selection = new LgWebOsCrestronDriver.RoomRoutingSelection ();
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
	var awake = new LgWebOsCrestronDriver.RoomRoutingSelection ();
	if (awake.Observe (52161) || !awake.Observe (52161, true) || !awake.InitialRoute)
		throw new InvalidOperationException ("An awake display must reconcile its first Home route.");
	awake.Confirm (52161);
	if (awake.Observe (52161, true) || !awake.Observe (52194) || awake.InitialRoute)
		throw new InvalidOperationException ("A startup route must run once and yield to later source selections.");

	void Expect (int source, bool pending, bool? displayAwake = null)
		{
		if (selection.Observe (source, displayAwake) != pending)
			throw new InvalidOperationException ($"Expected pending={pending} for Home source {source}.");
		}
	}

static void VerifySoundbarVolumeJog ()
	{
	var control = new LgWebOsCrestronDriver.SoundbarVolumeCommands ();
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
		if (expected != actual) throw new InvalidOperationException ($"Volume {request} from {volume}/{maximum} yielded {actual}, expected {expected}.");
		}
	}

static async Task VerifyOrderingAsync ()
	{
	var order = new List<string> ();
	var failures = new List<Exception> ();
	var queue = new LgWebOsCrestronDriver.DisplayCommandQueue (CancellationToken.None, failures.Add);
	var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	var wake = queue.Enqueue (async () =>
		{
		order.Add ("wake dispatched");
		started.SetResult ();
		await ready.Task;
		order.Add ("wake completed");
		});
	await started.Task.WaitAsync (TimeSpan.FromSeconds (2));
	var route = queue.Enqueue (() => Record ("route"));
	var error = queue.Enqueue (() => throw new IOException ("Simulated device command failure."));
	var volume = queue.Enqueue (() => Record ("volume"));
	var mute = queue.Enqueue (() => Record ("mute"));
	var standby = queue.Enqueue (() => Record ("standby"));
	if (route.IsCompleted || standby.IsCompleted)
		throw new InvalidOperationException ("A command advanced while wake was still running.");
	ready.SetResult ();
	await Task.WhenAll (wake, route, error, volume, mute, standby).WaitAsync (TimeSpan.FromSeconds (2));
	if (!order.SequenceEqual (["wake dispatched", "wake completed", "route", "volume", "mute", "standby"]) ||
		failures.Count != 1 || failures[0] is not IOException)
		throw new InvalidOperationException ("The queue changed command order or failed to recover from a command error.");

	Task Record (string command)
		{
		order.Add (command);
		return Task.CompletedTask;
		}
	}

static async Task VerifyCancellationAsync ()
	{
	using var lifetime = new CancellationTokenSource ();
	var oldQueue = new LgWebOsCrestronDriver.DisplayCommandQueue (lifetime.Token, _ => throw new InvalidOperationException ());
	var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
	var active = oldQueue.Enqueue (async () =>
		{
		started.SetResult ();
		await Task.Delay (Timeout.Infinite, lifetime.Token);
		});
	await started.Task.WaitAsync (TimeSpan.FromSeconds (2));
	bool staleCommandRan = false;
	var pending = oldQueue.Enqueue (() =>
		{
		staleCommandRan = true;
		return Task.CompletedTask;
		});
	lifetime.Cancel ();
	try { await Task.WhenAll (active, pending).WaitAsync (TimeSpan.FromSeconds (2)); }
	catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
	if (staleCommandRan || !active.IsCanceled || !pending.IsCanceled)
		throw new InvalidOperationException ("An unloaded session ran pending work.");
	}
