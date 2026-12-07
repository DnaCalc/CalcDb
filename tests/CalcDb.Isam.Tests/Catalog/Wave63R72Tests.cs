using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Track 1 polish tests backed strictly by <c>evidence/r-q72-polish-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>r-q72-q1</c> (<c>interior-free-multi-ddl-and-index-accdb</c>): <c>ZDn1..ZDn3</c> multi-DDL consuming interior free
/// pages <c>125, 126, 127</c> and spilling to extent <c>192..223</c>, plus <c>UxA</c>/<c>UxB</c> <c>3058</c> transient
/// <c>1:4047</c> bitmap states and Close restoration.</item>
/// <item><c>r-q72-q2</c> (<c>lvprop-3page-chain-and-second-extent-accdb</c>): <c>PText</c> 7-page chain edits spilling out of
/// reserved extent (<c>77-&gt;80p</c>), <c>BeginTrans</c> property ops + <c>Rollback</c>/<c>Close</c> writing only
/// <c>[0, 1]</c>, and fresh exclusive ACCDB <c>PMemo3</c> 5-page <c>LvProp</c> chain (<c>47p</c>).</item>
/// <item><c>r-q72-q5</c> (<c>excl-mdb-index-append-appendonly-and-calc-spill</c>): exclusive MDB <c>NP9</c> index append,
/// exclusive ACCDB <c>H.M</c> <c>AppendOnly=True</c> + <c>UPDATE</c>, shared <c>CTT</c> 5-calc-field <c>LvProp</c>
/// spill (<c>42-&gt;45p</c>), and <c>DX1</c> <c>3058</c> AutoNumber advance (<c>S=1-&gt;2</c>).</item>
/// <item><c>r-q72-q6</c> (<c>rename-deferred-counts-and-mdb-interior-spill</c>): ACCDB <c>RenameTable</c> with pending
/// deferred delete counts, and Jet 4 MDB <c>LUR</c> + <c>UX</c> interior free + extent spill (<c>178-&gt;180p</c>).</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string R72Card = "r-q72-polish-ready-gate";
    private const string R72Q1 = "interior-free-multi-ddl-and-index-accdb";
    private const string R72Q2 = "lvprop-3page-chain-and-second-extent-accdb";
    private const string R72Q5 = "excl-mdb-index-append-appendonly-and-calc-spill";
    private const string R72Q6 = "rename-deferred-counts-and-mdb-interior-spill";

    private static PropertyBlob ReadDbUserProperties(PageCache cache, ulong extentPages, RowId msysDbRow)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, extentPages, out CatalogFailure? catFail, readProperties: false)!;
        Assert.Null(catFail);
        TableDefinition obj = cat.ObjectTable;
        ColumnDescriptor lvCol = obj.Columns.Single(c => c.Name == "LvProp");
        var source = new PageSource(cache);
        using RowView? row = RowResolver.Resolve(source, D, msysDbRow, out TraversalFailure? rowFail);
        Assert.Null(rowFail);
        Assert.True(row.HasValue);
        NativeValue raw = FieldDecoder.Read(row!.Value, obj, lvCol, source, D);
        Assert.Equal(NativeKind.LongBinary, raw.Kind);
        return PropertyBlob.Read(raw.Bytes!, out _)!;
    }

    [Fact]
    public void R_q72_q1_accdb_interior_free_multi_ddl_and_unique_index_3058_match_ace()
    {
        byte[] p0a = Kept.ReadHandle(R72Q1, "p0a", R72Card);
        byte[] p1 = Kept.ReadHandle(R72Q1, "p1", R72Card);
        byte[] p2 = Kept.ReadHandle(R72Q1, "p2", R72Card);
        byte[] p3 = Kept.ReadHandle(R72Q1, "p3", R72Card);
        byte[] p4 = Kept.ReadHandle(R72Q1, "p4", R72Card);

        (ulong z1C, ulong z1U) = AceDates(p1, "ZDn1");
        (ulong z2C, ulong z2U) = AceDates(p2, "ZDn2");
        (ulong z3C, ulong z3U) = AceDates(p3, "ZDn3");

        using (var c1 = new Session(p0a, exclusive: false))
        {
            SchemaOutcome r1 = c1.Writer().CreateTable(c1.Workspace, new CreateTableRequest("ZDn1", [Long("A")], SchemaRoute.Sql), z1C, z1U);
            Assert.True(r1.Succeeded, r1.Refused?.NotWritten ?? r1.Accepted.Detail);
            c1.SyncExtent();
            Assert.Equal(192UL, c1.Pages);
            Assert.Equal(p1.AsSpan(D.PageSize, D.PageSize).ToArray(), c1.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            SchemaOutcome r2 = c1.Writer().CreateTable(c1.Workspace, new CreateTableRequest("ZDn2", [Long("A")], SchemaRoute.Sql), z2C, z2U);
            Assert.True(r2.Succeeded, r2.Refused?.NotWritten ?? r2.Accepted.Detail);
            c1.SyncExtent();
            Assert.Equal(193UL, c1.Pages);
            Assert.Equal(p2.AsSpan(D.PageSize, D.PageSize).ToArray(), c1.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            SchemaOutcome r3 = c1.Writer().CreateTable(c1.Workspace, new CreateTableRequest("ZDn3", [Long("A")], SchemaRoute.Sql), z3C, z3U);
            Assert.True(r3.Succeeded, r3.Refused?.NotWritten ?? r3.Accepted.Detail);
            c1.SyncExtent();
            Assert.Equal(195UL, c1.Pages);
            Assert.Equal(p3.AsSpan(D.PageSize, D.PageSize).ToArray(), c1.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            c1.Close();
            byte[] closed = c1.File.Snapshot();
            Assert.Equal(p4.Length, closed.Length);
            Assert.Equal(p4.AsSpan(D.PageSize, D.PageSize).ToArray(), closed.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal([0xF8, 0xFF, 0xFF, 0xFF], closed.AsSpan(D.PageSize + 4056, 4).ToArray());
            Assert.Empty(Inspector.Inspect(closed, D).Problems);
        }

        // Copy 2: failed CREATE UNIQUE INDEX UxA / UxB WITH DISALLOW NULL (3058) marks 1:4047 e0->00->20 while open and restores e0 at Close.
        byte[] p0b = Kept.ReadHandle(R72Q1, "p0b", R72Card);
        byte[] p5 = Kept.ReadHandle(R72Q1, "p5", R72Card);
        byte[] p6 = Kept.ReadHandle(R72Q1, "p6", R72Card);
        byte[] p7 = Kept.ReadHandle(R72Q1, "p7", R72Card);

        using (var c2 = new Session(p0b, exclusive: false))
        {
            SchemaOutcome uxa = c2.Writer().CreateIndex(
                c2.Workspace,
                new CreateIndexRequest("IbA", new NewIndex("UxA", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Sql),
                z1U);
            Assert.False(uxa.Succeeded);
            Assert.Equal(3058, uxa.Refused?.Error);
            Assert.Equal((byte)0x00, c2.File.Snapshot()[D.PageSize + 4047]);
            Assert.Equal(p5.AsSpan(D.PageSize, D.PageSize).ToArray(), c2.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            SchemaOutcome uxb = c2.Writer().CreateIndex(
                c2.Workspace,
                new CreateIndexRequest("IbA", new NewIndex("UxB", ["A", "B"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Sql),
                z1U);
            Assert.False(uxb.Succeeded);
            Assert.Equal(3058, uxb.Refused?.Error);
            Assert.Equal((byte)0x20, c2.File.Snapshot()[D.PageSize + 4047]);
            Assert.Equal(p6.AsSpan(D.PageSize, D.PageSize).ToArray(), c2.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            c2.Close();
            byte[] closedC2 = c2.File.Snapshot();
            Assert.Equal((byte)0xE0, closedC2[D.PageSize + 4047]);
            Assert.Equal(p7.AsSpan(D.PageSize, D.PageSize).ToArray(), closedC2.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Empty(Inspector.Inspect(closedC2, D).Problems);
        }
    }

    [Fact]
    public void R_q72_q2_lvprop_chain_edits_txn_rollback_and_5page_memo_match_ace()
    {
        byte[] p0 = Kept.ReadHandle(R72Q2, "p0", R72Card);
        byte[] p4 = Kept.ReadHandle(R72Q2, "p4", R72Card);
        byte[] p8 = Kept.ReadHandle(R72Q2, "p8", R72Card);
        byte[] p9 = Kept.ReadHandle(R72Q2, "p9", R72Card);

        using (var s = new Session(p0, exclusive: false))
        {
            RowId msysDb = ReadCatalogObjectRow(p0, "MSysDb", 2).Root;

            static StoredProperty TextProp(string name, string value) =>
                new(name, 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes(value));

            SchemaOutcome s1 = s.Writer().MutateUserProperty(s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PText", TextProp("PText", "text"), isAppend: false);
            Assert.True(s1.Succeeded, s1.Accepted.Detail ?? s1.Refused?.NotWritten);
            s.SyncExtent();
            Assert.Equal(74UL, s.Pages);

            SchemaOutcome s2 = s.Writer().MutateUserProperty(s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PText", TextProp("PText", "TEXT"), isAppend: false);
            Assert.True(s2.Succeeded, s2.Accepted.Detail ?? s2.Refused?.NotWritten);
            s.SyncExtent();
            Assert.Equal(74UL, s.Pages);

            SchemaOutcome s3 = s.Writer().MutateUserProperty(s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PText", TextProp("PText", "a longer text value than before"), isAppend: false);
            Assert.True(s3.Succeeded, s3.Accepted.Detail ?? s3.Refused?.NotWritten);
            s.SyncExtent();
            Assert.Equal(77UL, s.Pages);

            SchemaOutcome s4 = s.Writer().MutateUserProperty(s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PText", TextProp("PText", "s"), isAppend: false);
            Assert.True(s4.Succeeded, s4.Accepted.Detail ?? s4.Refused?.NotWritten);
            s.SyncExtent();
            Assert.Equal(80UL, s.Pages);
            byte[] snapAfterP4 = s.File.Snapshot();
            Assert.Equal([0x00, 0xE0, 0x0F, 0x00], snapAfterP4.AsSpan(D.PageSize + 4038, 4).ToArray());

            // BeginTrans: puts + appends write 0 disk bytes; Rollback writes only [0, 1] and preserves 1:4039..4042 = 00 F0 1C 00;
            // Close writes only [0, 1] and restores 1:4038..4042 = E0 FF FF 1F FF.
            Assert.Null(s.Workspace.BeginTrans());
            SchemaOutcome txnPut = s.Writer().MutateUserProperty(
                s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PLong",
                new StoredProperty("PLong", 0x01, NativeTypes.Long, BitConverter.GetBytes(999)), isAppend: false);
            Assert.True(txnPut.Succeeded, txnPut.Accepted.Detail ?? txnPut.Refused?.NotWritten);
            Assert.Equal(snapAfterP4, s.File.Snapshot());

            SchemaOutcome txnAppend = s.Writer().MutateUserProperty(
                s.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PInTransaction",
                TextProp("PInTransaction", "in transaction"), isAppend: true);
            Assert.True(txnAppend.Succeeded, txnAppend.Accepted.Detail ?? txnAppend.Refused?.NotWritten);
            Assert.Equal(snapAfterP4, s.File.Snapshot());

            Assert.Equal(MutationOpen.None, s.Workspace.Rollback().Open);
            byte[] snapAfterRb = s.File.Snapshot();
            Assert.Equal(p8.AsSpan(D.PageSize, D.PageSize).ToArray(), snapAfterRb.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal([0x00, 0xF0, 0x1C, 0x00], snapAfterRb.AsSpan(D.PageSize + 4039, 4).ToArray());
            // Page 17 and LvProp remain untouched by Rollback.
            Assert.Equal(snapAfterP4.AsSpan(17 * D.PageSize, D.PageSize).ToArray(), snapAfterRb.AsSpan(17 * D.PageSize, D.PageSize).ToArray());

            s.Close();
            byte[] snapClosed = s.File.Snapshot();
            Assert.Equal(p9.Length, snapClosed.Length);
            Assert.Equal(p9.AsSpan(D.PageSize, D.PageSize).ToArray(), snapClosed.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal([0xE0, 0xFF, 0xFF, 0x1F, 0xFF], snapClosed.AsSpan(D.PageSize + 4038, 5).ToArray());
            Assert.Empty(Inspector.Inspect(snapClosed, D).Problems);

            // Reopening proves disk catalog stayed clean of PLong=999 and PInTransaction.
            PropertyBlob dbProps = ReadDbUserProperties(s.Cache, s.Pages, msysDb);
            Assert.Null(dbProps.Map(PropertySectionKind.ObjectValues, "")?.Properties.FirstOrDefault(p => p.Name == "PInTransaction"));
            Assert.NotEqual(999, PropertyBlob.Decode(dbProps.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "PLong")).Integer);
        }

        // Unrecorded depth-1 property CommitTrans stays honestly refused.
        using (var sCommit = new Session(p4, exclusive: false))
        {
            RowId msysDb = ReadCatalogObjectRow(p4, "MSysDb", 2).Root;
            Assert.Null(sCommit.Workspace.BeginTrans());
            SchemaOutcome put = sCommit.Writer().MutateUserProperty(
                sCommit.Workspace, msysDb, "Database", PropertySectionKind.ObjectValues, "", "PLong",
                new StoredProperty("PLong", 0x01, NativeTypes.Long, BitConverter.GetBytes(999)), isAppend: false);
            Assert.True(put.Succeeded, put.Accepted.Detail ?? put.Refused?.NotWritten);
            ResolutionOutcome commitOut = sCommit.Workspace.CommitTrans();
            Assert.Equal(MutationOpen.Publication, commitOut.Open);
            Assert.Equal(1, sCommit.Workspace.Depth);
            Assert.Equal(MutationOpen.None, sCommit.Workspace.Rollback().Open);
            Assert.Equal(0, sCommit.Workspace.Depth);
        }

        // Fresh exclusive ACCDB PMemo3 (8600-char Memo) allocates a 5-page LvProp chain (42..46, 47p, 0:3584=0x03, 1:4037..4040=80FFFFFF).
        byte[] pf2 = Kept.ReadHandle(R72Q2, "pf2", R72Card);
        string memoValue = string.Concat(Enumerable.Repeat("0123456789", 860));
        using (var sf = new Session(Fixture(), exclusive: true))
        {
            RowId msysDb = ReadCatalogObjectRow(sf.File.Snapshot(), "MSysDb", 2).Root;
            SchemaOutcome appended = sf.Writer().MutateUserProperty(
                sf.Workspace,
                msysDb,
                "Database",
                PropertySectionKind.ObjectValues,
                "",
                "PMemo3",
                new StoredProperty("PMemo3", 0x01, NativeTypes.Memo, Encoding.Unicode.GetBytes(memoValue)),
                isAppend: true,
                longValueTicks: 0x00533AC9u);
            Assert.True(appended.Succeeded, appended.Accepted.Detail ?? appended.Refused?.NotWritten);
            sf.SyncExtent();
            Assert.Equal(47UL, sf.Pages);
            sf.Close();
            byte[] closedFresh = sf.File.Snapshot();
            Assert.Equal(pf2.Length, closedFresh.Length);
            Assert.Equal(pf2.AsSpan(D.PageSize, D.PageSize).ToArray(), closedFresh.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Equal([0x80, 0xFF, 0xFF, 0xFF], closedFresh.AsSpan(D.PageSize + 4037, 4).ToArray());
            Assert.Empty(Inspector.Inspect(closedFresh, D).Problems);

            PropertyBlob blob = ReadDbUserProperties(sf.Cache, sf.Pages, msysDb);
            StoredProperty pm3 = blob.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "PMemo3");
            Assert.Equal(memoValue, PropertyBlob.Decode(pm3).Text);
        }
    }

    [Fact]
    public void R_q72_q5_excl_mdb_ix_excl_appendonly_calc_spill_and_dx1_3058_match_ace()
    {
        // 1. Exclusive Jet 4 MDB DAO Indexes.Append (NP9: Unique=True, Required=True, IgnoreNulls=True) matches pm0 structure.
        byte[] pm0 = Kept.ReadHandle(R72Q5, "pm0", R72Card);
        (ulong npC, ulong npU) = AceDates(pm0, "NP9");
        using (var sm = new Session(FixtureMdb(), exclusive: true))
        {
            sm.Create(new CreateTableRequest("NP9", [Text("K", 20), Long("N")], SchemaRoute.Sql), npC, npU);
            SchemaOutcome ixOut = sm.Writer().CreateIndex(
                sm.Workspace,
                new CreateIndexRequest("NP9", new NewIndex("IX", ["K"], PrimaryKey: false, Unique: true, DisallowNull: true, IgnoreNull: true), SchemaRoute.Dao),
                npU);
            Assert.True(ixOut.Succeeded, ixOut.Accepted.Detail ?? ixOut.Refused?.NotWritten);
            sm.Close();
            byte[] closedMdb = sm.File.Snapshot();
            Assert.Empty(Inspector.Inspect(closedMdb, D).Problems);
            TableDefinition npDef = OpenTableDef(sm, "NP9");
            Assert.Single(npDef.PhysicalIndexes);
            Assert.Equal((byte)0x8B, npDef.PhysicalIndexes[0].Flags);
        }

        // 2. Exclusive ACCDB SetFieldAppendOnly(H.M, true) + UPDATE H SET M = 'v2' WHERE ID = 1 succeeds cleanly.
        using (var sa = new Session(Fixture(), exclusive: true))
        {
            sa.Create(
                new CreateTableRequest(
                    "H",
                    [new NewField("ID", NewFieldType.Counter), new NewField("M", NewFieldType.Memo)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_H", ["ID"], PrimaryKey: true)]),
                0x40E6A0E0F2520000UL,
                0x40E6A0E0F2520000UL);
            TableDefinition hDef = OpenTableDef(sa, "H");
            ColumnDescriptor mCol = hDef.Columns.Single(c => c.Name == "M");
            using (var ws1 = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(sa.File), Clock = static () => TimeSpan.Zero })
            using (var cur1 = PopulationCursor.Open(new PageSource(sa.Cache, ws1), D, hDef, sa.Pages, forwardOnly: false, out _)!)
            using (MutationSemantics sem1 = MutationSemantics.Compile("H", hDef, null, NoTestRules.Instance, D.IndexDescriptor))
            {
                var ctx1 = new TableEditContext(sem1, new StoredUniqueProbe(sa.Cache, D, hDef, sa.Pages), 7177, hasRelationships: false, footprints: new TableFootprints(sa.Cache, D, hDef, sa.Pages));
                using var ef1 = new EditFrame(ctx1, cur1, ws1);
                Assert.True(ef1.AddNew().Succeeded);
                ef1.AssignNative(mCol, new NativeValue(NativeKind.Text) { Text = "v1" });
                Assert.True(ef1.Update().Succeeded);
                sa.Cache.NoteExtent(sa.File.PageCount);
                sa.SyncExtent();
            }

            SchemaOutcome aoOut = sa.Writer().SetFieldAppendOnly(sa.Workspace, "H", "M", appendOnly: true, 0x40E6A0E0F2520000UL);
            Assert.True(aoOut.Succeeded, aoOut.Refused?.NotWritten ?? aoOut.Accepted.Detail);
            sa.SyncExtent();

            hDef = OpenTableDef(sa, "H");
            mCol = hDef.Columns.Single(c => c.Name == "M");
            CatalogSnapshot catAo = CatalogBootstrap.Open(sa.Cache, D, sa.Pages, out _, readProperties: true)!;
            PropertyBlob hBlob = PropertyBlob.Read(catAo.LocalTables(D).Single(e => e.Name == "H").Properties!, out _)!;
            using (var ws2 = new TransactionCoordinator(new LockerId(3)) { Publisher = new FileTarget(sa.File), Clock = static () => TimeSpan.Zero })
            using (var cur2 = PopulationCursor.Open(new PageSource(sa.Cache, ws2), D, hDef, sa.Pages, forwardOnly: false, out _)!)
            using (MutationSemantics sem2 = MutationSemantics.Compile("H", hDef, hBlob, NoTestRules.Instance, D.IndexDescriptor))
            {
                Assert.Equal(MoveOutcome.Moved, cur2.MoveFirst());
                var ctx2 = new TableEditContext(sem2, new StoredUniqueProbe(sa.Cache, D, hDef, sa.Pages), 7177, hasRelationships: false, footprints: new TableFootprints(sa.Cache, D, hDef, sa.Pages));
                using var ef2 = new EditFrame(ctx2, cur2, ws2);
                Assert.True(ef2.Edit().Succeeded);
                ef2.AssignNative(mCol, new NativeValue(NativeKind.Text) { Text = "v2" });
                Assert.True(ef2.Update().Succeeded);
                sa.Cache.NoteExtent(sa.File.PageCount);
                sa.SyncExtent();
            }

            sa.Close();
            Assert.Empty(Inspector.Inspect(sa.File.Snapshot(), D).Problems);
        }

        // 3. Shared ACCDB CTT (5 calc fields spilling LvProp across 42->45p, 25 slots) + DX1 3058 AutoNumber advance (S=1->2, page 48 freed at Close).
        byte[] p0 = Kept.ReadHandle(R72Q5, "p0", R72Card);
        byte[] p1 = Kept.ReadHandle(R72Q5, "p1", R72Card);
        byte[] p4 = Kept.ReadHandle(R72Q5, "p4", R72Card);
        (ulong cttC, ulong cttU) = AceDates(p1, "CTT");
        (ulong dx1C, ulong dx1U) = AceDates(p4, "DX1");
        string tail100 = string.Concat(Enumerable.Repeat("0123456789", 10));
        ExpressionRuleBinder binder = MakeCalcBinder();

        using var s = new Session(p0, exclusive: false);
        SchemaOutcome cttOut = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "CTT",
                [
                    new NewField("B", NewFieldType.Text, Size: 20),
                    new NewField("C1", NewFieldType.Text, Size: 255, Expression: $"[B] & \"-c1-{tail100}\""),
                    new NewField("C2", NewFieldType.Text, Size: 255, Expression: $"[B] & \"-c2-{tail100}\""),
                    new NewField("C3", NewFieldType.Text, Size: 255, Expression: $"[B] & \"-c3-{tail100}\""),
                    new NewField("C4", NewFieldType.Text, Size: 255, Expression: $"[B] & \"-c4-{tail100}\""),
                    new NewField("C5", NewFieldType.Text, Size: 255, Expression: $"[B] & \"-c5-{tail100}\""),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            cttC,
            cttU);
        Assert.True(cttOut.Succeeded, cttOut.Accepted.Detail ?? cttOut.Refused?.NotWritten);
        s.SyncExtent();
        Assert.Equal(45UL, s.Pages);
        byte[] snapCtt = s.File.Snapshot();
        Assert.Equal((ushort)25, BinaryPrimitives.ReadUInt16LittleEndian(snapCtt.AsSpan((44 * D.PageSize) + 12, 2)));
        Assert.Equal(ExtractPage(p1, 44)[0..64], ExtractPage(snapCtt, 44)[0..64]);

        SchemaOutcome dxCreate = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("DX1", [new NewField("S", NewFieldType.Counter), Text("K", 20), Long("N")], SchemaRoute.Sql),
            dx1C,
            dx1U);
        Assert.True(dxCreate.Succeeded, dxCreate.Accepted.Detail ?? dxCreate.Refused?.NotWritten);

        SchemaOutcome dxIdx = s.Writer().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("DX1", new NewIndex("IX", ["K"], PrimaryKey: true, IgnoreNull: true), SchemaRoute.Dao),
            dx1U);
        Assert.True(dxIdx.Succeeded, dxIdx.Accepted.Detail ?? dxIdx.Refused?.NotWritten);
        s.SyncExtent();

        TableDefinition dxDef = OpenTableDef(s, "DX1");
        using var semDx = MutationSemantics.Compile("DX1", dxDef, null, NoTestRules.Instance, D.IndexDescriptor);
        // Failed INSERT (NULL, NULL) -> 3058 NullInIndex advances AutoNumber to 1 and reserves 1 rolled-back page.
        var ctxDx = new TableEditContext(semDx, new StoredUniqueProbe(s.Cache, D, dxDef, s.Pages), 7177, hasRelationships: false, footprints: new TableFootprints(s.Cache, D, dxDef, s.Pages));
        using (StatementScope stmtFail = s.Workspace.BeginStatement(isInsertSelect: false))
        using (var curFail = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, dxDef, s.Pages, forwardOnly: false, out _)!)
        {
            using var efFail = new EditFrame(ctxDx, curFail, s.Workspace);
            Assert.True(efFail.AddNew().Succeeded);
            UpdateOutcome failOut = efFail.Update();
            Assert.False(failOut.Succeeded);
            Assert.Equal(MutationError.NullInIndex, failOut.Error?.Number);
            Assert.Equal(MutationOpen.None, stmtFail.Complete().Open);
        }
        Assert.Single(s.Workspace.PendingRolledBackPages(s.Cache));
        Assert.Equal(1L, ctxDx.Counter!.Last);

        // Next valid INSERT ('a', 1) receives S=2 on page 49 (skipping rolled-back page 48).
        dxDef = OpenTableDef(s, "DX1");
        using var semDx2 = MutationSemantics.Compile("DX1", dxDef, null, NoTestRules.Instance, D.IndexDescriptor);
        var ctxDx2 = new TableEditContext(semDx2, new StoredUniqueProbe(s.Cache, D, dxDef, s.Pages), 7177, hasRelationships: false, footprints: new TableFootprints(s.Cache, D, dxDef, s.Pages));
        using (StatementScope stmtOk = s.Workspace.BeginStatement(isInsertSelect: false))
        using (var curOk = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, dxDef, s.Pages, forwardOnly: false, out _)!)
        {
            using var efOk = new EditFrame(ctxDx2, curOk, s.Workspace);
            Assert.True(efOk.AddNew().Succeeded);
            efOk.AssignNative(dxDef.Columns.Single(c => c.Name == "K"), new NativeValue(NativeKind.Text) { Text = "a" });
            efOk.AssignNative(dxDef.Columns.Single(c => c.Name == "N"), new NativeValue(NativeKind.Long) { Integer = 1 });
            UpdateOutcome okOut = efOk.Update();
            Assert.True(okOut.Succeeded, okOut.Detail ?? okOut.Error?.Describe());
            Assert.Equal(MoveOutcome.Moved, curOk.MoveFirst());
            var readSrc = new PageSource(s.Cache, s.Workspace);
            using RowView? rv = RowResolver.Resolve(readSrc, D, curOk.CurrentRow!.Value, out TraversalFailure? rvFail);
            Assert.Null(rvFail);
            Assert.True(rv.HasValue);
            Assert.Equal(2, FieldDecoder.Read(rv!.Value, dxDef, dxDef.Columns[0], readSrc, D).Integer);
            Assert.Equal(MutationOpen.None, stmtOk.Complete().Open);
        }

        s.SyncExtent();
        s.Close();
        byte[] finalSnap = s.File.Snapshot();
        Assert.Equal((byte)0xFD, finalSnap[D.PageSize + 4038]);
        Assert.Empty(Inspector.Inspect(finalSnap, D).Problems);
    }

    [Fact]
    public void R_q72_q6_accdb_rename_with_deferred_deletes_and_mdb_interior_spill_match_ace()
    {
        // 1. Open-EditFrame HasDeferredDeleteCounts stays honestly refused for RenameTable (not probed in r-q72-q6).
        byte[] pr1 = Kept.ReadHandle(R72Q6, "pr1", R72Card);
        byte[] pr2 = Kept.ReadHandle(R72Q6, "pr2", R72Card);
        byte[] pr3 = Kept.ReadHandle(R72Q6, "pr3", R72Card);
        (_, ulong r3yUpd) = AceDates(pr2, "R3y");

        using (var sr = new Session(pr1, exclusive: false))
        {
            TableDefinition r3xDef = OpenTableDef(sr, "R3x");
            using (var cur = PopulationCursor.Open(new PageSource(sr.Cache, sr.Workspace), D, r3xDef, sr.Pages, forwardOnly: false, out _)!)
            using (MutationSemantics sem = MutationSemantics.Compile("R3x", r3xDef, null, NoTestRules.Instance, D.IndexDescriptor))
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
                var ctx = new TableEditContext(sem, new StoredUniqueProbe(sr.Cache, D, r3xDef, sr.Pages), 7177, hasRelationships: false, footprints: new TableFootprints(sr.Cache, D, r3xDef, sr.Pages));
                using (var ef = new EditFrame(ctx, cur, sr.Workspace))
                {
                    Assert.True(ef.Delete().Succeeded);
                    Assert.True(sr.Workspace.HasDeferredDeleteCounts(sr.Cache));

                    SchemaOutcome ren = sr.Writer().RenameTable(sr.Workspace, new RenameTableRequest("R3x", "R3y", SchemaRoute.Dao), r3yUpd);
                    Assert.False(ren.Succeeded);
                    Assert.Equal(MutationOpen.Publication, ren.Accepted.Open);
                }
            }
        }

        // 2. Replay pr1 -> pr2 -> pr3 (r-q72-q6 calls 29-48: after SQL DELETE + TempDel CREATE/DROP leaves reserved extent pages,
        //    RenameTable R3x -> R3y touches only pages 0, 7, 17, matching ACE full-file byte-for-byte).
        using (var srExact = new Session(pr1, exclusive: false))
        {
            SchemaOutcome ren = srExact.Writer().RenameTable(srExact.Workspace, new RenameTableRequest("R3x", "R3y", SchemaRoute.Dao), r3yUpd);
            Assert.True(ren.Succeeded, ren.Accepted.Detail ?? ren.Refused?.NotWritten);
            byte[] snapOpen = srExact.File.Snapshot();
            Assert.Equal(pr2.Length, snapOpen.Length);
            Assert.Equal(ExtractPage(pr2, 1), ExtractPage(snapOpen, 1));
            Assert.Equal(ExtractPage(pr2, 7), ExtractPage(snapOpen, 7));
            Assert.Equal(ExtractPage(pr2, 17), ExtractPage(snapOpen, 17));
            Assert.Equal(pr2, snapOpen);
            srExact.Close();
            byte[] snapClose = srExact.File.Snapshot();
            Assert.Empty(Inspector.Inspect(snapClose, D).Problems);
        }

        // 2. Jet 4 MDB LUR + UX interior free + extent spill (178->179->180p, 1:4051 C0->00, 1:4054 FC->00->F0).
        byte[] mdbIn = Kept.ReadHandle(R72Q6, "p0", R72Card);
        byte[] pm1 = Kept.ReadHandle(R72Q6, "pm1", R72Card);
        byte[] pm2 = Kept.ReadHandle(R72Q6, "pm2", R72Card);
        byte[] pm3 = Kept.ReadHandle(R72Q6, "pm3", R72Card);
        (ulong lurC, ulong lurU) = AceDates(pm1, "LUR");
        (_, ulong uxU) = AceDates(pm2, "LUR");

        using (var sm = new Session(mdbIn, exclusive: false))
        {
            SchemaOutcome lurOut = sm.Writer().CreateTable(
                sm.Workspace,
                new CreateTableRequest(
                    "LUR",
                    [new NewField("S", NewFieldType.Counter), Long("ID"), Long("K"), Long("N")],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_LUR", ["S"], PrimaryKey: true)]),
                lurC,
                lurU);
            Assert.True(lurOut.Succeeded, lurOut.Refused?.NotWritten ?? lurOut.Accepted.Detail);
            sm.SyncExtent();
            Assert.Equal(179UL, sm.Pages);
            Assert.Equal(pm1.AsSpan(D.PageSize, D.PageSize).ToArray(), sm.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            SchemaOutcome uxOut = sm.Writer().CreateIndex(
                sm.Workspace,
                new CreateIndexRequest("LUR", new NewIndex("UX", ["K", "N"], PrimaryKey: false, Unique: true), SchemaRoute.Sql),
                uxU);
            Assert.True(uxOut.Succeeded, uxOut.Accepted.Detail ?? uxOut.Refused?.NotWritten);
            sm.SyncExtent();
            Assert.Equal(180UL, sm.Pages);
            Assert.Equal(pm2.AsSpan(D.PageSize, D.PageSize).ToArray(), sm.File.Snapshot().AsSpan(D.PageSize, D.PageSize).ToArray());

            sm.Close();
            byte[] closedMdb = sm.File.Snapshot();
            Assert.Equal(pm3.Length, closedMdb.Length);
            Assert.Equal(pm3.AsSpan(D.PageSize, D.PageSize).ToArray(), closedMdb.AsSpan(D.PageSize, D.PageSize).ToArray());
            Assert.Empty(Inspector.Inspect(closedMdb, D).Problems);
        }
    }
}
