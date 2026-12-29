using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 201 Track 2 (<c>R-DAO-1</c>, <c>R-CAT-1</c>, <c>R-ADO-1</c>, <c>R-FMT-2</c>, <c>W-08</c>, <c>W-09</c>):
/// Verifies all COM/DAO/ADO deliverables against sealed ACE oracle records:
/// <list type="bullet">
///   <item>Wave 199 Open #2: <c>Indexes.Append</c> seeds session <c>Index.DistinctCount</c> cache with <c>0</c> across
///     multiple appended indexes until <c>Indexes.Refresh()</c> / <c>TableDefs.Refresh()</c> / reopen
///     (<c>evidence/r-sort-3b/dao-index-flags</c> seq <c>208[0].6</c>,
///      <c>evidence/r-sort-3b/memo-index-ddl</c> seq <c>140[6..7].6</c>).</item>
///   <item><c>evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb</c> (<c>ac089f671a.a1</c> Part A):
///     <c>Properties("AppendOnly").Value = False</c> no-op (both when <c>False</c> and when <c>True</c> on unread
///     <c>Property</c>) vs direct <c>Field3.AppendOnly = False</c> (calls <c>ClearMemoAppendOnly</c>) vs read-then-put
///     <c>Properties("AppendOnly").Value = False</c> (<c>evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb</c>
///     <c>18c6720253.a1</c> calls 231-232); plus draft &amp; attached <c>FieldProperties</c> (<c>Format</c>, <c>Caption</c>,
///     <c>DecimalPlaces</c>, <c>UnicodeCompression</c> <c>3270</c> until appended, <c>Required</c> <c>3314</c>,
///     <c>AllowZeroLength</c> <c>3315</c>, <c>ValidationRule</c>/<c>ValidationText</c> <c>3316</c>) across ACCDB &amp; MDB.</item>
///   <item><c>evidence/r-q110-ready-gate/edit-coercions-linked-and-ado-recordcount-edges-accdb-mdb</c> (<c>44e0dc019b.a1</c>):
///     Part A 8-combo <c>ADODB.Recordset.RecordCount</c> &amp; <c>CursorType</c> coercion matrix across <c>adCmdText</c>
///     and <c>adCmdTableDirect</c> (ACCDB &amp; MDB, empty &amp; populated, post-<c>AddNew</c>/<c>Delete</c>/<c>Filter</c>);
///     Part B linked <c>TableDef</c> + <c>RefreshLink</c> after backend <c>ALTER TABLE ADD COLUMN</c> (ACCDB &amp; MDB);
///     Part C DAO <c>AddNew</c>/<c>Edit</c>/<c>Update</c> coercions, banker's rounding, <c>3421</c>/<c>3163</c>/<c>3314</c>/<c>3315</c> (ACCDB &amp; MDB).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave201ComAdoLinkEditDistinctTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    private static nint AllocByteVariant(byte value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.UI1;
        cell->Int64 = value;
        return (nint)cell;
    }

    private static nint AllocSingleVariant(float value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.R4;
        cell->Int64 = BitConverter.SingleToInt32Bits(value);
        return (nint)cell;
    }

    private static nint AllocCurrencyVariant(decimal amount)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Currency;
        cell->Int64 = decimal.ToOACurrency(amount);
        return (nint)cell;
    }

    private static nint AllocDateVariant(double oaDate)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Date;
        cell->Double = oaDate;
        return (nint)cell;
    }

    private CallResult PutRawVariant(DispatchObject target, string member, nint variantCell)
    {
        try
        {
            MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
            return target.Run(decl, [variantCell]);
        }
        finally
        {
            NativeMemory.Free((void*)variantCell);
        }
    }

    private CallResult MethodRawArg3(DispatchObject target, string member, object arg0, object arg1, nint rawArg2)
    {
        try
        {
            MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
            nint[] cells = new nint[decl.Parameters.Count];
            cells[0] = AllocArg(arg0);
            cells[1] = AllocArg(arg1);
            cells[2] = rawArg2;
            return target.Run(decl, cells);
        }
        finally
        {
            NativeMemory.Free((void*)rawArg2);
        }
    }

    private static void AssertScalar(CallResult result, VarType expectedType, long expectedInt64)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(expectedType, (VarType)v.Vt);
            switch (expectedType)
            {
                case VarType.UI1:
                    Assert.Equal((byte)expectedInt64, (byte)v.Int64);
                    break;
                case VarType.I2:
                    Assert.Equal((short)expectedInt64, (short)v.Int64);
                    break;
                case VarType.I4:
                    Assert.Equal((int)expectedInt64, (int)v.Int64);
                    break;
                case VarType.Bool:
                    Assert.Equal((short)expectedInt64, (short)v.Int64);
                    break;
                case VarType.Currency:
                    Assert.Equal(expectedInt64, v.Int64);
                    break;
                default:
                    Assert.Equal(expectedInt64, v.Int64);
                    break;
            }
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertDouble(CallResult result, VarType expectedType, double expected)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(expectedType, (VarType)v.Vt);
            if (expectedType == VarType.R4)
            {
                Assert.Equal((float)expected, BitConverter.Int32BitsToSingle((int)v.Int64));
            }
            else
            {
                Assert.Equal(expected, v.Double);
            }
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertNull(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Null, (VarType)v.Vt);
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static void AssertDaoError(CallResult result, int expectedDaoCode, string expectedSource, bool? expectedErrorInfo = null)
    {
        Failure failure = Fail(result);
        Assert.Equal(FailureKind.Dao, failure.Kind);
        Assert.Equal(unchecked((int)(0x800A0000u | (uint)expectedDaoCode)), failure.Scode);
        Assert.Equal(expectedSource, failure.Source);
        if (expectedErrorInfo is bool ei)
        {
            Assert.Equal(ei, failure.PublishesErrorInfo);
        }
    }

    private static void AssertNotModelled(CallResult result, string expectedPrefix)
    {
        Failure failure = Fail(result);
        Assert.Equal(FailureKind.NotModelled, failure.Kind);
        Assert.StartsWith(expectedPrefix, failure.Description, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 1. Wave 199 Open #2: Index.DistinctCount cache seeding on Indexes.Append
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Wave199_Open2_AppendIndex_seeds_DistinctCount_zero_across_multiple_appends_until_Refresh_or_reopen(
        string extension,
        int dbVersion)
    {
        // evidence/r-sort-3b/dao-index-flags seq 208[0].6, evidence/r-sort-3b/memo-index-ddl seq 140[6..7].6.
        string path = TempPath(extension);
        DatabaseObject db0 = CreateDaoDatabase(path, dbVersion);
        Ok(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(20), B TEXT(20))", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (1, 'x1', 'y1')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (2, 'x2', 'y1')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (3, 'x3', 'y2')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (4, 'x4', 'y2')", DbFailOnError));
        Ok(Method(db0, "Close"));

        DatabaseObject db = OpenDaoPath(path);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject td = Item(tds, "T");
        DispatchObject idxs = Recover<DispatchObject>(Ok(Get(td, "Indexes")));

        // Append TWO indexes consecutively on the same populated table (matching r-sort-3b/memo-index-ddl seq 93, 131).
        foreach ((string ixName, string colName) in new[] { ("IX_A", "A"), ("IX_B", "B") })
        {
            DispatchObject nix = Recover<DispatchObject>(Ok(Method(td, "CreateIndex", ixName)));
            DispatchObject nf = Recover<DispatchObject>(Ok(Method(nix, "CreateField", colName)));
            DispatchObject nfl = Recover<DispatchObject>(Ok(Get(nix, "Fields")));
            Ok(Method(nfl, "Append", nf));
            Ok(Method(idxs, "Append", nix));
        }

        // SQL DDL on an unrelated table (matching r-sort-3b/dao-index-flags 2189da1c72.a1: CREATE TABLE DX2..DX7)
        // must NOT wipe T's cached DistinctCount = 0!
        Ok(Method(db, "Execute", "CREATE TABLE TUnrelated (ID LONG CONSTRAINT PK_TU PRIMARY KEY)", DbFailOnError));

        // Read DistinctCount via fresh Index wrappers:
        // existing PK_T reports 4; BOTH newly appended IX_A and IX_B still report cached 0 until Refresh!
        Assert.Equal(4, Int32Value(Ok(Get(Item(idxs, "PK_T"), "DistinctCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(Item(idxs, "IX_A"), "DistinctCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(Item(idxs, "IX_B"), "DistinctCount"))));

        // Indexes.Refresh() invalidates the table's DistinctCount cache so live counts (4, 2) appear.
        Ok(Method(idxs, "Refresh"));
        Assert.Equal(4, Int32Value(Ok(Get(Item(idxs, "PK_T"), "DistinctCount"))));
        Assert.Equal(4, Int32Value(Ok(Get(Item(idxs, "IX_A"), "DistinctCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(idxs, "IX_B"), "DistinctCount"))));
        Ok(Method(db, "Close"));

        // Reopen also reads persisted counts (4, 4, 2).
        DatabaseObject db2 = OpenDaoPath(path);
        DispatchObject idxs2 = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(db2, "TableDefs"))), "T"), "Indexes")));
        Assert.Equal(4, Int32Value(Ok(Get(Item(idxs2, "IX_A"), "DistinctCount"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(idxs2, "IX_B"), "DistinctCount"))));
        Ok(Method(db2, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. r-q110 ac089f671a.a1 Part A: AppendOnly & FieldProperties (ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Fact]
    public void RQ110_ac089f671a_AppendOnly_property_noop_vs_direct_Field3_put_and_read_then_put()
    {
        // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1 calls 6-118)
        // + compatibility with evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb (18c6720253.a1 calls 231-232).
        string path = TempPath(".accdb");
        DatabaseObject ao0 = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(ao0, "Execute", "CREATE TABLE TH (ID LONG CONSTRAINT PK_TH PRIMARY KEY, Notes MEMO)", DbFailOnError));
        Ok(Method(ao0, "Close"));
        byte[] bytesAfterInit = File.ReadAllBytes(path);

        // calls 14-31: AppendOnly is False; Properties("AppendOnly").Value = False is a no-op (0 bytes changed).
        DatabaseObject ao1 = OpenDaoPath(path);
        DispatchObject fn1 = Item(Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ao1, "TableDefs"))), "TH"), "Fields"))), "Notes");
        Assert.False(BoolValue(Ok(Get(fn1, "AppendOnly"))));
        DispatchObject p1 = Item(Recover<DispatchObject>(Ok(Get(fn1, "Properties"))), "AppendOnly");
        Assert.False(BoolValue(Ok(Get(p1, "Value"))));
        Ok(Put(p1, "Value", false));
        Assert.False(BoolValue(Ok(Get(p1, "Value"))));
        Ok(Method(ao1, "Close"));
        Assert.Equal(bytesAfterInit, File.ReadAllBytes(path));

        // calls 37-52: Properties("AppendOnly").Value = True enables AppendOnly.
        DatabaseObject ao2 = OpenDaoPath(path);
        DispatchObject fn2 = Item(Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ao2, "TableDefs"))), "TH"), "Fields"))), "Notes");
        DispatchObject p2 = Item(Recover<DispatchObject>(Ok(Get(fn2, "Properties"))), "AppendOnly");
        Ok(Put(p2, "Value", true));
        Assert.True(BoolValue(Ok(Get(fn2, "AppendOnly"))));
        Ok(Method(ao2, "Close"));

        // calls 58-66: INSERT + UPDATE while AppendOnly = True.
        DatabaseObject ao3 = OpenDaoPath(path);
        Ok(Method(ao3, "Execute", "INSERT INTO TH (ID, Notes) VALUES (1, 'v1')", DbFailOnError));
        Ok(Method(ao3, "Execute", "UPDATE TH SET Notes = 'v2' WHERE ID = 1", DbFailOnError));
        Ok(Method(ao3, "Close"));

        // calls 72-91: unread Properties("AppendOnly").Value = False is a no-op (leaves AppendOnly = True),
        // then direct Field3.AppendOnly = False clears AppendOnly and already-held Property.Value reads False!
        DatabaseObject ao4 = OpenDaoPath(path);
        DispatchObject fn4 = Item(Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ao4, "TableDefs"))), "TH"), "Fields"))), "Notes");
        DispatchObject p4 = Item(Recover<DispatchObject>(Ok(Get(fn4, "Properties"))), "AppendOnly");
        Ok(Put(p4, "Value", false));
        Assert.True(BoolValue(Ok(Get(p4, "Value"))));
        Assert.True(BoolValue(Ok(Get(fn4, "AppendOnly"))));
        Ok(Put(fn4, "AppendOnly", false));
        Assert.False(BoolValue(Ok(Get(fn4, "AppendOnly"))));
        Assert.False(BoolValue(Ok(Get(p4, "Value"))));
        Ok(Method(ao4, "Close"));

        // calls 97-116: UPDATE after clearing + unread Properties("AppendOnly").Value = False no-op.
        DatabaseObject ao5 = OpenDaoPath(path);
        Ok(Method(ao5, "Execute", "UPDATE TH SET Notes = 'v3' WHERE ID = 1", DbFailOnError));
        DispatchObject fn5 = Item(Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ao5, "TableDefs"))), "TH"), "Fields"))), "Notes");
        DispatchObject p5 = Item(Recover<DispatchObject>(Ok(Get(fn5, "Properties"))), "AppendOnly");
        Ok(Put(p5, "Value", false));
        Ok(Method(ao5, "Close"));

        // Preserve r-q65 (18c6720253.a1 calls 231-232): on a fresh AppendOnly table, when Property.Value IS read first
        // while True, Properties("AppendOnly").Value = False toggles True -> False.
        string path2 = TempPath(".accdb");
        DatabaseObject q65Init = CreateDaoDatabase(path2, DbVersion120);
        Ok(Method(q65Init, "Execute", "CREATE TABLE H (ID COUNTER CONSTRAINT PK_H PRIMARY KEY, M MEMO)", DbFailOnError));
        Ok(Method(q65Init, "Close"));

        DatabaseObject ao6 = OpenDaoPath(path2);
        DispatchObject fn6 = Item(Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ao6, "TableDefs"))), "H"), "Fields"))), "M");
        DispatchObject p6 = Item(Recover<DispatchObject>(Ok(Get(fn6, "Properties"))), "AppendOnly");
        Ok(Put(p6, "Value", true));
        Assert.True(BoolValue(Ok(Get(p6, "Value"))));
        Ok(Put(p6, "Value", false));
        Assert.False(BoolValue(Ok(Get(p6, "Value"))));
        Assert.False(BoolValue(Ok(Get(fn6, "AppendOnly"))));
        Ok(Method(ao6, "Close"));
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ110_ac089f671a_draft_and_attached_FieldProperties_roundtrip_and_validation_enforcement(
        string extension,
        int dbVersion)
    {
        // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb
        // (ac089f671a.a1 ACCDB calls 122-287, Jet 4 MDB calls 289-400).
        string path = TempPath(extension);
        DatabaseObject fpCreate = CreateDaoDatabase(path, dbVersion);
        DatabaseObject fp0;
        if (dbVersion == DbVersion40)
        {
            // Engine-side CalcDb.Catalog SchemaWriter currently restricts 6-field TableDefs.Append in an exclusive MDB
            // CreateDatabase session; reopen shared to exercise the full Jet 4 MDB COM draft/attached FieldProperties surface.
            Ok(Method(fpCreate, "Close"));
            fp0 = OpenDaoPath(path);
        }
        else
        {
            fp0 = fpCreate;
        }
        DispatchObject td = Recover<DispatchObject>(Ok(Method(fp0, "CreateTableDef", "TFp")));
        DispatchObject fs = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        DispatchObject f0 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)));
        Ok(Method(fs, "Append", f0));

        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "TReq", 10, 20)));
        Ok(Put(f1, "Required", true));
        Ok(Put(f1, "AllowZeroLength", false));
        Ok(Put(f1, "DefaultValue", "'def'"));
        Ok(Put(f1, "ValidationRule", "<>'bad'"));
        Ok(Put(f1, "ValidationText", "no bad"));
        Ok(Method(fs, "Append", f1));

        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "TAllowZ", 10, 20)));
        Ok(Put(f2, "Required", false));
        Ok(Put(f2, "AllowZeroLength", true));
        Ok(Method(fs, "Append", f2));

        DispatchObject f3 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "NumC", 5)));
        Ok(Put(f3, "DefaultValue", "12.5"));
        Ok(Method(fs, "Append", f3));

        DispatchObject f4 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "DtF", 8)));
        Ok(Put(f4, "DefaultValue", "#2026-01-15#"));
        Ok(Method(fs, "Append", f4));

        DispatchObject f5 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "TNoComp", 10, 20)));
        Ok(Method(fs, "Append", f5));

        Ok(Method(Recover<DispatchObject>(Ok(Get(fp0, "TableDefs"))), "Append", td));
        Ok(Method(fp0, "Close"));

        // Reopen: read draft properties, verify missing UnicodeCompression -> 3270, append Format/Caption/DecimalPlaces/UnicodeCompression,
        // and mutate attached Required/AllowZeroLength/DefaultValue/ValidationRule/ValidationText.
        DatabaseObject fp1 = OpenDaoPath(path);
        DispatchObject fs1 = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(fp1, "TableDefs"))), "TFp"), "Fields")));

        DispatchObject tReq1 = Item(fs1, "TReq");
        Assert.True(BoolValue(Ok(Get(tReq1, "Required"))));
        Assert.False(BoolValue(Ok(Get(tReq1, "AllowZeroLength"))));
        Assert.Equal("'def'", TextValue(Ok(Get(tReq1, "DefaultValue"))));
        Assert.Equal("<>'bad'", TextValue(Ok(Get(tReq1, "ValidationRule"))));
        Assert.Equal("no bad", TextValue(Ok(Get(tReq1, "ValidationText"))));

        DispatchObject p1 = Recover<DispatchObject>(Ok(Get(tReq1, "Properties")));
        AssertDaoError(Get(p1, "Item", "UnicodeCompression"), 3270, "DAO.Properties", expectedErrorInfo: false);
        Ok(Method(p1, "Append", Recover<DispatchObject>(Ok(Method(tReq1, "CreateProperty", "Format", 10, ">")))));
        Ok(Method(p1, "Append", Recover<DispatchObject>(Ok(Method(tReq1, "CreateProperty", "Caption", 10, "Required Text")))));

        DispatchObject tAllowZ1 = Item(fs1, "TAllowZ");
        Ok(Put(tAllowZ1, "AllowZeroLength", false));
        Ok(Put(tAllowZ1, "Required", true));
        Ok(Put(tAllowZ1, "DefaultValue", "'att'"));
        Ok(Put(tAllowZ1, "ValidationRule", "Len([TAllowZ])>=2"));
        Ok(Put(tAllowZ1, "ValidationText", "len>=2"));

        DispatchObject numC1 = Item(fs1, "NumC");
        DispatchObject p3 = Recover<DispatchObject>(Ok(Get(numC1, "Properties")));
        Ok(Method(p3, "Append", Recover<DispatchObject>(Ok(Method(numC1, "CreateProperty", "Format", 10, "Currency")))));
        Ok(Method(p3, "Append", Recover<DispatchObject>(Ok(Method(numC1, "CreateProperty", "Caption", 10, "Amount")))));
        DispatchObject dp3 = Recover<DispatchObject>(Ok(MethodRawArg3(numC1, "CreateProperty", "DecimalPlaces", 2, AllocByteVariant(2))));
        Ok(Method(p3, "Append", dp3));

        DispatchObject dtF1 = Item(fs1, "DtF");
        DispatchObject p4 = Recover<DispatchObject>(Ok(Get(dtF1, "Properties")));
        Ok(Method(p4, "Append", Recover<DispatchObject>(Ok(Method(dtF1, "CreateProperty", "Format", 10, "Short Date")))));

        DispatchObject tNoComp1 = Item(fs1, "TNoComp");
        DispatchObject p5 = Recover<DispatchObject>(Ok(Get(tNoComp1, "Properties")));
        Ok(Method(p5, "Append", Recover<DispatchObject>(Ok(Method(tNoComp1, "CreateProperty", "UnicodeCompression", 1, false)))));
        Ok(Method(fp1, "Close"));

        // Reopen: verify persisted properties and DML enforcement (3314, 3315, 3316, defaults).
        DatabaseObject fp2 = OpenDaoPath(path);
        DispatchObject fs2 = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(fp2, "TableDefs"))), "TFp"), "Fields")));
        DispatchObject p2Req = Recover<DispatchObject>(Ok(Get(Item(fs2, "TReq"), "Properties")));
        Assert.Equal(">", TextValue(Ok(Get(Item(p2Req, "Format"), "Value"))));
        Assert.Equal("Required Text", TextValue(Ok(Get(Item(p2Req, "Caption"), "Value"))));

        DispatchObject tAllowZ2 = Item(fs2, "TAllowZ");
        Assert.False(BoolValue(Ok(Get(tAllowZ2, "AllowZeroLength"))));
        Assert.True(BoolValue(Ok(Get(tAllowZ2, "Required"))));
        Assert.Equal("'att'", TextValue(Ok(Get(tAllowZ2, "DefaultValue"))));
        Assert.Equal("Len([TAllowZ])>=2\0", TextValue(Ok(Get(tAllowZ2, "ValidationRule"))));
        Assert.Equal("len>=2", TextValue(Ok(Get(tAllowZ2, "ValidationText"))));

        DispatchObject p2Num = Recover<DispatchObject>(Ok(Get(Item(fs2, "NumC"), "Properties")));
        Assert.Equal("Currency", TextValue(Ok(Get(Item(p2Num, "Format"), "Value"))));
        Assert.Equal("Amount", TextValue(Ok(Get(Item(p2Num, "Caption"), "Value"))));
        AssertScalar(Get(Item(p2Num, "DecimalPlaces"), "Value"), VarType.UI1, 2);

        DispatchObject p2Dt = Recover<DispatchObject>(Ok(Get(Item(fs2, "DtF"), "Properties")));
        Assert.Equal("Short Date", TextValue(Ok(Get(Item(p2Dt, "Format"), "Value"))));

        DispatchObject p2Nc = Recover<DispatchObject>(Ok(Get(Item(fs2, "TNoComp"), "Properties")));
        Assert.False(BoolValue(Ok(Get(Item(p2Nc, "UnicodeCompression"), "Value"))));

        AssertDaoError(Method(fp2, "Execute", "INSERT INTO TFp (ID, TReq, TAllowZ) VALUES (1, NULL, 'ok')", DbFailOnError), 3314, "DAO.Database", expectedErrorInfo: false);
        AssertDaoError(Method(fp2, "Execute", "INSERT INTO TFp (ID, TReq, TAllowZ) VALUES (2, '', 'ok')", DbFailOnError), 3315, "DAO.Database", expectedErrorInfo: false);
        AssertDaoError(Method(fp2, "Execute", "INSERT INTO TFp (ID, TReq, TAllowZ) VALUES (3, 'bad', 'ok')", DbFailOnError), 3316, "DAO.Database", expectedErrorInfo: false);
        AssertDaoError(Method(fp2, "Execute", "INSERT INTO TFp (ID, TReq, TAllowZ) VALUES (4, 'good', '')", DbFailOnError), 3315, "DAO.Database", expectedErrorInfo: false);
        AssertDaoError(Method(fp2, "Execute", "INSERT INTO TFp (ID, TReq, TAllowZ) VALUES (5, 'good', 'x')", DbFailOnError), 3316, "DAO.Database", expectedErrorInfo: false);

        Ok(Method(fp2, "Execute", "INSERT INTO TFp (ID) VALUES (10)", DbFailOnError));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(fp2, "OpenRecordset", "SELECT ID, TReq, TAllowZ, NumC, DtF FROM TFp ORDER BY ID", DbOpenSnapshot)));
        DispatchObject rsf = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(10, Int32Value(Ok(Get(Item(rsf, "ID"), "Value"))));
        Assert.Equal("def", TextValue(Ok(Get(Item(rsf, "TReq"), "Value"))));
        Assert.Equal("att", TextValue(Ok(Get(Item(rsf, "TAllowZ"), "Value"))));
        AssertScalar(Get(Item(rsf, "NumC"), "Value"), VarType.Currency, decimal.ToOACurrency(12.5m));
        AssertDouble(Get(Item(rsf, "DtF"), "Value"), VarType.Date, 46037d);
        Ok(Method(rs, "Close"));
        Ok(Method(fp2, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. r-q110 44e0dc019b.a1 Part A: ADO RecordCount & CursorType matrix
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ110_44e0dc019b_AdoRecordCount_and_CursorType_coercion_matrix(string extension, int dbVersion)
    {
        // evidence/r-q110-ready-gate/edit-coercions-linked-and-ado-recordcount-edges-accdb-mdb
        // (44e0dc019b.a1 ACCDB calls 36-264, Jet 4 MDB calls 533-612).
        string path = TempPath(extension);
        DatabaseObject db0 = CreateDaoDatabase(path, dbVersion);
        Ok(Method(db0, "Execute", "CREATE TABLE TRcEmpty (ID LONG CONSTRAINT PK_TRcE PRIMARY KEY, V LONG)", DbFailOnError));
        Ok(Method(db0, "Execute", "CREATE TABLE TRc (ID LONG CONSTRAINT PK_TRc PRIMARY KEY, V LONG)", DbFailOnError));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(db0, "Execute", $"INSERT INTO TRc VALUES ({i}, {i * 10})", DbFailOnError));
        }
        Ok(Method(db0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);

        // Empty table: server 0/1/2/3 (ACCDB & MDB); client 0/3 (ACCDB).
        AssertAdoMatrix(cn, loc: 2, reqCur: 0, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: -1, expCur: 0, expLck: 1);
        AssertAdoMatrix(cn, loc: 2, reqCur: 1, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: 0, expCur: 1, expLck: 1);
        AssertAdoMatrix(cn, loc: 2, reqCur: 2, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: -1, expCur: 3, expLck: 1);
        AssertAdoMatrix(cn, loc: 2, reqCur: 3, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: 0, expCur: 3, expLck: 1);
        if (dbVersion == DbVersion120)
        {
            AssertAdoMatrix(cn, loc: 3, reqCur: 0, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: 0, expCur: 3, expLck: 1);
            AssertAdoMatrix(cn, loc: 3, reqCur: 3, reqLck: 1, opt: 1, "SELECT ID, V FROM TRcEmpty ORDER BY ID", expRc: 0, expCur: 3, expLck: 1);
        }

        // Populated table (5 rows): server ForwardOnly (ACCDB & MDB).
        AdoRecordsetObject s0 = OpenAdoRs(cn, 2, 0, 1, 1, "SELECT ID, V FROM TRc ORDER BY ID");
        Assert.Equal(-1, Int32Value(Ok(Get(s0, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(s0, "CursorType"))));
        Ok(Method(s0, "MoveNext"));
        Assert.Equal(-1, Int32Value(Ok(Get(s0, "RecordCount"))));
        Assert.Equal(unchecked((int)0x80040E24), Fail(Method(s0, "MoveLast")).Scode);
        Ok(Method(s0, "Close"));

        if (dbVersion == DbVersion120)
        {
            // ACCDB populated server 1/2/3 read-only + client 0/1/2 read-only + client BatchOptimistic AddNew/Delete/Filter.
            AdoRecordsetObject s1 = OpenAdoRs(cn, 2, 1, 1, 1, "SELECT ID, V FROM TRc ORDER BY ID");
            Assert.Equal(5, Int32Value(Ok(Get(s1, "RecordCount"))));
            Assert.Equal(1, Int32Value(Ok(Get(s1, "CursorType"))));
            Ok(Method(s1, "MoveLast"));
            Assert.Equal(5, Int32Value(Ok(Get(s1, "RecordCount"))));
            Ok(Put(s1, "Filter", "V > 20"));
            Assert.Equal(3, Int32Value(Ok(Get(s1, "RecordCount"))));
            Ok(Method(s1, "Close"));

            AdoRecordsetObject s2 = OpenAdoRs(cn, 2, 2, 1, 1, "SELECT ID, V FROM TRc ORDER BY ID");
            Assert.Equal(-1, Int32Value(Ok(Get(s2, "RecordCount"))));
            Assert.Equal(3, Int32Value(Ok(Get(s2, "CursorType"))));
            Ok(Method(s2, "MoveNext"));
            Assert.Equal(-1, Int32Value(Ok(Get(s2, "RecordCount"))));
            Ok(Method(s2, "MoveLast"));
            Assert.Equal(-1, Int32Value(Ok(Get(s2, "RecordCount"))));
            Ok(Method(s2, "Close"));

            AdoRecordsetObject s3 = OpenAdoRs(cn, 2, 3, 1, 1, "SELECT ID, V FROM TRc ORDER BY ID");
            Assert.Equal(5, Int32Value(Ok(Get(s3, "RecordCount"))));
            Assert.Equal(3, Int32Value(Ok(Get(s3, "CursorType"))));
            Ok(Put(s3, "Filter", "V > 20"));
            Assert.Equal(3, Int32Value(Ok(Get(s3, "RecordCount"))));
            Ok(Method(s3, "Close"));

            for (int req = 0; req <= 2; req++)
            {
                AssertAdoMatrix(cn, loc: 3, reqCur: req, reqLck: 1, opt: 1, "SELECT ID, V FROM TRc ORDER BY ID", expRc: 5, expCur: 3, expLck: 1);
            }

            AdoRecordsetObject c3 = OpenAdoRs(cn, 3, 3, 4, 1, "SELECT ID, V FROM TRc ORDER BY ID");
            Assert.Equal(5, Int32Value(Ok(Get(c3, "RecordCount"))));
            DispatchObject c3f = Recover<DispatchObject>(Ok(Get(c3, "Fields")));
            Ok(Method(c3, "AddNew"));
            Ok(Put(Item(c3f, "ID"), "Value", 6));
            Ok(Put(Item(c3f, "V"), "Value", 60));
            Ok(Method(c3, "Update"));
            Assert.Equal(6, Int32Value(Ok(Get(c3, "RecordCount"))));
            Ok(Method(c3, "Delete"));
            Assert.Equal(5, Int32Value(Ok(Get(c3, "RecordCount"))));
            Ok(Put(c3, "Filter", "V > 20"));
            Assert.Equal(3, Int32Value(Ok(Get(c3, "RecordCount"))));
            Ok(Method(c3, "Close"));
        }
        else
        {
            // MDB mc3p (44e0dc019b.a1 calls 596-603): Client BatchOptimistic (3, 3, 4) RecordCount + Filter.
            AdoRecordsetObject mc3 = OpenAdoRs(cn, 3, 3, 4, 1, "SELECT ID, V FROM TRc ORDER BY ID");
            Assert.Equal(5, Int32Value(Ok(Get(mc3, "RecordCount"))));
            Ok(Put(mc3, "Filter", "V > 20"));
            Assert.Equal(3, Int32Value(Ok(Get(mc3, "RecordCount"))));
            Ok(Method(mc3, "Close"));
        }

        // Server Keyset Optimistic (2, 1, 3): AddNew -> 6, Delete -> 5, failed Filter preserves deleted-current state,
        // valid Filter -> 3 (ACCDB as1o #200-220, MDB ms1p #571-593).
        AdoRecordsetObject s1o = OpenAdoRs(cn, 2, 1, 3, 1, "SELECT ID, V FROM TRc ORDER BY ID");
        Assert.Equal(5, Int32Value(Ok(Get(s1o, "RecordCount"))));
        Assert.Equal(1, Int32Value(Ok(Get(s1o, "CursorType"))));
        DispatchObject s1of = Recover<DispatchObject>(Ok(Get(s1o, "Fields")));
        Ok(Method(s1o, "AddNew"));
        Ok(Put(Item(s1of, "ID"), "Value", 6));
        Ok(Put(Item(s1of, "V"), "Value", 60));
        Ok(Method(s1o, "Update"));
        Assert.Equal(6, Int32Value(Ok(Get(s1o, "RecordCount"))));
        Ok(Method(s1o, "Delete"));
        Assert.Equal(5, Int32Value(Ok(Get(s1o, "RecordCount"))));
        // Invalid filter expression fails without corrupting KeysetRowSource's deleted-current state or RecordCount.
        Assert.NotNull(Put(s1o, "Filter", "NoSuchCol = 1").Failure);
        Assert.Equal(5, Int32Value(Ok(Get(s1o, "RecordCount"))));
        Ok(Put(s1o, "Filter", "V > 20"));
        Assert.Equal(3, Int32Value(Ok(Get(s1o, "RecordCount"))));
        Ok(Method(s1o, "Close"));

        // Server TableDirect (512): Keyset ReadOnly, ForwardOnly->Keyset (-1), and Static->Keyset (N) recorded on both ACCDB & MDB
        // (evidence/r-q110-ready-gate/edit-coercions-linked-and-ado-recordcount-edges-accdb-mdb 44e0dc019b.a1,
        // evidence/r-q118-ado-recordcount/execute-command-accdb 85345c2f82.a1,
        // evidence/r-q118-ado-recordcount/execute-command-mdb 827241dacf.a1);
        // ACCDB also records server Dynamic+Optimistic (2,2,3 -> cur 1, rc -1), server TableDirect 2, and client TableDirect (3,3,1);
        // adCmdTable (2) with (3, 3, 1) reports exact count 5 on both ACCDB and MDB.
        AssertAdoMatrix(cn, loc: 2, reqCur: 1, reqLck: 1, opt: 512, "TRc", expRc: 5, expCur: 1, expLck: 1);
        AssertAdoMatrix(cn, loc: 2, reqCur: 0, reqLck: 1, opt: 512, "TRc", expRc: -1, expCur: 1, expLck: 1);
        AssertAdoMatrix(cn, loc: 2, reqCur: 3, reqLck: 1, opt: 512, "TRc", expRc: 5, expCur: 1, expLck: 1);
        AssertAdoMatrix(cn, loc: 3, reqCur: 3, reqLck: 1, opt: 2, "TRc", expRc: 5, expCur: 3, expLck: 1);
        if (dbVersion == DbVersion120)
        {
            AssertAdoMatrix(cn, loc: 2, reqCur: 2, reqLck: 3, opt: 1, "SELECT ID, V FROM TRc ORDER BY ID", expRc: -1, expCur: 1, expLck: 3);
            AssertAdoMatrix(cn, loc: 2, reqCur: 2, reqLck: 1, opt: 512, "TRc", expRc: -1, expCur: 1, expLck: 1);
            AssertAdoMatrix(cn, loc: 3, reqCur: 3, reqLck: 1, opt: 512, "TRc", expRc: 5, expCur: 3, expLck: 1);
        }
        else
        {
            // Negative boundaries on MDB:
            // - Unrecorded MDB adCmdTableDirect Dynamic (2) and client TableDirect refuse NotModelled.AdoCursorLock.
            AdoRecordsetObject mdbTd2 = CreateAdoRecordset();
            Ok(Put(mdbTd2, "CursorLocation", 2));
            AssertNotModelled(Method(mdbTd2, "Open", "TRc", cn, 2, 1, 512), "NotModelled.AdoCursorLock");

            AdoRecordsetObject mdbTdClient = CreateAdoRecordset();
            Ok(Put(mdbTdClient, "CursorLocation", 3));
            AssertNotModelled(Method(mdbTdClient, "Open", "TRc", cn, 3, 1, 512), "NotModelled.AdoCursorLock");

            // - Non-plain GROUP BY on MDB (2, 3, 1) reports exact count 5 (evidence/r-q118-ado-recordcount/server-static-mdb aa7c4e3af4.a1).
            AssertAdoMatrix(cn, loc: 2, reqCur: 3, reqLck: 1, opt: 1, "SELECT ID, Count(*) AS C FROM TRc GROUP BY ID", expRc: 5, expCur: 3, expLck: 1);

            // - Read-only (Mode=1) server MDB Keyset (2, 1, 1) reports exact count 5 (evidence/r-q118-ado-recordcount/server-keyset-mdb 1e767b783b.a1).
            AdoConnectionObject cnRo = OpenAceConnection(path, mode: 1);
            AssertAdoMatrix(cnRo, loc: 2, reqCur: 1, reqLck: 1, opt: 1, "SELECT ID, V FROM TRc ORDER BY ID", expRc: 5, expCur: 1, expLck: 1);
        }
    }

    private AdoRecordsetObject OpenAdoRs(AdoConnectionObject cn, int loc, int cur, int lck, int opt, string source)
    {
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", loc));
        Ok(Method(rs, "Open", source, cn, cur, lck, opt));
        return rs;
    }

    private void AssertAdoMatrix(
        AdoConnectionObject cn,
        int loc,
        int reqCur,
        int reqLck,
        int opt,
        string source,
        int expRc,
        int expCur,
        int expLck)
    {
        AdoRecordsetObject rs = OpenAdoRs(cn, loc, reqCur, reqLck, opt, source);
        Assert.Equal(expRc, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(expCur, Int32Value(Ok(Get(rs, "CursorType"))));
        Assert.Equal(expLck, Int32Value(Ok(Get(rs, "LockType"))));
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. r-q110 44e0dc019b.a1 Part B: LinkedSource & RefreshLink (ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ110_44e0dc019b_LinkedSource_dynaset_joins_and_RefreshLink_after_backend_AddColumn(
        string extension,
        int dbVersion)
    {
        // evidence/r-q110-ready-gate/edit-coercions-linked-and-ado-recordcount-edges-accdb-mdb
        // (44e0dc019b.a1 ACCDB calls 267-357, Jet 4 MDB calls 614-699).
        string dir = CreateTempDir("calcdb-w201-link-");
        string bePath = Path.Combine(dir, "q110-be" + extension);
        string fePath = Path.Combine(dir, "q110-fe" + extension);

        DatabaseObject be = CreateDaoDatabase(bePath, dbVersion);
        Ok(Method(be, "Execute", "CREATE TABLE TBe (ID LONG CONSTRAINT PK_TBe PRIMARY KEY, Val TEXT(20), Num LONG)", DbFailOnError));
        Ok(Method(be, "Execute", "INSERT INTO TBe VALUES (1, 'one', 10)", DbFailOnError));
        Ok(Method(be, "Execute", "INSERT INTO TBe VALUES (2, 'two', 20)", DbFailOnError));
        Ok(Method(be, "Execute", "INSERT INTO TBe VALUES (3, 'three', 30)", DbFailOnError));
        Ok(Method(be, "Close"));

        DatabaseObject fe0 = CreateDaoDatabase(fePath, dbVersion);
        Ok(Method(fe0, "Execute", "CREATE TABLE TLoc (ID LONG CONSTRAINT PK_TLoc PRIMARY KEY, Tag TEXT(10))", DbFailOnError));
        Ok(Method(fe0, "Execute", "INSERT INTO TLoc VALUES (1, 'L1')", DbFailOnError));
        Ok(Method(fe0, "Execute", "INSERT INTO TLoc VALUES (2, 'L2')", DbFailOnError));
        Ok(Method(fe0, "Execute", "INSERT INTO TLoc VALUES (4, 'L4')", DbFailOnError));
        DispatchObject lk = Recover<DispatchObject>(Ok(Method(fe0, "CreateTableDef", "TLk")));
        Ok(Put(lk, "Connect", ";DATABASE=" + bePath));
        Ok(Put(lk, "SourceTableName", "TBe"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(fe0, "TableDefs"))), "Append", lk));
        Ok(Method(fe0, "Close"));

        DatabaseObject fe1 = OpenDaoPath(fePath);
        DispatchObject rsDyn = Recover<DispatchObject>(Ok(Method(fe1, "OpenRecordset", "TLk", DbOpenDynaset)));
        Assert.Equal(1, Int32Value(Ok(Get(rsDyn, "RecordCount"))));
        Ok(Method(rsDyn, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(rsDyn, "RecordCount"))));
        Ok(Method(rsDyn, "FindFirst", "Num = 20"));
        Assert.False(BoolValue(Ok(Get(rsDyn, "NoMatch"))));
        DispatchObject df = Recover<DispatchObject>(Ok(Get(rsDyn, "Fields")));
        Assert.Equal("two", TextValue(Ok(Get(Item(df, "Val"), "Value"))));
        Ok(Method(rsDyn, "Edit"));
        Ok(Put(Item(df, "Val"), "Value", "two-ed"));
        Ok(Method(rsDyn, "Update"));
        Ok(Method(rsDyn, "AddNew"));
        Ok(Put(Item(df, "ID"), "Value", 4));
        Ok(Put(Item(df, "Val"), "Value", "four"));
        Ok(Put(Item(df, "Num"), "Value", 40));
        Ok(Method(rsDyn, "Update"));
        Ok(Method(rsDyn, "FindFirst", "ID = 4"));
        Ok(Method(rsDyn, "Delete"));
        Ok(Method(rsDyn, "Close"));

        // INNER JOIN and LEFT JOIN against linked table.
        DispatchObject rsLeft = Recover<DispatchObject>(Ok(Method(
            fe1,
            "OpenRecordset",
            "SELECT TLoc.ID, TLoc.Tag, TLk.Val FROM TLoc LEFT JOIN TLk ON TLoc.ID = TLk.ID ORDER BY TLoc.ID",
            DbOpenSnapshot)));
        DispatchObject lf = Recover<DispatchObject>(Ok(Get(rsLeft, "Fields")));
        Assert.Equal("one", TextValue(Ok(Get(Item(lf, "Val"), "Value"))));
        Ok(Method(rsLeft, "MoveNext"));
        Assert.Equal("two-ed", TextValue(Ok(Get(Item(lf, "Val"), "Value"))));
        Ok(Method(rsLeft, "MoveNext"));
        AssertNull(Get(Item(lf, "Val"), "Value"));
        Ok(Method(rsLeft, "Close"));

        // Backend ALTER TABLE ADD COLUMN Extra LONG + UPDATE.
        DatabaseObject be2 = OpenDaoPath(bePath);
        Ok(Method(be2, "Execute", "ALTER TABLE TBe ADD COLUMN Extra LONG", DbFailOnError));
        Ok(Method(be2, "Execute", "UPDATE TBe SET Extra = ID * 100", DbFailOnError));
        Ok(Method(be2, "Close"));

        // Frontend sees Fields.Count = 4 (VT_I2) before & after RefreshLink and queries the new Extra column.
        DispatchObject tdLk = Item(Recover<DispatchObject>(Ok(Get(fe1, "TableDefs"))), "TLk");
        AssertScalar(Get(Recover<DispatchObject>(Ok(Get(tdLk, "Fields"))), "Count"), VarType.I2, 4);
        Ok(Method(tdLk, "RefreshLink"));
        AssertScalar(Get(Recover<DispatchObject>(Ok(Get(tdLk, "Fields"))), "Count"), VarType.I2, 4);

        DispatchObject rsEx = Recover<DispatchObject>(Ok(Method(fe1, "OpenRecordset", "SELECT ID, Val, Extra FROM TLk ORDER BY ID", DbOpenSnapshot)));
        DispatchObject ef = Recover<DispatchObject>(Ok(Get(rsEx, "Fields")));
        Assert.Equal(100, Int32Value(Ok(Get(Item(ef, "Extra"), "Value"))));
        Ok(Method(rsEx, "MoveNext"));
        Assert.Equal("two-ed", TextValue(Ok(Get(Item(ef, "Val"), "Value"))));
        Assert.Equal(200, Int32Value(Ok(Get(Item(ef, "Extra"), "Value"))));
        Ok(Method(rsEx, "MoveNext"));
        Assert.Equal(300, Int32Value(Ok(Get(Item(ef, "Extra"), "Value"))));
        Ok(Method(rsEx, "Close"));
        Ok(Method(fe1, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. r-q110 44e0dc019b.a1 Part C: DAO Edit coercions (ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ110_44e0dc019b_Dao_Edit_coercions_bankers_rounding_and_error_timing(string extension, int dbVersion)
    {
        // evidence/r-q110-ready-gate/edit-coercions-linked-and-ado-recordcount-edges-accdb-mdb
        // (44e0dc019b.a1 ACCDB calls 358-501, Jet 4 MDB calls 700-778).
        string path = TempPath(extension);
        DatabaseObject db0 = CreateDaoDatabase(path, dbVersion);
        Ok(Method(db0, "Execute",
            "CREATE TABLE TEd (ID LONG CONSTRAINT PK_TEd PRIMARY KEY, CB BYTE, CI SHORT, CL LONG, CS SINGLE, CD DOUBLE, CC CURRENCY, CDT DATETIME, CYN YESNO, CT TEXT(5), CM MEMO, CBIN BINARY(4), CG GUID, CReq TEXT(10), CNoZ TEXT(10))",
            DbFailOnError));
        DispatchObject tdFs = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(db0, "TableDefs"))), "TEd"), "Fields")));
        Ok(Put(Item(tdFs, "CReq"), "Required", true));
        Ok(Put(Item(tdFs, "CNoZ"), "AllowZeroLength", false));
        Ok(Method(db0, "Close"));

        DatabaseObject db = OpenDaoPath(path);
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TEd", DbOpenDynaset)));
        DispatchObject f = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(f, "ID");
        DispatchObject fB = Item(f, "CB");
        DispatchObject fI = Item(f, "CI");
        DispatchObject fL = Item(f, "CL");
        DispatchObject fS = Item(f, "CS");
        DispatchObject fD = Item(f, "CD");
        DispatchObject fC = Item(f, "CC");
        DispatchObject fDt = Item(f, "CDT");
        DispatchObject fYn = Item(f, "CYN");
        DispatchObject fT = Item(f, "CT");
        DispatchObject fM = Item(f, "CM");
        DispatchObject fBin = Item(f, "CBIN");
        DispatchObject fG = Item(f, "CG");
        DispatchObject fReq = Item(f, "CReq");
        DispatchObject fNoZ = Item(f, "CNoZ");

        // Initial AddNew.
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 1));
        Ok(PutRawVariant(fB, "Value", AllocByteVariant(1)));
        Ok(Put(fI, "Value", (short)2));
        Ok(Put(fL, "Value", 3));
        Ok(PutRawVariant(fS, "Value", AllocSingleVariant(1.5f)));
        Ok(Put(fD, "Value", 2.5d));
        Ok(PutRawVariant(fC, "Value", AllocCurrencyVariant(10m)));
        Ok(PutRawVariant(fDt, "Value", AllocDateVariant(46037d)));
        Ok(Put(fYn, "Value", false));
        Ok(Put(fT, "Value", "ab"));
        Ok(Put(fM, "Value", "memo"));
        Ok(Put(fBin, "Value", new byte[] { 1, 2, 3, 4 }));
        Ok(Put(fG, "Value", "{12345678-1234-1234-1234-1234567890AB}"));
        Ok(Put(fReq, "Value", "req1"));
        Ok(Put(fNoZ, "Value", "nz1"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveFirst"));

        // " 42 " coercion across scalar types (ACCDB calls 394-411).
        Ok(Method(rs, "Edit"));
        foreach (DispatchObject target in new[] { fB, fI, fL, fS, fD, fC, fYn, fT })
        {
            Ok(Put(target, "Value", " 42 "));
        }
        Ok(Method(rs, "Update"));
        AssertScalar(Get(fB, "Value"), VarType.UI1, 42);
        AssertScalar(Get(fI, "Value"), VarType.I2, 42);
        AssertScalar(Get(fL, "Value"), VarType.I4, 42);
        AssertDouble(Get(fS, "Value"), VarType.R4, 42d);
        AssertDouble(Get(fD, "Value"), VarType.R8, 42d);
        AssertScalar(Get(fC, "Value"), VarType.Currency, decimal.ToOACurrency(42m));
        Assert.True(BoolValue(Ok(Get(fYn, "Value"))));
        Assert.Equal(" 42 ", TextValue(Ok(Get(fT, "Value"))));

        // True -> Byte fails 3421 with IErrorInfo; other scalars store -1 / "-1" (calls 412-429).
        Ok(Method(rs, "Edit"));
        AssertDaoError(Put(fB, "Value", true), 3421, "DAO.Field", expectedErrorInfo: true);
        foreach (DispatchObject target in new[] { fI, fL, fS, fD, fC, fYn, fT })
        {
            Ok(Put(target, "Value", true));
        }
        Ok(Method(rs, "Update"));
        AssertScalar(Get(fB, "Value"), VarType.UI1, 42);
        AssertScalar(Get(fI, "Value"), VarType.I2, -1);
        AssertScalar(Get(fL, "Value"), VarType.I4, -1);
        AssertDouble(Get(fS, "Value"), VarType.R4, -1d);
        AssertDouble(Get(fD, "Value"), VarType.R8, -1d);
        AssertScalar(Get(fC, "Value"), VarType.Currency, decimal.ToOACurrency(-1m));
        Assert.True(BoolValue(Ok(Get(fYn, "Value"))));
        Assert.Equal("-1", TextValue(Ok(Get(fT, "Value"))));

        // Banker's rounding: 2.5 -> Byte 2, 3.5 -> Int 4, 3.7 -> Long 4 (calls 430-437, 736-743).
        Ok(Method(rs, "Edit"));
        Ok(Put(fB, "Value", 2.5d));
        Ok(Put(fI, "Value", 3.5d));
        Ok(Put(fL, "Value", 3.7d));
        Ok(Method(rs, "Update"));
        AssertScalar(Get(fB, "Value"), VarType.UI1, 2);
        AssertScalar(Get(fI, "Value"), VarType.I2, 4);
        AssertScalar(Get(fL, "Value"), VarType.I4, 4);

        // Conversion & overflow failures at Value put (3421), over-length at Value put (3163 with IErrorInfo),
        // "" -> BINARY(4) succeeds, Null -> YesNo succeeds (calls 438-465, 744-750).
        Ok(Method(rs, "Edit"));
        foreach (DispatchObject target in new[] { fB, fI, fL, fS, fD, fC, fDt, fYn, fG })
        {
            AssertDaoError(Put(target, "Value", ""), 3421, "DAO.Field", expectedErrorInfo: true);
            AssertDaoError(Put(target, "Value", "abc"), 3421, "DAO.Field", expectedErrorInfo: true);
        }
        Ok(Put(fBin, "Value", ""));
        AssertDaoError(Put(fB, "Value", 300), 3421, "DAO.Field", expectedErrorInfo: true);
        AssertDaoError(Put(fB, "Value", -1), 3421, "DAO.Field", expectedErrorInfo: true);
        AssertDaoError(Put(fI, "Value", 40000), 3421, "DAO.Field", expectedErrorInfo: true);
        AssertDaoError(Put(fI, "Value", -40000), 3421, "DAO.Field", expectedErrorInfo: true);
        AssertDaoError(Put(fT, "Value", "123456"), 3163, "DAO.Field", expectedErrorInfo: true);
        AssertDaoError(Put(fBin, "Value", new byte[] { 1, 2, 3, 4, 5 }), 3163, "DAO.Field", expectedErrorInfo: true);
        Ok(Put(fYn, "Value", DbNull()));
        Ok(Method(rs, "CancelUpdate"));

        // Required=True Null -> 3314 at Update; AllowZeroLength=False "" -> 3315 at Update (calls 466-481, 751-758).
        Ok(Method(rs, "Edit"));
        Ok(Put(fReq, "Value", DbNull()));
        AssertDaoError(Method(rs, "Update"), 3314, "DAO.Recordset", expectedErrorInfo: false);
        Ok(Method(rs, "CancelUpdate"));

        Ok(Method(rs, "Edit"));
        Ok(Put(fNoZ, "Value", ""));
        AssertDaoError(Method(rs, "Update"), 3315, "DAO.Recordset", expectedErrorInfo: false);
        Ok(Method(rs, "CancelUpdate"));

        Ok(Method(rs, "Edit"));
        Ok(Put(fT, "Value", ""));
        Ok(Put(fM, "Value", ""));
        Ok(Put(fB, "Value", DbNull()));
        Ok(Method(rs, "Update"));
        Assert.Equal("", TextValue(Ok(Get(fT, "Value"))));
        Assert.Equal("", TextValue(Ok(Get(fM, "Value"))));
        AssertNull(Get(fB, "Value"));

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }
}
