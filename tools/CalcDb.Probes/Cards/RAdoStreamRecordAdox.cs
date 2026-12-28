using System.Text;

namespace CalcDb.Probes.Cards;

/// <summary>
/// Phase B Oracle Batch 4 (<c>P1.3</c> + Wave 208 Track 2 <c>M-03</c>): 4 standard <c>native-idispatch/x64</c>
/// comparable probes in <c>probes/r-ado-stream-record-adox/</c>:
/// <list type="bullet">
/// <item><c>ado-stream-utf8-surrogates-copyto-accdb</c>: <c>ADODB.Stream</c> UTF-8 counted <c>ReadText(n)</c> across
/// 1/2/3/4-byte UTF-8 chars (incl. U+1F600), lone surrogate <c>\uD800</c>, mid-stream <c>WriteText</c> overwrite &amp;
/// <c>SetEOS</c>, BOM-only stream, non-EOS <c>SkipLine</c>, mixed-charset <c>CopyTo</c>, mode violations, and
/// overlapping self-<c>CopyTo</c>.</item>
/// <item><c>ado-record-and-mspersist-edges-accdb</c>: <c>ADODB.Record</c> lifecycle &amp; errors plus <c>MSPersist</c>
/// (<c>adPersistADTG=0</c>, <c>adPersistXML=1</c>) multi-table JOIN save/reload, pending update-to-<c>Null</c> in client
/// batch <c>(3,3,4)</c>, and truncated ADTG reload error fields.</item>
/// <item><c>adox-live-append-and-openschema-restrictions-accdb</c>: <c>ADOX.Catalog</c> live <c>Columns.Append</c>,
/// <c>Indexes.Append/Delete</c>, <c>Keys.Append/Delete</c> (PK + FK), <c>Views.Append/Delete</c>,
/// <c>Procedures.Append/Delete</c>, table-in-use error, and <c>ADODB.Connection.OpenSchema</c>
/// <c>VT_ARRAY|VT_VARIANT</c> restrictions across all 5 schema rowsets + invalid restriction error fields, with
/// <c>keep: true</c> before/after pages and DAO reopen verification.</item>
/// <item><c>compact-3page-250col-tabledef-accdb</c>: 250-column ACCDB <c>Wide250</c> (&gt;8,500 B true &gt;=3-page
/// TableDef), 3 rows, drop 2 columns (<c>C050</c>, <c>C150</c>), <c>CompactDatabase</c> with <c>keep: true</c> before/after
/// pages, and DAO reopen readback (<c>Fields.Count == 248</c> + row readback).</item>
/// </list>
/// </summary>
public sealed class RAdoStreamRecordAdox : ICard
{
    private const string Card = "r-ado-stream-record-adox";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const int FullReadBytes = 524288;

    private static readonly string[] StreamRefs = ["P1.3", "R-ADO-1", "ADO-STREAM", "W-09"];
    private static readonly string[] RecordPersistRefs = ["P1.3", "R-ADO-1", "ADO-RECORD", "ADO-PERSIST", "W-09"];
    private static readonly string[] AdoxSchemaRefs = ["P1.3", "R-ADO-1", "ADO-SCHEMA", "R-CAT-1", "W-09"];
    private static readonly string[] Compact3PageRefs = ["P1.3", "M-03", "R-REBUILD-1", "RB-CLEAN", "II-04", "II-06", "W-07"];

    private sealed class Names
    {
        private int _n;
        public string Next(string prefix) => $"{prefix}{++_n}";
    }

    public IEnumerable<Probe> Probes()
    {
        yield return AdoStreamProbe();
        yield return AdoRecordAndMsPersistProbe();
        yield return AdoxLiveAndOpenSchemaProbe();
        yield return Compact3Page250ColTableDefProbe();
    }

    // =========================================================================
    // 1. ADODB.Stream UTF-8 counted ReadText, lone surrogate, overwrite, BOM-only, SkipLine, CopyTo
    // =========================================================================

    private static Probe AdoStreamProbe() => new(
        Card,
        "ado-stream-utf8-surrogates-copyto-accdb",
        StreamRefs,
        "ADODB.Stream edge corpus: UTF-8 counted ReadText(n) across 1/2/3/4-byte UTF-8 chars (A, e-acute, U+4E2D, U+1F600, Z) + raw bytes; writing lone surrogate \\uD800 in utf-8 and unicode; mid-stream WriteText overwrite and SetEOS; BOM-only utf-8 stream; non-EOS SkipLine and LineSeparator; mixed-charset (utf-8 <-> unicode) CopyTo; read/write/closed mode violations; and overlapping self-CopyTo.",
        p =>
        {
            p.Files("before-open")
                .Create("ADODB.Stream", "st")
                .Modules("after-stream-create");

            // 1A. UTF-8 counted ReadText(n) across 1/2/3/4-byte UTF-8 chars (including U+1F600 surrogate pair)
            p.Put("st", "Type", A.I4(2)) // adTypeText
                .Put("st", "Charset", A.Str("utf-8"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("A\u00E9\u4E2D\U0001F600Z"))
                .Get("st", "Size").Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0));
            for (int i = 0; i < 7; i++)
            {
                p.Call("st", "ReadText", A.I4(1)).Get("st", "Position").Get("st", "EOS");
            }
            p.Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(2)).Get("st", "Position")
                .Call("st", "ReadText", A.I4(2)).Get("st", "Position")
                .Call("st", "ReadText", A.I4(2)).Get("st", "Position")
                .Call("st", "ReadText", A.I4(2)).Get("st", "Position")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                // Inspect raw UTF-8 + BOM bytes via binary view
                .Put("st", "Position", A.I4(0))
                .Put("st", "Type", A.I4(1)) // adTypeBinary
                .Call("st", "Read", A.I4(-1))
                .Call("st", "Close");

