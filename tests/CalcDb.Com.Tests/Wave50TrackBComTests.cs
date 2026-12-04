using System.Runtime.InteropServices;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using DaoRecordset = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 50 Track B managed COM/DAO/ADO/ADOX verification for r-q68-ready-gate records:
/// - 4081d67d77: ADOX AX1/AX2/AX3 (Autoincrement, Jet OLEDB:AutoGenerate -> Attributes=1/GenGUID(), plain adGUID -> Required 3314),
///   ADO GUID DDL G1..G4 (UNIQUEIDENTIFIER/GUID DEFAULT GenGUID(), ALTER ADD/SET DEFAULT -> Attributes=2),
///   same-connection inline CHECK CREATE TABLE Ck + INSERT SELECT -> 0x80004005, dbFailOnError=128 (0 affected) vs 0 (2 affected) + UPDATE T SET ID = ID + 1 -> 3200.
/// - 50cf0fcf65: AppendOnly False -> True -> False persistence + Memo/Text(20) metadata, CreateField(109/104/101) + child Recordset2 edit.
/// - 27023f7cfd & 0e40d843b2: MDB Table-type Delete+MovePrevious -> BOF=-1, M2 228-row scan, Big/G Table-type PercentPosition, and ACCDB ENC-LIFE.
/// </summary>
public sealed unsafe class Wave50TrackBComTests : IDisposable
{
    private const string EmptyAccdbFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Err1AccdbBaseFixture = "814d9ec44538034c82755f043907e7bbff8c9bcaf872ad732fdfd5680c97e248"; // r-dao-1-err-1-accdb-base.accdb
    private const string DefCursorDaoMdbFixture = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06"; // r-def-cursor-dao-mdb.mdb
    private const string FixCursorDaoPagesFixture = "b826b188bfd320003631df5b3d9a9b7a3d80611f33c822b97a30612bff6eee4c"; // r-fix-cursor-dao-pages.accdb
    private const string Q2CursorDaoMainFixture = "1473d5a4c26300ae8206b5c014d9179b424cca71dfbb02144ed21ce064d473c2"; // r-q2-cursor-dao-main.accdb
    private const string CursorPctPctFixture = "8274b648030eb4e8042fb868da35aaa109fcb19110b4c0d343a4f7cce408cc99"; // r-cursor-1-pct-pct.accdb

    private sealed class MissingArg;
    private static readonly MissingArg Missing = new();
    private readonly record struct Held(nint Pointer);

    private readonly List<string> _files = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly HostBinding _binding = new(0xDA0_5068B, Standalone: true, 0, 0, 0, 0, 0);
    private readonly EngineState _engine;

