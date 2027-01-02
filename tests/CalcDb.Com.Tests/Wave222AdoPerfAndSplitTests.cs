using System.Text;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W222-Win Track B tests (<c>W-09</c>, <c>II-12</c>, <c>II-15</c>, <c>v1.3.1-master-plan.md</c> §4.2 &amp; §6):
/// <list type="bullet">
/// <item><c>Perf-4</c> ADO <see cref="AdoBulk.GetRows"/>: linear column-major pointer stride on known-count cursors
/// (Static, Keyset, Client) and SOH pooled <see cref="NativeVariant"/> chunk staging on unknown-count ForwardOnly
/// cursors spanning multiple pooled chunks, with mixed types and mid-stream error cleanup.</item>
/// <item><c>Perf-4</c> ADO <see cref="AdoBulk.GetString"/>: inline <see cref="CallResult"/> cell reading and SOH
/// pooled <see cref="char"/> chunked formatting across 5,000 × 4 rows preserving embedded NUL, empty-string
/// <c>nullExpr</c>, and recorded refusals (<c>adWChar</c>, Binary, unsupported <see cref="VarType"/>, EOF
/// <c>0x800A0BCD</c>).</item>
/// <item><c>Perf-1</c> ADO <see cref="AdoOpenSession.RefreshIfPageTimeoutExpired"/> honoring configured
/// <c>Jet OLEDB:Page Timeout</c> while preserving default <c>5000 ms</c> when <c>0</c>/unset and ACE property
/// readback.</item>
/// <item>End-to-end smoke coverage across the split <c>SelectRowSource</c>, <c>TableRowSource</c>,
/// <c>MemoryRowSource</c>, and <c>AdoBatchEditController</c> files.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave222AdoPerfAndSplitTests : ComManagedTestBase
{
    private const int AdCmdText = 1;
    private const int AdCmdTableDirect = 512;
    private const int AdExecuteNoRecords = 128;

    [Fact]
    public void AdoBulk_GetRows_known_count_cursors_exact_2d_layout_and_mixed_types()
    {
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute",
            "CREATE TABLE Mixed (ID LONG PRIMARY KEY, D DOUBLE, C CURRENCY, DT DATETIME, T TEXT(40), B YESNO, BIN VARBINARY(16))"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        // Seed 5 rows via Keyset AddNew/Update so Binary, Date, Currency, embedded-NUL BSTR, empty BSTR, and NULL are exact.
        AdoRecordsetObject writer = OpenRecordset(cn, "SELECT ID, D, C, DT, T, B, BIN FROM Mixed", cursorLocation: 2, cursorType: 1, lockType: 3);
        double[] dates = [45000.5, 45001.25, 0.0, 45003.75, 45004.0];
        byte[][] bins = [[0x01, 0x02, 0xFF], [0xDE, 0xAD], [0xAA, 0xBB, 0xCC, 0xDD], [0x00, 0x10], [0x42]];
        string?[] texts = ["alpha", "emb\0nul", "", null, "omega"];

        for (int r = 0; r < 5; r++)
        {
            Ok(Method(writer, "AddNew"));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(writer, "Fields")));
            Ok(Put(Item(fields, "ID"), "Value", r + 1));
            if (r == 2)
            {
                Ok(Put(Item(fields, "D"), "Value", DbNull()));
                Ok(Put(Item(fields, "C"), "Value", DbNull()));
                Ok(Put(Item(fields, "DT"), "Value", DbNull()));
                Ok(Put(Item(fields, "T"), "Value", DbNull()));
                Ok(Put(Item(fields, "B"), "Value", false));
                Ok(Put(Item(fields, "BIN"), "Value", DbNull()));
            }
            else
            {
                Ok(Put(Item(fields, "D"), "Value", (r + 1) * 1.25));
                PutCurrencyValue(Item(fields, "C"), (r + 1) * 10L * 10_000L);
                PutDateValue(Item(fields, "DT"), dates[r]);
                Ok(Put(Item(fields, "T"), "Value", texts[r] is null ? (object)DbNull() : texts[r]!));
                Ok(Put(Item(fields, "B"), "Value", (r % 2) == 0));
                Ok(Put(Item(fields, "BIN"), "Value", bins[r]));
            }
            Ok(Method(writer, "Update"));
        }
        Ok(Method(writer, "Close"));

        // Verify across all three known-count cursor families: Server Static (2,3,1), Server Keyset (2,1,3), Client Static (3,3,1).
        (int Loc, int Type, int Lock)[] knownCursors = [(2, 3, 1), (2, 1, 3), (3, 3, 1)];
        foreach ((int loc, int ct, int lt) in knownCursors)
        {
            AdoRecordsetObject rs = OpenRecordset(cn, "SELECT ID, D, C, DT, T, B, BIN FROM Mixed ORDER BY ID", loc, ct, lt);
            CallResult res = Ok(Method(rs, "GetRows"));
            try
            {
                Assert.NotNull(res.Value);
                Assert.Equal(VarType.Array | VarType.Variant, res.Value!.Type);
                nint psa = res.Value.Pointer->Pointer;
                (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                Assert.Equal(2, shape.Length);
                Assert.Equal((0, 7), shape[0]);
                Assert.Equal((0, 5), shape[1]);

                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                for (int r = 0; r < 5; r++)
                {
                    // Verify column-major linear pointer matches SafeArrays.ElementPointer(psa, c, r) on every cell.
                    for (int c = 0; c < 7; c++)
                    {
                        NativeVariant* expectedPtr = (NativeVariant*)SafeArrays.ElementPointer(psa, c, r);
                        Assert.Equal((nint)expectedPtr, (nint)(basePtr + (long)r * 7 + c));
                    }

                    NativeVariant idCell = basePtr[r * 7 + 0];
                    Assert.Equal(VarType.I4, (VarType)idCell.Vt);
                    Assert.Equal(r + 1, (int)idCell.Int64);

                    if (r == 2)
                    {
                        Assert.Equal(VarType.Null, (VarType)basePtr[r * 7 + 1].Vt);
                        Assert.Equal(VarType.Null, (VarType)basePtr[r * 7 + 2].Vt);
                        Assert.Equal(VarType.Null, (VarType)basePtr[r * 7 + 3].Vt);
                        Assert.Equal(VarType.Null, (VarType)basePtr[r * 7 + 4].Vt);
                        Assert.Equal(VarType.Bool, (VarType)basePtr[r * 7 + 5].Vt);
                        Assert.Equal(0, (short)basePtr[r * 7 + 5].Int64);
                        Assert.Equal(VarType.Null, (VarType)basePtr[r * 7 + 6].Vt);
                    }
                    else
                    {
                        Assert.Equal(VarType.R8, (VarType)basePtr[r * 7 + 1].Vt);
                        Assert.Equal((r + 1) * 1.25, basePtr[r * 7 + 1].Double);

                        Assert.Equal(VarType.Currency, (VarType)basePtr[r * 7 + 2].Vt);
                        Assert.Equal((r + 1) * 10L * 10_000L, basePtr[r * 7 + 2].Int64);

                        Assert.Equal(VarType.Date, (VarType)basePtr[r * 7 + 3].Vt);
                        Assert.Equal(dates[r], basePtr[r * 7 + 3].Double);

                        NativeVariant tCell = basePtr[r * 7 + 4];
                        if (texts[r] is null)
                        {
                            Assert.Equal(VarType.Null, (VarType)tCell.Vt);
                        }
                        else
                        {
                            Assert.Equal(VarType.Bstr, (VarType)tCell.Vt);
                            Assert.Equal(texts[r], Bstrs.Chars(tCell.Pointer).ToString());
                        }

                        Assert.Equal(VarType.Bool, (VarType)basePtr[r * 7 + 5].Vt);
                        Assert.Equal((r % 2) == 0 ? (short)-1 : (short)0, (short)basePtr[r * 7 + 5].Int64);

                        NativeVariant binCell = basePtr[r * 7 + 6];
                        Assert.Equal(VarType.Array | VarType.UI1, (VarType)binCell.Vt);
                        Assert.Equal(bins[r], ReadByteSafeArray(binCell.Pointer));
                    }
                }
            }
            finally
            {
                res.ReleaseUntaken();
            }

            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Ok(Method(rs, "Close"));
        }
    }

    [Fact]
    public void AdoBulk_GetRows_unknown_count_forward_only_multi_chunk_and_midstream_error_cleanup()
    {
        const int rowCount = 2000;
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute",
            "CREATE TABLE BigRows (ID LONG PRIMARY KEY, Label TEXT(40), Val LONG, Opt TEXT(20))"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "BeginTrans"));
        for (int i = 1; i <= rowCount; i++)
        {
            string optSql = (i % 5) switch
            {
                0 => "NULL",
                1 => "''",
                2 => $"'k' & Chr(0) & '{i}'",
                _ => $"'v{i}'",
            };
            Ok(Method(cn, "Execute",
                $"INSERT INTO BigRows (ID, Label, Val, Opt) VALUES ({i}, 'row_{i}', {i * 3}, {optSql})",
                null,
                AdCmdText | AdExecuteNoRecords));
        }
        Ok(Method(cn, "CommitTrans"));

        // Server ForwardOnly (2, 0, 1): unknown row count -> PooledVariantBuffer stages 2,000 * 4 = 8,000 cells
        // across 4 pooled chunks (2048 + 2048 + 2048 + 1856).
        AdoRecordsetObject fwd = OpenRecordset(cn, "SELECT ID, Label, Val, Opt FROM BigRows ORDER BY ID", cursorLocation: 2, cursorType: 0, lockType: 1);
        CallResult res = Ok(Method(fwd, "GetRows"));
        try
        {
            Assert.NotNull(res.Value);
            nint psa = res.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal((0, 4), shape[0]);
            Assert.Equal((0, rowCount), shape[1]);

            NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
            int[] sampleRows = [0, 1, 2, 511, 512, 1023, 1024, 1535, 1536, rowCount - 1];
            foreach (int r in sampleRows)
            {
                int id = r + 1;
                Assert.Equal(id, (int)basePtr[(long)r * 4 + 0].Int64);
                Assert.Equal($"row_{id}", Bstrs.Chars(basePtr[(long)r * 4 + 1].Pointer).ToString());
                Assert.Equal(id * 3, (int)basePtr[(long)r * 4 + 2].Int64);

                NativeVariant optCell = basePtr[(long)r * 4 + 3];
                switch (id % 5)
                {
                    case 0:
                        Assert.Equal(VarType.Null, (VarType)optCell.Vt);
                        break;
                    case 1:
                        Assert.Equal(VarType.Bstr, (VarType)optCell.Vt);
                        Assert.Equal("", Bstrs.Chars(optCell.Pointer).ToString());
                        break;
                    case 2:
                        Assert.Equal(VarType.Bstr, (VarType)optCell.Vt);
                        Assert.Equal($"k\0{id}", Bstrs.Chars(optCell.Pointer).ToString());
                        break;
                    default:
                        Assert.Equal(VarType.Bstr, (VarType)optCell.Vt);
                        Assert.Equal($"v{id}", Bstrs.Chars(optCell.Pointer).ToString());
                        break;
                }
            }
        }
        finally
        {
            res.ReleaseUntaken();
        }
        Assert.True(BoolValue(Ok(Get(fwd, "EOF"))));
        Ok(Method(fwd, "Close"));

        // Mid-stream WHERE evaluation failure after > 1 full pooled chunk (row 700 -> 2,796 staged cells across 2 chunks):
        // verifies PooledVariantBuffer cleans up all staged BSTRs and returns chunks cleanly on failure.
        AdoRecordsetObject failing = OpenRecordset(
            cn,
            "SELECT ID, Label, Val, Opt FROM BigRows WHERE 1 / (ID - 700) <> 0",
            cursorLocation: 2,
            cursorType: 0,
            lockType: 1);
        CallResult failRes = Method(failing, "GetRows");
        Assert.NotNull(failRes.Failure);
        Assert.Equal(unchecked((int)0x80004005), failRes.Failure!.Scode);
        Ok(Method(failing, "Close"));
    }

    [Fact]
    public void AdoBulk_GetString_5000x4_exact_output_and_preserved_refusals()
    {
        const int rowCount = 5000;
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute",
            "CREATE TABLE StrRows (ID LONG PRIMARY KEY, Name TEXT(40), Remarks TEXT(40), Score LONG)"));
        Ok(Method(daoDb, "Execute",
            "CREATE TABLE RefusalRows (ID LONG PRIMARY KEY, D DOUBLE, Bin VARBINARY(8))"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute",
            "CREATE TABLE AnsiFixedRows (ID INT CONSTRAINT PK_AnsiFix PRIMARY KEY, FixC NCHAR(6))",
            Missing(),
            AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO AnsiFixedRows (ID, FixC) VALUES (1, 'ab')",
            Missing(),
            AdExecuteNoRecords));
        var expected = new StringBuilder(rowCount * 28);
        Ok(Method(cn, "BeginTrans"));
        for (int i = 1; i <= rowCount; i++)
        {
            int score = (i % 7) == 0 ? -i : i * 10;
            string nameSql;
            string nameExpected;
            if (i % 6 == 0)
            {
                nameSql = $" 'n' & Chr(0) & '{i}' ";
                nameExpected = $"n\0{i}";
            }
            else
            {
                nameSql = $"'item{i}'";
                nameExpected = $"item{i}";
            }

            string noteSql;
            string noteExpected;
            switch (i % 4)
            {
                case 0:
                    noteSql = "NULL";
                    noteExpected = "<N>";
                    break;
                case 1:
                    noteSql = "''";
                    noteExpected = "<N>"; // Empty BSTR emits nullExpr (evidence/r-str-ado-act/ado-bulk).
                    break;
                default:
                    noteSql = $"'ok{i}'";
                    noteExpected = $"ok{i}";
                    break;
            }

            Ok(Method(cn, "Execute",
                $"INSERT INTO StrRows (ID, Name, Remarks, Score) VALUES ({i}, {nameSql}, {noteSql}, {score})",
                null,
                AdCmdText | AdExecuteNoRecords));

            expected.Append(i).Append('|').Append(nameExpected).Append('|').Append(noteExpected).Append('|').Append(score).Append('\n');
        }
        Ok(Method(cn, "Execute", "INSERT INTO RefusalRows (ID, D, Bin) VALUES (1, 3.5, NULL)", null, AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "CommitTrans"));

        string expectedStr = expected.ToString();
        Assert.True(expectedStr.Length > 100_000, $"Expected multi-chunk output (> 100k chars), got {expectedStr.Length}");

        // Verify both server ForwardOnly (2,0,1) and Client Static (3,3,1) match char-for-char (including embedded NUL).
        foreach ((int loc, int ct, int lt) in new[] { (2, 0, 1), (3, 3, 1) })
        {
            AdoRecordsetObject rs = OpenRecordset(cn, "SELECT ID, Name, Remarks, Score FROM StrRows ORDER BY ID", loc, ct, lt);
            CallResult gs = Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<N>"));
            try
            {
                Assert.True(gs.HasScalar && (VarType)gs.Scalar.Vt == VarType.Bstr);
                ReadOnlySpan<char> actualUnits = Bstrs.Chars(gs.Scalar.Pointer);
                Assert.Equal(expectedStr.Length, actualUnits.Length);
                Assert.True(actualUnits.SequenceEqual(expectedStr));
            }
            finally
            {
                gs.ReleaseUntaken();
            }

            // EOF after full GetString fails 0x800A0BCD (evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb).
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            CallResult eofFail = Method(rs, "GetString");
            Assert.NotNull(eofFail.Failure);
            Assert.Equal(unchecked((int)0x800A0BCD), eofFail.Failure!.Scode);
            Ok(Method(rs, "Close"));
        }

        // Preserved refusal 1: adWChar (130) on ACCDB Client Static -> NotModelled.AdoFixedCharGetString.
        AdoRecordsetObject fixedCharRs = OpenRecordset(cn, "SELECT ID, FixC FROM AnsiFixedRows", cursorLocation: 3, cursorType: 3, lockType: 1);
        CallResult fixedCharRes = Method(fixedCharRs, "GetString");
        Assert.NotNull(fixedCharRes.Failure);
        Assert.Equal(FailureKind.NotModelled, fixedCharRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AdoFixedCharGetString:", fixedCharRes.Failure.Description);
        Ok(Method(fixedCharRs, "Close"));

        // r-q130 ado-getstring-types-accdb / ado-getstring-types-mdb: Double / R8 now formats via VariantChangeTypeEx ("prefix\t3.5\r").
        AdoRecordsetObject dblRs = OpenRecordset(cn, "SELECT 'prefix' AS S, D FROM RefusalRows", cursorLocation: 2, cursorType: 0, lockType: 1);
        CallResult dblRes = Ok(Method(dblRs, "GetString"));
        try
        {
            Assert.True(dblRes.HasScalar && (VarType)dblRes.Scalar.Vt == VarType.Bstr);
            Assert.Equal("prefix\t3.5\r", Bstrs.Chars(dblRes.Scalar.Pointer).ToString());
        }
        finally
        {
            dblRes.ReleaseUntaken();
        }
        Ok(Method(dblRs, "Close"));

        // Preserved refusal 3: Binary (204) on server ForwardOnly -> NotModelled.AdoSqlBinaryCursor.
        AdoRecordsetObject binRs = OpenRecordset(cn, "SELECT ID, Bin FROM RefusalRows", cursorLocation: 2, cursorType: 0, lockType: 1);
        CallResult binRes = Method(binRs, "GetString");
        Assert.NotNull(binRes.Failure);
        Assert.Equal(FailureKind.NotModelled, binRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AdoSqlBinaryCursor:", binRes.Failure.Description);
        Ok(Method(binRs, "Close"));
    }

    [Fact]
    public void Ado_PageTimeout_configured_property_honored_and_default_5000ms_preserved()
    {
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute", "CREATE TABLE K (ID LONG PRIMARY KEY, L LONG)"));
        Ok(Method(daoDb, "Execute", "INSERT INTO K (ID, L) VALUES (1, 10)"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject ca = OpenAceConnection(path);
        AdoConnectionObject cb = OpenAceConnection(path);

        // Initial ACE open property inventory stays exact (101 properties, "Jet OLEDB:Page Timeout" reads back 0),
        // while EffectivePageTimeoutMs defaults to 5000 ms (evidence/r-oledb-odbc/prop-connection-inventory,
        // evidence/r-q-ado-misc/cursor-external-visibility).
        DispatchObject props = Recover<DispatchObject>(Ok(Get(ca, "Properties")));
        Assert.Equal(101, Int32Value(Ok(Get(props, "Count"))));
        DispatchObject pageTimeoutProp = Item(props, "Jet OLEDB:Page Timeout");
        Assert.Equal(0, Int32Value(Ok(Get(pageTimeoutProp, "Value"))));
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, ca.EffectivePageTimeoutMs);

        AdoRecordsetObject k = OpenRecordset(ca, "SELECT ID, L FROM K WHERE ID = 1", cursorLocation: 2, cursorType: 1, lockType: 3);
        Assert.Equal(10, ReadFieldInt32(k, "L"));

        // 1. Default 5000 ms window when Jet OLEDB:Page Timeout == 0: 1500 ms stays stale, 5100 ms refreshes.
        Ok(Method(cb, "Execute", "UPDATE K SET L = 20 WHERE ID = 1", null, AdCmdText | AdExecuteNoRecords));
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(1500);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(10, ReadFieldInt32(k, "L"));

        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(3600);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(20, ReadFieldInt32(k, "L"));

        // 2. Configure session PageTimeoutMs = 1000 ms: 500 ms stays stale, 1100 ms (< 5000 ms default!) refreshes.
        ca.OpenSession.SetConfiguredPageTimeoutMs(1000);
        Assert.Equal(1000, ca.EffectivePageTimeoutMs);

        Ok(Method(cb, "Execute", "UPDATE K SET L = 30 WHERE ID = 1", null, AdCmdText | AdExecuteNoRecords));
        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(500);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(20, ReadFieldInt32(k, "L"));

        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(600);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(30, ReadFieldInt32(k, "L"));

        // 3. Reset configured PageTimeoutMs to 0 (and negative): restores default 5000 ms window while property reads back 0.
        ca.OpenSession.SetConfiguredPageTimeoutMs(0);
        Assert.Equal(0, Int32Value(Ok(Get(pageTimeoutProp, "Value"))));
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, ca.EffectivePageTimeoutMs);

        ca.OpenSession.SetConfiguredPageTimeoutMs(-1);
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, ca.EffectivePageTimeoutMs);

        Ok(Method(cb, "Execute", "UPDATE K SET L = 40 WHERE ID = 1", null, AdCmdText | AdExecuteNoRecords));
        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(2000);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(30, ReadFieldInt32(k, "L"));

        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(3500);
        Ok(Method(k, "MoveFirst"));
        Assert.Equal(40, ReadFieldInt32(k, "L"));

        // 4. COM Property.Value put on "Jet OLEDB:Page Timeout" is recorded in r-q127
        // (evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-accdb, ado-page-timeout-put-mdb):
        // positive values succeed and update EffectivePageTimeoutMs; non-positive fails 0x80040E21;
        // other unprobed open session properties (e.g. "Jet OLEDB:Lock Delay") stay refused by name.
        Ok(Put(pageTimeoutProp, "Value", 1000));
        Assert.Equal(1000, Int32Value(Ok(Get(pageTimeoutProp, "Value"))));
        Assert.Equal(1000, ca.EffectivePageTimeoutMs);
        Failure zeroPutFail = Fail(Put(pageTimeoutProp, "Value", 0));
        Assert.Equal(unchecked((int)0x80040E21), zeroPutFail.Scode);
        Assert.Equal(1000, Int32Value(Ok(Get(pageTimeoutProp, "Value"))));
        Assert.Equal(1000, ca.EffectivePageTimeoutMs);
        DispatchObject lockDelayProp = Item(props, "Jet OLEDB:Lock Delay");
        CallResult otherSessionPut = Put(lockDelayProp, "Value", 100);
        Assert.NotNull(otherSessionPut.Failure);
        Assert.Equal(FailureKind.NotImplemented, otherSessionPut.Failure!.Kind);

        // 5. Reopening connection resets EffectivePageTimeoutMs to default 5000 ms and invalidates pre-close wrapper.
        ca.OpenSession.SetConfiguredPageTimeoutMs(250);
        Assert.Equal(250, ca.EffectivePageTimeoutMs);
        Ok(Method(k, "Close"));
        Ok(Method(ca, "Close"));
        Ok(Method(ca, "Open", $"Provider={AceProvider};Data Source={path}"));
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, ca.EffectivePageTimeoutMs);
        Failure stalePutFail = Fail(Put(pageTimeoutProp, "Value", 250));
        Assert.Equal(unchecked((int)0x800A0D5C), stalePutFail.Scode);
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, ca.EffectivePageTimeoutMs);

        Ok(Method(ca, "Close"));
        Ok(Method(cb, "Close"));
    }

    [Fact]
    public void Ado_Recordset_split_smoke_row_sources_and_batch_edit_controller()
    {
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute", "CREATE TABLE Items (ID LONG PRIMARY KEY, Name TEXT(40))"));
        Ok(Method(daoDb, "Execute", "INSERT INTO Items (ID, Name) VALUES (1, 'one')"));
        Ok(Method(daoDb, "Execute", "INSERT INTO Items (ID, Name) VALUES (2, 'two')"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);

        // SelectRowSource (server ForwardOnly SQL)
        AdoRecordsetObject sel = OpenRecordset(cn, "SELECT ID, Name FROM Items ORDER BY ID", cursorLocation: 2, cursorType: 0, lockType: 1);
        Assert.Equal(1, ReadFieldInt32(sel, "ID"));
        Ok(Method(sel, "Close"));

        // TableRowSource (server adCmdTableDirect)
        AdoRecordsetObject tbl = CreateAdoRecordset();
        Ok(Put(tbl, "CursorLocation", 2));
        Ok(Method(tbl, "Open", "Items", cn, 0, 1, AdCmdTableDirect));
        Assert.Equal(1, ReadFieldInt32(tbl, "ID"));
        Ok(Method(tbl, "Close"));

        // MemoryRowSource (client Static read-only)
        AdoRecordsetObject mem = OpenRecordset(cn, "SELECT ID, Name FROM Items ORDER BY ID", cursorLocation: 3, cursorType: 3, lockType: 1);
        Assert.Equal(2, Int32Value(Ok(Get(mem, "RecordCount"))));
        Ok(Method(mem, "Close"));

        // AdoBatchEditController (client BatchOptimistic 3,3,4: MarshalOptions, Update, CancelBatch, UpdateBatch, Resync)
        AdoRecordsetObject batch = OpenRecordset(cn, "SELECT ID, Name FROM Items ORDER BY ID", cursorLocation: 3, cursorType: 3, lockType: 4);
        Ok(Put(batch, "MarshalOptions", 1));
        Assert.Equal(1, Int32Value(Ok(Get(batch, "MarshalOptions"))));
        DispatchObject bFields = Recover<DispatchObject>(Ok(Get(batch, "Fields")));
        Ok(Put(Item(bFields, "Name"), "Value", "staged-cancel"));
        Ok(Method(batch, "Update"));
        Ok(Method(batch, "CancelBatch"));
        Assert.Equal("one", ReadFieldString(batch, "Name"));

        Ok(Put(Item(bFields, "Name"), "Value", "committed-batch"));
        Ok(Method(batch, "Update"));
        Ok(Method(batch, "UpdateBatch"));
        Ok(Method(batch, "Resync"));
        Assert.Equal("committed-batch", ReadFieldString(batch, "Name"));
        Ok(Method(batch, "Close"));
        Ok(Method(cn, "Close"));
    }

    private AdoRecordsetObject OpenRecordset(AdoConnectionObject cn, string sql, int cursorLocation, int cursorType, int lockType)
    {
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", cursorLocation));
        Ok(Method(rs, "Open", sql, cn, cursorType, lockType, AdCmdText));
        return rs;
    }

    private int ReadFieldInt32(AdoRecordsetObject rs, string name)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        return Int32Value(Ok(Get(Item(fields, name), "Value")));
    }

    private string ReadFieldString(AdoRecordsetObject rs, string name)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        return TextValue(Ok(Get(Item(fields, name), "Value")));
    }

    private static byte[] ReadByteSafeArray(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Single(shape);
        int count = shape[0].Count;
        if (count == 0)
        {
            return [];
        }
        byte* ptr = (byte*)SafeArrays.ElementPointer(psa, shape[0].Lower);
        return new ReadOnlySpan<byte>(ptr, count).ToArray();
    }

    private void PutDateValue(DispatchObject field, double oaDate)
    {
        NativeVariant cell = default;
        cell.Vt = (ushort)VarType.Date;
        cell.Double = oaDate;
        var decl = field.Declaration.Member("Value", CalcDb.Com.Declarations.InvokeKind.PropertyPut);
        Ok(field.Run(decl, [(nint)(&cell)]));
    }

    private void PutCurrencyValue(DispatchObject field, long scaledTenThousandths)
    {
        NativeVariant cell = default;
        cell.Vt = (ushort)VarType.Currency;
        cell.Int64 = scaledTenThousandths;
        var decl = field.Declaration.Member("Value", CalcDb.Com.Declarations.InvokeKind.PropertyPut);
        Ok(field.Run(decl, [(nint)(&cell)]));
    }
}
