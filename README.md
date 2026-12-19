# LG webOS V2 Driver for Crestron Home

**Early Access beta 0.1.0-beta.2** · Driver build `0.1.000.0041` · Requires Crestron Home OS **4.013.0179 Early Access or later**.

This native Entity V2 flat-panel display driver uses the LG webOS network protocol for TV power, HDMI selection, volume, mute and feedback. It supports Wake-on-LAN, paired-TV address rediscovery, and optional compatible LG soundbar volume and mute control.

## Install

- [GitHub prerelease](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/tag/native-v2-v0.1.0-beta.2)
- [Standalone driver package](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/download/native-v2-v0.1.0-beta.2/LgWebOsCrestronDriver.pkg)
- [NuGet prerelease](https://www.nuget.org/packages/CrestronHomeDriver.LG.WebOsTV/0.1.0-beta.2)
- [Setup and troubleshooting](LgWebOsCrestronDriver/HELP.md)

Use [Crestron Home Driver Feed Installer 1.1.0](https://github.com/oznetmaster/Crestron-Home-Driver-Feed-Installer/releases/tag/v1.1.0) or later, enable **Include prerelease**, and search for `CrestronHomeDriver.LG.WebOsTV`. The prerelease wrapper can also be downloaded from GitHub into a local feed folder.

The current Home Early Access runtime has known room-command limitations after a live native V2 driver reload. See the [room routing fallback](LgWebOsCrestronDriver/README.md#room-routing-fallback) and [release notes](LgWebOsCrestronDriver/RELEASE-NOTES.md) before using the beta. Verify the required functions on the target TV and Home firmware.

## Source

The driver references the included `LgWebOs.Client` and `LgSoundbar.Client` source snapshots. They use C# 10, target .NET 10 and .NET Framework 4.7.2, and use DataContract serialization. The Crestron adapter uses C# 14 and the `net472` build. The SDK 30 package declares minimum driver SDK 29, consistent with the verified Early Access payload.

Build with the .NET 10 SDK, the .NET Framework 4.7.2 targeting pack and the [documented packaging tools](LgWebOsCrestronDriver/README.md). See [RELEASING.md](RELEASING.md) for the frozen payload procedure.

Copyright (c) 2026 Neil Colvin. Licensed under the [MIT License with Commons Clause](LICENSE), with the system integration exception. See [attributions](ATTRIBUTIONS.md) and [third-party notices](THIRD-PARTY-NOTICES.txt). LG, webOS and Crestron are names of their respective owners. This is an independent integration.
