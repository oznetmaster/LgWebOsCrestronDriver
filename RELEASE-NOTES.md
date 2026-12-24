# LG webOS V2 0.2.0-beta.1

LG webOS V2 0.2.0-beta.1 contains Crestron driver build `0.1.000.0059`. Requires Crestron Home 4.013.0179 Early Access or later with Crestron Drivers SDK 30 support.

We recommend rebooting the Crestron Home processor after reloading or swapping this driver in place. With **Enable Room Command Workaround** enabled and configured, you can load the driver live. Room power, HDMI routing, or feedback can still fail after a live load. Verify wake, input selection, and standby through the room controls. Reboot the processor if those checks fail.

- Adds confirmed power-on audio settings. Startup volume is set to 12 by default. Mute on power-on is off by default.
- Shares display routing, power and command sequencing with the LG RS-232 driver.
- Uses the published LgWebOsClient and LgSoundbarClient 1.0.2 packages.

An earlier webOS build was used for physical mains recovery and standby. This package was rebuilt and checked offline.
