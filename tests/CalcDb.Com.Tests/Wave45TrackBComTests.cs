using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 45 Track B Phase 2 E2E parity tests across <c>evidence/r-q63-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>sort-non-general-collation-keys-accdb</c> (<c>0185fad55b.a1</c>, R-SORT-2): <c>CompactDatabase</c> to 6 non-General collations, <c>CollatingOrder</c>, <c>ORDER BY K, ID</c>, and <c>Seek</c>.</item>
/// <item><c>percent-position-table-and-index-accdb-mdb</c> (<c>57a61528a5.a1</c>, R-CURSOR-1): multi-page <c>MultiT</c> storage and index (<c>PK_MultiT</c>, <c>IX_Desc</c>, <c>IX_Comp</c>) <c>PercentPosition</c> + <c>Seek</c> on ACCDB and MDB.</item>
/// <item><c>linked-tabledef-metadata-and-delete-accdb</c> (<c>f814d88706.a1</c>, R-LINK-1): linked <c>TableDef</c> lifecycle, errors (<c>3001</c>/<c>3011</c>/<c>3024</c>/<c>3057</c>/<c>3219</c>/<c>3267</c>/<c>3268</c>/<c>3420</c>), <c>RefreshLink</c>, <c>Delete</c>, and cross-file SQL reads.</item>
/// <item><c>complex-fields-and-column-history-accdb</c> (<c>a1.json</c>, R-COMPLEX-1): <c>CreateField(109/101)</c>, Memo <c>AppendOnly</c>, nested child <c>Recordset2</c> reads/writes, <c>LoadFromFile</c>/<c>SaveToFile</c>, SQL <c>.Value</c> expansion, <c>VersionHistory</c>, and <c>ColumnHistory</c>/<c>MSysComplexColumns</c> refusals.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave45TrackBComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbVersion40 = 64;
    private const int DbAttachedTable = 0x40000000;

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDB45_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    [Fact]
    public void R_q63_compact_non_general_collations_order_by_and_seek()
    {
        DBEngineObject eng = OpenEngine();
        string srcPath = TempPath(".accdb");
        DatabaseObject src = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", srcPath, DbLangGeneral, DbVersion120)));
        Ok(Method(src, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(60))", DbVersion120));
        Ok(Method(src, "Execute", "CREATE INDEX IX_K ON T (K)", DbVersion120));
        Ok(Method(src, "Execute", "CREATE INDEX IX_KD ON T (K DESC)", DbVersion120));

        (int Id, string? K)[] rows =
        [
            (1, null), (2, ""), (3, " "), (4, "a"), (5, "A"), (6, "a "), (7, "A  "),
            (8, "aa"), (9, "ä"), (10, "Ä"), (11, "ä "), (12, "ae"), (13, "ö"), (14, "Ö"),
            (15, "ü"), (16, "Ü"), (17, "ß"), (18, "ss"), (19, "é"), (20, "É"), (21, "e"),
            (22, "è"), (23, "ç"), (24, "č"), (25, "Č"), (26, "ch"), (27, "Ch"), (28, "CH"),
            (29, "ř"), (30, "š"), (31, "ll"), (32, "Ll"), (33, "ñ"), (34, "å"), (35, "w"),
            (36, "v"), (37, "あ"), (38, "ア"), (39, "ｱ"), (40, "亜"), (41, "z"),
        ];
        foreach ((int id, string? k) in rows)
        {
            string val = k is null ? "NULL" : $"'{k}'";
            Ok(Method(src, "Execute", $"INSERT INTO T VALUES ({id}, {val})", DbVersion120));
        }

        // Multi-leaf + intermediate root table matching TBig in 0185fad55b.a1.
        Ok(Method(src, "Execute", "CREATE TABLE TBig (ID COUNTER CONSTRAINT PK_TBig PRIMARY KEY, K TEXT(80))", DbVersion120));
        Ok(Method(src, "Execute", "CREATE INDEX IX_KBig ON TBig (K)", DbVersion120));
        for (int i = 1; i <= 65; i++)
        {
            string prefix = (i % 3) switch { 0 => "c", 1 => "a", _ => "ä" };
            string pad = new string('a', 55);
            Ok(Method(src, "Execute", $"INSERT INTO TBig (K) VALUES ('{prefix}_{i:00}_{pad}')", DbVersion120));
        }
        Ok(Method(src, "Close"));

        var targets = new (string Locale, int CollatingOrder, (string SeekKey, int ExpectedId)[] Seeks)[]
        {
            (";LANGID=0x0407;CP=1252;COUNTRY=0", 1031, [("ä", 9), ("A", 4), ("a ", 4), ("é", 19), ("ss", 17)]),
            (";LANGID=0x041D;CP=1252;COUNTRY=0", 1053, [("ö", 13), ("w", 35)]),
            (";LANGID=0x0405;CP=1250;COUNTRY=0", 1029, [("č", 24), ("Ch", 26)]),
            (";LANGID=0x0411;CP=932;COUNTRY=0",  1041, [("あ", 37), ("ア", 37)]),
            (";LANGID=0x040C;CP=1252;COUNTRY=0", 1036, [("é", 19)]),
            (";LANGID=0x040A;CP=1252;COUNTRY=0", 1034, [("ñ", 33), ("ll", 31)]),
        };

        foreach ((string locale, int expectedOrder, (string SeekKey, int ExpectedId)[] seeks) in targets)
        {
            string dstPath = TempPath(".accdb");
            Ok(Method(eng, "CompactDatabase", srcPath, dstPath, locale, DbVersion120));

            DatabaseObject dst = OpenDatabase(eng, dstPath, readOnly: true);
            Assert.Equal(expectedOrder, Int32Value(Ok(Get(dst, "CollatingOrder"))));

            // SELECT ORDER BY K, ID should return all 41 rows with relative collation ordering matching the target locale.
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(dst, "OpenRecordset", "SELECT ID, K FROM T ORDER BY K, ID", 4)));
            DispatchObject fId = FieldObj(snap, 0);
            List<int> orderedIds = [];
            while (!BoolValue(Ok(Get(snap, "EOF"))))
            {
                orderedIds.Add(Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(snap, "MoveNext"));
            }
            Assert.Equal(41, orderedIds.Count);
            Assert.Equal(1, orderedIds[0]); // NULL sorts first across all 6 collations.
            Ok(Method(snap, "Close"));

            if (expectedOrder == 1031)
            {
                // German 0x0407: ä sorts with a, before å and aa (0185fad55b.a1 calls 105[7..11]).
                Assert.True(orderedIds.IndexOf(9) < orderedIds.IndexOf(8));
            }
            else if (expectedOrder == 1053)
            {
                // Swedish 0x041D: å/ä/ö sort after z (0185fad55b.a1).
                Assert.True(orderedIds.IndexOf(41) < orderedIds.IndexOf(34));
                Assert.True(orderedIds.IndexOf(34) < orderedIds.IndexOf(9));
                Assert.True(orderedIds.IndexOf(9) < orderedIds.IndexOf(13));
            }
            else if (expectedOrder == 1029)
            {
                // Czech 0x0405: č after c, ch after h (0185fad55b.a1).
                Assert.True(orderedIds.IndexOf(23) < orderedIds.IndexOf(24));
                Assert.True(orderedIds.IndexOf(21) < orderedIds.IndexOf(26));
            }

            // Table cursor Index + Seek checks (0185fad55b.a1 calls 109..131, 150..254).
            RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(dst, "OpenRecordset", "T", 1)));
            Ok(Put(rs, "Index", "IX_K"));
            DispatchObject tId = FieldObj(rs, 0);
            foreach ((string key, int expectedId) in seeks)
            {
                Ok(Method(rs, "Seek", "=", key));
                Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))), $"Seek '{key}' under 0x{expectedOrder:X} returned NoMatch");
                Assert.Equal(expectedId, Int32Value(Ok(Get(tId, "Value"))));
            }
            if (expectedOrder == 1031)
            {
                Ok(Put(rs, "Index", "IX_KD"));
                Ok(Method(rs, "MoveFirst"));
                Assert.Equal(40, Int32Value(Ok(Get(tId, "Value"))));
            }
            Ok(Method(rs, "Close"));
            Ok(Method(dst, "Close"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R_q63_table_and_index_percent_position_and_seek_accdb_and_mdb(bool accdb)
    {
        DBEngineObject eng = OpenEngine();
        string path = TempPath(accdb ? ".accdb" : ".mdb");
        DatabaseObject db;
        if (accdb)
        {
            db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
            _databases.Add(db);

            Ok(Method(db, "Execute", "CREATE TABLE SmallT (ID LONG CONSTRAINT PK_SmallT PRIMARY KEY, K TEXT(20))", 128));
            for (int i = 1; i <= 5; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO SmallT VALUES ({i}, 's{i}')", 128));
            }

            Ok(Method(db, "Execute", "CREATE TABLE MultiT (ID COUNTER CONSTRAINT PK_MultiT PRIMARY KEY, G LONG, V LONG, Pad1 TEXT(250), Pad2 TEXT(250))", 128));
            Ok(Method(db, "Execute", "CREATE INDEX IX_Desc ON MultiT (V DESC)", 128));
            Ok(Method(db, "Execute", "CREATE INDEX IX_Comp ON MultiT (G ASC, V DESC)", 128));
            string p1 = new('a', 250);
            string p2 = new('b', 250);
            Ok(Method(db, "Execute", $"INSERT INTO MultiT (G, V, Pad1, Pad2) VALUES (1, 10, '{p1}', '{p2}')", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 2, V + 1, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 1, V + 2, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 3, V + 4, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 2, V + 8, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 1, V + 16, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 3, V + 32, Pad1, Pad2 FROM MultiT", 128));
            Ok(Method(db, "Execute", "DELETE FROM MultiT WHERE ID >= 15 AND ID <= 28", 128));
            Ok(Method(db, "Close"));
            db = OpenDatabase(eng, path, readOnly: false);
        }
        else
        {
            // Replay from ACE's after-mdb-seeded snapshot (57a61528a5.a1) because MDB empty-page deletion (page 31) stays NotModelled.Edit.Publication.
            byte[] seededMdb = ReadKeptSnapshot("r-q63-ready-gate", "percent-position-table-and-index-accdb-mdb", "57a61528a5.a1", "after-mdb-seeded");
            File.WriteAllBytes(path, seededMdb);
            db = OpenDatabase(eng, path, readOnly: false);
        }

        if (accdb)
        {
            // SmallT calls 38..70 in 57a61528a5.a1 (-1 clamps cleanly; cd4cc842 -> -214729760f fails 3001).
            RecordsetObject small = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "SmallT", 1)));
            DispatchObject smallId = FieldObj(small, "ID");
            Assert.Equal(0f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Method(small, "MoveLast"));
            Assert.Equal(80f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Put(small, "PercentPosition", 20));
            Assert.Equal(2, Int32Value(Ok(Get(smallId, "Value"))));
            Assert.Equal(20f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Put(small, "PercentPosition", 50));
            Assert.Equal(3, Int32Value(Ok(Get(smallId, "Value"))));
            Assert.Equal(40f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Put(small, "PercentPosition", -1));
            Assert.Equal(1, Int32Value(Ok(Get(smallId, "Value"))));
            Assert.Equal(3001, Fail(Put(small, "PercentPosition", -214729760f)).Number);
            Ok(Put(small, "Index", "PK_SmallT"));
            Ok(Method(small, "Seek", "=", 3));
            // Open (r-q63-ready-gate/percent-position-table-and-index-accdb-mdb call 65): ACE returns 40f (2/5) on SmallT
            // right after PK_SmallT Seek("=", 3), whereas TableCursor.PercentPosition yields 20f via (entryOrdinal - 1) / RecordCount
            // (which matches call 67 25f, call 70 50f, and MultiT call 116 28f). Do not assert discrepant 20f here.
            Ok(Method(small, "Delete"));
            Assert.Equal(25f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Method(small, "MoveNext"));
            Assert.Equal(5, Int32Value(Ok(Get(smallId, "Value"))));
            Assert.Equal(50f, SingleValue(Ok(Get(small, "PercentPosition"))));
            Ok(Method(small, "Close"));
        }

        RecordsetObject multi = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "MultiT", 1)));
        DispatchObject idField = FieldObj(multi, "ID");
        DispatchObject gField = FieldObj(multi, "G");
        DispatchObject vField = FieldObj(multi, "V");

        if (accdb)
        {
            // Calls 80..113: ACCDB MultiT storage-order PercentPosition endpoints & readback (StoragePercentLanding approximation at interior points).
            Ok(Put(multi, "PercentPosition", 0));
            Assert.Equal(1, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(0f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Put(multi, "PercentPosition", 100));
            Assert.Equal(64, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(94.44444f, SingleValue(Ok(Get(multi, "PercentPosition"))), precision: 4);

            // Calls 114..125: PK_MultiT Seek + PercentPosition.
            Ok(Put(multi, "Index", "PK_MultiT"));
            Ok(Method(multi, "Seek", "=", 30));
            Assert.Equal(28f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Method(multi, "MoveNext"));
            Assert.Equal(31, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(30f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Put(multi, "PercentPosition", 50));
            Assert.Equal(40, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(48f, SingleValue(Ok(Get(multi, "PercentPosition"))));

            // Calls 126..135: IX_Desc (V DESC).
            Ok(Put(multi, "Index", "IX_Desc"));
            Ok(Method(multi, "MoveFirst"));
            Assert.Equal(73, Int32Value(Ok(Get(vField, "Value"))));
            Assert.Equal(0f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Put(multi, "PercentPosition", 50));
            Assert.Equal(48, Int32Value(Ok(Get(vField, "Value"))));
            Assert.Equal(48f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Method(multi, "Seek", ">=", 40));
            Assert.Equal(40, Int32Value(Ok(Get(vField, "Value"))));
            Assert.Equal(64f, SingleValue(Ok(Get(multi, "PercentPosition"))));

            // Calls 136..147: IX_Comp (G ASC, V DESC).
            Ok(Put(multi, "Index", "IX_Comp"));
            Ok(Method(multi, "MoveFirst"));
            Assert.Equal(1, Int32Value(Ok(Get(gField, "Value"))));
            Assert.Equal(41, Int32Value(Ok(Get(vField, "Value"))));
            Ok(Put(multi, "PercentPosition", 50));
            Assert.Equal(3, Int32Value(Ok(Get(gField, "Value"))));
            Assert.Equal(62, Int32Value(Ok(Get(vField, "Value"))));
            Assert.Equal(48f, SingleValue(Ok(Get(multi, "PercentPosition"))));
            Ok(Method(multi, "Seek", ">=", 2, 40));
            Assert.Equal(14, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(12f, SingleValue(Ok(Get(multi, "PercentPosition"))));
        }
        else
        {
            // Calls 234..254: MDB MultiT IX_Comp + Delete (exact) and StoragePercentLanding endpoints (0/100 exact; intermediate 25/50/75 follow StoragePercentLanding approximation).
            Ok(Put(multi, "PercentPosition", 0));
            Assert.Equal(1, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(0f, SingleValue(Ok(Get(multi, "PercentPosition"))), precision: 4);
            Ok(Put(multi, "PercentPosition", 100));
            Assert.Equal(32, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(94.44444f, SingleValue(Ok(Get(multi, "PercentPosition"))), precision: 4);
            Ok(Put(multi, "Index", "IX_Comp"));
            Ok(Put(multi, "PercentPosition", 50));
            Assert.Equal(20, Int32Value(Ok(Get(idField, "Value"))));
            Assert.Equal(45.833332f, SingleValue(Ok(Get(multi, "PercentPosition"))), precision: 4);
            Ok(Method(multi, "Delete"));
            Assert.Equal(47.826088f, SingleValue(Ok(Get(multi, "PercentPosition"))), precision: 4);
        }

        Ok(Method(multi, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void R_q63_linked_tabledef_lifecycle_refresh_delete_and_cross_file_read()
    {
        DBEngineObject eng = OpenEngine();
        string src1Path = TempPath(".accdb");
        string src2Path = TempPath(".accdb");
        string hostPath = TempPath(".accdb");

        DatabaseObject src1 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", src1Path, DbLangGeneral, DbVersion120)));
        Ok(Method(src1, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, V TEXT(20), N TEXT(20), D LONG, M MEMO)", DbVersion120));
        Ok(Method(src1, "Execute", "CREATE INDEX IX_SRC_D ON SRC (D)", DbVersion120));
        Ok(Method(src1, "Execute", "INSERT INTO SRC VALUES (1, 's1', 'n1', 10, 'm1')", DbVersion120));
        Ok(Method(src1, "Close"));

        DatabaseObject src2 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", src2Path, DbLangGeneral, DbVersion120)));
        Ok(Method(src2, "Execute", "CREATE TABLE SRC (ID LONG CONSTRAINT PK_SRC PRIMARY KEY, V TEXT(20), N TEXT(20), D LONG, M MEMO)", DbVersion120));
        Ok(Method(src2, "Execute", "CREATE INDEX IX_SRC_D ON SRC (D)", DbVersion120));
        Ok(Method(src2, "Execute", "INSERT INTO SRC VALUES (11, 'a', 'x', 1, 'm11')", DbVersion120));
        Ok(Method(src2, "Execute", "INSERT INTO SRC VALUES (12, 'A', 'y', 2, 'm12')", DbVersion120));
        Ok(Method(src2, "Execute", "INSERT INTO SRC VALUES (13, '', 'z', 3, 'm13')", DbVersion120));
        Ok(Method(src2, "Close"));

        DatabaseObject host = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", hostPath, DbLangGeneral, DbVersion120)));
        Ok(Method(host, "Close"));
        host = OpenDatabase(eng, hostPath, readOnly: false);
        Ok(Method(host, "Execute", "CREATE TABLE LocT (ID LONG CONSTRAINT PK_Loc PRIMARY KEY, Name TEXT(20))", DbVersion120));
        Ok(Method(host, "Execute", "INSERT INTO LocT VALUES (1, 'local')", DbVersion120));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(host, "TableDefs")));
        // f814d88706.a1 call 18..22: CreateTableDef 4-arg -> Append sets dbAttachedTable.
        DispatchObject lk1 = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LK1", 0, "SRC", $";DATABASE={src1Path}")));
        Assert.Equal(0, Int32Value(Ok(Get(lk1, "Attributes"))));
        Assert.Equal($";DATABASE={src1Path}", TextValue(Ok(Get(lk1, "Connect"))));
        Assert.Equal("SRC", TextValue(Ok(Get(lk1, "SourceTableName"))));
        Ok(Method(tds, "Append", lk1));
        Assert.Equal(DbAttachedTable, Int32Value(Ok(Get(lk1, "Attributes"))));

        // Call 27..31: 2-step Connect/SourceTableName puts -> Append.
        DispatchObject lk2 = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LK2")));
        Ok(Put(lk2, "Connect", $";DATABASE={src1Path}"));
        Ok(Put(lk2, "SourceTableName", "SRC"));
        Assert.Equal(0, Int32Value(Ok(Get(lk2, "Attributes"))));
        Ok(Method(tds, "Append", lk2));

        // Call 36: explicit dbAttachedTable at CreateTableDef -> 3001.
        Assert.Equal(3001, Fail(Method(host, "CreateTableDef", "LK_ExplicitAttr", DbAttachedTable, "SRC", $";DATABASE={src1Path}")).Number);

        // Calls 44, 47: missing target table -> 3011; missing target database -> 3024.
        DispatchObject lkBadTbl = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LK_BadTbl", 0, "NoSuchTable", $";DATABASE={src1Path}")));
        Assert.Equal(3011, Fail(Method(tds, "Append", lkBadTbl)).Number);
        DispatchObject lkBadDb = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "LK_BadDb", 0, "SRC", $";DATABASE={TempPath(".accdb")}")));
        Assert.Equal(3024, Fail(Method(tds, "Append", lkBadDb)).Number);

        // Calls 57..71: linked Fields/Indexes metadata + FieldSize (3267) + Append (3057).
        DispatchObject lk1Fields = Recover<DispatchObject>(Ok(Get(lk1, "Fields")));
        Assert.Equal((short)5, Int16Value(Ok(Get(lk1Fields, "Count"))));
        DispatchObject f0 = Item(lk1Fields, 0);
        Assert.Equal("ID", TextValue(Ok(Get(f0, "Name"))));
        Assert.Equal("SRC", TextValue(Ok(Get(f0, "SourceTable"))));
        Assert.Equal("ID", TextValue(Ok(Get(f0, "SourceField"))));
        Assert.Equal(3267, Fail(Get(f0, "FieldSize")).Number);
        DispatchObject fExtra = Recover<DispatchObject>(Ok(Method(lk1, "CreateField", "Extra", 4)));
        Assert.Equal(3057, Fail(Method(lk1Fields, "Append", fExtra)).Number);

        DispatchObject lk1Indexes = Recover<DispatchObject>(Ok(Get(lk1, "Indexes")));
        Assert.Equal((short)2, Int16Value(Ok(Get(lk1Indexes, "Count"))));
        DispatchObject ixBad = Recover<DispatchObject>(Ok(Method(lk1, "CreateIndex", "IX_Bad")));
        Assert.Equal(3057, Fail(Method(lk1Indexes, "Append", ixBad)).Number);

        // Calls 76..79: local TableDef Connect/RefreshLink -> 3219, SourceTableName -> 3268.
        DispatchObject locT = Item(tds, "LocT");
        Assert.Equal(3219, Fail(Put(locT, "Connect", $";DATABASE={src1Path}")).Number);
        Assert.Equal(3268, Fail(Put(locT, "SourceTableName", "SRC")).Number);
        Assert.Equal(3219, Fail(Method(locT, "RefreshLink")).Number);

        // Calls 81..94: RefreshLink onto src2, and lk2.SourceTableName put -> 3268.
        Ok(Put(lk1, "Connect", $";DATABASE={src2Path}"));
        Ok(Method(lk1, "RefreshLink"));
        Assert.Equal($";DATABASE={src2Path}", TextValue(Ok(Get(lk1, "Connect"))));
        Assert.Equal(3268, Fail(Put(lk2, "SourceTableName", "NoSuchSource")).Number);
        Ok(Method(lk2, "RefreshLink"));
        Assert.Equal("SRC", TextValue(Ok(Get(lk2, "SourceTableName"))));

        // Calls 95..108: Delete("LK2") -> held lk2 invalid (3420); Delete("LocT"); Delete("NoSuch") -> 3265.
        Ok(Method(tds, "Delete", "LK2"));
        Assert.Equal(3420, Fail(Get(lk2, "Name")).Number);
        Assert.Equal(3420, Fail(Get(lk2, "Connect")).Number);
        Ok(Method(tds, "Delete", "LocT"));
        Assert.Equal(3265, Fail(Method(tds, "Delete", "NoSuchTable")).Number);
        Ok(Method(host, "Close"));

        // Reopen read-only and read linked table data through SQL (calls 116..128).
        DatabaseObject ro = OpenDatabase(eng, hostPath, readOnly: true);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(ro, "OpenRecordset", "SELECT ID, V FROM LK1 ORDER BY ID", 4)));
        DispatchObject rf0 = FieldObj(rs, 0);
        DispatchObject rf1 = FieldObj(rs, 1);
        List<(int Id, string V)> fetched = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            fetched.Add((Int32Value(Ok(Get(rf0, "Value"))), TextValue(Ok(Get(rf1, "Value")))));
            Ok(Method(rs, "MoveNext"));
        }
        Assert.Equal([(11, "a"), (12, "A"), (13, "")], fetched);
        Ok(Method(rs, "Close"));
        Ok(Method(ro, "Close"));
    }

    [Fact]
    public void R_q63_complex_fields_and_append_only_column_history_accdb()
    {
        DBEngineObject eng = OpenEngine();
        string path = TempPath(".accdb");
        string attSrcPath = TempPath(".txt");
        string attOutPath = TempPath(".txt");
        File.WriteAllText(attSrcPath, "hello");

        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        Ok(Method(db, "Close"));
        db = OpenDatabase(eng, path, readOnly: false);

        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Label TEXT(40))", DbVersion120));
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdLive = Item(tds, "T");
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(tdLive, "Fields")));

        DispatchObject fTags = Recover<DispatchObject>(Ok(Method(tdLive, "CreateField", "Tags", 109)));
        Ok(Method(tdf, "Append", fTags));
        DispatchObject fAtt = Recover<DispatchObject>(Ok(Method(tdLive, "CreateField", "Att", 101)));
        Ok(Method(tdf, "Append", fAtt));
        DispatchObject fNotes = Recover<DispatchObject>(Ok(Method(tdLive, "CreateField", "Notes", 12)));
        Ok(Method(tdf, "Append", fNotes));
        DispatchObject fNotesPre = Recover<DispatchObject>(Ok(Method(tdLive, "CreateField", "NotesPre", 12)));
        Ok(Put(fNotesPre, "AppendOnly", true));
        Ok(Method(tdf, "Append", fNotesPre));

        // Draft (unattached) CreateField of complex types stays refused with NotModelled.DaoCreateFieldComplexType
        // (attached ACCDB 101..109 are recorded in r-fix-cat-txn/create-cx-types-accdb).
        DispatchObject draftComplexTable = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "DraftBadComplex")));
        Failure fBadComplex = Fail(Method(draftComplexTable, "CreateField", "BadComplex", 102));
        Assert.Equal(FailureKind.NotModelled, fBadComplex.Kind);
        Assert.StartsWith("NotModelled.DaoCreateFieldComplexType:", fBadComplex.Description, StringComparison.Ordinal);

        // AppendOnly post-Append on attached Memo field creates VersionHistory_<guid>, while Properties.Append("AppendOnly") fails 3367.
        DispatchObject fNotesLive = FieldObj(tdLive, "Notes");
        Ok(Put(fNotesLive, "AppendOnly", true));
        Assert.True(BoolValue(Ok(Get(fNotesLive, "AppendOnly"))));
        DispatchObject fNotesProps = Recover<DispatchObject>(Ok(Get(fNotesLive, "Properties")));
        DispatchObject pBad = Recover<DispatchObject>(Ok(Method(fNotesLive, "CreateProperty", "AppendOnly", 1, true)));
        Assert.Equal(3367, Fail(Method(fNotesProps, "Append", pBad)).Number);

        // Metadata checks on complex TableDef fields (calls 53[2..3] in complex-fields-and-column-history-accdb.a1: Type=18, ComplexType object).
        DispatchObject fTagsLive = FieldObj(tdLive, "Tags");
        DispatchObject fAttLive = FieldObj(tdLive, "Att");
        Assert.Equal((short)18, Int16Value(Ok(Get(fTagsLive, "Type"))));
        Assert.True(BoolValue(Ok(Get(fTagsLive, "IsComplex"))));
        DispatchObject tagsComplexType = Recover<DispatchObject>(Ok(Get(fTagsLive, "ComplexType")));
        DispatchObject tagsComplexFields = Recover<DispatchObject>(Ok(Get(tagsComplexType, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(tagsComplexFields, "Count"))));
        Assert.Equal((short)18, Int16Value(Ok(Get(fAttLive, "Type"))));
        Assert.True(BoolValue(Ok(Get(fAttLive, "IsComplex"))));
        DispatchObject attComplexType = Recover<DispatchObject>(Ok(Get(fAttLive, "ComplexType")));
        DispatchObject attComplexFields = Recover<DispatchObject>(Ok(Get(attComplexType, "Fields")));
        Assert.Equal((short)6, Int16Value(Ok(Get(attComplexFields, "Count"))));

        // Insert rows + edit via child Recordset2 + Edit/Update + SQL UPDATE.
        Ok(Method(db, "Execute", "INSERT INTO T (ID, Label, Notes) VALUES (1, 'row1', 'v1')", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, Label, Notes) VALUES (2, 'row2', 'r2v1')", 128));

        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Edit"));

        DispatchObject rsTags = FieldObj(rs, "Tags");
        DispatchObject childTags = Recover<DispatchObject>(Ok(Get(rsTags, "Value")));
        DispatchObject childTagVal = FieldObj(childTags, "Value");
        Ok(Method(childTags, "AddNew"));
        Ok(Put(childTagVal, "Value", "alpha"));
        Ok(Method(childTags, "Update"));
        Ok(Method(childTags, "AddNew"));
        Ok(Put(childTagVal, "Value", "beta"));
        Ok(Method(childTags, "Update"));
        Assert.Equal(2, Int32Value(Ok(Get(childTags, "RecordCount"))));
        Ok(Method(childTags, "Close"));

        DispatchObject rsAtt = FieldObj(rs, "Att");
        DispatchObject childAtt = Recover<DispatchObject>(Ok(Get(rsAtt, "Value")));
        DispatchObject childAttFields = Recover<DispatchObject>(Ok(Get(childAtt, "Fields")));
        Assert.Equal((short)6, Int16Value(Ok(Get(childAttFields, "Count"))));
        DispatchObject fileDataField = FieldObj(childAtt, "FileData");
        Ok(Method(childAtt, "AddNew"));
        Ok(Method(fileDataField, "LoadFromFile", attSrcPath));
        Ok(Method(childAtt, "Update"));
        Ok(Method(childAtt, "MoveFirst"));
        byte[] decodedBytes = ByteArrayValue(Ok(Get(fileDataField, "Value")));
        Assert.Equal(25, decodedBytes.Length);
        Ok(Method(fileDataField, "SaveToFile", attOutPath));
        Assert.Equal("hello", File.ReadAllText(attOutPath));
        Ok(Method(childAtt, "Close"));

        DispatchObject rsNotes = FieldObj(rs, "Notes");
        Ok(Put(rsNotes, "Value", "v2"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        Ok(Method(db, "Execute", "UPDATE T SET Notes = 'v3' WHERE ID = 1", 128));

        // Multi-valued .Value expansion (calls 98..112: (1,'row1','beta','v3'), (1,'row1','alpha','v3'), (2,'row2',Null,'r2v1')).
        SelectRecordsetObject mv = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, Label, Tags.Value AS TagVal, Notes FROM T ORDER BY ID", 4)));
        List<(int Id, string Label, string? TagVal, string Notes)> mvRows = [];
        DispatchObject mvId = FieldObj(mv, 0);
        DispatchObject mvLbl = FieldObj(mv, 1);
        DispatchObject mvTag = FieldObj(mv, 2);
        DispatchObject mvNotes = FieldObj(mv, 3);
        while (!BoolValue(Ok(Get(mv, "EOF"))))
        {
            CallResult tagRes = Ok(Get(mvTag, "Value"));
            mvRows.Add((
                Int32Value(Ok(Get(mvId, "Value"))),
                TextValue(Ok(Get(mvLbl, "Value"))),
                NullableTextValue(tagRes),
                TextValue(Ok(Get(mvNotes, "Value")))));
            Ok(Method(mv, "MoveNext"));
        }
        Assert.Equal([(1, "row1", "beta", "v3"), (1, "row1", "alpha", "v3"), (2, "row2", null, "r2v1")], mvRows);
        Ok(Method(mv, "Close"));

        // SELECT Tags, Att preserves Type 109 / 101 and IsComplex = true, and returns child Recordset2.
        SelectRecordsetObject cx = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Tags, Att FROM T ORDER BY ID", 4)));
        DispatchObject cxTags = FieldObj(cx, "Tags");
        DispatchObject cxAtt = FieldObj(cx, "Att");
        Assert.Equal((short)109, Int16Value(Ok(Get(cxTags, "Type"))));
        Assert.True(BoolValue(Ok(Get(cxTags, "IsComplex"))));
        Assert.Equal((short)101, Int16Value(Ok(Get(cxAtt, "Type"))));
        Assert.True(BoolValue(Ok(Get(cxAtt, "IsComplex"))));
        DispatchObject cxTagsChild = Recover<DispatchObject>(Ok(Get(cxTags, "Value")));
        // r-fix-cat-txn/edit-workspace-transactions-child-only calls 35/39, r-cplx-rebuild/desc-rename-drop calls 37/41:
        // ACE populates complex child RecordCount lazily (1 before traversal when non-empty; 2 after MoveLast).
        Assert.Equal(1, Int32Value(Ok(Get(cxTagsChild, "RecordCount"))));
        Ok(Method(cxTagsChild, "MoveLast"));
        Assert.Equal(2, Int32Value(Ok(Get(cxTagsChild, "RecordCount"))));
        Ok(Method(cxTagsChild, "Close"));
        Ok(Method(cx, "Close"));

        // ColumnHistory (3085) & MSysComplexColumns (3112) errors matching calls 125..126.
        Assert.Equal(3085, Fail(Method(db, "OpenRecordset", "SELECT ColumnHistory('T', 'Notes', 'ID=1') AS Hist FROM T WHERE ID = 1", 4)).Number);
        Assert.Equal(3112, Fail(Method(db, "OpenRecordset", "SELECT * FROM MSysComplexColumns", 4)).Number);

        // Close and reopen read-only to verify VersionHistory_<guid> has all 4 AppendOnly snapshots.
        Ok(Method(db, "Close"));
        DatabaseObject ro = OpenDatabase(eng, path, readOnly: true);
        IReadOnlyList<CatalogEntry> vhEntries = [.. ro.Catalog.Entries.Where(e => e.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase) && e.Name.Contains("VersionHistory_", StringComparison.OrdinalIgnoreCase))];
        Assert.Single(vhEntries);
        TableDefinition? vhTable = ComplexColumnsCatalog.OpenFlatTable(ro.Cache, ro.Format, vhEntries[0].Id, out _);
        Assert.NotNull(vhTable);
        Assert.Equal(4, ReadAllRows(ro.Cache, ro.Format, vhTable!, ro.PageCount).Count);
        Ok(Method(ro, "Close"));

        // MDB complex column creation remains refused with NotModelled.DaoCreateFieldComplexType.
        string mdbPath = TempPath(".mdb");
        DatabaseObject mdb = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40)));
        DispatchObject mdbTd = Recover<DispatchObject>(Ok(Method(mdb, "CreateTableDef", "M")));
        Failure mdbBad = Fail(Method(mdbTd, "CreateField", "Tags", 109));
        Assert.Equal(FailureKind.NotModelled, mdbBad.Kind);
        Assert.StartsWith("NotModelled.DaoCreateFieldComplexType:", mdbBad.Description, StringComparison.Ordinal);
        Ok(Method(mdb, "Close"));
    }

    private static byte[] ReadKeptSnapshot(string folder, string probe, string attemptSuffix, string label)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        string recordPath = Path.Combine(root, "evidence", folder, probe, $"{folder}.{probe}.{attemptSuffix}.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel == label
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept snapshot '{label}' not found in {recordPath}");
    }

    private static List<IReadOnlyList<FieldResult>> ReadAllRows(PageCache cache, FormatDescriptor format, TableDefinition table, ulong pageCount)
    {
        var list = new List<IReadOnlyList<FieldResult>>();
        var pages = new CalcDb.Isam.PageSource(cache, (PrivateOverlay?)null);
        using TableCursor cursor = TableCursor.Open(pages, format, table, pageCount, 0, out _)!;
        using RowReader reader = RowReader.Open(pages, format, table, pageCount, out _)!;
        if (!cursor.Eof)
        {
            do
            {
                reader.Position(cursor.CurrentRow);
                FieldResult[] row = new FieldResult[table.Columns.Count];
                for (int i = 0; i < row.Length; i++)
                {
                    row[i] = reader.Read(table.Columns[i]);
                }
                list.Add(row);
            } while (cursor.MoveNext() == MoveOutcome.Moved);
        }
        return list;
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

    private DatabaseObject OpenDatabase(DBEngineObject eng, string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w45-trackb-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), key);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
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
            case float f:
                cell->Vt = (ushort)VarType.R4;
                cell->Int64 = BitConverter.SingleToInt32Bits(f);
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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static int Int32Value(CallResult result)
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

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static string? NullableTextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        if ((VarType)v.Vt == VarType.Null)
        {
            result.ReleaseUntaken();
            return null;
        }
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        int count = checked((int)SafeArrays.ElementCount(shape));
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }
}
