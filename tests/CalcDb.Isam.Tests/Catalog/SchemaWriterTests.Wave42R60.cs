using System.Text;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    [Fact]
    public void R_q60_ddl_fk_2col_mdb_writes_ACE_pages_and_enforces_match_full()
    {
        const string card = "r-q60-ready-gate";
        const string question = "ddl-fk-2col-mdb";
        byte[] pg0 = Kept.ReadHandle(question, "pg0", card);
        byte[] pg1 = Kept.ReadHandle(question, "pg1", card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", card);
        byte[] pg3 = Kept.ReadHandle(question, "pg3", card);

        (ulong p2Create, ulong p2Update) = AceDates(pg1, "P2");
        (ulong uCreate, ulong uUpdate) = AceDates(pg2, "U");
        (_, ulong uRelUpdate) = AceDates(pg3, "U");
        ulong relCreate;
        using (var pg3File = new MemoryDatabaseFile(pg3, D.PageSize))
        {
            var pg3Cache = new PageCache(pg3File, pg3File.Incarnation, D.PageSize, 64);
            CatalogSnapshot pg3Cat = CatalogBootstrap.Open(pg3Cache, D, pg3File.PageCount, out _)!;
            relCreate = pg3Cat.Entries.Single(e => e.Name == "FK_U_P2").DateCreateBits!.Value;
        }

        using var s = new Session(pg0);
        s.Create(
            new CreateTableRequest(
                "P2",
                [Long("K1"), Long("K2")],
                SchemaRoute.Sql,
                [new NewIndex("PK_P2", ["K1", "K2"], PrimaryKey: true)]),
            p2Create,
            p2Update);
        s.Create(
            new CreateTableRequest(
                "U",
                [Long("ID"), Long("K1"), Long("K2")],
                SchemaRoute.Sql,
                [new NewIndex("PK_U", ["ID"], PrimaryKey: true)]),
            uCreate,
            uUpdate);
        SchemaOutcome fkOut = s.Writer().AddForeignKey(
            s.Workspace,
            new AddForeignKeyRequest(
                "U",
                new NewForeignKey("FK_U_P2", ["K1", "K2"], "P2", ["K1", "K2"]),
                SchemaRoute.Sql),
            relCreate,
            uRelUpdate);
        Assert.True(fkOut.Succeeded, fkOut.Refused?.NotWritten ?? fkOut.Accepted.Detail);
        s.SyncExtent();

        byte[] actualAfterFk = s.File.Snapshot();
        // ACE sampled DateUpdate for parent P2 1 ULP after FK_U_P2/U; verify <1ms clock delta and normalize that 8-byte span.
        byte[] expectedAfterFk = pg3.ToArray();
        (_, ulong aceP2RelUpdate) = AceDates(pg3, "P2");
        (_, ulong actualP2RelUpdate) = AceDates(actualAfterFk, "P2");
        TimeSpan p2ClockDelta = DateTime.FromOADate(BitConverter.UInt64BitsToDouble(aceP2RelUpdate))
            - DateTime.FromOADate(BitConverter.UInt64BitsToDouble(actualP2RelUpdate));
        Assert.True(Math.Abs(p2ClockDelta.TotalMilliseconds) < 1.0);
        Buffer.BlockCopy(BitConverter.GetBytes(actualP2RelUpdate), 0, expectedAfterFk, (17 * D.PageSize) + 3383, 8);
        Assert.Equal(expectedAfterFk, actualAfterFk);

        // Verify EditFrame runtime MATCH FULL enforcement against (1, 1) in P2:
        // (1, 1) -> admitted, (1, 2) -> 3201, (1, NULL) -> 3201, (NULL, NULL) -> admitted.
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        TableDefinition p2Def = OpenTableDef(s, "P2");
        TableDefinition uDef = OpenTableDef(s, "U");

        using (var p2Sem = MutationSemantics.Compile("P2", p2Def, null, NoTestRules.Instance, D.IndexDescriptor))
        {
            var p2Ctx = new TableEditContext(p2Sem, new StoredUniqueProbe(s.Cache, D, p2Def, s.Pages), 7177, footprints: new TableFootprints(s.Cache, D, p2Def, s.Pages));
            using TableCursor p2Cursor = TableCursor.Open(s.Cache, D, p2Def, s.Pages, 1, out _)!;
            var p2Frame = new EditFrame(p2Ctx, p2Cursor, s.Workspace);
            Assert.True(p2Frame.AddNew().Succeeded);
            Assert.True(p2Frame.Assign(p2Def.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
            Assert.True(p2Frame.Assign(p2Def.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
            UpdateOutcome p2Ins = p2Frame.Update();
            Assert.True(p2Ins.Succeeded, $"{p2Ins.Error} {p2Ins.Open} {p2Ins.Detail}");
            s.SyncExtent();
        }

        IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(s.Cache, D, cat, s.Pages, out string? relFail)!;
        Assert.Null(relFail);
        using var uSem = MutationSemantics.Compile("U", uDef, null, NoTestRules.Instance, D.IndexDescriptor);
        TableEditContext? ResolveContext(string tableName)
        {
            if (string.Equals(tableName, "P2", StringComparison.OrdinalIgnoreCase))
            {
                var pSem = MutationSemantics.Compile("P2", p2Def, null, NoTestRules.Instance, D.IndexDescriptor);
                return new TableEditContext(pSem, new StoredUniqueProbe(s.Cache, D, p2Def, s.Pages), 7177, footprints: new TableFootprints(s.Cache, D, p2Def, s.Pages));
            }
            if (string.Equals(tableName, "U", StringComparison.OrdinalIgnoreCase))
            {
                return new TableEditContext(uSem, new StoredUniqueProbe(s.Cache, D, uDef, s.Pages), 7177, footprints: new TableFootprints(s.Cache, D, uDef, s.Pages));
            }
            return null;
        }
        var relCtx = new CatalogRelationshipContext(s.Cache, D, rels, s.Pages, ResolveContext);
        IRelationshipProbe uProbe = relCtx.ForTable("U", uDef)!;
        Assert.NotNull(uProbe);
        var uCtx = new TableEditContext(uSem, new StoredUniqueProbe(s.Cache, D, uDef, s.Pages), 7177, hasRelationships: true, new TableFootprints(s.Cache, D, uDef, s.Pages), uProbe);
        using TableCursor uCursor = TableCursor.Open(s.Cache, D, uDef, s.Pages, 1, out _)!;
        var uFrame = new EditFrame(uCtx, uCursor, s.Workspace);

        // (1, 1, 1) -> admitted.
        Assert.True(uFrame.AddNew().Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[2], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        UpdateOutcome okValid = uFrame.Update();
        Assert.True(okValid.Succeeded, $"{okValid.Error} {okValid.Open} {okValid.Detail}");
        s.SyncExtent();

        // (2, 1, 2) -> 3201 (RelatedRecordRequired).
        Assert.True(uFrame.AddNew().Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[2], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }).Succeeded);
        UpdateOutcome orphan = uFrame.Update();
        Assert.False(orphan.Succeeded);
        Assert.Equal(MutationError.RelatedRecordRequired, orphan.Error!.Value.Number);
        uFrame.CancelUpdate();

        // (3, 1, NULL) -> 3201 (MATCH FULL rejects partial NULL in Jet 4 MDB).
        Assert.True(uFrame.AddNew().Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[1], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[2], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
        UpdateOutcome partialNull = uFrame.Update();
        Assert.False(partialNull.Succeeded);
        Assert.Equal(MutationError.RelatedRecordRequired, partialNull.Error!.Value.Number);
        uFrame.CancelUpdate();

        // (4, NULL, NULL) -> admitted (all-NULL tuple bypasses FK enforcement in Jet 4 MDB).
        Assert.True(uFrame.AddNew().Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 4 }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[1], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
        Assert.True(uFrame.Assign(uDef.Columns[2], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
        UpdateOutcome allNull = uFrame.Update();
        Assert.True(allNull.Succeeded, $"{allNull.Error} {allNull.Open} {allNull.Detail}");
    }

    [Fact]
    public void R_q60_querydef_delete_shared_lvprop_accdb_matches_ace_byte_exact()
    {
        const string card = "r-q60-ready-gate";
        const string question = "querydef-delete-shared-lvprop-accdb";
        byte[] pg1 = Kept.ReadHandle(question, "pg1", card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", card);
        byte[] pg3 = Kept.ReadHandle(question, "pg3", card);
        byte[] pg4 = Kept.ReadHandle(question, "pg4", card);
        byte[] pg5 = Kept.ReadHandle(question, "pg5", card);
        byte[] pg6 = Kept.ReadHandle(question, "pg6", card);
        byte[] pg7 = Kept.ReadHandle(question, "pg7", card);
        byte[] pg8 = Kept.ReadHandle(question, "pg8", card);
        byte[] pg9 = Kept.ReadHandle(question, "pg9", card);
        byte[] pg10 = Kept.ReadHandle(question, "pg10", card);

        using var s = new Session(pg1);

        // 1. Delete Q1 (slot 0 of shared MSysObjects.LvProp page 46, leaving Q2..QExpr).
        SchemaOutcome delQ1 = s.Writer().DeleteQueryDef(s.Workspace, "Q1", out _);
        Assert.True(delQ1.Succeeded, delQ1.Refused?.NotWritten ?? delQ1.Accepted.Detail);
        Assert.Equal(pg2, s.File.Snapshot());

        // 2. Delete QTxn inside BeginTrans -> 0 bytes written on disk, Rollback -> 0 bytes written.
        Assert.Null(s.Workspace.BeginTrans());
        SchemaOutcome delQTxnRb = s.Writer().DeleteQueryDef(s.Workspace, "QTxn", out _);
        Assert.True(delQTxnRb.Succeeded, delQTxnRb.Refused?.NotWritten ?? delQTxnRb.Accepted.Detail);
        Assert.Equal(pg3, s.File.Snapshot());
        Assert.True(s.Workspace.Rollback().Succeeded);
        Assert.Equal(pg4, s.File.Snapshot());

        // 3. Delete QTxn inside BeginTrans -> CommitTrans (deletes non-top slot 2 on page 46).
        Assert.Null(s.Workspace.BeginTrans());
        SchemaOutcome delQTxn = s.Writer().DeleteQueryDef(s.Workspace, "QTxn", out _);
        Assert.True(delQTxn.Succeeded, delQTxn.Refused?.NotWritten ?? delQTxn.Accepted.Detail);
        Assert.Equal(pg5, s.File.Snapshot());
        Assert.True(s.Workspace.CommitTrans().Succeeded);
        Assert.Equal(pg6, s.File.Snapshot());

        // 4. Delete QExpr1 (single-row Expression LVAL page 47 in MSysQueries).
        SchemaOutcome delQExpr1 = s.Writer().DeleteQueryDef(s.Workspace, "QExpr1", out _);
        Assert.True(delQExpr1.Succeeded, delQExpr1.Refused?.NotWritten ?? delQExpr1.Accepted.Detail);
        Assert.Equal(pg7, s.File.Snapshot());

        // 5. Delete QExpr (2-page chained Expression LVAL pages 48-49 in MSysQueries).
        SchemaOutcome delQExpr = s.Writer().DeleteQueryDef(s.Workspace, "QExpr", out _);
        Assert.True(delQExpr.Succeeded, delQExpr.Refused?.NotWritten ?? delQExpr.Accepted.Detail);
        Assert.Equal(pg8, s.File.Snapshot());

        // 6. Delete Q2 (last remaining slot on page 46 -> empties/releases page 46).
        SchemaOutcome delQ2 = s.Writer().DeleteQueryDef(s.Workspace, "Q2", out _);
        Assert.True(delQ2.Succeeded, delQ2.Refused?.NotWritten ?? delQ2.Accepted.Detail);
        Assert.Equal(pg9, s.File.Snapshot());

        // 7. Close -> releases deferred LVAL pages 46 and 47 back to page 1.
        s.Close();
        Assert.Equal(pg10, s.File.Snapshot());
    }

    [Fact]
    public void R_q60_dao_indexes_flags_and_nonindexable_accdb_matches_ace_byte_exact()
    {
        const string card = "r-q60-ready-gate";
        const string question = "dao-indexes-flags-and-nonindexable-accdb";
        byte[] pg1 = Kept.ReadHandle(question, "pg1", card);
        byte[] pg9 = Kept.ReadHandle(question, "pg9", card);
        byte[] pg10 = Kept.ReadHandle(question, "pg10", card);

        (_, ulong updTe) = AceDates(pg9, "TE");
        (_, ulong updTe2) = AceDates(pg9, "TE2");
        (_, ulong updTe3) = AceDates(pg9, "TE3");
        (_, ulong updTe4) = AceDates(pg9, "TE4");
        (_, ulong updTe5) = AceDates(pg9, "TE5");
        (_, ulong updTp) = AceDates(pg9, "TP");

        using var s = new Session(pg1);

        // TE: IX_Prim, IX_Prim2 (3283), IX_Zero (3264), IX_UniqIgn, IX_UniqReq, IX_Req, IX_Ign, IX_Ign (3284), IX_DaoMemo, IX_DaoOle (3409).
        s.CreateIndex(new("TE", new("IX_Prim", ["K"], PrimaryKey: true, Unique: true), SchemaRoute.Dao), updTe);
        SchemaOutcome prim2 = s.Writer().CreateIndex(s.Workspace, new("TE", new("IX_Prim2", ["N"], PrimaryKey: true), SchemaRoute.Dao), updTe);
        Assert.Equal(3283, prim2.Refused?.Error);
        SchemaOutcome zero = s.Writer().CreateIndex(s.Workspace, new("TE", new("IX_Zero", [], PrimaryKey: false), SchemaRoute.Dao), updTe);
        Assert.Equal(3264, zero.Refused?.Error);
        s.CreateIndex(new("TE", new("IX_UniqIgn", ["N"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao), updTe);
        s.CreateIndex(new("TE", new("IX_UniqReq", ["K", "N"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Dao), updTe);
        s.CreateIndex(new("TE", new("IX_Req", ["K"], PrimaryKey: false, DisallowNull: true), SchemaRoute.Dao), updTe);
        s.CreateIndex(new("TE", new("IX_Ign", ["N"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Dao), updTe);
        SchemaOutcome dupIgn = s.Writer().CreateIndex(s.Workspace, new("TE", new("IX_Ign", ["K"], PrimaryKey: false), SchemaRoute.Dao), updTe);
        Assert.Equal(3284, dupIgn.Refused?.Error);
        s.CreateIndex(new("TE", new("IX_DaoMemo", ["M"], PrimaryKey: false), SchemaRoute.Dao), updTe);
        SchemaOutcome daoOle = s.Writer().CreateIndex(s.Workspace, new("TE", new("IX_DaoOle", ["O"], PrimaryKey: false), SchemaRoute.Dao), updTe);
        Assert.Equal(3409, daoOle.Refused?.Error);

        // TE2..TE5: Primary alone (0x89/0x01), Primary+IgnoreNulls (coerced to 0x8B/0x00), Req+Ign (0x8A/0x00), Uniq+Req+Ign (0x8B/0x00).
        s.CreateIndex(new("TE2", new("IX_PrimAlone", ["K", "N"], PrimaryKey: true), SchemaRoute.Dao), updTe2);
        s.CreateIndex(new("TE3", new("IX_PrimIgn", ["K"], PrimaryKey: true, IgnoreNull: true), SchemaRoute.Dao), updTe3);
        s.CreateIndex(new("TE4", new("IX_ReqIgn", ["K", "N"], PrimaryKey: false, DisallowNull: true, IgnoreNull: true), SchemaRoute.Dao), updTe4);
        s.CreateIndex(new("TE5", new("IX_UniqReqIgn", ["K"], PrimaryKey: false, Unique: true, DisallowNull: true, IgnoreNull: true), SchemaRoute.Dao), updTe5);

        // TP: IX_PopUniqIgn, IX_PopReqFail (3058, consumes page 67), IX_PopUniqReq, IX_PopMemo, IX_PopOle (3409), SQL IX_SqlOle (3409).
        s.CreateIndex(new("TP", new("IX_PopUniqIgn", ["N"], PrimaryKey: false, Unique: true, IgnoreNull: true), SchemaRoute.Dao), updTp);
        SchemaOutcome popReqFail = s.Writer().CreateIndex(s.Workspace, new("TP", new("IX_PopReqFail", ["N"], PrimaryKey: false, DisallowNull: true), SchemaRoute.Dao), updTp);
        Assert.Equal(3058, popReqFail.Refused?.Error);
        s.CreateIndex(new("TP", new("IX_PopUniqReq", ["K"], PrimaryKey: false, Unique: true, DisallowNull: true), SchemaRoute.Dao), updTp);
        s.CreateIndex(new("TP", new("IX_PopMemo", ["M"], PrimaryKey: false), SchemaRoute.Dao), updTp);
        SchemaOutcome popOle = s.Writer().CreateIndex(s.Workspace, new("TP", new("IX_PopOle", ["O"], PrimaryKey: false), SchemaRoute.Dao), updTp);
        Assert.Equal(3409, popOle.Refused?.Error);
        SchemaOutcome sqlOle = s.Writer().CreateIndex(s.Workspace, new("TP", new("IX_SqlOle", ["O"], PrimaryKey: false), SchemaRoute.Sql), updTp);
        Assert.Equal(3409, sqlOle.Refused?.Error);

        Assert.Equal(pg9, s.File.Snapshot());
        s.Close();
        Assert.Equal(pg10, s.File.Snapshot());
    }

    [Fact]
    public void R_q60_dao_props_and_rich_tables_accdb_mdb_matches_ace_byte_exact()
    {
        const string card = "r-q60-ready-gate";
        const string question = "dao-props-and-rich-tables-accdb-mdb";
        byte[] pga0 = Kept.ReadHandle(question, "pga0", card);
        byte[] pga1 = Kept.ReadHandle(question, "pga1", card);
        byte[] pga2 = Kept.ReadHandle(question, "pga2", card);
        byte[] pga3 = Kept.ReadHandle(question, "pga3", card);
        byte[] pga4 = Kept.ReadHandle(question, "pga4", card);
        byte[] pga5 = Kept.ReadHandle(question, "pga5", card);
        byte[] pga6 = Kept.ReadHandle(question, "pga6", card);
        byte[] pga7 = Kept.ReadHandle(question, "pga7", card);

        // 1. ACCDB rich table creation, TableDef.Description, Field user properties, BeginTrans Fields.Append Rollback/CommitTrans, Close.
        (ulong tpCreate, ulong tpUpdate1) = AceDates(pga1, "TP");
        (_, ulong tpUpdateCommit) = AceDates(pga6, "TP");
        using (var sa = new Session(pga0))
        {
            sa.Create(
                new CreateTableRequest(
                    "TP",
                    [
                        new("ID", NewFieldType.Counter),
                        new("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                        new("NumDef", NewFieldType.Long, DefaultValue: "5"),
                        new("Req", NewFieldType.Text, Size: 10, Required: true, AllowZeroLength: true),
                        new("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty too large"),
                        new("Fmt", NewFieldType.Text, Size: 20),
                        new("BoolF", NewFieldType.YesNo),
                    ],
                    SchemaRoute.Dao),
                tpCreate,
                tpUpdate1);
            Assert.Equal(pga1, sa.File.Snapshot());

            RowId tpRow = ReadCatalogObjectRow(sa.File.Snapshot(), "TP", 1).Root;
            static StoredProperty TextProp(string name, string value) =>
                new(name, 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes(value));

            SchemaOutcome descOut = sa.Writer().MutateUserProperty(sa.Workspace, tpRow, "TableDef 'TP'", PropertySectionKind.ObjectValues, "", "Description", TextProp("Description", "TP table description"), isAppend: true);
            Assert.True(descOut.Succeeded, descOut.Refused?.NotWritten ?? descOut.Accepted.Detail);
            sa.SyncExtent();
            Assert.Equal(pga2, sa.File.Snapshot());

            foreach ((string col, string prop, string val) in new[]
            {
                ("Fmt", "Caption", "Format column"),
                ("Fmt", "Format", "@"),
                ("Fmt", "InputMask", "LLL000"),
                ("Fmt", "Description", "format column description"),
                ("BoolF", "Format", "Yes/No"),
            })
            {
                SchemaOutcome fo = sa.Writer().MutateUserProperty(sa.Workspace, tpRow, $"Field 'TP.{col}'", PropertySectionKind.ColumnValues, col, prop, TextProp(prop, val), isAppend: true);
                Assert.True(fo.Succeeded, fo.Refused?.NotWritten ?? fo.Accepted.Detail);
                sa.SyncExtent();
            }
            Assert.Equal(pga3, sa.File.Snapshot());

            // BeginTrans AddField Cx + Rollback (0 bytes).
            Assert.Null(sa.Workspace.BeginTrans());
            SchemaOutcome cxOut = sa.Writer().AddField(
                sa.Workspace,
                new AddFieldRequest("TP", new("Cx", NewFieldType.Long, DefaultValue: "9", ValidationRule: "> 0", ValidationText: "Cx > 0"), SchemaRoute.Dao),
                tpUpdate1);
            Assert.True(cxOut.Succeeded, cxOut.Refused?.NotWritten ?? cxOut.Accepted.Detail);
            Assert.Equal(pga4, sa.File.Snapshot());
            Assert.True(sa.Workspace.Rollback().Succeeded);
            Assert.Equal(pga5, sa.File.Snapshot());

            // BeginTrans AddField Cx2 + CommitTrans.
            Assert.Null(sa.Workspace.BeginTrans());
            SchemaOutcome cx2Out = sa.Writer().AddField(
                sa.Workspace,
                new AddFieldRequest("TP", new("Cx2", NewFieldType.Long, DefaultValue: "11"), SchemaRoute.Dao),
                tpUpdateCommit);
            Assert.True(cx2Out.Succeeded, cx2Out.Refused?.NotWritten ?? cx2Out.Accepted.Detail);
            Assert.True(sa.Workspace.CommitTrans().Succeeded);
            sa.SyncExtent();
            Assert.Equal(pga6, sa.File.Snapshot());

            sa.Close();
            Assert.Equal(pga7, sa.File.Snapshot());
        }

        // 2. Jet 4 MDB rich table creation, Database.Properties.Append, TableDef.Description, Field user properties, BeginTrans Fields.Append Rollback/CommitTrans, Close.
        byte[] pgm0 = Kept.ReadHandle(question, "pgm0", card);
        byte[] pgm1 = Kept.ReadHandle(question, "pgm1", card);
        byte[] pgm2 = Kept.ReadHandle(question, "pgm2", card);
        byte[] pgm3 = Kept.ReadHandle(question, "pgm3", card);
        byte[] pgm4 = Kept.ReadHandle(question, "pgm4", card);
        byte[] pgm5 = Kept.ReadHandle(question, "pgm5", card);
        byte[] pgm6 = Kept.ReadHandle(question, "pgm6", card);
        byte[] pgm7 = Kept.ReadHandle(question, "pgm7", card);

        (ulong tpmCreate, ulong tpmUpdate1) = AceDates(pgm1, "TPM");
        (_, ulong tpmUpdateCommit) = AceDates(pgm6, "TPM");
        using (var sm = new Session(pgm0))
        {
            sm.Create(
                new CreateTableRequest(
                    "TPM",
                    [
                        new("ID", NewFieldType.Counter),
                        new("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                        new("Req", NewFieldType.Text, Size: 10, Required: true, AllowZeroLength: true),
                        new("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty > 0"),
                        new("Fmt", NewFieldType.Text, Size: 20),
                    ],
                    SchemaRoute.Dao),
                tpmCreate,
                tpmUpdate1);
            Assert.Equal(pgm1, sm.File.Snapshot());

            RowId dbRow = ReadCatalogObjectRow(sm.File.Snapshot(), "MSysDb", 2).Root;
            RowId tpmRow = ReadCatalogObjectRow(sm.File.Snapshot(), "TPM", 1).Root;
            static StoredProperty TextProp(string name, string value) =>
                new(name, 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes(value));

            SchemaOutcome dbProp = sm.Writer().MutateUserProperty(sm.Workspace, dbRow, "Database (MSysDb)", PropertySectionKind.ObjectValues, "", "CalcDbProbe", TextProp("CalcDbProbe", "value of a user property"), isAppend: true);
            Assert.True(dbProp.Succeeded, dbProp.Refused?.NotWritten ?? dbProp.Accepted.Detail);
            sm.SyncExtent();
            Assert.Equal(pgm2, sm.File.Snapshot());

            SchemaOutcome tpmDesc = sm.Writer().MutateUserProperty(sm.Workspace, tpmRow, "TableDef 'TPM'", PropertySectionKind.ObjectValues, "", "Description", TextProp("Description", "table description"), isAppend: true);
            Assert.True(tpmDesc.Succeeded, tpmDesc.Refused?.NotWritten ?? tpmDesc.Accepted.Detail);
            sm.SyncExtent();
            Assert.Equal(pgm3, sm.File.Snapshot());

            foreach ((string col, string prop, string val) in new[]
            {
                ("Fmt", "Caption", "Format column"),
                ("Fmt", "Format", "@"),
                ("Fmt", "InputMask", "LLL000"),
                ("Fmt", "Description", "format column description"),
            })
            {
                SchemaOutcome fo = sm.Writer().MutateUserProperty(sm.Workspace, tpmRow, $"Field 'TPM.{col}'", PropertySectionKind.ColumnValues, col, prop, TextProp(prop, val), isAppend: true);
                Assert.True(fo.Succeeded, fo.Refused?.NotWritten ?? fo.Accepted.Detail);
                sm.SyncExtent();
            }
            Assert.Equal(pgm4, sm.File.Snapshot());

            Assert.Null(sm.Workspace.BeginTrans());
            SchemaOutcome cxOut = sm.Writer().AddField(
                sm.Workspace,
                new AddFieldRequest("TPM", new("Cx", NewFieldType.Long, DefaultValue: "9", ValidationRule: "> 0", ValidationText: "Cx > 0"), SchemaRoute.Dao),
                tpmUpdate1);
            Assert.True(cxOut.Succeeded, cxOut.Refused?.NotWritten ?? cxOut.Accepted.Detail);
            Assert.True(sm.Workspace.Rollback().Succeeded);
            Assert.Equal(pgm5, sm.File.Snapshot());

            Assert.Null(sm.Workspace.BeginTrans());
            SchemaOutcome cx2Out = sm.Writer().AddField(
                sm.Workspace,
                new AddFieldRequest("TPM", new("Cx2", NewFieldType.Long, DefaultValue: "11"), SchemaRoute.Dao),
                tpmUpdateCommit);
            Assert.True(cx2Out.Succeeded, cx2Out.Refused?.NotWritten ?? cx2Out.Accepted.Detail);
            Assert.True(sm.Workspace.CommitTrans().Succeeded);
            sm.SyncExtent();
            Assert.Equal(pgm6, sm.File.Snapshot());

            sm.Close();
            Assert.Equal(pgm7, sm.File.Snapshot());
        }
    }
}
