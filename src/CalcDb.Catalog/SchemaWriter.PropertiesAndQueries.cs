using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    private readonly record struct DaoPropertyStep(string[] Names, PropertyMap[] Maps, string FieldName);

    private static StoredProperty[] DaoPropertiesFor(NewField f)
    {
        if (f.Type == NewFieldType.Counter)
        {
            // evidence/r-q46-dao-ddl-multi/cf-autoincr-accdb, cf-autoincr-mdb, cf-multi-mixed-*: AutoNumber writes 0 properties.
            return [];
        }
        List<StoredProperty> props = [];
        if (f.Expression is { } calcExpr)
        {
            // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 44): Expression (0x01, Memo), ResultType (0x01, Byte),
            // optional AllowZeroLength (0x01, Boolean False for Text/Memo), and Required (0x01, Boolean False).
            props.Add(new StoredProperty("Expression", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(calcExpr)));
            props.Add(new StoredProperty("ResultType", 0x01, NativeTypes.Byte, [NativeTypeOf(f.Type)]));
            if (f.Type is NewFieldType.Text or NewFieldType.Memo)
            {
                props.Add(DaoFieldAllowZeroLengthFalse);
            }
            props.Add(DaoFieldRequired);
            return [.. props];
        }
        if (f.Type is NewFieldType.Text or NewFieldType.Memo)
        {
            // evidence/r-q46-dao-ddl-multi/cf-text20-*, cf-text-default-accdb, cf-memo-*, cf-multi-mixed-*, cf-attached-scalar-*:
            // Text and Memo write AllowZeroLength FIRST, then Required SECOND, each in its own commit.
            props.Add(f.AllowZeroLength ? DaoFieldAllowZeroLengthTrue : DaoFieldAllowZeroLengthFalse);
        }
        props.Add(f.Required ? DaoFieldRequiredTrue : DaoFieldRequired);
        if (f.ValidationRule is { } ruleText)
        {
            // r-q57-ready-gate/tdef-append-defaultvalue-accdb (page 44 slot 9) &
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 accdb-after-draft-props page 58):
            // draft Field.ValidationRule writes verbatim UTF-16LE without trailing NUL (NativeTypes.Memo, Flags 0x01)
            // before ValidationText and DefaultValue.
            props.Add(new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(ruleText)));
        }
        if (f.ValidationText is { } valText)
        {
            props.Add(new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(valText)));
        }
        if (f.DefaultValue is { } defText)
        {
            props.Add(DefaultValueProperty(defText));
        }
        return [.. props];
    }

    private static List<DaoPropertyStep> BuildDaoPropertySteps(
        IReadOnlyList<NewField> fields,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null,
        string? tableValidationRule = null,
        string? tableValidationText = null)
    {
        List<string> names = baseNames is null ? [] : [.. baseNames];
        List<PropertyMap> maps = baseMaps is null ? [] : [.. baseMaps];
        List<DaoPropertyStep> steps = [];
        bool wroteCalcMinVersion = baseMaps?.Any(m =>
            m.Kind == PropertySectionKind.ObjectValues
            && m.MapName.Length == 0
            && m.Properties.Any(p => string.Equals(p.Name, "FCMinReadVer", StringComparison.Ordinal))) ?? false;
        foreach (NewField f in fields)
        {
            if (f.Type is NewFieldType.BigInt or NewFieldType.DateTime2)
            {
                wroteCalcMinVersion = true;
                // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb,
                // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb:
                // Before the extended field's own Required=False commit, ACE writes FCMinReadVer, FCMinWriteVer,
                // and FCMinDesignVer incrementally as ObjectValues("") on MSysObjects.LvProp (3 separate commits).
                string minVersion = f.Type == NewFieldType.DateTime2 ? DateTime2MinVersion : BigIntMinVersion;
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                if (objIdx < 0)
                {
                    objIdx = maps.Count;
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
                }
                foreach (string propName in FeatureMinVersionNames)
                {
                    if (!names.Contains(propName, StringComparer.Ordinal))
                    {
                        names.Add(propName);
                    }
                    StoredProperty prop = FeatureVersionProperty(propName, minVersion);
                    int existing = objProps.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                    if (existing >= 0)
                    {
                        objProps[existing] = prop;
                    }
                    else
                    {
                        objProps.Add(prop);
                    }
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                    steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
                }
            }
            StoredProperty[] props = DaoPropertiesFor(f);
            if (props.Length == 0)
            {
                continue;
            }
            int mapIdx = maps.Count;
            List<StoredProperty> colProps = [];
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, []));
            foreach (StoredProperty prop in props)
            {
                if (!names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
                colProps.Add(prop);
                maps[mapIdx] = new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [.. colProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            if (f.Expression is not null && !wroteCalcMinVersion)
            {
                // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 44): FCMinReadVer, FCMinWriteVer, and
                // FCMinDesignVer = "14.0.0000.0000" are written to ObjectValues("") immediately after the first
                // calculated column's own properties.
                wroteCalcMinVersion = true;
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                if (objIdx < 0)
                {
                    objIdx = maps.Count;
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
                }
                foreach (string propName in FeatureMinVersionNames)
                {
                    if (!names.Contains(propName, StringComparer.Ordinal))
                    {
                        names.Add(propName);
                    }
                    StoredProperty prop = FeatureVersionProperty(propName, CalculatedMinVersion);
                    int existing = objProps.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                    if (existing >= 0)
                    {
                        objProps[existing] = prop;
                    }
                    else
                    {
                        objProps.Add(prop);
                    }
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                    steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
                }
            }
        }
        if (tableValidationRule is not null || tableValidationText is not null)
        {
            // evidence/r-q49-dt2-draftprops/draft-field-valrule-accdb (p44 0x0e58..0x0f35),
            // draft-props-full-accdb (p44 0x0fb0..0x0fff), and -mdb counterparts (p21):
            // during DAO TableDefs.Append, table-level ValidationRule and ValidationText are written in two
            // separate commits to ObjectValues("") AFTER all ColumnValues, both using NativeTypes.Text (0x0A).
            int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
            List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
            if (objIdx < 0)
            {
                objIdx = maps.Count;
                maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
            }
            if (tableValidationRule is not null)
            {
                if (!names.Contains("ValidationRule", StringComparer.Ordinal))
                {
                    names.Add("ValidationRule");
                }
                objProps.Add(new StoredProperty("ValidationRule", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(tableValidationRule)));
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], ""));
            }
            if (tableValidationText is not null)
            {
                if (!names.Contains("ValidationText", StringComparer.Ordinal))
                {
                    names.Add("ValidationText");
                }
                objProps.Add(new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(tableValidationText)));
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], ""));
            }
        }
        return steps;
    }

    private static List<DaoPropertyStep> BuildAdoxPropertySteps(IReadOnlyList<NewField> fields)
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (pga1 page 44 slots 0..6):
        // ADOX initializes Names=["DefaultValue", "Required"] and emits per-column LvProp commits onto the shared LVAL page.
        List<string> names = ["DefaultValue", "Required"];
        List<PropertyMap> maps = [];
        List<DaoPropertyStep> steps = [];
        foreach (NewField f in fields)
        {
            if (f.Type == NewFieldType.Counter)
            {
                continue;
            }
            if (f.AutoGenerateGuid)
            {
                if (!names.Contains("ColIsGuid", StringComparer.Ordinal))
                {
                    names.Add("ColIsGuid");
                }
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                var colIsGuid = new StoredProperty("ColIsGuid", 0x81, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(f.Name));
                if (objIdx >= 0)
                {
                    objProps.Add(colIsGuid);
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                }
                else
                {
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [colIsGuid]));
                }
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));

                var defProp = new StoredProperty("DefaultValue", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("GenGUID()"));
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [defProp]));
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            else if (f.Required)
            {
                if (f.Type == NewFieldType.Guid && steps.Count > 0)
                {
                    // pga1 AX3 page 44 slots 4..6: non-AutoGenerate Guid writes an intermediate LvProp step before Required.
                    steps.Add(steps[^1]);
                }
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [SqlFieldRequired]));
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
        }
        return steps;
    }

    private static List<DaoPropertyStep> BuildSinglePropertySteps(IReadOnlyList<NewField> propFields, StoredProperty property)
    {
        List<DaoPropertyStep> steps = new(propFields.Count);
        string[] names = [property.Name];
        List<PropertyMap> maps = new(propFields.Count);
        foreach (NewField f in propFields)
        {
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [property]));
            steps.Add(new DaoPropertyStep(names, [.. maps], f.Name));
        }
        return steps;
    }

    /// <summary>
    /// Build incremental <c>MSysObjects.LvProp</c> steps for SQL/ADO <c>CREATE TABLE</c> columns carrying
    /// <c>NOT NULL</c> and/or <c>DEFAULT</c> (evidence/r-q49-dt2-draftprops/ddl-default-create-ado-* T1..T4,
    /// ddl-default-eval-edge-ado-*): in declaration order, each column writes <c>Required</c> first (if set),
    /// then <c>DefaultValue</c> (if set), accumulating <c>Names</c> in first-appearance order.
    /// </summary>
    private static List<DaoPropertyStep> BuildSqlAdoPropertySteps(
        IReadOnlyList<NewField> fields,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null,
        NewCheckConstraint? checkConstraint = null)
    {
        List<string> names = baseNames is null ? [] : [.. baseNames];
        List<PropertyMap> maps = baseMaps is null ? [] : [.. baseMaps];
        List<DaoPropertyStep> steps = [];
        foreach (NewField f in fields)
        {
            if (!f.Required && f.DefaultValue is null)
            {
                continue;
            }
            int mapIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase));
            List<StoredProperty> colProps;
            if (mapIdx >= 0)
            {
                colProps = [.. maps[mapIdx].Properties];
            }
            else
            {
                mapIdx = maps.Count;
                colProps = [];
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, []));
            }
            void AddSqlAdoProp(StoredProperty prop)
            {
                if (!names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
                int idx = colProps.FindIndex(p => string.Equals(p.Name, prop.Name, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    colProps[idx] = prop;
                }
                else
                {
                    colProps.Add(prop);
                }
                maps[mapIdx] = new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [.. colProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            if (f.DefaultBeforeNotNull)
            {
                if (f.DefaultValue is { } defTextFirst)
                {
                    AddSqlAdoProp(DefaultValueProperty(defTextFirst));
                }
                if (f.Required)
                {
                    AddSqlAdoProp(SqlFieldRequired);
                }
            }
            else
            {
                if (f.Required)
                {
                    AddSqlAdoProp(SqlFieldRequired);
                }
                if (f.DefaultValue is { } defText)
                {
                    AddSqlAdoProp(DefaultValueProperty(defText));
                }
            }
        }
        if (checkConstraint is not null)
        {
            const string CheckPropName = "CheckConstraints";
            if (!names.Contains(CheckPropName, StringComparer.Ordinal))
            {
                names.Add(CheckPropName);
            }
            byte[] chkBytes = System.Text.Encoding.Unicode.GetBytes(checkConstraint.Name + "\0" + checkConstraint.Expression.Trim() + "\0\0");
            var chkProp = new StoredProperty(CheckPropName, 1, NativeTypes.Memo, chkBytes);
            int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
            if (objIdx >= 0)
            {
                List<StoredProperty> objProps = [.. maps[objIdx].Properties, chkProp];
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
            }
            else
            {
                maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [chkProp]));
            }
            steps.Add(new DaoPropertyStep([.. names], [.. maps], checkConstraint.Name));
        }
        return steps;
    }

    /// <summary>
    /// Attached DAO <c>QueryDef.Name = newName</c> put on an ACCDB or shared Jet 4 MDB database (W-07 / R-CAT-1;
    /// <c>evidence/r-q56-dao-ddl-props/rename-qd-bytes-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-name-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-name-mdb</c>; exclusive ACCDB
    /// <c>evidence/r-def-cat-txn/rb-compact-hidden-attributes</c> call 21): updates the query's <c>MSysObjects</c>
    /// <c>Name</c> (preserving <c>DateUpdate</c> on DAO rename and updating page 7 <c>MSysObjects</c> indexes) while
    /// leaving dependent <c>QueryDef</c> SQL (<c>MSysQueries</c>) untouched. Exclusive Jet 4 MDB, inside
    /// <c>BeginTrans</c>, pending deferred catalog/close edits, duplicate/same/invalid names, and non-DAO routes stay
    /// refused cleanly with 0 bytes written.
    /// </summary>
    public SchemaOutcome RenameQueryDef(TransactionCoordinator workspace, RenameQueryDefRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (isJet4Mdb && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameQueryDef in an exclusive Jet 4 MDB session is not recorded (only shared MDB is recorded in evidence/r-q45-querydef-stream-rollback/qd-put-name-mdb)"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameQueryDef inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on {request.Route} route is not recorded (only DAO QueryDef.Name put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || workspace.TryPeekDeferredCatalogCommit(_cache, out _)
            || HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameQueryDef while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (FindQuery(request.Query) is not { } entry || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on '{request.Query}' (missing or system query) is not recorded"), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out _) is { } renameQueries
            && ReadQueryRowsInIndexOrder(Source, renameQueries, entry.Id, out List<ExistingQueryRow> renameRows, out _)
            && renameRows.Any(static r => r.Attribute == QueryAttributes.MvfHelperLink))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on '{entry.Name}' with an internal MVF helper query (Attribute 0x0C) is not recorded"), default, _pageCount);
        }
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef to invalid or >64-char name '{request.NewName}' is not recorded"), default, _pageCount);
        }
        if (TablesContainerNamesEqual(entry.Name, request.NewName) || FindTablesContainerEntry(request.NewName) is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef '{entry.Name}' -> '{request.NewName}' to an existing/same catalog name is not recorded"), default, _pageCount);
        }

        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameObjectRow(p, entry, request.NewName, relTable: null, relUpdates: [], dateUpdateBits, out extent));
        return new SchemaOutcome(null, accepted, Published(accepted) ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private bool TryReadEditableObjectLvProp(
        RowId objectRow,
        string objectLabel,
        PrivateOverlay? overlay,
        bool allowChain,
        string? chainRefusalDetail,
        out LongValuePlan? oldPlan,
        out PropertyBlob? decodedBlob,
        out int? objectId,
        out SchemaRefusal? refusal,
        bool allowOverflowRow = false)
    {
        oldPlan = null;
        decodedBlob = null;
        objectId = null;
        refusal = null;
        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];
        var source = new PageSource(_cache, overlay ?? _overlay);
        using RowView? objResolved = RowResolver.Resolve(source, _d, objectRow, out TraversalFailure? objFailure);
        if (objResolved is not { } objRow)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            return false;
        }
        if (objRow.Data != objRow.Root && !allowOverflowRow)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} is an overflow row: rewriting it is not recorded");
            return false;
        }
        if (!RowEnvelope.TryOpen(objRow.Body, _d, out RowEnvelope env, out string? envFail))
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow}: {envFail}");
            return false;
        }
        if (env.ColumnCount != objects.MaxColumns)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} records {env.ColumnCount} of {objects.MaxColumns} columns");
            return false;
        }
        int knownFixedEnd = objects.KnownFixedEnd(env.ColumnCount, _d);
        FieldRead idRead = env.ReadField(idCol, knownFixedEnd);
        objectId = idRead.Outcome == FieldOutcome.Bytes && idRead.End - idRead.Start >= 4
            ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(objRow.Body.Slice(idRead.Start, 4))
            : null;
        FieldRead lvRead = env.ReadField(lvPropCol, knownFixedEnd);
        if (lvRead.Outcome == FieldOutcome.Malformed)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {lvRead.Failure}");
            return false;
        }
        if (lvRead.Outcome != FieldOutcome.Bytes)
        {
            return true;
        }
        if (LongValuePlan.Inspect(objRow.Body[lvRead.Start..lvRead.End], out string? planFail) is not { } inspected)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {planFail}");
            return false;
        }
        oldPlan = inspected;
        if (inspected.Form is not (LongValueForm.Inline or LongValueForm.SingleRow)
            && !(allowChain && inspected.Form == LongValueForm.Chain))
        {
            refusal = new SchemaRefusal(null, chainRefusalDetail ?? $"{objectLabel} MSysObjects.LvProp has form {inspected.Form}, which is not recorded");
            return false;
        }
        NativeValue lvVal = FieldDecoder.Read(objRow, objects, lvPropCol, source, _d);
        if (lvVal.Kind != NativeKind.LongBinary || lvVal.Bytes is not { } rawBlob)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp could not be decoded ({lvVal.Kind}: {lvVal.Failure})");
            return false;
        }
        if (PropertyBlob.Read(rawBlob, out string? blobFail) is not { } existingBlob)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {blobFail}");
            return false;
        }
        if (existingBlob.OpaqueSections != 0)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp holds {existingBlob.OpaqueSections} opaque section(s): rewriting opaque MR2 sections is not recorded");
            return false;
        }
        if (existingBlob.NamesSections != 1)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp holds {existingBlob.NamesSections} Names section(s): only a single Names section is recorded");
            return false;
        }
        decodedBlob = existingBlob;
        return true;
    }

    private bool TryReadTableLvProp(
        CatalogEntry entry,
        out LongValuePlan? oldPlan,
        out List<string> names,
        out List<PropertyMap> maps,
        out SchemaRefusal? refusal,
        PrivateOverlay? overlay = null,
        bool allowOverflowRow = false)
    {
        names = [];
        maps = [];
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            overlay,
            allowChain: false,
            chainRefusalDetail: null,
            out oldPlan,
            out PropertyBlob? existingBlob,
            out _,
            out refusal,
            allowOverflowRow: allowOverflowRow))
        {
            return false;
        }
        if (existingBlob is not null)
        {
            names.AddRange(existingBlob.Names);
            maps.AddRange(existingBlob.Maps);
        }
        return true;
    }

    private static void UpsertColumnProperty(List<string> names, List<PropertyMap> maps, string columnName, StoredProperty prop)
    {
        if (!names.Contains(prop.Name, StringComparer.Ordinal))
        {
            names.Add(prop.Name);
        }
        int mapIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, columnName, StringComparison.OrdinalIgnoreCase));
        if (mapIdx >= 0)
        {
            PropertyMap existing = maps[mapIdx];
            List<StoredProperty> props = [.. existing.Properties];
            int propIdx = props.FindIndex(p => string.Equals(p.Name, prop.Name, StringComparison.Ordinal));
            if (propIdx >= 0)
            {
                props[propIdx] = prop;
            }
            else
            {
                props.Add(prop);
            }
            maps[mapIdx] = new PropertyMap(existing.Kind, existing.MapName, props);
        }
        else
        {
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, columnName, [prop]));
        }
    }

    /// <summary>
    /// Flush any pending <see cref="DeferredCatalogCommitKind.QueryDef"/> commit in a shared session before publishing
    /// a non-absorbing catalog write (e.g. <c>ALTER TABLE DROP COLUMN</c>, <c>ALTER COLUMN</c>, <c>DROP TABLE</c>,
    /// <c>Relations.Append</c>; <c>evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb</c>,
    /// <c>r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-*</c>).
    /// </summary>
    private bool TryFlushPendingQueryDef(TransactionCoordinator workspace, out bool flushed, out SchemaOutcome? failureOutcome)
    {
        flushed = false;
        failureOutcome = null;
        if (workspace.Depth == 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)
        {
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                failureOutcome = new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                return true;
            }
            flushed = true;
        }
        return false;
    }

    /// <summary>
    /// DAO <c>Field.ValidationRule</c> and <c>Field.ValidationText</c> puts on a stored ACCDB or Jet 4 MDB table's Long
    /// or Text field (W-08, tasks 9dvt and nk97; qualified.md <c>r-q37</c>, <c>evidence/r-q37-valrule-put/</c>,
    /// <c>evidence/r-q42-field-rule-and/</c>): updates only the table's <c>MSysObjects</c> row (<c>DateUpdate</c> and
    /// <c>LvProp</c>, through the one shared <see cref="ApplyObjectProperties"/> writer), page 0's commit counter, and
    /// the LVAL / map pages that hold the MR2 property blob. Leaving <paramref name="value"/> empty removes the property
    /// (and its column section when empty) while keeping its name in the MR2 Names section (writing the 40-byte
    /// Names-only inline blob when <c>LvProp</c> was Null). <c>ValidationText</c> is recorded on both empty and populated
    /// tables (<c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c>, <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c>);
    /// <c>ValidationRule</c> on a populated
    /// table remains refused by name. Unrecorded shapes (replacing an existing chained <c>LvProp</c>, chained
    /// <c>LvProp</c> on Jet 4 MDB or spanning three or more pages, non-Long/Text or AutoNumber column, MSysObjects page
    /// split, or inside <c>BeginTrans</c>) stay refused by name.
    /// </summary>
    public SchemaOutcome SetFieldValidationProperty(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldValidationProperty property,
        string value,
        ulong dateUpdateBits,
        uint? longValueTicks = null)
    {
        if (property == FieldValidationProperty.AllowZeroLength)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "Field.AllowZeroLength is a Boolean property; use SetFieldAllowZeroLength"), default, _pageCount);
        }
        return SetFieldPropertyCore(workspace, tableName, columnName, property, value, allowZeroLength: null, dateUpdateBits, longValueTicks);
    }

    /// <summary>
    /// DAO <c>TableDef.ValidationRule</c> and <c>TableDef.ValidationText</c> puts on a stored empty or populated
    /// ACCDB table (W-08 / R-CAT-1; <c>evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb</c>): merges the
    /// property into <c>ObjectValues("")</c> of the table's <c>MSysObjects.LvProp</c> (<c>ValidationRule</c> flags
    /// <c>0x01</c>, Memo <c>0x0C</c> without trailing NUL; <c>ValidationText</c> flags <c>0x01</c>, Text <c>0x0A</c>),
    /// preserving existing <c>ColumnValues</c> sections and updating <c>DateUpdate</c>. Clearing, MDB, and
    /// <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetTableValidationProperty(
        TransactionCoordinator workspace,
        string tableName,
        FieldValidationProperty property,
        string value,
        ulong dateUpdateBits,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (property is not (FieldValidationProperty.ValidationRule or FieldValidationProperty.ValidationText))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"TableDef.{property} is not a TableDef validation property"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} inside BeginTrans is not recorded (evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"SetTableValidationProperty({property}) while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (value.Contains('\0'))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} to a string containing an embedded NUL is not recorded"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} on table '{tableName}', which the catalog does not list as a user table"), default, _pageCount);
        }
        if (TryLoadEditableTableLvProp(entry, out List<string> names, out List<PropertyMap> updatedMaps, EffectiveOverlay(workspace)) is { } loadFailure)
        {
            return loadFailure;
        }

        string propName = property == FieldValidationProperty.ValidationRule ? "ValidationRule" : "ValidationText";
        int targetMapIndex = updatedMaps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
        if (value.Length == 0)
        {
            if (Table(entry, out string? tableFailure) is not { } table)
            {
                return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
            }
            if (table.RowCount > 0 && (isJet4Mdb || property != FieldValidationProperty.ValidationRule))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on non-empty table '{entry.Name}' ({table.RowCount} row(s)){(isJet4Mdb ? " in Jet 4 MDB" : "")} is not recorded (evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb records ACCDB TableDef.ValidationRule only)"), default, _pageCount);
            }
            if (names.Count == 0 && updatedMaps.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on '{entry.Name}': table has no MSysObjects.LvProp blob"), default, _pageCount);
            }
            bool propertyWasPresent = false;
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propName, StringComparison.Ordinal))];
                if (kept.Count != existing.Properties.Count)
                {
                    propertyWasPresent = true;
                }
                if (kept.Count == 0)
                {
                    updatedMaps.RemoveAt(targetMapIndex);
                }
                else if (kept.Count != existing.Properties.Count)
                {
                    updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
                }
            }
            if (!propertyWasPresent && !names.Contains(propName, StringComparer.Ordinal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on '{entry.Name}': property is absent from MSysObjects.LvProp"), default, _pageCount);
            }
        }
        else
        {
            StoredProperty newProp = property == FieldValidationProperty.ValidationRule
                ? new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(value))
                : new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(value));

            if (!names.Contains(propName, StringComparer.Ordinal))
            {
                names.Add(propName);
            }
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> props = [.. existing.Properties];
                int existingPropIndex = props.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                if (existingPropIndex >= 0)
                {
                    props[existingPropIndex] = newProp;
                }
                else
                {
                    props.Add(newProp);
                }
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                updatedMaps.Add(new PropertyMap(PropertySectionKind.ObjectValues, string.Empty, [newProp]));
            }
        }

        return PublishLvPropUpdate(workspace, entry, names, [.. updatedMaps], isJet4Mdb, dateUpdateBits, longValueTicks);
    }

    /// <summary>
    /// DAO <c>Field.AllowZeroLength</c> put on a stored empty ACCDB or Jet 4 MDB table's Text field (W-08, task nk97;
    /// <c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c>, <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c>,
    /// <c>evidence/r-q42-field-rule-and/azl-explicit-false-accdb</c>, <c>evidence/r-q42-field-rule-and/azl-explicit-false-mdb</c>,
    /// <c>evidence/r-q42-field-rule-and/disc-text-forms-accdb</c>, <c>evidence/r-q42-field-rule-and/disc-text-forms-mdb</c>):
    /// writes the <c>AllowZeroLength</c> Boolean property (<c>0xFF</c> for true,
    /// <c>0x00</c> for false; flags <c>0x01</c>, native type <c>0x01</c>) into the table's <c>MSysObjects.LvProp</c>
    /// through the one shared <see cref="ApplyObjectProperties"/> writer (a 65-byte MR2 blob goes to an external
    /// SingleRow LVAL page, and distinct tables share the free-map <c>MSysObjects.LvProp</c> LVAL page). Non-empty
    /// tables, non-Text columns, and <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetFieldAllowZeroLength(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        bool allowZeroLength,
        ulong dateUpdateBits,
        uint? longValueTicks = null) =>
        SetFieldPropertyCore(workspace, tableName, columnName, FieldValidationProperty.AllowZeroLength, value: null, allowZeroLength, dateUpdateBits, longValueTicks);

    /// <summary>
    /// Attached DAO <c>Field3.Required</c> and <c>Field3.DefaultValue</c> puts on a stored empty or populated ACCDB
    /// table's non-AutoNumber Long or Text field (W-07, W-08 / R-CAT-1;
    /// <c>evidence/r-q56-dao-ddl-props/field-default-required-put-accdb</c>): merges the property into the table's
    /// <c>MSysObjects.LvProp</c> (<c>Required</c> as Boolean <c>0xFF</c>/<c>0x00</c>; <c>DefaultValue</c> via
    /// <see cref="DefaultValueProperty"/> or deleted when empty string while keeping the name in <c>Names</c>) through
    /// <see cref="ApplyObjectProperties"/>, updating <c>DateUpdate</c> and sharing/promoting to an LVAL page without
    /// modifying existing table data pages. Jet 4 MDB, exclusive sessions, and <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetFieldMetadata(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldMetadataProperty property,
        bool? required = null,
        string? defaultValue = null,
        ulong dateUpdateBits = 0,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (property == FieldMetadataProperty.Expression)
        {
            if (FindTable(tableName) is { } calcEntry && Table(calcEntry, out _) is { } calcTable)
            {
                string[] colNames = [.. calcTable.Columns.Select(c => c.Name)];
                if (TryMatchFieldName(columnName, colNames, out int colIdx, out _) && colIdx >= 0
                    && (calcTable.Columns[colIdx].CalculatedResultType is not null
                        || ScalarCodecs.IsCalculated(calcTable.Columns[colIdx], _d.Payload)))
                {
                    // r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json):
                    // Field.Expression on a persisted calculated column is immutable; putting it fails 3191.
                    return new SchemaOutcome(new SchemaRefusal(3191, null, "Cannot define field more than once."), default, _pageCount);
                }
            }
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{property} on '{tableName}.{columnName}' is not recorded (69ae3fe147.a1 records persisted calculated Expression -> 3191)"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache)
            && property is not (FieldMetadataProperty.DefaultValue or FieldMetadataProperty.Required or FieldMetadataProperty.AppendOnly))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{property} in an exclusive session is not recorded (evidence/r-q56-dao-ddl-props/field-default-required-put-accdb)"), default, _pageCount);
        }
        if (property == FieldMetadataProperty.Required && !required.HasValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(Required) requires a boolean value"), default, _pageCount);
        }
        if (property == FieldMetadataProperty.AppendOnly)
        {
            if (!required.HasValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(AppendOnly) requires a boolean value"), default, _pageCount);
            }
            return SetFieldAppendOnly(workspace, tableName, columnName, required.Value, dateUpdateBits, longValueTicks);
        }
        if (property == FieldMetadataProperty.DefaultValue && defaultValue is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(DefaultValue) requires a non-null string value (pass empty string to clear)"), default, _pageCount);
        }
        string propName = property == FieldMetadataProperty.Required ? "Required" : "DefaultValue";
        bool deleteProperty = property == FieldMetadataProperty.DefaultValue && defaultValue!.Length == 0;
        StoredProperty? newProp = property == FieldMetadataProperty.Required
            ? new StoredProperty("Required", 0x01, NativeTypes.Boolean, [required!.Value ? (byte)0xFF : (byte)0x00])
            : deleteProperty
                ? null
                : DefaultValueProperty(defaultValue!);
        return SetFieldColumnPropertyCore(
            workspace,
            tableName,
            columnName,
            propName,
            propertyLabel: property.ToString(),
            newProp,
            deleteProperty,
            textForNullCheck: defaultValue,
            allowNonEmptyTable: true,
            allowTextOnly: false,
            allowJet4Mdb: true,
            dateUpdateBits,
            longValueTicks,
            allowExclusiveExtentReservation: property is FieldMetadataProperty.DefaultValue or FieldMetadataProperty.Required,
            allowDeleteOnNonEmptyTable: property == FieldMetadataProperty.DefaultValue);
    }

    private SchemaOutcome SetFieldPropertyCore(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldValidationProperty property,
        string? value,
        bool? allowZeroLength,
        ulong dateUpdateBits,
        uint? longValueTicks)
    {
        string propName = property switch
        {
            FieldValidationProperty.ValidationRule => "ValidationRule",
            FieldValidationProperty.ValidationText => "ValidationText",
            _ => "AllowZeroLength",
        };
        bool deleteProperty = property != FieldValidationProperty.AllowZeroLength && value!.Length == 0;
        StoredProperty? newProp = deleteProperty
            ? null
            : property switch
            {
                FieldValidationProperty.ValidationRule => new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(value + "\0")),
                FieldValidationProperty.ValidationText => new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(value!)),
                _ => new StoredProperty("AllowZeroLength", 0x01, NativeTypes.Boolean, [allowZeroLength!.Value ? (byte)0xFF : (byte)0x00]),
            };
        // evidence/r-err-1b/create-accdb-base (f5515d5482.a1 call 34): preq.AllowZeroLength(False) on populated table P
        // with non-empty values succeeds; existing rows holding "" are checked and refused by name in SetFieldColumnPropertyCore.
        bool allowNonEmpty = property is FieldValidationProperty.ValidationRule or FieldValidationProperty.ValidationText or FieldValidationProperty.AllowZeroLength;
        return SetFieldColumnPropertyCore(
            workspace,
            tableName,
            columnName,
            propName,
            propertyLabel: property.ToString(),
            newProp,
            deleteProperty,
            textForNullCheck: value ?? allowZeroLength?.ToString(),
            allowNonEmptyTable: allowNonEmpty,
            allowTextOnly: property == FieldValidationProperty.AllowZeroLength,
            allowJet4Mdb: true,
            dateUpdateBits,
            longValueTicks,
            allowExclusiveExtentReservation: property == FieldValidationProperty.AllowZeroLength,
            allowDeleteOnNonEmptyTable: property == FieldValidationProperty.ValidationRule,
            requireNoEmptyStringsWhenPopulated: property == FieldValidationProperty.AllowZeroLength && allowZeroLength == false);
    }

    private SchemaOutcome SetFieldColumnPropertyCore(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        string propName,
        string propertyLabel,
        StoredProperty? newProp,
        bool deleteProperty,
        string? textForNullCheck,
        bool allowNonEmptyTable,
        bool allowTextOnly,
        bool allowJet4Mdb,
        ulong dateUpdateBits,
        uint? longValueTicks,
        bool allowExclusiveExtentReservation = false,
        bool allowDeleteOnNonEmptyTable = false,
        bool requireNoEmptyStringsWhenPopulated = false)
    {
        if (FileRefusal(allowJet4Mdb, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} inside BeginTrans is not recorded (evidence/r-q37-valrule-put)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"setting Field.{propertyLabel} while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (textForNullCheck is not null && textForNullCheck.Contains('\0'))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} to a string containing an embedded NUL is not recorded (evidence/r-q37-valrule-put)"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} on table '{tableName}', which the catalog does not list"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        if ((!allowNonEmptyTable || (deleteProperty && (isJet4Mdb || !allowDeleteOnNonEmptyTable))) && table.RowCount > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} to '{textForNullCheck}' on non-empty table '{entry.Name}' ({table.RowCount} row(s)) is not recorded (only non-empty ValidationText and ACCDB Field.ValidationRule clear on populated tables are recorded)"), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(columnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided ?? $"setting Field.{propertyLabel} on column '{columnName}', which table '{entry.Name}' does not have"), default, _pageCount);
        }
        ColumnDescriptor column = table.Columns[colIdx];
        if (allowTextOnly)
        {
            if (column.CalculatedResultType is not null || column.IsAutoNumber || column.TypeCode != NativeTypes.Text)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"setting Field.{propertyLabel} on column '{column.Name}' (native type 0x{column.TypeCode:X2}{(column.IsAutoNumber ? ", AutoNumber" : "")}{(column.CalculatedResultType is not null ? ", calculated" : "")}) is not recorded: evidence/r-q42-field-rule-and records non-AutoNumber Text columns"),
                    default,
                    _pageCount);
            }
            if (requireNoEmptyStringsWhenPopulated && table.RowCount > 0)
            {
                if (isJet4Mdb)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"setting Field.AllowZeroLength to False on non-empty Jet 4 MDB table '{entry.Name}' ({table.RowCount} row(s)) is not recorded (r-err-1b/create-accdb-base records ACCDB only)"),
                        default,
                        _pageCount);
                }
                // evidence/r-err-1b/create-accdb-base (f5515d5482.a1 call 34): P.Req has 3 non-null non-empty rows ('r1', 'r2', 'r3')
                // when AllowZeroLength = False is set; existing Null or empty-string rows are unrecorded and refused by name.
                var scanSource = new PageSource(_cache, _overlay);
                List<TraversalFailure> scanFailures = [];
                foreach (RowView row in RowResolver.Scan(scanSource, _d, table, _pageCount, scanFailures))
                {
                    using (row)
                    {
                        NativeValue existingVal = FieldDecoder.Read(row, table, column, scanSource, _d);
                        if (existingVal.Kind == NativeKind.Null || (existingVal.Kind == NativeKind.Text && existingVal.Text is { Length: 0 }))
                        {
                            return new SchemaOutcome(
                                new SchemaRefusal(null, $"setting Field.AllowZeroLength to False on non-empty table '{entry.Name}' when an existing row holds Null or an empty string in '{column.Name}' is not recorded (r-err-1b/create-accdb-base has non-null non-empty rows only)"),
                                default,
                                _pageCount);
                        }
                    }
                }
                if (scanFailures.Count > 0)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"scanning non-empty table '{entry.Name}' for empty strings before AllowZeroLength=False failed: {scanFailures[0].Predicate}"),
                        default,
                        _pageCount);
                }
            }
        }
        else if (column.CalculatedResultType is not null
            || column.IsAutoNumber
            || (column.TypeCode is not (NativeTypes.Long or NativeTypes.Text or NativeTypes.Integer or NativeTypes.Double)
                && !(propertyLabel == nameof(FieldMetadataProperty.DefaultValue)
                    && (column.TypeCode is NativeTypes.DateTime or NativeTypes.Byte or NativeTypes.Single
                        or NativeTypes.Currency or NativeTypes.Boolean or NativeTypes.Memo or NativeTypes.Numeric
                        or NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Guid
                        || (!isJet4Mdb && column.TypeCode == NativeTypes.ExtendedDateTime)))))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"setting Field.{propertyLabel} on column '{column.Name}' (native type 0x{column.TypeCode:X2}{(column.IsAutoNumber ? ", AutoNumber" : "")}{(column.CalculatedResultType is not null ? ", calculated" : "")}) is not recorded: evidence/r-q37-valrule-put, r-q62-ready-gate/dao-rich-tables-and-mdb-props-gaps, r-q63-ready-gate/edit-publication-remaining-accdb-mdb, r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb, & r-q129-expr-funcs/func-availability-contexts-accdb record Long, Integer, Double, Text, and DefaultValue on DateTime/Byte/Single/Currency/YesNo/Memo/Decimal/Binary/Ole/Guid/ExtendedDateTime columns"),
                default,
                _pageCount);
        }

        // Inspect the existing MSysObjects.LvProp blob and build the updated Names + Maps preserving existing order.
        if (TryLoadEditableTableLvProp(entry, out List<string> names, out List<PropertyMap> updatedMaps, EffectiveOverlay(workspace)) is { } loadFailure)
        {
            return loadFailure;
        }

        int targetMapIndex = -1;
        for (int i = 0; i < updatedMaps.Count; i++)
        {
            PropertyMap m = updatedMaps[i];
            if (m.Kind == PropertySectionKind.ColumnValues)
            {
                if (string.Equals(m.MapName, column.Name, StringComparison.Ordinal))
                {
                    targetMapIndex = i;
                }
                else if (string.Equals(m.MapName, column.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp holds column section '{m.MapName}' differing only in case from column '{column.Name}': case-differing MR2 column sections are not recorded"), default, _pageCount);
                }
            }
        }

        if (deleteProperty)
        {
            if (names!.Count == 0 && updatedMaps.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing {propertyLabel} on '{entry.Name}.{column.Name}': table has no MSysObjects.LvProp blob"), default, _pageCount);
            }
            bool propertyWasPresent = false;
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propName, StringComparison.Ordinal))];
                if (kept.Count != existing.Properties.Count)
                {
                    propertyWasPresent = true;
                }
                if (kept.Count == 0)
                {
                    updatedMaps.RemoveAt(targetMapIndex);
                }
                else if (kept.Count != existing.Properties.Count)
                {
                    updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
                }
            }
            if (!propertyWasPresent && !names!.Contains(propName, StringComparer.Ordinal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing {propertyLabel} on '{entry.Name}.{column.Name}': property is absent from MSysObjects.LvProp"), default, _pageCount);
            }
        }
        else
        {
            if (!names!.Contains(propName, StringComparer.Ordinal))
            {
                names.Add(propName);
            }
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> props = [.. existing.Properties];
                int existingPropIndex = props.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                if (existingPropIndex >= 0)
                {
                    props[existingPropIndex] = newProp!;
                }
                else
                {
                    props.Add(newProp!);
                }
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                updatedMaps.Add(new PropertyMap(PropertySectionKind.ColumnValues, column.Name, [newProp!]));
            }
        }

        return PublishLvPropUpdate(workspace, entry, names!, [.. updatedMaps], isJet4Mdb, dateUpdateBits, longValueTicks, allowExclusiveExtentReservation);
    }

    private SchemaOutcome? TryLoadEditableTableLvProp(
        CatalogEntry entry,
        out List<string> names,
        out List<PropertyMap> maps,
        PrivateOverlay? overlay = null)
    {
        names = [];
        maps = [];
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            overlay,
            allowChain: false,
            chainRefusalDetail: $"replacing an existing chained MSysObjects.LvProp on table '{entry.Name}' is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)",
            out _,
            out PropertyBlob? existingBlob,
            out _,
            out SchemaRefusal? refusal))
        {
            return new SchemaOutcome(refusal, default, _pageCount);
        }
        if (existingBlob is not null)
        {
            names.AddRange(existingBlob.Names);
            maps.AddRange(existingBlob.Maps);
        }
        return null;
    }

    private SchemaOutcome PublishLvPropUpdate(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        IReadOnlyList<string> names,
        PropertyMap[] finalMaps,
        bool isJet4Mdb,
        ulong dateUpdateBits,
        uint? longValueTicks,
        bool allowExclusiveExtentReservation = false)
    {
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDrop, out CatalogSnapshot activeLvCatalog) is { } lvFlushFail)
        {
            return lvFlushFail;
        }
        if (flushedDaoDrop)
        {
            entry = activeLvCatalog.Entries.FirstOrDefault(e => e.Id == entry.Id) ?? entry;
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = (!workspace.IsExclusiveSession(_cache) || allowExclusiveExtentReservation)
            && !workspace.HasGlobalMapActivity(_cache);
        bool allowTwoPageChain = !isJet4Mdb;
        DeferredCatalogCommitKind? allowedPendingKind =
            workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                ? DeferredCatalogCommitKind.TableDefAppend
                : null;
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileSetFieldValidationProperty(
                p,
                entry.Root,
                names,
                finalMaps,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                allowTwoPageChain,
                longValueTicks,
                out extent),
            allowPendingDeferredKind: allowedPendingKind);
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileSetFieldValidationProperty(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowTwoPageChain,
        uint? longValueTicks,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        // 65-byte MR2 blobs go to an external SingleRow LVAL page (evidence/r-q42-field-rule-and/rule-and2-ne-accdb,
        // rule-and2-ne-mdb, azl-explicit-false-accdb, azl-explicit-false-mdb); distinct catalog objects share the
        // single free-map MSysObjects.LvProp LVAL page (kept-page proof in evidence/r-q39-querydef-bytes; confirmed for
        // tables by final page counts and byte-identical non-clock pages in evidence/r-q42-field-rule-and/disc-num-forms-accdb,
        // disc-num-forms-mdb, disc-text-forms-accdb, disc-text-forms-mdb, edge-forms-accdb, edge-forms-mdb).
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            allowShrinkToInline: true,
            allowTwoPageChain: allowTwoPageChain,
            refuse65ByteBlob: false,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true,
            longValueTicks: longValueTicks))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// Append, update, or delete a user-defined DAO <c>Property</c> in an <c>MSysObjects.LvProp</c> MR2 blob
    /// (W-05, W-07, W-08 / R-CAT-1, R-DAO-1; <c>evidence/r-q51-codecs-props-compact/prop-db-lifecycle-accdb</c>,
    /// <c>prop-tdf-lifecycle-accdb</c>, <c>prop-fld-lifecycle-accdb</c>, <c>prop-errors-accdb</c>, and Jet 4 MDB twins).
    /// Preserves <c>MSysObjects.DateUpdate</c> unchanged, keeps deleted property names in the MR2 <c>Names</c> dictionary,
    /// removes empty value sections (yielding a Names-only MR2 blob when all properties are deleted), and shares the
    /// <c>MSysObjects.LvProp</c> LVAL page across updates and objects.
    /// </summary>
    public SchemaOutcome MutateUserProperty(
        TransactionCoordinator workspace,
        RowId objectRow,
        string objectLabel,
        PropertySectionKind sectionKind,
        string mapName,
        string propertyName,
        StoredProperty? propertyValue,
        bool isAppend,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        bool isExclusiveSession = workspace.IsExclusiveSession(_cache);
        if (workspace.Depth > 1 || (workspace.Depth > 0 && (isJet4Mdb || isExclusiveSession)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"mutating user property '{propertyName}' on {objectLabel} inside BeginTrans is not recorded (evidence/r-q51-codecs-props-compact/prop-db-lifecycle-accdb, r-q72-q2)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"MutateUserProperty('{propertyName}') while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        bool flushedDaoDrop = false;
        if (workspace.Depth == 0)
        {
            if (FlushPendingDaoDropColumn(workspace, out flushedDaoDrop, out _) is { } propFlushFail)
            {
                return propFlushFail;
            }
        }
        return WithFlushedDaoDrop(
            MutateUserPropertyCore(workspace, objectRow, objectLabel, sectionKind, mapName, propertyName, propertyValue, isAppend, longValueTicks, isJet4Mdb),
            flushedDaoDrop);
    }

    private SchemaOutcome MutateUserPropertyCore(
        TransactionCoordinator workspace,
        RowId objectRow,
        string objectLabel,
        PropertySectionKind sectionKind,
        string mapName,
        string propertyName,
        StoredProperty? propertyValue,
        bool isAppend,
        uint? longValueTicks,
        bool isJet4Mdb)
    {

        if (!TryReadEditableObjectLvProp(
            objectRow,
            objectLabel,
            EffectiveOverlay(workspace),
            allowChain: !isJet4Mdb,
            chainRefusalDetail: $"mutating user property '{propertyName}' on {objectLabel} with a chained MSysObjects.LvProp in Jet 4 MDB is not recorded (evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb)",
            out LongValuePlan? oldPlan,
            out PropertyBlob? existingBlob,
            out int? targetObjectId,
            out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        LongValueForm? existingForm = oldPlan?.Form;

        List<string> names = existingBlob is null ? [] : [.. existingBlob.Names];
        List<PropertyMap> updatedMaps = existingBlob is null ? [] : [.. existingBlob.Maps];
        int targetMapIndex = -1;
        for (int i = 0; i < updatedMaps.Count; i++)
        {
            PropertyMap m = updatedMaps[i];
            if (m.Kind == sectionKind && string.Equals(m.MapName, mapName, StringComparison.OrdinalIgnoreCase))
            {
                targetMapIndex = i;
                break;
            }
        }

        if (propertyValue is null)
        {
            if (targetMapIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"deleting user property '{propertyName}' on {objectLabel}: target map '{mapName}' is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            PropertyMap existing = updatedMaps[targetMapIndex];
            List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase))];
            if (kept.Count == existing.Properties.Count)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"deleting user property '{propertyName}' on {objectLabel}: property is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            if (kept.Count == 0)
            {
                updatedMaps.RemoveAt(targetMapIndex);
            }
            else
            {
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
            }
        }
        else if (isAppend)
        {
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                if (existing.Properties.Any(p => string.Equals(p.Name, propertyValue.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(3367, null, "Cannot append. An object with that name already exists in the collection."),
                        default,
                        _pageCount);
                }
                if (!names.Contains(propertyValue.Name, StringComparer.Ordinal))
                {
                    names.Add(propertyValue.Name);
                }
                List<StoredProperty> props = [.. existing.Properties, propertyValue];
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                if (!names.Contains(propertyValue.Name, StringComparer.Ordinal))
                {
                    names.Add(propertyValue.Name);
                }
                updatedMaps.Add(new PropertyMap(sectionKind, mapName, [propertyValue]));
            }
        }
        else
        {
            if (targetMapIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"updating user property '{propertyName}' on {objectLabel}: target map '{mapName}' is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            PropertyMap existing = updatedMaps[targetMapIndex];
            List<StoredProperty> props = [.. existing.Properties];
            int propIndex = props.FindIndex(p => string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase));
            if (propIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"updating user property '{propertyName}' on {objectLabel}: property is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            string canonicalName = props[propIndex].Name;
            if (!names.Contains(canonicalName, StringComparer.Ordinal))
            {
                names.Add(canonicalName);
            }
            props[propIndex] = propertyValue with { Name = canonicalName };
            updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
        }

        bool hasOldChain = existingForm == LongValueForm.Chain;
        DeferredCatalogCommit? absorbedQueryDeferred = null;
        DeferredCatalogCommitKind? allowedPendingKind = null;
        bool flushedPriorDeferred = false;
        if (workspace.Depth == 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            bool preserveDeferredTableDef = priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                && !workspace.IsExclusiveSession(_cache)
                && sectionKind is PropertySectionKind.ColumnValues or PropertySectionKind.ObjectValues
                && isAppend
                && priorDeferred.Edits.Any(e => e.Delta is not NoOpPageDelta);
            bool canAbsorbTableDef = priorDeferred.Kind == DeferredCatalogCommitKind.TableDefAppend
                && !preserveDeferredTableDef
                && sectionKind is PropertySectionKind.ColumnValues or PropertySectionKind.ObjectValues
                && isAppend
                && ((targetObjectId is { } tid
                        && priorDeferred.PendingTableDefPage is { } pendingPage
                        && tid == (int)pendingPage)
                    || ((isJet4Mdb || workspace.IsExclusiveSession(_cache)) && priorDeferred.Edits.All(e => e.Delta is NoOpPageDelta)));
            bool canAbsorbQueryDef = priorDeferred.Kind == DeferredCatalogCommitKind.QueryDef
                && sectionKind == PropertySectionKind.ObjectValues
                && isAppend
                && (!workspace.IsExclusiveSession(_cache) || string.Equals(objectLabel, "Database", StringComparison.Ordinal));
            if (preserveDeferredTableDef)
            {
                // Keep deferred MSysACEs TableDef counts pending across user property writes until Close
                // (evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: page 3 updates at Close).
                allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
            }
            else if (canAbsorbTableDef || canAbsorbQueryDef)
            {
                // evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb (e22bb8ff55):
                // Database.Properties.Append after CreateQueryDef composes pending QueryDef deferred commit (+0 extra commits).
                // evidence/r-cat-1/create-accdb-properties runs the same sequence on Database in the exclusive CreateDatabase session.
                // evidence/r-q15-ddl-open/lv-rewrite-byte-n (0x0E02 = 0x03):
                // Field.Properties.Append on the newly appended table's ColumnValues absorbs pending TableDefAppend (+1 total on 0x0E02, +1 at Close = +3).
                // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb:
                // ACCDB TableDef.Properties.Append("Description") and MDB Database.Properties.Append immediately after TableDefs.Append
                // likewise absorb the pending no-op TableDefAppend marker (+1 on 0xE02, +1 extent return at Close).
                absorbedQueryDeferred = priorDeferred;
                allowedPendingKind = priorDeferred.Kind;
            }
            else if (priorDeferred.Kind == DeferredCatalogCommitKind.QueryDef)
            {
                (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                if (flushOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                }
                flushedPriorDeferred = true;
            }
        }
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        bool inTxn = workspace.Depth > 0;
        IReadOnlyList<uint> sessionReserved = inTxn ? [] : workspace.SessionReservedPages(_cache);
        IReadOnlyList<uint> priorRetiredChainPages = (hasOldChain && !isExclusive && !workspace.HasPropertyTxnFreedRetiredChain(_cache))
            ? workspace.PendingRetiredChainPages(_cache)
            : [];
        // evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb (step 5 pg4 -> pg5): when a chained LvProp mutation
        // runs after prior reusable-extent allocations exhaust sessionReserved, ACE reserves the next 32-page block.
        // r-q58-ready-gate/prop-db-excl-singlerow-to-chain-accdb: exclusive ACCDB defers all retired SingleRow/Chain
        // pages until Database.Close() rather than freeing priorRetiredChainPages mid-session.
        bool useSessionExtentReservation = !isExclusive
            && !inTxn
            && (!workspace.HasGlobalMapActivity(_cache)
                || (hasOldChain && workspace.HasReusableExtentSession(_cache) && sessionReserved.Count == 0));
        IReadOnlyCollection<uint>? inTxnFreedPages = inTxn ? workspace.PropertyTxnFreedPages(_cache) : null;
        uint? inTxnAnchorBlockEnd = inTxn ? workspace.PropertyTxnAnchorBlockEnd(_cache) : null;
        ulong extent = _pageCount;
        PropertyMap[] finalMaps = [.. updatedMaps];
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileMutateUserProperty(
                p,
                objectRow,
                names,
                finalMaps,
                sessionReserved,
                useSessionExtentReservation,
                allowChainedReplacement: !isJet4Mdb,
                allowSingleRowToChain: !isJet4Mdb,
                isExclusiveSession: isExclusive,
                inTxn: inTxn,
                inTxnFreedPages: inTxnFreedPages,
                inTxnAnchorBlockEnd: inTxnAnchorBlockEnd,
                priorRetiredChainPages,
                longValueTicks,
                absorbedQueryDeferred,
                out extent),
            allowPendingDeferredKind: allowedPendingKind,
            allowDepth1ExtentInRollback: inTxn);
        bool published = Published(accepted);
        if (published && !inTxn && absorbedQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: published || flushedPriorDeferred);
    }

    private CompiledChange CompileMutateUserProperty(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowChainedReplacement,
        bool allowSingleRowToChain,
        bool isExclusiveSession,
        bool inTxn,
        IReadOnlyCollection<uint>? inTxnFreedPages,
        uint? inTxnAnchorBlockEnd,
        IReadOnlyList<uint> priorRetiredChainPages,
        uint? longValueTicks,
        DeferredCatalogCommit? priorQueryDeferred,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (priorQueryDeferred is not null)
        {
            foreach (PageEdit edit in priorQueryDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowInteriorReserved: !isExclusiveSession, skipFreePages: inTxnFreedPages);
        if (inTxn && (!allocator.TryCheckGlobalFreeInline(p.Overlay, out bool isInlineGlobalMap, out string? gmFail) || !isInlineGlobalMap))
        {
            return NotWritten(gmFail ?? "MutateUserProperty inside BeginTrans on non-inline GlobalMap (0x05) is not recorded (r-q72-q2)");
        }
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        List<uint>? retiredChainPages = (isExclusiveSession || inTxn) ? null : [];
        uint txnFreeBefore = 0;
        byte[] txnMapBefore = [];
        bool captureForTxnSpill = inTxn && inTxnAnchorBlockEnd is not null && sessionReserved.Count == 0;
        if (captureForTxnSpill && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out txnFreeBefore, out txnMapBefore, out string? txnCapFail, allowFreeInsideExtent: !isExclusiveSession))
        {
            return NotWritten(txnCapFail);
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits: 0,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            allowShrinkToInline: true,
            allowTwoPageChain: false,
            refuse65ByteBlob: false,
            reservedExtentPages: reservedExtentPages,
            longValueTicks: longValueTicks,
            allowSharedLvalPage: true,
            deferExtentReservation: false,
            updateDateUpdate: false,
            allowMultiPageChain: allowChainedReplacement,
            allowSingleRowToChain: allowSingleRowToChain,
            allowInteriorReservedPages: !isExclusiveSession,
            retiredChainPages: retiredChainPages,
            isExclusiveSession: isExclusiveSession,
            allowFreeInsideExtent: !isExclusiveSession))
        {
            return work.NotWritten();
        }
        if (inTxn && sessionReserved.Count == 0 && inTxnAnchorBlockEnd is null && allocator.AllocatedPages.Any(ap => ap >= _pageCount))
        {
            work.Fail("MutateUserProperty inside BeginTrans spilling past file extent without an interior anchor block is not recorded (r-q72-q2)");
            return work.NotWritten();
        }
        if (captureForTxnSpill && allocator.AllocatedPages.Any(ap => ap >= _pageCount))
        {
            List<PageEdit> txnReserveEdits = [];
            List<uint> txnReserved = [];
            if (!allocator.TryReserveExtent(
                txnFreeBefore,
                txnMapBefore,
                txnReserveEdits,
                txnReserved,
                out string? txnResFail,
                allowCrossByteWithinBlock: true,
                maxBlockEnd: inTxnAnchorBlockEnd))
            {
                work.Fail(txnResFail!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in txnReserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(txnReserved);
            releasedAtClose.AddRange(txnReserved);
        }
        if (priorRetiredChainPages.Count > 0)
        {
            for (int ri = 0; ri < priorRetiredChainPages.Count; ri++)
            {
                if (allocator.Free(p.Overlay, priorRetiredChainPages[ri], out string? freeFailure) is not { } freeEdit)
                {
                    work.Fail(freeFailure!);
                    return work.NotWritten();
                }
                if (!work.Apply(freeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            foreach (uint pRes in allocator.NewlyReservedExtentPages)
            {
                if (!reservedExtentPages.Contains(pRes))
                {
                    reservedExtentPages.Add(pRes);
                }
                if (!releasedAtClose.Contains(pRes))
                {
                    releasedAtClose.Add(pRes);
                }
            }
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: inTxn && unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: inTxn && unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0,
            releasedFromPendingClose: priorRetiredChainPages,
            replacesPendingRetiredChain: (retiredChainPages is { Count: > 0 }) || priorRetiredChainPages.Count > 0,
            nextPendingRetiredChainPages: retiredChainPages);
    }

    /// <summary>
    /// Create a saved QueryDef through <paramref name="workspace"/>'s coordinator (W-07/saved-definition;
    /// qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q39-querydef-bytes):
    /// <list type="bullet">
    /// <item>Validates ACCDB or Jet 4 MDB, depth 0 (outside BeginTrans), object name (3125), and uniqueness across
    /// TablesContainer (3012).</item>
    /// <item>Assigns the lowest free negative Int32 Id starting at <see cref="int.MinValue"/> (<c>0x80000000</c>).</item>
    /// <item>Inserts the <c>MSysObjects</c> row (Type 5, Flags 0, 56-byte inline <c>LvProp</c> with <c>ODBCTimeout=60</c>),
    /// its two <c>MSysACEs</c> rows, and all <c>MSysQueries</c> rows in encounter order, then spills <c>LvProp</c> to
    /// the 90-byte LVAL (<c>ODBCTimeout=60, MaxRecords=0</c>, shrinking the <c>MSysObjects</c> row in place and leaving
    /// the 56-byte vacated copy).</item>
    /// <item>Union queries flush <c>MSysQueries</c> TableDef counts and <c>MSysObjects.Flags = 0x80</c> immediately
    /// (+5 commits on page 0; +1 at Close). All other families emit +4 commits immediately and queue the 5th commit
    /// (<c>MSysQueries</c> TableDef counts and non-select <c>MSysObjects.Flags</c>) via
    /// <see cref="TransactionCoordinator.SetDeferredCatalogCommit"/> to flush at the next <c>CreateQueryDef</c> or
    /// <c>Database.Close</c> (+2 at Close).</item>
    /// </list>
    /// </summary>
    public SchemaOutcome CreateQueryDef(
        TransactionCoordinator workspace,
        CreateQueryDefRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        out int createdObjectId,
        ulong? initialDateUpdateBits = null)
    {
        createdObjectId = 0;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO CreateQueryDef inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateQueryDef while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (!IsValidName(request.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (request.Name.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO CreateQueryDef with a name longer than 64 characters is not recorded (r-dao-1-err-1/err-invalid-names only records TableDef)"), default, _pageCount);
        }
        if (_catalog.Entries.Any(e => e.ParentId == _catalog.TablesContainer && TablesContainerNamesEqual(e.Name, request.Name)))
        {
            return new SchemaOutcome(
                request.IsAdoDdl
                    ? new SchemaRefusal(null, $"ADO CREATE VIEW/PROCEDURE duplicate object '{request.Name}' error code is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-proc-create-exec-drop-accdb)")
                    : new SchemaRefusal(3012, null),
                default,
                _pageCount);
        }
        if (request.Rows.Count == 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CreateQueryDef with zero MSysQueries rows is not recorded"), default, _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }

        TryBuildMvfHelperQuery(request, out MvfHelperQueryPlan? mvfHelper, out SchemaRefusal? mvfRefusal);
        if (mvfRefusal is not null)
        {
            return new SchemaOutcome(mvfRefusal, default, _pageCount);
        }

        HashSet<int> usedIds = [.. _catalog.Entries.Select(e => e.Id)];
        int queryId = int.MinValue;
        while (usedIds.Contains(queryId))
        {
            if (queryId == -1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for a new query"), default, _pageCount);
            }
            queryId++;
        }
        int helperId = 0;
        if (mvfHelper is not null)
        {
            if (queryId == -1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for an MVF helper query"), default, _pageCount);
            }
            usedIds.Add(queryId);
            helperId = queryId + 1;
            while (usedIds.Contains(helperId))
            {
                if (helperId == -1)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for an MVF helper query"), default, _pageCount);
                }
                helperId++;
            }
        }

        bool isAdoDdl = request.IsAdoDdl;
        bool isUnion = request.Family == QueryFamily.Union;
        if (!isUnion && !isAdoDdl && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO CreateQueryDef while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 186, 235,
        // after-accdb-smp88-open, after-accdb-final-close, after-mdb-smp88-open, after-mdb-final-close):
        // shared ACCDB/Jet 4 MDB non-union, non-MVF DAO CreateQueryDef after a rolled-back statement activated
        // SharedRollbackExtent consumes from the active rollback extent (non-contiguously past freed rolled-back
        // page(s) or interior free pages) instead of editing page 1 directly.
        bool allowSharedRollbackExtent = !isAdoDdl && !isUnion && mvfHelper is null && !workspace.IsExclusiveSession(_cache) && workspace.Depth == 0;
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache, includeSharedRollbackExtent: allowSharedRollbackExtent);
        bool allowNonContiguousReserved = allowSharedRollbackExtent && workspace.HasActiveSharedRollbackExtent(_cache);
        bool useSessionExtentReservation = !workspace.HasGlobalMapAllocationOrReservation(_cache) && sessionReserved.Count == 0;
        DeferredCatalogCommit? priorQueryDeferred = null;
        if (!isAdoDdl
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && (priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef
                || (priorDeferred.Kind == DeferredCatalogCommitKind.TableDefAppend
                    && !isUnion
                    && !isJet4Mdb
                    && !workspace.IsExclusiveSession(_cache))))
        {
            // evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb (e22bb8ff55, after-create-qd3):
            // CreateQueryDef absorbs prior QueryDef (ACCDB/MDB) or pending shared ACCDB TableDefAppend in Commit 1.
            priorQueryDeferred = priorDeferred;
        }

        TableDefinition objects = _catalog.ObjectTable;
        int flagsFixedOffset = objects.Columns[Ordinal(objects, "Flags")].FixedOffset;
        // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1
        // calls 102-108, after-mdb-rel-delete-close -> after-mdb-union-qdef-close): shared Jet 4 MDB DAO
        // CreateQueryDef for a UNION/UNION ALL query reuses an interior free page (page 33 in a 34-page file)
        // for MSysQueries and allocates page 34 for its LVAL expression before reserving the 32-page extent tail.
        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 84-118,
        // after-setup -> after-mvf-qd): shared ACCDB DAO CreateQueryDef with an MVF helper query likewise reuses
        // interior free pages (pages 58-59 in a 68-page file) before reserving the extent tail.
        bool allowFreeInsideExtent = !isAdoDdl && !workspace.IsExclusiveSession(_cache)
            && ((isJet4Mdb && isUnion) || (!isJet4Mdb && mvfHelper is not null));
        ulong extent = _pageCount;
        RowId objectRow = default;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateQueryDef(
                p,
                request,
                queryId,
                mvfHelper,
                helperId,
                aces,
                queries,
                flagsFixedOffset,
                dateCreateBits,
                initialDateUpdateBits ?? dateCreateBits,
                dateUpdateBits,
                isUnion,
                sessionReserved,
                useSessionExtentReservation,
                allowFreeInsideExtent,
                allowNonContiguousReserved,
                priorQueryDeferred,
                out objectRow,
                out extent),
            allowPendingDeferredKind: priorQueryDeferred?.Kind);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        if (!Published(accepted))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }

        createdObjectId = queryId;
        if (priorQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        if (isAdoDdl)
        {
            // r-q50-jk44-ddl-vis/ddl-view-create-drop-*, ddl-proc-create-exec-drop-*:
            // ADO CREATE VIEW / CREATE PROCEDURE publishes in a single commit (+1 on 0xE02, no LvProp, no deferred commit).
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }

        int extraCommits = isUnion ? 4 : 3;
        for (int c = 0; c < extraCommits; c++)
        {
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Open = counterOpen,
                        Detail = $"DAO CreateQueryDef of {request.Name}: commit {c + 2} of {extraCommits + 1} failed after query rows were published: {counterDetail}",
                    },
                    Math.Max(extent, _cache.KnownExtentPages),
                    PublishedAny: true);
            }
        }

        if (!isUnion)
        {
            int totalQueryRows = (mvfHelper?.ParentRowsWithLink.Count ?? request.Rows.Count) + (mvfHelper?.HelperRows.Count ?? 0);
            int[] queryIndexIncrements = queries.PhysicalIndexes.Count > 0
                ? [.. Enumerable.Repeat(queries.PhysicalIndexes[0].Number, totalQueryRows)]
                : [];
            List<PageEdit> deferredEdits =
            [
                new PageEdit(queries.FirstPage, new TableDefUniqueCountsDelta(queryIndexIncrements, _d, rowCountDelta: totalQueryRows), PageRole.Catalog),
            ];
            List<LockResource> deferredFootprint =
            [
                new LockResource(queries.FirstPage, LockPurpose.TableDef),
            ];
            if (request.Family != QueryFamily.Select)
            {
                deferredEdits.Add(new PageEdit(objectRow.Page, new ObjectFlagsDelta(objectRow.Row, flagsFixedOffset, (int)request.Family, _d), PageRole.Data));
                deferredFootprint.Add(new LockResource(objectRow.Page, LockPurpose.DataPage));
            }
            workspace.SetDeferredCatalogCommit(
                _cache,
                new DeferredCatalogCommit(deferredEdits, deferredFootprint, queryId, (int)request.Family));
        }

        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// DAO <c>QueryDef.SQL</c> and <c>QueryDef.Connect</c> put on a saved query (W-07/saved-definition; qualified.md
    /// <c>R-CAT-1 CAT-Q r-q39</c>, <c>r-q45</c>; <c>evidence/r-q39-querydef-bytes/sql-put-accdb</c>,
    /// <c>evidence/r-q39-querydef-bytes/sql-put-mdb</c>, <c>evidence/r-q39-querydef-bytes/sql-put-type-change-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-mdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-sql-put-passthrough-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-lval-accdb</c>,
    /// <c>evidence/r-q45-querydef-stream-rollback/qd-sql-lval-roundtrip-mdb</c>): keeps the query's
    /// <c>Attribute 0x00</c> and <c>0xFF</c> rows in place, deletes its old clause rows in <c>ObjectIdAttribute</c>
    /// index order (retiring a dedicated SingleRow LVAL Expression page as <c>0x09</c> for Close), appends the new
    /// clause rows (allocating a fresh SingleRow LVAL page + 32-page page-1 reservation when introducing an external
    /// Expression on shared SELECT -&gt; SELECT), updates <c>MSysObjects.DateUpdate</c> immediately (+1 on page 0),
    /// and queues the deferred Close commit (+1 on page 0, plus +1 when returning released/reserved page-1 bits)
    /// updating <c>MSysQueries</c> TableDef <c>RowCount</c>/<c>UniqueEntryCount</c> and (on a family change)
    /// <c>MSysObjects.Flags</c>.
    /// </summary>
    public SchemaOutcome UpdateQueryDefSql(
        TransactionCoordinator workspace,
        UpdateQueryDefSqlRequest request,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "UpdateQueryDefSql while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindQuery(request.Name) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }
        workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred);
        DeferredCatalogCommit? priorQueryDeferred = priorDeferred is { Kind: DeferredCatalogCommitKind.QueryDef } ? priorDeferred : null;
        int currentFlags = priorQueryDeferred is { PendingQueryObjectId: int pid, PendingQueryFlags: int pf } && pid == entry.Id
            ? pf
            : entry.Flags;
        int existingFamilyFlags = currentFlags & 0xF0;
        bool fromPassThrough = existingFamilyFlags == (int)QueryFamily.PassThrough;
        bool toPassThrough = request.Family == QueryFamily.PassThrough;
        if (fromPassThrough || toPassThrough)
        {
            bool allowedPassThroughTransition =
                (existingFamilyFlags == (int)QueryFamily.Select && toPassThrough)
                || (fromPassThrough && toPassThrough)
                || (fromPassThrough && request.Family == QueryFamily.Select);
            if (!allowedPassThroughTransition)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO QueryDef.SQL/Connect put transitioning flags 0x{existingFamilyFlags:X2} -> {request.Family} with a pass-through query is not recorded (only SELECT <-> PassThrough and PassThrough -> PassThrough are recorded in evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb, qd-sql-put-passthrough-accdb)"), default, _pageCount);
            }
            if (workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL/Connect put on a pass-through query in an exclusive session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-sql-put-passthrough-accdb)"), default, _pageCount);
            }
            if (priorQueryDeferred is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL/Connect put on a pass-through query while a QueryDef deferred catalog commit is pending is not recorded (evidence/r-q45-querydef-stream-rollback/qd-put-connect-returns-accdb, qd-put-connect-returns-mdb, qd-sql-put-passthrough-accdb)"), default, _pageCount);
            }
        }
        bool toUnion = request.Family == QueryFamily.Union;
        if (request.Rows.Count < 3
            || request.Rows[0].Attribute != QueryAttributes.Start
            || request.Rows[1].Attribute != QueryAttributes.End)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put expects Start (0x00), End (0xFF), and at least one clause row"), default, _pageCount);
        }
        if (HasComplexJoinInRows(request.Rows))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: DAO QueryDef.SQL put to an MVF JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb"), default, _pageCount);
        }
        int newExternalLvalCount = 0;
        for (int i = 2; i < request.Rows.Count; i++)
        {
            if (request.Rows[i].Expression is { } expr)
            {
                int byteLen = expr.Length * 2;
                if (byteLen > LongValuePlan.SingleRowPayloadMax)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DAO QueryDef.SQL put with a chained (>1 page) LVAL Expression ({byteLen} bytes > {LongValuePlan.SingleRowPayloadMax}) is not recorded (qualified.md R-CAT-1 CAT-Q r-q45 Open)"), default, _pageCount);
                }
                if (byteLen > LongValuePlan.InlinePayloadMax)
                {
                    newExternalLvalCount++;
                }
            }
        }
        if (newExternalLvalCount > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO QueryDef.SQL put with {newExternalLvalCount} external LVAL Expression rows is not recorded (only 1 SingleRow LVAL Expression row is recorded in evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb)"), default, _pageCount);
        }
        if (newExternalLvalCount > 0)
        {
            if (existingFamilyFlags != (int)QueryFamily.Select || request.Family != QueryFamily.Select)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO QueryDef.SQL put introducing an external LVAL Expression on non-SELECT transition (0x{existingFamilyFlags:X2} -> {request.Family}) is not recorded (only SELECT -> SELECT is recorded in evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb, qd-sql-lval-to-lval-accdb, qd-sql-lval-roundtrip-mdb)"), default, _pageCount);
            }
            if (workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put introducing an external LVAL Expression in an exclusive session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb)"), default, _pageCount);
            }
            if (priorQueryDeferred is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put introducing an external LVAL Expression while a QueryDef deferred catalog commit is pending is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb)"), default, _pageCount);
            }
            if (workspace.HasGlobalMapAllocationOrReservation(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put introducing an external LVAL Expression after prior global-map allocation or extent reservation in the same session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb)"), default, _pageCount);
            }
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }
        if (!toUnion && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO QueryDef.SQL put while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }

        TableDefinition objects = _catalog.ObjectTable;
        int flagsFixedOffset = objects.Columns[Ordinal(objects, "Flags")].FixedOffset;
        int newFlags = (currentFlags & ~0xF0) | ((int)request.Family & 0xF0);
        int deletedClauseCount = 0;
        int insertedClauseCount = request.Rows.Count - 2;
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        bool hasGlobalMapAllocOrRes = workspace.HasGlobalMapAllocationOrReservation(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileUpdateQueryDefSql(p, entry, request, queries, dateUpdateBits, priorQueryDeferred, flagsFixedOffset, currentFlags, newFlags, toUnion, newExternalLvalCount, isExclusive, isJet4Mdb, hasGlobalMapAllocOrRes, out deletedClauseCount, out extent),
            allowPendingDeferredKind: DeferredCatalogCommitKind.QueryDef);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        if (!Published(accepted))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }

        if (priorQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        if (toUnion)
        {
            // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1):
            // rewriting to UNION commits MSysQueries TDEF counts + MSysObjects.Flags=0x80 immediately in Commit 1
            // and steps page-0 0xE02 +2 total via PublishCounterCommit (leaving no DeferredCatalogCommit).
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Open = counterOpen,
                        Detail = $"DAO QueryDef.SQL put to UNION on '{request.Name}': Commit 2 failed after Commit 1 was published: {counterDetail}",
                    },
                    Math.Max(extent, _cache.KnownExtentPages),
                    PublishedAny: true);
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }

        int netRowDelta = insertedClauseCount - deletedClauseCount;
        int[] queryIndexIncrements = queries.PhysicalIndexes.Count > 0
            ? [.. Enumerable.Repeat(queries.PhysicalIndexes[0].Number, insertedClauseCount)]
            : [];
        List<PageEdit> deferredEdits =
        [
            new PageEdit(queries.FirstPage, new TableDefUniqueCountsDelta(queryIndexIncrements, _d, rowCountDelta: netRowDelta), PageRole.Catalog),
        ];
        List<LockResource> deferredFootprint =
        [
            new LockResource(queries.FirstPage, LockPurpose.TableDef),
        ];
        if (newFlags != currentFlags)
        {
            deferredEdits.Add(new PageEdit(entry.Root.Page, new ObjectFlagsDelta(entry.Root.Row, flagsFixedOffset, newFlags, _d), PageRole.Data));
            deferredFootprint.Add(new LockResource(entry.Root.Page, LockPurpose.DataPage));
        }
        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(deferredEdits, deferredFootprint, entry.Id, newFlags));

        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// DAO <c>QueryDefs.Delete(name)</c> on a saved query (W-07/saved-definition, stretch 2; qualified.md
    /// <c>R-CAT-1 CAT-Q r-q39</c>; <c>evidence/r-q39-querydef-bytes/delete-querydef-accdb</c>, <c>delete-querydef-mdb</c>,
    /// <c>delete-then-create-accdb</c>): deletes the query's <c>MSysObjects</c> row (releasing its emptied single-page
    /// <c>LvProp</c> LVAL page as kind <c>0x09</c>, clearing its page-6 owned/free bits immediately, and queueing its
    /// page-1 bit for Close), its <c>MSysACEs</c> rows, and all of its <c>MSysQueries</c> rows in
    /// <c>ObjectIdAttribute</c> index order (keeping the emptied <c>MSysQueries</c> data page owned as kind <c>0x01</c>).
    /// </summary>
    public SchemaOutcome DeleteQueryDef(TransactionCoordinator workspace, string name, out int deletedObjectId, bool isAdoDdl = false)
    {
        deletedObjectId = 0;
        if (FileRefusal(allowJet4Mdb: true) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 1 || (isAdoDdl && workspace.Depth > 0))
        {
            return new SchemaOutcome(
                new SchemaRefusal(
                    null,
                    isAdoDdl
                        ? "ADO DROP VIEW/PROCEDURE inside BeginTrans is not recorded"
                        : "DAO QueryDefs.Delete inside nested BeginTrans (Depth > 1) is not recorded (r-q60-ready-gate/querydef-delete-shared-lvprop-accdb)"),
                default,
                _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DeleteQueryDef while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindQuery(name) is not { } entry)
        {
            return new SchemaOutcome(
                isAdoDdl
                    ? new SchemaRefusal(null, $"ADO DROP VIEW/PROCEDURE missing object '{name}' error code is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-proc-create-exec-drop-accdb)")
                    : new SchemaRefusal(3265, null),
                default,
                _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }

        workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred);
        DeferredCatalogCommit? priorQueryDeferred = workspace.Depth == 0 && priorDeferred is { Kind: DeferredCatalogCommitKind.QueryDef } ? priorDeferred : null;
        bool freedChainExpression = false;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDeleteQueryDef(p, entry, aces, queries, priorQueryDeferred, out freedChainExpression, isAdoDdl),
            allowPendingDeferredKind: workspace.Depth == 0 ? DeferredCatalogCommitKind.QueryDef : null);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        bool published = Published(accepted);
        if (accepted.Accepted)
        {
            deletedObjectId = entry.Id;
        }
        if (published && workspace.Depth == 0)
        {
            if (priorQueryDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (freedChainExpression && !isAdoDdl && workspace.Depth == 0)
            {
                // evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb (after-del-qexpr-open, pg8):
                // deleting a QueryDef whose MSysQueries.Expression is a chained LVAL frees its chain pages
                // immediately on page 1 and steps page-0 0xE02 +2 total.
                (MutationOpen ccOpen, string? ccDetail) = workspace.PublishCounterCommit(_cache);
                if (ccOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, accepted with { Open = ccOpen, Detail = ccDetail }, _pageCount, PublishedAny: true);
                }
            }
            if (isAdoDdl)
            {
                // evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb (step 110 after-drop-close):
                // ADO DROP VIEW / DROP PROCEDURE steps page-0 0xE02 +1 at Connection.Close even when page 1 does not change.
                workspace.MarkCloseCommitRequired(_cache);
            }
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: published);
    }

    private CatalogEntry? FindQuery(string name) =>
        _catalog.Entries.FirstOrDefault(e => e.Type == QueryObjectType && !QueryCatalog.IsInternalMvfHelper(e) && e.ParentId == _catalog.TablesContainer && TablesContainerNamesEqual(e.Name, name));

    private CompiledChange CompileUpdateQueryDefSql(
        FileParticipant p,
        CatalogEntry entry,
        UpdateQueryDefSqlRequest request,
        TableDefinition queries,
        ulong dateUpdateBits,
        DeferredCatalogCommit? priorDeferred,
        int flagsFixedOffset,
        int currentFlags,
        int newFlags,
        bool toUnion,
        int newExternalLvalCount,
        bool isExclusive,
        bool isJet4Mdb,
        bool hasGlobalMapAllocOrRes,
        out int deletedClauseCount,
        out ulong extent)
    {
        deletedClauseCount = 0;
        extent = _pageCount;
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        using (RowView? objResolved = RowResolver.Resolve(source, _d, entry.Root, out TraversalFailure? objFailure))
        {
            if (objResolved is not { } objRow)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            }
            if (objRow.Data != objRow.Root)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} is an overflow row: updating it is not recorded");
            }
        }

        if (!ReadQueryRowsInIndexOrder(source, queries, entry.Id, out List<ExistingQueryRow> existingRows, out string? readFailure))
        {
            return NotWritten(readFailure!);
        }
        int startCount = 0;
        int endCount = 0;
        int oldExternalLvalCount = 0;
        List<ExistingQueryRow> clauseRows = [];
        foreach (ExistingQueryRow qr in existingRows)
        {
            if (qr.IsOverflow)
            {
                return NotWritten($"query '{entry.Name}' MSysQueries row {qr.Root} is an overflow row: updating it is not recorded");
            }
            if (qr.Attribute == QueryAttributes.Start)
            {
                startCount++;
                continue;
            }
            if (qr.Attribute == QueryAttributes.End)
            {
                endCount++;
                continue;
            }
            if (qr.Attribute == QueryAttributes.MvfHelperLink)
            {
                return NotWritten($"query '{entry.Name}' has an internal MVF helper query (Attribute 0x0C): updating its SQL is not recorded");
            }
            if (qr.HasChainExpression)
            {
                return NotWritten($"query '{entry.Name}' holds a chained (>1 page) LVAL Expression on row {qr.Root}: replacing it is not recorded (qualified.md R-CAT-1 CAT-Q r-q45 Open)");
            }
            if (qr.HasExternalExpression)
            {
                oldExternalLvalCount++;
            }
            clauseRows.Add(qr);
        }
        if (startCount != 1 || endCount != 1)
        {
            return NotWritten($"query '{entry.Name}' has {startCount} Start (0x00) and {endCount} End (0xFF) rows in MSysQueries: expected exactly 1 of each (r-q39)");
        }
        if (oldExternalLvalCount > 1)
        {
            return NotWritten($"query '{entry.Name}' holds {oldExternalLvalCount} external LVAL Expression rows: replacing multiple external LVAL Expression rows is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb)");
        }
        if (oldExternalLvalCount > 0)
        {
            if ((currentFlags & 0xF0) != (int)QueryFamily.Select || request.Family != QueryFamily.Select)
            {
                return NotWritten($"query '{entry.Name}' replacing an external LVAL Expression on non-SELECT transition (0x{currentFlags & 0xF0:X2} -> {request.Family}) is not recorded (only SELECT -> SELECT is recorded in evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb, qd-sql-lval-to-lval-accdb, qd-sql-lval-roundtrip-mdb)");
            }
            if (isJet4Mdb && newExternalLvalCount > 0)
            {
                return NotWritten($"query '{entry.Name}' replacing an external LVAL Expression with another external LVAL Expression on Jet 4 MDB is not recorded (only ACCDB LVAL -> LVAL is recorded in evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-lval-accdb)");
            }
            if (isExclusive)
            {
                return NotWritten($"query '{entry.Name}' replacing an external LVAL Expression in an exclusive session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb)");
            }
            if (priorDeferred is not null)
            {
                return NotWritten($"query '{entry.Name}' replacing an external LVAL Expression while a QueryDef deferred catalog commit is pending is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb)");
            }
            if (hasGlobalMapAllocOrRes)
            {
                return NotWritten($"query '{entry.Name}' replacing an external LVAL Expression after prior global-map allocation or extent reservation in the same session is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb)");
            }
        }

        var allocator = new PageAllocator(_cache, _d, _pageCount);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = newExternalLvalCount > 0;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure))
        {
            return NotWritten(captureFailure);
        }

        if (!work.SetDateUpdate(this, entry, dateUpdateBits, extent: _pageCount))
        {
            return work.NotWritten();
        }
        if (toUnion && newFlags != currentFlags)
        {
            if (!work.Apply(new PageEdit(entry.Root.Page, new ObjectFlagsDelta(entry.Root.Row, flagsFixedOffset, newFlags, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }

        List<uint> releasedAtClose = [];
        foreach (ExistingQueryRow oldClause in clauseRows)
        {
            int releasedBefore = releasedAtClose.Count;
            if (!work.Delete(this, queries, oldClause.Root, extent: _pageCount, deferTableDefCounts: !toUnion, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
            int rowRetired = releasedAtClose.Count - releasedBefore;
            int expectedRowRetired = oldClause.HasExternalExpression ? 1 : 0;
            if (rowRetired != expectedRowRetired)
            {
                return NotWritten(
                    expectedRowRetired == 0
                        ? $"DAO QueryDef.SQL put on '{entry.Name}' retired {rowRetired} MSysQueries page(s) while deleting inline clause row {oldClause.Root}: retiring an emptied MSysQueries page on SQL put is not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open)"
                        : $"DAO QueryDef.SQL put on '{entry.Name}' retired {rowRetired} LVAL page(s) for external LVAL Expression row {oldClause.Root}: replacing a shared or multi-page LVAL Expression on SQL put is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-lval-to-inline-accdb)");
            }
        }
        deletedClauseCount = clauseRows.Count;

        for (int i = 2; i < request.Rows.Count; i++)
        {
            int allocBefore = allocator.AllocatedCount;
            bool expectsLvalAlloc = request.Rows[i].Expression is { } rowExpr && rowExpr.Length * 2 > LongValuePlan.InlinePayloadMax;
            NativeValue[] qRow = BuildQueryRowValues(queries, entry.Id, request.Rows[i]);
            if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: !toUnion))
            {
                return work.NotWritten();
            }
            int rowAllocated = allocator.AllocatedCount - allocBefore;
            int expectedRowAllocated = expectsLvalAlloc ? 1 : 0;
            if (rowAllocated != expectedRowAllocated)
            {
                return NotWritten(
                    expectedRowAllocated == 0
                        ? $"DAO QueryDef.SQL put on '{entry.Name}' allocated {rowAllocated} page(s) while inserting inline clause row {i}: page splits on SQL put are not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open)"
                        : $"DAO QueryDef.SQL put on '{entry.Name}' allocated {rowAllocated} page(s) for external LVAL Expression row {i}: reusing an existing LVAL page or splitting data/index pages on LVAL SQL put is not recorded (evidence/r-q45-querydef-stream-rollback/qd-sql-inline-to-lval-accdb, qd-sql-lval-to-lval-accdb)");
            }
        }

        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0)
        {
            if (!CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
            {
                return NotWritten($"DAO QueryDef.SQL put on '{entry.Name}' allocated LVAL page(s) outside the 32-page reservation block anchored at {firstFreeBefore}: spilling past the block on LVAL SQL put is not recorded");
            }
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }

        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent);
    }

    private CompiledChange CompileDeleteQueryDef(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition aces,
        TableDefinition queries,
        DeferredCatalogCommit? priorDeferred,
        out bool freedChainExpression,
        bool isAdoDdl = false)
    {
        freedChainExpression = false;
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);
        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];

        using (RowView? objResolved = RowResolver.Resolve(source, _d, entry.Root, out TraversalFailure? objFailure))
        {
            if (objResolved is not { } objRow)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            }
            if (objRow.Data != objRow.Root)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} is an overflow row: deleting it is not recorded");
            }
            if (!RowEnvelope.TryOpen(objRow.Body, _d, out RowEnvelope env, out string? envFail))
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root}: {envFail}");
            }
            int knownFixedEnd = objects.KnownFixedEnd(env.ColumnCount, _d);
            if (isAdoDdl)
            {
                ColumnDescriptor lvExtraCol = objects.Columns[Ordinal(objects, "LvExtra")];
                FieldRead lvExtraRead = env.ReadField(lvExtraCol, knownFixedEnd);
                if (lvExtraRead.Outcome != FieldOutcome.Null)
                {
                    return NotWritten($"query '{entry.Name}' has non-Null MSysObjects.LvExtra ({lvExtraRead.Outcome}): deleting an ADO view/procedure with compiled LvExtra LVAL bytes is not recorded");
                }
            }
            FieldRead lvRead = env.ReadField(lvPropCol, knownFixedEnd);
            if (!(isAdoDdl && lvRead.Outcome == FieldOutcome.Null))
            {
                string? lvPlanFail = null;
                if (lvRead.Outcome != FieldOutcome.Bytes
                    || LongValuePlan.Inspect(objRow.Body[lvRead.Start..lvRead.End], out lvPlanFail) is not { } lvPlan
                    || lvPlan.Form != LongValueForm.SingleRow)
                {
                    return NotWritten($"query '{entry.Name}' MSysObjects.LvProp is not a single-page LVAL ({(lvRead.Outcome == FieldOutcome.Bytes ? lvPlanFail ?? "non-SingleRow" : lvRead.Outcome.ToString())}): only single-page LVAL LvProp deletion is recorded (qualified.md R-CAT-1 CAT-Q r-q39)");
                }
            }
        }

        if (!ReadQueryRowsInIndexOrder(source, queries, entry.Id, out List<ExistingQueryRow> queryRows, out string? readFailure))
        {
            return NotWritten(readFailure!);
        }
        foreach (ExistingQueryRow qr in queryRows)
        {
            if (qr.IsOverflow)
            {
                return NotWritten($"query '{entry.Name}' MSysQueries row {qr.Root} is an overflow row: deleting it is not recorded");
            }
            if (qr.Attribute == QueryAttributes.MvfHelperLink)
            {
                return NotWritten($"query '{entry.Name}' has an internal MVF helper query (Attribute 0x0C): deleting it is not recorded");
            }
        }

        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? aceReadFailure, p.Overlay);
        if (aceRows is null)
        {
            return NotWritten("MSysACEs: " + aceReadFailure);
        }

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        List<uint> releasedAtClose = [];
        if (!work.Delete(this, objects, entry.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == entry.Id))
        {
            if (!work.Delete(this, aces, ace.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        foreach (ExistingQueryRow qr in queryRows)
        {
            if (!work.Delete(this, queries, qr.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
            freedChainExpression |= qr.HasChainExpression;
        }
        return work.Change(_cache, releasedAtClose);
    }

    private readonly record struct ExistingQueryRow(RowId Root, byte Attribute, bool IsOverflow, bool HasExternalExpression, bool HasChainExpression = false);

    /// <summary>
    /// Walk <c>MSysQueries</c>'s <c>ObjectIdAttribute</c> index for <paramref name="objectId"/> in exact B-tree order
    /// (<c>(ObjectId, Attribute, Order)</c>), matching ACE's deletion order in
    /// <c>evidence/r-q39-querydef-bytes/delete-querydef-*</c> and <c>sql-put-*</c>.
    /// </summary>
    private bool ReadQueryRowsInIndexOrder(
        PageSource source,
        TableDefinition queries,
        int objectId,
        out List<ExistingQueryRow> rows,
        out string? failure)
    {
        rows = [];
        failure = null;
        if (queries.PhysicalIndexes.Count == 0)
        {
            failure = "MSysQueries TableDef defines no physical index";
            return false;
        }
        PhysicalIndex phys = queries.PhysicalIndexes[0];
        ColumnDescriptor objectIdCol = queries.Columns[Ordinal(queries, "ObjectId")];
        ColumnDescriptor attributeCol = queries.Columns[Ordinal(queries, "Attribute")];
        ColumnDescriptor expressionCol = queries.Columns[Ordinal(queries, "Expression")];
        if (phys.Columns.Count == 0 || phys.Columns[0].PhysicalNumber != objectIdCol.PhysicalNumber)
        {
            failure = "MSysQueries physical index 0 does not lead with ObjectId";
            return false;
        }
        byte[]? prefix = IndexEntryInsert.EncodeKey([objectIdCol], [phys.Columns[0]], [Long(objectId)], out string? keyFailure);
        if (prefix is null)
        {
            failure = $"MSysQueries ObjectId key: {keyFailure}";
            return false;
        }
        var navigator = new IndexNavigator(source, _d, phys, queries.FirstPage);
        for (IndexPosition? pos = navigator.LowerBound(KeyBound.Low(prefix));
             pos is { } at && navigator.KeyMatches(at, KeyBound.Low(prefix));
             pos = navigator.Next(at))
        {
            using RowView? resolved = RowResolver.Resolve(source, _d, at.Row, out TraversalFailure? resolveFailure);
            if (resolved is not { } row)
            {
                failure = $"MSysQueries row {at.Row} cannot be read: {resolveFailure?.Predicate ?? "deleted"}";
                return false;
            }
            bool isOverflow = row.Data != row.Root;
            NativeValue attrVal = FieldDecoder.Read(row, queries, attributeCol, source, _d);
            if (attrVal.Kind != NativeKind.Byte)
            {
                failure = $"MSysQueries row {at.Row} Attribute has unexpected kind {attrVal.Kind}";
                return false;
            }
            bool hasExternalExpression = false;
            bool hasChainExpression = false;
            if (!isOverflow && RowEnvelope.TryOpen(row.Body, _d, out RowEnvelope env, out string? envFailure))
            {
                int knownFixedEnd = queries.KnownFixedEnd(env.ColumnCount, _d);
                FieldRead exprRead = env.ReadField(expressionCol, knownFixedEnd);
                if (exprRead.Outcome == FieldOutcome.Malformed)
                {
                    failure = $"MSysQueries row {at.Row} Expression: {exprRead.Failure}";
                    return false;
                }
                if (exprRead.Outcome == FieldOutcome.Bytes)
                {
                    if (LongValuePlan.Inspect(row.Body[exprRead.Start..exprRead.End], out string? planFailure) is not { } plan)
                    {
                        failure = $"MSysQueries row {at.Row} Expression: {planFailure}";
                        return false;
                    }
                    hasExternalExpression = plan.Form != LongValueForm.Inline;
                    hasChainExpression = plan.Form == LongValueForm.Chain;
                }
            }
            else if (!isOverflow)
            {
                failure = $"MSysQueries row {at.Row} envelope could not be opened";
                return false;
            }
            rows.Add(new ExistingQueryRow(at.Row, (byte)attrVal.Integer, isOverflow, hasExternalExpression, hasChainExpression));
        }
        if (navigator.LastFailure is { } navFailure)
        {
            failure = $"MSysQueries index traversal: {navFailure.Predicate}";
            return false;
        }
        return true;
    }

    private static NativeValue[] BuildQueryRowValues(TableDefinition queries, int queryId, QueryRow qr)
    {
        NativeValue[] qRow = new NativeValue[queries.Columns.Count];
        Array.Fill(qRow, NativeValue.Null);
        Set(queries, qRow, "ObjectId", Long(queryId));
        Set(queries, qRow, "Attribute", new NativeValue(NativeKind.Byte) { Integer = qr.Attribute });
        if (qr.Expression is not null)
        {
            Set(queries, qRow, "Expression", new NativeValue(NativeKind.Text) { Text = qr.Expression });
        }
        if (qr.Flag is { } flag)
        {
            Set(queries, qRow, "Flag", new NativeValue(NativeKind.Integer) { Integer = flag });
        }
        if (qr.LvExtra is { } lvExtra)
        {
            Set(queries, qRow, "LvExtra", Long(lvExtra));
        }
        if (qr.Name1 is not null)
        {
            Set(queries, qRow, "Name1", new NativeValue(NativeKind.Text) { Text = qr.Name1 });
        }
        if (qr.Name2 is not null)
        {
            Set(queries, qRow, "Name2", new NativeValue(NativeKind.Text) { Text = qr.Name2 });
        }
        if (qr.Order is not null)
        {
            Set(queries, qRow, "Order", new NativeValue(NativeKind.Binary) { Bytes = qr.Order });
        }
        return qRow;
    }

    private CompiledChange CompileCreateQueryDef(
        FileParticipant p,
        CreateQueryDefRequest request,
        int queryId,
        MvfHelperQueryPlan? mvfHelper,
        int helperId,
        TableDefinition aces,
        TableDefinition queries,
        int flagsFixedOffset,
        ulong dateCreateBits,
        ulong initialDateUpdateBits,
        ulong finalDateUpdateBits,
        bool isUnion,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowFreeInsideExtent,
        bool allowNonContiguousReserved,
        DeferredCatalogCommit? priorDeferred,
        out RowId objectRow,
        out ulong extent)
    {
        objectRow = default;
        extent = _pageCount;
        var work = new Work(p);

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);

        var allocator = new PageAllocator(
            _cache,
            _d,
            _pageCount,
            sessionReserved,
            allowNonContiguousReserved: allowNonContiguousReserved,
            allowInteriorReserved: allowNonContiguousReserved);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: allowFreeInsideExtent))
        {
            return NotWritten(captureFailure);
        }

        bool isAdoDdl = request.IsAdoDdl;
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] objRow = new NativeValue[objects.Columns.Count];
        Array.Fill(objRow, NativeValue.Null);
        Set(objects, objRow, "Id", Long(queryId));
        Set(objects, objRow, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, objRow, "Name", new NativeValue(NativeKind.Text) { Text = request.Name });
        Set(objects, objRow, "Type", new NativeValue(NativeKind.Integer) { Integer = QueryObjectType });
        Set(objects, objRow, "Flags", Long(isAdoDdl ? (0x10000000 | (int)request.Family) : 0));
        Set(objects, objRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, objRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = isAdoDdl ? finalDateUpdateBits : initialDateUpdateBits });
        Set(objects, objRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!isAdoDdl)
        {
            Set(objects, objRow, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = InitialQueryLvProp });
        }
        if (!work.Insert(this, objects, objRow, out objectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return work.NotWritten();
        }

        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long(queryId));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }
        }

        IReadOnlyList<QueryRow> parentRows = mvfHelper?.ParentRowsWithLink ?? request.Rows;
        foreach (QueryRow qr in parentRows)
        {
            NativeValue[] qRow = BuildQueryRowValues(queries, queryId, qr);
            if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: !isUnion && !isAdoDdl))
            {
                return work.NotWritten();
            }
        }

        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!isAdoDdl)
        {
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                objectRow,
                FinalQueryLvPropMaps,
                finalDateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true,
                deferExtentReservation: true))
            {
                return work.NotWritten();
            }

            if (isUnion)
            {
                if (!work.Apply(new PageEdit(objectRow.Page, new ObjectFlagsDelta(objectRow.Row, flagsFixedOffset, (int)QueryFamily.Union, _d), PageRole.Data)))
                {
                    return work.NotWritten();
                }
            }
        }

        if (mvfHelper is not null)
        {
            NativeValue[] helperObjRow = new NativeValue[objects.Columns.Count];
            Array.Fill(helperObjRow, NativeValue.Null);
            Set(objects, helperObjRow, "Id", Long(helperId));
            Set(objects, helperObjRow, "ParentId", Long(_catalog.TablesContainer!.Value));
            Set(objects, helperObjRow, "Name", new NativeValue(NativeKind.Text) { Text = mvfHelper.HelperName });
            Set(objects, helperObjRow, "Type", new NativeValue(NativeKind.Integer) { Integer = QueryObjectType });
            Set(objects, helperObjRow, "Flags", Long(QueryCatalog.InternalMvfHelperFlags));
            Set(objects, helperObjRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
            Set(objects, helperObjRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = initialDateUpdateBits });
            Set(objects, helperObjRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
            Set(objects, helperObjRow, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = InitialQueryLvProp });
            if (!work.Insert(this, objects, helperObjRow, out RowId helperObjectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }

            foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
            {
                NativeValue[] ace = new NativeValue[aces.Columns.Count];
                Array.Fill(ace, NativeValue.Null);
                Set(aces, ace, "ObjectId", Long(helperId));
                Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
                Set(aces, ace, "ACM", Long(acm));
                Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
                if (!work.Insert(this, aces, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
                {
                    return work.NotWritten();
                }
            }

            foreach (QueryRow qr in mvfHelper.HelperRows)
            {
                NativeValue[] qRow = BuildQueryRowValues(queries, helperId, qr);
                if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: true))
                {
                    return work.NotWritten();
                }
            }

            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                helperObjectRow,
                FinalQueryLvPropMaps,
                finalDateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true,
                deferExtentReservation: true))
            {
                return work.NotWritten();
            }
        }

        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }

        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }

        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent);
    }

    /// <summary>
    /// Compile one DAO field-property commit on the newly created table's MSysObjects row
    /// (evidence/r-q11-ddl-closure/append-dao, evidence/r-q15-ddl-open/lv-dao-name-8,
    /// evidence/r-q15-ddl-open/lv-dao-fields-*, evidence/r-q15-ddl-open/columns-z-a-dao,
    /// evidence/r-q26-column-order/dao-*, evidence/r-q28-schema-write-open/dao-*): writes <c>LvProp</c> for the first
    /// <paramref name="fieldCount"/> fields in definition order (<c>Required = False</c> each) and sets <c>DateUpdate</c>.
    /// <list type="bullet">
    /// <item>Blobs &lt;= 64 bytes (<see cref="LongValuePlan.InlinePayloadMax"/>) stay inline on the MSysObjects data page
    /// without touching page 6 (<c>dao-fields-1-p6</c>, <c>dao-first7-2fields</c>).</item>
    /// <item>Blobs &gt; 64 bytes spill to an LVAL page, setting the page's bit in MSysObjects.LvProp's owned and free maps
    /// on page 6 (<c>dao-fields-2-p6</c>, <c>dao-name-8-p6</c>).</item>
    /// <item>Subsequent commits append the larger blob on the same LVAL page and delete the prior slot (compacting the live
    /// slot upward, leaving an unzeroed copy below it: <c>dao-fields-5..20</c>, <c>dao-first8-*</c>, <c>dao-long30-24..25</c>)
    /// while <c>free &gt;= blob.Length + 2</c>.</item>
    /// <item>When the LVAL page lacks room (<c>free &lt; blob.Length + 2</c>: <c>dao-long30-26</c>, <c>dao-long30-27</c>),
    /// the new blob goes to slot 0 of a fresh LVAL page, the emptied old page is deleted and marked released
    /// (<c>0x09</c>), page 6's owned and free map bits move from the old page to the new page, and the old page is queued
    /// in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 frees it at Close without reusing it earlier in the session.</item>
    /// </list>
    /// </summary>
    private CompiledChange CompileDaoPropertyStep(
        FileParticipant p,
        RowId objectRow,
        DaoPropertyStep propStep,
        ulong dateUpdateBits,
        ulong currentExtent,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowSharedLvalPage,
        out ulong extent,
        bool allowSharedLvalSpill = false,
        bool reusableExtentSession = false)
    {
        extent = currentExtent;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, currentExtent, sessionReserved, reusableExtentSession: reusableExtentSession);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propStep.Maps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: propStep.Names,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: allowSharedLvalPage,
            allowSharedLvalSpill: allowSharedLvalSpill))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(currentExtent, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Shared <c>MSysObjects.LvProp</c> writer for per-field column properties used by DAO <c>TableDefs.Append</c>
    /// (separate per-field commits with <see cref="DaoFieldRequired"/>) and SQL/ADO <c>CREATE TABLE ... NOT NULL</c>
    /// (per-required-column steps inside the single create commit with <see cref="SqlFieldRequired"/>;
    /// evidence/r-q15-ddl-open/lv-sql-notnull-*, evidence/r-q34-ddl-sweep/nn-*). Delegates to the one
    /// <see cref="ApplyObjectProperties"/> writer.
    /// </summary>
    private bool ApplyFieldProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        IReadOnlyList<NewField> fields,
        int fieldCount,
        StoredProperty property,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        bool allowSharedLvalPage = false,
        bool deferExtentReservation = false)
    {
        PropertyMap[] propMaps = new PropertyMap[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            propMaps[i] = new PropertyMap(PropertySectionKind.ColumnValues, fields[i].Name, [property]);
        }
        return ApplyObjectProperties(
            work,
            overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            allowSharedLvalPage: allowSharedLvalPage,
            deferExtentReservation: deferExtentReservation);
    }

    /// <summary>
    /// Write <c>FCMinReadVer</c>, <c>FCMinWriteVer</c>, and <c>FCMinDesignVer</c> incrementally onto the new table's
    /// <c>MSysObjects.LvProp</c> (<c>evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*</c>,
    /// <c>ext-datetime2-create-accdb-*</c>, <c>ext-both-accdb-dao</c>,
    /// <c>evidence/r-q36-publication-bytes/create-nullfix-ext-accdb</c>): 3 incremental slots for a single extended
    /// type, or 3 for <c>BIGINT</c> followed by 3 updates to <c>DATETIME2</c> (6 slots total) when a table declares
    /// <c>BIGINT</c> then <c>DATETIME2</c>, reusing a sole free <c>MSysObjects.LvProp</c> LVAL page when present.
    /// </summary>
    private bool ApplyFeatureVersionProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        bool hasBigInt,
        bool hasDateTime2,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        bool useSessionExtentReservation = false,
        List<uint>? reservedExtentPages = null,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null)
    {
        PropertyMap? existingFeatureMap = baseMaps?.FirstOrDefault(m =>
            m.Kind == PropertySectionKind.ObjectValues
            && m.MapName.Length == 0
            && m.Properties.Count == FeatureMinVersionNames.Length
            && Enumerable.Range(0, FeatureMinVersionNames.Length).All(idx =>
                string.Equals(m.Properties[idx].Name, FeatureMinVersionNames[idx], StringComparison.Ordinal)));
        if (existingFeatureMap is not null && !hasBigInt && hasDateTime2)
        {
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 24,
            // accdb-seeded page 49 slots 0..4 deleted, slot 5 live 16.0.12600.10000): update the existing BigInt
            // FCMin*Ver ObjectValues section in place across 3 steps (slots 3, 4, 5).
            List<PropertyMap> otherMaps = [.. baseMaps!.Where(m => !ReferenceEquals(m, existingFeatureMap))];
            List<StoredProperty> upgradeProps = [.. existingFeatureMap.Properties];
            List<string>? upgradeNames = baseNames is { Count: > 0 } ? [.. baseNames] : null;
            for (int i = 0; i < FeatureMinVersionNames.Length; i++)
            {
                upgradeProps[i] = FeatureVersionProperty(FeatureMinVersionNames[i], DateTime2MinVersion);
                PropertyMap[] maps = [.. otherMaps, new PropertyMap(PropertySectionKind.ObjectValues, "", [.. upgradeProps])];
                if (!ApplyObjectProperties(
                    work,
                    overlay,
                    allocator,
                    objectRow,
                    maps,
                    dateUpdateBits,
                    releasedAtClose,
                    explicitNames: upgradeNames,
                    useSessionExtentReservation: i == 0 && useSessionExtentReservation,
                    reservedExtentPages: i == 0 ? reservedExtentPages : null,
                    allowSharedLvalPage: true))
                {
                    return false;
                }
            }
            return true;
        }
        string firstVersion = hasBigInt ? BigIntMinVersion : DateTime2MinVersion;
        List<StoredProperty> props = [];
        List<string>? stepNames = baseNames is { Count: > 0 } ? [.. baseNames] : null;
        for (int i = 0; i < FeatureMinVersionNames.Length; i++)
        {
            props.Add(FeatureVersionProperty(FeatureMinVersionNames[i], firstVersion));
            if (stepNames is not null && !stepNames.Contains(FeatureMinVersionNames[i], StringComparer.Ordinal))
            {
                stepNames.Add(FeatureMinVersionNames[i]);
            }
            PropertyMap[] maps = [.. (baseMaps ?? []), new PropertyMap(PropertySectionKind.ObjectValues, "", [.. props])];
            if (!ApplyObjectProperties(
                work,
                overlay,
                allocator,
                objectRow,
                maps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: stepNames,
                useSessionExtentReservation: i == 0 && useSessionExtentReservation,
                reservedExtentPages: i == 0 ? reservedExtentPages : null,
                allowSharedLvalPage: true))
            {
                return false;
            }
        }
        if (hasBigInt && hasDateTime2)
        {
            for (int i = 0; i < FeatureMinVersionNames.Length; i++)
            {
                props[i] = FeatureVersionProperty(FeatureMinVersionNames[i], DateTime2MinVersion);
                PropertyMap[] maps = [.. (baseMaps ?? []), new PropertyMap(PropertySectionKind.ObjectValues, "", [.. props])];
                if (!ApplyObjectProperties(work, overlay, allocator, objectRow, maps, dateUpdateBits, releasedAtClose, explicitNames: stepNames, allowSharedLvalPage: true))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// The one shared <c>MSysObjects.LvProp</c> writer and LVAL spill path used by DAO <c>TableDefs.Append</c>,
    /// SQL/ADO <c>CREATE TABLE ... NOT NULL</c>, ADO <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK</c>, and DAO
    /// <c>Field.ValidationRule</c> / <c>Field.ValidationText</c> puts
    /// (evidence/r-q15-ddl-open/lv-*, evidence/r-q28-schema-write-open/dao-*, evidence/r-q34-ddl-sweep/nn-*, alt-check-*,
    /// evidence/r-q37-valrule-put/*).
    /// </summary>
    private bool ApplyObjectProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        IReadOnlyList<string>? explicitNames = null,
        bool useSessionExtentReservation = false,
        bool allowShrinkToInline = false,
        bool allowTwoPageChain = false,
        bool refuse65ByteBlob = false,
        List<uint>? reservedExtentPages = null,
        uint? longValueTicks = null,
        bool allowSharedLvalPage = false,
        bool deferExtentReservation = false,
        bool updateDateUpdate = true,
        bool allowMultiPageChain = false,
        bool allowSingleRowToChain = false,
        bool allowInteriorReservedPages = false,
        List<uint>? retiredChainPages = null,
        bool isExclusiveSession = false,
        bool allowFreeInsideExtent = false,
        int? updatedFlags = null,
        bool allowSharedLvalSpill = false)
    {
        TableDefinition objects = _catalog.ObjectTable;
        var source = new PageSource(_cache, overlay);
        using RowView? resolved = RowResolver.Resolve(source, _d, objectRow, out TraversalFailure? failure);
        if (resolved is not { } row)
        {
            work.Fail($"MSysObjects row {objectRow} cannot be read: {failure?.Predicate ?? "deleted"}");
            return false;
        }
        RowId existingDataRow = row.Data;
        bool wasOverflowed = existingDataRow != row.Root;
        ReadOnlySpan<byte> body = row.Body;
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope envelope, out string? envFailure))
        {
            work.Fail($"MSysObjects row {objectRow}: {envFailure}");
            return false;
        }
        if (envelope.ColumnCount != objects.MaxColumns)
        {
            work.Fail($"MSysObjects row {objectRow} records {envelope.ColumnCount} of {objects.MaxColumns} columns");
            return false;
        }

        byte[] blob = explicitNames is null
            ? PropertyBlob.Encode(propMaps)
            : PropertyBlob.Encode(explicitNames, propMaps);
        if (refuse65ByteBlob && blob.Length == LongValuePlan.InlinePayloadMax + 1)
        {
            work.Fail("table property blob is 65 bytes (64 is inline and 66 is a single-row LVAL page; 65 bytes is not recorded: qualified.md r-q37 Open)");
            return false;
        }
        if (blob.Length > LongValuePlan.SingleRowPayloadMax)
        {
            if (!allowTwoPageChain && !allowMultiPageChain && !allowSingleRowToChain)
            {
                work.Fail($"table property blob ({blob.Length} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded");
                return false;
            }
            if (blob.Length <= LongValuePlan.ChainChunkPayloadMax)
            {
                work.Fail($"table property blob ({blob.Length} bytes) falls in the unrecorded single-page chain band ({LongValuePlan.SingleRowPayloadMax + 1}..{LongValuePlan.ChainChunkPayloadMax} bytes: evidence/r-q37-valrule-put)");
                return false;
            }
            if (!allowMultiPageChain && blob.Length > LongValuePlan.ChainChunkPayloadMax * 2)
            {
                work.Fail($"table property blob ({blob.Length} bytes) requires three or more chained LVAL pages (> {LongValuePlan.ChainChunkPayloadMax * 2} bytes): three-or-more-page chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open)");
                return false;
            }
        }

        int dateUpdateOrdinal = Ordinal(objects, "DateUpdate");
        int lvPropOrdinal = Ordinal(objects, "LvProp");
        ColumnDescriptor lvPropCol = objects.Columns[lvPropOrdinal];
        int knownFixedEnd = objects.KnownFixedEnd(envelope.ColumnCount, _d);

        LongValuePlan? oldPlan = null;
        FieldRead oldLvRead = envelope.ReadField(lvPropCol, knownFixedEnd);
        if (oldLvRead.Outcome == FieldOutcome.Malformed)
        {
            work.Fail($"MSysObjects.LvProp of row {objectRow}: {oldLvRead.Failure}");
            return false;
        }
        if (oldLvRead.Outcome == FieldOutcome.Bytes)
        {
            if (LongValuePlan.Inspect(body[oldLvRead.Start..oldLvRead.End], out string? planFailure) is not { } inspected)
            {
                work.Fail($"MSysObjects.LvProp of row {objectRow}: {planFailure}");
                return false;
            }
            oldPlan = inspected;
        }

        byte[] newLvPropField;
        if (blob.Length <= LongValuePlan.InlinePayloadMax)
        {
            if (oldPlan is { Form: LongValueForm.Chain })
            {
                work.Fail("replacing an existing chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.SingleRow } shrinkSingle)
            {
                if (!allowShrinkToInline)
                {
                    work.Fail($"MSysObjects.LvProp shrinking from {oldPlan.Form} to inline is not recorded");
                    return false;
                }
                if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
                {
                    work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                    return false;
                }
                uint oldPage = shrinkSingle.First.Page;
                byte oldSlot = shrinkSingle.First.Row;
                using PinLeaseResult oldPin = source.PinLease(oldPage);
                if (!oldPin.Succeeded)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                    return false;
                }
                byte[] oldCopy = oldPin.Bytes.ToArray();
                if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                    return false;
                }
                if (DataPages.IsEmpty(oldCopy, _d, lval: true))
                {
                    if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                    {
                        work.Fail(freeFailure!);
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                }
                else if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                {
                    return false;
                }
            }
            else if (oldPlan is { Form: not LongValueForm.Inline })
            {
                work.Fail($"MSysObjects.LvProp shrinking from {oldPlan.Form} to inline is not recorded");
                return false;
            }
            newLvPropField = LongValuePlan.EncodeInline(blob);
        }
        else if (blob.Length <= LongValuePlan.SingleRowPayloadMax)
        {
            if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
            {
                work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                return false;
            }
            int needed = blob.Length + _d.DataPage.SlotEntryBytes;
            int freshFree = (_d.PageSize - _d.DataPage.SlotBase) - needed;
            if ((allowShrinkToInline || allowSharedLvalPage) && freshFree < LvalFreeMapStaysAtOrAbove)
            {
                work.Fail($"MSysObjects.LvProp LVAL page would keep {freshFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.SingleRow } single)
            {
                uint oldPage = single.First.Page;
                byte oldSlot = single.First.Row;
                if (allowSharedLvalSpill)
                {
                    if (!TrySelectSharedSpillTargetPage(work, source, overlay, lvMaps, blob.Length, needed, out uint? targetPage, out bool wasOldInFreeMap, oldPage))
                    {
                        return false;
                    }
                    if (targetPage == oldPage)
                    {
                        using PinLeaseResult oldPin = source.PinLease(oldPage);
                        if (!oldPin.Succeeded)
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                            return false;
                        }
                        byte[] dryCopy = oldPin.Bytes.ToArray();
                        if (!DataPages.TryAppendRow(dryCopy, blob, _d, out byte newSlot, out string? dryFail, lval: true)
                            || !DataPages.TryDeleteSlot(dryCopy, oldSlot, _d, out dryFail, lval: true))
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} dry-run update: {dryFail}");
                            return false;
                        }
                        int compactedFree = (int)_d.DataPage.FreeCount.Read(dryCopy);
                        if (compactedFree > LvalFreeMapLeavesAtOrBelow && compactedFree < LvalFreeMapStaysAtOrAbove)
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} would keep {compactedFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                            return false;
                        }
                        if (!work.Apply(new PageEdit(oldPage, new LvalAppendDelta(blob, newSlot, _d), PageRole.Data))
                            || !work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                        {
                            return false;
                        }
                        if (compactedFree <= LvalFreeMapLeavesAtOrBelow && wasOldInFreeMap
                            && !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                        {
                            return false;
                        }
                        newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(oldPage, newSlot), 0);
                    }
                    else
                    {
                        uint writtenPage;
                        byte writtenSlot;
                        if (targetPage is { } dstPage)
                        {
                            using PinLeaseResult dstPin = source.PinLease(dstPage);
                            if (!dstPin.Succeeded)
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {dstPage} could not be pinned");
                                return false;
                            }
                            byte[] dstCopy = dstPin.Bytes.ToArray();
                            if (!DataPages.TryAppendRow(dstCopy, blob, _d, out byte dstSlot, out string? dstFail, lval: true))
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {dstPage}: {dstFail}");
                                return false;
                            }
                            int dstRemainingFree = (int)_d.DataPage.FreeCount.Read(dstCopy);
                            if (dstRemainingFree > LvalFreeMapLeavesAtOrBelow && dstRemainingFree < LvalFreeMapStaysAtOrAbove)
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {dstPage} would keep {dstRemainingFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                                return false;
                            }
                            if (!work.Apply(new PageEdit(dstPage, new LvalAppendDelta(blob, dstSlot, _d), PageRole.Data)))
                            {
                                return false;
                            }
                            if (dstRemainingFree <= LvalFreeMapLeavesAtOrBelow
                                && !ApplyMapBit(work, overlay, lvMaps.FreeMap, dstPage, member: false, out _))
                            {
                                return false;
                            }
                            writtenPage = dstPage;
                            writtenSlot = dstSlot;
                        }
                        else
                        {
                            if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation, releasedAtClose, reservedExtentPages, out uint[] allocated))
                            {
                                return false;
                            }
                            uint newPage = allocated[0];
                            byte[] newLvalBytes = new byte[_d.PageSize];
                            DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                            if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                            {
                                work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                                return false;
                            }
                            if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                                || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                                || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                            {
                                return false;
                            }
                            writtenPage = newPage;
                            writtenSlot = newSlot;
                        }

                        using PinLeaseResult oldPin = source.PinLease(oldPage);
                        if (!oldPin.Succeeded)
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                            return false;
                        }
                        byte[] oldCopy = oldPin.Bytes.ToArray();
                        if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                            return false;
                        }
                        if (DataPages.IsEmpty(oldCopy, _d, lval: true))
                        {
                            if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                            {
                                work.Fail(freeFailure!);
                                return false;
                            }
                            if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                                || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                                || (wasOldInFreeMap && !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _)))
                            {
                                return false;
                            }
                            releasedAtClose.Add(oldPage);
                        }
                        else
                        {
                            int oldRemainingFree = (int)_d.DataPage.FreeCount.Read(oldCopy);
                            if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                            {
                                return false;
                            }
                            if (!wasOldInFreeMap)
                            {
                                if (oldRemainingFree >= LvalFreeMapStaysAtOrAbove)
                                {
                                    if (!ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: true, out _))
                                    {
                                        return false;
                                    }
                                }
                                else if (oldRemainingFree > LvalFreeMapLeavesAtOrBelow)
                                {
                                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} after slot deletion would keep {oldRemainingFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it rejoins the long-value free map is not recorded");
                                    return false;
                                }
                            }
                        }
                        newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(writtenPage, writtenSlot), 0);
                    }
                }
                else
                {
                    uint? movedSharedPage = null;
                    byte movedSharedSlot = 0;
                    if (allowSharedLvalPage
                        && !TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, oldPage, out movedSharedPage, out movedSharedSlot))
                    {
                        return false;
                    }
                    using PinLeaseResult oldPin = source.PinLease(oldPage);
                    if (!oldPin.Succeeded)
                    {
                        work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                        return false;
                    }
                    if (movedSharedPage is { } lowerSharedPage)
                    {
                        byte[] oldCopy = oldPin.Bytes.ToArray();
                        if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                            return false;
                        }
                        if (DataPages.IsEmpty(oldCopy, _d, lval: true))
                        {
                            if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                            {
                                work.Fail(freeFailure!);
                                return false;
                            }
                            if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                                || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                                || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                            {
                                return false;
                            }
                            releasedAtClose.Add(oldPage);
                        }
                        else if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                        {
                            return false;
                        }
                        newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(lowerSharedPage, movedSharedSlot), 0);
                    }
                    else
                    {
                        int freeBytes = (int)_d.DataPage.FreeCount.Read(oldPin.Bytes);
                        int rowCount = (int)_d.DataPage.RowCount.Read(oldPin.Bytes);
                        if (freeBytes >= needed && rowCount < _d.DataPage.WriterSlotLimit)
                        {
                            if (allowShrinkToInline || allowSharedLvalPage)
                            {
                                byte[] dryCopy = oldPin.Bytes.ToArray();
                                if (!DataPages.TryAppendRow(dryCopy, blob, _d, out _, out string? dryFail, lval: true)
                                    || !DataPages.TryDeleteSlot(dryCopy, oldSlot, _d, out dryFail, lval: true))
                                {
                                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} dry-run update: {dryFail}");
                                    return false;
                                }
                                int compactedFree = (int)_d.DataPage.FreeCount.Read(dryCopy);
                                if (compactedFree < LvalFreeMapStaysAtOrAbove)
                                {
                                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} would keep {compactedFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                                    return false;
                                }
                            }
                            // Fits beside oldSlot on oldPage: append at slot rowCount, then delete oldSlot (compacts live slot
                            // to the top of the page, leaving an unzeroed copy below it: dao-fields-5..20, dao-long30-24..25,
                            // r-q37-valrule-put).
                            byte newSlot = (byte)rowCount;
                            if (!work.Apply(new PageEdit(oldPage, new LvalAppendDelta(blob, newSlot, _d), PageRole.Data))
                                || !work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                            {
                                return false;
                            }
                            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(oldPage, newSlot), 0);
                        }
                        else
                        {
                            // Spill to a new LVAL page (evidence/r-q28-schema-write-open/dao-long30-26, dao-long30-27;
                            // evidence/r-q37-valrule-put/long-rule-spill-lval-*):
                            // verify deleting oldSlot empties oldPage (a shared page with other live rows is not recorded).
                            byte[] oldCopy = oldPin.Bytes.ToArray();
                            if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                                return false;
                            }
                            if (!DataPages.IsEmpty(oldCopy, _d, lval: true))
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {oldPage} still holds other live slots after deleting slot {oldSlot}: spilling from a shared MSysObjects LVAL page is not recorded");
                                return false;
                            }
                            if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                            {
                                work.Fail(freeFailure!);
                                return false;
                            }
                            if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation, releasedAtClose, reservedExtentPages, out uint[] allocated))
                            {
                                return false;
                            }
                            uint newPage = allocated[0];
                            byte[] newLvalBytes = new byte[_d.PageSize];
                            DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                            if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                            {
                                work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                                return false;
                            }
                            if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                                || !work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                                || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                                || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _)
                                || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                                || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                            {
                                return false;
                            }
                            releasedAtClose.Add(oldPage);
                            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                        }
                    }
                }
            }
            else if (oldPlan is null or { Form: LongValueForm.Inline })
            {
                uint? reusedLvalPage = null;
                byte reusedSlot = 0;
                if (allowSharedLvalPage)
                {
                    if (!TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, maxPageExclusive: null, out reusedLvalPage, out reusedSlot, allowSharedLvalSpill: allowSharedLvalSpill))
                    {
                        return false;
                    }
                }
                else if (allowShrinkToInline)
                {
                    IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, _pageCount, out TraversalFailure? freeMapFailure);
                    if (freePages is null)
                    {
                        work.Fail($"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
                        return false;
                    }
                    if (freePages.Count > 0)
                    {
                        work.Fail($"MSysObjects.LvProp free map already holds {freePages.Count} page(s) ({string.Join(", ", freePages)}): sharing an MSysObjects.LvProp LVAL page with another table is not recorded (qualified.md r-q37 Open)");
                        return false;
                    }
                }

                if (reusedLvalPage is { } sharedPage)
                {
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(sharedPage, reusedSlot), 0);
                }
                else
                {
                    // First external LvProp write for this table or query (dao-fields-2-p6, dao-name-8-p6, dao-first8-2fields,
                    // lv-sql-notnull-8..64, r-q34-ddl-sweep/nn-two-cols-*, r-q37-valrule-put, r-q39-querydef-bytes).
                    if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation && !deferExtentReservation, releasedAtClose, reservedExtentPages, out uint[] allocated))
                    {
                        return false;
                    }
                    uint newPage = allocated[0];
                    byte[] newLvalBytes = new byte[_d.PageSize];
                    DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                    if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                    {
                        work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                }
            }
            else if (oldPlan is { Form: LongValueForm.Chain } oldChain && allowMultiPageChain)
            {
                if (!WalkLvalChainPages(source, oldChain.First, _d, out List<uint> oldPages, out string? chainFail))
                {
                    work.Fail(chainFail!);
                    return false;
                }
                foreach (uint oldPage in oldPages)
                {
                    if (!ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                    retiredChainPages?.Add(oldPage);
                }
                if (!isExclusiveSession)
                {
                    // Shared Chain -> SingleRow (evidence/r-q59-ready-gate/create-accdb-properties-lvprop Session 5):
                    // lands on an existing FreeMap LVAL page and frees the leading reserved page bit on page 1.
                    if (!allowSharedLvalPage || !allocator.HasSessionReservedPages)
                    {
                        work.Fail("replacing a chained MSysObjects.LvProp by a single-row LVAL in a shared session without an active session extent reservation is not recorded (evidence/r-q59-ready-gate/create-accdb-properties-lvprop)");
                        return false;
                    }
                    if (!TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, maxPageExclusive: null, out uint? sharedPage, out byte sharedSlot))
                    {
                        return false;
                    }
                    if (sharedPage is not { } targetPage)
                    {
                        work.Fail("replacing a chained MSysObjects.LvProp by a single-row LVAL that allocates a new page in a shared session is not recorded");
                        return false;
                    }
                    uint? releasedReserved = allocator.ReleaseFirstReservedPage();
                    if (releasedReserved is null)
                    {
                        work.Fail("shared Chain -> SingleRow MSysObjects.LvProp requires an active session reserved page");
                        return false;
                    }
                    if (allocator.Free(overlay, releasedReserved.Value, out string? freeReservedFail) is not { } freeReservedEdit)
                    {
                        work.Fail(freeReservedFail!);
                        return false;
                    }
                    if (!work.Apply(freeReservedEdit))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(targetPage, sharedSlot), 0);
                }
                else
                {
                    // Exclusive Chain -> SingleRow (evidence/r-q59-ready-gate/create-accdb-properties-lvprop Sessions 2 & 4):
                    // bypasses existing FreeMap pages, skips firstFree, and writes a fresh SingleRow LVAL page.
                    if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation: false, releasedAtClose, reservedExtentPages, out uint[] allocated, skipFirstFree: true))
                    {
                        return false;
                    }
                    uint newPage = allocated[0];
                    byte[] newLvalBytes = new byte[_d.PageSize];
                    DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                    if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                    {
                        work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                }
            }
            else
            {
                work.Fail($"replacing an existing {oldPlan.Form} MSysObjects.LvProp is not recorded (qualified.md r-q37 Open)");
                return false;
            }
        }
        else
        {
            if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
            {
                work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.Chain } oldChain)
            {
                if (!allowMultiPageChain)
                {
                    work.Fail("replacing an existing chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)");
                    return false;
                }
                if (!WalkLvalChainPages(source, oldChain.First, _d, out List<uint> oldPages, out string? chainFail))
                {
                    work.Fail(chainFail!);
                    return false;
                }
                foreach (uint oldPage in oldPages)
                {
                    if (!ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                    retiredChainPages?.Add(oldPage);
                }
            }
            else if (oldPlan is { Form: LongValueForm.SingleRow } oldSingle)
            {
                if (!allowSingleRowToChain)
                {
                    work.Fail("growing an existing single-row LVAL MSysObjects.LvProp into a chained blob is not recorded (evidence/r-q37-valrule-put)");
                    return false;
                }
                uint oldPage = oldSingle.First.Page;
                byte oldSlot = oldSingle.First.Row;
                using PinLeaseResult oldPin = source.PinLease(oldPage);
                if (!oldPin.Succeeded)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                    return false;
                }
                byte[] oldCopy = oldPin.Bytes.ToArray();
                if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                    return false;
                }
                if (!DataPages.IsEmpty(oldCopy, _d, lval: true))
                {
                    using PinLeaseResult freeMapPin = source.PinLease(lvMaps.FreeMap.Page);
                    if (!freeMapPin.Succeeded)
                    {
                        work.Fail($"MSysObjects.LvProp FreeMap page {lvMaps.FreeMap.Page} could not be pinned");
                        return false;
                    }
                    if (!MapPages.TryInlineBit(freeMapPin.Bytes, lvMaps.FreeMap.Row, oldPage, _d, out int freeOff, out byte freeMask, out string? freeBitFailure))
                    {
                        work.Fail(freeBitFailure!);
                        return false;
                    }
                    if ((freeMapPin.Bytes[freeOff] & freeMask) == 0)
                    {
                        work.Fail($"MSysObjects.LvProp LVAL page {oldPage} still holds other live slots after deleting slot {oldSlot} and is not marked free in FreeMap: growing a non-free shared single-row MSysObjects LVAL page into a chain is not recorded");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                    {
                        work.Fail(freeFailure!);
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                }
            }
            int chunkMax = LongValuePlan.ChainChunkPayloadMax;
            int chainPagesCount = (blob.Length + chunkMax - 1) / chunkMax;
            if (!AllocateLvalPages(
                work,
                overlay,
                allocator,
                chainPagesCount,
                useSessionExtentReservation,
                releasedAtClose,
                reservedExtentPages,
                out uint[] pages,
                allowInteriorReserved: allowInteriorReservedPages,
                allowFreeInsideExtent: allowFreeInsideExtent || allowInteriorReservedPages || (allowSingleRowToChain && !isExclusiveSession),
                allowCrossByteWithinBlock: allowMultiPageChain || allowSingleRowToChain || allowInteriorReservedPages))
            {
                return false;
            }
            uint stamp = longValueTicks ?? unchecked((uint)Environment.TickCount);
            for (int i = 0; i < chainPagesCount; i++)
            {
                int start = i * chunkMax;
                int length = Math.Min(chunkMax, blob.Length - start);
                byte[] chunkRow = new byte[4 + length];
                if (i + 1 < chainPagesCount)
                {
                    new RowLocator(pages[i + 1], 0).Encode(chunkRow.AsSpan(0, 4));
                }
                blob.AsSpan(start, length).CopyTo(chunkRow.AsSpan(4));
                byte[] pageBytes = new byte[_d.PageSize];
                DataPages.InitializeLval(pageBytes, i == 0 ? stamp : 0, _d);
                if (!DataPages.TryAppendRow(pageBytes, chunkRow, _d, out _, out string? chunkFail, lval: true))
                {
                    work.Fail($"chained MSysObjects.LvProp LVAL page {pages[i]}: {chunkFail}");
                    return false;
                }
                if (!work.Apply(new PageEdit(pages[i], new WholePage(pageBytes), PageRole.Data))
                    || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, pages[i], member: true, out _))
                {
                    return false;
                }
            }
            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)blob.Length, new RowLocator(pages[0], 0), stamp);
        }

        // Re-encode the MSysObjects row preserving every column other than DateUpdate (when requested), Flags (when requested), and LvProp byte-for-byte.
        int flagsOrdinal = updatedFlags.HasValue ? Ordinal(objects, "Flags") : -1;
        var encodedFields = new EncodedField[objects.Columns.Count];
        for (int i = 0; i < objects.Columns.Count; i++)
        {
            if (updateDateUpdate && i == dateUpdateOrdinal)
            {
                byte[] dateBytes = new byte[8];
                BitConverter.TryWriteBytes(dateBytes, dateUpdateBits);
                encodedFields[i] = EncodedField.OfBytes(dateBytes);
            }
            else if (updatedFlags is int nextFlags && i == flagsOrdinal)
            {
                byte[] flagBytes = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(flagBytes, nextFlags);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (i == lvPropOrdinal)
            {
                encodedFields[i] = EncodedField.OfBytes(newLvPropField);
            }
            else
            {
                FieldRead read = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (read.Outcome == FieldOutcome.Malformed)
                {
                    work.Fail($"MSysObjects.{objects.Columns[i].Name} of row {objectRow}: {read.Failure}");
                    return false;
                }
                encodedFields[i] = read.Outcome switch
                {
                    FieldOutcome.Null => EncodedField.Null,
                    FieldOutcome.Boolean => EncodedField.OfBoolean(read.Value),
                    FieldOutcome.Bytes => EncodedField.OfBytes(body[read.Start..read.End].ToArray()),
                    _ => default,
                };
            }
        }
        if (!RowEncoder.TryEncode(objects, encodedFields, _d, out byte[]? newRowBytes, out string? encodeFailure))
        {
            work.Fail($"MSysObjects row {objectRow}: {encodeFailure}");
            return false;
        }
        if (wasOverflowed)
        {
            if (isExclusiveSession)
            {
                work.Fail($"MSysObjects row {objectRow} -> {existingDataRow} un-overflow in an exclusive session is not recorded");
                return false;
            }
            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 accdb-after-g1-addcol
            // TAddPop_Ado step 2): when an overflowed MSysObjects row shrinks (e.g., LvProp moves to LVAL) so it fits back
            // onto its root page, un-overflow it back onto row.Root and delete/release its emptied overflow-target page.
            using (PinLeaseResult rootPin = source.PinLease(objectRow.Page))
            {
                if (!rootPin.Succeeded)
                {
                    work.Fail($"MSysObjects root data page {objectRow.Page} could not be pinned");
                    return false;
                }
                byte[] rootCopy = rootPin.Bytes.ToArray();
                if (!TryUnoverflowRootRow(rootCopy, objectRow.Row, newRowBytes!, _d, out string? unoverflowFailure))
                {
                    work.Fail($"MSysObjects overflow row {objectRow} -> {existingDataRow} cannot un-overflow back to root page: {unoverflowFailure}");
                    return false;
                }
            }
            using (PinLeaseResult targetPin = source.PinLease(existingDataRow.Page))
            {
                if (!targetPin.Succeeded)
                {
                    work.Fail($"MSysObjects overflow target page {existingDataRow.Page} could not be pinned");
                    return false;
                }
                byte[] targetCopy = targetPin.Bytes.ToArray();
                if (!TryDeleteOverflowTargetSlot(targetCopy, existingDataRow.Row, _d, out bool targetEmpty, out string? delFail))
                {
                    work.Fail($"MSysObjects overflow target {existingDataRow}: {delFail}");
                    return false;
                }
                if (!targetEmpty)
                {
                    work.Fail($"MSysObjects overflow target page {existingDataRow.Page} still holds other live rows after un-overflowing {objectRow}: partial overflow page shrink is not recorded");
                    return false;
                }
                if (!allocator.CanFree(overlay, existingDataRow.Page, out string? freeFail))
                {
                    work.Fail(freeFail!);
                    return false;
                }
                ulong unovExtent = PageAllocator.ExtentOf(_cache, _pageCount, overlay);
                IReadOnlyList<uint>? unovFreePages = UsageMaps.Pages(source, _d, objects.FreeMap, unovExtent, out TraversalFailure? unovFreeFail);
                if (unovFreePages is null)
                {
                    work.Fail($"MSysObjects FreeMap cannot be read: {unovFreeFail?.Predicate}");
                    return false;
                }
                if (!unovFreePages.Contains(existingDataRow.Page))
                {
                    work.Fail($"MSysObjects overflow target page {existingDataRow.Page} is not listed in MSysObjects.FreeMap: releasing a non-free overflow page is not recorded");
                    return false;
                }
                if (!work.Apply(new PageEdit(objectRow.Page, new UnoverflowRootRowDelta(objectRow.Row, newRowBytes!, _d), PageRole.Data))
                    || !work.Apply(new PageEdit(existingDataRow.Page, new OverflowTargetDeleteAndReleaseDelta(existingDataRow.Row, _d), PageRole.Data))
                    || !ApplyMapBit(work, overlay, objects.OwnedMap, existingDataRow.Page, member: false, out _)
                    || !ApplyMapBit(work, overlay, objects.FreeMap, existingDataRow.Page, member: false, out _))
                {
                    return false;
                }
                releasedAtClose.Add(existingDataRow.Page);
                return true;
            }
        }
        bool fitsInPlace;
        using (PinLeaseResult objPagePin = source.PinLease(objectRow.Page))
        {
            if (!objPagePin.Succeeded)
            {
                work.Fail($"MSysObjects data page {objectRow.Page} could not be pinned");
                return false;
            }
            byte[] objPageCopy = objPagePin.Bytes.ToArray();
            fitsInPlace = DataPages.TryReplaceRow(objPageCopy, objectRow.Row, newRowBytes!, _d, out _);
        }
        if (fitsInPlace)
        {
            return work.Apply(new PageEdit(objectRow.Page, new DataPageReplaceRowDelta(objectRow.Row, newRowBytes!, _d), PageRole.Data));
        }
        if (isExclusiveSession)
        {
            work.Fail($"MSysObjects data page {objectRow.Page} has no room for the updated LvProp row ({newRowBytes!.Length} bytes): overflowing an MSysObjects row in an exclusive session is not recorded");
            return false;
        }

        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 accdb-after-g1-addcol
        // TAddPop_Ado step 1; accdb-after-g2-text TTxt_NoNull & TTxt_Ado): when an MSysObjects data page has no room
        // for the grown LvProp row, overflow the row onto an MSysObjects FreeMap page (clearing full candidates from
        // FreeMap, including objectRow.Page) or a newly allocated MSysObjects data page, turning objectRow into a
        // 4-byte overflow root pointer.
        ulong objExtent = PageAllocator.ExtentOf(_cache, _pageCount, overlay);
        IReadOnlyList<uint>? objFreePages = UsageMaps.Pages(source, _d, objects.FreeMap, objExtent, out TraversalFailure? objFreeFail);
        if (objFreePages is null)
        {
            work.Fail($"MSysObjects FreeMap cannot be read: {objFreeFail?.Predicate}");
            return false;
        }
        RowLocator? overflowTargetLoc = null;
        foreach (uint candidate in objFreePages)
        {
            using (PinLeaseResult candPin = source.PinLease(candidate))
            {
                if (candPin.Succeeded
                    && candPin.Bytes.Length == _d.PageSize
                    && candPin.Bytes[_d.DataPage.Kind.Offset] == 0x01
                    && !DataPages.IsLvalPage(candPin.Bytes, _d)
                    && _d.DataPage.Owner.Read(candPin.Bytes) == objects.FirstPage)
                {
                    byte[] candCopy = candPin.Bytes.ToArray();
                    if (DataPages.TryAppendRow(candCopy, newRowBytes!, _d, out byte candSlot, out _))
                    {
                        if (!work.Apply(new PageEdit(candidate, new DataPageAppendDelta(newRowBytes!, candSlot, _d, overflowTarget: true), PageRole.Data)))
                        {
                            return false;
                        }
                        overflowTargetLoc = new RowLocator(candidate, candSlot);
                        break;
                    }
                }
            }
            if (!ApplyMapBit(work, overlay, objects.FreeMap, candidate, member: false, out _))
            {
                return false;
            }
        }
        if (overflowTargetLoc is null)
        {
            if (!AllocateLvalPages(
                work,
                overlay,
                allocator,
                1,
                useSessionExtentReservation,
                releasedAtClose,
                reservedExtentPages,
                out uint[] allocatedObjPages,
                allowInteriorReserved: allowInteriorReservedPages,
                allowFreeInsideExtent: true,
                allowCrossByteWithinBlock: allowMultiPageChain || allowSingleRowToChain || allowInteriorReservedPages))
            {
                return false;
            }
            uint newObjPage = allocatedObjPages[0];
            byte[] newObjBytes = new byte[_d.PageSize];
            DataPages.Initialize(newObjBytes, objects.FirstPage, _d);
            if (!DataPages.TryAppendRow(newObjBytes, newRowBytes!, _d, out byte firstSlot, out string? appFail))
            {
                work.Fail($"new MSysObjects overflow page {newObjPage}: {appFail}");
                return false;
            }
            DataPages.MarkOverflowTarget(newObjBytes, firstSlot, _d);
            int leftFree = (int)_d.DataPage.FreeCount.Read(newObjBytes);
            if (!work.Apply(new PageEdit(newObjPage, new WholePage(newObjBytes), PageRole.Data))
                || !ApplyMapBit(work, overlay, objects.OwnedMap, newObjPage, member: true, out _))
            {
                return false;
            }
            if (leftFree > 2040 && !ApplyMapBit(work, overlay, objects.FreeMap, newObjPage, member: true, out _))
            {
                return false;
            }
            overflowTargetLoc = new RowLocator(newObjPage, firstSlot);
        }
        return work.Apply(new PageEdit(objectRow.Page, new OverflowRootDelta(objectRow.Row, overflowTargetLoc.Value, _d), PageRole.Data));
    }
}
