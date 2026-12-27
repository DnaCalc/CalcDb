<#
.SYNOPSIS
    Per-user (HKCU-only) uninstaller for CalcDb v1.1.0.
.DESCRIPTION
    Removes the exact HKCU registry keys created by CalcDb's per-user registration (tracked under
    HKCU\Software\CalcDb\Registration). Never touches HKLM or Microsoft Office/ACE/MDAC registration.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'CalcDb requires 64-bit Windows (x64).'
}
if (-not [Environment]::Is64BitProcess) {
    throw 'Please run uninstall.ps1 from a 64-bit PowerShell prompt (32-bit rundll32 cannot load 64-bit CalcDb.dll).'
}
if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw "CalcDb native COM binaries target Windows x64 (AMD64); detected '$env:PROCESSOR_ARCHITECTURE'."
}

$regPath = 'HKCU:\Software\CalcDb\Registration'
$localDll = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'CalcDb.dll'))
$dllPath = $localDll

if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
    if (Test-Path $regPath) {
        $recordedModule = (Get-ItemProperty -Path $regPath).Module
        if ($recordedModule -and (Test-Path -LiteralPath $recordedModule -PathType Leaf)) {
            $dllPath = [System.IO.Path]::GetFullPath($recordedModule)
        }
    }
}

if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
    throw "CalcDb.dll not found beside uninstall.ps1 ($localDll) or at the recorded HKCU module path."
}

$wasRegistered = Test-Path $regPath
$rundll32 = Join-Path $env:SystemRoot 'System32\rundll32.exe'
if (-not (Test-Path -LiteralPath $rundll32 -PathType Leaf)) {
    throw "System rundll32.exe not found at $rundll32"
}

Write-Host "Unregistering CalcDb per-user (HKCU)..."
$proc = Start-Process -FilePath $rundll32 -ArgumentList @("""$dllPath"",CalcDbUnregisterPerUser") -Wait -PassThru -NoNewWindow
if ($proc.ExitCode -ne 0) {
    throw "rundll32.exe exited with code $($proc.ExitCode)."
}

if (Test-Path $regPath) {
    $remaining = @((Get-ItemProperty -Path $regPath).Keys)
    throw "Unregister left $regPath present ($($remaining.Count) key(s) could not be deleted because they were modified externally or contain non-CalcDb subkeys)."
}

if ($wasRegistered) {
    Write-Host 'CalcDb per-user registration removed cleanly (HKCU\Software\CalcDb\Registration deleted).'
} else {
    Write-Host 'CalcDb was not registered for the current user (nothing to remove).'
}
Write-Host 'System Microsoft Office / ACE / MDAC registration (HKLM) was not touched.'
Write-Host 'Note: Restart Excel if it was open before uninstalling.'
