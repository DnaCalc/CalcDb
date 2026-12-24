using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Isam.Transactions;

namespace CalcDb.Com.Dao;

/// <summary>
/// Recognizes standalone <c>SELECT @@IDENTITY</c>, bare-identifier <c>SELECT @@IDENTITY AS &lt;alias&gt;</c>,
/// and single-table <c>SELECT @@IDENTITY AS &lt;alias&gt; FROM &lt;table&gt;</c>
/// queries (with optional trailing semicolon) for DAO <c>Database.OpenRecordset(..., dbOpenSnapshot)</c>
/// (<c>r-fix-fmt-sort/fmt2b-au-explicit-high-ladder</c>, <c>fmt2b-au-reseed-ladder</c>,
/// <c>r-q-fmt-sort/auto-cancel-fail-accdb</c>, <c>auto-compact-accdb</c>,
/// <c>r-q31-sql-check-2/autonum-viol-dao-nofail-identity</c>,
/// <c>r-fix-cat-txn/write-alloc-counter-rollback-readid</c>,
/// <c>r-q55-cat-pct/ddl-alter-col-counter-accdb</c>,
/// <c>r-cplx-rebuild/compact-counters</c>,
/// <c>r-def-expr-sql/expr-nonjet-function-names</c> #546).
/// </summary>
internal static class IdentitySqlParser
{
    public static bool TryParse(string sql, out string columnName, out bool hasAlias, out string? fromTable)
    {
        columnName = "";
        hasAlias = false;
        fromTable = null;
        ReadOnlySpan<char> span = sql.AsSpan().Trim();
        if (span.EndsWith(';'))
        {
            span = span[..^1].TrimEnd();
        }
        if (!span.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || span.Length <= 6
            || !char.IsWhiteSpace(span[6]))
        {
            return false;
        }

        ReadOnlySpan<char> rest = span[6..].TrimStart();
        const string marker = "@@IDENTITY";
        if (!rest.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        rest = rest[marker.Length..];
        if (rest.IsEmpty)
        {
            return true;
        }

        if (!char.IsWhiteSpace(rest[0]))
        {
            return false;
        }

        rest = rest.TrimStart();
        if (!rest.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
            || rest.Length <= 2
            || !char.IsWhiteSpace(rest[2]))
        {
            return false;
        }

        rest = rest[2..].TrimStart();
        int aliasEnd = 0;
        while (aliasEnd < rest.Length && !char.IsWhiteSpace(rest[aliasEnd]))
        {
            aliasEnd++;
        }
        ReadOnlySpan<char> alias = rest[..aliasEnd];
        if (!IsBareIdentifier(alias) || alias.Equals("FROM", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        rest = rest[aliasEnd..].TrimStart();
        if (rest.IsEmpty)
        {
            columnName = alias.ToString();
            hasAlias = true;
            return true;
        }

        if (!rest.StartsWith("FROM", StringComparison.OrdinalIgnoreCase)
            || rest.Length <= 4
            || !char.IsWhiteSpace(rest[4]))
        {
            return false;
        }

        ReadOnlySpan<char> table = rest[4..].Trim();
        if (!IsBareIdentifier(table))
        {
            return false;
        }

        columnName = alias.ToString();
        hasAlias = true;
        fromTable = table.ToString();
        return true;
    }

    private static bool IsBareIdentifier(ReadOnlySpan<char> ident)
    {
        if (ident.IsEmpty || !(char.IsLetter(ident[0]) || ident[0] == '_'))
        {
            return false;
        }
        for (int i = 1; i < ident.Length; i++)
        {
            char ch = ident[i];
            if (!(char.IsLetterOrDigit(ch) || ch == '_'))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// A single-row, single-column <c>DAO.Recordset</c> snapshot (<c>dbOpenSnapshot = 4</c>) returning the database
/// handle's last generated <c>@@IDENTITY</c> value (<c>VT_I4</c>). Only members observed in retained DAO
/// <c>SELECT @@IDENTITY</c> records (<c>EOF</c>, <c>Fields</c>, <c>Collect</c>, <c>GetRows</c>, <c>MoveNext</c>, <c>Close</c>) are exposed;
/// unrecorded members refuse cleanly by name.
/// </summary>
internal sealed unsafe class IdentityRecordsetObject : DaoObject, IDatabaseRecordset
{
    private static readonly InterfaceDecl Decl = DaoTypes.Recordset2;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("EOF", (self, args) => Live(self, r => Bool(r._eof)))
        .Get("Fields", (self, args) => Live(self, r => r.FieldsCollection()))
        .Method("GetRows", (self, args) => { nint count = args.Length > 0 ? args[0] : 0; return Live(self, r => r.GetRows(count)); })
        .Method("MoveNext", (self, args) => Live(self, r => r.MoveNext()))
        .Method("Close", (self, args) => Live(self, r => r.Close()))
        .Get("Name", (self, args) => Live(self, _ => Unrecorded("Name")))
        .Get("Type", (self, args) => Live(self, _ => Unrecorded("Type")))
        .Get("Updatable", (self, args) => Live(self, _ => Unrecorded("Updatable")))
        .Get("Bookmarkable", (self, args) => Live(self, _ => Unrecorded("Bookmarkable")))
        .Get("Transactions", (self, args) => Live(self, _ => Unrecorded("Transactions")))
        .Get("Restartable", (self, args) => Live(self, _ => Unrecorded("Restartable")))
        .Get("RecordCount", (self, args) => Live(self, _ => Unrecorded("RecordCount")))
        .Get("EditMode", (self, args) => Live(self, _ => Unrecorded("EditMode")))
        .Get("BOF", (self, args) => Live(self, _ => Unrecorded("BOF")))
        .Get("NoMatch", (self, args) => Live(self, _ => Unrecorded("NoMatch")))
        .Method("MoveFirst", (self, args) => Live(self, _ => Unrecorded("MoveFirst")))
        .Method("MoveLast", (self, args) => Live(self, _ => Unrecorded("MoveLast")))
        .Method("MovePrevious", (self, args) => Live(self, _ => Unrecorded("MovePrevious")))
        .Method("Move", (self, args) => Live(self, _ => Unrecorded("Move")))
        .Get("Collect", (self, args) => { nint item = args.Length > 0 ? args[0] : 0; return Live(self, r => r.Collect(item)); })
        .Put("Collect", (self, args) => Live(self, _ => Unrecorded("Collect")))
        .Method("Edit", (self, args) => Live(self, _ => Unrecorded("Edit")))
        .Method("AddNew", (self, args) => Live(self, _ => Unrecorded("AddNew")))
        .Method("Delete", (self, args) => Live(self, _ => Unrecorded("Delete")))
        .Method("Update", (self, args) => Live(self, _ => Unrecorded("Update")))
        .Method("CancelUpdate", (self, args) => Live(self, _ => Unrecorded("CancelUpdate")));

    private readonly int _value;
    private readonly CollectionNames _fieldNames;
    private WeakReference<IdentityFieldsObject>? _fields;
    private bool _eof;

    public IdentityRecordsetObject(DatabaseObject database, string columnName, bool hasAlias, int value)
        : base(Decl, Vtable, database.Engine, "DAO.Recordset")
    {
        Database = database;
        ColumnName = columnName;
        HasAlias = hasAlias;
        _value = value;
        _fieldNames = new CollectionNames([hasAlias ? columnName : ""]);
        database.AddRef();
    }

    public DatabaseObject Database { get; }

    public string ColumnName { get; }

    public bool HasAlias { get; }

    public bool Closed { get; private set; }

    public override bool Invalid => Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    string IDatabaseRecordset.RecordsetName => "";

    public TableHold Holds(string table) => TableHold.None;

    public void CloseCursor() => Closed = true;

    public void RolledBack(ExplicitFrame level, bool outermost)
    {
    }

    private static CallResult Unrecorded(string member) =>
        CallResult.Fail(Failure.NotModelled("NotModelled.IdentityRecordsetMember", $"Recordset.{member} on DAO SELECT @@IDENTITY is not recorded"));

    private static CallResult Live(ComObject self, Func<IdentityRecordsetObject, CallResult> op)
    {
        var rs = (IdentityRecordsetObject)self;
        return rs.Closed ? rs.Fail(3420, DaoErrors.ObjectInvalid) : op(rs);
    }

    internal bool IsUnrecordedUnaliasedNameLookup(nint index)
    {
        if (HasAlias || index == 0)
        {
            return false;
        }
        Values.NativeVariant* raw = Args.Cell(index);
        if (((Foundation.VarType)raw->Vt & Foundation.VarType.ByRef) != 0 && raw->Pointer == 0)
        {
            return false;
        }
        Values.NativeVariant deref = ByRefValues.Dereference(raw);
        if ((Foundation.VarType)deref.Vt != Foundation.VarType.Bstr)
        {
            return false;
        }
        return !Values.Bstrs.Chars(deref.Pointer).IsEmpty;
    }

    internal int? FindField(nint index, out bool objectIndex)
    {
        objectIndex = false;
        if (index == 0)
        {
            return null;
        }
        Values.NativeVariant* raw = Args.Cell(index);
        if (((Foundation.VarType)raw->Vt & Foundation.VarType.ByRef) != 0 && raw->Pointer == 0)
        {
            return null;
        }
        Values.NativeVariant deref = ByRefValues.Dereference(raw);
        if ((Foundation.VarType)deref.Vt == Foundation.VarType.Bstr && !HasAlias)
        {
            return null;
        }
        return CollectionLookup.Find(index, _fieldNames, out objectIndex);
    }

    internal CallResult ReadFieldValue() => !_eof
        ? Int32(_value)
        : CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldAtEof", "Field.Value at EOF on DAO SELECT @@IDENTITY is not recorded"));

    private CallResult FieldsCollection()
    {
        if (_fields is not null && _fields.TryGetTarget(out IdentityFieldsObject? live))
        {
            return Object(live);
        }
        var created = new IdentityFieldsObject(this);
        _fields = new WeakReference<IdentityFieldsObject>(created);
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    internal void ReleaseFieldsCache(IdentityFieldsObject fields)
    {
        if (_fields is not null && _fields.TryGetTarget(out IdentityFieldsObject? current) && ReferenceEquals(current, fields))
        {
            _fields = null;
        }
    }

    private CallResult GetRows(nint countArg)
    {
        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 82-84, 93-95, 99-101):
        // ACCDB DAO SELECT @@IDENTITY snapshot GetRows(VT_I4 positive) returns VT_ARRAY|VT_VARIANT [0+1,0+1] with VT_I4 _value and advances to EOF.
        if (Database.Profile.Format == FileFormat.Jet4)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsMdb", "GetRows on Jet 4 MDB DAO SELECT @@IDENTITY is not recorded"));
        }
        if (_eof)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsAtEof", "GetRows at EOF on DAO SELECT @@IDENTITY is not recorded"));
        }
        if (countArg == 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsCount", "GetRows with omitted NumRows on DAO SELECT @@IDENTITY is not recorded"));
        }
        Values.NativeVariant* raw = Args.Cell(countArg);
        if (((Foundation.VarType)raw->Vt & Foundation.VarType.ByRef) != 0 && raw->Pointer == 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsCount", "GetRows with null ByRef NumRows on DAO SELECT @@IDENTITY is not recorded"));
        }
        Values.NativeVariant deref = ByRefValues.Dereference(raw);
        if ((Foundation.VarType)deref.Vt != Foundation.VarType.I4)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsCount", $"GetRows with {(Foundation.VarType)deref.Vt} NumRows on DAO SELECT @@IDENTITY is not recorded"));
        }
        int count = (int)deref.Int64;
        if (count <= 0 || count > 1_000_000)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityGetRowsCount", $"GetRows({count}) on DAO SELECT @@IDENTITY is outside the recorded positive NumRows range"));
        }
        nint array = Values.SafeArrays.Create(Foundation.VarType.Variant, (0, 1), (0, 1));
        try
        {
            Values.NativeVariant* data = (Values.NativeVariant*)Values.SafeArrays.ElementPointer(array, 0, 0);
            data[0] = new Values.NativeVariant { Vt = (ushort)Foundation.VarType.I4, Int64 = (uint)_value };
            _eof = true;
            return CallResult.Of(Values.OwnedVariant.TakeArray(array, Foundation.VarType.Variant));
        }
        catch
        {
            Values.OleAut.SafeArrayDestroy(array);
            throw;
        }
    }

    private CallResult MoveNext()
    {
        if (_eof)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityMoveNextAtEof", "MoveNext at EOF on DAO SELECT @@IDENTITY is not recorded"));
        }
        _eof = true;
        return CallResult.Nothing;
    }

    private CallResult Close()
    {
        CloseCursor();
        Database.Forget(this);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        if (!Closed)
        {
            CloseCursor();
            Database.Forget(this);
        }
        Database.Release();
    }

    private CallResult Collect(nint item)
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb
        // (e0c88af29b.a1 ACCDB calls 226, 237; Jet 4 MDB calls 388, 399):
        // Recordset.Collect(VT_I4 0) on an open non-EOF DAO SELECT @@IDENTITY snapshot returns VT_I4 _value.
        if (_eof)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityCollectAtEof", "Recordset.Collect at EOF on DAO SELECT @@IDENTITY is not recorded"));
        }
        if (item == 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityCollectIndex", "Recordset.Collect with omitted index on DAO SELECT @@IDENTITY is not recorded"));
        }
        Values.NativeVariant* raw = Args.Cell(item);
        if (((Foundation.VarType)raw->Vt & Foundation.VarType.ByRef) != 0 && raw->Pointer == 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityCollectIndex", "Recordset.Collect with null ByRef index on DAO SELECT @@IDENTITY is not recorded"));
        }
        Values.NativeVariant deref = ByRefValues.Dereference(raw);
        if ((Foundation.VarType)deref.Vt != Foundation.VarType.I4)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityCollectIndex", $"Recordset.Collect with {(Foundation.VarType)deref.Vt} index on DAO SELECT @@IDENTITY is not recorded"));
        }
        int ordinal = (int)deref.Int64;
        if (ordinal != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityCollectIndex", $"Recordset.Collect({ordinal}) on DAO SELECT @@IDENTITY is not recorded (only ordinal 0 is recorded)"));
        }
        return Int32(_value);
    }
}

