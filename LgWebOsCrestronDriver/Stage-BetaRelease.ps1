# Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')][string]$PackageId,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+-beta\.[1-9]\d*$')][string]$Version,
    [Parameter(Mandatory)][uri]$RepositoryUrl,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d{4}$')][string]$MinimumOsVersion,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$FrozenPackagePath = (Join-Path $PSScriptRoot '../frozen/LgWebOsCrestronDriver.pkg')
)

$ErrorActionPreference = 'Stop'
if ($RepositoryUrl.Scheme -ne 'https' -or $RepositoryUrl.Host -ne 'github.com' -or $RepositoryUrl.UserInfo) {
    throw 'Provide the verified HTTPS GitHub repository URL.'
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a new staging directory.' }

$packageName = 'LgWebOsCrestronDriver.pkg'
$root = Split-Path $PSScriptRoot -Parent
$deliveryName = 'crestron-driver-package.json'
$deliveryFile = Join-Path $root $deliveryName
$delivery = Get-Content -LiteralPath $deliveryFile -Raw | ConvertFrom-Json
if ($delivery.packageId -cne $PackageId -or $delivery.packageVersion -cne $Version -or
    $delivery.releaseChannel -cne 'beta' -or $delivery.payloadFile -cne $packageName -or
    $delivery.minimumCrestronHomeOsVersion -cne $MinimumOsVersion) {
    throw 'The delivery manifest does not match the requested prerelease.'
}
& (Join-Path $root 'tools/Assert-PublicDistributionVersion.ps1') -RegisterPath (Join-Path $root 'driver-distributions.json') -DriverVersion $delivery.driverVersion
$verifiedSha = $delivery.payloadSha256
$payload = (Resolve-Path -LiteralPath $FrozenPackagePath).Path
if ((Get-FileHash -LiteralPath $payload).Hash -ine $verifiedSha) { throw 'The verified display package changed.' }
$archive = [IO.Compression.ZipFile]::OpenRead($payload)
try {
    $entry = $archive.GetEntry('LgWebOsCrestronDriver.dat')
    if ($null -eq $entry) { throw 'The display package has no driver manifest.' }
    $noticeEntries = @($archive.Entries | Where-Object FullName -CEQ 'THIRD-PARTY-NOTICES.txt')
    if ($noticeEntries.Count -ne 1) { throw 'The package must contain one root dependency notice.' }
    $stream = $noticeEntries[0].Open()
    try { $noticeHash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
    if ($noticeHash -ine $delivery.noticesSha256 -or
        (Get-FileHash -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt')).Hash -ine $noticeHash) {
        throw 'The checked package notices differ from the release documentation.'
    }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $driver = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
} finally { $archive.Dispose() }
if ($driver.driverId -ine $delivery.driverId -or $driver.baseModel -cne $delivery.driverModel -or
    $driver.driverVersion -cne $delivery.driverVersion -or $driver.deviceType -cne $delivery.driverCategory -or
    $driver.sdkVersion -cne '30.0000.0000') {
    throw 'The manifest does not identify the expected LG display driver.'
}

$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$docs = 'README.md', 'HELP.md', 'RELEASE-NOTES.md', 'LICENSE', 'ATTRIBUTIONS.md', 'THIRD-PARTY-NOTICES.txt', 'CHANGELOG.md', 'RELEASING.md'
Copy-Item -LiteralPath $payload -Destination $out
foreach ($doc in $docs) { Copy-Item -LiteralPath (Join-Path $root $doc) -Destination $out }
Copy-Item -LiteralPath $deliveryFile -Destination $out

$files = @($packageName) + $docs + $deliveryName
$fileEntries = $files | ForEach-Object { "    <file src=`"$_`" target=`"$_`" />" }
$url = [Security.SecurityElement]::Escape($RepositoryUrl.AbsoluteUri.TrimEnd('/'))
$nuspec = @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$PackageId</id><version>$Version</version><title>LG webOS V2</title><authors>Neil Colvin</authors><copyright>Copyright (c) 2026 Neil Colvin</copyright>
    <license type="file">LICENSE</license><readme>README.md</readme>
    <projectUrl>$url</projectUrl><repository type="git" url="$url" />
    <description>Native LG webOS display driver for Crestron Home $MinimumOsVersion Early Access or later with SDK 30 support.</description>
    <releaseNotes>Driver $($driver.driverVersion). See RELEASE-NOTES.md and HELP.md.</releaseNotes>
    <tags>crestron crestron-home driver pkg lg webos display beta</tags>
    <packageTypes><packageType name="CrestronHomeDriver" /></packageTypes>
  </metadata>
  <files>
$($fileEntries -join "`n")
  </files>
</package>
"@
$specPath = Join-Path $out "$PackageId.nuspec"
Set-Content -LiteralPath $specPath -Value $nuspec -Encoding utf8NoBOM
dotnet pack $specPath --output $out
if ($LASTEXITCODE -ne 0) { throw 'NuGet package staging failed.' }

$nupkg = Join-Path $out "$PackageId.$Version.nupkg"
$zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
try {
    foreach ($file in $files) {
        $entry = $zip.GetEntry($file)
        if ($null -eq $entry) { throw "NuGet is missing $file." }
        $stream = $entry.Open()
        try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($hash -ne (Get-FileHash -LiteralPath (Join-Path $out $file)).Hash) {
            throw "NuGet contains different bytes for $file."
        }
    }
} finally { $zip.Dispose() }

$pathList = $files | ForEach-Object { Join-Path $out $_ }
$releaseZip = Join-Path $out "LgWebOsCrestronDriver-$Version.zip"
Compress-Archive -LiteralPath $pathList -DestinationPath $releaseZip
Get-FileHash -LiteralPath ($pathList + $nupkg + $releaseZip) | ForEach-Object {
    $_.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_.Path)
} | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding utf8NoBOM

