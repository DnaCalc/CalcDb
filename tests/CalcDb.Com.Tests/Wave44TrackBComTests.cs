using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 44 Track B COM/DAO/ADO parity tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb</c> (<c>083e1da065.a1</c>):
/// <c>QueryDef.SQL</c> rewrites between <c>SELECT</c>, <c>UNION</c>, <c>UNION ALL</c>, and <c>DELETE</c>,
/// <c>QueryDef.Fields</c> refresh, and multi-term <c>ORDER BY</c> + <c>UNION ... ORDER BY</c>.</item>
/// <item><c>evidence/r-q62-ready-gate/dao-rich-tables-and-mdb-props-gaps</c> (<c>1a9bbcc9f3.a1</c>):
/// <c>q62-props.accdb</c>, <c>q62-rich.accdb</c>, <c>q62-mdb-props.mdb</c>, <c>q62-mdb-qd-prop.mdb</c>,
/// and <c>q62-rich.mdb</c> end-to-end via COM/DAO.</item>
/// <item><c>calc-recompute-accdb</c> #207, <c>calc-types-accdb</c> #487, and
/// <c>evidence/r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb</c> (<c>dcc762e017.a1</c>) Jet 4 MDB
/// cross-session ADO-to-DAO DDL integration.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave44TrackBComTests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string Cat1BBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3"; // r-cat-1b-base.accdb
    private const string Cat1EmptyMdb = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";   // r-cat-1-mdb-empty.mdb
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_4200 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD04_4200 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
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
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            string ldb = Path.ChangeExtension(path, ".ldb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
            try { if (File.Exists(ldb)) { File.Delete(ldb); } } catch { }
        }
    }

    [Fact]
    public void R_q62_querydef_union_rewrite_and_orderby_via_dao()
    {
        // Replays evidence/r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1).
        string path = CopyFixture(Cat1BBaseAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        DispatchObject qr = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QRew", "SELECT ID, A FROM T;")));
        Ok(Put(qr, "SQL", "SELECT ID, A FROM T UNION SELECT ID, A FROM W;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(qr, "Type"))));
        Assert.Equal("SELECT ID, A FROM T UNION SELECT ID, A FROM W;", TextValue(Ok(Get(qr, "SQL"))));
        Assert.True(BoolValue(Ok(Get(qr, "ReturnsRecords"))));
        Assert.True(BoolValue(Ok(Get(qr, "Updatable"))));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Get(qr, "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(f1, "Count"))));
        Assert.Equal(("ID", (short)4, 4), (TextValue(Ok(Get(Item(f1, 0), "Name"))), Int16Value(Ok(Get(Item(f1, 0), "Type"))), Int32Value(Ok(Get(Item(f1, 0), "Size")))));
        Assert.Equal(("A", (short)10, 255), (TextValue(Ok(Get(Item(f1, 1), "Name"))), Int16Value(Ok(Get(Item(f1, 1), "Type"))), Int32Value(Ok(Get(Item(f1, 1), "Size")))));

        Ok(Put(qr, "SQL", "SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(qr, "Type"))));
        Assert.Equal("SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W;", TextValue(Ok(Get(qr, "SQL"))));
        Assert.Equal((short)2, Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(qr, "Fields"))), "Count"))));

        Ok(Put(qr, "SQL", "SELECT ID, A, B * 2 AS Twice FROM T WHERE B > 5 ORDER BY ID;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(qr, "Type"))));
        DispatchObject f3 = Recover<DispatchObject>(Ok(Get(qr, "Fields")));
        Assert.Equal((short)3, Int16Value(Ok(Get(f3, "Count"))));
        Assert.Equal(("ID", (short)4, 4), (TextValue(Ok(Get(Item(f3, 0), "Name"))), Int16Value(Ok(Get(Item(f3, 0), "Type"))), Int32Value(Ok(Get(Item(f3, 0), "Size")))));
        Assert.Equal(("A", (short)10, 20), (TextValue(Ok(Get(Item(f3, 1), "Name"))), Int16Value(Ok(Get(Item(f3, 1), "Type"))), Int32Value(Ok(Get(Item(f3, 1), "Size")))));
        Assert.Equal(("Twice", (short)4, 4), (TextValue(Ok(Get(Item(f3, 2), "Name"))), Int16Value(Ok(Get(Item(f3, 2), "Type"))), Int32Value(Ok(Get(Item(f3, 2), "Size")))));

        DispatchObject qu = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QUnionInit", "SELECT ID, A FROM T UNION SELECT ID, A FROM W;")));
        Ok(Put(qu, "SQL", "DELETE FROM W WHERE ID > 100;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(qu, "Type"))));
        Assert.True(BoolValue(Ok(Get(qu, "ReturnsRecords"))));
        Ok(Put(qu, "SQL", "SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W ORDER BY A DESC, ID ASC;"));
        Assert.Equal((short)0, Int16Value(Ok(Get(qu, "Type"))));

        _ = Ok(Method(db, "CreateQueryDef", "QOrd1D", "SELECT ID, A FROM T ORDER BY A DESC;"));
        DispatchObject qoa = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QOrdA", "PARAMETERS p1 Long, p2 Text ( 10 ); SELECT A, B FROM T WHERE B = p1 AND A = p2 ORDER BY A, B;")));
        DispatchObject qoap = Recover<DispatchObject>(Ok(Get(qoa, "Parameters")));
        Assert.Equal((short)2, Int16Value(Ok(Get(qoap, "Count"))));
        Assert.Equal("p1", TextValue(Ok(Get(Item(qoap, 0), "Name"))));
        Assert.Equal((short)4, Int16Value(Ok(Get(Item(qoap, 0), "Type"))));
        Assert.Equal("p2", TextValue(Ok(Get(Item(qoap, 1), "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(Item(qoap, 1), "Type"))));

        _ = Ok(Method(db, "CreateQueryDef", "QOrdB", "PARAMETERS p2 Text ( 10 ), p1 Long; SELECT B, A FROM T WHERE B = p1 AND A = p2 ORDER BY B, A;"));
        _ = Ok(Method(db, "CreateQueryDef", "QOrdAD", "SELECT A, B FROM T ORDER BY A ASC, B DESC;"));
        _ = Ok(Method(db, "CreateQueryDef", "QOrdDD", "SELECT A, B FROM T ORDER BY A DESC, B DESC;"));
        _ = Ok(Method(db, "CreateQueryDef", "QOrd3", "SELECT ID, A, B FROM T ORDER BY A ASC, B DESC, ID ASC;"));
        _ = Ok(Method(db, "CreateQueryDef", "QUnionOrd", "SELECT ID, A FROM T UNION SELECT ID, A FROM W ORDER BY A DESC, ID ASC;"));
        Ok(Method(db, "Close"));

        DatabaseObject dbRo = OpenDaoPath(path, readOnly: true);
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(dbRo, "QueryDefs")));
        Assert.Equal((short)9, Int16Value(Ok(Get(qdfs, "Count"))));
        (string Name, short ExpectedType, string ExpectedSql)[] reopened =
        [
            ("QOrd1D", 0, "SELECT ID, A\r\nFROM T\r\nORDER BY A DESC;\r\n"),
            ("QOrd3", 0, "SELECT ID, A, B\r\nFROM T\r\nORDER BY A, B DESC , ID;\r\n"),
            ("QOrdA", 0, "PARAMETERS p1 Long, p2 Text ( 10 );\r\nSELECT A, B\r\nFROM T\r\nWHERE B = p1 AND A = p2\r\nORDER BY A, B;\r\n"),
            ("QOrdAD", 0, "SELECT A, B\r\nFROM T\r\nORDER BY A, B DESC;\r\n"),
            ("QOrdB", 0, "PARAMETERS p2 Text ( 10 ), p1 Long;\r\nSELECT B, A\r\nFROM T\r\nWHERE B = p1 AND A = p2\r\nORDER BY B, A;\r\n"),
            ("QOrdDD", 0, "SELECT A, B\r\nFROM T\r\nORDER BY A DESC , B DESC;\r\n"),
            ("QRew", 0, "SELECT ID, A, B * 2 AS Twice\r\nFROM T\r\nWHERE B > 5\r\nORDER BY ID;\r\n"),
            ("QUnionInit", 128, "SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n"),
            ("QUnionOrd", 128, "SELECT ID, A FROM T UNION SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n"),
        ];
        for (int i = 0; i < reopened.Length; i++)
        {
            DispatchObject qdi = Item(qdfs, i);
            Assert.Equal(reopened[i].Name, TextValue(Ok(Get(qdi, "Name"))));
            Assert.Equal(reopened[i].ExpectedType, Int16Value(Ok(Get(qdi, "Type"))));
            Assert.Equal(reopened[i].ExpectedSql, TextValue(Ok(Get(qdi, "SQL"))));
        }
        Ok(Method(dbRo, "Close"));
    }

    [Fact]
    public void R_q62_dao_rich_tables_and_mdb_props_end_to_end()
    {
        // Replays all 5 databases of evidence/r-q62-ready-gate/dao-rich-tables-and-mdb-props-gaps (1a9bbcc9f3.a1).
        DBEngineObject eng = OpenEngine();

        // 1. q62-props.accdb
        string p1 = NewTempPath(".accdb");
        DatabaseObject d1Init = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", p1, DbLangGeneral, 128)));
        Ok(Method(d1Init, "Close"));
        DatabaseObject db1 = OpenDaoPath(p1, readOnly: false);

        DispatchObject tp = Recover<DispatchObject>(Ok(Method(db1, "CreateTableDef", "TP")));
        DispatchObject tpf = Recover<DispatchObject>(Ok(Get(tp, "Fields")));
        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "ID", 4)));
        Ok(Put(f1, "Attributes", 16));
        Ok(Method(tpf, "Append", f1));

        void AddFieldProp(string name, int type, int? size, string prop, object val)
        {
            DispatchObject fld = size is int s
                ? Recover<DispatchObject>(Ok(Method(tp, "CreateField", name, type, s)))
                : Recover<DispatchObject>(Ok(Method(tp, "CreateField", name, type)));
            Ok(Put(fld, prop, val));
            Ok(Method(tpf, "Append", fld));
        }

        AddFieldProp("TxtDef", 10, 20, "DefaultValue", "\"abc\"");
        AddFieldProp("NumDef", 4, null, "DefaultValue", "5");
        AddFieldProp("Req", 10, 10, "Required", true);
        AddFieldProp("ZlOn", 10, 10, "AllowZeroLength", true);
        AddFieldProp("ZlOff", 10, 10, "AllowZeroLength", false);

        DispatchObject f7 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "Qty", 4)));
        Ok(Put(f7, "ValidationRule", "> 0"));
        Ok(Put(f7, "ValidationText", "Qty must be positive"));
        Ok(Method(tpf, "Append", f7));

        Ok(Method(tpf, "Append", Recover<DispatchObject>(Ok(Method(tp, "CreateField", "Fmt", 10, 10)))));
        AddFieldProp("Memo1", 12, null, "AllowZeroLength", true);
        AddFieldProp("DateF", 8, null, "DefaultValue", "Date()");
        Ok(Method(tpf, "Append", Recover<DispatchObject>(Ok(Method(tp, "CreateField", "BoolF", 1)))));

        Ok(Method(Recover<DispatchObject>(Ok(Get(db1, "TableDefs"))), "Append", tp));
        Ok(Put(tp, "ValidationRule", "[Qty] < 1000"));
        Ok(Put(tp, "ValidationText", "Qty too large"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tp, "Properties"))), "Append",
            Recover<DispatchObject>(Ok(Method(tp, "CreateProperty", "Description", 10, "TP table description")))));

        DispatchObject ffmt = Item(tpf, "Fmt");
        DispatchObject fpc = Recover<DispatchObject>(Ok(Get(ffmt, "Properties")));
        foreach ((string k, string v) in new[] { ("Caption", "Format column"), ("Format", ">"), ("InputMask", "LLL000"), ("Description", "fmt desc") })
        {
            Ok(Method(fpc, "Append", Recover<DispatchObject>(Ok(Method(ffmt, "CreateProperty", k, 10, v)))));
        }
        DispatchObject fbool = Item(tpf, "BoolF");
        Ok(Method(Recover<DispatchObject>(Ok(Get(fbool, "Properties"))), "Append",
            Recover<DispatchObject>(Ok(Method(fbool, "CreateProperty", "Format", 10, "Yes/No")))));
        Ok(Method(db1, "Close"));

        // 2 & 5. q62-rich.accdb and q62-rich.mdb
        foreach ((int option, string ext, bool addDecimalField) in new[] { (128, ".accdb", true), (64, ".mdb", false) })
        {
            string richPath = NewTempPath(ext);
            DatabaseObject dInit = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", richPath, DbLangGeneral, option)));
            Ok(Method(dInit, "Close"));
            DatabaseObject dRich = OpenDaoPath(richPath, readOnly: false);

            Ok(Method(dRich, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, [Name] TEXT(30) NOT NULL, Qty LONG, [Value] DOUBLE)"));
            Ok(Method(dRich, "Execute", "CREATE UNIQUE INDEX UX_Parent_Name ON Parent ([Name])"));
            Ok(Method(dRich, "Execute", "CREATE INDEX IX_Parent_QtyDesc ON Parent (Qty DESC, [Value] ASC)"));
            Ok(Method(dRich, "Execute", "CREATE INDEX IX_Parent_Ignore ON Parent ([Value]) WITH IGNORE NULL"));
            Ok(Method(dRich, "Execute", "CREATE INDEX IX_Parent_Required ON Parent (Qty) WITH DISALLOW NULL"));
            Ok(Method(dRich, "Execute", "INSERT INTO Parent VALUES (1, 'one', 10, 1.5)"));
            Ok(Method(dRich, "Execute", "CREATE TABLE Child (CID COUNTER CONSTRAINT PK_Child PRIMARY KEY, PID LONG, [Text] TEXT(10))"));
            Ok(Method(dRich, "Execute", "INSERT INTO Child (PID, [Text]) VALUES (1, 'a')"));
            Ok(Method(dRich, "Execute", "CREATE TABLE Typed (K COUNTER CONSTRAINT PK_Typed PRIMARY KEY, TText TEXT(25), TMemo MEMO, TByte BYTE, TInt SHORT, TLong LONG, TSingle SINGLE, TDouble DOUBLE, TCur CURRENCY, TDate DATETIME, TBool YESNO, TOle LONGBINARY, TGuid GUID)"));
            Ok(Method(dRich, "Execute", "INSERT INTO Typed (TText, TMemo, TByte, TInt, TLong, TSingle, TDouble, TCur, TDate, TBool) VALUES ('t', 'm', 7, -3, 70000, 1.5, 2.25, 3.75, #01/02/2026#, True)"));

            DispatchObject tds = Recover<DispatchObject>(Ok(Get(dRich, "TableDefs")));
            Ok(Method(tds, "Refresh"));
            DispatchObject typedTd = Item(tds, "Typed");
            DispatchObject typedFields = Recover<DispatchObject>(Ok(Get(typedTd, "Fields")));
            if (addDecimalField)
            {
                Ok(Method(typedFields, "Append", Recover<DispatchObject>(Ok(Method(typedTd, "CreateField", "TDec", 20)))));
            }

            DispatchObject rel = Recover<DispatchObject>(Ok(Method(dRich, "CreateRelation", "RelMain", "Parent", "Child", 256)));
            DispatchObject relFld = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
            Ok(Put(relFld, "ForeignName", "PID"));
            Ok(Method(Recover<DispatchObject>(Ok(Get(rel, "Fields"))), "Append", relFld));
            Ok(Method(Recover<DispatchObject>(Ok(Get(dRich, "Relations"))), "Append", rel));

            DispatchObject fa = Item(typedFields, "TText");
            Ok(Put(fa, "AllowZeroLength", true));
            Ok(Put(fa, "DefaultValue", "\"dflt\""));
            DispatchObject fb = Item(typedFields, "TLong");
            Ok(Put(fb, "Required", true));
            DispatchObject fc = Item(typedFields, "TInt");
            Ok(Put(fc, "ValidationRule", ">= -10"));
            Ok(Put(fc, "ValidationText", "TInt must be at least -10"));
            DispatchObject fd = Item(typedFields, "TDouble");
            Ok(Put(fd, "DefaultValue", "1.5"));

            DispatchObject dbProps = Recover<DispatchObject>(Ok(Get(dRich, "Properties")));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPText", 10, "alpha")))));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPLong", 4, 42)))));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPBool", 1, true)))));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPDate", 8, DateVariant(46024.0))))));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPDouble", 7, 2.5)))));
            Ok(Method(dbProps, "Append", Recover<DispatchObject>(Ok(Method(dRich, "CreateProperty", "UPMemo", 12, "memo text")))));

            DispatchObject par = Item(tds, "Parent");
            Ok(Method(Recover<DispatchObject>(Ok(Get(par, "Properties"))), "Append",
                Recover<DispatchObject>(Ok(Method(par, "CreateProperty", "Description", 10, "parent table")))));
            DispatchObject parName = Item(Recover<DispatchObject>(Ok(Get(par, "Fields"))), "Name");
            Ok(Method(Recover<DispatchObject>(Ok(Get(parName, "Properties"))), "Append",
                Recover<DispatchObject>(Ok(Method(parName, "CreateProperty", "Description", 10, "name column")))));
            Ok(Method(dRich, "Close"));
        }

        // 3. q62-mdb-props.mdb
        string p3 = NewTempPath(".mdb");
        DatabaseObject d3Init = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", p3, DbLangGeneral, 64)));
        Ok(Method(d3Init, "Close"));
        DatabaseObject db3 = OpenDaoPath(p3, readOnly: false);
        Ok(Method(db3, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db3, "Properties"))), "Append",
            Recover<DispatchObject>(Ok(Method(db3, "CreateProperty", "CalcDbProbe", 10, "value of a user property")))));
        DispatchObject tds3 = Recover<DispatchObject>(Ok(Get(db3, "TableDefs")));
        Ok(Method(tds3, "Refresh"));
        DispatchObject td3 = Item(tds3, "T");
        Ok(Method(Recover<DispatchObject>(Ok(Get(td3, "Properties"))), "Append",
            Recover<DispatchObject>(Ok(Method(td3, "CreateProperty", "Description", 10, "table description")))));
        Ok(Method(db3, "Close"));

        // 4. q62-mdb-qd-prop.mdb
        string p4 = NewTempPath(".mdb");
        DatabaseObject d4Init = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", p4, DbLangGeneral, 64)));
        Ok(Method(d4Init, "Close"));
        DatabaseObject db4 = OpenDaoPath(p4, readOnly: false);
        Ok(Method(db4, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20), N LONG)", 128));
        _ = Ok(Method(db4, "CreateQueryDef", "QSel", "SELECT ID, V FROM T ORDER BY ID;"));
        _ = Ok(Method(db4, "CreateQueryDef", "QParam", "PARAMETERS pId Long; SELECT ID, V FROM T WHERE ID = pId;"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db4, "Properties"))), "Append",
            Recover<DispatchObject>(Ok(Method(db4, "CreateProperty", "CalcDbProbe", 10, "user property")))));
        Ok(Method(db4, "Close"));
    }

    [Fact]
    public void Calc_recompute_207_rename_after_drop_and_calc_types_487_dateadd_3859()
    {
        // 1. calc-recompute-accdb call #207: CD2.Fields("A").Name = "A2" after ALTER TABLE CD DROP COLUMN A.
        DBEngineObject eng = OpenEngine();
        string recomputePath = NewTempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", recomputePath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(db);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        foreach (string t in new[] { "CD", "CD2" })
        {
            DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", t)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)))));
            Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)))));
            Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "B", 10, 20)))));
            DispatchObject fc = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", 10, 255)));
            Ok(Put(fc, "Expression", "[B] & \"-calc\""));
            Ok(Method(flds, "Append", fc));
            DispatchObject fn = Recover<DispatchObject>(Ok(Method(td, "CreateField", "N", 4)));
            Ok(Put(fn, "Expression", "[A] * 2"));
            Ok(Method(flds, "Append", fn));
            Ok(Method(tds, "Append", td));
            Ok(Method(db, "Execute", $"INSERT INTO {t} (ID, A, B) VALUES (1, 5, 'x')", 128));
        }

        Ok(Method(db, "Execute", "UPDATE CD SET A = 6 WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE CD SET B = 'y' WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE CD SET B = Null WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE CD SET A = Null WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "UPDATE CD SET A = 7 WHERE ID = 1", 128));
        Ok(Method(db, "Execute", "ALTER TABLE CD DROP COLUMN A", 128));

        DispatchObject cd2 = Item(tds, "CD2");
        DispatchObject cd2Fields = Recover<DispatchObject>(Ok(Get(cd2, "Fields")));
        Ok(Method(cd2Fields, "Refresh"));
        DispatchObject cd2A = Item(cd2Fields, "A");
        Ok(Put(cd2A, "Name", "A2"));
        Failure staleCalc = Fail(Method(db, "OpenRecordset", "SELECT * FROM CD2 ORDER BY ID", 4));
        Assert.Equal(FailureKind.Dao, staleCalc.Kind);
        Assert.Equal(3883, staleCalc.Number);
        Ok(Method(db, "Close"));

        // 2. calc-types-accdb call #487 & r-q64 calc-excl-multiprefix-rollback-accdb (1850163806.a1 calls 117-138):
        // 2-field prefix [ID, A] whose LvProp spills > 64 bytes to external LVAL in an exclusive session rolls back
        // on 3859 and surfaces DAO 3859 ("DAO.TableDef", "The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column."),
        // leaving CTDate absent (subsequent INSERT fails 3192).
        string typesPath = NewTempPath(".accdb");
        DatabaseObject dbTypes = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", typesPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        _databases.Add(dbTypes);
        DispatchObject tdsTypes = Recover<DispatchObject>(Ok(Get(dbTypes, "TableDefs")));
        (string Name, int Type, int Size, string Expr)[] specs =
        [
            ("Bool", 1, 0, "[A] > 3"),
            ("Byte", 2, 0, "[A]"),
            ("Int", 3, 0, "[A] * 2"),
            ("Long", 4, 0, "[A] * 100000"),
            ("Cur", 5, 0, "[A] * 1.5"),
            ("Sgl", 6, 0, "[A] / 3"),
            ("Dbl", 7, 0, "[A] / 3"),
            ("Date", 8, 0, "DateAdd('d', [A], #1/1/2000#)"),
        ];
        foreach ((string name, int type, int size, string expr) in specs)
        {
            string t = "CT" + name;
            DispatchObject td = Recover<DispatchObject>(Ok(Method(dbTypes, "CreateTableDef", t)));
            DispatchObject fl = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            Ok(Method(fl, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)))));
            Ok(Method(fl, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)))));
            DispatchObject fc = size > 0
                ? Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", type, size)))
                : Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", type)));
            Ok(Put(fc, "Expression", expr));
            Ok(Method(fl, "Append", fc));
            CallResult appendRes = Method(tdsTypes, "Append", td);
            if (name == "Date")
            {
                Failure f = Fail(appendRes);
                Assert.Equal(FailureKind.Dao, f.Kind);
                Assert.Equal(3859, f.Number);
                Assert.Equal("DAO.TableDef", f.Source);
                Assert.Equal("The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column.", f.Description);
                Assert.Null(f.HelpFile);
                Assert.Equal(-1, f.HelpContext);
                Failure missingTbl = Fail(Method(dbTypes, "Execute", $"INSERT INTO {t} (ID, A) VALUES (1, 5)", 128));
                Assert.Equal(FailureKind.Dao, missingTbl.Kind);
                Assert.Equal(3192, missingTbl.Number);
                break;
            }
            _ = Ok(appendRes);
            Ok(Method(dbTypes, "Execute", $"INSERT INTO {t} (ID, A) VALUES (1, 5)", 128));
            Ok(Method(dbTypes, "Execute", $"INSERT INTO {t} (ID, A) VALUES (2, Null)", 128));
            Ok(Method(dbTypes, "Execute", $"INSERT INTO {t} (ID, A) VALUES (3, 0)", 128));
        }
        Ok(Method(dbTypes, "Close"));

        string datePath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject dbDate = OpenDaoPath(datePath, readOnly: false);
        DispatchObject tdsDate = Recover<DispatchObject>(Ok(Get(dbDate, "TableDefs")));
        DispatchObject tdDate = Recover<DispatchObject>(Ok(Method(dbDate, "CreateTableDef", "CTDateBad1")));
        DispatchObject flDate = Recover<DispatchObject>(Ok(Get(tdDate, "Fields")));
        Ok(Method(flDate, "Append", Recover<DispatchObject>(Ok(Method(tdDate, "CreateField", "A", 4)))));
        DispatchObject fcDate = Recover<DispatchObject>(Ok(Method(tdDate, "CreateField", "C", 8)));
        Ok(Put(fcDate, "Expression", "DateAdd('d', [A], #1/1/2000#)"));
        Ok(Method(flDate, "Append", fcDate));
        Failure dateFail = Fail(Method(tdsDate, "Append", tdDate));
        Assert.Equal(FailureKind.Dao, dateFail.Kind);
        Assert.Equal(3859, dateFail.Number);
        Assert.Equal("The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column.", dateFail.Description);
        Ok(Method(dbDate, "Close"));
    }

    [Fact]
    public void R_q62_cross_session_mdb_ado_dao_interleaved_ddl()
    {
        // Replays Jet 4 MDB portion of evidence/r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1 calls 103-147).
        string mdbPath = CopyFixture(Cat1EmptyMdb, ".mdb");
        DBEngineObject eng = OpenEngine();
        DatabaseObject dbm = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", mdbPath, false, false)));
        _databases.Add(dbm);
        DispatchObject tdsm = Recover<DispatchObject>(Ok(Get(dbm, "TableDefs")));
        Assert.Equal((short)4, Int16Value(Ok(Get(tdsm, "Count"))));

        AdoConnectionObject cnm = CreateAdoConnection();
        Ok(Put(cnm, "Provider", AceProvider));
        Ok(Put(cnm, "Mode", 3));
        DispatchObject cnmp = Recover<DispatchObject>(Ok(Get(cnm, "Properties")));
        Ok(Put(Item(cnmp, "Data Source"), "Value", mdbPath));
        Ok(Method(cnm, "Open"));

        Ok(Method(cnm, "Execute", "CREATE TABLE M_Ado (ID LONG CONSTRAINT PK_MA PRIMARY KEY, V TEXT(20))"));
        Ok(Method(dbm, "Execute", "CREATE TABLE M_Dao (ID LONG CONSTRAINT PK_MD PRIMARY KEY, V TEXT(20))"));
        Assert.Equal((short)4, Int16Value(Ok(Get(tdsm, "Count"))));
        Ok(Method(tdsm, "Refresh"));
        Assert.Equal((short)6, Int16Value(Ok(Get(tdsm, "Count"))));

        Ok(Method(eng, "Idle", 8));
        Ok(Method(tdsm, "Refresh"));
        Assert.Equal((short)6, Int16Value(Ok(Get(tdsm, "Count"))));

        Ok(Method(cnm, "Execute", "CREATE TABLE M_Ado2 (ID LONG CONSTRAINT PK_MA2 PRIMARY KEY, V TEXT(20))"));
        Ok(Method(eng, "Idle", 8));
        Ok(Method(dbm, "Execute", "CREATE TABLE M_Dao2 (ID LONG CONSTRAINT PK_MD2 PRIMARY KEY, V TEXT(20))"));

        Ok(Method(cnm, "Close"));
        Ok(Method(dbm, "Close"));

        InspectionReport report = Inspector.Inspect(File.ReadAllBytes(mdbPath));
        Assert.Empty(report.Problems);
        Assert.Equal(FileFormat.Jet4, report.Profile!.Format);
    }

    private DBEngineObject NewEngine()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<DBEngineObject>(ptr);
    }

    private DBEngineObject OpenEngine() => _eng ??= NewEngine();

    private string NewTempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w44-b-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string path = NewTempPath(extension);
        File.WriteAllBytes(path, store.ReadAll(sha256));
        return path;
    }

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoConnectionObject>(ptr);
    }

    private nint DateVariant(double oaDate)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        cell->Vt = (ushort)VarType.Date;
        cell->Double = oaDate;
        return (nint)cell;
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
        if (value is nint rawPtr)
        {
            return rawPtr;
        }
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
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

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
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

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }
}
