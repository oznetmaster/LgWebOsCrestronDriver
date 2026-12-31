# Install and verify LG webOS V2

We recommend rebooting the Crestron Home processor after reloading or swapping this driver in place. With **Enable Room Command Workaround** enabled and configured, you can load the driver live. Room power, HDMI routing, or feedback can still fail after a live load. Verify wake, input selection, and standby through the room controls. Reboot the processor if those checks fail.

**Set volume on power on** defaults to enabled. Turn it off to leave the previous level unchanged. Mute is independent. Enable both switches to wake muted with the level already set.

**Power on volume** sets the level once after a confirmed wake. It defaults to 12 on the 0–100 TV scale. For a configured LG soundbar the number is a native soundbar step, capped at its maximum. Connecting to an already running TV leaves its audio alone.

**Mute on power on** defaults to off. When enabled, the driver requests mute on wake and ignores the first discrete Unmute within eight seconds because Home can unmute during routing. Home sends the same command for manual Unmute, so use Toggle Mute for immediate manual control. Disabling the option does not send an unmute.

If you press Mute during startup, the driver also protects that request when the TV confirms a changed HDMI input. It ignores one discrete Unmute for up to 1.5 seconds after the confirmation, within the first nine seconds of power-on. Toggle Mute still works immediately.

1. Import the `.pkg` and update the existing native LG webOS display in Crestron Home. Keep the existing pairing and connections. For a new installation, configure the TV address and accept the pairing prompt on the TV.
2. Configure the HDMI sources and display paths in Home. For eARC, configure the TV’s ARC/eARC input and enter the optional LG soundbar address if the room should send volume and mute directly to it.
3. For a live V2 display driver update on Home 4.013.0179 Early Access, follow the verification procedure below. To enable the fallback for a live load, turn on **Enable Room Command Workaround** and enter the room and display IDs as `room-id/display-id`. Supply the processor SSH username, masked password and verified SHA-256 host-key fingerprint. A blank SSH host selects the processor’s primary IPv4 address.
4. If the room reports off while the TV stays on, add **Standby for Room** to that room’s **Media Zone Off** event. Verify the event after importing programming or replacing the display entry. This action uses the same workaround setting.
5. With the TV in standby, select a source through Home and verify that the TV wakes on the input configured for that source. Select a second available source and check its input. Press Room Power and verify the LG enters standby.

Use SSH credentials for the processor that runs this driver. Keep the processor password and TV pairing material out of public logs and release artifacts.

## Display feedback after a live update

On Crestron Home 4.013.0179 Early Access, we reproduced a failure after live replacement of a V2 display driver on an MC4-R, even when reloading the same build. Home can show the selected source while the TV stays off or remains on the wrong input. The TV may also respond through the optional workaround while Home still logs missing power feedback or a failed route. A later source availability change can expose the problem.

1. A processor reboot after the update is recommended. If you continue with a live load using **Enable Room Command Workaround**, check the room controls before returning the room to service. Schedule any reboot for a maintenance window because it interrupts all rooms on that processor.
2. When Home and the sources are ready after the live load or reboot, start with the TV in standby and select a source in Home. Verify picture and sound, switch to a different physical HDMI input, then use Room Off and verify standby.
3. If a control or feedback check fails after the live load, restart the processor and recheck. If diagnostics are available, check for fresh disposed display queue warnings and power or routing timeouts. Verify Home processed both audio and video routes. If failures continue, save timestamps, Home and driver versions and the affected device ID for support.

The room workaround can deliver controls while Home misses feedback. It cannot rebuild Home’s queue. We have not reproduced this display failure by updating Fetch alone. The effect of arbitrary sequences of other driver updates is unknown.

## Recovering after a TV address change

With secure webOS on port 3001, the driver uses the configured TV MAC to look for a new IPv4 address after repeated connection failures. It looks on the directly attached subnet and actively checks the last known /24 on larger networks. The TV must be reachable on that network. The existing Wake-on-LAN sequence runs when Home requests power or a route.

The driver verifies the saved webOS certificate before sending the existing pairing key to a new address. After successful registration with the same key, it remembers the verified address in the existing pairing record and tries it first on reconnect. Keep the configured TV address unchanged when relying on automatic recovery so the driver can find the original pairing record. Port 3000 continues to use the configured address.

## First wake after a restart

After the driver learns the TV’s HDMI inputs, it can accept a native wake request while the TV is asleep, even with **Enable Room Command Workaround** off. A ready display can still have unknown power. Selecting a source starts the wake. Restarting the driver alone does not turn the TV on.

For a new TV or changed endpoint, turn the TV on for pairing and input discovery first. If a wake times out, check the TV’s network wake setting, MAC address and broadcast address. If Home logs a disposed display queue after a driver swap, the command may never reach the driver. Follow the display feedback recovery procedure above.

## Automatic room recovery

The driver reads `UPTIME` and `PROGUPTIME` once over SSH when the configured controller starts. It saves the two start times for this display instance. A confirmed processor restart leaves the watcher and backup room actions dormant. A later driver reload in the same Home run activates them. Recovery also stays active on first installation, on a Home-only restart or when the check is inconclusive. A TV reconnect reuses the same decision. Turning the option off disables the lookup and the backup actions.

Read `roomQueueStatus` for the startup decision. The queue probe count `roomQueueChecks` stays at zero because the driver uses start times, independent of log retention. The decision cannot establish queue health. Only active recovery polls room selections. Bind **Wake for Room** and **Standby for Room** to the corresponding room events if you need backup power control.
