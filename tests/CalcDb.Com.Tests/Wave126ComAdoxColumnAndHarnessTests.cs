using System.Runtime.InteropServices;
using System.Xml.Linq;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxColumnObject = CalcDb.Com.Ado.AdoxColumnObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Values;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 126 Track 1 regression tests:
/// <list type="bullet">
/// <item><c>BUG-CRB-115</c>: <c>ADOX.Column</c> (<c>{0000061B-0000-0010-8000-00AA006D2EA4}</c>) activation profile,
/// <c>CalcDb.Compat.manifest</c> entry, standalone <see cref="AdoxColumnObject.Create"/>, <c>ParentCatalog</c>, and
/// <c>Columns.Append</c> (<c>evidence/r-oledb-odbc/act-describe-companion-libraries</c> <c>e074bad337.a1</c> seq 4;
/// <c>evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb</c> <c>8cfe58fbd6.a1</c>).</item>
/// <item><c>BUG-CRB-100</c> item 1: <see cref="CallResult.ReleaseUntaken"/> disposes <see cref="OwnedVariant"/> and
/// inline owned scalars cleanly; <see cref="ComManagedTestBase"/> disposes <see cref="OwnedVariant"/>, copies
/// <c>VT_ARRAY | VT_UI1</c> to managed <see cref="byte"/>[], recovers <c>OwnedVariant</c> <c>VT_DISPATCH</c>, and
/// releases <c>AllocArg(ComObject)</c> COM references on <see cref="ComManagedTestBase.Dispose"/>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave126ComAdoxColumnAndHarnessTests : ComManagedTestBase
{
    private static readonly Guid AdoxColumnClsid = new("0000061B-0000-0010-8000-00AA006D2EA4");

    private sealed class HarnessProbe : ComManagedTestBase
    {
        public T ProbeRecover<T>(CallResult result) where T : ComObject => Recover<T>(result);
        public nint ProbeAllocArg(object? value) => AllocArg(value);
        public static object? ProbeVariantScalar(CallResult result) => VariantScalar(result);
        public static string ProbeTextValue(CallResult result) => TextValue(result);
    }

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-115: ADOX.Column ActivationProfile, CalcDb.Compat.manifest, and standalone creation
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb115_AdoxColumn_ActivationProfile_And_CompatManifest_RegisterCompatibilityCoclass()
    {
        // evidence/r-oledb-odbc/act-describe-companion-libraries e074bad337.a1 seq 4:
        // ADOX Column coclass CLSID = {0000061B-0000-0010-8000-00AA006D2EA4}, default interface _Column.
        ClassDescriptor desc = ActivationProfile.CompatibilityColumn;
        Assert.Equal(AdoxColumnClsid, desc.Clsid);
        Assert.Equal("ADOX.Column", desc.ProgId);
        Assert.Equal(ActivationRole.Compatibility, desc.Role);
        Assert.Contains(desc, ActivationProfile.Classes);

        // Verify CalcDb.Compat.manifest exposes ADOX.Column with Apartment threading, and CalcDb.Own.manifest has no ADOX entries.
        string root = DeclarationGenerationTests.Root();
        XNamespace asm = "urn:schemas-microsoft-com:asm.v1";

        XDocument compatDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Compat.manifest"));
        XElement? colEntry = compatDoc.Descendants(asm + "comClass")
            .SingleOrDefault(e => string.Equals((string?)e.Attribute("progid"), "ADOX.Column", StringComparison.Ordinal));
        Assert.NotNull(colEntry);
        Assert.Equal(AdoxColumnClsid, Guid.Parse((string)colEntry!.Attribute("clsid")!));
        Assert.Equal("Apartment", (string?)colEntry.Attribute("threadingModel"));

        XDocument ownDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Own.manifest"));
        Assert.DoesNotContain(ownDoc.Descendants(asm + "comClass"),
            e => ((string?)e.Attribute("progid"))?.StartsWith("ADOX.", StringComparison.OrdinalIgnoreCase) == true);

        // Without an Active host binding, CompatibilityColumn is refused CLASS_E_CLASSNOTAVAILABLE (matching CompatibilityTable).
        if (HostAnchor.Active is null)
        {
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE,
                ActivationProfile.Resolve(AdoxColumnClsid, out ClassDescriptor? resolved, out HostBinding? binding));
            Assert.Equal(desc, resolved);
            Assert.Null(binding);
        }
    }

    [Fact]
    public void BugCrb115_AdoxColumn_StandaloneCreate_ParentCatalog_And_ColumnsAppend_CreatePersistedTable()
    {
        // Aggregation rejection and standalone release to refcount 0:
        nint aggOut = 0;
        Assert.Equal(HResults.CLASS_E_NOAGGREGATION, AdoxColumnObject.Create(AdoBinding, outer: 1, NativeRoute.IidIDispatch, &aggOut));
        Assert.Equal(0, aggOut);

        nint probePtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &probePtr));
        Assert.NotEqual(0, probePtr);
        AdoxColumnObject probeCol = ComObject.Recover<AdoxColumnObject>(probePtr);
        Assert.Equal("", TextValue(Ok(Get(probeCol, "Name"))));
        Assert.Equal(202, Int32Value(Ok(Get(probeCol, "Type"))));
        Assert.Equal(0, Int32Value(Ok(Get(probeCol, "DefinedSize"))));
        Assert.Equal(0, Int32Value(Ok(Get(probeCol, "Precision"))));
        CallResult scaleRes = Ok(Get(probeCol, "NumericScale"));
        try
        {
            Assert.Equal(VarType.UI1, (VarType)scaleRes.Scalar.Vt);
            Assert.Equal(0, scaleRes.Scalar.Int64);
        }
        finally
        {
            scaleRes.ReleaseUntaken();
        }
        Assert.Equal(0, Marshal.Release(probePtr));

        // End-to-end standalone ADOX.Column -> Set col.ParentCatalog = cat -> Properties("Autoincrement") = True
        // -> tbl.Columns.Append col -> cat.Tables.Append tbl (8cfe58fbd6.a1).
        string path = TempPath(".accdb");
        nint catPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &catPtr));
        AdoxCatalogObject cat = Recover<AdoxCatalogObject>(CallResult.OfOwnedObject(catPtr));

        AdoConnectionObject cn = Recover<AdoConnectionObject>(
            Ok(Method(cat, "Create", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path}")));

        nint tblPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &tblPtr));
        AdoxTableObject tbl = Recover<AdoxTableObject>(CallResult.OfOwnedObject(tblPtr));
        Ok(Put(tbl, "Name", "StandaloneCols"));

        nint idColPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &idColPtr));
        AdoxColumnObject idCol = Recover<AdoxColumnObject>(CallResult.OfOwnedObject(idColPtr));
        Ok(Put(idCol, "Name", "ID"));
        Ok(Put(idCol, "Type", 3)); // adInteger
        Ok(PutRef(idCol, "ParentCatalog", cat));
        DispatchObject idProps = Recover<DispatchObject>(Ok(Get(idCol, "Properties")));
        Assert.Equal(15, Int32Value(Ok(Get(idProps, "Count"))));
        Ok(Put(Item(idProps, "Autoincrement"), "Value", true));

        nint titleColPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &titleColPtr));
        AdoxColumnObject titleCol = Recover<AdoxColumnObject>(CallResult.OfOwnedObject(titleColPtr));
        Ok(Put(titleCol, "Name", "Title"));
        Ok(Put(titleCol, "Type", 202)); // adVarWChar
        Ok(Put(titleCol, "DefinedSize", 40));

        DispatchObject cols = Recover<DispatchObject>(Ok(Get(tbl, "Columns")));
        Ok(Method(cols, "Append", idCol));
        Ok(Method(cols, "Append", titleCol));
        Assert.Equal(2, Int32Value(Ok(Get(cols, "Count"))));

        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Ok(Method(tables, "Append", tbl));
        Ok(Method(cn, "Close"));

        // Verify persisted schema via DAO.
        DatabaseObject db = OpenDaoPath(path, readOnly: true);
        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "StandaloneCols");
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Assert.Equal(2, Int16Value(Ok(Get(fields, "Count"))));
        DispatchObject fId = Item(fields, "ID");
        Assert.Equal(4, Int16Value(Ok(Get(fId, "Type"))));
        Assert.Equal(17, Int32Value(Ok(Get(fId, "Attributes")))); // dbFixedField | dbAutoIncrField
        DispatchObject fTitle = Item(fields, "Title");
        Assert.Equal(10, Int16Value(Ok(Get(fTitle, "Type"))));
        Assert.Equal(40, Int32Value(Ok(Get(fTitle, "Size"))));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-100 item 1: CallResult.ReleaseUntaken & ComManagedTestBase native/COM cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb100_CallResultReleaseUntaken_DisposesOwnedVariant_And_InlinePayloads_WithoutDoubleFree()
    {
        // OwnedVariant (BSTR) disposed by ReleaseUntaken; second Dispose() is idempotent.
        OwnedVariant ownedText = OwnedVariant.FromText("hello-owned");
        CallResult textResult = CallResult.Of(ownedText);
        Assert.Equal("hello-owned", HarnessProbe.ProbeTextValue(textResult));
        Assert.Equal(OwnershipState.Empty, ownedText.State);
        Assert.Throws<ObjectDisposedException>(() => _ = ownedText.Pointer);
        ownedText.Dispose(); // idempotent no-op

        // OwnedVariant (VT_DISPATCH) released cleanly by ReleaseUntaken().
        nint colPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &colPtr));
        _ = Marshal.AddRef(colPtr); // refcount = 2
        OwnedVariant ownedDisp = OwnedVariant.TakeObject(colPtr, VarType.Dispatch);
        CallResult dispResult = CallResult.Of(ownedDisp);
        dispResult.ReleaseUntaken(); // drops OwnedVariant's ref -> refcount = 1
        Assert.Equal(OwnershipState.Empty, ownedDisp.State);
        Assert.Throws<ObjectDisposedException>(() => _ = ownedDisp.Pointer);
        Assert.Equal(0, Marshal.Release(colPtr)); // drops final ref -> 0

        // Inline OwnsScalar VT_DISPATCH released cleanly by ReleaseUntaken().
        nint inlinePtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &inlinePtr));
        _ = Marshal.AddRef(inlinePtr); // refcount = 2
        CallResult inlineDisp = CallResult.OfOwnedObject(inlinePtr);
        inlineDisp.ReleaseUntaken(); // refcount = 1
        Assert.Equal(0, Marshal.Release(inlinePtr)); // refcount = 0
    }

    [Fact]
    public void BugCrb100_ComManagedTestBase_VariantScalar_CopiesSafeArrayBytes_And_DisposesOnUnsupportedType()
    {
        // Non-empty 1D VT_ARRAY|VT_UI1 is copied into a managed byte[] before OwnedVariant is disposed.
        nint psa = SafeArrays.Create(VarType.UI1, (0, 4));
        new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), 4));
        OwnedVariant ownedBytes = OwnedVariant.TakeArray(psa, VarType.UI1);
        object? extracted = HarnessProbe.ProbeVariantScalar(CallResult.Of(ownedBytes));
        byte[] bytes = Assert.IsType<byte[]>(extracted);
        Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], bytes);
        Assert.Equal(OwnershipState.Empty, ownedBytes.State);
        Assert.Throws<ObjectDisposedException>(() => _ = ownedBytes.Pointer);

        // Null SAFEARRAY* VT_ARRAY|VT_UI1 yields empty byte[] and still disposes OwnedVariant.
        OwnedVariant nullBytes = OwnedVariant.TakeArray(0, VarType.UI1);
        byte[] emptyBytes = Assert.IsType<byte[]>(HarnessProbe.ProbeVariantScalar(CallResult.Of(nullBytes)));
        Assert.Empty(emptyBytes);
        Assert.Throws<ObjectDisposedException>(() => _ = nullBytes.Pointer);

        // Unsupported VarType (VT_R4) throws NotSupportedException AND disposes OwnedVariant in finally.
        OwnedVariant unsupported = OwnedVariant.FromSingle(1.5f);
        Assert.Throws<NotSupportedException>(() => HarnessProbe.ProbeVariantScalar(CallResult.Of(unsupported)));
        Assert.Equal(OwnershipState.Empty, unsupported.State);
        Assert.Throws<ObjectDisposedException>(() => _ = unsupported.Pointer);
    }

    [Fact]
    public void BugCrb100_ComManagedTestBase_RecoverOwnedVariant_And_AllocArgComObject_ReleaseZeroLeaks()
    {
        // Recover<T> on CallResult.Of(OwnedVariant) carrying VT_DISPATCH transfers ownership into _held and disposes the OwnedVariant cell.
        nint colPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &colPtr));
        _ = Marshal.AddRef(colPtr); // refcount = 2 (one for test check, one transferred to OwnedVariant -> Recover -> _held)
        OwnedVariant ownedObj = OwnedVariant.TakeObject(colPtr, VarType.Dispatch);

        using (var probe = new HarnessProbe())
        {
            AdoxColumnObject recovered = probe.ProbeRecover<AdoxColumnObject>(CallResult.Of(ownedObj));
            Assert.Same(ComObject.Recover<AdoxColumnObject>(colPtr), recovered);
            // OwnedVariant cell was freed without releasing the COM refcount (State == MovedFrom).
            Assert.Equal(OwnershipState.MovedFrom, ownedObj.State);
            Assert.Throws<ObjectDisposedException>(() => _ = ownedObj.Pointer);

            // AllocArg(ComObject) increments COM refcount via QueryInterface; Dispose() must release it back.
            _ = probe.ProbeAllocArg(recovered);
        }

        // After probe.Dispose(), both the _held ref and the AllocArg cell ref have been released; only our guard ref remains.
        Assert.Equal(0, Marshal.Release(colPtr));

        // Recover<T> on wrong cast / wrong VarType releases owned ref cleanly without leaking.
        nint wrongPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &wrongPtr));
        _ = Marshal.AddRef(wrongPtr); // refcount = 2
        OwnedVariant wrongOwned = OwnedVariant.TakeObject(wrongPtr, VarType.Dispatch);
        using (var probe = new HarnessProbe())
        {
            Assert.Throws<InvalidCastException>(() => probe.ProbeRecover<AdoxTableObject>(CallResult.Of(wrongOwned)));
        }
        Assert.Throws<ObjectDisposedException>(() => _ = wrongOwned.Pointer);
        Assert.Equal(0, Marshal.Release(wrongPtr));
    }
}
