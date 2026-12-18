// Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.

namespace LgWebOsCrestronDriver;

internal sealed class DisplayCommandQueue (CancellationToken lifetime, Action<Exception> reportError)
	{
	private readonly Queue<(Func<Task> Execute, TaskCompletionSource<bool> Completion)> _pending = new ();
	private bool _running;

	internal Task Enqueue (Func<Task> execute)
		{
		lock (_pending)
			{
			if (lifetime.IsCancellationRequested) return Task.FromCanceled (lifetime);
			var completion = new TaskCompletionSource<bool> (TaskCreationOptions.RunContinuationsAsynchronously);
			_pending.Enqueue ((execute, completion));
			if (!_running)
				{
				_running = true;
				_ = Task.Run (DrainAsync);
				}
			return completion.Task;
			}
		}

	private async Task DrainAsync ()
		{
		while (true)
			{
			(Func<Task> Execute, TaskCompletionSource<bool> Completion) command;
			lock (_pending)
				{
				if (_pending.Count == 0)
					{
					_running = false;
					return;
					}
				command = _pending.Dequeue ();
				}
			try
				{
				lifetime.ThrowIfCancellationRequested ();
				await command.Execute ().ConfigureAwait (false);
				lifetime.ThrowIfCancellationRequested ();
				command.Completion.SetResult (true);
				}
			catch (Exception) when (lifetime.IsCancellationRequested)
				{
				command.Completion.SetCanceled ();
				}
			catch (Exception error)
				{
				reportError (error);
				command.Completion.SetResult (false);
				}
			}
		}
	}
