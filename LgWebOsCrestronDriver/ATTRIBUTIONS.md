# Attributions

- LG display drivers and the shared display component are copyright (c) 2026 Neil Colvin. The independent LG webOS and soundbar clients are MIT-licensed, published as [LgWebOsClient](https://github.com/oznetmaster/LgWebOsClient/tree/v1.0.2) and [LgSoundbarClient](https://github.com/oznetmaster/LgSoundbarClient/tree/v1.0.2).
- The optional soundbar integration interoperates with LG’s local speaker protocol. [python-temescal](https://github.com/mjg59/python-temescal) documents another implementation of that protocol and is a protocol reference for this integration.
- The processor SSH transport uses the Mono-compatible SSH.NET dependency maintained for the [Kasa/Tapo driver](https://github.com/oznetmaster/KasaTapoCrestronDriver/tree/master/lib/Renci.SshNet). The [patched source](https://github.com/oznetmaster/SSH.NET/tree/copilot/mono-crestron-fixes) and original license remain available.
- The driver builds against the Crestron Drivers SDK. Crestron Home provides the platform runtime. LG, webOS and Crestron are names of their respective owners.

See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for the licenses covering merged dependencies.

The development package incorporates the exact 1.0.2 client packages. Their licenses and dependency notices are retained in [licenses](../licenses).
