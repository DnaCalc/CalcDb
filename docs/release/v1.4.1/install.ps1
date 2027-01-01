<#
.SYNOPSIS
    Per-user (HKCU-only) installer for CalcDb v1.4.1 (own standalone mode).
.DESCRIPTION
    Registers CalcDb's own COM classes (CalcDb.DBEngine, CalcDb.Connection, ...) and own type libraries
    (CalcDb.Dao.tlb, CalcDb.Adodb.tlb) strictly under HKCU\Software\Classes.
    Never touches HKLM, never requires administrator rights, and never overrides Microsoft ACE or MDAC.
.PARAMETER Status
    Displays the current per-user CalcDb registration status from HKCU\Software\CalcDb\Registration without changing anything.
#>
[CmdletBinding()]
param(
    [switch]$Status
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$regPath = 'HKCU:\Software\CalcDb\Registration'
$bundleDir = $PSScriptRoot
$dllPath = [System.IO.Path]::GetFullPath((Join-Path $bundleDir 'CalcDb.dll'))
$daoTlbPath = [System.IO.Path]::GetFullPath((Join-Path $bundleDir 'CalcDb.Dao.tlb'))
$adoTlbPath = [System.IO.Path]::GetFullPath((Join-Path $bundleDir 'CalcDb.Adodb.tlb'))

if ($Status) {
    if (-not (Test-Path $regPath)) {
        Write-Host 'CalcDb per-user registration: NOT REGISTERED'
        Write-Host "  (Checked $regPath)"
        exit 0
    }

    $props = Get-ItemProperty -Path $regPath
    $mode = $props.Mode
    $module = $props.Module
    $id = $props.Id
    $keys = @($props.Keys)
    $compatProp = $props.PSObject.Properties['CompatMode']
    $compatVal = if ($null -ne $compatProp) { $compatProp.Value } else { $null }

    Write-Host 'CalcDb per-user registration: REGISTERED'
    Write-Host "  Mode       : $mode"
    Write-Host "  Module     : $module"
    Write-Host "  Record Id  : $id"
    Write-Host "  HKCU Keys  : $($keys.Count)"
    if ($null -ne $compatVal) {
        Write-Host "  CompatMode : $compatVal"
    }
    if ($module -and ($module -ieq $dllPath)) {
        Write-Host '  Bundle     : Matches this folder.'
    } else {
        Write-Host "  Bundle     : Registered from a different path (this folder: $dllPath)."
    }
    exit 0
}

if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'CalcDb requires 64-bit Windows (x64).'
}
if (-not [Environment]::Is64BitProcess) {
    throw 'Please run install.ps1 from a 64-bit PowerShell prompt (32-bit rundll32 cannot load 64-bit CalcDb.dll).'
}
if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw "CalcDb native COM binaries target Windows x64 (AMD64); detected '$env:PROCESSOR_ARCHITECTURE'."
}

foreach ($required in @($dllPath, $daoTlbPath, $adoTlbPath)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Required file missing beside install.ps1: $required"
    }
}

$rundll32 = Join-Path $env:SystemRoot 'System32\rundll32.exe'
if (-not (Test-Path -LiteralPath $rundll32 -PathType Leaf)) {
    throw "System rundll32.exe not found at $rundll32"
}

$previousId = $null
if (Test-Path $regPath) {
    $prevProps = Get-ItemProperty -Path $regPath
    if ($null -ne $prevProps.PSObject.Properties['Id']) {
        $previousId = [string]$prevProps.Id
    }
}

Write-Host "Registering CalcDb v1.4.1 per-user (HKCU own mode)..."
Write-Host "  Module: $dllPath"

$proc = Start-Process -FilePath $rundll32 -ArgumentList @("""$dllPath"",CalcDbRegisterPerUser") -Wait -PassThru -NoNewWindow
if ($proc.ExitCode -ne 0) {
    throw "rundll32.exe exited with code $($proc.ExitCode)."
}

if (-not (Test-Path $regPath)) {
    throw "Registration did not create $regPath. Ensure no conflicting non-CalcDb HKCU keys exist for CalcDb ProgIDs/CLSIDs, and retry."
}

$record = Get-ItemProperty -Path $regPath
if ($null -ne $previousId -and ([string]$record.Id -ceq $previousId)) {
    throw "Registration record Id in $regPath did not change ($previousId). rundll32 may have failed to execute CalcDbRegisterPerUser or hit a conflicting HKCU key."
}
if ($record.Mode -ne 'own') {
    throw "Expected Mode = 'own' in $regPath, found '$($record.Mode)'."
}
if (-not $record.Module -or ([System.IO.Path]::GetFullPath($record.Module) -ine $dllPath)) {
    throw "Expected Module = '$dllPath' in $regPath, found '$($record.Module)'."
}
if ($null -ne $record.PSObject.Properties['CompatMode']) {
    throw "Unexpected CompatMode value present in $regPath after own-mode registration."
}

$registeredKeys = @($record.Keys)

Write-Host ''
Write-Host 'CalcDb v1.4.1 per-user registration succeeded (HKCU only; HKLM and Microsoft ACE untouched).'
Write-Host "  Recorded HKCU keys : $($registeredKeys.Count)"
Write-Host ''
Write-Host 'Registered ProgIDs:'
Write-Host '  - CalcDb.DBEngine    (CalcDb 1.4 DAO DBEngine)'
Write-Host '  - CalcDb.Connection  (CalcDb 1.4 ADO Connection)'
Write-Host '  - CalcDb.Recordset   (CalcDb 1.4 ADO Recordset)'
Write-Host '  - CalcDb.Command     (CalcDb 1.4 ADO Command)'
Write-Host '  - CalcDb.Stream      (CalcDb 1.4 ADO Stream)'
Write-Host '  - CalcDb.Record      (CalcDb 1.4 ADO Record)'
Write-Host '  - CalcDb.OLEDB.12.0  (CalcDb 1.4 OLE DB Provider)'
Write-Host ''
Write-Host 'Excel VBA (Alt+F11 -> Tools -> References...):'
Write-Host '  - CalcDb 1.4 DAO Object Library              (Library: CalcDbDAO)'
Write-Host '  - CalcDb 1.4 ActiveX Data Objects Library    (Library: CalcDbADODB)'
Write-Host ''
Write-Host 'Note: If Excel is already open, restart Excel to pick up the registration.'
