# LG webOS power and routing

The feedback transition table is the tuple switch in `WebOsPower.Sample`. `RequestWake`, `RequestOff`, `Tick` and `Disconnected` handle the other event types. The entry point is [Display.cs](Display.cs). Each session owns a [power state machine](WebOsPower.cs), a [bounded HDMI selector](WebOsInputSelection.cs) and an ordered command queue. The [session loop](Display.Session.cs) places at most one poll on that queue. The room watcher and native commands use the same queue. The TV I/O semaphore also covers teardown across sessions. Soundbar feedback has a separate I/O lock.

Use the debug log to follow power transitions and HDMI actions. A power line includes the old state, new state, reason and elapsed milliseconds for this session. A transition and a Home notification can have different times. In particular, the transient On on a cancelled wake is handled before normal feedback is published.

## Startup mute

[WebOsStartupMute](WebOsStartupMute.cs) tracks an explicit Mute during a requested wake. When a changed HDMI input is about to be published, it allows up to 1.5 seconds for Home's automatic Unmute and drops that command once. The window ends no later than nine seconds after On. The guard uses existing events and the session stopwatch. It adds no timer or poll. Toggle cancels it, and Off or a lost session clears it. Home does not identify the origin of a discrete Unmute, so a manual Unmute in that brief window can be consumed as well.

## Power transitions

The [power adapter](Display.Power.cs) executes the returned effect. Times below use the session stopwatch. [PowerTests.cs](tests/DisplayQueue/PowerTests.cs) replays timestamped inputs against the production transition logic without sleeping or connecting to a TV.

| Current state | Event or guard | Next state | Action |
| --- | --- | --- | --- |
| Starting | No first power sample | Starting | Allow a native wake with saved inputs for the same TV. Leave power unknown. |
| Starting, Unavailable, Off, Stopping | Explicit wake or accepted new route after cooldown | Waking | Send Wake-on-LAN. Arm startup audio. |
| Stopping, Off | Wake during the first 5 s after accepted standby | WakeQueued | Wait for a tick at or after the cooldown. Keep the queue available. |
| WakeQueued | Off before that tick | Stopping | Cancel the unsent wake and discard pending input and audio. |
| WakeQueued | Cooldown elapsed | Waking | Send one wake. |
| Waking | Still waiting at 8 s | Waking | Retry Wake-on-LAN once. |
| Waking | Off | CancelWake | Cancel pending input and audio. Suppress the retry. |
| CancelWake | Explicit wake | Waking | Continue the active wake window or start a new window if expired. |
| CancelWake | TV reports On | On, then Stopping if accepted | Send standby before applying startup audio or HDMI. |
| Waking, CancelWake | Wake deadline at 60 s | Unavailable or confirmed Off | Discard pending work and log timeout. A later explicit wake can retry. |
| Waking | TV reports On | On | Apply configured startup audio once and check the requested input. |
| On | Off command | On until acknowledged | Send standby. A refused command leaves power unconfirmed until feedback. |
| On | TV accepts standby | Stopping | Publish PoweringOff. Clear startup audio. |
| Stopping | Old socket reports On or unknown before 15 s | Stopping | Ignore stale feedback. Do not run startup audio. |
| Stopping | Off sample or socket closes | Off | Retain the known route. Allow a future explicit wake. |
| Stopping | Still connected at or after 15 s | On, Off or Unavailable | Reconcile with the actual sample unless the one startup retry below applies. |
| Stopping | TV reports On after 15 s and accepted standby within 15 s of the original wake | On, then Stopping if accepted | Retry standby once. A new wake request, a disconnect or a confirmed Off cancels the retry. A second failure surfaces as On. |
| On | Unexpected disconnect | Unavailable | Keep power unknown. Retain explicit wake readiness with validated inputs and pairing. A disconnect sends no wake. After wake expiry wait for power feedback or a new session. |
| Any | Pairing rejected | Rejected | Stop connection attempts for this session. |

The 5 s cooldown limits how soon a new request may wake the TV. The separate 15 s window covers the observed 8.7 s late On sample. It is a bounded policy, not a guarantee of shutdown. A standby acknowledgement alone cannot establish that the panel is dark. The startup retry applies only to the original connection. Ordinary shutdown after sustained use never triggers a delayed retry.

## Routing and audio

Each requested HDMI input has a 9 s observation window with at most two writes spaced by at least 2 s. A duplicate request for the same target leaves the retry budget intact. An early matching input can change while the LG starts. Confirm the foreground app before publishing a changed route. While HDMI is pending, publish confirmed power independently.

The [audio adapter](Display.Audio.cs) defers up to eight TV or soundbar audio requests while waking. Later requests beyond that bound are dropped. Off, wake expiry and session replacement prevent pending commands from reaching a subsequent wake. A normal poll waits 3 s between passes. Wake polling uses 750 ms. No extra timer runs for shutdown.

## Verification

Run `dotnet run -c Release --project LgWebOsCrestronDriver/tests/DisplayQueue` from the repository root. Run `dotnet run -c Release --project shared/CrestronHomeMediaCommon/LgCrestronDisplay.Common.Tests -f net472` and repeat for `net10.0`. Follow [HELP.md](HELP.md) for the Home processor reboot recommendation after live display driver replacement.

## Diagnosing an unexpected wake

Read the webOS display's `wakeHistory` property soon after an incident. It keeps the last 16 events in chronological order, timestamped in UTC to milliseconds. A separate ordered writer saves them per driver identity across reloads. This adds no polling. If a storage error appears, save a copy before reloading. Raw webOS messages, titles and credentials are excluded.

- Look for a request (`PowerOn`, `Toggle`, `WakeForRoom`, `MediaRoute` or `RoomRouteWatcher`), then check whether Wake-on-LAN was sent and when the TV reported On. A send alone cannot establish that the TV received it.
- `On without driver wake` means the state changed from Off to On without a pending driver wake. Check earlier records for an expired attempt. The cause could be outside the driver. This observation cannot identify the sender.
- `On at initial observation` and `On after uncertain state` distinguish a first sample or reconnection from a known Off-to-On transition.
- `input=none` means no recognised HDMI input accompanied that event. The input at first On feedback can differ from the eventual route. Compare with the room log after startup.
- Standby acceptance, inferred Off after disconnect and explicit Off feedback are separate observations.
