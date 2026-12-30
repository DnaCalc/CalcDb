using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W224A regression tests (<c>W-14</c>, <c>II-10</c>, <c>II-11</c>, <c>II-12</c>):
/// <list type="bullet">
/// <item><see cref="ComDatabaseSession.ExpressionPrograms"/> caches <c>FieldValidationRuleValidator</c> programs and
/// advances <see cref="ExpressionProgramCache.CurrentSchemaGeneration"/> + evicts stale entries on DDL.</item>
/// <item><see cref="SelectRecordsetObject"/> Find criteria backed by <see cref="ExpressionProgram"/> +
/// <see cref="ExpressionEvaluator"/> releases host invoker leases deterministically on replacement, rejection, and Close.</item>
/// <item>Shared immutable <see cref="BoundSelect"/> evaluates interleaved across multiple
/// <see cref="SelectCursor"/> instances with zero shared mutable evaluator state.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave224ShimRetirementTests : ComManagedTestBase
{
    [Fact]
    public void Session_ExpressionPrograms_caches_validation_rules_and_invalidates_on_schema_ddl()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG PRIMARY KEY, A LONG, B LONG)"));

            ExpressionProgramCache cache = db.ExpressionPrograms;
            long genAfterCreate = cache.CurrentSchemaGeneration;
            Assert.True(genAfterCreate >= 2);
            Assert.Equal(0, cache.Count);

            // Repeated Field.DefaultValue validation populates and hits ExpressionProgramCache cleanly.
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject tdef = Item(tdefs, "Items");
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(tdef, "Fields")));
            DispatchObject fldA = Item(fields, "A");

            // First DefaultValue put misses the cache and inserts; schema publish then advances generation & clears cache.
            long missesBefore = cache.Misses;
            Ok(Put(fldA, "DefaultValue", "=42"));
            Assert.True(cache.Misses > missesBefore);
            long genAfterDefaultPut = cache.CurrentSchemaGeneration;
            Assert.True(genAfterDefaultPut > genAfterCreate);
            Assert.Equal(0, cache.Count);

            // Direct validator calls against the same schema generation hit the cache without recompiling.
            TableDefinition def1 = db.Sql.Table("Items")!;
            ColumnDescriptor colA = def1.Columns.Single(c => c.Name == "A");
            long hitsBefore = cache.Hits;
            Assert.Null(FieldValidationRuleValidator.Validate("Items", def1, colA, "> 0", db.CreateExpressionContext(ExpressionUse.ValidationRule), cache));
            Assert.Equal(1, cache.Count);
            Assert.Null(FieldValidationRuleValidator.Validate("Items", def1, colA, "> 0", db.CreateExpressionContext(ExpressionUse.ValidationRule), cache));
            Assert.Equal(hitsBefore + 1, cache.Hits);

            // TableDef.ValidationRule references [A] and [B]; populate cache before dropping column B.
            Assert.Null(FieldValidationRuleValidator.ValidateTableRule(def1, "[A] < [B]", db.CreateExpressionContext(ExpressionUse.ValidationRule), cache));
            Assert.Equal(2, cache.Count);

            // ALTER TABLE DROP COLUMN advances SchemaGeneration and clears cached ExpressionPrograms.
            Ok(Method(db, "Execute", "ALTER TABLE Items DROP COLUMN B"));
            Assert.True(cache.CurrentSchemaGeneration > genAfterDefaultPut);
            Assert.Equal(0, cache.Count);

            // Post-DDL TableDef.ValidationRule referencing dropped column [B] MUST fail binding, never hit a stale cached program.
            TableDefinition def2 = db.Sql.Table("Items")!;
            Failure? postDropFailure = FieldValidationRuleValidator.ValidateTableRule(def2, "[A] < [B]", db.CreateExpressionContext(ExpressionUse.ValidationRule), cache);
            Assert.NotNull(postDropFailure);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void SelectRecordset_Find_criteria_releases_host_leases_on_replacement_rejection_and_close()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, S TEXT(40))"));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'alpha')"));
            Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'beta')"));

            var invoker1 = new TrackedEchoInvokerOwner();
            var invoker2 = new TrackedEchoInvokerOwner();
            var invoker3 = new TrackedEchoInvokerOwner();
            using var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            session.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "EchoId1",
                ProviderIdentity = "W224.Host1",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByValVariant("id", 0)],
                ResultContract = new ResultContract(VarType.I4),
                PolicyCapabilityIdentity = "dna.host.w224.echoid1",
                InvokerOwner = invoker1,
            });
            session.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "EchoId2",
                ProviderIdentity = "W224.Host2",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByValVariant("id", 0)],
                ResultContract = new ResultContract(VarType.I4),
                PolicyCapabilityIdentity = "dna.host.w224.echoid2",
                InvokerOwner = invoker2,
            });
            session.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "EchoId3",
                ProviderIdentity = "W224.Host3",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByValVariant("id", 0)],
                ResultContract = new ResultContract(VarType.I4),
                PolicyCapabilityIdentity = "dna.host.w224.echoid3",
                InvokerOwner = invoker3,
            });
            session.PolicyPublisher.GrantCapability("dna.host.w224.echoid1");
            session.PolicyPublisher.GrantCapability("dna.host.w224.echoid2");
            session.PolicyPublisher.GrantCapability("dna.host.w224.echoid3");
            db.AttachHostExtension(session);

            DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, S FROM T ORDER BY ID", 2)));
            try
            {
                // 1. Valid host criteria binds EchoId1; unregistering provider keeps invoker1 alive ONLY via SelectRecordset's lease.
                Ok(Method(rs, "FindFirst", "EchoId1(ID) = 2"));
                Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
                DispatchObject rsFields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                Assert.Equal("beta", TextValue(Ok(Get(Item(rsFields, "S"), "Value"))));
                session.Registry.Unregister("EchoId1");
                Assert.Equal(1, invoker1.RetainCount);

                // 2. Replacing criteria with EchoId3 disposes EchoId1's evaluator AND releases EchoId1's host lease (RetainCount -> 0!).
                Ok(Method(rs, "FindFirst", "EchoId3(ID) = 1"));
                Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
                Assert.Equal("alpha", TextValue(Ok(Get(Item(rsFields, "S"), "Value"))));
                Assert.Equal(0, invoker1.RetainCount);

                // 3. Rejected non-Boolean host criteria (DAO 3001) releases EchoId2's host lease immediately (RetainCount -> 0 after unregister!).
                CallResult nonBool = Method(rs, "FindFirst", "EchoId2(ID) + 1");
                Assert.NotNull(nonBool.Failure);
                Assert.Equal(3001, nonBool.Failure!.Number & 0xFFFF);
                session.Registry.Unregister("EchoId2");
                Assert.Equal(0, invoker2.RetainCount);

                // Unregister EchoId3 while rs is still open: SelectRecordset still holds EchoId3's lease (RetainCount == 1).
                session.Registry.Unregister("EchoId3");
                Assert.Equal(1, invoker3.RetainCount);
            }
            finally
            {
                Ok(Method(rs, "Close"));
            }

            // 4. Closing the recordset MUST release EchoId3's retained criteria lease cleanly to 0!
            Assert.Equal(0, invoker3.RetainCount);
        }
        finally
        {
            if (!db.Closed)
            {
                Ok(Method(db, "Close"));
            }
        }
    }

    [Fact]
    public void Shared_BoundSelect_interleaves_across_two_SelectCursors_without_shared_evaluator_state()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Nums (ID LONG PRIMARY KEY, G TEXT(10), V LONG)"));
            for (int i = 1; i <= 20; i++)
            {
                string grp = (i % 2 == 0) ? "even" : "odd";
                Ok(Method(db, "Execute", $"INSERT INTO Nums VALUES ({i}, '{grp}', {i * 10})"));
            }

            const string sql = "SELECT G, Sum(V) AS Total, Count(*) AS Cnt FROM Nums WHERE V >= [pMin] GROUP BY G HAVING Sum(V) > 0 ORDER BY G";
            using SelectSyntax? syntax = SqlParser.Parse(sql, out SqlFailure? parseFail);
            Assert.Null(parseFail);
            using BoundSelect plan = BoundSelect.Bind(syntax!, db.Sql, out SqlFailure? bindFail)!;
            Assert.Null(bindFail);

            // Open two concurrent cursors over the EXACT SAME immutable BoundSelect with different parameter values.
            using SelectCursor c1 = SelectCursor.Open(plan, db.Sql, ResultKind.Snapshot, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }], out SqlFailure? openFail1)!;
            using SelectCursor c2 = SelectCursor.Open(plan, db.Sql, ResultKind.Snapshot, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 150 }], out SqlFailure? openFail2)!;
            Assert.Null(openFail1);
            Assert.Null(openFail2);

            // Interleave reads across both cursors: zero cross-contamination of evaluator stacks/scratch/slots.
            var rows1 = new List<(string G, double Total, int Cnt)>();
            var rows2 = new List<(string G, double Total, int Cnt)>();
            while (!c1.Eof || !c2.Eof)
            {
                if (!c1.Eof)
                {
                    Assert.True(c1.Read(0, out NativeVariant g1, out _));
                    Assert.True(c1.Read(1, out NativeVariant t1, out _));
                    Assert.True(c1.Read(2, out NativeVariant n1, out _));
                    rows1.Add((Marshal.PtrToStringBSTR(g1.Pointer), t1.Double, (int)n1.Int64));
                    c1.MoveNext();
                }
                if (!c2.Eof)
                {
                    Assert.True(c2.Read(0, out NativeVariant g2, out _));
                    Assert.True(c2.Read(1, out NativeVariant t2, out _));
                    Assert.True(c2.Read(2, out NativeVariant n2, out _));
                    rows2.Add((Marshal.PtrToStringBSTR(g2.Pointer), t2.Double, (int)n2.Int64));
                    c2.MoveNext();
                }
            }

            Assert.Equal([("even", 1100.0, 10), ("odd", 1000.0, 10)], rows1);
            Assert.Equal([("even", 540.0, 3), ("odd", 510.0, 3)], rows2);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private sealed class TrackedEchoInvokerOwner : IHostInvokerOwner
    {
        private int _retains;
        private int _totalRetains;

        public string ProviderIdentity => "W224.Host";

        public long ProviderIncarnation => 1;

        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public int RetainCount => Volatile.Read(ref _retains);

        public int TotalRetains => Volatile.Read(ref _totalRetains);

        public IHostInvokerOwner Retain()
        {
            Interlocked.Increment(ref _retains);
            Interlocked.Increment(ref _totalRetains);
            return new RetainedLease(this);
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request)
        {
            int val = request.Arguments.Count == 1 ? (int)request.Arguments[0].ReadBorrowedVariant().Int64 : 0;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(val));
        }

        public void Dispose() { }

        private sealed class RetainedLease(TrackedEchoInvokerOwner owner) : IHostInvokerOwner
        {
            private int _disposed;

            public string ProviderIdentity => owner.ProviderIdentity;

            public long ProviderIncarnation => owner.ProviderIncarnation;

            public HostApartmentContext ApartmentContext => owner.ApartmentContext;

            public IHostInvokerOwner Retain() => owner.Retain();

            public HostInvokeOutcome Invoke(HostInvokeRequest request) => owner.Invoke(request);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._retains);
                }
            }
        }
    }
}
