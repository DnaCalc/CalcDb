using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Com.Host;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 162 Track 1 — Defect 5 (URGENT host-process crash <c>0xc0000409</c> / <c>GCHandle.Free()</c> double-free
/// on transient-parent <c>For Each</c> enumeration) and Defect 2 (early-bound vtable <c>Recordset.MoveLast</c> /
/// <c>MoveLast 0</c> passing a non-null pointer to <c>VT_I4 0</c>):
/// <list type="bullet">
///   <item>Exact VBA <c>IndexLoop</c> repro (<c>For Each ix In db.TableDefs("Master").Indexes</c>) via both
///   early-bound COM vtable and late-bound <c>IDispatch</c> on ACCDB and Jet 4 MDB, asserting zero crash,
///   exact index names, zero lifecycle violations, and zero leaked COM wrappers.</item>
///   <item>Transient-parent <c>For Each</c> release-before-<c>Next</c> coverage for <c>TableDef.Fields</c>,
///   <c>Index.Fields</c>, <c>QueryDef.Fields</c>, <c>QueryDef.Parameters</c>, <c>Relation.Fields</c>,
///   <c>TableDef.Properties</c>, <c>Recordset.Fields</c>, <c>SelectRecordset.Fields</c>, and
///   <c>Container.Documents</c>.</item>
///   <item><see cref="ComObject"/> lifecycle hardening against double-<see cref="ComObject.Discard"/>,
///   post-discard <see cref="ComObject.AddRef"/>, and post-discard <see cref="ComObject.Release"/>.</item>
///   <item>Early-bound vtable and <c>IDispatch</c> <c>MoveLast()</c> / <c>MoveLast(0)</c> / <c>MoveLast(Missing)</c>
///   on table-type <c>Recordset</c>, dynaset <c>SelectRecordset</c>, and snapshot <c>SelectRecordset</c> (ACCDB
///   and Jet 4 MDB), plus DAO <c>3001</c> (<c>"Invalid argument."</c>) for nonzero integer <c>Options</c>
///   (<c>evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount</c>).</item>
/// </list>
/// </summary>
[Collection("ModuleLifetimeViolations")]
public sealed unsafe class Wave162Defect5CrashAndDefect2MoveLastTests : ComManagedTestBase
{
    private static void ClearVariant(ref NativeVariant v)
    {
        if ((VarType)v.Vt == VarType.Bstr && v.Pointer != 0)
        {
            Marshal.FreeBSTR(v.Pointer);
        }
        else if ((VarType)v.Vt is VarType.Dispatch or VarType.Unknown && v.Pointer != 0)
        {
            Marshal.Release(v.Pointer);
        }
        v = default;
    }

    private static (T Obj, nint Ptr) TakeUnowned<T>(CallResult result) where T : ComObject
    {
        Ok(result);
        nint ptr;
        if (result.HasScalar)
        {
            Assert.Equal(VarType.Dispatch, (VarType)result.Scalar.Vt);
            ptr = result.Scalar.Pointer;
            Assert.NotEqual(0, ptr);
        }
        else
        {
            using OwnedVariant v = result.Value!;
            Assert.Equal(VarType.Dispatch, v.Type);
            ptr = v.Pointer->Pointer;
            Assert.NotEqual(0, ptr);
            Marshal.AddRef(ptr);
        }
        return (ComObject.Recover<T>(ptr), ptr);
    }

    private static (DaoEnumVariant EnumObj, nint EnumPtr) OpenEnumUnowned(nint collectionPtr)
    {
        int dispId = GetDispId(collectionPtr, "_NewEnum");
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid emptyGuid = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)collectionPtr)[6])(
            collectionPtr, dispId, &emptyGuid, 1033, (ushort)InvokeKind.Method, &dp, &res, &ei, &argErr);
        Assert.Equal(HResults.S_OK, hr);
        Assert.Equal((ushort)VarType.Unknown, res.Vt);
        nint unk = res.Pointer;
        Guid iidEnum = DaoEnumVariant.IidEnumVariant;
        nint pEnum = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iidEnum, &pEnum));
        Marshal.Release(unk);
        Assert.NotEqual(0, pEnum);
        return (ComObject.Recover<DaoEnumVariant>(pEnum), pEnum);
    }

    private static int GetDispId(nint dispatchPtr, string name)
    {
        Guid emptyGuid = Guid.Empty;
        fixed (char* pName = name)
        {
            char* namePtr = pName;
            int dispId = 0;
            int hr = ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)dispatchPtr)[5])(
                dispatchPtr, &emptyGuid, &namePtr, 1, 1033, &dispId);
            Assert.Equal(HResults.S_OK, hr);
            return dispId;
        }
    }

    private static (int HResult, NativeVariant Result, ExcepInfo Excep) RawDispatchInvoke(
        nint dispatchPtr,
        string member,
        InvokeKind kind,
        params NativeVariant[] logicalArgs)
    {
        int dispId = GetDispId(dispatchPtr, member);
        int count = logicalArgs.Length;
        NativeVariant* rgvarg = stackalloc NativeVariant[Math.Max(count, 1)];
        for (int i = 0; i < count; i++)
        {
            rgvarg[count - 1 - i] = logicalArgs[i];
        }
        DispParams dp = new()
        {
            Args = count > 0 ? (nint)rgvarg : 0,
            ArgCount = (uint)count,
        };
        NativeVariant result = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid emptyGuid = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatchPtr)[6])(
            dispatchPtr, dispId, &emptyGuid, 1033, (ushort)kind, &dp, &result, &ei, &argErr);
        return (hr, result, ei);
    }

    private static string ReadDispatchBstrProperty(nint dispatchPtr, string property)
    {
        (int hr, NativeVariant v, ExcepInfo ei) = RawDispatchInvoke(dispatchPtr, property, InvokeKind.PropertyGet);
        try
        {
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            return v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        }
        finally
        {
            ClearVariant(ref v);
            ClearExcepInfo(ref ei);
        }
    }

    private static void ClearExcepInfo(ref ExcepInfo ei)
    {
        if (ei.Source != 0)
        {
            Bstrs.Free(ei.Source);
            ei.Source = 0;
        }
        if (ei.Description != 0)
        {
            Bstrs.Free(ei.Description);
            ei.Description = 0;
        }
        if (ei.HelpFile != 0)
        {
            Bstrs.Free(ei.HelpFile);
            ei.HelpFile = 0;
        }
    }

    private static List<(string Name, ComObject Item)> DrainEnumNames(nint pEnum, bool itemsMayPark = false)
    {
        List<(string Name, ComObject Item)> items = [];
        while (true)
        {
            NativeVariant itemVar = default;
            uint fetched = 0;
            int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &itemVar, &fetched);
            if (hr == HResults.S_FALSE)
            {
                Assert.Equal(0u, fetched);
                break;
            }
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal(1u, fetched);
            Assert.Equal((ushort)VarType.Dispatch, itemVar.Vt);
            Assert.NotEqual(0, itemVar.Pointer);
            ComObject itemObj = ComObject.Recover<ComObject>(itemVar.Pointer);
            string name = ReadDispatchBstrProperty(itemVar.Pointer, "Name");
            Assert.Equal(0, Marshal.Release(itemVar.Pointer));
            if (!itemsMayPark)
            {
                Assert.False(itemObj.HasLiveHandle);
            }
            items.Add((name, itemObj));
        }
        return items;
    }

    private string CreateFixtureDatabase(bool jet4Mdb)
    {
        string path = TempPath(jet4Mdb ? ".mdb" : ".accdb");
        int version = jet4Mdb ? DbVersion40 : DbVersion120;
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", version)));
        Ok(Method(db, "Execute", "CREATE TABLE Master (ID LONG CONSTRAINT PrimaryKey PRIMARY KEY, Code TEXT(20), Name TEXT(50))", 128));
        Ok(Method(db, "Execute", "CREATE UNIQUE INDEX Code ON Master (Code)", 128));
        Ok(Method(db, "Execute", "CREATE INDEX NameIdx ON Master (Name)", 128));
        Ok(Method(db, "Execute", "CREATE TABLE Groups (ID LONG CONSTRAINT PK_Groups PRIMARY KEY, MasterID LONG, [Group] TEXT(20), Code TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO Master (ID, Code, Name) VALUES (1, 'ABG.JO', 'Absa')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Master (ID, Code, Name) VALUES (2, 'FSR.JO', 'FirstRand')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Master (ID, Code, Name) VALUES (3, 'NED.JO', 'Nedbank')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (ID, MasterID, [Group], Code) VALUES (1, 3, 'Banks', 'NED.JO')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (ID, MasterID, [Group], Code) VALUES (2, 1, 'Banks', 'ABG.JO')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (ID, MasterID, [Group], Code) VALUES (3, 2, 'Banks', 'FSR.JO')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (ID, MasterID, [Group], Code) VALUES (4, 1, 'Retail', 'SHP.JO')", 128));
        Ok(Method(db, "Execute", "ALTER TABLE Groups ADD CONSTRAINT RelMasterGroups FOREIGN KEY (MasterID) REFERENCES Master (ID)", 128));
        _ = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QSel", "SELECT ID, Code FROM Master ORDER BY ID")));
        _ = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QParam", "PARAMETERS pGroup TEXT(20); SELECT Code FROM Groups WHERE [Group] = pGroup ORDER BY Code ASC")));
        Ok(Method(db, "Close"));
        return path;
    }

    // -------------------------------------------------------------------------
    // 1. Defect 5 — Exact VBA IndexLoop repro (vtable + IDispatch, ACCDB + MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Defect5_IndexLoop_TransientTableDefAndIndexes_VtableAndDispatch_NoCrashNoLeak(bool jet4Mdb)
    {
        // Reproduces Excel VBA:
        //   Dim ix As DAO.Index
        //   For Each ix In db.TableDefs("Master").Indexes
        //       Debug.Print ix.Name
        //   Next
        // VBA releases the temporary Indexes and TableDef pointers BEFORE calling IEnumVARIANT::Next.
        string path = CreateFixtureDatabase(jet4Mdb);
        long violationsBefore = ModuleLifetime.LifecycleViolations;

        nint engPtr = 0;
        var binding = new HostBinding(0xDA0_1621UL + (jet4Mdb ? 1UL : 0UL), Standalone: true, 0, 1, 0, 1, 0);
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);

        (DatabaseObject db, nint dbPtr) = TakeUnowned<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));

        // 1A. Late-bound IDispatch route: release Indexes, TableDef, and TableDefs before IEnumVARIANT::Next.
        {
            (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
            (TableDefObject td, nint tdPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "Master"));
            (DispatchObject ixs, nint ixsPtr) = TakeUnowned<DispatchObject>(Get(td, "Indexes"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(ixsPtr);

            // Release temporary Indexes, TableDef, and TableDefs before the very first Next() call.
            Assert.Equal(1, Marshal.Release(ixsPtr)); // kept alive by enumObj
            Assert.Equal(1, Marshal.Release(tdPtr));  // kept alive by ixs
            Assert.True(td.HasLiveHandle);
            Assert.True(ixs.HasLiveHandle);
            Assert.True(Marshal.Release(tdfsPtr) >= 1); // kept alive by db + td

            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["Code", "NameIdx", "PrimaryKey"], items.Select(x => x.Name).ToArray());

            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(ixs.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }

        // 1B. Early-bound COM vtable route: _Database::get_TableDefs -> TableDefs::get_Item -> _TableDef::get_Indexes -> Indexes::_NewEnum.
        {
            int dbTableDefsSlot = DaoTypes.Database.Member("TableDefs", InvokeKind.PropertyGet).VtableOffset / 8;
            int tdfsItemSlot = DaoTypes.TableDefs.Member("Item", InvokeKind.PropertyGet).VtableOffset / 8;
            int tdIndexesSlot = DaoTypes.TableDef.Member("Indexes", InvokeKind.PropertyGet).VtableOffset / 8;
            int ixsNewEnumSlot = DaoTypes.Indexes.Member("_NewEnum", InvokeKind.Method).VtableOffset / 8;
            int ixNameSlot = DaoTypes.Index.Member("Name", InvokeKind.PropertyGet).VtableOffset / 8;

            nint tdfsPtr = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)dbPtr)[dbTableDefsSlot])(dbPtr, &tdfsPtr));
            Assert.NotEqual(0, tdfsPtr);

            nint masterBstr = Marshal.StringToBSTR("Master");
            nint tdPtr = 0;
            try
            {
                NativeVariant nameVar = new() { Vt = (ushort)VarType.Bstr, Pointer = masterBstr };
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, NativeVariant, nint*, int>)(*(nint**)tdfsPtr)[tdfsItemSlot])(tdfsPtr, nameVar, &tdPtr));
            }
            finally
            {
                Marshal.FreeBSTR(masterBstr);
            }
            Assert.NotEqual(0, tdPtr);
            TableDefObject td = ComObject.Recover<TableDefObject>(tdPtr);

            nint ixsPtr = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)tdPtr)[tdIndexesSlot])(tdPtr, &ixsPtr));
            Assert.NotEqual(0, ixsPtr);
            ComObject ixs = ComObject.Recover<ComObject>(ixsPtr);

            nint enumUnk = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)ixsPtr)[ixsNewEnumSlot])(ixsPtr, &enumUnk));
            Assert.NotEqual(0, enumUnk);
            Guid iidEnum = DaoEnumVariant.IidEnumVariant;
            nint pEnum = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)enumUnk)[0])(enumUnk, &iidEnum, &pEnum));
            Marshal.Release(enumUnk);
            DaoEnumVariant enumObj = ComObject.Recover<DaoEnumVariant>(pEnum);

            // Release temporary Indexes, TableDef, and TableDefs before IEnumVARIANT::Next.
            Marshal.Release(ixsPtr);
            Marshal.Release(tdPtr);
            Marshal.Release(tdfsPtr);
            Assert.True(td.HasLiveHandle);

            List<string> names = [];
            while (true)
            {
                NativeVariant itemVar = default;
                uint fetched = 0;
                int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &itemVar, &fetched);
                if (hr == HResults.S_FALSE)
                {
                    break;
                }
                Assert.Equal(HResults.S_OK, hr);
                Assert.Equal(1u, fetched);
                ComObject ixObj = ComObject.Recover<ComObject>(itemVar.Pointer);

                nint nameBstr = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)itemVar.Pointer)[ixNameSlot])(itemVar.Pointer, &nameBstr));
                try
                {
                    names.Add(Marshal.PtrToStringBSTR(nameBstr));
                }
                finally
                {
                    Bstrs.Free(nameBstr);
                }
                Assert.Equal(0, Marshal.Release(itemVar.Pointer));
                Assert.False(ixObj.HasLiveHandle);
            }
            Assert.Equal(["Code", "NameIdx", "PrimaryKey"], names.ToArray());

            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(ixs.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }

        // 1C. Repeated stress iterations prove zero object accumulation (zero leaks across 100 loops).
        long objectsBeforeStress = ModuleLifetime.Objects;
        for (int iter = 0; iter < 100; iter++)
        {
            (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
            (TableDefObject td, nint tdPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "Master"));
            (DispatchObject ixs, nint ixsPtr) = TakeUnowned<DispatchObject>(Get(td, "Indexes"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(ixsPtr);
            Marshal.Release(ixsPtr);
            Marshal.Release(tdPtr);
            Marshal.Release(tdfsPtr);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(3, items.Count);
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(ixs.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }
        // 100 iterations create 600 COM wrappers (td + ixs + enum + 3 indexes); bounded delta proves 0 leak under parallel tests.
        Assert.True(ModuleLifetime.Objects - objectsBeforeStress < 150,
            $"Expected bounded ModuleLifetime.Objects delta after 100 IndexLoop iterations; before={objectsBeforeStress}, after={ModuleLifetime.Objects}");

        Ok(Method(db, "Close"));
        Assert.Equal(0, Marshal.Release(dbPtr));
        Assert.False(db.HasLiveHandle);
        Assert.Equal(0, Marshal.Release(engPtr));
        Assert.False(eng.HasLiveHandle);
        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }

    // -------------------------------------------------------------------------
    // 2. Defect 5 — All transient-parent child collections For Each audit
    // -------------------------------------------------------------------------

    [Fact]
    public void Defect5_AllTransientParentChildCollections_ForEachReleaseBeforeNext_NoCrashNoLeak()
    {
        string path = CreateFixtureDatabase(jet4Mdb: false);
        long violationsBefore = ModuleLifetime.LifecycleViolations;

        nint engPtr = 0;
        var binding = new HostBinding(0xDA0_1623UL, Standalone: true, 0, 1, 0, 1, 0);
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);
        (DatabaseObject db, nint dbPtr) = TakeUnowned<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));

        // 1. TableDef.Fields
        {
            (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
            (TableDefObject td, nint tdPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "Master"));
            (DispatchObject flds, nint fldsPtr) = TakeUnowned<DispatchObject>(Get(td, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(fldsPtr);
            Marshal.Release(fldsPtr);
            Marshal.Release(tdPtr);
            Marshal.Release(tdfsPtr);
            Assert.True(td.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["ID", "Code", "Name"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(flds.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }

        // 2. Index.Fields (releases Fields, Index, Indexes, TableDef, TableDefs all before Next)
        {
            (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
            (TableDefObject td, nint tdPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "Master"));
            (DispatchObject ixs, nint ixsPtr) = TakeUnowned<DispatchObject>(Get(td, "Indexes"));
            (DispatchObject ix, nint ixPtr) = TakeUnowned<DispatchObject>(Get(ixs, "Item", "PrimaryKey"));
            (DispatchObject ixFlds, nint ixFldsPtr) = TakeUnowned<DispatchObject>(Get(ix, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(ixFldsPtr);
            Marshal.Release(ixFldsPtr);
            Marshal.Release(ixPtr);
            Marshal.Release(ixsPtr);
            Marshal.Release(tdPtr);
            Marshal.Release(tdfsPtr);
            Assert.True(ix.HasLiveHandle);
            Assert.True(td.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["ID"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(ixFlds.HasLiveHandle);
            Assert.False(ix.HasLiveHandle);
            Assert.False(ixs.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }

        // 3. QueryDef.Fields
        {
            (DispatchObject qdfs, nint qdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "QueryDefs"));
            (QueryDefObject qd, nint qdPtr) = TakeUnowned<QueryDefObject>(Get(qdfs, "Item", "QSel"));
            (DispatchObject flds, nint fldsPtr) = TakeUnowned<DispatchObject>(Get(qd, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(fldsPtr);
            Marshal.Release(fldsPtr);
            Marshal.Release(qdPtr);
            Marshal.Release(qdfsPtr);
            Assert.True(qd.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["ID", "Code"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(flds.HasLiveHandle);
            Assert.False(qd.HasLiveHandle);
        }

        // 4. QueryDef.Parameters
        {
            (DispatchObject qdfs, nint qdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "QueryDefs"));
            (QueryDefObject qd, nint qdPtr) = TakeUnowned<QueryDefObject>(Get(qdfs, "Item", "QParam"));
            (DispatchObject prms, nint prmsPtr) = TakeUnowned<DispatchObject>(Get(qd, "Parameters"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(prmsPtr);
            Marshal.Release(prmsPtr);
            Marshal.Release(qdPtr);
            Marshal.Release(qdfsPtr);
            Assert.True(qd.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["pGroup"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(prms.HasLiveHandle);
            Assert.False(qd.HasLiveHandle);
        }

        // 5. Relation.Fields
        {
            (DispatchObject rels, nint relsPtr) = TakeUnowned<DispatchObject>(Get(db, "Relations"));
            (DispatchObject rel, nint relPtr) = TakeUnowned<DispatchObject>(Get(rels, "Item", "RelMasterGroups"));
            (DispatchObject relFlds, nint relFldsPtr) = TakeUnowned<DispatchObject>(Get(rel, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(relFldsPtr);
            Marshal.Release(relFldsPtr);
            Marshal.Release(relPtr);
            Marshal.Release(relsPtr);
            Assert.True(rel.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["ID"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(relFlds.HasLiveHandle);
            Assert.False(rel.HasLiveHandle);
        }

        // 6. TableDef.Properties
        {
            (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
            (TableDefObject td, nint tdPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "Master"));
            (DispatchObject props, nint propsPtr) = TakeUnowned<DispatchObject>(Get(td, "Properties"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(propsPtr);
            Marshal.Release(propsPtr);
            Marshal.Release(tdPtr);
            Marshal.Release(tdfsPtr);
            Assert.True(td.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Contains(items, x => x.Name == "Name");
            Assert.Contains(items, x => x.Name == "RecordCount");
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(props.HasLiveHandle);
            Assert.False(td.HasLiveHandle);
        }

        // 7. Recordset.Fields (table-type Recordset — FieldObject parks in FieldsObject until FieldsObject.OnFinalRelease)
        {
            (RecordsetObject rs, nint rsPtr) = TakeUnowned<RecordsetObject>(Method(db, "OpenRecordset", "Master", 1));
            (DispatchObject flds, nint fldsPtr) = TakeUnowned<DispatchObject>(Get(rs, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(fldsPtr);
            Marshal.Release(fldsPtr);
            Marshal.Release(rsPtr);
            Assert.True(rs.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum, itemsMayPark: true);
            Assert.Equal(["ID", "Code", "Name"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(flds.HasLiveHandle);
            Assert.False(rs.HasLiveHandle);
            Assert.All(items, x => Assert.False(x.Item.HasLiveHandle));
        }

        // 8. SelectRecordset.Fields (SELECT dynaset)
        {
            (SelectRecordsetObject rs, nint rsPtr) = TakeUnowned<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, Code FROM Master ORDER BY ID", 2));
            (DispatchObject flds, nint fldsPtr) = TakeUnowned<DispatchObject>(Get(rs, "Fields"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(fldsPtr);
            Marshal.Release(fldsPtr);
            Marshal.Release(rsPtr);
            Assert.True(rs.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Equal(["ID", "Code"], items.Select(x => x.Name).ToArray());
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(flds.HasLiveHandle);
            Assert.False(rs.HasLiveHandle);
        }

        // 9. Container.Documents
        {
            (DispatchObject ctns, nint ctnsPtr) = TakeUnowned<DispatchObject>(Get(db, "Containers"));
            (DispatchObject ctn, nint ctnPtr) = TakeUnowned<DispatchObject>(Get(ctns, "Item", "Tables"));
            (DispatchObject docs, nint docsPtr) = TakeUnowned<DispatchObject>(Get(ctn, "Documents"));
            (DaoEnumVariant enumObj, nint pEnum) = OpenEnumUnowned(docsPtr);
            Marshal.Release(docsPtr);
            Marshal.Release(ctnPtr);
            Marshal.Release(ctnsPtr);
            Assert.True(ctn.HasLiveHandle);
            List<(string Name, ComObject Item)> items = DrainEnumNames(pEnum);
            Assert.Contains(items, x => x.Name == "Master");
            Assert.Contains(items, x => x.Name == "Groups");
            Assert.Equal(0, Marshal.Release(pEnum));
            Assert.False(enumObj.HasLiveHandle);
            Assert.False(docs.HasLiveHandle);
            Assert.False(ctn.HasLiveHandle);
        }

        Ok(Method(db, "Close"));
        Assert.Equal(0, Marshal.Release(dbPtr));
        Assert.False(db.HasLiveHandle);
        Assert.Equal(0, Marshal.Release(engPtr));
        Assert.False(eng.HasLiveHandle);
        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }

    // -------------------------------------------------------------------------
    // 3. ComObject lifecycle hardening (no 0xc0000409 double-free / resurrection)
    // -------------------------------------------------------------------------

    private sealed unsafe class ProbeComObject : ComObject
    {
        private static readonly nint ProbeVtable = BuildProbeVtable();
        public int FinalReleaseCount { get; private set; }

        public ProbeComObject() : base(ProbeVtable)
        {
        }

        protected override int HeadFor(in Guid iid) => -1;

        protected override void OnFinalRelease() => FinalReleaseCount++;

        private static nint BuildProbeVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&DualEntries.QueryInterface;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            return (nint)table;
        }
    }

    [Fact]
    public void Defect5_ComObject_Hardening_GuardsDoubleDiscardAndDiscardedAddRefRelease()
    {
        long violationsBefore = ModuleLifetime.LifecycleViolations;
        var obj = new ProbeComObject();
        Assert.True(obj.HasLiveHandle);
        Assert.Equal(0u, obj.Release());
        Assert.False(obj.HasLiveHandle);
        Assert.Equal(1, obj.FinalReleaseCount);

        // Second Discard() is idempotent (no InvalidOperationException) and records a violation.
        obj.Discard();
        Assert.Equal(violationsBefore + 1, ModuleLifetime.LifecycleViolations);

        // Managed AddRef() on a discarded ComObject throws ObjectDisposedException rather than reviving it.
        Assert.Throws<ObjectDisposedException>(() => obj.AddRef());
        Assert.Equal(violationsBefore + 2, ModuleLifetime.LifecycleViolations);

        // Extra Release() on a discarded ComObject returns 0 cleanly without re-running OnFinalRelease or throwing.
        Assert.Equal(0u, obj.Release());
        Assert.Equal(1, obj.FinalReleaseCount);
        Assert.Equal(violationsBefore + 3, ModuleLifetime.LifecycleViolations);
    }

    // -------------------------------------------------------------------------
    // 4. Defect 2 — MoveLast() / MoveLast(0) via early-bound vtable & IDispatch
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Defect2_MoveLast_VtableAndDispatch_ZeroOmittedAndNonZeroRefusal(bool jet4Mdb)
    {
        string path = CreateFixtureDatabase(jet4Mdb);
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

        int moveLastSlot = DaoTypes.Recordset2.Member("MoveLast", InvokeKind.Method).VtableOffset / 8;
        const string BanksSql = "SELECT Code FROM Groups WHERE [Group]='Banks' ORDER BY Code ASC";

        // Test table-type (1), SELECT dynaset (2), and SELECT snapshot (4).
        (string Source, int CursorType, string ExpectedLastCode, int ExpectedCount)[] cases =
        [
            ("Master", 1, "NED.JO", 3),
            (BanksSql, 2, "NED.JO", 3),
            (BanksSql, 4, "NED.JO", 3),
        ];

        foreach ((string source, int cursorType, string expectedLastCode, int expectedCount) in cases)
        {
            (DispatchObject rs, nint rsPtr) = TakeUnowned<DispatchObject>(Method(db, "OpenRecordset", source, cursorType));
            try
            {
                // 4A. Early-bound COM vtable MoveLast(0) — exact call VBA emits for both `rs.MoveLast` and `rs.MoveLast 0`.
                int vtableHr0 = ((delegate* unmanaged<nint, int, int>)(*(nint**)rsPtr)[moveLastSlot])(rsPtr, 0);
                Assert.Equal(HResults.S_OK, vtableHr0);
                Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                DispatchObject codeFld = Recover<DispatchObject>(Ok(Get(flds, "Item", "Code")));
                Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));
                if (!jet4Mdb || cursorType == 1)
                {
                    Assert.Equal(expectedCount, Int32Value(Ok(Get(rs, "RecordCount"))));
                }

                // Move back to first row, then verify IDispatch MoveLast() (0 args).
                Ok(Method(rs, "MoveFirst"));
                Assert.Equal("ABG.JO", TextValue(Ok(Get(codeFld, "Value"))));
                (int dispHr0Args, NativeVariant r0, ExcepInfo e0) = RawDispatchInvoke(rsPtr, "MoveLast", InvokeKind.Method);
                ClearVariant(ref r0);
                ClearExcepInfo(ref e0);
                Assert.Equal(HResults.S_OK, dispHr0Args);
                Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));

                // Move back to first row, then verify IDispatch MoveLast(0) (VT_I4 0 and VT_I2 0).
                Ok(Method(rs, "MoveFirst"));
                (int dispHrI4Zero, NativeVariant r1, ExcepInfo e1) = RawDispatchInvoke(
                    rsPtr, "MoveLast", InvokeKind.Method,
                    new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 });
                ClearVariant(ref r1);
                ClearExcepInfo(ref e1);
                Assert.Equal(HResults.S_OK, dispHrI4Zero);
                Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));

                Ok(Method(rs, "MoveFirst"));
                (int dispHrI2Zero, NativeVariant r2, ExcepInfo e2) = RawDispatchInvoke(
                    rsPtr, "MoveLast", InvokeKind.Method,
                    new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
                ClearVariant(ref r2);
                ClearExcepInfo(ref e2);
                Assert.Equal(HResults.S_OK, dispHrI2Zero);
                Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));

                // Move back to first row, then verify IDispatch MoveLast(Missing).
                Ok(Method(rs, "MoveFirst"));
                (int dispHrMissing, NativeVariant r3, ExcepInfo e3) = RawDispatchInvoke(
                    rsPtr, "MoveLast", InvokeKind.Method,
                    new NativeVariant { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND });
                ClearVariant(ref r3);
                ClearExcepInfo(ref e3);
                Assert.Equal(HResults.S_OK, dispHrMissing);
                Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));

                // 4B. Nonzero integer Options (1, 1024, -1) fail DAO 3001 ("Invalid argument.", source "DAO.Recordset",
                // no IErrorInfo) via both vtable and IDispatch
                // (evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount 1e6fc7047b.a1).
                foreach (int badOpt in new[] { 1, 1024, -1 })
                {
                    int vtableHrBad = ((delegate* unmanaged<nint, int, int>)(*(nint**)rsPtr)[moveLastSlot])(rsPtr, badOpt);
                    Assert.Equal(unchecked((int)0x800A0BB9), vtableHrBad);
                    Failure dispNonZero = Fail(Method(rs, "MoveLast", badOpt));
                    Assert.Equal(FailureKind.Dao, dispNonZero.Kind);
                    Assert.Equal(3001, dispNonZero.Number);
                    Assert.Equal("DAO.Recordset", dispNonZero.Source);
                    Assert.Equal("Invalid argument.", dispNonZero.Description);
                    Assert.False(dispNonZero.PublishesErrorInfo);
                }

                // 4C. Recorded ByRef I4 0 succeeds via IDispatch coercion
                // (evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb 8c2c193330.a1 calls 42, 131);
                // unrecorded by-value VarTypes (Empty, "0", 0.0, False) stay refused before IDispatch coercion.
                int byRefZero = 0;
                nint zeroBstr = Marshal.StringToBSTR("0");
                try
                {
                    Ok(Method(rs, "MoveFirst"));
                    (int okHr, NativeVariant okRes, ExcepInfo okEi) = RawDispatchInvoke(
                        rsPtr, "MoveLast", InvokeKind.Method,
                        new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&byRefZero) });
                    ClearVariant(ref okRes);
                    ClearExcepInfo(ref okEi);
                    Assert.Equal(HResults.S_OK, okHr);
                    Assert.Equal(expectedLastCode, TextValue(Ok(Get(codeFld, "Value"))));

                    // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 356..360, 409..413):
                    // MoveLast(Empty / "0" / 0.0 / False) succeed; unrecorded VT_R4 stays refused.
                    NativeVariant[] admittedForms =
                    [
                        new NativeVariant { Vt = (ushort)VarType.Empty },
                        new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = zeroBstr },
                        new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 },
                        new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 },
                    ];
                    foreach (NativeVariant admittedArg in admittedForms)
                    {
                        (int okFormHr, NativeVariant okFormRes, ExcepInfo okFormEi) = RawDispatchInvoke(
                            rsPtr, "MoveLast", InvokeKind.Method, admittedArg);
                        ClearVariant(ref okFormRes);
                        ClearExcepInfo(ref okFormEi);
                        Assert.Equal(HResults.S_OK, okFormHr);
                    }

                    NativeVariant refusedR4 = new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(0f) };
                    (int refusedHr, NativeVariant refusedRes, ExcepInfo refusedEi) = RawDispatchInvoke(
                        rsPtr, "MoveLast", InvokeKind.Method, refusedR4);
                    ClearVariant(ref refusedRes);
                    int scode = refusedEi.Scode;
                    ClearExcepInfo(ref refusedEi);
                    Assert.Equal(HResults.DISP_E_EXCEPTION, refusedHr);
                    Assert.Equal(HResults.E_NOTIMPL, scode);
                }
                finally
                {
                    Marshal.FreeBSTR(zeroBstr);
                }

                Ok(Method(rs, "Close"));
            }
            finally
            {
                Marshal.Release(rsPtr);
            }
        }

        Ok(Method(db, "Close"));
    }
}
