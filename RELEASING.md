# LG webOS V2 beta releases

Beta.2 uses driver build .0041 and the original beta.1 source snapshots. Build the raw package using `LgWebOsCrestronDriver/Build-Package.ps1` with SDK 30.0.9 ManifestUtil, ILRepack 2.0.45 and the reviewed compatibility script. The script uses DevTools to stage and verify the dependency notices against the actual merge list. Retain the stage receipt, packaged notice report, and exact package hash. The wrapper uses those verified bytes. Previous live evidence applies to .0040; .0041 has offline checks.

From the repository root with PowerShell 7 and the .NET 10 SDK:

```powershell
./LgWebOsCrestronDriver/Stage-BetaRelease.ps1 -PackageId CrestronHomeDriver.LG.WebOsTV -Version 0.1.0-beta.2 -RepositoryUrl https://github.com/oznetmaster/LgWebOsCrestronDriver -MinimumOsVersion 4.013.0179 -FrozenPackagePath C:/path/to/LgWebOsCrestronDriver.pkg -OutputDirectory artifacts/release-beta.2
./tools/Assert-PublicDriverArtifacts.ps1 -Path artifacts/release-beta.2
```

Verify the root README, loader manifest, package metadata, exact standalone and embedded payload hashes, the displayed firmware floor, and Driver Feed Installer prerelease visibility. Mark the GitHub release as a prerelease using tag `native-v2-v0.1.0-beta.2` at the reviewed source commit. Include the exact frozen package, NuGet wrapper, notes, help, license, attributions, and checksums.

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
