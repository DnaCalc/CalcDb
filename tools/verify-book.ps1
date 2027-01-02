#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$BookDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'docs\book'),
    [switch]$WriteManifest,
    [switch]$FixLineEndings
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$BookDir = (Resolve-Path $BookDir).Path

$bookContentOrder = @(
    @{ name = '00-book-release.md'; document_role = 'release-record' }
    @{ name = '00-scope.md'; document_role = 'scope-preamble' }
    @{ name = 'I-01-architecture.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-02-values.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-03-pager.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-04-format.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-05-indexes.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-06-catalog.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-07-isam.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-08-transactions.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-09-locking.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-10-expressions.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-11-sql.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-12-object-models.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-13-interop.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-14-platforms.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-15-evidence.md'; document_role = 'part-i-chapter' }
    @{ name = 'I-16-development.md'; document_role = 'part-i-chapter' }
    @{ name = 'II-01-architecture.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-02-values.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-03-pager.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-04-format.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-05-indexes.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-06-catalog.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-07-isam.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-08-transactions.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-09-locking.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-10-expressions.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-11-sql.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-12-object-models.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-13-interop.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-14-platforms.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-15-evidence.md'; document_role = 'part-ii-chapter' }
    @{ name = 'II-16-development.md'; document_role = 'part-ii-chapter' }
    @{ name = 'A-01-sources.md'; document_role = 'appendix' }
    @{ name = 'A-02-experiments.md'; document_role = 'appendix' }
    @{ name = 'A-03-reconciliation-audit.md'; document_role = 'appendix' }
    @{ name = 'A-04-large-file-mode.md'; document_role = 'extension-addendum' }
    @{ name = '00-stage0-plan.md'; document_role = 'planning-reference' }
    @{ name = 'book-record.md'; document_role = 'working-record' }
)

$companionFiles = @(
    @{ name = 'calcdb-render-and-review-prompts.md'; document_role = 'companion-instructions' }
)

$allFiles = @()
foreach ($f in $bookContentOrder) {
    $allFiles += [ordered]@{ name = $f.name; role = 'book-content'; document_role = $f.document_role }
}
foreach ($f in $companionFiles) {
    $allFiles += [ordered]@{ name = $f.name; role = 'companion'; document_role = $f.document_role }
}

$errors = [System.Collections.Generic.List[string]]::new()
$warnings = [System.Collections.Generic.List[string]]::new()

function Add-Err([string]$msg) { $errors.Add($msg) }
function Add-Warn([string]$msg) { $warnings.Add($msg) }

function Get-MarkdownSlugs([string[]]$lines) {
    $slugs = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $counts = @{}
    $inFence = $false
    foreach ($line in $lines) {
        if ($line -match '^\s*(`{3,}|~{3,})') {
            $inFence = -not $inFence
            continue
        }
        if ($inFence) { continue }
        if ($line -match '^(#{1,6})\s+(.+?)\s*#*\s*$') {
            $raw = $Matches[2]
            # Strip inline markdown links [label](url) -> label, code ticks, emphasis, HTML tags
            $clean = [regex]::Replace($raw, '\[([^\]]+)\]\([^\)]+\)', '$1')
            $clean = $clean -replace '`', ''
            $clean = $clean -replace '\*\*|\*|__|_', ''
            $clean = $clean -replace '<[^>]+>', ''
            $clean = $clean.Trim().ToLowerInvariant()
            # GFM slug: remove punctuation except spaces and hyphens (preserve unicode letters/digits), replace each space with '-' (preserving '--' from ' — ')
            $gfm = [regex]::Replace($clean, '[^\p{L}\p{N}\s\-]', '')
            $gfm = $gfm -replace ' ', '-'
            $gfm = $gfm.Trim('-')
            if ($gfm.Length -gt 0) {
                if ($counts.ContainsKey($gfm)) {
                    $counts[$gfm]++
                    [void]$slugs.Add("$gfm-$($counts[$gfm])")
                } else {
                    $counts[$gfm] = 0
                    [void]$slugs.Add($gfm)
                }
            }
            # Also add Pandoc-style slug variant (collapsing multiple hyphens)
            $pandoc = [regex]::Replace($gfm, '-+', '-')
            if ($pandoc.Length -gt 0) {
                [void]$slugs.Add($pandoc)
            }
        }
    }
    return $slugs
}