    public Wave50TrackBComTests()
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
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void R_q68_adox_autogenerate_and_ado_guid_ddl_match_ace16()
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 6-155):
        string adoxPath = CreateEmptyDbFile("calcdb-w50b-adox");
        ConnectionObject cn1 = OpenAdoAceConnection(adoxPath);
        try
        {
            AdoxCatalogObject cat = CreateAdoxCatalog();
            Ok(Call(cat, "ActiveConnection", InvokeKind.PropertyPutRef, Hold(cn1)));
            DispatchObject tbs = Object<DispatchObject>(cat, "Tables");

            // AX1: ID (adInteger=3, Autoincrement=True), S (adVarWChar=202, 10).
            AdoxTableObject t1 = CreateAdoxTable();
            Ok(Put(t1, "Name", "AX1"));
            Ok(Call(t1, "ParentCatalog", InvokeKind.PropertyPutRef, Hold(cat)));
            DispatchObject c1s = Object<DispatchObject>(t1, "Columns");
            Ok(Method(c1s, "Append", "ID", 3));
            Ok(Method(c1s, "Append", "S", 202, 10));
            DispatchObject c1 = Object<DispatchObject>(c1s, "Item", "ID");
            DispatchObject c1p = Object<DispatchObject>(c1, "Properties");
            Assert.Equal((VarType.I4, 15L), Scalar(Get(c1p, "Count")));
            DispatchObject c1a = Object<DispatchObject>(c1p, "Item", "Autoincrement");
            Ok(Put(c1a, "Value", true));
            Ok(Method(tbs, "Append", Hold(t1)));

            // AX2: ID (adInteger=3), G (adGUID=72, Jet OLEDB:AutoGenerate=True).
            AdoxTableObject t2 = CreateAdoxTable();
            Ok(Put(t2, "Name", "AX2"));
            Ok(Call(t2, "ParentCatalog", InvokeKind.PropertyPutRef, Hold(cat)));
            DispatchObject c2s = Object<DispatchObject>(t2, "Columns");
            Ok(Method(c2s, "Append", "ID", 3));
            Ok(Method(c2s, "Append", "G", 72));
            DispatchObject c2g = Object<DispatchObject>(c2s, "Item", "G");
            DispatchObject c2gp = Object<DispatchObject>(c2g, "Properties");
            DispatchObject c2ga = Object<DispatchObject>(c2gp, "Item", "Jet OLEDB:AutoGenerate");
            Ok(Put(c2ga, "Value", true));
            Ok(Method(tbs, "Append", Hold(t2)));

            // AX3: ID (adInteger=3), H (adGUID=72, no AutoGenerate -> Required=True).
            AdoxTableObject t3 = CreateAdoxTable();
            Ok(Put(t3, "Name", "AX3"));
            Ok(Call(t3, "ParentCatalog", InvokeKind.PropertyPutRef, Hold(cat)));
            DispatchObject c3s = Object<DispatchObject>(t3, "Columns");
            Ok(Method(c3s, "Append", "ID", 3));
            Ok(Method(c3s, "Append", "H", 72));
            Ok(Method(tbs, "Append", Hold(t3)));
        }
        finally
        {
            Ok(Method(cn1, "Close"));
        }

        DatabaseObject da1 = OpenPath(adoxPath, exclusive: false, readOnly: false);
        try
        {
            Ok(Method(da1, "Execute", "INSERT INTO AX1 (S) VALUES ('a')", 128));
            Ok(Method(da1, "Execute", "INSERT INTO AX1 (S) VALUES ('b')", 128));
            SelectRecordsetObject rax1 = Recover<SelectRecordsetObject>(Ok(Method(da1, "OpenRecordset", "SELECT ID, S FROM AX1 ORDER BY ID", 4)));
            Assert.Equal(["1", "a", "2", "b"], ReadStringGrid(Method(rax1, "GetRows", 8)));
            Ok(Method(rax1, "Close"));

            Ok(Method(da1, "Execute", "INSERT INTO AX2 (ID) VALUES (1)", 128));
            Ok(Method(da1, "Execute", "INSERT INTO AX2 (ID) VALUES (2)", 128));
            Fails(Method(da1, "Execute", "INSERT INTO AX3 (ID) VALUES (1)", 128), 3314, "DAO.Database", errorInfo: false);

            DefinitionCollection da1tds = Object<DefinitionCollection>(da1, "TableDefs");
            TableDefObject da1t2 = Object<TableDefObject>(da1tds, "Item", "AX2");
            DispatchObject da1f = Object<DispatchObject>(da1t2, "Fields");
            Assert.Equal((VarType.I2, 2L), Scalar(Get(da1f, "Count")));
            DispatchObject f0 = Object<DispatchObject>(da1f, "Item", 0);
            Assert.Equal("ID", Text(Get(f0, "Name")));
            Assert.Equal((VarType.I2, 4L), Scalar(Get(f0, "Type")));
            Assert.Equal((VarType.I4, 1L), Scalar(Get(f0, "Attributes")));
            Assert.Equal("", Text(Get(f0, "DefaultValue")));
            DispatchObject f1 = Object<DispatchObject>(da1f, "Item", 1);
            Assert.Equal("G", Text(Get(f1, "Name")));
            Assert.Equal((VarType.I2, 15L), Scalar(Get(f1, "Type")));
            Assert.Equal((VarType.I4, 1L), Scalar(Get(f1, "Attributes")));
            Assert.Equal("GenGUID()", Text(Get(f1, "DefaultValue")));

            SelectRecordsetObject rax2 = Recover<SelectRecordsetObject>(Ok(Method(da1, "OpenRecordset", "SELECT ID, G FROM AX2 ORDER BY ID", 4)));
            string[] ax2Rows = ReadStringGrid(Method(rax2, "GetRows", 8));
            Assert.Equal("1", ax2Rows[0]);
            Assert.StartsWith("{guid ", ax2Rows[1], StringComparison.Ordinal);
            Assert.Equal("2", ax2Rows[2]);
            Assert.StartsWith("{guid ", ax2Rows[3], StringComparison.Ordinal);
            Assert.NotEqual(ax2Rows[1], ax2Rows[3]);
            Ok(Method(rax2, "Close"));
        }
        finally
        {
            Ok(Method(da1, "Close"));
        }

        // ADO DDL GUID G1..G4 + same-connection inline Ck (4081d67d77.a1 calls 107-155):
        string guidPath = CreateEmptyDbFile("calcdb-w50b-guid");
        ConnectionObject cn2 = OpenAdoAceConnection(guidPath);
        try
        {
            Ok(Method(cn2, "Execute", "CREATE TABLE G1 (ID COUNTER(1,1) CONSTRAINT PK_G1 PRIMARY KEY, S TEXT(10))", Missing, 129));
            Ok(Method(cn2, "Execute", "CREATE TABLE G2 (ID LONG CONSTRAINT PK_G2 PRIMARY KEY, G UNIQUEIDENTIFIER DEFAULT GenGUID())", Missing, 129));
            Ok(Method(cn2, "Execute", "CREATE TABLE G3 (ID LONG CONSTRAINT PK_G3 PRIMARY KEY, G GUID DEFAULT GenGUID())", Missing, 129));
            Ok(Method(cn2, "Execute", "CREATE TABLE G4 (ID LONG CONSTRAINT PK_G4 PRIMARY KEY, G UNIQUEIDENTIFIER)", Missing, 129));
            Ok(Method(cn2, "Execute", "ALTER TABLE G4 ADD COLUMN H UNIQUEIDENTIFIER DEFAULT GenGUID()", Missing, 129));
            Ok(Method(cn2, "Execute", "ALTER TABLE G4 ALTER COLUMN G SET DEFAULT GenGUID()", Missing, 129));
            Ok(Method(cn2, "Execute", "CREATE TABLE Ck (ID LONG CONSTRAINT PK_Ck PRIMARY KEY, V LONG, CONSTRAINT CHK_V CHECK (V > 0))", Missing, 129));
            Ok(Method(cn2, "Execute", "CREATE TABLE CkSrc (ID LONG CONSTRAINT PK_CkS PRIMARY KEY, V LONG)", Missing, 129));
            Ok(Method(cn2, "Execute", "INSERT INTO CkSrc VALUES (1, 10)", Missing, 129));
            Ok(Method(cn2, "Execute", "INSERT INTO CkSrc VALUES (2, -5)", Missing, 129));
            Ok(Method(cn2, "Execute", "INSERT INTO CkSrc VALUES (3, 30)", Missing, 129));

            CallResult chkAdo = Method(cn2, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", Missing, 129);
            Assert.NotNull(chkAdo.Failure);
            Assert.True(chkAdo.Failure!.Kind == FailureKind.Ado && chkAdo.Failure.Scode == unchecked((int)0x80004005), chkAdo.Failure.ToString());
            Assert.Contains("CHK_V", chkAdo.Failure.Description ?? "", StringComparison.Ordinal);
        }
        finally
        {
            Ok(Method(cn2, "Close"));
        }

        DatabaseObject dg1 = OpenPath(guidPath, exclusive: false, readOnly: false);
        try
        {
            DefinitionCollection dg1tds = Object<DefinitionCollection>(dg1, "TableDefs");
            TableDefObject dg1g2 = Object<TableDefObject>(dg1tds, "Item", "G2");
            DispatchObject dg1g2f = Object<DispatchObject>(dg1g2, "Fields");
            DispatchObject g2f1 = Object<DispatchObject>(dg1g2f, "Item", 1);
            Assert.Equal("G", Text(Get(g2f1, "Name")));
            Assert.Equal((VarType.I2, 15L), Scalar(Get(g2f1, "Type")));
            Assert.Equal((VarType.I4, 2L), Scalar(Get(g2f1, "Attributes")));
            Assert.Equal("GenGUID()", Text(Get(g2f1, "DefaultValue")));

            Ok(Method(dg1, "Execute", "INSERT INTO G2 (ID) VALUES (1)", 128));
            Ok(Method(dg1, "Execute", "INSERT INTO G4 (ID) VALUES (1)", 128));
            SelectRecordsetObject rg4 = Recover<SelectRecordsetObject>(Ok(Method(dg1, "OpenRecordset", "SELECT ID, G, H FROM G4 ORDER BY ID", 4)));
            string[] g4Rows = ReadStringGrid(Method(rg4, "GetRows", 8));
            Assert.Equal("1", g4Rows[0]);
            Assert.StartsWith("{guid ", g4Rows[1], StringComparison.Ordinal);
            Assert.StartsWith("{guid ", g4Rows[2], StringComparison.Ordinal);
            Assert.NotEqual(g4Rows[1], g4Rows[2]);
            Ok(Method(rg4, "Close"));

            Fails(Method(dg1, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", 128), 3317, "DAO.Database", errorInfo: false);
            Assert.Equal((VarType.I4, 0L), Scalar(Get(dg1, "RecordsAffected")));
            Ok(Method(dg1, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", 0));
            Assert.Equal((VarType.I4, 2L), Scalar(Get(dg1, "RecordsAffected")));
            SelectRecordsetObject rck = Recover<SelectRecordsetObject>(Ok(Method(dg1, "OpenRecordset", "SELECT ID, V FROM Ck ORDER BY ID", 4)));
            Assert.Equal([1, 10, 3, 30], ReadIntGrid(Method(rck, "GetRows", 8)));
            Ok(Method(rck, "Close"));
        }
        finally
        {
            Ok(Method(dg1, "Close"));
        }
    }

    [Fact]
    public void R_q68_partial_failure_dbFailOnError_and_fk_update_3200()
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 219-231):
        DatabaseObject de = OpenFixture(Err1AccdbBaseFixture, ".accdb");
        try
        {
            Fails(Method(de, "Execute", "INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 1 ORDER BY K", 128), 3022, "DAO.Database", errorInfo: false);
            Assert.Equal((VarType.I4, 0L), Scalar(Get(de, "RecordsAffected")));
            Fails(Method(de, "Execute", "INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 2 ORDER BY K", 128), 3022, "DAO.Database", errorInfo: false);
            Assert.Equal((VarType.I4, 0L), Scalar(Get(de, "RecordsAffected")));
            Ok(Method(de, "Execute", "INSERT INTO T (ID, V, N) SELECT ID, V, G FROM S WHERE G = 2 ORDER BY K", 0));
            Assert.Equal((VarType.I4, 2L), Scalar(Get(de, "RecordsAffected")));
            Fails(Method(de, "Execute", "UPDATE T SET ID = ID + 1", 128), 3200, "DAO.Database", errorInfo: false);
            Assert.Equal((VarType.I4, 0L), Scalar(Get(de, "RecordsAffected")));

            SelectRecordsetObject ret = Recover<SelectRecordsetObject>(Ok(Method(de, "OpenRecordset", "SELECT ID, V, N FROM T ORDER BY ID", 4)));
            Assert.Equal(
                ["1", "one", "10", "2", "two", "20", "3", "three", "30", "4", "four", "40", "5", "five", "50", "10", "g2a", "2", "11", "g2c", "2"],
                ReadStringGrid(Method(ret, "GetRows", 16)));
            Ok(Method(ret, "Close"));
        }
        finally
        {
            Ok(Method(de, "Close"));
        }
    }

    [Fact]
    public void R_q68_appendonly_toggle_and_createfield_complex_109_104_101()
    {
        // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1 calls 3-125):
        string histPath = CreateEmptyDbFile("calcdb-w50b-hist");
        DatabaseObject dh = OpenPath(histPath, exclusive: false, readOnly: false);
        try
        {
            Ok(Method(dh, "Execute", "CREATE TABLE H (ID COUNTER CONSTRAINT PK_H PRIMARY KEY, M MEMO, S TEXT(20))", 128));
            Ok(Method(dh, "Execute", "INSERT INTO H (M, S) VALUES ('v1', 's1')", 128));
        }
        finally
        {
            Ok(Method(dh, "Close"));
        }

        DatabaseObject dh2 = OpenPath(histPath, exclusive: false, readOnly: false);
        try
        {
            TableDefObject dhtd = Object<TableDefObject>(Object<DefinitionCollection>(dh2, "TableDefs"), "Item", "H");
            DispatchObject dhfl = Object<DispatchObject>(dhtd, "Fields");
            DispatchObject dhfm = Object<DispatchObject>(dhfl, "Item", "M");
            DispatchObject dhpr = Object<DispatchObject>(dhfm, "Properties");
            Assert.Equal((VarType.I2, 24L), Scalar(Get(dhpr, "Count")));
            DispatchObject dhao = Object<DispatchObject>(dhpr, "Item", "AppendOnly");
            Assert.Equal((VarType.I2, 1L), Scalar(Get(dhao, "Type")));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(dhao, "Value")));
            Ok(Put(dhao, "Value", true));
            Assert.Equal((VarType.Bool, 0xFFFFL), Scalar(Get(dhao, "Value")));

            DispatchObject dhfs = Object<DispatchObject>(dhfl, "Item", "S");
            DispatchObject dhsao = Object<DispatchObject>(Object<DispatchObject>(dhfs, "Properties"), "Item", "AppendOnly");
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(dhsao, "Value")));

            Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v2'", 128));
            Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v3'", 128));
            Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v4'", 128));
        }
        finally
        {
            Ok(Method(dh2, "Close"));
        }

        DatabaseObject dh3 = OpenPath(histPath, exclusive: false, readOnly: false);
        try
        {
            TableDefObject dh3td = Object<TableDefObject>(Object<DefinitionCollection>(dh3, "TableDefs"), "Item", "H");
            DispatchObject dh3ao = Object<DispatchObject>(
                Object<DispatchObject>(Object<DispatchObject>(Object<DispatchObject>(dh3td, "Fields"), "Item", "M"), "Properties"),
                "Item", "AppendOnly");
            Assert.Equal((VarType.Bool, 0xFFFFL), Scalar(Get(dh3ao, "Value")));
            Ok(Put(dh3ao, "Value", false));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(dh3ao, "Value")));
            SelectRecordsetObject rhr = Recover<SelectRecordsetObject>(Ok(Method(dh3, "OpenRecordset", "SELECT ID, M FROM H", 4)));
            Assert.Equal(["1", "v4"], ReadStringGrid(Method(rhr, "GetRows", 8)));
            Ok(Method(rhr, "Close"));
        }
        finally
        {
            Ok(Method(dh3, "Close"));
        }

        // Complex CreateField(109/104/101) + child Recordset2 edit (50cf0fcf65.a1 calls 72-125):
        string cxPath = CreateEmptyDbFile("calcdb-w50b-cx");
        DatabaseObject dcx = OpenPath(cxPath, exclusive: false, readOnly: false);
        try
        {
            Ok(Method(dcx, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))", 128));
        }
        finally
        {
            Ok(Method(dcx, "Close"));
        }

        DatabaseObject dcx2 = OpenPath(cxPath, exclusive: false, readOnly: false);
        try
        {
            TableDefObject cxtd = Object<TableDefObject>(Object<DefinitionCollection>(dcx2, "TableDefs"), "Item", "T");
            DispatchObject cxtf = Object<DispatchObject>(cxtd, "Fields");
            DispatchObject f109 = Recover<DispatchObject>(Ok(Method(cxtd, "CreateField", "Tags", 109)));
            Ok(Method(cxtf, "Append", Hold(f109)));
            DispatchObject f104 = Recover<DispatchObject>(Ok(Method(cxtd, "CreateField", "Nums", 104)));
            Ok(Method(cxtf, "Append", Hold(f104)));
            DispatchObject f101 = Recover<DispatchObject>(Ok(Method(cxtd, "CreateField", "Atts", 101)));
            Ok(Method(cxtf, "Append", Hold(f101)));

            Ok(Method(dcx2, "Execute", "INSERT INTO T (Name) VALUES ('p1')", 128));
            Ok(Method(dcx2, "Execute", "INSERT INTO T (Name) VALUES ('p2')", 128));

            SelectRecordsetObject rcxp = Recover<SelectRecordsetObject>(Ok(Method(dcx2, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", 2)));
            Ok(Method(rcxp, "Edit"));
            DispatchObject rcxf = Object<DispatchObject>(rcxp, "Fields");
            DispatchObject rcxc = Object<DispatchObject>(rcxf, "Item", "Tags");
            ComplexChildRecordsetObject rcxh = Object<ComplexChildRecordsetObject>(rcxc, "Value");
            DispatchObject rcxhv = Object<DispatchObject>(Object<DispatchObject>(rcxh, "Fields"), "Item", 0);
            Ok(Method(rcxh, "AddNew"));
            Ok(Put(rcxhv, "Value", "alpha"));
            Ok(Method(rcxh, "Update"));
            Ok(Method(rcxh, "AddNew"));
            Ok(Put(rcxhv, "Value", "beta"));
            Ok(Method(rcxh, "Update"));
            Ok(Method(rcxh, "Close"));
            Ok(Method(rcxp, "Update"));
            Ok(Method(rcxp, "Close"));

            SelectRecordsetObject rcxg = Recover<SelectRecordsetObject>(Ok(Method(dcx2, "OpenRecordset", "SELECT Name, Tags.Value AS V FROM T ORDER BY Name", 4)));
            Assert.Equal(["p1", "beta", "p1", "alpha", "p2", ""], ReadStringGrid(Method(rcxg, "GetRows", 8)));
            Ok(Method(rcxg, "Close"));
        }
        finally
        {
            Ok(Method(dcx2, "Close"));
        }
    }

    [Fact]
    public void R_q68_mdb_delete_moveprevious_m2_scan_table_percentposition_and_enc_life()
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 15-65):
        DatabaseObject dbm = OpenFixture(DefCursorDaoMdbFixture, ".mdb");
        try
        {
            DaoRecordset rm = Recover<DaoRecordset>(Ok(Method(dbm, "OpenRecordset", "T", 1)));
            Ok(Put(rm, "Index", "PK_T"));
            DispatchObject rmi = Object<DispatchObject>(Object<DispatchObject>(rm, "Fields"), "Item", "ID");

            Ok(Method(rm, "MoveFirst"));
            Ok(Method(rm, "Delete"));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "BOF")));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "EOF")));
            Assert.Equal(0f, FloatScalar(Get(rm, "PercentPosition")));
            Fails(Get(rmi, "Value"), 3167, "DAO.Field", errorInfo: true);

            Ok(Method(rm, "MoveNext"));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "BOF")));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "EOF")));
            Assert.InRange(FloatScalar(Get(rm, "PercentPosition")), 14.285f, 14.286f);
            Assert.Equal((VarType.I4, 3L), Scalar(Get(rmi, "Value")));

            Ok(Method(rm, "MoveLast"));
            Ok(Method(rm, "Delete"));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "BOF")));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "EOF")));
            Fails(Get(rm, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
            Fails(Get(rmi, "Value"), 3167, "DAO.Field", errorInfo: true);

            Ok(Method(rm, "MovePrevious"));
            Assert.Equal((VarType.Bool, 0xFFFFL), Scalar(Get(rm, "BOF")));
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(rm, "EOF")));
            Fails(Get(rm, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
            Fails(Get(rmi, "Value"), 3021, "DAO.Field", errorInfo: true);
            Assert.Equal((VarType.I4, 6L), Scalar(Get(rm, "RecordCount")));
            Ok(Method(rm, "Close"));
        }
        finally
        {
            Ok(Method(dbm, "Close"));
        }

        // M2 228-row storage scan order (27023f7cfd.a1 calls 53-68):
        DatabaseObject dbpg = OpenFixture(FixCursorDaoPagesFixture, ".accdb", readOnly: true);
        try
        {
            DaoRecordset rpg = Recover<DaoRecordset>(Ok(Method(dbpg, "OpenRecordset", "M2", 1)));
            Assert.Equal((VarType.I4, 228L), Scalar(Get(rpg, "RecordCount")));
            DispatchObject rpgi = Object<DispatchObject>(Object<DispatchObject>(rpg, "Fields"), "Item", "ID");
            Assert.Equal((VarType.I4, 449L), Scalar(Get(rpgi, "Value")));
            Ok(Method(rpg, "MoveNext"));
            Assert.Equal((VarType.I4, 385L), Scalar(Get(rpgi, "Value")));
            Ok(Method(rpg, "MoveLast"));
            Assert.Equal((VarType.I4, 199L), Scalar(Get(rpgi, "Value")));
            Ok(Method(rpg, "MovePrevious"));
            Assert.Equal((VarType.I4, 198L), Scalar(Get(rpgi, "Value")));
            Ok(Method(rpg, "Close"));
        }
        finally
        {
            Ok(Method(dbpg, "Close"));
        }

        // Table-type PercentPosition on Big (0e40d843b2.a1 calls 47-72) & G (76-82):
        DatabaseObject dbb = OpenFixture(Q2CursorDaoMainFixture, ".accdb", readOnly: true);
        try
        {
            DaoRecordset bt = Recover<DaoRecordset>(Ok(Method(dbb, "OpenRecordset", "Big", 1)));
            DispatchObject bti = Object<DispatchObject>(Object<DispatchObject>(bt, "Fields"), "Item", "ID");
            Assert.Equal(0f, FloatScalar(Get(bt, "PercentPosition")));
            Assert.Equal((VarType.I4, 1L), Scalar(Get(bti, "Value")));
            Ok(Put(bt, "PercentPosition", 25));
            Assert.InRange(FloatScalar(Get(bt, "PercentPosition")), 23.0f, 26.0f);
            Ok(Put(bt, "PercentPosition", 50));
            Assert.InRange(FloatScalar(Get(bt, "PercentPosition")), 48.0f, 51.0f);
            Ok(Put(bt, "PercentPosition", 100));
            Assert.True(FloatScalar(Get(bt, "PercentPosition")) > 99.3f);
            Assert.Equal((VarType.I4, 2048L), Scalar(Get(bti, "Value")));
            Ok(Method(bt, "Close"));
        }
        finally
        {
            Ok(Method(dbb, "Close"));
        }

        DatabaseObject dbp = OpenFixture(CursorPctPctFixture, ".accdb", readOnly: true);
        try
        {
            DaoRecordset rg = Recover<DaoRecordset>(Ok(Method(dbp, "OpenRecordset", "G", 1)));
            Ok(Put(rg, "PercentPosition", 0.0));
            Assert.Equal(0f, FloatScalar(Get(rg, "PercentPosition")));
            Ok(Method(rg, "Close"));
        }
        finally
        {
            Ok(Method(dbp, "Close"));
        }

        // ACCDB ENC-LIFE (27023f7cfd.a1 calls 177-214):
        string encPath = CreateEmptyDbFile("calcdb-w50b-enclife");
        DatabaseObject del0 = OpenPath(encPath, exclusive: false, readOnly: false);
        try
        {
            Ok(Method(del0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
            Ok(Method(del0, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
            Ok(Method(del0, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
            Ok(Method(del0, "Execute", "INSERT INTO T VALUES (3, 'c')", 128));
        }
        finally
        {
            Ok(Method(del0, "Close"));
        }

        DatabaseObject del1 = OpenPath(encPath, exclusive: true, readOnly: false);
        try
        {
            DaoRecordset rel = Recover<DaoRecordset>(Ok(Method(del1, "OpenRecordset", "T", 2)));
            DispatchObject relv = Object<DispatchObject>(Object<DispatchObject>(rel, "Fields"), "Item", "V");
            Assert.Equal("a", Text(Get(relv, "Value")));
            Ok(Method(del1, "NewPassword", "", "pwl"));
            Ok(Method(rel, "MoveNext"));
            Assert.Equal("b", Text(Get(relv, "Value")));
            Ok(Method(del1, "Execute", "UPDATE T SET V = 'u' WHERE ID = 3", 128));
            SelectRecordsetObject rels = Recover<SelectRecordsetObject>(Ok(Method(del1, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", 4)));
            Assert.Equal(["1", "a", "2", "b", "3", "u"], ReadStringGrid(Method(rels, "GetRows", 8)));
            Ok(Method(rels, "Close"));
            Ok(Method(rel, "Close"));
        }
        finally
        {
            Ok(Method(del1, "Close"));
        }

        CallResult badOpen = _engine.DefaultWorkspace.OpenDatabase([Arg(encPath), Arg(false), Arg(true)]);
        Fails(badOpen, 3031, "DAO.Workspace", errorInfo: false);

        DatabaseObject delok = OpenPath(encPath, exclusive: false, readOnly: true, connect: ";pwd=pwl");
        try
        {
            SelectRecordsetObject relok = Recover<SelectRecordsetObject>(Ok(Method(delok, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", 4)));
            Assert.Equal(["1", "a", "2", "b", "3", "u"], ReadStringGrid(Method(relok, "GetRows", 8)));
            Ok(Method(relok, "Close"));
        }
        finally
        {
            Ok(Method(delok, "Close"));
        }
    }

    private ConnectionObject OpenAdoAceConnection(string dbPath)
    {
        nint ptr = 0;
        Assert.Equal(0, ConnectionObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        ConnectionObject cn = Recover<ConnectionObject>(ptr);
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        DispatchObject props = Object<DispatchObject>(cn, "Properties");
        DispatchObject ds = Object<DispatchObject>(props, "Item", "Data Source");
        Ok(Put(ds, "Value", dbPath));
        Ok(Method(cn, "Open", Missing, Missing, Missing, -1));
        return cn;
    }

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoxCatalogObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoxCatalogObject>(ptr);
    }

    private AdoxTableObject CreateAdoxTable()
    {
        nint ptr = 0;
        Assert.Equal(0, AdoxTableObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        return Recover<AdoxTableObject>(ptr);
    }

    private string CreateEmptyDbFile(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}.accdb");
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(EmptyAccdbFixture));
        _files.Add(path);
        return path;
    }

    private DatabaseObject OpenFixture(string sha, string ext, bool readOnly = false)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w50b-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha));
        _files.Add(path);
        return OpenPath(path, exclusive: false, readOnly: readOnly);
    }

    private DatabaseObject OpenPath(string path, bool exclusive, bool readOnly, string? connect = null)
    {
        CallResult open = connect is null
            ? _engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(exclusive), Arg(readOnly)])
            : _engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(exclusive), Arg(readOnly), Arg(connect)]);
        return Recover<DatabaseObject>(Ok(open));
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
            case double d:
                v->Vt = (ushort)VarType.R8;
                v->Int64 = BitConverter.DoubleToInt64Bits(d);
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

    private static (VarType Type, long Payload) Scalar(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        return ((VarType)v.Vt, v.Int64);
    }

    private static float FloatScalar(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        return BitConverter.Int32BitsToSingle((int)v.Int64);
    }

    private static int[] ReadIntGrid(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        Assert.Equal(VarType.Array | VarType.Variant, (VarType)v.Vt);
        nint psa = v.Pointer;
        try
        {
            return SafeArrayValues(psa).Select(Convert.ToInt32).ToArray();
        }
        finally
        {
            _ = SafeArrayDestroy(psa);
        }
    }

    private static string[] ReadStringGrid(CallResult result)
    {
        NativeVariant v = Value(Ok(result));
        Assert.Equal(VarType.Array | VarType.Variant, (VarType)v.Vt);
        nint psa = v.Pointer;
        try
        {
            return SafeArrayValues(psa).Select(x => x?.ToString() ?? "").ToArray();
        }
        finally
        {
            _ = SafeArrayDestroy(psa);
        }
    }

    private static object?[] SafeArrayValues(nint psa)
    {
        Assert.Equal(0, SafeArrayAccessData(psa, out nint pData));
        try
        {
            Assert.Equal(2, SafeArrayGetDim(psa));
            Assert.Equal(0, SafeArrayGetLBound(psa, 1, out int lb1));
            Assert.Equal(0, SafeArrayGetUBound(psa, 1, out int ub1));
            Assert.Equal(0, SafeArrayGetLBound(psa, 2, out int lb2));
            Assert.Equal(0, SafeArrayGetUBound(psa, 2, out int ub2));
            int cols = ub1 - lb1 + 1;
            int rows = ub2 - lb2 + 1;
            var items = new object?[cols * rows];
            var raw = (NativeVariant*)pData;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    NativeVariant cell = raw[r * cols + c];
                    items[r * cols + c] = (VarType)cell.Vt switch
                    {
                        VarType.I4 => (int)cell.Int64,
                        VarType.I2 => (short)cell.Int64,
                        VarType.Bstr => Marshal.PtrToStringBSTR(cell.Pointer),
                        VarType.Null => null,
                        VarType.Empty => null,
                        _ => cell.Int64,
                    };
                }
            }
            return items;
        }
        finally
        {
            _ = SafeArrayUnaccessData(psa);
        }
    }

    private static void Fails(CallResult result, int number, string source, bool errorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal((FailureKind.Dao, number, source, errorInfo), (result.Failure!.Kind, result.Failure.Number, result.Failure.Source, result.Failure.PublishesErrorInfo));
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

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(nint psa);
}
