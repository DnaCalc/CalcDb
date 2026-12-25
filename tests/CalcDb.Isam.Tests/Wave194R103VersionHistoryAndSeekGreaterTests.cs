using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 194 Track 1 lower-layer tests covering:
/// <list type="bullet">
///   <item>Deliverable 2: <c>evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb</c>
///     (<c>e8f4a78f50.a1</c>, pages 53 &amp; 55) &amp; <c>evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb</c>
///     (pages 59 &amp; 61) hidden <c>MSysComplexTypeVH_*</c> and <c>f_*_VersionHistory_*</c> column ordering &amp;
///     physical numbering (<c>Hist &lt; Modified_* &lt; Notes</c>).</item>
///   <item>Deliverable 4: <see cref="TableCursor.Seek"/> single-descent optimization for
///     <see cref="SeekOperator.Greater"/> on full keys (equivalence across unique/duplicate/ASC/DESC/Null/EOF/inexact
///     boundaries plus single-descent page-load proof).</item>
/// </list>
/// </summary>
public sealed class Wave194R103VersionHistoryAndSeekGreaterTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    // =========================================================================
    // 1. Deliverable 2: VersionHistory hidden table column ordering (e8f4a78f50.a1)
    // =========================================================================

    [Fact]
    public void R_q103_version_history_hist_before_modified_matches_ace_schema_zero_findings()
    {
        // evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb (e8f4a78f50.a1,
        // after-att-add page 53 MSysComplexTypeVH_* and page 55 f_*_VersionHistory_*):
        // When the AppendOnly Memo column ("Hist") sorts before "Modified_*" in General sort order:
        //   MSysComplexTypeVH_* columns: [Hist (phys=0), Modified_* (phys=1)], LVAL phys=0
        //   f_*_VersionHistory_* columns: [_VersionHistory_* (phys=3), Hist (phys=0), Modified_* (phys=1), TAtt_VersionHistory_* (phys=2)], LVAL phys=0.
        Dictionary<string, byte[]> snaps = ReadSnapshots(
            "r-q103-ready-gate",
            "attachment-blob-edge-and-complex-history-accdb");
        byte[] aceAfterAttAdd = snaps["after-att-add"];
        ulong nowBits = SchemaWriter.DateBits(FixedNow);

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var s = new TestSession(empty);

        var createReq = new CreateTableRequest(
            "TAtt",
            [
                new NewField("ID", NewFieldType.Counter),
                new NewField("Title", NewFieldType.Text, Size: 30),
            ],
            SchemaRoute.Sql,
            Indexes: [new NewIndex("PK_TAtt", ["ID"], PrimaryKey: true)]);
        SchemaOutcome cr = s.OpenWriter().CreateTable(s.Workspace, createReq, nowBits, nowBits);
        Assert.True(cr.Succeeded, cr.Refused?.NotWritten ?? cr.Accepted.Detail);
        s.SyncPages();

        foreach (NewField f in new[] { new NewField("Docs", NewFieldType.Attachment), new NewField("Hist", NewFieldType.Memo) })
        {
            SchemaOutcome add = s.OpenWriter().AddField(s.Workspace, new AddFieldRequest("TAtt", f, SchemaRoute.Dao), nowBits);
            Assert.True(add.Succeeded, $"{f.Name}: {add.Refused?.NotWritten ?? add.Accepted.Detail}");
            s.SyncPages();
        }

        SchemaOutcome ao = s.OpenWriter().SetFieldAppendOnly(s.Workspace, "TAtt", "Hist", appendOnly: true, nowBits);
        Assert.True(ao.Succeeded, ao.Refused?.NotWritten ?? ao.Accepted.Detail);
        s.SyncPages();

        Assert.Equal(MutationOpen.None, CloseSession(s));
        byte[] produced = s.File.Snapshot();

        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceAfterAttAdd, D);
        NativeImageReport calcReport = NativeImageInspector.VerifyStandalone(produced, D);
        Assert.Empty(aceReport.Findings);
        Assert.Empty(calcReport.Findings);

        // Verify MSysComplexTypeVH_* column order and physical numbering match ACE page 53 exactly.
        InspectedTable aceVhType = aceReport.SystemTables.Concat(aceReport.UserTables).Single(t => t.Entry.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase));
        InspectedTable calcVhType = calcReport.SystemTables.Concat(calcReport.UserTables).Single(t => t.Entry.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, calcVhType.Definition.Columns.Count);
        Assert.Equal("Hist", calcVhType.Definition.Columns[0].Name);
        Assert.Equal(0, calcVhType.Definition.Columns[0].PhysicalNumber);
        Assert.Equal(0, calcVhType.Definition.Columns[0].VariableIndex);
        Assert.StartsWith("Modified_", calcVhType.Definition.Columns[1].Name, StringComparison.Ordinal);
        Assert.Equal(1, calcVhType.Definition.Columns[1].PhysicalNumber);
        Assert.Equal(1, calcVhType.Definition.Columns[1].VariableIndex);
        Assert.Single(calcVhType.Definition.LongValueMaps);
        Assert.Equal(0, calcVhType.Definition.LongValueMaps[0].PhysicalNumber);
        Assert.Equal(aceVhType.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId)),
            calcVhType.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId)));

        // Verify f_*_VersionHistory_* column order and physical numbering match ACE page 55 exactly.
        InspectedTable aceVhFlat = aceReport.UserTables.Single(t =>
            t.Entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase)
            && t.Entry.Name.Contains("_VersionHistory_", StringComparison.OrdinalIgnoreCase));
        InspectedTable calcVhFlat = calcReport.UserTables.Single(t =>
            t.Entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase)
            && t.Entry.Name.Contains("_VersionHistory_", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, calcVhFlat.Definition.Columns.Count);
        Assert.StartsWith("_VersionHistory_", calcVhFlat.Definition.Columns[0].Name, StringComparison.Ordinal);
        Assert.Equal(3, calcVhFlat.Definition.Columns[0].PhysicalNumber);
        Assert.Equal("Hist", calcVhFlat.Definition.Columns[1].Name);
        Assert.Equal(0, calcVhFlat.Definition.Columns[1].PhysicalNumber);
        Assert.Equal(0, calcVhFlat.Definition.Columns[1].VariableIndex);
        Assert.StartsWith("Modified_", calcVhFlat.Definition.Columns[2].Name, StringComparison.Ordinal);
        Assert.Equal(1, calcVhFlat.Definition.Columns[2].PhysicalNumber);
        Assert.Equal(1, calcVhFlat.Definition.Columns[2].VariableIndex);
        Assert.StartsWith("TAtt_VersionHistory_", calcVhFlat.Definition.Columns[3].Name, StringComparison.Ordinal);
        Assert.Equal(2, calcVhFlat.Definition.Columns[3].PhysicalNumber);
        Assert.Single(calcVhFlat.Definition.LongValueMaps);
        Assert.Equal(0, calcVhFlat.Definition.LongValueMaps[0].PhysicalNumber);
        Assert.Equal(aceVhFlat.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId, c.Flags, c.ExtendedFlags)),
            calcVhFlat.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId, c.Flags, c.ExtendedFlags)));

        // Confirm NativeImageComparison reports zero SchemaColumnMismatch / SchemaColumnCountMismatch findings on VersionHistory tables!
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceAfterAttAdd, produced, D, maxFindings: 64);
        Assert.DoesNotContain(verdict.Findings, f =>
            f.Path.Contains("VersionHistory", StringComparison.OrdinalIgnoreCase)
            && f.Code.ToString().StartsWith("Schema", StringComparison.Ordinal));
    }

    [Fact]
    public void R_q63_version_history_notes_after_modified_preserves_modified_first_order()
    {
        // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (pages 59 & 61):
        // When the AppendOnly Memo column ("Notes") sorts after "Modified_*", Modified_* stays before Notes.
        ulong nowBits = SchemaWriter.DateBits(FixedNow);
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var s = new TestSession(empty);

        var createReq = new CreateTableRequest(
            "T",
            [new NewField("ID", NewFieldType.Counter)],
            SchemaRoute.Sql,
            Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]);
        Assert.True(s.OpenWriter().CreateTable(s.Workspace, createReq, nowBits, nowBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().AddField(s.Workspace, new AddFieldRequest("T", new NewField("Notes", NewFieldType.Memo), SchemaRoute.Dao), nowBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().SetFieldAppendOnly(s.Workspace, "T", "Notes", appendOnly: true, nowBits).Succeeded);
        s.SyncPages();
        Assert.Equal(MutationOpen.None, CloseSession(s));

        NativeImageReport rep = NativeImageInspector.VerifyStandalone(s.File.Snapshot(), D);
        Assert.Empty(rep.Findings);

        InspectedTable vhType = rep.SystemTables.Concat(rep.UserTables).Single(t => t.Entry.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("Modified_", vhType.Definition.Columns[0].Name, StringComparison.Ordinal);
        Assert.Equal(1, vhType.Definition.Columns[0].PhysicalNumber);
        Assert.Equal("Notes", vhType.Definition.Columns[1].Name);
        Assert.Equal(0, vhType.Definition.Columns[1].PhysicalNumber);

        InspectedTable vhFlat = rep.UserTables.Single(t =>
            t.Entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase)
            && t.Entry.Name.Contains("_VersionHistory_", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("_VersionHistory_", vhFlat.Definition.Columns[0].Name, StringComparison.Ordinal);
        Assert.StartsWith("Modified_", vhFlat.Definition.Columns[1].Name, StringComparison.Ordinal);
        Assert.Equal(0, vhFlat.Definition.Columns[1].PhysicalNumber);
        Assert.Equal("Notes", vhFlat.Definition.Columns[2].Name);
        Assert.Equal(1, vhFlat.Definition.Columns[2].PhysicalNumber);
        Assert.Equal(1, vhFlat.Definition.LongValueMaps[0].PhysicalNumber);
    }

    // =========================================================================
    // 2. Deliverable 4: TableCursor.Seek single-descent Greater on full keys
    // =========================================================================

    [Fact]
    public void Seek_greater_full_key_matches_reference_across_duplicates_asc_desc_nulls_and_eof_with_single_descent()
    {
        // Build a populated table with 1,500 rows (multi-level B-tree) and 3 indexes:
        //  1) PK_S (ID ASC, unique)
        //  2) IX_Dup (G ASC, non-unique with 300 duplicates per group & leading NULLs!)
        //  3) IX_Comp (G ASC, D DESC, non-unique mixed ASC/DESC composite with NULLs!)
        ulong nowBits = SchemaWriter.DateBits(FixedNow);
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        byte[] builtImage;
        byte[] createdImage;
        using (var s = new TestSession(empty))
        {
            var createReq = new CreateTableRequest(
                "TSeek",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("G", NewFieldType.Long),
                    new NewField("D", NewFieldType.Long),
                ],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_TSeek", ["ID"], PrimaryKey: true)]);
            SchemaOutcome tseekCr = s.OpenWriter().CreateTable(s.Workspace, createReq, nowBits, nowBits);
            Assert.True(tseekCr.Succeeded, tseekCr.Refused?.NotWritten ?? tseekCr.Accepted.Detail);
            s.SyncPages();
            Assert.Equal(MutationOpen.None, CloseSession(s));
            createdImage = s.File.Snapshot();
        }
        using (var s = new TestSession(createdImage))
        {

            // Populate 1,500 rows:
            //   ID 1..200: G = Null, D = (ID % 5 == 0) ? Null : ID
            //   ID 201..1500: G in {10, 20, 30, 40, 50} (260 rows each -> spans multiple leaf pages per group!), D = (ID % 13)
            CatalogSnapshot cat = s.OpenCatalog();
            CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == "TSeek");
            TableDefinition def = s.DecodeTable(entry);
            using (MutationSemantics sem = MutationSemantics.Compile("TSeek", def, null, NoRules.Instance, D.IndexDescriptor))
            {
                var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, false, new TableFootprints(s.Cache, D, def, s.Pages));
                using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, def, s.Pages, forwardOnly: false, out _)!;
                using var frame = new EditFrame(ctx, cur, s.Workspace);
                ColumnDescriptor idCol = def.Columns[0];
                ColumnDescriptor gCol = def.Columns[1];
                ColumnDescriptor dCol = def.Columns[2];

                Assert.Null(s.Workspace.BeginTrans());
                for (int id = 1; id <= 1500; id++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.AssignNative(idCol, new NativeValue(NativeKind.Long) { Integer = id, Bits = unchecked((uint)id) }).Succeeded);
                    if (id <= 200)
                    {
                        Assert.True(frame.AssignNative(gCol, NativeValue.Null).Succeeded);
                    }
                    else
                    {
                        int g = (((id - 201) / 260) + 1) * 10; // 10, 20, 30, 40, 50
                        Assert.True(frame.AssignNative(gCol, new NativeValue(NativeKind.Long) { Integer = g, Bits = unchecked((uint)g) }).Succeeded);
                    }
                    if (id % 5 == 0 && id <= 200)
                    {
                        Assert.True(frame.AssignNative(dCol, NativeValue.Null).Succeeded);
                    }
                    else
                    {
                        int dv = id <= 200 ? id : (id % 13);
                        Assert.True(frame.AssignNative(dCol, new NativeValue(NativeKind.Long) { Integer = dv, Bits = unchecked((uint)dv) }).Succeeded);
                    }
                    UpdateOutcome uo = frame.Update();
                    Assert.True(uo.Succeeded, $"id={id}: {uo.Detail ?? uo.Error?.ToString()}");
                }
                Assert.True(s.Workspace.CommitTrans().Succeeded);
                s.SyncPages();
            }

            // Add IX_Dup (G ASC) and IX_Comp (G ASC, D DESC)
            var ixDup = new CreateIndexRequest("TSeek", new NewIndex("IX_Dup", ["G"], PrimaryKey: false, Unique: false), SchemaRoute.Sql);
            SchemaOutcome r1 = s.OpenWriter().CreateIndex(s.Workspace, ixDup, nowBits);
            Assert.True(r1.Succeeded, r1.Refused?.NotWritten ?? r1.Accepted.Detail);
            s.SyncPages();

            var ixComp = new CreateIndexRequest("TSeek", new NewIndex("IX_Comp", ["G", "D"], PrimaryKey: false, Unique: false, Descending: [false, true]), SchemaRoute.Sql);
            SchemaOutcome r2 = s.OpenWriter().CreateIndex(s.Workspace, ixComp, nowBits);
            Assert.True(r2.Succeeded, r2.Refused?.NotWritten ?? r2.Accepted.Detail);
            s.SyncPages();

            Assert.Equal(MutationOpen.None, CloseSession(s));
            builtImage = s.File.Snapshot();
        }

        Assert.Empty(NativeImageInspector.VerifyStandalone(builtImage, D).Findings);

        // 1. Verify exact behavioral equivalence on IX_Dup (G ASC, duplicates + leading Nulls) across ALL 5 SeekOperators.
        using (var s = new TestSession((byte[])builtImage.Clone()))
        {
            CatalogSnapshot cat = s.OpenCatalog();
            TableDefinition def = s.DecodeTable(cat.LocalTables(D).Single(e => e.Name == "TSeek"));
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, (PrivateOverlay?)null), D, def, s.Pages, 0, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_Dup"));

            // Reference order of (G?, RowId) from MoveFirst..MoveNext
            ColumnDescriptor gColDesc = def.Columns[1];
            var ordered = new List<(int? G, RowId Row)>();
            for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                FieldResult fr = cur.Read(gColDesc);
                Assert.Null(fr.Failure);
                ordered.Add((fr.Value.Kind == NativeKind.Null ? null : (int)fr.Value.Integer, cur.CurrentRow!.Value));
            }
            Assert.Equal(1500, ordered.Count);

            int?[] probes = [null, -5, 10, 15, 20, 30, 50, 55];
            foreach (int? probe in probes)
            {
                SeekKey key = probe is { } v ? new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: v)) : new SeekKey(KeyValue.Null);
                foreach (SeekOperator op in new[] { SeekOperator.Equal, SeekOperator.GreaterOrEqual, SeekOperator.Greater, SeekOperator.LessOrEqual, SeekOperator.Less })
                {
                    int expectedIdx = FindReference(ordered, probe, op, static (a, b) => CompareNullableAsc(a.G, b));
                    Assert.Equal(IndexRefusal.None, cur.Seek(op, [key], out bool found));
                    if (expectedIdx < 0)
                    {
                        Assert.False(found, $"IX_Dup {op} {probe}: expected NoMatch");
                        Assert.Null(cur.CurrentRow);
                    }
                    else
                    {
                        Assert.True(found, $"IX_Dup {op} {probe}: expected Match");
                        Assert.Equal(ordered[expectedIdx].Row, cur.CurrentRow!.Value);
                    }
                }
            }
        }

        // 2. Verify exact behavioral equivalence on IX_Comp (G ASC, D DESC, full & partial keys, Nulls, boundaries).
        using (var s = new TestSession((byte[])builtImage.Clone()))
        {
            CatalogSnapshot cat = s.OpenCatalog();
            TableDefinition def = s.DecodeTable(cat.LocalTables(D).Single(e => e.Name == "TSeek"));
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, (PrivateOverlay?)null), D, def, s.Pages, 0, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_Comp"));

            ColumnDescriptor gColDesc = def.Columns[1];
            ColumnDescriptor dColDesc = def.Columns[2];
            var ordered = new List<(int? G, int? D, RowId Row)>();
            for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                FieldResult frG = cur.Read(gColDesc);
                FieldResult frD = cur.Read(dColDesc);
                Assert.Null(frG.Failure);
                Assert.Null(frD.Failure);
                ordered.Add((
                    frG.Value.Kind == NativeKind.Null ? null : (int)frG.Value.Integer,
                    frD.Value.Kind == NativeKind.Null ? null : (int)frD.Value.Integer,
                    cur.CurrentRow!.Value));
            }
            Assert.Equal(1500, ordered.Count);

            (int? G, int? D)[] fullProbes =
            [
                (null, 200),
                (null, 100),
                (null, 1),
                (null, null),
                (10, 100),
                (10, 12),
                (10, 6),
                (10, 0),
                (10, -1),
                (25, 5),
                (50, 0),
                (50, null),
                (60, 0),
            ];
            foreach ((int? pg, int? pd) in fullProbes)
            {
                SeekKey k0 = pg is { } vg ? new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: vg)) : new SeekKey(KeyValue.Null);
                SeekKey k1 = pd is { } vd ? new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: vd)) : new SeekKey(KeyValue.Null);
                foreach (SeekOperator op in new[] { SeekOperator.Equal, SeekOperator.GreaterOrEqual, SeekOperator.Greater, SeekOperator.LessOrEqual, SeekOperator.Less })
                {
                    int expectedIdx = FindReference(ordered, (pg, pd), op, static (entry, target) =>
                    {
                        int c0 = CompareNullableAsc(entry.G, target.pg);
                        return c0 != 0 ? c0 : CompareNullableDesc(entry.D, target.pd);
                    });
                    Assert.Equal(IndexRefusal.None, cur.Seek(op, [k0, k1], out bool found));
                    if (expectedIdx < 0)
                    {
                        Assert.False(found, $"IX_Comp {op} ({pg},{pd}): expected NoMatch");
                    }
                    else
                    {
                        Assert.True(found, $"IX_Comp {op} ({pg},{pd}): expected Match");
                        Assert.Equal(ordered[expectedIdx].Row, cur.CurrentRow!.Value);
                    }
                }
            }

            // Also verify partial-key Seek(Greater) still uses LowerBound(Low(q)) (ACE partial-key semantics: >= prefix).
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Greater, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 20))], out bool partialFound));
            Assert.True(partialFound);
            FieldResult partFr = cur.Read(gColDesc);
            Assert.Null(partFr.Failure);
            Assert.Equal(20L, partFr.Value.Integer);

            // And verify InexactAbove on ASC column (simulating e.g. fractional 10.5 -> InexactAbove 10) hits G=20 in single descent.
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Greater, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 10), InexactAbove: true)], out bool inexactFound));
            Assert.True(inexactFound);
            FieldResult inexactFr = cur.Read(gColDesc);
            Assert.Null(inexactFr.Failure);
            Assert.Equal(20L, inexactFr.Value.Integer);
        }

        // 3. Single-descent page-load proof: on a cold PageCache, Seek(Greater, [10]) on IX_Dup (260 duplicates of 10
        //    spanning multiple leaves) must NOT load the first leaf of G=10; its page loads equal a single Seek(GreaterOrEqual, [20])!
        long greaterMisses = MeasureColdSeekMisses(builtImage, "TSeek", "IX_Dup", SeekOperator.Greater, new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 10)), out long greaterLandingG);
        long gteMisses = MeasureColdSeekMisses(builtImage, "TSeek", "IX_Dup", SeekOperator.GreaterOrEqual, new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 20)), out long gteLandingG);
        Assert.Equal(20L, greaterLandingG);
        Assert.Equal(20L, gteLandingG);
        Assert.True(greaterMisses <= gteMisses, $"Expected single-descent Seek(Greater, 10) misses ({greaterMisses}) <= Seek(>=, 20) misses ({gteMisses})");
    }

    private static long MeasureColdSeekMisses(byte[] image, string tableName, string indexName, SeekOperator op, SeekKey key, out long landedG)
    {
        using var s = new TestSession((byte[])image.Clone());
        CatalogSnapshot cat = s.OpenCatalog();
        TableDefinition def = s.DecodeTable(cat.LocalTables(D).Single(e => e.Name == tableName));
        using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, (PrivateOverlay?)null), D, def, s.Pages, 0, out _)!;
        Assert.Equal(IndexRefusal.None, cur.SetIndex(indexName));

        long missesBefore = s.Cache.Counters.Misses;
        Assert.Equal(IndexRefusal.None, cur.Seek(op, [key], out bool found));
        Assert.True(found);
        long missesAfterSeek = s.Cache.Counters.Misses;
        FieldResult gFr = cur.Read(def.Columns[1]);
        Assert.Null(gFr.Failure);
        landedG = gFr.Value.Integer;
        return missesAfterSeek - missesBefore;
    }

    private static MutationOpen CloseSession(TestSession s)
    {
        if (!s.Workspace.NeedsCloseCommit(s.Cache))
        {
            return MutationOpen.None;
        }
        (MutationOpen open, string? detail) = s.Workspace.PublishCloseCommit(s.Cache);
        Assert.Null(detail);
        s.SyncPages();
        return open;
    }

    private static int CompareNullableAsc(int? a, int? b) =>
        (a, b) switch
        {
            (null, null) => 0,
            (null, _) => -1,
            (_, null) => 1,
            ({ } av, { } bv) => av.CompareTo(bv),
        };

    private static int CompareNullableDesc(int? a, int? b) =>
        (a, b) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            ({ } av, { } bv) => bv.CompareTo(av),
        };

    private static int FindReference<TEntry, TTarget>(
        List<TEntry> ordered,
        TTarget target,
        SeekOperator op,
        Func<TEntry, TTarget, int> cmp)
    {
        switch (op)
        {
            case SeekOperator.Equal:
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (cmp(ordered[i], target) == 0)
                    {
                        return i;
                    }
                }
                return -1;
            case SeekOperator.GreaterOrEqual:
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (cmp(ordered[i], target) >= 0)
                    {
                        return i;
                    }
                }
                return -1;
            case SeekOperator.Greater:
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (cmp(ordered[i], target) > 0)
                    {
                        return i;
                    }
                }
                return -1;
            case SeekOperator.LessOrEqual:
                // ACE <= lands on the FIRST entry of an equal group if matched, else the last entry strictly less.
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (cmp(ordered[i], target) == 0)
                    {
                        return i;
                    }
                }
                for (int i = ordered.Count - 1; i >= 0; i--)
                {
                    if (cmp(ordered[i], target) < 0)
                    {
                        return i;
                    }
                }
                return -1;
            case SeekOperator.Less:
                for (int i = ordered.Count - 1; i >= 0; i--)
                {
                    if (cmp(ordered[i], target) < 0)
                    {
                        return i;
                    }
                }
                return -1;
            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static Dictionary<string, byte[]> ReadSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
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

    private static string RepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (cur is not null && !File.Exists(Path.Combine(cur, "CalcDb.slnx")))
        {
            cur = Path.GetDirectoryName(cur);
        }
        return cur ?? throw new InvalidOperationException("CalcDb.slnx not found.");
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class SimpleTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure) { failure = null; return file; }
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image)
        {
            File = new MemoryDatabaseFile([.. image], D.PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 512);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = new SimpleTarget(File),
                Scheduler = new ImmediateScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public CatalogSnapshot OpenCatalog() =>
            CatalogBootstrap.Open(Cache, D, Math.Max(Pages, File.PageCount), out CatalogFailure? fail, readProperties: true)
            ?? throw new InvalidOperationException($"Catalog open failed: {fail}");

        public SchemaWriter OpenWriter() =>
            new(Cache, D, OpenCatalog(), Math.Max(Pages, File.PageCount), new TextSortOrder(0x0409, 0, 1));

        public void SyncPages()
        {
            Cache.NoteExtent(File.PageCount);
            Pages = File.PageCount;
        }

        public TableDefinition DecodeTable(CatalogEntry entry)
        {
            var source = new PageSource(Cache, (PrivateOverlay?)null);
            uint tdefPage = (uint)entry.Id;
            TableDefSegmentView seg = TableDefSegmentView.Open(
                tdefPage,
                p =>
                {
                    using PagePin? pin = source.Pin(p).Pin;
                    return pin is null ? null : pin.Bytes.ToArray();
                },
                D,
                16,
                out string? segFail) ?? throw new InvalidOperationException($"TDEF open failed: {segFail}");
            return TableDefDecoder.Decode(seg, tdefPage, D, out string? decFail)
                ?? throw new InvalidOperationException($"TDEF decode failed: {decFail}");
        }

        public void Dispose() => Workspace.Dispose();
    }
}
