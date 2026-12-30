namespace CalcDb.Probes.Cards;

/// <summary>
/// W-08 / W-09 / R-DAO-1 / R-ADO-1 / R-CURSOR-1 — Wave W223-Win live ACE 16 probe round 3
/// (<c>r-q127-dao-ado-cursor</c>) ready-gating <c>v1.4.1</c> <c>M3-core</c> (unified DAO <c>Collect</c> error-source
/// &amp; edge-state policy, non-bookmark <c>DAO-position</c> <c>AbsolutePosition</c>/<c>PercentPosition</c>/<c>Move*</c>
/// open sites beyond <c>r-q117</c>, and <c>ADODB.Recordset.Open(actionSql)</c> across DML &amp; DDL with full kept page
/// bytes) plus the Wave W222-Win follow-up on <c>ADODB.Connection.Properties("Jet OLEDB:Page Timeout").Value</c> put.
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q127-dao-ado-cursor-accdb</c>, <c>r-q127-dao-ado-cursor-mdb</c>) and captures 16 paired ACCDB + MDB live ACE 16
/// probes:
/// (1) <c>create-dao-ado-cursor-{accdb,mdb}</c>: builds <c>TMain</c> (AutoNumber, Long, Text(10), ValidationRule Long,
///     Memo, Binary(4), GUID, ADO Decimal(18,2), DAO CreateField(20) Decimal(38,0)), <c>TErr</c>, <c>TMulti</c> (60
///     multi-page rows), <c>TEmpty</c>, <c>TChild</c>, <c>TAct</c>, <c>TActAuto</c>, and saved action QueryDefs
///     <c>QActIns</c>, <c>QActUpd</c>, <c>QActDel</c>;
/// (2) <c>dao-collect-get-{accdb,mdb}</c>: <c>Collect</c> get across Table (1), Dynaset (2), Snapshot (4), ForwardOnly (8),
///     and SELECT recordsets covering all column types (incl. Binary, GUID, Memo, Decimal 18,2 &amp; 38,0), index forms
///     &amp; invalid indexes (incl. float/string/Null/Empty/Missing/Object), BOF/EOF/Empty, closed recordset, SELECT
///     expression errors, mid-scan WHERE failure, parent Requery, and <c>SELECT @@IDENTITY</c>;
/// (3) <c>dao-collect-put-edit-{accdb,mdb}</c>: <c>Collect</c> put &amp; edit-buffer reads across Table/Dynaset/Snapshot/
///     ForwardOnly/ReadOnly/SELECT/Join/AppendOnly/Rollback/Deleted/Sibling-deleted/Calculated(ACCDB) with full kept page
///     bytes (<c>nativeRead(keep: true)</c>);
/// (4) <c>dao-position-table-fwd-{accdb,mdb}</c>: <c>AbsolutePosition</c>, <c>PercentPosition</c>, and <c>Move*</c> edge
///     states on <c>dbOpenTable</c> (multi-page <c>TMulti</c>, BOF/EOF/empty, <c>Edit</c>/<c>AddNew</c>, after
///     <c>AddNew</c>/<c>Delete</c>), <c>dbOpenForwardOnly</c> / <c>dbForwardOnly</c>, and closed recordsets, with full kept
///     page bytes;
/// (5) <c>dao-position-dynaset-select-edges-{accdb,mdb}</c>: remaining non-bookmark <c>DAO-position</c> open sites across
///     Table Dynaset, single-table/joined/append-only/FROM-less/residual-WHERE SELECT Dynaset &amp; Snapshot: during
///     <c>Edit</c>/<c>AddNew</c>, after <c>Delete</c>/<c>AddNew</c>, <c>BeforeAndAfter</c>, <c>Requery</c> &amp; Clone
///     <c>Requery</c>, argument type coercions (<c>AbsolutePosition</c>/<c>PercentPosition</c>/<c>Move</c>/<c>MoveLast</c>),
///     and non-bookmark <c>StartBookmark</c> forms, with full kept page bytes;
/// (6) <c>ado-rs-open-action-dml-{accdb,mdb}</c>: <c>ADODB.Recordset.Open</c> on <c>INSERT</c>, <c>UPDATE</c>,
///     <c>DELETE</c>, <c>SELECT ... INTO</c>, explicit AutoNumber <c>INSERT</c>, failing DML (<c>3022</c>, <c>3134</c>),
///     <c>ADODB.Command</c>, and saved action QueryDefs across <c>adUseServer</c>/<c>adUseClient</c>, cursor/lock pairs,
///     and options (<c>-1</c>, <c>1</c>, <c>129</c>), with full kept page bytes before and after every statement;
/// (7) <c>ado-rs-open-action-ddl-{accdb,mdb}</c>: <c>ADODB.Recordset.Open</c> on <c>CREATE TABLE</c>, <c>ALTER TABLE</c>,
///     <c>CREATE INDEX</c>, <c>DROP INDEX</c>, <c>DROP TABLE</c>, failing DDL, and <c>ADODB.Command</c> DDL across
///     <c>adUseServer</c>/<c>adUseClient</c>, with full kept page bytes before and after every statement;
/// (8) <c>ado-page-timeout-put-{accdb,mdb}</c>: <c>ADODB.Connection.Properties("Jet OLEDB:Page Timeout").Value</c> put
///     semantics before open, while open (<c>I4</c>, <c>I2</c>, <c>0</c>, <c>-1</c>, <c>"abc"</c>, <c>"1500"</c>,
///     <c>Null</c>, <c>Empty</c>, <c>Bool</c>, <c>R8</c>, <c>Errors</c> clearing), and on a held <c>Property</c> after
///     <c>Connection.Close()</c>.
/// </summary>
public sealed class RQ127DaoAdoCursor : ICard
{
    private const string Card = "r-q127-dao-ado-cursor";
    private const string FixturePrefix = "r-q127-dao-ado-cursor";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const int FullReadBytes = 1_048_576;
    private static readonly string[] Refs = ["W-08", "W-09", "R-DAO-1", "R-ADO-1", "R-CURSOR-1"];

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version) in new[] { ("accdb", Dao.Version120), ("mdb", Dao.Version40) })
        {
            bool isAccdb = format == "accdb";
            yield return CreateFixture(format, version);
            yield return DaoCollectGet(format);
            yield return DaoCollectPutEdit(format, isAccdb);
            yield return DaoPositionTableFwd(format);
            yield return DaoPositionDynasetSelectEdges(format);
            yield return AdoRsOpenActionDml(format);
            yield return AdoRsOpenActionDdl(format);
            yield return AdoPageTimeoutPut(format);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version) =>
        new(Card, "create-dao-ado-cursor-" + format, Refs,
            $"Compact M3-core DAO/ADO cursor fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "TMain(5 rows: AutoNumber, Long, Text(10), ValidationRule Long > 0, Memo, Binary(4), GUID, ADO Decimal(18,2), DAO Decimal(38,0)), " +
            "TErr(3 rows for div/0 & bad CLng), TMulti(60 multi-page rows), TEmpty(0 rows), TChild(3 rows), " +
            "TAct(3 rows), TActAuto(2 rows), and saved action QueryDefs QActIns, QActUpd, QActDel.",
            p =>
            {
                string file = $"{FixturePrefix}-{format}.{format}";
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");

                // TMain (AutoNumber, Long, Text(10), ValCol with ValidationRule > 0, Memo, Binary(4), GUID, plus ADO Decimal(18,2) & DAO Decimal(38,0))
                Exec(p,
                    "CREATE TABLE TMain (" +
                    "Id COUNTER CONSTRAINT PK_TMain PRIMARY KEY, " +
                    "Num LONG, Txt TEXT(10), ValCol LONG, CMemo MEMO, CBin BINARY(4), CGuid GUID)");
                // Set ValidationRule / ValidationText on TMain.ValCol via DAO TableDef
                p.GetBind("tdfs", "db", "TableDefs").Call("tdfs", "Refresh")
                    .Item("tdf", "tdfs", A.Str("TMain"))
                    .GetBind("flds", "tdf", "Fields")
                    .Item("fval", "flds", A.Str("ValCol"))
                    .Put("fval", "ValidationRule", A.Str("> 0"))
                    .Put("fval", "ValidationText", A.Str("Must be positive"))
                    .Release("fval").Release("flds").Release("tdf").Release("tdfs");
                p.AddDecimalField("TMain", "DDec38");

                // TErr (div/0 and bad CLng)
                Exec(p, "CREATE TABLE TErr (Id LONG CONSTRAINT PK_TErr PRIMARY KEY, Num LONG, Den LONG, Txt TEXT(16))");
                Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt) VALUES (1, 10, 2, '10')");
                Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt) VALUES (2, 20, 0, 'bad')");
                Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt) VALUES (3, 30, 3, '30')");

                // TMulti (60 multi-page rows, ~210 bytes each -> spans ~4 data pages)
                Exec(p, "CREATE TABLE TMulti (Id LONG CONSTRAINT PK_TMulti PRIMARY KEY, Pad TEXT(200))");
                string pad = new('X', 180);
                p.OpenRs("rm", "db", "TMulti", Dao.OpenTable);
                for (int i = 1; i <= 60; i++)
                {
                    p.Call("rm", "AddNew")
                        .Put("rm", "Collect", A.I4(i), A.Str("Id"))
                        .Put("rm", "Collect", A.Str($"{i:D3}-{pad}"), A.Str("Pad"))
                        .Call("rm", "Update");
                }
                p.Call("rm", "Close").Release("rm");

                // TEmpty (0 rows)
                Exec(p, "CREATE TABLE TEmpty (Id LONG CONSTRAINT PK_TEmpty PRIMARY KEY, Txt TEXT(10))");

                // TChild (updatable 2-table join target)
                Exec(p, "CREATE TABLE TChild (Cid LONG CONSTRAINT PK_TChild PRIMARY KEY, Pid LONG, Label TEXT(10))");
                Exec(p, "INSERT INTO TChild (Cid, Pid, Label) VALUES (101, 1, 'c1')");
                Exec(p, "INSERT INTO TChild (Cid, Pid, Label) VALUES (102, 2, 'c2')");
                Exec(p, "INSERT INTO TChild (Cid, Pid, Label) VALUES (103, 3, 'c3')");

                // TAct & TActAuto (for ADODB.Recordset.Open action SQL)
                Exec(p, "CREATE TABLE TAct (Id LONG CONSTRAINT PK_TAct PRIMARY KEY, Name TEXT(20), Val LONG)");
                Exec(p, "INSERT INTO TAct (Id, Name, Val) VALUES (1, 'one', 10)");
                Exec(p, "INSERT INTO TAct (Id, Name, Val) VALUES (2, 'two', 20)");
                Exec(p, "INSERT INTO TAct (Id, Name, Val) VALUES (3, 'three', 30)");

                Exec(p, "CREATE TABLE TActAuto (Id COUNTER CONSTRAINT PK_TActAuto PRIMARY KEY, Tag TEXT(20))");
                Exec(p, "INSERT INTO TActAuto (Tag) VALUES ('a')");
                Exec(p, "INSERT INTO TActAuto (Tag) VALUES ('b')");

                // Saved action QueryDefs
                p.CallBind("q1", "db", "CreateQueryDef", A.Str("QActIns"), A.Str("INSERT INTO TAct (Id, Name, Val) VALUES (99, 'qins', 990)")).Release("q1");
                p.CallBind("q2", "db", "CreateQueryDef", A.Str("QActUpd"), A.Str("UPDATE TAct SET Val = Val + 1 WHERE Id = 1")).Release("q2");
                p.CallBind("q3", "db", "CreateQueryDef", A.Str("QActDel"), A.Str("DELETE FROM TAct WHERE Id = 99")).Release("q3");

                p.Call("db", "Close").Release("db");

                // Add ADO DDL DECIMAL(18,2) column to TMain via ACE OLE DB
                p.Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .GetBind("cnp", "cn", "Properties").Item("cds", "cnp", A.Str("Data Source"))
                    .Put("cds", "Value", A.Out(file)).Release("cds").Release("cnp")
                    .Call("cn", "Open");
                p.Call("cn", "Execute", A.Str("ALTER TABLE TMain ADD COLUMN DDec DECIMAL(18,2)"));
                p.Call("cn", "Close").Release("cn");

                // Populate TMain's 5 rows via DAO (using Append/AddNew so Binary, GUID, Decimal(18,2), Decimal(38,0) are exact)
                p.CallBind("db2", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
                p.OpenRs("rt", "db2", "TMain", Dao.OpenTable);
                (int Num, string Txt, int ValCol, Arg Memo, Arg Bin, Arg Guid, Arg DDec, Arg DDec38)[] mainRows =
                [
                    (10, "a", 10, A.Str("m1"), A.Bytes(0x01, 0x02, 0x03, 0x04), A.Str("{00000001-0000-0000-0000-000000000001}"), A.Str("12.34"), A.I4(100)),
                    (20, "b", 20, A.Str("m2"), A.Bytes(0x05, 0x06, 0x07, 0x08), A.Str("{00000002-0000-0000-0000-000000000002}"), A.Str("23.45"), A.I4(200)),
                    (30, "c", 30, A.Str("m3"), A.Bytes(0x09, 0x0A, 0x0B, 0x0C), A.Str("{00000003-0000-0000-0000-000000000003}"), A.Str("34.56"), A.Null),
                    (40, "d", 40, A.Null, A.Null, A.Null, A.Null, A.I4(400)),
                    (50, "e", 50, A.Str(""), A.Bytes(0x00, 0x00, 0x00, 0x00), A.Str("{00000005-0000-0000-0000-000000000005}"), A.Str("-5.00"), A.I4(500)),
                ];
                foreach (var r in mainRows)
                {
                    p.Call("rt", "AddNew")
                        .Put("rt", "Collect", A.I4(r.Num), A.Str("Num"))
                        .Put("rt", "Collect", A.Str(r.Txt), A.Str("Txt"))
                        .Put("rt", "Collect", A.I4(r.ValCol), A.Str("ValCol"))
                        .Put("rt", "Collect", r.Memo, A.Str("CMemo"))
                        .Put("rt", "Collect", r.Bin, A.Str("CBin"))
                        .Put("rt", "Collect", r.Guid, A.Str("CGuid"))
                        .Put("rt", "Collect", r.DDec, A.Str("DDec"))
                        .Put("rt", "Collect", r.DDec38, A.Str("DDec38"))
                        .Call("rt", "Update");
                }
                p.Call("rt", "Close").Release("rt");
                p.Call("db2", "Close").Release("db2");
                p.Release("eng").Modules("after-close").Files("after-close", keep: true);
            })
        { CreatesFixture = true };

    // -----------------------------------------------------------------------------------------------
    // 2. DAO Collect GET edge states across Table, Dynaset, Snapshot, ForwardOnly, SELECT, @@IDENTITY

    private static Probe DaoCollectGet(string format) =>
        new(Card, "dao-collect-get-" + format, Refs,
            $"DAO Recordset.Collect get edge states on {format.ToUpperInvariant()} across Table (1), Dynaset (2), Snapshot (4), " +
            "ForwardOnly (8), and SELECT recordsets: all column types (AutoNumber, Long, Text, Memo, Binary(4), GUID, Decimal(18,2), " +
            "Decimal(38,0)), index forms & coercions (-1, Count, 'NoSuch', Null, Empty, Missing, Object, I2, UI1, R8, '1'), " +
            "BOF/EOF/empty, closed recordset (3420), SELECT expression errors, mid-scan WHERE failure, parent Requery, and @@IDENTITY.",
            p =>
            {
                p.Files("before").Create().Modules("after-create").OpenDb(readOnly: true);

                // (A) All column types across Table(1), table Dynaset(2)/Snapshot(4)/ForwardOnly(8), and SELECT Dynaset(2)/Snapshot(4)/ForwardOnly(8)
                (string Tag, string Source, int Type)[] openCases =
                [
                    ("t1", "TMain", Dao.OpenTable),
                    ("t2", "TMain", Dao.OpenDynaset),
                    ("t4", "TMain", Dao.OpenSnapshot),
                    ("t8", "TMain", Dao.OpenForwardOnly),
                    ("s2", "SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", Dao.OpenDynaset),
                    ("s4", "SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", Dao.OpenSnapshot),
                    ("s8", "SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", Dao.OpenForwardOnly),
                ];
                string[] colNames = ["Id", "Num", "Txt", "ValCol", "CMemo", "CBin", "CGuid", "DDec", "DDec38"];
                foreach (var (tag, src, type) in openCases)
                {
                    p.OpenRs(tag, "db", src, type);
                    foreach (string c in colNames)
                    {
                        p.Get(tag, "Collect", A.Str(c));
                    }
                    // Also read row 4 (Null values for Memo/Bin/Guid/DDec) and row 3 (Null DDec38)
                    p.Call(tag, "MoveNext").Call(tag, "MoveNext"); // row 3
                    p.Get(tag, "Collect", A.Str("DDec38")).Get(tag, "Collect", A.Str("CBin"));
                    p.Call(tag, "MoveNext"); // row 4
                    p.Get(tag, "Collect", A.Str("CMemo")).Get(tag, "Collect", A.Str("CBin"))
                        .Get(tag, "Collect", A.Str("CGuid")).Get(tag, "Collect", A.Str("DDec"));
                    p.Call(tag, "Close").Release(tag);
                }

                // (B) Index forms & invalid indexes on Table(1) and SELECT Dynaset(2)
                foreach (var (tag, src, type) in new[]
                {
                    ("idx_t1", "TMain", Dao.OpenTable),
                    ("idx_s2", "SELECT Id, Num, Txt FROM TMain ORDER BY Id", Dao.OpenDynaset),
                })
                {
                    p.OpenRs(tag, "db", src, type);
                    Arg[] indices =
                    [
                        A.I4(0), A.Str("Num"), A.Str("NUM"), A.I2(1), A.UI1(1), A.Bool(false), A.Bool(true),
                        A.R8(1.0), A.R8(1.6), A.R4(1.0f), A.Str("0"), A.Str("1"),
                        A.I4(-1), A.I4(99), A.Str("NoSuch"), A.Null, A.Empty, A.Missing, A.Obj(tag),
                    ];
                    foreach (Arg ix in indices)
                    {
                        p.Get(tag, "Collect", ix);
                    }
                    // Closed recordset Collect get: valid index vs invalid index vs object index
                    p.Call(tag, "Close");
                    p.Get(tag, "Collect", A.I4(0))
                        .Get(tag, "Collect", A.Str("NoSuch"))
                        .Get(tag, "Collect", A.Obj(tag));
                    p.Release(tag);
                }

                // (C) BOF, EOF, and Empty across Table(1), Dynaset(2), Snapshot(4), ForwardOnly(8), and SELECT
                foreach (var (tag, src, type) in new[]
                {
                    ("emp_t1", "TEmpty", Dao.OpenTable),
                    ("emp_t2", "TEmpty", Dao.OpenDynaset),
                    ("emp_t4", "TEmpty", Dao.OpenSnapshot),
                    ("emp_t8", "TEmpty", Dao.OpenForwardOnly),
                    ("emp_s2", "SELECT Id, Txt FROM TEmpty", Dao.OpenDynaset),
                    ("emp_s4", "SELECT Id, Txt FROM TEmpty", Dao.OpenSnapshot),
                    ("emp_s8", "SELECT Id, Txt FROM TEmpty", Dao.OpenForwardOnly),
                })
                {
                    p.OpenRs(tag, "db", src, type)
                        .Get(tag, "Collect", A.I4(0))
                        .Get(tag, "Collect", A.Str("NoSuch"))
                        .Call(tag, "Close").Release(tag);
                }

                // Walk to BOF and EOF on non-empty Table(1), Dynaset(2), Snapshot(4), ForwardOnly(8), SELECT Dynaset(2)
                foreach (var (tag, src, type) in new[]
                {
                    ("be_t1", "TMain", Dao.OpenTable),
                    ("be_t2", "TMain", Dao.OpenDynaset),
                    ("be_t4", "TMain", Dao.OpenSnapshot),
                    ("be_t8", "TMain", Dao.OpenForwardOnly),
                    ("be_s2", "SELECT Id, Num FROM TMain WHERE Id = 1", Dao.OpenDynaset),
                })
                {
                    p.OpenRs(tag, "db", src, type);
                    if (type != Dao.OpenForwardOnly)
                    {
                        p.Call(tag, "MovePrevious") // BOF
                            .Get(tag, "BOF")
                            .Get(tag, "Collect", A.I4(0))
                            .Get(tag, "Collect", A.Str("NoSuch"))
                            .Call(tag, "MoveLast");
                    }
                    else
                    {
                        p.Until(tag, "EOF", 10, b => b.Call(tag, "MoveNext"));
                    }
                    if (type != Dao.OpenForwardOnly)
                    {
                        p.Call(tag, "MoveNext"); // EOF
                    }
                    p.Get(tag, "EOF")
                        .Get(tag, "Collect", A.I4(0))
                        .Get(tag, "Collect", A.Str("NoSuch"))
                        .Call(tag, "Close").Release(tag);
                }

                // (D) SELECT expression errors (div/0 & bad CLng) comparing Collect vs Field.Value (EXCEPINFO Source & IErrorInfo)
                foreach (var (tag, type) in new[] { ("err_s2", Dao.OpenDynaset), ("err_s4", Dao.OpenSnapshot) })
                {
                    p.OpenRs(tag, "db", "SELECT Id, Num / Den AS Q, CLng(Txt) AS L FROM TErr ORDER BY Id", type)
                        .Call(tag, "MoveNext"); // row 2: Den=0, Txt='bad'
                    p.Get(tag, "Collect", A.Str("Q"))
                        .Get(tag, "Collect", A.Str("L"));
                    p.GetBind(tag + "f", tag, "Fields")
                        .Item(tag + "fq", tag + "f", A.Str("Q")).Get(tag + "fq", "Value").Release(tag + "fq")
                        .Item(tag + "fl", tag + "f", A.Str("L")).Get(tag + "fl", "Value").Release(tag + "fl")
                        .Release(tag + "f");
                    p.Call(tag, "Close").Release(tag);
                }

                // (E) Mid-scan WHERE 3071 failure -> Collect(0) vs Field.Value (closes QueryRecordsetCollectAfterWhereFailure)
                p.OpenRs("wf", "db", "SELECT Id FROM TErr WHERE CLng(Txt) > 0", Dao.OpenSnapshot)
                    .Get("wf", "Collect", A.I4(0))
                    .Call("wf", "MoveNext") // fails 3071 on row 2
                    .Get("wf", "Collect", A.I4(0))
                    .Get("wf", "Collect", A.Str("NoSuch"))
                    .Call("wf", "Close").Release("wf");

                // (F) Derived recordset Collect after parent.Requery() (closes QueryRecordsetCollectAfterParentRequery)
                p.OpenRs("par", "db", "TMain", Dao.OpenDynaset)
                    .CallBind("der", "par", "OpenRecordset")
                    .Get("der", "Collect", A.I4(0))
                    .Call("par", "Requery")
                    .Get("der", "Collect", A.I4(0))
                    .Get("der", "Collect", A.Str("NoSuch"))
                    .Call("der", "Close").Release("der")
                    .Call("par", "Close").Release("par");

                // (G) SELECT @@IDENTITY Collect edge cases (closes IdentityCollectAtEof & IdentityCollectIndex)
                p.OpenRs("idr", "db", "SELECT @@IDENTITY", Dao.OpenSnapshot)
                    .Get("idr", "Collect", A.I4(0))
                    .Get("idr", "Collect", A.I2(0))
                    .Get("idr", "Collect", A.I4(1))
                    .Get("idr", "Collect", A.I4(-1))
                    .Get("idr", "Collect", A.Str("NoSuch"))
                    .Get("idr", "Collect", A.Null)
                    .Get("idr", "Collect", A.Empty)
                    .Get("idr", "Collect", A.Missing)
                    .Call("idr", "MoveNext") // EOF
                    .Get("idr", "EOF")
                    .Get("idr", "Collect", A.I4(0))
                    .Get("idr", "Collect", A.Str("NoSuch"))
                    .Call("idr", "Close").Release("idr");

                p.Call("db", "Close").Release("db").Release("eng").Files("after").Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. DAO Collect PUT & Edit/AddNew/Delete/Rollback/AppendOnly/Calculated edge states (keep: true)

    private static Probe DaoCollectPutEdit(string format, bool isAccdb) =>
        new(Card, "dao-collect-put-edit-" + format, Refs,
            $"DAO Recordset.Collect put and edit-buffer/deleted-row edge states on {format.ToUpperInvariant()} with full " +
            "nativeRead(keep: true) page bytes: read-only/Snapshot/ForwardOnly/non-updatable/closed/invalid-index puts, " +
            "Table/Dynaset/SELECT Edit & AddNew buffers (AutoNumber, over-length 3163, type mismatch 3421, ValidationRule 3316, " +
            "Memo/Binary/GUID/Decimal 18,2 & 38,0, Missing, expression col, 2-table join, AppendOnly), self-deleted & " +
            "sibling-deleted rows, Rollback after AddNew" +
            (isAccdb ? ", and ACCDB calculated column Collect error/put." : "."),
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);

                // (A) Read-only / non-updatable / Snapshot / ForwardOnly / closed Collect put
                (string Tag, string Source, int Type, Arg[] Opts)[] roCases =
                [
                    ("ro_t1", "TMain", Dao.OpenTable, [A.I4(Dao.ReadOnly)]),
                    ("ro_t2", "TMain", Dao.OpenDynaset, [A.I4(Dao.ReadOnly)]),
                    ("ro_t4", "TMain", Dao.OpenSnapshot, []),
                    ("ro_t8", "TMain", Dao.OpenForwardOnly, []),
                    ("ro_s4", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenSnapshot, []),
                    ("ro_s8", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenForwardOnly, []),
                    ("ro_agg", "SELECT COUNT(*) AS C FROM TMain", Dao.OpenDynaset, []),
                ];
                foreach (var (tag, src, type, opts) in roCases)
                {
                    p.OpenRs(tag, "db", src, type, opts)
                        .Put(tag, "Collect", A.I4(99), A.I4(0))
                        .Put(tag, "Collect", A.I4(99), A.Str("NoSuch"))
                        .Put(tag, "Collect", A.I4(99), A.Obj(tag))
                        .Call(tag, "Close").Release(tag);
                }

                // (B) Table(1), Table Dynaset(2), and SELECT Dynaset(2): no-Edit, Edit errors, Edit valid, AddNew, closed put
                foreach (var (tag, src, type) in new[]
                {
                    ("ed_t1", "TMain", Dao.OpenTable),
                    ("ed_t2", "TMain", Dao.OpenDynaset),
                    ("ed_s2", "SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", Dao.OpenDynaset),
                })
                {
                    p.OpenRs(tag, "db", src, type);
                    // Put without Edit/AddNew: valid col, invalid col, type-mismatch value, object index
                    p.Put(tag, "Collect", A.I4(99), A.Str("Num"))
                        .Put(tag, "Collect", A.I4(99), A.Str("NoSuch"))
                        .Put(tag, "Collect", A.Str("notnum"), A.Str("Num"))
                        .Put(tag, "Collect", A.I4(99), A.Obj(tag));

                    // Edit mode: read before put, valid puts, error puts (3163, 3421, 3316, AutoNumber, Missing, Decimal38), CancelUpdate
                    p.Call(tag, "Edit")
                        .Get(tag, "Collect", A.Str("Num"))
                        .Get(tag, "Collect", A.Str("DDec38"))
                        .Put(tag, "Collect", A.I4(111), A.Str("Num"))
                        .Get(tag, "Collect", A.Str("Num"))
                        .Put(tag, "Collect", A.Str("0123456789X"), A.Str("Txt")) // 3163
                        .Put(tag, "Collect", A.Str("notnum"), A.Str("Num"))       // 3421
                        .Put(tag, "Collect", A.I4(-5), A.Str("ValCol"))           // 3316 on put or Update?
                        .Put(tag, "Collect", A.I4(999), A.Str("Id"))              // AutoNumber during Edit
                        .Put(tag, "Collect", A.Missing, A.Str("Num"))             // Missing value
                        .Put(tag, "Collect", A.I4(777), A.Str("DDec38"))          // Decimal(38,0) put
                        .Get(tag, "Collect", A.Str("DDec38"))
                        .Put(tag, "Collect", A.Str("edited-m"), A.Str("CMemo"))
                        .Put(tag, "Collect", A.Bytes(0xAA, 0xBB, 0xCC, 0xDD), A.Str("CBin"))
                        .Put(tag, "Collect", A.Str("{11111111-1111-1111-1111-111111111111}"), A.Str("CGuid"))
                        .Put(tag, "Collect", A.Str("99.95"), A.Str("DDec"))
                        .Get(tag, "Collect", A.Str("DDec"))
                        .Call(tag, "Update") // test whether ValCol = -5 fails here (3316)!
                        .Call(tag, "CancelUpdate");

                    // AddNew mode: read unset buffer cells, put valid values (incl. DDec, explicit AutoNumber on first loop), Update
                    p.Call(tag, "AddNew")
                        .Get(tag, "Collect", A.Str("Id"))
                        .Get(tag, "Collect", A.Str("Num"))
                        .Get(tag, "Collect", A.Str("Txt"))
                        .Get(tag, "Collect", A.Str("DDec38"))
                        .Put(tag, "Collect", A.I4(555), A.Str("Num"))
                        .Put(tag, "Collect", A.Str(tag), A.Str("Txt"))
                        .Put(tag, "Collect", A.I4(5), A.Str("ValCol"))
                        .Put(tag, "Collect", A.Str("1.25"), A.Str("DDec"))
                        .Get(tag, "Collect", A.Str("Num"))
                        .Call(tag, "Update");

                    // Closed recordset Collect put
                    p.Call(tag, "Close")
                        .Put(tag, "Collect", A.I4(1), A.Str("Num"))
                        .Put(tag, "Collect", A.I4(1), A.Str("NoSuch"))
                        .Release(tag);
                    KeepPages(p, "after-" + tag);
                }

                // (C) SELECT with expression column + 2-table updatable join during Edit
                p.OpenRs("exp_s2", "db", "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Put("exp_s2", "Collect", A.I4(5), A.Str("Plus1")) // without Edit
                    .Call("exp_s2", "Edit")
                    .Get("exp_s2", "Collect", A.Str("Plus1"))          // read expr during Edit
                    .Put("exp_s2", "Collect", A.I4(5), A.Str("Plus1")) // put expr during Edit
                    .Call("exp_s2", "CancelUpdate")
                    .Call("exp_s2", "Close").Release("exp_s2");

                p.OpenRs("jn_s2", "db", "SELECT TMain.Id, TMain.Num, TChild.Cid, TChild.Label FROM TMain INNER JOIN TChild ON TMain.Id = TChild.Pid ORDER BY TMain.Id", Dao.OpenDynaset)
                    .Call("jn_s2", "Edit")
                    .Get("jn_s2", "Collect", A.Str("Label"))
                    .Put("jn_s2", "Collect", A.Str("c1x"), A.Str("Label"))
                    .Get("jn_s2", "Collect", A.Str("Label"))
                    .Call("jn_s2", "CancelUpdate")
                    .Call("jn_s2", "Close").Release("jn_s2");

                // (D) dbAppendOnly (8) SELECT Dynaset Collect put & get
                p.OpenRs("ao_s2", "db", "SELECT Id, Num, Txt, ValCol FROM TMain", Dao.OpenDynaset, A.I4(Dao.AppendOnly))
                    .Call("ao_s2", "AddNew")
                    .Put("ao_s2", "Collect", A.I4(777), A.Str("Num"))
                    .Put("ao_s2", "Collect", A.Str("append"), A.Str("Txt"))
                    .Put("ao_s2", "Collect", A.I4(7), A.Str("ValCol"))
                    .Call("ao_s2", "Update")
                    .Call("ao_s2", "MoveLast")
                    .Get("ao_s2", "Collect", A.Str("Num"))
                    .Get("ao_s2", "Collect", A.Str("Txt"))
                    .Call("ao_s2", "Close").Release("ao_s2");
                KeepPages(p, "after-appendonly");

                // (E) Self-deleted & sibling-deleted rows across Table(1), Table Dynaset(2), SELECT Dynaset(2) with expression
                // Self-delete on Table(1) (row 5)
                p.OpenRs("sd_t1", "db", "TMain", Dao.OpenTable)
                    .Call("sd_t1", "MoveLast").Call("sd_t1", "Delete")
                    .Get("sd_t1", "Collect", A.Str("Id"))
                    .Put("sd_t1", "Collect", A.I4(1), A.Str("Num"))
                    .Call("sd_t1", "Close").Release("sd_t1");

                // Self-delete on SELECT Dynaset(2) with expression column
                p.OpenRs("sd_s2", "db", "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Call("sd_s2", "MoveLast").Call("sd_s2", "Delete")
                    .Get("sd_s2", "Collect", A.Str("Id"))
                    .Get("sd_s2", "Collect", A.Str("Plus1"))
                    .Put("sd_s2", "Collect", A.I4(1), A.Str("Num"))
                    .Call("sd_s2", "Close").Release("sd_s2");

                // Sibling-delete: r1 sits on last row while r2 deletes it -> test Collect(Id), Collect(Plus1), Collect put on r1
                p.OpenRs("sib1", "db", "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Call("sib1", "MoveLast")
                    .OpenRs("sib2", "db", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Call("sib2", "MoveLast").Call("sib2", "Delete")
                    .Call("sib2", "Close").Release("sib2")
                    .Get("sib1", "Collect", A.Str("Id"))
                    .Get("sib1", "Collect", A.Str("Plus1"))
                    .Put("sib1", "Collect", A.I4(1), A.Str("Num"))
                    .Call("sib1", "Close").Release("sib1");

                // Sibling-delete on Table Dynaset(2)
                p.OpenRs("td1", "db", "TMain", Dao.OpenDynaset)
                    .Call("td1", "MoveLast")
                    .OpenRs("td2", "db", "TMain", Dao.OpenDynaset)
                    .Call("td2", "MoveLast").Call("td2", "Delete")
                    .Call("td2", "Close").Release("td2")
                    .Get("td1", "Collect", A.Str("Id"))
                    .Put("td1", "Collect", A.I4(1), A.Str("Num"))
                    .Call("td1", "Close").Release("td1");
                KeepPages(p, "after-deletes");

                // (F) Transaction Rollback discarding pending AddNew on SELECT Dynaset -> Collect get
                p.GetBind("ws", "eng", "Workspaces").Item("w0", "ws", A.I4(0)).Release("ws")
                    .OpenRs("rb_s2", "db", "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Call("w0", "BeginTrans")
                    .Call("rb_s2", "AddNew")
                    .Put("rb_s2", "Collect", A.I4(888), A.Str("Num"))
                    .Call("w0", "Rollback")
                    .Get("rb_s2", "EditMode")
                    .Get("rb_s2", "Collect", A.Str("Num"))
                    .Call("rb_s2", "Close").Release("rb_s2").Release("w0");

                // (G) ACCDB-only: calculated column Collect error (div/0 -> 11) and Collect put
                if (isAccdb)
                {
                    Exec(p, "CREATE TABLE TCalc (Id LONG CONSTRAINT PK_TCalc PRIMARY KEY, A LONG, B LONG)");
                    p.GetBind("ctdfs", "db", "TableDefs").Call("ctdfs", "Refresh")
                        .Item("ctdf", "ctdfs", A.Str("TCalc"))
                        .CallBind("cfld", "ctdf", "CreateField", A.Str("CalcDiv"), A.I4(4)) // dbLong
                        .Put("cfld", "Expression", A.Str("[A] / [B]"))
                        .GetBind("cflds", "ctdf", "Fields").Call("cflds", "Append", A.Obj("cfld"))
                        .Release("cflds").Release("cfld").Release("ctdf").Release("ctdfs");
                    Exec(p, "INSERT INTO TCalc (Id, A, B) VALUES (1, 10, 2)");
                    Exec(p, "INSERT INTO TCalc (Id, A, B) VALUES (2, 10, 0)");
                    p.OpenRs("calc_s2", "db", "SELECT Id, CalcDiv FROM TCalc ORDER BY Id", Dao.OpenDynaset)
                        .Get("calc_s2", "Collect", A.Str("CalcDiv"))
                        .Call("calc_s2", "MoveNext")
                        .Get("calc_s2", "Collect", A.Str("CalcDiv"))
                        .Call("calc_s2", "Edit")
                        .Put("calc_s2", "Collect", A.I4(5), A.Str("CalcDiv"))
                        .Call("calc_s2", "CancelUpdate")
                        .Call("calc_s2", "Close").Release("calc_s2");
                    KeepPages(p, "after-tcalc");
                }

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. DAO Position: Table(1) multi-page, ForwardOnly(8)/dbForwardOnly(256), and Closed recordsets

    private static Probe DaoPositionTableFwd(string format) =>
        new(Card, "dao-position-table-fwd-" + format, Refs,
            $"Non-bookmark DAO-position edge states on {format.ToUpperInvariant()} for dbOpenTable (1) on multi-page TMulti(60) " +
            "and TEmpty, dbOpenForwardOnly (8) / Options=dbForwardOnly (256), and closed recordsets: AbsolutePosition get/put, " +
            "PercentPosition get/put (multi-page, BOF/EOF/empty, during Edit/AddNew, after AddNew/Delete), and Move*/MoveExtreme " +
            "edge states, with full nativeRead(keep: true) page bytes.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);

                // (A) dbOpenTable(1) on multi-page TMulti (60 rows across ~4 data pages)
                p.OpenRs("tm", "db", "TMulti", Dao.OpenTable);
                // AbsolutePosition get & put (3251; also check bad type: does 3251 beat 3421?)
                p.Get("tm", "AbsolutePosition")
                    .Put("tm", "AbsolutePosition", A.I4(0))
                    .Put("tm", "AbsolutePosition", A.Str("bad"));
                // PercentPosition at row 1, 15, 30, 45, 60
                p.Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition")
                    .Call("tm", "Move", A.I4(14)).Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition")
                    .Call("tm", "Move", A.I4(15)).Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition")
                    .Call("tm", "Move", A.I4(15)).Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition")
                    .Call("tm", "MoveLast").Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                // PercentPosition at EOF and BOF
                p.Call("tm", "MoveNext").Get("tm", "EOF").Get("tm", "PercentPosition")
                    .Call("tm", "MoveFirst").Call("tm", "MovePrevious").Get("tm", "BOF").Get("tm", "PercentPosition");
                // PercentPosition put values & errors on multi-page TableCursor
                foreach (Arg pct in new Arg[] { A.R4(0f), A.R4(25f), A.R4(50f), A.R4(75f), A.R4(100f), A.R4(-1f), A.R4(100.1f), A.Null, A.Str("abc"), A.Empty, A.R8(1e39) })
                {
                    p.Put("tm", "PercentPosition", pct)
                        .Get("tm", "BOF").Get("tm", "EOF").Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                }
                // PercentPosition put during pending Edit and AddNew (cancels or refuses?)
                p.Call("tm", "MoveFirst").Call("tm", "Edit")
                    .Get("tm", "EditMode").Get("tm", "PercentPosition")
                    .Put("tm", "PercentPosition", A.R4(50f))
                    .Get("tm", "EditMode").Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                p.Call("tm", "AddNew")
                    .Get("tm", "EditMode").Get("tm", "PercentPosition")
                    .Put("tm", "PercentPosition", A.R4(25f))
                    .Get("tm", "EditMode").Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                // PercentPosition & Move* after AddNew+Update and after Delete current row on dbOpenTable
                p.Call("tm", "AddNew")
                    .Put("tm", "Collect", A.I4(61), A.Str("Id"))
                    .Put("tm", "Collect", A.Str("row61"), A.Str("Pad"))
                    .Call("tm", "Update")
                    .Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                p.Call("tm", "MoveLast").Call("tm", "Delete")
                    .Get("tm", "BOF").Get("tm", "EOF").Get("tm", "PercentPosition")
                    .Put("tm", "PercentPosition", A.R4(50f))
                    .Get("tm", "Collect", A.Str("Id")).Get("tm", "PercentPosition");
                // Move* after Delete current row on dbOpenTable
                p.Call("tm", "MoveFirst").Call("tm", "MoveNext").Call("tm", "Delete")
                    .Call("tm", "Move", A.I4(0)).Get("tm", "BOF").Get("tm", "EOF")
                    .Call("tm", "MoveNext").Get("tm", "Collect", A.Str("Id"));
                p.Call("tm", "Delete")
                    .Call("tm", "MovePrevious").Get("tm", "Collect", A.Str("Id"));
                // Negative Move from EOF on dbOpenTable -> check BOF/EOF (BeforeAndAfter) & follow-up Moves
                p.Call("tm", "MoveLast").Call("tm", "MoveNext") // EOF
                    .Call("tm", "Move", A.I4(-100))
                    .Get("tm", "BOF").Get("tm", "EOF")
                    .Call("tm", "MoveNext").Get("tm", "BOF").Get("tm", "EOF")
                    .Call("tm", "MoveFirst").Get("tm", "Collect", A.Str("Id"));
                p.Call("tm", "Close").Release("tm");
                KeepPages(p, "after-tmulti");

                // (B) Empty table (TEmpty) across Table(1), Dynaset(2), Snapshot(4), ForwardOnly(8): MoveExtreme & PercentPosition
                foreach (var (tag, type) in new[]
                {
                    ("te1", Dao.OpenTable),
                    ("te2", Dao.OpenDynaset),
                    ("te4", Dao.OpenSnapshot),
                    ("te8", Dao.OpenForwardOnly),
                })
                {
                    p.OpenRs(tag, "db", "TEmpty", type)
                        .Get(tag, "PercentPosition")
                        .Put(tag, "PercentPosition", A.R4(0f))
                        .Put(tag, "PercentPosition", A.R4(50f))
                        .Call(tag, "Move", A.I4(0))
                        .Call(tag, "Move", A.I4(1))
                        .Call(tag, "Move", A.I4(-1))
                        .Call(tag, "Move", A.I4(int.MaxValue))
                        .Call(tag, "Move", A.I4(int.MinValue))
                        .Call(tag, "MoveFirst")
                        .Call(tag, "MoveLast")
                        .Call(tag, "MoveNext")
                        .Call(tag, "MovePrevious")
                        .Call(tag, "Close").Release(tag);
                }

                // (C) ForwardOnly(8) (table & SELECT) and Options=dbForwardOnly(256) on SELECT Snapshot
                foreach (var (tag, src, type, opts) in new (string, string, int, Arg[])[]
                {
                    ("fw_t8", "TMain", Dao.OpenForwardOnly, []),
                    ("fw_s8", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenForwardOnly, []),
                    ("fw_s4opt", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenSnapshot, [A.I4(Dao.ForwardOnlyOpt)]),
                })
                {
                    p.OpenRs(tag, "db", src, type, opts)
                        .Get(tag, "AbsolutePosition")
                        .Put(tag, "AbsolutePosition", A.I4(0))
                        .Get(tag, "PercentPosition")
                        .Put(tag, "PercentPosition", A.R4(0f))
                        .Call(tag, "Move", A.I4(0)).Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "Move", A.I4(2)).Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "Move", A.I4(-1)).Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "MovePrevious").Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "MoveFirst").Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "MoveLast").Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "Move", A.I4(int.MaxValue))
                        .Call(tag, "Move", A.I4(int.MinValue))
                        .Call(tag, "MoveNext").Get(tag, "EOF")
                        .Call(tag, "MoveNext") // past EOF
                        .Call(tag, "Close").Release(tag);
                }

                // (D) Closed recordset position operations across Table(1), Dynaset(2), Snapshot(4), ForwardOnly(8)
                foreach (var (tag, type) in new[]
                {
                    ("cl1", Dao.OpenTable),
                    ("cl2", Dao.OpenDynaset),
                    ("cl4", Dao.OpenSnapshot),
                    ("cl8", Dao.OpenForwardOnly),
                })
                {
                    p.OpenRs(tag, "db", "TMain", type)
                        .Call(tag, "Close")
                        .Get(tag, "AbsolutePosition")
                        .Put(tag, "AbsolutePosition", A.I4(0))
                        .Get(tag, "PercentPosition")
                        .Put(tag, "PercentPosition", A.R4(0f))
                        .Call(tag, "Move", A.I4(0))
                        .Call(tag, "Move", A.I4(1))
                        .Call(tag, "MoveFirst")
                        .Call(tag, "MoveLast")
                        .Call(tag, "MoveNext")
                        .Call(tag, "MovePrevious")
                        .Release(tag);
                }

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. DAO Position: Dynaset & SELECT remaining open sites (Edit/AddNew/Delete/BeforeAndAfter/Requery/Args)

    private static Probe DaoPositionDynasetSelectEdges(string format) =>
        new(Card, "dao-position-dynaset-select-edges-" + format, Refs,
            $"Non-bookmark DAO-position open sites on {format.ToUpperInvariant()} across Table Dynaset (2) and SELECT " +
            "Dynaset (2) / Snapshot (4): AbsolutePosition/PercentPosition during Edit/AddNew, after Delete & AddNew on " +
            "single-table/joined/append-only SELECT, BeforeAndAfter state, Requery & Clone.Requery moves, FROM-less scalar " +
            "at BOF/EOF, residual WHERE before first move, argument type coercions (AbsolutePosition/PercentPosition/Move/MoveLast), " +
            "and non-bookmark StartBookmark forms, with full nativeRead(keep: true) page bytes.",
            p =>
            {
                p.Files("before").Create().Modules("after-create");
                KeepPages(p, "input");
                p.OpenDb(readOnly: false);

                // (A) AbsolutePosition & PercentPosition during pending Edit & AddNew on Table Dynaset(2) & SELECT Dynaset(2)
                foreach (var (tag, src) in new[] { ("pe_t2", "TMain"), ("pe_s2", "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id") })
                {
                    p.OpenRs(tag, "db", src, Dao.OpenDynaset)
                        .Call(tag, "MoveLast").Call(tag, "MoveFirst");
                    p.Call(tag, "Edit")
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "PercentPosition")
                        .Put(tag, "AbsolutePosition", A.I4(2))
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "Collect", A.Str("Id"));
                    p.Call(tag, "Edit")
                        .Put(tag, "PercentPosition", A.R4(60f))
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "Collect", A.Str("Id"));
                    p.Call(tag, "AddNew")
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "PercentPosition")
                        .Put(tag, "AbsolutePosition", A.I4(1))
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "Collect", A.Str("Id"));
                    p.Call(tag, "AddNew")
                        .Put(tag, "PercentPosition", A.R4(40f))
                        .Get(tag, "EditMode").Get(tag, "AbsolutePosition").Get(tag, "Collect", A.Str("Id"));
                    p.Call(tag, "Close").Release(tag);
                }

                // (B) Single-table SELECT Dynaset after AddNew+Update and after Delete: AbsolutePosition, PercentPosition, Move*
                p.OpenRs("ms2", "db", "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id", Dao.OpenDynaset)
                    .Call("ms2", "MoveLast")
                    .Call("ms2", "AddNew")
                    .Put("ms2", "Collect", A.I4(60), A.Str("Num"))
                    .Put("ms2", "Collect", A.Str("f"), A.Str("Txt"))
                    .Put("ms2", "Collect", A.I4(60), A.Str("ValCol"))
                    .Call("ms2", "Update")
                    .Get("ms2", "RecordCount").Get("ms2", "AbsolutePosition").Get("ms2", "PercentPosition")
                    .Put("ms2", "PercentPosition", A.R4(50f))
                    .Get("ms2", "AbsolutePosition").Get("ms2", "PercentPosition").Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "MoveLast").Call("ms2", "Delete")
                    .Get("ms2", "RecordCount").Get("ms2", "AbsolutePosition").Get("ms2", "PercentPosition")
                    .Put("ms2", "AbsolutePosition", A.I4(1))
                    .Get("ms2", "AbsolutePosition").Get("ms2", "PercentPosition").Get("ms2", "Collect", A.Str("Id"))
                    .Put("ms2", "PercentPosition", A.R4(50f))
                    .Get("ms2", "AbsolutePosition").Get("ms2", "PercentPosition")
                    .Call("ms2", "Move", A.I4(1)).Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "MoveFirst").Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "MoveLast").Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "MovePrevious").Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "MoveNext").Get("ms2", "Collect", A.Str("Id"))
                    .Call("ms2", "Close").Release("ms2");

                // (C) 2-table joined SELECT Dynaset after Delete: AbsolutePosition, PercentPosition, Move*
                p.OpenRs("js2", "db", "SELECT TMain.Id, TChild.Cid, TChild.Label FROM TMain INNER JOIN TChild ON TMain.Id = TChild.Pid ORDER BY TMain.Id", Dao.OpenDynaset)
                    .Call("js2", "MoveLast").Call("js2", "Delete")
                    .Get("js2", "RecordCount").Get("js2", "AbsolutePosition").Get("js2", "PercentPosition")
                    .Put("js2", "AbsolutePosition", A.I4(0)).Get("js2", "Collect", A.Str("Cid"))
                    .Put("js2", "PercentPosition", A.R4(50f)).Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "MoveFirst").Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "MoveLast").Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "MovePrevious").Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "MoveNext").Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "Move", A.I4(-1)).Get("js2", "Collect", A.Str("Cid"))
                    .Call("js2", "Close").Release("js2");

                // (D) dbAppendOnly (8) SELECT Dynaset: AbsolutePosition, PercentPosition, RecordCount after move
                p.OpenRs("aos2", "db", "SELECT Id, Num, Txt, ValCol FROM TMain", Dao.OpenDynaset, A.I4(Dao.AppendOnly))
                    .Get("aos2", "RecordCount").Get("aos2", "AbsolutePosition").Get("aos2", "PercentPosition")
                    .Put("aos2", "AbsolutePosition", A.I4(0))
                    .Put("aos2", "PercentPosition", A.R4(0f))
                    .Call("aos2", "AddNew")
                    .Put("aos2", "Collect", A.I4(70), A.Str("Num"))
                    .Put("aos2", "Collect", A.Str("ao"), A.Str("Txt"))
                    .Put("aos2", "Collect", A.I4(70), A.Str("ValCol"))
                    .Call("aos2", "Update")
                    .Call("aos2", "MoveLast")
                    .Get("aos2", "RecordCount").Get("aos2", "AbsolutePosition").Get("aos2", "PercentPosition")
                    .Put("aos2", "AbsolutePosition", A.I4(0))
                    .Put("aos2", "PercentPosition", A.R4(50f))
                    .Call("aos2", "Close").Release("aos2");
                KeepPages(p, "after-select-muts");

                // (E) BeforeAndAfter state (negative Move from EOF) on Table Dynaset(2), Table Snapshot(4), SELECT Dynaset(2), SELECT Snapshot(4)
                foreach (var (tag, src, type) in new[]
                {
                    ("ba_t2", "TMain", Dao.OpenDynaset),
                    ("ba_t4", "TMain", Dao.OpenSnapshot),
                    ("ba_s2", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenDynaset),
                    ("ba_s4", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenSnapshot),
                })
                {
                    p.OpenRs(tag, "db", src, type)
                        .Call(tag, "MoveLast").Call(tag, "MoveNext") // EOF
                        .Call(tag, "Move", A.I4(-100))
                        .Get(tag, "BOF").Get(tag, "EOF").Get(tag, "AbsolutePosition").Get(tag, "PercentPosition")
                        .Call(tag, "Move", A.I4(0)).Get(tag, "BOF").Get(tag, "EOF")
                        .Call(tag, "Move", A.I4(1)).Get(tag, "BOF").Get(tag, "EOF")
                        .Call(tag, "Move", A.I4(-1)).Get(tag, "BOF").Get(tag, "EOF")
                        .Call(tag, "MoveNext").Get(tag, "BOF").Get(tag, "EOF")
                        .Call(tag, "MovePrevious").Get(tag, "BOF").Get(tag, "EOF")
                        .Call(tag, "MoveFirst").Get(tag, "BOF").Get(tag, "EOF").Get(tag, "Collect", A.Str("Id"))
                        .Call(tag, "Close").Release(tag);
                }

                // (F) Requery & Clone.Requery moves (closes RequeriedMove & CloneRequeryMove)
                p.OpenRs("rq", "db", "TMain", Dao.OpenDynaset)
                    .Call("rq", "MoveNext")
                    .Call("rq", "Requery")
                    .Call("rq", "MovePrevious").Get("rq", "BOF").Get("rq", "EOF")
                    .Call("rq", "Requery")
                    .Call("rq", "Move", A.I4(-1)).Get("rq", "BOF").Get("rq", "EOF")
                    .CallBind("cl", "rq", "Clone")
                    .Call("cl", "Requery")
                    .Call("cl", "MoveNext").Get("cl", "Collect", A.Str("Id"))
                    .Put("cl", "AbsolutePosition", A.I4(0)).Get("cl", "Collect", A.Str("Id"))
                    .Call("cl", "FindFirst", A.Str("Id = 2")).Get("cl", "NoMatch").Get("cl", "Collect", A.Str("Id"))
                    .Call("cl", "Close").Release("cl")
                    .Call("rq", "Close").Release("rq");

                // (G) FROM-less scalar SELECT 1 AS X at BOF/EOF -> AbsolutePosition & PercentPosition put
                p.OpenRs("sc", "db", "SELECT 1 AS X", Dao.OpenSnapshot)
                    .Call("sc", "MoveNext").Get("sc", "EOF")
                    .Put("sc", "AbsolutePosition", A.I4(0)).Get("sc", "EOF").Get("sc", "Collect", A.I4(0))
                    .Call("sc", "MovePrevious").Get("sc", "BOF")
                    .Put("sc", "PercentPosition", A.R4(0f)).Get("sc", "BOF").Get("sc", "Collect", A.I4(0))
                    .Call("sc", "Close").Release("sc");

                // (H) Residual WHERE SELECT Dynaset BEFORE first move -> AbsolutePosition & PercentPosition put
                p.OpenRs("rw", "db", "SELECT Id, Pad FROM TMulti WHERE Id Mod 2 = 0", Dao.OpenDynaset)
                    .Get("rw", "RecordCount")
                    .Put("rw", "AbsolutePosition", A.I4(0)).Get("rw", "AbsolutePosition").Get("rw", "Collect", A.Str("Id"))
                    .Put("rw", "PercentPosition", A.R4(50f)).Get("rw", "AbsolutePosition").Get("rw", "Collect", A.Str("Id"))
                    .Call("rw", "Close").Release("rw");

                // (I) Argument type coercions for AbsolutePosition, PercentPosition, Move, MoveLast, and StartBookmark
                foreach (var (tag, src, type) in new[]
                {
                    ("arg_t2", "TMain", Dao.OpenDynaset),
                    ("arg_s2", "SELECT Id, Num FROM TMain ORDER BY Id", Dao.OpenDynaset),
                })
                {
                    p.OpenRs(tag, "db", src, type).Call(tag, "MoveLast").Call(tag, "MoveFirst");
                    foreach (Arg v in new Arg[] { A.I2(1), A.UI1(1), A.Bool(false), A.R4(1.0f), A.Cy(1m), A.Date(1.0), A.R8(1e20), A.ByRef(A.I4(1)) })
                    {
                        p.Put(tag, "AbsolutePosition", v).Get(tag, "AbsolutePosition");
                    }
                    foreach (Arg v in new Arg[] { A.I2(50), A.UI1(50), A.Bool(false), A.Cy(50m), A.Date(50.0) })
                    {
                        p.Put(tag, "PercentPosition", v).Get(tag, "AbsolutePosition");
                    }
                    foreach (Arg v in new Arg[] { A.R4(1.0f), A.Cy(1m), A.Date(1.0) })
                    {
                        p.Call(tag, "MoveFirst").Call(tag, "Move", v).Get(tag, "AbsolutePosition");
                    }
                    foreach (Arg v in new Arg[] { A.I4(0), A.UI1(0), A.R8(0.0), A.Bool(false), A.Null, A.Empty, A.Str("0"), A.ByRef(A.I2(0), typed: true) })
                    {
                        p.Call(tag, "MoveLast", v);
                    }
                    // Non-bookmark StartBookmark forms on Move(rows, startBookmark)
                    p.Call(tag, "MoveFirst")
                        .Call(tag, "Move", A.I4(1), A.Str("abc"))
                        .Call(tag, "Move", A.I4(1), A.I4(0))
                        .Call(tag, "Move", A.I4(1), A.Bool(true))
                        .Call(tag, "Move", A.I4(int.MaxValue), A.Bytes(0x01, 0x00, 0x00, 0x00));
                    p.Call(tag, "Close").Release(tag);
                }

                // StartBookmark on Table(1)
                p.OpenRs("sbt1", "db", "TMain", Dao.OpenTable)
                    .Call("sbt1", "Move", A.I4(1), A.I4(0))
                    .Call("sbt1", "Move", A.I4(1), A.Bytes(0x01, 0x00, 0x00, 0x00))
                    .Call("sbt1", "Close").Release("sbt1");

                p.Call("db", "Close").Release("db").Release("eng");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. ADODB.Recordset.Open(actionSql) DML + Command + Saved Action QueryDefs (full keep: true)

    private static Probe AdoRsOpenActionDml(string format) =>
        new(Card, "ado-rs-open-action-dml-" + format, Refs,
            $"ADODB.Recordset.Open on DML action SQL (INSERT, UPDATE, DELETE, SELECT ... INTO, explicit AutoNumber INSERT, " +
            $"failing 3022/3134, ADODB.Command, and saved action QueryDefs) on {format.ToUpperInvariant()} across " +
            "adUseServer (2) and adUseClient (3), cursor/lock pairs (0,1)/(1,3)/(3,1)/(3,3)/(3,4), and options (-1, 1, 129), " +
            "retaining full database page bytes (nativeRead keep:true) before and after every statement.",
            p =>
            {
                p.Files("before").Modules("before-create");
                KeepPages(p, "input");
                OpenAdoConnection(p, "cn");
                p.Modules("after-create");

                // Succeeding INSERT across Server/Client, cursor/lock pairs, and options (-1, 1, 129)
                OpenAdoActionKeep(p, "ins-s01-def", "INSERT INTO TAct (Id, Name, Val) VALUES (10, 'ins-s01', 100)", loc: 2, cursor: 0, lockType: 1, opt: -1);
                OpenAdoActionKeep(p, "ins-s13-txt", "INSERT INTO TAct (Id, Name, Val) VALUES (11, 'ins-s13', 110)", loc: 2, cursor: 1, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "ins-s31-nor", "INSERT INTO TAct (Id, Name, Val) VALUES (12, 'ins-s31', 120)", loc: 2, cursor: 3, lockType: 1, opt: 129);
                OpenAdoActionKeep(p, "ins-c33-txt", "INSERT INTO TAct (Id, Name, Val) VALUES (13, 'ins-c33', 130)", loc: 3, cursor: 3, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "ins-c34-nor", "INSERT INTO TAct (Id, Name, Val) VALUES (14, 'ins-c34', 140)", loc: 3, cursor: 3, lockType: 4, opt: 129);

                // UPDATE across Server/Client
                OpenAdoActionKeep(p, "upd-s01-txt", "UPDATE TAct SET Val = Val + 5 WHERE Id = 1", loc: 2, cursor: 0, lockType: 1, opt: 1);
                OpenAdoActionKeep(p, "upd-c33-def", "UPDATE TAct SET Val = Val + 5 WHERE Id = 2", loc: 3, cursor: 3, lockType: 3, opt: -1);

                // DELETE across Server/Client (deleting rows actually inserted above: 11 and 13)
                OpenAdoActionKeep(p, "del-s13-txt", "DELETE FROM TAct WHERE Id = 11", loc: 2, cursor: 1, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "del-c31-txt", "DELETE FROM TAct WHERE Id = 13", loc: 3, cursor: 3, lockType: 1, opt: 1);

                // SELECT ... INTO
                OpenAdoActionKeep(p, "selinto-s01", "SELECT Id, Name, Val INTO TActCopy FROM TAct WHERE Id <= 3", loc: 2, cursor: 0, lockType: 1, opt: 1);

                // Explicit AutoNumber INSERT: succeeding and failing 3022
                OpenAdoActionKeep(p, "auto-ok", "INSERT INTO TActAuto (Id, Tag) VALUES (10, 'exp10')", loc: 2, cursor: 0, lockType: 1, opt: 1);
                OpenAdoActionKeep(p, "auto-dup", "INSERT INTO TActAuto (Id, Tag) VALUES (1, 'dup1')", loc: 2, cursor: 0, lockType: 1, opt: 1);

                // Failing DML: duplicate key 3022 (Server & Client) and syntax error 3134
                OpenAdoActionKeep(p, "err-dup-s", "INSERT INTO TAct (Id, Name, Val) VALUES (1, 'dup', 1)", loc: 2, cursor: 0, lockType: 1, opt: 1);
                OpenAdoActionKeep(p, "err-dup-c", "INSERT INTO TAct (Id, Name, Val) VALUES (1, 'dup', 1)", loc: 3, cursor: 3, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "err-syn-s", "INSERT INTO TAct (Id VALUES (99)", loc: 2, cursor: 0, lockType: 1, opt: 1);

                // ADODB.Command passed to rs.Open(cmd) (text INSERT on Server & Client, saved action QueryDef via adCmdStoredProc)
                OpenAdoCommandActionKeep(p, "cmd-ins-s", "INSERT INTO TAct (Id, Name, Val) VALUES (20, 'cmd-s', 200)", cmdType: 1, loc: 2);
                OpenAdoCommandActionKeep(p, "cmd-ins-c", "INSERT INTO TAct (Id, Name, Val) VALUES (21, 'cmd-c', 210)", cmdType: 1, loc: 3);
                OpenAdoCommandActionKeep(p, "cmd-qins", "QActIns", cmdType: 4, loc: 2);

                // Saved action QueryDef by name directly to rs.Open (adCmdStoredProc=4 and adCmdUnknown=8)
                OpenAdoActionKeep(p, "qdef-qupd", "QActUpd", loc: 2, cursor: 0, lockType: 1, opt: 4);
                OpenAdoActionKeep(p, "qdef-qdel", "QActDel", loc: 2, cursor: 0, lockType: 1, opt: 8);

                // Read back final table states
                ReadAdoTable(p, "ver_tact", "SELECT Id, Name, Val FROM TAct ORDER BY Id");
                ReadAdoTable(p, "ver_auto", "SELECT Id, Tag FROM TActAuto ORDER BY Id");
                ReadAdoTable(p, "ver_copy", "SELECT Id, Name, Val FROM TActCopy ORDER BY Id");

                p.Call("cn", "Close").Release("cn");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 7. ADODB.Recordset.Open(ddlSql) DDL + Command DDL (full keep: true)

    private static Probe AdoRsOpenActionDdl(string format) =>
        new(Card, "ado-rs-open-action-ddl-" + format, Refs,
            $"ADODB.Recordset.Open on DDL statements (CREATE TABLE, ALTER TABLE, CREATE INDEX, DROP INDEX, DROP TABLE, " +
            $"failing 3010/3376, and ADODB.Command DDL) on {format.ToUpperInvariant()} across adUseServer (2) and adUseClient (3), " +
            "retaining full database and catalog page bytes (nativeRead keep:true) before and after every statement.",
            p =>
            {
                p.Files("before").Modules("before-create");
                KeepPages(p, "input");
                OpenAdoConnection(p, "cn");
                p.Modules("after-create");

                OpenAdoActionKeep(p, "create-tbl", "CREATE TABLE TDdl (Id INTEGER CONSTRAINT PK_TDdl PRIMARY KEY, Name TEXT(20))", loc: 2, cursor: 0, lockType: 1, opt: -1);
                OpenAdoActionKeep(p, "alter-tbl", "ALTER TABLE TDdl ADD COLUMN Tag TEXT(30)", loc: 2, cursor: 1, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "create-idx", "CREATE INDEX IX_TDdl_Name ON TDdl (Name)", loc: 3, cursor: 3, lockType: 3, opt: 1);
                OpenAdoActionKeep(p, "ins-ddl", "INSERT INTO TDdl (Id, Name, Tag) VALUES (1, 'a', 't1')", loc: 2, cursor: 0, lockType: 1, opt: 1);
                ReadAdoTable(p, "ver_ddl", "SELECT Id, Name, Tag FROM TDdl ORDER BY Id");
                OpenAdoActionKeep(p, "drop-idx-nor", "DROP INDEX IX_TDdl_Name ON TDdl", loc: 2, cursor: 0, lockType: 1, opt: 129);
                OpenAdoActionKeep(p, "drop-idx", "DROP INDEX IX_TDdl_Name ON TDdl", loc: 2, cursor: 0, lockType: 1, opt: 1);
                OpenAdoActionKeep(p, "drop-tbl", "DROP TABLE TDdl", loc: 3, cursor: 3, lockType: 1, opt: 1);

                // Failing DDL: table already exists & table does not exist
                OpenAdoActionKeep(p, "err-exists", "CREATE TABLE TAct (Id INTEGER)", loc: 2, cursor: 0, lockType: 1, opt: 1);
                OpenAdoActionKeep(p, "err-nosuch", "DROP TABLE NoSuchTable", loc: 2, cursor: 0, lockType: 1, opt: 1);

                // ADODB.Command DDL
                OpenAdoCommandActionKeep(p, "cmd-create", "CREATE TABLE TDdlCmd (Id INTEGER)", cmdType: 1, loc: 2);
                OpenAdoCommandActionKeep(p, "cmd-drop", "DROP TABLE TDdlCmd", cmdType: 1, loc: 2);

                p.Call("cn", "Close").Release("cn");
                KeepPages(p, "closed");
                p.Files("after", keep: true).Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 8. Bonus follow-up: ADODB.Connection.Properties("Jet OLEDB:Page Timeout").Value put semantics

    private static Probe AdoPageTimeoutPut(string format) =>
        new(Card, "ado-page-timeout-put-" + format, Refs,
            $"ADODB.Connection.Properties('Jet OLEDB:Page Timeout').Value put semantics on {format.ToUpperInvariant()}: " +
            "lookup before Open, initial Value/Type/Attributes while open, puts with I4(1000), I2(2000), I4(0), I4(-1), " +
            "'abc', '1500', Null, Empty, Bool(true), R8(2500.5), Connection.Errors clearing on valid put after error, " +
            "and read/put on a held Property reference after Connection.Close().",
            p =>
            {
                p.Files("before").Modules("before-create")
                    .Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .GetBind("p0", "cn", "Properties")
                    .Get("p0", "Item", A.Str("Jet OLEDB:Page Timeout")) // expected not found before Open
                    .Item("ds", "p0", A.Str("Data Source"))
                    .Put("ds", "Value", A.In("main"))
                    .Release("ds").Release("p0")
                    .Call("cn", "Open");
                p.Modules("after-create");

                // Bind open session Property "Jet OLEDB:Page Timeout"
                p.GetBind("props", "cn", "Properties")
                    .Item("pt", "props", A.Str("Jet OLEDB:Page Timeout"))
                    .Release("props")
                    .Get("pt", "Name").Get("pt", "Type").Get("pt", "Attributes").Get("pt", "Value");

                // Trigger a prior error in cn.Errors, then test valid put to see whether cn.Errors clears
                p.Call("cn", "Execute", A.Str("SELECT * FROM NoSuchTableForErr"));
                ReadAdoErrors(p);

                Arg[] testValues =
                [
                    A.I4(1000),
                    A.I2(2000),
                    A.I4(0),
                    A.I4(-1),
                    A.Str("abc"),
                    A.Str("1500"),
                    A.Null,
                    A.Empty,
                    A.Bool(true),
                    A.R8(2500.5),
                    A.I4(3000), // valid put after error cases: check whether cn.Errors clears!
                ];
                foreach (Arg val in testValues)
                {
                    p.Put("pt", "Value", val)
                        .Get("pt", "Value");
                    ReadAdoErrors(p);
                }

                // Close connection while holding Property reference pt, then get & put pt.Value
                p.Call("cn", "Close")
                    .Get("pt", "Value")
                    .Put("pt", "Value", A.I4(500));
                ReadAdoErrors(p);

                p.Release("pt").Release("cn").Files("after").Modules("end");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, FullReadBytes, keep: true)
            .NativeClose("pages");

    private static void OpenAdoConnection(P p, string cn) =>
        p.Create("ADODB.Connection", cn)
            .Put(cn, "Provider", A.Str(AceProvider))
            .GetBind(cn + "_p", cn, "Properties")
            .Item(cn + "_ds", cn + "_p", A.Str("Data Source"))
            .Put(cn + "_ds", "Value", A.In("main"))
            .Release(cn + "_ds").Release(cn + "_p")
            .Call(cn, "Open");

    private static void ReadAdoErrors(P p, string cn = "cn") =>
        p.GetBind("cerrs", cn, "Errors")
            .Get("cerrs", "Count")
            .Each("cerrs", "ce", 16, b => b
                .Get("ce", "Number")
                .Get("ce", "Description")
                .Get("ce", "Source")
                .Get("ce", "NativeError")
                .Get("ce", "SQLState"))
            .Release("cerrs");

    private static void OpenAdoActionKeep(P p, string label, string sql, int loc, int cursor, int lockType, int opt)
    {
        p.Create("ADODB.Recordset", "rs")
            .Put("rs", "CursorLocation", A.I4(loc));
        if (opt == -1)
        {
            p.Call("rs", "Open", A.Str(sql), A.Obj("cn"), A.I4(cursor), A.I4(lockType));
        }
        else
        {
            p.Call("rs", "Open", A.Str(sql), A.Obj("cn"), A.I4(cursor), A.I4(lockType), A.I4(opt));
        }
        InspectClosedActionRs(p);
        ReadAdoErrors(p);
        p.Release("rs");
        KeepPages(p, label);
    }

    private static void OpenAdoCommandActionKeep(P p, string label, string text, int cmdType, int loc)
    {
        p.Create("ADODB.Command", "cmd")
            .PutRef("cmd", "ActiveConnection", "cn")
            .Put("cmd", "CommandText", A.Str(text))
            .Put("cmd", "CommandType", A.I4(cmdType))
            .Create("ADODB.Recordset", "rs")
            .Put("rs", "CursorLocation", A.I4(loc))
            .Call("rs", "Open", A.Obj("cmd"));
        InspectClosedActionRs(p);
        ReadAdoErrors(p);
        p.Release("rs").Release("cmd");
        KeepPages(p, label);
    }

    private static void InspectClosedActionRs(P p)
    {
        p.Get("rs", "State")
            .Get("rs", "CursorLocation")
            .Get("rs", "CursorType")
            .Get("rs", "LockType")
            .Get("rs", "BOF")
            .Get("rs", "EOF")
            .Get("rs", "RecordCount")
            .GetBind("rsf", "rs", "Fields").Get("rsf", "Count").Release("rsf");
    }

    private static void ReadAdoTable(P p, string rs, string sql)
    {
        p.Create("ADODB.Recordset", rs)
            .Call(rs, "Open", A.Str(sql), A.Obj("cn"), A.I4(3), A.I4(1), A.I4(1))
            .Get(rs, "EOF")
            .Call(rs, "GetRows")
            .Call(rs, "Close")
            .Release(rs);
    }
}
