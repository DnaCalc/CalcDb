# Process indicators for the reflection table at an organizer handover (The Plan §4, docs/work/process-log.md). It reads
# git, the register, the landing-run ledger that tools/landing-check.ps1 writes and the compare baselines, and prints a
# Markdown table with each indicator's trigger line. The session indicators (organizer calls per landing, reviewer
# findings, children stopped for a record, merge minutes) come from `alta session report` and are filled in by hand.
#
#   pwsh tools/process-indicators.ps1                     # the last 24 hours
#   pwsh tools/process-indicators.ps1 -Since 2026-11-21
param([string] $Since = (Get-Date).AddDays(-1).ToString('yyyy-MM-dd HH:mm'))
$ErrorActionPreference = 'Stop'
$repo = (git rev-parse --show-toplevel).Trim()

# Lines changed per layer (added + deleted), from git; evidence/ and probes/ are counted in files.
$engine = '^src/CalcDb\.(Com|Com\.Core|Com\.Dao|Com\.Ado|Sql|Isam|Format|Storage|Storage\.Windows|Values|Values\.Windows|Catalog|Expressions|Foundation)/'
$engineTests = '^tests/CalcDb\.(Com|Sql|Isam|Format|Storage|Values|Expressions)\.Tests/'
$process = '^(AGENTS\.md|CLAUDE\.md|docs/the-plan\.md|docs/work/(landing-check|process-log)\.md|tools/(landing-check|process-indicators)\.ps1)$'
$books = '^docs/work/(register|qualified|qualification-report|book-proposals)\.md$'
# The baseline TSVs are copies of a compare run's output: counted on their own, outside the share (process review,
# 2026-11-24: 3,242 of the 3,405 bookkeeping lines of organizer 12's window were baseline copies).
$generated = '^docs/work/compare-baseline.*\.tsv$'
$lines = @{ engine = 0; tests = 0; tooling = 0; process = 0; bookkeeping = 0; probeTool = 0; generated = 0 }
$evidenceFiles = 0
foreach ($row in git -C $repo log --since="$Since" --numstat --format= --no-renames) {
    if ($row -notmatch '^(\d+|-)\t(\d+|-)\t(.+)$') { continue }
    $n = $(if ($Matches[1] -eq '-') { 0 } else { [int] $Matches[1] + [int] $Matches[2] })
    $path = $Matches[3]
    if ($path -match '^(evidence|probes)/') { $evidenceFiles++ }
    elseif ($path -match $generated) { $lines.generated += $n }
    elseif ($path -match $engine) { $lines.engine += $n }
    elseif ($path -match $engineTests) { $lines.tests += $n }
    elseif ($path -match $process) { $lines.process += $n }
    elseif ($path -match $books) { $lines.bookkeeping += $n }
    elseif ($path -match '^(src|tests|tools)/') { $lines.tooling += $n; if ($path -like 'tools/CalcDb.Probes/*') { $lines.probeTool += $n } }
}
$all = $lines.engine + $lines.tests + $lines.tooling + $lines.process + $lines.bookkeeping
$share = if ($all) { ($lines.engine + $lines.tests) / $all } else { 0 }
$commits = @(git -C $repo log --since="$Since" --format=%h).Count

function ConvertFrom-UtcTimestamp([string] $Value) {
    [DateTime]::Parse($Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal)
}

# Landing checks: the first run of each name decides the first-pass rate; filtered runs are iterations, not landings.
$ledger = if (-not [string]::IsNullOrEmpty($env:LOCALAPPDATA)) { Join-Path $env:LOCALAPPDATA "CalcDb\landing-runs.tsv" } else { $null }
$sinceUtc = ([DateTime] $Since).ToUniversalTime()
$runs = if ($ledger -and (Test-Path $ledger)) { @(Import-Csv $ledger -Delimiter "`t" | Where-Object { (ConvertFrom-UtcTimestamp $_.utc) -ge $sinceUtc -and $_.filtered -eq 'False' }) } else { @() }
# A landing is a run in the check worktree (mode branch or files); a child's -InPlace self-checks are its own
# iterations and are counted apart (2026-11-25: their reruns had pulled the landing rate below its line).
$landingRuns = @($runs | Where-Object mode -ne 'inplace')
$selfRuns = @($runs | Where-Object mode -eq 'inplace')
$names = @($landingRuns | Group-Object name)
$firstPass = @($names | Where-Object { ($_.Group | Sort-Object utc | Select-Object -First 1).failed -eq '0' }).Count
$selfFailed = @($selfRuns | Where-Object failed -ne '0').Count
$secs = @($landingRuns | ForEach-Object { [int] $_.seconds } | Sort-Object)
$median = if ($secs.Count) { $secs[[int] [Math]::Floor($secs.Count / 2)] } else { $null }

