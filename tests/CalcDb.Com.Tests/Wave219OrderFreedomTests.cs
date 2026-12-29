using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Values;
using CalcDb.Foundation;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 219A (Book v1.3 <c>RC-66</c> <c>SemanticContract</c>): end-to-end COM DAO &amp; ADO regression tests for
/// the real-world Excel VBA <c>TboShareholdersByCodeDate</c> multi-table joined <c>ORDER BY</c> query (&gt; 1,000 rows,
/// multi-page ACCDB &amp; Jet 4 MDB, tied keys) and unordered <c>IgnoreNulls</c> dynaset row completeness.
/// </summary>
public sealed unsafe class Wave219OrderFreedomTests : IDisposable
{
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "calcdb-w219-" + Guid.NewGuid().ToString("N"));
    private readonly HostBinding _daoBinding = new(0xDA0_2190, Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(0xAD0_2190, Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];

    public Wave219OrderFreedomTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i].Obj is SelectRecordsetObject srs && !srs.Closed)
            {
                _ = Method(srs, "Close");
            }
            else if (_held[i].Obj is RecordsetObject trs && !trs.Closed)
            {
                _ = Method(trs, "Close");
            }
            else if (_held[i].Obj is AdoRecordsetObject ars)
            {
                _ = Method(ars, "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i].Obj is DatabaseObject db && !db.Closed)
            {
                _ = Method(db, "Close");
            }
            else if (_held[i].Obj is AdoConnectionObject cn)
            {
                _ = Method(cn, "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i].Ptr);
        }
        foreach (nint p in _cells)
        {
            var v = (NativeVariant*)p;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if ((VarType)v->Vt == VarType.Dispatch && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void TboShareholdersByCodeDate_real_world_repro_succeeds_across_dao_dynaset_snapshot_and_ado_recordset(
        string ext,
        int createOption)
    {
        string path = Path.Combine(_tempDir, $"tbo-repro{ext}");
        var expectedRows = new List<(string ShareCode, string Name, double DateNum, int NoOfShares)>(1200);

        // Seed multi-page database (> 1,000 rows) with deliberate ORDER BY ties across multiple pages.
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, createOption)));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Shareholders (Code TEXT(10) CONSTRAINT PK_Sh PRIMARY KEY, Name TEXT(40))", 128));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Holdings (HoldingID COUNTER CONSTRAINT PK_H PRIMARY KEY, ShareCode TEXT(10), ShareholderCode TEXT(10), [Date] DATETIME, NoOfShares LONG)", 128));

        const int shareholderCount = 40;
        var shareholderNames = new string[shareholderCount];
        for (int s = 0; s < shareholderCount; s++)
        {
            string code = $"SH{s + 1:000}";
            string name = $"Shareholder {(char)('A' + (s % 26))} #{s + 1:00}";
            shareholderNames[s] = name;
            Ok(Method(seedDb, "Execute", $"INSERT INTO Shareholders (Code, Name) VALUES ('{code}', '{name}')", 128));
        }

        // 5 share codes x 6 dates x 40 rows = 1,200 rows; deliberate ties on (ShareCode, Date, NoOfShares).
        string[] shareCodes = ["BHP", "CBA", "CSL", "NAB", "WBC"];
        (string SqlDate, double Serial)[] dates =
        [
            ("#2025-01-31#", new DateTime(2025, 1, 31).ToOADate()),
            ("#2025-02-28#", new DateTime(2025, 2, 28).ToOADate()),
            ("#2025-03-31#", new DateTime(2025, 3, 31).ToOADate()),
            ("#2025-04-30#", new DateTime(2025, 4, 30).ToOADate()),
            ("#2025-05-31#", new DateTime(2025, 5, 31).ToOADate()),
            ("#2025-06-30#", new DateTime(2025, 6, 30).ToOADate()),
        ];

        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(workspaces, "Item", 0)));
        // Use a single transaction so 1,200 inserts finish quickly.
        Ok(Method(ws, "BeginTrans"));
        int rowNum = 0;
        for (int sc = 0; sc < shareCodes.Length; sc++)
        {
            for (int d = 0; d < dates.Length; d++)
            {
                for (int s = 0; s < shareholderCount; s++)
                {
                    int shares = ((s % 5) + 1) * 1000; // 8-way ties per (ShareCode, Date, NoOfShares)!
                    string shCode = $"SH{s + 1:000}";
                    Ok(Method(
                        seedDb,
                        "Execute",
                        $"INSERT INTO Holdings (ShareCode, ShareholderCode, [Date], NoOfShares) VALUES ('{shareCodes[sc]}', '{shCode}', {dates[d].SqlDate}, {shares})",
                        128));
                    expectedRows.Add((shareCodes[sc], shareholderNames[s], dates[d].Serial, shares));
                    rowNum++;
                }
            }
        }
        Ok(Method(ws, "CommitTrans"));
        Assert.Equal(1200, rowNum);
        Ok(Method(seedDb, "Close"));

        var expectedMultiset = expectedRows
            .OrderBy(static r => r.ShareCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static r => r.DateNum)
            .ThenBy(static r => r.NoOfShares)
            .ThenBy(static r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        const string sql =
            "SELECT Holdings.ShareCode, Shareholders.Name, 1*Holdings.[Date] AS DateNum, Holdings.NoOfShares " +
            "FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code " +
            "ORDER BY Holdings.ShareCode, Holdings.[Date] DESC, Holdings.NoOfShares DESC";

        // 1. DAO Dynaset (2) and DAO Snapshot (4): MoveLast -> MoveFirst -> RecordCount == 1200 -> GetRows(1200).
        DatabaseObject readDb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
        foreach (int daoType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(readDb, "OpenRecordset", sql, daoType)));
            Ok(Method(rs, "MoveLast"));
            int rc = IntValue(Ok(Get(rs, "RecordCount")));
            Assert.Equal(1200, rc);
            Ok(Method(rs, "MoveFirst"));
            CallResult gr = Ok(Method(rs, "GetRows", rc));
            VerifyTboGetRows(gr, expectedMultiset, $"DAO(type={daoType}, ext={ext})");
            Ok(Method(rs, "Close"));
        }
        Ok(Method(readDb, "Close"));

        // 2. ADO Recordset (adOpenKeyset = 1 and adOpenStatic = 3, adLockReadOnly = 1):
        //    MoveLast -> MoveFirst -> RecordCount == 1200 -> GetRows(1200).
        const string adoSql =
            "SELECT Holdings.ShareCode, Shareholders.Name, Holdings.[Date], Holdings.NoOfShares " +
            "FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code " +
            "ORDER BY Holdings.ShareCode, Holdings.[Date] DESC, Holdings.NoOfShares DESC";
        AdoConnectionObject cn = OpenAdoPath(path);
        foreach (int adoCursorType in new[] { 1, 3 })
        {
            AdoRecordsetObject adoRs = CreateAdoRecordset();
            Ok(Method(adoRs, "Open", adoSql, cn, adoCursorType, 1));
            Ok(Method(adoRs, "MoveLast"));
            int adoRc = IntValue(Ok(Get(adoRs, "RecordCount")));
            Assert.Equal(1200, adoRc);
            Ok(Method(adoRs, "MoveFirst"));
            CallResult adoGr = Ok(Method(adoRs, "GetRows", adoRc));
            VerifyTboGetRows(adoGr, expectedMultiset, $"ADO(cursor={adoCursorType}, ext={ext})", expectDateVt: VarType.Date);
            Ok(Method(adoRs, "Close"));
        }
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Dao_OpenRecordset_dynaset_over_ignore_nulls_index_returns_all_rows_including_nulls()
    {
        string path = Path.Combine(_tempDir, "ignore-nulls.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));

        Ok(Method(db, "Execute", "CREATE TABLE TIgn (ID LONG, K TEXT(10))", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_Ign ON TIgn (K) WITH IGNORE NULL", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (1, Null)", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (2, 'b')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (3, Null)", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (4, 'a')", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (5, Null)", 128));
        Ok(Method(db, "Execute", "INSERT INTO TIgn VALUES (6, 'c')", 128));

        // Table-opened DAO Dynaset ("TIgn", dbOpenDynaset = 2) must return all 6 rows including all 3 NULL-key rows.
        RecordsetObject tableRs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "TIgn", DbOpenDynaset)));
        (int Id, string? K)[] tableRows = DrainIdAndNullableText(tableRs);
        Assert.Equal([1, 2, 3, 4, 5, 6], tableRows.Select(static r => r.Id).Order().ToArray());
        Assert.Equal(3, tableRows.Count(static r => r.K is null));
        Ok(Method(tableRs, "Close"));

        // SQL-opened DAO Dynaset ("SELECT ID, K FROM TIgn", dbOpenDynaset = 2) must return all 6 rows including all 3 NULL-key rows.
        SelectRecordsetObject sqlRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, K FROM TIgn", DbOpenDynaset)));
        (int Id, string? K)[] sqlRows = DrainIdAndNullableText(sqlRs);
        Assert.Equal([1, 2, 3, 4, 5, 6], sqlRows.Select(static r => r.Id).Order().ToArray());
        Assert.Equal(3, sqlRows.Count(static r => r.K is null));
        Ok(Method(sqlRs, "Close"));

        Ok(Method(db, "Close"));
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Holdings_indexed_double_sum_having_join_succeeds_across_dao_and_ado(string ext, int createOption)
    {
        string path = Path.Combine(_tempDir, $"holdings-randval{ext}");

        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, createOption)));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Shareholders (Code TEXT(12) CONSTRAINT PK_Sh PRIMARY KEY, Name TEXT(60))", 128));
        Ok(Method(seedDb, "Execute", "CREATE TABLE Holdings (HoldingID COUNTER CONSTRAINT PK_H PRIMARY KEY, ShareholderCode TEXT(12), [Date] DATETIME, RandValue DOUBLE, Remarks TEXT(120))", 128));
        Ok(Method(seedDb, "Execute", "CREATE INDEX IX_H_Sh ON Holdings (ShareholderCode)", 128));

        Ok(Method(seedDb, "Execute", "INSERT INTO Shareholders (Code, Name) VALUES ('SH001', 'Alpha Sovereign Fund')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Shareholders (Code, Name) VALUES ('SH002', 'Beta Pension Trust')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Shareholders (Code, Name) VALUES ('SH003', 'Gamma Retail Holdings')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Shareholders (Code, Name) VALUES ('SH004', 'Delta Infrastructure Partners')", 128));

        DispatchObject workspaces = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(workspaces, "Item", 0)));
        Ok(Method(ws, "BeginTrans"));
        string pad = new('x', 80);
        for (int i = 0; i < 40; i++)
        {
            Ok(Method(seedDb, "Execute", $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH001', #27 Nov 2026#, 40000000.0, '{pad}')", 128));
            Ok(Method(seedDb, "Execute", $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH002', #27 Nov 2026#, 62500000.0, '{pad}')", 128));
            Ok(Method(seedDb, "Execute", $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH003', #27 Nov 2026#, 10000000.0, '{pad}')", 128));
            Ok(Method(seedDb, "Execute", $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH004', #27 Nov 2026#, 25000000.0, '{pad}')", 128));
            Ok(Method(seedDb, "Execute", $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH003', #26 Nov 2026#, 500000000.0, '{pad}')", 128));
        }
        Ok(Method(ws, "CommitTrans"));
        Ok(Method(seedDb, "Close"));

        const string sql =
            """
            SELECT     S.Name, H.MyRandValue
            FROM (SELECT       H.ShareholderCode, SUM(H.RandValue) As MyRandValue
                  FROM         Holdings As H
                  WHERE        H.Date = #27 Nov 2026#
                  GROUP BY     H.ShareholderCode
                  HAVING       SUM(H.RandValue) >= 1000000000.000000) As H
            INNER JOIN Shareholders As S
                  ON H.ShareholderCode = S.Code
            ORDER BY H.MyRandValue DESC
            """;

        (string Name, double Value)[] expected =
        [
            ("Beta Pension Trust", 2_500_000_000.0),
            ("Alpha Sovereign Fund", 1_600_000_000.0),
            ("Delta Infrastructure Partners", 1_000_000_000.0),
        ];

        // DAO Dynaset & Snapshot.
        DatabaseObject daoDb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, true)));
        foreach (int openType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", sql, openType)));
            Assert.Equal(expected, DrainNameAndDouble(rs));
            Ok(Method(rs, "Close"));
        }
        Ok(Method(daoDb, "Close"));

        // ADO Recordset.
        AdoConnectionObject cn = OpenAdoPath(path);
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Method(ars, "Open", sql, cn, 3, 1));
        Assert.Equal(expected, DrainNameAndDouble(ars));
        Ok(Method(ars, "Close"));
        Ok(Method(cn, "Close"));
    }

    private (string Name, double Value)[] DrainNameAndDouble(DispatchObject rs)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fName = Recover<DispatchObject>(Ok(Get(fields, "Item", "Name")));
        DispatchObject fVal = Recover<DispatchObject>(Ok(Get(fields, "Item", "MyRandValue")));
        var rows = new List<(string, double)>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            CallResult nRes = Ok(Get(fName, "Value"));
            NativeVariant nv = nRes.HasScalar ? nRes.Scalar : *nRes.Value!.Pointer;
            Assert.Equal(VarType.Bstr, (VarType)nv.Vt);
            string name = nv.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(nv.Pointer);
            nRes.ReleaseUntaken();

            CallResult vRes = Ok(Get(fVal, "Value"));
            NativeVariant vv = vRes.HasScalar ? vRes.Scalar : *vRes.Value!.Pointer;
            Assert.Equal(VarType.R8, (VarType)vv.Vt);
            double val = vv.Double;
            vRes.ReleaseUntaken();

            rows.Add((name, val));
            Ok(Method(rs, "MoveNext"));
        }
        return [.. rows];
    }

    private static void VerifyTboGetRows(
        CallResult gr,
        (string ShareCode, string Name, double DateNum, int NoOfShares)[] expectedMultiset,
        string context,
        VarType expectDateVt = VarType.R8)
    {
        using OwnedVariant owned = gr.Value!;
        NativeVariant* v = owned.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), v->Vt);
        nint psa = v->Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal([(0, 4), (0, expectedMultiset.Length)], shape);

        NativeVariant* data = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
        var actual = new List<(string ShareCode, string Name, double DateNum, int NoOfShares)>(expectedMultiset.Length);

        string prevCode = "";
        double prevDate = double.PositiveInfinity;
        int prevShares = int.MaxValue;

        for (int r = 0; r < expectedMultiset.Length; r++)
        {
            NativeVariant c0 = data[(r * 4) + 0];
            NativeVariant c1 = data[(r * 4) + 1];
            NativeVariant c2 = data[(r * 4) + 2];
            NativeVariant c3 = data[(r * 4) + 3];

            Assert.Equal((ushort)VarType.Bstr, c0.Vt);
            Assert.Equal((ushort)VarType.Bstr, c1.Vt);
            Assert.Equal((ushort)expectDateVt, c2.Vt);
            Assert.Equal((ushort)VarType.I4, c3.Vt);

            string code = c0.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(c0.Pointer);
            string name = c1.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(c1.Pointer);
            double dateNum = c2.Double;
            int shares = unchecked((int)c3.Int64);

            // Verify exact ORDER BY ShareCode ASC, Date DESC, NoOfShares DESC monotonicity.
            if (r > 0)
            {
                int cmpCode = string.Compare(code, prevCode, StringComparison.OrdinalIgnoreCase);
                Assert.True(cmpCode >= 0, $"{context} row {r}: ShareCode ASC violated ({code} < {prevCode})");
                if (cmpCode == 0)
                {
                    Assert.True(dateNum <= prevDate, $"{context} row {r}: Date DESC violated ({dateNum} > {prevDate})");
                    if (dateNum == prevDate)
                    {
                        Assert.True(shares <= prevShares, $"{context} row {r}: NoOfShares DESC violated ({shares} > {prevShares})");
                    }
                }
            }
            prevCode = code;
            prevDate = dateNum;
            prevShares = shares;

            actual.Add((code, name, dateNum, shares));
        }

        var actualMultiset = actual
            .OrderBy(static r => r.ShareCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static r => r.DateNum)
            .ThenBy(static r => r.NoOfShares)
            .ThenBy(static r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(expectedMultiset, actualMultiset);
    }

    private (int Id, string? K)[] DrainIdAndNullableText(DispatchObject rs)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Recover<DispatchObject>(Ok(Get(fields, "Item", "ID")));
        DispatchObject fK = Recover<DispatchObject>(Ok(Get(fields, "Item", "K")));
        var rows = new List<(int, string?)>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            int id = IntValue(Ok(Get(fId, "Value")));
            CallResult kRes = Ok(Get(fK, "Value"));
            NativeVariant kv = kRes.HasScalar ? kRes.Scalar : *kRes.Value!.Pointer;
            string? k = (VarType)kv.Vt == VarType.Null ? null : (kv.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(kv.Pointer));
            kRes.ReleaseUntaken();
            rows.Add((id, k));
            Ok(Method(rs, "MoveNext"));
        }
        return [.. rows];
    }

    private DBEngineObject CreateDaoEngine()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(ptr);
        _held.Add((eng, ptr));
        return eng;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _held.Add((cn, ptr));
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(ptr);
        _held.Add((rs, ptr));
        return rs;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = 0x80020004;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                v->Pointer = disp;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[Math.Max(decl.Parameters.Count, args.Length)];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result, string? detail = null)
    {
        Assert.True(result.Failure is null, $"{detail}: {result.Failure?.Description}");
        return result;
    }

    private static int IntValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }
}
