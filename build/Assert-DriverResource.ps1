# Copyright (c) 2026 Neil Colvin. MIT with Commons Clause. See LICENSE.
param([Parameter(Mandatory)][string]$Package,[Parameter(Mandatory)][string]$CecilPath,[Parameter(Mandatory)][string]$Driver)
$ErrorActionPreference='Stop'
Add-Type -Path $CecilPath
$packageZip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path $Package).Path)
$memory=[IO.MemoryStream]::new()
try {
    $stream=$packageZip.GetEntry("$Driver.dll").Open()
    try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
    $memory.Position=0
    $module=[Mono.Cecil.ModuleDefinition]::ReadModule($memory)
    try {
        $actual=$module.Assembly.Name.Name
        if($actual -cne $Driver){throw "Assembly name $actual does not match $Driver"}
        $resource=@($module.Resources | Where-Object Name -ceq "$actual.$actual.json")
        if ($resource.Count -ne 1) {throw "Default embedded driver JSON not found for $actual"}
        $reader=[IO.StreamReader]::new($resource[0].GetResourceStream())
        try { $info=($reader.ReadToEnd() | ConvertFrom-Json).GeneralInformation } finally { $reader.Dispose() }
        $reader=[IO.StreamReader]::new($packageZip.GetEntry("$Driver.dat").Open())
        try { $dat=$reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        if(!$info.Guid -or $info.Guid -ine $dat.driverId -or $info.DriverVersion -cne $dat.driverVersion){ throw 'Manifest and embedded JSON disagree' }
        Write-Host "Verified $actual $($info.DriverVersion) packaged assembly and JSON"
    } finally { $module.Dispose() }
} finally { $memory.Dispose();$packageZip.Dispose() }
