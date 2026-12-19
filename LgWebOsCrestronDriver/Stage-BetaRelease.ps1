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
$delivery = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../crestron-driver-package.json') -Raw | ConvertFrom-Json
if ($delivery.packageId -cne $PackageId -or $delivery.packageVersion -cne $Version -or $delivery.minimumCrestronHomeOsVersion -cne $MinimumOsVersion) { throw 'Release arguments differ from the reviewed delivery manifest.' }
$verifiedSha = $delivery.payloadSha256
$payload = (Resolve-Path -LiteralPath $FrozenPackagePath).Path
if ((Get-FileHash -LiteralPath $payload).Hash -ine $verifiedSha) { throw 'The verified display package changed.' }
$archive = [IO.Compression.ZipFile]::OpenRead($payload)
try {
    $entry = $archive.GetEntry('LgWebOsCrestronDriver.dat')
    if ($null -eq $entry) { throw 'The display package has no driver manifest.' }
    $notice = $archive.GetEntry('THIRD-PARTY-NOTICES.txt')
    if (!$notice) { throw 'Raw display package has no reviewed dependency notice.' }
    $stream = $notice.Open()
    try { $noticeHash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
    if ($noticeHash -ine (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt')).Hash) { throw 'Wrapper notices differ from the raw display package.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $driver = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
} finally { $archive.Dispose() }
if ($driver.driverId -ne 'a9381950-129d-47a7-8602-2b8a52ac947b' -or
    $driver.driverVersion -ne $delivery.driverVersion -or $driver.deviceType -ne 'Flat Panel Display') {
    throw 'The manifest does not identify the expected LG display driver.'
}

$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$docs = 'README.md', 'HELP.md', 'RELEASE-NOTES.md', 'LICENSE', 'ATTRIBUTIONS.md', 'THIRD-PARTY-NOTICES.txt'
Copy-Item -LiteralPath $payload -Destination $out
foreach ($doc in $docs) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $doc) -Destination $out }
$deliveryName = 'crestron-driver-package.json'
[ordered]@{
    standardVersion = '1.0'; packageType = 'CrestronHomeDriver'; driverPlatform = 'Crestron Home'
    payloadType = 'pkg'; payloadFile = $packageName; containsManagedDllPayload = $false
    packageId = $PackageId; packageVersion = $Version; displayName = 'LG webOS V2'
    vendor = $driver.manufacturer; driverCategory = $driver.deviceType; releaseChannel = 'beta'
    minimumCrestronHomeOsVersion = $MinimumOsVersion; minimumCrestronHomeOsChannel = 'Early Access'
    driverModel = $driver.baseModel; driverId = $driver.driverId; driverVersion = $driver.driverVersion
    payloadSha256 = $verifiedSha
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out $deliveryName) -Encoding utf8NoBOM

Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../CHANGELOG.md') -Destination $out
$files = @($packageName) + $docs + $deliveryName + 'CHANGELOG.md'
$fileEntries = $files | ForEach-Object { "    <file src=`"$_`" target=`"$_`" />" }
$url = [Security.SecurityElement]::Escape($RepositoryUrl.AbsoluteUri.TrimEnd('/'))
$nuspec = @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$PackageId</id><version>$Version</version><title>LG webOS V2</title><authors>Neil Colvin</authors>
    <license type="file">LICENSE</license><readme>README.md</readme>
    <projectUrl>$url</projectUrl><repository type="git" url="$url" />
    <description>Early Access beta native LG webOS display driver for Crestron Home.</description>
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

