using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Values;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 144 Track 1 managed DAO COM replay tests covering:
/// <list type="bullet">
/// <item>All 8 <c>evidence/r-q45-querydef-stream-rollback</c> saved-QueryDef mutation probes
/// (<c>qd-put-connect-returns-accdb</c>, <c>qd-put-connect-returns-mdb</c>, <c>qd-put-name-mdb</c>,
/// <c>qd-sql-inline-to-lval-accdb</c>, <c>qd-sql-lval-roundtrip-mdb</c>, <c>qd-sql-lval-to-inline-accdb</c>,
/// <c>qd-sql-lval-to-lval-accdb</c>, <c>qd-sql-put-passthrough-accdb</c>) across every COM call,
/// <c>Type</c>/<c>Connect</c>/<c>ReturnsRecords</c>/<c>Name</c>/<c>SQL</c> readback, and on-disk invariants.</item>
/// <item>Wave 141 Track 2 Gate 4 Finding 5: ACCDB-only MDB <c>CreateQueryDef</c> and <c>QueryDef.SQL</c> put
/// refusal guards for the <c>evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb</c>
/// shapes (<c>UPDATE DISTINCTROW</c>, joined <c>UPDATE DISTINCTROW</c>, 2-predicate <c>INNER JOIN</c>,
/// <c>SELECT T.*, *</c>) plus <c>r-q45</c> unrecorded neighbour boundaries.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave144DaoQueryDefPutsR45Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w144-r45-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1441, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine()
    {
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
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
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(text);
                break;
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [.. args.Select(Arg)]);

    private CallResult Method(DispatchObject target, string member, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
        int count = Math.Max(args.Length, decl.Parameters.Count);
        nint[] padded = new nint[count];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(decl, padded);
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = Marshal.PtrToStringBSTR(ptr);
        r.ReleaseUntaken();
        return s;
    }

    private static int IntOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        int v = cell.Type switch
        {
            VarType.I2 => (short)cell.Int64,
            VarType.I4 => (int)cell.Int64,
            _ => throw new Xunit.Sdk.XunitException($"Unexpected int VT {cell.Type}"),
        };
        r.ReleaseUntaken();
        return v;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, cell.Type);
        bool b = (short)cell.Int64 != 0;
        r.ReleaseUntaken();
        return b;
    }

    private static void AssertNotModelled(CallResult r, string expectedToken)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(unchecked((int)0x80004001), r.Failure!.Scode);
        Assert.Contains(expectedToken, r.Failure.Description ?? "", StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static Dictionary<string, byte[]> ReadR45Snapshots(string question)
    {
        string folder = Path.Combine(RepoRoot(), "evidence", "r-q45-querydef-stream-rollback", question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle) && handle.ValueKind == JsonValueKind.String
                && ev.TryGetProperty("bytes", out JsonElement bytes) && bytes.ValueKind == JsonValueKind.String)
            {
                result[handle.GetString()!] = Convert.FromHexString(bytes.GetString()!);
            }
        }
        return result;
    }

    private string StagePg0(string question, string ext)
    {
        byte[] pg0 = ReadR45Snapshots(question)["pg0"];
        string path = Path.Combine(_dir, $"{question}.{ext}");
        File.WriteAllBytes(path, pg0);
        return path;
    }

    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[fs.Length];
        fs.ReadExactly(buf);
        return buf;
    }

    private static void AssertStructurallyValidAndCounterMatches(string label, byte[] aceSnap, byte[] ours)
    {
        Assert.Equal(aceSnap.Length, ours.Length);
        Assert.Equal(aceSnap[3586], ours[3586]);
        Assert.Equal(aceSnap[3587], ours[3587]);
        Assert.Empty(Inspector.Inspect(ours, FormatDescriptor.Jet4Family).Problems);
    }

    [Theory]
    [InlineData("qd-put-connect-returns-accdb", "accdb")]
    [InlineData("qd-put-connect-returns-mdb", "mdb")]
    public void R_q45_put_connect_returns_replays_all_sessions_and_matches_ace(string question, string ext)
    {
        Dictionary<string, byte[]> snaps = ReadR45Snapshots(question);
        string path = StagePg0(question, ext);
        DBEngineObject eng = CreateEngine();

        // Session 1: CreateQueryDef("Q1", "SELECT * FROM T")
        DatabaseObject db1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        _ = As<QueryDefObject>(Method(db1, "CreateQueryDef", "Q1", "SELECT * FROM T"));
        Assert.Null(Method(db1, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg1", snaps["pg1"], ReadShared(path));

        // Session 2: Put Connect = "ODBC;DSN=CalcDbProbeNoSuchDsn;" -> Type stays 0 until Close
        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs2 = As<DefinitionCollection>(Get(db2, "QueryDefs"));
        QueryDefObject qd2 = As<QueryDefObject>(Get(qdfs2, "Item", "Q1"));
        Assert.Null(Put(qd2, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Equal(0, IntOf(Get(qd2, "Type")));
        Assert.Equal("ODBC;DSN=CalcDbProbeNoSuchDsn;", TextOf(Get(qd2, "Connect")));
        Assert.True(BoolOf(Get(qd2, "ReturnsRecords")));
        Assert.Equal("SELECT *\r\nFROM T;\r\n", TextOf(Get(qd2, "SQL")));
        AssertStructurallyValidAndCounterMatches($"{question} pg2o", snaps["pg2o"], ReadShared(path));
        Assert.Null(Method(db2, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg2c", snaps["pg2c"], ReadShared(path));

        // Session 3: ReturnsRecords = False -> 0 bytes written, Type = 112, ReturnsRecords stays True
        DatabaseObject db3 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs3 = As<DefinitionCollection>(Get(db3, "QueryDefs"));
        QueryDefObject qd3 = As<QueryDefObject>(Get(qdfs3, "Item", "Q1"));
        byte[] beforeS3 = ReadShared(path);
        Assert.Null(Put(qd3, "ReturnsRecords", false).Failure);
        Assert.Equal(112, IntOf(Get(qd3, "Type")));
        Assert.Equal("ODBC;DSN=CalcDbProbeNoSuchDsn;", TextOf(Get(qd3, "Connect")));
        Assert.True(BoolOf(Get(qd3, "ReturnsRecords")));
        Assert.Equal(beforeS3, ReadShared(path));
        Assert.Null(Method(db3, "Close").Failure);
        Assert.Equal(beforeS3, ReadShared(path));

        // Session 4: ReturnsRecords = True, Connect = "ODBC;DSN=CalcDbProbeOtherDsn;"
        DatabaseObject db4 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs4 = As<DefinitionCollection>(Get(db4, "QueryDefs"));
        QueryDefObject qd4 = As<QueryDefObject>(Get(qdfs4, "Item", "Q1"));
        Assert.Null(Put(qd4, "ReturnsRecords", true).Failure);
        Assert.Null(Put(qd4, "Connect", "ODBC;DSN=CalcDbProbeOtherDsn;").Failure);
        Assert.Equal(112, IntOf(Get(qd4, "Type")));
        Assert.Equal("ODBC;DSN=CalcDbProbeOtherDsn;", TextOf(Get(qd4, "Connect")));
        Assert.True(BoolOf(Get(qd4, "ReturnsRecords")));
        AssertStructurallyValidAndCounterMatches($"{question} pg4o", snaps["pg4o"], ReadShared(path));
        Assert.Null(Method(db4, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg4c", snaps["pg4c"], ReadShared(path));

        // Session 5: Connect = "" -> Type stays 112 until Close, Connect reads "", SQL reads SELECT
        DatabaseObject db5 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs5 = As<DefinitionCollection>(Get(db5, "QueryDefs"));
        QueryDefObject qd5 = As<QueryDefObject>(Get(qdfs5, "Item", "Q1"));
        Assert.Null(Put(qd5, "Connect", "").Failure);
        Assert.Equal(112, IntOf(Get(qd5, "Type")));
        Assert.Equal("", TextOf(Get(qd5, "Connect")));
        Assert.True(BoolOf(Get(qd5, "ReturnsRecords")));
        Assert.Equal("SELECT *\r\nFROM T;\r\n", TextOf(Get(qd5, "SQL")));
        AssertStructurallyValidAndCounterMatches($"{question} pg5o", snaps["pg5o"], ReadShared(path));
        Assert.Null(Method(db5, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg5c", snaps["pg5c"], ReadShared(path));

        // Session 6 (ReadOnly): Type = 0, Connect = "", ReturnsRecords = True, SQL = SELECT
        DatabaseObject dbro = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qdfsr = As<DefinitionCollection>(Get(dbro, "QueryDefs"));
        QueryDefObject qdr = As<QueryDefObject>(Get(qdfsr, "Item", "Q1"));
        Assert.Equal(0, IntOf(Get(qdr, "Type")));
        Assert.Equal("", TextOf(Get(qdr, "Connect")));
        Assert.True(BoolOf(Get(qdr, "ReturnsRecords")));
        Assert.Equal("SELECT *\r\nFROM T;\r\n", TextOf(Get(qdr, "SQL")));
        Assert.Null(Method(dbro, "Close").Failure);
    }

    [Fact]
    public void R_q45_put_name_mdb_replays_all_sessions_and_preserves_dateupdate()
    {
        Dictionary<string, byte[]> snaps = ReadR45Snapshots("qd-put-name-mdb");
        string path = StagePg0("qd-put-name-mdb", "mdb");
        DBEngineObject eng = CreateEngine();

        DatabaseObject db1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        _ = As<QueryDefObject>(Method(db1, "CreateQueryDef", "Q1", "SELECT * FROM T"));
        Assert.Null(Method(db1, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-put-name-mdb pg1", snaps["pg1"], ReadShared(path));

        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs2 = As<DefinitionCollection>(Get(db2, "QueryDefs"));
        QueryDefObject qd2 = As<QueryDefObject>(Get(qdfs2, "Item", "Q1"));
        Assert.Null(Put(qd2, "Name", "Q1Renamed").Failure);
        Assert.Equal("Q1Renamed", TextOf(Get(qd2, "Name")));
        byte[] afterRename = ReadShared(path);
        AssertStructurallyValidAndCounterMatches("qd-put-name-mdb pg2", snaps["pg2"], afterRename);
        Assert.Null(Method(db2, "Close").Failure);
        Assert.Equal(afterRename, ReadShared(path));

        DatabaseObject dbro = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qdfsr = As<DefinitionCollection>(Get(dbro, "QueryDefs"));
        Assert.Equal(1, IntOf(Get(qdfsr, "Count")));
        QueryDefObject qdr = As<QueryDefObject>(Get(qdfsr, "Item", "Q1Renamed"));
        Assert.Equal("Q1Renamed", TextOf(Get(qdr, "Name")));
        Assert.Equal(0, IntOf(Get(qdr, "Type")));
        Assert.Equal("SELECT *\r\nFROM T;\r\n", TextOf(Get(qdr, "SQL")));
        CallResult oldLookup = Get(qdfsr, "Item", "Q1");
        Assert.NotNull(oldLookup.Failure);
        Assert.Equal(3265, oldLookup.Failure!.Scode & 0xFFFF);
        Assert.Equal("DAO.QueryDefs", oldLookup.Failure.Source);
        Assert.Null(Method(dbro, "Close").Failure);
    }

    [Theory]
    [InlineData("qd-sql-inline-to-lval-accdb", "short", 164, 'a')]
    [InlineData("qd-sql-lval-to-inline-accdb", null, 0, '\0')]
    [InlineData("qd-sql-lval-to-lval-accdb", null, 164, 'b')]
    public void R_q45_sql_put_lval_accdb_replays_all_sessions(string question, string? initialShort, int newRepeatLen, char newRepeatChar)
    {
        Dictionary<string, byte[]> snaps = ReadR45Snapshots(question);
        string path = StagePg0(question, "accdb");
        DBEngineObject eng = CreateEngine();

        string s1Lit = initialShort ?? new string('a', 164);
        string s2Lit = newRepeatLen > 0 ? new string(newRepeatChar, newRepeatLen) : "short";
        string s1Sql = $"SELECT ID FROM T WHERE W = '{s1Lit}'";
        string s2Sql = $"SELECT ID FROM T WHERE W = '{s2Lit}'";

        DatabaseObject db1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        _ = As<QueryDefObject>(Method(db1, "CreateQueryDef", "Q1", s1Sql));
        Assert.Null(Method(db1, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg1", snaps["pg1"], ReadShared(path));

        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs2 = As<DefinitionCollection>(Get(db2, "QueryDefs"));
        QueryDefObject qd2 = As<QueryDefObject>(Get(qdfs2, "Item", "Q1"));
        Assert.Null(Put(qd2, "SQL", s2Sql).Failure);
        Assert.Equal(0, IntOf(Get(qd2, "Type")));
        AssertStructurallyValidAndCounterMatches($"{question} pg2o", snaps["pg2o"], ReadShared(path));
        Assert.Null(Method(db2, "Close").Failure);
        AssertStructurallyValidAndCounterMatches($"{question} pg2c", snaps["pg2c"], ReadShared(path));

        DatabaseObject dbro = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qdfsr = As<DefinitionCollection>(Get(dbro, "QueryDefs"));
        QueryDefObject qdr = As<QueryDefObject>(Get(qdfsr, "Item", "Q1"));
        Assert.Equal(0, IntOf(Get(qdr, "Type")));
        Assert.Equal($"SELECT ID\r\nFROM T\r\nWHERE W = '{s2Lit}';\r\n", TextOf(Get(qdr, "SQL")));
        Assert.Null(Method(dbro, "Close").Failure);
    }

    [Fact]
    public void R_q45_sql_put_lval_roundtrip_mdb_replays_all_sessions()
    {
        Dictionary<string, byte[]> snaps = ReadR45Snapshots("qd-sql-lval-roundtrip-mdb");
        string path = StagePg0("qd-sql-lval-roundtrip-mdb", "mdb");
        DBEngineObject eng = CreateEngine();
        string longLit = new('a', 164);

        DatabaseObject db1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        _ = As<QueryDefObject>(Method(db1, "CreateQueryDef", "Q1", "SELECT ID FROM T WHERE W = 'short'"));
        Assert.Null(Method(db1, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-lval-roundtrip-mdb pg1", snaps["pg1"], ReadShared(path));

        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs2 = As<DefinitionCollection>(Get(db2, "QueryDefs"));
        QueryDefObject qd2 = As<QueryDefObject>(Get(qdfs2, "Item", "Q1"));
        Assert.Null(Put(qd2, "SQL", $"SELECT ID FROM T WHERE W = '{longLit}'").Failure);
        Assert.Equal(0, IntOf(Get(qd2, "Type")));
        AssertStructurallyValidAndCounterMatches("qd-sql-lval-roundtrip-mdb pg2o", snaps["pg2o"], ReadShared(path));
        Assert.Null(Method(db2, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-lval-roundtrip-mdb pg2c", snaps["pg2c"], ReadShared(path));

        DatabaseObject db3 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs3 = As<DefinitionCollection>(Get(db3, "QueryDefs"));
        QueryDefObject qd3 = As<QueryDefObject>(Get(qdfs3, "Item", "Q1"));
        Assert.Null(Put(qd3, "SQL", "SELECT ID FROM T WHERE W = 'short'").Failure);
        Assert.Equal(0, IntOf(Get(qd3, "Type")));
        AssertStructurallyValidAndCounterMatches("qd-sql-lval-roundtrip-mdb pg3o", snaps["pg3o"], ReadShared(path));
        Assert.Null(Method(db3, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-lval-roundtrip-mdb pg3c", snaps["pg3c"], ReadShared(path));

        DatabaseObject dbro = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qdfsr = As<DefinitionCollection>(Get(dbro, "QueryDefs"));
        QueryDefObject qdr = As<QueryDefObject>(Get(qdfsr, "Item", "Q1"));
        Assert.Equal(0, IntOf(Get(qdr, "Type")));
        Assert.Equal("SELECT ID\r\nFROM T\r\nWHERE W = 'short';\r\n", TextOf(Get(qdr, "SQL")));
        Assert.Null(Method(dbro, "Close").Failure);
    }

    [Fact]
    public void R_q45_sql_put_passthrough_accdb_replays_all_sessions()
    {
        Dictionary<string, byte[]> snaps = ReadR45Snapshots("qd-sql-put-passthrough-accdb");
        string path = StagePg0("qd-sql-put-passthrough-accdb", "accdb");
        DBEngineObject eng = CreateEngine();

        // Session 1: CreateQueryDef() draft -> Name, Connect, SQL, Append
        DatabaseObject db1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        QueryDefObject qd1 = As<QueryDefObject>(Method(db1, "CreateQueryDef"));
        Assert.Null(Put(qd1, "Name", "QPass").Failure);
        Assert.Null(Put(qd1, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Null(Put(qd1, "SQL", "SELECT 1").Failure);
        DefinitionCollection qdfs1 = As<DefinitionCollection>(Get(db1, "QueryDefs"));
        Assert.Null(Method(qdfs1, "Append", qd1).Failure);
        Assert.Null(Method(db1, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-put-passthrough-accdb pg1", snaps["pg1"], ReadShared(path));

        // Session 2: SQL = "SELECT 2"
        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs2 = As<DefinitionCollection>(Get(db2, "QueryDefs"));
        QueryDefObject qd2 = As<QueryDefObject>(Get(qdfs2, "Item", "QPass"));
        Assert.Null(Put(qd2, "SQL", "SELECT 2").Failure);
        Assert.Equal(112, IntOf(Get(qd2, "Type")));
        Assert.True(BoolOf(Get(qd2, "ReturnsRecords")));
        AssertStructurallyValidAndCounterMatches("qd-sql-put-passthrough-accdb pg2", snaps["pg2"], ReadShared(path));
        Assert.Null(Method(db2, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-put-passthrough-accdb pg3", snaps["pg3"], ReadShared(path));

        // Session 3: ReturnsRecords = False alone -> 0 bytes written
        DatabaseObject db3 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs3 = As<DefinitionCollection>(Get(db3, "QueryDefs"));
        QueryDefObject qd3 = As<QueryDefObject>(Get(qdfs3, "Item", "QPass"));
        byte[] beforeS3 = ReadShared(path);
        Assert.Null(Put(qd3, "ReturnsRecords", false).Failure);
        Assert.Equal(112, IntOf(Get(qd3, "Type")));
        Assert.True(BoolOf(Get(qd3, "ReturnsRecords")));
        Assert.Equal(beforeS3, ReadShared(path));
        Assert.Null(Method(db3, "Close").Failure);
        Assert.Equal(beforeS3, ReadShared(path));

        // Session 4: ReturnsRecords = False then SQL = "SELECT 3"
        DatabaseObject db4 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        DefinitionCollection qdfs4 = As<DefinitionCollection>(Get(db4, "QueryDefs"));
        QueryDefObject qd4 = As<QueryDefObject>(Get(qdfs4, "Item", "QPass"));
        Assert.Null(Put(qd4, "ReturnsRecords", false).Failure);
        Assert.Null(Put(qd4, "SQL", "SELECT 3").Failure);
        Assert.Equal(112, IntOf(Get(qd4, "Type")));
        Assert.True(BoolOf(Get(qd4, "ReturnsRecords")));
        AssertStructurallyValidAndCounterMatches("qd-sql-put-passthrough-accdb pg6", snaps["pg6"], ReadShared(path));
        Assert.Null(Method(db4, "Close").Failure);
        AssertStructurallyValidAndCounterMatches("qd-sql-put-passthrough-accdb pg7", snaps["pg7"], ReadShared(path));

        // Session 5 (ReadOnly): Type = 112, Connect, ReturnsRecords = True, SQL = "SELECT 3"
        DatabaseObject dbro = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qdfsr = As<DefinitionCollection>(Get(dbro, "QueryDefs"));
        QueryDefObject qdr = As<QueryDefObject>(Get(qdfsr, "Item", "QPass"));
        Assert.Equal(112, IntOf(Get(qdr, "Type")));
        Assert.Equal("ODBC;DSN=CalcDbProbeNoSuchDsn;", TextOf(Get(qdr, "Connect")));
        Assert.True(BoolOf(Get(qdr, "ReturnsRecords")));
        Assert.Equal("SELECT 3", TextOf(Get(qdr, "SQL")));
        Assert.Null(Method(dbro, "Close").Failure);
    }

    [Fact]
    public void Finding5_r84_accdb_only_shapes_refuse_on_mdb_createquerydef_and_accdb_sql_put_with_zero_bytes()
    {
        DBEngineObject eng = CreateEngine();

        // 1. Jet 4 MDB CreateQueryDef refuses all four r-q84 ACCDB-only shapes cleanly by name.
        string mdbPath = Path.Combine(_dir, "r84-guard.mdb");
        DatabaseObject mdbCreate = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        Assert.Null(Method(mdbCreate, "Execute", "CREATE TABLE T (ID LONG, V LONG)").Failure);
        Assert.Null(Method(mdbCreate, "Execute", "CREATE TABLE U (ID LONG, V LONG)").Failure);
        Assert.Null(Method(mdbCreate, "Close").Failure);

        DatabaseObject mdb = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        byte[] mdbBefore = ReadShared(mdbPath);

        AssertNotModelled(
            Method(mdb, "CreateQueryDef", "QUpdDR", "UPDATE DISTINCTROW T SET T.V = 2 WHERE T.ID = 1"),
            "NotModelled.QueryDefUpdateDistinctRowMdb");
        AssertNotModelled(
            Method(mdb, "CreateQueryDef", "QUpdJoinDR", "UPDATE DISTINCTROW T INNER JOIN U ON T.ID = U.ID SET U.V = 2"),
            "NotModelled.QueryDefJoinedUpdateDistinctRowMdb");
        AssertNotModelled(
            Method(mdb, "CreateQueryDef", "QDiamond", "SELECT T.ID FROM T INNER JOIN U ON (T.ID = U.ID) AND (T.V = U.V)"),
            "NotModelled.QueryDefMultiPredicateJoinMdb");
        AssertNotModelled(
            Method(mdb, "CreateQueryDef", "QStarStar", "SELECT T.*, * FROM T ORDER BY T.ID"),
            "NotModelled.QueryDefMixedStarMdb");

        Assert.Equal(mdbBefore, ReadShared(mdbPath));
        Assert.Null(Method(mdb, "Close").Failure);

        // 2. ACCDB QueryDef.SQL put refuses all four r-q84 ACCDB-only CreateQueryDef shapes cleanly by name.
        string accdbPath = Path.Combine(_dir, "r84-guard.accdb");
        DatabaseObject accCreate = As<DatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(accCreate, "Execute", "CREATE TABLE T (ID LONG, V LONG)").Failure);
        Assert.Null(Method(accCreate, "Execute", "CREATE TABLE U (ID LONG, V LONG)").Failure);
        _ = As<QueryDefObject>(Method(accCreate, "CreateQueryDef", "Q1", "SELECT ID FROM T"));
        Assert.Null(Method(accCreate, "Close").Failure);

        DatabaseObject acc = As<DatabaseObject>(Method(eng, "OpenDatabase", accdbPath, false, false));
        DefinitionCollection qdfs = As<DefinitionCollection>(Get(acc, "QueryDefs"));
        QueryDefObject q1 = As<QueryDefObject>(Get(qdfs, "Item", "Q1"));
        byte[] accBefore = ReadShared(accdbPath);

        AssertNotModelled(
            Put(q1, "SQL", "UPDATE DISTINCTROW T SET T.V = 2 WHERE T.ID = 1"),
            "NotModelled.QueryDefUpdateDistinctRow");
        AssertNotModelled(
            Put(q1, "SQL", "UPDATE DISTINCTROW T INNER JOIN U ON T.ID = U.ID SET U.V = 2"),
            "NotModelled.QueryDefJoinedUpdateDistinctRow");
        AssertNotModelled(
            Put(q1, "SQL", "SELECT T.ID FROM T INNER JOIN U ON (T.ID = U.ID) AND (T.V = U.V)"),
            "NotModelled.QueryDefMultiPredicateJoin");
        AssertNotModelled(
            Put(q1, "SQL", "SELECT T.*, * FROM T ORDER BY T.ID"),
            "NotModelled.QueryDefMixedStar");

        Assert.Equal(accBefore, ReadShared(accdbPath));
        Assert.Null(Method(acc, "Close").Failure);
    }

    [Fact]
    public void R_q45_negative_boundaries_refuse_unrecorded_neighbours_with_zero_bytes()
    {
        DBEngineObject eng = CreateEngine();

        // Setup ACCDB with SELECT, UPDATE, and PassThrough queries (reopened shared).
        string accPath = StagePg0("qd-put-connect-returns-accdb", "accdb");
        DatabaseObject accSeed = As<DatabaseObject>(Method(eng, "OpenDatabase", accPath, false, false));
        _ = As<QueryDefObject>(Method(accSeed, "CreateQueryDef", "QSel", "SELECT * FROM T"));
        _ = As<QueryDefObject>(Method(accSeed, "CreateQueryDef", "QUpd", "UPDATE T SET V = 1 WHERE ID = 1"));
        QueryDefObject ptDraft = As<QueryDefObject>(Method(accSeed, "CreateQueryDef"));
        Assert.Null(Put(ptDraft, "Name", "QPass").Failure);
        Assert.Null(Put(ptDraft, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Null(Put(ptDraft, "SQL", "SELECT 1").Failure);
        DefinitionCollection seedQdfs = As<DefinitionCollection>(Get(accSeed, "QueryDefs"));
        Assert.Null(Method(seedQdfs, "Append", ptDraft).Failure);
        QueryDefObject ptUpdDraft = As<QueryDefObject>(Method(accSeed, "CreateQueryDef"));
        Assert.Null(Put(ptUpdDraft, "Name", "QPassUpd").Failure);
        Assert.Null(Put(ptUpdDraft, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Null(Put(ptUpdDraft, "SQL", "UPDATE T SET V = 1").Failure);
        Assert.Null(Method(seedQdfs, "Append", ptUpdDraft).Failure);
        QueryDefObject ptBadJetDraft = As<QueryDefObject>(Method(accSeed, "CreateQueryDef"));
        Assert.Null(Put(ptBadJetDraft, "Name", "QPassBadJet").Failure);
        Assert.Null(Put(ptBadJetDraft, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Null(Put(ptBadJetDraft, "SQL", "SELECT ID FROM T WHERE (ID > 1;").Failure);
        Assert.Null(Method(seedQdfs, "Append", ptBadJetDraft).Failure);
        Assert.Null(Method(accSeed, "Close").Failure);

        // Read-only Connect put refuses by name.
        DatabaseObject accRo = As<DatabaseObject>(Method(eng, "OpenDatabase", accPath, false, true));
        DefinitionCollection roQdfs = As<DefinitionCollection>(Get(accRo, "QueryDefs"));
        QueryDefObject roSel = As<QueryDefObject>(Get(roQdfs, "Item", "QSel"));
        AssertNotModelled(Put(roSel, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;"), "NotModelled.QueryDefConnectPutReadOnly");
        Assert.Null(Method(accRo, "Close").Failure);

        // Shared ACCDB negative boundaries.
        DatabaseObject acc = As<DatabaseObject>(Method(eng, "OpenDatabase", accPath, false, false));
        DefinitionCollection qdfs = As<DefinitionCollection>(Get(acc, "QueryDefs"));
        QueryDefObject qSel = As<QueryDefObject>(Get(qdfs, "Item", "QSel"));
        QueryDefObject qUpd = As<QueryDefObject>(Get(qdfs, "Item", "QUpd"));
        QueryDefObject qPass = As<QueryDefObject>(Get(qdfs, "Item", "QPass"));
        QueryDefObject qPassUpd = As<QueryDefObject>(Get(qdfs, "Item", "QPassUpd"));
        QueryDefObject qPassBadJet = As<QueryDefObject>(Get(qdfs, "Item", "QPassBadJet"));
        byte[] accBefore = ReadShared(accPath);

        AssertNotModelled(Put(qSel, "Connect", ""), "NotModelled.QueryDefConnectClearOnNonPassThrough");
        AssertNotModelled(Put(qSel, "Connect", "MS Access;DATABASE=x.accdb"), "NotModelled.QueryDefConnectPutNonOdbc");
        AssertNotModelled(Put(qUpd, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;"), "NotModelled.QueryDefConnectPutFamily");
        AssertNotModelled(Put(qPassUpd, "Connect", ""), "NotModelled.QueryDefConnectPutPassThroughNonSelect");
        AssertNotModelled(Put(qPassUpd, "Connect", "ODBC;DSN=Other;"), "NotModelled.QueryDefConnectPutPassThroughNonSelect");
        AssertNotModelled(Put(qPassBadJet, "Connect", ""), "NotModelled.QueryDefConnectClearInvalidJetSql");
        AssertNotModelled(Put(qPass, "SQL", "EXEC dbo.DoWork"), "NotModelled.QueryDefSqlPutPassThroughNonSelect");

        // Chained (> 3816 bytes) LVAL Expression and non-SELECT LVAL SQL put refuse by name.
        string chainedSql = "SELECT ID FROM T WHERE W = '" + new string('x', 2000) + "'";
        AssertNotModelled(Put(qSel, "SQL", chainedSql), "chained (>1 page) LVAL Expression");

        string updLongSql = "UPDATE T SET W = '" + new string('x', 180) + "' WHERE ID = 1";
        AssertNotModelled(Put(qUpd, "SQL", updLongSql), "non-SELECT transition");

        // Connect put inside BeginTrans refuses by name.
        DispatchObject ws = As<DispatchObject>(Get(As<DispatchObject>(Get(eng, "Workspaces")), "Item", 0));
        Assert.Null(Method(ws, "BeginTrans").Failure);
        AssertNotModelled(Put(qSel, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;"), "NotModelled.QueryDefConnectPutInTxn");
        Assert.Null(Method(ws, "Rollback").Failure);

        Assert.Equal(accBefore, ReadShared(accPath));

        // Same-session Connect put -> Connect clear (pending QueryDef deferred catalog commit) refuses with 0 extra bytes.
        Assert.Null(Put(qSel, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        byte[] afterFirstConnPut = ReadShared(accPath);
        AssertNotModelled(Put(qSel, "Connect", ""), "deferred catalog commit is pending");
        Assert.Equal(afterFirstConnPut, ReadShared(accPath));
        Assert.Null(Method(acc, "Close").Failure);

        // Same-session CreateQueryDef -> Connect put (pending QueryDef deferred catalog commit) refuses with 0 extra bytes.
        DatabaseObject accSame = As<DatabaseObject>(Method(eng, "OpenDatabase", accPath, false, false));
        QueryDefObject qFresh = As<QueryDefObject>(Method(accSame, "CreateQueryDef", "QFresh", "SELECT * FROM T"));
        byte[] afterFreshCreate = ReadShared(accPath);
        AssertNotModelled(Put(qFresh, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;"), "deferred catalog commit is pending");
        Assert.Equal(afterFreshCreate, ReadShared(accPath));
        Assert.Null(Method(accSame, "Close").Failure);

        // Exclusive ACCDB PassThrough SQL put and Connect put refuse by name without writing.
        byte[] accExclBefore = ReadShared(accPath);
        DatabaseObject accExcl = As<DatabaseObject>(Method(eng, "OpenDatabase", accPath, true, false));
        DefinitionCollection exclQdfs = As<DefinitionCollection>(Get(accExcl, "QueryDefs"));
        QueryDefObject exclSel = As<QueryDefObject>(Get(exclQdfs, "Item", "QFresh"));
        QueryDefObject exclPass = As<QueryDefObject>(Get(exclQdfs, "Item", "QPass"));
        AssertNotModelled(Put(exclSel, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;"), "NotModelled.QueryDefConnectPutExclusive");
        AssertNotModelled(Put(exclPass, "SQL", "SELECT 2"), "NotModelled.QueryDefSqlPutPassThroughExclusive");
        Assert.Null(Method(accExcl, "Close").Failure);
        Assert.Equal(accExclBefore, ReadShared(accPath));

        // LVAL -> inline after prior session global-map allocation (CREATE TABLE) refuses without writing.
        string lvalAccPath = StagePg0("qd-sql-lval-to-inline-accdb", "accdb");
        DatabaseObject lvalSeed = As<DatabaseObject>(Method(eng, "OpenDatabase", lvalAccPath, false, false));
        _ = As<QueryDefObject>(Method(lvalSeed, "CreateQueryDef", "QLval", "SELECT ID FROM T WHERE W = '" + new string('a', 164) + "'"));
        Assert.Null(Method(lvalSeed, "Close").Failure);
        DatabaseObject lvalAfterAlloc = As<DatabaseObject>(Method(eng, "OpenDatabase", lvalAccPath, false, false));
        Assert.Null(Method(lvalAfterAlloc, "Execute", "CREATE TABLE TExtra (ID LONG)").Failure);
        QueryDefObject qLval = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(lvalAfterAlloc, "QueryDefs")), "Item", "QLval"));
        byte[] beforeLvalInlineAfterAlloc = ReadShared(lvalAccPath);
        AssertNotModelled(Put(qLval, "SQL", "SELECT ID FROM T WHERE W = 'short'"), "prior global-map allocation or extent reservation");
        Assert.Equal(beforeLvalInlineAfterAlloc, ReadShared(lvalAccPath));
        Assert.Null(Method(lvalAfterAlloc, "Close").Failure);

        // Jet 4 MDB negative boundaries: PassThrough SQL put, MDB LVAL -> LVAL, and exclusive MDB RenameQueryDef refuse by name.
        string mdbPath = StagePg0("qd-put-connect-returns-mdb", "mdb");
        DatabaseObject mdbSeed = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        _ = As<QueryDefObject>(Method(mdbSeed, "CreateQueryDef", "Q1", "SELECT * FROM T"));
        _ = As<QueryDefObject>(Method(mdbSeed, "CreateQueryDef", "QLvalMdb", "SELECT ID FROM T WHERE W = '" + new string('a', 164) + "'"));
        Assert.Null(Method(mdbSeed, "Close").Failure);

        // Promote Q1 to PassThrough on MDB, close, then verify PassThrough SQL put and LVAL -> LVAL on MDB refuse by name.
        DatabaseObject mdbPt = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        QueryDefObject mdbQ1 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(mdbPt, "QueryDefs")), "Item", "Q1"));
        Assert.Null(Put(mdbQ1, "Connect", "ODBC;DSN=CalcDbProbeNoSuchDsn;").Failure);
        Assert.Null(Method(mdbPt, "Close").Failure);

        DatabaseObject mdbShared = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        DefinitionCollection mdbSharedQdfs = As<DefinitionCollection>(Get(mdbShared, "QueryDefs"));
        QueryDefObject mdbPtQ = As<QueryDefObject>(Get(mdbSharedQdfs, "Item", "Q1"));
        QueryDefObject mdbLvalQ = As<QueryDefObject>(Get(mdbSharedQdfs, "Item", "QLvalMdb"));
        byte[] mdbBefore = ReadShared(mdbPath);
        AssertNotModelled(Put(mdbPtQ, "SQL", "SELECT 2"), "NotModelled.QueryDefSqlPutPassThroughMdb");
        AssertNotModelled(
            Put(mdbLvalQ, "SQL", "SELECT ID FROM T WHERE W = '" + new string('b', 164) + "'"),
            "Jet 4 MDB is not recorded");
        Assert.Equal(mdbBefore, ReadShared(mdbPath));
        Assert.Null(Method(mdbShared, "Close").Failure);

        // Exclusive Jet 4 MDB RenameQueryDef refuses by name without writing.
        byte[] mdbExclBefore = ReadShared(mdbPath);
        DatabaseObject mdbExcl = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, true, false));
        QueryDefObject mdbExclQ = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(mdbExcl, "QueryDefs")), "Item", "Q1"));
        AssertNotModelled(Put(mdbExclQ, "Name", "Q1ExclRenamed"), "exclusive Jet 4 MDB session is not recorded");
        Assert.Null(Method(mdbExcl, "Close").Failure);
        Assert.Equal(mdbExclBefore, ReadShared(mdbPath));
    }
}
