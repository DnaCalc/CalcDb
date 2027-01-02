using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Sql;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 153 Track 1 (<c>R-CAT-1</c>, <c>R-COMPLEX-1</c>, <c>R-REBUILD-1</c>, <c>R-SQL-1</c>, <c>R-SQL-2</c>):
/// <list type="bullet">
/// <item><c>evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb</c> (<c>9d43a9f66d.a1</c> p2 -> p3):
/// <see cref="CatalogRelationshipContext.NamesEqual"/> handles unpaired UTF-16 surrogates in sibling table names
/// (<c>[T&#xD800;]</c>) without throwing, unblocking <c>INSERT INTO Dt31 (K, C) VALUES (1, 'hello')</c>, <c>''</c>,
/// and 260->255 silent truncation on <c>TEXT(0)</c> with 0-finding <see cref="NativeImageComparison"/> parity.</item>
/// <item><c>evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where</c> (<c>c92cc58be8.a1</c> calls 181-184):
/// outer unqualified (<c>Id</c>) and qualified (<c>sub.Id</c>) references to duplicate-named derived-table columns fail
/// DAO <c>3079</c>; duplicate output alias fails <c>3062</c>; joined <c>INNER JOIN</c> <c>UPDATE</c> with a grouped
/// derived subquery fails <c>3073</c>.</item>
/// <item><c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c> (<c>354891b4ce.a1</c>
/// calls 93, 100, 107, 174; kept snapshots <c>after-cx-src-close</c>, <c>after-cx-compact</c>, <c>after-sql-close</c>):
/// filtered autocommit SQL <c>DELETE</c> on an ACCDB table with AppendOnly <c>VersionHistory_*</c> backing table,
/// <see cref="DatabaseCompactor.Compact"/> preserving <c>TypeInfo=0</c> on DAO/VersionHistory Memo columns, and ADO
/// <c>ALTER TABLE ADD COLUMN BIGINT</c> on an empty ACCDB table.</item>
/// </list>
/// </summary>
public sealed class Wave153R87Text0Q77DerivedAndComplexDeleteTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void R_q87_surrogate_sibling_table_and_text0_inserts_match_p3_structurally()
    {
        // evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb (9d43a9f66d.a1 p2 -> p3).
        Assert.False(CatalogRelationshipContext.NamesEqual("T\uD800", "Dt31"));
        Assert.True(CatalogRelationshipContext.NamesEqual("T\uD800", "t\uD800"));

        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q87-ready-gate",
            "ddl-drop-index-populated-surrogate-and-text0-accdb");
        byte[] p2 = snaps["p2"];
        byte[] p3 = snaps["p3"];

        string s260 = string.Concat(Enumerable.Repeat("0123456789", 26));
        Assert.Equal(260, s260.Length);

        byte[] candidateP3;
        using (var db = new WritableSqlFixture((byte[])p2.Clone()))
        {
            ActionOutcome ddl = ActionExecutor.Execute("CREATE TABLE Dt31 (K LONG, C TEXT(0))", db, options: 128);
            Assert.True(ddl.Succeeded, ddl.Failure?.ToString());

            ActionOutcome ins1 = ActionExecutor.Execute("INSERT INTO Dt31 (K, C) VALUES (1, 'hello')", db, options: 128);
            Assert.True(ins1.Succeeded, ins1.Failure?.ToString());

            ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO Dt31 (K, C) VALUES (2, '')", db, options: 128);
            Assert.True(ins2.Succeeded, ins2.Failure?.ToString());

            ActionOutcome ins3 = ActionExecutor.Execute($"INSERT INTO Dt31 (K, C) VALUES (3, '{s260}')", db, options: 128);
            Assert.True(ins3.Succeeded, ins3.Failure?.ToString());

            var rows = db.ReadSelect("SELECT K, C FROM Dt31 ORDER BY K");
            Assert.Equal(3, rows.Count);
            Assert.Equal("1", rows[0][0].Integer);
            Assert.Equal("hello", rows[0][1].Text);
            Assert.Equal("2", rows[1][0].Integer);
            Assert.Equal("", rows[1][1].Text);
            Assert.Equal("3", rows[2][0].Integer);
            Assert.Equal(s260[..255], rows[2][1].Text);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            candidateP3 = db.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(candidateP3, D).Problems);
        AssertNativeImageMatched("r-q87 p3", p3, candidateP3);
    }

    [Fact]
    public void R_q77_derived_table_ambiguous_columns_and_grouped_joined_update_match_oracle()
    {
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 181-184).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (Id LONG CONSTRAINT PK_T1 PRIMARY KEY, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T1 VALUES (1, 10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (Id LONG CONSTRAINT PK_T2 PRIMARY KEY, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T2 VALUES (1, 20)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE JP (Id LONG CONSTRAINT PK_JP PRIMARY KEY, Tot LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JP VALUES (1, 0)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE JC (Id LONG CONSTRAINT PK_JC PRIMARY KEY, PId LONG, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JC VALUES (10, 1, 5)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JC VALUES (11, 1, 7)", db, options: 128).Succeeded);

        // Call 181: unqualified Id from derived table exposing T1.Id and T2.Id -> DAO 3079.
        using (BoundSelect? b181 = BoundSelect.Prepare(
            "SELECT Id FROM (SELECT T1.Id, T2.Id FROM T1 INNER JOIN T2 ON T1.Id = T2.Id) AS sub",
            db,
            out SqlFailure? f181))
        {
            Assert.Null(b181);
            Assert.NotNull(f181);
            Assert.False(f181!.IsNotModelled);
            Assert.Equal(3079, f181.Number);
            Assert.Equal("The specified field 'Id' could refer to more than one table listed in the FROM clause of your SQL statement.", f181.Message);
        }

        // Call 182: qualified sub.Id from derived table exposing T1.Id and T2.Id -> DAO 3079.
        using (BoundSelect? b182 = BoundSelect.Prepare(
            "SELECT sub.Id FROM (SELECT T1.Id, T2.Id FROM T1 INNER JOIN T2 ON T1.Id = T2.Id) AS sub",
            db,
            out SqlFailure? f182))
        {
            Assert.Null(b182);
            Assert.NotNull(f182);
            Assert.False(f182!.IsNotModelled);
            Assert.Equal(3079, f182.Number);
            Assert.Equal("The specified field 'sub.Id' could refer to more than one table listed in the FROM clause of your SQL statement.", f182.Message);
        }

        // Call 183: duplicate explicit alias inside derived table -> DAO 3062.
        using (BoundSelect? b183 = BoundSelect.Prepare(
            "SELECT A FROM (SELECT T1.Id AS A, T2.Id AS A FROM T1 INNER JOIN T2 ON T1.Id = T2.Id) AS sub",
            db,
            out SqlFailure? f183))
        {
            Assert.Null(b183);
            Assert.NotNull(f183);
            Assert.False(f183!.IsNotModelled);
            Assert.Equal(3062, f183.Number);
            Assert.Equal("Duplicate output alias 'A'.", f183.Message);
        }

        // Call 184: INNER JOIN UPDATE with grouped derived subquery -> DAO 3073.
        ActionOutcome o184 = ActionExecutor.Execute(
            "UPDATE JP INNER JOIN (SELECT PId, SUM(V) AS SV FROM JC GROUP BY PId) AS s ON JP.Id = s.PId SET JP.Tot = s.SV",
            db,
            options: 128);
        Assert.False(o184.Succeeded);
        Assert.NotNull(o184.Failure);
        Assert.False(o184.Failure!.IsNotModelled);
        Assert.Equal(3073, o184.Failure.Number);
        Assert.Equal(SqlMessages.NotUpdateable, o184.Failure.Message);

        // Negative boundary: a single dotted column in a derived table does NOT falsely match by unqualified suffix
        // (stays an unbound implicit parameter, not a resolved column or 3079).
        using (BoundSelect? bSingleDot = BoundSelect.Prepare(
            "SELECT Id FROM (SELECT [T1.Id] FROM T1) AS sub",
            db,
            out SqlFailure? fSingleDot))
        {
            Assert.Null(fSingleDot);
            Assert.NotNull(bSingleDot);
            Assert.Single(bSingleDot!.Parameters);
            Assert.Equal("Id", bSingleDot.Parameters[0].Name);
        }

        // Negative boundary (Gate 4 Finding 1): dotted output column(s) NOT disambiguated by Collisions()
        // (e.g. same-source duplicate pair renamed to Expr1000 + T1.Id) do NOT falsely fail 3079 on outer Id / sub.Id.
        using (BoundSelect? bSameSource = BoundSelect.Prepare(
            "SELECT Id FROM (SELECT [T1.Id], [T1.Id] FROM T1) AS sub",
            db,
            out SqlFailure? fSameSource))
        {
            Assert.Null(fSameSource);
            Assert.NotNull(bSameSource);
            Assert.Single(bSameSource!.Parameters);
            Assert.Equal("Id", bSameSource.Parameters[0].Name);
        }

        // Sealed in r-q125-sql-clauses/action-joined-update-{accdb,mdb} (u07-join-der, u08-join-der-agg, u09-join-qagg):
        // non-grouped derived subquery binds (hitting duplicate-target guard when JC has multiple rows per PId),
        // while LEFT JOIN and 3-table joins with a grouped derived subquery fail ACE 3073 ("Operation must use an updateable query.").
        ActionOutcome nonGrouped = ActionExecutor.Execute(
            "UPDATE JP INNER JOIN (SELECT PId, V FROM JC) AS s ON JP.Id = s.PId SET JP.Tot = s.V",
            db,
            options: 128);
        Assert.False(nonGrouped.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", nonGrouped.Failure?.NotModelled);

        ActionOutcome leftJoinGrouped = ActionExecutor.Execute(
            "UPDATE JP LEFT JOIN (SELECT PId, SUM(V) AS SV FROM JC GROUP BY PId) AS s ON JP.Id = s.PId SET JP.Tot = s.SV",
            db,
            options: 128);
        Assert.False(leftJoinGrouped.Succeeded);
        Assert.Equal(3073, leftJoinGrouped.Failure?.Number);

        ActionOutcome threeTableGrouped = ActionExecutor.Execute(
            "UPDATE (JP LEFT JOIN T1 ON JP.Id = T1.Id) INNER JOIN (SELECT PId, SUM(V) AS SV FROM JC GROUP BY PId) AS s ON JP.Id = s.PId SET JP.Tot = s.SV",
            db,
            options: 128);
        Assert.False(threeTableGrouped.Succeeded);
        Assert.Equal(3073, threeTableGrouped.Failure?.Number);
    }

    [Fact]
    public void R_q77_appendonly_sql_delete_compactor_memo_typeinfo_and_ado_add_bigint_match_oracle()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1).
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q77-lab-ready-gate",
            "compactor-complex-self-fk-insert-select-and-group-expr");
        byte[] cxSrc = snaps["after-cx-src-close"];
        byte[] cxCompactExp = snaps["after-cx-compact"];

        // 1. CompactDatabase on kept after-cx-src-close: TCx AutoNumber=2, TCx.Notes and f_*_VersionHistory_*.Notes
        // preserve TypeInfo=0x0000, and SELECT returns the exact 3 rows of call 107. Only CalcDb.Corpus's raw
        // typeObjId comparison on dynamic MSysComplexTypeVH_* page ID remains (tracked outside CalcDb.Catalog).
        CompactResult compacted = DatabaseCompactor.Compact(
            cxSrc,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");
        Assert.NotNull(compacted.Image);
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        NativeImageVerdict compactVerdict = NativeImageComparison.Compare(cxCompactExp, compacted.Image!, D);
        Assert.Equal(ComparisonStatus.Matched, compactVerdict.Status);
        Assert.Empty(compactVerdict.Findings);
        foreach (InspectedTable aceTable in compactVerdict.OracleReport!.UserTables)
        {
            InspectedTable ourTable = compactVerdict.CandidateReport!.UserTables.Single(t => t.Entry.Name == aceTable.Entry.Name);
            Assert.Equal(aceTable.Definition.AutoNumber, ourTable.Definition.AutoNumber);
            Assert.Equal(aceTable.Definition.Columns.Count, ourTable.Definition.Columns.Count);
            for (int ci = 0; ci < aceTable.Definition.Columns.Count; ci++)
            {
                Assert.Equal(aceTable.Definition.Columns[ci].TypeInfo, ourTable.Definition.Columns[ci].TypeInfo);
            }
        }

        using (var dbCompacted = new WritableSqlFixture((byte[])compacted.Image!.Clone()))
        {
            TableDefinition tcx = dbCompacted.Table("TCx")!;
            Assert.Equal(2u, tcx.AutoNumber);
            ColumnDescriptor notesCol = tcx.FindColumn("Notes")!;
            Assert.Equal(NativeTypes.Memo, notesCol.TypeCode);
            Assert.Equal(0u, notesCol.TypeInfo);

            var rows = dbCompacted.ReadSelect(
                "SELECT Id, Title, Att.FileName AS FName, Tags.Value AS TagVal, Notes FROM TCx ORDER BY Id, Att.FileName, Tags.Value");
            Assert.Equal(3, rows.Count);
            Assert.Equal(("1", "p1", "q77-att1.txt", "alpha", "v3"), (rows[0][0].Integer, rows[0][1].Text, rows[0][2].Text, rows[0][3].Text, rows[0][4].Text));
            Assert.Equal(("1", "p1", "q77-att1.txt", "beta", "v3"), (rows[1][0].Integer, rows[1][1].Text, rows[1][2].Text, rows[1][3].Text, rows[1][4].Text));
            Assert.Equal(1, rows[2][3].Vt); // VT_NULL
            Assert.Equal(("2", "p2", "q77-att2.txt", "n2a"), (rows[2][0].Integer, rows[2][1].Text, rows[2][2].Text, rows[2][4].Text));
        }

        // 2. Filtered autocommit SQL DELETE on TCx (has Att + Tags + AppendOnly Notes VersionHistory_*) deletes both
        // parent row and f_*_VersionHistory_* / f_*_Att / f_*_Tags backing rows cleanly; unrecorded paths stay refused.
        using (var dbDel = new WritableSqlFixture((byte[])cxSrc.Clone()))
        {
            Assert.Equal(4u, ReadVersionHistoryRowCount(dbDel.Image.Snapshot()));
            Assert.Equal(2u, ReadTableRowCount(dbDel.Image.Snapshot(), "TCx"));

            // Negative boundary (Gate 4 Finding 3): multi-row dbFailOnError DELETE (Depth == 1 statement txn) stays refused.
            ActionOutcome delMulti = ActionExecutor.Execute("DELETE FROM TCx WHERE Id > 0", dbDel, options: 128);
            Assert.False(delMulti.Succeeded);
            Assert.Contains("ComplexRowDelete", delMulti.Failure!.Message, StringComparison.Ordinal);
            Assert.Equal(4u, ReadVersionHistoryRowCount(dbDel.Image.Snapshot()));
            Assert.Equal(2u, ReadTableRowCount(dbDel.Image.Snapshot(), "TCx"));

            // Deleting 'p2' cascades its 1 VersionHistory row ('n2a') and 1 Attachment row ('q77-att2.txt').
            ActionOutcome delP2 = ActionExecutor.Execute("DELETE FROM TCx WHERE Title = 'p2'", dbDel, options: 128);
            Assert.True(delP2.Succeeded, delP2.Failure?.ToString());
            Assert.Equal(1, delP2.RecordsAffected);
            Assert.Equal(3u, ReadVersionHistoryRowCount(dbDel.Image.Snapshot()));
            Assert.Equal(1u, ReadTableRowCount(dbDel.Image.Snapshot(), "TCx"));

            // Negative boundaries: BeginTrans filtered DELETE and BeginTrans unfiltered DELETE stay refused
            // (autocommit unfiltered DELETE FROM T with complex + AppendOnly is now admitted per evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 call 391).
            Assert.Null(dbDel.Workspace.BeginTrans());
            try
            {
                ActionOutcome delAllTxn = ActionExecutor.Execute("DELETE FROM TCx", dbDel, options: 128);
                Assert.False(delAllTxn.Succeeded);
                Assert.True(delAllTxn.Failure!.IsNotModelled);

                ActionOutcome delTxn = ActionExecutor.Execute("DELETE FROM TCx WHERE Title = 'p1'", dbDel, options: 128);
                Assert.False(delTxn.Succeeded);
                Assert.Contains("ComplexRowDelete", delTxn.Failure!.Message, StringComparison.Ordinal);
            }
            finally
            {
                dbDel.Workspace.Rollback();
            }

            // Deleting 'p1' cascades its 3 VersionHistory rows ('v1','v2','v3'), 1 Attachment row, and 2 Tags rows atomically.
            ActionOutcome delP1 = ActionExecutor.Execute("DELETE FROM TCx WHERE Title = 'p1'", dbDel, options: 128);
            Assert.True(delP1.Succeeded, delP1.Failure?.ToString());
            Assert.Equal(1, delP1.RecordsAffected);
            Assert.Equal(0u, ReadVersionHistoryRowCount(dbDel.Image.Snapshot()));
            Assert.Equal(0u, ReadTableRowCount(dbDel.Image.Snapshot(), "TCx"));

            Assert.Equal(MutationOpen.None, dbDel.Workspace.PublishCloseCommit(dbDel.Cache).Open);
            Assert.Empty(Inspector.Inspect(dbDel.Image.Snapshot(), D).Problems);
        }

        // 3. Call 174: ADO ALTER TABLE TNum9 ADD COLUMN C_BigInt BIGINT on an empty ACCDB table (after ADD COLUMN DECIMAL(18,4)).
        using (var dbSql = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute(
                "CREATE TABLE TNum9 (Id COUNTER CONSTRAINT PK_TNum9 PRIMARY KEY, Flag LONG, C_YesNo YESNO, C_Byte BYTE, C_Short SHORT, C_Long LONG, C_Sng SINGLE, C_Dbl DOUBLE, C_Cur CURRENCY)",
                dbSql,
                options: 128).Succeeded);

            ActionOutcome addDec = ActionExecutor.Execute(
                "ALTER TABLE TNum9 ADD COLUMN C_Dec DECIMAL(18, 4)",
                dbSql,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.True(addDec.Succeeded, addDec.Failure?.ToString());

            ActionOutcome addBigInt = ActionExecutor.Execute(
                "ALTER TABLE TNum9 ADD COLUMN C_BigInt BIGINT",
                dbSql,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.True(addBigInt.Succeeded, addBigInt.Failure?.ToString());

            TableDefinition tnum9 = dbSql.Table("TNum9")!;
            Assert.Equal(11, tnum9.Columns.Count);
            ColumnDescriptor bigIntCol = tnum9.FindColumn("C_BigInt")!;
            Assert.Equal(NativeTypes.BigInt, bigIntCol.TypeCode);
            Assert.Equal(8, bigIntCol.Length);
            Assert.Equal(1, tnum9.VariableColumns);

            // Verify version-5 upgrade and FCMin*Ver LvProp on TNum9.
            Assert.Equal(MutationOpen.None, dbSql.Workspace.PublishCloseCommit(dbSql.Cache).Open);
            byte[] sqlImg = dbSql.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(sqlImg, D).Problems);
            Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(sqlImg.AsSpan(20, 4)));

            NativeImageReport sqlReport = NativeImageInspector.VerifyStandalone(sqlImg, D);
            InspectedTable tnum9Report = sqlReport.UserTables.Single(t => t.Entry.Name == "TNum9");
            Assert.NotNull(tnum9Report.Properties);
            PropertyMap objMap = tnum9Report.Properties!.Maps.Single(m => m.Kind == PropertySectionKind.ObjectValues);
            Assert.Equal(3, objMap.Properties.Count);
            Assert.Contains(objMap.Properties, p => p.Name == "FCMinReadVer");
            Assert.Contains(objMap.Properties, p => p.Name == "FCMinWriteVer");
            Assert.Contains(objMap.Properties, p => p.Name == "FCMinDesignVer");

            // Negative boundaries: ADO ADD COLUMN DATETIME2, ADO ADD COLUMN BIGINT NOT NULL, and populated ADO ADD COLUMN BIGINT stay refused.
            ActionOutcome adoDt2 = ActionExecutor.Execute(
                "ALTER TABLE TNum9 ADD COLUMN C_Dt2 DATETIME2",
                dbSql,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.False(adoDt2.Succeeded);
            Assert.Equal("NotModelled.SchemaWriter", adoDt2.Failure?.NotModelled);

            ActionOutcome adoBigIntNn = ActionExecutor.Execute(
                "ALTER TABLE TNum9 ADD COLUMN C_Bi2 BIGINT NOT NULL",
                dbSql,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.False(adoBigIntNn.Succeeded);
            Assert.Equal("NotModelled.DdlAlterTable", adoBigIntNn.Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute(
                "INSERT INTO TNum9 (Flag, C_YesNo, C_Byte, C_Short, C_Long, C_Sng, C_Dbl, C_Cur, C_Dec) VALUES (1, True, 2, 3, 4, 1.5, 2.5, 10.25, 12.3456)",
                dbSql,
                options: 128).Succeeded);
            ActionOutcome adoBigIntPop = ActionExecutor.Execute(
                "ALTER TABLE TNum9 ADD COLUMN C_Bi3 BIGINT",
                dbSql,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.False(adoBigIntPop.Succeeded);
            Assert.Equal("NotModelled.SchemaWriter", adoBigIntPop.Failure?.NotModelled);
        }
    }

    private static uint ReadTableRowCount(byte[] image, string tableName)
    {
        CatalogEntry entry = ReadTableEntry(image, tableName);
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 64, out string? segFail)!;
        Assert.Null(segFail);
        TableDefinition def = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out string? defFail)!;
        Assert.Null(defFail);
        return def.RowCount;
    }

    private static uint ReadVersionHistoryRowCount(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry vhEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)vhEntry.Id, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 64, out string? segFail)!;
        Assert.Null(segFail);
        TableDefinition def = TableDefDecoder.Decode(seg, (uint)vhEntry.Id, D, out string? defFail)!;
        Assert.Null(defFail);
        return def.RowCount;
    }

    private static CatalogEntry ReadTableEntry(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        return cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(static p => p, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }
}
