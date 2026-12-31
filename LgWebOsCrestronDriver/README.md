# LG webOS for Crestron Home

**Early Access beta 0.3.0-beta.1 (requires Crestron Home OS 4.013.0179 Early Access or later).** The driver is a native V2 display for Crestron Home. The driver package version is `0.1.000.0065`. Use a compatible Early Access processor and check the wake, input, volume, mute and standby functions on your LG model after upgrading.

The adapter uses the published LG webOS and soundbar clients and shares display routing, power and command sequencing with the LG RS-232 driver.

Run the build and exact package verification from the root using the release instructions in [RELEASING.md](../RELEASING.md).

Add the external outputs used by the installation in the connection settings. For HDMI ARC or eARC, enter the number printed beside the TV jack. For an optical connection, turn on **Enable optical audio output**. The driver reports the active audio output alongside the selected HDMI video input.

Enter **LG soundbar IP address or hostname** to send room volume and mute directly to a compatible LG soundbar. Room feedback comes from that soundbar. An empty address uses the TV volume controls. Use the TV’s SIMPLINK power sync for power over the HDMI cable.

## Room routing fallback

**Enable Room Command Workaround** defaults to on. With the option enabled, the driver can handle the programmed wake and standby actions and look up the current route over SSH. Enter the Home room and display IDs in **Home room/display path** using `room-id/display-id` format. Find those installation-specific IDs with DevTools. A blank path leaves the SSH lookup inactive. Turn the option off after verifying that your version of Crestron Home delivers native display commands after a live driver update.

Enter the processor's SSH username, masked password, and verified SHA-256 host-key fingerprint. A blank **Processor SSH Host** uses the processor’s primary IPv4 address. The driver runs the lookup on the processor itself. The SSH session uses the same fixed Home console transport established by the Kasa/Tapo driver. Its media queries read the currently selected video source and the current wiring graph.

The driver gives native routing two seconds after a source change. It resolves the input from the current Home wiring, then confirms the source is still selected before applying the route. Home continues to route intermediate switches. Remove any old source-change rules that assign HDMI numbers for this display. In the room’s **Media Zone Off** event, add the display’s **Standby for Room** action if native Room Power leaves the TV on. Keep the workaround enabled for that action. We recommend rebooting the Crestron Home processor after reloading or swapping this driver in place. With **Enable Room Command Workaround** enabled and configured, you can load the driver live. Room power, HDMI routing, or feedback can still fail after a live load. Verify wake, input selection, and standby through the room controls. Reboot the processor if those checks fail.

## License and credits

Copyright (c) 2026 Neil Colvin. This driver uses the MIT License with the Commons Clause and the system-integration exception described in [LICENSE](LICENSE). The build uses the Crestron Drivers SDK under its own terms. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) and [ATTRIBUTIONS.md](ATTRIBUTIONS.md) for bundled dependencies and protocol credits.

With **Enable Room Command Workaround** on and the room and SSH settings configured, the driver reads the processor and Home start times once per controller instance. After a confirmed processor reboot it leaves recovery dormant. A live reload, a Home-only restart or uncertain startup history keeps recovery active. The saved switch stays on. See [HELP.md](HELP.md) for status and setup.
