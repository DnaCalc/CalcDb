# Emit a ranked source inventory of NotModelled.* sites as TSV. Run in pwsh 7 with its bundled Roslyn.
# Scores are heuristic estimates by code family (likelihood, oracle effort, implementation effort), not reachability claims.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$names = @{}
function Add-Candidate([string]$Name, [string]$Location, [string]$Kind) {
    if (!$names.ContainsKey($Name)) {
        $names[$Name] = [System.Collections.Generic.List[string]]::new()
    }
    $names[$Name].Add("$Kind@$Location")
}

$files = git -C $root ls-files -- 'src/*.cs'
if ($LASTEXITCODE -ne 0 -or !$files) { throw 'Could not enumerate CalcDb sources' }
foreach ($file in $files) {
    $source = [IO.File]::ReadAllText((Join-Path $root $file))
    $matchesInFile = [regex]::Matches($source, '"NotModell?ed\.([a-zA-Z0-9_.]*)(?=[:({"])')
    $enums = [regex]::Matches($source, 'enum (NotModelledCase|MutationOpen|FindOpen|IndexRefusal)\b')
    if (!$matchesInFile.Count -and !$enums.Count) { continue }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source)
    $syntax = $tree.GetRoot()
    foreach ($hit in $matchesInFile) {
        $token = $syntax.FindToken($hit.Index, $false)
        $interpolated = $token.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax] -and
            $token.Span.End -eq $hit.Index + 1
        if (!$interpolated -and ($token.SpanStart -ne $hit.Index -or
                $token.Parent -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax])) { continue }
        $name = $hit.Groups[1].Value
        $next = $source[$hit.Index + $hit.Length]
        if (!$name -and $next -ne '{') { continue } # prefix checks
        $concat = $next -eq '"' -and $token.Parent.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax] -and
            $token.Parent.Parent.OperatorToken.Text -eq '+'
        if ($next -eq '{' -or $name.EndsWith('.') -or $concat) { $name += '*' }
        $line = $token.GetLocation().GetLineSpan().StartLinePosition.Line + 1
        $kind = if ($name.Contains('*') -or $next -eq '(') { 'template' }
            elseif ($token.Parent.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.ConstantPatternSyntax]) { 'check' }
            elseif ($token.Parent.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax] -and
                $token.Parent.Parent.Parent.Parent.Expression -match '(\.Equals|\.StartsWith|\.EndsWith|\.Contains)$') { 'check' }
            elseif ($token.Parent.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax] -and
                $token.Parent.Parent.OperatorToken.Text -in '==','!=') { 'check' }
            else { 'literal' }
        Add-Candidate $name "$file#$line" $kind
        # Expand the two DAO member dispatch helpers at their literal call sites.
        $method = switch ($name) {
            'Edit.PendingAcross*' { 'EditPending' }
            'QueryRecordset*'     { 'UnionSnapshotNotSupported' }
        }
        if ($method) {
            foreach ($call in [regex]::Matches($source, "\b$method\(\x22(\w+)\x22\)")) {
                $callee = $syntax.FindToken($call.Index, $false)
                if ($callee.SpanStart -ne $call.Index -or $callee.ValueText -ne $method) { continue }
                $callerLine = $callee.GetLocation().GetLineSpan().StartLinePosition.Line + 1
                Add-Candidate ($name.TrimEnd('*') + $call.Groups[1].Value) "$file#$callerLine" 'member'
            }
        }
    }
    foreach ($hit in $enums) {
        $declaration = $syntax.FindToken($hit.Index, $false).Parent
        if ($declaration -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.EnumDeclarationSyntax]) { continue }
        $prefix = switch ($declaration.Identifier.Text) {
            'NotModelledCase' { 'Scalar' }
            'MutationOpen'   { 'Edit' }
            'FindOpen'       { 'Find' }
            'IndexRefusal'   { 'Index'; 'Seek' }
        }
        foreach ($item in $declaration.Members) {
            if ($item.Identifier.Text -eq 'None') { continue }
            $line = $item.GetLocation().GetLineSpan().StartLinePosition.Line + 1
            foreach ($family in $prefix) {
                # TableCursor.SetIndex / Seek and the DAO error mappings in BrowserQueryWriteCursors.
                if ($family -eq 'Seek' -and $item.Identifier.Text -notin 'KeyNotEncodable','SortOrderNotModelled','Storage') { continue }
                if ($family -eq 'Index' -and $item.Identifier.Text -ne 'Storage') { continue }
                Add-Candidate "$family.$($item.Identifier.Text)" "$file#$line" 'enum'
            }
        }
    }
}

