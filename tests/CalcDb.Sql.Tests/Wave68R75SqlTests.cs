using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 68 / <c>r-q75-lab-ready-gate</c> parity tests across non-English collations (<c>0x040C</c>, <c>0x040A</c>,
/// <c>0x0406</c>, <c>0x041F</c>, <c>0x0413</c>), <c>CreateQueryDef</c>, exclusive DDL / <c>ALTER COLUMN</c> /
/// <c>DROP TABLE</c>, and Jet 4 MDB rollback / ACCDB LVAL / MakeTable / derived joins.
/// </summary>
public sealed class Wave68R75SqlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R75CollationRelPath =
        @"evidence\r-q75-lab-ready-gate\non-english-collations-keys-accdb\r-q75-lab-ready-gate.non-english-collations-keys-accdb.7c93677578.a1.json";

    private const string R75QDefsRelPath =
        @"evidence\r-q75-lab-ready-gate\createquerydef-params-joins-groupby-accdb\r-q75-lab-ready-gate.createquerydef-params-joins-groupby-accdb.0d71580177.a1.json";

    private const string R75ExclDdlRelPath =
        @"evidence\r-q75-lab-ready-gate\excl-ddl-alter-column-and-drop-counter-accdb\r-q75-lab-ready-gate.excl-ddl-alter-column-and-drop-counter-accdb.3b32fa1655.a1.json";

    private const string R75MdbRollbackLvalRelPath =
        @"evidence\r-q75-lab-ready-gate\mdb-readonly-rollback-large-dynaset-and-lval-accdb\r-q75-lab-ready-gate.mdb-readonly-rollback-large-dynaset-and-lval-accdb.1ca78a405e.a1.json";

    private const string R75MakeTableJoinRelPath =
        @"evidence\r-q75-lab-ready-gate\maketable-computed-join-aggs-and-derived-join-accdb\r-q75-lab-ready-gate.maketable-computed-join-aggs-and-derived-join-accdb.f3a72f48de.a1.json";

    [Theory]
    [InlineData(
        "pfr1",
        LocaleTextKeys.FrenchId,
        new[] { "9:à", "11:cœur", "12:coeur", "1:cote", "3:côte", "2:coté", "4:côté", "10:è", "6:élève", "7:été", "5:garçon", "8:Noël" },
        "SELECT Id, W FROM T WHERE W = 'côté' ORDER BY Id",
        new[] { "4:côté" },
        new[] { "côté|4|côté", "garçon|5|garçon", "Noël|8|Noël", "è|10|è" })]
    [InlineData(
        "pes1",
        LocaleTextKeys.SpanishId,
        new[] { "4:año", "1:árbol", "2:caña", "5:cielo", "6:chico", "7:luna", "8:llama", "9:nino", "3:niño" },
        "SELECT Id, W FROM T WHERE W = 'niño' ORDER BY Id",
        new[] { "3:niño" },
        new[] { "árbol|1|árbol", "chico|6|chico", "niño|3|niño" })]
    [InlineData(
        "pda1",
        LocaleTextKeys.DanishId,
        new[] { "8:über", "9:zebra", "1:æble", "2:Æble", "6:äpple", "7:öga", "3:øl", "4:år", "5:aar" },
        "SELECT Id, W FROM T WHERE W = 'æble' ORDER BY Id",
        new[] { "1:æble", "2:Æble" },
        new[] { "æble|1|æble", "øl|3|øl", "år|4|år" })]
    [InlineData(
        "ptr1",
        LocaleTextKeys.TurkishId,
        new[] { "10:ağaç", "6:çay", "9:güneş", "3:ılık", "4:Ilık", "5:ırmak", "1:İstanbul", "2:istanbul", "11:öğle", "8:şehir", "7:şeker", "12:üzüm" },
        "SELECT Id, W FROM T WHERE W = 'istanbul' ORDER BY Id",
        new[] { "1:İstanbul", "2:istanbul" },
        new[] { "İstanbul|1|İstanbul", "ılık|3|ılık", "şeker|7|şeker", "ağaç|10|ağaç" })]
    [InlineData(
        "pnl1",
        LocaleTextKeys.DutchId,
        new[] { "1:ijs", "4:ijssel", "3:ik", "2:ya", "6:ypsilon", "5:zaal" },
        "SELECT Id, W FROM T WHERE W = 'ijs' ORDER BY Id",
        new[] { "1:ijs" },
        new[] { "ijs|1|ijs", "ijssel|4|ijssel" })]
    public void R_q75_non_english_collations_order_by_where_and_seek_match_ace16(
        string handleName,
        ushort expectedLcid,
        string[] expectedOrdered,
        string whereSql,
        string[] expectedWhere,
        string[] seekChecks)
    {
        // 1. Verify directly against ACE 16's retained .accdb image from 7c93677578.a1.
        byte[] aceBytes = ReadHandle(R75CollationRelPath, handleName);
        using (var aceDb = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            Assert.Equal(expectedLcid, aceDb.SchemaSortOrder!.Value.Identifier);
            AssertCollationSelectAndSeek(aceDb, expectedOrdered, whereSql, expectedWhere, seekChecks);
        }

        // 2. Verify end-to-end creation from a blank synthesized locale ACCDB via SQL DDL + INSERT + ORDER BY + WHERE + Seek.
        TextSortOrder sortOrder = new(expectedLcid, 0, 0);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort cp));
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2027, 1, 1).ToOADate());
        byte[] blank = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, sortOrder, cp, ts), D);
        using var db = new WritableSqlFixture(blank);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (Id LONG PRIMARY KEY, W TEXT(40))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_W ON T (W)", db).Succeeded);

        using (var aceRead = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            foreach (CapturedValue[] row in aceRead.ReadSelect("SELECT Id, W FROM T ORDER BY Id"))
            {
                string escaped = row[1].Text!.Replace("'", "''", StringComparison.Ordinal);
                ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO T (Id, W) VALUES ({row[0].Integer}, '{escaped}')", db);
                Assert.True(ins.Succeeded, ins.Failure?.ToString());
            }
        }

        AssertCollationSelectAndSeek(db, expectedOrdered, whereSql, expectedWhere, seekChecks);
    }

    private static void AssertCollationSelectAndSeek(
        WritableSqlFixture db,
        string[] expectedOrdered,
        string whereSql,
        string[] expectedWhere,
        string[] seekChecks)
    {
        List<CapturedValue[]> ordered = db.ReadSelect("SELECT Id, W FROM T ORDER BY W, Id");
        Assert.Equal<string>(expectedOrdered, [.. ordered.Select(r => $"{r[0].Integer}:{r[1].Text}")]);

        List<CapturedValue[]> filtered = db.ReadSelect(whereSql);
        Assert.Equal<string>(expectedWhere, [.. filtered.Select(r => $"{r[0].Integer}:{r[1].Text}")]);

        TableDefinition tDef = db.Table("T")!;
        using TableCursor? cursor = db.OpenCursor(tDef, out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(IndexRefusal.None, cursor!.SetIndex("IX_W"));

        foreach (string spec in seekChecks)
        {
            string[] parts = spec.Split('|');
            string arg = parts[0];
            long expectedId = long.Parse(parts[1]);
            string expectedW = parts[2];

            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(arg.AsMemory()))], out bool found));
            Assert.True(found, $"Seek('=' '{arg}') failed");
            Assert.Equal(expectedId, cursor.Read("Id").Value!.Integer);
            Assert.Equal(expectedW, cursor.Read("W").Value!.Text);
        }
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    [Fact]
    public void R_q75_dao_indexes_append_datetime_and_double_unique_ignore_nulls()
    {
        // evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1):
        // Calls 21, 31: DAO Indexes.Append adds non-unique ASC DateTime IX_A_Dt (Flags=0x80) and Unique+IgnoreNulls ASC Double UX_A_Weight (Flags=0x83).
        // Calls 38-41: inserts (1, ..., 1.5), (2, ..., Null), (3, ..., Null), then (4, ..., 1.5) fails with ACE 3022.
        byte[] p0 = ReadHandle(R75QDefsRelPath, "p0");
        byte[] p3 = ReadHandle(R75QDefsRelPath, "p3");

        using var db = new WritableSqlFixture(p0);
        SchemaWriter writer = db.OpenSchemaWriter(out string? writerFail)!;
        Assert.Null(writerFail);

        SchemaOutcome ixDt = writer.CreateIndex(
            db.Workspace,
            new CreateIndexRequest("A", new NewIndex("IX_A_Dt", ["Dt"], PrimaryKey: false), SchemaRoute.Dao),
            0x40E6A2B93C4A6224UL);
        Assert.True(ixDt.Succeeded, ixDt.Refused?.NotWritten);
        db.OnSchemaPublished(ixDt.ExtentPages);

        SchemaOutcome uxWeight = writer.CreateIndex(
            db.Workspace,
            new CreateIndexRequest("A", new NewIndex("UX_A_Weight", ["Weight"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao),
            0x40E6A2B93C4A6224UL);
        Assert.True(uxWeight.Succeeded, uxWeight.Refused?.NotWritten);
        db.OnSchemaPublished(uxWeight.ExtentPages);

        TableDefinition aDef = db.Table("A")!;
        using var aceDb = new WritableSqlFixture(p3, readOnly: true);
        TableDefinition aceADef = aceDb.Table("A")!;

        Assert.Equal(aceADef.PhysicalIndexes.Count, aDef.PhysicalIndexes.Count);
        for (int i = 0; i < aceADef.PhysicalIndexes.Count; i++)
        {
            Assert.Equal(aceADef.PhysicalIndexes[i].Flags, aDef.PhysicalIndexes[i].Flags);
            Assert.Equal(aceADef.PhysicalIndexes[i].Columns, aDef.PhysicalIndexes[i].Columns);
        }
        Assert.Equal(
            aceADef.LogicalIndexes.OrderBy(l => l.Name).Select(l => (l.Name, l.IndexType, l.PhysicalNumber)),
            aDef.LogicalIndexes.OrderBy(l => l.Name).Select(l => (l.Name, l.IndexType, l.PhysicalNumber)));

        ActionOutcome ins1 = ActionExecutor.Execute("INSERT INTO A VALUES (1, 'N', True, #2025-01-10#, 100.00, 1.5)", db, options: 128);
        Assert.True(ins1.Succeeded, ins1.Failure?.ToString());
        ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO A VALUES (2, 'N', True, #2025-01-15#, 200.00, Null)", db, options: 128);
        Assert.True(ins2.Succeeded, ins2.Failure?.ToString());
        ActionOutcome ins3 = ActionExecutor.Execute("INSERT INTO A VALUES (3, 'S', False, #2025-01-20#, 50.00, Null)", db, options: 128);
        Assert.True(ins3.Succeeded, ins3.Failure?.ToString());

        ActionOutcome ins4Dup = ActionExecutor.Execute("INSERT INTO A VALUES (4, 'N', True, #2025-01-25#, 150.00, 1.5)", db, options: 128);
        Assert.False(ins4Dup.Succeeded);
        Assert.Equal(3022, ins4Dup.Failure!.Number);

        // Jet 4 MDB DAO extended key type remains refused (only ACCDB is recorded in 0d71580177.a1).
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(), D);
        using var mdb = new WritableSqlFixture(emptyMdb);
        ActionOutcome mdbTbl = ActionExecutor.Execute(
            "CREATE TABLE A (Id LONG CONSTRAINT PK_A PRIMARY KEY, Weight DOUBLE)",
            mdb,
            options: 128);
        Assert.True(mdbTbl.Succeeded, mdbTbl.Failure?.ToString());
        SchemaOutcome mdbDaoDouble = mdb.OpenSchemaWriter(out _)!.CreateIndex(
            mdb.Workspace,
            new CreateIndexRequest("A", new NewIndex("UX_A_Weight", ["Weight"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao),
            0x40E6A2B93C4A6224UL);
        Assert.NotNull(mdbDaoDouble.Refused);
    }

    [Fact]
    public void R_q75_createquerydef_params_joins_groupby_and_unaliased_transform()
    {
        // evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1):
        // Compiles every query definition shape recorded in 0d71580177.a1, verifies exact MSysQueries rows & QuerySql.Render parity
        // against ACE's saved p3 snapshot, and executes parameterized SELECT/UPDATE, aliased/nested LEFT/RIGHT JOINs, multi-col GROUP BY,
        // and unaliased TRANSFORM crosstab against p1/p3.
        // Start from closed snapshot p0 and replay the exact open session sequence of 0d71580177.a1
        // (calls 17..46: Indexes.Append + INSERTs, then calls 51..116: CreateQueryDef) so session extent
        // reservations match ACE's in-session state cleanly.
        byte[] p0 = ReadHandle(R75QDefsRelPath, "p0");
        byte[] p3 = ReadHandle(R75QDefsRelPath, "p3");

        using var aceDb = new WritableSqlFixture(p3, readOnly: true);
        QueryCatalog aceCat = QueryCatalog.Read(aceDb.Cache, D, CatalogBootstrap.Open(aceDb.Cache, D, aceDb.PageCount, out _)!, aceDb.PageCount, out string? catErr)!;
        Assert.Null(catErr);

        (string Name, string CreateSql, string ExpectedReopenedSql)[] querySpecs =
        [
            (
                "QParamsSel",
                "PARAMETERS [P Cur] Currency, [P Dbl] Double, [P Bool] Bit, [P Dt] DateTime, [PTxt] Text ( 20 ); SELECT Id, Code, Amt, Weight, Active, Dt FROM A WHERE Amt >= [P Cur] AND Weight >= [P Dbl] AND Active = [P Bool] AND Dt >= [P Dt] AND Code = [PTxt] ORDER BY Id",
                "PARAMETERS [P Cur] Currency, [P Dbl] IEEEDouble, [P Bool] Bit, [P Dt] DateTime, [PTxt] Text ( 20 );\r\nSELECT Id, Code, Amt, Weight, Active, Dt\r\nFROM A\r\nWHERE Amt >= [P Cur] AND Weight >= [P Dbl] AND Active = [P Bool] AND Dt >= [P Dt] AND Code = [PTxt]\r\nORDER BY Id;\r\n"
            ),
            (
                "QParamsUpd",
                "PARAMETERS [pCode] Text ( 20 ), [pDelta] Currency; UPDATE A SET Amt = Amt + [pDelta] WHERE Code = [pCode]",
                "PARAMETERS [pCode] Text ( 20 ), [pDelta] Currency;\r\nUPDATE A SET Amt = Amt + [pDelta]\r\nWHERE Code = [pCode];\r\n"
            ),
            (
                "QJoinLeft",
                "SELECT a.Id, a.Code, b.Tag, b.Val FROM A AS a LEFT JOIN B AS b ON a.Id = b.AId ORDER BY a.Id, b.Id",
                "SELECT a.Id, a.Code, b.Tag, b.Val\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nORDER BY a.Id, b.Id;\r\n"
            ),
            (
                "QJoinRight",
                "SELECT a.Code, b.Tag FROM A AS a RIGHT JOIN B AS b ON a.Id = b.AId ORDER BY b.Id",
                "SELECT a.Code, b.Tag\r\nFROM A AS a RIGHT JOIN B AS b ON a.Id = b.AId\r\nORDER BY b.Id;\r\n"
            ),
            (
                "QJoinNested",
                "SELECT a.Code, b.Tag, c.CNote FROM (A AS a INNER JOIN B AS b ON a.Id = b.AId) LEFT JOIN C AS c ON b.Id = c.BId ORDER BY a.Id, b.Id, c.Id",
                "SELECT a.Code, b.Tag, c.CNote\r\nFROM (A AS a INNER JOIN B AS b ON a.Id = b.AId) LEFT JOIN C AS c ON b.Id = c.BId\r\nORDER BY a.Id, b.Id, c.Id;\r\n"
            ),
            (
                "QJoinRightNested",
                "SELECT a.Code, b.Tag, c.CNote FROM A AS a RIGHT JOIN (B AS b RIGHT JOIN C AS c ON b.Id = c.BId) ON a.Id = b.AId ORDER BY c.Id",
                "SELECT a.Code, b.Tag, c.CNote\r\nFROM A AS a RIGHT JOIN (B AS b RIGHT JOIN C AS c ON b.Id = c.BId) ON a.Id = b.AId\r\nORDER BY c.Id;\r\n"
            ),
            (
                "QGroupMulti",
                "SELECT a.Id, a.Code, Count(b.Id) AS Cnt, Sum(b.Val) AS TotalVal FROM A AS a LEFT JOIN B AS b ON a.Id = b.AId GROUP BY a.Id, a.Code ORDER BY a.Id",
                "SELECT a.Id, a.Code, Count(b.Id) AS Cnt, Sum(b.Val) AS TotalVal\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nGROUP BY a.Id, a.Code\r\nORDER BY a.Id;\r\n"
            ),
            (
                "QXtUnaliased",
                "TRANSFORM Count(b.Id) SELECT a.Code FROM A AS a LEFT JOIN B AS b ON a.Id = b.AId GROUP BY a.Code PIVOT b.Tag",
                "TRANSFORM Count(b.Id)\r\nSELECT a.Code\r\nFROM A AS a LEFT JOIN B AS b ON a.Id = b.AId\r\nGROUP BY a.Code\r\nPIVOT b.Tag;\r\n"
            ),
        ];

        using var db = new WritableSqlFixture(p0);
        SchemaWriter initWriter = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o1 = initWriter.CreateIndex(db.Workspace, new CreateIndexRequest("A", new NewIndex("IX_A_Dt", ["Dt"], PrimaryKey: false), SchemaRoute.Dao), 0x40E6A2B93C4A6224UL);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten);
        db.OnSchemaPublished(o1.ExtentPages);
        SchemaOutcome o2 = db.OpenSchemaWriter(out _)!.CreateIndex(db.Workspace, new CreateIndexRequest("A", new NewIndex("UX_A_Weight", ["Weight"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao), 0x40E6A2B93C4A6224UL);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten);
        db.OnSchemaPublished(o2.ExtentPages);
        foreach (string ins in new[]
        {
            "INSERT INTO A VALUES (1, 'N', True, #2025-01-10#, 100.00, 1.5)",
            "INSERT INTO A VALUES (2, 'N', True, #2025-01-15#, 200.00, Null)",
            "INSERT INTO A VALUES (3, 'S', False, #2025-01-20#, 50.00, Null)",
            "INSERT INTO B VALUES (10, 1, 'X', 2.5)",
            "INSERT INTO B VALUES (11, 1, 'Y', 3.5)",
            "INSERT INTO B VALUES (12, 2, 'X', 4.5)",
            "INSERT INTO C VALUES (100, 10, 'c1')",
            "INSERT INTO C VALUES (101, 99, 'c_unmatched')",
        })
        {
            ActionOutcome insOut = ActionExecutor.Execute(ins, db, options: 128);
            Assert.True(insOut.Succeeded, $"{ins}: {insOut.Failure}");
        }

        foreach ((string name, string createSql, string expectedSql) in querySpecs)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(createSql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");

            SavedQuery aceQuery = aceCat.Queries.Single(q => q.Name == name);
            Assert.Equal(aceQuery.Family, compiled.Family);
            Assert.Equal(expectedSql, QuerySql.Render(aceQuery).Text);

            Assert.Equal(aceQuery.Rows.Count, compiled.Rows!.Count);
            for (int i = 0; i < aceQuery.Rows.Count; i++)
            {
                QueryRow exp = aceQuery.Rows[i];
                QueryRow act = compiled.Rows[i];
                Assert.Equal(exp.Attribute, act.Attribute);
                Assert.Equal(exp.Flag, act.Flag);
                if (exp.Attribute != QueryAttributes.Where && exp.LvExtra is null or 0 or 20)
                {
                    Assert.Equal(exp.LvExtra, act.LvExtra);
                }
                Assert.Equal(exp.Name1, act.Name1);
                Assert.Equal(exp.Name2, act.Name2);
                Assert.Equal(exp.Expression, act.Expression);
                Assert.Equal(exp.Order, act.Order);
            }

            SchemaOutcome createOutcome = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!),
                0x40E6A2B93C4A6224UL,
                0x40E6A2B93C4A6224UL,
                out _);
            Assert.True(createOutcome.Succeeded, $"{name}: {createOutcome.Refused?.NotWritten ?? $"{createOutcome.Accepted.Open}: {createOutcome.Accepted.Detail}"}");
            db.OnSchemaPublished(createOutcome.ExtentPages);
        }

        // Value parameter querydef (temp querydef in 0d71580177.a1 calls 88-98; saved DAO CreateQueryDef now admitted with Flag=0
        // per evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb 8117ccb851.a1 page 46 row 0cc0):
        QueryDefinitionCompilation valCompiled = QueryDefinitionCompiler.Compile("PARAMETERS pVal Value; SELECT pVal AS OutVal FROM A WHERE Id = 1");
        Assert.True(valCompiled.Succeeded, valCompiled.Failure?.ToString());
        QueryRow valParamRow = Assert.Single(valCompiled.Rows!, r => r.Attribute == QueryAttributes.Parameter);
        Assert.Equal("pVal", valParamRow.Name1);
        Assert.Equal((short)0, valParamRow.Flag);
        Assert.Null(valParamRow.LvExtra);
        nint bstrAnyVal = Marshal.StringToBSTR("AnyVal");
        try
        {
            List<CapturedValue[]> valRows = ReadSelectWithParams(
                db,
                "PARAMETERS pVal Value; SELECT pVal AS OutVal FROM A WHERE Id = 1",
                [new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrAnyVal }]);
            CapturedValue[] valRow = Assert.Single(valRows);
            Assert.Equal("AnyVal", valRow[0].Text);
        }
        finally
        {
            Marshal.FreeBSTR(bstrAnyVal);
        }

        // Execute QParamsSel with positional parameters matching PARAMETERS order (call 55-66 -> single row (1, 'N', 100m, 1.5d, true, 2025-01-10)):
        nint bstrN = Marshal.StringToBSTR("N");
        try
        {
            NativeVariant?[] selParams =
            [
                new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 500_000L },
                new NativeVariant { Vt = (ushort)VarType.R8, Double = 1.0 },
                new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 },
                new NativeVariant { Vt = (ushort)VarType.Date, Double = 45658.0 },
                new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrN },
            ];
            List<CapturedValue[]> selRows = ReadSelectWithParams(db, querySpecs[0].ExpectedReopenedSql, selParams);
            CapturedValue[] selRow = Assert.Single(selRows);
            Assert.Equal("1", selRow[0].Integer);
            Assert.Equal("N", selRow[1].Text);
            Assert.Equal(100m, ReadCy(selRow[2]));
            Assert.Equal(1.5d, ReadR8(selRow[3]));
            Assert.Equal("-1", selRow[4].Integer);
            Assert.Equal(45667d, ReadR8(selRow[5]));

            // Execute QParamsUpd (calls 76-83 -> RecordsAffected == 2):
            NativeVariant?[] updParams =
            [
                new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrN },
                new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 100_000L },
            ];
            ActionOutcome updOut = ActionExecutor.Execute(querySpecs[1].ExpectedReopenedSql, db, options: 128, parameters: updParams);
            Assert.True(updOut.Succeeded, updOut.Failure?.ToString());
            Assert.Equal(2, updOut.RecordsAffected);
        }
        finally
        {
            Marshal.FreeBSTR(bstrN);
        }

        // Execute QJoinLeft, QJoinRight, QJoinNested, QJoinRightNested, QGroupMulti, QXtUnaliased against p1 + upd:
        List<CapturedValue[]> jl = db.ReadSelect(querySpecs[2].ExpectedReopenedSql);
        Assert.Equal(4, jl.Count);
        Assert.Equal("3", jl[3][0].Integer);
        Assert.Equal("S", jl[3][1].Text);
        Assert.Equal((int)VarType.Null, jl[3][2].Vt);
        Assert.Equal((int)VarType.Null, jl[3][3].Vt);

        List<CapturedValue[]> jr = db.ReadSelect(querySpecs[3].ExpectedReopenedSql);
        Assert.Equal(["N:X", "N:Y", "N:X"], [.. jr.Select(r => $"{r[0].Text}:{r[1].Text}")]);

        List<CapturedValue[]> jn = db.ReadSelect(querySpecs[4].ExpectedReopenedSql);
        Assert.Equal(["N:X:c1", "N:Y:<null>", "N:X:<null>"], [.. jn.Select(r => $"{r[0].Text}:{r[1].Text}:{(r[2].Vt == (int)VarType.Null ? "<null>" : r[2].Text)}")]);

        List<CapturedValue[]> jrn = db.ReadSelect(querySpecs[5].ExpectedReopenedSql);
        Assert.Equal(["N:X:c1", "<null>:<null>:c_unmatched"], [.. jrn.Select(r => $"{(r[0].Vt == (int)VarType.Null ? "<null>" : r[0].Text)}:{(r[1].Vt == (int)VarType.Null ? "<null>" : r[1].Text)}:{r[2].Text}")]);

        List<CapturedValue[]> gm = db.ReadSelect(querySpecs[6].ExpectedReopenedSql);
        Assert.Equal(["1:N:2:6", "2:N:1:4.5", "3:S:0:<null>"], [.. gm.Select(r => $"{r[0].Integer}:{r[1].Text}:{r[2].Integer}:{(r[3].Vt == (int)VarType.Null ? "<null>" : ReadR8(r[3]).ToString(CultureInfo.InvariantCulture))}")]);

        List<CapturedValue[]> xt = ReadSelectWithParams(db, querySpecs[7].ExpectedReopenedSql);
        Assert.Equal(2, xt.Count);
        Assert.Equal(4, xt[0].Length);
        Assert.Equal("N", xt[0][0].Text);
        Assert.Equal((int)VarType.Null, xt[0][1].Vt);
        Assert.Equal("2", xt[0][2].Integer);
        Assert.Equal("1", xt[0][3].Integer);
        Assert.Equal("S", xt[1][0].Text);
        Assert.Equal("0", xt[1][1].Integer);
        Assert.Equal((int)VarType.Null, xt[1][2].Vt);
        Assert.Equal((int)VarType.Null, xt[1][3].Vt);

        // QDefSel -> QDefUpd -> QDefSel.SQL put (deferred) -> QDefUpd.Execute (calls 118-127 in 0d71580177.a1):
        QueryDefinitionCompilation qDefSelInit = QueryDefinitionCompiler.Compile("SELECT Id, Amt FROM A WHERE Id = 1");
        Assert.True(qDefSelInit.Succeeded);
        SchemaOutcome oDefSel = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace, new CreateQueryDefRequest("QDefSel", qDefSelInit.Family, qDefSelInit.Rows!), 0x40E6A2B93C4A6224UL, 0x40E6A2B93C4A6224UL, out _);
        Assert.True(oDefSel.Succeeded);
        db.OnSchemaPublished(oDefSel.ExtentPages);

        QueryDefinitionCompilation qDefUpd = QueryDefinitionCompiler.Compile("UPDATE A SET Amt = Amt + 1 WHERE Id = 1");
        Assert.True(qDefUpd.Succeeded);
        SchemaOutcome oDefUpd = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace, new CreateQueryDefRequest("QDefUpd", qDefUpd.Family, qDefUpd.Rows!), 0x40E6A2B93C4A6224UL, 0x40E6A2B93C4A6224UL, out _);
        Assert.True(oDefUpd.Succeeded);
        db.OnSchemaPublished(oDefUpd.ExtentPages);

        QueryDefinitionCompilation qDefSelPut = QueryDefinitionCompiler.Compile("SELECT Id, Amt FROM A WHERE Id <= 2 ORDER BY Id");
        Assert.True(qDefSelPut.Succeeded);
        SchemaOutcome oDefPut = db.OpenSchemaWriter(out _)!.UpdateQueryDefSql(
            db.Workspace, new UpdateQueryDefSqlRequest("QDefSel", qDefSelPut.Family, qDefSelPut.Rows!), 0x40E6A2B93C4A6224UL);
        Assert.True(oDefPut.Succeeded, oDefPut.Refused?.NotWritten ?? oDefPut.Accepted.Detail);
        db.OnSchemaPublished(oDefPut.ExtentPages);

        // Data write while QDefSel's UpdateQueryDefSql deferred commit is pending flushes the deferred catalog commit and commits the UPDATE.
        ActionOutcome defUpdOut = ActionExecutor.Execute("UPDATE A SET Amt = Amt + 1 WHERE Id = 1", db, options: 128);
        Assert.True(defUpdOut.Succeeded, defUpdOut.Failure?.ToString());
        Assert.Equal(1, defUpdOut.RecordsAffected);

        List<CapturedValue[]> afterDefUpd = db.ReadSelect("SELECT Id, Amt FROM A WHERE Id <= 2 ORDER BY Id");
        Assert.Equal(2, afterDefUpd.Count);
        Assert.Equal(111m, ReadCy(afterDefUpd[0][1]));
        Assert.Equal(210m, ReadCy(afterDefUpd[1][1]));

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
    }

    [Fact]
    public void R_q75_excl_ddl_alter_column_and_drop_counter_accdb()
    {
        byte[] ps0 = ReadHandle(R75ExclDdlRelPath, "ps0");
        byte[] pe0 = ReadHandle(R75ExclDdlRelPath, "pe0");
        byte[] pe1 = ReadHandle(R75ExclDdlRelPath, "pe1");
        byte[] pe2 = ReadHandle(R75ExclDdlRelPath, "pe2");
        byte[] ps1 = ReadHandle(R75ExclDdlRelPath, "ps1");
        byte[] ps3 = ReadHandle(R75ExclDdlRelPath, "ps3");
        byte[] ps5 = ReadHandle(R75ExclDdlRelPath, "ps5");
        byte[] ps6 = ReadHandle(R75ExclDdlRelPath, "ps6");
        byte[] ps7 = ReadHandle(R75ExclDdlRelPath, "ps7");
        const ulong ts = 0x40E6A2B93C4A6224UL;

        // 1. Exclusive session: TableDefs.Append (Parent + Child with draft PrimaryKey).
        using (WritableSqlFixture dbExcl0 = OpenExclusive(ps0, ts))
        {
            SchemaWriter w = dbExcl0.OpenSchemaWriter(out _)!;
            SchemaOutcome createParent = w.CreateTable(
                dbExcl0.Workspace,
                new CreateTableRequest(
                    "Parent",
                    [new NewField("Id", NewFieldType.Long), new NewField("Code", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Dao,
                    Indexes: [new NewIndex("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true)]),
                ts, ts);
            Assert.True(createParent.Succeeded, createParent.Refused?.NotWritten ?? createParent.Accepted.Detail);
            dbExcl0.OnSchemaPublished(createParent.ExtentPages);

            SchemaOutcome createChild = dbExcl0.OpenSchemaWriter(out _)!.CreateTable(
                dbExcl0.Workspace,
                new CreateTableRequest(
                    "Child",
                    [new NewField("Id", NewFieldType.Long), new NewField("ParentId", NewFieldType.Long), new NewField("CNote", NewFieldType.Text, Size: 40)],
                    SchemaRoute.Dao,
                    Indexes: [new NewIndex("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true)]),
                ts, ts);
            Assert.True(createChild.Succeeded, createChild.Refused?.NotWritten ?? createChild.Accepted.Detail);
            dbExcl0.OnSchemaPublished(createChild.ExtentPages);

            if (dbExcl0.Workspace.NeedsCloseCommit(dbExcl0.Cache))
            {
                Assert.Equal(MutationOpen.None, dbExcl0.Workspace.PublishCloseCommit(dbExcl0.Cache).Open);
            }
            Assert.NotNull(dbExcl0.Table("Parent"));
            Assert.NotNull(dbExcl0.Table("Child"));
        }

        // 2. Exclusive session on pe0: ADD CONSTRAINT FK, ADD COLUMN Qty SHORT, ADD COLUMN Tag TEXT(20).
        using (WritableSqlFixture dbExcl1 = OpenExclusive(pe0, ts))
        {
            foreach (string sql in new[]
            {
                "ALTER TABLE Child ADD CONSTRAINT FK_C_P FOREIGN KEY (ParentId) REFERENCES Parent (Id)",
                "ALTER TABLE Parent ADD COLUMN Qty SHORT",
                "ALTER TABLE Parent ADD COLUMN Tag TEXT(20)",
            })
            {
                ActionOutcome o = ActionExecutor.Execute(sql, dbExcl1, options: 128);
                Assert.True(o.Succeeded, $"{sql}: {o.Failure}");
            }
            if (dbExcl1.Workspace.NeedsCloseCommit(dbExcl1.Cache))
            {
                Assert.Equal(MutationOpen.None, dbExcl1.Workspace.PublishCloseCommit(dbExcl1.Cache).Open);
            }
            TableDefinition parent1 = dbExcl1.Table("Parent")!;
            Assert.Equal(["Id", "Code", "Qty", "Tag"], [.. parent1.Columns.Select(c => c.Name)]);
        }

        // 3. Exclusive session on pe1: ALTER COLUMN SHORT -> LONG -> TEXT(20), TEXT(20) -> TEXT(50), DROP CONSTRAINT FK_C_P, INSERT orphan.
        using (WritableSqlFixture dbExcl2 = OpenExclusive(pe1, ts))
        {
            foreach (string sql in new[]
            {
                "ALTER TABLE Parent ALTER COLUMN Qty LONG",
                "ALTER TABLE Parent ALTER COLUMN Tag TEXT(50)",
                "ALTER TABLE Parent ALTER COLUMN Qty TEXT(20)",
                "ALTER TABLE Child DROP CONSTRAINT FK_C_P",
                "INSERT INTO Child (Id, ParentId, CNote) VALUES (1, 999, 'orphan')",
            })
            {
                ActionOutcome o = ActionExecutor.Execute(sql, dbExcl2, options: 128);
                Assert.True(o.Succeeded, $"{sql}: {o.Failure}");
            }
            if (dbExcl2.Workspace.NeedsCloseCommit(dbExcl2.Cache))
            {
                Assert.Equal(MutationOpen.None, dbExcl2.Workspace.PublishCloseCommit(dbExcl2.Cache).Open);
            }

            TableDefinition parent2 = dbExcl2.Table("Parent")!;
            var qtyCol = parent2.Columns.Single(c => c.Name == "Qty");
            var tagCol = parent2.Columns.Single(c => c.Name == "Tag");
            Assert.Equal(NativeTypes.Text, qtyCol.TypeCode);
            Assert.Equal(40, qtyCol.Length);
            Assert.Equal(NativeTypes.Text, tagCol.TypeCode);
            Assert.Equal(100, tagCol.Length);

            List<CapturedValue[]> childRows = dbExcl2.ReadSelect("SELECT Id, ParentId, CNote FROM Child ORDER BY Id");
            CapturedValue[] orphan = Assert.Single(childRows);
            Assert.Equal("1", orphan[0].Integer);
            Assert.Equal("999", orphan[1].Integer);
            Assert.Equal("orphan", orphan[2].Text);

            using var acePe2 = new WritableSqlFixture(pe2, readOnly: true);
            List<CapturedValue[]> aceChildRows = acePe2.ReadSelect("SELECT Id, ParentId, CNote FROM Child ORDER BY Id");
            Assert.Single(aceChildRows);
        }

        // 4. Shared session on ps1: CREATE INDEX CURRENCY DESC, ALTER COLUMN SHORT->LONG->TEXT(20) preserving LvProp DefaultValue="5",
        //    DROP TABLE TempDrop freeing interior pages 42..45, and ALTER TABLE ADD CONSTRAINT PK reusing page 42.
        byte[] afterDropAndClose;
        using (var dbShared = new WritableSqlFixture((byte[])ps1.Clone()) { DateBitsProvider = () => ts })
        {
            foreach (string sql in new[]
            {
                "CREATE INDEX IX_TLv_Price ON TLv (Price DESC)",
                "ALTER TABLE TLv ADD COLUMN ExtraShort SHORT",
                "ALTER TABLE TLv ALTER COLUMN Title TEXT(120)",
                "ALTER TABLE TLv ALTER COLUMN Qty LONG",
                "ALTER TABLE TLv ALTER COLUMN Qty TEXT(20)",
            })
            {
                ActionOutcome o = ActionExecutor.Execute(sql, dbShared, options: 128);
                Assert.True(o.Succeeded, $"{sql}: {o.Failure}");
            }
            if (dbShared.Workspace.NeedsCloseCommit(dbShared.Cache))
            {
                Assert.Equal(MutationOpen.None, dbShared.Workspace.PublishCloseCommit(dbShared.Cache).Open);
            }

            // Check Qty.DefaultValue == "5" preserved in MSysObjects.LvProp and Title size == 120 (240 bytes) & ORDER BY Price DESC.
            TableDefinition tlv = dbShared.Table("TLv")!;
            Assert.Equal(240, tlv.Columns.Single(c => c.Name == "Title").Length);
            var sharedQty = tlv.Columns.Single(c => c.Name == "Qty");
            Assert.Equal(NativeTypes.Text, sharedQty.TypeCode);
            Assert.Equal(40, sharedQty.Length);
            CatalogSnapshot snapAfterAlter = CatalogBootstrap.Open(dbShared.Cache, D, dbShared.PageCount, out _, readProperties: true)!;
            CatalogEntry tlvEntry = snapAfterAlter.LocalTables(D).Single(e => e.Name == "TLv");
            PropertyBlob tlvProps = PropertyBlob.Read(tlvEntry.Properties!, out string? blobFail)!;
            Assert.Null(blobFail);
            PropertyMap qtyProps = tlvProps.Maps.Single(m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == "Qty");
            StoredProperty defaultProp = qtyProps.Properties.Single(p => p.Name == "DefaultValue");
            Assert.Equal("5", System.Text.Encoding.Unicode.GetString(defaultProp.Payload));

            List<CapturedValue[]> orderedRows = dbShared.ReadSelect("SELECT Id, Title, Qty, Price FROM TLv ORDER BY Price DESC");
            Assert.Equal(2, orderedRows.Count);
            Assert.Equal("2", orderedRows[0][0].Integer);
            Assert.Equal("Beta", orderedRows[0][1].Text);
            Assert.Equal("4", orderedRows[0][2].Text);
            Assert.Equal(20m, ReadCy(orderedRows[0][3]));
            Assert.Equal("1", orderedRows[1][0].Integer);
            Assert.Equal("Alpha", orderedRows[1][1].Text);
            Assert.Equal("2", orderedRows[1][2].Text);
            Assert.Equal(10.5m, ReadCy(orderedRows[1][3]));

            // DROP TABLE TempDrop (populated COUNTER table) -> live ps4 (page 1 unchanged from ps3) -> Close ps5 (interior pages 42..45 freed in page 1).
            byte[] page1BeforeDrop = dbShared.Image.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray();
            Assert.Equal(ps3.AsSpan(D.PageSize, D.PageSize).ToArray(), page1BeforeDrop);
            ActionOutcome dropOut = ActionExecutor.Execute("DROP TABLE TempDrop", dbShared, options: 128);
            Assert.True(dropOut.Succeeded, dropOut.Failure?.ToString());
            byte[] liveAfterDrop = dbShared.Image.Snapshot();
            Assert.Equal(page1BeforeDrop, liveAfterDrop.AsSpan(D.PageSize, D.PageSize).ToArray());

            Assert.True(dbShared.Workspace.NeedsCloseCommit(dbShared.Cache));
            Assert.Equal(MutationOpen.None, dbShared.Workspace.PublishCloseCommit(dbShared.Cache).Open);
            afterDropAndClose = dbShared.Image.Snapshot();
            // Compare page 1 usage map tail against ps4 vs ps5: freed pages 42..45 appear as bits 0x3C, 0x80 at offset 0x0FC5..0x0FC6.
            Assert.Equal(ps5.AsSpan(D.PageSize + 0x0FC0, 12).ToArray(), afterDropAndClose.AsSpan(D.PageSize + 0x0FC0, 12).ToArray());
        }

        // Reopen after DROP TABLE Close and add PK to TNoPk -> reuses interior free page 42 and reserves 40..71 cleanly.
        using (var dbAddPk = new WritableSqlFixture((byte[])afterDropAndClose.Clone()) { DateBitsProvider = () => ts })
        {
            ActionOutcome addPkOut = ActionExecutor.Execute("ALTER TABLE TNoPk ADD CONSTRAINT PK_TNoPk PRIMARY KEY (Id)", dbAddPk, options: 128);
            Assert.True(addPkOut.Succeeded, addPkOut.Failure?.ToString());

            byte[] liveAddPk = dbAddPk.Image.Snapshot();
            Assert.Equal(ps6.AsSpan(D.PageSize + 0x0FC0, 12).ToArray(), liveAddPk.AsSpan(D.PageSize + 0x0FC0, 12).ToArray());
            TableDefinition tNoPk = dbAddPk.Table("TNoPk")!;
            Assert.Single(tNoPk.LogicalIndexes);
            Assert.Equal((uint)42, tNoPk.PhysicalIndexes[tNoPk.LogicalIndexes[0].PhysicalNumber].RootPage);

            Assert.True(dbAddPk.Workspace.NeedsCloseCommit(dbAddPk.Cache));
            Assert.Equal(MutationOpen.None, dbAddPk.Workspace.PublishCloseCommit(dbAddPk.Cache).Open);
            byte[] closeAddPk = dbAddPk.Image.Snapshot();
            Assert.Equal(ps7.AsSpan(D.PageSize + 0x0FC0, 12).ToArray(), closeAddPk.AsSpan(D.PageSize + 0x0FC0, 12).ToArray());
        }
    }

    [Fact]
    public void R_q75_mdb_readonly_rollback_large_dynaset_and_accdb_lval()
    {
        byte[] pm0 = ReadHandle(R75MdbRollbackLvalRelPath, "pm0");
        byte[] pa0 = ReadHandle(R75MdbRollbackLvalRelPath, "pa0");
        byte[] pa3 = ReadHandle(R75MdbRollbackLvalRelPath, "pa3");

        // 1. Jet 4 MDB read-only DML failures (3073 / 3086).
        using (var roMdb = new WritableSqlFixture((byte[])pm0.Clone(), readOnly: true))
        {
            ActionOutcome roIns = ActionExecutor.Execute("INSERT INTO Enroll (StudentId, CourseId, ENote) VALUES (9, 9, 'ro')", roMdb, options: 128);
            Assert.False(roIns.Succeeded);
            Assert.Equal(3073, roIns.Failure!.ReadOnlyInfo?.Number ?? roIns.Failure!.Number);

            ActionOutcome roUpd = ActionExecutor.Execute("UPDATE Enroll SET ENote = 'x' WHERE EnrollId = 1", roMdb, options: 0);
            Assert.False(roUpd.Succeeded);
            Assert.Equal(3073, roUpd.Failure!.ReadOnlyInfo?.Number ?? roUpd.Failure!.Number);

            ActionOutcome roDel = ActionExecutor.Execute("DELETE FROM Enroll WHERE EnrollId = 1", roMdb, options: 0);
            Assert.False(roDel.Succeeded);
            Assert.Equal(3086, roDel.Failure!.ReadOnlyInfo?.Number ?? roDel.Failure!.Number);
        }

        // 2. Jet 4 MDB: BeginTrans -> INSERT -> 3022 -> Rollback AutoNumber preservation (EnrollId 5),
        //    DELETE FROM Emptiable (208) + BeginTrans -> INSERT -> Rollback, and BigMdb LVAL insert (529 rows).
        using (var rwMdb = new WritableSqlFixture((byte[])pm0.Clone()))
        {
            Assert.Null(rwMdb.Workspace.BeginTrans());
            ActionOutcome tempIns = ActionExecutor.Execute("INSERT INTO Enroll (StudentId, CourseId, ENote) VALUES (2, 1, 'temp')", rwMdb, options: 128);
            Assert.True(tempIns.Succeeded, tempIns.Failure?.ToString());
            Assert.Equal(1, tempIns.RecordsAffected);

            ActionOutcome dupIns = ActionExecutor.Execute("INSERT INTO Enroll (StudentId, CourseId, ENote) VALUES (1, 1, 'dup')", rwMdb, options: 128);
            Assert.False(dupIns.Succeeded);
            Assert.True(dupIns.Failure!.Number == 3022, $"Expected 3022 but got: {dupIns.Failure}");
            Assert.Equal(0, dupIns.RecordsAffected);

            ResolutionOutcome rb1 = rwMdb.Workspace.Rollback();
            Assert.True(rb1.Succeeded, rb1.Detail ?? rb1.Open.ToString());
            rwMdb.OnSchemaPublished(rwMdb.PageCount);

            ActionOutcome afterRb = ActionExecutor.Execute("INSERT INTO Enroll (StudentId, CourseId, ENote) VALUES (3, 1, 'after-rb')", rwMdb, options: 128);
            Assert.True(afterRb.Succeeded, afterRb.Failure?.ToString());
            List<CapturedValue[]> enrollRows = rwMdb.ReadSelect("SELECT EnrollId, StudentId, ENote FROM Enroll ORDER BY EnrollId");
            Assert.Equal(["1:1:ok1", "2:1:ok2", "5:3:after-rb"], [.. enrollRows.Select(r => $"{r[0].Integer}:{r[1].Integer}:{r[2].Text}")]);

            ActionOutcome delEmp = ActionExecutor.Execute("DELETE FROM Emptiable", rwMdb, options: 128);
            Assert.True(delEmp.Succeeded, delEmp.Failure?.ToString());
            Assert.Equal(208, delEmp.RecordsAffected);

            Assert.Null(rwMdb.Workspace.BeginTrans());
            ActionOutcome empIns = ActionExecutor.Execute("INSERT INTO Emptiable (V) VALUES (999)", rwMdb, options: 128);
            Assert.True(empIns.Succeeded, empIns.Failure?.ToString());
            ResolutionOutcome rb2 = rwMdb.Workspace.Rollback();
            Assert.True(rb2.Succeeded, rb2.Detail ?? rb2.Open.ToString());
            rwMdb.OnSchemaPublished(rwMdb.PageCount);

            List<CapturedValue[]> empCnt = rwMdb.ReadSelect("SELECT COUNT(*) AS N FROM Emptiable");
            Assert.Equal("0", empCnt[0][0].Integer);

            string longBody = "MDB-LARGE-DYNASET-LVAL-" + string.Concat(Enumerable.Repeat("0123456789", 30));
            ActionOutcome bigIns = ActionExecutor.Execute($"INSERT INTO BigMdb (Id, Tag, Body) VALUES (1001, 'dyn', '{longBody}')", rwMdb, options: 128);
            Assert.True(bigIns.Succeeded, bigIns.Failure?.ToString());
            List<CapturedValue[]> bigCnt = rwMdb.ReadSelect("SELECT COUNT(*) AS N FROM BigMdb");
            Assert.Equal("529", bigCnt[0][0].Integer);
            List<CapturedValue[]> bigRow = rwMdb.ReadSelect("SELECT Id, Tag, Body FROM BigMdb WHERE Id = 1001");
            Assert.Equal(longBody, bigRow[0][2].Text);

            if (rwMdb.Workspace.NeedsCloseCommit(rwMdb.Cache))
            {
                Assert.Equal(MutationOpen.None, rwMdb.Workspace.PublishCloseCommit(rwMdb.Cache).Open);
            }
        }

        // 3. ACCDB LVAL: DELETE 4..8, UPDATE Id=2 Notes -> Close (pa2/pa3) -> remaining 7 rows match Len(Notes).
        using (var rwLval = new WritableSqlFixture((byte[])pa0.Clone()))
        {
            ActionOutcome delLval = ActionExecutor.Execute("DELETE FROM Items WHERE Id >= 4 AND Id <= 8", rwLval, options: 128);
            Assert.True(delLval.Succeeded, delLval.Failure?.ToString());
            Assert.Equal(5, delLval.RecordsAffected);

            ActionOutcome updLval = ActionExecutor.Execute("UPDATE Items SET Notes = 'Updated after delete' WHERE Id = 2", rwLval, options: 128);
            Assert.True(updLval.Succeeded, updLval.Failure?.ToString());
            Assert.Equal(1, updLval.RecordsAffected);

            List<CapturedValue[]> liveRows = rwLval.ReadSelect("SELECT Id, Code, Len(Notes) AS NLen FROM Items ORDER BY Id");
            Assert.Equal(
                ["1:C01:248", "2:C02:20", "3:C03:256", "9:C09:256", "10:C10:244", "11:C11:256", "12:C12:248"],
                [.. liveRows.Select(r => $"{r[0].Integer}:{r[1].Text}:{r[2].Integer}")]);

            if (rwLval.Workspace.NeedsCloseCommit(rwLval.Cache))
            {
                Assert.Equal(MutationOpen.None, rwLval.Workspace.PublishCloseCommit(rwLval.Cache).Open);
            }

            using var reopen = new WritableSqlFixture(rwLval.Image.Snapshot(), readOnly: true);
            List<CapturedValue[]> closedRows = reopen.ReadSelect("SELECT Id, Code, Len(Notes) AS NLen FROM Items ORDER BY Id");
            using var acePa3 = new WritableSqlFixture(pa3, readOnly: true);
            List<CapturedValue[]> aceRows = acePa3.ReadSelect("SELECT Id, Code, Len(Notes) AS NLen FROM Items ORDER BY Id");
            Assert.Equal(
                [.. aceRows.Select(r => $"{r[0].Integer}:{r[1].Text}:{r[2].Integer}")],
                [.. closedRows.Select(r => $"{r[0].Integer}:{r[1].Text}:{r[2].Integer}")]);
        }
    }

    [Fact]
    public void R_q75_maketable_computed_join_aggs_and_derived_join_accdb()
    {
        byte[] pq0 = ReadHandle(R75MakeTableJoinRelPath, "pq0");
        using var db = new WritableSqlFixture((byte[])pq0.Clone());

        // 1. SELECT ... INTO with computed columns & GROUP BY aggregate.
        ActionOutcome mk1 = ActionExecutor.Execute("SELECT A, B * 1.5 AS CalcCur, CStr(A) AS CalcStr INTO TOut FROM TIn", db, options: 128);
        Assert.True(mk1.Succeeded, mk1.Failure?.ToString());
        Assert.Equal(3, mk1.RecordsAffected);

        TableDefinition tOut = db.Table("TOut")!;
        Assert.Equal(3, tOut.Columns.Count);
        Assert.Equal(NativeTypes.Long, tOut.Columns[0].TypeCode);
        Assert.Equal(NativeTypes.Double, tOut.Columns[1].TypeCode);
        Assert.False(tOut.Columns[1].IsFixed);
        Assert.Equal(8, tOut.Columns[1].Length);
        Assert.Equal(NativeTypes.Text, tOut.Columns[2].TypeCode);
        Assert.False(tOut.Columns[2].IsFixed);
        Assert.Equal(510, tOut.Columns[2].Length);

        List<CapturedValue[]> outRows = db.ReadSelect("SELECT A, CalcCur, CalcStr FROM TOut ORDER BY A");
        Assert.Equal(["1:15.75:1", "2:30:2", "3:7.875:3"], [.. outRows.Select(r => $"{r[0].Integer}:{ReadR8(r[1]).ToString(CultureInfo.InvariantCulture)}:{r[2].Text}")]);

        ActionOutcome mk2 = ActionExecutor.Execute("SELECT Grp, Sum(B) AS TotalB INTO TOutAgg FROM TIn GROUP BY Grp", db, options: 128);
        Assert.True(mk2.Succeeded, mk2.Failure?.ToString());
        Assert.Equal(2, mk2.RecordsAffected);

        TableDefinition tOutAgg = db.Table("TOutAgg")!;
        Assert.Equal(2, tOutAgg.Columns.Count);
        Assert.Equal(NativeTypes.Text, tOutAgg.Columns[0].TypeCode);
        Assert.Equal(20, tOutAgg.Columns[0].Length);
        Assert.Equal(NativeTypes.Currency, tOutAgg.Columns[1].TypeCode);
        Assert.False(tOutAgg.Columns[1].IsFixed);
        Assert.Equal(8, tOutAgg.Columns[1].Length);

        List<CapturedValue[]> aggOutRows = db.ReadSelect("SELECT Grp, TotalB FROM TOutAgg ORDER BY Grp");
        Assert.Equal(["G1:30.5", "G2:5.25"], [.. aggOutRows.Select(r => $"{r[0].Text}:{ReadCy(r[1]).ToString(CultureInfo.InvariantCulture)}")]);

        // 2. Join aggregate queries (floating SUM over join expr, LEFT JOIN GROUP BY, derived subquery join, saved QSubAgg join).
        List<CapturedValue[]> ragg1 = db.ReadSelect("SELECT SUM(C.Val * 1.5) AS S1, COUNT(*) AS N FROM P INNER JOIN C ON P.Id = C.PId");
        CapturedValue[] agg1Row = Assert.Single(ragg1);
        Assert.Equal(27.0, ReadR8(agg1Row[0]));
        Assert.Equal("3", agg1Row[1].Integer);

        List<CapturedValue[]> ragg2 = db.ReadSelect("SELECT P.Id, P.PName, SUM(C.Val) AS TotVal, AVG(C.Val) AS AvgVal, COUNT(C.Id) AS Cnt FROM P LEFT JOIN C ON P.Id = C.PId GROUP BY P.Id, P.PName ORDER BY P.Id");
        Assert.Equal(
            ["1:Alice:10.5:5.25:2", "2:Bob:7.5:7.5:1", "5:Eve:<null>:<null>:0"],
            [.. ragg2.Select(r => $"{r[0].Integer}:{r[1].Text}:{(r[2].Vt == (int)VarType.Null ? "<null>" : ReadR8(r[2]).ToString(CultureInfo.InvariantCulture))}:{(r[3].Vt == (int)VarType.Null ? "<null>" : ReadR8(r[3]).ToString(CultureInfo.InvariantCulture))}:{r[4].Integer}")]);

        List<CapturedValue[]> rder = db.ReadSelect("SELECT p.Id, p.PName, c.Tag, sub.MaxVal FROM (P AS p INNER JOIN C AS c ON p.Id = c.PId) INNER JOIN (SELECT PId, Max(Val) AS MaxVal FROM C GROUP BY PId) AS sub ON c.PId = sub.PId ORDER BY p.Id, c.Id");
        Assert.Equal(
            ["1:Alice:a:6.5", "1:Alice:b:6.5", "2:Bob:c:7.5"],
            [.. rder.Select(r => $"{r[0].Integer}:{r[1].Text}:{r[2].Text}:{ReadR8(r[3]).ToString(CultureInfo.InvariantCulture)}")]);

        List<CapturedValue[]> rsav = db.ReadSelect("SELECT p.Id, p.PName, s.SumVal, s.Cnt FROM P AS p INNER JOIN QSubAgg AS s ON p.Id = s.PId ORDER BY p.Id");
        Assert.Equal(
            ["1:Alice:10.5:2", "2:Bob:7.5:1"],
            [.. rsav.Select(r => $"{r[0].Integer}:{r[1].Text}:{ReadR8(r[2]).ToString(CultureInfo.InvariantCulture)}:{r[3].Integer}")]);
    }

    private sealed class ExclusivePublisherWrapper(IPublicationTarget inner) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
            => inner.Writable(cache, pages, out failure);
    }

    private static WritableSqlFixture OpenExclusive(byte[] image, ulong ts)
    {
        var db = new WritableSqlFixture((byte[])image.Clone()) { DateBitsProvider = () => ts };
        db.Workspace.Publisher = new ExclusivePublisherWrapper(db);
        return db;
    }

    private static List<CapturedValue[]> ReadSelectWithParams(WritableSqlFixture db, string sql, NativeVariant?[]? parameters = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, parameters, out SqlFailure? openFail);
        Assert.True(cursor is not null, openFail?.ToString());
        var rows = new List<CapturedValue[]>();
        for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            var row = new CapturedValue[cursor.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[c] = SqlFixture.Capture(v);
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }

    private static double ReadR8(CapturedValue v) =>
        BitConverter.ToDouble(Convert.FromHexString(v.Bits!));

    private static decimal ReadCy(CapturedValue v) =>
        decimal.FromOACurrency(BitConverter.ToInt64(Convert.FromHexString(v.Bits!)));
}