# 1. File existence, UTF-8 no BOM, LF line endings, edition headers, no file:// URIs
$fileTextCache = @{}
$fileLinesCache = @{}
$fileSlugsCache = @{}
$manifestEntries = [System.Collections.Generic.List[object]]::new()

foreach ($entry in $allFiles) {
    $fullPath = Join-Path $BookDir $entry.name
    if (-not (Test-Path -LiteralPath $fullPath)) {
        Add-Err "Missing book file: $($entry.name)"
        continue
    }

    $bytes = [System.IO.File]::ReadAllBytes($fullPath)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $text = [System.Text.Encoding]::UTF8.GetString($bytes, $(if ($hasBom) { 3 } else { 0 }), $bytes.Length - $(if ($hasBom) { 3 } else { 0 }))
    $hasCr = $text.Contains("`r")

    if ($FixLineEndings -and ($hasBom -or $hasCr)) {
        $text = $text -replace "`r`n", "`n"
        $text = $text -replace "`r", "`n"
        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        [System.IO.File]::WriteAllText($fullPath, $text, $utf8NoBom)
        $bytes = [System.IO.File]::ReadAllBytes($fullPath)
        $hasBom = $false
        $hasCr = $false
    }

    if ($hasBom) { Add-Err "$($entry.name): has UTF-8 BOM" }
    if ($hasCr) { Add-Err "$($entry.name): contains CR/CRLF line endings (expected LF)" }

    $lines = $text -split "`n"
    $fileTextCache[$entry.name] = $text
    $fileLinesCache[$entry.name] = $lines
    $fileSlugsCache[$entry.name] = Get-MarkdownSlugs $lines

    $headerWindow = ($lines | Select-Object -First 10) -join "`n"
    if ($headerWindow -notmatch 'Book \*\*v1\.4\*\* · 2027-01-02') {
        Add-Err "$($entry.name): missing v1.4 edition header 'Book **v1.4** · 2027-01-02'"
    }

    if ($text -match 'file:///') {
        Add-Err "$($entry.name): contains machine-specific 'file:///' URI"
    }

    $sha = (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifestEntries.Add([ordered]@{
        name = $entry.name
        role = $entry.role
        document_role = $entry.document_role
        bytes = $bytes.Length
        sha256 = $sha
    })
}

# 2. Local Markdown link and anchor integrity across all 41 files
$linkRegex = [regex]'\[[^\]]+\]\(([^)\s]+)(?:\s+"[^"]*")?\)'
$checkedLinks = 0
foreach ($entry in $allFiles) {
    if (-not $fileLinesCache.ContainsKey($entry.name)) { continue }
    $lines = $fileLinesCache[$entry.name]
    $inFence = $false
    $lineNo = 0
    foreach ($line in $lines) {
        $lineNo++
        if ($line -match '^\s*(`{3,}|~{3,})') {
            $inFence = -not $inFence
            continue
        }
        if ($inFence) { continue }
        # Remove inline code spans before scanning links
        $scanLine = [regex]::Replace($line, '`[^`]+`', '')
        foreach ($m in $linkRegex.Matches($scanLine)) {
            $target = $m.Groups[1].Value
            if ($target -match '^(https?://|mailto:)') { continue }
            $checkedLinks++
            $parts = $target -split '#', 2
            $relFile = $parts[0]
            $anchor = if ($parts.Length -gt 1) { $parts[1] } else { '' }

            if ([string]::IsNullOrEmpty($relFile)) {
                $targetFullPath = Join-Path $BookDir $entry.name
                $targetBookName = $entry.name
            } else {
                $targetFullPath = [System.IO.Path]::GetFullPath((Join-Path $BookDir $relFile))
                $targetBookName = if ($targetFullPath.StartsWith($BookDir, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $targetFullPath.Substring($BookDir.Length).TrimStart('\', '/')
                } else { '' }
            }

            if (-not (Test-Path -LiteralPath $targetFullPath)) {
                Add-Err "$($entry.name):$lineNo broken link target '$target' (resolved: $targetFullPath)"
                continue
            }

            if (-not [string]::IsNullOrEmpty($anchor) -and $targetFullPath.EndsWith('.md', [System.StringComparison]::OrdinalIgnoreCase)) {
                $slugs = $null
                if ($targetBookName -and $fileSlugsCache.ContainsKey($targetBookName)) {
                    $slugs = $fileSlugsCache[$targetBookName]
                } else {
                    $otherLines = ([System.IO.File]::ReadAllText($targetFullPath) -replace "`r`n", "`n") -split "`n"
                    $slugs = Get-MarkdownSlugs $otherLines
                }
                if (-not $slugs.Contains($anchor.ToLowerInvariant())) {
                    Add-Err "$($entry.name):$lineNo broken anchor '#$anchor' in target '$target'"
                }
            }
        }
    }
}

# 3. I-16 <-> A-03 1:1 verbatim requirement parity (83 core ACE + 6 RQ-LARGE-*)
function Parse-RqTable([string[]]$lines, [string]$fileName) {
    $map = [ordered]@{}
    $dups = [System.Collections.Generic.List[string]]::new()
    foreach ($line in $lines) {
        if ($line -match '^\|\s*(RQ-[A-Z0-9-]+)\s*\|') {
            $cols = ($line.Trim('|') -split '\|') | ForEach-Object { $_.Trim() }
            $id = $cols[0]
            if ($fileName -eq 'I-16-development.md') {
                # | Requirement | Authority | Phase | Required behavior | Owner | Supporting |
                if ($cols.Count -lt 6) { continue }
                $phase = $cols[2]
                $behavior = $cols[3]
            } else {
                # A-03: | Requirement | Phase | Required behavior | Part I | Part II | Audit outcome |
                # Skip the 23-gap historical table (5 cols: | Requirement | Review finding | ...)
                if ($cols.Count -lt 6) { continue }
                if ($cols[1] -match '^\d{3}:') { continue }
                $phase = $cols[1]
                $behavior = $cols[2]
            }
            if ($map.Contains($id)) {
                $dups.Add($id)
            } else {
                $map[$id] = [pscustomobject]@{ Id = $id; Phase = $phase; Behavior = $behavior }
            }
        }
    }
    return [pscustomobject]@{ Rows = $map; Duplicates = $dups }
}

$i16Rq = Parse-RqTable $fileLinesCache['I-16-development.md'] 'I-16-development.md'
$a03Rq = Parse-RqTable $fileLinesCache['A-03-reconciliation-audit.md'] 'A-03-reconciliation-audit.md'

foreach ($d in $i16Rq.Duplicates) { Add-Err "I-16-development.md: duplicate RQ row $d" }
foreach ($d in $a03Rq.Duplicates) { Add-Err "A-03-reconciliation-audit.md: duplicate RQ row $d" }

$i16Core = @($i16Rq.Rows.Keys | Where-Object { $_ -notmatch '^RQ-LARGE-' })
$i16Large = @($i16Rq.Rows.Keys | Where-Object { $_ -match '^RQ-LARGE-' })
$a03Core = @($a03Rq.Rows.Keys | Where-Object { $_ -notmatch '^RQ-LARGE-' })
$a03Large = @($a03Rq.Rows.Keys | Where-Object { $_ -match '^RQ-LARGE-' })

if ($i16Core.Count -ne 83) { Add-Err "I-16 core RQ count = $($i16Core.Count), expected 83" }
if ($i16Large.Count -ne 6) { Add-Err "I-16 RQ-LARGE count = $($i16Large.Count), expected 6" }
if ($a03Core.Count -ne 83) { Add-Err "A-03 core RQ count = $($a03Core.Count), expected 83" }
if ($a03Large.Count -ne 6) { Add-Err "A-03 RQ-LARGE count = $($a03Large.Count), expected 6" }

foreach ($id in $i16Rq.Rows.Keys) {
    if (-not $a03Rq.Rows.Contains($id)) {
        Add-Err "RQ $id present in I-16 but missing in A-03"
        continue
    }
    $r1 = $i16Rq.Rows[$id]
    $r2 = $a03Rq.Rows[$id]
    if ($r1.Phase -ne $r2.Phase) {
        Add-Err "RQ $id Phase mismatch: I-16='$($r1.Phase)' vs A-03='$($r2.Phase)'"
    }
    if ($r1.Behavior -ne $r2.Behavior) {
        Add-Err "RQ $id Required behavior mismatch between I-16 and A-03"
    }
}
foreach ($id in $a03Rq.Rows.Keys) {
    if (-not $i16Rq.Rows.Contains($id)) {
        Add-Err "RQ $id present in A-03 but missing in I-16"
    }
}

# 4. A-01 source ledger: unique IDs, retired ID non-reuse, exact counts
$retiredSources = @(
    'S-SQLITE-ATOMIC', 'U', 'U-V11-PLAN', 'U-V11-R2', 'U-PRW-01-43',
    'S-JACK-INDEX', 'S-JACK-LEGACY', 'S-JACK-GENERAL', 'S-JACK-QUERY', 'S-JACK-QUERYROW'
)
$a01Seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$a01Counts = @{ Fact = 0; Concept = 0; 'Code reuse' = 0; Other = 0 }
$inA01Table = $false
foreach ($line in $fileLinesCache['A-01-sources.md']) {
    if ($line -match '^\|\s*ID\s*\|\s*Exact material\s*\|') {
        $inA01Table = $true
        continue
    }
    if ($inA01Table) {
        if ($line -match '^\|\s*---') { continue }
        if ($line -notmatch '^\|') { $inA01Table = $false; continue }
        $cols = ($line.Trim('|') -split '\|') | ForEach-Object { $_.Trim() }
        if ($cols.Count -lt 7) { continue }
        $sid = $cols[0]
        $useClass = $cols[3]
        if ($retiredSources -contains $sid) {
            Add-Err "A-01-sources.md: retired source ID reused: $sid"
        }
        if (-not $a01Seen.Add($sid)) {
            Add-Err "A-01-sources.md: duplicate source ID: $sid"
        }
        if ($a01Counts.ContainsKey($useClass)) {
            $a01Counts[$useClass]++
        } else {
            $a01Counts['Other']++
            Add-Err "A-01-sources.md: unexpected use class '$useClass' on row $sid"
        }
    }
}
$a01Total = $a01Seen.Count
if ($a01Total -ne 631 -or $a01Counts['Fact'] -ne 602 -or $a01Counts['Concept'] -ne 22 -or $a01Counts['Code reuse'] -ne 7) {
    Add-Err "A-01 source counts mismatch: total=$a01Total (Fact=$($a01Counts['Fact']), Concept=$($a01Counts['Concept']), CodeReuse=$($a01Counts['Code reuse'])), expected 631 (602/22/7)"
}

# 5. A-02 card inventory check (35 cards: 33 core active + R-CRASH-2 retired + R-LARGE-1)
$a02Cards = [System.Collections.Generic.List[string]]::new()
$a02CardSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($line in $fileLinesCache['A-02-experiments.md']) {
    if ($line -match '^##\s+((?:R|I)-[A-Z0-9-]+)\s+[—-]') {
        $cid = $Matches[1]
        if (-not $a02CardSet.Add($cid)) {
            Add-Err "A-02-experiments.md: duplicate card heading $cid"
        }
        $a02Cards.Add($cid)
    }
}
if ($a02Cards.Count -ne 35) {
    Add-Err "A-02 card heading count = $($a02Cards.Count), expected 35 (33 core active + R-CRASH-2 + R-LARGE-1)"
}
if (-not $a02CardSet.Contains('R-LARGE-1')) {
    Add-Err "A-02-experiments.md: missing R-LARGE-1 card heading"
}

# 6. Retired slice check in II-16 active construction tables
$ii16ActiveSlices = 0
foreach ($line in $fileLinesCache['II-16-development.md']) {
    if ($line -match '^\|\s*(W-(?:\d+|PROBE|L\d+)/[a-z0-9-]+)\s*\|') {
        $sliceId = $Matches[1]
        if ($sliceId -eq 'W-05/optional-undo') {
            Add-Err "II-16-development.md: retired slice W-05/optional-undo found in active table"
        }
        # Only count the 6-column construction index rows (F-218..F-222), not the 3-column conditional table
        $cols = ($line.Trim('|') -split '\|')
        if ($cols.Count -eq 6) {
            $ii16ActiveSlices++
        }
    }
}
if ($ii16ActiveSlices -ne 81) {
    Add-Err "II-16 core active construction slice count = $ii16ActiveSlices, expected 81"
}

# 7. Check A-04-large-file-mode.md contains RQ-LARGE-01..06, D-LARGE-1..6, T-LARGE-01..18, W-13/large-file-* (5 slices) and aligns RQ-LARGE topics with I-16/A-03
$a04Text = $fileTextCache['A-04-large-file-mode.md']
$a04Lines = $fileLinesCache['A-04-large-file-mode.md']
for ($i = 1; $i -le 6; $i++) {
    $rq = "RQ-LARGE-{0:D2}" -f $i
    if ($a04Text -notmatch [regex]::Escape($rq)) { Add-Err "A-04-large-file-mode.md: missing $rq" }
    $dec = "D-LARGE-$i"
    if ($a04Text -notmatch [regex]::Escape($dec)) { Add-Err "A-04-large-file-mode.md: missing $dec" }
}
for ($i = 1; $i -le 18; $i++) {
    $tf = "T-LARGE-{0:D2}" -f $i
    if ($a04Text -notmatch [regex]::Escape($tf)) { Add-Err "A-04-large-file-mode.md: missing $tf" }
}
$w13Slices = @('W-13/large-file-oracle', 'W-13/large-file-core', 'W-13/large-file-compact', 'W-13/large-file-com-and-lock', 'W-13/large-file-perf-and-stress')
foreach ($ws in $w13Slices) {
    if ($a04Text -notmatch [regex]::Escape($ws)) { Add-Err "A-04-large-file-mode.md: missing slice $ws" }
}
# Verify RQ-LARGE-04 is Compaction/CompactDatabase and RQ-LARGE-05 is Multi-process locking in I-16 & A-03 (guarding against C-1 swap)
if ($i16Rq.Rows.Contains('RQ-LARGE-04') -and $i16Rq.Rows['RQ-LARGE-04'].Behavior -notmatch 'Compact') {
    Add-Err "I-16 RQ-LARGE-04 does not describe reversible compaction (misaligned with A-04 §1.3)"
}
if ($i16Rq.Rows.Contains('RQ-LARGE-05') -and $i16Rq.Rows['RQ-LARGE-05'].Behavior -notmatch 'lock|laccdb|F_OFD') {
    Add-Err "I-16 RQ-LARGE-05 does not describe multi-process locking (misaligned with A-04 §1.3)"
}

# 8. Pure-ACE main body check (line-by-line): Part I/II chapters 01..15 must not define RQ-LARGE-*, D-LARGE-*, or T-LARGE-* tables
foreach ($entry in $allFiles) {
    if ($entry.name -match '^I{1,2}-(0[1-9]|1[0-5])-') {
        $lineNo = 0
        foreach ($line in $fileLinesCache[$entry.name]) {
            $lineNo++
            if ($line -match '^\|\s*(?:RQ|D|T)-LARGE-\d+') {
                Add-Err "$($entry.name):$lineNo core ACE chapter contains Large-File Mode table row (must live only in A-04/I-16/A-03)"
            }
        }
    }
}

# 8b. Check bracketed A-01 source tags for known-bad patterns and stale B-SCOPE-11 in active v1.2 files
$knownBadTags = @('S-AMD-WINLIBM-\*', '\[PRD-v1\.2-01')
foreach ($entry in $allFiles) {
    if ($entry.name -in @('00-stage0-plan.md', '00-book-release.md', 'A-01-sources.md')) { continue }
    $lineNo = 0
    foreach ($line in $fileLinesCache[$entry.name]) {
        $lineNo++
        foreach ($pat in $knownBadTags) {
            if ($line -match $pat) {
                Add-Err "$($entry.name):$lineNo invalid A-01 source tag matching '$pat'"
            }
        }
        # Flag stale B-SCOPE-11 outside historical RC-01..39 / PRW-01..58 / v1.1 history lines
        if ($line -match '\bB-SCOPE-11\b' -and $line -notmatch '^\| (RC-(0[1-9]|[123]\d)|PRW-)') {
            Add-Err "$($entry.name):$lineNo stale B-SCOPE-11 citation (expected B-SCOPE-12)"
        }
    }
}

# 8c. Stale v1.1 regression phrase check across active v1.2 prose (excluding historical 00-stage0-plan.md and historical RC/PRW rows)
$stalePhrases = @(
    'All native experiments remain planned and unexecuted',
    'every native result remains unexecuted',
    'No slice is reported implemented',
    'whole-book v1\.1 closure',
    'the v1\.1 release manifest',
    'separable for the later OLE DB provider',
    'separable for the later CalcDb OLE DB provider',
    'r-q109/async-lock-wait-cancel'
)
foreach ($entry in $allFiles) {
    if ($entry.name -eq '00-stage0-plan.md') { continue }
    $lineNo = 0
    foreach ($line in $fileLinesCache[$entry.name]) {
        $lineNo++
        if ($line -match '^\| (RC-(0[1-9]|[123]\d)|PRW-|v1\.0|v1\.1)\b') { continue }
        foreach ($phrase in $stalePhrases) {
            if ($line -match $phrase) {
                Add-Err "$($entry.name):$lineNo stale v1.1 / invalid phrase: '$phrase'"
            }
        }
    }
}

# 8d. Check no unexpected extra .md files exist in docs/book and companion guide matches manifest review filename
$expectedMdSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $allFiles) { [void]$expectedMdSet.Add($entry.name) }
foreach ($diskMd in (Get-ChildItem -LiteralPath $BookDir -Filter '*.md' -File)) {
    if (-not $expectedMdSet.Contains($diskMd.Name)) {
        Add-Err "Unexpected extra Markdown file in docs/book: $($diskMd.Name)"
    }
}
$expectedReviewFile = 'A-05-review.v1.4.md'
if ($fileTextCache['calcdb-render-and-review-prompts.md'] -notmatch [regex]::Escape($expectedReviewFile)) {
    Add-Err "calcdb-render-and-review-prompts.md does not reference expected review deliverable '$expectedReviewFile'"
}
if ($fileTextCache['calcdb-render-and-review-prompts.md'] -match 'A-05-review\.claude-fable-5\.2\.v1\.2\.md') {
    Add-Err "calcdb-render-and-review-prompts.md still references mismatched 'A-05-review.claude-fable-5.2.v1.2.md'"
}

# 8e. Check A-03 quoted Part I headings exist in the cited Part I chapter (supporting multi-chapter cells)
foreach ($line in $fileLinesCache['A-03-reconciliation-audit.md']) {
    if ($line -match '^\|\s*RQ-[A-Z0-9-]+\s*\|') {
        $cols = ($line.Trim('|') -split '\|') | ForEach-Object { $_.Trim() }
        if ($cols.Count -lt 6 -or $cols[1] -match '^\d{3}:') { continue }
        $p1Cell = $cols[3]
        $segMatches = [regex]::Matches($p1Cell, '\[(I-\d\d)\]\((I-\d\d-[a-z-]+\.md)\):')
        for ($s = 0; $s -lt $segMatches.Count; $s++) {
            $m = $segMatches[$s]
            $p1File = $m.Groups[2].Value
            $startIdx = $m.Index + $m.Length
            $endIdx = if ($s + 1 -lt $segMatches.Count) { $segMatches[$s + 1].Index } else { $p1Cell.Length }
            $segment = $p1Cell.Substring($startIdx, $endIdx - $startIdx)
            $quotes = [regex]::Matches($segment, '“([^”]+)”')
            if ($fileTextCache.ContainsKey($p1File)) {
                $p1Text = $fileTextCache[$p1File]
                foreach ($q in $quotes) {
                    $heading = $q.Groups[1].Value
                    if ($p1Text -notmatch "(?m)^#{1,4}\s+$([regex]::Escape($heading))\s*$") {
                        Add-Err "A-03 quoted Part I heading '$heading' not found in $p1File"
                    }
                }
            }
        }
    }
}

# 9. Manifest write or verify
$manifestPath = Join-Path $BookDir 'book-manifest.v1.4.json'
$manifestObj = [ordered]@{
    book = 'The Book of CalcDb'
    version = 'v1.4'
    release_date = '2027-01-02'
    release_type = 'empirically grounded, language-neutral design manuscript with compiled expression bytecode VM, ReadView-per-PublishedSerial lazy snapshots, ExternalPollThrottle, on-demand LazySqlTempStore, governed AcceptedDifference ledger, two-tier/r-q130 prefix-leaf splits, sealed r-q124..r-q130 contracts, W-14 unified cost-based query planner, and formally demarcated A-04 Large-File Mode extension addendum'
    archive = 'calcdb-book.v1.4.zip'
    pdf_to_create = 'The-Book-of-CalcDb.v1.4.pdf'
    independent_review_to_request = 'A-05-review.v1.4.md'
    historical_independent_review_input = 'A-04-review.claude-fable-5.2.v1.0.md'
    reading_order = @($allFiles | ForEach-Object { $_.name })
    book_content_order = @($bookContentOrder | ForEach-Object { $_.name })
    companion_files = @($companionFiles | ForEach-Object { $_.name })
    source_file_count = $allFiles.Count
    book_content_file_count = $bookContentOrder.Count
    archive_member_count = $allFiles.Count + 1
    text_encoding = 'UTF-8'
    line_endings = 'LF'
    hash_algorithm = 'SHA-256'
    hash_scope = 'Complete exact bytes of every listed Markdown file. This manifest, the containing archive, separately supplied inputs and derived PDF/review outputs are excluded from the hash list.'
    sealed_ace16_evidence_records = 5706
    sealed_ace16_evidence_folders = 214
    unexecuted_experiment_domains = @('R-WASM-1 (live browser OPFS/SAB/Web Locks)', 'R-CRASH-1 (hardware power-loss / kernel-driver cuts)', 'R-LOCK-4/WRITE-NET (multi-machine SMB network shares)')
    figures_render_verified = $false
    rendering_evidence = 'Figures are rendered by the PDF build (deferred follow-up); its report records actual inspection coverage. This source release produces no PDF or visual-inspection result.'
    files = $manifestEntries
}

if ($WriteManifest) {
    $json = ($manifestObj | ConvertTo-Json -Depth 6) -replace "`r`n", "`n"
    $json = $json.TrimEnd("`n") + "`n"
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($manifestPath, $json, $utf8NoBom)
    Write-Host "Wrote manifest: $manifestPath ($($manifestEntries.Count) files hashed)"
} else {
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        Add-Err "Missing manifest: $manifestPath (run with -WriteManifest)"
    } else {
        $existing = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($existing.files.Count -ne $manifestEntries.Count) {
            Add-Err "Manifest file count mismatch: manifest=$($existing.files.Count), expected=$($manifestEntries.Count)"
        } else {
            for ($i = 0; $i -lt $manifestEntries.Count; $i++) {
                $a = $existing.files[$i]
                $b = $manifestEntries[$i]
                if ($a.name -ne $b.name -or $a.bytes -ne $b.bytes -or $a.sha256 -ne $b.sha256) {
                    Add-Err "Manifest mismatch for $($b.name): manifest=($($a.bytes), $($a.sha256)) vs disk=($($b.bytes), $($b.sha256))"
                }
            }
        }
    }
}

Write-Host "=== Book v1.4 Mechanical Verification ==="
Write-Host "BookDir       : $BookDir"
Write-Host "Markdown files: $($allFiles.Count) ($($bookContentOrder.Count) book-content + $($companionFiles.Count) companion)"
Write-Host "Links checked : $checkedLinks"
Write-Host "RQ parity     : I-16=$($i16Core.Count)+$($i16Large.Count) vs A-03=$($a03Core.Count)+$($a03Large.Count)"
Write-Host "A-01 sources  : $a01Total active (Fact=$($a01Counts['Fact']), Concept=$($a01Counts['Concept']), CodeReuse=$($a01Counts['Code reuse']))"
Write-Host "A-02 cards    : $($a02Cards.Count) headings (33 core active + R-CRASH-2 + R-LARGE-1)"
Write-Host "II-16 slices  : $ii16ActiveSlices core active"
Write-Host "Warnings      : $($warnings.Count)"
Write-Host "Errors        : $($errors.Count)"

foreach ($w in $warnings) { Write-Warning $w }
foreach ($e in $errors) { Write-Host "ERROR: $e" -ForegroundColor Red }

if ($errors.Count -gt 0) {
    exit 1
}
Write-Host "PASS: Book v1.4 mechanical integrity verified." -ForegroundColor Green
