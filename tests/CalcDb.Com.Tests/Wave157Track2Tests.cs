using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Sql;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 157 Track 2 COM replay tests covering:
/// <list type="bullet">
/// <item><c>hq95</c>: ADO single-source <c>BoundSelect</c> metadata and shape classification (no SQL re-parse in
/// <c>Recordset.BuildSelectColumns</c> or <c>AdoFields.FromSelectColumn</c>) for unary <c>-Decimal</c>, <c>Now()</c>,
/// <c>NotModelled.AdoDecimalExpressionMetadata</c>, and all <c>AdoSelectShape</c> forms.</item>
/// <item><c>evidence/r-q89-ready-gate/timer-and-find-indexed-text-accdb</c> (<c>baa537adde.a1</c>): full replay of
/// <c>Timer()</c> in DAO SELECT, DAO FindFirst, attached <c>TableDef</c> <c>Field.DefaultValue = "=Timer()"</c> on
/// <c>DOUBLE</c>, and ADO SELECT, plus DAO dynaset <c>FindFirst</c>/<c>FindNext</c>/<c>FindLast</c>/<c>FindPrevious</c>
/// over indexed <c>Text(50)</c> (<c>IX_S</c>), including <c>FindFirst "S = ''"</c> returning <c>NoMatch = -1</c> and
/// resetting to row 1 while unindexed <c>Text(50)</c> still matches <c>S = ''</c>.</item>
/// <item><c>evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb</c> (<c>06a1fb34c1.a1</c>, <c>x6bq</c>):
/// full <c>N = 2..8</c> (<c>L = 9</c>) storage-order ladder walk &amp; setter replay plus <c>T20</c> indexed
/// <c>PercentPosition</c> getter replay through DAO.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave157Track2Tests : IDisposable
{
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA15_7000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD15_7000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _connections = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _connections.Count - 1; i >= 0; i--)
        {
            if (_connections[i].IsOpen)
            {
                _ = Method(_connections[i], "Close");
            }
        }
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)VarType.Dispatch && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
            string ldb = Path.ChangeExtension(path, ".ldb");
            try { if (File.Exists(ldb)) { File.Delete(ldb); } } catch { }
        }
    }

    [Fact]
    public void R_q89_timer_and_find_indexed_text_accdb_full_replay()
    {
        // Replays every call of evidence/r-q89-ready-gate/timer-and-find-indexed-text-accdb (baa537adde.a1):
        // setup (calls 3..15), DAO SELECT Timer() (calls 22..32), DAO FindFirst Timer() (calls 33..44),
        // attached TableDef Field.DefaultValue = "=Timer()" on DOUBLE + INSERT + readback (calls 45..62),
        // DAO dynaset FindFirst/FindNext/FindLast/FindPrevious on indexed Text(50) IX_S including S = '' -> NoMatch=-1
        // resetting to ID=1/'Alpha' (calls 63..132), and ADO SELECT Timer() (calls 132..153).
        var fixedNow = new DateTime(2026, 12, 20, 10, 15, 23, 476);
        double expectedTimerDouble = (float)fixedNow.TimeOfDay.TotalSeconds;
        using IDisposable clock = CalcDb.Expressions.ExpressionProgram.PushClock(() => fixedNow);

        string path = NewTempAccdbPath();
        DBEngineObject eng = OpenEngine();
        DatabaseObject d0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(d0);
        Ok(Method(d0, "Execute", "CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", 128));
        Ok(Method(d0, "Execute", "INSERT INTO One (ID) VALUES (1)", 128));
        Ok(Method(d0, "Execute", "CREATE TABLE DefT (ID LONG CONSTRAINT PK_DefT PRIMARY KEY, V DOUBLE)", 128));
        Ok(Method(d0, "Execute", "CREATE TABLE Tx (ID LONG CONSTRAINT PK_Tx PRIMARY KEY, S TEXT(50))", 128));
        Ok(Method(d0, "Execute", "CREATE INDEX IX_S ON Tx (S)", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (1, 'Alpha')", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (2, 'beta')", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (3, 'Beta')", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (4, 'Gamma')", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (5, NULL)", 128));
        Ok(Method(d0, "Execute", "INSERT INTO Tx (ID, S) VALUES (6, '')", 128));
        // Control table without index on S to ensure unindexed Text FindFirst "S = ''" is NOT regressed.
        Ok(Method(d0, "Execute", "CREATE TABLE TxUnindexed (ID LONG CONSTRAINT PK_TxU PRIMARY KEY, S TEXT(50))", 128));
        Ok(Method(d0, "Execute", "INSERT INTO TxUnindexed (ID, S) VALUES (1, 'Alpha')", 128));
        Ok(Method(d0, "Execute", "INSERT INTO TxUnindexed (ID, S) VALUES (6, '')", 128));
        Ok(Method(d0, "Close"));

        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));
        _databases.Add(db);

        // 1. DAO SELECT Timer() AS T FROM One (calls 22..32): Type=7, Size=8, Attributes=1, VT_R8.
        SelectRecordsetObject rt = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Timer() AS T FROM One", 4)));
        DispatchObject rtf = Recover<DispatchObject>(Ok(Get(rt, "Fields")));
        DispatchObject ft = Item(rtf, "T");
        Assert.Equal(7, Int16Value(Ok(Get(ft, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(ft, "Size"))));
        Assert.Equal(1, Int32Value(Ok(Get(ft, "Attributes"))));
        Assert.Equal(expectedTimerDouble, DoubleValue(Ok(Get(ft, "Value"))));
        Ok(Method(rt, "Close"));

        // 2. DAO FindFirst Timer() >= 0 / Timer() < 0 (calls 33..44).
        DaoRecordsetObject ro = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "One", 2)));
        Ok(Method(ro, "FindFirst", "Timer() >= 0"));
        Assert.Equal(0, BoolValue(Ok(Get(ro, "NoMatch"))));
        DispatchObject rof = Recover<DispatchObject>(Ok(Get(ro, "Fields")));
        DispatchObject roi = Item(rof, "ID");
        Assert.Equal(1, Int32Value(Ok(Get(roi, "Value"))));
        Ok(Method(ro, "FindFirst", "Timer() < 0"));
        Assert.Equal(-1, BoolValue(Ok(Get(ro, "NoMatch"))));
        Ok(Method(ro, "Close"));

        // 3. Attached TableDef Field.DefaultValue = "=Timer()" on DOUBLE + INSERT + readback (calls 45..62).
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdDef = Item(tds, "DefT");
        DispatchObject dflds = Recover<DispatchObject>(Ok(Get(tdDef, "Fields")));
        DispatchObject fv = Item(dflds, "V");
        Ok(Put(fv, "DefaultValue", "=Timer()"));
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal(0, Int16Value(Ok(Get(errs, "Count"))));
        Assert.Equal("=Timer()", TextValue(Ok(Get(fv, "DefaultValue"))));
        Ok(Method(db, "Execute", "INSERT INTO DefT (ID) VALUES (1)", 128));
        SelectRecordsetObject rd = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM DefT", 4)));
        Assert.Equal(0, BoolValue(Ok(Get(rd, "EOF"))));
        DispatchObject rdFlds = Recover<DispatchObject>(Ok(Get(rd, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(rdFlds, "Count"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(rdFlds, 0), "Value"))));
        Assert.Equal(expectedTimerDouble, DoubleValue(Ok(Get(Item(rdFlds, 1), "Value"))));
        Ok(Method(rd, "MoveNext"));
        Assert.Equal(-1, BoolValue(Ok(Get(rd, "EOF"))));
        Ok(Method(rd, "Close"));

        // 4. DAO dynaset FindFirst/FindNext/FindLast/FindPrevious on indexed Text(50) IX_S (calls 63..132).
        DaoRecordsetObject rx = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "Tx", 2)));
        DispatchObject rxf = Recover<DispatchObject>(Ok(Get(rx, "Fields")));
        DispatchObject rxid = Item(rxf, "ID");
        DispatchObject rxs = Item(rxf, "S");

        Ok(Method(rx, "FindFirst", "S = 'beta'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindNext", "S = 'beta'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindNext", "S = 'beta'"));
        Assert.Equal(-1, BoolValue(Ok(Get(rx, "NoMatch"))));

        Ok(Method(rx, "FindLast", "S = 'BETA'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindPrevious", "S = 'BETA'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindPrevious", "S = 'BETA'"));
        Assert.Equal(-1, BoolValue(Ok(Get(rx, "NoMatch"))));

        Ok(Method(rx, "FindFirst", "S > 'Alpha'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindNext", "S > 'Alpha'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindLast", "S > 'Alpha'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(4, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Gamma", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindPrevious", "S > 'Alpha'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindFirst", "S LIKE 'b*'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindNext", "S LIKE 'b*'"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(3, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Beta", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindFirst", "S IS NULL"));
        Assert.Equal(0, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(5, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal(VarType.Null, VariantType(Ok(Get(rxs, "Value"))));

        // Calls 127..130: indexed Text FindFirst "S = ''" returns NoMatch=-1 and resets position to row 1 (ID=1, 'Alpha').
        Ok(Method(rx, "FindFirst", "S = ''"));
        Assert.Equal(-1, BoolValue(Ok(Get(rx, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(rxid, "Value"))));
        Assert.Equal("Alpha", TextValue(Ok(Get(rxs, "Value"))));

        Ok(Method(rx, "FindFirst", "S = 'Missing'"));
        Assert.Equal(-1, BoolValue(Ok(Get(rx, "NoMatch"))));
        Ok(Method(rx, "Close"));

        // Control: unindexed Text(50) FindFirst "S = ''" still matches row 6 (ID=6, '').
        DaoRecordsetObject rxu = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "TxUnindexed", 2)));
        DispatchObject rxuf = Recover<DispatchObject>(Ok(Get(rxu, "Fields")));
        Ok(Method(rxu, "FindFirst", "S = ''"));
        Assert.Equal(0, BoolValue(Ok(Get(rxu, "NoMatch"))));
        Assert.Equal(6, Int32Value(Ok(Get(Item(rxuf, "ID"), "Value"))));
        Assert.Equal("", TextValue(Ok(Get(Item(rxuf, "S"), "Value"))));
        Ok(Method(rxu, "Close"));

        Ok(Method(db, "Close"));

        // 5. ADO SELECT Timer() AS T FROM One (calls 141..151): adDouble(5), DefinedSize=8, ActualSize=8, VT_R8.
        AdoConnectionObject cn = OpenAdoPath(path);
        AdoRecordsetObject ars = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT Timer() AS T FROM One")));
        DispatchObject aflds = Recover<DispatchObject>(Ok(Get(ars, "Fields")));
        DispatchObject aft = Item(aflds, "T");
        Assert.Equal(5, Int32Value(Ok(Get(aft, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(aft, "DefinedSize"))));
        Assert.Equal(8, Int32Value(Ok(Get(aft, "ActualSize"))));
        Assert.Equal(expectedTimerDouble, DoubleValue(Ok(Get(aft, "Value"))));
        Ok(Method(ars, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void R_q89_percent_position_multipage_ladder_accdb_n2_to_n8_and_t20_full_replay()
    {
        // Replays every storage-order ladder step (N=2..8, L=9) and T20 indexed getter of
        // evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb (06a1fb34c1.a1).
        string path = NewTempAccdbPath();
        DBEngineObject eng = OpenEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db);

        Ok(Method(db, "Execute", "CREATE TABLE S9 (K LONG CONSTRAINT PK_S9 PRIMARY KEY)", 128));
        for (int k = 1; k <= 9; k++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO S9 (K) VALUES ({k})", 128));
        }

        string pad200 = new('u', 200);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Pad TEXT(255))", 128));
        Ok(Method(db, "Execute", $"INSERT INTO T (ID, Pad) SELECT K, '{pad200}' FROM S9", 128));

        double[] probes = [0, 10, 25, 33.33, 50, 66.67, 75, 90, 99.9];
        int[][] expectedIdsByN =
        [
            [1, 1, 3, 3, 1, 4, 5, 8, 9],          // N = 2 (18 rows)
            [1, 1, 3, 3, 9, 4, 12, 16, 18],       // N = 3 (27 rows)
            [1, 1, 5, 6, 14, 18, 19, 24, 27],     // N = 4 (36 rows)
            [1, 1, 5, 6, 14, 25, 27, 32, 36],     // N = 5 (45 rows)
            [1, 1, 5, 6, 19, 25, 34, 40, 45],     // N = 6 (54 rows)
            [1, 1, 5, 18, 27, 31, 41, 48, 54],    // N = 7 (63 rows)
            [1, 1, 17, 18, 32, 45, 48, 56, 63],   // N = 8 (72 rows)
        ];

        for (int n = 2; n <= 8; n++)
        {
            int offset = (n - 1) * 9;
            Ok(Method(db, "Execute", $"INSERT INTO T (ID, Pad) SELECT K + {offset}, '{pad200}' FROM S9", 128));
            DaoRecordsetObject rs = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject idFld = Item(flds, "ID");

            int totalRows = n * 9;
            for (int r = 0; r < totalRows; r++)
            {
                Assert.Equal(0, BoolValue(Ok(Get(rs, "EOF"))));
                Assert.Equal(r + 1, Int32Value(Ok(Get(idFld, "Value"))));
                Assert.Equal((float)(100.0 * r / totalRows), SingleValue(Ok(Get(rs, "PercentPosition"))), precision: 4);
                Ok(Method(rs, "MoveNext"));
            }
            Assert.Equal(-1, BoolValue(Ok(Get(rs, "EOF"))));

            int[] expectedIds = expectedIdsByN[n - 2];
            for (int i = 0; i < probes.Length; i++)
            {
                Ok(Put(rs, "PercentPosition", probes[i]));
                int expectedId = expectedIds[i];
                Assert.Equal(expectedId, Int32Value(Ok(Get(idFld, "Value"))));
                Assert.Equal((float)(100.0 * (expectedId - 1) / totalRows), SingleValue(Ok(Get(rs, "PercentPosition"))), precision: 4);
            }
            Ok(Method(rs, "Close"));
        }

        // T20 indexed PercentPosition getter (calls 331..344): period-4 pattern 0,0,5,10,20,20,25,30,...
        Ok(Method(db, "Execute", "CREATE TABLE T20 (ID LONG CONSTRAINT PK PRIMARY KEY, Pad TEXT(50))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T20 (ID, Pad) SELECT K, 'row' FROM S9", 128));
        Ok(Method(db, "Execute", "INSERT INTO T20 (ID, Pad) SELECT K + 9, 'row' FROM S9", 128));
        Ok(Method(db, "Execute", "INSERT INTO T20 (ID, Pad) VALUES (19, 'row')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T20 (ID, Pad) VALUES (20, 'row')", 128));

        DaoRecordsetObject r20 = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T20", 1)));
        Ok(Put(r20, "Index", "PK"));
        DispatchObject f20 = Recover<DispatchObject>(Ok(Get(r20, "Fields")));
        DispatchObject i20 = Item(f20, "ID");
        float[] expectedT20 = [0, 0, 5, 10, 20, 20, 25, 30, 40, 40, 45, 50, 60, 60, 65, 70, 80, 80, 85, 90];
        for (int i = 0; i < expectedT20.Length; i++)
        {
            Assert.Equal(0, BoolValue(Ok(Get(r20, "EOF"))));
            Assert.Equal(i + 1, Int32Value(Ok(Get(i20, "Value"))));
            Assert.Equal(expectedT20[i], SingleValue(Ok(Get(r20, "PercentPosition"))));
            Ok(Method(r20, "MoveNext"));
        }
        Assert.Equal(-1, BoolValue(Ok(Get(r20, "EOF"))));
        Ok(Method(r20, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Hq95_ado_bound_select_metadata_unary_decimal_now_and_shapes_without_reparse()
    {
        // Verifies hq95 single-source BoundSelect ADO metadata (r-fix-wire-ado/fields-meta-decimal-expressions #151-168,
        // r-ado-1b/fields-meta-expressions #19[17]/#36[17], r-ado-1b/rs-source-kinds):
        // unary -Decimal, Now(), NotModelled.AdoDecimalExpressionMetadata refusal, and ADO RecordCount shape classification.
        string path = NewTempAccdbPath();
        DBEngineObject eng = OpenEngine();
        DatabaseObject d0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(d0);
        Ok(Method(d0, "Close"));

        AdoConnectionObject cn = OpenAdoPath(path);
        Ok(Method(cn, "Execute", "CREATE TABLE D (ID LONG CONSTRAINT PK_D PRIMARY KEY, N DECIMAL(18,4), N2 DECIMAL(10,2))"));
        Ok(Method(cn, "Execute", "INSERT INTO D (ID, N, N2) VALUES (1, 12.3456, 3.25)"));
        Ok(Method(cn, "Execute", "INSERT INTO D (ID, N, N2) VALUES (2, -4.5000, 1.50)"));

        // Unary -Decimal (qualified and unqualified) and Now() on server cursor (CursorLocation=2):
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT -N AS NegN, -D.N AS QualNegN, Now() AS Ts FROM D ORDER BY ID")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));

        foreach (string colName in new[] { "NegN", "QualNegN" })
        {
            DispatchObject f = Item(flds, colName);
            Assert.Equal(131, Int32Value(Ok(Get(f, "Type"))));
            Assert.Equal(19, Int32Value(Ok(Get(f, "DefinedSize"))));
            Assert.Equal(18, ByteValue(Ok(Get(f, "Precision"))));
            Assert.Equal(4, ByteValue(Ok(Get(f, "NumericScale"))));
            Assert.Equal(114, Int32Value(Ok(Get(f, "Attributes"))));
            Assert.Equal(16, Int32Value(Ok(Get(f, "ActualSize"))));
        }

        DispatchObject fTs = Item(flds, "Ts");
        Assert.Equal(7, Int32Value(Ok(Get(fTs, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(fTs, "DefinedSize"))));
        Assert.Equal(255, ByteValue(Ok(Get(fTs, "Precision"))));
        Assert.Equal(255, ByteValue(Ok(Get(fTs, "NumericScale"))));
        Assert.Equal(114, Int32Value(Ok(Get(fTs, "Attributes"))));
        Ok(Method(rs, "Close"));

        // Unrecorded Decimal expression (1.5 + 2.25: mixed-scale Decimal literals -> DAO type 20 without recorded precision/scale)
        // retains explicit NotModelled.AdoDecimalExpressionMetadata refusal, while mixed-scale stored Decimal addition
        // (N DECIMAL(18,4) + N2 DECIMAL(10,2)) reports exact ADO metadata per evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-accdb
        // (ars_ado_d2_d4: adNumeric=131, DefinedSize=19, Precision=max(18-4,10-2)+max(4,2)=18, NumericScale=4, Attributes=114).
        AdoRecordsetObject rsCdec = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT 1.5 + 2.25 AS DecExpr FROM D")));
        DispatchObject cdecFlds = Recover<DispatchObject>(Ok(Get(rsCdec, "Fields")));
        DispatchObject cdecCol = Item(cdecFlds, "DecExpr");
        Failure cdecFail = Fail(Get(cdecCol, "Precision"));
        Assert.Contains("NotModelled.AdoDecimalExpressionMetadata", cdecFail.Description);
        Ok(Method(rsCdec, "Close"));

        AdoRecordsetObject rsMixed = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT N + N2 AS MixN FROM D")));
        DispatchObject mixedFlds = Recover<DispatchObject>(Ok(Get(rsMixed, "Fields")));
        DispatchObject mixedCol = Item(mixedFlds, "MixN");
        Assert.Equal(131, Int32Value(Ok(Get(mixedCol, "Type"))));
        Assert.Equal(19, Int32Value(Ok(Get(mixedCol, "DefinedSize"))));
        Assert.Equal(18, ByteValue(Ok(Get(mixedCol, "Precision"))));
        Assert.Equal(4, ByteValue(Ok(Get(mixedCol, "NumericScale"))));
        Assert.Equal(114, Int32Value(Ok(Get(mixedCol, "Attributes"))));
        Ok(Method(rsMixed, "Close"));

        // Shape classification without SQL re-parse: verify BoundSelect-backed AdoSelectShape directly and
        // confirm client static RecordCount obeys Supports(adBookmark) ? exactRowCount : -1
        // (evidence/r-q118-ado-recordcount/client-static-accdb 16da83d3cb.a1).
        {
            AdoRecordsetObject rsPlain = CreateAdoRecordset();
            Ok(Put(rsPlain, "CursorLocation", 3));
            Ok(Method(rsPlain, "Open", "SELECT ID FROM D", cn, 3, 1));
            Assert.Equal(2, Int32Value(Ok(Get(rsPlain, "RecordCount"))));
            Ok(Method(rsPlain, "Close"));
        }
        foreach ((string shapeSql, AdoSelectShape expectedShape, int expectedCount) in new (string, AdoSelectShape, int)[]
        {
            ("SELECT 1 AS X", AdoSelectShape.NoFrom, 1),
            ("SELECT COUNT(*) AS C FROM D", AdoSelectShape.UngroupedAggregate, 1),
            ("SELECT ID FROM D GROUP BY ID", AdoSelectShape.GroupByUnordered, 2),
            ("SELECT ID FROM D GROUP BY ID ORDER BY ID", AdoSelectShape.GroupByOrderBy, 2),
            ("SELECT ID FROM (SELECT ID FROM D) AS Sub ORDER BY ID", AdoSelectShape.Subquery, 2),
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(shapeSql, cn.OpenSession!.SqlWithViews, out SqlFailure? prepFail, ansi92Like: true);
            Assert.NotNull(plan);
            Assert.Null(prepFail);
            Assert.Equal(expectedShape, SelectRowSource.ClassifySelectShape(plan!));

            AdoRecordsetObject shapeRs = CreateAdoRecordset();
            Ok(Put(shapeRs, "CursorLocation", 3));
            Ok(Method(shapeRs, "Open", shapeSql, cn, 3, 1));
            Assert.Equal(-1, BoolValue(Ok(Method(shapeRs, "Supports", 8192))));
            Assert.Equal(expectedCount, Int32Value(Ok(Get(shapeRs, "RecordCount"))));
            Ok(Method(shapeRs, "Close"));
        }

        Ok(Method(cn, "Close"));
    }

    private string NewTempAccdbPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w157-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        return path;
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _connections.Add(cn);
        return cn;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case float f:
                cell->Vt = (ushort)VarType.R4;
                cell->Int64 = BitConverter.SingleToUInt32Bits(f);
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case ComObject obj:
                cell->Vt = (ushort)VarType.Dispatch;
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                cell->Pointer = disp;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private static VarType VariantType(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        VarType vt = (VarType)v.Vt;
        result.ReleaseUntaken();
        return vt;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static byte ByteValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        byte val = unchecked((byte)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float val = BitConverter.UInt32BitsToSingle(unchecked((uint)v.Int64));
        result.ReleaseUntaken();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }
}
