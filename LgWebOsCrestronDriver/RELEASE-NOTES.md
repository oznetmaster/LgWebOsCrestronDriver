# LG webOS V2 0.1.0-beta.2

Beta.2 adds the reviewed driver copyright and dependency license notices inside the raw Crestron package, verified by the DevTools stage and verify commands. The new driver version is `0.1.000.0041`. It retains the beta.1 driver source, client snapshots, GUID, configuration and pairing format. Shared display orchestration and independently published client integration are still being reviewed separately. This build is validated offline. Earlier device observations below apply to previous builds.

**Requires Crestron Home OS 4.013.0179 Early Access or later.**

## Offline verification

The webOS protocol and display-queue regression suites passed, including pairing, address migration, HDMI and audio feedback, wake commands, queue cancellation, and volume and mute behavior. DevTools verified 15 merged library assemblies and the exact notice bytes. The shared public artifact guard passed.

## Previous beta evidence

Local driver build `0.1.000.0040` adds automatic address recovery for a paired TV on the local IPv4 subnet. For secure webOS, it looks up the configured TV MAC after repeated connection failures and verifies the saved certificate and registration key before retaining the new address. The existing pairing file remains tied to the configured host, so the discovered address survives a restart without changing Crestron Home configuration.

Crestron driver build `0.1.000.0025` adds a processor-side route lookup for systems where a live driver reload leaves Home’s native display command queue disposed. The lookup follows the current Home wiring through intermediate switches to the LG’s configured input. It uses the existing **Enable Room Command Workaround** setting and the installer’s SSH configuration for that processor.

The optional LG soundbar address sends volume and mute directly to compatible LG soundbars. Leave it blank to use the TV’s volume controls. The TV’s ARC or eARC configuration remains part of the normal Home routing setup.

Room Power uses the display’s **Standby for Room** action when it needs the workaround. Check that the action is assigned to the room’s **Media Zone Off** event. An update of the driver does not program room events. See [HELP.md](HELP.md) for configuration and testing.

## Early Access validation

The frozen .0040 package was exercised on the OzNeil development setup for paired-TV address rediscovery and retention of pairing. The handed-off source passed the local synthetic webOS and display command-queue checks, including certificate pinning, address migration and restart, dynamic HDMI and audio feedback, legacy fallback, Wake-on-LAN, queue cancellation, volume and mute. Earlier builds established wake, routing and volume/mute behavior separately. No new live tests were run for publication.


On Crestron Home OS `4.013.0179`, a same-instance live swap preserved an existing HDMI 2 route and did not restart the processor. The test processor’s native display queue was still disposed. The programmed standby action put the LG into standby, but the TV woke roughly 11 seconds later while the room still had no active video source. The trace contained no LG wake dispatch during that interval. This run did not establish sustained standby or that Apple TV selection woke the display.

On the same test system, Home rejected a new HDMI connection despite the driver exposing the TV’s HDMI nodes. The existing route, established on the earlier driver, remained usable after the swap.