# Compare baselines recorded in the window ("baseline NAME, N of M" in the commit subject).
$baselines = @(git -C $repo log --since="$Since" --reverse --format=%s -- docs/work/compare-baseline.tsv docs/work/compare-baseline-wide.tsv |
    Where-Object { $_ -match 'baseline .+, \d+ of \d+' } | ForEach-Object { $_ -replace '^.*baseline ', '' })

$status = Select-String (Join-Path $repo 'docs/work/register.md') -Pattern '\| (done|partial|ready|blocked|not started)[^|]*\|' |
    ForEach-Object { $_.Matches[0].Groups[1].Value } | Group-Object | ForEach-Object { "$($_.Name) $($_.Count)" }
$bins = if (-not [string]::IsNullOrEmpty($env:LOCALAPPDATA)) { Join-Path $env:LOCALAPPDATA "CalcDb\compare-bin" } else { $null }
$snapshots = if ($bins -and (Test-Path $bins)) { @(Get-ChildItem $bins -Directory).Count } else { 0 }
$tempDir = if (-not [string]::IsNullOrEmpty($env:TEMP)) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
$exports = if (Test-Path $tempDir) { @(Get-ChildItem $tempDir -Directory -Filter 'calcdb-land-*' | Where-Object Name -ne 'calcdb-land-out').Count } else { 0 }

function Pct($x) { "{0:P0}" -f $x }
"## Indicators since $Since ($commits commits)"
""
"| Indicator | Value | Review when |"
"| --- | --- | --- |"
"| Engine share of changed lines (engine and its tests, of all but evidence and baseline copies) | $(Pct $share) ($($lines.engine + $lines.tests) of $all) | below two thirds over a day |"
"| Lines changed: engine / tests / tooling (of it probes) / process / bookkeeping | $($lines.engine) / $($lines.tests) / $($lines.tooling) ($($lines.probeTool)) / $($lines.process) / $($lines.bookkeeping); baseline copies $($lines.generated) | probe tooling above the engine for a week |"
"| Evidence and probe files changed | $evidenceFiles | - |"
"| Landings checked; passed on the first run | $($names.Count); $(if ($names.Count) { Pct ($firstPass / $names.Count) } else { '-' }) | below 70% |"
"| Children's self-checks; failed | $($selfRuns.Count); $selfFailed | - |"
"| Landing check duration (median of $($secs.Count) runs) | $(if ($null -ne $median) { "$median s" } else { '-' }) | above 3 min |"
"| Compare baselines (first, last) | $(if ($baselines.Count) { "$($baselines[0]); $($baselines[-1])" } else { '-' }) | any loss nobody can explain: stop landing |"
"| Register rows | $($status -join ', ') | - |"
"| Leftover exports; compare snapshots | $exports; $snapshots | more than 5 leftover exports (about 1.2 GB each) |"
"| Organizer tool calls per landing; handovers | (alta session report) | above about 15; more than 2 a day |"
"| Reviewer findings applied per 1,000 lines, pooled over the window (declined ones named) | (reviews) | rising over three handovers, or above about 3 |"
"| Rules found wrong after landing | (register, process log) | more than one a day |"
"| Children stopped waiting for a record | (child reports) | more than one per stretch |"
"| Merge minutes per landing | (landings) | above 5 min |"
$acceptedTests = @(Get-ChildItem (Join-Path $repo 'tests') -Filter '*.cs' -Recurse -ErrorAction SilentlyContinue | Select-String -Pattern '\[Trait\("Category",\s*"AcceptedDifference"\)\]' -ErrorAction SilentlyContinue).Count
$acceptedRules = @(Select-String (Join-Path $repo 'src/CalcDb.Corpus/CallTraceComparison.cs') -Pattern '^\s*new\([A-Za-z0-9_]+,\s*"Owner,' -ErrorAction SilentlyContinue).Count

"| Book contradictions found | (book-proposals.md) | rising |"
"| AcceptedDifference tests; corpus rules | $acceptedTests; $acceptedRules | any new entry without explicit owner approval |"
