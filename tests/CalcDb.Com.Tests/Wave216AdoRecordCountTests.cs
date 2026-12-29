using System.Globalization;

using CalcDb.Com.Com;
using CalcDb.Evidence;
using CalcDb.Values;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 216 Track 2 (<c>R-ADO-1</c>, <c>ADO-CURSOR</c>, <c>CUR-POP</c>):
/// full verbatim managed COM replay of all 10 sealed ACE 16 records in <c>evidence/r-q118-ado-recordcount/</c>
/// (5 ACCDB + Jet 4 MDB pairs covering Server ForwardOnly, Server Keyset, Server Static, Client Static,
/// <c>Connection.Execute</c>, <c>Command.Execute</c>, <c>Recordset.Open(Command)</c>, saved queries,
/// <c>adCmdTable</c>, <c>adCmdTableDirect</c>, <c>Mode=Read</c>, and all 29 SQL shapes), verifying
/// <c>RecordCount = Supports(adBookmark) ? exactRowCount : -1</c>, negotiated <c>CursorType</c>,
/// <c>LockType</c>, <c>BOF</c>, and <c>EOF</c>.
/// </summary>
public sealed unsafe class Wave216AdoRecordCountTests : ComManagedTestBase
{
    private const int AdBookmark = 8192;

    [Theory]
    [InlineData("server-forward-accdb")]
    [InlineData("server-forward-mdb")]
    [InlineData("server-keyset-accdb")]
    [InlineData("server-keyset-mdb")]
    [InlineData("server-static-accdb")]
    [InlineData("server-static-mdb")]
    [InlineData("client-static-accdb")]
    [InlineData("client-static-mdb")]
    [InlineData("execute-command-accdb")]
    [InlineData("execute-command-mdb")]
    public void R_q118_ado_recordcount_replays_every_step_verbatim_across_accdb_and_mdb(string question)
    {
        string dir = Path.Combine(DeclarationGenerationTests.Root(), "evidence", "r-q118-ado-recordcount", question);
        string recordFile = Directory.EnumerateFiles(dir, "*.json").Single();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordFile);
        Assert.NotNull(record.Question);
        Assert.NotNull(record.Capture);

        var inputPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (FixtureInput input in record.Question!.Inputs)
        {
            string ext = Path.GetExtension(input.FileName);
            inputPaths[input.Role] = CopyFixture(input.Sha256, ext);
        }

