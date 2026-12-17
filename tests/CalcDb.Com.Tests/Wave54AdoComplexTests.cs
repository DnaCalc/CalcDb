using System.Runtime.InteropServices;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoRecordset = CalcDb.Com.Ado.RecordsetObject;
using DaoRecordset = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 54 (W-L3/ado-child-interface, II-14 §§19-22, T-PLAT-37..41) managed COM parity tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-cplx-rebuild/read-cx-ado</c> (<c>f6ba571307.a1</c> queries <c>a1..a5</c>): ADO complex base columns (<c>adLongVarWChar = 203</c>, <c>DefinedSize = 536870910</c>, <c>Precision = 255</c>, <c>NumericScale = 255</c>, <c>Attributes = 234</c>, <c>VT_BSTR</c> semicolon-joined text or <c>VT_NULL</c>), <c>.Value</c> (<c>202</c> + exact ACE join order), and attachment projections (<c>Att.FileName</c> <c>202</c>, <c>Att.FileType</c> <c>202</c>, <c>Att.FileData</c> <c>205</c> decoded 20B wrapper + content).</item>
/// <item><c>evidence/r-q2-ado-misc/create-cx</c> (<c>8ecb63d16d.a1</c>): <c>TableDef.CreateField("Tags", 109)</c> + <c>Fields.Append</c> on a fresh <c>CreateDatabase</c> exclusive session followed by DAO population and ADO readback.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave54AdoComplexTests : IDisposable
{
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba"; // r-cplx-rebuild-cx-mv-text.accdb
    private const string AttachFixture = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485"; // r-cplx-rebuild-cx-attach.accdb
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;

    private sealed class MissingArg;
    private static readonly MissingArg Missing = new();
    private readonly record struct Held(nint Pointer);

    private static int s_nextIdentity;
    private readonly List<string> _files = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly HostBinding _binding = new(unchecked((uint)(0xDA0_5400 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly EngineState _engine;

    public Wave54AdoComplexTests()
    {
        _engine = new EngineState(_binding);
    }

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
        foreach (string file in _files)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
            try
            {
                string laccdb = Path.ChangeExtension(file, ".laccdb");
                if (File.Exists(laccdb)) File.Delete(laccdb);
            }
            catch { }
        }
    }

    [Fact]
    public void R_cplx_rebuild_read_cx_ado_mv_text_matches_oracle()
    {
        // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1 calls 10-40, queries a1-a3):
        string dbPath = CopyFixture(MvTextFixture, "w54-ado-mv");
        ConnectionObject cn = OpenAdoAceConnection(dbPath, mode: 1);
        try
        {
            // a1 & a2: SELECT ID, Name, Tags FROM T WHERE Name = 'p1'
            AdoRecordset a1 = ExecuteAdo(cn, "SELECT ID, Name, Tags FROM T WHERE Name = 'p1'");
            try
            {
                DispatchObject flds = Object<DispatchObject>(a1, "Fields");
                Assert.Equal(3, IntScalar(Get(flds, "Count")));

                DispatchObject fId = Object<DispatchObject>(flds, "Item", 0);
                DispatchObject fName = Object<DispatchObject>(flds, "Item", 1);
                DispatchObject fTags = Object<DispatchObject>(flds, "Item", 2);

                Assert.Equal(3, IntScalar(Get(fId, "Type")));
                Assert.Equal(202, IntScalar(Get(fName, "Type")));

                // Complex base column surfaces as adLongVarWChar (203), DefinedSize=536870910, Prec=255, Scale=255, Attr=234, VT_BSTR "alpha;beta".
                Assert.Equal("Tags", Text(Get(fTags, "Name")));
                Assert.Equal(203, IntScalar(Get(fTags, "Type")));
                Assert.Equal(536870910, IntScalar(Get(fTags, "DefinedSize")));
                Assert.Equal(255, IntScalar(Get(fTags, "Precision")));
                Assert.Equal(255, IntScalar(Get(fTags, "NumericScale")));
                Assert.Equal(234, IntScalar(Get(fTags, "Attributes")));
                Assert.Equal(1, IntScalar(Get(fId, "Value")));
                Assert.Equal("p1", Text(Get(fName, "Value")));
                Assert.Equal("alpha;beta", Text(Get(fTags, "Value")));
            }
            finally
            {
                Ok(Method(a1, "Close"));
            }

            // Empty complex group returns VT_NULL rather than empty string.
            AdoRecordset emptyRs = ExecuteAdo(cn, "SELECT ID, Name, Tags FROM T WHERE Name = 'p3'");
            try
            {
                DispatchObject flds = Object<DispatchObject>(emptyRs, "Fields");
                DispatchObject fTags = Object<DispatchObject>(flds, "Item", "Tags");
                Assert.Equal(203, IntScalar(Get(fTags, "Type")));
                Assert.Equal((VarType.Null, 0L), Scalar(Get(fTags, "Value")));
            }
            finally
            {
                Ok(Method(emptyRs, "Close"));
            }

            // a3: SELECT ID, Tags.Value FROM T WHERE Name IN ('p1','p2','p3','p4','p6') ORDER BY ID
            AdoRecordset a3 = ExecuteAdo(cn, "SELECT ID, Tags.Value FROM T WHERE Name IN ('p1','p2','p3','p4','p6') ORDER BY ID");
            try
            {
                DispatchObject flds = Object<DispatchObject>(a3, "Fields");
                Assert.Equal(2, IntScalar(Get(flds, "Count")));
                DispatchObject fVal = Object<DispatchObject>(flds, "Item", 1);
                Assert.Equal("Tags.Value", Text(Get(fVal, "Name")));
                Assert.Equal(202, IntScalar(Get(fVal, "Type")));

                var rows = new List<(int Id, string? Tag)>();
                while (!BoolScalar(Get(a3, "EOF")))
                {
                    int id = IntScalar(Get(Object<DispatchObject>(flds, "Item", 0), "Value"));
                    CallResult valRes = Ok(Get(fVal, "Value"));
                    NativeVariant nv = Value(valRes);
                    string? tag = (VarType)nv.Vt == VarType.Null ? null : Marshal.PtrToStringBSTR(nv.Pointer);
                    valRes.ReleaseUntaken();
                    rows.Add((id, tag));
                    Ok(Method(a3, "MoveNext"));
                }

                // Exact ACE child join order in read-cx-ado a3:
                Assert.Equal(
                    [(1, "beta"), (1, "alpha"), (2, "alpha"), (3, null), (97, "same"), (99, "six")],
                    rows);
            }
            finally
            {
                Ok(Method(a3, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void R_cplx_rebuild_read_cx_ado_attachment_matches_oracle()
    {
        // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1 calls 41-55, queries a4-a5):
        string dbPath = CopyFixture(AttachFixture, "w54-ado-att");
        ConnectionObject cn = OpenAdoAceConnection(dbPath, mode: 1);
        try
        {
            // a4: Command.Execute "SELECT Name, Att.FileName, Att.FileType, Att.FileData FROM T WHERE Name IN ('p1','p2') ORDER BY ID"
            CommandObject cm4 = CreateAdoCommand();
            Ok(Call(cm4, "ActiveConnection", InvokeKind.PropertyPutRef, Hold(cn)));
            Ok(Put(cm4, "CommandText", "SELECT Name, Att.FileName, Att.FileType, Att.FileData FROM T WHERE Name IN ('p1','p2') ORDER BY ID"));
            AdoRecordset a4 = Recover<AdoRecordset>(Ok(Method(cm4, "Execute", Missing, Missing, -1)));
            try
            {
                DispatchObject flds = Object<DispatchObject>(a4, "Fields");
                Assert.Equal(4, IntScalar(Get(flds, "Count")));
                Assert.Equal(202, IntScalar(Get(Object<DispatchObject>(flds, "Item", 0), "Type")));
                Assert.Equal(202, IntScalar(Get(Object<DispatchObject>(flds, "Item", 1), "Type")));
                Assert.Equal(202, IntScalar(Get(Object<DispatchObject>(flds, "Item", 2), "Type")));
                Assert.Equal(205, IntScalar(Get(Object<DispatchObject>(flds, "Item", 3), "Type")));

                byte[] expectedSmall =
                [
                    0x14, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
                    0x04, 0x00, 0x00, 0x00, 0x74, 0x00, 0x78, 0x00,
                    0x74, 0x00, 0x00, 0x00, 0x68, 0x65, 0x6C, 0x6C, 0x6F,
                ];
                var rows = new List<(string Name, string FileName, string FileType, byte[] Data)>();
                while (!BoolScalar(Get(a4, "EOF")))
                {
                    string name = Text(Get(Object<DispatchObject>(flds, "Item", 0), "Value"));
                    string fileName = Text(Get(Object<DispatchObject>(flds, "Item", 1), "Value"));
                    string fileType = Text(Get(Object<DispatchObject>(flds, "Item", 2), "Value"));
                    byte[] data = ReadByteArray(Get(Object<DispatchObject>(flds, "Item", 3), "Value"))!;
                    rows.Add((name, fileName, fileType, data));
                    Ok(Method(a4, "MoveNext"));
                }

                Assert.Equal(3, rows.Count);
                Assert.Equal(("p1", "att-small.txt", "txt"), (rows[0].Name, rows[0].FileName, rows[0].FileType));
                Assert.Equal(expectedSmall, rows[0].Data);
                Assert.Equal(("p2", "att-small.txt", "txt"), (rows[1].Name, rows[1].FileName, rows[1].FileType));
                Assert.Equal(expectedSmall, rows[1].Data);
                Assert.Equal(("p2", "att-page.txt", "txt"), (rows[2].Name, rows[2].FileName, rows[2].FileType));
                Assert.Equal(20020, rows[2].Data.Length);
                Assert.Equal(expectedSmall[..20], rows[2].Data[..20]);
                for (int i = 0; i < 16; i++)
                {
                    Assert.Equal((byte)i, rows[2].Data[20 + i]);
                }
            }
            finally
            {
                Ok(Method(a4, "Close"));
            }

            // a5: Command.Execute "SELECT ID, Name, Att FROM T WHERE Name = 'p2'"
            CommandObject cm5 = CreateAdoCommand();
            Ok(Call(cm5, "ActiveConnection", InvokeKind.PropertyPutRef, Hold(cn)));
            Ok(Put(cm5, "CommandText", "SELECT ID, Name, Att FROM T WHERE Name = 'p2'"));
            AdoRecordset a5 = Recover<AdoRecordset>(Ok(Method(cm5, "Execute", Missing, Missing, -1)));
            try
            {
                DispatchObject flds = Object<DispatchObject>(a5, "Fields");
                DispatchObject fAtt = Object<DispatchObject>(flds, "Item", 2);
                Assert.Equal("Att", Text(Get(fAtt, "Name")));
                Assert.Equal(203, IntScalar(Get(fAtt, "Type")));
                Assert.Equal(536870910, IntScalar(Get(fAtt, "DefinedSize")));
                Assert.Equal(255, IntScalar(Get(fAtt, "Precision")));
                Assert.Equal(255, IntScalar(Get(fAtt, "NumericScale")));
                Assert.Equal(234, IntScalar(Get(fAtt, "Attributes")));
                Assert.Equal("att-page.txt;att-small.txt", Text(Get(fAtt, "Value")));
            }
            finally
            {
                Ok(Method(a5, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void Ado_complex_cursors_select_star_and_table_direct()
    {
        string mvPath = CopyFixture(MvTextFixture, "w54-ado-cur-mv");
        string attPath = CopyFixture(AttachFixture, "w54-ado-cur-att");

        ConnectionObject cnMv = OpenAdoAceConnection(mvPath);
        try
        {
            // SELECT * excludes VersionHistory_* and returns complex column Tags cleanly.
            AdoRecordset rsStar = ExecuteAdo(cnMv, "SELECT * FROM T WHERE Name = 'p1'");
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsStar, "Fields");
                int starCount = IntScalar(Get(flds, "Count"));
                Assert.True(starCount >= 3);
                for (int fi = 0; fi < starCount; fi++)
                {
                    string fname = Text(Get(Object<DispatchObject>(flds, "Item", fi), "Name"));
                    Assert.DoesNotContain("VersionHistory", fname, StringComparison.OrdinalIgnoreCase);
                }
                Assert.Equal(203, IntScalar(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Type")));
                Assert.Equal("alpha;beta", Text(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
            }
            finally
            {
                Ok(Method(rsStar, "Close"));
            }

            // Server adOpenStatic (loc=2, type=3, lock=1)
            AdoRecordset rsStatic = CreateAdoRecordset();
            Ok(Method(rsStatic, "Open", "SELECT ID, Tags.Value FROM T WHERE Name IN ('p1','p3') ORDER BY ID", Hold(cnMv), 3, 1, 1));
            try
            {
                Assert.Equal(3, IntScalar(Get(rsStatic, "RecordCount")));
                DispatchObject flds = Object<DispatchObject>(rsStatic, "Fields");
                Assert.Equal("beta", Text(Get(Object<DispatchObject>(flds, "Item", 1), "Value")));
                Ok(Method(rsStatic, "MoveLast"));
                Assert.Equal((VarType.Null, 0L), Scalar(Get(Object<DispatchObject>(flds, "Item", 1), "Value")));
            }
            finally
            {
                Ok(Method(rsStatic, "Close"));
            }

            // Client cursor (adUseClient = 3)
            AdoRecordset rsClient = CreateAdoRecordset();
            Ok(Put(rsClient, "CursorLocation", 3));
            Ok(Method(rsClient, "Open", "SELECT ID, Name, Tags FROM T WHERE Name IN ('p1','p3') ORDER BY ID", Hold(cnMv), 3, 1, 1));
            try
            {
                Assert.Equal(2, IntScalar(Get(rsClient, "RecordCount")));
                DispatchObject flds = Object<DispatchObject>(rsClient, "Fields");
                Assert.Equal("alpha;beta", Text(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
                Ok(Method(rsClient, "MoveNext"));
                Assert.Equal((VarType.Null, 0L), Scalar(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
            }
            finally
            {
                Ok(Method(rsClient, "Close"));
            }

            // adCmdTableDirect (512, adOpenKeyset=1, adLockReadOnly=1)
            AdoRecordset rsDirect = CreateAdoRecordset();
            Ok(Method(rsDirect, "Open", "T", Hold(cnMv), 1, 1, 512));
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsDirect, "Fields");
                DispatchObject fTags = Object<DispatchObject>(flds, "Item", "Tags");
                Assert.Equal(203, IntScalar(Get(fTags, "Type")));
                Assert.Equal("alpha;beta", Text(Get(fTags, "Value")));
            }
            finally
            {
                Ok(Method(rsDirect, "Close"));
            }
        }
        finally
        {
            Ok(Method(cnMv, "Close"));
        }

        // Client cursor over Attachment SELECT
        ConnectionObject cnAtt = OpenAdoAceConnection(attPath);
        try
        {
            AdoRecordset rsClientAtt = CreateAdoRecordset();
            Ok(Put(rsClientAtt, "CursorLocation", 3));
            Ok(Method(rsClientAtt, "Open", "SELECT ID, Att FROM T WHERE Name = 'p2'", Hold(cnAtt), 3, 1, 1));
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsClientAtt, "Fields");
                Assert.Equal("att-page.txt;att-small.txt", Text(Get(Object<DispatchObject>(flds, "Item", "Att"), "Value")));
            }
            finally
            {
                Ok(Method(rsClientAtt, "Close"));
            }
        }
        finally
        {
            Ok(Method(cnAtt, "Close"));
        }
    }

    [Fact]
    public void Ado_complex_unrecorded_subtypes_child_properties_and_writes_refuse_cleanly()
    {
        string mvPath = CopyFixture(MvTextFixture, "w54-ado-refuse-mv");
        string attPath = CopyFixture(AttachFixture, "w54-ado-refuse-att");
        string numsPath = TempPath("w54-ado-nums.accdb");
        DatabaseObject numsDb = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.CreateDatabase([Arg(numsPath), Arg(DbLangGeneral), Arg(DbVersion120)])));
        try
        {
            Ok(Method(numsDb, "Execute", "CREATE TABLE NT (ID COUNTER CONSTRAINT PK_NT PRIMARY KEY, Name TEXT(20))", DbVersion120));
            DefinitionCollection tds = Object<DefinitionCollection>(numsDb, "TableDefs");
            Ok(Method(tds, "Refresh"));
            DispatchObject td = Object<DispatchObject>(tds, "Item", "NT");
            DispatchObject fn = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Nums", 104)));
            Ok(Method(Object<DispatchObject>(td, "Fields"), "Append", Hold(fn)));
            Ok(Method(numsDb, "Execute", "INSERT INTO NT (Name) VALUES ('p1')", DbVersion120));
        }
        finally
        {
            Ok(Method(numsDb, "Close"));
        }

        ConnectionObject cnNums = OpenAdoAceConnection(numsPath);
        try
        {
            // dbComplexLong (104) base column Nums is unrecorded in ADO; non-complex sibling columns stay readable under adOpenStatic.
            AdoRecordset rsNums = CreateAdoRecordset();
            Ok(Method(rsNums, "Open", "SELECT ID, Name, Nums FROM NT WHERE Name = 'p1'", Hold(cnNums), 3, 1, 1));
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsNums, "Fields");
                Assert.Equal("p1", Text(Get(Object<DispatchObject>(flds, "Item", "Name"), "Value")));
                DispatchObject fNums = Object<DispatchObject>(flds, "Item", "Nums");
                AssertNotModelled(Get(fNums, "Type"), "NotModelled.AdoComplexFieldType");
                AssertNotModelled(Get(fNums, "Value"), "NotModelled.AdoComplexFieldType");
                AssertNotModelled(Get(fNums, "ActualSize"), "NotModelled.AdoComplexFieldType");
            }
            finally
            {
                Ok(Method(rsNums, "Close"));
            }

            // Nums.Value child projection refuses cleanly.
            AdoRecordset rsNumVal = ExecuteAdo(cnNums, "SELECT ID, Nums.Value FROM NT WHERE Name = 'p1'");
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsNumVal, "Fields");
                DispatchObject fVal = Object<DispatchObject>(flds, "Item", 1);
                AssertNotModelled(Get(fVal, "Type"), "NotModelled.AdoComplexChildField");
                AssertNotModelled(Get(fVal, "Value"), "NotModelled.AdoComplexChildField");
            }
            finally
            {
                Ok(Method(rsNumVal, "Close"));
            }
        }
        finally
        {
            Ok(Method(cnNums, "Close"));
        }

        ConnectionObject cnMv = OpenAdoAceConnection(mvPath);
        try
        {
            // GetChunk on complex base column Tags refuses cleanly (via Recordset.Open so GetChunk route check admits it first).
            AdoRecordset rsTags = CreateAdoRecordset();
            Ok(Method(rsTags, "Open", "SELECT ID, Tags FROM T WHERE Name = 'p1'", Hold(cnMv), 0, 1, 1));
            try
            {
                DispatchObject fTags = Object<DispatchObject>(Object<DispatchObject>(rsTags, "Fields"), "Item", "Tags");
                AssertNotModelled(Method(fTags, "GetChunk", 10), "NotModelled.AdoGetChunkFieldType");
            }
            finally
            {
                Ok(Method(rsTags, "Close"));
            }

            // Write attempt on Keyset optimistic complex column Tags refuses cleanly before any edit events;
            // OriginalValue formats complex text rather than exposing raw FK integer.
            AdoRecordset rsKeyset = CreateAdoRecordset();
            Ok(Method(rsKeyset, "Open", "SELECT ID, Name, Tags FROM T WHERE Name = 'p1'", Hold(cnMv), 1, 3, 1));
            try
            {
                DispatchObject fTags = Object<DispatchObject>(Object<DispatchObject>(rsKeyset, "Fields"), "Item", "Tags");
                Assert.Equal("alpha;beta", Text(Get(fTags, "OriginalValue")));
                AssertNotModelled(Put(fTags, "Value", "gamma"), "NotModelled.AdoComplexWrite");
            }
            finally
            {
                Ok(Method(rsKeyset, "Close"));
            }
        }
        finally
        {
            Ok(Method(cnMv, "Close"));
        }

        ConnectionObject cnAtt = OpenAdoAceConnection(attPath);
        try
        {
            // Unrecorded attachment child property FileFlags refuses cleanly.
            AdoRecordset rsFlags = ExecuteAdo(cnAtt, "SELECT Name, Att.FileFlags FROM T WHERE Name = 'p1'");
            try
            {
                DispatchObject fFlags = Object<DispatchObject>(Object<DispatchObject>(rsFlags, "Fields"), "Item", 1);
                AssertNotModelled(Get(fFlags, "Type"), "NotModelled.AdoComplexChildField");
                AssertNotModelled(Get(fFlags, "Value"), "NotModelled.AdoComplexChildField");
            }
            finally
            {
                Ok(Method(rsFlags, "Close"));
            }

            // Write attempt on attachment child projection Att.FileName refuses cleanly.
            AdoRecordset rsAttName = ExecuteAdo(cnAtt, "SELECT Name, Att.FileName FROM T WHERE Name = 'p1'");
            try
            {
                DispatchObject fFileName = Object<DispatchObject>(Object<DispatchObject>(rsAttName, "Fields"), "Item", 1);
                AssertNotModelled(Put(fFileName, "Value", "x.txt"), "NotModelled.AdoComplexWrite");
            }
            finally
            {
                Ok(Method(rsAttName, "Close"));
            }
            // ORDER BY Att.FileData (named or ordinal position) refuses cleanly rather than sorting binary payloads
            // (Wave 122 Track 1 34e2ba0e: BindPlainPositionKey reuses the complex child output slot and refuses OLE order as NotModelled.LongValueOrder).
            AssertNotModelled(Method(cnAtt, "Execute", "SELECT Name, Att.FileData FROM T ORDER BY Att.FileData", Missing, -1), "NotModelled.FieldType");
            AssertNotModelled(Method(cnAtt, "Execute", "SELECT Name, Att.FileData FROM T ORDER BY 2", Missing, -1), "NotModelled.LongValueOrder");
        }
        finally
        {
            Ok(Method(cnAtt, "Close"));
        }
    }

    [Fact]
    public void R_q2_ado_misc_create_cx_and_ado_readback()
    {
        // evidence/r-q2-ado-misc/create-cx (8ecb63d16d.a1 calls 4-36):
        // CreateDatabase (exclusive session) + CREATE TABLE T + TableDef.CreateField("Tags", 109) + Fields.Append + child edits.
        string path = TempPath("w54-create-cx.accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.CreateDatabase([Arg(path), Arg(DbLangGeneral), Arg(DbVersion120)])));
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", DbVersion120));
            DefinitionCollection tds = Object<DefinitionCollection>(db, "TableDefs");
            Ok(Method(tds, "Refresh"));
            DispatchObject td = Object<DispatchObject>(tds, "Item", "T");
            DispatchObject fn = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Tags", 109)));
            DispatchObject tdFields = Object<DispatchObject>(td, "Fields");
            Ok(Method(tdFields, "Append", Hold(fn)));

            DaoRecordset rs = Recover<DaoRecordset>(Ok(Method(db, "OpenRecordset", "T", 2)));
            try
            {
                DispatchObject rsFields = Object<DispatchObject>(rs, "Fields");
                Ok(Method(rs, "AddNew"));
                Ok(Put(Object<DispatchObject>(rsFields, "Item", "Name"), "Value", "p1"));
                AddChildTags(rsFields, "alpha", "beta");
                Ok(Method(rs, "Update"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(Object<DispatchObject>(rsFields, "Item", "Name"), "Value", "p2"));
                AddChildTags(rsFields, "alpha");
                Ok(Method(rs, "Update"));

                Ok(Method(rs, "AddNew"));
                Ok(Put(Object<DispatchObject>(rsFields, "Item", "Name"), "Value", "p3"));
                Ok(Method(rs, "Update"));
            }
            finally
            {
                Ok(Method(rs, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }

        ConnectionObject cn = OpenAdoAceConnection(path, mode: 1);
        try
        {
            AdoRecordset rsAdo = ExecuteAdo(cn, "SELECT ID, Name, Tags FROM T ORDER BY ID");
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsAdo, "Fields");
                Assert.Equal("alpha;beta", Text(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
                Ok(Method(rsAdo, "MoveNext"));
                Assert.Equal("alpha", Text(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
                Ok(Method(rsAdo, "MoveNext"));
                Assert.Equal((VarType.Null, 0L), Scalar(Get(Object<DispatchObject>(flds, "Item", "Tags"), "Value")));
            }
            finally
            {
                Ok(Method(rsAdo, "Close"));
            }

            AdoRecordset rsChild = ExecuteAdo(cn, "SELECT Name, Tags.Value AS V FROM T ORDER BY Name");
            try
            {
                DispatchObject flds = Object<DispatchObject>(rsChild, "Fields");
                var pairs = new List<(string Name, string? V)>();
                while (!BoolScalar(Get(rsChild, "EOF")))
                {
                    string name = Text(Get(Object<DispatchObject>(flds, "Item", "Name"), "Value"));
                    CallResult vr = Ok(Get(Object<DispatchObject>(flds, "Item", "V"), "Value"));
                    NativeVariant nv = Value(vr);
                    string? v = (VarType)nv.Vt == VarType.Null ? null : Marshal.PtrToStringBSTR(nv.Pointer);
                    vr.ReleaseUntaken();
                    pairs.Add((name, v));
                    Ok(Method(rsChild, "MoveNext"));
                }
                Assert.Equal([("p1", "beta"), ("p1", "alpha"), ("p2", "alpha"), ("p3", null)], pairs);
            }
            finally
            {
                Ok(Method(rsChild, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private void AddChildTags(DispatchObject rsFields, params string[] tags)
    {
        DispatchObject child = Recover<DispatchObject>(Ok(Get(Object<DispatchObject>(rsFields, "Item", "Tags"), "Value")));
        DispatchObject childFields = Object<DispatchObject>(child, "Fields");
        DispatchObject fVal = Object<DispatchObject>(childFields, "Item", "Value");
        foreach (string tag in tags)
        {
            Ok(Method(child, "AddNew", Missing, Missing));
            Ok(Put(fVal, "Value", tag));
            Ok(Method(child, "Update", 0, false));
        }
    }

    private AdoRecordset ExecuteAdo(ConnectionObject cn, string sql) =>
        Recover<AdoRecordset>(Ok(Method(cn, "Execute", sql, Missing, -1)));

    private ConnectionObject OpenAdoAceConnection(string dbPath, int? mode = null)
    {
        nint ptr = 0;
        Assert.Equal(0, ConnectionObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        ConnectionObject cn = Recover<ConnectionObject>(ptr);
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        if (mode is int m)
        {
            Ok(Put(cn, "Mode", m));
        }
        DispatchObject props = Object<DispatchObject>(cn, "Properties");
        DispatchObject ds = Object<DispatchObject>(props, "Item", "Data Source");
        Ok(Put(ds, "Value", dbPath));
        Ok(Method(cn, "Open", Missing, Missing, Missing, -1));
        return cn;
    }

    private CommandObject CreateAdoCommand()
    {
        nint ptr = 0;
        Assert.Equal(0, CommandObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<CommandObject>(ptr);
    }

    private AdoRecordset CreateAdoRecordset()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoRecordset.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoRecordset>(ptr);
    }

    private string CopyFixture(string sha, string prefix)
    {
        string path = TempPath($"{prefix}.accdb");
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha));
        return path;
    }

    private string TempPath(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-{Guid.NewGuid():N}-{name}");
        _files.Add(path);
        return path;
    }

    private Held Hold(ComObject target) => new(_ptrs[target]);

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case MissingArg:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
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
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case Held held:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = held.Pointer;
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
    private CallResult Put(DispatchObject target, string member, object? value) => Call(target, member, InvokeKind.PropertyPut, value);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.ToString());
        return result;
    }

    private static void AssertNotModelled(CallResult result, string predicate)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(predicate + ":", result.Failure.Description);
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.ToString());
        return Recover<T>(result.Scalar.Pointer);
    }

    private T Recover<T>(nint pointer) where T : ComObject
    {
        _held.Add(pointer);
        T obj = ComObject.Recover<T>(pointer);
        _ptrs[obj] = pointer;
        return obj;
    }

    private T Object<T>(DispatchObject target, string member, params object?[] args) where T : ComObject =>
        Recover<T>(Ok(Get(target, member, args)));

    private static NativeVariant Value(CallResult result) => result.HasScalar ? result.Scalar : *result.Value!.Pointer;

    private static string Text(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static int IntScalar(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        return (VarType)v.Vt switch
        {
            VarType.I4 => (int)v.Int64,
            VarType.I2 => (short)v.Int64,
            VarType.UI1 => (byte)v.Int64,
            _ => throw new Xunit.Sdk.XunitException($"Expected integer variant, got {(VarType)v.Vt}"),
        };
    }

    private static bool BoolScalar(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        return (short)v.Int64 != 0;
    }

    private static (VarType Type, long Payload) Scalar(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        return ((VarType)v.Vt, v.Int64);
    }

    private static byte[]? ReadByteArray(CallResult result)
    {
        try
        {
            NativeVariant v = Value(Ok(result));
            if ((VarType)v.Vt == VarType.Null)
            {
                return null;
            }
            Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
            nint psa = v.Pointer;
            Assert.Equal(1, SafeArrayGetDim(psa));
            Assert.Equal(0, SafeArrayGetLBound(psa, 1, out int lb));
            Assert.Equal(0, SafeArrayGetUBound(psa, 1, out int ub));
            int len = ub - lb + 1;
            var bytes = new byte[len];
            Assert.Equal(0, SafeArrayAccessData(psa, out nint pData));
            try
            {
                Marshal.Copy(pData, bytes, 0, len);
                return bytes;
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetDim(nint psa);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(nint psa, out nint ppvData);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(nint psa);
}
