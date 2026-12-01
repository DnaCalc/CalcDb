using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 41 Track A DAO crosstab (<c>QueryDef.Fields</c>, <c>Parameters</c>, <c>OpenRecordset</c>, positioning,
/// <c>Requery</c>) parity tests citing retained oracle evidence records.
/// </summary>
public sealed unsafe class Wave41CrosstabComTests : IDisposable
{
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string Sql23SelAccdb = "5d31b97ff489f35a6ad7ed5ffe8265894faeb8f5d3eed2c2d1840bd8ee0bbc34";
    private const string FixExprSqlExprAccdb = "14e62bb80b399f2f7110153e276e8f44d3c244e57506f40dacf1d6ffd3fe9bbf";
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_1000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            TryDelete(path);
            TryDelete(Path.ChangeExtension(path, ".laccdb"));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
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

    private DatabaseObject OpenFixture(string sha, bool readOnly)
    {
        string copy = Path.Combine(Path.GetTempPath(), $"calcdb-w41-{Guid.NewGuid():N}.accdb");
        File.WriteAllBytes(copy, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha));
        _files.Add(copy);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", copy, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(MarshalArg)]);

    private CallResult Put(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [.. args.Select(MarshalArg)]);

    private CallResult Method(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.Method), [.. args.Select(MarshalArg)]);

    private nint MarshalArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? 0xFFFF : 0;
                break;
            case short s:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = (ushort)s;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = (uint)i;
                break;
            case string text:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(text);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private T Item<T>(DispatchObject collection, object index) where T : ComObject =>
        Recover<T>(Ok(Get(collection, "Item", index)));

    private static short Int16Of(CallResult r)
    {
        CallResult ok = Ok(r);
        Assert.True(ok.HasScalar && (VarType)ok.Scalar.Vt == VarType.I2);
        return unchecked((short)ok.Scalar.Int64);
    }

    private static int Int32Of(CallResult r)
    {
        CallResult ok = Ok(r);
        NativeVariant v = ok.HasScalar ? ok.Scalar : *ok.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        ok.ReleaseUntaken();
        return val;
    }

    private static bool BoolOf(CallResult r)
    {
        CallResult ok = Ok(r);
        Assert.True(ok.HasScalar && (VarType)ok.Scalar.Vt == VarType.Bool);
        return (short)ok.Scalar.Int64 != 0;
    }

    private static string TextOf(CallResult r)
    {
        CallResult ok = Ok(r);
        NativeVariant v = ok.HasScalar ? ok.Scalar : *ok.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        ok.ReleaseUntaken();
        return text;
    }

    private static void AssertDaoError(CallResult result, int number, string source, bool errorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal((FailureKind.Dao, number, source, errorInfo),
            (result.Failure!.Kind, result.Failure.Number, result.Failure.Source, result.Failure.PublishesErrorInfo));
    }

    [Fact]
    public void QueryDef_QCross_Fields_all_members_match_oracle()
    {
        // evidence/r-dao-1b/querydef-fields-members (#18-#19) & r-dao-1b/querydef-members-each (QCross):
        // QCross row heading Name -> Type=10, Attributes=2, CollatingOrder=1033, DataUpdatable=False, Required=True,
        // SourceTable="Parent", SourceField="Name", Properties.Count=25;
        // pivot fields "1".."5" -> Type=7, Attributes=1, CollatingOrder=1033, DataUpdatable=False, Required=False,
        // SourceTable="", SourceField="", Properties.Count=24, plus standard definition-field error codes.
        DatabaseObject db = OpenFixture(Dao1bRichAccdb, readOnly: true);
        DispatchObject qds = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        QueryDefObject qCross = Item<QueryDefObject>(qds, "QCross");
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(qCross, "Fields")));
        Assert.Equal((short)6, Int16Of(Get(fields, "Count")));

        DispatchObject f0 = Item<DispatchObject>(fields, 0);
        Assert.Equal("Name", TextOf(Get(f0, "Name")));
        Assert.Equal((short)10, Int16Of(Get(f0, "Type")));
        Assert.Equal(2, Int32Of(Get(f0, "Attributes")));
        Assert.Equal(1033, Int32Of(Get(f0, "CollatingOrder")));
        Assert.False(BoolOf(Get(f0, "DataUpdatable")));
        Assert.True(BoolOf(Get(f0, "Required")));
        Assert.Equal("Parent", TextOf(Get(f0, "SourceTable")));
        Assert.Equal("Name", TextOf(Get(f0, "SourceField")));
        AssertDaoError(Get(f0, "ComplexType"), 3219, "DAO.Field", errorInfo: false);
        AssertDaoError(Get(f0, "FieldSize"), 3267, "DAO.Field", errorInfo: false);
        AssertDaoError(Get(f0, "OriginalValue"), 3251, "DAO.Field", errorInfo: false);
        AssertDaoError(Get(f0, "Value"), 3219, "DAO.Field", errorInfo: true);
        AssertDaoError(Get(f0, "VisibleValue"), 3251, "DAO.Field", errorInfo: false);
        DispatchObject f0Props = Recover<DispatchObject>(Ok(Get(f0, "Properties")));
        Assert.Equal((short)25, Int16Of(Get(f0Props, "Count")));

        for (int i = 1; i <= 5; i++)
        {
            DispatchObject fi = Item<DispatchObject>(fields, i);
            Assert.Equal((short)7, Int16Of(Get(fi, "Type")));
            Assert.Equal(1, Int32Of(Get(fi, "Attributes")));
            Assert.Equal(1033, Int32Of(Get(fi, "CollatingOrder")));
            Assert.False(BoolOf(Get(fi, "DataUpdatable")));
            Assert.False(BoolOf(Get(fi, "Required")));
            Assert.Equal("", TextOf(Get(fi, "SourceTable")));
            Assert.Equal("", TextOf(Get(fi, "SourceField")));
            DispatchObject fiProps = Recover<DispatchObject>(Ok(Get(fi, "Properties")));
            Assert.Equal((short)24, Int16Of(Get(fiProps, "Count")));
        }
    }

    [Fact]
    public void Saved_crosstab_QueryDef_Fields_and_parameterized_lifetime_and_Requery_match_oracle()
    {
        // evidence/r-cat-1b/qd-view-crosstab (#6..#40):
        // Type=0 on writable open and Type=16 on read-only open; Fields.Count=5 (A + "1".."4").
        DatabaseObject rwDb = OpenFixture(Cat1bBaseAccdb, readOnly: false);
        QueryDefObject qxCreated = Recover<QueryDefObject>(Ok(Method(rwDb, "CreateQueryDef", "QXtab", "TRANSFORM Sum(B) AS SB SELECT A FROM T GROUP BY A PIVOT ID;")));
        Assert.Equal((short)0, Int16Of(Get(qxCreated, "Type")));
        DispatchObject rwFields = Recover<DispatchObject>(Ok(Get(qxCreated, "Fields")));
        Assert.Equal((short)5, Int16Of(Get(rwFields, "Count")));
        Ok(Method(rwDb, "Close"));

        // evidence/r-sql-2-3/pivot-schema-lifetime (#6..#53):
        // Parameterized crosstab QXtab keeps Fields.Count == 0 before assignment, after assignment, and after OpenRecordset;
        // Recordset.Fields exposes 4 columns ("Grp", "<>", "a", "b"); Requery fails 3251.
        DatabaseObject selDb = OpenFixture(Sql23SelAccdb, readOnly: false);
        DispatchObject selQds = Recover<DispatchObject>(Ok(Get(selDb, "QueryDefs")));
        QueryDefObject qx = Item<QueryDefObject>(selQds, "QXtab");
        DispatchObject qxFieldsBefore = Recover<DispatchObject>(Ok(Get(qx, "Fields")));
        Assert.Equal((short)0, Int16Of(Get(qxFieldsBefore, "Count")));

        DispatchObject parms = Recover<DispatchObject>(Ok(Get(qx, "Parameters")));
        DispatchObject pMin = Item<DispatchObject>(parms, "pMin");
        Ok(Put(pMin, "Value", 0));
        Assert.Equal((short)0, Int16Of(Get(qxFieldsBefore, "Count")));

        SelectRecordsetObject rx = Recover<SelectRecordsetObject>(Ok(Method(qx, "OpenRecordset", 4)));
        DispatchObject rxFields = Recover<DispatchObject>(Ok(Get(rx, "Fields")));
        Assert.Equal((short)4, Int16Of(Get(rxFields, "Count")));
        AssertDaoError(Method(rx, "Requery"), 3251, "DAO.Recordset", errorInfo: false);
        Ok(Method(rx, "Close"));
        Assert.Equal((short)0, Int16Of(Get(qxFieldsBefore, "Count")));

        // evidence/r-fix-expr-sql/pivot-dynaset-requery (#25..#94): dynaset Requery also fails 3251 (temporary QueryDef avoids unrecorded MSysQueries PARAMETERS+TRANSFORM bytes).
        DatabaseObject exprDb = OpenFixture(FixExprSqlExprAccdb, readOnly: false);
        Ok(Method(exprDb, "Execute", "CREATE TABLE S (ID LONG CONSTRAINT PK_S PRIMARY KEY, Grp TEXT(10), Piv TEXT(10), Amt LONG, PN LONG)", 128));
        Ok(Method(exprDb, "Execute", "INSERT INTO S VALUES (1, 'g1', 'a', 1, 1)", 128));
        Ok(Method(exprDb, "Execute", "INSERT INTO S VALUES (2, 'g1', 'b', 2, 2)", 128));
        Ok(Method(exprDb, "Execute", "INSERT INTO S VALUES (3, 'g2', 'a', 3, 1)", 128));
        QueryDefObject dynQx = Recover<QueryDefObject>(Ok(Method(exprDb, "CreateQueryDef", "", "PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Amt >= pMin GROUP BY Grp PIVOT Piv;")));
        DispatchObject dynParms = Recover<DispatchObject>(Ok(Get(dynQx, "Parameters")));
        Ok(Put(Item<DispatchObject>(dynParms, 0), "Value", 0));
        SelectRecordsetObject dynRx = Recover<SelectRecordsetObject>(Ok(Method(dynQx, "OpenRecordset", 2)));
        AssertDaoError(Method(dynRx, "Requery"), 3251, "DAO.Recordset", errorInfo: false);
        Ok(Method(dynRx, "Close"));
    }

    [Fact]
    public void Crosstab_QueryDef_parameter_positions_and_undeclared_3070_match_oracle()
    {
        // evidence/r-sql-13b/pivot-parameter-positions (#142, #144, #155):
        // Undeclared [which g] in crosstab fails Parameters.Count, Parameters.Item, and OpenRecordset with 3070.
        DatabaseObject db = OpenFixture(EmptyAccdb, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE PV (g TEXT(10), p TEXT(10), amt LONG)"));
        Ok(Method(db, "Execute", "INSERT INTO PV VALUES ('g1', 'pa', 7)"));

        QueryDefObject pp4 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "",
            "TRANSFORM Sum(amt) AS s SELECT g FROM PV WHERE g = [which g] GROUP BY g PIVOT p;")));
        DispatchObject pp4Params = Recover<DispatchObject>(Ok(Get(pp4, "Parameters")));
        AssertDaoError(Get(pp4Params, "Count"), 3070, "DAO.Parameters", errorInfo: false);
        AssertDaoError(Get(pp4Params, "Item", "which g"), 3070, "DAO.Parameters", errorInfo: false);
        AssertDaoError(Method(pp4, "OpenRecordset", 4), 3070, "DAO.Database", errorInfo: false);
    }
}
