using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 75 COM host-extension, catalog system-table, and DAO cursor regression tests
/// (<c>BUG-CRB-132</c>, <c>BUG-CRB-123</c>, <c>BUG-CRB-128</c> COM half, and Wave 74 F4 follow-up):
/// <list type="bullet">
///   <item>Parameterized COM <c>PropertyGet</c> imported via <see cref="ComHostExtensionSession.RegisterDispatch"/>,
///     0-arg <c>Prop()</c> and bare <c>Method</c> rejected as <see cref="SandboxAdmissionCause.BindingTypeFailure"/>,
///     and atomic batch replacement preserving displaced COM registrations.</item>
///   <item><see cref="ComSqlDatabase.IsSystemTable"/> treating <c>MSysObjects.Flags &amp; 0x80000002</c>
///     (<c>dbSystemObject</c> / system-hidden) tables as system tables (ACE 3112 on SQL SELECT).</item>
///   <item>DAO table-type <c>Recordset</c> relative <c>MoveNext</c>/<c>MovePrevious</c>/<c>Move</c> after <c>Rollback</c>
///     reporting <c>NotModelled.Txn.RecordsetAfterRollback</c> rather than <c>NotModelled.BookmarkInvalidMove</c>.</item>
/// </list>
/// </summary>
public sealed unsafe partial class Wave75ComHostAndDaoFixesTests : ComManagedTestBase
{
    private const string AccdbEmptyFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb

    // -------------------------------------------------------------------------
    // 1. Parameterized COM PropertyGet + atomic batch registration (BUG-CRB-132 / BUG-CRB-123)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb132_ParameterizedComPropertyGet_AndAtomicRegisterDispatch_WorkEndToEnd()
    {
        using var tlb = TestParameterizedPropTypeLib.Create();
        var comHost = new ParameterizedPropComHost(tlb.TypeInfo);
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, comHost.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            IReadOnlyList<FunctionDescriptor> registered = session.RegisterDispatch(dispatch, "Wave75.ComHost");
            Assert.Equal(2, registered.Count);
            FunctionDescriptor itemProp = Assert.Single(registered, d => d.CanonicalName == "CellAt");
            FunctionDescriptor pingFn = Assert.Single(registered, d => d.CanonicalName == "Ping");
            Assert.Equal(HostMemberKind.PropertyGet, itemProp.MemberKind);
            Assert.Equal(1, itemProp.MaximumArguments);
            Assert.Equal(HostMemberKind.Function, pingFn.MemberKind);

            var schema = new EmptyParamSchema();
            var ctx = new ExpressionContext(
                1033,
                TextCompareMode.Database,
                DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
                ExpressionUse.Query);

            // Parameterized COM PropertyGet invokes IDispatch::Invoke with InvokeKind.PropertyGet and arg 7.
            {
                ExpressionProgram? prog = ExpressionProgram.Compile("CellAt(7)", schema, ctx, session.Context, out ExpressionFailure? bf, out SandboxAdmissionCause cause);
                Assert.Null(bf);
                Assert.NotNull(prog);
                Assert.Equal(SandboxAdmissionCause.Allowed, cause);
                try
                {
                    using ExpressionEvaluator expr = prog!.CreateEvaluator();
                    Assert.True(expr.Evaluate(EmptyExprRow.Instance), expr.LastFailure?.ToString());
                    Assert.Equal(707, (int)expr.Value.Int64);
                    Assert.Equal((ushort)InvokeKind.PropertyGet, comHost.LastInvokeFlags);
                    Assert.Equal(7, comHost.LastArgValue);
                }
                finally
                {
                    _ = prog!.ReleaseHostFunctions();
                }
            }

            // 0-arg CellAt() is refused with BindingTypeFailure.
            {
                ExpressionProgram? bad0 = ExpressionProgram.Compile("CellAt()", schema, ctx, session.Context, out ExpressionFailure? bf0, out SandboxAdmissionCause cause0);
                Assert.Null(bad0);
                Assert.NotNull(bf0);
                Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cause0);
            }

