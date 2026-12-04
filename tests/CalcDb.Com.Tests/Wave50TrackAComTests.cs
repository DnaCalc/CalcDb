using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 50 Track A managed COM/DAO verification for r-q68-ready-gate records:
/// - 27023f7cfd: stale held Document (3420 permanently after Refresh), CreateTableDef DateCreated/LastUpdated (3219 pre-Append), QueryDefs Q1/Q3/Q6/Q7/Q8 property inheritance and 3251.
/// - 0e40d843b2: Big dynaset partial-pop PercentPosition (501 -> 2048), Recordset.Requery() / Requery(Missing) / Requery(Null|1|"QP") -> 3421.
/// - 50cf0fcf65: Keyless linked LK_ND (Updatable=0, Indexes.Count=0, Edit/Delete/UPDATE) and pre-RefreshLink() LK_SC.Fields.
/// - 4081d67d77: Calculated CTLong overflow and honest CTDec literal VT_DECIMAL NotModelled handoff, plus dbFailOnError CHECK 3317 vs Options=0 partial insert.
/// </summary>
public sealed unsafe class Wave50TrackAComTests : IDisposable
{
    private const string CursorDaoMainFixture = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012"; // r-q-cursor-dao-main.accdb
    private const string EmptyAccdbFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Q2CursorDaoMainFixture = "1473d5a4c26300ae8206b5c014d9179b424cca71dfbb02144ed21ce064d473c2"; // r-q2-cursor-dao-main.accdb
    private const string Cursor1bMainFixture = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6"; // r-cursor-1b-main.accdb
    private const string Err1AccdbBaseFixture = "814d9ec44538034c82755f043907e7bbff8c9bcaf872ad732fdfd5680c97e248"; // r-dao-1-err-1-accdb-base.accdb

    private sealed class MissingArg;
    private static readonly MissingArg Missing = new();
    private readonly record struct Held(nint Pointer);

