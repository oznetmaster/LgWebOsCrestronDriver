# LG webOS V2 0.2.0-beta.1

LG webOS V2 0.2.0-beta.1 contains Crestron driver build `0.1.000.0059`. Requires Crestron Home 4.013.0179 Early Access or later with Crestron Drivers SDK 30 support.

After reloading or swapping this driver in place, reboot the Crestron Home processor. The room's power and routing bindings can retain a disposed queue after a live reload, even when the driver reports ready and its room-command workaround is enabled.

- Adds confirmed power-on audio settings. Startup volume is set to 12 by default. Mute on power-on is off by default.
- Shares display routing, power and command sequencing with the LG RS-232 driver.
- Uses the published LgWebOsClient and LgSoundbarClient 1.0.2 packages.

An earlier webOS build was used for physical mains recovery and standby. This package was rebuilt and checked offline.