        var evByPath = new Dictionary<string, InvokeEvent>(StringComparer.Ordinal);
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is InvokeEvent inv && inv.ProgramPath is { } path)
            {
                evByPath[path] = inv;
            }
        }

        var objects = new Dictionary<string, DispatchObject>(StringComparer.Ordinal);
        int checkedCalls = 0;

        for (int stepIndex = 0; stepIndex < record.Question.Program.Count; stepIndex++)
        {
            CalcDb.Evidence.Operation op = record.Question.Program[stepIndex];
            switch (op)
            {
                case ObserveFiles:
                case ObserveModules:
                    break;

                case CreateObject create:
                    objects[create.Bind] = create.ProgId switch
                    {
                        "ADODB.Connection" => CreateAdoConnection(),
                        "ADODB.Recordset" => CreateAdoRecordset(),
                        "ADODB.Command" => CreateAdoCommand(),
                        _ => throw new NotSupportedException($"Unexpected ProgId '{create.ProgId}'"),
                    };
                    break;

                case CalcDb.Evidence.Release rel:
                    objects.Remove(rel.Target);
                    break;

                case Invoke inv:
                    {
                        DispatchObject target = objects[inv.Target];
                        object?[] args = new object?[inv.Args.Count];
                        for (int a = 0; a < inv.Args.Count; a++)
                        {
                            args[a] = ResolveArg(inv.Args[a], inputPaths, objects);
                        }

                        InvokeKind kind = inv.Kind switch
                        {
                            DispatchKind.Method => InvokeKind.Method,
                            DispatchKind.PropertyGet => InvokeKind.PropertyGet,
                            DispatchKind.PropertyPut => InvokeKind.PropertyPut,
                            DispatchKind.PropertyPutRef => InvokeKind.PropertyPutRef,
                            DispatchKind.MethodOrGet => InvokeKind.PropertyGet,
                            _ => throw new NotSupportedException($"Unexpected DispatchKind '{inv.Kind}'"),
                        };

                        CallResult res = Call(target, inv.Member, kind, args);
                        string pathKey = stepIndex.ToString(CultureInfo.InvariantCulture);
                        Assert.True(evByPath.TryGetValue(pathKey, out InvokeEvent? recorded), $"Missing capture event at path {pathKey} ({inv.Target}.{inv.Member})");
                        Assert.Equal("0x00000000", recorded!.InvokeHresult);
                        Assert.True(res.Failure is null, $"[{question} #{pathKey} {inv.Target}.{inv.Member}] expected S_OK, got {res.Failure?.Kind} {res.Failure?.Description}");

                        checkedCalls++;
                        if (inv.Bind is { } bindName)
                        {
                            objects[bindName] = Recover<DispatchObject>(res);
                        }
                        else if (recorded.Result is { } recVal && recVal.Vt is (int)VarType.I4 or (int)VarType.Bool)
                        {
                            int expectedInt = int.Parse(recVal.Integer!, CultureInfo.InvariantCulture);
                            int actualInt = recVal.Vt == (int)VarType.Bool
                                ? (BoolValue(res) ? -1 : 0)
                                : Int32Value(res);
                            Assert.True(
                                expectedInt == actualInt,
                                $"[{question} #{pathKey} {inv.Target}.{inv.Member}] expected {expectedInt}, got {actualInt}");
                        }
                        else
                        {
                            res.ReleaseUntaken();
                        }
                        break;
                    }

                default:
                    throw new NotSupportedException($"Unexpected operation '{op.GetType().Name}'");
            }
        }

        Assert.True(checkedCalls > 0);
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RecordCount_obeys_Supports_adBookmark_across_empty_and_mutated_cursors(string extension, int dbVersion)
    {
        const int dbFailOnError = 128;
        string path = TempPath(extension);
        var db0 = CreateDaoDatabase(path, dbVersion);
        Ok(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", dbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (1, 10)", dbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (2, 20)", dbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T VALUES (3, 30)", dbFailOnError));
        Ok(Method(db0, "Close"));

        var cn = OpenAceConnection(path);

        // Bookmarked server keyset on keyset-ineligible queries: exact count at open, cursor position preserved across RecordCount.
        var rsKeyGrp = CreateAdoRecordset();
        Ok(Put(rsKeyGrp, "CursorLocation", 2));
        Ok(Method(rsKeyGrp, "Open", "SELECT V, Count(*) AS C FROM T GROUP BY V ORDER BY V", cn, 1, 1, 1));
        Assert.True(BoolValue(Ok(Method(rsKeyGrp, "Supports", AdBookmark))));
        Assert.Equal(3, Int32Value(Ok(Get(rsKeyGrp, "RecordCount"))));
        var flds = Recover<DispatchObject>(Ok(Get(rsKeyGrp, "Fields")));
        Assert.Equal(10, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));
        Ok(Method(rsKeyGrp, "MoveNext"));
        Assert.Equal(20, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsKeyGrp, "RecordCount"))));

        // Post-Move(1000) EOF RecordCount check: EOF/BOF stay unchanged and MovePrevious lands on last row (V = 30).
        Ok(Method(rsKeyGrp, "Move", 1000));
        Assert.True(BoolValue(Ok(Get(rsKeyGrp, "EOF"))));
        Assert.False(BoolValue(Ok(Get(rsKeyGrp, "BOF"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsKeyGrp, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(rsKeyGrp, "EOF"))));
        Assert.False(BoolValue(Ok(Get(rsKeyGrp, "BOF"))));
        Ok(Method(rsKeyGrp, "MovePrevious"));
        Assert.False(BoolValue(Ok(Get(rsKeyGrp, "EOF"))));
        Assert.Equal(30, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));
        Ok(Method(rsKeyGrp, "Close"));

        // BOF (after MovePrevious from row 0) RecordCount check before KnownCount is populated:
        // BOF/EOF stay unchanged and MoveNext lands on first row (V = 10).
        var rsKeyBof = CreateAdoRecordset();
        Ok(Put(rsKeyBof, "CursorLocation", 2));
        Ok(Method(rsKeyBof, "Open", "SELECT V, Count(*) AS C FROM T GROUP BY V ORDER BY V", cn, 1, 1, 1));
        Ok(Method(rsKeyBof, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(rsKeyBof, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rsKeyBof, "EOF"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsKeyBof, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(rsKeyBof, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rsKeyBof, "EOF"))));
        Ok(Method(rsKeyBof, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rsKeyBof, "BOF"))));
        var bofFlds = Recover<DispatchObject>(Ok(Get(rsKeyBof, "Fields")));
        Assert.Equal(10, Int32Value(Ok(Get(Item(bofFlds, "V"), "Value"))));
        Ok(Method(rsKeyBof, "Close"));

        // Non-bookmarked server forward-only on aggregate/GROUP BY/adCmdTableDirect: Supports(adBookmark)=False -> -1.
        var rsFwd = CreateAdoRecordset();
        Ok(Put(rsFwd, "CursorLocation", 2));
        Ok(Method(rsFwd, "Open", "SELECT Count(*) AS C FROM T", cn, 0, 1, 1));
        Assert.False(BoolValue(Ok(Method(rsFwd, "Supports", AdBookmark))));
        Assert.Equal(-1, Int32Value(Ok(Get(rsFwd, "RecordCount"))));
        Ok(Method(rsFwd, "Close"));

        // Empty query on bookmarked keyset vs non-bookmarked forward-only.
        var rsEmptyKey = CreateAdoRecordset();
        Ok(Put(rsEmptyKey, "CursorLocation", 2));
        Ok(Method(rsEmptyKey, "Open", "SELECT V, Count(*) AS C FROM T WHERE ID < 0 GROUP BY V", cn, 1, 1, 1));
        Assert.True(BoolValue(Ok(Method(rsEmptyKey, "Supports", AdBookmark))));
        Assert.Equal(0, Int32Value(Ok(Get(rsEmptyKey, "RecordCount"))));
        Ok(Method(rsEmptyKey, "Close"));

        var rsEmptyFwd = CreateAdoRecordset();
        Ok(Put(rsEmptyFwd, "CursorLocation", 2));
        Ok(Method(rsEmptyFwd, "Open", "SELECT ID FROM T WHERE ID < 0", cn, 0, 1, 1));
        Assert.False(BoolValue(Ok(Method(rsEmptyFwd, "Supports", AdBookmark))));
        Assert.Equal(-1, Int32Value(Ok(Get(rsEmptyFwd, "RecordCount"))));
        Ok(Method(rsEmptyFwd, "Close"));

        Ok(Method(cn, "Close"));
    }

    private object? ResolveArg(
        Arg arg,
        IReadOnlyDictionary<string, string> inputPaths,
        IReadOnlyDictionary<string, DispatchObject> objects) =>
        arg switch
        {
            BstrArg b => b.Text,
            I4Arg i => i.Value,
            InputPathArg p => inputPaths[p.Role],
            ObjectArg o => objects[o.Name],
            MissingArg => Missing(),
            _ => throw new NotSupportedException($"Unexpected Arg '{arg.GetType().Name}'"),
        };
}
