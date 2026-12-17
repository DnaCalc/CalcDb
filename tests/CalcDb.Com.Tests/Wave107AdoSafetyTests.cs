using System.Reflection;
using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoOpenSession = CalcDb.Com.Ado.AdoOpenSession;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 107 Track 2 regression tests for Cluster A (BUG-CRB-020: I-12, I-13, II-12, W-09, R-ADO-1)
/// and Cluster B (BUG-CRB-040: W-09/edit-client-batch, R-ADO-1 ADO-BATCH/ADO-BATCH-SCOPE/ADO-BOOK/ADO-EVENT, II-12 §§15–25).
/// </summary>
public sealed unsafe class Wave107AdoSafetyTests : ComManagedTestBase
{
    private static readonly Guid IidConnectionEvents = new("00001400-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordsetEvents = new("00001266-0000-0010-8000-00AA006D2EA4");
    private static readonly int[] ExpectedExactNumericOrder = [1, 2, 4, 0, 3];
    private static readonly string[] IllegalXmlStrings = ["a\u0000b", "a\u0001b", "a\u000Bb", "a\u001Fb", "a\uD800b", "a\uDC00b", "a\uFFFEb"];
    private static readonly (string, int, int?, int?)[] ExpectedRequeryOkTimeline =
    [
        ("rs", 15, 7, null),
        ("rs", 16, 7, null),
        ("rs", 14, 9, null),
        ("cn", 4, null, null),
        ("rs", 15, 10, null),
        ("rs", 16, 10, null),
        ("cn", 5, null, 1),
    ];
    private static readonly (string, int, int?, int?)[] ExpectedRequeryFailTimeline =
    [
        ("rs", 15, 7, null),
        ("rs", 16, 7, null),
        ("rs", 14, 9, null),
        ("cn", 4, null, null),
        ("cn", 5, null, 2),
    ];

    private static nint Alloc1DBytes(byte[] bytes, int lowerBound)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (lowerBound, bytes.Length));
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, lowerBound), bytes.Length));
        }
        return psa;
    }

    private static nint Alloc2DBytes(int rows, int cols)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, rows), (0, cols));
        byte v = 1;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                *(byte*)SafeArrays.ElementPointer(psa, r, c) = v++;
            }
        }
        return psa;
    }

    private static AdoFieldDescriptor MakeCol(string name, int adoType = 3, int definedSize = 4) =>
        new(name, adoType, definedSize, 0, 0, 0x20, false, null, -1);

    private static int? ArgInt32(RecordedArg arg) => arg.Value is int i ? i : null;

    private static nint* Vtable(nint unk) => *(nint**)unk;

    private static (nint Cp, uint Cookie) AdviseManaged(ComObject source, Guid eventIid, RecordingEventSink sink)
    {
        nint cpc;
        Assert.Equal(HResults.S_OK, source.QueryInterface(ComIids.IConnectionPointContainer, &cpc));
        try
        {
            nint cp;
            Guid iid = eventIid;
            var findCp = (delegate* unmanaged<nint, Guid*, nint*, int>)Vtable(cpc)[4];
            Assert.Equal(HResults.S_OK, findCp(cpc, &iid, &cp));
            uint cookie;
            var advise = (delegate* unmanaged<nint, nint, uint*, int>)Vtable(cp)[5];
            Assert.Equal(HResults.S_OK, advise(cp, sink.Pointer, &cookie));
            return (cp, cookie);
        }
        finally
        {
            var release = (delegate* unmanaged<nint, uint>)Vtable(cpc)[2];
            release(cpc);
        }
    }

    private static void UnadviseManaged(nint cp, uint cookie)
    {
        var unadvise = (delegate* unmanaged<nint, uint, int>)Vtable(cp)[6];
        Assert.Equal(HResults.S_OK, unadvise(cp, cookie));
        var release = (delegate* unmanaged<nint, uint>)Vtable(cp)[2];
        release(cp);
    }

    private string CreateThreeRowDb(string fileName)
    {
        string dbPath = TempPath(fileName);
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(40))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'A')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (2, 'B')", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (3, 'C')", DbVersion120));
        Ok(Method(seed, "Close"));
        return dbPath;
    }

    // -------------------------------------------------------------------------
    // Deliverable 1 (BUG-CRB-020): AdoSortSpec.SortIndices & SortClientRows
    // cross-row sort-family validation and NaN strict-weak-ordering safety
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb020_SortIndices_and_SortClientRows_refuse_mixed_incompatible_VarTypes_without_IntroSort_ArgumentException()
    {
        AdoFieldDescriptor[] cols = [MakeCol("K")];
        AdoSortSpec? spec = AdoSortSpec.Parse("K ASC", cols, out AdoError? adoErr, out Failure? parseErr);
        Assert.NotNull(spec);
        Assert.Null(adoErr);
        Assert.Null(parseErr);

        // 24 rows (> 16 IntroSort threshold) mixing VT_I4 and VT_BSTR in the same sort key column
        var memRowsIntStr = new List<MemoryCell[]>(24);
        var clientRowsIntStr = new List<ClientRow>(24);
        var indices = new List<int>(24);
        try
        {
            for (int i = 0; i < 24; i++)
            {
                indices.Add(i);
                OwnedVariant v1 = (i % 2 == 0) ? OwnedVariant.FromInt32(24 - i) : OwnedVariant.FromText($"s{i:D2}");
                memRowsIntStr.Add([new MemoryCell(v1, null)]);

                OwnedVariant cv = (i % 2 == 0) ? OwnedVariant.FromInt32(24 - i) : OwnedVariant.FromText($"s{i:D2}");
                clientRowsIntStr.Add(new ClientRow(i + 1, null, [cv], [cv.CopyPreservingReference()], [cv.CopyPreservingReference()], ClientRowState.Clean, 0));
            }

            List<int> snapshotIndices = [.. indices];
            bool okMem = spec!.SortIndices(indices, memRowsIntStr, out Failure? memFail);
            Assert.False(okMem);
            Assert.NotNull(memFail);
            Assert.Equal(HResults.E_NOTIMPL, memFail!.Scode);
            Assert.Equal(snapshotIndices, indices);

            List<ClientRow> snapshotClient = [.. clientRowsIntStr];
            bool okClient = spec.SortClientRows(clientRowsIntStr, out Failure? clientFail);
            Assert.False(okClient);
            Assert.NotNull(clientFail);
            Assert.Equal(HResults.E_NOTIMPL, clientFail!.Scode);
            Assert.Equal(snapshotClient, clientRowsIntStr);
        }
        finally
        {
            foreach (MemoryCell[] r in memRowsIntStr)
            {
                r[0].Value?.Dispose();
            }
            foreach (ClientRow r in clientRowsIntStr)
            {
                r.Dispose();
            }
        }

        // 24 rows mixing VT_I4 and VT_R8 (incompatible numeric sort families in CompareCells)
        var memRowsIntR8 = new List<MemoryCell[]>(24);
        var clientRowsIntR8 = new List<ClientRow>(24);
        var indices2 = new List<int>(24);
        try
        {
            for (int i = 0; i < 24; i++)
            {
                indices2.Add(i);
                OwnedVariant v1 = (i % 3 == 0) ? OwnedVariant.FromDouble(i + 0.5) : OwnedVariant.FromInt32(24 - i);
                memRowsIntR8.Add([new MemoryCell(v1, null)]);

                OwnedVariant cv = (i % 3 == 0) ? OwnedVariant.FromDouble(i + 0.5) : OwnedVariant.FromInt32(24 - i);
                clientRowsIntR8.Add(new ClientRow(i + 1, null, [cv], [cv.CopyPreservingReference()], [cv.CopyPreservingReference()], ClientRowState.Clean, 0));
            }

            Assert.False(spec!.SortIndices(indices2, memRowsIntR8, out Failure? f1));
            Assert.Equal(HResults.E_NOTIMPL, f1!.Scode);
            Assert.False(spec.SortClientRows(clientRowsIntR8, out Failure? f2));
            Assert.Equal(HResults.E_NOTIMPL, f2!.Scode);
        }
        finally
        {
            foreach (MemoryCell[] r in memRowsIntR8)
            {
                r[0].Value?.Dispose();
            }
            foreach (ClientRow r in clientRowsIntR8)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public void BugCrb020_SortIndices_and_SortClientRows_handle_compatible_exact_numerics_and_NaN_deterministically()
    {
        AdoFieldDescriptor[] cols = [MakeCol("K", adoType: 5, definedSize: 8)];
        AdoSortSpec? spec = AdoSortSpec.Parse("K ASC", cols, out _, out _);
        Assert.NotNull(spec);

        // Compatible exact numeric family + Nulls
        var exactRows = new List<MemoryCell[]>
        {
            new[] { new MemoryCell(OwnedVariant.FromDecimal(DecimalValue.FromDecimal(5.5m)), null) },
            new[] { new MemoryCell(OwnedVariant.Null(), null) },
            new[] { new MemoryCell(OwnedVariant.FromInt16(2), null) },
            new[] { new MemoryCell(OwnedVariant.FromInt32(10), null) },
            new[] { new MemoryCell(OwnedVariant.FromCurrency(35000), null) }, // 3.5
        };
        var exactIdx = new List<int> { 0, 1, 2, 3, 4 };
        try
        {
            Assert.True(spec!.SortIndices(exactIdx, exactRows, out Failure? exactFail));
            Assert.Null(exactFail);
            Assert.Equal(ExpectedExactNumericOrder, exactIdx);
        }
        finally
        {
            foreach (MemoryCell[] r in exactRows)
            {
                r[0].Value?.Dispose();
            }
        }

        // 24 rows with double.NaN, -Infinity, -0.0, +0.0, finite values, and Null (> 16 IntroSort threshold)
        double?[] values =
        [
            3.0, double.NaN, -1.0, null, 0.0, double.NegativeInfinity, 2.0, double.NaN,
            -0.0, 10.0, double.PositiveInfinity, null, -5.0, double.NaN, 1.5, 0.5,
            double.NaN, -2.5, 4.0, 0.0, null, 7.0, double.NaN, -10.0,
        ];
        var nanMemRows = new List<MemoryCell[]>(values.Length);
        var nanClientRows = new List<ClientRow>(values.Length);
        var nanIdx = new List<int>(values.Length);
        try
        {
            for (int i = 0; i < values.Length; i++)
            {
                nanIdx.Add(i);
                OwnedVariant mv = values[i] is double d ? OwnedVariant.FromDouble(d) : OwnedVariant.Null();
                nanMemRows.Add([new MemoryCell(mv, null)]);

                OwnedVariant cv = values[i] is double d2 ? OwnedVariant.FromDouble(d2) : OwnedVariant.Null();
                nanClientRows.Add(new ClientRow(i + 1, null, [cv], [cv.CopyPreservingReference()], [cv.CopyPreservingReference()], ClientRowState.Clean, 0));
            }

            Assert.True(spec!.SortIndices(nanIdx, nanMemRows, out Failure? nanMemFail));
            Assert.Null(nanMemFail);
            Assert.True(spec.SortClientRows(nanClientRows, out Failure? nanClientFail));
            Assert.Null(nanClientFail);
            // Nulls first (3 of them), followed by NaNs (5 of them), then -Infinity
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(VarType.Null, nanClientRows[i].Current[0].Type);
            }
            for (int i = 3; i < 8; i++)
            {
                Assert.True(double.IsNaN(nanClientRows[i].Current[0].Pointer->Double));
            }
            Assert.True(double.IsNegativeInfinity(nanClientRows[8].Current[0].Pointer->Double));
        }
        finally
        {
            foreach (MemoryCell[] r in nanMemRows)
            {
                r[0].Value?.Dispose();
            }
            foreach (ClientRow r in nanClientRows)
            {
                r.Dispose();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2 (BUG-CRB-020): ADTG length wrap + lone-surrogate roundtrip
    // and XML control-character / unpaired-surrogate refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb020_Adtg_guards_1byte_utf16_length_and_preserves_lone_surrogates_roundtrip()
    {
        // (a) DefinedSize <= 127 with 128 chars (256 UTF-16 bytes > 255) refuses cleanly instead of mod-256 wrap.
        PersistedColumn[] shortCol = [new PersistedColumn("S", 202, 127, 0, 0, 0x20)];
        string s128 = new('A', 128);
        using (var row128 = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText(s128)], [OwnedVariant.FromText(s128)], [false], 0))
        using (var data128 = new PersistedRecordsetData(shortCol, [row128], null, false))
        {
            _ = AdoAdtgCodec.Encode(data128, out Failure? err128);
            Assert.NotNull(err128);
            Assert.StartsWith("NotModelled.AdoPersistAdtgVarWCharLength", err128!.Description, StringComparison.Ordinal);
        }

        // 127 chars (254 UTF-16 bytes <= 255) encodes and decodes cleanly.
        string s127 = new('B', 127);
        using (var row127 = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText(s127)], [OwnedVariant.FromText(s127)], [false], 0))
        using (var data127 = new PersistedRecordsetData(shortCol, [row127], null, false))
        {
            byte[] encoded = AdoAdtgCodec.Encode(data127, out Failure? encErr);
            Assert.Null(encErr);
            Assert.True(AdoAdtgCodec.TryDecode(encoded, out PersistedRecordsetData? decoded, out Failure? decErr));
            Assert.Null(decErr);
            using (decoded!)
            {
                Assert.Equal(s127, Bstrs.Chars(decoded!.Rows[0].Current[0].Pointer->Pointer).ToString());
            }
        }

        // (b) Lone high/low surrogates survive ADTG Encode -> TryDecode bit-for-bit (no U+FFFD replacement).
        PersistedColumn[] textCol = [new PersistedColumn("S", 202, 255, 0, 0, 0x20)];
        string loneSurrogates = "X\uD800Y\uDC00Z\uD83D\uDE00!";
        using (var rowSur = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText(loneSurrogates)], [OwnedVariant.FromText(loneSurrogates)], [false], 0))
        using (var dataSur = new PersistedRecordsetData(textCol, [rowSur], null, false))
        {
            byte[] encoded = AdoAdtgCodec.Encode(dataSur, out Failure? encErr);
            Assert.Null(encErr);
            Assert.True(AdoAdtgCodec.TryDecode(encoded, out PersistedRecordsetData? decoded, out Failure? decErr));
            Assert.Null(decErr);
            using (decoded!)
            {
                ReadOnlySpan<char> roundtripped = Bstrs.Chars(decoded!.Rows[0].Current[0].Pointer->Pointer);
                Assert.Equal(loneSurrogates.Length, roundtripped.Length);
                for (int i = 0; i < loneSurrogates.Length; i++)
                {
                    Assert.Equal((ushort)loneSurrogates[i], (ushort)roundtripped[i]);
                }
            }
        }

        // (c) Odd UTF-16 byte length in a corrupt ADTG adVarWChar stream is rejected by TryDecode.
        using (var row2 = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText("AB")], [OwnedVariant.FromText("AB")], [false], 0))
        using (var data2 = new PersistedRecordsetData(shortCol, [row2], null, false))
        {
            byte[] encoded = AdoAdtgCodec.Encode(data2, out Failure? encErr);
            Assert.Null(encErr);
            // Tail layout: [byteLen=4][0x41 0x00 0x42 0x00][TokenDone=0x0F] -> byteLen is at Length - 6.
            byte[] oddLenBytes = (byte[])encoded.Clone();
            Assert.Equal(4, oddLenBytes[^6]);
            oddLenBytes[^6] = 3;
            Assert.False(AdoAdtgCodec.TryDecode(oddLenBytes, out _, out Failure? oddErr));
            Assert.Equal(AdoPersistence.InvalidSourceFormatMessage, oddErr!.Description);
        }
    }

    [Fact]
    public void BugCrb020_XmlPersist_refuses_illegal_XML10_control_chars_and_lone_surrogates_and_roundtrips_legal_text()
    {
        PersistedColumn[] textCol = [new PersistedColumn("S", 202, 255, 0, 0, 0x20)];

        foreach (string illegal in IllegalXmlStrings)
        {
            using var row = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText(illegal)], [OwnedVariant.FromText(illegal)], [false], 0);
            using var data = new PersistedRecordsetData(textCol, [row], null, false);
            _ = AdoXmlPersistCodec.Encode(data, out Failure? refusal);
            Assert.NotNull(refusal);
            Assert.StartsWith("NotModelled.AdoPersistXmlControlChar", refusal!.Description, StringComparison.Ordinal);
        }

        // Illegal control characters in BaseTableName / BaseColumnName are also refused cleanly.
        PersistedColumn[] badBaseTableCol = [new PersistedColumn("S", 202, 255, 0, 0, 0x20, BaseTableName: "T\u0001X", BaseColumnName: "S")];
        using (var dataBt = new PersistedRecordsetData(badBaseTableCol, [], "T\u0001X", true))
        {
            _ = AdoXmlPersistCodec.Encode(dataBt, out Failure? btRefusal);
            Assert.NotNull(btRefusal);
            Assert.StartsWith("NotModelled.AdoPersistXmlControlChar", btRefusal!.Description, StringComparison.Ordinal);
        }
        PersistedColumn[] badBaseCol = [new PersistedColumn("S", 202, 255, 0, 0, 0x20, BaseTableName: "T", BaseColumnName: "C\u001FX")];
        using (var dataBc = new PersistedRecordsetData(badBaseCol, [], "T", true))
        {
            _ = AdoXmlPersistCodec.Encode(dataBc, out Failure? bcRefusal);
            Assert.NotNull(bcRefusal);
            Assert.StartsWith("NotModelled.AdoPersistXmlControlChar", bcRefusal!.Description, StringComparison.Ordinal);
        }

        // Legal XML 1.0 whitespace (\t, \r, \n) and valid surrogate pair round-trip cleanly through XDocument.Parse
        string legal = "line1\t'quoted'\r\nline2\uD83D\uDE00";
        using (var rowOk = new PersistedRow(ClientRowState.Clean, [OwnedVariant.FromText(legal)], [OwnedVariant.FromText(legal)], [false], 0))
        using (var dataOk = new PersistedRecordsetData(textCol, [rowOk], null, false))
        {
            string xml = AdoXmlPersistCodec.Encode(dataOk, out Failure? refusal);
            Assert.Null(refusal);
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(xml);
            Assert.True(AdoXmlPersistCodec.TryDecode(utf8, out PersistedRecordsetData? decoded, out Failure? decErr));
            Assert.Null(decErr);
            using (decoded!)
            {
                Assert.Equal(legal, Bstrs.Chars(decoded!.Rows[0].Current[0].Pointer->Pointer).ToString());
            }
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 3 (BUG-CRB-020): VT_ARRAY|VT_UI1 2-D and non-zero-bound safety
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb020_Persist_and_ClientBatch_validate_binary_array_rank_and_lower_bound()
    {
        PersistedColumn[] binCols = [new PersistedColumn("B", 204, 255, 0, 0, 0x20)];

        // 2-D byte array refused cleanly in both ADTG and XML (never over-reads or silently writes empty string)
        using (OwnedVariant v2dA = OwnedVariant.TakeArray(Alloc2DBytes(2, 2), VarType.UI1))
        using (OwnedVariant v2dB = OwnedVariant.TakeArray(Alloc2DBytes(2, 2), VarType.UI1))
        using (var row2d = new PersistedRow(ClientRowState.Clean, [v2dA.CopyPreservingReference()], [v2dB.CopyPreservingReference()], [false], 0))
        using (var data2d = new PersistedRecordsetData(binCols, [row2d], null, false))
        {
            _ = AdoAdtgCodec.Encode(data2d, out Failure? adtgErr);
            Assert.NotNull(adtgErr);
            Assert.StartsWith("NotModelled.AdoPersistAdtgBinaryRank", adtgErr!.Description, StringComparison.Ordinal);

            _ = AdoXmlPersistCodec.Encode(data2d, out Failure? xmlErr);
            Assert.NotNull(xmlErr);
            Assert.StartsWith("NotModelled.AdoPersistXmlBinaryRank", xmlErr!.Description, StringComparison.Ordinal);

            // CloneVariant on 2-D byte array must not crash or over-read
            using OwnedVariant cloned2d = AdoAdtgCodec.CloneVariant(v2dA);
            Assert.Equal(2u, SafeArrays.Dimensions(cloned2d.Pointer->Pointer));
        }

        // 1-D byte array with non-zero lower bound (Lower=5) round-trips cleanly through ADTG, XML, and CloneVariant
        byte[] payload = [0xDE, 0xAD, 0xBE, 0xEF];
        using (OwnedVariant v1d = OwnedVariant.TakeArray(Alloc1DBytes(payload, lowerBound: 5), VarType.UI1))
        using (OwnedVariant cloned1d = AdoAdtgCodec.CloneVariant(v1d))
        using (var row1d = new PersistedRow(ClientRowState.Clean, [v1d.CopyPreservingReference()], [v1d.CopyPreservingReference()], [false], 0))
        using (var data1d = new PersistedRecordsetData(binCols, [row1d], null, false))
        {
            string xml = AdoXmlPersistCodec.Encode(data1d, out Failure? xmlErr);
            Assert.Null(xmlErr);
            Assert.Contains("deadbeef", xml, StringComparison.OrdinalIgnoreCase);

            byte[] adtg = AdoAdtgCodec.Encode(data1d, out Failure? adtgErr);
            Assert.Null(adtgErr);
            Assert.True(AdoAdtgCodec.TryDecode(adtg, out PersistedRecordsetData? decoded, out Failure? decErr));
            Assert.Null(decErr);
            using (decoded!)
            {
                nint psa = decoded!.Rows[0].Current[0].Pointer->Pointer;
                (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                Assert.Single(shape);
                Assert.Equal(payload, new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), shape[0].Count).ToArray());
            }

            nint clonedPsa = cloned1d.Pointer->Pointer;
            (int Lower, int Count)[] clonedShape = SafeArrays.Shape(clonedPsa);
            Assert.Single(clonedShape);
            Assert.Equal(payload, new ReadOnlySpan<byte>(SafeArrays.ElementPointer(clonedPsa, clonedShape[0].Lower), clonedShape[0].Count).ToArray());
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 4 (BUG-CRB-020): Null-check RowReader.Open in KeysetRowSource
    // and SingleRowBatchCursor (structured CursorFailure.Storage instead of NRE)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb020_KeysetRowSource_and_SingleRowBatchCursor_return_structured_failure_when_RowReader_Open_returns_null()
    {
        string dbPath = CreateThreeRowDb("bugcrb020-rowreader.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoOpenSession session = cn.OpenSession!;
            CalcDb.Catalog.CatalogEntry? entry = session.Catalog.LocalTables(session.Format).FirstOrDefault(t => string.Equals(t.Name, "T", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(entry);
            TableDefinition? realTable = session.Definition(entry!, out _);
            Assert.NotNull(realTable);

            // Corrupt OwnedMap to point past EOF so ScanNavigator.Open / RowReader.Open returns null.
            TableDefinition corruptTable = realTable! with { OwnedMap = new RowLocator(999_999u, 0) };
            ColumnDescriptor col = corruptTable.Columns[0];

            // (a) SingleRowBatchCursor.Read returns CursorFailure.Storage instead of throwing NullReferenceException.
            using (var cursor = new ClientRowBuffer.SingleRowBatchCursor(session, corruptTable, new RowId(realTable.FirstPage, 0)))
            {
                FieldResult res = cursor.Read(col);
                Assert.False(res.Succeeded);
                Assert.Equal(CursorFailure.Storage, res.Failure);
            }

            // (b) KeysetRowSource.ReadValue surfaces structured Failure when EnsureLiveReader's RowReader.Open returns null.
            KeysetRowSource? ks = KeysetRowSource.TryOpenTable(
                session, "T", updatable: true, lockPessimistic: false, out MappedProviderError? pe, out Failure? refFail);
            Assert.NotNull(ks);
            Assert.Null(pe);
            Assert.Null(refFail);
            using (ks!)
            {
                // Swap _table to corruptTable and null out _reader so EnsureLiveReader re-opens and receives null.
                FieldInfo tableField = typeof(KeysetRowSource).GetField("_table", BindingFlags.Instance | BindingFlags.NonPublic)!;
                FieldInfo readerField = typeof(KeysetRowSource).GetField("_reader", BindingFlags.Instance | BindingFlags.NonPublic)!;
                ((RowReader?)readerField.GetValue(ks))?.Dispose();
                readerField.SetValue(ks, null);
                tableField.SetValue(ks, corruptTable);

                OwnedVariant? val = ks.ReadValue(0, isClientCursor: false, out Failure? readFail);
                Assert.Null(val);
                Assert.NotNull(readFail);
                Assert.Equal(HResults.E_NOTIMPL, readFail!.Scode);
                Assert.Contains("Storage", readFail.Description, StringComparison.Ordinal);
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 5 (BUG-CRB-040): Re-anchor RecordsetObject._position when
    // ClientBatchRowSource.EnsureViewSynced rebuilds _view (Clone / CancelBatch / UpdateBatch / Resync)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb040_Clone_position_reanchors_after_sibling_Delete_so_AbsolutePosition_and_navigation_never_drift()
    {
        string dbPath = CreateThreeRowDb("bugcrb040-clone-sync.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));

            // (a) Sibling deletes row 1 while clone1 is on last row (ID=3) and clone2 is on middle row (ID=2).
            AdoRecordsetObject cloneLast = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            AdoRecordsetObject cloneMid = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            AdoRecordsetObject cloneSame = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));

            Ok(Method(cloneLast, "MoveLast")); // ID=3, AbsPos=3
            Ok(Method(cloneMid, "MoveNext"));  // ID=2, AbsPos=2
            Ok(Method(cloneSame, "MoveNext")); // ID=2, AbsPos=2

            // Delete ID=1 on original rs -> buffer now has [ID=2, ID=3]
            Ok(Method(rs, "Delete"));

            // cloneLast must re-anchor to AbsPos=2 == RecordCount (never 3 > 2), and MovePrevious must land on ID=2 (never repeat ID=3)
            Assert.Equal(2, Int32Value(Ok(Get(cloneLast, "RecordCount"))));
            Assert.Equal(2, Int32Value(Ok(Get(cloneLast, "AbsolutePosition"))));
            AdoFieldsObject lastFields = Recover<AdoFieldsObject>(Ok(Get(cloneLast, "Fields")));
            AdoFieldObject lastId = Recover<AdoFieldObject>(Ok(Get(lastFields, "Item", "ID")));
            Assert.Equal(3, Int32Value(Ok(Get(lastId, "Value"))));
            Ok(Method(cloneLast, "MovePrevious"));
            Assert.Equal(2, Int32Value(Ok(Get(lastId, "Value"))));
            Assert.Equal(1, Int32Value(Ok(Get(cloneLast, "AbsolutePosition"))));

            // cloneMid was on ID=2 (now at index 0): MoveNext must land on ID=3 (never skip to EOF!)
            Assert.Equal(1, Int32Value(Ok(Get(cloneMid, "AbsolutePosition"))));
            AdoFieldsObject midFields = Recover<AdoFieldsObject>(Ok(Get(cloneMid, "Fields")));
            AdoFieldObject midId = Recover<AdoFieldObject>(Ok(Get(midFields, "Item", "ID")));
            Assert.Equal(2, Int32Value(Ok(Get(midId, "Value"))));
            Ok(Method(cloneMid, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(cloneMid, "EOF"))));
            Assert.Equal(3, Int32Value(Ok(Get(midId, "Value"))));
            Assert.Equal(2, Int32Value(Ok(Get(cloneMid, "AbsolutePosition"))));

            // (b) Sibling deletes cloneSame's own current row (ID=2):
            Ok(Method(rs, "MoveNext")); // rs is now on ID=2
            Ok(Method(rs, "Delete"));   // buffer view is now [ID=3]
            Assert.Equal(1, Int32Value(Ok(Get(cloneSame, "RecordCount"))));
            Assert.Equal(-1, Int32Value(Ok(Get(cloneSame, "AbsolutePosition"))));
            Assert.Equal(4, Int32Value(Ok(Get(cloneSame, "Status"))));
            Ok(Method(cloneSame, "MoveNext")); // must land on ID=3 (never skip!)
            Assert.False(BoolValue(Ok(Get(cloneSame, "EOF"))));
            AdoFieldsObject sameFields = Recover<AdoFieldsObject>(Ok(Get(cloneSame, "Fields")));
            AdoFieldObject sameId = Recover<AdoFieldObject>(Ok(Get(sameFields, "Item", "ID")));
            Assert.Equal(3, Int32Value(Ok(Get(sameId, "Value"))));

            // (c) Sibling deletes final remaining row (ID=3) -> cloneLast transitions cleanly to BOF=True, EOF=True, AbsPos=-1
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Delete"));
            Assert.Equal(0, Int32Value(Ok(Get(cloneLast, "RecordCount"))));
            Assert.True(BoolValue(Ok(Get(cloneLast, "BOF"))));
            Assert.True(BoolValue(Ok(Get(cloneLast, "EOF"))));
            Assert.Equal(-1, Int32Value(Ok(Get(cloneLast, "AbsolutePosition"))));

            Ok(Method(cloneSame, "Close"));
            Ok(Method(cloneMid, "Close"));
            Ok(Method(cloneLast, "Close"));
            Ok(Method(rs, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void BugCrb040_CancelBatch_UpdateBatch_and_Resync_reanchor_active_row_under_active_Sort()
    {
        string dbPath = CreateThreeRowDb("bugcrb040-sort-reanchor.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
            Ok(Put(rs, "Sort", "V ASC"));

            AdoFieldsObject fields = Recover<AdoFieldsObject>(Ok(Get(rs, "Fields")));
            AdoFieldObject fId = Recover<AdoFieldObject>(Ok(Get(fields, "Item", "ID")));
            AdoFieldObject fV = Recover<AdoFieldObject>(Ok(Get(fields, "Item", "V")));

            // (a) CancelBatch(3) under active Sort: edit row 3 ('C' -> '0'), Update repositions it to AbsPos=1,
            // then CancelBatch(3) reverts 'C' and must stay anchored on ID=3 (AbsPos=3), NOT jump to ID=1!
            Ok(Method(rs, "MoveLast"));
            Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));
            Ok(Put(fV, "Value", "0"));
            Ok(Method(rs, "Update"));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));

            Ok(Method(rs, "CancelBatch", 3));
            Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));
            Assert.Equal("C", TextValue(Ok(Get(fV, "Value"))));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

            // (b) Resync(3, 2) under active Sort: external update changes row 3 ('C' -> '00'),
            // cursor sits on row 1 ('A', AbsPos=1); after Resync(3, 2), order becomes [ID=3('00'), ID=1('A'), ID=2('B')],
            // and cursor must stay anchored on ID=1 (AbsPos=2)!
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Ok(Method(cn2, "Execute", "UPDATE T SET V = '00' WHERE ID = 3"));
            Ok(Method(rs, "Resync", 3, 2));
            Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

            // (c) UpdateBatch(3) under active Sort after deleting an earlier row (ID=3, currently at AbsPos=1):
            // move to ID=2 (AbsPos=3), stage delete of ID=3, return to ID=2, then UpdateBatch(3) ->
            // view shrinks to [ID=1, ID=2], cursor stays anchored on ID=2 with AbsPos=2 == RecordCount.
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));
            Ok(Method(rs, "Delete"));
            Ok(Method(rs, "MoveLast"));
            Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Ok(Method(rs, "UpdateBatch", 3));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

            Ok(Method(rs, "Close"));
        }
        finally
        {
            Ok(Method(cn2, "Close"));
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 6 (BUG-CRB-040): Recordset.Requery close/event ordering
    // (r-q64-ready-gate seq 185-191) and shared Clone buffer Requery (r-q2-ado-misc/book-static-exchange)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb040_Requery_closes_prior_rowset_and_emits_WillExecute_before_reopen_and_closes_on_failure()
    {
        string dbPath = CreateThreeRowDb("bugcrb040-requery-events.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            var timeline = new List<(string Source, int DispId, int? FirstI4, int? StatusI4)>();
            using var cnSink = new RecordingEventSink(IidConnectionEvents, (dispId, args) =>
            {
                int? status = dispId == 5 && args.Count >= 3 ? ArgInt32(args[2]) : null;
                timeline.Add(("cn", dispId, null, status));
            });
            using var rsSink = new RecordingEventSink(IidRecordsetEvents, (dispId, args) =>
            {
                int? reason = args.Count > 0 ? ArgInt32(args[0]) : null;
                timeline.Add(("rs", dispId, reason, null));
            });

            (nint cnCp, uint cnCookie) = AdviseManaged(cn, IidConnectionEvents, cnSink);
            try
            {
                // (a) Successful Requery matches r-q64-ready-gate (deaec11688.a1 seq 185-191) exact interleaved order:
                // WillMove(7) -> MoveComplete(7) -> RecordsetChangeComplete(9) -> Connection.WillExecute(4) ->
                // WillMove(10) -> MoveComplete(10) -> Connection.ExecuteComplete(5, Ok=1).
                AdoRecordsetObject rs = CreateAdoRecordset();
                (nint rsCp, uint rsCookie) = AdviseManaged(rs, IidRecordsetEvents, rsSink);
                try
                {
                    Ok(Put(rs, "CursorLocation", 3));
                    Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
                    timeline.Clear();

                    Ok(Method(rs, "Requery"));
                    Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
                    Assert.Equal(ExpectedRequeryOkTimeline, timeline);

                    // (b) Failing Requery (underlying table dropped): closes prior rowset BEFORE reopen,
                    // emits RecordsetChangeComplete(9) -> WillExecute -> ExecuteComplete(ErrorsOccurred=2),
                    // and leaves Recordset CLOSED (State == 0) instead of open with stale rows!
                    Ok(Method(cn, "Execute", "DROP TABLE T"));
                    timeline.Clear();

                    CallResult failRes = Method(rs, "Requery");
                    Assert.NotNull(failRes.Failure);
                    Assert.Equal(0, Int32Value(Ok(Get(rs, "State"))));
                    Assert.Equal(ExpectedRequeryFailTimeline, timeline);
                }
                finally
                {
                    UnadviseManaged(rsCp, rsCookie);
                }
            }
            finally
            {
                UnadviseManaged(cnCp, cnCookie);
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void BugCrb040_Requery_with_shared_ClientRowBuffer_clone_reexecutes_and_clone_Requery_suppresses_Close_event()
    {
        string dbPath = CreateThreeRowDb("bugcrb040-requery-clone.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            // (a) r-q2-ado-misc/book-static-exchange (76665fef5d.a1 ops 32, 72-107): client batch (3,3,4) with a
            // live Clone succeeds on Requery(), detaching from the shared ClientRowBuffer into a fresh buffer while
            // keeping the Clone's buffer refcounted and safe until its own Close().
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
            AdoRecordsetObject clone = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));

            Ok(Put(rs, "Bookmark", 2.0));
            Ok(Method(rs, "Delete"));
            Ok(Method(rs, "UpdateBatch", 3));
            Ok(Put(rs, "Bookmark", 3.0));
            AdoFieldsObject rsFieldsBefore = Recover<AdoFieldsObject>(Ok(Get(rs, "Fields")));
            AdoFieldObject rsIdBefore = Recover<AdoFieldObject>(Ok(Get(rsFieldsBefore, "Item", "ID")));
            Assert.Equal(3, Int32Value(Ok(Get(rsIdBefore, "Value"))));

            Ok(Method(rs, "Requery"));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
            Assert.Equal(1, Int32Value(Ok(Get(clone, "State"))));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Put(rs, "Bookmark", 2.0));
            AdoFieldsObject rsFieldsAfter = Recover<AdoFieldsObject>(Ok(Get(rs, "Fields")));
            AdoFieldObject rsIdAfter = Recover<AdoFieldObject>(Ok(Get(rsFieldsAfter, "Item", "ID")));
            Assert.Equal(3, Int32Value(Ok(Get(rsIdAfter, "Value"))));

            // Closing clone releases the old buffer cleanly without affecting rs's new buffer.
            Ok(Method(clone, "Close"));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "Close"));

            // (b) Clone of client static (3,3,1) suppresses RecordsetChangeComplete(adRsnClose=9) on Requery (!_isClone).
            AdoRecordsetObject ro = CreateAdoRecordset();
            Ok(Put(ro, "CursorLocation", 3));
            Ok(Method(ro, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 1, 1));
            AdoRecordsetObject roClone = Recover<AdoRecordsetObject>(Ok(Method(ro, "Clone")));
            using var cloneSink = new RecordingEventSink(IidRecordsetEvents);
            (nint cp, uint cookie) = AdviseManaged(roClone, IidRecordsetEvents, cloneSink);
            try
            {
                Ok(Method(roClone, "Requery"));
                Assert.DoesNotContain(cloneSink.Calls, c => c.DispId == 14 && c.Args.Count > 0 && ArgInt32(c.Args[0]) == 9);
            }
            finally
            {
                UnadviseManaged(cp, cookie);
            }
            Ok(Method(roClone, "Close"));
            Ok(Method(ro, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    [Fact]
    public void BugCrb040_Sibling_Clone_CancelBatch_resurrects_deleted_current_row_and_entry_points_sync_before_reading_cursor_state()
    {
        string dbPath = CreateThreeRowDb("bugcrb040-gate4-sync.accdb");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
            AdoRecordsetObject clone = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            AdoRecordsetObject cloneFind = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));
            AdoRecordsetObject cloneFields = Recover<AdoRecordsetObject>(Ok(Method(rs, "Clone")));

            AdoFieldsObject rsF = Recover<AdoFieldsObject>(Ok(Get(rs, "Fields")));
            AdoFieldObject rsId = Recover<AdoFieldObject>(Ok(Get(rsF, "Item", "ID")));
            AdoFieldObject rsV = Recover<AdoFieldObject>(Ok(Get(rsF, "Item", "V")));

            // (a) Finding 4: rs self-deletes row 1, then sibling clone calls CancelBatch(3) resurrecting row 1.
            // rs must clear IsDeletedCurrent and re-anchor cleanly onto live row 1 (Status=8, AbsPos=1, Value=1).
            Ok(Method(rs, "Delete"));
            Assert.Equal(4, Int32Value(Ok(Get(rs, "Status"))));
            Ok(Method(clone, "CancelBatch", 3));
            Assert.Equal(8, Int32Value(Ok(Get(rs, "Status"))));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
            Assert.Equal(1, Int32Value(Ok(Get(rsId, "Value"))));
            Assert.Equal("A", TextValue(Ok(Get(rsV, "Value"))));

            // (b) Finding 3: sibling deletes cloneFind's current row (ID=1), then cloneFind runs a non-matching Find.
            // cloneFind must land cleanly at EOF with Status/EditMode/Field.Value failing 0x800A0BCD (NOT stale Status=4!).
            Ok(Method(rs, "Delete"));
            Ok(Method(cloneFind, "Find", "ID = 999"));
            Assert.True(BoolValue(Ok(Get(cloneFind, "EOF"))));
            Assert.Equal(unchecked((int)0x800A0BCD), Get(cloneFind, "Status").Failure!.Scode);
            Assert.Equal(unchecked((int)0x800A0BCD), Get(cloneFind, "EditMode").Failure!.Scode);

            // (c) Findings 1 & 2: sibling deletes remaining rows (ID=2, ID=3) -> buffer view is empty.
            // Direct Field.OriginalValue, Field.UnderlyingValue, Field.Value put, UpdateBatch(1), and Resync(1, 2)
            // on cloneFields must sync first and fail 0x800A0BCD (NoCurrentRecord) instead of seeing stale row state.
            AdoFieldsObject cf = Recover<AdoFieldsObject>(Ok(Get(cloneFields, "Fields")));
            AdoFieldObject cfV = Recover<AdoFieldObject>(Ok(Get(cf, "Item", "V")));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Delete"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Delete"));

            Assert.Equal(unchecked((int)0x800A0BCD), Get(cfV, "OriginalValue").Failure!.Scode);
            Assert.Equal(unchecked((int)0x800A0BCD), Get(cfV, "UnderlyingValue").Failure!.Scode);
            Assert.Equal(unchecked((int)0x800A0BCD), Put(cfV, "Value", "nope").Failure!.Scode);
            Assert.Equal(unchecked((int)0x800A0BCD), Method(cloneFields, "UpdateBatch", 1).Failure!.Scode);
            Assert.Equal(unchecked((int)0x800A0BCD), Method(cloneFields, "Resync", 1, 2).Failure!.Scode);

            Ok(Method(cloneFields, "Close"));
            Ok(Method(cloneFind, "Close"));
            Ok(Method(clone, "Close"));
            Ok(Method(rs, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }
}
