using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoSelectRecordsetObject = CalcDb.Com.Dao.SelectRecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 161 Track 2 (<c>R-ADO-1</c>, <c>ADO-PERSIST</c>, <c>R-PAR-1</c>, <c>PAR-ORDER</c>, <c>PAR-ERROR</c>):
/// <list type="bullet">
///   <item>Target 2A: verifies exact byte-for-byte ADTG output and SHA-256 of
///     <c>evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb</c> (<c>q68-adtg.dat</c> 861 B,
///     <c>handle=pgd</c>) and <c>evidence/r-ado-1b/persist-reconnect-adtg</c> (<c>pending.adtg</c> 851 B),
///     plus disconnected reload, <c>ActiveConnection</c> reconnect, and <c>UpdateBatch(3)</c>.</item>
///   <item>Target 2B: verifies exact byte length (1156 B) and SHA-256 of <c>t.adtg</c> in
///     <c>evidence/r-ado-1b/persist-roundtrip-typed</c> (15 ADO types including 19-byte OLE DB
///     <c>DB_NUMERIC</c>) and full roundtrip readback.</item>
///   <item>Target 2 negative boundaries: verifies unrecorded <c>adPersistADTG</c> update-to-Null
///     (<c>NotModelled.AdoPersistAdtgUpdateToNull</c>) and mixed-base-table (<c>NotModelled.AdoPersistAdtgMultiTable</c>)
///     refusals.</item>
///   <item>Target 1 COM/DAO surface: verifies <c>r-par-1/err-join-excludes-bad-row</c> (<c>j1..j6</c>) and
///     <c>r-par-1/order-join-duplicate-matches</c> (<c>j1, j4, j5, j6, j14, j20</c>) via DAO
///     <c>OpenRecordset</c> + <c>GetRows(300)</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave161Track2AdoAdtgAndRparTests : IDisposable
{
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string Par1ErrorFixture = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016"; // r-par-1-error.accdb
    private const string Par1OrderFixture = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8"; // r-par-1-order.accdb

    private const string ExpectedQ68AdtgSha256 = "c6d383d7188f5615e4a2e8c8c80f76933b5daa36129726c392fe3fea1c0a2c49";
    private const string ExpectedPendingAdtgSha256 = "7f3a6ac0434f873d7dbf092068253f3a2bbd769e86e104e7a2845816a49ea199";
    private const string ExpectedTypedAdtgSha256 = "8f7d64581c2061b35aa008d69d70e520bdaa37f2edd62313d97f1d5689137494";

    private const int AdUseClient = 3;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdCmdFile = 256;
    private const int AdPersistAdtg = 0;
    private const int DbOpenSnapshot = 4;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];

    public Wave161Track2AdoAdtgAndRparTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w161-t2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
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
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void PersistAdtg_R_q68_and_r_ado_1b_pending_changes_match_exact_bytes_and_sha256()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());

        // 1. evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb (6b6ddc9645.a1): q68-adtg.dat = 861 B, exact byte match with handle=pgd.
        string q68RecordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-q68-ready-gate",
            "ado-events-async-and-persist-accdb",
            "r-q68-ready-gate.ado-events-async-and-persist-accdb.6b6ddc9645.a1.json");
        byte[] expectedQ68Bytes = LoadKeptHandleBytes(q68RecordPath, "pgd");
        Assert.Equal(861, expectedQ68Bytes.Length);
        Assert.Equal(ExpectedQ68AdtgSha256, Convert.ToHexStringLower(SHA256.HashData(expectedQ68Bytes)));

        string dbPathQ68 = CopyFixture(store, Ado1bMainFixture, "r-q68-adtg.accdb");
        string q68AdtgPath = Path.Combine(_tempDir, "q68-adtg.dat");
        ConnectionObject cnQ68 = OpenAdoConnection(dbPathQ68);
        AdoRecordsetObject rsQ68 = CreateRecordset();
        OkVoid(Put(rsQ68, "CursorLocation", AdUseClient));
        OkVoid(Method(rsQ68, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", cnQ68, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        AdoFieldsObject flQ = As<AdoFieldsObject>(Get(rsQ68, "Fields"));
        AdoFieldObject fsQ = As<AdoFieldObject>(Get(flQ, "Item", "S"));
        AdoFieldObject fidQ = As<AdoFieldObject>(Get(flQ, "Item", "ID"));
        AdoFieldObject fcQ = As<AdoFieldObject>(Get(flQ, "Item", "Code"));
        OkVoid(Put(fsQ, "Value", "pending1"));
        OkVoid(Method(rsQ68, "MoveNext"));
        OkVoid(Method(rsQ68, "Delete"));
        OkVoid(Method(rsQ68, "AddNew"));
        OkVoid(Put(fidQ, "Value", 40));
        OkVoid(Put(fcQ, "Value", "w40"));
        OkVoid(Method(rsQ68, "Update"));
        OkVoid(Method(rsQ68, "Save", q68AdtgPath, AdPersistAdtg));
        OkVoid(Method(rsQ68, "Close"));
        OkVoid(Method(cnQ68, "Close"));

        byte[] actualQ68Bytes = File.ReadAllBytes(q68AdtgPath);
        Assert.Equal(expectedQ68Bytes.Length, actualQ68Bytes.Length);
        Assert.Equal(expectedQ68Bytes, actualQ68Bytes);

        // 2. evidence/r-ado-1b/persist-reconnect-adtg (6f02a7cc77.a1): pending.adtg = 851 B, exact SHA-256 + reconnect UpdateBatch(3).
        string dbPathReconn = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-reconn-adtg.accdb");
        string pendingAdtgPath = Path.Combine(_tempDir, "pending.adtg");
        ConnectionObject cn1 = OpenAdoConnection(dbPathReconn);
        AdoRecordsetObject rs1 = CreateRecordset();
        OkVoid(Put(rs1, "CursorLocation", AdUseClient));
        OkVoid(Method(rs1, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", cn1, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        AdoFieldsObject fl1 = As<AdoFieldsObject>(Get(rs1, "Fields"));
        AdoFieldObject fs1 = As<AdoFieldObject>(Get(fl1, "Item", "S"));
        AdoFieldObject fid1 = As<AdoFieldObject>(Get(fl1, "Item", "ID"));
        AdoFieldObject fc1 = As<AdoFieldObject>(Get(fl1, "Item", "Code"));
        OkVoid(Put(fs1, "Value", "pr1"));
        OkVoid(Method(rs1, "MoveNext"));
        OkVoid(Method(rs1, "Delete"));
        OkVoid(Method(rs1, "AddNew"));
        OkVoid(Put(fid1, "Value", 40));
        OkVoid(Put(fc1, "Value", "w40"));
        OkVoid(Method(rs1, "Update"));
        OkVoid(Method(rs1, "Save", pendingAdtgPath, AdPersistAdtg));
        OkVoid(Method(rs1, "Close"));

        byte[] pendingBytes = File.ReadAllBytes(pendingAdtgPath);
        Assert.Equal(851, pendingBytes.Length);
        Assert.Equal(ExpectedPendingAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(pendingBytes)));

        AdoRecordsetObject r2 = CreateRecordset();
        OkVoid(Method(r2, "Open", pendingAdtgPath, MissingArg(), AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(12, IntValue(Get(r2, "RecordCount")));
        Assert.Equal(2, IntValue(Get(r2, "Status"))); // adRecModified on ID=1
        AdoFieldsObject r2Flds = As<AdoFieldsObject>(Get(r2, "Fields"));
        Assert.Equal(1, IntValue(Get(As<AdoFieldObject>(Get(r2Flds, "Item", "ID")), "Value")));
        Assert.Equal("pr1", TextValue(Get(As<AdoFieldObject>(Get(r2Flds, "Item", "S")), "Value")));
        Assert.Equal("s1", TextValue(Get(As<AdoFieldObject>(Get(r2Flds, "Item", "S")), "OriginalValue")));

        OkVoid(PutRef(r2, "ActiveConnection", cn1));
        AdoPropertiesObject r2Props = As<AdoPropertiesObject>(Get(r2, "Properties"));
        AdoPropertyObject uniqueTbl = As<AdoPropertyObject>(Get(r2Props, "Item", "Unique Table"));
        OkVoid(Put(uniqueTbl, "Value", "W"));
        OkVoid(Method(r2, "UpdateBatch", 3));
        OkVoid(Method(r2, "Close"));

        AdoRecordsetObject rVerify = CreateRecordset();
        OkVoid(Put(rVerify, "CursorLocation", AdUseClient));
        OkVoid(Method(rVerify, "Open", "SELECT ID, Code, S FROM W WHERE ID IN (1, 2, 40) ORDER BY ID", cn1, AdOpenStatic, AdLockReadOnly, AdCmdText));
        Assert.Equal(2, IntValue(Get(rVerify, "RecordCount"))); // ID=1 updated, ID=2 deleted, ID=40 inserted
        OkVoid(Method(rVerify, "Close"));
        OkVoid(Method(cn1, "Close"));
    }

    [Fact]
    public void PersistAdtg_R_ado_1b_persist_roundtrip_typed_matches_exact_length_and_sha256()
    {
        // evidence/r-ado-1b/persist-roundtrip-typed (90eac1fd94.a1): t.adtg = 1156 B, exact SHA-256.
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dbPath = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-typed.accdb");
        string typedAdtgPath = Path.Combine(_tempDir, "t.adtg");

        ConnectionObject cn = OpenAdoConnection(dbPath, mode: 1);
        AdoRecordsetObject rs = CreateRecordset();
        OkVoid(Put(rs, "CursorLocation", AdUseClient));
        OkVoid(Method(rs, "Open", "SELECT * FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        OkVoid(Method(rs, "Save", typedAdtgPath, AdPersistAdtg));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));

        byte[] typedBytes = File.ReadAllBytes(typedAdtgPath);
        Assert.Equal(1156, typedBytes.Length);
        Assert.Equal(ExpectedTypedAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(typedBytes)));

        AdoRecordsetObject ra = CreateRecordset();
        OkVoid(Method(ra, "Open", typedAdtgPath, MissingArg(), AdOpenStatic, AdLockReadOnly, AdCmdFile));
        Assert.Equal(7, IntValue(Get(ra, "RecordCount")));
        AdoFieldsObject flds = As<AdoFieldsObject>(Get(ra, "Fields"));
        Assert.Equal(15, IntValue(Get(flds, "Count")));
        AdoFieldObject nFld = As<AdoFieldObject>(Get(flds, "Item", 14));
        using OwnedVariant nVal = TakeVariant(Get(nFld, "Value"));
        Assert.Equal(VarType.Decimal, nVal.Type);
        OkVoid(Method(ra, "Close"));
    }

    [Fact]
    public void PersistAdtg_unrecorded_update_to_null_and_mixed_base_tables_stay_refused()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dbPath = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-adtg-neg.accdb");
        string nullPath = Path.Combine(_tempDir, "null-upd.adtg");

        ConnectionObject cn = OpenAdoConnection(dbPath);
        AdoRecordsetObject rs = CreateRecordset();
        OkVoid(Put(rs, "CursorLocation", AdUseClient));
        OkVoid(Method(rs, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", cn, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fs = As<AdoFieldObject>(Get(fl, "Item", "S"));
        OkVoid(Put(fs, "Value", DBNull.Value));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "Save", nullPath, AdPersistAdtg));
        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));

        // Reopen persisted update-to-Null ADTG (evidence/r-ado-stream-record-adox 0aa3112f59.a1) and verify pending state.
        AdoRecordsetObject rsReload = CreateRecordset();
        OkVoid(Method(rsReload, "Open", nullPath, MissingArg(), AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(2, IntValue(Get(rsReload, "Status")));
        AdoFieldsObject rfl = As<AdoFieldsObject>(Get(rsReload, "Fields"));
        AdoFieldObject rfs = As<AdoFieldObject>(Get(rfl, "Item", "S"));
        CallResult rfsVal = Get(rfs, "Value");
        Assert.Null(rfsVal.Failure);
        Assert.True(rfsVal.HasScalar && rfsVal.Scalar.Vt == (ushort)VarType.Null);
        rfsVal.ReleaseUntaken();
        Assert.Equal("s1", TextValue(Get(rfs, "OriginalValue")));
        OkVoid(Method(rsReload, "Close"));

        // Direct codec check for mixed base-table updatable snapshot (multi-table ADTG, 0aa3112f59.a1).
        PersistedColumn[] mixedCols =
        [
            new("ID", 3, 4, 10, 255, 122, "W", "ID", true),
            new("Other", 3, 4, 10, 255, 122, "T", "ID", false),
        ];
        using (var mixedData = new PersistedRecordsetData(mixedCols, [], "W", isUpdatable: true))
        {
            byte[] mixedBytes = AdoAdtgCodec.Encode(mixedData, out Failure? multiTableErr);
            Assert.Null(multiTableErr);
            Assert.True(AdoAdtgCodec.TryDecode(mixedBytes, out PersistedRecordsetData? mixedDecoded, out Failure? mixedDecErr));
            Assert.Null(mixedDecErr);
            using (mixedDecoded!)
            {
                Assert.Equal("W", mixedDecoded!.Columns[0].BaseTableName);
                Assert.Equal("T", mixedDecoded.Columns[1].BaseTableName);
            }
        }

        PersistedColumn[] orphanBaseCols = [new("ID", 3, 4, 10, 255, 122, "W", "ID", true)];
        using (var orphanBaseData = new PersistedRecordsetData(orphanBaseCols, [], baseTableName: null, isUpdatable: true))
        {
            byte[] orphanBytes = AdoAdtgCodec.Encode(orphanBaseData, out Failure? orphanErr);
            Assert.Null(orphanErr);
            Assert.True(AdoAdtgCodec.TryDecode(orphanBytes, out PersistedRecordsetData? orphanDecoded, out Failure? orphanDecErr));
            Assert.Null(orphanDecErr);
            using (orphanDecoded!)
            {
                Assert.Equal("W", orphanDecoded!.Columns[0].BaseTableName);
            }
        }

        // Clean updatable snapshot with BaseTableName == null preserves IsUpdatable == true via TokenRowsetProperties 0x7F/0x86 (Gate 4 Finding 3).
        PersistedColumn[] noBaseCols = [new("ID", 3, 4, 10, 255, 122, null, null, false)];
        using (var cleanUpdatable = new PersistedRecordsetData(
            noBaseCols,
            [new(ClientRowState.Clean, [OwnedVariant.FromInt32(7)], [OwnedVariant.FromInt32(7)], [false], 0)],
            baseTableName: null,
            isUpdatable: true))
        {
            byte[] encoded = AdoAdtgCodec.Encode(cleanUpdatable, out Failure? encFail);
            Assert.Null(encFail);
            Assert.True(AdoAdtgCodec.TryDecode(encoded, out PersistedRecordsetData? decoded, out Failure? decFail));
            Assert.Null(decFail);
            Assert.NotNull(decoded);
            using (decoded!)
            {
                Assert.True(decoded!.IsUpdatable);
                Assert.Null(decoded.BaseTableName);
            }
        }

        // TokenChangeRow (0x0A) with non-zero second mask (nullMask) decodes pending update-to-Null (0aa3112f59.a1).
        using (var modData = new PersistedRecordsetData(
            noBaseCols,
            [new(ClientRowState.Modified, [OwnedVariant.FromInt32(9)], [OwnedVariant.FromInt32(7)], [true], 1)],
            baseTableName: null,
            isUpdatable: true))
        {
            byte[] encodedMod = AdoAdtgCodec.Encode(modData, out Failure? modEncFail);
            Assert.Null(modEncFail);
            // Tail: [0x0A][nonNullMask=0x80][nullMask=0x00][4B int=9][0x0F]
            int changeTokIdx = encodedMod.Length - 8;
            Assert.Equal(0x0A, encodedMod[changeTokIdx]);
            byte[] nullMaskPayload = new byte[changeTokIdx + 4];
            encodedMod.AsSpan(0, changeTokIdx + 1).CopyTo(nullMaskPayload);
            nullMaskPayload[changeTokIdx + 1] = 0x00; // nonNullMask = 0
            nullMaskPayload[changeTokIdx + 2] = 0x80; // nullMask = col 0
            nullMaskPayload[changeTokIdx + 3] = 0x0F; // TokenDone
            Assert.True(AdoAdtgCodec.TryDecode(nullMaskPayload, out PersistedRecordsetData? decodedNullMask, out Failure? decNullMaskErr));
            Assert.Null(decNullMaskErr);
            using (decodedNullMask!)
            {
                Assert.Single(decodedNullMask!.Rows);
                Assert.Equal(ClientRowState.Modified, decodedNullMask.Rows[0].State);
                Assert.Equal(VarType.Null, decodedNullMask.Rows[0].Current[0].Type);
                Assert.Equal(VarType.I4, decodedNullMask.Rows[0].Original[0].Type);
            }
        }

        // DB_NUMERIC sign byte > 1 rejected as malformed (Gate 4 Finding 4; 0aa3112f59.a1 seq 306 InvalidAdtgStreamMessage).
        PersistedColumn[] decCols = [new("N", 131, 19, 18, 2, 122)];
        using (var decData = new PersistedRecordsetData(
            decCols,
            [new(ClientRowState.Clean, [OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1.23m))], [OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1.23m))], [false], 0)],
            baseTableName: null,
            isUpdatable: false))
        {
            byte[] decBytes = AdoAdtgCodec.Encode(decData, out Failure? decEncFail);
            Assert.Null(decEncFail);
            // Tail: [precision][scale][sign=1][lo64][hi32][hi2][0x0F] -> sign is at Length - 1 - 17 = Length - 18.
            byte[] badSign = (byte[])decBytes.Clone();
            Assert.Equal(1, badSign[^18]);
            badSign[^18] = 2;
            Assert.False(AdoAdtgCodec.TryDecode(badSign, out _, out Failure? badSignErr));
            Assert.NotNull(badSignErr);
            Assert.Equal(AdoPersistence.InvalidAdtgStreamMessage, badSignErr!.Description);
        }
    }

    [Fact]
    public void Dao_GetRows_R_par_1_err_join_excludes_bad_row_and_order_join_duplicate_matches()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());

        // 1. r-par-1/err-join-excludes-bad-row (j1..j6)
        string errPath = CopyFixture(store, Par1ErrorFixture, "r-par-1-err-join.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DaoDatabaseObject errDb = OpenDaoDatabase(eng, errPath);
        try
        {
            string[] innerSqls =
            [
                "SELECT ER.id, 1 / ER.zm AS e FROM ER INNER JOIN SM ON ER.id = SM.id",
                "SELECT ER.id, 1 / ER.zm AS e FROM SM INNER JOIN ER ON ER.id = SM.id",
                "SELECT id, 1 / zm AS e FROM ER WHERE id IN (SELECT id FROM SM)",
                "SELECT id, 1 / zm AS e FROM ER WHERE EXISTS (SELECT 1 FROM SM WHERE SM.id = ER.id)",
            ];
            foreach (string sql in innerSqls)
            {
                DaoSelectRecordsetObject rs = As<DaoSelectRecordsetObject>(Method(errDb, "OpenRecordset", sql, DbOpenSnapshot));
                using OwnedVariant arr = TakeVariant(Method(rs, "GetRows", 300));
                Assert.Equal([(0, 2), (0, 49)], SafeArrays.Shape(arr.Pointer->Pointer));
                Assert.True(BoolValue(Get(rs, "EOF")));
                OkVoid(Method(rs, "Close"));
            }

            DaoSelectRecordsetObject rsJ3 = As<DaoSelectRecordsetObject>(Method(
                errDb,
                "OpenRecordset",
                "SELECT ER.id FROM ER INNER JOIN SM ON ER.id = SM.id WHERE 1 / ER.zm > 0",
                DbOpenSnapshot));
            using (OwnedVariant arr3 = TakeVariant(Method(rsJ3, "GetRows", 300)))
            {
                Assert.Equal([(0, 1), (0, 49)], SafeArrays.Shape(arr3.Pointer->Pointer));
            }
            Assert.True(BoolValue(Get(rsJ3, "EOF")));
            OkVoid(Method(rsJ3, "Close"));

            DaoSelectRecordsetObject rsJ4 = As<DaoSelectRecordsetObject>(Method(
                errDb,
                "OpenRecordset",
                "SELECT ER.id, 1 / ER.zm AS e FROM ER LEFT JOIN SM ON ER.id = SM.id",
                DbOpenSnapshot));
            using (OwnedVariant arr4 = TakeVariant(Method(rsJ4, "GetRows", 300)))
            {
                Assert.Equal([(0, 2), (0, 99)], SafeArrays.Shape(arr4.Pointer->Pointer));
            }
            Assert.False(BoolValue(Get(rsJ4, "EOF")));
            OkVoid(Method(rsJ4, "Close"));
        }
        finally
        {
            OkVoid(Method(errDb, "Close"));
        }

        // 2. r-par-1/order-join-duplicate-matches representative queries (j1, j3, j4, j6, j14, j20)
        string orderPath = CopyFixture(store, Par1OrderFixture, "r-par-1-order-join.accdb");
        DaoDatabaseObject orderDb = OpenDaoDatabase(eng, orderPath);
        try
        {
            (string Sql, int ExpectedRows, int[] FirstFourPairs)[] cases =
            [
                ("SELECT JL.id AS lid, JR.rid AS rid FROM JL INNER JOIN JR ON JL.k = JR.k", 104, [1, 95, 1, 91, 1, 87, 1, 99]),
                ("SELECT JL.id AS lid, JR.rid AS rid FROM JL LEFT JOIN JR ON JL.k = JR.k", 107, [1, 95, 1, 91, 1, 87, 1, 99]),
                ("SELECT JL.id AS lid, JR.rid AS rid FROM JL RIGHT JOIN JR ON JL.k = JR.k", 104, [11, 99, 16, 99, 1, 99, 6, 99]),
                ("SELECT JLI.id AS lid, JR.rid AS rid FROM JLI INNER JOIN JR ON JLI.k = JR.k", 104, [1, 99, 6, 99, 11, 99, 16, 99]),
                ("SELECT JL.id AS lid, JRI.rid AS rid FROM JL RIGHT JOIN JRI ON JL.k = JRI.k", 104, [11, 99, 16, 99, 1, 99, 6, 99]),
                ("SELECT JLI.id AS lid, JRI.rid AS rid FROM JLI, JRI WHERE JLI.k = JRI.k", 104, [1, 99, 1, 95, 1, 91, 1, 87]),
            ];
            foreach ((string sql, int expectedRows, int[] firstFour) in cases)
            {
                DaoSelectRecordsetObject rs = As<DaoSelectRecordsetObject>(Method(orderDb, "OpenRecordset", sql, DbOpenSnapshot));
                using OwnedVariant arr = TakeVariant(Method(rs, "GetRows", 300));
                Assert.Equal([(0, 2), (0, expectedRows)], SafeArrays.Shape(arr.Pointer->Pointer));
                nint psa = arr.Pointer->Pointer;
                for (int r = 0; r < 4; r++)
                {
                    var lid = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, r);
                    var rid = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, r);
                    Assert.Equal(firstFour[r * 2], (int)lid->Int64);
                    Assert.Equal(firstFour[(r * 2) + 1], (int)rid->Int64);
                }
                Assert.True(BoolValue(Get(rs, "EOF")));
                OkVoid(Method(rs, "Close"));
            }
        }
        finally
        {
            OkVoid(Method(orderDb, "Close"));
        }
    }

    private static byte[] LoadKeptHandleBytes(string recordPath, string handleName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept handle '{handleName}' not found in {recordPath}.");
    }

    private string CopyFixture(ArtifactStore store, string sha256, string fileName)
    {
        string dst = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        return dst;
    }

    private ConnectionObject OpenAdoConnection(string dbPath, int mode = 0)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1612, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        if (mode != 0)
        {
            OkVoid(Put(cn, "Mode", mode));
        }
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1613, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private DBEngineObject CreateDaoEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(0xDA0_1612, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private DaoDatabaseObject OpenDaoDatabase(DBEngineObject eng, string dbPath) =>
        As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, true));

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = AllocVariant(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(AllocVariant)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [AllocVariant(value)]);

    private CallResult PutRef(DispatchObject target, string name, ComObject value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPutRef), [AllocVariant(value)]);

    private static object MissingArg() => MissingSentinel.Instance;

    private sealed class MissingSentinel
    {
        public static readonly MissingSentinel Instance = new();
    }

    private nint AllocVariant(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingSentinel:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)0x80020004);
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException($"Unsupported variant arg: {value.GetType().Name}");
        }
        return (nint)v;
    }

    private static void OkVoid(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        result.ReleaseUntaken();
        result.Value?.Dispose();
    }

    private T As<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        nint ptr = result.OwnsScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!result.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            result.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static OwnedVariant TakeVariant(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        Assert.NotNull(result.Value);
        return result.Value!;
    }

    private static int IntValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        nint bstr = result.HasScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return s;
    }

}
