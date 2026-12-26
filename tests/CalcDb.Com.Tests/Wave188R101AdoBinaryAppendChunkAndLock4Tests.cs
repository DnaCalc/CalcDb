using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 188 Track 2 regression tests replaying sealed ACE 16 <c>r-q101-ready-gate</c> records:
/// <list type="bullet">
/// <item><c>evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb</c> (<c>ac0e9be10d.a1</c>):
/// ADO Server Keyset <c>(2, 1, 3)</c> <c>Field.AppendChunk</c> matrix (multi-chunk AddNew &amp; Edit, 0-byte chunks
/// alone vs followed by data, <c>VT_NULL</c> on LBin vs Memo, <c>VT_EMPTY</c>/<c>VT_I4</c> <c>0x800A0BB9</c>,
/// <c>Missing</c>/0-arg/2-arg raw <c>DISP_E_BADPARAMCOUNT</c> <c>0x8002000E</c>, cross-type &amp; odd-byte BSTR/UI1,
/// untyped <c>VT_BYREF|VT_VARIANT</c> &amp; typed <c>VT_BYREF|VT_BSTR</c>) and ADO SQL binary cursors
/// (<c>BINARY(16)</c>, <c>VARBINARY(32)</c>, <c>LONGBINARY</c>) across Server ForwardOnly <c>(2, 0, 1)</c>,
/// Server Keyset <c>(2, 1, 3)</c>, Client Static <c>(3, 3, 1)</c>, and Client Batch <c>(3, 3, 4)</c>.</item>
/// <item><c>evidence/r-q101-ready-gate/lock-xproc-recordcount-and-optimistic-partial-accdb-mdb</c> (<c>0694cf44ba.a1</c>):
/// Multi-User Locking Wave 4 across ACCDB and Jet 4 MDB (non-overlapping two-column <c>dbOptimistic</c> same-row
/// <c>3197</c> vs different-row same-page ok vs <c>dbPessimistic</c> <c>3260</c>; cross-process <c>RecordCount</c>
/// visibility ladder across immediate, <c>Idle(8)</c>, <c>Requery()</c>, <c>TableDefs.Refresh</c>, and secondary
/// <c>ReadOnly</c> <c>OpenDatabase</c>; multi-page bulk <c>UPDATE</c> vs open readers, uncommitted optimistic
/// <c>Edit</c>, and uncommitted pessimistic <c>Edit</c> under <c>dbFailOnError=128</c> vs <c>Options=0</c> partial
/// page skip).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave188R101AdoBinaryAppendChunkAndLock4Tests : ComManagedTestBase
{
    private const int HResultAdoWrongArg = unchecked((int)0x800A0BB9);
    private const int HResultAdoSortUnsupported = unchecked((int)0x800A0CB3);
    private const int HResultDao3020 = unchecked((int)0x800A0BCC);
    private const int HResultDao3197 = unchecked((int)0x800A0C7D);
    private const int HResultDao3251 = unchecked((int)0x800A0CB3);
    private const int HResultDao3260 = unchecked((int)0x800A0CBC);

    [Fact]
    public void Replay_ac0e9be10d_ado_appendchunk_and_binary_cursor_accdb()
    {
        // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 4-615)
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, options: DbVersion120, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Bin16 BINARY(16), VBin VARBINARY(32), LBin LONGBINARY, M MEMO)", 128));

        // Seed rows 1, 2, 3 via DAO dynaset (calls 6-42).
        DispatchObject rsd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        DispatchObject rsdf = Recover<DispatchObject>(Ok(Get(rsd, "Fields")));
        DispatchObject dId = Item(rsdf, "ID");
        DispatchObject dB16 = Item(rsdf, "Bin16");
        DispatchObject dVb = Item(rsdf, "VBin");
        DispatchObject dLb = Item(rsdf, "LBin");
        DispatchObject dM = Item(rsdf, "M");

        Ok(Method(rsd, "AddNew"));
        Ok(Put(dId, "Value", 1));
        Ok(Put(dB16, "Value", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }));
        Ok(Put(dVb, "Value", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }));
        Ok(Put(dLb, "Value", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 }));
        Ok(Put(dM, "Value", "seed-1"));
        Ok(Method(rsd, "Update"));

        Ok(Method(rsd, "AddNew"));
        Ok(Put(dId, "Value", 2));
        Ok(Put(dB16, "Value", DbNull()));
        Ok(Put(dVb, "Value", DbNull()));
        Ok(Put(dLb, "Value", DbNull()));
        Ok(Put(dM, "Value", DbNull()));
        Ok(Method(rsd, "Update"));

        Ok(Method(rsd, "AddNew"));
        Ok(Put(dId, "Value", 3));
        Ok(Put(dB16, "Value", new byte[] { 0x11, 0x22, 0x33 }));
        Ok(Put(dVb, "Value", Array.Empty<byte>()));
        Ok(Put(dLb, "Value", Array.Empty<byte>()));
        Ok(Put(dM, "Value", ""));
        Ok(Method(rsd, "Update"));

        Ok(Method(rsd, "Close"));
        Ok(Method(db, "Close"));

        // --- Part 1: ADO Server Keyset (2, 1, 3) Field.AppendChunk matrix (calls 48-296) ---
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rk = CreateAdoRecordset();
        Ok(Put(rk, "CursorLocation", 2));
        Ok(Method(rk, "Open", "SELECT ID, LBin, M FROM T ORDER BY ID", cn, 1, 3, 1));
        DispatchObject rkf = Recover<DispatchObject>(Ok(Get(rk, "Fields")));
        AdoFieldObject rkId = (AdoFieldObject)Item(rkf, "ID");
        AdoFieldObject rkLb = (AdoFieldObject)Item(rkf, "LBin");
        AdoFieldObject rkM = (AdoFieldObject)Item(rkf, "M");

        // Row 10: AddNew multi-chunk LBin & M, Update, ActualSize + GetChunk (calls 63-75).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 10));
        Ok(Method(rkLb, "AppendChunk", new byte[] { 0x01, 0x02, 0x03 }));
        Ok(Method(rkLb, "AppendChunk", new byte[] { 0x04, 0x05, 0x06, 0x07 }));
        Ok(Method(rkM, "AppendChunk", "Hello-"));
        Ok(Method(rkM, "AppendChunk", "World"));
        Ok(Method(rk, "Update"));
        Assert.Equal(7, Int32Value(Ok(Get(rkLb, "ActualSize"))));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, BytesValue(Ok(Method(rkLb, "GetChunk", 4))));
        Assert.Equal(new byte[] { 0x05, 0x06, 0x07 }, BytesValue(Ok(Method(rkLb, "GetChunk", 10))));
        Assert.Equal(22, Int32Value(Ok(Get(rkM, "ActualSize"))));
        Assert.Equal("Hello-", TextValue(Ok(Method(rkM, "GetChunk", 6))));
        Assert.Equal("World", TextValue(Ok(Method(rkM, "GetChunk", 10))));

        // Row 11: 0-byte chunk followed by non-empty chunk (calls 76-82).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 11));
        Ok(Method(rkLb, "AppendChunk", Array.Empty<byte>()));
        Ok(Method(rkLb, "AppendChunk", new byte[] { 0xAA, 0x55 }));
        Ok(Method(rkM, "AppendChunk", ""));
        Ok(Method(rkM, "AppendChunk", "after-empty"));
        Ok(Method(rk, "Update"));

        // Row 12: 0-byte chunk alone -> VT_NULL on both LBin and M (calls 83-87).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 12));
        Ok(Method(rkLb, "AppendChunk", Array.Empty<byte>()));
        Ok(Method(rkM, "AppendChunk", ""));
        Ok(Method(rk, "Update"));

        // Row 13: AppendChunk(VT_NULL) -> VT_NULL on LBin, VT_BSTR "" on M (calls 88-92).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 13));
        Ok(Method(rkLb, "AppendChunk", DbNull()));
        Ok(Method(rkM, "AppendChunk", DbNull()));
        Ok(Method(rk, "Update"));

        // Row 14: AppendChunk(VT_EMPTY) -> 0x800A0BB9 (ADODB.Field, helpContext 1240641), Update still succeeds (calls 93-97).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 14));
        AssertAdoFieldWrongArg(Fail(Method(rkLb, "AppendChunk", Empty())));
        AssertAdoFieldWrongArg(Fail(Method(rkM, "AppendChunk", Empty())));
        Ok(Method(rk, "Update"));

        // Row 15: Missing, 0-arg, and 2-arg via IDispatch::Invoke -> raw DISP_E_BADPARAMCOUNT (0x8002000E, no IErrorInfo) (calls 98-104).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 15));
        NativeVariant missingVar = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
        AssertRawBadParamCount(InvokeAppendChunkRaw(rkLb, &missingVar, 1));
        AssertRawBadParamCount(InvokeAppendChunkRaw(rkM, &missingVar, 1));
        AssertRawBadParamCount(InvokeAppendChunkRaw(rkM, null, 0));
        using (OwnedVariant aVar = OwnedVariant.FromText("a"))
        using (OwnedVariant bVar = OwnedVariant.FromText("b"))
        {
            NativeVariant* twoArgs = stackalloc NativeVariant[2];
            twoArgs[0] = *bVar.Pointer;
            twoArgs[1] = *aVar.Pointer;
            AssertRawBadParamCount(InvokeAppendChunkRaw(rkM, twoArgs, 2));
        }
        Ok(Method(rk, "CancelUpdate"));

        // Row 16: AppendChunk(VT_I4) -> 0x800A0BB9 (ADODB.Field, helpContext 1240641), Update succeeds (calls 105-109).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 16));
        AssertAdoFieldWrongArg(Fail(Method(rkLb, "AppendChunk", 12345)));
        AssertAdoFieldWrongArg(Fail(Method(rkM, "AppendChunk", 12345)));
        Ok(Method(rk, "Update"));

        // Row 17: VT_BSTR "AB" on LBin (UTF-16LE bytes); odd 3-byte BSTR (41 42 43) on M (truncated to 2B "䉁") (calls 110-114).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 17));
        Ok(Method(rkLb, "AppendChunk", "AB"));
        nint oddMemoBstr = Bstrs.FromBytes([0x41, 0x42, 0x43]);
        try
        {
            NativeVariant oddMemoVar = new() { Vt = (ushort)VarType.Bstr, Pointer = oddMemoBstr };
            Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkM, &oddMemoVar, 1).Hr);
        }
        finally
        {
            Bstrs.Free(oddMemoBstr);
        }
        Ok(Method(rk, "Update"));

        // Row 18: odd 3-byte BSTR (01 02 03) on LBin (truncated to 0102); VT_ARRAY|VT_UI1 41004200 on M -> "AB" (calls 115-119).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 18));
        nint oddBinBstr = Bstrs.FromBytes([0x01, 0x02, 0x03]);
        try
        {
            NativeVariant oddBinVar = new() { Vt = (ushort)VarType.Bstr, Pointer = oddBinBstr };
            Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkLb, &oddBinVar, 1).Hr);
        }
        finally
        {
            Bstrs.Free(oddBinBstr);
        }
        Ok(Method(rkM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42, 0x00 }));
        Ok(Method(rk, "Update"));

        // Row 19: ByRef untyped VT_BYREF|VT_VARIANT and typed VT_BYREF|VT_BSTR on LBin and M (calls 120-126).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 19));
        using (OwnedVariant abInner = OwnedVariant.FromText("AB"))
        using (OwnedVariant brVarInner = OwnedVariant.FromText("br-var"))
        {
            nint cdBstr = Marshal.StringToBSTR("CD");
            nint typedBstr = Marshal.StringToBSTR("+typed");
            try
            {
                NativeVariant byRefAb = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)abInner.Pointer };
                NativeVariant byRefCd = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&cdBstr) };
                NativeVariant byRefBrVar = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)brVarInner.Pointer };
                NativeVariant byRefTyped = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&typedBstr) };

                Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkLb, &byRefAb, 1).Hr);
                Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkLb, &byRefCd, 1).Hr);
                Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkM, &byRefBrVar, 1).Hr);
                Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkM, &byRefTyped, 1).Hr);
                // Caller ByRef variables are unmodified.
                Assert.Equal("AB", Bstrs.Chars(abInner.Pointer->Pointer).ToString());
                Assert.Equal("CD", Bstrs.Chars(cdBstr).ToString());
                Assert.Equal("br-var", Bstrs.Chars(brVarInner.Pointer->Pointer).ToString());
                Assert.Equal("+typed", Bstrs.Chars(typedBstr).ToString());
            }
            finally
            {
                Bstrs.Free(cdBstr);
                Bstrs.Free(typedBstr);
            }
        }
        Ok(Method(rk, "Update"));

        // Row 1 (existing row Edit): multi-chunk replace on LBin & M (calls 127-132).
        Ok(Method(rk, "MoveFirst"));
        // Gate 4 Finding #5: existing-row cross-type, VT_I4, and ByRef AppendChunk remain refused by name.
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(rkLb, "AppendChunk", "AB")).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(rkM, "AppendChunk", new byte[] { 0x41, 0x00 })).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(rkLb, "AppendChunk", 123)).Description);
        Ok(Method(rkLb, "AppendChunk", new byte[] { 0xBE, 0xEF }));
        Ok(Method(rkLb, "AppendChunk", new byte[] { 0x00, 0x11 }));
        Ok(Method(rkM, "AppendChunk", "ed-1"));
        Ok(Method(rkM, "AppendChunk", "-ed-2"));
        Ok(Method(rk, "Update"));

        // Negative boundaries on AppendChunk: unrecorded VarTypes, 0-byte UI1 on Memo, non-BSTR ByRef;
        // odd byte[] on Memo over server keyset fails 0x80004005 (Provider "Unspecified error", helpContext 1240640;
        // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb 1f936240d0.a1 call 69).
        Ok(Method(rk, "AddNew"));
        Ok(Put(rkId, "Value", 99));
        Assert.Contains("NotModelled.AdoFieldAppendChunkArg", Fail(Method(rkLb, "AppendChunk", 3.14)).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkArg", Fail(Method(rkM, "AppendChunk", Array.Empty<byte>())).Description);
        Failure oddMemoErr = Fail(Method(rkM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42 }));
        Assert.Equal(unchecked((int)0x80004005), oddMemoErr.Scode);
        Assert.Equal("Provider", oddMemoErr.Source);
        Assert.Equal("Unspecified error", oddMemoErr.Description);
        Assert.Equal(1240640, oddMemoErr.HelpContext);
        int byRefI4Val = 7;
        NativeVariant byRefI4 = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&byRefI4Val) };
        Assert.Contains("NotModelled.AdoFieldAppendChunkArg", InvokeAppendChunkRaw(rkLb, &byRefI4, 1).ExcepDescription);
        Ok(Method(rk, "CancelUpdate"));

        Ok(Method(rk, "Close"));

        // Verify Part 1 persistence via Client Static (3, 3, 1) (calls 139-293).
        AdoRecordsetObject rchk = CreateAdoRecordset();
        Ok(Put(rchk, "CursorLocation", 3));
        Ok(Method(rchk, "Open", "SELECT ID, LBin, M FROM T WHERE ID = 1 OR ID >= 10 ORDER BY ID", cn, 3, 1, 1));
        DispatchObject rchkF = Recover<DispatchObject>(Ok(Get(rchk, "Fields")));
        var expectedPart1 = new (int Id, int LbSize, byte[]? LbVal, int MSize, string? MVal)[]
        {
            (1, 4, [0xBE, 0xEF, 0x00, 0x11], 18, "ed-1-ed-2"),
            (10, 7, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07], 22, "Hello-World"),
            (11, 2, [0xAA, 0x55], 22, "after-empty"),
            (12, 0, null, 0, null),
            (13, 0, null, 0, ""),
            (14, 0, null, 0, null),
            (16, 0, null, 0, null),
            (17, 4, [0x41, 0x00, 0x42, 0x00], 2, "\u4241"),
            (18, 2, [0x01, 0x02], 4, "AB"),
            (19, 8, [0x41, 0x00, 0x42, 0x00, 0x43, 0x00, 0x44, 0x00], 24, "br-var+typed"),
        };
        foreach (var exp in expectedPart1)
        {
            Assert.False(BoolValue(Ok(Get(rchk, "EOF"))));
            DispatchObject f0 = Item(rchkF, 0);
            DispatchObject f1 = Item(rchkF, 1);
            DispatchObject f2 = Item(rchkF, 2);
            Assert.Equal(exp.Id, Int32Value(Ok(Get(f0, "Value"))));
            Assert.Equal(exp.LbSize, Int32Value(Ok(Get(f1, "ActualSize"))));
            if (exp.LbVal is null)
            {
                AssertIsNull(Ok(Get(f1, "Value")));
            }
            else
            {
                Assert.Equal(exp.LbVal, BytesValue(Ok(Get(f1, "Value"))));
            }
            Assert.Equal(exp.MSize, Int32Value(Ok(Get(f2, "ActualSize"))));
            if (exp.MVal is null)
            {
                AssertIsNull(Ok(Get(f2, "Value")));
            }
            else
            {
                Assert.Equal(exp.MVal, TextValue(Ok(Get(f2, "Value"))));
            }
            Ok(Method(rchk, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rchk, "EOF"))));
        Ok(Method(rchk, "Close"));
        Ok(Method(cn, "Close"));

        // --- Part 2: Binary Cursor across all 4 cursors (calls 301-615) ---
        AdoConnectionObject cn2 = OpenAceConnection(path);
        const string binSql = "SELECT ID, Bin16, VBin, LBin FROM T WHERE ID <= 3 ORDER BY ID";

        // 2a: Server ForwardOnly (2, 0, 1) (calls 309-396).
        AdoRecordsetObject rFo = CreateAdoRecordset();
        Ok(Put(rFo, "CursorLocation", 2));
        Ok(Method(rFo, "Open", binSql, cn2, 0, 1, 1));
        DispatchObject fof = Recover<DispatchObject>(Ok(Get(rFo, "Fields")));
        AssertBinaryFieldsMeta(fof, (3, 4, 4, 122), (204, 16, 16, 106), (204, 32, 4, 106), (205, 1073741823, 4, 234));
        // Row 1: unconsumed non-null LBin.Value works!
        Assert.Equal(1, Int32Value(Ok(Get(Item(fof, 0), "Value"))));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, BytesValue(Ok(Get(Item(fof, 1), "Value"))));
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, BytesValue(Ok(Get(Item(fof, 2), "Value"))));
        Assert.Equal(new byte[] { 0xBE, 0xEF, 0x00, 0x11 }, BytesValue(Ok(Get(Item(fof, 3), "Value"))));
        Ok(Method(rFo, "MoveNext"));
        // Row 2: all Null.
        Assert.Equal(2, Int32Value(Ok(Get(Item(fof, 0), "Value"))));
        AssertIsNull(Ok(Get(Item(fof, 1), "Value")));
        AssertIsNull(Ok(Get(Item(fof, 2), "Value")));
        AssertIsNull(Ok(Get(Item(fof, 3), "Value")));
        Ok(Method(rFo, "MoveNext"));
        // Row 3: Bin16 zero-padded to 16B; VBin and LBin are VT_NULL.
        Assert.Equal(3, Int32Value(Ok(Get(Item(fof, 0), "Value"))));
        Assert.Equal(16, Int32Value(Ok(Get(Item(fof, 1), "ActualSize"))));
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, BytesValue(Ok(Get(Item(fof, 1), "Value"))));
        AssertIsNull(Ok(Get(Item(fof, 2), "Value")));
        AssertIsNull(Ok(Get(Item(fof, 3), "Value")));
        Ok(Method(rFo, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rFo, "EOF"))));
        Ok(Method(rFo, "Close"));

        // 2b: Server Keyset (2, 1, 3) (calls 397-460).
        AdoRecordsetObject rKs = CreateAdoRecordset();
        Ok(Put(rKs, "CursorLocation", 2));
        Ok(Method(rKs, "Open", binSql, cn2, 1, 3, 1));
        DispatchObject ksf = Recover<DispatchObject>(Ok(Get(rKs, "Fields")));
        AssertBinaryFieldsMeta(ksf, (3, 4, 4, 118), (204, 16, 16, 102), (204, 32, 4, 102), (205, 1073741823, 4, 230));
        DispatchObject ksB16 = Item(ksf, "Bin16");
        DispatchObject ksVb = Item(ksf, "VBin");
        DispatchObject ksLb = Item(ksf, "LBin");
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, BytesValue(Ok(Get(ksB16, "Value"))));
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, BytesValue(Ok(Get(ksVb, "Value"))));
        Assert.Equal(new byte[] { 0xBE, 0xEF }, BytesValue(Ok(Method(ksLb, "GetChunk", 2))));
        Assert.Equal(new byte[] { 0x00, 0x11 }, BytesValue(Ok(Method(ksLb, "GetChunk", 10))));
        Ok(Put(ksB16, "Value", new byte[] { 0xF0, 0xE0, 0xD0, 0xC0 }));
        Ok(Put(ksVb, "Value", new byte[] { 0x00, 0x11 }));
        Ok(Put(ksLb, "Value", new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC }));
        Ok(Method(rKs, "Update"));
        Ok(Method(rKs, "MoveNext"));
        Ok(Put(ksB16, "Value", Array.Empty<byte>()));
        Ok(Put(ksVb, "Value", Array.Empty<byte>()));
        Ok(Put(ksLb, "Value", Array.Empty<byte>()));
        Ok(Method(rKs, "Update"));
        Ok(Method(rKs, "MoveNext"));
        Ok(Put(ksB16, "Value", DbNull()));
        Ok(Put(ksVb, "Value", DbNull()));
        Ok(Put(ksLb, "Value", DbNull()));
        Ok(Method(rKs, "Update"));
        Ok(Put(rKs, "Filter", "ID = 1"));
        Assert.Equal(1, Int32Value(Ok(Get(rKs, "RecordCount"))));
        Ok(Put(rKs, "Filter", 0));
        Failure fSort = Fail(Put(rKs, "Sort", "ID DESC"));
        Assert.Equal(HResultAdoSortUnsupported, fSort.Scode);
        Assert.Equal("ADODB.Recordset", fSort.Source);
        Assert.Equal(1240648, fSort.HelpContext);
        Ok(Method(rKs, "Close"));

        // 2c: Client Static (3, 3, 1) (calls 461-546).
        AdoRecordsetObject rCs = CreateAdoRecordset();
        Ok(Put(rCs, "CursorLocation", 3));
        Ok(Method(rCs, "Open", binSql, cn2, 3, 1, 1));
        DispatchObject csf = Recover<DispatchObject>(Ok(Get(rCs, "Fields")));
        AssertBinaryFieldsMeta(csf, (3, 4, 4, 122), (204, 16, 16, 106), (204, 32, 2, 106), (205, 1073741823, 6, 234));
        Assert.Equal(1, Int32Value(Ok(Get(Item(csf, 0), "Value"))));
        Assert.Equal(new byte[] { 0xF0, 0xE0, 0xD0, 0xC0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, BytesValue(Ok(Get(Item(csf, 1), "Value"))));
        Assert.Equal(new byte[] { 0x00, 0x11 }, BytesValue(Ok(Get(Item(csf, 2), "Value"))));
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56 }, BytesValue(Ok(Method(Item(csf, 3), "GetChunk", 3))));
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC }, BytesValue(Ok(Get(Item(csf, 3), "Value"))));
        Ok(Method(rCs, "MoveNext"));
        AssertIsNull(Ok(Get(Item(csf, 1), "Value")));
        AssertIsNull(Ok(Get(Item(csf, 2), "Value")));
        AssertIsNull(Ok(Method(Item(csf, 3), "GetChunk", 3)));
        AssertIsNull(Ok(Get(Item(csf, 3), "Value")));
        Ok(Method(rCs, "MoveNext"));
        AssertIsNull(Ok(Get(Item(csf, 1), "Value")));
        AssertIsNull(Ok(Get(Item(csf, 2), "Value")));
        AssertIsNull(Ok(Method(Item(csf, 3), "GetChunk", 3)));
        AssertIsNull(Ok(Get(Item(csf, 3), "Value")));
        Ok(Method(rCs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rCs, "EOF"))));
        Ok(Put(rCs, "Filter", "ID <= 2"));
        Assert.Equal(2, Int32Value(Ok(Get(rCs, "RecordCount"))));
        Ok(Put(rCs, "Sort", "ID DESC"));
        Assert.Equal(2, Int32Value(Ok(Get(rCs, "Collect", 0))));
        Ok(Method(rCs, "Close"));

        // 2d: Client Batch (3, 3, 4) (calls 547-604).
        AdoRecordsetObject rCb = CreateAdoRecordset();
        Ok(Put(rCb, "CursorLocation", 3));
        Ok(Method(rCb, "Open", binSql, cn2, 3, 4, 1));
        DispatchObject cbf = Recover<DispatchObject>(Ok(Get(rCb, "Fields")));
        AssertBinaryFieldsMeta(cbf, (3, 4, 4, 122), (204, 16, 16, 106), (204, 32, 2, 106), (205, 1073741823, 6, 234));
        DispatchObject cbB16 = Item(cbf, "Bin16");
        DispatchObject cbVb = Item(cbf, "VBin");
        DispatchObject cbLb = Item(cbf, "LBin");
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78 }, BytesValue(Ok(Method(cbLb, "GetChunk", 4))));
        Ok(Put(cbB16, "Value", new byte[] { 0xA1, 0xA2, 0xA3, 0xA4 }));
        Ok(Put(cbVb, "Value", DbNull()));
        Ok(Put(cbLb, "Value", new byte[] { 0x99, 0x88, 0x77, 0x66 }));
        Ok(Method(rCb, "UpdateBatch", 3));
        // Row 2: 0-byte SAFEARRAY on LBin via Client Batch UpdateBatch(3) now writes the 12-byte inline LV header
        // recorded on page 45 of ac0e9be10d.a1 (calls 588-589).
        Ok(Method(rCb, "MoveNext"));
        Ok(Put(cbLb, "Value", Array.Empty<byte>()));
        Ok(Method(rCb, "UpdateBatch", 3));
        Ok(Put(rCb, "Filter", "ID >= 2"));
        Assert.Equal(2, Int32Value(Ok(Get(rCb, "RecordCount"))));
        Ok(Put(rCb, "Sort", "ID DESC"));
        Assert.Equal(3, Int32Value(Ok(Get(rCb, "Collect", 0))));
        Ok(Put(rCb, "Filter", 0));
        Ok(Method(rCb, "MoveFirst"));
        Ok(Method(rCb, "Find", "VBin = Null", 0, 1));
        // Under active Sort = "ID DESC", Row 3 (VBin = Null) is first.
        Assert.Equal(3, Int32Value(Ok(Get(rCb, "Collect", 0))));
        // Negative boundaries (Gate 4 Findings #4 & #7): Find on adLongVarBinary (205), fixed BINARY(16),
        // non-zero SkipRecords, and AddNew binary put on live (3, 3, 4) all stay NotModelled.AdoSqlBinaryCursor.
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", Fail(Method(rCb, "Find", "LBin = Null", 0, 1)).Description);
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", Fail(Method(rCb, "Find", "Bin16 = Null", 0, 1)).Description);
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", Fail(Method(rCb, "Find", "VBin = Null", 1, 1)).Description);
        Ok(Method(rCb, "AddNew"));
        Assert.Contains("NotModelled.AdoSqlBinaryCursor", Fail(Put(cbB16, "Value", new byte[] { 1, 2 })).Description);
        Ok(Method(rCb, "CancelUpdate"));
        Ok(Method(rCb, "Close"));
        Ok(Method(cn2, "Close"));

        // Final DAO ReadOnly Snapshot GetRows(10) verification (calls 609-615).
        DatabaseObject dbr = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        DispatchObject rf = Recover<DispatchObject>(Ok(Method(dbr, "OpenRecordset", binSql, DbOpenSnapshot)));
        CallResult rowsRes = Ok(Method(rf, "GetRows", 10));
        try
        {
            nint psa = rowsRes.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(4, shape[0].Count); // 4 columns
            Assert.Equal(3, shape[1].Count); // 3 rows

            // Row 0 (ID=1): Bin16 zero-padded to 16B, VBin=Null, LBin=99887766.
            Assert.Equal(1, GetRowsInt32(psa, 0, 0));
            Assert.Equal(new byte[] { 0xA1, 0xA2, 0xA3, 0xA4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, GetRowsBytes(psa, 1, 0));
            Assert.Equal(VarType.Null, GetRowsCell(psa, 2, 0).Type);
            Assert.Equal(new byte[] { 0x99, 0x88, 0x77, 0x66 }, GetRowsBytes(psa, 3, 0));

            // Row 1 (ID=2): Bin16=Null, VBin=Null, LBin=VT_ARRAY|VT_UI1 null SAFEARRAY (ac0e9be10d.a1 call 611).
            Assert.Equal(2, GetRowsInt32(psa, 0, 1));
            Assert.Equal(VarType.Null, GetRowsCell(psa, 1, 1).Type);
            Assert.Equal(VarType.Null, GetRowsCell(psa, 2, 1).Type);
            NativeVariant emptyOleCell = GetRowsCell(psa, 3, 1);
            Assert.Equal(VarType.Array | VarType.UI1, emptyOleCell.Type);
            Assert.Equal(0, emptyOleCell.Pointer);

            // Row 2 (ID=3): all Null.
            Assert.Equal(3, GetRowsInt32(psa, 0, 2));
            Assert.Equal(VarType.Null, GetRowsCell(psa, 1, 2).Type);
            Assert.Equal(VarType.Null, GetRowsCell(psa, 2, 2).Type);
            Assert.Equal(VarType.Null, GetRowsCell(psa, 3, 2).Type);
        }
        finally
        {
            rowsRes.Value?.Dispose();
        }
        Ok(Method(rf, "Close"));
        Ok(Method(dbr, "Close"));
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void Replay_0694cf44ba_lock_xproc_optimistic_recordcount_and_bulk_update_accdb_and_mdb(int createVersion, string ext)
    {
        // evidence/r-q101-ready-gate/lock-xproc-recordcount-and-optimistic-partial-accdb-mdb (0694cf44ba.a1)
        string path = TempPath(ext);

        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject db0 = CreateDaoDatabase(path, options: createVersion, engine: engSetup);
        Ok(Method(db0, "Execute", "CREATE TABLE TPart (ID LONG CONSTRAINT PK_TP PRIMARY KEY, A LONG, B LONG, Pad TEXT(20))", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TPart VALUES (1, 10, 100, 'r1')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TPart VALUES (2, 20, 200, 'r2')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TPart VALUES (3, 30, 300, 'r3')", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TPart VALUES (4, 40, 400, 'r4')", 128));

        Ok(Method(db0, "Execute", "CREATE TABLE TRc (ID LONG CONSTRAINT PK_TR PRIMARY KEY, V LONG)", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TRc VALUES (1, 10)", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TRc VALUES (2, 20)", 128));
        Ok(Method(db0, "Execute", "INSERT INTO TRc VALUES (3, 30)", 128));

        Ok(Method(db0, "Execute", "CREATE TABLE TBulk (ID LONG CONSTRAINT PK_TB PRIMARY KEY, V LONG, Pad TEXT(255))", 128));
        for (int i = 1; i <= 20; i++)
        {
            char ch = (char)('a' + (i - 1));
            Ok(Method(db0, "Execute", $"INSERT INTO TBulk VALUES ({i}, {i * 10}, String(240, '{ch}'))", 128));
        }
        Ok(Method(db0, "Close"));

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 57, 1));
        Ok(Method(engA, "SetOption", 63, 5));
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);
        DatabaseObject adb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject bdb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        // --- Part 1: Non-overlapping dbOptimistic vs dbPessimistic on TPart (calls a:43-82, b:5-33) ---
        DispatchObject ao = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, A, B FROM TPart ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject aoA = Item(Recover<DispatchObject>(Ok(Get(ao, "Fields"))), "A");
        Ok(Method(ao, "Edit"));
        Ok(Put(aoA, "Value", 11));

        DispatchObject bo = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, A, B FROM TPart ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bof = Recover<DispatchObject>(Ok(Get(bo, "Fields")));
        DispatchObject boA = Item(bof, "A");
        DispatchObject boB = Item(bof, "B");
        Ok(Method(bo, "Edit"));
        Ok(Put(boB, "Value", 101));
        Ok(Method(bo, "Update"));

        // 1a: Same-row non-overlapping columns A vs B -> DAO 3197 (0x800A0C7D), no column merge!
        Failure fOptConflict = Fail(Method(ao, "Update"));
        Assert.Equal(3197, fOptConflict.Number);
        Assert.Equal(HResultDao3197, fOptConflict.Scode);
        Assert.Equal("DAO.Recordset", fOptConflict.Source);
        Ok(Method(ao, "CancelUpdate"));

        // 1b: Different-row same-page dbOptimistic -> both succeed!
        Ok(Method(ao, "MoveNext")); // ID=2
        Ok(Method(ao, "Edit"));
        Ok(Put(aoA, "Value", 21));

        Ok(Method(bo, "MoveNext")); // ID=2
        Ok(Method(bo, "MoveNext")); // ID=3
        Ok(Method(bo, "Edit"));
        Ok(Put(boA, "Value", 31));
        Ok(Method(bo, "Update"));
        Ok(Method(bo, "Close"));

        Ok(Method(ao, "Update"));
        Ok(Method(ao, "Close"));

        // 1c: Different-row same-page dbPessimistic -> fails DAO 3260 (0x800A0CBC), CancelUpdate fails 3020!
        DispatchObject ap = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, A, B FROM TPart ORDER BY ID", DbOpenDynaset, 0, 2)));
        Ok(Method(ap, "MoveNext")); // ID=2
        DispatchObject apA = Item(Recover<DispatchObject>(Ok(Get(ap, "Fields"))), "A");
        Ok(Method(ap, "Edit"));
        Ok(Put(apA, "Value", 22));

        DispatchObject bp = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, A, B FROM TPart ORDER BY ID", DbOpenDynaset, 0, 2)));
        Ok(Method(bp, "MoveNext")); // ID=2
        Ok(Method(bp, "MoveNext")); // ID=3
        Failure fPess = Fail(Method(bp, "Edit"));
        Assert.Equal(3260, fPess.Number);
        Assert.Equal(HResultDao3260, fPess.Scode);
        Assert.Equal("DAO.Recordset", fPess.Source);
        Failure fCancelNoEdit = Fail(Method(bp, "CancelUpdate"));
        Assert.Equal(3020, fCancelNoEdit.Number);
        Assert.Equal(HResultDao3020, fCancelNoEdit.Scode);
        Ok(Method(bp, "Close"));

        Ok(Method(ap, "Update"));
        Ok(Method(ap, "Close"));

        // Verify final TPart rows: (1,10,101), (2,22,200), (3,31,300), (4,40,400).
        DispatchObject apchk = Recover<DispatchObject>(Ok(Method(adb, "OpenRecordset", "SELECT ID, A, B FROM TPart ORDER BY ID", DbOpenSnapshot)));
        CallResult partRows = Ok(Method(apchk, "GetRows", 10));
        try
        {
            nint psa = partRows.Value!.Pointer->Pointer;
            Assert.Equal((1, 10, 101), (GetRowsInt32(psa, 0, 0), GetRowsInt32(psa, 1, 0), GetRowsInt32(psa, 2, 0)));
            Assert.Equal((2, 22, 200), (GetRowsInt32(psa, 0, 1), GetRowsInt32(psa, 1, 1), GetRowsInt32(psa, 2, 1)));
            Assert.Equal((3, 31, 300), (GetRowsInt32(psa, 0, 2), GetRowsInt32(psa, 1, 2), GetRowsInt32(psa, 2, 2)));
            Assert.Equal((4, 40, 400), (GetRowsInt32(psa, 0, 3), GetRowsInt32(psa, 1, 3), GetRowsInt32(psa, 2, 3)));
        }
        finally
        {
            partRows.Value?.Dispose();
        }
        Ok(Method(apchk, "Close"));

        // --- Part 2: Cross-process RecordCount visibility ladder on TRc (calls a:85-94, b:35-112) ---
        DispatchObject btds = Recover<DispatchObject>(Ok(Get(bdb, "TableDefs")));
        DispatchObject btd = Item(btds, "TRc");
        Assert.Equal(3, Int32Value(Ok(Get(btd, "RecordCount"))));
        DispatchObject brt = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "TRc", DbOpenTable)));
        Assert.Equal(3, Int32Value(Ok(Get(brt, "RecordCount"))));
        DispatchObject brd = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TRc ORDER BY ID", DbOpenDynaset)));
        Ok(Method(brd, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(brd, "RecordCount"))));

        // 2a: Peer inserts rows 4 and 5 in transaction.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(adb, "Execute", "INSERT INTO TRc VALUES (4, 40)", 128));
        Ok(Method(adb, "Execute", "INSERT INTO TRc VALUES (5, 50)", 128));
        Ok(Method(wsA, "CommitTrans"));

        AssertRecordCountLadder(engB, btds, btd, brt, brd, path, expectedStaleDynaset: 3, expectedRequeriedDynaset: 5);

        // 2b: Peer deletes row 2 in transaction.
        Ok(Method(wsA, "BeginTrans"));
        Ok(Method(adb, "Execute", "DELETE FROM TRc WHERE ID = 2", 128));
        Ok(Method(wsA, "CommitTrans"));

        AssertRecordCountLadder(engB, btds, btd, brt, brd, path, expectedStaleDynaset: 5, expectedRequeriedDynaset: 4);

        Ok(Method(brd, "Close"));
        Ok(Method(brt, "Close"));

        // --- Part 3: Multi-page bulk UPDATE vs peer holds on TBulk (calls a:97-116, b:114-154) ---
        // 3a: Peer holds open snapshot + dynaset -> RecordsAffected = 20.
        DispatchObject brS = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TBulk ORDER BY ID", DbOpenSnapshot)));
        DispatchObject brD = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TBulk ORDER BY ID", DbOpenDynaset)));
        Assert.Equal(10, Int32Value(Ok(Get(brS, "Collect", 1))));
        Assert.Equal(10, Int32Value(Ok(Get(brD, "Collect", 1))));
        Ok(Method(adb, "Execute", "UPDATE TBulk SET V = V + 100", 128));
        Assert.Equal(20, Int32Value(Ok(Get(adb, "RecordsAffected"))));
        Ok(Method(brD, "Close"));
        Ok(Method(brS, "Close"));

        // 3b: Peer holds uncommitted dbOptimistic Edit -> bulk UPDATE succeeds (20), peer Update fails 3197!
        DispatchObject bOpt = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TBulk ORDER BY ID", DbOpenDynaset, 0, 3)));
        DispatchObject bOptV = Item(Recover<DispatchObject>(Ok(Get(bOpt, "Fields"))), "V");
        Ok(Method(bOpt, "Edit"));
        Ok(Put(bOptV, "Value", 999));
        Ok(Method(adb, "Execute", "UPDATE TBulk SET V = V + 10", 128));
        Assert.Equal(20, Int32Value(Ok(Get(adb, "RecordsAffected"))));
        Failure fBulkOpt = Fail(Method(bOpt, "Update"));
        Assert.Equal(3197, fBulkOpt.Number);
        Assert.Equal(HResultDao3197, fBulkOpt.Scode);
        Ok(Method(bOpt, "CancelUpdate"));
        Ok(Method(bOpt, "Close"));

        // 3c: Peer holds uncommitted dbPessimistic Edit on row 1 (locks page 1 containing 8 rows).
        DispatchObject bPes = Recover<DispatchObject>(Ok(Method(bdb, "OpenRecordset", "SELECT ID, V FROM TBulk ORDER BY ID", DbOpenDynaset, 0, 2)));
        DispatchObject bPesV = Item(Recover<DispatchObject>(Ok(Get(bPes, "Fields"))), "V");
        Ok(Method(bPes, "Edit"));
        Ok(Put(bPesV, "Value", 888));

        // With dbFailOnError (128): fails 3260, RecordsAffected = 0, all rows untouched (1 -> 120, 20 -> 310).
        Failure fBulkFail = Fail(Method(adb, "Execute", "UPDATE TBulk SET V = V + 1", 128));
        Assert.Equal(3260, fBulkFail.Number);
        Assert.Equal(HResultDao3260, fBulkFail.Scode);
        Assert.Equal("DAO.Database", fBulkFail.Source);
        Assert.Equal(0, Int32Value(Ok(Get(adb, "RecordsAffected"))));
        AssertBulkFirstAndLast(adb, expectedV1: 120, expectedV20: 310);

        // Negative boundary: Options=0 mixed partial-page skip inside explicit BeginTrans (depth 1) stays refused by name.
        Ok(Method(wsA, "BeginTrans"));
        Failure fInTxnMixed = Fail(Method(adb, "Execute", "UPDATE TBulk SET V = V + 2", 0));
        Assert.Equal(FailureKind.NotModelled, fInTxnMixed.Kind);
        Assert.StartsWith("NotModelled.ExternalUpdateSkipLockedPages", fInTxnMixed.Description, StringComparison.Ordinal);
        Ok(Method(wsA, "Rollback"));

        // Gate 4 Finding #2: invalid option bits (4096) on locked bulk UPDATE still validate -> DAO 3001.
        Failure fBadOpt = Fail(Method(adb, "Execute", "UPDATE TBulk SET V = V + 2", 4096));
        Assert.Equal(FailureKind.Dao, fBadOpt.Kind);
        Assert.Equal(3001, fBadOpt.Number);

        // With Options=0 (depth 0): succeeds with partial page skip! RecordsAffected = 12 (skips locked page 1's 8 rows; updates rows 9..20).
        Ok(Method(adb, "Execute", "UPDATE TBulk SET V = V + 2", 0));
        Assert.Equal(12, Int32Value(Ok(Get(adb, "RecordsAffected"))));
        AssertBulkFirstAndLast(adb, expectedV1: 120, expectedV20: 312);

        Ok(Method(bPes, "CancelUpdate"));
        Ok(Method(bPes, "Close"));
        Ok(Method(bdb, "Close"));
        Ok(Method(adb, "Close"));

        // Fresh third engine after both close reads live disk TRc RowCount == 4.
        DBEngineObject engVerify = CreateDaoEngine(fresh: true);
        DatabaseObject dbVerify = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engVerify);
        DispatchObject vTds = Recover<DispatchObject>(Ok(Get(dbVerify, "TableDefs")));
        Assert.Equal(4, Int32Value(Ok(Get(Item(vTds, "TRc"), "RecordCount"))));
        Ok(Method(dbVerify, "Close"));
    }

    private void AssertRecordCountLadder(
        DBEngineObject engB,
        DispatchObject btds,
        DispatchObject btd,
        DispatchObject brt,
        DispatchObject brd,
        string path,
        int expectedStaleDynaset,
        int expectedRequeriedDynaset)
    {
        // Immediate
        Assert.Equal(3, Int32Value(Ok(Get(btd, "RecordCount"))));
        Assert.Equal(3, Int32Value(Ok(Get(brt, "RecordCount"))));
        Ok(Method(brd, "MoveLast"));
        Assert.Equal(expectedStaleDynaset, Int32Value(Ok(Get(brd, "RecordCount"))));

        // After Idle(8)
        Ok(Method(engB, "Idle", 8));
        Assert.Equal(3, Int32Value(Ok(Get(btd, "RecordCount"))));
        Assert.Equal(3, Int32Value(Ok(Get(brt, "RecordCount"))));
        Ok(Method(brd, "MoveLast"));
        Assert.Equal(expectedStaleDynaset, Int32Value(Ok(Get(brd, "RecordCount"))));

        // Table-type Requery fails 3251; dynaset Requery + MoveLast refreshes immediately!
        Failure fTblReq = Fail(Method(brt, "Requery"));
        Assert.Equal(3251, fTblReq.Number);
        Assert.Equal(HResultDao3251, fTblReq.Scode);
        Assert.Equal(3, Int32Value(Ok(Get(brt, "RecordCount"))));

        Ok(Method(brd, "Requery"));
        Ok(Method(brd, "MoveLast"));
        Assert.Equal(expectedRequeriedDynaset, Int32Value(Ok(Get(brd, "RecordCount"))));

        // TableDefs.Refresh keeps cached TableDef.RecordCount == 3.
        Ok(Method(btds, "Refresh"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(btds, "TRc"), "RecordCount"))));

        // Secondary ReadOnly OpenDatabase in same engine keeps TableDef & table-type RecordCount == 3.
        DatabaseObject bdbf = OpenDaoPath(path, exclusive: false, readOnly: true, engine: engB);
        DispatchObject bfTds = Recover<DispatchObject>(Ok(Get(bdbf, "TableDefs")));
        Assert.Equal(3, Int32Value(Ok(Get(Item(bfTds, "TRc"), "RecordCount"))));
        DispatchObject bfRt = Recover<DispatchObject>(Ok(Method(bdbf, "OpenRecordset", "TRc", DbOpenTable)));
        Assert.Equal(3, Int32Value(Ok(Get(bfRt, "RecordCount"))));
        Ok(Method(bfRt, "Close"));
        Ok(Method(bdbf, "Close"));
    }

    private void AssertBulkFirstAndLast(DatabaseObject db, int expectedV1, int expectedV20)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM TBulk WHERE ID IN (1, 20) ORDER BY ID", DbOpenSnapshot)));
        CallResult rows = Ok(Method(rs, "GetRows", 10));
        try
        {
            nint psa = rows.Value!.Pointer->Pointer;
            Assert.Equal((1, expectedV1), (GetRowsInt32(psa, 0, 0), GetRowsInt32(psa, 1, 0)));
            Assert.Equal((20, expectedV20), (GetRowsInt32(psa, 0, 1), GetRowsInt32(psa, 1, 1)));
        }
        finally
        {
            rows.Value?.Dispose();
        }
        Ok(Method(rs, "Close"));
    }

    private void AssertBinaryFieldsMeta(
        DispatchObject fields,
        params (int Type, int DefinedSize, int ActualSize, int Attributes)[] expected)
    {
        Assert.Equal(expected.Length, Int32Value(Ok(Get(fields, "Count"))));
        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject f = Item(fields, i);
            Assert.Equal(expected[i].Type, Int32Value(Ok(Get(f, "Type"))));
            Assert.Equal(expected[i].DefinedSize, Int32Value(Ok(Get(f, "DefinedSize"))));
            Assert.Equal(expected[i].ActualSize, Int32Value(Ok(Get(f, "ActualSize"))));
            Assert.Equal(expected[i].Attributes, Int32Value(Ok(Get(f, "Attributes"))));
        }
    }

    private static readonly Guid AdoFieldIid = new("00001569-0000-0010-8000-00AA006D2EA4");

    private static void AssertAdoFieldWrongArg(Failure f)
    {
        Assert.Equal(HResultAdoWrongArg, f.Scode);
        Assert.Equal("ADODB.Field", f.Source);
        Assert.Equal(1240641, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
        Assert.Equal(AdoFieldIid, f.ErrorInfoIid);
    }

    private static void AssertRawBadParamCount((int Hr, bool HasErrorInfo, string ExcepDescription) outcome)
    {
        Assert.Equal(HResults.DISP_E_BADPARAMCOUNT, outcome.Hr);
        Assert.False(outcome.HasErrorInfo);
    }

    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, nint* pperrinfo);

    private static (int Hr, bool HasErrorInfo, string ExcepDescription) InvokeAppendChunkRaw(AdoFieldObject field, NativeVariant* args, uint argCount)
    {
        _ = SetErrorInfo(0, 0);
        DispParams dp = new()
        {
            Args = (nint)args,
            NamedArgs = 0,
            ArgCount = argCount,
            NamedArgCount = 0,
        };
        ExcepInfo excep = default;
        NativeVariant res = default;
        uint argErr = 0;
        Guid iidNull = Guid.Empty;
        nint pField = field.Head(0);
        nint* vtbl = *(nint**)pField;
        var invoke = (delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)vtbl[6];
        int hr = invoke(pField, 1107, &iidNull, 1033, 1, &dp, &res, &excep, &argErr);
        nint errInfo = 0;
        bool hasErrorInfo = GetErrorInfo(0, &errInfo) == HResults.S_OK && errInfo != 0;
        if (errInfo != 0)
        {
            Marshal.Release(errInfo);
        }
        string desc = excep.Description != 0 ? (Marshal.PtrToStringBSTR(excep.Description) ?? "") : "";
        if (excep.Source != 0) { Marshal.FreeBSTR(excep.Source); }
        if (excep.Description != 0) { Marshal.FreeBSTR(excep.Description); }
        if (excep.HelpFile != 0) { Marshal.FreeBSTR(excep.HelpFile); }
        return (hr, hasErrorInfo, desc);
    }

    private static NativeVariant GetRowsCell(nint psa, int col, int row) =>
        *(NativeVariant*)SafeArrays.ElementPointer(psa, col, row);

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        NativeVariant cell = GetRowsCell(psa, col, row);
        Assert.Equal(VarType.I4, cell.Type);
        return (int)cell.Int64;
    }

    private static byte[] GetRowsBytes(nint psa, int col, int row)
    {
        NativeVariant cell = GetRowsCell(psa, col, row);
        Assert.Equal(VarType.Array | VarType.UI1, cell.Type);
        Assert.NotEqual(0, cell.Pointer);
        (int lower, int count) = SafeArrays.Shape(cell.Pointer)[0];
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell.Pointer, lower), count).ToArray();
    }

    private static void AssertIsNull(CallResult r)
    {
        try
        {
            VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
            Assert.Equal(VarType.Null, vt);
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    private static byte[] BytesValue(CallResult r)
    {
        try
        {
            Assert.NotNull(r.Value);
            NativeVariant* v = r.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.UI1, v->Type);
            Assert.NotEqual(0, v->Pointer);
            (int lower, int count) = SafeArrays.Shape(v->Pointer)[0];
            return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v->Pointer, lower), count).ToArray();
        }
        finally
        {
            r.Value?.Dispose();
        }
    }
}
