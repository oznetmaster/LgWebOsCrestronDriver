# Copyright (c) 2026 Neil Colvin. MIT with Commons Clause; see LICENSE.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ManifestUtilPath,
    [Parameter(Mandatory)][string] $ToolDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $DevToolsConsole,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '../build/Build-DriverPackage.ps1') -Driver 'LgWebOsCrestronDriver' -ManifestUtilPath $ManifestUtilPath -ToolDirectory $ToolDirectory -OutputDirectory $OutputDirectory -DevToolsConsole $DevToolsConsole -NoRestore:$NoRestore
