# Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('LgWebOsCrestronDriver','LgSerialCrestronDriver')][string] $Driver,
    [Parameter(Mandatory)][string] $ManifestUtilPath,
    [Parameter(Mandatory)][string] $ToolDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $DevToolsConsole,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "$Driver/$Driver.csproj"
$definitionPath = Join-Path $root "$Driver/$Driver.json"
$definition = (Get-Content -LiteralPath $definitionPath -Raw | ConvertFrom-Json).GeneralInformation
$manifestUtility = (Resolve-Path -LiteralPath $ManifestUtilPath).Path
if ([Reflection.AssemblyName]::GetAssemblyName($manifestUtility).Version -notlike '30.*') {
    throw 'Use SDK 30 ManifestUtil.'
}
$tools = (Resolve-Path -LiteralPath $ToolDirectory).Path
$packaging = Join-Path $PSScriptRoot 'driver-packaging'
$provenance = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'driver-packaging.json') -Raw | ConvertFrom-Json
foreach ($entry in $provenance.sha256.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $packaging $entry.Name)).Hash -ine $entry.Value) {
        throw "Shared packaging script differs from the recorded pin: $($entry.Name)"
    }
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a fresh package output directory.' }
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName

$work = (New-Item -ItemType Directory -Path (Join-Path $output 'work')).FullName
$bin = (New-Item -ItemType Directory -Path (Join-Path $work 'build')).FullName
$buildArguments = @('build', $project, '-c', 'Release', '--nologo', '--output', $bin)
if ($NoRestore) { $buildArguments += '--no-restore' }
Push-Location -LiteralPath $root
try {
    if ((dotnet --version) -notmatch '^10\.') { throw 'Build LG drivers with the .NET 10 SDK selected by global.json.' }
    dotnet @buildArguments
} finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw "Driver source build failed: $Driver." }

$framework = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.7.2'
$runtime = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
# The SDK derives the embedded JSON name from the assembly name.
$mergeDir = New-Item -ItemType Directory -Path (Join-Path $work 'merged')
$merged = Join-Path $mergeDir.FullName "$Driver.dll"
$patched = Join-Path $work "$Driver.dll"
$inputs = @((Join-Path $bin "$Driver.dll")) + @(Get-ChildItem -LiteralPath $bin -Filter '*.dll' |
    Where-Object { $_.Name -ne "$Driver.dll" -and $_.Name -notmatch '^(Crestron\.|CrestronCertifiedDriverResourcesLibrary\.|RAD|SimplSharp|Ir)' } |
    Select-Object -ExpandProperty FullName)
if (@($inputs | Where-Object { [IO.Path]::GetFileName($_) -eq 'LgCrestronDisplay.Common.dll' }).Count -ne 1) {
    throw 'The shared display component must be included exactly once.'
}
$inputList = Join-Path $work 'merge-inputs.txt'
$inputs | Set-Content -LiteralPath $inputList -Encoding utf8NoBOM

# Only the project-built common component may enter the merge.
$expectedCommon = (Resolve-Path (Join-Path $root 'shared/CrestronHomeMediaCommon/LgCrestronDisplay.Common/LgCrestronDisplay.Common.csproj')).Path
$references = @(([xml](Get-Content -LiteralPath $project -Raw)).Project.ItemGroup.ProjectReference | Where-Object { $_.Include } |
    ForEach-Object { (Resolve-Path (Join-Path (Split-Path $project) $_.Include)).Path })
if ($expectedCommon -notin $references) { throw "Missing shared display project reference in $Driver." }
$compiled = Join-Path $root 'shared/CrestronHomeMediaCommon/LgCrestronDisplay.Common/obj/Release/net472/LgCrestronDisplay.Common.dll'
if ((Get-FileHash -LiteralPath $compiled).Hash -ne (Get-FileHash -LiteralPath (Join-Path $bin 'LgCrestronDisplay.Common.dll')).Hash) {
    throw 'The merged display input differs from the common project build.'
}
$inventory = Join-Path $root "$Driver.dependency-notices.json"
$include = Join-Path $work 'IncludeInPkg'
New-Item -ItemType Directory -Path $include | Out-Null
$receipt = Join-Path $work 'notices-stage.json'
$report = Join-Path $output 'packaged-notices.json'
& $DevToolsConsole submission dependency-notices stage --manifest $inventory --merge-inputs $inputList --driver-assembly $inputs[0] --include-directory $include --receipt $receipt
if ($LASTEXITCODE -ne 0) { throw 'Dependency notice staging failed.' }

& (Join-Path $packaging 'ILRepackMerge.ps1') -TargetPath $inputs[0] -OutputPath $merged -InputListFile $inputList -LibDir $bin -ToolDirectory $tools -SdkLibDir $bin -FxRefDir $framework -FxRuntimeDir $runtime
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $merged)) { throw 'Driver merge failed.' }

& (Join-Path $packaging 'PatchMergedAssembly.ps1') -AssemblyPath $merged -OutputPath $patched -CecilPath (Join-Path $tools 'Mono.Cecil.dll') -InputListFile $inputList -ManifestPath $definitionPath
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $patched)) { throw 'Driver compatibility patch failed.' }

if ([Reflection.AssemblyName]::GetAssemblyName($patched).Name -cne $Driver) {
    throw "Merged assembly changed the SDK resource lookup prefix."
}
dotnet exec --roll-forward LatestMajor $manifestUtility --file $patched --lib $bin --output $output --output-format json
if ($LASTEXITCODE -ne 0) { throw 'ManifestUtil failed.' }
& $DevToolsConsole submission dependency-notices verify --manifest $inventory --merge-inputs $inputList --driver-assembly $inputs[0] --receipt $receipt --package (Join-Path $output "$Driver.pkg") --report $report
if ($LASTEXITCODE -ne 0) { throw 'Packaged dependency notice verification failed.' }
$manifest = Get-Content -LiteralPath (Join-Path $output "$Driver.dat") -Raw | ConvertFrom-Json
if ($manifest.driverId -ine $definition.Guid -or $manifest.baseModel -cne $definition.BaseModel -or
    $manifest.deviceType -cne 'Flat Panel Display' -or $manifest.driverVersion -cne $definition.DriverVersion -or
    $manifest.sdkVersion -cne $definition.MinSdkVersion) {
    throw 'Generated package contradicts its source definition.'
}
# Validate the payload Home will load, including the SDK's default JSON lookup.
& (Join-Path $PSScriptRoot 'Assert-DriverResource.ps1') -Package (Join-Path $output "$Driver.pkg") -CecilPath (Join-Path $tools 'Mono.Cecil.dll') -Driver $Driver
Get-FileHash -LiteralPath (Join-Path $output "$Driver.pkg")