    private readonly List<string> _files = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_5068, Standalone: true, 0, 0, 0, 0, 0));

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
    public void R_q68_stale_document_after_drop_refresh_recreate_and_tabledef_dates()
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 71-92):
        DatabaseObject db = OpenFixture(CursorDaoMainFixture);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Dm1 (A LONG)", 128));
            ContainerObject tables = Object<ContainerObject>(Object<DefinitionCollection>(db, "Containers"), "Item", "Tables");
            DefinitionCollection docs = Object<DefinitionCollection>(tables, "Documents");
            Ok(Method(docs, "Refresh"));

            DocumentObject doc1 = Object<DocumentObject>(docs, "Item", "Dm1");
            Assert.Equal("Dm1", Text(Get(doc1, "Name")));
            Assert.Equal("Tables", Text(Get(doc1, "Container")));
            Assert.Equal(VarType.Date, Scalar(Get(doc1, "DateCreated")).Type);

            // Held Document remains readable immediately after DROP TABLE until Documents.Refresh().
            Ok(Method(db, "Execute", "DROP TABLE Dm1", 128));
            Assert.Equal("Dm1", Text(Get(doc1, "Name")));

            Ok(Method(docs, "Refresh"));
            Assert.Equal((VarType.I2, 22L), Scalar(Get(docs, "Count")));
            Fails(Get(doc1, "Name"), 3420, "DAO.Document", errorInfo: false);

            // Recreating Dm1 and refreshing produces a fresh valid Document while doc1 stays permanently 3420.
            Ok(Method(db, "Execute", "CREATE TABLE Dm1 (B TEXT(5))", 128));
            Fails(Get(doc1, "Name"), 3420, "DAO.Document", errorInfo: false);
            Ok(Method(docs, "Refresh"));
            DocumentObject doc2 = Object<DocumentObject>(docs, "Item", "Dm1");
            Assert.Equal("Dm1", Text(Get(doc2, "Name")));
            Assert.Equal(VarType.Date, Scalar(Get(doc2, "DateCreated")).Type);
            Fails(Get(doc1, "Name"), 3420, "DAO.Document", errorInfo: false);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }

        // 27023f7cfd.a1 calls 150-165: CreateTableDef("T") pre-Append DateCreated/LastUpdated -> 3219; post-Append valid Date.
        DatabaseObject dbEmpty = OpenFixture(EmptyAccdbFixture);
        try
        {
            NewTableDefObject draft = Recover<NewTableDefObject>(Ok(Method(dbEmpty, "CreateTableDef", "T")));
            Fails(Get(draft, "DateCreated"), 3219, "DAO.TableDef", errorInfo: false);
            Fails(Get(draft, "LastUpdated"), 3219, "DAO.TableDef", errorInfo: false);

            DispatchObject fld = Recover<DispatchObject>(Ok(Method(draft, "CreateField", "n", 4)));
            DispatchObject draftFields = Object<DispatchObject>(draft, "Fields");
            Ok(Method(draftFields, "Append", Hold(fld)));
            DefinitionCollection tds = Object<DefinitionCollection>(dbEmpty, "TableDefs");
            Ok(Method(tds, "Append", Hold(draft)));

            (VarType dcType, long dcBits) = Scalar(Get(draft, "DateCreated"));
            (VarType luType, long luBits) = Scalar(Get(draft, "LastUpdated"));
            Assert.Equal(VarType.Date, dcType);
            Assert.Equal(VarType.Date, luType);

            Ok(Method(tds, "Refresh"));
            TableDefObject persisted = Object<TableDefObject>(tds, "Item", "T");
            Assert.Equal((VarType.Date, dcBits), Scalar(Get(persisted, "DateCreated")));
            Assert.Equal((VarType.Date, luBits), Scalar(Get(persisted, "LastUpdated")));
        }
        finally
        {
            Ok(Method(dbEmpty, "Close"));
        }
    }

    [Fact]
    public void R_q68_querydef_property_inheritance_and_3251()
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 104-143):
        DatabaseObject db = CreateTempDb();
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(20))", 128));
            Ok(Method(db, "Execute", "CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, B TEXT(20))", 128));

            TableDefObject tdT = Object<TableDefObject>(Object<DefinitionCollection>(db, "TableDefs"), "Item", "T");
            PropertiesObject tProps = Object<PropertiesObject>(tdT, "Properties");
            PropertyObject descProp = Recover<PropertyObject>(Ok(Method(tdT, "CreateProperty", "Description", 10, "t desc")));
            Ok(Method(tProps, "Append", Hold(descProp)));
            PropertyObject custProp = Recover<PropertyObject>(Ok(Method(tdT, "CreateProperty", "CalcDbUnknown", 10, "uval")));
            Ok(Method(tProps, "Append", Hold(custProp)));

            QueryDefObject q1 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q1", "SELECT * FROM T")));
            PropertiesObject q1Props = Object<PropertiesObject>(q1, "Properties");
            Assert.Equal((VarType.I2, 16L), Scalar(Get(q1Props, "Count")));
            for (int i = 11; i <= 13; i++)
            {
                PropertyObject p = Object<PropertyObject>(q1Props, "Item", i);
                Fails(Get(p, "Value"), 3251, "DAO.QueryDef", errorInfo: false);
            }
            Assert.Equal("Description", Text(Get(Object<PropertyObject>(q1Props, "Item", 14), "Name")));
            Assert.Equal("t desc", Text(Get(Object<PropertyObject>(q1Props, "Item", 14), "Value")));
            Assert.Equal("CalcDbUnknown", Text(Get(Object<PropertyObject>(q1Props, "Item", 15), "Name")));
            Assert.Equal("uval", Text(Get(Object<PropertyObject>(q1Props, "Item", 15), "Value")));

            QueryDefObject q3 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q3", "SELECT T.ID, T.A, U.B FROM T INNER JOIN U ON T.ID = U.ID")));
            Assert.Equal((VarType.I2, 14L), Scalar(Get(Object<PropertiesObject>(q3, "Properties"), "Count")));

            QueryDefObject q6 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q6", "SELECT ID, A FROM T ORDER BY A")));
            Assert.Equal((VarType.I2, 16L), Scalar(Get(Object<PropertiesObject>(q6, "Properties"), "Count")));

            QueryDefObject q7 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q7", "SELECT DISTINCT A FROM T")));
            Assert.Equal((VarType.I2, 16L), Scalar(Get(Object<PropertiesObject>(q7, "Properties"), "Count")));

            QueryDefObject q8 = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q8", "SELECT COUNT(*) AS C FROM T")));
            Assert.Equal((VarType.I2, 16L), Scalar(Get(Object<PropertiesObject>(q8, "Properties"), "Count")));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void R_q68_big_dynaset_partial_population_percent_position_and_requery()
    {
        // evidence/r-q68-ready-gate/cursor-percent-partial-and-requery-accdb (0e40d843b2.a1 calls 15-46):
        DatabaseObject dbBig = OpenFixture(Q2CursorDaoMainFixture, readOnly: true);
        try
        {
            RecordsetObject bd = Recover<RecordsetObject>(Ok(Method(dbBig, "OpenRecordset", "Big", 2)));
            FieldObject id = Object<FieldObject>(Object<FieldsObject>(bd, "Fields"), "Item", "ID");
            Ok(Method(bd, "MoveNext"));
            Assert.Equal((VarType.I4, 501L), Scalar(Get(bd, "RecordCount")));
            Assert.Equal(0.1996008f, FloatScalar(Get(bd, "PercentPosition")), 4);

            Ok(Put(bd, "PercentPosition", 50));
            Assert.Equal((VarType.I4, 501L), Scalar(Get(bd, "RecordCount")));
            Assert.Equal((VarType.I4, 250L), Scalar(Get(bd, "AbsolutePosition")));
            Assert.Equal(49.9002f, FloatScalar(Get(bd, "PercentPosition")), 3);
            Assert.Equal((VarType.I4, 251L), Scalar(Get(id, "Value")));

            Ok(Put(bd, "PercentPosition", 99));
            Assert.Equal((VarType.I4, 501L), Scalar(Get(bd, "RecordCount")));
            Assert.Equal((VarType.I4, 495L), Scalar(Get(bd, "AbsolutePosition")));
            Assert.Equal(98.8024f, FloatScalar(Get(bd, "PercentPosition")), 3);
            Assert.Equal((VarType.I4, 496L), Scalar(Get(id, "Value")));

            Ok(Put(bd, "PercentPosition", 100));
            Assert.Equal((VarType.I4, 501L), Scalar(Get(bd, "RecordCount")));
            Assert.Equal((VarType.I4, 500L), Scalar(Get(bd, "AbsolutePosition")));
            Assert.Equal(99.8004f, FloatScalar(Get(bd, "PercentPosition")), 3);
            Assert.Equal((VarType.I4, 501L), Scalar(Get(id, "Value")));

            Ok(Method(bd, "MoveLast"));
            Assert.Equal((VarType.I4, 2048L), Scalar(Get(bd, "RecordCount")));
            Ok(Put(bd, "PercentPosition", 50));
            Assert.Equal((VarType.I4, 1024L), Scalar(Get(bd, "AbsolutePosition")));
            Assert.Equal(50.0f, FloatScalar(Get(bd, "PercentPosition")), 4);
            Assert.Equal((VarType.I4, 1025L), Scalar(Get(id, "Value")));
            Ok(Method(bd, "Close"));
        }
        finally
        {
            Ok(Method(dbBig, "Close"));
        }

        // 0e40d843b2.a1 calls 113-139: readOnly DB QP Requery(), Requery(Missing), Requery(Null|1|"QP") -> 3421.
        DatabaseObject dbc = OpenFixture(Cursor1bMainFixture, readOnly: true);
        try
        {
            QueryDefObject qd = Object<QueryDefObject>(Object<DefinitionCollection>(dbc, "QueryDefs"), "Item", "QP");
            ParameterObject pn = Object<ParameterObject>(Object<DefinitionCollection>(qd, "Parameters"), "Item", "pN");
            Ok(Put(pn, "Value", 30));
            SelectRecordsetObject crs = Recover<SelectRecordsetObject>(Ok(Method(qd, "OpenRecordset", 2)));
            Assert.Equal([3, 30, 4, 40, 5, 40, 6, 50, 7, 60, 8, 70], ReadIntGrid(Method(crs, "GetRows", 16)));

            Ok(Put(pn, "Value", 55));
            Ok(Method(crs, "Requery"));
            Assert.Equal([3, 30, 4, 40, 5, 40, 6, 50, 7, 60, 8, 70], ReadIntGrid(Method(crs, "GetRows", 16)));

            Ok(Put(pn, "Value", 15));
            Ok(Method(crs, "Requery", Missing));
            Assert.Equal([3, 30, 4, 40, 5, 40, 6, 50, 7, 60, 8, 70], ReadIntGrid(Method(crs, "GetRows", 16)));

            Fails(Method(crs, "Requery", DBNull.Value), 3421, "DAO.Recordset", errorInfo: false);
            Fails(Method(crs, "Requery", 1), 3421, "DAO.Recordset", errorInfo: false);
            Fails(Method(crs, "Requery", "QP"), 3421, "DAO.Recordset", errorInfo: false);
            Ok(Method(crs, "Close"));
        }
        finally
        {
            Ok(Method(dbc, "Close"));
        }

        // 0e40d843b2.a1 calls 140-162: QParam Requery(Null) -> 3421 preserves EOF -> GetRows -> 3021.
        DatabaseObject dbe = OpenFixture(Err1AccdbBaseFixture, readOnly: true);
        try
        {
            QueryDefObject qd = Object<QueryDefObject>(Object<DefinitionCollection>(dbe, "QueryDefs"), "Item", "QParam");
            ParameterObject pId = Object<ParameterObject>(Object<DefinitionCollection>(qd, "Parameters"), "Item", "pId");
            Ok(Put(pId, "Value", 2));
            SelectRecordsetObject ers = Recover<SelectRecordsetObject>(Ok(Method(qd, "OpenRecordset", 2)));
            Assert.Equal((VarType.Bool, 0xFFFFL), Scalar(Get(ers, "Restartable")));
            Assert.Equal(["2", "two"], ReadStringGrid(Method(ers, "GetRows", 8)));

            Ok(Put(pId, "Value", 3));
            Ok(Method(ers, "Requery"));
            Assert.Equal(["2", "two"], ReadStringGrid(Method(ers, "GetRows", 8)));

            Fails(Method(ers, "Requery", DBNull.Value), 3421, "DAO.Recordset", errorInfo: false);
            Fails(Method(ers, "GetRows", 8), 3021, "DAO.Recordset", errorInfo: false);
            Ok(Method(ers, "Close"));
        }
        finally
        {
            Ok(Method(dbe, "Close"));
        }

        // 0e40d843b2.a1 calls 164-199: Requery ignores QueryDef SQL and Parameter mutations on both Dynaset (2) and Snapshot (4).
        string reqPath = Path.Combine(Path.GetTempPath(), $"calcdb-w50-req-{Guid.NewGuid():N}.accdb");
        _files.Add(reqPath);
        DatabaseObject drq = CreateTempDbAt(reqPath);
        try
        {
            Ok(Method(drq, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", 128));
            for (int i = 1; i <= 5; i++)
            {
                Ok(Method(drq, "Execute", $"INSERT INTO T VALUES ({i}, {i * 10})", 128));
            }
            _ = Recover<QueryDefObject>(Ok(Method(drq, "CreateQueryDef", "QP", "PARAMETERS pV Long; SELECT ID, V FROM T WHERE V > [pV] ORDER BY ID;")));
        }
        finally
        {
            Ok(Method(drq, "Close"));
        }

        DatabaseObject drq2 = OpenPath(reqPath, readOnly: false);
        try
        {
            QueryDefObject rqd = Object<QueryDefObject>(Object<DefinitionCollection>(drq2, "QueryDefs"), "Item", "QP");
            ParameterObject rqp = Object<ParameterObject>(Object<DefinitionCollection>(rqd, "Parameters"), "Item", "pV");
            Ok(Put(rqp, "Value", 20));
            SelectRecordsetObject rrsd = Recover<SelectRecordsetObject>(Ok(Method(rqd, "OpenRecordset", 2)));
            SelectRecordsetObject rrss = Recover<SelectRecordsetObject>(Ok(Method(rqd, "OpenRecordset", 4)));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrsd, "GetRows", 8)));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrss, "GetRows", 8)));

            Ok(Put(rqp, "Value", 40));
            Ok(Method(rrsd, "Requery"));
            Ok(Method(rrss, "Requery"));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrsd, "GetRows", 8)));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrss, "GetRows", 8)));

            Ok(Put(rqd, "SQL", "PARAMETERS pV Long; SELECT ID, V FROM T WHERE V < [pV] ORDER BY ID;"));
            Ok(Method(rrsd, "Requery"));
            Ok(Method(rrss, "Requery"));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrsd, "GetRows", 8)));
            Assert.Equal([3, 30, 4, 40, 5, 50], ReadIntGrid(Method(rrss, "GetRows", 8)));

            Ok(Method(rrsd, "Close"));
            Ok(Method(rrss, "Close"));
        }
        finally
        {
            Ok(Method(drq2, "Close"));
        }
    }

    [Fact]
    public void R_q68_keyless_linked_table_and_pre_refreshlink_schema()
    {
        // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1 calls 130-219):
        string srcPath = Path.Combine(Path.GetTempPath(), $"calcdb-w50-lsrc-{Guid.NewGuid():N}.accdb");
        string hostPath = Path.Combine(Path.GetTempPath(), $"calcdb-w50-lhost-{Guid.NewGuid():N}.accdb");
        _files.Add(srcPath);
        _files.Add(hostPath);

        DatabaseObject ds = CreateTempDbAt(srcPath);
        try
        {
            Ok(Method(ds, "Execute", "CREATE TABLE ND (A LONG, B TEXT(10))", 128));
            Ok(Method(ds, "Execute", "INSERT INTO ND VALUES (1, 'x')", 128));
            Ok(Method(ds, "Execute", "INSERT INTO ND VALUES (2, 'y')", 128));
            Ok(Method(ds, "Execute", "INSERT INTO ND VALUES (2, 'y')", 128));
            Ok(Method(ds, "Execute", "INSERT INTO ND VALUES (2, 'z')", 128));
            Ok(Method(ds, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, N TEXT(20), V TEXT(20))", 128));
            Ok(Method(ds, "Execute", "INSERT INTO SRC VALUES (1, 'n1', 'v1')", 128));
            Ok(Method(ds, "Execute", "INSERT INTO SRC VALUES (2, 'n2', 'v2')", 128));
        }
        finally
        {
            Ok(Method(ds, "Close"));
        }

        DatabaseObject dhst = CreateTempDbAt(hostPath);
        try
        {
            NewTableDefObject lk1 = Recover<NewTableDefObject>(Ok(Method(dhst, "CreateTableDef", "LK_ND", 0, "ND", $";DATABASE={srcPath}")));
            DefinitionCollection htds = Object<DefinitionCollection>(dhst, "TableDefs");
            Ok(Method(htds, "Append", Hold(lk1)));
            NewTableDefObject lk2 = Recover<NewTableDefObject>(Ok(Method(dhst, "CreateTableDef", "LK_SC", 0, "SRC", $";DATABASE={srcPath}")));
            Ok(Method(htds, "Append", Hold(lk2)));
        }
        finally
        {
            Ok(Method(dhst, "Close"));
        }

        DatabaseObject dhst2 = OpenPath(hostPath, readOnly: false);
        try
        {
            TableDefObject ndTd = Object<TableDefObject>(Object<DefinitionCollection>(dhst2, "TableDefs"), "Item", "LK_ND");
            Assert.Equal((VarType.Bool, 0L), Scalar(Get(ndTd, "Updatable")));
            Assert.Equal((VarType.I2, 0L), Scalar(Get(Object<DefinitionCollection>(ndTd, "Indexes"), "Count")));

            RecordsetObject rnd = Recover<RecordsetObject>(Ok(Method(dhst2, "OpenRecordset", "LK_ND", 2)));
            Ok(Method(rnd, "MoveNext"));
            Ok(Method(rnd, "MoveNext"));
            Ok(Method(rnd, "Edit"));
            FieldObject fb = Object<FieldObject>(Object<FieldsObject>(rnd, "Fields"), "Item", "B");
            Ok(Put(fb, "Value", "Y2"));
            Ok(Method(rnd, "Update"));
            Ok(Method(rnd, "MoveNext"));
            Ok(Method(rnd, "Delete"));
            Ok(Method(rnd, "Close"));

            Ok(Method(dhst2, "Execute", "UPDATE LK_ND SET B = 'u' WHERE A = 2", 128));
            Assert.Equal((VarType.I4, 2L), Scalar(Get(dhst2, "RecordsAffected")));
        }
        finally
        {
            Ok(Method(dhst2, "Close"));
        }

        DatabaseObject ds2 = OpenPath(srcPath, readOnly: false);
        try
        {
            SelectRecordsetObject rndr = Recover<SelectRecordsetObject>(Ok(Method(ds2, "OpenRecordset", "SELECT A, B FROM ND ORDER BY A, B", 4)));
            Assert.Equal(["1", "x", "2", "u", "2", "u"], ReadStringGrid(Method(rndr, "GetRows", 8)));
            Ok(Method(rndr, "Close"));

            Ok(Method(ds2, "Execute", "ALTER TABLE SRC ADD COLUMN X TEXT(10)", 128));
            Ok(Method(ds2, "Execute", "ALTER TABLE SRC DROP COLUMN N", 128));
            Ok(Method(ds2, "Execute", "UPDATE SRC SET X = 'x' & ID", 128));
        }
        finally
        {
            Ok(Method(ds2, "Close"));
        }

        DatabaseObject dhst3 = OpenPath(hostPath, readOnly: false);
        try
        {
            DefinitionCollection h3tds = Object<DefinitionCollection>(dhst3, "TableDefs");
            TableDefObject h3sc = Object<TableDefObject>(h3tds, "Item", "LK_SC");
            DispatchObject h3f1 = Object<DispatchObject>(h3sc, "Fields");
            Assert.Equal((VarType.I2, 3L), Scalar(Get(h3f1, "Count")));
            Assert.Equal("ID", Text(Get(Object<DispatchObject>(h3f1, "Item", 0), "Name")));
            Assert.Equal("V", Text(Get(Object<DispatchObject>(h3f1, "Item", 1), "Name")));
            Assert.Equal("X", Text(Get(Object<DispatchObject>(h3f1, "Item", 2), "Name")));

            SelectRecordsetObject rscb = Recover<SelectRecordsetObject>(Ok(Method(dhst3, "OpenRecordset", "SELECT * FROM LK_SC ORDER BY ID", 4)));
            Assert.Equal(["1", "v1", "x1", "2", "v2", "x2"], ReadStringGrid(Method(rscb, "GetRows", 8)));
            Ok(Method(rscb, "Close"));

            Ok(Method(h3sc, "RefreshLink"));
            Ok(Method(h3tds, "Refresh"));
            DispatchObject h3f2 = Object<DispatchObject>(h3sc, "Fields");
            Assert.Equal((VarType.I2, 3L), Scalar(Get(h3f2, "Count")));
            Assert.Equal("ID", Text(Get(Object<DispatchObject>(h3f2, "Item", 0), "Name")));
            Assert.Equal("V", Text(Get(Object<DispatchObject>(h3f2, "Item", 1), "Name")));
            Assert.Equal("X", Text(Get(Object<DispatchObject>(h3f2, "Item", 2), "Name")));
        }
        finally
        {
            Ok(Method(dhst3, "Close"));
        }
    }

    [Fact]
    public void R_q68_calculated_columns_and_check_fail_on_error()
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 161-214):
        DatabaseObject dcm = CreateTempDb();
        try
        {
            NewTableDefObject ctl = Recover<NewTableDefObject>(Ok(Method(dcm, "CreateTableDef", "CTLong")));
            DispatchObject ctlf = Object<DispatchObject>(ctl, "Fields");
            Ok(Method(ctlf, "Append", Hold(Recover<DispatchObject>(Ok(Method(ctl, "CreateField", "ID", 4))))));
            Ok(Method(ctlf, "Append", Hold(Recover<DispatchObject>(Ok(Method(ctl, "CreateField", "A", 4))))));
            DispatchObject ctlc = Recover<DispatchObject>(Ok(Method(ctl, "CreateField", "C", 4)));
            Ok(Put(ctlc, "Expression", "[A] * 1000"));
            Ok(Method(ctlf, "Append", Hold(ctlc)));
            DefinitionCollection tds = Object<DefinitionCollection>(dcm, "TableDefs");
            Ok(Method(tds, "Append", Hold(ctl)));

            NewTableDefObject ctd = Recover<NewTableDefObject>(Ok(Method(dcm, "CreateTableDef", "CTDec")));
            DispatchObject ctdf = Object<DispatchObject>(ctd, "Fields");
            Ok(Method(ctdf, "Append", Hold(Recover<DispatchObject>(Ok(Method(ctd, "CreateField", "ID", 4))))));
            Ok(Method(ctdf, "Append", Hold(Recover<DispatchObject>(Ok(Method(ctd, "CreateField", "A", 4))))));
            DispatchObject ctdc = Recover<DispatchObject>(Ok(Method(ctd, "CreateField", "C", 20)));
            Ok(Put(ctdc, "Expression", "[A] * 100000000000000"));
            Ok(Method(ctdf, "Append", Hold(ctdc)));
            Ok(Method(tds, "Append", Hold(ctd)));

            Ok(Method(dcm, "Execute", "INSERT INTO CTLong (ID, A) VALUES (1, 1)", 128));
            SelectRecordsetObject rcl = Recover<SelectRecordsetObject>(Ok(Method(dcm, "OpenRecordset", "SELECT ID, A, C FROM CTLong ORDER BY ID", 4)));
            Assert.Equal([1, 1, 1000], ReadIntGrid(Method(rcl, "GetRows", 8)));
            Ok(Method(rcl, "Close"));

            // Verify CTDec [A] * 100000000000000 returns exact 96-bit VT_DECIMAL (4081d67d77.a1 calls 207-210).
            Ok(Method(dcm, "Execute", "INSERT INTO CTDec (ID, A) VALUES (1, 2147483647)", 128));
            Ok(Method(dcm, "Execute", "INSERT INTO CTDec (ID, A) VALUES (2, -2147483647)", 128));
            SelectRecordsetObject rcd = Recover<SelectRecordsetObject>(Ok(Method(dcm, "OpenRecordset", "SELECT ID, A, C FROM CTDec ORDER BY ID", 4)));
            Assert.Equal(["1", "2147483647", "214748364700000000000000", "2", "-2147483647", "-214748364700000000000000"], ReadStringGrid(Method(rcd, "GetRows", 8)));
            Ok(Method(rcd, "Close"));
        }
        finally
        {
            Ok(Method(dcm, "Close"));
        }

        // Verify CHECK 3317 under dbFailOnError=128 vs partial Options=0 (4081d67d77.a1 calls 147-152).
        DatabaseObject dc = CreateTempDb();
        try
        {
            Ok(Method(dc, "Execute", "CREATE TABLE Ck (ID LONG CONSTRAINT PK_Ck PRIMARY KEY, V LONG)", 128));
            ActionOutcome addCheck = ActionExecutor.Execute(
                "ALTER TABLE Ck ADD CONSTRAINT CHK_V CHECK (V > 0)",
                dc.Sql,
                128,
                null,
                ActionErrorSource.Ado);
            Assert.True(addCheck.Succeeded, addCheck.Failure?.Message);
            Ok(Method(dc, "Execute", "CREATE TABLE CkSrc (ID LONG CONSTRAINT PK_CkS PRIMARY KEY, V LONG)", 128));
            Ok(Method(dc, "Execute", "INSERT INTO CkSrc VALUES (1, 10)", 128));
            Ok(Method(dc, "Execute", "INSERT INTO CkSrc VALUES (2, -5)", 128));
            Ok(Method(dc, "Execute", "INSERT INTO CkSrc VALUES (3, 30)", 128));
        }
        finally
        {
            Ok(Method(dc, "Close"));
        }

        string chkPath = _files[^1];
        string chkNoFailPath = Path.Combine(Path.GetTempPath(), $"calcdb-w50-cknofail-{Guid.NewGuid():N}.accdb");
        File.Copy(chkPath, chkNoFailPath, overwrite: true);
        _files.Add(chkNoFailPath);

        DatabaseObject dbChk = OpenPath(chkPath, readOnly: false);
        try
        {
            Fails(Method(dbChk, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", 128), 3317, "DAO.Database", errorInfo: false);
            Assert.Equal((VarType.I4, 0L), Scalar(Get(dbChk, "RecordsAffected")));
        }
        finally
        {
            Ok(Method(dbChk, "Close"));
        }

        DatabaseObject dbNoFail = OpenPath(chkNoFailPath, readOnly: false);
        try
        {
            Ok(Method(dbNoFail, "Execute", "INSERT INTO Ck (ID, V) SELECT ID, V FROM CkSrc ORDER BY ID", 0));
            Assert.Equal((VarType.I4, 2L), Scalar(Get(dbNoFail, "RecordsAffected")));
        }
        finally
        {
            Ok(Method(dbNoFail, "Close"));
        }
    }

    private DatabaseObject OpenFixture(string sha, bool readOnly = false)
    {
        string ext = ".accdb";
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w50-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha));
        _files.Add(path);
        return OpenPath(path, readOnly);
    }

    private DatabaseObject OpenPath(string path, bool readOnly) =>
        Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));

    private DatabaseObject CreateTempDb()
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w50-new-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        return CreateTempDbAt(path);
    }

    private DatabaseObject CreateTempDbAt(string path) =>
        Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.CreateDatabase([Arg(path), Arg(";LANGID=0x0409;CP=1252;COUNTRY=0"), Arg(128)])));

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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.ToString());
        _held.Add(result.Scalar.Pointer);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _ptrs[obj] = result.Scalar.Pointer;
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
                        VarType.Decimal => new decimal(
                            (int)(uint)cell.Int64,
                            (int)((ulong)cell.Int64 >> 32),
                            (int)((uint)cell.Reserved2 | ((uint)cell.Reserved3 << 16)),
                            (cell.Reserved1 >> 8) >= 0x80,
                            (byte)cell.Reserved1),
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