            // Registered COM method referenced without () fails BindingTypeFailure instead of silently degrading to Null.
            {
                ExpressionProgram? bareFn = ExpressionProgram.Compile("Ping", schema, ctx, session.Context, out ExpressionFailure? bfBare, out SandboxAdmissionCause causeBare);
                Assert.Null(bareFn);
                Assert.NotNull(bfBare);
                Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, causeBare);
            }

            // Argument bind failure inside a host call must dispose HostInvokerLease without leaking COM refs (Gate 4 Finding 1).
            {
                ExpressionProgram? badArg = ExpressionProgram.Compile("CellAt(NoSuchFunction())", schema, ctx, session.Context, out ExpressionFailure? bfArg, out _);
                Assert.Null(badArg);
                Assert.NotNull(bfArg);
            }

            // Atomic RegisterBatch / RegisterDispatch with replaceExisting: true succeeds cleanly, replacing identities without leaks.
            long prevId = itemProp.FunctionIdentity;
            IReadOnlyList<FunctionDescriptor> replaced = session.RegisterDispatch(dispatch, "Wave75.ComHost", replaceExisting: true);
            Assert.Equal(2, replaced.Count);
            Assert.NotEqual(prevId, Assert.Single(replaced, d => d.CanonicalName == "CellAt").FunctionIdentity);

            // Duplicate registration with replaceExisting: false fails atomically without mutating policy or leaking refs.
            long policyGenBefore = session.PolicyPublisher.Current.PolicyGeneration;
            int refsBefore = comHost.RefCount;
            nint capturedDispatch = dispatch;
            Assert.Throws<InvalidOperationException>(() => session.RegisterDispatch(capturedDispatch, "Wave75.DupHost", replaceExisting: false));
            Assert.Equal(policyGenBefore, session.PolicyPublisher.Current.PolicyGeneration);
            Assert.Equal(refsBefore, comHost.RefCount);
            Assert.Equal(2, session.Registry.GetRegisteredDescriptors().Count);

            session.Dispose();
            Assert.Equal(1, comHost.RefCount);
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
            Assert.Equal(0, comHost.RefCount);
        }
    }

    // -------------------------------------------------------------------------
    // 2. ComSqlDatabase.IsSystemTable (BUG-CRB-128 COM half)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb128_ComSqlDatabase_IsSystemTable_TreatsFlags0x80000002AsSystemTable()
    {
        // Seed an ACCDB database with NormalTbl and SysFlagged, then mark SysFlagged dbSystemObject (0x80000000 -> Flags |= 0x80000002;
        // evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb).
        string path = CopyFixture(AccdbEmptyFixture, ".accdb");
        using (var ws = new WorkspaceScope(this))
        {
            DatabaseObject db = ws.OpenDatabase(path, exclusive: false, readOnly: false);
            Ok(Method(db, "Execute", "CREATE TABLE NormalTbl (ID LONG PRIMARY KEY, V TEXT(20))", 128));
            Ok(Method(db, "Execute", "INSERT INTO NormalTbl VALUES (1, 'ok')", 128));
            Ok(Method(db, "Execute", "CREATE TABLE SysFlagged (ID LONG PRIMARY KEY, V TEXT(20))", 128));
            Ok(Method(db, "Execute", "INSERT INTO SysFlagged VALUES (1, 'secret')", 128));

            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject tdSys = Item(tdefs, "SysFlagged");
            Ok(Put(tdSys, "Attributes", unchecked((int)0x80000000)));
            Ok(Method(db, "Close"));
        }

        // Reopen via DAO and verify ComSqlDatabase.IsSystemTable + SQL SELECT refusal (ACE 3112).
        using (var ws = new WorkspaceScope(this))
        {
            DatabaseObject db = ws.OpenDatabase(path, exclusive: false, readOnly: false);
            ComSqlDatabase sqlDb = db.Sql;
            TableDefinition normalDef = sqlDb.Table("NormalTbl")!;
            TableDefinition flaggedDef = sqlDb.Table("SysFlagged")!;
            Assert.NotNull(normalDef);
            Assert.NotNull(flaggedDef);
            Assert.Equal((byte)0x4E, flaggedDef.TableType);

            Assert.False(sqlDb.IsSystemTable("NormalTbl", normalDef));
            Assert.True(sqlDb.IsSystemTable("SysFlagged", flaggedDef));

            // SQL SELECT on NormalTbl succeeds; SQL SELECT on Flags-0x80000002 SysFlagged fails ACE 3112.
            DispatchObject rsOk = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, V FROM NormalTbl", 4)));
            Ok(Method(rsOk, "Close"));

            Failure sysFail = Fail(Method(db, "OpenRecordset", "SELECT ID, V FROM SysFlagged", 4));
            Assert.Equal(3112, sysFail.Number);

            Ok(Method(db, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 3. DAO table-type Recordset Move after Rollback (Wave 74 F4 follow-up)
    // -------------------------------------------------------------------------

    [Fact]
    public void Wave74F4_TableTypeRecordset_RelativeMoveAfterRollback_ReportsRecordsetAfterRollback()
    {
        string path = CopyFixture(AccdbEmptyFixture, ".accdb");
        using var ws = new WorkspaceScope(this);
        DatabaseObject db = ws.OpenDatabase(path, exclusive: false, readOnly: false);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'base')", 128));

        // Open table-type Recordset (dbOpenTable = 1).
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", 1)));
        Ok(Method(ws.Workspace, "BeginTrans"));

        // Insert a row inside the transaction and position the table-type cursor on the newly inserted row.
        Ok(Method(rs, "AddNew"));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Put(Item(fields, "ID"), "Value", 2));
        Ok(Put(Item(fields, "V"), "Value", "txn"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(2, Int32Value(Ok(Get(Item(fields, "ID"), "Value"))));

        // Rollback removes the current row -> TableCursor enters PositionTag.RolledBackNoCurrent.
        Ok(Method(ws.Workspace, "Rollback"));

        // Relative moves must report NotModelled.Txn.RecordsetAfterRollback (never NotModelled.BookmarkInvalidMove).
        AssertNotModelledFailure(Method(rs, "MoveNext"), "NotModelled.Txn.RecordsetAfterRollback");
        AssertNotModelledFailure(Method(rs, "MovePrevious"), "NotModelled.Txn.RecordsetAfterRollback");
        AssertNotModelledFailure(Method(rs, "Move", 1), "NotModelled.Txn.RecordsetAfterRollback");

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    private static void AssertNotModelledFailure(CallResult result, string expectedName)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedName, f.Description, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class WorkspaceScope : IDisposable
    {
        private readonly Wave75ComHostAndDaoFixesTests _owner;
        public DispatchObject Engine { get; }
        public DispatchObject Workspace { get; }

        public WorkspaceScope(Wave75ComHostAndDaoFixesTests owner)
        {
            _owner = owner;
            Engine = owner.CreateDaoEngine();
            DispatchObject workspaces = owner.Recover<DispatchObject>(Ok(owner.Get(Engine, "Workspaces")));
            Workspace = owner.Item(workspaces, 0);
        }

        public DatabaseObject OpenDatabase(string path, bool exclusive, bool readOnly) =>
            _owner.Recover<DatabaseObject>(Ok(_owner.Method(Workspace, "OpenDatabase", path, exclusive, readOnly)));

        public void Dispose() { }
    }

    private sealed class EmptyParamSchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class EmptyExprRow : IExpressionRow
    {
        public static readonly EmptyExprRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class ParameterizedPropComHost
    {
        private static readonly nint* s_vtbl = BuildVtbl();
        private readonly nint _typeInfo;
        private int _refCount;

        public ParameterizedPropComHost(nint typeInfo)
        {
            _typeInfo = typeInfo;
        }

        public int RefCount => Volatile.Read(ref _refCount);
        public ushort LastInvokeFlags { get; private set; }
        public int LastArgValue { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ComBox
        {
            public nint* Vtbl;
            public GCHandle Handle;
        }

        public int Publish(Guid iid, nint* outPtr)
        {
            if (iid != ComIids.IUnknown && iid != ComIids.IDispatch)
            {
                *outPtr = 0;
                return HResults.E_NOINTERFACE;
            }
            var box = (ComBox*)NativeMemory.Alloc((nuint)sizeof(ComBox));
            box->Vtbl = s_vtbl;
            box->Handle = GCHandle.Alloc(this);
            Interlocked.Increment(ref _refCount);
            *outPtr = (nint)box;
            return HResults.S_OK;
        }

        private static ParameterizedPropComHost From(nint self) => (ParameterizedPropComHost)((ComBox*)self)->Handle.Target!;

        private static nint* BuildVtbl()
        {
            nint* v = (nint*)NativeMemory.Alloc(7, (nuint)sizeof(nint));
            v[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&Qi;
            v[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
            v[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCount;
            v[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfo;
            v[5] = (nint)(delegate* unmanaged<nint, Guid*, nint*, uint, uint, int*, int>)&GetIdsOfNames;
            v[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&Invoke;
            return v;
        }

        [UnmanagedCallersOnly]
        private static int Qi(nint self, Guid* riid, nint* ppv)
        {
            if (*riid == ComIids.IUnknown || *riid == ComIids.IDispatch)
            {
                _ = Interlocked.Increment(ref From(self)._refCount);
                *ppv = self;
                return HResults.S_OK;
            }
            *ppv = 0;
            return HResults.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly]
        private static uint AddRef(nint self) => (uint)Interlocked.Increment(ref From(self)._refCount);

        [UnmanagedCallersOnly]
        private static uint Release(nint self)
        {
            ParameterizedPropComHost host = From(self);
            int remaining = Interlocked.Decrement(ref host._refCount);
            if (remaining == 0)
            {
                var box = (ComBox*)self;
                box->Handle.Free();
                NativeMemory.Free(box);
            }
            return (uint)remaining;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCount(nint self, uint* pctinfo)
        {
            *pctinfo = 1;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfo(nint self, uint iTInfo, uint lcid, nint* ppTInfo)
        {
            ParameterizedPropComHost host = From(self);
            _ = ((delegate* unmanaged<nint, uint>)Vt(host._typeInfo)[1])(host._typeInfo);
            *ppTInfo = host._typeInfo;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetIdsOfNames(nint self, Guid* riid, nint* names, uint cNames, uint lcid, int* dispIds)
            => HResults.DISP_E_UNKNOWNNAME;

        [UnmanagedCallersOnly]
        private static int Invoke(nint self, int dispId, Guid* iid, uint lcid, ushort flags, DispParams* dp, NativeVariant* res, ExcepInfo* ex, uint* argErr)
        {
            ParameterizedPropComHost host = From(self);
            host.LastInvokeFlags = flags;
            if (dispId == 10 && (flags & (ushort)InvokeKind.PropertyGet) != 0 && dp->ArgCount == 1)
            {
                NativeVariant arg = ((NativeVariant*)dp->Args)[0];
                int val = arg.Vt == (ushort)VarType.I4 ? (int)arg.Int64 : (short)arg.Int64;
                host.LastArgValue = val;
                if (res != null)
                {
                    res->Vt = (ushort)VarType.I4;
                    res->Int64 = (uint)(val * 101);
                }
                return HResults.S_OK;
            }
            if (dispId == 11 && (flags & (ushort)InvokeKind.Method) != 0 && dp->ArgCount == 1)
            {
                NativeVariant arg = ((NativeVariant*)dp->Args)[0];
                int val = arg.Vt == (ushort)VarType.I4 ? (int)arg.Int64 : (short)arg.Int64;
                host.LastArgValue = val;
                if (res != null)
                {
                    res->Vt = (ushort)VarType.I4;
                    res->Int64 = (uint)(val + 1);
                }
                return HResults.S_OK;
            }
            return HResults.DISP_E_MEMBERNOTFOUND;
        }
    }

    private sealed class TestParameterizedPropTypeLib : IDisposable
    {
        private readonly string _path;
        private readonly nint _typeLib;

        public nint TypeInfo { get; }

        private TestParameterizedPropTypeLib(string path, nint typeLib, nint typeInfo)
        {
            _path = path;
            _typeLib = typeLib;
            TypeInfo = typeInfo;
        }

        public static TestParameterizedPropTypeLib Create()
        {
            string path = Path.Combine(Path.GetTempPath(), $"calcdb-w75-prop-{Guid.NewGuid():N}.tlb");
            Guid libId = Guid.NewGuid();
            Guid dispId = Guid.NewGuid();

            Assert.Equal(0, CreateTypeLib2(3 /* SYS_WIN64 */, path, out nint createLib));
            nint stdole = 0;
            nint stdoleDisp = 0;
            nint createType = 0;
            try
            {
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, int>)Vt(createLib)[6])(createLib, &libId));
                fixed (char* libName = "Wave75PropLib")
                {
                    Assert.Equal(0, ((delegate* unmanaged<nint, char*, int>)Vt(createLib)[4])(createLib, libName));
                }
                Assert.Equal(0, LoadTypeLibEx("stdole2.tlb", 2, out stdole));
                Guid iidDisp = ComIids.IDispatch;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(stdole)[6])(stdole, &iidDisp, &stdoleDisp));

                fixed (char* typeName = "IWave75Host")
                {
                    Assert.Equal(0, ((delegate* unmanaged<nint, char*, int, nint*, int>)Vt(createLib)[3])(createLib, typeName, 4 /* TKIND_DISPATCH */, &createType));
                }
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, int>)Vt(createType)[3])(createType, &dispId));
                uint href = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)Vt(createType)[8])(createType, stdoleDisp, &href));
                Assert.Equal(0, ((delegate* unmanaged<nint, uint, uint, int>)Vt(createType)[10])(createType, 0, href));

                AddOneArgIntMember(createType, 0, 10, invokeKind: 2 /* INVOKE_PROPERTYGET */, "CellAt", "index");
                AddOneArgIntMember(createType, 1, 11, invokeKind: 1 /* INVOKE_FUNC */, "Ping", "x");

                Assert.Equal(0, ((delegate* unmanaged<nint, int>)Vt(createType)[25])(createType));
                Assert.Equal(0, ((delegate* unmanaged<nint, int>)Vt(createLib)[12])(createLib));

                Guid iidLib = new("00020402-0000-0000-C000-000000000046");
                nint typeLib = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(createLib)[0])(createLib, &iidLib, &typeLib));
                nint typeInfo = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(typeLib)[6])(typeLib, &dispId, &typeInfo));
                return new TestParameterizedPropTypeLib(path, typeLib, typeInfo);
            }
            finally
            {
                if (createType != 0) _ = ReleaseCom(createType);
                if (stdoleDisp != 0) _ = ReleaseCom(stdoleDisp);
                if (stdole != 0) _ = ReleaseCom(stdole);
                if (createLib != 0) _ = ReleaseCom(createLib);
            }
        }

        private static void AddOneArgIntMember(nint createType, uint index, int memid, int invokeKind, string name, string paramName)
        {
            var fd = (FuncDescNative*)NativeMemory.AllocZeroed((nuint)sizeof(FuncDescNative));
            var param = (ElemDescNative*)NativeMemory.AllocZeroed((nuint)sizeof(ElemDescNative));
            try
            {
                param->Type.Vt = 3; // VT_I4
                param->Param.Flags = 1; // PARAMFLAG_FIN
                fd->MemberId = memid;
                fd->Parameters = (nint)param;
                fd->FuncKind = 4; // FUNC_DISPATCH
                fd->InvokeKind = invokeKind;
                fd->CallConv = 4; // CC_STDCALL
                fd->ParameterCount = 1;
                fd->Result.Type.Vt = 3; // VT_I4
                Assert.Equal(0, ((delegate* unmanaged<nint, uint, FuncDescNative*, int>)Vt(createType)[9])(createType, index, fd));
                fixed (char* n0 = name)
                fixed (char* n1 = paramName)
                {
                    nint* names = stackalloc nint[2];
                    names[0] = (nint)n0;
                    names[1] = (nint)n1;
                    Assert.Equal(0, ((delegate* unmanaged<nint, uint, nint*, uint, int>)Vt(createType)[15])(createType, index, names, 2));
                }
            }
            finally
            {
                NativeMemory.Free(param);
                NativeMemory.Free(fd);
            }
        }

        public void Dispose()
        {
            if (TypeInfo != 0) _ = ReleaseCom(TypeInfo);
            if (_typeLib != 0) _ = ReleaseCom(_typeLib);
            if (File.Exists(_path))
            {
                try { File.Delete(_path); } catch { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TypeDescNative { public nint Inner; public ushort Vt; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParamDescNative { public nint Extension; public ushort Flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ElemDescNative { public TypeDescNative Type; public ParamDescNative Param; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FuncDescNative
        {
            public int MemberId;
            public nint Scodes;
            public nint Parameters;
            public int FuncKind;
            public int InvokeKind;
            public int CallConv;
            public short ParameterCount;
            public short OptionalCount;
            public short VtableOffset;
            public short ScodeCount;
            public ElemDescNative Result;
            public ushort FuncFlags;
        }
    }

    private static nint* Vt(nint unknown) => *(nint**)unknown;

    private static uint ReleaseCom(nint unknown) => ((delegate* unmanaged<nint, uint>)Vt(unknown)[2])(unknown);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateTypeLib2(int sysKind, string file, out nint createTypeLib);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LoadTypeLibEx(string file, int regKind, out nint typeLib);
}
