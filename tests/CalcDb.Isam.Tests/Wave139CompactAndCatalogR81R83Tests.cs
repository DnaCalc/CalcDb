using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 139 Track 1 ISAM, Catalog, and Compactor parity tests:
/// <list type="bullet">
/// <item><c>R-REBUILD-1</c>, <c>II-06</c>: <see cref="DatabaseCompactor"/> compacts ACCDB tables with dropped/altered
/// columns (<c>Columns.Count != MaxColumns</c>), Memo LVALs, and secondary indexes, matching ACE 16 structurally on
/// <c>evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb</c> (<c>2c3936be79.a1</c>) and preserving
/// honest <c>NotModelled.CompactDroppedColumns</c> boundaries for unrecorded Jet 4 MDB, complex/calculated,
/// relationship, and MR2 LvProp cases.</item>
/// <item><c>R-CALC-1</c>, <c>R-CAT-1</c>: attached DAO <c>Fields.Append</c> of calculated <c>Memo</c> writes
/// <c>TypeCode=0x0A</c> (<c>NativeTypes.Text</c>), <c>Flags=0x02</c>, <c>ExtendedFlags=0xC0</c>, <c>Length=0</c>,
/// <c>ResultType=0x0C</c> plus trailing LVAL column maps, matching ACE 16 on
/// <c>evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb</c> (<c>0ed0144840.a1</c> page 42).</item>
/// <item><c>R-CALC-1</c>: Wave 137 Track 1 follow-ups — <c>SchemaWriter.ValidateCalculatedFields</c> binds draft
/// calculated <c>YesNo</c>/<c>Decimal</c> columns using <c>NativeTypeOf(f.Type)</c>, and
/// <c>SchemaWriter.ValidateAddedCalculatedField</c> detects circular dependencies when a newly appended calculated
/// column reuses a renamed column name still referenced by an existing calculated column.</item>
/// </list>
/// </summary>
public sealed class Wave139CompactAndCatalogR81R83Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void CompactDatabase_dropped_and_altered_columns_matches_2c3936be79_structurally_and_supports_seek()
    {
        // evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb (2c3936be79.a1):
        // Slots table had DROP COLUMN B, ADD COLUMN D, ALTER COLUMN A TEXT(40) (src MaxColumns=7, VariableColumns=4,
        // Columns=5) plus Memo LVAL M and secondary index ix_slots_c on C.
        (byte[] srcBytes, byte[] aceDstBytes) = LoadTwoImageReads(
            "evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb/r-q83-ready-gate.compact-dropped-and-altered-columns-accdb.2c3936be79.a1.json");

        ulong dstDateBits = ReadCreationDateBits(aceDstBytes);
        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceDstBytes, result.Image!, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"Expected structural Match against 2c3936be79.a1 compacted output; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);

        // Verify exact compacted Slots TableDef layout (MaxColumns=5, VariableColumns=3, PhysicalNumber=0..4, ColumnId=0..4).
        NativeImageReport report = verdict.CandidateReport!;
        InspectedTable slots = Assert.Single(report.UserTables);
        Assert.Equal("Slots", slots.Entry.Name);
        Assert.Equal(5, slots.Definition.Columns.Count);
        Assert.Equal(5, slots.Definition.MaxColumns);
        Assert.Equal(3, slots.Definition.VariableColumns);

        AssertColumn(slots.Definition.Columns[0], "Id", NativeTypes.Long, phys: 0, varIdx: 0, colId: 0, fixedOff: 0, len: 4);
        AssertColumn(slots.Definition.Columns[1], "A", NativeTypes.Text, phys: 1, varIdx: 0, colId: 1, fixedOff: 0, len: 80);
        AssertColumn(slots.Definition.Columns[2], "C", NativeTypes.Double, phys: 2, varIdx: 1, colId: 2, fixedOff: 4, len: 8);
        AssertColumn(slots.Definition.Columns[3], "M", NativeTypes.Memo, phys: 3, varIdx: 1, colId: 3, fixedOff: 0, len: 0);
        AssertColumn(slots.Definition.Columns[4], "D", NativeTypes.Text, phys: 4, varIdx: 2, colId: 4, fixedOff: 0, len: 60);

        var lvalMap = Assert.Single(slots.Definition.LongValueMaps);
        Assert.Equal((ushort)3, lvalMap.PhysicalNumber);

        LogicalIndex ixC = slots.Definition.LogicalIndexes.Single(static l => l.Name == "ix_slots_c");
        LogicalIndex ixPk = slots.Definition.LogicalIndexes.Single(static l => l.Name == "pk");
        Assert.Equal([2], slots.Definition.PhysicalOf(ixC)!.Columns.Select(static c => c.PhysicalNumber));
        Assert.Equal([0], slots.Definition.PhysicalOf(ixPk)!.Columns.Select(static c => c.PhysicalNumber));

        // Verify secondary index Seek on ix_slots_c matching 2c3936be79.a1 calls 43-55 (2.5 -> Id=2, 3.5 -> Id=3, 9.5 -> NoMatch).
        using var file = new MemoryDatabaseFile(result.Image!, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        TableDefinition def = slots.Definition;
        TableCursor cursor = TableCursor.Open(cache, D, def, file.PageCount, 1, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        Assert.Equal(IndexRefusal.None, cursor.SetIndex("ix_slots_c"));

        AssertSeekResult(cursor, def, 2.5, expectedId: 2, expectedA: "two", expectedM: null, expectedD: "added_2");
        AssertSeekResult(cursor, def, 3.5, expectedId: 3, expectedA: "three-longer-than-twenty-chars", expectedM: "memo-three", expectedD: "added_3");
        AssertSeekNoMatch(cursor, 9.5);
    }

    [Fact]
    public void CompactDatabase_dropped_columns_refuses_unrecorded_mdb_lvprop_fk_and_calc_neighbors()
    {
        // 1. Jet 4 MDB with dropped column -> NotModelled.CompactDroppedColumns.
        byte[] mdbBase = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        byte[] mdbWithDrop = RunSchema(mdbBase, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long), new NewField("DropMe", NewFieldType.Long), new NewField("Keep", NewFieldType.Text, 20)],
                SchemaRoute.Sql), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, _) => w.AlterDropColumn(ws, new AlterDropColumnRequest("T", "DropMe", SchemaRoute.Sql), FixedDateBits));
        });
        CompactResult mdbRes = DatabaseCompactor.Compact(mdbWithDrop, new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits), D);
        Assert.False(mdbRes.Succeeded);
        Assert.Equal("NotModelled.CompactDroppedColumns", mdbRes.NotModelledTag);

        // 2. ACCDB -> Jet 4 MDB with dropped column -> NotModelled.CompactDroppedColumns.
        byte[] accdbBase = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        byte[] accdbPlainDrop = RunSchema(accdbBase, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long), new NewField("DropMe", NewFieldType.Long), new NewField("Keep", NewFieldType.Text, 20)],
                SchemaRoute.Sql), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, _) => w.AlterDropColumn(ws, new AlterDropColumnRequest("T", "DropMe", SchemaRoute.Sql), FixedDateBits));
        });
        CompactResult accdbToMdb = DatabaseCompactor.Compact(accdbPlainDrop, new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits), D);
        Assert.False(accdbToMdb.Succeeded);
        Assert.Equal("NotModelled.CompactDroppedColumns", accdbToMdb.NotModelledTag);

        // 3. ACCDB table with dropped column AND live-column MR2 LvProp (NOT NULL on kept Id) now compacts cleanly
        //    (evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb 3786ef449a.a1 DropPropT).
        byte[] accdbLvPropDrop = RunSchema(accdbBase, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long, Required: true), new NewField("DropMe", NewFieldType.Long), new NewField("Keep", NewFieldType.Text, 20)],
                SchemaRoute.Sql), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, _) => w.AlterDropColumn(ws, new AlterDropColumnRequest("T", "DropMe", SchemaRoute.Sql), FixedDateBits));
        });
        CompactResult lvPropRes = DatabaseCompactor.Compact(accdbLvPropDrop, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(lvPropRes.Succeeded, $"{lvPropRes.FailureKind} {lvPropRes.NotModelledTag} {lvPropRes.Detail}");
        Assert.Empty(Inspector.Inspect(lvPropRes.Image!, D).Problems);

        // 3b. ACCDB table with dropped column AND a stale ColumnValues MR2 LvProp map naming a non-live column
        //     stays refused as NotModelled.CompactDroppedColumns (only live-column ColumnValues and ObjectValues
        //     are recorded in 3786ef449a.a1 DropPropT / b99afe390d.a1).
        byte[] accdbStaleLvPropDrop = (byte[])accdbLvPropDrop.Clone();
        {
            using var staleFile = new MemoryDatabaseFile(accdbStaleLvPropDrop, D.PageSize);
            var staleCache = new PageCache(staleFile, staleFile.Incarnation, D.PageSize, 64);
            CatalogSnapshot staleCat = CatalogBootstrap.Open(staleCache, D, staleFile.PageCount, out _, readProperties: true)!;
            CatalogEntry tEntry = staleCat.Entries.Single(e => e.Name == "T");
            Assert.NotNull(tEntry.Properties);
            int blobOffset = accdbStaleLvPropDrop.AsSpan().IndexOf(tEntry.Properties);
            Assert.True(blobOffset > 0);
            byte[] idUtf16 = System.Text.Encoding.Unicode.GetBytes("Id");
            byte[] staleUtf16 = System.Text.Encoding.Unicode.GetBytes("Zz");
            int nameRel = accdbStaleLvPropDrop.AsSpan(blobOffset, tEntry.Properties.Length).IndexOf(idUtf16);
            Assert.True(nameRel >= 0);
            staleUtf16.CopyTo(accdbStaleLvPropDrop.AsSpan(blobOffset + nameRel, staleUtf16.Length));
        }
        Assert.Empty(Inspector.Inspect(accdbStaleLvPropDrop, D).Problems);
        CompactResult staleLvPropRes = DatabaseCompactor.Compact(accdbStaleLvPropDrop, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.False(staleLvPropRes.Succeeded);
        Assert.Equal("NotModelled.CompactDroppedColumns", staleLvPropRes.NotModelledTag);

        // 4. ACCDB table with dropped column AND FK relationship now compacts cleanly (3786ef449a.a1 DropPropT).
        byte[] accdbFkDrop = RunSchema(accdbBase, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "P",
                [new NewField("Pid", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_P", ["Pid"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "C",
                [new NewField("Cid", NewFieldType.Long), new NewField("Pid", NewFieldType.Long), new NewField("DropMe", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_C", ["Cid"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_C_P", ["Pid"], "P", ["Pid"])), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, _) => w.AlterDropColumn(ws, new AlterDropColumnRequest("C", "DropMe", SchemaRoute.Sql), FixedDateBits));
        });
        CompactResult fkRes = DatabaseCompactor.Compact(accdbFkDrop, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(fkRes.Succeeded, $"{fkRes.FailureKind} {fkRes.NotModelledTag} {fkRes.Detail}");
        Assert.Empty(Inspector.Inspect(fkRes.Image!, D).Problems);

        // 5. ACCDB table with dropped column AND calculated column: attached calculated Fields.Append upgrades
        //    page 0 offset 0x14 to Ace2010 (0x03; evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb
        //    b99afe390d.a1 call 15), so compacting Ace2010 with a remaining calculated column refuses NotModelled.CompactSourceFormat.
        byte[] accdbCalcCreated = RunSchema(accdbBase, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "T",
                [new NewField("Id", NewFieldType.Long), new NewField("A", NewFieldType.Long), new NewField("DropMe", NewFieldType.Long)],
                SchemaRoute.Sql), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "T",
                new NewField("CalcA", NewFieldType.Long, Expression: "[A] * 2"),
                SchemaRoute.Dao,
                RuleBinder: b), FixedDateBits));
        });
        byte[] accdbCalcDrop = RunSchema(accdbCalcCreated, s =>
        {
            s.Exec((w, ws, _) => w.AlterDropColumn(ws, new AlterDropColumnRequest("T", "DropMe", SchemaRoute.Sql), FixedDateBits));
        });
        CompactResult calcRes = DatabaseCompactor.Compact(accdbCalcDrop, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.False(calcRes.Succeeded);
        Assert.Equal("NotModelled.CompactSourceFormat", calcRes.NotModelledTag);
    }

    [Fact]
    public void Attached_calculated_memo_writes_typecode_10_matching_0ed0144840_structurally()
    {
        // evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb (0ed0144840.a1 after-writes page 42):
        // People.AllNames (ord 4) and People.Summary (ord 5) appended via attached DAO Fields.Append with Type=Memo (12)
        // must write TypeCode=10 (NativeTypes.Text), Flags=0x02, ExtendedFlags=0xC0, Length=0, CalculatedResultType=12,
        // and trailing LVAL column maps — eliminating the CP40 SchemaColumnMismatch finding against ACE 16.
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(
            RepoRoot(),
            "evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb/r-q81-ready-gate.chained-calc-column-and-zero-len-ole-accdb.0ed0144840.a1.json"));
        HandleEvent[] reads = [.. record.Capture!.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.NotEmpty(reads);
        byte[] aceImage = Convert.FromHexString(reads[0].Bytes!);
        ulong aceCreated = ReadCreationDateBits(aceImage);

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, aceCreated), D);
        byte[] candidateImage = RunSchema(empty, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "People",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("FirstName", NewFieldType.Text, 30),
                    new NewField("LastName", NewFieldType.Text, 30),
                ],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_People", ["ID"], PrimaryKey: true)]), aceCreated, aceCreated));

            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "People",
                new NewField("LastFirst", NewFieldType.Text, 100, Expression: "[LastName] & ', ' & [FirstName]"),
                SchemaRoute.Dao,
                RuleBinder: b), aceCreated));
            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "People",
                new NewField("AllNames", NewFieldType.Memo, Expression: "[LastName] & ', ' & [FirstName] & '=' & [LastFirst]"),
                SchemaRoute.Dao,
                RuleBinder: b), aceCreated));
            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "People",
                new NewField("Summary", NewFieldType.Memo, Expression: "'Summary: ' & [AllNames]"),
                SchemaRoute.Dao,
                RuleBinder: b), aceCreated));

            // Call 23: self-referencing BadSelf fails 3866.
            SchemaOutcome badSelf = s.Run((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "People",
                new NewField("BadSelf", NewFieldType.Text, 50, Expression: "[BadSelf] & 'x'"),
                SchemaRoute.Dao,
                RuleBinder: b), aceCreated));
            Assert.False(badSelf.Succeeded);
            Assert.Equal(3866, badSelf.Refused?.Error);
        });

        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceImage, D);
        NativeImageReport ourReport = NativeImageInspector.VerifyStandalone(candidateImage, D);
        InspectedTable acePeople = aceReport.UserTables.Single(static t => t.Entry.Name == "People");
        InspectedTable ourPeople = ourReport.UserTables.Single(static t => t.Entry.Name == "People");

        Assert.Equal(acePeople.Definition.Columns.Count, ourPeople.Definition.Columns.Count);
        for (int i = 0; i < acePeople.Definition.Columns.Count; i++)
        {
            ColumnDescriptor expected = acePeople.Definition.Columns[i];
            ColumnDescriptor actual = ourPeople.Definition.Columns[i];
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.TypeCode, actual.TypeCode);
            Assert.Equal(expected.Flags, actual.Flags);
            Assert.Equal(expected.ExtendedFlags, actual.ExtendedFlags);
            Assert.Equal(expected.Length, actual.Length);
            Assert.Equal(expected.CalculatedResultType, actual.CalculatedResultType);
            Assert.Equal(expected.PhysicalNumber, actual.PhysicalNumber);
            Assert.Equal(expected.VariableIndex, actual.VariableIndex);
        }

        Assert.Equal(NativeTypes.Text, ourPeople.Definition.Columns[4].TypeCode);
        Assert.Equal(NativeTypes.Memo, ourPeople.Definition.Columns[4].CalculatedResultType);
        Assert.Equal(0, ourPeople.Definition.Columns[4].Length);
        Assert.Equal(NativeTypes.Text, ourPeople.Definition.Columns[5].TypeCode);
        Assert.Equal(NativeTypes.Memo, ourPeople.Definition.Columns[5].CalculatedResultType);
        Assert.Equal(0, ourPeople.Definition.Columns[5].Length);
        Assert.Equal(2, ourPeople.Definition.LongValueMaps.Count);
        Assert.Equal([(ushort)4, (ushort)5], ourPeople.Definition.LongValueMaps.Select(static m => m.PhysicalNumber));
    }

    [Fact]
    public void SchemaWriter_calc_followups_validate_draft_yesno_decimal_result_types_and_detect_reused_name_cycle()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);

        // Follow-up (a): ValidateCalculatedFields sets CalculatedResultType from NativeTypeOf(f.Type) for draft
        // calculated YesNo / Decimal columns chained into a subsequent calculated column.
        byte[] afterDraft = RunSchema(empty, s =>
        {
            s.Exec((w, ws, b) => w.CreateTable(ws, new CreateTableRequest(
                "DraftCalc",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("A", NewFieldType.Long),
                    new NewField("Flag", NewFieldType.YesNo, Expression: "[A] > 0"),
                    new NewField("DecVal", NewFieldType.Decimal, Expression: "[A] / 2"),
                    new NewField("Chained", NewFieldType.Text, 50, Expression: "IIf([Flag], [DecVal] & '', 'no')"),
                ],
                SchemaRoute.Dao,
                RuleBinder: b), FixedDateBits, FixedDateBits));
        });
        NativeImageReport draftReport = NativeImageInspector.VerifyStandalone(afterDraft, D);
        InspectedTable draftTbl = Assert.Single(draftReport.UserTables);
        Assert.Equal(NativeTypes.Boolean, draftTbl.Definition.Columns[2].CalculatedResultType);
        Assert.Equal(NativeTypes.Numeric, draftTbl.Definition.Columns[3].CalculatedResultType);

        // Follow-up (b): ValidateAddedCalculatedField detects a circular dependency when a newly appended calculated
        // column reuses a renamed column name still referenced by an existing calculated column (A -> A2, then add A = [C] + 1).
        RunSchema(empty, s =>
        {
            s.Exec((w, ws, _) => w.CreateTable(ws, new CreateTableRequest(
                "CycleT",
                [new NewField("ID", NewFieldType.Counter), new NewField("A", NewFieldType.Long)],
                SchemaRoute.Sql), FixedDateBits, FixedDateBits));
            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "CycleT",
                new NewField("C", NewFieldType.Long, Expression: "[A] + 1"),
                SchemaRoute.Dao,
                RuleBinder: b), FixedDateBits));
            s.Exec((w, ws, _) => w.RenameColumn(ws, new RenameColumnRequest("CycleT", "A", "A2", SchemaRoute.Dao), FixedDateBits));

            // Now C still has Expression="[A] + 1" in MSysObjects.LvProp. Appending calculated A="[C] + 1" creates A -> C -> A!
            SchemaOutcome cycleOut = s.Run((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "CycleT",
                new NewField("A", NewFieldType.Long, Expression: "[C] + 1"),
                SchemaRoute.Dao,
                RuleBinder: b), FixedDateBits));
            Assert.False(cycleOut.Succeeded);
            Assert.Null(cycleOut.Refused?.Error);
            Assert.Contains("NotModelled.CircularCalculatedColumn", cycleOut.Refused?.NotWritten ?? "", StringComparison.Ordinal);

            // Acyclic reuse of name A referencing [A2] (no cycle through C) is still admitted cleanly.
            s.Exec((w, ws, b) => w.AddField(ws, new AddFieldRequest(
                "CycleT",
                new NewField("A", NewFieldType.Long, Expression: "[A2] * 3"),
                SchemaRoute.Dao,
                RuleBinder: b), FixedDateBits));
        });
    }

    private static void AssertSeekResult(
        TableCursor cursor,
        TableDefinition def,
        double key,
        int expectedId,
        string expectedA,
        string? expectedM,
        string expectedD)
    {
        SeekKey[] seekKeys = [new SeekKey(new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.DoubleToUInt64Bits(key)))];
        Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, seekKeys, out bool found));
        Assert.True(found);

        Assert.Equal(expectedId, cursor.Read(def.Columns[0]).Value.Integer);
        Assert.Equal(expectedA, cursor.Read(def.Columns[1]).Value.Text);
        Assert.Equal(key, BitConverter.UInt64BitsToDouble(cursor.Read(def.Columns[2]).Value.Bits));
        NativeValue mVal = cursor.Read(def.Columns[3]).Value;
        if (expectedM is null)
        {
            Assert.Equal(NativeKind.Null, mVal.Kind);
        }
        else
        {
            Assert.Equal(expectedM, mVal.Text);
        }
        Assert.Equal(expectedD, cursor.Read(def.Columns[4]).Value.Text);
    }

    private static void AssertSeekNoMatch(TableCursor cursor, double key)
    {
        SeekKey[] seekKeys = [new SeekKey(new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.DoubleToUInt64Bits(key)))];
        Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, seekKeys, out bool found));
        Assert.False(found);
    }

    private sealed class SchemaSession(MemoryDatabaseFile file, PageCache cache, TextSortOrder sortOrder, TransactionCoordinator ws, ExpressionRuleBinder binder)
    {
        public SchemaOutcome Run(Func<SchemaWriter, TransactionCoordinator, ExpressionRuleBinder, SchemaOutcome> op)
        {
            CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
            var writer = new SchemaWriter(cache, D, catalog, file.PageCount, sortOrder);
            return op(writer, ws, binder);
        }

        public void Exec(Func<SchemaWriter, TransactionCoordinator, ExpressionRuleBinder, SchemaOutcome> op)
        {
            SchemaOutcome outcome = Run(op);
            Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Refused?.Message ?? outcome.Accepted.Detail ?? $"ACE {outcome.Refused?.Error}");
        }
    }

    private static byte[] RunSchema(byte[] image, Action<SchemaSession> action)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        DatabaseHeader header = DatabaseHeader.Decode(image.AsSpan(0, D.PageSize), D);
        var context = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        var binder = new ExpressionRuleBinder(context);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new TestPublicationTarget(file) };
        var session = new SchemaSession(file, cache, header.SortOrder, ws, binder);
        action(session);
        (MutationOpen closeOpen, string? closeDetail) = ws.PublishCloseCommit(cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        return file.Snapshot();
    }

    private static (byte[] Src, byte[] Dst) LoadTwoImageReads(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativePath));
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, reads.Length);
        return (Convert.FromHexString(reads[0].Bytes!), Convert.FromHexString(reads[1].Bytes!));
    }

    private static ulong ReadCreationDateBits(byte[] image)
    {
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    private static void AssertColumn(
        ColumnDescriptor c,
        string name,
        byte typeCode,
        int phys,
        int varIdx,
        int colId,
        int fixedOff,
        int len)
    {
        Assert.Equal(name, c.Name);
        Assert.Equal(typeCode, c.TypeCode);
        Assert.Equal(phys, c.PhysicalNumber);
        Assert.Equal(varIdx, c.VariableIndex);
        Assert.Equal(colId, c.ColumnId);
        Assert.Equal(fixedOff, c.FixedOffset);
        Assert.Equal(len, c.Length);
    }

    private sealed class TestPublicationTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root containing CalcDb.slnx not found.");
    }
}