# Each line gives a family, likelihood, ACE difficulty, implementation difficulty, and regex.
# Ordered from specific scenarios to fallbacks. These are estimates, never claims of reachability.
$rules = @'
DAO-partial-count 5 1 2 ^QueryRecordCount\.(UnorderedDynasetMove|TopPartialMove|DistinctPartialMove|ForwardOnly)$
DAO-summary-count 5 1 2 ^QueryRecordCount\.(UngroupedAggregate|GroupByHaving|GroupByWithoutOrderBy|DistinctWithoutOrderBy|TopWithoutOrderBy|GroupByTopPartialMove)$
DAO-join-count 5 2 3 ^QueryRecordCount\.(Join|InnerJoin|Mdb)
DAO-combined-count 4 2 2 ^QueryRecordCount\.(Union|Distinct|GroupBy|Subquery|TopPercent|Crosstab|NoFrom)
DAO-count-errors 2 3 4 ^QueryRecordCount
DAO-field-info 5 2 3 ^(QueryField(Attributes|Source|Size|Properties|DataUpdatable)|Field(Attributes|Source|Size\.ExpressionType|DataUpdatable|Required|Properties\.ColumnOrigin))
DAO-position 4 2 2 ^(QueryRecordset(AbsolutePosition|PercentPosition)|QueryBookmarkable|GetRowsAtBof|MoveFirst|MoveLast|MovePrevious)
ADO-common-count 4 2 2 ^AdoRecordCount\.(Client(Distinct|GroupBy|Top)|DistinctOrderBy|Join|Union|GroupBy|TopWithout|Ungrouped|Mdb)
ADO-count 3 2 3 ^AdoRecordCount
DAO-fetch 4 2 3 ^(GetRows(CursorType|Cell|Unshrunk|FetchFailure)|QueryRecordset(Bookmark$|Requery$|Clone$|Find$)|Collect)
DAO-find 4 2 3 ^(Find|Seek|QueryRecordsetFind)
SQL-join-order 5 3 4 ^(RowOrder|DynasetOrder\.(BothSides|Compound|OrEqualities|ParameterRange|RangeShape)|JoinSize)
SQL-sort 4 3 4 ^(DynasetOrder|MixedOrder|IndexedLike|SortOrder|Distinct|Union|Grouped)
SQL-expressions 4 2 3 ^(Scalar\.(Boolean|Null|Date|Text|Long|Numeric)|Function$|AggregateArgumentType|ParameterMarker)
SQL-queries 4 2 4 ^(Subquery|Derived|SqlSyntax|Join|OrderBy|GroupBy|Domain|Having|Select|Outer|Top)
DAO-parameters 4 2 3 ^(QueryDef(Parameter|ValueParameter|QuestionParameter|FieldsAfterOpen|OpenRecordset|Join|Having|Union|Subquery)|Parameter)
DAO-saved-query 3 3 4 ^QueryDef
DAO-edit 4 3 4 ^(Edit\.(Conversion|Default|Rule|ColumnType)|QueryUpdatable|QueryRecordset(Edit|Join|Update))
SQL-functions 4 2 3 ^(IsDate|IsNumeric|InStrStartBound|ReplaceCount|MinEmptyText|MinMaxSpelling|ConditionValue|PredicateValue|CriteriaType|TypeNameTag|VarTypeTag)
SQL-clauses 3 2 4 ^(Correlated|Quantified|Crosstab|Pivot|OnConjuncts|MixedFrom|NoFrom|ArmOrderBy|With|Aggregate|Alias|Alike|AndChain|DuplicateOutput|BangColumn)
DAO-call 3 2 3 ^(AbsolutePosition|PercentPosition|BeforeAndAfter|DaoAttached|DaoCreate|HeldQuery|CacheStart|Requeried|LastModified|OriginalValue|ForwardOnly|SavedQuery|TemporaryQuery|TableCursor|TableGet|FillCache)
Infrastructure 1 5 5 (Host|Jspi|Reentry|Unqualified|Encryption|Crypto|Password|Salvage|Damaged|Platform|Continuation|Transfer|Portable|Grant|WebLock|WindowsTarget)
Data-integrity 1 4 5 (Corrupt|Truncated|TooLarge|UnknownVersion|Malformed|OverflowPage|BadPage|PageSplit|Codec|UnsupportedFormat|InvalidHeader)
External-environment 1 5 5 (Browser|Network|Smb|Remote|ExternalDriver|Crash|PowerLoss|Wasm)
Multi-session 3 5 5 (CrossSession|CrossProcess|Transaction|Txn|Rollback|Commit|LockConflict|InTransaction|BeginTrans|Stale|Concurrent)
Linked-tables 3 4 4 (Linked|ExternalSource|PassThrough|OdbcLink)
Complex-fields 2 3 4 (Complex|Attachment|Mvf|AppendOnlyHistory|Calculated|MultiValue|ExtendedDate|BigInt)
ADO-update 3 4 4 ^Ado.*(Update|Batch|Resync|Conflict|Lock|Async|Cancel|Delete|Edit|AppendChunk|RecordsetSave)
ADO-read 4 2 3 ^Ado(GetRows|GetString|Move|AbsolutePosition|Bookmark|Field|Collect|Recordset|ConnectionOpen)
ADO-schema 2 3 4 ^Adox
ADO 3 3 3 ^Ado
Schema-write 3 4 5 ^(Ddl|Schema|MakeTable|Create|Drop|Alter|Draft|TableDef|Relation|Index|Insert|Delete|Update|Action|Execute)
DAO-metadata 3 2 3 ^(Field|Property|Properties|QueryField)
DAO-read 3 3 3 ^(Get|Move|Clone|QueryRecordset|Query|Recordset|Cursor|Snapshot|Bookmark|Open|Requery)
Storage 2 4 5 ^(Compact|Edit|Mutation|Storage|Page|Catalog|Sort|Append|Default|Identity)
Interop 2 3 4 ^(OleDb|Odbc|Com|Native|Managed)
SQL-other 3 3 4 ^(Scalar|Sql|Expression|Binary|Decimal|String|Format|Value)
Other 2 3 4 .
'@ -split '\r?\n' | ForEach-Object { ,($_ -split ' ',5) }

