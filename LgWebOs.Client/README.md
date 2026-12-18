# LG webOS Client

C# 10 library for LG televisions with a local webOS network-control interface. It targets `net10.0` and `net472`. It handles pairing and TLS certificate pins, HDMI discovery and routing, power, volume and mute, and Wake-on-LAN.

```csharp
using LgWebOs.Client;

using var tv = await TvProtocol.ConnectAsync("tv.example.net", 3001, pairingDirectory, cancellationToken);
var state = await tv.ReadFeedbackAsync(cancellationToken);
```

First connection requires approval on the television. Keep the pairing directory private. An application can supply its own `appName` when connecting.

Run the local simulated-TV checks with `dotnet run --project tests/LgWebOs.Client.Tests.csproj`.
`GetSoundOutputAsync` reads the active sound output. `SetSoundOutputAsync` accepts a webOS output mode such as `tv_speaker`, `external_arc`, or `external_optical`. Query the active output after requesting a change to confirm what the TV selected.