            // 1B. Writing lone surrogate (\uD800) into utf-8 and unicode streams
            foreach (string cs in new[] { "utf-8", "unicode" })
            {
                p.Put("st", "Type", A.I4(2))
                    .Put("st", "Charset", A.Str(cs))
                    .Call("st", "Open")
                    .Call("st", "WriteText", A.Str("A\uD800B"))
                    .Get("st", "Size").Get("st", "Position")
                    .Put("st", "Position", A.I4(0))
                    .Call("st", "ReadText", A.I4(-1))
                    .Put("st", "Position", A.I4(0))
                    .Put("st", "Type", A.I4(1))
                    .Call("st", "Read", A.I4(-1))
                    .Call("st", "Close");
            }

            // 1C. Mid-stream WriteText overwrite (Position reset) and SetEOS in unicode & utf-8
            p.Put("st", "Type", A.I4(2))
                .Put("st", "Charset", A.Str("unicode"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("ABCDEFGH"))
                .Get("st", "Size").Get("st", "Position")
                // Unicode BOM is 2 bytes + 2 chars (4 bytes) = byte offset 6
                .Put("st", "Position", A.I4(6))
                .Call("st", "WriteText", A.Str("xy"))
                .Get("st", "Size").Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Put("st", "Position", A.I4(10))
                .Call("st", "SetEOS")
                .Get("st", "Size").Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Call("st", "Close");

            p.Put("st", "Type", A.I4(2))
                .Put("st", "Charset", A.Str("utf-8"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("ABCDEFGH"))
                .Get("st", "Size").Get("st", "Position")
                // UTF-8 BOM is 3 bytes + 2 ASCII chars = byte offset 5
                .Put("st", "Position", A.I4(5))
                .Call("st", "WriteText", A.Str("xy"))
                .Get("st", "Size").Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Call("st", "Close");

            // 1D. BOM-only UTF-8 stream
            p.Put("st", "Type", A.I4(1))
                .Call("st", "Open")
                .Call("st", "Write", A.Bytes(0xEF, 0xBB, 0xBF))
                .Put("st", "Position", A.I4(0))
                .Put("st", "Type", A.I4(2))
                .Put("st", "Charset", A.Str("utf-8"))
                .Get("st", "Size").Get("st", "Position").Get("st", "EOS")
                .Call("st", "ReadText", A.I4(1)).Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1)).Get("st", "Position").Get("st", "EOS")
                .Put("st", "Position", A.I4(0))
                .Call("st", "SkipLine").Get("st", "Position").Get("st", "EOS")
                .Call("st", "Close");

