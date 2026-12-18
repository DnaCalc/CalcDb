using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using Xunit;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 152 Track 2 tests:
/// <list type="bullet">
/// <item><c>r-sql-1/b-routes</c> (<c>evidence/r-sql-1/b-routes/r-sql-1.b-routes.eab30462e4.a1.json</c>): full replay of
/// direct <c>Database.OpenRecordset</c>, temporary <c>QueryDef</c> (<c>Precision.Value</c>/<c>Scale.Value</c> fail DAO
/// 3078 naming <c>#Temporary QueryDef#</c> across all columns), permanent <c>QueryDef QRoute</c>, and refreshed
/// <c>QueryDefs("QRoute")</c>.</item>
/// <item><c>ComSqlDatabase.NamesEqual</c> lone UTF-16 surrogate regression alongside a linked table.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave152DaoBookmarksRoutesTests : IDisposable
{
    private const string Sql1Accdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "calcdb-w152-t2-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1522, Standalone: true, 0, 0, 0, 0, 0));

    public Wave152DaoBookmarksRoutesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i].Ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Sql1_b_routes_replay_matches_precision_scale_3078_on_temp_querydef_and_all_routes()
    {
        // evidence/r-sql-1/b-routes/r-sql-1.b-routes.eab30462e4.a1.json (calls 4..67)
        const string Sql = "SELECT L.name, Count(R.rid) AS n, Sum(R.qty) AS s FROM L LEFT JOIN R ON L.id = R.lid GROUP BY L.name ORDER BY L.name;";
        const string ExpectedStoredSql = "SELECT L.name, Count(R.rid) AS n, Sum(R.qty) AS s\r\nFROM L LEFT JOIN R ON L.id = R.lid\r\nGROUP BY L.name\r\nORDER BY L.name;\r\n";

        DatabaseObject db = OpenCopy(Sql1Accdb);

        // Route 1: Database.OpenRecordset(sql, 4) -> Precision=1033, Scale=0, DecimalPlaces=3270
        DispatchObject rd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", Sql, 4)));
        AssertRouteMetadataAndRows(rd, expectTempQueryDef3078: false);
        Ok(Method(rd, "Close"));
        AssertLastEngineError(3270, "Property not found.", "DAO.Properties");

        // Route 2: Temporary QueryDef CreateQueryDef("", sql) -> OpenRecordset(4)
        // Call 22[0..2].7 & .10: Precision.Value and Scale.Value fail DAO 3078 naming '#Temporary QueryDef#' from DAO.Field without IErrorInfo.
        DispatchObject rt = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", Sql)));
        DispatchObject rtrs = Recover<DispatchObject>(Ok(Method(rt, "OpenRecordset", 4)));
        AssertRouteMetadataAndRows(rtrs, expectTempQueryDef3078: true);
        Ok(Method(rtrs, "Close"));
        AssertLastEngineError(3270, "Property not found.", "DAO.Properties");

        // Route 3: Permanent QueryDef CreateQueryDef("QRoute", sql)
        DispatchObject rp = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QRoute", Sql)));
        Assert.Equal(ExpectedStoredSql, TextValue(Ok(Get(rp, "SQL"))));
        Assert.Equal(0, Int16Value(Ok(Get(rp, "Type"))));
        DispatchObject rpf = Recover<DispatchObject>(Ok(Get(rp, "Fields")));
        Assert.Equal(3, Int16Value(Ok(Get(rpf, "Count"))));
        AssertFieldSummary(rpf, 0, "name", 10, 20);
        AssertFieldSummary(rpf, 1, "n", 4, 4);
        AssertFieldSummary(rpf, 2, "s", 7, 8);

        DispatchObject rprs = Recover<DispatchObject>(Ok(Method(rp, "OpenRecordset", 4)));
        AssertRouteMetadataAndRows(rprs, expectTempQueryDef3078: false);
        Ok(Method(rprs, "Close"));
        AssertLastEngineError(3270, "Property not found.", "DAO.Properties");

        // Route 4: QueryDefs.Refresh() + QueryDefs("QRoute").OpenRecordset(4)
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Ok(Method(qdfs, "Refresh"));
        DispatchObject rn = Recover<DispatchObject>(Ok(Get(qdfs, "Item", "QRoute")));
        Assert.Equal(ExpectedStoredSql, TextValue(Ok(Get(rn, "SQL"))));
        DispatchObject rnrs = Recover<DispatchObject>(Ok(Method(rn, "OpenRecordset", 4)));
        AssertRouteMetadataAndRows(rnrs, expectTempQueryDef3078: false);
        Ok(Method(rnrs, "Close"));
        AssertLastEngineError(3270, "Property not found.", "DAO.Properties");

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Temp_querydef_non_grouped_non_aggregate_precision_scale_refuses_by_name()
    {
        // Negative boundary: temporary QueryDef Precision/Scale is recorded for ungrouped aggregates
        // (r-sql-1/agg-arg-kinds) and grouped queries (r-sql-1/b-routes); non-grouped non-aggregate base columns stay refused by name.
        DatabaseObject db = OpenCopy(Sql1Accdb, readOnly: true);

        DispatchObject rt = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT id, name FROM L ORDER BY id;")));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(rt, "OpenRecordset", 4)));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject f0 = Recover<DispatchObject>(Ok(Get(fields, "Item", 0)));

        CallResult directPrec = Get(f0, "Precision");
        Assert.True(directPrec.Failure is { Kind: FailureKind.NotModelled } && directPrec.Failure.Description.StartsWith("NotModelled.FieldProperties.TempQueryDefPrecisionScale:", StringComparison.Ordinal), directPrec.Failure?.Description);
        CallResult directScale = Get(f0, "Scale");
        Assert.True(directScale.Failure is { Kind: FailureKind.NotModelled } && directScale.Failure.Description.StartsWith("NotModelled.FieldProperties.TempQueryDefPrecisionScale:", StringComparison.Ordinal), directScale.Failure?.Description);

        DispatchObject props = Recover<DispatchObject>(Ok(Get(f0, "Properties")));
        DispatchObject prec = Recover<DispatchObject>(Ok(Get(props, "Item", "Precision")));
        DispatchObject scale = Recover<DispatchObject>(Ok(Get(props, "Item", "Scale")));
        CallResult propPrec = Get(prec, "Value");
        Assert.True(propPrec.Failure is { Kind: FailureKind.NotModelled } && propPrec.Failure.Description.StartsWith("NotModelled.FieldProperties.TempQueryDefPrecisionScale:", StringComparison.Ordinal), propPrec.Failure?.Description);
        CallResult propScale = Get(scale, "Value");
        Assert.True(propScale.Failure is { Kind: FailureKind.NotModelled } && propScale.Failure.Description.StartsWith("NotModelled.FieldProperties.TempQueryDefPrecisionScale:", StringComparison.Ordinal), propScale.Failure?.Description);

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void ComSqlDatabase_NamesEqual_handles_lone_surrogate_table_name_alongside_linked_table()
    {
        // Wave 151 Track 2 follow-up: ComSqlDatabase.NamesEqual uses SchemaWriter.SafeNormalizeFormC so lone UTF-16
        // surrogates in table names (e.g. CREATE TABLE [T\uD800] (A LONG)) never throw ArgumentException when a
        // database also contains linked tables.
        string backendPath = Path.Combine(_dir, "backend.accdb");
        string frontendPath = Path.Combine(_dir, "frontend.accdb");

        DatabaseObject be = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.CreateDatabase([Arg(backendPath), Arg(";LANGID=0x0409;CP=1252;COUNTRY=0"), Arg(128)])));
        Ok(Method(be, "Execute", "CREATE TABLE RemoteT (Id LONG)", 128));
        Ok(Method(be, "Execute", "INSERT INTO RemoteT (Id) VALUES (42)", 128));
        Ok(Method(be, "Close"));

        DatabaseObject fe = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.CreateDatabase([Arg(frontendPath), Arg(";LANGID=0x0409;CP=1252;COUNTRY=0"), Arg(128)])));
        DispatchObject tdf = Recover<DispatchObject>(Ok(Method(fe, "CreateTableDef", "LinkedRemote")));
        Ok(Put(tdf, "Connect", ";DATABASE=" + backendPath));
        Ok(Put(tdf, "SourceTableName", "RemoteT"));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(fe, "TableDefs")));
        Ok(Method(tdfs, "Append", tdf));

        // Create and query a local table whose name contains a lone high surrogate alongside the linked table.
        const string SurrogateName = "T\uD800";
        Ok(Method(fe, "Execute", $"CREATE TABLE [{SurrogateName}] (A LONG)", 128));
        Ok(Method(fe, "Execute", $"INSERT INTO [{SurrogateName}] (A) VALUES (7)", 128));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(fe, "OpenRecordset", $"SELECT A FROM [{SurrogateName}]", 4)));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject f0 = Recover<DispatchObject>(Ok(Get(fields, "Item", 0)));
        Assert.Equal(7, Int32Value(Ok(Get(f0, "Value"))));
        Ok(Method(rs, "Close"));

        // Linked table still resolves normally too.
        DispatchObject lrs = Recover<DispatchObject>(Ok(Method(fe, "OpenRecordset", "SELECT Id FROM LinkedRemote", 4)));
        DispatchObject lfields = Recover<DispatchObject>(Ok(Get(lrs, "Fields")));
        DispatchObject lf0 = Recover<DispatchObject>(Ok(Get(lfields, "Item", 0)));
        Assert.Equal(42, Int32Value(Ok(Get(lf0, "Value"))));
        Ok(Method(lrs, "Close"));
        Ok(Method(fe, "Close"));
    }

    private void AssertRouteMetadataAndRows(DispatchObject rs, bool expectTempQueryDef3078)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(3, Int16Value(Ok(Get(fields, "Count"))));

        (string Name, short Type, int Size, string SrcTable, string SrcField)[] expectedCols =
        [
            ("name", 10, 20, "L", "name"),
            ("n", 4, 4, "", ""),
            ("s", 7, 8, "", ""),
        ];

        for (int i = 0; i < expectedCols.Length; i++)
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(fields, "Item", i)));
            Assert.Equal(expectedCols[i].Name, TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expectedCols[i].Type, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(expectedCols[i].Size, Int32Value(Ok(Get(f, "Size"))));
            Assert.Equal(expectedCols[i].SrcTable, TextValue(Ok(Get(f, "SourceTable"))));
            Assert.Equal(expectedCols[i].SrcField, TextValue(Ok(Get(f, "SourceField"))));

            DispatchObject props = Recover<DispatchObject>(Ok(Get(f, "Properties")));
            DispatchObject prec = Recover<DispatchObject>(Ok(Get(props, "Item", "Precision")));
            CallResult precVal = Get(prec, "Value");
            DispatchObject scale = Recover<DispatchObject>(Ok(Get(props, "Item", "Scale")));
            CallResult scaleVal = Get(scale, "Value");
            if (expectTempQueryDef3078)
            {
                AssertTempQueryDef3078(precVal);
                AssertTempQueryDef3078(scaleVal);
            }
            else
            {
                Assert.Equal(1033, Int16Value(Ok(precVal)));
                Assert.Equal(0, Int16Value(Ok(scaleVal)));
            }

            CallResult decPlaces = Get(props, "Item", "DecimalPlaces");
            Assert.True(decPlaces.Failure is { Kind: FailureKind.Dao, Number: 3270, Source: "DAO.Properties", PublishesErrorInfo: false }, decPlaces.Failure?.Description);
        }

        (string Name, int N, double? S)[] expectedRows =
        [
            ("a", 2, 5.0),
            ("b", 1, 0.0),
            ("c", 0, null),
        ];

        for (int r = 0; r < expectedRows.Length; r++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject rowFields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(expectedRows[r].Name, TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(rowFields, "Item", 0))), "Value"))));
            Assert.Equal(expectedRows[r].N, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(rowFields, "Item", 1))), "Value"))));
            CallResult sVal = Ok(Get(Recover<DispatchObject>(Ok(Get(rowFields, "Item", 2))), "Value"));
            if (expectedRows[r].S is double d)
            {
                Assert.Equal(d, DoubleValue(sVal));
            }
            else
            {
                Assert.True(sVal.HasScalar && (VarType)sVal.Scalar.Vt == VarType.Null);
            }
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
    }

    private void AssertFieldSummary(DispatchObject fields, int index, string name, short type, int size)
    {
        DispatchObject f = Recover<DispatchObject>(Ok(Get(fields, "Item", index)));
        Assert.Equal(name, TextValue(Ok(Get(f, "Name"))));
        Assert.Equal(type, Int16Value(Ok(Get(f, "Type"))));
        Assert.Equal(size, Int32Value(Ok(Get(f, "Size"))));
    }

    private void AssertLastEngineError(int number, string description, string source)
    {
        Failure err = Assert.Single(_engine.Errors);
        Assert.Equal(number, err.Number);
        Assert.Equal(description, err.Description);
        Assert.Equal(source, err.Source);
    }

    private static void AssertTempQueryDef3078(CallResult result)
    {
        Assert.True(result.Failure is
        {
            Kind: FailureKind.Dao,
            Number: 3078,
            Source: "DAO.Field",
            PublishesErrorInfo: false,
            Description: "The Microsoft Access database engine cannot find the input table or query '#Temporary QueryDef#'. Make sure it exists and that its name is spelled correctly.",
        }, result.Failure?.Description);
    }

    private DatabaseObject OpenCopy(string sha256, bool readOnly = false)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..8] + ".accdb");
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        return Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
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
            case DispatchObject obj:
                nint disp;
                obj.QueryInterface(ComIids.IDispatch, &disp);
                _held.Add((obj, disp));
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = disp;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = [.. args.Select(Arg)];
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static short Int16Value(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.I2);
        return unchecked((short)result.Scalar.Int64);
    }

    private static int Int32Value(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.I4);
        return (int)result.Scalar.Int64;
    }

    private static double DoubleValue(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.R8);
        return BitConverter.Int64BitsToDouble(result.Scalar.Int64);
    }

    private static bool BoolValue(CallResult result)
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Bool);
        return result.Scalar.Int64 != 0;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }
}
