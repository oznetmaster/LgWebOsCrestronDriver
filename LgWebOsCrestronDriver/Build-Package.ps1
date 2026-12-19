# Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.
[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $ManifestUtilPath,
	[Parameter(Mandatory)][string] $ILRepackPath,
	[Parameter(Mandatory)][string] $CompatibilityScript,
	[string] $CecilPath,
    [string] $NoticeConsolePath,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$manifestUtility = (Resolve-Path -LiteralPath $ManifestUtilPath).Path
$repack = (Resolve-Path -LiteralPath $ILRepackPath).Path
$assembly = 'LgWebOsCrestronDriver'
$project = if (Test-Path (Join-Path $PSScriptRoot "$assembly.csproj")) { $PSScriptRoot } else { Join-Path $PSScriptRoot $assembly }
$definition = Get-Content -LiteralPath (Join-Path $project "$assembly.json") -Raw | ConvertFrom-Json
$version = $definition.GeneralInformation.DriverVersion

dotnet build (Join-Path $project "$assembly.csproj") -c Release --no-restore
if ($LASTEXITCODE) { throw 'The driver did not build.' }

$bin = Join-Path $project 'bin/Release/net472'
$framework = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.7.2'
$mergedDirectory = (New-Item -ItemType Directory -Path (Join-Path $bin 'merged') -Force).FullName
$merged = Join-Path $mergedDirectory "$assembly.dll"
$dependencies = Get-ChildItem -LiteralPath $bin -Filter '*.dll' | Where-Object {
	$_.Name -ne "$assembly.dll" -and $_.Name -notmatch '^(Crestron\.|CrestronCertifiedDriverResourcesLibrary\.|RAD|SimplSharp|Ir)'
} | Select-Object -ExpandProperty FullName
$input = Join-Path $bin "$assembly.dll"
$list = Join-Path $bin 'merge_inputs.txt'
[IO.File]::WriteAllLines($list, [string[]](@($input) + @($dependencies)))
& $repack /internalize "/lib:$bin" "/lib:$framework" "/out:$merged" (Join-Path $bin "$assembly.dll") @dependencies
if ($LASTEXITCODE) { throw 'The client and driver could not be merged for Crestron deployment.' }
$patchedDirectory = (New-Item -ItemType Directory -Path (Join-Path $bin ('patched/' + [Guid]::NewGuid().ToString('N'))) -Force).FullName
$payload = Join-Path $patchedDirectory "$assembly.dll"
$patchArguments = @{ AssemblyPath = $merged; OutputPath = $payload; ReferenceAssemblyDirectory = $framework; SdkLibDir = $bin }
if ($CecilPath) { $patchArguments.CecilPath = (Resolve-Path -LiteralPath $CecilPath).Path }
& (Resolve-Path -LiteralPath $CompatibilityScript).Path @patchArguments
if ($LASTEXITCODE -or !(Test-Path -LiteralPath $payload)) { throw 'The Crestron Home compatibility step failed.' }

$outputPath = if ($OutputDirectory) { $OutputDirectory } else { Join-Path $PSScriptRoot "artifacts/$version" }
if (Test-Path -LiteralPath $outputPath) { throw 'Choose a fresh package output directory.' }
$output = (New-Item -ItemType Directory -Path $outputPath).FullName
$repo = Split-Path $project -Parent
$noticeDirectory = (New-Item -ItemType Directory -Path (Join-Path $patchedDirectory 'IncludeInPkg')).FullName
$reportDirectory = (New-Item -ItemType Directory -Path (Join-Path $output ('notice-verification-' + [Guid]::NewGuid().ToString('N')))).FullName
$receipt = Join-Path $reportDirectory 'notices-stage.json'
$report = Join-Path $reportDirectory 'packaged-notices.json'
$console = & (Join-Path $repo 'tools/Get-DependencyNoticeConsole.ps1') -ConsolePath $NoticeConsolePath -ToolDirectory (Join-Path $repo 'artifacts/notice-console')
$inventory = Join-Path $repo 'dependency-notices.json'
& $console submission dependency-notices stage --manifest $inventory --merge-inputs $list --driver-assembly $input --include-directory $noticeDirectory --receipt $receipt
if ($LASTEXITCODE) { throw 'Dependency notice staging failed.' }
dotnet exec --roll-forward LatestMajor $manifestUtility --file $payload --lib $bin --output $output --output-format json
if ($LASTEXITCODE) { throw 'ManifestUtil could not create the package.' }
$package = Join-Path $output "$assembly.pkg"
& $console submission dependency-notices verify --manifest $inventory --merge-inputs $list --driver-assembly $input --receipt $receipt --package $package --report $report
if ($LASTEXITCODE) { throw 'Packaged dependency notices verification failed.' }

$manifest = Get-Content -LiteralPath (Join-Path $output "$assembly.dat") -Raw | ConvertFrom-Json
if ($manifest.driverVersion -ne $version -or $manifest.deviceType -ne 'Flat Panel Display' -or $manifest.baseModel -ne 'LG webOS TV') {
	throw 'The generated manifest did not identify the expected LG display.'
}
Get-FileHash -LiteralPath (Join-Path $output "$assembly.pkg") -Algorithm SHA256
