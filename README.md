# LG webOS V2 Driver for Crestron Home

## Current beta

LG webOS V2 0.3.0-beta.1 contains Crestron driver build `0.1.000.0065`. Requires Crestron Home 4.013.0179 Early Access or later with Crestron Drivers SDK 30 support.

We recommend rebooting the Crestron Home processor after reloading or swapping this driver in place. With **Enable Room Command Workaround** enabled and configured, you can load the driver live. Room power, HDMI routing, or feedback can still fail after a live load. Verify wake, input selection, and standby through the room controls. Reboot the processor if those checks fail.

Clone with `git clone --recurse-submodules`. In an existing checkout, run `git submodule update --init --recursive`. The checkout pins CrestronHomeMediaCommon at `shared/CrestronHomeMediaCommon`.

This native Entity V2 flat-panel display driver uses the LG webOS network protocol for TV power, HDMI selection, volume, mute and feedback. It supports Wake-on-LAN, paired-TV address rediscovery, and optional compatible LG soundbar volume and mute control.

## Install

- [GitHub prerelease](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/tag/native-v2-v0.3.0-beta.1)
- [Standalone driver package](https://github.com/oznetmaster/LgWebOsCrestronDriver/releases/download/native-v2-v0.3.0-beta.1/LgWebOsCrestronDriver.pkg)
- [NuGet prerelease](https://www.nuget.org/packages/CrestronHomeDriver.LG.WebOsTV/0.3.0-beta.1)
- [Setup and troubleshooting](LgWebOsCrestronDriver/HELP.md)

Use [Crestron Home Driver Feed Installer 1.1.0](https://github.com/oznetmaster/Crestron-Home-Driver-Feed-Installer/releases/tag/v1.1.0) or later, enable **Include prerelease**, and search for `CrestronHomeDriver.LG.WebOsTV`. The prerelease wrapper can also be downloaded from GitHub into a local feed folder.

The current Home Early Access runtime has known room-command limitations after a live native V2 driver reload. See the [room routing fallback](LgWebOsCrestronDriver/README.md#room-routing-fallback), [changelog](CHANGELOG.md) and [release notes](LgWebOsCrestronDriver/RELEASE-NOTES.md) before using the beta. Verify the required functions on the target TV and Home firmware. The read-only `wakeHistory` property retains the last 16 power and wake observations for diagnosis. See the [state machine](LgWebOsCrestronDriver/STATE-MACHINE.md#diagnosing-an-unexpected-wake).

## Source

The driver uses the .NET Framework 4.7.2 builds of [LgWebOsClient](https://github.com/oznetmaster/LgWebOsClient) and [LgSoundbarClient](https://github.com/oznetmaster/LgSoundbarClient), pinned to NuGet 1.1.0-standby.1 and 1.0.2 respectively. Its C# 14 adapter uses Crestron Drivers SDK 30.

Build with the .NET 10 SDK, the .NET Framework 4.7.2 targeting pack and the [documented packaging tools](LgWebOsCrestronDriver/README.md). See [RELEASING.md](RELEASING.md) for the frozen payload procedure.

Copyright (c) 2026 Neil Colvin. Licensed under the [MIT License with Commons Clause](LICENSE), with the system integration exception. See [attributions](ATTRIBUTIONS.md) and [third-party notices](THIRD-PARTY-NOTICES.txt). LG, webOS and Crestron are names of their respective owners. This is an independent integration.
