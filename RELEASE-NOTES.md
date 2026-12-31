# LG webOS V2 0.3.0-beta.1

LG webOS V2 0.3.0-beta.1 contains Crestron driver build `0.1.000.0065`. Requires Crestron Home 4.013.0179 Early Access or later with Crestron Drivers SDK 30 support.

**Read online:** [README](https://github.com/oznetmaster/LgWebOsCrestronDriver/blob/native-v2-v0.3.0-beta.1/README.md) · [Changelog](https://github.com/oznetmaster/LgWebOsCrestronDriver/blob/native-v2-v0.3.0-beta.1/CHANGELOG.md) · [Setup and troubleshooting](https://github.com/oznetmaster/LgWebOsCrestronDriver/blob/native-v2-v0.3.0-beta.1/HELP.md)

We recommend rebooting the Crestron Home processor after reloading or swapping this driver in place. With **Enable Room Command Workaround** enabled and configured, you can load the driver live. Room power, HDMI routing, or feedback can still fail after a live load. Verify wake, input selection, and standby through the room controls. Reboot the processor if those checks fail.

- Adds a read-only `wakeHistory` property to retain the latest 16 timestamped wake and power observations across driver reloads. A wake record does not identify the cause of an unsolicited power transition.
- Improves the handling of explicit wake requests after an unexpected disconnect, ambiguous standby states and partial TV audio feedback.
- Uses startup timestamps to determine whether the optional room recovery should remain active after a processor reboot or driver reload.
- Pins LgWebOsClient 1.1.0-standby.1 and LgSoundbarClient 1.0.2. The original webOS client DLLs are preserved and the client release documents their verified source provenance.

The identical frozen driver was installed and tested on both designated Crestron Home processors. Independent workstation checks verified the client and driver source against their original build symbols, passed the client regression tests on both target frameworks and built the archived driver with zero warnings or errors. Shared display and power regression checks passed. The released raw package and merged notices match the qualified bytes exactly.

Raw package SHA-256 `0c84798b2f30a21dd69bc5594ce7aa7f4ae673277a876427e619338b032b920b`.
