<#
.SYNOPSIS
    Builds and packages the reproducible CalcDb Windows x64 release bundle.
.DESCRIPTION
    Publishes (or consumes an existing) NativeAOT CalcDb.Com win-x64 deployment, validates the
    PE FileVersion/ProductName and oleaut32 TypeLib HelpStrings, assembles
    <OutDir>\CalcDb-v<Version>-win-x64\ with LICENSE, docs/release/v<Version>/*, and deterministic
    SHA256SUMS.txt, and writes <OutDir>\CalcDb-v<Version>-win-x64.zip.
.PARAMETER Version
    Release version string (default: "1.3.0").
.PARAMETER OutDir
    Destination directory for the assembled bundle folder and zip (default: <repoRoot>\release).
.PARAMETER NativeDir
    Optional directory containing an already-published win-x64 CalcDb.Com deployment. When omitted,
    the script runs `dotnet publish src/CalcDb.Com/CalcDb.Com.csproj -r win-x64 -c Release` into
    a temporary directory and cleans it up afterward.
.PARAMETER RefreshArtifacts
    When specified, also refreshes <repoRoot>\artifacts\native\ from the verified native deployment.
#>
[CmdletBinding()]
param(
    [string]$Version = '1.3.0',
    [string]$OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'release'),
    [string]$NativeDir = '',
    [switch]$RefreshArtifacts
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$releaseDocsDir = Join-Path $repoRoot (Join-Path 'docs\release' "v$Version")
$sharedDocsDir = Join-Path $repoRoot 'docs\release\shared'
$licensePath = Join-Path $repoRoot 'LICENSE'
$comProject = Join-Path $repoRoot 'src\CalcDb.Com\CalcDb.Com.csproj'

if ($Version -notmatch '^((\d+\.\d+)\.\d+)([.-][0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' must be a semantic version such as '1.3.0'."
}
$numericVersion = $Matches[1]
$majorMinor = $Matches[2]

if (-not (Test-Path -LiteralPath $releaseDocsDir -PathType Container)) {
    throw "Release template directory not found: $releaseDocsDir"
}
if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
    throw "LICENSE file not found at $licensePath"
}

$requiredNativeFiles = @(
    'CalcDb.dll',
    'CalcDb.Dao.tlb',
    'CalcDb.Adodb.tlb',
    'CalcDb.Dao.compat.tlb',
    'CalcDb.Adodb.compat.tlb',
    'CalcDb.Own.manifest',
    'CalcDb.Compat.manifest'
)

if (-not ('CalcDbReleaseTypeLibProbe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class CalcDbReleaseTypeLibProbe
{
    private const int REGKIND_NONE = 2;

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int LoadTypeLibEx(string szFile, int regKind, out ITypeLib pptlib);

    public static string GetLibraryHelpString(string tlbPath)
    {
        ITypeLib typeLib;
        int hr = LoadTypeLibEx(tlbPath, REGKIND_NONE, out typeLib);
        if (hr < 0 || typeLib == null)
        {
            throw new COMException(string.Format("LoadTypeLibEx failed for '{0}' with HRESULT 0x{1:X8}.", tlbPath, hr), hr);
        }
        try
        {
            string libName;
            string docString;
            int helpContext;
            string helpFile;
            typeLib.GetDocumentation(-1, out libName, out docString, out helpContext, out helpFile);
            return docString ?? string.Empty;
        }
        finally
        {
            Marshal.ReleaseComObject(typeLib);
        }
    }
}
'@
}

$tempPublishDir = $null
try {
    if ([string]::IsNullOrWhiteSpace($NativeDir)) {
        $tempPublishDir = Join-Path ([System.IO.Path]::GetTempPath()) ("calcdb-release-publish-" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $tempPublishDir -Force | Out-Null
        Write-Host "Publishing CalcDb.Com (win-x64, Release) to temporary directory..."
        & dotnet publish $comProject -r win-x64 -c Release -o $tempPublishDir
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
        $effectiveNativeDir = $tempPublishDir
    } else {
        $effectiveNativeDir = [System.IO.Path]::GetFullPath($NativeDir)
        if (-not (Test-Path -LiteralPath $effectiveNativeDir -PathType Container)) {
            throw "NativeDir not found: $effectiveNativeDir"
        }
    }

    # 1. Verify all required native binaries, TLBs, and manifests exist.
    foreach ($fileName in $requiredNativeFiles) {
        $fullPath = Join-Path $effectiveNativeDir $fileName
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            throw "Required deployment file missing in '$effectiveNativeDir': $fileName"
        }
    }

    # 2. Verify CalcDb.dll PE VersionInfo.
    $dllPath = Join-Path $effectiveNativeDir 'CalcDb.dll'
    $vi = (Get-Item -LiteralPath $dllPath).VersionInfo
    if ([string]::IsNullOrEmpty($vi.FileVersion) -or -not $vi.FileVersion.StartsWith($numericVersion, [StringComparison]::Ordinal)) {
        throw "CalcDb.dll FileVersion mismatch: expected prefix '$numericVersion', got '$($vi.FileVersion)'."
    }
    if ($vi.ProductName -cne 'CalcDb') {
        throw "CalcDb.dll ProductName mismatch: expected 'CalcDb', got '$($vi.ProductName)'."
    }
    Write-Host "Verified PE VersionInfo: FileVersion=$($vi.FileVersion), ProductName=$($vi.ProductName)"

    # 3. Verify TypeLib HelpStrings via oleaut32!LoadTypeLibEx.
    $expectedHelp = [ordered]@{
        'CalcDb.Dao.tlb'          = "CalcDb $majorMinor DAO Object Library"
        'CalcDb.Adodb.tlb'        = "CalcDb $majorMinor ActiveX Data Objects Library"
        'CalcDb.Dao.compat.tlb'   = 'Microsoft Office 16.0 Access database engine Object Library'
        'CalcDb.Adodb.compat.tlb' = 'Microsoft ActiveX Data Objects 6.1 Library'
    }
    foreach ($tlbName in $expectedHelp.Keys) {
        $tlbFull = Join-Path $effectiveNativeDir $tlbName
        $actualHelp = [CalcDbReleaseTypeLibProbe]::GetLibraryHelpString($tlbFull)
        $wantHelp = $expectedHelp[$tlbName]
        if ($actualHelp -cne $wantHelp) {
            throw "TypeLib HelpString mismatch for '$tlbName': expected '$wantHelp', got '$actualHelp'."
        }
        Write-Host "Verified TypeLib: $tlbName -> `"$actualHelp`""
    }

    # 4. Assemble bundle directory cleanly.
    $resolvedOutDir = [System.IO.Path]::GetFullPath($OutDir)
    New-Item -ItemType Directory -Path $resolvedOutDir -Force | Out-Null

    $bundleName = "CalcDb-v$Version-win-x64"
    $bundleDir = Join-Path $resolvedOutDir $bundleName
    $zipPath = Join-Path $resolvedOutDir "$bundleName.zip"

    if (Test-Path -LiteralPath $bundleDir) {
        Remove-Item -LiteralPath $bundleDir -Recurse -Force
    }
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    New-Item -ItemType Directory -Path $bundleDir -Force | Out-Null

    foreach ($fileName in $requiredNativeFiles) {
        Copy-Item -LiteralPath (Join-Path $effectiveNativeDir $fileName) -Destination (Join-Path $bundleDir $fileName)
    }
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $bundleDir 'LICENSE')
    # Version-independent user guides (docs/release/shared/*) ship in every bundle; a same-named file in
    # docs/release/v<Version>/ is copied afterwards and takes precedence.
    if (Test-Path -LiteralPath $sharedDocsDir -PathType Container) {
        Get-ChildItem -LiteralPath $sharedDocsDir -Force | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $bundleDir $_.Name) -Recurse -Force
        }
    }
    Get-ChildItem -LiteralPath $releaseDocsDir -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $bundleDir $_.Name) -Recurse
    }

    # Ensure VBA .bas modules always ship with CRLF line endings for clean Excel VBE7 import.
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    Get-ChildItem -LiteralPath $bundleDir -Filter '*.bas' -File -Recurse | ForEach-Object {
        $text = [System.IO.File]::ReadAllText($_.FullName)
        $crlf = ($text -replace "`r`n", "`n" -replace "`r", "`n") -replace "`n", "`r`n"
        [System.IO.File]::WriteAllText($_.FullName, $crlf, $utf8NoBom)
    }

    # 5. Generate deterministic SHA256SUMS.txt (ordinal sorted relative paths).
    $bundlePrefix = $bundleDir.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $bundleFiles = @(Get-ChildItem -LiteralPath $bundleDir -File -Recurse | ForEach-Object {
        $rel = $_.FullName.Substring($bundlePrefix.Length).Replace('\', '/')
        [PSCustomObject]@{
            RelPath  = $rel
            FullName = $_.FullName
        }
    })
    [Array]::Sort($bundleFiles, [Comparison[object]]{ param($a, $b) [StringComparer]::Ordinal.Compare($a.RelPath, $b.RelPath) })

    $sumLines = [System.Collections.Generic.List[string]]::new()
    foreach ($item in $bundleFiles) {
        $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $sumLines.Add("$hash  $($item.RelPath)")
    }
    $sumsPath = Join-Path $bundleDir 'SHA256SUMS.txt'
    [System.IO.File]::WriteAllText($sumsPath, ($sumLines -join "`r`n") + "`r`n", $utf8NoBom)

    # 6. Create release zip archive.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $bundleDir,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)

    $zipInfo = Get-Item -LiteralPath $zipPath
    Write-Host "Packaged bundle folder : $bundleDir ($($bundleFiles.Count + 1) files)"
    Write-Host "Packaged zip archive   : $zipPath ($([Math]::Round($zipInfo.Length / 1MB, 2)) MB)"

    # 7. Optionally refresh artifacts/native cleanly.
    if ($RefreshArtifacts) {
        $artifactsNative = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\native'))
        if ($artifactsNative -ine $effectiveNativeDir) {
            if (Test-Path -LiteralPath $artifactsNative) {
                Remove-Item -LiteralPath $artifactsNative -Recurse -Force
            }
            New-Item -ItemType Directory -Path $artifactsNative -Force | Out-Null
            foreach ($fileName in $requiredNativeFiles) {
                Copy-Item -LiteralPath (Join-Path $effectiveNativeDir $fileName) -Destination (Join-Path $artifactsNative $fileName)
            }
            $pdbPath = Join-Path $effectiveNativeDir 'CalcDb.pdb'
            if (Test-Path -LiteralPath $pdbPath -PathType Leaf) {
                Copy-Item -LiteralPath $pdbPath -Destination (Join-Path $artifactsNative 'CalcDb.pdb')
            }
            Write-Host "Refreshed native artifacts : $artifactsNative"
        } else {
            Write-Host "Skipped -RefreshArtifacts copy (NativeDir is already $artifactsNative)."
        }
    }
}
finally {
    if ($null -ne $tempPublishDir -and (Test-Path -LiteralPath $tempPublishDir)) {
        Remove-Item -LiteralPath $tempPublishDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