            // 1E. Non-EOS SkipLine and LineSeparator
            p.Put("st", "Type", A.I4(2))
                .Put("st", "Charset", A.Str("utf-8"))
                .Put("st", "LineSeparator", A.I4(-1)) // adCRLF
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("line1\r\nline2\r\nline3"))
                .Put("st", "Position", A.I4(0))
                .Call("st", "SkipLine").Get("st", "Position").Get("st", "EOS")
                .Call("st", "ReadText", A.I4(-2)) // adReadLine
                .Get("st", "Position").Get("st", "EOS")
                .Call("st", "SkipLine").Get("st", "Position").Get("st", "EOS")
                .Call("st", "SkipLine").Get("st", "Position").Get("st", "EOS") // at EOS
                .Call("st", "Close");

            // 1F. Mixed-charset CopyTo (utf-8 -> unicode, unicode -> utf-8, counted and full)
            p.Create("ADODB.Stream", "dst")
                .Put("st", "Type", A.I4(2)).Put("st", "Charset", A.Str("utf-8")).Call("st", "Open")
                .Call("st", "WriteText", A.Str("Hi\u00E9\u4E2D!"))
                .Put("st", "Position", A.I4(0))
                .Put("dst", "Type", A.I4(2)).Put("dst", "Charset", A.Str("unicode")).Call("dst", "Open")
                .Call("st", "CopyTo", A.Obj("dst"), A.I4(3))
                .Get("st", "Position").Get("dst", "Size").Get("dst", "Position")
                .Put("dst", "Position", A.I4(0)).Call("dst", "ReadText", A.I4(-1))
                .Call("dst", "Close")
                .Put("st", "Position", A.I4(0))
                .Put("dst", "Type", A.I4(2)).Put("dst", "Charset", A.Str("unicode")).Call("dst", "Open")
                .Call("st", "CopyTo", A.Obj("dst"))
                .Get("st", "Position").Get("st", "EOS").Get("dst", "Size").Get("dst", "Position")
                .Put("dst", "Position", A.I4(0)).Call("dst", "ReadText", A.I4(-1))
                .Call("dst", "Close").Call("st", "Close");

            p.Put("st", "Type", A.I4(2)).Put("st", "Charset", A.Str("unicode")).Call("st", "Open")
                .Call("st", "WriteText", A.Str("Hi\u00E9\u4E2D!"))
                .Put("st", "Position", A.I4(0))
                .Put("dst", "Type", A.I4(2)).Put("dst", "Charset", A.Str("utf-8")).Call("dst", "Open")
                .Call("st", "CopyTo", A.Obj("dst"))
                .Get("dst", "Size").Get("dst", "Position")
                .Put("dst", "Position", A.I4(0)).Call("dst", "ReadText", A.I4(-1))
                .Call("dst", "Close").Call("st", "Close");

            // 1G. Mode violations & closed-stream errors
            p.Call("st", "ReadText", A.I4(1))
                .Call("st", "WriteText", A.Str("closed"))
                .Call("st", "CopyTo", A.Obj("dst"));

            p.Put("st", "Mode", A.I4(1)) // adModeRead
                .Put("st", "Type", A.I4(2)).Put("st", "Charset", A.Str("utf-8"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("denied"))
                .Call("st", "SetEOS")
                .Call("st", "Close");

            p.Put("st", "Mode", A.I4(2)) // adModeWrite
                .Put("st", "Type", A.I4(2)).Put("st", "Charset", A.Str("utf-8"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("write-only"))
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Call("st", "Close");

            // 1H. Overlapping self-CopyTo (bounded count & full)
            p.Put("st", "Mode", A.I4(3)) // adModeReadWrite
                .Put("st", "Type", A.I4(2)).Put("st", "Charset", A.Str("unicode"))
                .Call("st", "Open")
                .Call("st", "WriteText", A.Str("12345678"))
                .Put("st", "Position", A.I4(6))
                .Call("st", "CopyTo", A.Obj("st"), A.I4(4))
                .Get("st", "Size").Get("st", "Position")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Put("st", "Position", A.I4(0))
                .Call("st", "CopyTo", A.Obj("st"))
                .Get("st", "Size").Get("st", "Position")
                .Put("st", "Position", A.I4(0))
                .Call("st", "ReadText", A.I4(-1))
                .Call("st", "Close")
                .Release("dst").Release("st")
                .Files("after-close");
        });

    // =========================================================================
    // 2. ADODB.Record & MSPersist (ADTG/XML multi-table JOIN, update-to-Null, truncated ADTG)
    // =========================================================================

    private static Probe AdoRecordAndMsPersistProbe() => new(
        Card,
        "ado-record-and-mspersist-edges-accdb",
        RecordPersistRefs,
        "ADODB.Record initial Mode/State/RecordType, missing URL Open error, Open on active ADODB.Recordset; plus MSPersist (adPersistADTG=0 & adPersistXML=1) Save/reload for multi-table INNER JOIN, pending update-to-Null in client batch (3,3,4) before Save, and truncated ADTG reload error fields.",
        p =>
        {
            var n = new Names();
            const string dbFile = "ado-rec-persist.accdb";

            // Seed ACCDB with P & C tables via DAO
            p.EngineLite()
                .CallBind("db", "eng", "CreateDatabase", A.Out(dbFile), A.Str(Dao.LangGeneral), A.I4(Dao.Version120))
                .Call("db", "Execute", A.Str("CREATE TABLE P (PID LONG CONSTRAINT PK_P PRIMARY KEY, PName TEXT(30))"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("CREATE TABLE C (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG, MemoTxt TEXT(30), Amount LONG)"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO P VALUES (1, 'Alpha')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO P VALUES (2, 'Beta')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO C VALUES (10, 1, 'first', 100)"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO C VALUES (20, 1, 'second', 200)"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO C VALUES (30, 2, 'third', 300)"), A.I4(Dao.FailOnError))
                .Call("db", "Close").Release("db").Release("eng");

            // ADODB.Record initial properties & missing URL Open
            p.Create("ADODB.Record", "rec")
                .Get("rec", "State")
                .Get("rec", "Mode")
                .Get("rec", "RecordType")
                .Get("rec", "Source")
                .Call("rec", "Open", A.Out("no-such-record-file.txt"))
                .Get("rec", "State");

            // Open ADODB.Connection on seeded ACCDB
            p.Create("ADODB.Connection", "cn")
                .Put("cn", "Provider", A.Str(AceProvider))
                .Put("cn", "Mode", A.I4(3))
                .Call("cn", "Open", A.Out(dbFile));

            // Open ADODB.Record from an active Recordset positioned on row 1
            p.Create("ADODB.Recordset", "rsp")
                .Put("rsp", "CursorLocation", A.I4(3))
                .Call("rsp", "Open", A.Str("SELECT PID, PName FROM P ORDER BY PID"), A.Obj("cn"), A.I4(3), A.I4(4), A.I4(1))
                .Call("rec", "Open", A.Obj("rsp"))
                .Get("rec", "State")
                .Get("rec", "Mode")
                .Get("rec", "RecordType")
                .GetBind("rflds", "rec", "Fields")
                .Get("rflds", "Count")
                .Each("rflds", "rf", 16, b => b.Get("rf", "Name").Get("rf", "Type").Get("rf", "Value"))
                .Release("rflds")
                .Call("rec", "Close").Release("rec")
                .Call("rsp", "Close").Release("rsp");

            // MSPersist 1: Multi-table INNER JOIN Save (ADTG=0 & XML=1) and reload
            p.Create("ADODB.Recordset", "rsj")
                .Put("rsj", "CursorLocation", A.I4(3))
                .Call("rsj", "Open",
                    A.Str("SELECT P.PID, P.PName, C.CID, C.MemoTxt, C.Amount FROM P INNER JOIN C ON P.PID = C.PID ORDER BY C.CID"),
                    A.Obj("cn"), A.I4(3), A.I4(4), A.I4(1))
                .Get("rsj", "RecordCount")
                .Call("rsj", "Save", A.Out("join.adtg"), A.I4(0))
                .Call("rsj", "Save", A.Out("join.xml"), A.I4(1))
                .Call("rsj", "Close").Release("rsj");

            foreach (string persisted in new[] { "join.adtg", "join.xml" })
            {
                string rs = n.Next("rsload");
                p.Create("ADODB.Recordset", rs)
                    .Put(rs, "CursorLocation", A.I4(3))
                    .Call(rs, "Open", A.Out(persisted), A.Missing, A.I4(3), A.I4(4), A.I4(256 /*adCmdFile*/))
                    .Get(rs, "RecordCount");
                AdoDumpFieldsAndRows(p, rs, 16, n);
                p.Call(rs, "Close").Release(rs);
            }

            // MSPersist 2: Client batch (3,3,4) pending update-to-Null before Save (ADTG=0 & XML=1) + reload
            p.Create("ADODB.Recordset", "rsu")
                .Put("rsu", "CursorLocation", A.I4(3))
                .Call("rsu", "Open", A.Str("SELECT CID, PID, MemoTxt, Amount FROM C ORDER BY CID"), A.Obj("cn"), A.I4(3), A.I4(4), A.I4(1))
                .GetBind("uflds", "rsu", "Fields")
                .Item("uf_note", "uflds", A.Str("MemoTxt"))
                .Item("uf_val", "uflds", A.Str("Amount"))
                .Put("uf_note", "Value", A.Null)
                .Put("uf_val", "Value", A.Null)
                .Call("rsu", "Update")
                .Get("rsu", "Status")
                .Release("uf_val").Release("uf_note").Release("uflds")
                .Call("rsu", "Save", A.Out("upd-null.adtg"), A.I4(0))
                .Call("rsu", "Save", A.Out("upd-null.xml"), A.I4(1))
                .Call("rsu", "Close").Release("rsu");

            foreach (string persisted in new[] { "upd-null.adtg", "upd-null.xml" })
            {
                string rs = n.Next("rsun");
                string fls = n.Next("fls");
                string fNote = n.Next("fn");
                string fVal = n.Next("fv");
                p.Create("ADODB.Recordset", rs)
                    .Put(rs, "CursorLocation", A.I4(3))
                    .Call(rs, "Open", A.Out(persisted), A.Missing, A.I4(3), A.I4(4), A.I4(256))
                    .Get(rs, "RecordCount")
                    .Get(rs, "Status")
                    .GetBind(fls, rs, "Fields")
                    .Item(fNote, fls, A.Str("MemoTxt"))
                    .Item(fVal, fls, A.Str("Amount"))
                    .Get(fNote, "Value").Get(fNote, "OriginalValue").Get(fNote, "UnderlyingValue")
                    .Get(fVal, "Value").Get(fVal, "OriginalValue").Get(fVal, "UnderlyingValue")
                    .Release(fVal).Release(fNote).Release(fls)
                    .Put(rs, "Filter", A.I4(2)) // adFilterPendingRecords
                    .Get(rs, "RecordCount")
                    .Call(rs, "Close").Release(rs);
            }

            // MSPersist 3: Truncated ADTG reload error
            p.Create("ADODB.Stream", "st_in")
                .Put("st_in", "Type", A.I4(1))
                .Call("st_in", "Open")
                .Call("st_in", "LoadFromFile", A.Out("join.adtg"))
                .Put("st_in", "Position", A.I4(24))
                .Call("st_in", "SetEOS")
                .Call("st_in", "SaveToFile", A.Out("truncated.adtg"), A.I4(2 /*adSaveCreateOverWrite*/))
                .Call("st_in", "Close").Release("st_in");

            p.Create("ADODB.Recordset", "rstrunc")
                .Put("rstrunc", "CursorLocation", A.I4(3))
                .Call("rstrunc", "Open", A.Out("truncated.adtg"), A.Missing, A.I4(3), A.I4(4), A.I4(256))
                .Get("rstrunc", "State")
                .Release("rstrunc");

            p.Call("cn", "Close").Release("cn")
                .Files("after-close", keep: true);
        });

    // =========================================================================
    // 3. ADOX.Catalog live Append/Delete + ADODB.Connection.OpenSchema VT_ARRAY|VT_VARIANT restrictions
    // =========================================================================

    private static Probe AdoxLiveAndOpenSchemaProbe() => new(
        Card,
        "adox-live-append-and-openschema-restrictions-accdb",
        AdoxSchemaRefs,
        "ADOX.Catalog live Columns.Append (nullable/not-null/default), Indexes.Append/Delete, Keys.Append/Delete (PK+FK), Views.Append/Delete, Procedures.Append/Delete, table-in-use error; plus ADODB.Connection.OpenSchema VT_ARRAY|VT_VARIANT restriction arrays across adSchemaTables(20), adSchemaColumns(4), adSchemaIndexes(12), adSchemaForeignKeys(27), adSchemaPrimaryKeys(28) and error fields (SQLState/NativeError/Source/HelpContext), with keep:true pages and DAO reopen verification.",
        p =>
        {
            var n = new Names();
            const string dbFile = "adox-live.accdb";

            // Seed ParentT & ChildT via DAO, then keep all before-ADOX pages
            p.EngineLite()
                .CallBind("db", "eng", "CreateDatabase", A.Out(dbFile), A.Str(Dao.LangGeneral), A.I4(Dao.Version120))
                .Call("db", "Execute", A.Str("CREATE TABLE ParentT (PID LONG CONSTRAINT PK_ParentT PRIMARY KEY, PCode TEXT(10))"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("CREATE TABLE ChildT (CID LONG CONSTRAINT PK_ChildT PRIMARY KEY, PID LONG, Label TEXT(20))"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO ParentT VALUES (1, 'P1')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO ParentT VALUES (2, 'P2')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO ChildT VALUES (10, 1, 'L1')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO ChildT VALUES (20, 2, 'L2')"), A.I4(Dao.FailOnError))
                .Call("db", "Close").Release("db").Release("eng");
            KeepWorkPages(p, "before-adox", n.Next("pg"), dbFile);

            // Open ADODB.Connection + ADOX.Catalog
            p.Create("ADODB.Connection", "cn")
                .Put("cn", "Provider", A.Str(AceProvider))
                .Put("cn", "Mode", A.I4(3))
                .Call("cn", "Open", A.Out(dbFile))
                .Create("ADOX.Catalog", "cat")
                .PutRef("cat", "ActiveConnection", "cn");

            // 3A. Live Columns.Append on populated ChildT (nullable, not-null without default, nullable with default)
            p.GetBind("tbls", "cat", "Tables")
                .Item("tChild", "tbls", A.Str("ChildT"))
                .GetBind("cCols", "tChild", "Columns");

            // Nullable Long column
            p.Create("ADOX.Column", "colNull")
                .Put("colNull", "Name", A.Str("ColNull"))
                .Put("colNull", "Type", A.I4(3)) // adInteger
                .Put("colNull", "Attributes", A.I4(2)) // adColNullable
                .Call("cCols", "Append", A.Obj("colNull"))
                .Release("colNull");
            DumpAdoErrors(p, "cn", n);

            // Not-null text column on populated ChildT
            p.Create("ADOX.Column", "colReq")
                .Put("colReq", "Name", A.Str("ColReq"))
                .Put("colReq", "Type", A.I4(202)) // adVarWChar
                .Put("colReq", "DefinedSize", A.I4(15))
                .Put("colReq", "Attributes", A.I4(0))
                .Call("cCols", "Append", A.Obj("colReq"))
                .Release("colReq");
            DumpAdoErrors(p, "cn", n);

            // Column with Default property (ParentCatalog bound so Jet Default property is accessible)
            p.Create("ADOX.Column", "colDef")
                .Put("colDef", "Name", A.Str("ColDef"))
                .Put("colDef", "Type", A.I4(3))
                .Put("colDef", "Attributes", A.I4(2))
                .PutRef("colDef", "ParentCatalog", "cat")
                .GetBind("cdProps", "colDef", "Properties")
                .Item("cdDefProp", "cdProps", A.Str("Default"))
                .Put("cdDefProp", "Value", A.Str("42"))
                .Release("cdDefProp").Release("cdProps")
                .Call("cCols", "Append", A.Obj("colDef"))
                .Release("colDef");
            DumpAdoErrors(p, "cn", n);

            // 3B. Live Indexes.Append & Delete on ChildT
            p.GetBind("cIxs", "tChild", "Indexes")
                .Create("ADOX.Index", "ix1")
                .Put("ix1", "Name", A.Str("IX_Label"))
                .GetBind("ix1Cols", "ix1", "Columns")
                .Call("ix1Cols", "Append", A.Str("Label"))
                .Release("ix1Cols")
                .Call("cIxs", "Append", A.Obj("ix1"))
                .Release("ix1");
            DumpAdoErrors(p, "cn", n);

            p.Each("cIxs", "ixit", 16, b => b.Get("ixit", "Name").Get("ixit", "PrimaryKey").Get("ixit", "Unique").Get("ixit", "IndexNulls"));

            p.Call("cIxs", "Delete", A.Str("IX_Label"));
            DumpAdoErrors(p, "cn", n);

            p.Create("ADOX.Index", "ix2")
                .Put("ix2", "Name", A.Str("IX_Label2"))
                .GetBind("ix2Cols", "ix2", "Columns")
                .Call("ix2Cols", "Append", A.Str("Label"))
                .Release("ix2Cols")
                .Call("cIxs", "Append", A.Obj("ix2"))
                .Release("ix2")
                .Release("cIxs").Release("cCols");
            DumpAdoErrors(p, "cn", n);

            // 3C. Live Keys.Append & Delete (PK + FK on live tables)
            p.Create("ADOX.Table", "tNew")
                .Put("tNew", "Name", A.Str("Child2"))
                .GetBind("tNewCols", "tNew", "Columns")
                .Call("tNewCols", "Append", A.Str("K1"), A.I4(3))
                .Call("tNewCols", "Append", A.Str("PID"), A.I4(3))
                .Release("tNewCols")
                .Call("tbls", "Append", A.Obj("tNew"))
                .Release("tNew");
            DumpAdoErrors(p, "cn", n);

            // Re-fetch live Child2 from catalog and append PK + FK keys
            p.Item("tChild2", "tbls", A.Str("Child2"))
                .GetBind("c2Keys", "tChild2", "Keys")
                .Create("ADOX.Key", "kPk")
                .Put("kPk", "Name", A.Str("PK_Child2"))
                .Put("kPk", "Type", A.I4(1)) // adKeyPrimary
                .GetBind("kPkCols", "kPk", "Columns")
                .Call("kPkCols", "Append", A.Str("K1"))
                .Release("kPkCols")
                .Call("c2Keys", "Append", A.Obj("kPk"))
                .Release("kPk");
            DumpAdoErrors(p, "cn", n);

            p.Create("ADOX.Key", "kFk")
                .Put("kFk", "Name", A.Str("FK_Child2_Parent"))
                .Put("kFk", "Type", A.I4(2)) // adKeyForeign
                .Put("kFk", "RelatedTable", A.Str("ParentT"))
                .GetBind("kFkCols", "kFk", "Columns")
                .Call("kFkCols", "Append", A.Str("PID"))
                .Item("kFkCol0", "kFkCols", A.Str("PID"))
                .Put("kFkCol0", "RelatedColumn", A.Str("PID"))
                .Release("kFkCol0").Release("kFkCols")
                .Call("c2Keys", "Append", A.Obj("kFk"))
                .Release("kFk");
            DumpAdoErrors(p, "cn", n);

            p.Each("c2Keys", "kit", 16, b => b.Get("kit", "Name").Get("kit", "Type").Get("kit", "RelatedTable"));
            p.Call("c2Keys", "Delete", A.Str("FK_Child2_Parent"))
                .Get("c2Keys", "Count")
                .Release("c2Keys").Release("tChild2");
            DumpAdoErrors(p, "cn", n);

            // Append live FK on populated ChildT -> ParentT (keep it for OpenSchema adSchemaForeignKeys!)
            p.GetBind("cKeys", "tChild", "Keys")
                .Create("ADOX.Key", "kFkC")
                .Put("kFkC", "Name", A.Str("FK_ChildT_Parent"))
                .Put("kFkC", "Type", A.I4(2))
                .Put("kFkC", "RelatedTable", A.Str("ParentT"))
                .GetBind("kFkCCols", "kFkC", "Columns")
                .Call("kFkCCols", "Append", A.Str("PID"))
                .Item("kFkCCol0", "kFkCCols", A.Str("PID"))
                .Put("kFkCCol0", "RelatedColumn", A.Str("PID"))
                .Release("kFkCCol0").Release("kFkCCols")
                .Call("cKeys", "Append", A.Obj("kFkC"))
                .Release("kFkC").Release("cKeys");
            DumpAdoErrors(p, "cn", n);

            // 3D. Live Views.Append / Delete and Procedures.Append / Delete
            p.GetBind("views", "cat", "Views")
                .Create("ADODB.Command", "cmdV1")
                .Put("cmdV1", "CommandText", A.Str("SELECT PID, PCode FROM ParentT"))
                .Call("views", "Append", A.Str("V_Temp"), A.Obj("cmdV1"))
                .Create("ADODB.Command", "cmdV2")
                .Put("cmdV2", "CommandText", A.Str("SELECT PID, PCode FROM ParentT"))
                .Call("views", "Append", A.Str("V_Keep"), A.Obj("cmdV2"))
                .Get("views", "Count")
                .Call("views", "Delete", A.Str("V_Temp"))
                .Get("views", "Count")
                .Release("cmdV2").Release("cmdV1").Release("views");
            DumpAdoErrors(p, "cn", n);

            p.GetBind("procs", "cat", "Procedures")
                .Create("ADODB.Command", "cmdP1")
                .Put("cmdP1", "CommandText", A.Str("PARAMETERS pId LONG; SELECT PID, PCode FROM ParentT WHERE PID = [pId]"))
                .Call("procs", "Append", A.Str("P_Temp"), A.Obj("cmdP1"))
                .Get("procs", "Count")
                .Call("procs", "Delete", A.Str("P_Temp"))
                .Get("procs", "Count")
                .Release("cmdP1").Release("procs");
            DumpAdoErrors(p, "cn", n);

            // 3E. Table-in-use error via open Recordset on ChildT
            p.Create("ADODB.Recordset", "rsHold")
                .Call("rsHold", "Open", A.Str("ChildT"), A.Obj("cn"), A.I4(1), A.I4(3), A.I4(2 /*adCmdTable*/))
                .Call("tbls", "Delete", A.Str("ChildT"));
            DumpAdoErrors(p, "cn", n);
            p.Call("rsHold", "Close").Release("rsHold")
                .Release("tChild").Release("tbls").Release("cat");

            // 3F. ADODB.Connection.OpenSchema with VT_ARRAY|VT_VARIANT restrictions across all 5 schema rowsets + errors
            (string Tag, int SchemaId, Arg Restrictions)[] schemaProbes =
            [
                ("Tables_ChildT", 20, A.VariantArray(A.Empty, A.Empty, A.Str("ChildT"), A.Empty)),
                ("Tables_TABLE", 20, A.VariantArray(A.Empty, A.Empty, A.Empty, A.Str("TABLE"))),
                ("Tables_VIEW", 20, A.VariantArray(A.Empty, A.Empty, A.Empty, A.Str("VIEW"))),
                ("Tables_Missing", 20, A.VariantArray(A.Empty, A.Empty, A.Str("NoSuchTable"), A.Empty)),
                ("Columns_ChildT", 4, A.VariantArray(A.Empty, A.Empty, A.Str("ChildT"), A.Empty)),
                ("Columns_ChildT_Label", 4, A.VariantArray(A.Empty, A.Empty, A.Str("ChildT"), A.Str("Label"))),
                ("Indexes_ChildT", 12, A.VariantArray(A.Empty, A.Empty, A.Empty, A.Empty, A.Str("ChildT"))),
                ("Indexes_ChildT_IX2", 12, A.VariantArray(A.Empty, A.Empty, A.Str("IX_Label2"), A.Empty, A.Str("ChildT"))),
                ("ForeignKeys_PK_ParentT", 27, A.VariantArray(A.Empty, A.Empty, A.Str("ParentT"), A.Empty, A.Empty, A.Empty)),
                ("ForeignKeys_FK_ChildT", 27, A.VariantArray(A.Empty, A.Empty, A.Empty, A.Empty, A.Empty, A.Str("ChildT"))),
                ("PrimaryKeys_ParentT", 28, A.VariantArray(A.Empty, A.Empty, A.Str("ParentT"))),
                ("PrimaryKeys_ChildT", 28, A.VariantArray(A.Empty, A.Empty, A.Str("ChildT"))),
                ("Err_Tables_TooMany", 20, A.VariantArray(A.Empty, A.Empty, A.Empty, A.Empty, A.Empty)),
                ("Err_Tables_WrongType", 20, A.VariantArray(A.Empty, A.Empty, A.I4(999), A.Empty)),
                ("Err_Unsupported_9999", 9999, A.VariantArray(A.Empty)),
            ];

            foreach ((string tag, int schemaId, Arg restrictions) in schemaProbes)
            {
                string rs = n.Next($"sch_{tag}_");
                p.CallBind(rs, "cn", "OpenSchema", A.I4(schemaId), restrictions);
                DumpAdoErrors(p, "cn", n);
                AdoDumpSchemaSummary(p, rs, 24, n);
                p.Call(rs, "Close").Release(rs);
            }

            p.Call("cn", "Close").Release("cn");
            KeepWorkPages(p, "after-adox", n.Next("pg"), dbFile);

            // Reopen via DAO and verify catalog & row readback
            p.Create("DAO.DBEngine.120", "eng2")
                .CallBind("db2", "eng2", "OpenDatabase", A.Out(dbFile), A.Bool(false), A.Bool(true))
                .GetBind("tds2", "db2", "TableDefs")
                .Item("tdc2", "tds2", A.Str("ChildT"))
                .GetBind("flds2", "tdc2", "Fields")
                .Get("flds2", "Count")
                .Each("flds2", "fl2", 16, b => b.Get("fl2", "Name").Get("fl2", "Type").Get("fl2", "Required").Get("fl2", "DefaultValue"))
                .Release("flds2")
                .GetBind("ixs2", "tdc2", "Indexes")
                .Get("ixs2", "Count")
                .Each("ixs2", "ixx2", 16, b => b.Get("ixx2", "Name").Get("ixx2", "Primary").Get("ixx2", "Unique"))
                .Release("ixs2").Release("tdc2").Release("tds2")
                .GetBind("rels2", "db2", "Relations")
                .Get("rels2", "Count")
                .Each("rels2", "rl2", 16, b => b.Get("rl2", "Name").Get("rl2", "Table").Get("rl2", "ForeignTable"))
                .Release("rels2")
                .OpenRs("rs2", "db2", "SELECT CID, PID, Label, ColNull, ColReq FROM ChildT ORDER BY CID", Dao.OpenSnapshot)
                .ReadAll("rs2", 10, 10)
                .Call("rs2", "Close").Release("rs2")
                .Call("db2", "Close").Release("db2").Release("eng2")
                .Files("after-reopen", keep: true);
        });

    // =========================================================================
    // 4. CompactDatabase on 250-column true >=3-page TableDef ACCDB (M-03 CompactMultiPageTableDef)
    // =========================================================================

    private static Probe Compact3Page250ColTableDefProbe() => new(
        Card,
        "compact-3page-250col-tabledef-accdb",
        Compact3PageRefs,
        "Wave 208 Track 2 M-03 follow-up: creates ACCDB table Wide250 with 250 columns (ID LONG PK + C001..C249 TEXT(20), encoding >8,500 B = true >=3-page TableDef), inserts 3 rows, drops 2 columns (C050, C150), keeps all before-compact pages (keep:true), runs DAO.DBEngine.120.CompactDatabase, keeps all after-compact pages (keep:true), and verifies Wide250 Fields.Count (248), boundary column names, and 3-row readback on reopen.",
        p =>
        {
            var n = new Names();
            const string srcFile = "wide250-src.accdb";
            const string dstFile = "wide250-dst.accdb";

            var ddl = new StringBuilder("CREATE TABLE Wide250 (ID LONG CONSTRAINT PK_Wide250 PRIMARY KEY");
            for (int c = 1; c <= 249; c++)
            {
                ddl.Append($", C{c:D3} TEXT(20)");
            }
            ddl.Append(')');

            p.EngineLite()
                .CallBind("db", "eng", "CreateDatabase", A.Out(srcFile), A.Str(Dao.LangGeneral), A.I4(Dao.Version120))
                .Call("db", "Execute", A.Str(ddl.ToString()), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO Wide250 (ID, C001, C050, C100, C150, C249) VALUES (1, 'r1-001', 'r1-050', 'r1-100', 'r1-150', 'r1-249')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO Wide250 (ID, C001, C050, C100, C150, C249) VALUES (2, 'r2-001', 'r2-050', 'r2-100', 'r2-150', 'r2-249')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("INSERT INTO Wide250 (ID, C001, C050, C100, C150, C249) VALUES (3, 'r3-001', 'r3-050', 'r3-100', 'r3-150', 'r3-249')"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("ALTER TABLE Wide250 DROP COLUMN C050"), A.I4(Dao.FailOnError))
                .Call("db", "Execute", A.Str("ALTER TABLE Wide250 DROP COLUMN C150"), A.I4(Dao.FailOnError))
                .Call("db", "Close").Release("db");

            p.Files("before-compact", keep: true);
            KeepWorkPages(p, "before-compact-pages", n.Next("pg"), srcFile);

            p.Call("eng", "CompactDatabase", A.Out(srcFile), A.Out(dstFile)).Errors();

            p.Files("after-compact", keep: true);
            KeepWorkPages(p, "after-compact-pages", n.Next("pg"), dstFile);

            // Reopen compacted ACCDB and verify Wide250 column count (248), boundary columns, and 3-row readback
            p.CallBind("db2", "eng", "OpenDatabase", A.Out(dstFile), A.Bool(false), A.Bool(true))
                .GetBind("tds", "db2", "TableDefs")
                .Item("td", "tds", A.Str("Wide250"))
                .GetBind("flds", "td", "Fields")
                .Get("flds", "Count");
            foreach (int idx in new[] { 0, 1, 49, 50, 148, 149, 247 })
            {
                string f = n.Next("f");
                p.Item(f, "flds", A.I4(idx))
                    .Get(f, "Name").Get(f, "OrdinalPosition").Get(f, "Type").Get(f, "Size")
                    .Release(f);
            }
            p.Release("flds").Release("td").Release("tds")
                .OpenRs("rsc", "db2", "SELECT COUNT(*), MIN(ID), MAX(ID) FROM Wide250", Dao.OpenSnapshot)
                .ReadAll("rsc", 4, 4)
                .Call("rsc", "Close").Release("rsc")
                .OpenRs("rsr", "db2", "SELECT ID, C001, C049, C051, C100, C149, C151, C249 FROM Wide250 ORDER BY ID", Dao.OpenSnapshot)
                .ReadAll("rsr", 8, 10)
                .Call("rsr", "Close").Release("rsr")
                .Call("db2", "Close").Release("db2")
                .Release("eng")
                .Files("after-reopen", keep: true);
        });

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void KeepWorkPages(P p, string label, string handle, string fileName)
    {
        p.FilePages(label)
            .NativeOpen(handle, $"work:{fileName}", Win.GenericRead, Win.ShareAll, Win.OpenExisting)
            .NativeRead(handle, 0, FullReadBytes, keep: true)
            .NativeClose(handle);
    }

    private static void DumpAdoErrors(P p, string cn, Names n)
    {
        string errs = n.Next("aerrs");
        string e = n.Next("ae");
        p.GetBind(errs, cn, "Errors")
            .Get(errs, "Count")
            .Each(errs, e, 8, b => b
                .Get(e, "Number")
                .Get(e, "NativeError")
                .Get(e, "SQLState")
                .Get(e, "Source")
                .Get(e, "Description")
                .Get(e, "HelpContext"))
            .Release(errs);
    }

    private static void AdoDumpFieldsAndRows(P p, string rs, int maxRows, Names n)
    {
        string fls = n.Next("fls");
        string f = n.Next("f");
        string fv = n.Next("fv");
        p.GetBind(fls, rs, "Fields")
            .Get(fls, "Count")
            .Each(fls, f, 24, b => b.Get(f, "Name").Get(f, "Type").Get(f, "Attributes"))
            .Until(rs, "EOF", maxRows, b => b
                .Get(rs, "Status")
                .Each(fls, fv, 24, fb => fb.Get(fv, "Value"))
                .Call(rs, "MoveNext"))
            .Release(fls);
    }

    private static void AdoDumpSchemaSummary(P p, string rs, int maxRows, Names n)
    {
        string fls = n.Next("sfls");
        string f = n.Next("sf");
        string fv = n.Next("sfv");
        p.GetBind(fls, rs, "Fields")
            .Get(fls, "Count")
            .Each(fls, f, 32, b => b.Get(f, "Name").Get(f, "Type"))
            .Until(rs, "EOF", maxRows, b => b
                .Each(fls, fv, 32, fb => fb.Get(fv, "Value"))
                .Call(rs, "MoveNext"))
            .Release(fls);
    }
}