internal sealed unsafe class IdentityFieldsObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, _ => Int16(1)))
        .Get("Item", (self, args) => { nint index = args[0]; return Live(self, f => f.Item(index)); })
        .Method("Refresh", (self, args) => Live(self, _ => CallResult.Nothing));

    private IdentityFieldObject? _held;

    public IdentityFieldsObject(IdentityRecordsetObject recordset) : base(Decl, Vtable, recordset.Engine, "DAO.Fields")
    {
        Recordset = recordset;
        recordset.AddRef();
    }

    public IdentityRecordsetObject Recordset { get; }

    public override bool Invalid => Recordset.Closed;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<IdentityFieldsObject, CallResult> op)
    {
        var f = (IdentityFieldsObject)self;
        return f.Recordset.Closed
            ? CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldsClosed", "Fields member on a closed DAO SELECT @@IDENTITY recordset is not recorded"))
            : op(f);
    }

    private CallResult Item(nint index)
    {
        if (Recordset.IsUnrecordedUnaliasedNameLookup(index))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.IdentityFieldLookupByName",
                "Fields.Item with a non-empty string name on unaliased DAO SELECT @@IDENTITY is not recorded"));
        }
        int? ordinal = Recordset.FindField(index, out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldsObjectIndex", "Fields.Item with an object index on DAO SELECT @@IDENTITY is not recorded"));
        }
        if (ordinal != 0)
        {
            return Fail(3265, DaoErrors.ItemNotFound);
        }
        if (_held is not null)
        {
            return Object(_held);
        }
        var field = new IdentityFieldObject(this);
        _held = field;
        CallResult result = Object(field);
        field.Release();
        return result;
    }

    public void Released() => _held = null;

    protected override void OnFinalRelease()
    {
        Recordset.ReleaseFieldsCache(this);
        Recordset.Release();
    }
}

