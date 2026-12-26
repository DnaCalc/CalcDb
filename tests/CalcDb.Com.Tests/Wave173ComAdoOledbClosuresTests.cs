using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoErrorObject = CalcDb.Com.Ado.AdoErrorObject;
using AdoErrorsObject = CalcDb.Com.Ado.AdoErrorsObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoParametersObject = CalcDb.Com.Ado.ParametersObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 173 Track 2 (<c>R-ADO-1</c>, <c>R-OLEDB-1</c>, <c>W-09</c>):
/// end-to-end managed COM replays against the frozen <c>r-oledb-odbc-v2-accdb.accdb</c> fixture for:
/// <list type="bullet">
/// <item><c>evidence/r-oledb-odbc/access-ordinals</c> (<c>2cd4e9a5cc.a1</c>): duplicate output alias 3062 -&gt; <c>0x80040E14</c> (<c>5003000</c>, <c>IID_ICommand</c>) and JOIN qualified column access.</item>
/// <item><c>evidence/r-oledb-odbc/rowlife-clone-delete-requery</c> (<c>2e2d332056.a1</c>): ACCDB server keyset <c>(2,1,3)</c> <c>Clone()</c>, live delete visibility, <c>Status=262144</c>, <c>0x80040E23</c>, <c>Resync(3,2)</c> -&gt; <c>0x800A0CB3</c>, <c>Requery</c> invalidating held fields while clone stays open across <c>Requery</c>/<c>Close</c>.</item>
/// <item><c>evidence/r-oledb-odbc/stream-appendchunk</c> (<c>389512d0b0.a1</c>): ACCDB server keyset <c>(2,1,3)</c> <c>Field.AppendChunk</c> on <c>LongBinary</c> and <c>Memo</c>, <c>CancelUpdate</c> (<c>Status=262144</c>), in-place edit replace, non-long <c>Txt</c> -&gt; <c>0x800A0C93</c>, implicit update on <c>MoveNext</c> (<c>EditMode</c> at EOF -&gt; <c>0x800A0BCD</c>), empty chunk -&gt; <c>Null</c>, and full readback.</item>
/// <item><c>evidence/r-oledb-odbc/param-derived</c> (<c>4ff0566be6.a1</c>): <c>adCmdStoredProc</c> 0-param derivation/Refresh, <c>?</c> derivation/Refresh, and inline <c>PARAMETERS</c> (<c>Long</c> -&gt; <c>Type=3, Size=4</c>; <c>Text</c> -&gt; <c>Type=202, Size=255</c>) derivation/Refresh.</item>
/// <item><c>evidence/r-oledb-odbc/param-order-binding</c> (<c>92ef1f32bf.a1</c>): <c>QMulti</c> missing params (<c>0x80040E10</c>, <c>3061</c>), positional <c>?</c> binding with <c>NamedParameters</c> False/True (<c>ob</c>/<c>oc</c>/<c>od</c>), and inline <c>PARAMETERS</c> positional mismatch (<c>0x80004005</c>, <c>oe</c>/<c>of</c>).</item>
/// <item><c>evidence/r-oledb-odbc/txn-held-rows</c> (<c>91a0129038.a1</c>): held server keyset/forward-only and client static <c>(3,3,1)</c> recordsets (<c>Preserve on Commit</c>/<c>Preserve on Abort</c>), commit/rollback survival, <c>Attributes=393216</c> retaining transactions, readback, and <c>Close</c> in txn -&gt; <c>0x800A0CAE</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave173ComAdoOledbClosuresTests : IDisposable
{
    private const string OledbV2AccdbFixture = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private static readonly Guid IidOleDbCommand = new("0C733A63-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidOleDbRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidConnection = new("00001550-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordset = new("00001556-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidFields = new("00001564-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidField = new("00001569-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidParameters = new("0000150D-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidErrors = new("00000501-0000-0010-8000-00AA006D2EA4");

    private sealed class MissingArg;
    private static readonly MissingArg Missing = new();

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w173-ado-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1730, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string CopyOledbFixture(string fileName)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(_dir, fileName);
        File.Copy(store.Locate(OledbV2AccdbFixture)!, dst, overwrite: true);
        return dst;
    }

    [Fact]
    public void Replay_2cd4e9a5cc_access_ordinals_matches_ace16()
    {
        string dbPath = CopyOledbFixture("access-ordinals.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath, mode: 1);

        // Call 10: duplicate output alias -> 0x80040E14, Microsoft Access Database Engine, 5003000, IID_ICommand.
        Failure dupErr = Fail(Method(cn, "Execute", "SELECT ID, ID, Code AS Dup, Code AS Dup, Txt FROM Items ORDER BY ID", Missing, 1));
        Assert.Equal(unchecked((int)0x80040E14), dupErr.Scode);
        Assert.Equal("Microsoft Access Database Engine", dupErr.Source);
        Assert.Equal("Duplicate output alias 'Dup'.", dupErr.Description);
        Assert.Equal(5003000, dupErr.HelpContext);
        Assert.Equal(IidOleDbCommand, dupErr.ErrorInfoIid);

        // Calls 93-105: Properties.Item invalid ordinals/names -> 0x800A0CC1 (ADODB.Properties, IErrorInfo absent).
        AdoPropertiesObject cp = As<AdoPropertiesObject>(Get(cn, "Properties"));
        foreach (object idx in new object[] { -1, 999, "", "NoSuchProperty" })
        {
            Failure pe = Fail(Get(cp, "Item", idx));
            Assert.Equal(unchecked((int)0x800A0CC1), pe.Scode);
            Assert.Equal("ADODB.Properties", pe.Source);
        }

        // Calls 107-109: Connection.Errors count 0, Item(0) -> 0x800A0CC1 (ADODB.Errors).
        AdoErrorsObject ce = As<AdoErrorsObject>(Get(cn, "Errors"));
        Assert.Equal(0, Int32Val(Get(ce, "Count")));
        Failure ee = Fail(Get(ce, "Item", 0));
        Assert.Equal(unchecked((int)0x800A0CC1), ee.Scode);
        Assert.Equal("ADODB.Errors", ee.Source);
        Assert.Equal(IidErrors, ee.ErrorInfoIid);

        // Calls 112-119: Command.Parameters empty count & Item misses -> 0x800A0CC1.
        AdoCommandObject cmd = CreateAdoCommand();
        OkVoid(PutRef(cmd, "ActiveConnection", cn));
        OkVoid(Put(cmd, "CommandText", "SELECT ID FROM Items"));
        OkVoid(Put(cmd, "CommandType", 1));
        AdoParametersObject cprm = As<AdoParametersObject>(Get(cmd, "Parameters"));
        Assert.Equal(0, Int32Val(Get(cprm, "Count")));
        Assert.Equal(unchecked((int)0x800A0CC1), Fail(Get(cprm, "Item", 0)).Scode);
        Assert.Equal(unchecked((int)0x800A0CC1), Fail(Get(cprm, "Item", "x")).Scode);

        // Calls 127-139: INNER JOIN exposes Items.ID and Child.ID; bare "ID" fails 0x800A0CC1; "Child.ID" reads 1.
        AdoRecordsetObject j = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT * FROM Items INNER JOIN Child ON Items.ID = Child.TID", Missing, 1));
        AdoFieldsObject jf = As<AdoFieldsObject>(Get(j, "Fields"));
        Assert.Equal(19, Int32Val(Get(jf, "Count")));
        Assert.Equal("Items.ID", Str(Get(As<AdoFieldObject>(Get(jf, "Item", 0)), "Name")));
        Assert.Equal("Child.ID", Str(Get(As<AdoFieldObject>(Get(jf, "Item", 16)), "Name")));
        Failure bareIdErr = Fail(Get(jf, "Item", "ID"));
        Assert.Equal(unchecked((int)0x800A0CC1), bareIdErr.Scode);
        Assert.Equal("ADODB.Fields", bareIdErr.Source);
        Assert.Equal(IidFields, bareIdErr.ErrorInfoIid);
        AdoFieldObject j2 = As<AdoFieldObject>(Get(jf, "Item", "Child.ID"));
        Assert.Equal(1, Int32Val(Get(j2, "Value")));

        Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_2e2d332056_rowlife_clone_delete_requery_matches_ace16()
    {
        string dbPath = CopyOledbFixture("rowlife-clone-delete-requery.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath);

        // Calls 9-15: open server keyset (2, 1, 3) SQL SELECT.
        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 2));
        OkVoid(Method(rs, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn, 1, 3, 1));
        Assert.Equal(1, Int32Val(Get(rs, "State")));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fid = As<AdoFieldObject>(Get(fl, "Item", "ID"));
        Assert.Equal(1, Int32Val(Get(fid, "Value")));

        // Calls 16-21: Clone(), independent MoveLast -> 5, original stays at 1.
        AdoRecordsetObject rc = As<AdoRecordsetObject>(Method(rs, "Clone"));
        AdoFieldsObject cf = As<AdoFieldsObject>(Get(rc, "Fields"));
        AdoFieldObject cid = As<AdoFieldObject>(Get(cf, "Item", "ID"));
        OkVoid(Method(rc, "MoveLast"));
        Assert.Equal(5, Int32Val(Get(cid, "Value")));
        Assert.Equal(1, Int32Val(Get(fid, "Value")));

        // Calls 22-31: rs.MoveNext(), rs.Delete(), rs.Status() == 262144, fid.Value -> 0x80040E23, MoveNext -> 3, MovePrevious -> 1.
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rs, "Delete"));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));
        Failure delRead = Fail(Get(fid, "Value"));
        Assert.Equal(unchecked((int)0x80040E23), delRead.Scode);
        Assert.Equal("Microsoft Access Database Engine", delRead.Source);
        Assert.Equal("Row handle referred to a deleted row or a row marked for deletion.", delRead.Description);
        Assert.Equal(5000000, delRead.HelpContext);
        Assert.Equal(IidOleDbRowset, delRead.ErrorInfoIid);

        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(fid, "Value")));
        OkVoid(Method(rs, "MovePrevious"));
        Assert.Equal(1, Int32Val(Get(fid, "Value")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));

        // Calls 32-37: rc sees live delete (MoveFirst -> 1, MoveNext -> 3 with Status 0, MoveNext -> 4).
        OkVoid(Method(rc, "MoveFirst"));
        OkVoid(Method(rc, "MoveNext"));
        Assert.Equal(0, Int32Val(Get(rc, "Status")));
        Assert.Equal(3, Int32Val(Get(cid, "Value")));
        OkVoid(Method(rc, "MoveNext"));
        Assert.Equal(4, Int32Val(Get(cid, "Value")));

        // Calls 38-40: rs.Resync(3, 2) -> 0x800A0CB3, RecordCount -> 4, fid.Value -> 1.
        Failure resyncErr = Fail(Method(rs, "Resync", 3, 2));
        Assert.Equal(unchecked((int)0x800A0CB3), resyncErr.Scode);
        Assert.Equal("ADODB.Recordset", resyncErr.Source);
        Assert.Equal(1240648, resyncErr.HelpContext);
        Assert.Equal(IidRecordset, resyncErr.ErrorInfoIid);
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(1, Int32Val(Get(fid, "Value")));

        // Calls 41-45: rs.Requery() invalidates fid (0x800A0D5C) while rc stays open at 4.
        OkVoid(Method(rs, "Requery"));
        Assert.Equal(4, Int32Val(Get(rs, "RecordCount")));
        Failure invFid = Fail(Get(fid, "Value"));
        Assert.Equal(unchecked((int)0x800A0D5C), invFid.Scode);
        Assert.Equal("ADODB.Field", invFid.Source);
        Assert.Equal(1240651, invFid.HelpContext);
        Assert.Equal(IidField, invFid.ErrorInfoIid);
        Assert.Equal(4, Int32Val(Get(cid, "Value")));
        Assert.Equal(1, Int32Val(Get(rc, "State")));

        // Calls 46-51: rs.Close() keeps fid invalid (0x800A0D5C) while rc stays open and readable at 4.
        OkVoid(Method(rs, "Close"));
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(fid, "Value")).Scode);
        Assert.Equal(1, Int32Val(Get(rc, "State")));
        Assert.Equal(4, Int32Val(Get(cid, "Value")));
        Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));

        OkVoid(Method(rc, "Close"));
        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_389512d0b0_stream_appendchunk_matches_ace16()
    {
        string dbPath = CopyOledbFixture("stream-appendchunk.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath);

        // Calls 9-18: open server keyset (2, 1, 3) on Items.
        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 2));
        OkVoid(Method(rs, "Open", "SELECT ID, Code, Txt, B, M FROM Items ORDER BY ID", cn, 1, 3, 1));
        Assert.Equal(1, Int32Val(Get(rs, "State")));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fid = As<AdoFieldObject>(Get(fl, "Item", "ID"));
        AdoFieldObject fcode = As<AdoFieldObject>(Get(fl, "Item", "Code"));
        AdoFieldObject ftxt = As<AdoFieldObject>(Get(fl, "Item", "Txt"));
        AdoFieldObject fb = As<AdoFieldObject>(Get(fl, "Item", "B"));
        AdoFieldObject fm = As<AdoFieldObject>(Get(fl, "Item", "M"));

        // Calls 19-28 (ch1): chained LongBinary AppendChunk during AddNew, live ActualSize/Value, Update -> ID=6.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fcode, "Value", "ch1"));
        OkVoid(Method(fb, "AppendChunk", new byte[] { 0x01, 0x02, 0x03 }));
        OkVoid(Method(fb, "AppendChunk", new byte[] { 0x04, 0x05, 0x06, 0x07 }));
        Assert.Equal(7, Int32Val(Get(fb, "ActualSize")));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 }, ByteArrayVal(Get(fb, "Value")));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(6, Int32Val(Get(fid, "Value")));
        Assert.Equal(7, Int32Val(Get(fb, "ActualSize")));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 }, ByteArrayVal(Get(fb, "Value")));

        // Calls 29-34 (ch2): AddNew + AppendChunk + CancelUpdate -> EditMode=0, Status=262144 (burns AutoNumber 7).
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fcode, "Value", "ch2"));
        OkVoid(Method(fb, "AppendChunk", new byte[] { 0x09, 0x09, 0x09 }));
        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal(0, Int32Val(Get(rs, "EditMode")));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));

        // Calls 35-40: MoveFirst -> in-place AppendChunk replaces row 1 B with 0xAABB, EditMode -> 1, Update -> ActualSize 2.
        OkVoid(Method(rs, "MoveFirst"));
        OkVoid(Method(fb, "AppendChunk", new byte[] { 0xAA, 0xBB }));
        Assert.Equal(1, Int32Val(Get(rs, "EditMode")));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(2, Int32Val(Get(fb, "ActualSize")));
        Assert.Equal(new byte[] { 0xAA, 0xBB }, ByteArrayVal(Get(fb, "Value")));

        // Calls 41-43: non-long Txt.AppendChunk -> 0x800A0C93 (ADODB.Field, 1240646), EditMode stays 0, CancelUpdate succeeds.
        Failure nonLongErr = Fail(Method(ftxt, "AppendChunk", "x"));
        Assert.Equal(unchecked((int)0x800A0C93), nonLongErr.Scode);
        Assert.Equal("ADODB.Field", nonLongErr.Source);
        Assert.Equal(1240646, nonLongErr.HelpContext);
        Assert.Equal(IidField, nonLongErr.ErrorInfoIid);
        Assert.Equal(0, Int32Val(Get(rs, "EditMode")));
        OkVoid(Method(rs, "CancelUpdate"));

        // Calls 44-51 (ch3): Memo chained AppendChunk "ab" + "cd" -> "abcd", B AppendChunk(Null) -> Null.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fcode, "Value", "ch3"));
        OkVoid(Method(fm, "AppendChunk", "ab"));
        OkVoid(Method(fm, "AppendChunk", "cd"));
        OkVoid(Method(fb, "AppendChunk", (object?)null));
        OkVoid(Method(rs, "Update"));
        Assert.Equal("abcd", Str(Get(fm, "Value")));
        AssertNull(Get(fb, "Value"));

        // Calls 52-59 (ch4): AddNew + AppendChunk + MoveNext commits row and moves to EOF; EditMode at EOF -> 0x800A0BCD.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fcode, "Value", "ch4"));
        OkVoid(Method(fb, "AppendChunk", new byte[] { 0x01, 0x02, 0x03 }));
        OkVoid(Method(rs, "MoveNext"));
        Failure eofEditMode = Fail(Get(rs, "EditMode"));
        Assert.Equal(unchecked((int)0x800A0BCD), eofEditMode.Scode);
        Assert.Equal("ADODB.Recordset", eofEditMode.Source);
        Assert.Equal(1240645, eofEditMode.HelpContext);
        Assert.Equal(IidRecordset, eofEditMode.ErrorInfoIid);
        OkVoid(Method(rs, "MoveLast"));
        Assert.Equal("ch4", Str(Get(fcode, "Value")));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, ByteArrayVal(Get(fb, "Value")));

        // Calls 60-65 (ch5): empty 0-byte LongBinary AppendChunk stores Null (ActualSize=0, Value=VT_NULL).
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fcode, "Value", "ch5"));
        OkVoid(Method(fb, "AppendChunk", Array.Empty<byte>()));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(0, Int32Val(Get(fb, "ActualSize")));
        AssertNull(Get(fb, "Value"));

        Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
        OkVoid(Method(rs, "Close"));

        // Calls 77-78: readback verifies all 9 rows (IDs 1,2,3,4,5,6,8,9,10) with exact B/M payloads and ActualSize.
        AdoRecordsetObject rk = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT ID, Code, B, M FROM Items ORDER BY ID", Missing, 1));
        List<(int Id, string Code, byte[]? B, int BSize, string? M, int MSize)> rows = [];
        while (!BoolVal(Get(rk, "EOF")))
        {
            AdoFieldsObject rkFlds = As<AdoFieldsObject>(Get(rk, "Fields"));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(rkFlds, "Item", 0));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(rkFlds, "Item", 1));
            AdoFieldObject f2 = As<AdoFieldObject>(Get(rkFlds, "Item", 2));
            AdoFieldObject f3 = As<AdoFieldObject>(Get(rkFlds, "Item", 3));
            rows.Add((
                Int32Val(Get(f0, "Value")),
                Str(Get(f1, "Value")),
                NullableByteArrayVal(Get(f2, "Value")),
                Int32Val(Get(f2, "ActualSize")),
                NullableStr(Get(f3, "Value")),
                Int32Val(Get(f3, "ActualSize"))));
            OkVoid(Method(rk, "MoveNext"));
        }
        Assert.Equal(9, rows.Count);
        Assert.Equal((1, "a1", 2, "memo one", 16), (rows[0].Id, rows[0].Code, rows[0].BSize, rows[0].M, rows[0].MSize));
        Assert.Equal(new byte[] { 0xAA, 0xBB }, rows[0].B);
        Assert.Equal((6, "ch1", 7, (string?)null, 0), (rows[5].Id, rows[5].Code, rows[5].BSize, rows[5].M, rows[5].MSize));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 }, rows[5].B);
        Assert.Equal((8, "ch3", 0, "abcd", 8), (rows[6].Id, rows[6].Code, rows[6].BSize, rows[6].M, rows[6].MSize));
        Assert.Null(rows[6].B);
        Assert.Equal((9, "ch4", 3, (string?)null, 0), (rows[7].Id, rows[7].Code, rows[7].BSize, rows[7].M, rows[7].MSize));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, rows[7].B);
        Assert.Equal((10, "ch5", 0, (string?)null, 0), (rows[8].Id, rows[8].Code, rows[8].BSize, rows[8].M, rows[8].MSize));
        Assert.Null(rows[8].B);

        OkVoid(Method(rk, "Close"));
        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_4ff0566be6_param_derived_matches_ace16()
    {
        string dbPath = CopyOledbFixture("param-derived.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath, mode: 1);

        // d1..d5: adCmdStoredProc on QMulti, QParam, QAction, QEmpty, QSel -> Count 0 before and after Refresh.
        foreach (string qName in new[] { "QMulti", "QParam", "QAction", "QEmpty", "QSel" })
        {
            AdoCommandObject d = CreateAdoCommand();
            OkVoid(PutRef(d, "ActiveConnection", cn));
            OkVoid(Put(d, "CommandText", qName));
            OkVoid(Put(d, "CommandType", 4));
            Assert.False(BoolVal(Get(d, "NamedParameters")));
            AdoParametersObject dp = As<AdoParametersObject>(Get(d, "Parameters"));
            Assert.Equal(0, Int32Val(Get(dp, "Count")));
            OkVoid(Method(dp, "Refresh"));
            Assert.Equal(0, Int32Val(Get(dp, "Count")));
        }

        // d6: 3 '?' markers -> 3 derived "?" params (202, dir=1, size=510, prec=255, scale=255, attr=64, VT_EMPTY), Refresh -> 0.
        {
            AdoCommandObject d6 = CreateAdoCommand();
            OkVoid(PutRef(d6, "ActiveConnection", cn));
            OkVoid(Put(d6, "CommandText", "SELECT ID FROM Items WHERE Code = ? AND L > ? AND C = ?"));
            OkVoid(Put(d6, "CommandType", 1));
            AdoParametersObject d6p = As<AdoParametersObject>(Get(d6, "Parameters"));
            Assert.Equal(3, Int32Val(Get(d6p, "Count")));
            for (int i = 0; i < 3; i++)
            {
                AssertDerivedParam(As<AdoParameterObject>(Get(d6p, "Item", i)), "?", 202, 1, 510, 255, 255, 64);
            }
            OkVoid(Method(d6p, "Refresh"));
            Assert.Equal(0, Int32Val(Get(d6p, "Count")));
        }

        // d7 (calls 130-149): inline PARAMETERS pX Long, pY Text(5); -> 2 derived params (pX: 3/4, pY: 202/255), Refresh -> 0.
        {
            AdoCommandObject d7 = CreateAdoCommand();
            OkVoid(PutRef(d7, "ActiveConnection", cn));
            OkVoid(Put(d7, "CommandText", "PARAMETERS pX Long, pY Text(5); SELECT ID FROM Items WHERE L = pX AND Code = pY;"));
            OkVoid(Put(d7, "CommandType", 1));
            Assert.False(BoolVal(Get(d7, "NamedParameters")));
            AdoParametersObject d7p = As<AdoParametersObject>(Get(d7, "Parameters"));
            Assert.Equal(2, Int32Val(Get(d7p, "Count")));
            AssertDerivedParam(As<AdoParameterObject>(Get(d7p, "Item", 0)), "pX", 3, 1, 4, 255, 255, 64);
            AssertDerivedParam(As<AdoParameterObject>(Get(d7p, "Item", 1)), "pY", 202, 1, 255, 255, 255, 64);
            OkVoid(Method(d7p, "Refresh"));
            Assert.Equal(0, Int32Val(Get(d7p, "Count")));
        }

        // d8 & d9: INSERT (?, ?) -> 2 derived '?', SELECT ? -> 1 derived '?', Refresh -> 0.
        foreach ((string sql, int expectedCount) in new[]
        {
            ("INSERT INTO Items (Code, L) VALUES (?, ?)", 2),
            ("SELECT ID FROM Items WHERE Code = ?", 1),
        })
        {
            AdoCommandObject d = CreateAdoCommand();
            OkVoid(PutRef(d, "ActiveConnection", cn));
            OkVoid(Put(d, "CommandText", sql));
            OkVoid(Put(d, "CommandType", 1));
            AdoParametersObject dp = As<AdoParametersObject>(Get(d, "Parameters"));
            Assert.Equal(expectedCount, Int32Val(Get(dp, "Count")));
            for (int i = 0; i < expectedCount; i++)
            {
                AssertDerivedParam(As<AdoParameterObject>(Get(dp, "Item", i)), "?", 202, 1, 510, 255, 255, 64);
            }
            OkVoid(Method(dp, "Refresh"));
            Assert.Equal(0, Int32Val(Get(dp, "Count")));
        }

        Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_92ef1f32bf_param_order_binding_matches_ace16()
    {
        string dbPath = CopyOledbFixture("param-order-binding.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath, mode: 1);

        // oa (calls 10-52): QMulti adCmdStoredProc -> Item(name) fails 0x800A0CC1, Execute fails 0x80040E10 "Too few parameters. Expected 5." (3061).
        {
            AdoCommandObject oa = CreateAdoCommand();
            OkVoid(PutRef(oa, "ActiveConnection", cn));
            OkVoid(Put(oa, "CommandText", "QMulti"));
            OkVoid(Put(oa, "CommandType", 4));
            AdoParametersObject oap = As<AdoParametersObject>(Get(oa, "Parameters"));
            foreach (string pName in new[] { "pC", "pY", "pA", "pD", "pB" })
            {
                Failure miss = Fail(Get(oap, "Item", pName));
                Assert.Equal(unchecked((int)0x800A0CC1), miss.Scode);
                Assert.Equal(IidParameters, miss.ErrorInfoIid);
            }
            Failure execErr = Fail(Method(oa, "Execute"));
            Assert.Equal(unchecked((int)0x80040E10), execErr.Scode);
            Assert.Equal("Microsoft Access Database Engine", execErr.Source);
            Assert.Equal("Too few parameters. Expected 5.", execErr.Description);
            Assert.Equal(5003061, execErr.HelpContext);
            Assert.Equal(IidOleDbCommand, execErr.ErrorInfoIid);
            AdoErrorsObject errs = As<AdoErrorsObject>(Get(cn, "Errors"));
            Assert.Equal(1, Int32Val(Get(errs, "Count")));
            AdoErrorObject err0 = As<AdoErrorObject>(Get(errs, "Item", 0));
            Assert.Equal(-2147217904, Int32Val(Get(err0, "Number")));
            Assert.Equal("3061", Str(Get(err0, "SQLState")));
            Assert.Equal(-531565506, Int32Val(Get(err0, "NativeError")));
            OkVoid(Method(errs, "Clear"));
        }

        // ob (calls 53-77): WHERE Code = ? AND ID = ? with (pID=2, pCode="a2") -> 0 rows (EOF=True, no error).
        {
            AdoCommandObject ob = CreateAdoCommand();
            OkVoid(PutRef(ob, "ActiveConnection", cn));
            OkVoid(Put(ob, "CommandText", "SELECT ID, Code FROM Items WHERE Code = ? AND ID = ?"));
            OkVoid(Put(ob, "CommandType", 1));
            AdoParametersObject obp = As<AdoParametersObject>(Get(ob, "Parameters"));
            OkVoid(Method(obp, "Append", As<AdoParameterObject>(Method(ob, "CreateParameter", "pID", 3, 1, 0, 2))));
            OkVoid(Method(obp, "Append", As<AdoParameterObject>(Method(ob, "CreateParameter", "pCode", 202, 1, 10, "a2"))));
            AdoRecordsetObject obr = As<AdoRecordsetObject>(Method(ob, "Execute"));
            Assert.True(BoolVal(Get(obr, "EOF")));
            Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
            OkVoid(Method(obr, "Close"));
        }

        // oc (calls 78-102): WHERE Code = ? AND ID = ? with (pCode="a2", pID=2) -> 1 row (2, "a2").
        {
            AdoCommandObject oc = CreateAdoCommand();
            OkVoid(PutRef(oc, "ActiveConnection", cn));
            OkVoid(Put(oc, "CommandText", "SELECT ID, Code FROM Items WHERE Code = ? AND ID = ?"));
            OkVoid(Put(oc, "CommandType", 1));
            AdoParametersObject ocp = As<AdoParametersObject>(Get(oc, "Parameters"));
            OkVoid(Method(ocp, "Append", As<AdoParameterObject>(Method(oc, "CreateParameter", "pCode", 202, 1, 10, "a2"))));
            OkVoid(Method(ocp, "Append", As<AdoParameterObject>(Method(oc, "CreateParameter", "pID", 3, 1, 0, 2))));
            AdoRecordsetObject ocr = As<AdoRecordsetObject>(Method(oc, "Execute"));
            Assert.False(BoolVal(Get(ocr, "EOF")));
            AdoFieldsObject ocrFlds = As<AdoFieldsObject>(Get(ocr, "Fields"));
            Assert.Equal(2, Int32Val(Get(As<AdoFieldObject>(Get(ocrFlds, "Item", 0)), "Value")));
            Assert.Equal("a2", Str(Get(As<AdoFieldObject>(Get(ocrFlds, "Item", 1)), "Value")));
            OkVoid(Method(ocr, "MoveNext"));
            Assert.True(BoolVal(Get(ocr, "EOF")));
            OkVoid(Method(ocr, "Close"));
        }

        // od (calls 103-129): NamedParameters=True still binds positionally -> 0 rows (EOF=True, no error).
        {
            AdoCommandObject od = CreateAdoCommand();
            OkVoid(PutRef(od, "ActiveConnection", cn));
            OkVoid(Put(od, "CommandText", "SELECT ID, Code FROM Items WHERE Code = ? AND ID = ?"));
            OkVoid(Put(od, "CommandType", 1));
            OkVoid(Put(od, "NamedParameters", true));
            Assert.True(BoolVal(Get(od, "NamedParameters")));
            AdoParametersObject odp = As<AdoParametersObject>(Get(od, "Parameters"));
            OkVoid(Method(odp, "Append", As<AdoParameterObject>(Method(od, "CreateParameter", "pID", 3, 1, 0, 2))));
            OkVoid(Method(odp, "Append", As<AdoParameterObject>(Method(od, "CreateParameter", "pCode", 202, 1, 10, "a2"))));
            AdoRecordsetObject odr = As<AdoRecordsetObject>(Method(od, "Execute"));
            Assert.True(BoolVal(Get(odr, "EOF")));
            Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
            OkVoid(Method(odr, "Close"));
        }

        // oe (calls 130-154): inline PARAMETERS pB Text(10), pA Long with (pA=1, pB="b3") -> 0x80004005 "Unspecified error".
        {
            AdoCommandObject oe = CreateAdoCommand();
            OkVoid(PutRef(oe, "ActiveConnection", cn));
            OkVoid(Put(oe, "CommandText", "PARAMETERS pB Text(10), pA Long; SELECT ID, Code FROM Items WHERE L = pA AND Code = pB;"));
            OkVoid(Put(oe, "CommandType", 1));
            AdoParametersObject oep = As<AdoParametersObject>(Get(oe, "Parameters"));
            OkVoid(Method(oep, "Append", As<AdoParameterObject>(Method(oe, "CreateParameter", "pA", 3, 1, 0, 1))));
            OkVoid(Method(oep, "Append", As<AdoParameterObject>(Method(oe, "CreateParameter", "pB", 202, 1, 10, "b3"))));
            Failure oeErr = Fail(Method(oe, "Execute"));
            Assert.Equal(unchecked((int)0x80004005), oeErr.Scode);
            Assert.Equal("Microsoft Access Database Engine", oeErr.Source);
            Assert.Equal("Unspecified error", oeErr.Description);
            Assert.Equal(5000000, oeErr.HelpContext);
            Assert.Equal(IidOleDbCommand, oeErr.ErrorInfoIid);
            AdoErrorsObject errs = As<AdoErrorsObject>(Get(cn, "Errors"));
            Assert.Equal(1, Int32Val(Get(errs, "Count")));
            OkVoid(Method(errs, "Clear"));
        }

        // of (calls 155-179): inline PARAMETERS pB Text(10), pA Long with (pB="b3", pA=1) -> 0 rows (EOF=True).
        {
            AdoCommandObject of = CreateAdoCommand();
            OkVoid(PutRef(of, "ActiveConnection", cn));
            OkVoid(Put(of, "CommandText", "PARAMETERS pB Text(10), pA Long; SELECT ID, Code FROM Items WHERE L = pA AND Code = pB;"));
            OkVoid(Put(of, "CommandType", 1));
            AdoParametersObject ofp = As<AdoParametersObject>(Get(of, "Parameters"));
            OkVoid(Method(ofp, "Append", As<AdoParameterObject>(Method(of, "CreateParameter", "pB", 202, 1, 10, "b3"))));
            OkVoid(Method(ofp, "Append", As<AdoParameterObject>(Method(of, "CreateParameter", "pA", 3, 1, 0, 1))));
            AdoRecordsetObject ofr = As<AdoRecordsetObject>(Method(of, "Execute"));
            Assert.True(BoolVal(Get(ofr, "EOF")));
            Assert.Equal(0, Int32Val(Get(As<AdoErrorsObject>(Get(cn, "Errors")), "Count")));
            OkVoid(Method(ofr, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_91a0129038_txn_held_rows_matches_ace16()
    {
        string dbPath = CopyOledbFixture("txn-held-rows.accdb");
        ConnectionObject cn = OpenAceConnection(dbPath);

        // Calls 9-30: Connection transaction properties.
        AdoPropertiesObject cnProps = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AssertPropInt32(cnProps, "Transaction DDL", 16, 513);
        AssertPropInt32(cnProps, "Isolation Levels", 4096, 513);
        AssertPropInt32(cnProps, "Isolation Retention", 9, 513);
        AssertPropInt32(cnProps, "Jet OLEDB:Transaction Commit Mode", 0, 1537);
        Assert.Equal(unchecked((int)0x800A0CC1), Fail(Get(cnProps, "Item", "Isolation Level")).Scode);

        // Calls 31-42: open h1 (2,1,3), h2 (2,0,1), h3 (3,3,1).
        AdoRecordsetObject h1 = CreateAdoRecordset();
        OkVoid(Put(h1, "CursorLocation", 2));
        OkVoid(Method(h1, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn, 1, 3, 1));
        AdoRecordsetObject h2 = CreateAdoRecordset();
        OkVoid(Put(h2, "CursorLocation", 2));
        OkVoid(Method(h2, "Open", "SELECT ID, V FROM Seq ORDER BY ID", cn, 0, 1, 1));
        AdoRecordsetObject h3 = CreateAdoRecordset();
        OkVoid(Put(h3, "CursorLocation", 3));
        OkVoid(Method(h3, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn, 3, 1, 1));

        // Calls 43-72: Preserve on Commit / Preserve on Abort across all 3 cursors (including h3 call 64!).
        AssertPropBool(As<AdoPropertiesObject>(Get(h1, "Properties")), "Preserve on Commit", true, 513);
        AssertPropBool(As<AdoPropertiesObject>(Get(h1, "Properties")), "Preserve on Abort", false, 513);
        AssertPropBool(As<AdoPropertiesObject>(Get(h2, "Properties")), "Preserve on Commit", true, 513);
        AssertPropBool(As<AdoPropertiesObject>(Get(h2, "Properties")), "Preserve on Abort", false, 513);
        AssertPropBool(As<AdoPropertiesObject>(Get(h3, "Properties")), "Preserve on Commit", true, 513);
        AssertPropBool(As<AdoPropertiesObject>(Get(h3, "Properties")), "Preserve on Abort", true, 513);

        AdoFieldObject t1 = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(h1, "Fields")), "Item", "Txt"));
        AdoFieldObject i2 = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(h2, "Fields")), "Item", "ID"));
        AdoFieldObject t3 = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(h3, "Fields")), "Item", "Txt"));
        Assert.Equal("alpha", Str(Get(t1, "Value")));
        Assert.Equal(1, Int32Val(Get(i2, "Value")));
        Assert.Equal("alpha", Str(Get(t3, "Value")));

        // Calls 82-111: BeginTrans -> update h1 -> CommitTrans -> all 3 held recordsets survive.
        Assert.Equal(1, Int32Val(Method(cn, "BeginTrans")));
        OkVoid(Put(t1, "Value", "tx1"));
        OkVoid(Method(h1, "Update"));
        OkVoid(Method(cn, "CommitTrans"));
        Assert.Equal(1, Int32Val(Get(h1, "State")));
        Assert.Equal("tx1", Str(Get(t1, "Value")));
        OkVoid(Method(h1, "MoveNext"));
        AssertNull(Get(t1, "Value"));
        Assert.Equal(1, Int32Val(Get(h2, "State")));
        Assert.Equal(1, Int32Val(Get(i2, "Value")));
        OkVoid(Method(h2, "MoveNext"));
        Assert.Equal(2, Int32Val(Get(i2, "Value")));
        Assert.Equal(1, Int32Val(Get(h3, "State")));
        Assert.Equal(5, Int32Val(Get(h3, "RecordCount")));
        Assert.Equal("alpha", Str(Get(t3, "Value")));
        OkVoid(Method(h3, "MoveNext"));
        AssertNull(Get(t3, "Value"));
        OkVoid(Method(h1, "MoveFirst"));
        OkVoid(Method(h3, "MoveFirst"));
        Assert.Equal("tx1", Str(Get(t1, "Value")));
        Assert.Equal("alpha", Str(Get(t3, "Value")));

        // Calls 113-143: BeginTrans -> update h1 -> UnderlyingValue fails 0x800A0CB3 -> RollbackTrans -> h1 reverts to "tx1".
        Assert.Equal(1, Int32Val(Method(cn, "BeginTrans")));
        OkVoid(Put(t1, "Value", "tx2"));
        OkVoid(Method(h1, "Update"));
        Failure undErr = Fail(Get(t1, "UnderlyingValue"));
        Assert.Equal(unchecked((int)0x800A0CB3), undErr.Scode);
        Assert.Equal("ADODB.Field", undErr.Source);
        Assert.Equal(IidField, undErr.ErrorInfoIid);
        OkVoid(Method(cn, "RollbackTrans"));
        Assert.Equal("tx1", Str(Get(t1, "Value")));
        OkVoid(Method(h1, "MoveNext"));
        AssertNull(Get(t1, "Value"));
        Assert.Equal(2, Int32Val(Get(i2, "Value")));
        OkVoid(Method(h2, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(i2, "Value")));
        Assert.Equal("alpha", Str(Get(t3, "Value")));
        OkVoid(Method(h1, "MoveFirst"));
        OkVoid(Method(h3, "MoveFirst"));
        Assert.Equal("tx1", Str(Get(t1, "Value")));

        // Calls 145-177: Attributes=393216 (retaining), tx3 CommitTrans, tx4 RollbackTrans, RollbackTrans, readback, Close -> 0x800A0CAE.
        OkVoid(Put(cn, "Attributes", 393216));
        Assert.Equal(393216, Int32Val(Get(cn, "Attributes")));
        Assert.Equal(1, Int32Val(Method(cn, "BeginTrans")));
        OkVoid(Put(t1, "Value", "tx3"));
        OkVoid(Method(h1, "Update"));
        OkVoid(Method(cn, "CommitTrans"));
        Assert.Equal(4096, Int32Val(Get(cn, "IsolationLevel")));
        OkVoid(Put(t1, "Value", "tx4"));
        OkVoid(Method(h1, "Update"));
        OkVoid(Method(cn, "RollbackTrans"));
        OkVoid(Method(cn, "RollbackTrans"));
        OkVoid(Method(h1, "Close"));
        OkVoid(Method(h2, "Close"));
        OkVoid(Method(h3, "Close"));

        AdoRecordsetObject rk = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT ID, Code, Txt FROM Items ORDER BY ID", Missing, 1));
        AdoFieldsObject rkFlds = As<AdoFieldsObject>(Get(rk, "Fields"));
        Assert.Equal(1, Int32Val(Get(As<AdoFieldObject>(Get(rkFlds, "Item", 0)), "Value")));
        Assert.Equal("a1", Str(Get(As<AdoFieldObject>(Get(rkFlds, "Item", 1)), "Value")));
        Assert.Equal("tx3", Str(Get(As<AdoFieldObject>(Get(rkFlds, "Item", 2)), "Value")));
        OkVoid(Method(rk, "Close"));

        Failure closeInTxn = Fail(Method(cn, "Close"));
        Assert.Equal(unchecked((int)0x800A0CAE), closeInTxn.Scode);
        Assert.Equal("ADODB.Connection", closeInTxn.Source);
        Assert.Equal(1240647, closeInTxn.HelpContext);
        Assert.Equal(IidConnection, closeInTxn.ErrorInfoIid);
    }

    [Fact]
    public void Wave173_unrecorded_neighbors_refuse_honestly_by_name()
    {
        // 1. Jet 4 MDB duplicate output alias 3062 and inline PARAMETERS derivation refuse by name.
        string mdbPath = Path.Combine(_dir, "neighbors.mdb");
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject dbMdb = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        OkVoid(Method(dbMdb, "Execute", "CREATE TABLE T (ID COUNTER PRIMARY KEY, Code TEXT(20), B LONGBINARY, M MEMO)", DbFailOnError));
        OkVoid(Method(dbMdb, "Execute", "INSERT INTO T (Code) VALUES ('a1')", DbFailOnError));
        OkVoid(Method(dbMdb, "Close"));

        ConnectionObject cnMdb = OpenAceConnection(mdbPath);
        Assert.Contains("NotModelled.AdoProviderError", Fail(Method(cnMdb, "Execute", "SELECT ID AS Dup, Code AS Dup FROM T", Missing, 1)).Description);

        AdoCommandObject cmdMdb = CreateAdoCommand();
        OkVoid(PutRef(cmdMdb, "ActiveConnection", cnMdb));
        OkVoid(Put(cmdMdb, "CommandText", "PARAMETERS pX Long; SELECT ID FROM T WHERE ID = pX;"));
        OkVoid(Put(cmdMdb, "CommandType", 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(As<AdoParametersObject>(Get(cmdMdb, "Parameters")), "Count")).Scode);

        AdoRecordsetObject rsMdb = CreateAdoRecordset();
        OkVoid(Put(rsMdb, "CursorLocation", 2));
        OkVoid(Method(rsMdb, "Open", "SELECT ID, Code, B, M FROM T ORDER BY ID", cnMdb, 1, 3, 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsMdb, "Clone")).Scode);
        AdoFieldObject fbMdb = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsMdb, "Fields")), "Item", "B"));
        // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 309-391):
        // Jet 4 MDB server keyset (2,1,3) AppendChunk is recorded on AddNew; existing-row AppendChunk stays refused by name.
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(fbMdb, "AppendChunk", new byte[] { 1 })).Description);
        OkVoid(Method(rsMdb, "Close"));
        OkVoid(Method(cnMdb, "Close"));

        // 2. ACCDB unrecorded neighbours:
        //    - inline PARAMETERS with Currency (unrecorded type)
        //    - conjunctive Text/Long equality when Text side DOES match a row
        //    - ClientReadOnlyAccdb unrecorded property name
        //    - Server keyset Clone while editing / inside BeginTrans / on read-only keyset (2,1,1)
        //    - Field.AppendChunk null-after-data, empty-after-data, and non-1D/wrong-type arg
        string accdbPath = Path.Combine(_dir, "neighbors.accdb");
        DaoDatabaseObject dbAccdb = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        OkVoid(Method(dbAccdb, "Execute", "CREATE TABLE T (ID COUNTER PRIMARY KEY, Code TEXT(20), B LONGBINARY, M MEMO)", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "INSERT INTO T (Code) VALUES ('2')", DbFailOnError));
        OkVoid(Method(dbAccdb, "Close"));

        ConnectionObject cn = OpenAceConnection(accdbPath);

        AdoCommandObject cmdCur = CreateAdoCommand();
        OkVoid(PutRef(cmdCur, "ActiveConnection", cn));
        OkVoid(Put(cmdCur, "CommandText", "PARAMETERS pC Currency; SELECT ID FROM T WHERE ID = pC;"));
        OkVoid(Put(cmdCur, "CommandType", 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(As<AdoParametersObject>(Get(cmdCur, "Parameters")), "Count")).Scode);

        // Conjunctive Text/Long where Code='2' DOES match row 1 -> NotModelled.AdoParamNonNumericLongMatch.
        AdoCommandObject cmdConj = CreateAdoCommand();
        OkVoid(PutRef(cmdConj, "ActiveConnection", cn));
        OkVoid(Put(cmdConj, "CommandText", "SELECT ID, Code FROM T WHERE Code = ? AND ID = ?"));
        OkVoid(Put(cmdConj, "CommandType", 1));
        AdoParametersObject conjP = As<AdoParametersObject>(Get(cmdConj, "Parameters"));
        OkVoid(Method(conjP, "Append", As<AdoParameterObject>(Method(cmdConj, "CreateParameter", "pID", 3, 1, 0, 2))));
        OkVoid(Method(conjP, "Append", As<AdoParameterObject>(Method(cmdConj, "CreateParameter", "pCode", 202, 1, 10, "notanint"))));
        Assert.Contains("NotModelled.AdoParamNonNumericLongMatch", Fail(Method(cmdConj, "Execute")).Description);

        // ClientReadOnlyAccdb unrecorded property name -> E_NOTIMPL.
        AdoRecordsetObject rsCliRo = CreateAdoRecordset();
        OkVoid(Put(rsCliRo, "CursorLocation", 3));
        OkVoid(Method(rsCliRo, "Open", "SELECT ID, Code FROM T ORDER BY ID", cn, 3, 1, 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(As<AdoPropertiesObject>(Get(rsCliRo, "Properties")), "Item", "Bookmarkable")).Scode);
        OkVoid(Method(rsCliRo, "Close"));

        // Server keyset Clone while editing + AppendChunk unrecorded argument/sequencing forms.
        AdoRecordsetObject rsKs = CreateAdoRecordset();
        OkVoid(Put(rsKs, "CursorLocation", 2));
        OkVoid(Method(rsKs, "Open", "SELECT ID, Code, B, M FROM T ORDER BY ID", cn, 1, 3, 1));
        AdoFieldObject fb = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsKs, "Fields")), "Item", "B"));
        AdoFieldObject fm = As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rsKs, "Fields")), "Item", "M"));
        OkVoid(Method(rsKs, "AddNew"));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsKs, "Clone")).Scode);
        OkVoid(Method(fb, "AppendChunk", new byte[] { 1, 2 }));
        Assert.Contains("NotModelled.AdoFieldAppendChunkNullAfterData", Fail(Method(fb, "AppendChunk", (object?)null)).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkEmptyAfterData", Fail(Method(fb, "AppendChunk", Array.Empty<byte>())).Description);
        // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 call 108):
        // AppendChunk(VT_I4) fails 0x800A0BB9 (ADODB.Field, helpContext 1240641); unrecorded VT_BOOL stays NotModelled.AdoFieldAppendChunkArg.
        Failure fI4Chunk = Fail(Method(fm, "AppendChunk", 123));
        Assert.Equal(unchecked((int)0x800A0BB9), fI4Chunk.Scode);
        Assert.Equal("ADODB.Field", fI4Chunk.Source);
        Assert.Equal(1240641, fI4Chunk.HelpContext);
        Assert.Contains("NotModelled.AdoFieldAppendChunkArg", Fail(Method(fm, "AppendChunk", true)).Description);
        OkVoid(Method(rsKs, "CancelUpdate"));
        OkVoid(Method(rsKs, "Close"));

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Gate4ReviewRegressions_ClonedKeysetAppendChunkAndParameterBoundaries()
    {
        DBEngineObject eng = CreateEngine();
        string accdbPath = Path.Combine(_dir, "gate4.accdb");
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        OkVoid(Method(db, "Execute", "CREATE TABLE T (ID COUNTER PRIMARY KEY, Code TEXT(20), B LONGBINARY, M MEMO)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T (Code) VALUES ('a1')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T (Code) VALUES ('a2')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO T (Code) VALUES ('a3')", DbFailOnError));
        OkVoid(Method(db, "Close"));

        ConnectionObject cn = OpenAceConnection(accdbPath);

        // 1. Finding #1 & #2: Clone on same deleted row does not double-remove the next live row;
        //    AddNew / BeginTrans / unconsumed-peer-delete boundaries refuse cleanly.
        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 2));
        OkVoid(Method(rs, "Open", "SELECT ID, Code, B, M FROM T ORDER BY ID", cn, 1, 3, 1));
        AdoRecordsetObject rc = As<AdoRecordsetObject>(Method(rs, "Clone"));
        AdoFieldsObject rsf = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldsObject rcf = As<AdoFieldsObject>(Get(rc, "Fields"));

        Assert.Contains("NotModelled.AdoKeysetCloneAddNew", Fail(Method(rs, "AddNew")).Description);
        Assert.Contains("NotModelled.AdoKeysetCloneBeginTrans", Fail(Method(cn, "BeginTrans")).Description);

        // Both rs and rc positioned on ID=2.
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Method(rc, "MoveNext"));
        Assert.Equal(2, Int32Val(Get(As<AdoFieldObject>(Get(rsf, "Item", "ID")), "Value")));
        Assert.Equal(2, Int32Val(Get(As<AdoFieldObject>(Get(rcf, "Item", "ID")), "Value")));

        // Delete ID=2 via rs; before rs moves off deleted row, rc refuses unconsumed-peer-delete observations.
        OkVoid(Method(rs, "Delete"));
        Assert.Contains("NotModelled.AdoKeysetCloneUnconsumedDelete", Fail(Get(rc, "RecordCount")).Description);
        Assert.Contains("NotModelled.AdoKeysetCloneUnconsumedDelete", Fail(Get(As<AdoFieldObject>(Get(rcf, "Item", "ID")), "Value")).Description);
        Assert.Contains("NotModelled.AdoKeysetCloneUnconsumedDelete", Fail(Method(rc, "MoveNext")).Description);

        // rs.MoveNext consumes ID=2 and lands on ID=3; rc is on peer-deleted slot (Status=262144, Value->0x80040E23).
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(As<AdoFieldObject>(Get(rsf, "Item", "ID")), "Value")));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(262144, Int32Val(Get(rc, "Status")));
        Assert.Equal(unchecked((int)0x80040E23), Fail(Get(As<AdoFieldObject>(Get(rcf, "Item", "ID")), "Value")).Scode);

        // rc.MoveNext must NOT remove ID=3 from shared membership; both cursors see ID=3 and RecordCount=2.
        OkVoid(Method(rc, "MoveNext"));
        Assert.Equal(3, Int32Val(Get(As<AdoFieldObject>(Get(rcf, "Item", "ID")), "Value")));
        Assert.Equal(2, Int32Val(Get(rc, "RecordCount")));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        OkVoid(Method(rc, "Close"));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.Equal(3, Int32Val(Get(As<AdoFieldObject>(Get(rsf, "Item", "ID")), "Value")));

        // 2. Finding #3: Cancelled-add Status=262144 clears on Move(0), MoveNext, AbsolutePosition, and implicit Edit.
        OkVoid(Method(rs, "MoveFirst"));
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));
        OkVoid(Method(rs, "Move", 0));
        Assert.Equal(0, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));
        OkVoid(Method(rs, "MoveNext"));
        Assert.Equal(0, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));
        OkVoid(Put(rs, "AbsolutePosition", 1));
        Assert.Equal(0, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal(262144, Int32Val(Get(rs, "Status")));
        OkVoid(Put(As<AdoFieldObject>(Get(rsf, "Item", "Code")), "Value", "edited"));
        Assert.Equal(0, Int32Val(Get(rs, "Status")));
        OkVoid(Method(rs, "CancelUpdate"));

        // 3. Finding #4: AppendChunk existing-row restrictions (non-empty Memo on existing row is now recorded
        // in evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb ac0e9be10d.a1 calls 130-132;
        // Null/empty on existing row stays unrecorded), Value put after AppendChunk, and EOF guard ordering.
        AdoFieldObject fCode = As<AdoFieldObject>(Get(rsf, "Item", "Code"));
        AdoFieldObject fB = As<AdoFieldObject>(Get(rsf, "Item", "B"));
        AdoFieldObject fM = As<AdoFieldObject>(Get(rsf, "Item", "M"));
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(fM, "AppendChunk", (object?)null)).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(fM, "AppendChunk", "")).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(fB, "AppendChunk", (object?)null)).Description);
        Assert.Contains("NotModelled.AdoFieldAppendChunkExistingRow", Fail(Method(fB, "AppendChunk", Array.Empty<byte>())).Description);

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Method(fB, "AppendChunk", new byte[] { 1, 2 }));
        Assert.Contains("NotModelled.AdoFieldPutAfterAppendChunk", Fail(Put(fB, "Value", new byte[] { 3 })).Description);
        OkVoid(Method(rs, "CancelUpdate"));

        OkVoid(Method(rs, "MoveLast"));
        OkVoid(Method(rs, "MoveNext"));
        Assert.True(BoolVal(Get(rs, "EOF")));
        Assert.Contains("NotModelled.AdoFieldAppendChunkNoCurrent", Fail(Method(fCode, "AppendChunk", "x")).Description);
        OkVoid(Method(rs, "Close"));

        // 4. Finding #6: Aggregate SELECT COUNT(*) excluded from conjunctive 0-row Text/Long shortcut.
        AdoCommandObject cmdAgg = CreateAdoCommand();
        OkVoid(PutRef(cmdAgg, "ActiveConnection", cn));
        OkVoid(Put(cmdAgg, "CommandText", "SELECT COUNT(*) FROM T WHERE Code = ? AND ID = ?"));
        OkVoid(Put(cmdAgg, "CommandType", 1));
        AdoParametersObject aggP = As<AdoParametersObject>(Get(cmdAgg, "Parameters"));
        OkVoid(Method(aggP, "Append", As<AdoParameterObject>(Method(cmdAgg, "CreateParameter", "pID", 3, 1, 0, 2))));
        OkVoid(Method(aggP, "Append", As<AdoParameterObject>(Method(cmdAgg, "CreateParameter", "pCode", 202, 1, 10, "a2"))));
        Assert.Contains("NotModelled.WhereFailureAtOpen", Fail(Method(cmdAgg, "Execute")).Description);

        // 5. Finding #7: Refresh()-first on inline PARAMETERS and mixed PARAMETERS + '?' both refuse.
        AdoCommandObject cmdRefFirst = CreateAdoCommand();
        OkVoid(PutRef(cmdRefFirst, "ActiveConnection", cn));
        OkVoid(Put(cmdRefFirst, "CommandText", "PARAMETERS pX Long; SELECT ID FROM T WHERE ID = pX;"));
        OkVoid(Put(cmdRefFirst, "CommandType", 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(As<AdoParametersObject>(Get(cmdRefFirst, "Parameters")), "Refresh")).Scode);

        AdoCommandObject cmdMixed = CreateAdoCommand();
        OkVoid(PutRef(cmdMixed, "ActiveConnection", cn));
        OkVoid(Put(cmdMixed, "CommandText", "PARAMETERS pX Long; SELECT ID FROM T WHERE ID = pX AND Code = ?;"));
        OkVoid(Put(cmdMixed, "CommandType", 1));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(As<AdoParametersObject>(Get(cmdMixed, "Parameters")), "Count")).Scode);

        OkVoid(Method(cn, "Close"));
    }

    private static void AssertDerivedParam(
        AdoParameterObject p,
        string name,
        int type,
        int direction,
        int size,
        byte precision,
        byte scale,
        int attributes)
    {
        Assert.Equal(name, Str(GetStatic(p, "Name")));
        Assert.Equal(type, Int32Val(GetStatic(p, "Type")));
        Assert.Equal(direction, Int32Val(GetStatic(p, "Direction")));
        Assert.Equal(size, Int32Val(GetStatic(p, "Size")));
        Assert.Equal(precision, ByteVal(GetStatic(p, "Precision")));
        Assert.Equal(scale, ByteVal(GetStatic(p, "NumericScale")));
        Assert.Equal(attributes, Int32Val(GetStatic(p, "Attributes")));
        AssertEmpty(GetStatic(p, "Value"));
    }

    private void AssertPropInt32(AdoPropertiesObject props, string name, int expectedVal, int expectedAttr)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(props, "Item", name));
        Assert.Equal(expectedVal, Int32Val(Get(p, "Value")));
        Assert.Equal(expectedAttr, Int32Val(Get(p, "Attributes")));
    }

    private void AssertPropBool(AdoPropertiesObject props, string name, bool expectedVal, int expectedAttr)
    {
        AdoPropertyObject p = As<AdoPropertyObject>(Get(props, "Item", name));
        Assert.Equal(expectedVal, BoolVal(Get(p, "Value")));
        Assert.Equal(expectedAttr, Int32Val(Get(p, "Attributes")));
    }

    private DBEngineObject CreateEngine()
    {
        nint ptr;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private ConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(0, ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        ConnectionObject obj = ComObject.Recover<ConnectionObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private AdoCommandObject CreateAdoCommand()
    {
        nint ptr;
        Assert.Equal(0, AdoCommandObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoCommandObject obj = ComObject.Recover<AdoCommandObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(0, AdoRecordsetObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoRecordsetObject obj = ComObject.Recover<AdoRecordsetObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private ConnectionObject OpenAceConnection(string dbPath, int? mode = null)
    {
        ConnectionObject cn = CreateAdoConnection();
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        if (mode is int m)
        {
            OkVoid(Put(cn, "Mode", m));
        }
        OkVoid(Method(cn, "Open"));
        Assert.Equal(1, Int32Val(Get(cn, "State")));
        return cn;
    }

    private nint Arg(object? value)
    {
        if (value is MissingArg)
        {
            var mv = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
            mv->Vt = (ushort)VarType.Error;
            mv->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
            _cells.Add((nint)mv);
            return (nint)mv;
        }
        if (value is byte[] bytes)
        {
            nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
            if (bytes.Length > 0)
            {
                bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
            }
            OwnedVariant ov = OwnedVariant.TakeArray(psa, VarType.UI1);
            _ownedVariants.Add(ov);
            return (nint)ov.Pointer;
        }
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new InvalidOperationException($"Unsupported test arg {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private static CallResult GetStatic(DispatchObject target, string name) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), []);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult PutRef(DispatchObject target, string name, ComObject value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPutRef), [Arg(value)]);

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string Str(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static string? NullableStr(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        if (v.Type == VarType.Null)
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
            return null;
        }
        Assert.Equal(VarType.Bstr, v.Type);
        string s = v.Pointer == 0 ? "" : new(Bstrs.Chars(v.Pointer));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int Int32Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static byte ByteVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.UI1, v.Type);
        byte val = (byte)v.Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static void AssertNull(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Null, v.Type);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static void AssertEmpty(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Empty, v.Type);
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static byte[] ByteArrayVal(CallResult r)
    {
        byte[]? res = NullableByteArrayVal(r);
        Assert.NotNull(res);
        return res!;
    }

    private static byte[]? NullableByteArrayVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        if (v.Type == VarType.Null)
        {
            r.ReleaseUntaken();
            r.Value?.Dispose();
            return null;
        }
        Assert.Equal(VarType.Array | VarType.UI1, v.Type);
        Assert.NotEqual(0, v.Pointer);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] result = new byte[shape[0].Count];
        if (result.Length > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, 0), result.Length).CopyTo(result);
        }
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return result;
    }

    [Fact]
    public void Keyset_optimistic_conflict_preserves_Status16_across_Value_and_OriginalValue_reads()
    {
        // evidence/r-ado-1b/values-keyset-conflict: reading Field.Value and Field.OriginalValue
        // after a 3197 (0x80040E21) optimistic Update conflict calls TrySeek(sameIndex) and must
        // preserve Recordset.Status == 16 (adRecInvalid) until CancelUpdate or navigation.
        string dbPath = CopyOledbFixture("w174-keyset-status16.accdb");
        ConnectionObject cn1 = OpenAceConnection(dbPath);
        ConnectionObject cn2 = OpenAceConnection(dbPath);
        AdoRecordsetObject rs = CreateAdoRecordset();
        OkVoid(Put(rs, "CursorLocation", 2));
        OkVoid(Method(rs, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn1, 1, 3, 1));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fTxt = As<AdoFieldObject>(Get(fl, "Item", "Txt"));

        OkVoid(Put(fTxt, "Value", "first"));
        OkVoid(Method(rs, "Update"));

        OkVoid(Put(fTxt, "Value", "mine"));
        Assert.Equal(1, Int32Val(Get(rs, "EditMode")));
        Assert.Equal("first", Str(Get(fTxt, "OriginalValue")));

        OkVoid(Method(cn2, "Execute", "UPDATE Items SET Txt = 'theirs' WHERE ID = 1", Missing, 129));
        Assert.Equal("first", Str(Get(fTxt, "OriginalValue")));

        Failure updErr = Fail(Method(rs, "Update"));
        Assert.Equal(unchecked((int)0x80040E21), updErr.Scode);

        // Non-navigating Field.Value and Field.OriginalValue reads must NOT wipe Status == 16.
        Assert.Equal("mine", Str(Get(fTxt, "Value")));
        Assert.Equal("theirs", Str(Get(fTxt, "OriginalValue")));
        Assert.Equal(16, Int32Val(Get(rs, "Status")));
        Assert.Equal(1, Int32Val(Get(rs, "EditMode")));

        OkVoid(Method(rs, "CancelUpdate"));
        Assert.Equal("theirs", Str(Get(fTxt, "Value")));
        Assert.Equal(0, Int32Val(Get(rs, "EditMode")));
        Assert.Equal(0, Int32Val(Get(rs, "Status")));

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn1, "Close"));
        OkVoid(Method(cn2, "Close"));
    }
}
