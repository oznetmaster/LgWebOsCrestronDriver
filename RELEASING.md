# LG webOS V2 beta releases

The first public beta, `0.1.0-beta.1`, uses the frozen .0040 package tested during development. Keep the source and exact package hash with the reviewed release record. The wrapper does not rebuild the driver. Include the client source snapshots used for the package, their attribution and the merged-dependency notices.

From the repository root with PowerShell 7 and the .NET 10 SDK:

```powershell
./LgWebOsCrestronDriver/Stage-BetaRelease.ps1 -PackageId CrestronHomeDriver.LG.WebOsTV -Version 0.1.0-beta.1 -RepositoryUrl https://github.com/oznetmaster/LgWebOsCrestronDriver -MinimumOsVersion 4.013.0179 -FrozenPackagePath C:/path/to/LgWebOsCrestronDriver.pkg -OutputDirectory artifacts/release-beta.1
./tools/Assert-PublicDriverArtifacts.ps1 -Path artifacts/release-beta.1
```

Verify the root README, loader manifest, package metadata, exact standalone and embedded payload hashes, the displayed firmware floor, and Driver Feed Installer prerelease visibility. Mark the GitHub release as a prerelease using tag `native-v2-v0.1.0-beta.1` at the reviewed source commit. Include the exact frozen package, NuGet wrapper, notes, help, license, attributions, and checksums.

Dispatch the **LgWebOsCrestronDriverV2** workflow from the default branch with the prerelease version, the full source commit, and `publish: false` to verify the public assets. When the following NuGet Trusted Publishing policy is active, rerun with `publish: true`.

| Setting | Value |
| --- | --- |
| Policy name | LgWebOsCrestronDriverV2 |
| Package owner | oznetmaster |
| Repository owner | oznetmaster |
| Repository | LgWebOsCrestronDriver |
| Workflow file | LgWebOsCrestronDriverV2.yml |
| Environment | Leave blank |
| Scope | Push new packages and package versions |
| Package glob pattern | CrestronHomeDriver.LG.WebOsTV |

The publisher checks the tag, release asset digests, wrapper metadata and embedded package hash before obtaining the short-lived NuGet credential. This procedure requires no developer publishing key.

The public artifact guard is copied from BuildAutomation's PublicDriverPackaging tooling, under the separate MIT license in `tools/LICENSE`. The prerelease verifier follows the published Apple TV V2 workflow.
