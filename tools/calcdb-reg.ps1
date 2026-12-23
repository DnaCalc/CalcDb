<#
.SYNOPSIS
Reversible per-user (HKCU-only) COM registration switcher for CalcDb.

.DESCRIPTION
Switches CalcDb's per-user COM registration under HKCU\Software\Classes without touching HKLM:
  own    (default) Register CalcDb's own ProgIDs/CLSIDs and own-LIBID TypeLibs (CalcDb.Dao.tlb,
                   CalcDb.Adodb.tlb) so CalcDb coexists side-by-side with ACE/MDAC.
  compat           Register own classes plus reversible HKCU overrides for DAO.DBEngine.120 and
                   ADODB.* + CalcDb.{Dao,Adodb}.compat.tlb (with CompatMode = 1) so unmodified
                   Excel VBA add-ins load CalcDb.dll on the next Excel restart.
  off              Remove all recorded CalcDb HKCU registration keys and disarm CompatMode,
                   restoring system ACE/MDAC immediately.
  status           Print current HKCU\Software\CalcDb\Registration state and active HKCR resolution.

.EXAMPLE
pwsh tools/calcdb-reg.ps1 own
pwsh tools/calcdb-reg.ps1 compat
pwsh tools/calcdb-reg.ps1 off
pwsh tools/calcdb-reg.ps1 status
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet("own", "compat", "off", "status")]
    [string] $Mode = "status",

    [string] $Module = (Join-Path $PSScriptRoot "..\artifacts\native\CalcDb.dll")
)

$ErrorActionPreference = "Stop"

function Show-Status {
    $reg = Get-ItemProperty -Path "HKCU:\Software\CalcDb\Registration" -ErrorAction SilentlyContinue
    if ($null -eq $reg) {
        Write-Host "CalcDb HKCU Registration: OFF (not registered)"
    } else {
        Write-Host "CalcDb HKCU Registration: $($reg.Mode ?? 'own')"
        Write-Host "  Module     : $($reg.Module)"
        Write-Host "  CompatMode : $($reg.CompatMode ?? 0)"
        Write-Host "  Keys       : $(@($reg.Keys).Count)"
    }
    $ownClsid = Get-ItemProperty -Path "Registry::HKEY_CLASSES_ROOT\CLSID\{D44A3A3E-4FD9-4426-A7B7-8351E8421EBF}\InprocServer32" -ErrorAction SilentlyContinue
    $aceClsid = Get-ItemProperty -Path "Registry::HKEY_CLASSES_ROOT\CLSID\{CD7791B9-43FD-42C5-AE42-8DD2811F0419}\InprocServer32" -ErrorAction SilentlyContinue
    $aceTlb   = Get-ItemProperty -Path "Registry::HKEY_CLASSES_ROOT\TypeLib\{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}\c.0\0\win64" -ErrorAction SilentlyContinue
    Write-Host "Active HKCR Resolution:"
    Write-Host "  CalcDb.DBEngine  -> $($ownClsid.'(default)' ?? '(not registered)')"
    Write-Host "  DAO.DBEngine.120 -> $($aceClsid.'(default)' ?? '(not registered)')"
    Write-Host "  DAO 12.0 TypeLib -> $($aceTlb.'(default)' ?? '(not registered)')"
}

if ($Mode -eq "status") {
    Show-Status
    exit 0
}

$resolved = [IO.Path]::GetFullPath($Module)
if (-not (Test-Path -LiteralPath $resolved -PathType Leaf)) {
    throw "CalcDb.dll not found at: $resolved (publish CalcDb.Com or pass -Module <path>)"
}

$entry = switch ($Mode) {
    "own"    { "CalcDbRegisterPerUser" }
    "compat" { "CalcDbRegisterCompatPerUser" }
    "off"    { "CalcDbUnregisterPerUser" }
}

Write-Host "Running: rundll32.exe `"$resolved`",$entry"
$proc = Start-Process -FilePath "$env:SystemRoot\System32\rundll32.exe" -ArgumentList "`"$resolved`",$entry" -Wait -PassThru -NoNewWindow
if ($proc.ExitCode -ne 0) {
    throw "rundll32 failed with exit code $($proc.ExitCode)"
}

Show-Status
if ($Mode -eq "compat") {
    Write-Host "Note: restart any running EXCEL.EXE so Excel picks up the HKCU compatibility override."
} elseif ($Mode -in @("own", "off")) {
    Write-Host "Note: restart any running EXCEL.EXE if it was previously running under compat mode."
}
