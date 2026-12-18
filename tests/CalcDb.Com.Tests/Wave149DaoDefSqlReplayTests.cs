using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using Xunit.Abstractions;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 149 Track 1 managed DAO COM replay tests (<c>R-SQL-1</c>, <c>R-SQL-3</c>, <c>R-STRING-1</c>, <c>R-CAT-1</c>,
/// <c>W-06/parser-binder-scan</c>, <c>W-07/saved-definition</c>) grounded in all 5 remaining read-only / QueryDef
/// <c>r-def-expr-sql</c> sealed ACE 16 records:
/// <list type="bullet">
///   <item><c>evidence/r-def-expr-sql/params-undeclared-host-names</c> (<c>80b9661c4f.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-join-syntax-forms</c> (<c>0de19f645c.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/str-sql-text-edge-bytes</c> (<c>ce1931d13d.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-querydef-names</c> (<c>2af3791a03.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-querydef-create-texts</c> (<c>de3cc11c88.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave149DaoDefSqlReplayTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const string DefExprSqlMainFixture = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    private static string RepoRoot() => DeclarationGenerationTests.Root();

    private static EvidenceRecord LoadRecord(string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", "r-def-expr-sql", question);
        string file = Directory.EnumerateFiles(dir, "*.json").Single();
        return EvidenceJson.Read<EvidenceRecord>(file);
    }

    [Fact]
    public void Params_undeclared_host_names_replays_every_parameter_recordset_and_error_verbatim()
    {
        EvidenceRecord record = LoadRecord("params-undeclared-host-names");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, readOnly: true, engine: eng);

        List<string> mismatches = [];
        int checkedCount = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent createCall
                || createCall.Member != "CreateQueryDef"
                || createCall.Args.Count < 2
                || createCall.Args[1].Text is not { } sql)
            {
                continue;
            }
            checkedCount++;
            CallResult qdRes = Method(db, "CreateQueryDef", "", sql);
            if (!CheckOutcome(createCall, qdRes, sql, mismatches))
            {
                continue;
            }

            DispatchObject qd = Recover<DispatchObject>(qdRes);
            DispatchObject? pColl = null;
            DispatchObject? rs = null;
            DispatchObject? flds = null;
            int paramIdx = 0;
            int fieldIdx = 0;
            int rowIdx = 0;
            bool rsBroken = false;

            for (int j = i + 1; j < events.Count; j++)
            {
                if (events[j] is not InvokeEvent ce)
                {
                    continue;
                }
                if (ce.Member == "CreateQueryDef")
                {
                    break;
                }
                if (ce.Member == "Parameters" && ce.Target == createCall.Bind)
                {
                    pColl = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
                    paramIdx = 0;
                }
                else if (ce.Member == "Count" && pColl is not null && ce.Target == createCall.Bind + "p")
                {
                    CallResult cntRes = Get(pColl, "Count");
                    if (CheckOutcome(ce, cntRes, $"{sql} Parameters.Count", mismatches) && cntRes.Failure is null)
                    {
                        short actCnt = Int16Value(cntRes);
                        short expCnt = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                        if (actCnt != expCnt)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql}: expected Parameters.Count={expCnt}, got {actCnt}");
                        }
                    }
                }
                else if (ce.Member == "Name" && pColl is not null && ce.Target == createCall.Bind + "x")
                {
                    CallResult itemRes = Get(pColl, "Item", paramIdx);
                    if (itemRes.Failure is not null)
                    {
                        mismatches.Add($"[{ce.ProgramPath}] {sql} param[{paramIdx}]: Item failed {itemRes.Failure.Description}");
                    }
                    else
                    {
                        DispatchObject p = Recover<DispatchObject>(itemRes);
                        string act = TextValue(Ok(Get(p, "Name")));
                        string exp = ce.Result!.Text!;
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} param[{paramIdx}]: expected Name \"{exp}\", got \"{act}\"");
                        }
                    }
                }
                else if (ce.Member == "Type" && pColl is not null && ce.Target == createCall.Bind + "x")
                {
                    CallResult itemRes = Get(pColl, "Item", paramIdx);
                    if (itemRes.Failure is null)
                    {
                        DispatchObject p = Recover<DispatchObject>(itemRes);
                        short act = Int16Value(Ok(Get(p, "Type")));
                        short exp = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} param[{paramIdx}]: expected Type {exp}, got {act}");
                        }
                    }
                }
                else if (ce.Member == "Direction" && pColl is not null && ce.Target == createCall.Bind + "x")
                {
                    CallResult itemRes = Get(pColl, "Item", paramIdx++);
                    if (itemRes.Failure is null)
                    {
                        DispatchObject p = Recover<DispatchObject>(itemRes);
                        short act = Int16Value(Ok(Get(p, "Direction")));
                        short exp = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} param[{paramIdx - 1}]: expected Direction {exp}, got {act}");
                        }
                    }
                }
                else if (ce.Member == "OpenRecordset" && ce.Target == createCall.Bind)
                {
                    CallResult openRes = Method(qd, "OpenRecordset", DbOpenSnapshot);
                    if (CheckOutcome(ce, openRes, $"{sql} OpenRecordset", mismatches) && openRes.Failure is null)
                    {
                        rs = Recover<DispatchObject>(openRes);
                        rowIdx = 0;
                        rsBroken = false;
                    }
                    else
                    {
                        rs = null;
                        rsBroken = true;
                    }
                }
                else if (rs is not null && !rsBroken && ce.Member == "EOF" && ce.Result?.Integer is { } expEofStr)
                {
                    bool expEof = expEofStr != "0";
                    bool actEof = BoolValue(Ok(Get(rs, "EOF")));
                    if (actEof != expEof)
                    {
                        mismatches.Add($"[{ce.ProgramPath}] {sql} row {rowIdx}: expected EOF={expEof}, got {actEof}");
                        rsBroken = true;
                    }
                    else if (!actEof)
                    {
                        flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                        fieldIdx = 0;
                    }
                }
                else if (rs is not null && !rsBroken && flds is not null && ce.Target.EndsWith('x') && ce.Member == "Value")
                {
                    DispatchObject field = Item(flds, fieldIdx++);
                    CallResult valRes = Get(field, "Value");
                    if (valRes.Failure is not null || !ValuesMatch(ce.Result, valRes))
                    {
                        mismatches.Add($"[{ce.ProgramPath}] {sql} row {rowIdx}: expected {DescribeExpected(ce.Result)}, got {(valRes.Failure is not null ? valRes.Failure.Description : DescribeActual(valRes))}");
                    }
                    valRes.ReleaseUntaken();
                }
                else if (rs is not null && !rsBroken && ce.Member == "MoveNext")
                {
                    Ok(Method(rs, "MoveNext"));
                    rowIdx++;
                }
                else if (rs is not null && ce.Member == "Close" && ce.Target.StartsWith("rs", StringComparison.Ordinal))
                {
                    Method(rs, "Close").ReleaseUntaken();
                    rs = null;
                }
                else if (ce.Member == "Errors" && ce.Target == "eng")
                {
                    VerifyErrors(eng, events, j, sql, mismatches);
                }
            }
        }

        output.WriteLine($"params-undeclared-host-names: {checkedCount} queries checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void Sql_join_syntax_forms_replays_every_openrecordset_and_error_verbatim()
    {
        EvidenceRecord record = LoadRecord("sql-join-syntax-forms");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, readOnly: true, engine: eng);

        List<string> mismatches = [];
        int checkedCount = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent openCall
                || openCall.Member != "OpenRecordset"
                || openCall.Args.Count < 1
                || openCall.Args[0].Text is not { } sql)
            {
                continue;
            }
            checkedCount++;
            CallResult actual = Method(db, "OpenRecordset", sql, DbOpenSnapshot);
            if (!CheckOutcome(openCall, actual, sql, mismatches))
            {
                continue;
            }
            if (actual.Failure is null)
            {
                DispatchObject rs = Recover<DispatchObject>(actual);
                try
                {
                    VerifyRecordsetRows(rs, openCall.Bind!, events, i, sql, mismatches);
                }
                finally
                {
                    Method(rs, "Close").ReleaseUntaken();
                }
            }
            for (int j = i + 1; j < events.Count; j++)
            {
                if (events[j] is InvokeEvent ce)
                {
                    if (ce.Member == "OpenRecordset")
                    {
                        break;
                    }
                    if (ce.Member == "Errors" && ce.Target == "eng")
                    {
                        VerifyErrors(eng, events, j, sql, mismatches);
                        break;
                    }
                }
            }
        }

        output.WriteLine($"sql-join-syntax-forms: {checkedCount} queries checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void Str_sql_text_edge_bytes_replays_every_openrecordset_execute_and_error_verbatim()
    {
        EvidenceRecord record = LoadRecord("str-sql-text-edge-bytes");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, readOnly: false, engine: eng);

        List<string> mismatches = [];
        int checkedCount = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent call || call.Target != "db")
            {
                continue;
            }
            if (call.Member == "OpenRecordset" && call.Args.Count >= 1)
            {
                checkedCount++;
                string label = DescribeArg(call.Args[0]);
                CallResult actual = CallWithCapturedBstr(db, "OpenRecordset", call.Args[0], DbOpenSnapshot);
                if (!CheckOutcome(call, actual, label, mismatches))
                {
                    continue;
                }
                if (actual.Failure is null)
                {
                    DispatchObject rs = Recover<DispatchObject>(actual);
                    try
                    {
                        VerifyRecordsetRows(rs, call.Bind!, events, i, label, mismatches);
                    }
                    finally
                    {
                        Method(rs, "Close").ReleaseUntaken();
                    }
                }
                VerifyFollowingErrors(eng, events, i, "OpenRecordset", label, mismatches);
            }
            else if (call.Member == "Execute" && call.Args.Count >= 2)
            {
                checkedCount++;
                string label = DescribeArg(call.Args[0]);
                int opts = int.Parse(call.Args[1].Integer!, CultureInfo.InvariantCulture);
                CallResult actual = CallWithCapturedBstr(db, "Execute", call.Args[0], opts);
                CheckOutcome(call, actual, label, mismatches);
                actual.ReleaseUntaken();

                for (int j = i + 1; j < events.Count; j++)
                {
                    if (events[j] is not InvokeEvent ce)
                    {
                        continue;
                    }
                    if (ce.Target == "db" && ce.Member is "OpenRecordset" or "Execute" or "Close")
                    {
                        break;
                    }
                    if (ce.Target == "db" && ce.Member == "RecordsAffected")
                    {
                        int exp = int.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                        int act = Int32Value(Ok(Get(db, "RecordsAffected")));
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {label}: expected RecordsAffected={exp}, got {act}");
                        }
                    }
                    else if (ce.Target == "eng" && ce.Member == "Errors")
                    {
                        VerifyErrors(eng, events, j, label, mismatches);
                    }
                }
            }
        }

        output.WriteLine($"str-sql-text-edge-bytes: {checkedCount} statements checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void Sql_querydef_names_replays_every_create_open_and_refresh_order_verbatim()
    {
        EvidenceRecord record = LoadRecord("sql-querydef-names");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, readOnly: false, engine: eng);

        List<string> mismatches = [];
        int checkedCount = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent call)
            {
                continue;
            }
            if (call.Target == "db" && call.Member == "CreateQueryDef" && call.Args.Count >= 2)
            {
                checkedCount++;
                string qName = call.Args[0].Text!;
                string qSql = call.Args[1].Text!;
                string label = $"CreateQueryDef({Escape(qName)})";
                CallResult res = Method(db, "CreateQueryDef", qName, qSql);
                if (CheckOutcome(call, res, label, mismatches) && res.Failure is null)
                {
                    DispatchObject qd = Recover<DispatchObject>(res);
                    if (i + 1 < events.Count && events[i + 1] is InvokeEvent nameEv && nameEv.Member == "Name")
                    {
                        string actName = TextValue(Ok(Get(qd, "Name")));
                        string expName = nameEv.Result!.Text!;
                        if (actName != expName)
                        {
                            mismatches.Add($"[{nameEv.ProgramPath}] {label}: expected Name={Escape(expName)}, got {Escape(actName)}");
                        }
                    }
                }
            }
            else if (call.Target == "db" && call.Member == "OpenRecordset" && call.Args.Count >= 1)
            {
                checkedCount++;
                string qName = call.Args[0].Text!;
                string label = $"OpenRecordset({Escape(qName)})";
                CallResult res = Method(db, "OpenRecordset", qName, DbOpenSnapshot);
                if (CheckOutcome(call, res, label, mismatches) && res.Failure is null)
                {
                    DispatchObject rs = Recover<DispatchObject>(res);
                    try
                    {
                        VerifyRecordsetRows(rs, call.Bind!, events, i, label, mismatches);
                    }
                    finally
                    {
                        Method(rs, "Close").ReleaseUntaken();
                    }
                }
            }
            else if (call.Target == "db" && call.Member == "QueryDefs")
            {
                DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
                Ok(Method(qdfs, "Refresh"));
                List<string> expectedNames = [];
                short? expectedCount = null;
                for (int j = i + 1; j < events.Count; j++)
                {
                    if (events[j] is not InvokeEvent ce)
                    {
                        continue;
                    }
                    if (ce.Target == "qdfs" && ce.Member == "Count" && expectedCount is null)
                    {
                        expectedCount = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                    }
                    else if (ce.Target == "qx" && ce.Member == "Name")
                    {
                        expectedNames.Add(ce.Result!.Text!);
                    }
                }
                short actCount = Int16Value(Ok(Get(qdfs, "Count")));
                if (expectedCount is { } ec && actCount != ec)
                {
                    mismatches.Add($"QueryDefs.Count: expected {ec}, got {actCount}");
                }
                int min = Math.Min(actCount, expectedNames.Count);
                for (int idx = 0; idx < min; idx++)
                {
                    DispatchObject qx = Item(qdfs, idx);
                    string actName = TextValue(Ok(Get(qx, "Name")));
                    if (actName != expectedNames[idx])
                    {
                        mismatches.Add($"QueryDefs[{idx}].Name: expected {Escape(expectedNames[idx])}, got {Escape(actName)}");
                    }
                }
            }
        }

        output.WriteLine($"sql-querydef-names: {checkedCount} calls checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void Sql_querydef_create_texts_replays_every_create_readback_and_reopen_verbatim()
    {
        EvidenceRecord record = LoadRecord("sql-querydef-create-texts");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, readOnly: false, engine: eng);
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));

        List<string> mismatches = [];
        int checkedCount = 0;

        int reopenIndex = -1;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent call)
            {
                continue;
            }
            if (call.Target == "db" && call.Member == "Close")
            {
                reopenIndex = i;
                break;
            }
            if (call.Target == "qdfs" && call.Member == "Count")
            {
                short exp = short.Parse(call.Result!.Integer!, CultureInfo.InvariantCulture);
                short act = Int16Value(Ok(Get(qdfs, "Count")));
                if (act != exp)
                {
                    mismatches.Add($"[{call.ProgramPath}] qdfs.Count: expected {exp}, got {act}");
                }
            }
            else if (call.Target == "db" && call.Member == "CreateQueryDef")
            {
                checkedCount++;
                string qName = call.Args[0].Text!;
                string qSql = call.Args[1].Text!;
                string label = $"CreateQueryDef({qName}, {Escape(qSql)})";
                CallResult res = Method(db, "CreateQueryDef", qName, qSql);
                if (!CheckOutcome(call, res, label, mismatches) || res.Failure is not null)
                {
                    continue;
                }
                DispatchObject qd = Recover<DispatchObject>(res);
                for (int j = i + 1; j < events.Count; j++)
                {
                    if (events[j] is not InvokeEvent ce)
                    {
                        continue;
                    }
                    if (ce.Target != call.Bind)
                    {
                        break;
                    }
                    if (ce.Member == "SQL")
                    {
                        CallResult sqlRes = Get(qd, "SQL");
                        if (CheckOutcome(ce, sqlRes, $"{label}.SQL", mismatches))
                        {
                            string act = TextValue(sqlRes);
                            string exp = ce.Result!.Text!;
                            if (act != exp)
                            {
                                mismatches.Add($"[{ce.ProgramPath}] {label}.SQL: expected {Escape(exp)}, got {Escape(act)}");
                            }
                        }
                    }
                    else if (ce.Member == "Type")
                    {
                        short act = Int16Value(Ok(Get(qd, "Type")));
                        short exp = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {label}.Type: expected {exp}, got {act}");
                        }
                    }
                    else if (ce.Member == "ReturnsRecords")
                    {
                        bool act = BoolValue(Ok(Get(qd, "ReturnsRecords")));
                        bool exp = ce.Result!.Integer != "0";
                        if (act != exp)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {label}.ReturnsRecords: expected {exp}, got {act}");
                        }
                    }
                }
            }
        }

        Ok(Method(db, "Close"));
        DatabaseObject db2 = OpenDaoPath(path, readOnly: true, engine: eng);
        DispatchObject qs2 = Recover<DispatchObject>(Ok(Get(db2, "QueryDefs")));

        for (int i = reopenIndex + 1; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent call)
            {
                continue;
            }
            if (call.Target == "qs41" && call.Member == "Count")
            {
                short exp = short.Parse(call.Result!.Integer!, CultureInfo.InvariantCulture);
                short act = Int16Value(Ok(Get(qs2, "Count")));
                if (act != exp)
                {
                    mismatches.Add($"[{call.ProgramPath}] reopen QueryDefs.Count: expected {exp}, got {act}");
                }
            }
            else if (call.Target == "qs41" && call.Member == "Item")
            {
                string qName = call.Args[0].Text!;
                CallResult itemRes = Get(qs2, "Item", qName);
                if (!CheckOutcome(call, itemRes, $"reopen QueryDefs({qName})", mismatches) || itemRes.Failure is not null)
                {
                    continue;
                }
                DispatchObject qd2 = Recover<DispatchObject>(itemRes);
                if (i + 1 < events.Count && events[i + 1] is InvokeEvent sqlEv && sqlEv.Member == "SQL")
                {
                    CallResult sqlRes = Get(qd2, "SQL");
                    if (CheckOutcome(sqlEv, sqlRes, $"reopen {qName}.SQL", mismatches))
                    {
                        string act = TextValue(sqlRes);
                        string exp = sqlEv.Result!.Text!;
                        if (act != exp)
                        {
                            mismatches.Add($"[{sqlEv.ProgramPath}] reopen {qName}.SQL: expected {Escape(exp)}, got {Escape(act)}");
                        }
                    }
                }
            }
        }

        output.WriteLine($"sql-querydef-create-texts: {checkedCount} queries checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    private CallResult CallWithCapturedBstr(DispatchObject target, string member, CapturedValue bstrArg, int secondArg)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
        nint[] cells = new nint[decl.Parameters.Count];
        NativeVariant* arg0 = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        nint rawBstr = bstrArg.Bytes is { } hex
            ? Bstrs.FromBytes(Convert.FromHexString(hex))
            : Marshal.StringToBSTR(bstrArg.Text ?? "");
        arg0->Vt = (ushort)VarType.Bstr;
        arg0->Pointer = rawBstr;
        cells[0] = (nint)arg0;
        cells[1] = AllocArg(secondArg);
        try
        {
            return target.Run(decl, cells);
        }
        finally
        {
            if (rawBstr != 0)
            {
                Marshal.FreeBSTR(rawBstr);
            }
            NativeMemory.Free(arg0);
        }
    }

    private void VerifyFollowingErrors(DBEngineObject eng, IReadOnlyList<CaptureEvent> events, int startIdx, string stopMember, string label, List<string> mismatches)
    {
        for (int j = startIdx + 1; j < events.Count; j++)
        {
            if (events[j] is InvokeEvent ce)
            {
                if (ce.Target == "db" && ce.Member is "OpenRecordset" or "Execute" or "Close")
                {
                    break;
                }
                if (ce.Target == "eng" && ce.Member == "Errors")
                {
                    VerifyErrors(eng, events, j, label, mismatches);
                    break;
                }
            }
        }
    }

    private void VerifyErrors(DBEngineObject eng, IReadOnlyList<CaptureEvent> events, int errorsEventIdx, string label, List<string> mismatches)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        int errIdx = 0;
        for (int k = errorsEventIdx + 1; k < events.Count; k++)
        {
            if (events[k] is not InvokeEvent ee)
            {
                continue;
            }
            if (ee.Target is not ("errs" or "e"))
            {
                break;
            }
            if (ee.Target == "errs" && ee.Member == "Count")
            {
                short exp = short.Parse(ee.Result!.Integer!, CultureInfo.InvariantCulture);
                short act = Int16Value(Ok(Get(errs, "Count")));
                if (act != exp)
                {
                    mismatches.Add($"[{ee.ProgramPath}] {label} Errors.Count: expected {exp}, got {act}");
                    return;
                }
            }
            else if (ee.Target == "e" && ee.Member == "Number")
            {
                DispatchObject eObj = Item(errs, errIdx);
                int exp = int.Parse(ee.Result!.Integer!, CultureInfo.InvariantCulture);
                int act = Int32Value(Ok(Get(eObj, "Number")));
                if (act != exp)
                {
                    mismatches.Add($"[{ee.ProgramPath}] {label} Errors[{errIdx}].Number: expected {exp}, got {act}");
                }
            }
            else if (ee.Target == "e" && ee.Member == "Description")
            {
                DispatchObject eObj = Item(errs, errIdx);
                string exp = ee.Result!.Text!;
                string act = TextValue(Ok(Get(eObj, "Description")));
                if (act != exp)
                {
                    mismatches.Add($"[{ee.ProgramPath}] {label} Errors[{errIdx}].Description: expected \"{Escape(exp)}\", got \"{Escape(act)}\"");
                }
            }
            else if (ee.Target == "e" && ee.Member == "Source")
            {
                DispatchObject eObj = Item(errs, errIdx++);
                string exp = ee.Result!.Text!;
                string act = TextValue(Ok(Get(eObj, "Source")));
                if (act != exp)
                {
                    mismatches.Add($"[{ee.ProgramPath}] {label} Errors[{errIdx - 1}].Source: expected \"{exp}\", got \"{act}\"");
                }
            }
        }
    }

    private void VerifyRecordsetRows(DispatchObject rs, string rsBind, IReadOnlyList<CaptureEvent> events, int openIdx, string label, List<string> mismatches)
    {
        int rowIdx = 0;
        int fieldIdx = 0;
        DispatchObject? flds = null;
        string fldsBind = rsBind + "f";
        string fldItemBind = rsBind + "x";

        for (int j = openIdx + 1; j < events.Count; j++)
        {
            if (events[j] is not InvokeEvent ce)
            {
                continue;
            }
            if (ce.Target == "db" && ce.Member is "OpenRecordset" or "Execute" or "CreateQueryDef" or "Close")
            {
                break;
            }
            if (ce.Target == rsBind && ce.Member == "Close")
            {
                break;
            }
            if (ce.Target == rsBind && ce.Member == "EOF" && ce.Result?.Integer is { } expEofStr)
            {
                bool expEof = expEofStr != "0";
                CallResult eofRes = Get(rs, "EOF");
                if (eofRes.Failure is not null)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx}: EOF failed {eofRes.Failure.Kind} {eofRes.Failure.Number} \"{eofRes.Failure.Description}\"");
                    return;
                }
                bool actEof = BoolValue(eofRes);
                if (actEof != expEof)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx}: expected EOF={expEof}, got {actEof}");
                    return;
                }
                if (!actEof)
                {
                    flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                    fieldIdx = 0;
                }
            }
            else if (ce.Target == fldsBind && ce.Member == "Count" && flds is not null)
            {
                short expCount = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                short actCount = Int16Value(Ok(Get(flds, "Count")));
                if (actCount != expCount)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx}: expected Fields.Count={expCount}, got {actCount}");
                    return;
                }
            }
            else if (ce.Target == fldItemBind && ce.Member == "Name" && flds is not null)
            {
                CallResult itemRes = Get(flds, "Item", fieldIdx);
                if (itemRes.Failure is not null)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx} col {fieldIdx}: Fields.Item failed {itemRes.Failure.Kind} {itemRes.Failure.Number} \"{itemRes.Failure.Description}\"");
                    return;
                }
                DispatchObject field = Recover<DispatchObject>(itemRes);
                CallResult nameRes = Get(field, "Name");
                if (nameRes.Failure is not null || !ValuesMatch(ce.Result, nameRes))
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx} col {fieldIdx}: expected Name {DescribeExpected(ce.Result)}, got {(nameRes.Failure is not null ? nameRes.Failure.Description : DescribeActual(nameRes))}");
                }
                nameRes.ReleaseUntaken();
            }
            else if (ce.Target == fldItemBind && ce.Member == "Type" && flds is not null)
            {
                DispatchObject field = Item(flds, fieldIdx);
                short expType = short.Parse(ce.Result!.Integer!, CultureInfo.InvariantCulture);
                short actType = Int16Value(Ok(Get(field, "Type")));
                if (actType != expType)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx} col {fieldIdx}: expected Type {expType}, got {actType}");
                }
            }
            else if (ce.Target == fldItemBind && ce.Member == "Value" && flds is not null)
            {
                DispatchObject field = Item(flds, fieldIdx++);
                CallResult valRes = Get(field, "Value");
                if (valRes.Failure is not null)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx} col {fieldIdx - 1}: expected {DescribeExpected(ce.Result)}, got fail {valRes.Failure.Kind} {valRes.Failure.Number} \"{valRes.Failure.Description}\"");
                }
                else if (!ValuesMatch(ce.Result, valRes))
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx} col {fieldIdx - 1}: expected {DescribeExpected(ce.Result)}, got {DescribeActual(valRes)}");
                }
                valRes.ReleaseUntaken();
            }
            else if (ce.Target == rsBind && ce.Member == "MoveNext")
            {
                CallResult moveRes = Method(rs, "MoveNext");
                if (moveRes.Failure is not null)
                {
                    mismatches.Add($"[{ce.ProgramPath}] {label} row {rowIdx}: MoveNext failed {moveRes.Failure.Kind} {moveRes.Failure.Number} \"{moveRes.Failure.Description}\"");
                    return;
                }
                rowIdx++;
            }
        }
    }

    private static bool CheckOutcome(InvokeEvent ev, CallResult actual, string label, List<string> mismatches)
    {
        bool expectedFail = ev.InvokeHresult is { } hr && !string.Equals(hr, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase);
        if (expectedFail)
        {
            int expectedNum = ParseScodeNumber(ev.ExcepInfo?.Scode);
            string expectedSource = ev.ExcepInfo?.Source?.Text ?? "";
            string expectedDesc = ev.ExcepInfo?.Description?.Text ?? "";
            bool expectedErrorInfo = ev.ErrorInfo?.Present == true;
            if (actual.Failure is null)
            {
                mismatches.Add($"[{ev.ProgramPath}] {label}: expected fail {expectedNum} {expectedSource} \"{Escape(expectedDesc)}\", got S_OK");
                actual.ReleaseUntaken();
                return false;
            }
            if (actual.Failure.Kind != FailureKind.Dao
                || actual.Failure.Number != expectedNum
                || actual.Failure.Source != expectedSource
                || actual.Failure.Description != expectedDesc
                || actual.Failure.PublishesErrorInfo != expectedErrorInfo)
            {
                mismatches.Add($"[{ev.ProgramPath}] {label}: expected DAO {expectedNum} {expectedSource} (ei={expectedErrorInfo}) \"{Escape(expectedDesc)}\", got {actual.Failure.Kind} {actual.Failure.Number} {actual.Failure.Source} (ei={actual.Failure.PublishesErrorInfo}) \"{Escape(actual.Failure.Description ?? "")}\"");
                return false;
            }
            return true;
        }
        if (actual.Failure is not null)
        {
            mismatches.Add($"[{ev.ProgramPath}] {label}: expected S_OK, got {actual.Failure.Kind} {actual.Failure.Number} {actual.Failure.Source} \"{Escape(actual.Failure.Description ?? "")}\"");
            return false;
        }
        return true;
    }

    private static string DescribeArg(CapturedValue arg) =>
        arg.Bytes is { } hex ? $"bytes({hex.Length / 2}B:{hex[..Math.Min(hex.Length, 48)]})" : Escape(arg.Text ?? "");

    private static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                sb.Append($"\\u{(int)ch:X4}");
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static int ParseScodeNumber(string? scode)
    {
        if (string.IsNullOrEmpty(scode))
        {
            return 0;
        }
        string hex = scode.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? scode[2..] : scode;
        return uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw)
            ? (int)(raw & 0xFFFF)
            : 0;
    }

    private static bool ValuesMatch(CapturedValue? expected, CallResult actual)
    {
        if (expected is null || (!actual.HasScalar && actual.Value is null))
        {
            return false;
        }
        NativeVariant v = actual.HasScalar ? actual.Scalar : *actual.Value!.Pointer;
        if (v.Vt != expected.Vt)
        {
            return false;
        }
        return (VarType)expected.Vt switch
        {
            VarType.Null => true,
            VarType.I2 => long.TryParse(expected.Integer, CultureInfo.InvariantCulture, out long i2) && unchecked((short)v.Int64) == i2,
            VarType.I4 => long.TryParse(expected.Integer, CultureInfo.InvariantCulture, out long i4) && unchecked((int)v.Int64) == i4,
            VarType.R8 or VarType.Date => expected.Bits is { } bits && BitConverter.DoubleToInt64Bits(v.Double) == BitConverter.ToInt64(Convert.FromHexString(bits)),
            VarType.Bstr => BstrMatches(v.Pointer, expected),
            _ => false,
        };
    }

    private static bool BstrMatches(nint bstr, CapturedValue expected)
    {
        if (expected.Bytes is { } hex)
        {
            byte[] expBytes = Convert.FromHexString(hex);
            ReadOnlySpan<byte> actBytes = bstr == 0 ? default : Bstrs.Bytes(bstr);
            return actBytes.SequenceEqual(expBytes);
        }
        string act = bstr == 0 ? "" : Marshal.PtrToStringBSTR(bstr);
        return act == (expected.Text ?? "");
    }

    private static string DescribeExpected(CapturedValue? expected) => expected is null
        ? "<null>"
        : expected.Bytes is { } hex
            ? $"vt={expected.Vt} bytes({hex})"
            : $"vt={expected.Vt} text=\"{Escape(expected.Text ?? expected.Integer ?? expected.Bits ?? "")}\"";

    private static string DescribeActual(CallResult actual)
    {
        NativeVariant v = actual.HasScalar ? actual.Scalar : *actual.Value!.Pointer;
        return (VarType)v.Vt switch
        {
            VarType.Bstr when v.Pointer != 0 => $"vt={v.Vt} bytes({Convert.ToHexStringLower(Bstrs.Bytes(v.Pointer))})",
            VarType.I2 => $"vt={v.Vt} i2={unchecked((short)v.Int64)}",
            VarType.I4 => $"vt={v.Vt} i4={unchecked((int)v.Int64)}",
            VarType.Null => "vt=1 Null",
            _ => $"vt={v.Vt} i64={v.Int64}",
        };
    }
}
