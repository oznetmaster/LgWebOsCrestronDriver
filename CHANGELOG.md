# Changelog

## [0.3.0-beta.1](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/tag/native-v2-v0.3.0-beta.1)

- Add the read-only `wakeHistory` property with the last 16 wake and power observations, saved across driver reloads.
- Improve explicit wake recovery after a lost connection and preserve uncertain standby and power feedback.
- Determine room recovery from processor and Home startup times once per controller, without continuous startup log probing.
- Improve power and partial audio feedback using LgWebOsClient 1.1.0-standby.1. Keep LgSoundbarClient 1.0.2.
- Promote the original qualified driver package `0.1.000.0065` with its exact merged-dependency notices.

## 0.2.0-beta.1

- Adds confirmed power-on audio settings. Startup volume is set to 12 by default. Mute on power-on is off by default.
- Shares display routing, power and command sequencing with the LG RS-232 driver.
- Uses the published LgWebOsClient and LgSoundbarClient 1.0.2 packages.

## [0.1.0-beta.2](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/tag/native-v2-v0.1.0-beta.2)

- Embed reviewed copyright and exact merged-dependency notices in the raw driver package and verify the bytes against the merge inputs.
- Driver build `0.1.000.0041`, using the original beta.1 webOS and soundbar source snapshots.

## [0.1.0-beta.1](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/tag/native-v2-v0.1.0-beta.1)

- First public Early Access release, frozen driver build `0.1.000.0040`.
- Local webOS control, HDMI routing, volume and mute feedback, and Wake-on-LAN.
- Optional direct LG soundbar volume and mute, room command fallback, and paired TV address rediscovery.

See [release notes](LgWebOsCrestronDriver/RELEASE-NOTES.md) for the observed validation and limitations.