$rows = foreach ($name in $names.Keys) {
    $sites = $names[$name]
    $first = $sites.Where({ $_ -notlike 'check@*' },'First')
    $reference = if ($first.Count) { $first[0] } else { $sites[0] }
    $kind, $location = $reference -split '@',2
    foreach ($rule in $rules) {
        if ($name -cmatch $rule[4]) { break }
    }
    $area, [int]$likelihood, [int]$oracle, [int]$implementation, $pattern = $rule
    if ($kind -eq 'check') { $area = 'Check-only' }
    $excluded = $name -in 'AdoProvider','UserLevelSecurity','OdbcWorkgroupSecurity','OleDbWorkgroupSecurity'
    [pscustomobject]@{
        Score = if ($excluded -or $kind -eq 'check') { 0 } else { 4 * $likelihood + (6 - $oracle) + 2 * (6 - $implementation) }
        Likelihood = $likelihood
        Oracle = $oracle
        Implementation = $implementation
        Cluster = if ($excluded) { 'Retain-by-scope' } else { $area }
        Name = "NotModelled.$name"
        Kind = $kind
        Sites = $sites.Count
        Source = $location
    }
}
$rows | Sort-Object -Property @{Expression='Score';Descending=$true},Cluster,Name -Culture en-US |
    ConvertTo-Csv -Delimiter ([char]9) -UseQuotes AsNeeded
