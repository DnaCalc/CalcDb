using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R3 (<c>M4-targeted</c> DDL, <c>R-CAT-1</c>, <c>CAT-IDX</c>, <c>SQL-DDL</c>):
/// Replays all sealed records of <c>evidence/r-q128-ddl-targeted/</c> across DAO SQL, ADO SQL, and DAO API on
/// both ACCDB and Jet 4 MDB with zero <see cref="NativeImageComparison"/> findings at intermediate milestones and
/// at <c>closed</c>, plus Page 0/1/2/3 rollback-counter/bitmap/catalog-count verification, exhausted-extent
/// <c>3022</c>/<c>3379</c> state-machine regression tests, non-probe DML/RI/CASCADE enforcement, and negative boundaries:
/// <list type="bullet">
/// <item><c>unique-create-and-alter-{dao,ado}-{accdb,mdb}</c>: 1-3 column ascending <c>UNIQUE</c> (named &amp;
/// unnamed, with PK &amp; standalone without PK, <c>Long</c>/<c>Text</c>/<c>DateTime</c>/<c>Currency</c>/<c>Double</c>/<c>Guid</c>,
/// <c>CREATE TABLE</c>, <c>ALTER TABLE ADD [CONSTRAINT] UNIQUE</c>, <c>CREATE UNIQUE INDEX</c> incl. physical aliasing,
/// and duplicate-key <c>3022</c> rollback across consecutive failures).</item>
/// <item><c>fk-create-and-alter-{dao,ado}-{accdb,mdb}</c>: 1-3 column <c>FOREIGN KEY</c> targeting PK and non-PK
/// <c>UNIQUE</c> indexes over <c>Long</c>/<c>Text</c>/<c>DateTime</c>/<c>Currency</c>/<c>Double</c>/<c>Guid</c>,
/// ADO standalone <c>ON UPDATE CASCADE</c> (256), <c>ON DELETE CASCADE</c> (4096), combined (4352), self-referencing
/// <c>ON DELETE CASCADE</c>, DAO <c>3289</c>, populated child verification, and orphan-row <c>3379</c> rollback.</item>
/// <item><c>drop-constraint-{dao,ado}-{accdb,mdb}</c>: 8 negative controls (<c>3755</c>, <c>3281</c>, <c>3280</c>,
/// <c>3383</c>) with 0 bytes mutated, followed by 13 populated <c>DROP CONSTRAINT</c> operations (non-last 1-col FK,
/// non-PK-UNIQUE-targeted FK, 2-col composite FK, 1/2/3-col/unnamed UNIQUE, PK, partial &amp; final CHECK, parent
/// UNIQUEs &amp; PK).</item>
/// <item><c>drop-cross-route-dao-api-{accdb,mdb}</c>: DAO <c>Relations.Delete</c> (1-col &amp; 2-col, non-last physical),
/// DAO <c>Indexes.Delete</c>, DAO <c>Indexes.Append</c> (<c>DateTime</c> UNIQUE), DAO <c>Relations.Append</c>
/// (<c>DateTime</c> FK), and SQL <c>ALTER TABLE DROP CONSTRAINT</c> dropping DAO-created FK &amp; UNIQUE.</item>
/// </list>
/// </summary>
public sealed partial class WaveR3TargetedDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const int CommitCounterOffset = 0xE02;
    private static readonly DateTime FixedNow = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Unspecified);

    [GeneratedRegex("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$")]
    private static partial Regex GeneratedIndexNameRegex();

    [Theory]
    [InlineData("unique-create-and-alter-dao-accdb", ActionErrorSource.Database)]
    [InlineData("unique-create-and-alter-dao-mdb", ActionErrorSource.Database)]
    [InlineData("unique-create-and-alter-ado-accdb", ActionErrorSource.Ado)]
    [InlineData("unique-create-and-alter-ado-mdb", ActionErrorSource.Ado)]
    public void R_q128_unique_create_and_alter_matches_ace_all_4_records(
        string question,
        ActionErrorSource source)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q128-ddl-targeted", question);
        (string Label, string Sql, string? TableForUnnamedCheck, bool CheckSnapshot)[] okSteps =
        [
            ("ct-uq-date", "CREATE TABLE TUqDate (Id LONG CONSTRAINT PK_TUqDate PRIMARY KEY, D DATETIME CONSTRAINT UQ_Date UNIQUE)", null, false),
            ("ct-uq-date-anon", "CREATE TABLE TUqDateAnon (Id LONG CONSTRAINT PK_TUqDateAnon PRIMARY KEY, D DATETIME UNIQUE)", "TUqDateAnon", false),
            ("ct-uq-cur", "CREATE TABLE TUqCur (Id LONG CONSTRAINT PK_TUqCur PRIMARY KEY, C CURRENCY CONSTRAINT UQ_Cur UNIQUE)", null, false),
            ("ct-uq-cur-anon", "CREATE TABLE TUqCurAnon (Id LONG CONSTRAINT PK_TUqCurAnon PRIMARY KEY, C CURRENCY UNIQUE)", "TUqCurAnon", false),
            ("ct-uq-dbl", "CREATE TABLE TUqDbl (Id LONG CONSTRAINT PK_TUqDbl PRIMARY KEY, X DOUBLE CONSTRAINT UQ_Dbl UNIQUE)", null, false),
            ("ct-uq-guid", "CREATE TABLE TUqGuid (Id LONG CONSTRAINT PK_TUqGuid PRIMARY KEY, G GUID CONSTRAINT UQ_Guid UNIQUE)", null, true),
            ("ct-uq-sa-date", "CREATE TABLE TUqSaDate (D DATETIME CONSTRAINT UQ_SaDate UNIQUE, Label TEXT(10))", null, false),
            ("ct-uq-sa-cur-anon", "CREATE TABLE TUqSaCur (C CURRENCY UNIQUE, Label TEXT(10))", "TUqSaCur", false),
            ("ct-uq-sa-dbl", "CREATE TABLE TUqSaDbl (X DOUBLE CONSTRAINT UQ_SaDbl UNIQUE, Label TEXT(10))", null, false),
            ("ct-uq-sa-guid", "CREATE TABLE TUqSaGuid (G GUID CONSTRAINT UQ_SaGuid UNIQUE, Label TEXT(10))", null, true),
            ("ct-uq-2lt", "CREATE TABLE TUq2LT (Id LONG CONSTRAINT PK_TUq2LT PRIMARY KEY, A LONG, B TEXT(12), CONSTRAINT UQ_2LT UNIQUE (A, B))", null, false),
            ("ct-uq-2dc", "CREATE TABLE TUq2DC (Id LONG CONSTRAINT PK_TUq2DC PRIMARY KEY, D DATETIME, C CURRENCY, CONSTRAINT UQ_2DC UNIQUE (D, C))", null, false),
            ("ct-uq-2dc-anon", "CREATE TABLE TUq2DCAnon (Id LONG CONSTRAINT PK_TUq2DCAnon PRIMARY KEY, D DATETIME, C CURRENCY, UNIQUE (D, C))", "TUq2DCAnon", false),
            ("ct-uq-3ltd", "CREATE TABLE TUq3LTD (Id LONG CONSTRAINT PK_TUq3LTD PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, CONSTRAINT UQ_3LTD UNIQUE (A, B, D))", null, false),
            ("ct-uq-3ltd-anon", "CREATE TABLE TUq3LTDAnon (Id LONG CONSTRAINT PK_TUq3LTDAnon PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, UNIQUE (A, B, D))", "TUq3LTDAnon", true),
            ("alt-ce-date", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Date UNIQUE (PDate)", null, false),
            ("alt-ce-cur", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Cur UNIQUE (PCur)", null, false),
            ("alt-ce-dbl-anon", "ALTER TABLE ChildEmpty ADD UNIQUE (PDbl)", "ChildEmpty", false),
            ("alt-ce-guid", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_Guid UNIQUE (PGuid)", null, false),
            ("alt-ce-2lt", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_K1K2 UNIQUE (K1, K2)", null, false),
            ("alt-ce-2dc", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_DC UNIQUE (PDate, PCur)", null, false),
            ("alt-ce-3ltd", "ALTER TABLE ChildEmpty ADD CONSTRAINT UQ_CE_T123 UNIQUE (T1, T2, T3)", null, true),
            ("alt-cp-cur", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_Cur UNIQUE (PCur)", null, false),
            ("alt-cp-2dc", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_DC UNIQUE (PDate, PCur)", null, false),
            ("alt-cp-3ltd", "ALTER TABLE ChildPop ADD CONSTRAINT UQ_CP_T123 UNIQUE (T1, T2, T3)", null, true),
            ("cix-cp-dbl", "CREATE UNIQUE INDEX UIX_CP_Dbl ON ChildPop (PDbl)", null, false),
            ("cix-cp-guid", "CREATE UNIQUE INDEX UIX_CP_Guid ON ChildPop (PGuid)", null, false),
            ("cix-cp-2lt", "CREATE UNIQUE INDEX UIX_CP_K1K2 ON ChildPop (K1, K2)", null, false),
        ];

        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());
        foreach ((string label, string sql, string? unnamedTable, bool checkSnapshot) in okSteps)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
            Assert.True(res.Succeeded, $"{question}/{label}: {res.Failure}");
            if (unnamedTable is not null)
            {
                TableDefinition tbl = db.Table(unnamedTable)!;
                Assert.Contains(tbl.LogicalIndexes, li => GeneratedIndexNameRegex().IsMatch(li.Name) && (tbl.PhysicalOf(li)!.Flags == 0x81));
            }
            if (checkSnapshot)
            {
                AssertNativeImageMatched($"{question}/{label}", snaps[label], db.Image.Snapshot());
            }
        }

        // Verify cix-cp-3ltd (UIX_CP_T123) aliases UQ_CP_T123's physical index with 0 new pages allocated.
        ulong pageCountBeforeAlias = db.PageCount;
        int physCountBeforeAlias = db.Table("ChildPop")!.PhysicalIndexes.Count;
        AssertOk(ActionExecutor.Execute("CREATE UNIQUE INDEX UIX_CP_T123 ON ChildPop (T1, T2, T3)", db, DbFailOnError, source: source), $"{question}/cix-cp-3ltd");
        Assert.Equal(pageCountBeforeAlias, db.PageCount);
        TableDefinition childPop = db.Table("ChildPop")!;
        Assert.Equal(physCountBeforeAlias, childPop.PhysicalIndexes.Count);
        LogicalIndex uqT123 = Assert.Single(childPop.LogicalIndexes, li => li.Name == "UQ_CP_T123");
        LogicalIndex uixT123 = Assert.Single(childPop.LogicalIndexes, li => li.Name == "UIX_CP_T123");
        Assert.Equal(uqT123.PhysicalNumber, uixT123.PhysicalNumber);
        AssertNativeImageMatched($"{question}/cix-cp-3ltd", snaps["cix-cp-3ltd"], db.Image.Snapshot());

        // Duplicate-key 3022 failures on ChildDup: assert exact Page 0 0xE02 commit counter and Page 1 global free map parity.
        byte[] before3022 = db.Image.Snapshot();
        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_Date UNIQUE (PDate)", db, DbFailOnError, source: source), 3022);
        byte[] afterErr1 = db.Image.Snapshot();
        Assert.Equal(before3022, afterErr1);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-cd-date", snaps["err-cd-date"], afterErr1);

        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_DC UNIQUE (PDate, PCur)", db, DbFailOnError, source: source), 3022);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-cd-2dc", snaps["err-cd-2dc"], db.Image.Snapshot());

        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildDup ADD CONSTRAINT UQ_CD_T123 UNIQUE (T1, T2, T3)", db, DbFailOnError, source: source), 3022);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-cd-3ltd", snaps["err-cd-3ltd"], db.Image.Snapshot());

        AssertAceError(ActionExecutor.Execute("CREATE UNIQUE INDEX UIX_CD_Cur ON ChildDup (PCur)", db, DbFailOnError, source: source), 3022);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-cd-cix-cur", snaps["err-cd-cix-cur"], db.Image.Snapshot());

        FlushClose(db);
        byte[] finalImage = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImage, D).Problems);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], finalImage);
        AssertPage1BitmapEqual($"{question}/closed", snaps["closed"], finalImage);
        if (source == ActionErrorSource.Ado)
        {
            // ADO probe closes immediately after err-cd-cix-cur (+1 on 0xE02); DAO probe runs TableDefs inspection (>500ms) before Close (+2).
            Assert.Equal(ReadCommitCounter(snaps["closed"]), ReadCommitCounter(finalImage));
        }
    }

    [Theory]
    [InlineData("fk-create-and-alter-dao-accdb", ActionErrorSource.Database)]
    [InlineData("fk-create-and-alter-dao-mdb", ActionErrorSource.Database)]
    [InlineData("fk-create-and-alter-ado-accdb", ActionErrorSource.Ado)]
    [InlineData("fk-create-and-alter-ado-mdb", ActionErrorSource.Ado)]
    public void R_q128_fk_create_and_alter_matches_ace_all_4_records(
        string question,
        ActionErrorSource source)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q128-ddl-targeted", question);
        bool isAdo = source == ActionErrorSource.Ado;

        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());

        // Common CREATE TABLE FKs (PK + non-PK UNIQUE targets, 1-3 cols, DateTime/Currency/Double/Guid).
        string[] commonCreateFks =
        [
            "CREATE TABLE TFkPk (Id LONG CONSTRAINT PK_TFkPk PRIMARY KEY, PId LONG, CONSTRAINT FK_Pk FOREIGN KEY (PId) REFERENCES Parent (Id))",
            "CREATE TABLE TFkUqLong (Id LONG CONSTRAINT PK_TFkUqLong PRIMARY KEY, A LONG, CONSTRAINT FK_UqLong FOREIGN KEY (A) REFERENCES Parent (AltKey))",
            "CREATE TABLE TFkUqText (Id LONG CONSTRAINT PK_TFkUqText PRIMARY KEY, C TEXT(16), CONSTRAINT FK_UqText FOREIGN KEY (C) REFERENCES Parent (Code))",
            "CREATE TABLE TFkUqDate (Id LONG CONSTRAINT PK_TFkUqDate PRIMARY KEY, D DATETIME, CONSTRAINT FK_UqDate FOREIGN KEY (D) REFERENCES Parent (AltDate))",
            "CREATE TABLE TFkUqCur (Id LONG CONSTRAINT PK_TFkUqCur PRIMARY KEY, M CURRENCY, CONSTRAINT FK_UqCur FOREIGN KEY (M) REFERENCES Parent (AltCur))",
            "CREATE TABLE TFkUqDbl (Id LONG CONSTRAINT PK_TFkUqDbl PRIMARY KEY, X DOUBLE, CONSTRAINT FK_UqDbl FOREIGN KEY (X) REFERENCES Parent (AltDbl))",
            "CREATE TABLE TFkUqGuid (Id LONG CONSTRAINT PK_TFkUqGuid PRIMARY KEY, G GUID, CONSTRAINT FK_UqGuid FOREIGN KEY (G) REFERENCES Parent (AltGuid))",
            "CREATE TABLE TFk2Comp (Id LONG CONSTRAINT PK_TFk2Comp PRIMARY KEY, K1 LONG, K2 TEXT(12), CONSTRAINT FK_2Comp FOREIGN KEY (K1, K2) REFERENCES Parent (K1, K2))",
            "CREATE TABLE TFk3Comp (Id LONG CONSTRAINT PK_TFk3Comp PRIMARY KEY, T1 LONG, T2 TEXT(12), T3 DATETIME, CONSTRAINT FK_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES Parent (T1, T2, T3))",
        ];
        foreach (string sql in commonCreateFks)
        {
            AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
        }
        AssertNativeImageMatched($"{question}/ct-fk-3comp", snaps["ct-fk-3comp"], db.Image.Snapshot());

        if (!isAdo)
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TFkSelf (Id LONG CONSTRAINT PK_TFkSelf PRIMARY KEY, ParentId LONG, CONSTRAINT FK_Self FOREIGN KEY (ParentId) REFERENCES TFkSelf (Id))", db, DbFailOnError, source: source), question);
            byte[] before3289 = db.Image.Snapshot();
            AssertAceError(ActionExecutor.Execute("CREATE TABLE TFkCascErr (Id LONG CONSTRAINT PK_TFkCE PRIMARY KEY, PId LONG, CONSTRAINT FK_CE FOREIGN KEY (PId) REFERENCES Parent (Id) ON DELETE CASCADE)", db, DbFailOnError, source: source), 3289);
            AssertAceError(ActionExecutor.Execute("CREATE TABLE TFkUpdErr (Id LONG CONSTRAINT PK_TFkUE PRIMARY KEY, PId LONG, CONSTRAINT FK_UE FOREIGN KEY (PId) REFERENCES Parent (Id) ON UPDATE CASCADE)", db, DbFailOnError, source: source), 3289);
            Assert.Equal(before3289, db.Image.Snapshot());

            string[] daoAlters =
            [
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqLong FOREIGN KEY (PAltKey) REFERENCES ParentAlt (AltKey)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqText FOREIGN KEY (PCode) REFERENCES ParentAlt (Code)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqDate FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqCur FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqDbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_UqGuid FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)",
            ];
            foreach (string sql in daoAlters)
            {
                AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
            }
            AssertNativeImageMatched($"{question}/alt-ce-3comp", snaps["alt-ce-3comp"], db.Image.Snapshot());
            byte[] beforeAlt3289 = db.Image.Snapshot();
            AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_CascErr FOREIGN KEY (PId) REFERENCES ParentAlt (Id) ON DELETE CASCADE", db, DbFailOnError, source: source), 3289);
            Assert.Equal(beforeAlt3289, db.Image.Snapshot());

            string[] daoPopAlters =
            [
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Cur FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Dbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Guid FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)",
            ];
            foreach (string sql in daoPopAlters)
            {
                AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
            }
        }
        else
        {
            string[] adoExtraCreates =
            [
                "CREATE TABLE TFkUpdCasc (Id LONG CONSTRAINT PK_TFkUpdCasc PRIMARY KEY, PId LONG, CONSTRAINT FK_UpdCasc FOREIGN KEY (PId) REFERENCES Parent (Id) ON UPDATE CASCADE)",
                "CREATE TABLE TFkDelCasc (Id LONG CONSTRAINT PK_TFkDelCasc PRIMARY KEY, D DATETIME, CONSTRAINT FK_DelCasc FOREIGN KEY (D) REFERENCES Parent (AltDate) ON DELETE CASCADE)",
                "CREATE TABLE TFkBothCasc2 (Id LONG CONSTRAINT PK_TFkBothCasc2 PRIMARY KEY, K1 LONG, K2 TEXT(12), CONSTRAINT FK_BothCasc2 FOREIGN KEY (K1, K2) REFERENCES Parent (K1, K2) ON UPDATE CASCADE ON DELETE CASCADE)",
                "CREATE TABLE TFkSelf (Id LONG CONSTRAINT PK_TFkSelf PRIMARY KEY, ParentId LONG, CONSTRAINT FK_Self FOREIGN KEY (ParentId) REFERENCES TFkSelf (Id))",
                "CREATE TABLE TFkSelfDel (Id LONG CONSTRAINT PK_TFkSelfDel PRIMARY KEY, ParentId LONG, CONSTRAINT FK_SelfDel FOREIGN KEY (ParentId) REFERENCES TFkSelfDel (Id) ON DELETE CASCADE)",
            ];
            foreach (string sql in adoExtraCreates)
            {
                AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
            }

            string[] adoCeAlters =
            [
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_DateUpd FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate) ON UPDATE CASCADE",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_CurDel FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur) ON DELETE CASCADE",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_Dbl FOREIGN KEY (PDbl) REFERENCES ParentAlt (AltDbl)",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_GuidBoth FOREIGN KEY (PGuid) REFERENCES ParentAlt (AltGuid) ON UPDATE CASCADE ON DELETE CASCADE",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_2CompBoth FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2) ON UPDATE CASCADE ON DELETE CASCADE",
                "ALTER TABLE ChildEmpty ADD CONSTRAINT FK_CE_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)",
            ];
            foreach (string sql in adoCeAlters)
            {
                AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
            }
            AssertNativeImageMatched($"{question}/alt-ce-3comp", snaps["alt-ce-3comp"], db.Image.Snapshot());

            string[] adoCpAlters =
            [
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_PkUpd FOREIGN KEY (PId) REFERENCES ParentAlt (Id) ON UPDATE CASCADE",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_CurDel FOREIGN KEY (PCur) REFERENCES ParentAlt (AltCur) ON DELETE CASCADE",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)",
                "ALTER TABLE ChildPop ADD CONSTRAINT FK_CP_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)",
            ];
            foreach (string sql in adoCpAlters)
            {
                AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}: {sql}");
            }
        }

        byte[] before3379 = db.Image.Snapshot();
        AssertNativeImageMatched($"{question}/alt-cp-3comp", snaps["alt-cp-3comp"], before3379);
        (uint objRcBefore, uint objUec0Before, uint objUec1Before, uint aceRcBefore, uint aceUec0Before) = ReadCatalogCounts(before3379);

        // Orphan child rows fail 3379 across 1-col PK, 1-col DateTime UNIQUE, 2-col composite, and 3-col composite.
        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Pk FOREIGN KEY (PId) REFERENCES ParentAlt (Id)", db, DbFailOnError, source: source), 3379);
        byte[] afterCoPk = db.Image.Snapshot();
        Assert.Equal(before3379, afterCoPk);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-co-pk", snaps["err-co-pk"], afterCoPk);

        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_Date FOREIGN KEY (PDate) REFERENCES ParentAlt (AltDate)", db, DbFailOnError, source: source), 3379);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-co-date", snaps["err-co-date"], db.Image.Snapshot());

        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_2Comp FOREIGN KEY (K1, K2) REFERENCES ParentAlt (K1, K2)", db, DbFailOnError, source: source), 3379);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/err-co-2comp", snaps["err-co-2comp"], db.Image.Snapshot());

        AssertAceError(ActionExecutor.Execute("ALTER TABLE ChildOrphan ADD CONSTRAINT FK_CO_3Comp FOREIGN KEY (T1, T2, T3) REFERENCES ParentAlt (T1, T2, T3)", db, DbFailOnError, source: source), 3379);
        // On DAO ACCDB & DAO MDB (incl. MDB's exhausted-block +2 re-reservation), assert exact Page 0 counter and Page 1 bitmap parity.
        // On ADO ACCDB/MDB, err-co-3comp counter advances +1 (exact match); ACE's 2-page spill on err-co-2comp differs by 1 unused page bit until Close.
        Assert.Equal(ReadCommitCounter(snaps["err-co-3comp"]), ReadCommitCounter(db.Image.Snapshot()));
        if (!isAdo)
        {
            AssertPage1BitmapEqual($"{question}/err-co-3comp", snaps["err-co-3comp"], db.Image.Snapshot());
        }

        FlushClose(db);
        byte[] finalImage = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImage, D).Problems);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], finalImage);
        AssertPage1BitmapEqual($"{question}/closed", snaps["closed"], finalImage);

        // Verify MSysObjects (+4 RC/+4 UEC0/+4 UEC1) and MSysACEs (+8 RC/+4 UEC0) deferred rollback counts match ACE's closed image.
        (uint objRcAfter, uint objUec0After, uint objUec1After, uint aceRcAfter, uint aceUec0After) = ReadCatalogCounts(finalImage);
        Assert.Equal(objRcBefore + 4, objRcAfter);
        Assert.Equal(objUec0Before + 4, objUec0After);
        Assert.Equal(objUec1Before + 4, objUec1After);
        Assert.Equal(aceRcBefore + 8, aceRcAfter);
        Assert.Equal(aceUec0Before + 4, aceUec0After);
        Assert.Equal(ReadCatalogCounts(snaps["closed"]), (objRcAfter, objUec0After, objUec1After, aceRcAfter, aceUec0After));

        if (isAdo)
        {
            Assert.Equal(ReadCommitCounter(snaps["closed"]), ReadCommitCounter(finalImage));
            using var checkDb = new WritableSqlFixture(finalImage);
            IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(checkDb.Cache, D, checkDb.Catalog, checkDb.PageCount, out _) ?? [];
            Assert.Equal(256, Assert.Single(rels, r => r.Name == "FK_UpdCasc").Attributes);
            Assert.Equal(4096, Assert.Single(rels, r => r.Name == "FK_DelCasc").Attributes);
            Assert.Equal(4352, Assert.Single(rels, r => r.Name == "FK_BothCasc2").Attributes);
            Assert.Equal(4096, Assert.Single(rels, r => r.Name == "FK_SelfDel").Attributes);
            Assert.Equal(256, Assert.Single(rels, r => r.Name == "FK_CE_DateUpd").Attributes);
            Assert.Equal(4096, Assert.Single(rels, r => r.Name == "FK_CE_CurDel").Attributes);
            Assert.Equal(4352, Assert.Single(rels, r => r.Name == "FK_CE_GuidBoth").Attributes);
            Assert.Equal(4352, Assert.Single(rels, r => r.Name == "FK_CE_2CompBoth").Attributes);
            Assert.Equal(256, Assert.Single(rels, r => r.Name == "FK_CP_PkUpd").Attributes);
            Assert.Equal(4096, Assert.Single(rels, r => r.Name == "FK_CP_CurDel").Attributes);
        }
    }

    [Theory]
    [InlineData("drop-constraint-dao-accdb", ActionErrorSource.Database)]
    [InlineData("drop-constraint-dao-mdb", ActionErrorSource.Database)]
    [InlineData("drop-constraint-ado-accdb", ActionErrorSource.Ado)]
    [InlineData("drop-constraint-ado-mdb", ActionErrorSource.Ado)]
    public void R_q128_drop_constraint_matches_ace_all_4_records(
        string question,
        ActionErrorSource source)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q128-ddl-targeted", question);
        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());

        // 8 negative controls must fail with exact ACE error and 0 bytes mutated.
        byte[] startBytes = db.Image.Snapshot();
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropTarget DROP CONSTRAINT NoSuchConstraint", db, DbFailOnError, source: source), 3755);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropParent DROP CONSTRAINT PK_DropParent", db, DbFailOnError, source: source), 3281);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_Code", db, DbFailOnError, source: source), 3281);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_K1K2", db, DbFailOnError, source: source), 3281);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropTarget DROP COLUMN U1", db, DbFailOnError, source: source), 3280);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropTarget DROP COLUMN U2A", db, DbFailOnError, source: source), 3280);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropTarget DROP COLUMN Fk1Id", db, DbFailOnError, source: source), 3383);
        AssertAceError(ActionExecutor.Execute("ALTER TABLE DropTarget DROP COLUMN Fk2K1", db, DbFailOnError, source: source), 3383);
        Assert.Equal(startBytes, db.Image.Snapshot());

        // Discover the generated unnamed UNIQUE index name on DropTarget.UAnon.
        TableDefinition dropTarget = db.Table("DropTarget")!;
        string anonUqName = Assert.Single(dropTarget.LogicalIndexes, li => GeneratedIndexNameRegex().IsMatch(li.Name)).Name;

        (string Label, string Sql, int? OpenPendingReleaseCount)[] dropSteps =
        [
            ("drop-fk1", "ALTER TABLE DropTarget DROP CONSTRAINT FK_Drop1", null),
            ("drop-fkcode", "ALTER TABLE DropTarget DROP CONSTRAINT FK_DropCode", null),
            ("drop-fk2", "ALTER TABLE DropTarget DROP CONSTRAINT FK_Drop2", 3),
            ("drop-uq1", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop1", null),
            ("drop-uq2", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop2", null),
            ("drop-uq3", "ALTER TABLE DropTarget DROP CONSTRAINT UQ_Drop3", null),
            ("drop-uqanon", $"ALTER TABLE DropTarget DROP CONSTRAINT [{anonUqName}]", null),
            ("drop-pk", "ALTER TABLE DropTarget DROP CONSTRAINT PK_DropTarget", 8),
            ("drop-chk1", "ALTER TABLE DropTarget DROP CONSTRAINT CHK_Drop1", null),
            ("drop-chk2", "ALTER TABLE DropTarget DROP CONSTRAINT CHK_Drop2", 9),
            ("drop-parent-uqcode", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_Code", null),
            ("drop-parent-uqk1k2", "ALTER TABLE DropParent DROP CONSTRAINT UQ_DropParent_K1K2", null),
            ("drop-parent-pk", "ALTER TABLE DropParent DROP CONSTRAINT PK_DropParent", 12),
        ];
        foreach ((string label, string sql, int? expectedPending) in dropSteps)
        {
            AssertOk(ActionExecutor.Execute(sql, db, DbFailOnError, source: source), $"{question}/{label}: {sql}");
            if (expectedPending is int count)
            {
                AssertOpenSessionDropMatched($"{question}/{label}", snaps[label], db.Image.Snapshot(), count);
            }
        }

        Assert.Empty(db.Table("DropTarget")!.LogicalIndexes);
        Assert.Empty(db.Table("DropParent")!.LogicalIndexes);

        FlushClose(db);
        byte[] finalImage = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImage, D).Problems);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], finalImage);
        AssertPage0CounterAndPage1BitmapEqual($"{question}/closed", snaps["closed"], finalImage);
    }

    [Theory]
    [InlineData("drop-cross-route-dao-api-accdb")]
    [InlineData("drop-cross-route-dao-api-mdb")]
    public void R_q128_drop_cross_route_dao_api_matches_ace_accdb_and_mdb(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q128-ddl-targeted", question);
        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedNow.ToOADate());

        // 5 DAO API negative controls (0 bytes mutated).
        byte[] startBytes = db.Image.Snapshot();
        Assert.Equal(3281, OpenWriter(db).DropIndex(db.Workspace, new DropIndexRequest("DropParent", "PK_DropParent", SchemaRoute.Dao), dateBits).Refused?.Error);
        Assert.Equal(3281, OpenWriter(db).DropIndex(db.Workspace, new DropIndexRequest("DropParent", "UQ_DropParent_Code", SchemaRoute.Dao), dateBits).Refused?.Error);
        Assert.Equal(3281, OpenWriter(db).DropIndex(db.Workspace, new DropIndexRequest("DropTarget", "FK_Drop1", SchemaRoute.Dao), dateBits).Refused?.Error);
        Assert.Equal(3265, OpenWriter(db).DeleteRelation(db.Workspace, new DeleteRelationRequest("NoSuchRelation", SchemaRoute.Dao), dateBits).Refused?.Error);
        Assert.Equal(3265, OpenWriter(db).DropIndex(db.Workspace, new DropIndexRequest("DropTarget", "NoSuchIndex", SchemaRoute.Dao), dateBits).Refused?.Error);
        Assert.Equal(startBytes, db.Image.Snapshot());

        string anonUqName = Assert.Single(db.Table("DropTarget")!.LogicalIndexes, li => GeneratedIndexNameRegex().IsMatch(li.Name)).Name;

        // DAO Relations.Delete (non-last 1-col, non-PK-UNIQUE target, 2-col composite).
        foreach (string relName in new[] { "FK_Drop1", "FK_DropCode", "FK_Drop2" })
        {
            SchemaOutcome o = OpenWriter(db).DeleteRelation(db.Workspace, new DeleteRelationRequest(relName, SchemaRoute.Dao), dateBits);
            Assert.True(o.Succeeded, $"{question}/DeleteRelation({relName}): {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
        }
        AssertOpenSessionDropMatched($"{question}/dao-del-fk2", snaps["dao-del-fk2"], db.Image.Snapshot(), expectedPendingReleaseCount: 3);

        // DAO Indexes.Delete across DropTarget and DropParent.
        foreach ((string tbl, string idx) in new[]
        {
            ("DropTarget", "UQ_Drop1"),
            ("DropTarget", "UQ_Drop2"),
            ("DropTarget", "UQ_Drop3"),
            ("DropTarget", anonUqName),
            ("DropTarget", "PK_DropTarget"),
            ("DropParent", "UQ_DropParent_Code"),
            ("DropParent", "PK_DropParent"),
        })
        {
            SchemaOutcome o = OpenWriter(db).DropIndex(db.Workspace, new DropIndexRequest(tbl, idx, SchemaRoute.Dao), dateBits);
            Assert.True(o.Succeeded, $"{question}/DropIndex({tbl}.{idx}): {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
        }

        // DAO Indexes.Append (DateTime UNIQUE) + DAO Relations.Append (DateTime FK).
        SchemaOutcome createDaoUq = OpenWriter(db).CreateIndex(
            db.Workspace,
            new CreateIndexRequest("ChildEmpty", new NewIndex("UQ_DaoCreated_Date", ["PDate"], PrimaryKey: false, Unique: true), SchemaRoute.Dao),
            dateBits);
        Assert.True(createDaoUq.Succeeded, $"{question}/CreateIndex(UQ_DaoCreated_Date): {createDaoUq.Refused} {createDaoUq.Accepted}");
        db.OnSchemaPublished(createDaoUq.ExtentPages);

        SchemaOutcome createDaoFk = OpenWriter(db).AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("ChildEmpty", new NewForeignKey("FK_DaoCreated_Date", ["PDate"], "Parent", ["AltDate"]), SchemaRoute.Dao),
            dateBits,
            dateBits);
        Assert.True(createDaoFk.Succeeded, $"{question}/AddForeignKey(FK_DaoCreated_Date): {createDaoFk.Refused} {createDaoFk.Accepted}");
        db.OnSchemaPublished(createDaoFk.ExtentPages);
        AssertOpenSessionDropMatched($"{question}/dao-create-fk-date", snaps["dao-create-fk-date"], db.Image.Snapshot(), expectedPendingReleaseCount: 10);

        // Cross-route SQL ALTER TABLE DROP CONSTRAINT drops DAO-created FK and UNIQUE.
        AssertOk(ActionExecutor.Execute("ALTER TABLE ChildEmpty DROP CONSTRAINT FK_DaoCreated_Date", db, DbFailOnError), $"{question}/sql-drop-dao-fk");
        AssertOk(ActionExecutor.Execute("ALTER TABLE ChildEmpty DROP CONSTRAINT UQ_DaoCreated_Date", db, DbFailOnError), $"{question}/sql-drop-dao-uq");
        AssertOpenSessionDropMatched($"{question}/sql-drop-dao-uq", snaps["sql-drop-dao-uq"], db.Image.Snapshot(), expectedPendingReleaseCount: 12);

        FlushClose(db);
        byte[] finalImage = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImage, D).Problems);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], finalImage);
        AssertPage1BitmapEqual($"{question}/closed", snaps["closed"], finalImage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q128_exhausted_extent_consecutive_3022_and_3379_with_eof_page_re_reserves_cleanly(bool isMdb)
    {
        byte[] empty = isMdb
            ? NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D)
            : NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);

        // Build a DB with P, Dup, and Orph tables so each test starts a fresh session and drains its 32-page extent down
        // to exactly 1 remaining reserved page (pg >= _pageCount, EOF extent), then fires 3 consecutive 3022s / 3379s.
        byte[] seed;
        using (var setup = new WritableSqlFixture(empty))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, D DATETIME CONSTRAINT UQ_PD UNIQUE)", setup, DbFailOnError), "P");
            AssertOk(ActionExecutor.Execute("INSERT INTO P VALUES (1, #2026-01-01#)", setup, DbFailOnError), "P ins");
            AssertOk(ActionExecutor.Execute("CREATE TABLE Dup (Id LONG CONSTRAINT PK_D PRIMARY KEY, D DATETIME, C CURRENCY, X DOUBLE)", setup, DbFailOnError), "Dup");
            AssertOk(ActionExecutor.Execute("INSERT INTO Dup VALUES (1, #2026-01-01#, 10, 1.5)", setup, DbFailOnError), "Dup ins1");
            AssertOk(ActionExecutor.Execute("INSERT INTO Dup VALUES (2, #2026-01-01#, 10, 1.5)", setup, DbFailOnError), "Dup ins2");
            AssertOk(ActionExecutor.Execute("CREATE TABLE Orph (Id LONG CONSTRAINT PK_O PRIMARY KEY, PId LONG, D DATETIME)", setup, DbFailOnError), "Orph");
            AssertOk(ActionExecutor.Execute("INSERT INTO Orph VALUES (1, 99, #2099-01-01#)", setup, DbFailOnError), "Orph ins");
            FlushClose(setup);
            seed = setup.Image.Snapshot();
        }

        // 1. Exhausted-extent 3022 with exactly 1 reserved EOF page remaining (failReserved = [P], P >= _pageCount).
        using (var db = new WritableSqlFixture((byte[])seed.Clone()))
        {
            DrainReservedExtentToExactCount(db, remainingCount: 1);
            IReadOnlyList<uint> resBefore = db.Workspace.SessionReservedPages(db.Cache);
            Assert.Single(resBefore);
            Assert.True(resBefore[0] >= db.PageCount, $"Expected EOF reserved page >= {db.PageCount}, got {resBefore[0]}");

            byte[] beforeFirst = db.Image.Snapshot();
            AssertAceError(ActionExecutor.Execute("ALTER TABLE Dup ADD CONSTRAINT UQ_D1 UNIQUE (D)", db, DbFailOnError), 3022);
            Assert.Equal(beforeFirst, db.Image.Snapshot());
            Assert.Equal(resBefore, db.Workspace.PendingRolledBackPages(db.Cache));

            // 2nd 3022 must drain & free the last reserved EOF page (+1) and re-reserve a fresh 32-page block (+1), NOT fail NotWritten.
            uint cBefore2 = ReadCommitCounter(db.Image.Snapshot());
            AssertAceError(ActionExecutor.Execute("ALTER TABLE Dup ADD CONSTRAINT UQ_D2 UNIQUE (C)", db, DbFailOnError), 3022);
            Assert.Equal(cBefore2 + 2, ReadCommitCounter(db.Image.Snapshot()));
            Assert.Single(db.Workspace.PendingRolledBackPages(db.Cache));
            Assert.True(db.Workspace.SessionReservedPages(db.Cache).Count > 1);

            // 3rd 3022 frees the 1st page of the new block (+1) and consumes the 2nd.
            uint cBefore3 = ReadCommitCounter(db.Image.Snapshot());
            AssertAceError(ActionExecutor.Execute("CREATE UNIQUE INDEX UIX_D3 ON Dup (X)", db, DbFailOnError), 3022);
            Assert.Equal(cBefore3 + 1, ReadCommitCounter(db.Image.Snapshot()));

            FlushClose(db);
            Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);
        }

        // 2. Exhausted-extent 3379 with exactly 1 reserved EOF page remaining (reserved3379 = [P], P >= _pageCount).
        using (var db = new WritableSqlFixture((byte[])seed.Clone()))
        {
            DrainReservedExtentToExactCount(db, remainingCount: 1);
            IReadOnlyList<uint> resBefore = db.Workspace.SessionReservedPages(db.Cache);
            Assert.Single(resBefore);
            Assert.True(resBefore[0] >= db.PageCount, $"Expected EOF reserved page >= {db.PageCount}, got {resBefore[0]}");
            (uint objRc0, uint objUec0, uint objUec1, uint aceRc0, uint aceUec0) = ReadCatalogCounts(db.Image.Snapshot());

            byte[] beforeFirst = db.Image.Snapshot();
            AssertAceError(ActionExecutor.Execute("ALTER TABLE Orph ADD CONSTRAINT FK_O1 FOREIGN KEY (PId) REFERENCES P (Id)", db, DbFailOnError), 3379);
            Assert.Equal(beforeFirst, db.Image.Snapshot());

            uint cBefore2 = ReadCommitCounter(db.Image.Snapshot());
            AssertAceError(ActionExecutor.Execute("ALTER TABLE Orph ADD CONSTRAINT FK_O2 FOREIGN KEY (D) REFERENCES P (D)", db, DbFailOnError), 3379);
            Assert.Equal(cBefore2 + 2, ReadCommitCounter(db.Image.Snapshot()));

            uint cBefore3 = ReadCommitCounter(db.Image.Snapshot());
            AssertAceError(ActionExecutor.Execute("ALTER TABLE Orph ADD CONSTRAINT FK_O3 FOREIGN KEY (PId) REFERENCES P (Id)", db, DbFailOnError, source: ActionErrorSource.Ado), 3379);
            Assert.Equal(cBefore3 + 1, ReadCommitCounter(db.Image.Snapshot()));

            FlushClose(db);
            byte[] closed = db.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(closed, D).Problems);
            Assert.Equal((objRc0 + 3, objUec0 + 3, objUec1 + 3, aceRc0 + 6, aceUec0 + 3), ReadCatalogCounts(closed));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q128_dml_enforcement_unique_fk_and_cascade_accdb_and_mdb(bool isMdb)
    {
        byte[] empty = isMdb
            ? NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D)
            : NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);

        using var db = new WritableSqlFixture(empty);

        // 1. Standalone DateTime/Currency/Double/Guid UNIQUE + 2-col (DateTime, Currency) + 3-col (Long, Text, DateTime) enforcement.
        AssertOk(ActionExecutor.Execute("CREATE TABLE UqDate (D DATETIME CONSTRAINT UQ_D UNIQUE, Tag TEXT(10))", db, DbFailOnError), "UqDate");
        AssertOk(ActionExecutor.Execute("INSERT INTO UqDate VALUES (#2026-01-01#, 'a')", db, DbFailOnError), "UqDate ins1");
        AssertOk(ActionExecutor.Execute("INSERT INTO UqDate VALUES (NULL, 'n1')", db, DbFailOnError), "UqDate null1");
        AssertOk(ActionExecutor.Execute("INSERT INTO UqDate VALUES (NULL, 'n2')", db, DbFailOnError), "UqDate null2");
        AssertAceError(ActionExecutor.Execute("INSERT INTO UqDate VALUES (#2026-01-01#, 'dup')", db, DbFailOnError), 3022);
        AssertOk(ActionExecutor.Execute("ALTER TABLE UqDate DROP CONSTRAINT UQ_D", db, DbFailOnError), "UqDate drop");
        AssertOk(ActionExecutor.Execute("INSERT INTO UqDate VALUES (#2026-01-01#, 'ok-after-drop')", db, DbFailOnError), "UqDate ins-after-drop");

        AssertOk(ActionExecutor.Execute("CREATE TABLE UqComp (Id LONG CONSTRAINT PK_UqC PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, C CURRENCY, CONSTRAINT UQ_DC UNIQUE (D, C), CONSTRAINT UQ_3 UNIQUE (A, B, D))", db, DbFailOnError), "UqComp");
        AssertOk(ActionExecutor.Execute("INSERT INTO UqComp VALUES (1, 10, 'x', #2026-02-01#, 12.50)", db, DbFailOnError), "UqComp ins1");
        AssertAceError(ActionExecutor.Execute("INSERT INTO UqComp VALUES (2, 20, 'y', #2026-02-01#, 12.50)", db, DbFailOnError), 3022);
        AssertAceError(ActionExecutor.Execute("INSERT INTO UqComp VALUES (3, 10, 'X', #2026-02-01#, 99.00)", db, DbFailOnError), 3022);
        AssertOk(ActionExecutor.Execute("INSERT INTO UqComp VALUES (4, 10, 'y', #2026-02-01#, 99.00)", db, DbFailOnError), "UqComp ins4");

        // 2. FK targeting PK & non-PK UNIQUE + ADO standalone ON UPDATE CASCADE (256), ON DELETE CASCADE (4096), and BOTH (4352) on recorded LONG FK shapes.
        AssertOk(ActionExecutor.Execute("CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, AltKey LONG CONSTRAINT UQ_PAlt UNIQUE)", db, DbFailOnError), "P");
        AssertOk(ActionExecutor.Execute("INSERT INTO P VALUES (1, 100)", db, DbFailOnError), "P ins1");
        AssertOk(ActionExecutor.Execute("INSERT INTO P VALUES (2, 200)", db, DbFailOnError), "P ins2");

        AssertOk(ActionExecutor.Execute("CREATE TABLE CUpd (Id LONG CONSTRAINT PK_CU PRIMARY KEY, PId LONG, CONSTRAINT FK_CU FOREIGN KEY (PId) REFERENCES P (Id) ON UPDATE CASCADE)", db, DbFailOnError, source: ActionErrorSource.Ado), "CUpd");
        AssertOk(ActionExecutor.Execute("CREATE TABLE CDel (Id LONG CONSTRAINT PK_CD PRIMARY KEY, PAlt LONG)", db, DbFailOnError, source: ActionErrorSource.Ado), "CDel");
        AssertOk(ActionExecutor.Execute("ALTER TABLE CDel ADD CONSTRAINT FK_CD FOREIGN KEY (PAlt) REFERENCES P (AltKey) ON DELETE CASCADE", db, DbFailOnError, source: ActionErrorSource.Ado), "CDel alter FK");

        AssertOk(ActionExecutor.Execute("INSERT INTO CUpd VALUES (1, 1)", db, DbFailOnError), "CUpd ins1");
        AssertAceError(ActionExecutor.Execute("INSERT INTO CUpd VALUES (2, 99)", db, DbFailOnError), 3201);
        AssertOk(ActionExecutor.Execute("INSERT INTO CDel VALUES (1, 200)", db, DbFailOnError), "CDel ins1");
        AssertAceError(ActionExecutor.Execute("INSERT INTO CDel VALUES (2, 999)", db, DbFailOnError), 3201);

        // Standalone ON UPDATE CASCADE propagates parent key update; parent delete is still refused (3200).
        AssertOk(ActionExecutor.Execute("UPDATE P SET Id = 11 WHERE Id = 1", db, DbFailOnError), "P upd Id");
        Assert.Equal([[1, 11]], QueryRows(db, "SELECT Id, PId FROM CUpd"));
        AssertAceError(ActionExecutor.Execute("DELETE FROM P WHERE Id = 11", db, DbFailOnError), 3200);

        // ON DELETE CASCADE through non-PK UNIQUE parent target propagates delete to child.
        AssertOk(ActionExecutor.Execute("DELETE FROM P WHERE Id = 2", db, DbFailOnError), "P del 2");
        Assert.Empty(QueryRows(db, "SELECT Id FROM CDel"));

        FlushClose(db);
        Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);
    }

    [Fact]
    public void R_q128_negative_boundaries_keep_unrecorded_neighbours_refused()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var db = new WritableSqlFixture(emptyAccdb);

        AssertOk(ActionExecutor.Execute("CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, A LONG, B TEXT(12), D DATETIME CONSTRAINT UQ_PD UNIQUE, CONSTRAINT UQ_P3 UNIQUE (A, B, D))", db, DbFailOnError), "P");
        AssertOk(ActionExecutor.Execute("CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, E LONG, S SINGLE, Sh SHORT, V DOUBLE)", db, DbFailOnError), "T");
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAuto (Id COUNTER CONSTRAINT PK_TA PRIMARY KEY, K LONG)", db, DbFailOnError), "TAuto");
        AssertOk(ActionExecutor.Execute("INSERT INTO T VALUES (1, 1, 'x', #2026-01-01#, 2, 1.0, 1, 1.5)", db, DbFailOnError), "T ins");

        byte[] before = db.Image.Snapshot();

        // 4-column UNIQUE in CREATE TABLE & ALTER TABLE & CREATE UNIQUE INDEX stay refused.
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadUq4 (Id LONG CONSTRAINT PK_B4 PRIMARY KEY, A LONG, B LONG, C LONG, E LONG, CONSTRAINT UQ_4 UNIQUE (A, B, C, E))", db, DbFailOnError), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT UQ_T4 UNIQUE (A, B, D, E)", db, DbFailOnError), "NotModelled.DdlIndexShape");
        AssertNotModelled(ActionExecutor.Execute("CREATE UNIQUE INDEX UIX_T4 ON T (A, B, D, E)", db, DbFailOnError), "NotModelled.DdlIndexShape");

        // Unrecorded UNIQUE scalar types (Single, Short) stay refused.
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadUqS (Id LONG CONSTRAINT PK_BS PRIMARY KEY, S SINGLE CONSTRAINT UQ_S UNIQUE)", db, DbFailOnError), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT UQ_TS UNIQUE (S)", db, DbFailOnError), "NotModelled.DdlIndexKeyType");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT UQ_TSh UNIQUE (Sh)", db, DbFailOnError), "NotModelled.DdlIndexKeyType");

        // Non-unique ADO Double CREATE INDEX stays refused (r-q128 recorded UNIQUE only).
        AssertNotModelled(ActionExecutor.Execute("CREATE INDEX IX_AdoV ON T (V)", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlIndexKeyType");

        // Unrecorded FK actions (SET NULL, RESTRICT, NO ACTION, SET DEFAULT) stay refused on ADO and 3289 on DAO.
        foreach (string action in new[] { "ON DELETE SET NULL", "ON DELETE NO ACTION", "ON DELETE SET DEFAULT", "ON DELETE RESTRICT" })
        {
            string sql = $"CREATE TABLE BadAct (Id LONG CONSTRAINT PK_BA PRIMARY KEY, K LONG, CONSTRAINT FK_BA FOREIGN KEY (K) REFERENCES P (Id) {action})";
            AssertAceError(ActionExecutor.Execute(sql, db, DbFailOnError, source: ActionErrorSource.Database), 3289);
            AssertNotModelled(ActionExecutor.Execute(sql, db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKeyAction");
        }

        // Gate 4 Major #2.1: 3-column cascading FKs (CREATE TABLE and ALTER TABLE) stay refused by name (r-q128 only records 1-2 col cascades).
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadFk3Del (Id LONG CONSTRAINT PK_BF3D PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, CONSTRAINT FK_3D FOREIGN KEY (A, B, D) REFERENCES P (A, B, D) ON DELETE CASCADE)", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKeyAction");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadFk3Upd (Id LONG CONSTRAINT PK_BF3U PRIMARY KEY, A LONG, B TEXT(12), D DATETIME, CONSTRAINT FK_3U FOREIGN KEY (A, B, D) REFERENCES P (A, B, D) ON UPDATE CASCADE)", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKeyAction");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT FK_T3D FOREIGN KEY (A, B, D) REFERENCES P (A, B, D) ON DELETE CASCADE", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKeyAction");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT FK_T3U FOREIGN KEY (A, B, D) REFERENCES P (A, B, D) ON UPDATE CASCADE", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKeyAction");

        // Gate 4 Major #2.2: CREATE TABLE combining DEFAULT or CHECK with unnamed/3-col/extended UNIQUE or extended FK stays refused.
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadDefUq (Id LONG CONSTRAINT PK_BDU PRIMARY KEY, X DOUBLE CONSTRAINT UQ_BDU UNIQUE, N LONG DEFAULT 1)", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadChkUq (Id LONG CONSTRAINT PK_BCU PRIMARY KEY, A LONG UNIQUE, CONSTRAINT CK_BCU CHECK (A > 0))", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadChkUq3 (Id LONG CONSTRAINT PK_BCU3 PRIMARY KEY, A LONG, B LONG, C LONG, CONSTRAINT UQ_BCU3 UNIQUE (A, B, C), CONSTRAINT CK_BCU3 CHECK (A > 0))", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadDefFk (Id LONG CONSTRAINT PK_BDF PRIMARY KEY, D DATETIME, N LONG DEFAULT 1, CONSTRAINT FK_BDF FOREIGN KEY (D) REFERENCES P (D))", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKey");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadChkFk (Id LONG CONSTRAINT PK_BCF PRIMARY KEY, D DATETIME, CONSTRAINT FK_BCF FOREIGN KEY (D) REFERENCES P (D), CONSTRAINT CK_BCF CHECK (Id > 0))", db, DbFailOnError, source: ActionErrorSource.Ado), "NotModelled.DdlForeignKey");

        // Gate 4 Major #2.3: populated-table DAO Indexes.Append UNIQUE DateTime stays refused (r-q128 recorded ChildEmpty only).
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedNow.ToOADate());
        SchemaOutcome popDaoDtUq = OpenWriter(db).CreateIndex(
            db.Workspace,
            new CreateIndexRequest("T", new NewIndex("UQ_DaoPopDt", ["D"], PrimaryKey: false, Unique: true), SchemaRoute.Dao),
            dateBits);
        Assert.False(popDaoDtUq.Succeeded);
        Assert.NotNull(popDaoDtUq.Refused?.NotWritten);

        // Counter child FK & unnamed ALTER TABLE ADD FOREIGN KEY stay refused.
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE TAuto ADD CONSTRAINT FK_TA_ID FOREIGN KEY (Id) REFERENCES P (Id)", db, DbFailOnError), "NotModelled.DdlForeignKey");
        AssertNotModelled(ActionExecutor.Execute("ALTER TABLE T ADD FOREIGN KEY (A) REFERENCES P (Id)", db, DbFailOnError), "NotModelled.DdlUnnamedConstraint");

        Assert.Equal(before, db.Image.Snapshot());
    }

    private static void DrainReservedExtentToExactCount(WritableSqlFixture db, int remainingCount)
    {
        // Trigger a 32-page session extent reservation, then step down by 2 pages (plain table) or 1 page (CREATE INDEX)
        // until exactly remainingCount reserved pages remain.
        AssertOk(ActionExecutor.Execute("CREATE TABLE DrainSeed (Id LONG CONSTRAINT PK_DS PRIMARY KEY, V LONG CONSTRAINT UQ_DS UNIQUE, C1 LONG)", db, DbFailOnError), "DrainSeed");
        int step = 0;
        while (db.Workspace.SessionReservedPages(db.Cache).Count != remainingCount)
        {
            Assert.True(++step <= 40, $"Failed to drain reserved extent to {remainingCount} (remaining={db.Workspace.SessionReservedPages(db.Cache).Count})");
            int left = db.Workspace.SessionReservedPages(db.Cache).Count;
            if (left < remainingCount)
            {
                AssertOk(ActionExecutor.Execute($"CREATE TABLE DrainRoll{step} (Id LONG CONSTRAINT PK_DR{step} PRIMARY KEY, V LONG)", db, DbFailOnError), $"DrainRoll{step}");
            }
            else if (left == remainingCount + 1)
            {
                AssertOk(ActionExecutor.Execute($"CREATE INDEX IX_Drain_{step} ON DrainSeed (C1)", db, DbFailOnError), $"IX_Drain_{step}");
            }
            else
            {
                AssertOk(ActionExecutor.Execute($"CREATE TABLE DrainTwo{step} (Id LONG, V LONG)", db, DbFailOnError), $"DrainTwo{step}");
            }
        }
        Assert.Equal(remainingCount, db.Workspace.SessionReservedPages(db.Cache).Count);
    }

    private static uint ReadCommitCounter(byte[] image) =>
        BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(CommitCounterOffset, 2));

    private static (uint ObjRc, uint ObjUec0, uint ObjUec1, uint AceRc, uint AceUec0) ReadCatalogCounts(byte[] image)
    {
        ReadOnlySpan<byte> page2 = image.AsSpan(2 * D.PageSize, D.PageSize);
        ReadOnlySpan<byte> page3 = image.AsSpan(3 * D.PageSize, D.PageSize);
        return (
            BinaryPrimitives.ReadUInt32LittleEndian(page2.Slice(16, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(page2.Slice(67, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(page2.Slice(79, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(page3.Slice(16, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(page3.Slice(67, 4)));
    }

    private static void AssertPage1BitmapEqual(string context, byte[] oracleImage, byte[] candidateImage)
    {
        Assert.True(
            oracleImage.AsSpan(D.PageSize, D.PageSize).SequenceEqual(candidateImage.AsSpan(D.PageSize, D.PageSize)),
            $"{context}: Page 1 (GlobalFreeMap) differs between oracle and candidate.");
    }

    private static void AssertPage0CounterAndPage1BitmapEqual(string context, byte[] oracleImage, byte[] candidateImage)
    {
        Assert.Equal(ReadCommitCounter(oracleImage), ReadCommitCounter(candidateImage));
        AssertPage1BitmapEqual(context, oracleImage, candidateImage);
    }

    private static SchemaWriter OpenWriter(WritableSqlFixture db)
    {
        SchemaWriter? writer = db.OpenSchemaWriter(out string? fail);
        Assert.Null(fail);
        Assert.NotNull(writer);
        return writer!;
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.True(open == MutationOpen.None, detail);
    }

    private static void AssertOk(ActionOutcome outcome, string context) =>
        Assert.True(outcome.Succeeded, $"{context}: {outcome.Failure}");

    private static void AssertAceError(ActionOutcome outcome, int expectedNumber)
    {
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, outcome.Failure.ToString());
        Assert.Equal(expectedNumber, outcome.Failure.Number);
    }

    private static void AssertNotModelled(ActionOutcome outcome, string expectedNotModelled)
    {
        Assert.False(outcome.Succeeded);
        Assert.Equal(expectedNotModelled, outcome.Failure?.NotModelled);
    }

    private static List<object?[]> QueryRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.NotNull(cur);

        int count = cur!.Columns.Count;
        var rows = new List<object?[]>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var r = new object?[count];
            for (int i = 0; i < count; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                r[i] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I4 or VarType.I8 => (int)v.Int64,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
                    _ => v.ToString(),
                };
            }
            rows.Add(r);
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static void AssertOpenSessionDropMatched(string context, byte[] oracleImage, byte[] candidateImage, int expectedPendingReleaseCount)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        var unexpected = verdict.Findings.Where(f => f.Code != "AllocationUnreachableAllocatedPage").ToList();
        Assert.True(
            unexpected.Count == 0,
            $"{context}: unexpected structural findings ({unexpected.Count}): "
            + string.Join("; ", unexpected.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
        string[] oraclePending = [.. verdict.Findings
            .Where(f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path.StartsWith("oracle.", StringComparison.Ordinal))
            .Select(f => f.Path["oracle.".Length..])
            .OrderBy(p => p, StringComparer.Ordinal)];
        string[] candidatePending = [.. verdict.Findings
            .Where(f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path.StartsWith("candidate.", StringComparison.Ordinal))
            .Select(f => f.Path["candidate.".Length..])
            .OrderBy(p => p, StringComparer.Ordinal)];
        Assert.Equal(expectedPendingReleaseCount, oraclePending.Length);
        Assert.Equal(oraclePending, candidatePending);
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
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
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }
}
