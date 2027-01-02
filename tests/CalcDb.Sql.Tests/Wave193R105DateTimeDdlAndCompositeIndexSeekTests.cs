using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 193 Track 1 ACE 16 regression &amp; scaling tests grounded in sealed <c>r-q105-ready-gate</c> records:
/// <list type="bullet">
///   <item><c>evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb</c> (<c>eec9a5ae3a.a1</c>,
///     6 kept ACCDB/MDB snapshots): single &amp; composite <c>DATETIME</c> <c>PRIMARY KEY</c> (named &amp; unnamed),
///     <c>UNIQUE</c> constraints, <c>CREATE [UNIQUE] INDEX</c> ASC/DESC &amp; populated <c>NULL</c>+date index,
///     <c>ALTER TABLE ADD CONSTRAINT</c> PK/UNIQUE, <c>3022</c>/<c>3058</c> enforcement, fractional &amp; pre-1899 dates,
///     and <see cref="TableCursor.Seek"/> with 0 <see cref="NativeImageComparison"/> findings.</item>
///   <item><c>evidence/r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb</c> (<c>0e3ee585a8.a1</c>):
///     all 20 queries across <see cref="ResultKind.Dynaset"/>, <see cref="ResultKind.Snapshot"/>, and
///     <see cref="ResultKind.ForwardOnly"/> on both ACCDB &amp; Jet 4 MDB verifying exact rows and exact ACE 16 row order.</item>
///   <item>20,000-row scaling proof for both single-column <c>LONG</c> PK and composite <c>(LONG, DATETIME)</c> PK
///     proving <c>O(log N)</c> page loads (<see cref="PageCache.Counters"/> delta &lt;= 20 vs &gt; 100 full-scan pages),
///     plus <c>Text</c>/<c>DESC</c>, bound parameters, all 9 indexed types, edge guards, and in-transaction
///     <c>BeginTrans</c> uncommitted visibility.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave193R105DateTimeDdlAndCompositeIndexSeekTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    // -------------------------------------------------------------------------
    // 1. D1: r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q105_ddl_datetime_and_composite_pk_index_replay_accdb_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");

        Assert.True(snaps.ContainsKey("accdb-empty"));
        Assert.True(snaps.ContainsKey("accdb-after-ddl"));
        Assert.True(snaps.ContainsKey("accdb-after-rows"));

        Assert.Empty(NativeImageInspector.VerifyStandalone(snaps["accdb-empty"], D).Findings);

        byte[] img = (byte[])snaps["accdb-empty"].Clone();
        img = ReplayR105DdlSession(img);
        AssertZeroStructuralFindings(snaps["accdb-after-ddl"], img, "accdb-after-ddl");

        img = ReplayR105RowsAndSeekSession(img);
        AssertZeroStructuralFindings(snaps["accdb-after-rows"], img, "accdb-after-rows");
    }

    [Fact]
    public void R_q105_ddl_datetime_and_composite_pk_index_replay_mdb_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");

        Assert.True(snaps.ContainsKey("mdb-empty"));
        Assert.True(snaps.ContainsKey("mdb-after-ddl"));
        Assert.True(snaps.ContainsKey("mdb-after-rows"));

        Assert.Empty(NativeImageInspector.VerifyStandalone(snaps["mdb-empty"], D).Findings);

        byte[] img = (byte[])snaps["mdb-empty"].Clone();
        img = ReplayR105DdlSession(img);
        AssertZeroStructuralFindings(snaps["mdb-after-ddl"], img, "mdb-after-ddl");

        img = ReplayR105RowsAndSeekSession(img);
        AssertZeroStructuralFindings(snaps["mdb-after-rows"], img, "mdb-after-rows");
    }

    [Fact]
    public void R_q105_ddl_unrecorded_datetime_pk_and_index_neighbours_remain_refused_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");
        using var db = new WritableSqlFixture((byte[])snaps["accdb-empty"].Clone());

        // Unrecorded single-column unnamed DateTime PK -> NotModelled.DdlPrimaryKeyShape
        ActionOutcome unnamedSingle = DdlExecutor.Execute(
            "CREATE TABLE BadDt1 (D DATETIME PRIMARY KEY, V DOUBLE)",
            db,
            options: DbFailOnError,
            source: ActionErrorSource.Database);
        Assert.False(unnamedSingle.Succeeded);
        Assert.Equal("NotModelled.DdlPrimaryKeyShape", unnamedSingle.Failure?.NotModelled);

        // Unrecorded (DateTime, Long) reversed composite PK -> NotModelled.DdlPrimaryKeyShape
        ActionOutcome revPair = DdlExecutor.Execute(
            "CREATE TABLE BadDt2 (D DATETIME, S LONG, CONSTRAINT PK_BadDt2 PRIMARY KEY (D, S))",
            db,
            options: DbFailOnError,
            source: ActionErrorSource.Database);
        Assert.False(revPair.Succeeded);
        Assert.Equal("NotModelled.DdlPrimaryKeyShape", revPair.Failure?.NotModelled);

        // Unrecorded ADO route DateTime PK -> NotModelled.DdlPrimaryKeyShape
        ActionOutcome adoDtPk = DdlExecutor.Execute(
            "CREATE TABLE BadDt3 (D DATETIME CONSTRAINT PK_BadDt3 PRIMARY KEY, V DOUBLE)",
            db,
            options: DbFailOnError,
            source: ActionErrorSource.Ado);
        Assert.False(adoDtPk.Succeeded);
        Assert.Equal("NotModelled.DdlPrimaryKeyShape", adoDtPk.Failure?.NotModelled);

        // Unnamed DateTime UNIQUE in CREATE TABLE is now recorded in evidence/r-q128-ddl-targeted/unique-create-and-alter-* (TUqDateAnon);
        // unrecorded unnamed Single UNIQUE in CREATE TABLE -> NotModelled.DdlUniqueConstraint
        ActionOutcome unnamedUq = DdlExecutor.Execute(
            "CREATE TABLE BadDt4 (ID LONG CONSTRAINT PK_BadDt4 PRIMARY KEY, S SINGLE UNIQUE)",
            db,
            options: DbFailOnError,
            source: ActionErrorSource.Database);
        Assert.False(unnamedUq.Succeeded);
        Assert.Equal("NotModelled.DdlUniqueConstraint", unnamedUq.Failure?.NotModelled);
    }

    private static byte[] ReplayR105DdlSession(byte[] emptyImage)
    {
        using var db = new WritableSqlFixture(emptyImage);
        ExecDdl(db, "CREATE TABLE Observations (SeriesId LONG, ObsDay DATETIME, Amount DOUBLE, CONSTRAINT PK_Obs PRIMARY KEY (SeriesId, ObsDay))");
        ExecDdl(db, "CREATE TABLE ObsAnon (SeriesId LONG, ObsDay DATETIME, Amount DOUBLE, PRIMARY KEY (SeriesId, ObsDay))");
        ExecDdl(db, "CREATE TABLE TDatePk (D DATETIME CONSTRAINT PK_TDatePk PRIMARY KEY, V DOUBLE)");
        ExecDdl(db, "CREATE TABLE TDateUq (ID LONG CONSTRAINT PK_TDateUq PRIMARY KEY, D DATETIME CONSTRAINT UQ_TDateUq_D UNIQUE, Tag TEXT(20), CONSTRAINT UQ_TDateUq_TagD UNIQUE (Tag, D))");
        ExecDdl(db, "CREATE TABLE TTextDatePk (Tag TEXT(20), ObsDay DATETIME, Amount DOUBLE, CONSTRAINT PK_TTextDatePk PRIMARY KEY (Tag, ObsDay))");
        ExecDdl(db, "CREATE TABLE TIdx (ID LONG CONSTRAINT PK_TIdx PRIMARY KEY, SeriesId LONG, ObsDay DATETIME, Tag TEXT(20), Amt DOUBLE)");
        ExecDdl(db, "CREATE INDEX IX_ObsDay ON TIdx (ObsDay)");
        ExecDdl(db, "CREATE TABLE TIdx2 (ID LONG CONSTRAINT PK_TIdx2 PRIMARY KEY, ObsDay DATETIME, Amt DOUBLE)");
        ExecDdl(db, "CREATE UNIQUE INDEX UX_ObsDay ON TIdx2 (ObsDay)");
        ExecDdl(db, "CREATE INDEX IX_ObsDay_Desc ON TIdx (ObsDay DESC)");
        ExecDdl(db, "CREATE INDEX IX_Ser_Day_Desc ON TIdx (SeriesId ASC, ObsDay DESC)");
        ExecDdl(db, "CREATE TABLE TAlt (SeriesId LONG, ObsDay DATETIME, V DOUBLE)");
        ExecDdl(db, "ALTER TABLE TAlt ADD CONSTRAINT PK_TAlt PRIMARY KEY (SeriesId, ObsDay)");
        ExecDdl(db, "CREATE TABLE TAltUq (ID LONG CONSTRAINT PK_TAltUq PRIMARY KEY, SeriesId LONG, ObsDay DATETIME)");
        ExecDdl(db, "ALTER TABLE TAltUq ADD CONSTRAINT UQ_TAltUq UNIQUE (SeriesId, ObsDay)");
        ExecDdl(db, "CREATE TABLE TPop (ID LONG CONSTRAINT PK_TPop PRIMARY KEY, ObsDay DATETIME, V DOUBLE)");

        // Verify metadata mirrors ACE 16 (eec9a5ae3a.a1 calls 31..46)
        TableDefinition obs = db.Table("Observations")!;
        LogicalIndex pkObs = Assert.Single(obs.LogicalIndexes);
        Assert.Equal("PK_Obs", pkObs.Name);
        Assert.Equal(D.IndexDescriptor.PrimaryKeyType, pkObs.IndexType);
        PhysicalIndex pkObsPhys = obs.PhysicalIndexes[pkObs.PhysicalNumber];
        Assert.Equal(2, pkObsPhys.Columns.Count);
        Assert.True(pkObsPhys.Columns[0].Ascending);
        Assert.True(pkObsPhys.Columns[1].Ascending);

        TableDefinition obsAnon = db.Table("ObsAnon")!;
        LogicalIndex pkAnon = Assert.Single(obsAnon.LogicalIndexes);
        Assert.StartsWith("Index_", pkAnon.Name, StringComparison.Ordinal);
        Assert.Equal(D.IndexDescriptor.PrimaryKeyType, pkAnon.IndexType);

        TableDefinition tidx = db.Table("TIdx")!;
        Assert.Equal(4, tidx.LogicalIndexes.Count);
        LogicalIndex serDayDesc = tidx.LogicalIndexes.Single(i => i.Name == "IX_Ser_Day_Desc");
        PhysicalIndex serDayDescPhys = tidx.PhysicalIndexes[serDayDesc.PhysicalNumber];
        Assert.True(serDayDescPhys.Columns[0].Ascending);
        Assert.False(serDayDescPhys.Columns[1].Ascending);

        FlushClose(db);
        return db.Image.Snapshot();
    }

    private static byte[] ReplayR105RowsAndSeekSession(byte[] afterDdlImage)
    {
        using var db = new WritableSqlFixture(afterDdlImage);

        // Observations: fractional time-of-day, negative pre-1899 date, 3022 duplicate, 3058 NULLs
        ExecAction(db, "INSERT INTO Observations VALUES (1, #2025-01-02#, 10.5)");
        ExecAction(db, "INSERT INTO Observations VALUES (1, #2025-01-02 06:30:00#, 11.25)");
        ExecAction(db, "INSERT INTO Observations VALUES (1, #1899-12-28#, -2.5)");
        AssertActionAceError(db, "INSERT INTO Observations VALUES (1, #2025-01-02#, 99.0)", 3022);
        AssertActionAceError(db, "INSERT INTO Observations VALUES (1, NULL, 5.0)", 3058);
        AssertActionAceError(db, "INSERT INTO Observations VALUES (NULL, #2025-01-03#, 5.0)", 3058);

        // TDatePk: single-column DateTime PK
        ExecAction(db, "INSERT INTO TDatePk VALUES (#2025-01-02#, 1.0)");
        ExecAction(db, "INSERT INTO TDatePk VALUES (#2025-01-02 06:30:00#, 2.0)");
        ExecAction(db, "INSERT INTO TDatePk VALUES (#1899-12-28#, 3.0)");
        AssertActionAceError(db, "INSERT INTO TDatePk VALUES (#2025-01-02#, 4.0)", 3022);
        AssertActionAceError(db, "INSERT INTO TDatePk VALUES (NULL, 5.0)", 3058);

        // TDateUq: DateTime & (Tag, D) UNIQUE allowing multiple NULLs
        ExecAction(db, "INSERT INTO TDateUq VALUES (1, #2025-01-02#, 'a')");
        AssertActionAceError(db, "INSERT INTO TDateUq VALUES (2, #2025-01-02#, 'b')", 3022);
        ExecAction(db, "INSERT INTO TDateUq VALUES (3, NULL, 'a')");
        ExecAction(db, "INSERT INTO TDateUq VALUES (4, NULL, 'a')");
        ExecAction(db, "INSERT INTO TDateUq VALUES (5, NULL, NULL)");
        ExecAction(db, "INSERT INTO TDateUq VALUES (6, NULL, NULL)");

        // TTextDatePk: case-insensitive 'ALPHA' vs 'alpha' -> 3022
        ExecAction(db, "INSERT INTO TTextDatePk VALUES ('alpha', #2025-01-02#, 1.5)");
        AssertActionAceError(db, "INSERT INTO TTextDatePk VALUES ('ALPHA', #2025-01-02#, 2.5)", 3022);
        ExecAction(db, "INSERT INTO TTextDatePk VALUES ('alpha', #2025-01-02 06:30:00#, 3.5)");

        // TIdx2: CREATE UNIQUE INDEX UX_ObsDay
        ExecAction(db, "INSERT INTO TIdx2 VALUES (1, #2025-01-02#, 1.0)");
        AssertActionAceError(db, "INSERT INTO TIdx2 VALUES (2, #2025-01-02#, 2.0)", 3022);
        ExecAction(db, "INSERT INTO TIdx2 VALUES (3, NULL, 3.0)");
        ExecAction(db, "INSERT INTO TIdx2 VALUES (4, NULL, 4.0)");

        // TAlt & TAltUq: ALTER TABLE ADD CONSTRAINT PK / UNIQUE
        ExecAction(db, "INSERT INTO TAlt VALUES (1, #2025-01-02#, 1.0)");
        AssertActionAceError(db, "INSERT INTO TAlt VALUES (1, #2025-01-02#, 2.0)", 3022);
        AssertActionAceError(db, "INSERT INTO TAlt VALUES (1, NULL, 3.0)", 3058);

        ExecAction(db, "INSERT INTO TAltUq VALUES (1, 1, #2025-01-02#)");
        AssertActionAceError(db, "INSERT INTO TAltUq VALUES (2, 1, #2025-01-02#)", 3022);
        ExecAction(db, "INSERT INTO TAltUq VALUES (3, 1, NULL)");
        ExecAction(db, "INSERT INTO TAltUq VALUES (4, 1, NULL)");

        // TPop: populated CREATE INDEX over NULL + dates
        ExecAction(db, "INSERT INTO TPop VALUES (1, #2025-01-03#, 30.0)");
        ExecAction(db, "INSERT INTO TPop VALUES (2, NULL, 0.0)");
        ExecAction(db, "INSERT INTO TPop VALUES (3, #2025-01-01#, 10.0)");
        ExecDdl(db, "CREATE INDEX IX_Pop_Day ON TPop (ObsDay)");

        // TableCursor composite Seek on Observations.PK_Obs (eec9a5ae3a.a1 calls 92..116, 190..214)
        TableDefinition obs = db.Table("Observations")!;
        ColumnDescriptor obsDayCol = obs.Columns.Single(c => c.Name == "ObsDay");
        ColumnDescriptor amountCol = obs.Columns.Single(c => c.Name == "Amount");
        using (TableCursor cur = db.OpenCursor(obs, out string? curErr)!)
        {
            Assert.Null(curErr);
            Assert.Equal(IndexRefusal.None, cur.SetIndex("PK_Obs"));

            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [IntKey(1), DateKey(45659.0)], out bool found1));
            Assert.True(found1);
            Assert.Equal(45659.0, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(obsDayCol).Value.Bits)));
            Assert.Equal(10.5, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(amountCol).Value.Bits)));

            double frac = 45659.0 + (6.5 / 24.0);
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [IntKey(1), DateKey(frac)], out bool found2));
            Assert.True(found2);
            Assert.Equal(11.25, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(amountCol).Value.Bits)));

            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [IntKey(1), DateKey(-2.0)], out bool found3));
            Assert.True(found3);
            Assert.Equal(-2.5, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(amountCol).Value.Bits)));

            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.GreaterOrEqual, [IntKey(1), DateKey(45658.0)], out bool found4));
            Assert.True(found4);
            Assert.Equal(45659.0, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(obsDayCol).Value.Bits)));
            Assert.Equal(10.5, BitConverter.Int64BitsToDouble(unchecked((long)cur.Read(amountCol).Value.Bits)));

            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [IntKey(1), DateKey(45662.0)], out bool found5));
            Assert.False(found5);
        }

        FlushClose(db);
        return db.Image.Snapshot();
    }

    // -------------------------------------------------------------------------
    // 2. D2: r-q105-ready-gate/sql-composite-index-seek-range-and-roworder-accdb-mdb (0e3ee585a8.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("accdb-empty")]
    [InlineData("mdb-empty")]
    public void R_q105_sql_composite_index_seek_range_and_roworder_exact_replay(string emptySnapshotLabel)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");
        using var db = new WritableSqlFixture((byte[])snaps[emptySnapshotLabel].Clone());

        // Exact DDL & out-of-PK-order INSERT sequence from 0e3ee585a8.a1 calls 4..29 / 274..299
        ExecDdl(db, "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V DOUBLE)");
        ExecAction(db, "INSERT INTO T1 VALUES (5, 50.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (1, 10.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (8, 80.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (3, 30.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (7, 70.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (2, 20.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (6, 60.0)");
        ExecAction(db, "INSERT INTO T1 VALUES (4, 40.0)");

        ExecDdl(db, "CREATE TABLE Obs (SeriesId LONG, ObsDay DATETIME, Tag TEXT(10), Amount DOUBLE, CONSTRAINT PK_Obs PRIMARY KEY (SeriesId, ObsDay))");
        ExecDdl(db, "CREATE INDEX IX_Tag_Day ON Obs (Tag ASC, ObsDay DESC)");
        ExecAction(db, "INSERT INTO Obs VALUES (3, #2025-01-04#, 'Beta', 34.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-04#, 'alpha', 14.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-04#, 'Alpha', 35.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-02#, 'alpha', 25.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (3, #2025-01-02#, 'gamma', 32.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-02#, 'Beta', 12.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-05#, NULL, 15.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-05#, 'Beta', 22.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (3, #2025-01-05#, 'Alpha', 35.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (3, #2025-01-01#, 'alpha', 31.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-01#, 'gamma', 10.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-01#, 'Alpha', 11.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-03#, 'Alpha', 15.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-03#, 'gamma', 13.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (3, #2025-01-03#, NULL, 33.0)");

        // q01: unfiltered T1 (Dynaset=PK, Snapshot/ForwardOnly=storage)
        AssertQueryIds(db, "SELECT ID, V FROM T1", ResultKind.Dynaset, [1, 2, 3, 4, 5, 6, 7, 8]);
        AssertQueryIds(db, "SELECT ID, V FROM T1", ResultKind.Snapshot, [5, 1, 8, 3, 7, 2, 6, 4]);
        AssertQueryIds(db, "SELECT ID, V FROM T1", ResultKind.ForwardOnly, [5, 1, 8, 3, 7, 2, 6, 4]);

        // q02..q04: point hit, miss, Null
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID = 5", k, [5]);
            AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID = 999", k, []);
            AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID = Null", k, []);
        }

        // q05..q07: single-column PK ranges
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID >= 2 AND ID <= 5", ResultKind.Dynaset, [2, 3, 4, 5]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID >= 2 AND ID <= 5", ResultKind.Snapshot, [5, 3, 2, 4]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID >= 2 AND ID <= 5", ResultKind.ForwardOnly, [5, 3, 2, 4]);

        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID BETWEEN 2 AND 5", ResultKind.Dynaset, [2, 3, 4, 5]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID BETWEEN 2 AND 5", ResultKind.Snapshot, [5, 3, 2, 4]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID BETWEEN 2 AND 5", ResultKind.ForwardOnly, [5, 3, 2, 4]);

        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID > 4", ResultKind.Dynaset, [5, 6, 7, 8]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID > 4", ResultKind.Snapshot, [5, 8, 7, 6]);
        AssertQueryIds(db, "SELECT ID, V FROM T1 WHERE ID > 4", ResultKind.ForwardOnly, [5, 8, 7, 6]);

        // q08: unfiltered Obs
        (int, double)[] obsPkOrder =
        [
            (1, 45658), (1, 45659), (1, 45660), (1, 45661), (1, 45662),
            (2, 45658), (2, 45659), (2, 45660), (2, 45661), (2, 45662),
            (3, 45658), (3, 45659), (3, 45660), (3, 45661), (3, 45662),
        ];
        (int, double)[] obsStorageOrder =
        [
            (3, 45661), (1, 45661), (2, 45661), (2, 45659), (3, 45659),
            (1, 45659), (1, 45662), (2, 45662), (3, 45662), (3, 45658),
            (2, 45658), (1, 45658), (2, 45660), (1, 45660), (3, 45660),
        ];
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs", ResultKind.Dynaset, obsPkOrder);
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs", ResultKind.Snapshot, obsStorageOrder);
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs", ResultKind.ForwardOnly, obsStorageOrder);

        // q09 & q10: composite PK exact seek (both conjunct orders)
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 AND ObsDay = #2025-01-03#", k, [(2, 45660)]);
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE ObsDay = #2025-01-03# AND SeriesId = 2", k, [(2, 45660)]);
        }

        // q11: composite PK prefix equality (Dynaset=PK order, Snapshot/ForwardOnly=storage order)
        (int, double)[] s2PkOrder = [(2, 45658), (2, 45659), (2, 45660), (2, 45661), (2, 45662)];
        (int, double)[] s2StorageOrder = [(2, 45661), (2, 45659), (2, 45662), (2, 45658), (2, 45660)];
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2", ResultKind.Dynaset, s2PkOrder);
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2", ResultKind.Snapshot, s2StorageOrder);
        AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2", ResultKind.ForwardOnly, s2StorageOrder);

        // q12 & q13: explicit ORDER BY ObsDay ASC / DESC
        (int, double)[] s2Desc = [(2, 45662), (2, 45661), (2, 45660), (2, 45659), (2, 45658)];
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 ORDER BY ObsDay", k, s2PkOrder);
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 ORDER BY ObsDay DESC", k, s2Desc);
        }

        // q14, q15, q16: composite PK prefix + trailing range (Dynaset=PK order, Snapshot/ForwardOnly=storage order)
        (int, double)[] s2MidPk = [(2, 45659), (2, 45660), (2, 45661)];
        (int, double)[] s2MidStorage = [(2, 45661), (2, 45659), (2, 45660)];
        string[] midQueries =
        [
            "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 AND ObsDay >= #2025-01-02# AND ObsDay <= #2025-01-04#",
            "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 AND ObsDay BETWEEN #2025-01-02# AND #2025-01-04#",
            "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 AND ObsDay > #2025-01-01# AND ObsDay < #2025-01-05#",
        ];
        foreach (string q in midQueries)
        {
            AssertQueryPairs(db, q, ResultKind.Dynaset, s2MidPk);
            AssertQueryPairs(db, q, ResultKind.Snapshot, s2MidStorage);
            AssertQueryPairs(db, q, ResultKind.ForwardOnly, s2MidStorage);
        }

        // q17: PK prefix + range + residual non-indexed predicate (ALL 3 cursor kinds -> storage order!)
        (int, double)[] q17Expected = [(2, 45661), (2, 45659), (2, 45662)];
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 2 AND ObsDay >= #2025-01-02# AND Amount > 20", k, q17Expected);
        }

        // q18: secondary index prefix equality (case-insensitive Tag = 'alpha', ALL 3 cursor kinds -> storage order!)
        (int, double)[] q18Expected = [(1, 45661), (2, 45661), (2, 45659), (3, 45662), (3, 45658), (1, 45658), (2, 45660)];
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE Tag = 'alpha'", k, q18Expected);
        }

        // q19: secondary index prefix + DESC range (ALL 3 cursor kinds -> storage order!)
        (int, double)[] q19Expected = [(1, 45661), (2, 45661), (2, 45659), (2, 45660)];
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE Tag = 'alpha' AND ObsDay >= #2025-01-02# AND ObsDay <= #2025-01-04#", k, q19Expected);
        }

        // q20: secondary index prefix + DESC range + ORDER BY ObsDay ASC (exact ACE tie order: (2,45661) before (1,45661))
        (int, double)[] q20Expected = [(2, 45659), (2, 45660), (2, 45661), (1, 45661), (3, 45662)];
        foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
        {
            AssertQueryPairs(db, "SELECT SeriesId, ObsDay FROM Obs WHERE Tag = 'alpha' AND ObsDay >= #2025-01-02# ORDER BY ObsDay ASC", k, q20Expected);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Scaling Proof: 1,000-row & 40,000-row O(log N) page-load verification
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1_000)]
    [InlineData(20_000)]
    public void Composite_and_single_pk_seek_and_prefix_range_pin_O_log_N_pages(int totalRows)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");

        const int daysPerSeries = 100;
        int seriesCount = totalRows / daysPerSeries;
        const double baseDay = 45658.0; // #2025-01-01#

        byte[] populatedImage;
        using (var buildDb = new WritableSqlFixture((byte[])snaps["accdb-empty"].Clone(), minCacheFrames: 2048))
        {
            ExecDdl(buildDb, "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V DOUBLE)");
            ExecDdl(buildDb, "CREATE TABLE Observations (SeriesId LONG, ObsDay DATETIME, Amount DOUBLE, CONSTRAINT PK_Obs PRIMARY KEY (SeriesId, ObsDay))");

            // Insert out of PK order using ISAM EditFrame batched in one StatementScope per table (avoids 80k individual
            // autocommit publications while keeping normal extent allocation and identical B-tree structure).
            TableDefinition t1 = buildDb.Table("T1")!;
            TableEditContext t1Ctx = buildDb.EditContext("T1", out string? t1Err)!;
            Assert.Null(t1Err);
            ColumnDescriptor t1Id = t1.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor t1V = t1.Columns.Single(c => c.Name == "V");

            using (TableCursor t1Cur = buildDb.OpenCursor(t1, out string? curErr)!)
            {
                Assert.Null(curErr);
                using var frame = new EditFrame(t1Ctx, t1Cur, buildDb.Workspace);
                using StatementScope stmt = buildDb.Workspace.BeginStatement();
                for (int i = 0; i < totalRows; i++)
                {
                    // Deterministic coprime permutation so storage order != PK order.
                    int id = ((i * 7919) % totalRows) + 1;
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(t1Id, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = id }).Succeeded);
                    Assert.True(frame.Assign(t1V, new NativeVariant { Vt = (ushort)VarType.R8, Double = id * 0.5 }).Succeeded);
                    UpdateOutcome u = frame.Update();
                    Assert.True(u.Succeeded, $"T1 row {i} (id={id}) Update failed: {u}");
                }
                ResolutionOutcome done = stmt.Complete();
                Assert.True(done.Succeeded, $"T1 Complete failed: {done}");
            }

            TableDefinition obs = buildDb.Table("Observations")!;
            TableEditContext obsCtx = buildDb.EditContext("Observations", out string? obsErr)!;
            Assert.Null(obsErr);
            ColumnDescriptor obsSeries = obs.Columns.Single(c => c.Name == "SeriesId");
            ColumnDescriptor obsDay = obs.Columns.Single(c => c.Name == "ObsDay");
            ColumnDescriptor obsAmt = obs.Columns.Single(c => c.Name == "Amount");

            using (TableCursor obsCur = buildDb.OpenCursor(obs, out string? obsCurErr)!)
            {
                Assert.Null(obsCurErr);
                using var frame = new EditFrame(obsCtx, obsCur, buildDb.Workspace);
                using StatementScope stmt = buildDb.Workspace.BeginStatement();
                for (int i = 0; i < totalRows; i++)
                {
                    int perm = (i * 7919) % totalRows;
                    int s = (perm / daysPerSeries) + 1;
                    int d = perm % daysPerSeries;
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(obsSeries, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = s }).Succeeded);
                    Assert.True(frame.Assign(obsDay, new NativeVariant { Vt = (ushort)VarType.Date, Double = baseDay + d }).Succeeded);
                    Assert.True(frame.Assign(obsAmt, new NativeVariant { Vt = (ushort)VarType.R8, Double = (s * 1000.0) + d }).Succeeded);
                    UpdateOutcome u = frame.Update();
                    Assert.True(u.Succeeded, $"Observations row {i} (s={s}, d={d}) Update failed: {u}");
                }
                ResolutionOutcome done = stmt.Complete();
                Assert.True(done.Succeeded, $"Observations Complete failed: {done}");
            }
            FlushClose(buildDb);
            populatedImage = buildDb.Image.Snapshot();
        }

        int targetId = (totalRows / 2) + 7;
        int targetSeries = Math.Max(1, seriesCount / 2);

        // Cold-cache measurement for T1 single-col PK point lookup (WHERE ID = targetId)
        using (var coldDb = new WritableSqlFixture((byte[])populatedImage.Clone()))
        {
            _ = coldDb.Table("T1"); // load TDEF before measuring query page loads
            long loadsBefore = coldDb.Cache.Counters.Loads;
            foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
            {
                List<object?[]> rows = ReadRows(coldDb, $"SELECT ID, V FROM T1 WHERE ID = {targetId}", k);
                Assert.Single(rows);
                Assert.Equal(targetId, rows[0][0]);
                Assert.Equal(targetId * 0.5, rows[0][1]);
            }
            long loadsDelta = coldDb.Cache.Counters.Loads - loadsBefore;
            Assert.True(loadsDelta <= 20, $"Expected O(log N) <= 20 page loads for T1 point lookup on {totalRows} rows, got {loadsDelta}.");
        }

        // Cold-cache measurement for Observations composite PK point lookup & prefix+range
        using (var coldDb = new WritableSqlFixture((byte[])populatedImage.Clone()))
        {
            _ = coldDb.Table("Observations");
            long loadsBefore = coldDb.Cache.Counters.Loads;

            foreach (ResultKind k in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
            {
                List<object?[]> pt = ReadRows(
                    coldDb,
                    $"SELECT SeriesId, ObsDay, Amount FROM Observations WHERE SeriesId = {targetSeries} AND ObsDay = #2025-02-10#",
                    k);
                Assert.Single(pt);
                Assert.Equal(targetSeries, pt[0][0]);
                Assert.Equal(45658.0 + 40, pt[0][1]);
                Assert.Equal((targetSeries * 1000.0) + 40, pt[0][2]);
            }
            long pointLoads = coldDb.Cache.Counters.Loads - loadsBefore;
            Assert.True(pointLoads <= 20, $"Expected O(log N) <= 20 page loads for Observations composite point lookup on {totalRows} rows, got {pointLoads}.");

            long rangeLoadsBefore = coldDb.Cache.Counters.Loads;
            List<object?[]> dynRange = ReadRows(
                coldDb,
                $"SELECT SeriesId, ObsDay, Amount FROM Observations WHERE SeriesId = {targetSeries} AND ObsDay >= #2025-01-11# AND ObsDay <= #2025-01-15#",
                ResultKind.Dynaset);
            long rangeLoads = coldDb.Cache.Counters.Loads - rangeLoadsBefore;
            Assert.Equal(5, dynRange.Count);
            // Dynaset on pure PK prefix+range yields exact PK order (days 10..14)
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(45658.0 + 10 + i, dynRange[i][1]);
            }
            Assert.True(rangeLoads <= 20, $"Expected O(log N + K) <= 20 page loads for 5-row composite range on {totalRows} rows, got {rangeLoads}.");

            // Sanity contrast on large table: a full unindexed scan loads > 100 pages while index seek loads <= 20!
            if (totalRows >= 20_000)
            {
                long scanBefore = coldDb.Cache.Counters.Loads;
                List<object?[]> cnt = ReadRows(coldDb, "SELECT COUNT(*) FROM Observations WHERE Amount >= 0", ResultKind.Snapshot);
                long scanLoads = coldDb.Cache.Counters.Loads - scanBefore;
                Assert.Equal(totalRows, Convert.ToInt32(cnt[0][0]));
                Assert.True(scanLoads > 100, $"Expected full scan on {totalRows} rows to load > 100 pages, got {scanLoads}.");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 4. Parameters, All Indexed Types, Edge Guards, & BeginTrans Visibility
    // -------------------------------------------------------------------------

    [Fact]
    public void Composite_index_seek_handles_parameters_types_edges_and_begintrans_visibility()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q105-ready-gate",
            "ddl-datetime-and-composite-pk-index-accdb-mdb");
        using var db = new WritableSqlFixture((byte[])snaps["accdb-empty"].Clone());

        ExecDdl(db, "CREATE TABLE Obs (SeriesId LONG, ObsDay DATETIME, Tag TEXT(20), Amt DOUBLE, CONSTRAINT PK_Obs PRIMARY KEY (SeriesId, ObsDay))");
        ExecDdl(db, "CREATE INDEX IX_Tag_Day ON Obs (Tag ASC, ObsDay DESC)");
        // Insert out of PK order so storage order != PK order.
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-04#, 'alpha', 20.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-02#, 'Alpha', 10.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-06#, 'Beta', 30.0)");
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-03#, 'ALPHA', 40.0)");

        // Bound parameters on composite PK prefix + trailing range: Snapshot/ForwardOnly return storage order,
        // ORDER BY Dynaset returns ordered rows, unordered Dynaset with >= 2 rows guards NotModelled.DynasetOrder.ParameterRange
        // (and <= 1 qualifying row succeeds).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "PARAMETERS pSer Long, pFrom DateTime, pTo DateTime; SELECT SeriesId, ObsDay, Amt FROM Obs WHERE SeriesId = pSer AND ObsDay >= pFrom AND ObsDay <= pTo",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            NativeVariant pSer = new() { Vt = (ushort)VarType.I4, Int64 = 1 };
            NativeVariant pFrom = new() { Vt = (ushort)VarType.Date, Double = 45659.0 };
            NativeVariant pTo = new() { Vt = (ushort)VarType.Date, Double = 45661.0 };

            foreach (ResultKind k in new[] { ResultKind.Snapshot, ResultKind.ForwardOnly })
            {
                using SelectCursor? cur = SelectCursor.Open(plan!, db, k, [pSer, pFrom, pTo], out SqlFailure? openFail);
                Assert.Null(openFail);
                List<object?[]> rows = DrainCursor(cur!);
                Assert.Equal(2, rows.Count);
                // Storage order: #2025-01-04# was inserted before #2025-01-02#.
                Assert.Equal(45661.0, rows[0][1]);
                Assert.Equal(45659.0, rows[1][1]);
            }

            // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
            // calls 266..267 ACCDB, 684..685 MDB): parameterized composite PK WHERE on unordered Dynaset yields PK order.
            using (SelectCursor? dynOrd = SelectCursor.Open(plan!, db, ResultKind.Dynaset, [pSer, pFrom, pTo], out SqlFailure? dynOrdFail))
            {
                Assert.Null(dynOrdFail);
                List<object?[]> dynRows = DrainCursor(dynOrd!);
                Assert.Equal(2, dynRows.Count);
                Assert.Equal(45659.0, dynRows[0][1]);
                Assert.Equal(45661.0, dynRows[1][1]);
            }

            // Unordered Dynaset with <= 1 qualifying row succeeds
            NativeVariant pOnlyOne = new() { Vt = (ushort)VarType.Date, Double = 45661.0 };
            using (SelectCursor? dynOne = SelectCursor.Open(plan!, db, ResultKind.Dynaset, [pSer, pOnlyOne, pOnlyOne], out SqlFailure? dynOneFail))
            {
                Assert.Null(dynOneFail);
                List<object?[]> oneRows = DrainCursor(dynOne!);
                Assert.Single(oneRows);
                Assert.Equal(45661.0, oneRows[0][1]);
            }
        }

        // Ordered Dynaset with bound parameters on composite PK returns exact ORDER BY order
        using (BoundSelect? ordPlan = BoundSelect.Prepare(
            "PARAMETERS pSer Long, pFrom DateTime, pTo DateTime; SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = pSer AND ObsDay >= pFrom AND ObsDay <= pTo ORDER BY ObsDay ASC",
            db,
            out SqlFailure? ordBindFail))
        {
            Assert.Null(ordBindFail);
            NativeVariant pSer = new() { Vt = (ushort)VarType.I4, Int64 = 1 };
            NativeVariant pFrom = new() { Vt = (ushort)VarType.Date, Double = 45659.0 };
            NativeVariant pTo = new() { Vt = (ushort)VarType.Date, Double = 45661.0 };
            using SelectCursor? cur = SelectCursor.Open(ordPlan!, db, ResultKind.Dynaset, [pSer, pFrom, pTo], out SqlFailure? openFail);
            Assert.Null(openFail);
            List<object?[]> rows = DrainCursor(cur!);
            Assert.Equal(2, rows.Count);
            Assert.Equal(45659.0, rows[0][1]);
            Assert.Equal(45661.0, rows[1][1]);
        }

        // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
        // calls 251..252 ACCDB, 669..670 MDB): reversed BETWEEN on ascending composite PK yields PK order on unordered Dynaset.
        using (BoundSelect? revBetPlan = BoundSelect.Prepare(
            "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId = 1 AND ObsDay BETWEEN #2025-01-04# AND #2025-01-02#",
            db,
            out SqlFailure? revBetBind))
        {
            Assert.Null(revBetBind);
            using SelectCursor? revBetDyn = SelectCursor.Open(revBetPlan!, db, ResultKind.Dynaset, null, out SqlFailure? revBetFail);
            Assert.Null(revBetFail);
            List<object?[]> revRows = DrainCursor(revBetDyn!);
            Assert.Equal(2, revRows.Count);
            Assert.Equal(45659.0, revRows[0][1]);
            Assert.Equal(45661.0, revRows[1][1]);
        }

        // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1
        // calls 255..256 ACCDB, 673..674 MDB): leading-column range on ascending compound PK yields PK order on unordered Dynaset.
        using (BoundSelect? leadRngPlan = BoundSelect.Prepare(
            "SELECT SeriesId, ObsDay FROM Obs WHERE SeriesId >= 1 AND SeriesId >= 1",
            db,
            out SqlFailure? leadRngBind))
        {
            Assert.Null(leadRngBind);
            using SelectCursor? leadRngDyn = SelectCursor.Open(leadRngPlan!, db, ResultKind.Dynaset, null, out SqlFailure? leadRngFail);
            Assert.Null(leadRngFail);
            List<object?[]> leadRows = DrainCursor(leadRngDyn!);
            Assert.Equal(4, leadRows.Count);
            Assert.Equal(45659.0, leadRows[0][1]);
            Assert.Equal(45661.0, leadRows[1][1]);
            Assert.Equal(45663.0, leadRows[2][1]);
            Assert.Equal(45660.0, leadRows[3][1]);
        }

        // Aliased table: qualifier must match ScopeName (`o`), NOT TableName (`Obs`), so `Obs.SeriesId` is a parameter (Gate 4 Finding 4).
        using (BoundSelect? aliasParamPlan = BoundSelect.Prepare(
            "SELECT o.SeriesId, o.ObsDay FROM Obs AS o WHERE Obs.SeriesId = 1",
            db,
            out SqlFailure? aliasBindFail))
        {
            Assert.Null(aliasBindFail);
            Assert.Single(aliasParamPlan!.Parameters);
            NativeVariant p1 = new() { Vt = (ushort)VarType.I4, Int64 = 1 };
            using SelectCursor? cur = SelectCursor.Open(aliasParamPlan, db, ResultKind.Snapshot, [p1], out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(4, DrainCursor(cur!).Count);
        }

        // Gate 4 Finding 1: `BETWEEN Null AND 'bad'` must NOT short-circuit and swallow ACE 3464 TypeMismatch.
        using (BoundSelect? badBetweenPlan = BoundSelect.Prepare("SELECT SeriesId FROM Obs WHERE SeriesId BETWEEN Null AND 'bad'", db, out SqlFailure? badBetBind))
        {
            Assert.Null(badBetBind);
            using SelectCursor? cur = SelectCursor.Open(badBetweenPlan!, db, ResultKind.Snapshot, null, out SqlFailure? badBetOpen);
            if (badBetOpen is not null)
            {
                Assert.Equal(3464, badBetOpen.Number);
            }
            else
            {
                Assert.NotNull(cur);
                cur!.MoveFirst();
                Assert.Equal(3464, cur.FetchFailure?.Number);
            }
        }

        // Gate 4 Finding 2: Unrelated WHERE (not pinning IX_Tag_Day's Tag prefix) must NOT trigger DESC compound tie reversal.
        ExecAction(db, "INSERT INTO Obs VALUES (2, #2025-01-04#, 'Beta', 50.0)");
        AssertQueryPairs(
            db,
            "SELECT SeriesId, ObsDay FROM Obs WHERE Amt > 0 AND ObsDay = #2025-01-04# ORDER BY ObsDay ASC",
            ResultKind.Dynaset,
            [(1, 45661.0), (2, 45661.0)]);
        ExecAction(db, "DELETE FROM Obs WHERE SeriesId = 2 AND ObsDay = #2025-01-04#");

        // Bound Text parameter on secondary index IX_Tag_Day (Tag ASC, ObsDay DESC)
        using (BoundSelect? plan = BoundSelect.Prepare(
            "PARAMETERS pTag Text, pFrom DateTime; SELECT SeriesId, ObsDay FROM Obs WHERE Tag = pTag AND ObsDay >= pFrom",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            nint bstr = Marshal.StringToBSTR("alpha");
            try
            {
                NativeVariant pTag = new() { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                NativeVariant pFrom = new() { Vt = (ushort)VarType.Date, Double = 45660.0 };
                using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [pTag, pFrom], out SqlFailure? openFail);
                Assert.Null(openFail);
                List<object?[]> rows = DrainCursor(cur!);
                Assert.Equal(2, rows.Count);
                Assert.Equal(new object?[] { 1, 45661.0 }, rows[0]);
                Assert.Equal(new object?[] { 2, 45660.0 }, rows[1]);
            }
            finally
            {
                Marshal.FreeBSTR(bstr);
            }
        }

        // Table-qualified & reversed-operand predicates (Snapshot yields storage order: #2025-01-04# before #2025-01-02#)
        AssertQueryPairs(
            db,
            "SELECT o.SeriesId, o.ObsDay FROM Obs AS o WHERE #2025-01-02# <= o.ObsDay AND 1 = o.SeriesId AND #2025-01-04# >= o.ObsDay",
            ResultKind.Snapshot,
            [(1, 45661.0), (1, 45659.0)]);

        // Uncommitted BeginTrans INSERT / UPDATE / DELETE visibility + Rollback
        Assert.Null(db.Workspace.BeginTrans());
        ExecAction(db, "INSERT INTO Obs VALUES (1, #2025-01-03#, 'Alpha', 15.0)");
        ExecAction(db, "UPDATE Obs SET Amt = 99.0 WHERE SeriesId = 1 AND ObsDay = #2025-01-04#");
        ExecAction(db, "DELETE FROM Obs WHERE SeriesId = 1 AND ObsDay = #2025-01-02#");

        List<object?[]> inTxn = ReadRows(
            db,
            "SELECT SeriesId, ObsDay, Amt FROM Obs WHERE SeriesId = 1 AND ObsDay >= #2025-01-01# AND ObsDay <= #2025-01-05#",
            ResultKind.Dynaset);
        Assert.Equal(2, inTxn.Count);
        Assert.Equal(new object?[] { 1, 45660.0, 15.0 }, inTxn[0]);
        Assert.Equal(new object?[] { 1, 45661.0, 99.0 }, inTxn[1]);

        db.Workspace.Rollback();
        List<object?[]> afterRollback = ReadRows(
            db,
            "SELECT SeriesId, ObsDay, Amt FROM Obs WHERE SeriesId = 1 AND ObsDay >= #2025-01-01# AND ObsDay <= #2025-01-05#",
            ResultKind.Dynaset);
        Assert.Equal(2, afterRollback.Count);
        Assert.Equal(new object?[] { 1, 45659.0, 10.0 }, afterRollback[0]);
        Assert.Equal(new object?[] { 1, 45661.0, 20.0 }, afterRollback[1]);

        // Currency DESC, GUID, and bad-type-mismatch 3464 fallback safety
        ExecDdl(db, "CREATE TABLE TExtra (ID LONG CONSTRAINT PK_TExtra PRIMARY KEY, Price CURRENCY, G GUID)");
        ExecDdl(db, "CREATE INDEX IX_Price_Desc ON TExtra (Price DESC)");
        ExecDdl(db, "CREATE INDEX IX_G ON TExtra (G)");
        ExecAction(db, "INSERT INTO TExtra VALUES (1, 10.25, {guid {11111111-1111-1111-1111-111111111111}})");
        ExecAction(db, "INSERT INTO TExtra VALUES (2, 25.50, {guid {22222222-2222-2222-2222-222222222222}})");
        ExecAction(db, "INSERT INTO TExtra VALUES (3, NULL, NULL)");

        AssertQueryIds(db, "SELECT ID FROM TExtra WHERE Price >= 10 AND Price <= 25", ResultKind.Snapshot, [1]);
        AssertQueryIds(db, "SELECT ID FROM TExtra WHERE G = {guid {22222222-2222-2222-2222-222222222222}}", ResultKind.Snapshot, [2]);
        // Text literal against GUID column must NOT match (r-q77)
        AssertQueryIds(db, "SELECT ID FROM TExtra WHERE G = '{22222222-2222-2222-2222-222222222222}'", ResultKind.Snapshot, []);

        // Type mismatch on DateTime column ('bad') must still fail 3464 via fallback, never silently swallow!
        using (BoundSelect? badDatePlan = BoundSelect.Prepare("SELECT SeriesId FROM Obs WHERE ObsDay = 'bad'", db, out SqlFailure? badBind))
        {
            Assert.Null(badBind);
            using SelectCursor? cur = SelectCursor.Open(badDatePlan!, db, ResultKind.Snapshot, null, out SqlFailure? badOpen);
            if (badOpen is not null)
            {
                Assert.Equal(3464, badOpen.Number);
            }
            else
            {
                Assert.NotNull(cur);
                cur!.MoveFirst();
                Assert.Equal(3464, cur.FetchFailure?.Number);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static SeekKey IntKey(long v) => new(new KeyValue(KeyValueKind.Integer, Integer: v));

    private static SeekKey DateKey(double oaDate) => new(new KeyValue(KeyValueKind.FloatBits, Bits: unchecked((ulong)BitConverter.DoubleToInt64Bits(oaDate))));

    private static void ExecDdl(WritableSqlFixture db, string sql, SchemaRoute route = SchemaRoute.Sql)
    {
        ActionErrorSource src = route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database;
        ActionOutcome r = DdlExecutor.Execute(sql, db, options: DbFailOnError, source: src);
        Assert.True(r.Succeeded, $"DDL failed ({sql}): {r.Failure}");
    }

    private static void ExecAction(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(r.Succeeded, $"Action failed ({sql}): {r.Failure}");
    }

    private static void AssertActionAceError(WritableSqlFixture db, string sql, int expectedAce)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.False(r.Succeeded, $"Expected ACE {expectedAce} for ({sql}) but succeeded.");
        Assert.Equal(expectedAce, r.Failure?.Number);
    }

    private static void AssertZeroStructuralFindings(byte[] oracleImage, byte[] candidateImage, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Findings.Count == 0,
            $"{label}: expected 0 NativeImageComparison findings, got {verdict.Findings.Count}:\n"
            + string.Join("\n", verdict.Findings.Take(25)));
    }

    private static void AssertQueryIds(WritableSqlFixture db, string sql, ResultKind kind, int[] expected)
    {
        List<object?[]> rows = ReadRows(db, sql, kind);
        int[] actual = [.. rows.Select(static r => (int)r[0]!)];
        Assert.Equal(expected, actual);
    }

    private static void AssertQueryPairs(WritableSqlFixture db, string sql, ResultKind kind, (int, double)[] expected)
    {
        List<object?[]> rows = ReadRows(db, sql, kind);
        (int, double)[] actual = [.. rows.Select(static r => ((int)r[0]!, (double)r[1]!))];
        Assert.Equal(expected, actual);
    }

    private static List<object?[]> ReadRows(WritableSqlFixture db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        return DrainCursor(cur!);
    }

    private static List<object?[]> DrainCursor(SelectCursor cur)
    {
        var rows = new List<object?[]>();
        for (cur.MoveFirst(); !cur.Eof; cur.MoveNext())
        {
            Assert.Null(cur.FetchFailure);
            object?[] row = new object?[cur.Columns.Count];
            for (int c = 0; c < cur.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"col {c}: {rf}");
                row[c] = v.Vt switch
                {
                    (ushort)VarType.Empty or (ushort)VarType.Null => null,
                    (ushort)VarType.I2 => (short)v.Int64,
                    (ushort)VarType.I4 => (int)v.Int64,
                    (ushort)VarType.I8 => v.Int64,
                    (ushort)VarType.R8 or (ushort)VarType.Date => v.Double,
                    (ushort)VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
        }
        Assert.Null(cur.FetchFailure);
        return rows;
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.PageCount);
        }
    }

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }
}
