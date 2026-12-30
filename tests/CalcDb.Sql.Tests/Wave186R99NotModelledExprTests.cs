using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using System.Buffers.Binary;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 186 Track 1 (<c>r-q99-ready-gate</c>): replays all sealed ACE 16 expression/value closures from
/// <list type="bullet">
/// <item><c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c> (<c>fdba6a3bc4.a1</c>):
/// <c>NullArgument</c> 3464 vs 94 vs <c>VT_NULL</c> split (open-time vs row-eval), <c>ValForm</c>
/// (booleans, BigInt, GUID, DateTime2, radix, whitespace/CR, overflow), standalone <c>Nz</c> 3085/3072,
/// and <c>DateAgainstText</c> across all 6 operators in SELECT/WHERE/FindFirst.</item>
/// <item><c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c> (<c>c68b9d07f5.a1</c>):
/// <c>Timer()</c> in SELECT/FindFirst/ValidationRule/DefaultValue, hostless <c>LBound</c>/<c>UBound</c>/<c>Environ</c>/<c>CurDir</c>
/// 3085/3072, and <c>=Timer()</c>/<c>=Date()</c>/<c>=Now()</c>/<c>=Time()</c> defaults on
/// <c>Byte</c>, <c>YesNo</c>, <c>Single</c>, <c>Decimal</c>, <c>Memo</c>, and <c>BigInt</c>
/// (replayed directly against ACE 16's retained <c>after-ddl</c> database snapshot).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave186R99NotModelledExprTests
{
    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && Directory.Exists(Path.Combine(dir, "src")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found from AppContext.BaseDirectory.");
    }

    private static byte[] ReadEvidenceSnapshot(string folder, string question, string label)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && string.Equals(currentLabel, label, StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Snapshot '{label}' not found in evidence/{folder}/{question}.");
    }

    private static ColumnDescriptor MakeColumn(string name, byte typeCode, int length) => new()
    {
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = 0,
        Flags = 0,
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = length,
        IsFixed = true,
    };

    private static WritableSqlFixture CreateP1Db()
    {
        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 5..8)
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc)));
        var db = new WritableSqlFixture(empty, lcid: 7177);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME, B BIGINT, DT2 DATETIME2, G GUID, S TEXT(50), Y YESNO)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T (ID, D, B, DT2, G, S, Y) VALUES (1, #2024-03-05#, 42, '2024-03-05 12:30:00.1234567', '{11111111-2222-3333-4444-555555555555}', 'hello', True)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T (ID, D, B, DT2, G, S, Y) VALUES (2, #2024-03-06#, 3000000000, '2024-03-06 00:00:00.0000000', '{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}', Null, False)",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO T (ID, D, B, DT2, G, S, Y) VALUES (3, Null, Null, Null, Null, '', False)",
            db, options: 128).Succeeded);
        db.Workspace.PublishCloseCommit(db.Cache);
        return db;
    }

    private static void AssertOpenTimeAceError(WritableSqlFixture db, string sql, int expectedNumber)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (plan is null)
        {
            Assert.NotNull(bindFail);
            Assert.False(bindFail!.IsNotModelled, $"{sql}: unexpected NotModelled {bindFail}");
            Assert.Equal(expectedNumber, bindFail.Number);
            return;
        }
        using (plan)
        {
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(cursor);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled, $"{sql}: unexpected NotModelled {openFail}");
            Assert.Equal(expectedNumber, openFail.Number);
        }
    }

    private static void AssertRowReadAceError(WritableSqlFixture db, string sql, int columnCount, int expectedNumber)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
        for (int c = 0; c < columnCount; c++)
        {
            bool ok = cursor.Read(c, out _, out SqlFailure? readFail);
            Assert.False(ok, $"{sql} col[{c}] unexpectedly succeeded");
            Assert.NotNull(readFail);
            Assert.False(readFail!.IsNotModelled, $"{sql} col[{c}]: unexpected NotModelled {readFail}");
            Assert.Equal(expectedNumber, readFail.Number);
        }
    }

    // -------------------------------------------------------------------------
    // 1. Deliverable 1: NullArgument 3464 vs 94 vs VT_NULL (fdba6a3bc4.a1 calls 9..112)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("SELECT Trim$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT LTrim$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT RTrim$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Left$(Null, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Right$(Null, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Mid$(Null, 1, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT UCase$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT LCase$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Left('abc', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Left(Null, Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Right('abc', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Right(Null, Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Mid('abc', 1, Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT Mid('abc', Null, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Mid(Null, Null, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Chr$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT ChrW$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Space$(Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT String$(Null, 'a') AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT String$(2, Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT Str$(Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT Hex$(Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT Oct$(Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT LeftB('abc', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT RightB('abc', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT MidB('abc', 1, Null) AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT MidB('abc', Null, 1) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT InStr(Null, 'a', 'a') AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT InStr(1, 'a', 'a', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT InStrB(Null, 'a', 'a') AS x FROM T WHERE ID = 1", 94)]
    [InlineData("SELECT InStrB(1, 'a', 'a', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT InStrRev('a', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Replace('a', Null, 'b') AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT Replace('a', 'a', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT StrComp('a', 'a', Null) AS x FROM T WHERE ID = 1", 3464)]
    [InlineData("SELECT DateSerial(2024, 1, Null) AS x FROM T WHERE ID = 1", 3464)]
    public void Q99_p1_literal_null_argument_split_matches_fdba6a3bc4_open_time_errors(string sql, int expectedAce)
    {
        using WritableSqlFixture db = CreateP1Db();
        AssertOpenTimeAceError(db, sql, expectedAce);
    }

    [Fact]
    public void Q99_p1_null_short_circuit_and_column_null_row_eval_match_fdba6a3bc4()
    {
        using WritableSqlFixture db = CreateP1Db();

        // Calls 45..97: Mid(Null,1,Null), Str(Null), InStr(1,'a',Null), StrComp('a',Null,0), StrComp(Null,'a',0)
        // return VT_NULL with exact Field.Type (10, 10, 4, 3, 3) and VarType = 1.
        const string okSql =
            "SELECT Mid(Null, 1, Null) AS m_nn, VarType(Mid(Null, 1, Null)) AS vt_mnn, " +
            "Str(Null) AS s_n, VarType(Str(Null)) AS vt_sn, " +
            "InStr(1, 'a', Null) AS i_n, VarType(InStr(1, 'a', Null)) AS vt_in, " +
            "StrComp('a', Null, 0) AS sc1, VarType(StrComp('a', Null, 0)) AS vt_sc1, " +
            "StrComp(Null, 'a', 0) AS sc2, VarType(StrComp(Null, 'a', 0)) AS vt_sc2 " +
            "FROM T WHERE ID = 1";
        using (BoundSelect? plan = BoundSelect.Prepare(okSql, db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            Assert.NotNull(plan);
            Assert.Equal([10, 4, 10, 4, 4, 4, 3, 4, 3, 4], plan!.Columns.Select(c => (int)c.FieldType!.Value).ToArray());
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
            for (int i = 0; i < 10; i += 2)
            {
                Assert.True(cursor.Read(i, out NativeVariant nullVal, out SqlFailure? rf0), rf0?.ToString());
                Assert.Equal((ushort)VarType.Null, nullVal.Vt);
                Assert.True(cursor.Read(i + 1, out NativeVariant vtVal, out SqlFailure? rf1), rf1?.ToString());
                Assert.Equal((ushort)VarType.I4, vtVal.Vt);
                Assert.Equal(1, (int)vtVal.Int64);
            }
        }

        // Calls 101..112: column-Null opens cleanly and fails on row read (3464 for Trim$/UCase$, 94 for Str$).
        AssertRowReadAceError(db, "SELECT Trim$(S) AS x FROM T WHERE ID = 2", 1, 3464);
        AssertRowReadAceError(db, "SELECT UCase$(S) AS x FROM T WHERE ID = 2", 1, 3464);
        AssertRowReadAceError(db, "SELECT Str$(B) AS x FROM T WHERE ID = 3", 1, 94);
    }

    // -------------------------------------------------------------------------
    // 2. Deliverable 2: ValForm closures (fdba6a3bc4.a1 calls 113..205)
    // -------------------------------------------------------------------------

    [Fact]
    public void Q99_p1_val_forms_and_column_types_match_fdba6a3bc4()
    {
        using WritableSqlFixture db = CreateP1Db();

        // Calls 113..188: all 14 literal Val(...) expressions -> Field.Type = 7 (Double), exact VT_R8 values.
        const string litSql =
            "SELECT Val(True) AS v_t, Val(False) AS v_f, Val(123) AS v_i, Val(12.5) AS v_d, " +
            "Val('&H100000000') AS v_h8, Val('&HFF') AS v_hff, Val('-&HFF') AS v_nhff, " +
            "Val('&O40000000000') AS v_o12, Val('&O10') AS v_o10, Val('&X10') AS v_x10, " +
            "Val('  12 34  ') AS v_sp, Val('1.2.3') AS v_dot, Val('+12') AS v_plus, " +
            "Val('12' & Chr(13) & '34') AS v_cr FROM T WHERE ID = 1";
        double[] expected = [-1, 0, 123, 12.5, 0, 255, 0, 0, 8, 0, 1234, 1.2, 12, 1234];
        using (BoundSelect? plan = BoundSelect.Prepare(litSql, db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            Assert.Equal(Enumerable.Repeat(7, 14).ToArray(), plan!.Columns.Select(c => (int)c.FieldType!.Value).ToArray());
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? rf), $"col {i}: {rf}");
                Assert.Equal((ushort)VarType.R8, v.Vt);
                Assert.Equal(expected[i], v.Double);
            }
        }

        // Call 189: Val('1e309') fails 6 (Overflow) at open time.
        AssertOpenTimeAceError(db, "SELECT Val('1e309') AS x FROM T WHERE ID = 1", 6);

        // Calls 190..193: stored BigInt and YesNo -> VT_R8 (42/-1, 3000000000/0).
        List<CapturedValue[]> colRows = db.ReadSelect("SELECT ID, Val(B) AS vb, Val(Y) AS vy FROM T WHERE ID IN (1, 2) ORDER BY ID");
        Assert.Equal(2, colRows.Count);
        Assert.Equal("1", colRows[0][0].Integer);
        Assert.Equal("VT_R8", colRows[0][1].VtName);
        Assert.Equal(42.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(colRows[0][1].Bits!)));
        Assert.Equal(-1.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(colRows[0][2].Bits!)));
        Assert.Equal("2", colRows[1][0].Integer);
        Assert.Equal(3000000000.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(colRows[1][1].Bits!)));
        Assert.Equal(0.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(colRows[1][2].Bits!)));

        // Calls 194..197: Val(B) on Null BigInt opens and fails 3464 on row read.
        AssertRowReadAceError(db, "SELECT Val(B) AS vb FROM T WHERE ID = 3", 1, 3464);

        // Calls 198..201: Val(G) on non-Null GUID returns VT_R8 0.
        List<CapturedValue[]> guidRows = db.ReadSelect("SELECT Val(G) AS vg FROM T WHERE ID = 1");
        Assert.Single(guidRows);
        Assert.Equal("VT_R8", guidRows[0][0].VtName);
        Assert.Equal(0.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(guidRows[0][0].Bits!)));

        // Calls 202..205: Val(DT2) on non-Null DATETIME2 opens and fails 3071 on row read.
        AssertRowReadAceError(db, "SELECT Val(DT2) AS vdt2 FROM T WHERE ID = 1", 1, 3071);
    }

    // -------------------------------------------------------------------------
    // 3. Deliverable 3: Nz & hostless functions (fdba6a3bc4.a1 calls 206..216, c68b9d07f5.a1 calls 360..369)
    // -------------------------------------------------------------------------

    [Fact]
    public void Q99_standalone_nz_and_hostless_functions_fail_3085_in_sql_and_3072_in_find_while_host_nz_works()
    {
        using WritableSqlFixture db = CreateP1Db();

        // Standalone SELECT -> 3085 ("Undefined function '...' in expression.")
        foreach (string sql in new[]
        {
            "SELECT Nz(Null) AS n0 FROM T WHERE ID = 1",
            "SELECT Nz(1) AS n1 FROM T WHERE ID = 1",
            "SELECT Nz('x') AS n2 FROM T WHERE ID = 1",
            "SELECT Nz(S) AS ns FROM T ORDER BY ID",
            "SELECT Nz(Null, 0) AS n02 FROM T WHERE ID = 1",
            "SELECT LBound(1) AS x FROM T WHERE ID = 1",
            "SELECT UBound(1) AS x FROM T WHERE ID = 1",
            "SELECT VarType(Environ('PATH')) AS vt FROM T WHERE ID = 1",
            "SELECT VarType(CurDir()) AS vt FROM T WHERE ID = 1",
        })
        {
            AssertOpenTimeAceError(db, sql, 3085);
        }

        // Standalone FindFirst -> 3072 ("Unknown function name")
        TableDefinition tableT = db.Table("T")!;
        var findCtx = new ExpressionContext(db.Context.Lcid, db.Context.Compare, db.Context.DatabaseOrder, ExpressionUse.Find, db.Context.TextOrder);
        foreach (string criteria in new[]
        {
            "Nz(Null) = ''",
            "Nz(1) = 1",
            "Nz('x') = 'x'",
            "Nz(S) = ''",
            "Nz(S, '') = ''",
            "LBound(1) = 0",
            "UBound(1) = 0",
            "Len(Environ('PATH')) >= 0",
            "Len(CurDir()) >= 0",
        })
        {
            using FindCriteria? fc = FindCriteria.Bind(criteria, new ExpressionSchema(tableT), findCtx, out ExpressionFailure? fail);
            Assert.Null(fc);
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled, $"{criteria}: unexpected NotModelled {fail}");
            Assert.Equal(3072, fail.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, fail.Message);
        }

        // Host-provided Nz remains intact when an Access/host context explicitly provides it.
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([], SandboxMode.Mode2, allowAccessHostFunctions: true));
        var registry = new HostFunctionRegistry();
        string nzCap = HostCapabilityIds.AccessHost("Nz");
        using var invoker = new SimpleInvokerOwner("AccessHost", req =>
        {
            NativeVariant first = req.Arguments[0].ReadBorrowedVariant();
            if (first.Vt == (ushort)VarType.Null)
            {
                if (req.Arguments.Count >= 2)
                {
                    NativeVariant repl = req.Arguments[1].ReadBorrowedVariant();
                    return HostInvokeOutcome.Success(OwnedVariant.FromInt32((int)repl.Int64));
                }
                return HostInvokeOutcome.Success(OwnedVariant.FromText(""));
            }
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32((int)first.Int64));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "Nz",
            ProviderIdentity = "AccessHost",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("v", 0), ArgumentContract.OptionalVariant("vIfNull", 1)],
            PolicyCapabilityIdentity = nzCap,
            InvokerOwner = invoker,
        });
        publisher.GrantCapability(nzCap);
        ExpressionHostContext hostCtx = ExpressionHostContext.AccessApplicationEval(registry, publisher);
        ExpressionProgram? hostNz = ExpressionProgram.Compile("Nz(Null, 5)", new ExpressionSchema(tableT), db.Context, hostCtx, out ExpressionFailure? hostFail);
        Assert.Null(hostFail);
        Assert.NotNull(hostNz);
        try
        {
            using ExpressionEvaluator eval = hostNz!.CreateEvaluator();
            Assert.True(eval.Evaluate(new EmptyExprRow()), eval.LastFailure?.ToString());
            Assert.Equal(5, (int)eval.Value.Int64);
        }
        finally
        {
            _ = hostNz!.ReleaseHostFunctions();
        }
    }

    // -------------------------------------------------------------------------
    // 4. Deliverable 4: DateAgainstText (fdba6a3bc4.a1 calls 217..268)
    // -------------------------------------------------------------------------

    [Fact]
    public void Q99_p1_date_against_text_matches_fdba6a3bc4_in_select_where_and_find()
    {
        using WritableSqlFixture db = CreateP1Db();

        // Calls 217..247: SELECT D <op> text on non-Null row (ID=1) opens cleanly and fails 3464 on Collect(0..5);
        // on Null D row (ID=3) returns VT_NULL.
        foreach (string rhs in new[] { "'2024-03-05'", "'abc'", "''" })
        {
            string selSql =
                $"SELECT D = {rhs} AS eq1, D <> {rhs} AS ne1, D < {rhs} AS lt1, D <= {rhs} AS le1, D > {rhs} AS gt1, D >= {rhs} AS ge1 " +
                "FROM T WHERE ID = 1";
            AssertRowReadAceError(db, selSql, 6, 3464);
        }

        List<CapturedValue[]> nullRow = db.ReadSelect(
            "SELECT D = '2024-03-05' AS eq1, D <> '2024-03-05' AS ne1, D < '2024-03-05' AS lt1, D <= '2024-03-05' AS le1, D > '2024-03-05' AS gt1, D >= '2024-03-05' AS ge1 FROM T WHERE ID = 3");
        Assert.Single(nullRow);
        foreach (CapturedValue cell in nullRow[0])
        {
            Assert.Equal("VT_NULL", cell.VtName);
        }

        // Calls 248..250: WHERE D = text fails 3464 at open.
        foreach (string rhs in new[] { "'2024-03-05'", "'abc'", "''" })
        {
            AssertOpenTimeAceError(db, $"SELECT ID FROM T WHERE D = {rhs}", 3464);
        }

        // Calls 251..268: FindFirst D <op> text fails 3464 on all 6 operators x 3 strings.
        TableDefinition tableT = db.Table("T")!;
        var findCtx = new ExpressionContext(db.Context.Lcid, db.Context.Compare, db.Context.DatabaseOrder, ExpressionUse.Find, db.Context.TextOrder);
        TableCursor scan = db.OpenCursor(tableT, out string? curFail)!;
        Assert.Null(curFail);
        using (scan)
        {
            Assert.Equal(MoveOutcome.Moved, scan.MoveFirst());
            foreach (string rhs in new[] { "'2024-03-05'", "'abc'", "''" })
            {
                foreach (string op in new[] { "=", "<>", "<", "<=", ">", ">=" })
                {
                    using FindCriteria? fc = FindCriteria.Bind($"D {op} {rhs}", new ExpressionSchema(tableT), findCtx, out ExpressionFailure? bf);
                    Assert.Null(bf);
                    Assert.NotNull(fc);
                    Assert.Equal(RowTest.Failed, fc!.Test(scan));
                    Assert.Equal(3464, fc.LastFailure?.Number);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Deliverable 5: Timer() & Clock DefaultValue / ValidationRule (c68b9d07f5.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void Q99_p2_timer_and_clock_defaults_and_validation_rules_match_c68b9d07f5()
    {
        // Load ACE 16's retained after-ddl ACCDB snapshot from evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb
        byte[] snapshot = ReadEvidenceSnapshot("r-q99-ready-gate", "expr-clock-default-and-find-accdb", "after-ddl");
        using var db = new WritableSqlFixture(snapshot, lcid: 7177);

        // Calls 352..353: SELECT VarType(Timer()), (Timer() >= 0 And Timer() < 86400), VarType(Date/Now/Time)
        List<CapturedValue[]> tmRows = db.ReadSelect(
            "SELECT VarType(Timer()) AS vt_tm, (Timer() >= 0 And Timer() < 86400) AS tm_ok, " +
            "VarType(Date()) AS vt_dt, VarType(Now()) AS vt_nw, VarType(Time()) AS vt_ti FROM BaseT");
        Assert.Single(tmRows);
        Assert.Equal("4|-1|7|7|7", string.Join("|", tmRows[0].Select(c => c.Integer)));

        // Calls 357..359: FindFirst "Timer() >= 0" matches BaseT row ID = 1.
        TableDefinition baseT = db.Table("BaseT")!;
        var findCtx = new ExpressionContext(db.Context.Lcid, db.Context.Compare, db.Context.DatabaseOrder, ExpressionUse.Find, db.Context.TextOrder);
        using (FindCriteria? fc = FindCriteria.Bind("Timer() >= 0", new ExpressionSchema(baseT), findCtx, out ExpressionFailure? ff))
        {
            Assert.Null(ff);
            Assert.NotNull(fc);
            TableCursor scan = db.OpenCursor(baseT, out string? cf)!;
            Assert.Null(cf);
            using (scan)
            {
                Assert.Equal(MoveOutcome.Moved, scan.MoveFirst());
                Assert.Equal(RowTest.Match, fc!.Test(scan));
            }
        }

        // Calls 371..570: AddNew (ID=1) + Update on all 20 admitted clock-default tables in ACE 16's snapshot,
        // verifying exact VarType(C) and range predicate for every table!
        (string Table, string CheckSql, string ExpectedVt)[] clockTables =
        [
            ("Tm_Byte_Ok",  "SELECT VarType(C) AS vt, (C >= 0 And C <= 87) AS ok FROM Tm_Byte_Ok", "3"),
            ("Tm_Single",   "SELECT VarType(C) AS vt, (C >= 0 And C < 86400) AS ok FROM Tm_Single", "4"),
            ("Tm_Dec",      "SELECT VarType(C) AS vt, (CDbl(C) >= 0 And CDbl(C) < 86400) AS ok FROM Tm_Dec", "14"),
            ("Tm_Memo",     "SELECT VarType(C) AS vt, (Len(C) > 0 And IsNumeric(C)) AS ok FROM Tm_Memo", "8"),
            ("Tm_YesNo_Ok", "SELECT VarType(C) AS vt, (C = True Or C = False) AS ok FROM Tm_YesNo_Ok", "2"),
            ("Tm_BigInt",   "SELECT VarType(C) AS vt, (C >= 0 And C <= 86400) AS ok FROM Tm_BigInt", "20"),
            ("Dt_Single",   "SELECT VarType(C) AS vt, (C >= 40000 And C < 100000) AS ok FROM Dt_Single", "4"),
            ("Dt_Dec",      "SELECT VarType(C) AS vt, (CDbl(C) >= 40000 And CDbl(C) < 100000) AS ok FROM Dt_Dec", "14"),
            ("Dt_Memo",     "SELECT VarType(C) AS vt, (Len(C) > 0 And IsDate(C)) AS ok FROM Dt_Memo", "8"),
            ("Dt_BigInt",   "SELECT VarType(C) AS vt, (C >= 40000 And C < 100000) AS ok FROM Dt_BigInt", "20"),
            ("Nw_Single",   "SELECT VarType(C) AS vt, (C >= 40000 And C < 100000) AS ok FROM Nw_Single", "4"),
            ("Nw_Dec",      "SELECT VarType(C) AS vt, (CDbl(C) >= 40000 And CDbl(C) < 100000) AS ok FROM Nw_Dec", "14"),
            ("Nw_Memo",     "SELECT VarType(C) AS vt, (Len(C) > 0 And IsDate(C)) AS ok FROM Nw_Memo", "8"),
            ("Nw_BigInt",   "SELECT VarType(C) AS vt, (C >= 40000 And C < 100000) AS ok FROM Nw_BigInt", "20"),
            ("Ti_Byte",     "SELECT VarType(C) AS vt, (C = 0 Or C = 1) AS ok FROM Ti_Byte", "3"),
            ("Ti_Single",   "SELECT VarType(C) AS vt, (C >= 0 And C < 1) AS ok FROM Ti_Single", "4"),
            ("Ti_Dec",      "SELECT VarType(C) AS vt, (CDbl(C) >= 0 And CDbl(C) < 1) AS ok FROM Ti_Dec", "14"),
            ("Ti_Memo",     "SELECT VarType(C) AS vt, (Len(C) > 0 And IsDate(C)) AS ok FROM Ti_Memo", "8"),
            ("Ti_YesNo",    "SELECT VarType(C) AS vt, (C = True Or C = False) AS ok FROM Ti_YesNo", "2"),
            ("Ti_BigInt",   "SELECT VarType(C) AS vt, (C = 0 Or C = 1) AS ok FROM Ti_BigInt", "20"),
        ];

        foreach ((string tableName, string checkSql, string expectedVt) in clockTables)
        {
            TableEditContext ctx = db.EditContext(tableName, out string? ctxFail)!;
            Assert.Null(ctxFail);
            TableCursor cursor = db.OpenCursor(ctx.Semantics.Table, out string? curFail)!;
            Assert.Null(curFail);
            using (cursor)
            using (var frame = new EditFrame(ctx, cursor, db.Workspace))
            {
                EditOutcome add = frame.AddNew();
                Assert.True(add.Succeeded, $"{tableName} AddNew failed: {add}");
                Assert.True(frame.Assign(ctx.Semantics.Table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"{tableName} Update failed: {upd}");
            }
            List<CapturedValue[]> rows = db.ReadSelect(checkSql);
            Assert.Single(rows);
            Assert.Equal(expectedVt, rows[0][0].Integer);
            Assert.Equal("-1", rows[0][1].Integer);
        }

        // Calls 571..583: TValRuleOk ("Timer() >= 0") admits; TValRuleFail ("Timer() < 0") rejects with 3316 "timer-rule-fail".
        {
            TableEditContext okCtx = db.EditContext("TValRuleOk", out string? f1)!;
            Assert.Null(f1);
            TableCursor okCur = db.OpenCursor(okCtx.Semantics.Table, out string? f2)!;
            Assert.Null(f2);
            using (okCur)
            using (var frame = new EditFrame(okCtx, okCur, db.Workspace))
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(okCtx.Semantics.Table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
                Assert.True(frame.Assign(okCtx.Semantics.Table.Columns[1], new NativeVariant { Vt = (ushort)VarType.R8, Double = 2.0 }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"TValRuleOk Update failed: {upd}");
            }

            TableEditContext failCtx = db.EditContext("TValRuleFail", out string? f3)!;
            Assert.Null(f3);
            TableCursor failCur = db.OpenCursor(failCtx.Semantics.Table, out string? f4)!;
            Assert.Null(f4);
            using (failCur)
            using (var frame = new EditFrame(failCtx, failCur, db.Workspace))
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(failCtx.Semantics.Table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
                Assert.True(frame.Assign(failCtx.Semantics.Table.Columns[1], new NativeVariant { Vt = (ushort)VarType.R8, Double = 2.0 }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.False(upd.Succeeded);
                Assert.NotNull(upd.Error);
                Assert.Equal(MutationError.RuleWithText, upd.Error!.Value.Number);
                Assert.Equal("timer-rule-fail", upd.Error.Value.Argument);
            }
        }

        // Calls 66..77, 114..125, 138..149, 174..185, 198..209, 234..245:
        // Byte (0..255) and YesNo (signed Int16 -32768..32767) clock-default overflow checks fail ACE 6 ("Overflow").
        var binder = new ExpressionRuleBinder(db.Context);
        ColumnDescriptor byteCol = MakeColumn("C", NativeTypes.Byte, 1);
        ColumnDescriptor yesNoCol = MakeColumn("C", NativeTypes.Boolean, 1);
        foreach ((ColumnDescriptor col, string expr) in new[]
        {
            (byteCol, "Timer() + 40000"),
            (byteCol, "Date()"),
            (byteCol, "Now()"),
            (yesNoCol, "Timer() + 40000"),
            (yesNoCol, "Date()"),
            (yesNoCol, "Now()"),
        })
        {
            using IFieldDefault? def = binder.BindDefault(baseT, col, expr, out string? na);
            Assert.Null(na);
            Assert.NotNull(def);
            Assert.False(def!.Sample(out _, out string? sampleFail), $"Expected Overflow for {col.TypeCode} {expr}");
            Assert.Contains("6", sampleFail, StringComparison.Ordinal);
            Assert.Contains("Overflow", sampleFail, StringComparison.Ordinal);
        }

        // Negative boundary (Gate 4 Finding 1): YesNo clock default in unprobed (255, 32767] stays NotModelled.
        using (IFieldDefault? unprobedYesNo = binder.BindDefault(baseT, yesNoCol, "Time() + 500", out string? una))
        {
            Assert.Null(una);
            Assert.NotNull(unprobedYesNo);
            Assert.False(unprobedYesNo!.Sample(out _, out string? uFail));
            Assert.StartsWith("NotModelled.YesNoClockDefaultRange:", uFail, StringComparison.Ordinal);
        }
    }

    private sealed class EmptyExprRow : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SimpleInvokerOwner(string providerIdentity, Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => new SimpleInvokerOwner(ProviderIdentity, invoke);
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);
        public void Dispose() { }
    }
}