internal sealed unsafe class IdentityFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        // evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb (30b822f478.a1 calls 14[0].0, 14[0].2, 20[0].2, 27[0].0, 27[0].2, 33[0].2, 40[0].0, 40[0].2, 46[0].2):
        // ACCDB unaliased DAO SELECT @@IDENTITY reports Field.Name = "Expr1000"; ACCDB unaliased and aliased report Field.Size = 4 (VT_I4).
        // Jet 4 MDB unaliased Name and Size remain refused by name (no MDB record).
        .Get("Name", (self, args) => Live(self, f => f._fields.Recordset.HasAlias
            ? Text(f._fields.Recordset.ColumnName)
            : f._fields.Recordset.Database.Profile.Format == FileFormat.Jet4
                ? CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldNameMdb", "Field.Name on unaliased Jet 4 MDB DAO SELECT @@IDENTITY is not recorded"))
                : Text("Expr1000")))
        .Get("Type", (self, args) => Live(self, _ => Int16(4)))
        .Get("Value", (self, args) => Live(self, f => f._fields.Recordset.ReadFieldValue()))
        .Get("Size", (self, args) => Live(self, f => f._fields.Recordset.Database.Profile.Format == FileFormat.Jet4
            ? CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldMemberMdb", "Field.Size on Jet 4 MDB DAO SELECT @@IDENTITY is not recorded"))
            : Int32(4)))
        .Get("Attributes", (self, args) => Live(self, _ => Unrecorded("Attributes")))
        .Get("SourceTable", (self, args) => Live(self, _ => Unrecorded("SourceTable")))
        .Get("SourceField", (self, args) => Live(self, _ => Unrecorded("SourceField")))
        .Get("DataUpdatable", (self, args) => Live(self, _ => Unrecorded("DataUpdatable")))
        .Get("Required", (self, args) => Live(self, _ => Unrecorded("Required")))
        .Get("OrdinalPosition", (self, args) => Live(self, _ => Unrecorded("OrdinalPosition")))
        .Get("CollectionIndex", (self, args) => Live(self, _ => Unrecorded("CollectionIndex")))
        .Get("CollatingOrder", (self, args) => Live(self, _ => Unrecorded("CollatingOrder")))
        .Get("AllowZeroLength", (self, args) => Live(self, _ => Unrecorded("AllowZeroLength")))
        .Get("ValidationRule", (self, args) => Live(self, _ => Unrecorded("ValidationRule")))
        .Get("ValidationText", (self, args) => Live(self, _ => Unrecorded("ValidationText")))
        .Get("DefaultValue", (self, args) => Live(self, _ => Unrecorded("DefaultValue")))
        .Get("Expression", (self, args) => Live(self, _ => Unrecorded("Expression")))
        .Get("ValidateOnSet", (self, args) => Live(self, _ => Unrecorded("ValidateOnSet")))
        .Get("ForeignName", (self, args) => Live(self, _ => Unrecorded("ForeignName")))
        .Get("OriginalValue", (self, args) => Live(self, _ => Unrecorded("OriginalValue")))
        .Get("VisibleValue", (self, args) => Live(self, _ => Unrecorded("VisibleValue")))
        .Get("FieldSize", (self, args) => Live(self, _ => Unrecorded("FieldSize")));

    private readonly IdentityFieldsObject _fields;

    public IdentityFieldObject(IdentityFieldsObject fields) : base(Decl, Vtable, fields.Engine, "DAO.Field")
    {
        _fields = fields;
        fields.AddRef();
    }

    public override bool Invalid => _fields.Invalid;

    protected override OperationTable Table => Operations;

    private static CallResult Unrecorded(string member) =>
        CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldMember", $"Field.{member} on DAO SELECT @@IDENTITY is not recorded"));

    private static CallResult Live(ComObject self, Func<IdentityFieldObject, CallResult> op)
    {
        var f = (IdentityFieldObject)self;
        return f._fields.Recordset.Closed
            ? CallResult.Fail(Failure.NotModelled("NotModelled.IdentityFieldClosed", "Field member on a closed DAO SELECT @@IDENTITY recordset is not recorded"))
            : op(f);
    }

    protected override void OnFinalRelease()
    {
        _fields.Released();
        _fields.Release();
    }
}
