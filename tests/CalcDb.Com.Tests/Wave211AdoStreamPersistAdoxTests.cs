using System.Runtime.InteropServices;
using System.Security.Cryptography;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordObject = CalcDb.Com.Ado.RecordObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxColumnObject = CalcDb.Com.Ado.AdoxColumnObject;
using AdoxIndexObject = CalcDb.Com.Ado.AdoxIndexObject;
using AdoxKeyObject = CalcDb.Com.Ado.AdoxKeyObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using CalcDb.Com.Activation;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 211 Track 2 (<c>P1.3</c>, <c>R-ADO-1</c>, <c>W-09</c>):
/// Replays all three COM/ADO/ADOX sealed records in <c>evidence/r-ado-stream-record-adox/</c>:
/// <list type="bullet">
///   <item><c>ado-stream-utf8-surrogates-copyto-accdb</c> (<c>7e1c0f599a.a1</c>): UTF-8 counted <c>ReadText(n)</c>
///     with 4-byte surrogate-pair split + <c>0x80070057</c>, lone surrogate <c>WriteText</c> -&gt; <c>U+FFFD</c>,
///     mid-stream overwrite + <c>SetEOS</c>, BOM-only UTF-8, <c>SkipLine</c>, mixed-charset &amp; self-<c>CopyTo</c>,
///     and closed/mode errors.</item>
///   <item><c>ado-record-and-mspersist-edges-accdb</c> (<c>0aa3112f59.a1</c>): <c>ADODB.Record</c> initial state/mode/source
///     and error HRESULTs (<c>0x800A0E78</c>, <c>0x80040E19</c>, <c>0x800A0CB3</c>); multi-table <c>INNER JOIN</c>
///     and pending update-to-<c>Null</c> <c>Save(adPersistADTG=0 / adPersistXML=1)</c> byte-exact SHA-256 + reload;
///     truncated ADTG <c>0x80004005</c>.</item>
///   <item><c>adox-live-append-and-openschema-restrictions-accdb</c> (<c>86a16034a8.a1</c>): live <c>Columns.Append</c>
///     (nullable/required + pre-append <c>Default</c> <c>0x80040E21</c>), <c>Indexes.Append/Delete</c>,
///     <c>Keys.Append/Delete</c> (PK + FK), <c>Views.Append/Delete</c>, <c>Procedures.Append/Delete</c>,
///     in-use <c>Tables.Delete</c> <c>0x80040E40</c>, and <c>OpenSchema</c> <c>VT_ARRAY|VT_VARIANT</c> restrictions
///     + error matrix.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave211AdoStreamPersistAdoxTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    // Exact sealed artifact SHA-256 hashes from evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1).
    private const string ExpectedJoinAdtgSha256 = "69cc381ab242dc4537362855150982bd6e277b6a8e177752ccceb38c60d7d178";
    private const string ExpectedJoinXmlSha256 = "f13d133caa63b6c340a973a3287c19e7bc06802e049b838b55f840976794ef9b";
    private const string ExpectedUpdNullAdtgSha256 = "57bde0088f3c4bb6c0ab65cbe5ee1b230ceadba2af2a3e028ea3e39a4d81387e";
    private const string ExpectedUpdNullXmlSha256 = "9e968f982551624f75d9f652aabe28830440b0c339ebd9b45ac18e9e2673c590";

    private readonly List<nint> _adoxHeld = [];

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxCatalogObject>(ptr);
    }

    private AdoxTableObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxTableObject>(ptr);
    }

    private AdoxColumnObject CreateAdoxColumn()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxColumnObject>(ptr);
    }

    private AdoxIndexObject CreateAdoxIndex()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxIndexObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxIndexObject>(ptr);
    }

    private AdoxKeyObject CreateAdoxKey()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxKeyObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoxKeyObject>(ptr);
    }

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoStreamObject>(ptr);
    }

    private AdoRecordObject CreateAdoRecord()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        _adoxHeld.Add(ptr);
        return ComObject.Recover<AdoRecordObject>(ptr);
    }

    public override void Dispose()
    {
        for (int i = _adoxHeld.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_adoxHeld[i]);
        }
        _adoxHeld.Clear();
        base.Dispose();
    }

    private static byte[] ExtractSafeArrayBytes(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
            nint psa = v.Pointer;
            Assert.NotEqual(0, psa);
            (int _, int len) = SafeArrays.Shape(psa)[0];
            byte[] bytes = new byte[len];
            Assert.Equal(0, SafeArrayAccessData(psa, out nint data));
            try
            {
                new ReadOnlySpan<byte>((void*)data, len).CopyTo(bytes);
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
            return bytes;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static OwnedVariant BuildVariantArray(params object?[] items)
    {
        nint psa = SafeArrays.Create(VarType.Variant, (0, items.Length));
        Assert.Equal(0, SafeArrayAccessData(psa, out nint data));
        try
        {
            var cells = (NativeVariant*)data;
            for (int i = 0; i < items.Length; i++)
            {
                object? item = items[i];
                if (item is null)
                {
                    cells[i] = default;
                }
                else if (item is string s)
                {
                    cells[i] = new NativeVariant
                    {
                        Vt = (ushort)VarType.Bstr,
                        Pointer = Bstrs.FromUnits(s.Length, s, static (d, src) => src.AsSpan().CopyTo(d)),
                    };
                }
                else if (item is int iv)
                {
                    cells[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = iv };
                }
                else
                {
                    throw new NotSupportedException($"Unsupported restriction element: {item.GetType()}");
                }
            }
        }
        finally
        {
            _ = SafeArrayUnaccessData(psa);
        }
        return OwnedVariant.TakeArray(psa, VarType.Variant);
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(nint psa, out nint data);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(nint psa);

    private static CallResult InvokeOpenSchema(AdoConnectionObject cn, int schemaId, OwnedVariant restrictions)
    {
        MemberDecl openSchema = cn.Declaration.Member("OpenSchema", InvokeKind.Method);
        NativeVariant idCell = new() { Vt = (ushort)VarType.I4, Int64 = schemaId };
        NativeVariant missingCell = new() { Vt = (ushort)VarType.Error, Int64 = unchecked((int)0x80020004) };
        return cn.Run(openSchema, [(nint)(&idCell), (nint)restrictions.Pointer, (nint)(&missingCell)]);
    }

    private List<string> ReadColumnValues(AdoRecordsetObject rs, string columnName)
    {
        var values = new List<string>();
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject fld = Item(flds, columnName);
            values.Add(TextValue(Ok(Get(fld, "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        return values;
    }

    [Fact]
    public void AdoStream_replays_7e1c0f599a_utf8_surrogates_overwrite_skipline_copyto_and_errors()
    {
        // 1. UTF-8 counted ReadText(1) across 1B/2B/3B/4B chars + split surrogate -> 0x80070057.
        AdoStreamObject st1 = CreateAdoStream();
        Ok(Put(st1, "Type", 2));
        Ok(Put(st1, "Charset", "utf-8"));
        Ok(Method(st1, "Open"));
        Ok(Method(st1, "WriteText", "A\u00E9\u4E2D\uD83D\uDE00Z", 0));
        Assert.Equal(14, Int32Value(Ok(Get(st1, "Size"))));
        Ok(Put(st1, "Position", 0));
        Assert.Equal("A", TextValue(Ok(Method(st1, "ReadText", 1))));
        Assert.Equal(4, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal("\u00E9", TextValue(Ok(Method(st1, "ReadText", 1))));
        Assert.Equal(6, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal("\u4E2D", TextValue(Ok(Method(st1, "ReadText", 1))));
        Assert.Equal(9, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal("\uD83D", TextValue(Ok(Method(st1, "ReadText", 1))));
        Assert.Equal(12, Int32Value(Ok(Get(st1, "Position"))));
        Failure orphanFail = Fail(Method(st1, "ReadText", 1));
        Assert.Equal(unchecked((int)0x80070057), orphanFail.Scode);
        Assert.Equal(14, Int32Value(Ok(Get(st1, "Position"))));
        Assert.True(BoolValue(Ok(Get(st1, "EOS"))));

        // Counted ReadText(2) across the same UTF-8 stream.
        Ok(Put(st1, "Position", 0));
        Assert.Equal("A\u00E9", TextValue(Ok(Method(st1, "ReadText", 2))));
        Assert.Equal(6, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal("\u4E2D\uD83D", TextValue(Ok(Method(st1, "ReadText", 2))));
        Assert.Equal(12, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal(unchecked((int)0x80070057), Fail(Method(st1, "ReadText", 2)).Scode);
        Assert.Equal(14, Int32Value(Ok(Get(st1, "Position"))));
        Ok(Method(st1, "Close"));

        // 2. Lone surrogate WriteText in UTF-8 -> U+FFFD (EF BF BD), in Unicode -> raw 00 D8.
        AdoStreamObject stSurU8 = CreateAdoStream();
        Ok(Put(stSurU8, "Type", 2));
        Ok(Put(stSurU8, "Charset", "utf-8"));
        Ok(Method(stSurU8, "Open"));
        Ok(Method(stSurU8, "WriteText", "A\uD800B", 0));
        Assert.Equal(8, Int32Value(Ok(Get(stSurU8, "Size"))));
        Ok(Put(stSurU8, "Position", 0));
        Ok(Put(stSurU8, "Type", 1));
        Assert.Equal([0xEF, 0xBB, 0xBF, 0x41, 0xEF, 0xBF, 0xBD, 0x42], ExtractSafeArrayBytes(Method(stSurU8, "Read", -1)));
        Ok(Method(stSurU8, "Close"));

        AdoStreamObject stSurU16 = CreateAdoStream();
        Ok(Put(stSurU16, "Type", 2));
        Ok(Put(stSurU16, "Charset", "unicode"));
        Ok(Method(stSurU16, "Open"));
        Ok(Method(stSurU16, "WriteText", "A\uD800B", 0));
        Assert.Equal(8, Int32Value(Ok(Get(stSurU16, "Size"))));
        Ok(Put(stSurU16, "Position", 0));
        Ok(Put(stSurU16, "Type", 1));
        Assert.Equal([0xFF, 0xFE, 0x41, 0x00, 0x00, 0xD8, 0x42, 0x00], ExtractSafeArrayBytes(Method(stSurU16, "Read", -1)));
        Ok(Method(stSurU16, "Close"));

        // 3. Mid-stream WriteText overwrite (past BOM) + SetEOS; overwrite at Position=0 stays refused by name.
        AdoStreamObject stOv = CreateAdoStream();
        Ok(Put(stOv, "Type", 2));
        Ok(Put(stOv, "Charset", "utf-8"));
        Ok(Method(stOv, "Open"));
        Ok(Method(stOv, "WriteText", "ABCDEF", 0));
        Ok(Put(stOv, "Position", 5)); // BOM(3) + "AB"(2)
        Ok(Method(stOv, "WriteText", "XY", 0));
        Assert.Equal(9, Int32Value(Ok(Get(stOv, "Size"))));
        Ok(Put(stOv, "Position", 0));
        Assert.Equal("ABXYEF", TextValue(Ok(Method(stOv, "ReadText", -1))));
        Ok(Put(stOv, "Position", 7)); // BOM(3) + "ABXY"(4)
        Ok(Method(stOv, "SetEOS"));
        Assert.Equal(7, Int32Value(Ok(Get(stOv, "Size"))));
        Ok(Put(stOv, "Position", 0));
        Assert.Equal("ABXY", TextValue(Ok(Method(stOv, "ReadText", -1))));
        Ok(Put(stOv, "Position", 0));
        Assert.StartsWith("NotModelled.AdoStreamWriteTextOverwrite", Fail(Method(stOv, "WriteText", "Z", 0)).Description, StringComparison.Ordinal);
        Ok(Method(stOv, "Close"));

        // 4. BOM-only UTF-8 stream.
        AdoStreamObject stBom = CreateAdoStream();
        Ok(Put(stBom, "Type", 1));
        Ok(Method(stBom, "Open"));
        Ok(Method(stBom, "Write", new byte[] { 0xEF, 0xBB, 0xBF }));
        Ok(Put(stBom, "Position", 0));
        Ok(Put(stBom, "Type", 2));
        Ok(Put(stBom, "Charset", "utf-8"));
        Assert.Equal(3, Int32Value(Ok(Get(stBom, "Size"))));
        Assert.False(BoolValue(Ok(Get(stBom, "EOS"))));
        Assert.Equal("", TextValue(Ok(Method(stBom, "ReadText", -1))));
        Assert.Equal(3, Int32Value(Ok(Get(stBom, "Position"))));
        Assert.True(BoolValue(Ok(Get(stBom, "EOS"))));
        Ok(Method(stBom, "Close"));

        // 5. Non-EOS SkipLine.
        AdoStreamObject stSkip = CreateAdoStream();
        Ok(Put(stSkip, "Type", 2));
        Ok(Put(stSkip, "Charset", "utf-8"));
        Ok(Method(stSkip, "Open"));
        Ok(Method(stSkip, "WriteText", "L1\r\nL2\r\nL3", 0));
        Ok(Put(stSkip, "Position", 0));
        Ok(Method(stSkip, "SkipLine"));
        Assert.Equal("L2", TextValue(Ok(Method(stSkip, "ReadText", -2))));
        Ok(Method(stSkip, "SkipLine"));
        Assert.True(BoolValue(Ok(Get(stSkip, "EOS"))));
        Ok(Method(stSkip, "Close"));

        // 6. Mixed-charset CopyTo (utf-8 -> unicode and unicode -> utf-8, counted & all).
        AdoStreamObject stUtf8 = CreateAdoStream();
        Ok(Put(stUtf8, "Type", 2));
        Ok(Put(stUtf8, "Charset", "utf-8"));
        Ok(Method(stUtf8, "Open"));
        Ok(Method(stUtf8, "WriteText", "A\u00E9\u4E2D", 0));
        Ok(Put(stUtf8, "Position", 0));

        AdoStreamObject stUni = CreateAdoStream();
        Ok(Put(stUni, "Type", 2));
        Ok(Put(stUni, "Charset", "unicode"));
        Ok(Method(stUni, "Open"));
        Ok(Method(stUtf8, "CopyTo", stUni, 2));
        Ok(Put(stUni, "Position", 0));
        Assert.Equal("A\u00E9", TextValue(Ok(Method(stUni, "ReadText", -1))));
        Ok(Method(stUtf8, "CopyTo", stUni, -1));
        Ok(Put(stUni, "Position", 0));
        Assert.Equal("A\u00E9\u4E2D", TextValue(Ok(Method(stUni, "ReadText", -1))));

        AdoStreamObject stBack = CreateAdoStream();
        Ok(Put(stBack, "Type", 2));
        Ok(Put(stBack, "Charset", "utf-8"));
        Ok(Method(stBack, "Open"));
        Ok(Put(stUni, "Position", 0));
        Ok(Method(stUni, "CopyTo", stBack, -1));
        Ok(Put(stBack, "Position", 0));
        Assert.Equal("A\u00E9\u4E2D", TextValue(Ok(Method(stBack, "ReadText", -1))));

        // 7. Self-CopyTo on Unicode text stream is a no-op leaving Size/Position/content untouched (7e1c0f599a.a1 seq 209-225).
        Ok(Put(stUni, "Position", 4));
        int sizeBefore = Int32Value(Ok(Get(stUni, "Size")));
        Ok(Method(stUni, "CopyTo", stUni, -1));
        Assert.Equal(sizeBefore, Int32Value(Ok(Get(stUni, "Size"))));
        Assert.Equal(4, Int32Value(Ok(Get(stUni, "Position"))));
        Ok(Method(stUtf8, "Close"));
        Ok(Method(stUni, "Close"));
        Ok(Method(stBack, "Close"));

        // 8. Closed & Mode errors (0x800A0E78, 0x80030005, SetEOS at EOS succeeds on adModeRead, 0x800A0C93).
        AdoStreamObject stErr = CreateAdoStream();
        Assert.Equal(unchecked((int)0x800A0E78), Fail(Method(stErr, "ReadText", -1)).Scode);
        Ok(Put(stErr, "Type", 2));
        Ok(Put(stErr, "Charset", "utf-8"));
        Ok(Put(stErr, "Mode", 1)); // adModeRead
        Ok(Method(stErr, "Open"));
        Assert.Equal(unchecked((int)0x80030005), Fail(Method(stErr, "WriteText", "x", 0)).Scode);
        Ok(Method(stErr, "SetEOS")); // at EOS on adModeRead succeeds (7e1c0f599a.a1 seq 199)
        Ok(Method(stErr, "Close"));

        AdoStreamObject stWr = CreateAdoStream();
        Ok(Put(stWr, "Type", 2));
        Ok(Put(stWr, "Charset", "utf-8"));
        Ok(Put(stWr, "Mode", 2)); // adModeWrite
        Ok(Method(stWr, "Open"));
        Assert.Equal(unchecked((int)0x800A0C93), Fail(Method(stWr, "ReadText", -1)).Scode);
        Ok(Method(stWr, "Close"));
    }

    [Fact]
    public void AdoRecord_and_MsPersist_replay_0aa3112f59_join_update_to_null_and_truncated_adtg()
    {
        string dbPath = TempPath(".accdb");
        string joinAdtg = TempPath(".adtg");
        string joinXml = TempPath(".xml");
        string updNullAdtg = TempPath(".adtg");
        string updNullXml = TempPath(".xml");
        string truncAdtg = TempPath(".adtg");

        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE P (PID LONG CONSTRAINT PK_P PRIMARY KEY, PName TEXT(30))", DbFailOnError));
        Ok(Method(seed, "Execute", "CREATE TABLE C (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG, MemoTxt TEXT(30), Amount LONG)", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO P VALUES (1, 'Alpha')", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO P VALUES (2, 'Beta')", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO C VALUES (10, 1, 'first', 100)", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO C VALUES (20, 1, 'second', 200)", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO C VALUES (30, 2, 'third', 300)", DbFailOnError));
        Ok(Method(seed, "Close"));

        // 1. ADODB.Record initial State/Mode/Source + errors (0x800A0E78, 0x80040E19, 0x800A0CB3).
        AdoRecordObject rec = CreateAdoRecord();
        Assert.Equal(0, Int32Value(Ok(Get(rec, "State"))));
        Assert.Equal(0, Int32Value(Ok(Get(rec, "Mode"))));
        Assert.Equal("", TextValue(Ok(Get(rec, "Source"))));
        Assert.Equal(unchecked((int)0x800A0E78), Fail(Get(rec, "RecordType")).Scode);

        string missingUrl = TempPath(".nonexistent");
        Failure notFound = Fail(Method(rec, "Open", missingUrl));
        Assert.Equal(unchecked((int)0x80040E19), notFound.Scode);
        Assert.True(notFound.NullExcepSource);
        Assert.True(notFound.PublishesErrorInfo);

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        // Open(openAceRecordset) fails 0x800A0CB3 and sets Mode=1 (0aa3112f59.a1 seq 33-35).
        AdoRecordsetObject rsP = CreateAdoRecordset();
        Ok(Put(rsP, "CursorLocation", 3));
        Ok(Method(rsP, "Open", "SELECT PID, PName FROM P ORDER BY PID", cn, 3, 4, 1));
        Assert.Equal(unchecked((int)0x800A0CB3), Fail(Method(rec, "Open", rsP)).Scode);
        Assert.Equal(1, Int32Value(Ok(Get(rec, "Mode"))));
        Ok(Method(rsP, "Close"));

        // 2. Multi-table INNER JOIN Save(adPersistADTG=0) & Save(adPersistXML=1) -> exact byte length & SHA-256!
        AdoRecordsetObject rsJoin = CreateAdoRecordset();
        Ok(Put(rsJoin, "CursorLocation", 3));
        Ok(Method(rsJoin, "Open", "SELECT P.PID, P.PName, C.CID, C.MemoTxt, C.Amount FROM P INNER JOIN C ON P.PID = C.PID ORDER BY C.CID", cn, 3, 4, 1));
        Ok(Method(rsJoin, "Save", joinAdtg, 0));
        Ok(Method(rsJoin, "Save", joinXml, 1));
        Ok(Method(rsJoin, "Close"));

        byte[] joinAdtgBytes = File.ReadAllBytes(joinAdtg);
        Assert.Equal(715, joinAdtgBytes.Length);
        Assert.Equal(ExpectedJoinAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(joinAdtgBytes)));

        byte[] joinXmlBytes = File.ReadAllBytes(joinXml);
        Assert.Equal(1877, joinXmlBytes.Length);
        Assert.Equal(ExpectedJoinXmlSha256, Convert.ToHexStringLower(SHA256.HashData(joinXmlBytes)));

        foreach (string p in new[] { joinAdtg, joinXml })
        {
            AdoRecordsetObject r = CreateAdoRecordset();
            Ok(Method(r, "Open", p, Missing(), 3, 4, 256));
            Assert.Equal(3, Int32Value(Ok(Get(r, "RecordCount"))));
            DispatchObject fl = Recover<DispatchObject>(Ok(Get(r, "Fields")));
            Assert.Equal(5, Int32Value(Ok(Get(fl, "Count"))));
            Assert.Equal(1, Int32Value(Ok(Get(Item(fl, "PID"), "Value"))));
            Assert.Equal("Alpha", TextValue(Ok(Get(Item(fl, "PName"), "Value"))));
            Assert.Equal(10, Int32Value(Ok(Get(Item(fl, "CID"), "Value"))));
            Assert.Equal("first", TextValue(Ok(Get(Item(fl, "MemoTxt"), "Value"))));
            Assert.Equal(100, Int32Value(Ok(Get(Item(fl, "Amount"), "Value"))));
            Ok(Method(r, "MoveNext"));
            Assert.Equal(20, Int32Value(Ok(Get(Item(fl, "CID"), "Value"))));
            Ok(Method(r, "MoveNext"));
            Assert.Equal(30, Int32Value(Ok(Get(Item(fl, "CID"), "Value"))));
            Assert.Equal("Beta", TextValue(Ok(Get(Item(fl, "PName"), "Value"))));
            Ok(Method(r, "Close"));
        }

        // 3. Client-batch (3,3,4) pending update-to-Null Save(0/1) -> exact byte length & SHA-256 + reload!
        AdoRecordsetObject rsUn = CreateAdoRecordset();
        Ok(Put(rsUn, "CursorLocation", 3));
        Ok(Method(rsUn, "Open", "SELECT CID, PID, MemoTxt, Amount FROM C ORDER BY CID", cn, 3, 4, 1));
        DispatchObject unFl = Recover<DispatchObject>(Ok(Get(rsUn, "Fields")));
        Ok(Put(Item(unFl, "MemoTxt"), "Value", DbNull()));
        Ok(Put(Item(unFl, "Amount"), "Value", DbNull()));
        Ok(Method(rsUn, "Update"));
        Ok(Method(rsUn, "Save", updNullAdtg, 0));
        Ok(Method(rsUn, "Save", updNullXml, 1));
        Ok(Method(rsUn, "Close"));

        byte[] updNullAdtgBytes = File.ReadAllBytes(updNullAdtg);
        Assert.Equal(604, updNullAdtgBytes.Length);
        Assert.Equal(ExpectedUpdNullAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(updNullAdtgBytes)));

        byte[] updNullXmlBytes = File.ReadAllBytes(updNullXml);
        Assert.Equal(1696, updNullXmlBytes.Length);
        Assert.Equal(ExpectedUpdNullXmlSha256, Convert.ToHexStringLower(SHA256.HashData(updNullXmlBytes)));

        foreach (string p in new[] { updNullAdtg, updNullXml })
        {
            AdoRecordsetObject r = CreateAdoRecordset();
            Ok(Method(r, "Open", p, Missing(), 3, 4, 256));
            Assert.Equal(3, Int32Value(Ok(Get(r, "RecordCount"))));
            Assert.Equal(2, Int32Value(Ok(Get(r, "Status"))));
            DispatchObject fl = Recover<DispatchObject>(Ok(Get(r, "Fields")));
            Assert.True(IsNullValue(Ok(Get(Item(fl, "MemoTxt"), "Value"))));
            Assert.True(IsNullValue(Ok(Get(Item(fl, "Amount"), "Value"))));
            Assert.Equal("first", TextValue(Ok(Get(Item(fl, "MemoTxt"), "OriginalValue"))));
            Assert.Equal(100, Int32Value(Ok(Get(Item(fl, "Amount"), "OriginalValue"))));
            Assert.Equal("first", TextValue(Ok(Get(Item(fl, "MemoTxt"), "UnderlyingValue"))));
            Assert.Equal(100, Int32Value(Ok(Get(Item(fl, "Amount"), "UnderlyingValue"))));
            Ok(Put(r, "Filter", 2)); // adFilterAffectedRecords -> 0 (0aa3112f59.a1 seq 208, 286)
            Assert.Equal(0, Int32Value(Ok(Get(r, "RecordCount"))));
            Ok(Put(r, "Filter", 1)); // adFilterPendingRecords -> 1
            Assert.Equal(1, Int32Value(Ok(Get(r, "RecordCount"))));
            Ok(Method(r, "Close"));
        }

        // 4. Truncated ADTG fails 0x80004005 with InvalidAdtgStreamMessage (0aa3112f59.a1 seq 306).
        File.WriteAllBytes(truncAdtg, joinAdtgBytes[..24]);
        AdoRecordsetObject rsTrunc = CreateAdoRecordset();
        Failure truncFail = Fail(Method(rsTrunc, "Open", truncAdtg, Missing(), 3, 1, 256));
        Assert.Equal(unchecked((int)0x80004005), truncFail.Scode);
        Assert.Equal(AdoPersistence.InvalidAdtgStreamMessage, truncFail.Description);

        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Adox_live_append_delete_and_OpenSchema_restrictions_replay_86a16034a8()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE ParentT (PID LONG CONSTRAINT PK_ParentT PRIMARY KEY, PCode TEXT(10))", DbFailOnError));
        Ok(Method(seed, "Execute", "CREATE TABLE ChildT (CID LONG CONSTRAINT PK_ChildT PRIMARY KEY, PID LONG, Label TEXT(20))", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO ParentT VALUES (1, 'P1')", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO ParentT VALUES (2, 'P2')", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO ChildT VALUES (10, 1, 'L1')", DbFailOnError));
        Ok(Method(seed, "Execute", "INSERT INTO ChildT VALUES (20, 2, 'L2')", DbFailOnError));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        DispatchObject cnErrors = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject tbls = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        DispatchObject tChild = Item(tbls, "ChildT");
        DispatchObject cCols = Recover<DispatchObject>(Ok(Get(tChild, "Columns")));

        // 1. Live Columns.Append: nullable Long + required Text(15) on populated ChildT.
        AdoxColumnObject colNull = CreateAdoxColumn();
        Ok(Put(colNull, "Name", "ColNull"));
        Ok(Put(colNull, "Type", 3));
        Ok(Put(colNull, "Attributes", 2));
        Ok(Method(cCols, "Append", colNull));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        AdoxColumnObject colReq = CreateAdoxColumn();
        Ok(Put(colReq, "Name", "ColReq"));
        Ok(Put(colReq, "Type", 202));
        Ok(Put(colReq, "DefinedSize", 15));
        Ok(Put(colReq, "Attributes", 0));
        Ok(Method(cCols, "Append", colReq));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        // Pre-append Default property fails 0x80040E21 and populates Connection.Errors (86a16034a8.a1 seq 58-69).
        AdoxColumnObject colDef = CreateAdoxColumn();
        Ok(Put(colDef, "Name", "ColDef"));
        Ok(Put(colDef, "Type", 3));
        Ok(Put(colDef, "Attributes", 2));
        Ok(PutRef(colDef, "ParentCatalog", cat));
        DispatchObject cdProps = Recover<DispatchObject>(Ok(Get(colDef, "Properties")));
        Ok(Put(Item(cdProps, "Default"), "Value", "42"));
        Failure defFail = Fail(Method(cCols, "Append", colDef));
        Assert.Equal(unchecked((int)0x80040E21), defFail.Scode);
        Assert.Equal(5000000, defFail.HelpContext);
        Assert.Equal(1, Int32Value(Ok(Get(cnErrors, "Count"))));
        DispatchObject err0 = Item(cnErrors, 0);
        Assert.Equal(unchecked((int)0x80040E21), Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal(0, Int32Value(Ok(Get(err0, "NativeError"))));
        Assert.Equal("", TextValue(Ok(Get(err0, "SQLState"))));

        // 2. Live Indexes.Append / enumerate / Delete / Append.
        DispatchObject cIxs = Recover<DispatchObject>(Ok(Get(tChild, "Indexes")));
        AdoxIndexObject ix1 = CreateAdoxIndex();
        Ok(Put(ix1, "Name", "IX_Label"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ix1, "Columns"))), "Append", "Label"));
        Ok(Method(cIxs, "Append", ix1));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));
        Assert.Equal(2, Int32Value(Ok(Get(cIxs, "Count"))));
        DispatchObject ixIt0 = Item(cIxs, 0);
        Assert.Equal("PK_ChildT", TextValue(Ok(Get(ixIt0, "Name"))));
        Assert.True(BoolValue(Ok(Get(ixIt0, "PrimaryKey"))));
        Assert.True(BoolValue(Ok(Get(ixIt0, "Unique"))));
        Assert.Equal(1, Int32Value(Ok(Get(ixIt0, "IndexNulls"))));
        DispatchObject ixIt1 = Item(cIxs, 1);
        Assert.Equal("IX_Label", TextValue(Ok(Get(ixIt1, "Name"))));
        Assert.False(BoolValue(Ok(Get(ixIt1, "PrimaryKey"))));
        Assert.False(BoolValue(Ok(Get(ixIt1, "Unique"))));
        Assert.Equal(1, Int32Value(Ok(Get(ixIt1, "IndexNulls"))));

        Ok(Method(cIxs, "Delete", "IX_Label"));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        AdoxIndexObject ix2 = CreateAdoxIndex();
        Ok(Put(ix2, "Name", "IX_Label2"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ix2, "Columns"))), "Append", "Label"));
        Ok(Method(cIxs, "Append", ix2));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        // 3. Tables.Append(Child2) + live Keys.Append (PK + FK) + Keys.Delete (FK) + ChildT live FK.
        AdoxTableObject tNew = CreateAdoxTable();
        Ok(Put(tNew, "Name", "Child2"));
        DispatchObject tNewCols = Recover<DispatchObject>(Ok(Get(tNew, "Columns")));
        Ok(Method(tNewCols, "Append", "K1", 3));
        Ok(Method(tNewCols, "Append", "PID", 3));
        Ok(Method(tbls, "Append", tNew));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        DispatchObject tChild2 = Item(tbls, "Child2");
        DispatchObject c2Keys = Recover<DispatchObject>(Ok(Get(tChild2, "Keys")));
        AdoxKeyObject kPk = CreateAdoxKey();
        Ok(Put(kPk, "Name", "PK_Child2"));
        Ok(Put(kPk, "Type", 1));
        Ok(Method(Recover<DispatchObject>(Ok(Get(kPk, "Columns"))), "Append", "K1"));
        Ok(Method(c2Keys, "Append", kPk));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        AdoxKeyObject kFk = CreateAdoxKey();
        Ok(Put(kFk, "Name", "FK_Child2_Parent"));
        Ok(Put(kFk, "Type", 2));
        Ok(Put(kFk, "RelatedTable", "ParentT"));
        DispatchObject kFkCols = Recover<DispatchObject>(Ok(Get(kFk, "Columns")));
        Ok(Method(kFkCols, "Append", "PID"));
        Ok(Put(Item(kFkCols, "PID"), "RelatedColumn", "PID"));
        Ok(Method(c2Keys, "Append", kFk));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));
        Assert.Equal(2, Int32Value(Ok(Get(c2Keys, "Count"))));
        Assert.Equal("PK_Child2", TextValue(Ok(Get(Item(c2Keys, 0), "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(c2Keys, 0), "Type"))));
        Assert.Equal("FK_Child2_Parent", TextValue(Ok(Get(Item(c2Keys, 1), "Name"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(c2Keys, 1), "Type"))));
        Assert.Equal("ParentT", TextValue(Ok(Get(Item(c2Keys, 1), "RelatedTable"))));

        // Add ChildT FK before deleting Child2's FK (SchemaWriter currently keeps sole-relation negative-Id reuse
        // as an open branch owned outside this track; adding ChildT's FK first exercises live FK append on both
        // empty Child2 and populated ChildT as well as live FK delete on Child2).
        DispatchObject cKeys = Recover<DispatchObject>(Ok(Get(tChild, "Keys")));
        AdoxKeyObject kFkC = CreateAdoxKey();
        Ok(Put(kFkC, "Name", "FK_ChildT_Parent"));
        Ok(Put(kFkC, "Type", 2));
        Ok(Put(kFkC, "RelatedTable", "ParentT"));
        DispatchObject kFkCCols = Recover<DispatchObject>(Ok(Get(kFkC, "Columns")));
        Ok(Method(kFkCCols, "Append", "PID"));
        Ok(Put(Item(kFkCCols, "PID"), "RelatedColumn", "PID"));
        Ok(Method(cKeys, "Append", kFkC));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        Ok(Method(c2Keys, "Delete", "FK_Child2_Parent"));
        Assert.Equal(1, Int32Value(Ok(Get(c2Keys, "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        // 4. Views.Append / Delete and Procedures.Append / Delete.
        DispatchObject views = Recover<DispatchObject>(Ok(Get(cat, "Views")));
        AdoCommandObject cmdV1 = CreateAdoCommand();
        Ok(Put(cmdV1, "CommandText", "SELECT PID, PCode FROM ParentT"));
        Ok(Method(views, "Append", "V_Temp", cmdV1));
        AdoCommandObject cmdV2 = CreateAdoCommand();
        Ok(Put(cmdV2, "CommandText", "SELECT PID, PCode FROM ParentT"));
        Ok(Method(views, "Append", "V_Keep", cmdV2));
        Assert.Equal(2, Int32Value(Ok(Get(views, "Count"))));
        Ok(Method(views, "Delete", "V_Temp"));
        Assert.Equal(1, Int32Value(Ok(Get(views, "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        DispatchObject procs = Recover<DispatchObject>(Ok(Get(cat, "Procedures")));
        AdoCommandObject cmdP1 = CreateAdoCommand();
        Ok(Put(cmdP1, "CommandText", "PARAMETERS pId LONG; SELECT PID, PCode FROM ParentT WHERE PID = [pId]"));
        Ok(Method(procs, "Append", "P_Temp", cmdP1));
        Assert.Equal(1, Int32Value(Ok(Get(procs, "Count"))));
        Ok(Method(procs, "Delete", "P_Temp"));
        Assert.Equal(0, Int32Value(Ok(Get(procs, "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        // 5. In-use Tables.Delete fails 0x80040E40 (ACE 3211) and sets Connection.Errors.
        AdoRecordsetObject rsHold = CreateAdoRecordset();
        Ok(Put(rsHold, "CursorLocation", 2));
        Ok(Method(rsHold, "Open", "ChildT", cn, 1, 3, 2));
        Failure inUse = Fail(Method(tbls, "Delete", "ChildT"));
        Assert.Equal(unchecked((int)0x80040E40), inUse.Scode);
        Assert.Equal(5003009, inUse.HelpContext);
        Assert.Equal(1, Int32Value(Ok(Get(cnErrors, "Count"))));
        DispatchObject inUseErr = Item(cnErrors, 0);
        Assert.Equal(-534316312, Int32Value(Ok(Get(inUseErr, "NativeError"))));
        Assert.Equal("3211", TextValue(Ok(Get(inUseErr, "SQLState"))));
        Ok(Method(rsHold, "Close"));

        // 6. OpenSchema VT_ARRAY|VT_VARIANT restrictions across schemas 20, 4, 12, 27, 28 (preserving cn.Errors).
        using (OwnedVariant r = BuildVariantArray(null, null, "ChildT", null))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 20, r)));
            Assert.Equal(["ChildT"], ReadColumnValues(s, "TABLE_NAME"));
            Ok(Method(s, "Close"));
            Assert.Equal(1, Int32Value(Ok(Get(cnErrors, "Count")))); // preserved across succeeding OpenSchema!
        }
        using (OwnedVariant r = BuildVariantArray(null, null, null, "TABLE"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 20, r)));
            Assert.Equal(["Child2", "ChildT", "ParentT"], ReadColumnValues(s, "TABLE_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, null, "VIEW"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 20, r)));
            Assert.Equal(["V_Keep"], ReadColumnValues(s, "TABLE_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ChildT", null))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 4, r)));
            Assert.Equal(["CID", "ColNull", "ColReq", "Label", "PID"], ReadColumnValues(s, "COLUMN_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ChildT", "ColReq"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 4, r)));
            Assert.False(BoolValue(Ok(Get(s, "EOF"))));
            DispatchObject f = Recover<DispatchObject>(Ok(Get(s, "Fields")));
            Assert.Equal("ColReq", TextValue(Ok(Get(Item(f, "COLUMN_NAME"), "Value"))));
            Assert.False(BoolValue(Ok(Get(Item(f, "IS_NULLABLE"), "Value"))));
            Assert.Equal(15.0, DoubleValue(Ok(Get(Item(f, "CHARACTER_MAXIMUM_LENGTH"), "Value"))));
            Ok(Method(s, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(s, "EOF"))));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, null, null, "ChildT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 12, r)));
            Assert.Equal(["PK_ChildT", "FK_ChildT_Parent", "IX_Label2"], ReadColumnValues(s, "INDEX_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "IX_Label2", null, "ChildT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 12, r)));
            Assert.False(BoolValue(Ok(Get(s, "EOF"))));
            DispatchObject f = Recover<DispatchObject>(Ok(Get(s, "Fields")));
            Assert.Equal("IX_Label2", TextValue(Ok(Get(Item(f, "INDEX_NAME"), "Value"))));
            Assert.Equal(1, Int32Value(Ok(Get(Item(f, "NULLS"), "Value"))));
            Ok(Method(s, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(s, "EOF"))));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ParentT", null, null, null))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 27, r)));
            Assert.Equal(["FK_ChildT_Parent"], ReadColumnValues(s, "FK_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, null, null, null, "ChildT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 27, r)));
            Assert.Equal(["FK_ChildT_Parent"], ReadColumnValues(s, "FK_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ParentT", null, null, "ChildT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 27, r)));
            Assert.Equal(["FK_ChildT_Parent"], ReadColumnValues(s, "FK_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ParentT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 28, r)));
            Assert.Equal(["PK_ParentT"], ReadColumnValues(s, "PK_NAME"));
            Ok(Method(s, "Close"));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, "ChildT"))
        {
            AdoRecordsetObject s = Recover<AdoRecordsetObject>(Ok(InvokeOpenSchema(cn, 28, r)));
            Assert.Equal(["PK_ChildT"], ReadColumnValues(s, "PK_NAME"));
            Ok(Method(s, "Close"));
        }

        // OpenSchema restriction errors (0x800A0CB3 too many / wrong type, 0x800A0BB9 unsupported schema) clear cn.Errors!
        using (OwnedVariant r = BuildVariantArray(null, null, null, null, null))
        {
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(InvokeOpenSchema(cn, 20, r)).Scode);
            Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));
        }
        using (OwnedVariant r = BuildVariantArray(null, null, 999, null))
        {
            Assert.Equal(unchecked((int)0x800A0CB3), Fail(InvokeOpenSchema(cn, 20, r)).Scode);
            Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));
        }
        using (OwnedVariant r = BuildVariantArray([null]))
        {
            Assert.Equal(unchecked((int)0x800A0BB9), Fail(InvokeOpenSchema(cn, 9999, r)).Scode);
            Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));
        }

        Ok(Method(cn, "Close"));

        // 7. Reopen via DAO read-only to verify persisted ChildT fields, indexes, relations, and rows.
        DBEngineObject eng2 = CreateDaoEngine();
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(eng2, "OpenDatabase", dbPath, false, true)));
        DispatchObject tdc2 = Item(Recover<DispatchObject>(Ok(Get(db2, "TableDefs"))), "ChildT");
        DispatchObject flds2 = Recover<DispatchObject>(Ok(Get(tdc2, "Fields")));
        Assert.Equal((short)5, Int16Value(Ok(Get(flds2, "Count"))));
        Assert.Equal("ColNull", TextValue(Ok(Get(Item(flds2, 3), "Name"))));
        Assert.False(BoolValue(Ok(Get(Item(flds2, 3), "Required"))));
        Assert.Equal("ColReq", TextValue(Ok(Get(Item(flds2, 4), "Name"))));
        Assert.True(BoolValue(Ok(Get(Item(flds2, 4), "Required"))));

        DispatchObject ixs2 = Recover<DispatchObject>(Ok(Get(tdc2, "Indexes")));
        Assert.Equal((short)3, Int16Value(Ok(Get(ixs2, "Count"))));
        Assert.Equal("FK_ChildT_Parent", TextValue(Ok(Get(Item(ixs2, 0), "Name"))));
        Assert.Equal("IX_Label2", TextValue(Ok(Get(Item(ixs2, 1), "Name"))));
        Assert.Equal("PK_ChildT", TextValue(Ok(Get(Item(ixs2, 2), "Name"))));

        DispatchObject rels2 = Recover<DispatchObject>(Ok(Get(db2, "Relations")));
        Assert.Equal((short)1, Int16Value(Ok(Get(rels2, "Count"))));
        Assert.Equal("FK_ChildT_Parent", TextValue(Ok(Get(Item(rels2, 0), "Name"))));

        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(db2, "OpenRecordset", "SELECT CID, PID, Label, ColNull, ColReq FROM ChildT ORDER BY CID", 4)));
        DispatchObject r2f = Recover<DispatchObject>(Ok(Get(rs2, "Fields")));
        Assert.Equal(10, Int32Value(Ok(Get(Item(r2f, 0), "Value"))));
        Assert.True(IsNullValue(Ok(Get(Item(r2f, 3), "Value"))));
        Assert.True(IsNullValue(Ok(Get(Item(r2f, 4), "Value"))));
        Ok(Method(rs2, "MoveNext"));
        Assert.Equal(20, Int32Value(Ok(Get(Item(r2f, 0), "Value"))));
        Assert.True(IsNullValue(Ok(Get(Item(r2f, 3), "Value"))));
        Assert.True(IsNullValue(Ok(Get(Item(r2f, 4), "Value"))));
        Ok(Method(rs2, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs2, "EOF"))));
        Ok(Method(rs2, "Close"));
        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void AdoxIndex_coclass_is_registered_as_Active_host_only_compatibility_class()
    {
        Assert.Equal(new Guid("0000061E-0000-0010-8000-00AA006D2EA4"), ActivationProfile.CompatibilityIndex.Clsid);
        Assert.Equal("ADOX.Index", ActivationProfile.CompatibilityIndex.ProgId);
        Assert.Equal(ActivationRole.Compatibility, ActivationProfile.CompatibilityIndex.Role);
        Assert.Contains(ActivationProfile.CompatibilityIndex, ActivationProfile.Classes);
    }
}
