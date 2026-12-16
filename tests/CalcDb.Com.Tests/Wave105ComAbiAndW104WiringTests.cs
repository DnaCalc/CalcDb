using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoErrorsObject = CalcDb.Com.Ado.AdoErrorsObject;
using AdoErrorEntry = CalcDb.Com.Ado.AdoErrorEntry;
using AdoLookup = CalcDb.Com.Ado.AdoLookup;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxColumnObject = CalcDb.Com.Ado.AdoxColumnObject;
using AdoxColumnsObject = CalcDb.Com.Ado.AdoxColumnsObject;
using AdoxTableObject = CalcDb.Com.Ado.AdoxTableObject;
using AdoxTablesObject = CalcDb.Com.Ado.AdoxTablesObject;
using CalcDb.Catalog;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 105 Track 2 tests covering Cluster A (<c>BUG-CRB-031</c>: <c>II-09 §§2–3</c>, <c>II-12 §28</c>,
/// <c>II-13 §§3–4, 11, 15–16</c>, <c>II-15 §28</c>, <c>R-ACT-1</c>, <c>R-DAO-1</c>, <c>R-ADO-1</c>, <c>R-ERR-1</c>)
/// and Cluster B (Wave 104 COM caller wiring for <c>BUG-CRB-033</c> and <c>BUG-CRB-037</c>).
/// </summary>
public sealed unsafe class Wave105ComAbiAndW104WiringTests : ComManagedTestBase
{
    private const string EditFixture = "71c42e613e63fe3e63f039644361c9de802a35d12605ec28ea0daa75f697f72b";

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-031 — SessionFile.SharedBacking reopen poisoning & FileIdentity
    // -------------------------------------------------------------------------

    [Fact]
    public void Item1_SessionFile_RestoreUnderLock_ReopenFailure_PoisonsBackingWithoutDisposedException()
    {
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(EditFixture));

        using SessionFile writer = SessionFile.OpenReader(path, out _)!;
        using SessionFile survivor = SessionFile.OpenReader(path, out _)!;
        PageCache cache = writer.CreateCache(FormatDescriptor.Jet4Family.PageSize, 32);
        using (PagePin? p0 = cache.Pin(0).Pin)
        {
            Assert.NotNull(p0);
        }

        // Fail both writer reopen and reader restore to trigger poisoning in RestoreUnderLock.
        writer.ReopenForTest = static (_, _) => new OpenResult(null, 5 /* ERROR_ACCESS_DENIED */, false);
        string? err = writer.TakeWriterLease(cache, [0UL]);
        Assert.NotNull(err);
        Assert.Contains("could not be reopened", err, StringComparison.Ordinal);
        Assert.True(writer.IsPoisoned);
        Assert.True(survivor.IsPoisoned);
        Assert.False(survivor.Writable);

        // Surviving reader must return clean TransferStatus.Failed / FileOperationResult(false) instead of ObjectDisposedException.
        byte[] buf = new byte[4096];
        TransferReceipt read = survivor.ReadAt(0, buf);
        Assert.Equal(TransferStatus.Failed, read.Status);
        Assert.Equal(survivor.Incarnation, read.FileIncarnation);
        Assert.Equal(0UL, read.ProvenPrefixBytes);

        TransferReceipt write = survivor.WriteAt(0, buf);
        Assert.Equal(TransferStatus.Failed, write.Status);
        Assert.Null(write.PossibleEffect);

        Assert.False(survivor.Flush().Succeeded);
        Assert.False(survivor.SetExtent(8192).Succeeded);
        Assert.Equal(0UL, survivor.GetExtent());
        Assert.NotNull(survivor.TakeWriterLease(cache, [0UL]));

        // A new opener on the same path must not join the poisoned backing.
        using SessionFile fresh = SessionFile.OpenReader(path, out OpenResult freshOpened)!;
        Assert.True(freshOpened.Succeeded);
        Assert.False(fresh.IsPoisoned);
        Assert.Equal(TransferStatus.Complete, fresh.ReadAt(0, buf).Status);
    }

    [Fact]
    public void Item1_SessionFile_RestoreUnderLock_And_ReleaseDowngrade_RejectForeignFileIdentity()
    {
        string pathA = TempPath(".accdb");
        string pathB = TempPath(".accdb");
        byte[] fixtureBytes = CalcDb.Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(EditFixture);
        File.WriteAllBytes(pathA, fixtureBytes);
        File.WriteAllBytes(pathB, fixtureBytes);

        // 1a) RestoreUnderLock returns a different real file -> foreign FileId rejected and backing poisoned.
        using (SessionFile holder = SessionFile.OpenReader(pathA, out _)! )
        using (SessionFile survivor = SessionFile.OpenReader(pathA, out _)!)
        {
            PageCache cache = holder.CreateCache(FormatDescriptor.Jet4Family.PageSize, 32);
            using (PagePin? p0 = cache.Pin(0).Pin)
            {
                Assert.NotNull(p0);
            }
            holder.ReopenForTest = (_, admission) =>
                admission == Admission.SingleWriterShareRead
                    ? new OpenResult(null, 32, true)
                    : WindowsFile.Open(pathB, Admission.ReaderOnly);

            string? err = holder.TakeWriterLease(cache, [0UL]);
            Assert.NotNull(err);
            Assert.Contains("another file object", err, StringComparison.Ordinal);
            Assert.True(survivor.IsPoisoned);
            byte[] buf = new byte[4096];
            Assert.Equal(TransferStatus.Failed, survivor.ReadAt(0, buf).Status);
        }

        // 1b) Release writer-lease downgrade returns a foreign file -> disposed & poisoned, surviving reader sees Failed.
        using (SessionFile survivor = SessionFile.OpenReader(pathA, out _)!)
        {
            using (SessionFile writer = SessionFile.OpenReader(pathA, out _)!)
            {
                PageCache cache = writer.CreateCache(FormatDescriptor.Jet4Family.PageSize, 32);
                using (PagePin? p0 = cache.Pin(0).Pin)
                {
                    Assert.NotNull(p0);
                }
                Assert.Null(writer.TakeWriterLease(cache, [0UL]));
                Assert.True(writer.Writable);

                writer.ReopenForTest = (_, admission) =>
                    admission == Admission.ReaderOnly
                        ? WindowsFile.Open(pathB, Admission.ReaderOnly)
                        : WindowsFile.Open(pathA, admission);
            }

            Assert.True(survivor.IsPoisoned);
            Assert.False(survivor.Writable);
            byte[] buf = new byte[4096];
            Assert.Equal(TransferStatus.Failed, survivor.ReadAt(0, buf).Status);
        }

        // 1c) Release writer-lease downgrade fails to reopen -> poisoned cleanly without ObjectDisposedException.
        using (SessionFile survivor = SessionFile.OpenReader(pathA, out _)!)
        {
            using (SessionFile writer = SessionFile.OpenReader(pathA, out _)!)
            {
                PageCache cache = writer.CreateCache(FormatDescriptor.Jet4Family.PageSize, 32);
                using (PagePin? p0 = cache.Pin(0).Pin)
                {
                    Assert.NotNull(p0);
                }
                Assert.Null(writer.TakeWriterLease(cache, [0UL]));
                writer.ReopenForTest = static (_, _) => new OpenResult(null, 5, false);
            }

            Assert.True(survivor.IsPoisoned);
            byte[] buf = new byte[4096];
            Assert.Equal(TransferStatus.Failed, survivor.ReadAt(0, buf).Status);
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-031 — VT_BYREF / VT_BYREF|VT_VARIANT lookup, null guards, Identity
    // -------------------------------------------------------------------------

    [Fact]
    public void Item2_CollectionLookup_ByRefVariant_And_NullByRefGuards_WorkAcrossDaoAndIdentity()
    {
        var names = new CollectionNames(["First", "Table1", "Third"]);

        // VT_BYREF|VT_VARIANT -> VT_BSTR "Table1" finds ordinal 1.
        using OwnedVariant bstrTable1 = OwnedVariant.FromText("Table1");
        NativeVariant refToTable1 = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)bstrTable1.Pointer };
        Assert.Equal(1, CollectionLookup.Find((nint)(&refToTable1), names, out bool objIdx1));
        Assert.False(objIdx1);

        // VT_BYREF|VT_VARIANT -> VT_BSTR "[Table1]" finds ordinal 1 via bracket fallback.
        using OwnedVariant bstrBracket = OwnedVariant.FromText("[Table1]");
        NativeVariant refToBracket = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)bstrBracket.Pointer };
        Assert.Equal(1, CollectionLookup.FindWithBracketFallback((nint)(&refToBracket), names, out bool objIdxBracket));
        Assert.False(objIdxBracket);

        // VT_BYREF|VT_VARIANT -> VT_BSTR "0" must NOT coerce to ordinal 0 (DAO 3265).
        using OwnedVariant bstrZero = OwnedVariant.FromText("0");
        NativeVariant refToZero = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)bstrZero.Pointer };
        Assert.Null(CollectionLookup.Find((nint)(&refToZero), names, out bool objIdxZero));
        Assert.False(objIdxZero);

        // VT_BYREF|VT_VARIANT -> VT_DISPATCH sets objectIndex = true (DAO 3421).
        NativeVariant innerDisp = new() { Vt = (ushort)VarType.Dispatch, Pointer = 0 };
        NativeVariant refToDisp = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerDisp) };
        Assert.Null(CollectionLookup.Find((nint)(&refToDisp), names, out bool objIdxDisp));
        Assert.True(objIdxDisp);

        // Null ByRef pointers never AV.
        foreach (VarType vt in new[] { VarType.Bool, VarType.Bstr, VarType.Variant, VarType.Dispatch, VarType.I4 })
        {
            NativeVariant nullRef = new() { Vt = (ushort)(VarType.ByRef | vt), Pointer = 0 };
            Assert.Null(CollectionLookup.Find((nint)(&nullRef), names, out bool objIdxNull));
            Assert.False(objIdxNull);
            Assert.Null(CollectionLookup.FindWithBracketFallback((nint)(&nullRef), names, out _));
        }

        // End-to-end DAO TableDefs.Item with VT_BYREF|VT_VARIANT: "Table1" succeeds, "0" -> 3265, db -> 3421.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Table1 (ID COUNTER CONSTRAINT PK_T1 PRIMARY KEY, V LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO Table1 (V) VALUES (42)", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));

        MemberDecl itemMember = tdfs.Declaration.Member("Item", InvokeKind.PropertyGet);
        CallResult foundTd = tdfs.Run(itemMember, [(nint)(&refToTable1)]);
        Assert.Null(foundTd.Failure);
        Assert.Equal("Table1", TextValue(Ok(Get(Recover<DispatchObject>(foundTd), "Name"))));

        CallResult digitTd = tdfs.Run(itemMember, [(nint)(&refToZero)]);
        Assert.NotNull(digitTd.Failure);
        Assert.Equal(3265, digitTd.Failure!.Number);

        NativeVariant dbObjInner = new() { Vt = (ushort)VarType.Dispatch, Pointer = db.Head(0) };
        NativeVariant refToDbObj = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&dbObjInner) };
        CallResult objTd = tdfs.Run(itemMember, [(nint)(&refToDbObj)]);
        Assert.NotNull(objTd.Failure);
        Assert.Equal(3421, objTd.Failure!.Number);

        // IdentityRecordsetObject.FindField rejects VT_BYREF|VT_BSTR "" and VT_BYREF|VT_VARIANT->"" when unaliased.
        IdentityRecordsetObject idRsUnaliased = Recover<IdentityRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT @@IDENTITY", DbOpenSnapshot)));
        using OwnedVariant emptyBstr = OwnedVariant.FromText("");
        nint emptyBstrPtr = emptyBstr.Pointer->Pointer;
        NativeVariant byRefEmptyBstr = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&emptyBstrPtr) };
        NativeVariant byRefVarEmptyBstr = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)emptyBstr.Pointer };
        NativeVariant nullByRef = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = 0 };
        Assert.Null(idRsUnaliased.FindField((nint)(&byRefEmptyBstr), out _));
        Assert.Null(idRsUnaliased.FindField((nint)(&byRefVarEmptyBstr), out _));
        Assert.Null(idRsUnaliased.FindField((nint)(&nullByRef), out _));
        Ok(Method(idRsUnaliased, "Close"));

        // Aliased SELECT @@IDENTITY AS LastId resolves via VT_BYREF|VT_VARIANT -> "LastId".
        IdentityRecordsetObject idRsAliased = Recover<IdentityRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS LastId", DbOpenSnapshot)));
        using OwnedVariant lastIdBstr = OwnedVariant.FromText("LastId");
        NativeVariant byRefVarAlias = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)lastIdBstr.Pointer };
        Assert.Equal(0, idRsAliased.FindField((nint)(&byRefVarAlias), out _));
        Ok(Method(idRsAliased, "Close"));
    }

    [Fact]
    public void Item2_AdoLookup_AdoErrors_ArgsObjectOf_And_AggregatedIdentity()
    {
        string[] names = ["Alpha", "Beta"];

        // AdoLookup with VT_BYREF|VT_I4, VT_BYREF|VT_BSTR, VT_BYREF|VT_VARIANT, and null ByRef.
        int idxVal = 1;
        NativeVariant byRefI4 = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&idxVal) };
        Assert.Equal(AdoLookup.Outcome.Found, AdoLookup.Find((nint)(&byRefI4), names, out int ord1));
        Assert.Equal(1, ord1);

        using OwnedVariant bstrBeta = OwnedVariant.FromText("Beta");
        NativeVariant byRefVarBeta = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)bstrBeta.Pointer };
        Assert.Equal(AdoLookup.Outcome.Found, AdoLookup.Find((nint)(&byRefVarBeta), names, out int ord2));
        Assert.Equal(1, ord2);

        NativeVariant nullByRefI4 = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = 0 };
        Assert.Equal(AdoLookup.Outcome.NotAsked, AdoLookup.Find((nint)(&nullByRefI4), names, out _));

        // AdoErrorsObject.Item with VT_BYREF|VT_I4, VT_BYREF|VT_VARIANT->I2, and null ByRef.
        var errors = new AdoErrorsObject();
        try
        {
            errors.Replace(new AdoErrorEntry(1234, "Src", "Desc", "", 0, null, null));
            MemberDecl errItem = errors.Declaration.Member("Item", InvokeKind.PropertyGet);

            int zero = 0;
            NativeVariant byRefZero = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&zero) };
            CallResult ok0 = errors.Run(errItem, [(nint)(&byRefZero)]);
            Assert.Null(ok0.Failure);
            Assert.Equal(1234, Int32Value(Ok(Get(Recover<DispatchObject>(ok0), "Number"))));

            NativeVariant innerI2 = new() { Vt = (ushort)VarType.I2, Int64 = 0 };
            NativeVariant byRefVarI2 = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerI2) };
            CallResult ok1 = errors.Run(errItem, [(nint)(&byRefVarI2)]);
            Assert.Null(ok1.Failure);
            Assert.Equal(1234, Int32Value(Ok(Get(Recover<DispatchObject>(ok1), "Number"))));

            CallResult nullRes = errors.Run(errItem, [(nint)(&nullByRefI4)]);
            Assert.NotNull(nullRes.Failure);
            Assert.Equal(FailureKind.NotImplemented, nullRes.Failure!.Kind);
        }
        finally
        {
            errors.Release();
        }

        // Args.ObjectOf<T> & AdoArgs.IsObject: null ByRef never AVs; VT_BYREF|VT_VARIANT resolves; aggregated non-delegating IUnknown resolves; ComObject.Identity returns outer.
        NativeVariant nullByRefDisp = new() { Vt = (ushort)(VarType.ByRef | VarType.Dispatch), Pointer = 0 };
        Assert.Null(Args.ObjectOf<AdoConnectionObject>((nint)(&nullByRefDisp)));
        Assert.True(CalcDb.Com.Ado.AdoArgs.IsObject((nint)(&nullByRefDisp)));

        NativeVariant nullByRefVariant = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = 0 };
        Assert.False(CalcDb.Com.Ado.AdoArgs.IsObject((nint)(&nullByRefVariant)));

        var outer = new SyntheticOuterUnknown();
        nint innerUnk = 0;
        try
        {
            Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, outer.Head(0), ComIids.IUnknown, &innerUnk));
            Assert.NotEqual(0, innerUnk);

            // Args.ObjectOf<AdoConnectionObject> recognizes NonDelegating IUnknown directly and via VT_BYREF|VT_VARIANT.
            NativeVariant unkVal = new() { Vt = (ushort)VarType.Unknown, Pointer = innerUnk };
            AdoConnectionObject? recoveredDirect = Args.ObjectOf<AdoConnectionObject>((nint)(&unkVal));
            Assert.NotNull(recoveredDirect);

            NativeVariant refToUnk = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&unkVal) };
            AdoConnectionObject? recoveredByRefVar = Args.ObjectOf<AdoConnectionObject>((nint)(&refToUnk));
            Assert.Same(recoveredDirect, recoveredByRefVar);
            Assert.True(CalcDb.Com.Ado.AdoArgs.IsObject((nint)(&refToUnk)));

            // Aggregated ComObject.Identity must return the controlling outer IUnknown, not internal _heads.
            Assert.Equal(outer.Head(0), recoveredDirect!.Identity);
            Assert.NotEqual(recoveredDirect.Head(0), recoveredDirect.Identity);
        }
        finally
        {
            if (innerUnk != 0)
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)innerUnk)[2])(innerUnk);
            }
            outer.Release();
        }
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-031 — Null-pointer guards across [UnmanagedCallersOnly] entries
    // -------------------------------------------------------------------------

    [Fact]
    public void Item3_UnmanagedCallersOnly_NullPointerGuards_ReturnEPointerWithoutAvOrSideEffects()
    {
        var probe = new SideEffectProbe();
        nint disp = probe.Head(0);
        try
        {
            // 3a) DualEntries.QueryInterface: null iid -> E_POINTER and zeroes *result; null result -> E_POINTER.
            nint outPtr = unchecked((nint)0x12345678L);
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)disp)[0])(disp, null, &outPtr));
            Assert.Equal(0, outPtr);
            Guid unkIid = ComIids.IUnknown;
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)disp)[0])(disp, &unkIid, null));

            // 3b) DualEntries.GetIDsOfNames: count > 0 with null names or null ids -> E_POINTER.
            int dispId = 0;
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)disp)[5])(disp, null, null, 1, 0, &dispId));
            fixed (char* nameChars = "Errors")
            {
                char* pName = nameChars;
                Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)disp)[5])(disp, null, &pName, 1, 0, null));
            }

            // 3c) TypedCall.Run: null retval on non-VT_VOID member returns E_POINTER BEFORE running side effects!
            MemberDecl errorsProp = DaoTypes.DBEngine.Member("Errors", InvokeKind.PropertyGet);
            Assert.Equal(HResults.E_POINTER, TypedCall.Run(disp, DaoTypes.DBEngine, errorsProp.Slot, null, 0, 0));
            Assert.Equal(0, probe.SideEffectCount);

            // 3d) TypedCall.Run: null raw when count > 0, and null raw[k] for VT_VARIANT param return E_POINTER without AV!
            MemberDecl openDb = DaoTypes.DBEngine.Member("OpenDatabase", InvokeKind.Method);
            nint dummyOut = 0;
            Assert.Equal(HResults.E_POINTER, TypedCall.Run(disp, DaoTypes.DBEngine, openDb.Slot, null, 1, (nint)(&dummyOut)));
            ulong* rawWithNullVariant = stackalloc ulong[4];
            rawWithNullVariant[0] = 0; // Name (BSTR)
            rawWithNullVariant[1] = 0; // Options (VT_VARIANT -> null pointer!)
            rawWithNullVariant[2] = 0;
            rawWithNullVariant[3] = 0;
            Assert.Equal(HResults.E_POINTER, TypedCall.Run(disp, DaoTypes.DBEngine, openDb.Slot, rawWithNullVariant, 4, (nint)(&dummyOut)));
            Assert.Equal(0, probe.SideEffectCount);

            // 3d-2) DispatchObject.Invoke: null Args/NamedArgs when counts > 0 -> E_POINTER; NamedArgCount > ArgCount -> E_INVALIDARG.
            DispParams nullArgsDp = new() { Args = 0, NamedArgs = 0, ArgCount = 1, NamedArgCount = 0 };
            Assert.Equal(HResults.E_POINTER, probe.Invoke(openDb.MemberId, (ushort)InvokeKind.Method, &nullArgsDp, null, null, null));
            NativeVariant dummyArg = default;
            DispParams nullNamedDp = new() { Args = (nint)(&dummyArg), NamedArgs = 0, ArgCount = 1, NamedArgCount = 1 };
            Assert.Equal(HResults.E_POINTER, probe.Invoke(openDb.MemberId, (ushort)InvokeKind.Method, &nullNamedDp, null, null, null));
            DispParams tooManyNamedDp = new() { Args = 0, NamedArgs = 0, ArgCount = 0, NamedArgCount = 1 };
            Assert.Equal(HResults.E_INVALIDARG, probe.Invoke(openDb.MemberId, (ushort)InvokeKind.Method, &tooManyNamedDp, null, null, null));
            Assert.Equal(0, probe.SideEffectCount);
        }
        finally
        {
            probe.Release();
        }

        // 3e) ComObject.NonDelegating.QueryInterfaceEntry: null iid -> E_POINTER, null result -> E_POINTER.
        var outer = new SyntheticOuterUnknown();
        nint innerUnk = 0;
        try
        {
            Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, outer.Head(0), ComIids.IUnknown, &innerUnk));
            nint outPtr = unchecked((nint)0x55AA55AAL);
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)innerUnk)[0])(innerUnk, null, &outPtr));
            Assert.Equal(0, outPtr);
            Guid unkIid = ComIids.IUnknown;
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)innerUnk)[0])(innerUnk, &unkIid, null));
        }
        finally
        {
            if (innerUnk != 0)
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)innerUnk)[2])(innerUnk);
            }
            outer.Release();
        }

        // 3f) ClassFactory.CreateInstanceEntry: null iid -> E_POINTER and zeroes *result; null result -> E_POINTER.
        nint factory = 0;
        Assert.Equal(HResults.S_OK, ActivationProfile.GetClassObject(ActivationProfile.OwnDBEngine.Clsid, ComIids.IClassFactory, &factory));
        try
        {
            nint created = unchecked((nint)0xBEEFBEEFL);
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3])(factory, 0, null, &created));
            Assert.Equal(0, created);
            Guid unkIid = ComIids.IUnknown;
            Assert.Equal(HResults.E_POINTER, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3])(factory, 0, &unkIid, null));
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)factory)[2])(factory);
        }
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-031 — Companion ADOX ITypeInfo
    // -------------------------------------------------------------------------

    [Fact]
    public void Item4_CompanionAdox_GetTypeInfo_ResolvesCleanlyWithoutClobberingBuildFailureStep()
    {
        string? failureStepBefore = TypeLibrary.BuildFailureStep;

        nint catalogPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &catalogPtr));
        AdoxCatalogObject catalog = (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, catalogPtr));

        AdoxTablesObject tables = Recover<AdoxTablesObject>(Ok(Get(catalog, "Tables")));
        nint tablePtr = 0;
        Assert.Equal(HResults.S_OK, AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &tablePtr));
        AdoxTableObject table = (AdoxTableObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, tablePtr));
        AdoxColumnsObject columns = Recover<AdoxColumnsObject>(Ok(Get(table, "Columns")));
        Ok(Method(columns, "Append", "Id", 3));
        AdoxColumnObject column = Recover<AdoxColumnObject>(Ok(Get(columns, "Item", "Id")));

        (DispatchObject Obj, InterfaceDecl Decl)[] targets =
        [
            (catalog, AdoxTypes.Catalog),
            (tables, AdoxTypes.Tables),
            (table, AdoxTypes.Table),
            (columns, AdoxTypes.Columns),
            (column, AdoxTypes.Column),
        ];

        foreach ((DispatchObject obj, InterfaceDecl decl) in targets)
        {
            nint head = obj.Head(0);
            uint tiCount = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint*, int>)(*(nint**)head)[3])(head, &tiCount));
            Assert.Equal(1u, tiCount);

            nint ti = 0;
            int hr = ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)head)[4])(head, 0, 0, &ti);
            Assert.Equal(HResults.S_OK, hr);
            Assert.NotEqual(0, ti);
            try
            {
                nint ta = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)ti)[3])(ti, &ta));
                Assert.Equal(decl.Iid, *(Guid*)ta);
                ((delegate* unmanaged<nint, nint, void>)(*(nint**)ti)[19])(ti, ta);
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)ti)[2])(ti);
            }
        }

        // Primary libraries still work and BuildFailureStep was never clobbered.
        Assert.Equal(failureStepBefore, TypeLibrary.BuildFailureStep);
        nint daoTi = 0;
        Assert.Equal(HResults.S_OK, TypeLibrary.TypeInfoOf(DaoTypes.DBEngine, &daoTi));
        ((delegate* unmanaged<nint, uint>)(*(nint**)daoTi)[2])(daoTi);
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-031 — CostCounterExport.Json self-contamination & ADO wrappers
    // -------------------------------------------------------------------------

    [Fact]
    public void Item5_CostCounterExport_DoesNotSelfContaminate_And_AdoDoesNotInflateDaoWrappers()
    {
        // Warm CostCounters.Current and serializer first, then take two consecutive snapshots with zero work between them.
        _ = CostCounterExport.Json();
        byte[] snap1 = CostCounterExport.Json();
        byte[] snap2 = CostCounterExport.Json();

        long alloc1 = ReadCounter(snap1, "managed.allocated-bytes");
        long alloc2 = ReadCounter(snap2, "managed.allocated-bytes");
        Assert.Equal(alloc1, alloc2);

        // Creating ADO / ADOX wrappers must NOT inflate dao.wrappers.created.
        long daoWrappersBefore = CostCounters.Current.WrappersCreated;
        nint cnPtr = 0, cmdPtr = 0, strmPtr = 0, catPtr = 0;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, ComIids.IDispatch, &cnPtr));
        Assert.Equal(HResults.S_OK, AdoCommandObject.Create(AdoBinding, 0, ComIids.IDispatch, &cmdPtr));
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, ComIids.IDispatch, &strmPtr));
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, ComIids.IDispatch, &catPtr));
        try
        {
            Assert.Equal(daoWrappersBefore, CostCounters.Current.WrappersCreated);
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)catPtr)[2])(catPtr);
            ((delegate* unmanaged<nint, uint>)(*(nint**)strmPtr)[2])(strmPtr);
            ((delegate* unmanaged<nint, uint>)(*(nint**)cmdPtr)[2])(cmdPtr);
            ((delegate* unmanaged<nint, uint>)(*(nint**)cnPtr)[2])(cnPtr);
        }

        // Creating a DAO wrapper DOES increment dao.wrappers.created.
        DBEngineObject eng = CreateDaoEngine();
        Assert.NotNull(eng);
        Assert.True(CostCounters.Current.WrappersCreated > daoWrappersBefore);
    }

    private static long ReadCounter(byte[] jsonUtf8, string counterName)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonUtf8);
        foreach (JsonElement item in doc.RootElement.GetProperty("counters").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() == counterName)
            {
                return item.GetProperty("value").GetInt64();
            }
        }
        throw new InvalidOperationException($"Counter '{counterName}' not found.");
    }

    // -------------------------------------------------------------------------
    // 6. Cluster B — Wave 104 COM Caller Wiring (BUG-CRB-033, BUG-CRB-037)
    // -------------------------------------------------------------------------

    [Fact]
    public void Item6a_OverlayQueriesAndCheckConstraints_VisibleBeforeCommitAcrossDaoAdoAndOdbc()
    {
        // Seed one ACCDB with table T, CHECK constraint CK_POS (N > 0), table T_DML (with 1 seeded row), and saved queries Q_DEL + Q_KEEP.
        string daoPath = TempPath(".accdb");
        {
            DatabaseObject seed = CreateDaoDatabase(daoPath);
            Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG, N LONG)", 128));
            Ok(Method(seed, "Execute", "CREATE TABLE T_DML (ID LONG)", 128));
            Ok(Method(seed, "Execute", "INSERT INTO T_DML (ID) VALUES (1)", 128));
            Ok(Method(seed, "Close"));

            AdoConnectionObject seedAdo = CreateAdoConnection();
            Ok(Method(seedAdo, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={daoPath};"));
            Ok(Method(seedAdo, "Execute", "ALTER TABLE T ADD CONSTRAINT CK_POS CHECK (N > 0)"));
            Ok(Method(seedAdo, "Close"));

            DBEngineObject seedEng = CreateDaoEngine();
            DatabaseObject seedQ = Recover<DatabaseObject>(Ok(Method(seedEng, "OpenDatabase", daoPath)));
            Ok(Method(seedQ, "CreateQueryDef", "Q_DEL", "SELECT ID, N FROM T"));
            Ok(Method(seedQ, "CreateQueryDef", "Q_KEEP", "SELECT ID FROM T"));
            Ok(Method(seedQ, "Close"));
        }

        // 1) DAO: delete Q_DEL inside BeginTrans -> DatabaseObject.Queries reads MSysQueries from overlay (no orphan rows!),
        //    and DatabaseObject.EditContext (HasActiveOverlaySchema == true) reads CHECK constraints through overlay.
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", daoPath)));
        Ok(Method(eng, "BeginTrans"));
        DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Ok(Method(qdefs, "Delete", "Q_DEL"));

        QueryCatalog? daoQueries = db.Queries;
        Assert.NotNull(daoQueries);
        Assert.DoesNotContain(daoQueries!.Queries, q => string.Equals(q.Name, "Q_DEL", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(daoQueries.Queries, q => string.Equals(q.Name, "Q_KEEP", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(daoQueries.Orphans); // Without overlay on QueryCatalog.Read, deleted Q_DEL's MSysQueries rows leak as Orphans!

        // EditContext under HasActiveOverlaySchema compiles CK_POS via CheckConstraintCatalog.Read(..., overlay).
        CatalogEntry tEntry = db.Catalog.LocalTables(db.Format).Single(e => e.Name == "T");
        TableEditContext? overlayEditCtx = db.EditContext(tEntry, out string? editCtxErr);
        Assert.Null(editCtxErr);
        Assert.NotNull(overlayEditCtx);
        Failure txnCheckRefusal = Fail(Method(db, "Execute", "INSERT INTO T (ID, N) VALUES (1, 10)", 128));
        Assert.Equal(FailureKind.NotModelled, txnCheckRefusal.Kind);
        Assert.Contains("CK_POS", txnCheckRefusal.Description, StringComparison.Ordinal);

        // Verify ComDatabaseSession overlay helpers (ReadQueries, CheckConstraints, OpenSchemaWriter) accept PrivateOverlay cleanly.
        PrivateOverlay? daoOverlay = db.Workspace.Transactions.OverlayOf(db.Cache);
        Assert.NotNull(daoOverlay);
        QueryCatalog? sessionOverlayQueries = db.Session.ReadQueries(out string? sqErr, daoOverlay, db.Catalog);
        Assert.Null(sqErr);
        Assert.NotNull(sessionOverlayQueries);
        Assert.Empty(sessionOverlayQueries!.Orphans);
        IReadOnlyList<CheckConstraintCatalogEntry>? sessionOverlayChecks = db.Session.CheckConstraints(out string? scErr, daoOverlay, db.Catalog);
        Assert.Null(scErr);
        Assert.NotNull(sessionOverlayChecks);
        Assert.Contains(sessionOverlayChecks!, c => string.Equals(c.Name, "CK_POS", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(db.Session.OpenSchemaWriter(out string? swErr, daoOverlay, db.Catalog));
        Assert.Null(swErr);

        Ok(Method(eng, "Rollback"));
        Assert.Contains(db.Queries!.Queries, q => string.Equals(q.Name, "Q_DEL", StringComparison.OrdinalIgnoreCase));

        // Gate 4 Finding 1 regression: DML preceding the first DDL inside BeginTrans creates a PrivateOverlay while
        // HasActiveOverlaySchema is still false; DatabaseObject.OpenSchemaWriter must pass that active overlay so the
        // first DDL sees uncommitted DML/extent rather than stale committed pages.
        Ok(Method(eng, "BeginTrans"));
        Ok(Method(db, "Execute", "INSERT INTO T_DML (ID) VALUES (77)", 128));
        Assert.NotNull(db.Workspace.Transactions.OverlayOf(db.Cache));
        SchemaWriter? writerAfterDml = db.OpenSchemaWriter(out string? dmlSwErr);
        Assert.NotNull(writerAfterDml);
        Assert.Null(dmlSwErr);
        SchemaOutcome ddlAfterDml = writerAfterDml!.DeleteQueryDef(db.Workspace.Transactions, "Q_DEL", out _);
        Assert.True(ddlAfterDml.Succeeded, ddlAfterDml.Refused?.NotWritten ?? ddlAfterDml.Accepted.Detail);
        db.SqlSchemaPublished(ddlAfterDml.ExtentPages);
        Assert.Empty(db.Queries!.Orphans);
        Ok(Method(eng, "Rollback"));
        Ok(Method(db, "Close"));

        // 2) ADO: delete Q_DEL inside transaction overlay -> AdoOpenSession.Queries reads MSysQueries from overlay (zero OrphanRows)
        //    and AdoOpenSession.CheckConstraints delegates to shared CheckConstraintCatalog.Read(..., overlay).
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={daoPath};"));
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        SchemaWriter? adoWriter = cn.OpenSession!.OpenSchemaWriter(out string? adoSwErr);
        Assert.NotNull(adoWriter);
        Assert.Null(adoSwErr);
        SchemaOutcome adoDel = adoWriter!.DeleteQueryDef(cn.OpenSession.Transactions, "Q_DEL", out _);
        Assert.True(adoDel.Succeeded, adoDel.Refused?.NotWritten ?? adoDel.Accepted.Detail);
        cn.OpenSession.SqlSchemaPublished(adoDel.ExtentPages);

        QueryCatalog? adoQueries = cn.OpenSession.Queries;
        Assert.NotNull(adoQueries);
        Assert.DoesNotContain(adoQueries!.Queries, q => string.Equals(q.Name, "Q_DEL", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(adoQueries.Orphans);
        IReadOnlyList<CheckConstraintCatalogEntry>? adoChecks = cn.OpenSession.CheckConstraints(out string? adoCkErr);
        Assert.Null(adoCkErr);
        Assert.Contains(adoChecks!, c => string.Equals(c.Name, "CK_POS", StringComparison.OrdinalIgnoreCase));
        Ok(Method(cn, "RollbackTrans"));
        Ok(Method(cn, "Close"));

        // 3) ODBC: delete Q_DEL inside manual transaction overlay -> OdbcOpenDatabase.Queries reads MSysQueries from overlay (zero OrphanRows).
        Assert.True(OdbcOpenDatabase.TryOpen(daoPath, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
        Assert.NotNull(odbcDb);
        using (odbcDb)
        {
            Assert.Null(odbcDb.Transactions.BeginTrans(out MutationOpen odbcOpen, out _));
            Assert.Equal(MutationOpen.None, odbcOpen);
            SchemaWriter? odbcWriter = odbcDb.OpenSchemaWriter(out string? odbcSwErr);
            Assert.NotNull(odbcWriter);
            Assert.Null(odbcSwErr);
            SchemaOutcome odbcDel = odbcWriter!.DeleteQueryDef(odbcDb.Transactions, "Q_DEL", out _);
            Assert.True(odbcDel.Succeeded, odbcDel.Refused?.NotWritten ?? odbcDel.Accepted.Detail);
            odbcDb.SqlSchemaPublished(odbcDel.ExtentPages);

            QueryCatalog? odbcQueries = odbcDb.Queries;
            Assert.NotNull(odbcQueries);
            Assert.DoesNotContain(odbcQueries!.Queries, q => string.Equals(q.Name, "Q_DEL", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(odbcQueries.Orphans);
            Assert.True(odbcDb.Transactions.Rollback().Succeeded);
        }
    }

    [Fact]
    public void Item6b_ComplexChildRecordset_CorruptOrOversizedAttachment_ReturnsNotModelledInsteadOfThrowing()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Docs (ID COUNTER CONSTRAINT PK_Docs PRIMARY KEY, Title TEXT(20))", 128));
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tdfs, "Refresh"));
        DispatchObject td = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "Docs")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "Files", 101)))));
        Ok(Method(db, "Execute", "INSERT INTO Docs (Title) VALUES ('d1')", 128));

        // Load a real attachment so the flat table row exists.
        string payloadFile = TempPath(".txt");
        File.WriteAllText(payloadFile, "hello-attachment-payload");
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Docs", DbOpenDynaset)));
        Ok(Method(rs, "Edit"));
        ComplexChildRecordsetObject child = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", "Files"))), "Value")));
        ComplexChildFieldObject fileData = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(child, "Fields"))), "Item", "FileData")));
        Ok(Method(child, "AddNew"));
        Ok(Method(fileData, "LoadFromFile", payloadFile));
        Ok(Method(child, "Update"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Close"));

        // Corrupt the stored FileData blob in the flat table by replacing its declared uncompressed length with > MaxDecompressedBytes (64 MiB + 1).
        CatalogEntry docsEntry = db.Catalog.LocalTables(db.Format).Single(e => e.Name == "Docs");
        ComplexColumnInfo info = ComplexColumnsCatalog.ReadForTable(db.Cache, db.Format, db.Catalog, db.PageCount, docsEntry.Id, out _)!.Single();
        TableDefinition flatTable = ComplexColumnsCatalog.OpenFlatTable(db.Cache, db.Format, info.FlatTableId, out _)!;
        ColumnDescriptor fdCol = flatTable.Columns.Single(c => string.Equals(c.Name, "FileData", StringComparison.OrdinalIgnoreCase));

        byte[] oversizedBlob = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedBlob.AsSpan(0, 4), 1u); // compressedFlag = 1
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedBlob.AsSpan(4, 8), (uint)(AttachmentBlobCodec.MaxDecompressedBytes + 1));
        oversizedBlob[8] = 0x78;
        oversizedBlob[9] = 0x9C;

        CatalogEntry flatEntry = db.Catalog.Entries.Single(e => e.Id == info.FlatTableId);
        TableEditContext flatCtx = db.EditContext(flatEntry, out _)!;
        using (TableCursor flatCursor = TableCursor.Open(new PageSource(db.Cache), db.Format, flatTable, db.PageCount, flatTable.FirstPage, out _)!)
        {
            Assert.Equal(MoveOutcome.Moved, flatCursor.MoveFirst());
            using var frame = new EditFrame(flatCtx, flatCursor, db.Workspace.Transactions);
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(fdCol, new NativeValue(NativeKind.LongBinary) { Bytes = oversizedBlob }).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }

        // Reading FileData.Value and calling FileData.SaveToFile must surface FailureKind.NotModelled (NotModelled.AttachmentBlobTooLarge), NOT throw/Defect!
        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Docs", DbOpenSnapshot)));
        ComplexChildRecordsetObject child2 = Recover<ComplexChildRecordsetObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs2, "Fields"))), "Item", "Files"))), "Value")));
        ComplexChildFieldObject fileData2 = Recover<ComplexChildFieldObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(child2, "Fields"))), "Item", "FileData")));

        CallResult valRes = Get(fileData2, "Value");
        Assert.NotNull(valRes.Failure);
        Assert.Equal(FailureKind.NotModelled, valRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentBlobTooLarge:", valRes.Failure.Description, StringComparison.Ordinal);

        string saveDest = TempPath(".bin");
        CallResult saveRes = Method(fileData2, "SaveToFile", saveDest);
        Assert.NotNull(saveRes.Failure);
        Assert.Equal(FailureKind.NotModelled, saveRes.Failure!.Kind);
        Assert.StartsWith("NotModelled.AttachmentBlobTooLarge:", saveRes.Failure.Description, StringComparison.Ordinal);
        Assert.False(File.Exists(saveDest));
        Ok(Method(rs2, "Close"));
    }

    [Fact]
    public void Item6c_BeginTrans_NonThrowingMutationOpen_SurfacedAcrossDaoAdoOleDbAndOdbc()
    {
        static PageCache DummyCache(ulong incarnation) =>
            new(new ImagePageSource(new byte[4096], 4096), incarnation, 4096, 8);

        static void QueueMultiFileDeferredCloseEdits(TransactionCoordinator tx)
        {
            PageEdit whole = new(0u, new WholePage(new byte[4096]), PageRole.Catalog);
            tx.AppendDeferredCloseEdits(DummyCache(101), [whole]);
            tx.AppendDeferredCloseEdits(DummyCache(102), [whole]);
        }

        // 6c-1) DAO WorkspaceObject.BeginTrans -> EditPublication.Open (NotModelled, no BeginTransRefusalException).
        string daoPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(daoPath);
        QueueMultiFileDeferredCloseEdits(db.Workspace.Transactions);
        CallResult daoBegin = db.Workspace.BeginTrans();
        Assert.NotNull(daoBegin.Failure);
        Assert.Equal(FailureKind.NotModelled, daoBegin.Failure!.Kind);
        Assert.Contains("MultiFileDeferredCloseFlush", daoBegin.Failure.Description, StringComparison.Ordinal);

        // 6c-2) ADO ConnectionObject.BeginTrans -> AdoEditErrors.MapOpen (NotModelled, no BeginTransRefusalException).
        string adoPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(adoPath);
        Ok(Method(seed, "Close"));
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={adoPath};"));
        QueueMultiFileDeferredCloseEdits(cn.OpenSession!.Transactions);
        CallResult adoBegin = Method(cn, "BeginTrans");
        Assert.NotNull(adoBegin.Failure);
        Assert.Equal(FailureKind.NotModelled, adoBegin.Failure!.Kind);
        Assert.Contains("MultiFileDeferredCloseFlush", adoBegin.Failure.Description, StringComparison.Ordinal);
        Ok(Method(cn, "Close"));

        // 6c-3) OLE DB OleDbSessionObject ITransactionLocal::StartTransaction -> XACT_E_NOTSUPPORTED + LastRefusalReason (no throw).
        nint dsPtr = 0;
        Assert.Equal(HResults.S_OK, OleDbDataSourceObject.CreateOwn(Host.HostAnchor.Standalone, 0, OleDbIids.IDBInitialize, &dsPtr));
        OleDbDataSourceObject ds = ComObject.Recover<OleDbDataSourceObject>(dsPtr);
        try
        {
            using OwnedVariant dsVal = OwnedVariant.FromText(adoPath);
            DbProp prop = new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = *dsVal.Pointer,
            };
            DbPropSet propSet = new()
            {
                PropertySetGuid = OleDbPropSetGuids.DbInit,
                PropertyCount = 1,
                Properties = &prop,
            };
            nint propsHead = ds.Head(1); // IDBProperties (slot 5 = SetProperties)
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, DbPropSet*, int>)(*(nint**)propsHead)[5])(propsHead, 1, &propSet));
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)dsPtr)[3])(dsPtr)); // IDBInitialize::Initialize

            nint sessPtr = 0;
            nint createSessHead = ds.Head(2); // IDBCreateSession
            Guid txLocalIid = OleDbIids.ITransactionLocal;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)(*(nint**)createSessHead)[3])(createSessHead, 0, &txLocalIid, &sessPtr));
            OleDbSessionObject session = ComObject.Recover<OleDbSessionObject>(sessPtr);
            try
            {
                QueueMultiFileDeferredCloseEdits(session.Transactions);
                uint level = 99;
                int hr = ((delegate* unmanaged<nint, int, uint, nint, uint*, int>)(*(nint**)sessPtr)[7])(
                    sessPtr, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, &level);
                Assert.Equal(OleDbHResults.XACT_E_NOTSUPPORTED, hr);
                Assert.Contains("MultiFileDeferredCloseFlush", session.LastRefusalReason, StringComparison.Ordinal);
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)sessPtr)[2])(sessPtr);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)dsPtr)[2])(dsPtr);
        }

        // 6c-4) ODBC OdbcTransactionManager.EnsureManualTransactionStarted -> false + LastRefusalReason + HY000 diagnostic.
        Assert.True(OdbcOpenDatabase.TryOpen(adoPath, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
        Assert.NotNull(odbcDb);
        using (odbcDb)
        {
            QueueMultiFileDeferredCloseEdits(odbcDb.Transactions);
            var env = new OdbcEnvironmentHandle(1);
            var dbc = new OdbcConnectionHandle(2, env)
            {
                Database = odbcDb,
                State = OdbcConnectionState.Connected,
                Autocommit = OdbcAbiConstants.SQL_AUTOCOMMIT_OFF,
            };
            bool started = OdbcTransactionManager.EnsureManualTransactionStarted(dbc, dbc);
            Assert.False(started);
            Assert.Contains("MultiFileDeferredCloseFlush", dbc.LastRefusalReason, StringComparison.Ordinal);
            Assert.True(dbc.Diagnostics.Count > 0);
            OdbcDiagnosticRecord? diag = dbc.Diagnostics.GetRankedRecord(1);
            Assert.NotNull(diag);
            Assert.Equal("HY000", diag!.SqlState);
        }
    }

    [Fact]
    public void Item6d_ComSqlDatabase_IsQuery_ChecksCatalogEntriesWhenQueriesIsNull()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T1 (ID LONG)", 128));
        Ok(Method(db, "CreateQueryDef", "SavedQ", "SELECT ID FROM T1"));
        Ok(Method(db, "Close"));

        Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: true, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
        Assert.NotNull(odbcDb);
        using (odbcDb)
        {
            var host = new NullQueriesHost(odbcDb);
            using var sqlDb = new ComSqlDatabase(host);

            // Must match Type-5 saved query under TablesContainer with TablesContainerNamesEqual (case + trailing spaces).
            Assert.True(sqlDb.IsQuery("SavedQ"));
            Assert.True(sqlDb.IsQuery("savedq   "));

            // Must NOT wildcard-return true for missing objects or local tables when Queries is null!
            Assert.False(sqlDb.IsQuery("DoesNotExist"));
            Assert.False(sqlDb.IsQuery("T1"));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class SyntheticOuterUnknown : ComObject
    {
        private static readonly nint Vtable = BuildVtable();

        public SyntheticOuterUnknown() : base(Vtable) { }

        protected override int HeadFor(in Guid iid) => -1;

        private static nint BuildVtable()
        {
            nint* t = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            t[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&DualEntries.QueryInterface;
            t[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
            t[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            return (nint)t;
        }
    }

    private sealed class SideEffectProbe : DispatchObject
    {
        private static readonly nint Vtable = DualEntries.Build(DaoTypes.DBEngine);
        private static readonly OperationTable Ops = new OperationTable(DaoTypes.DBEngine)
            .Get("Errors", static (self, _) =>
            {
                ((SideEffectProbe)self).SideEffectCount++;
                return Results.NullObject;
            })
            .Method("OpenDatabase", static (self, _) =>
            {
                ((SideEffectProbe)self).SideEffectCount++;
                return Results.NullObject;
            });

        public int SideEffectCount { get; private set; }

        public SideEffectProbe() : base(DaoTypes.DBEngine, Vtable) { }

        protected override Operation? Find(MemberDecl member) => Ops.Find(member);
    }

    private sealed class NullQueriesHost(ISqlSessionHost inner) : ISqlSessionHost
    {
        public CatalogSnapshot Catalog => inner.Catalog;
        public FormatDescriptor Format => inner.Format;
        public PageCache Cache => inner.Cache;
        public ulong PageCount => inner.PageCount;
        public bool ReadOnly => inner.ReadOnly;
        public TransactionCoordinator Transactions => inner.Transactions;
        public QueryCatalog? Queries => null;

        public ExpressionContext CreateExpressionContext(ExpressionUse use) => inner.CreateExpressionContext(use);
        public TableDefinition? Definition(CatalogEntry entry, out string? failure) => inner.Definition(entry, out failure);
        public TableEditContext? EditContext(CatalogEntry entry, out string? failure) => inner.EditContext(entry, out failure);
        public SchemaWriter? OpenSchemaWriter(out string? failure) => inner.OpenSchemaWriter(out failure);
        public void SqlSchemaPublished(ulong extentPages) => inner.SqlSchemaPublished(extentPages);
        public IReadOnlyList<Relationship>? Relationships(out string? failure) => inner.Relationships(out failure);
        public bool IsTableInUse(string tableName) => inner.IsTableInUse(tableName);
    }
}
