using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoParametersObject = CalcDb.Com.Ado.ParametersObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoQueryDefObject = CalcDb.Com.Dao.QueryDefObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 141 Track 1 (<c>R-ADO-1</c>, <c>II-12 §17</c>, <c>BUG-SMP-063</c>):
/// replays every call of
/// <c>evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb/r-q84-ready-gate.ado-command-storedproc-action-and-appendchunk-accdb.498e6ea9ae.a1.json</c>
/// (ACCDB <c>ADODB.Command(adCmdStoredProc)</c> saved parameterized UPDATE/INSERT/DELETE action queries and
/// <c>Parameter.AppendChunk</c> for <c>adLongVarWChar(203)</c> and <c>adLongVarBinary(205)</c>), verifies persisted
/// readback across reopen, and asserts honest <c>NotModelled.*</c> boundaries for unrecorded MDB, option, type,
/// attribute, and chunk-lifecycle neighbours.
/// </summary>
public sealed unsafe class Wave141AdoStoredProcAndAppendChunkTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int AdCmdText = 1;
    private const int AdCmdStoredProc = 4;
    private const int AdExecuteNoRecords = 128;
    private const int AdParamInput = 1;
    private const int AdParamOutput = 2;
    private const int AdParamLong = 128;
    private const int AdInteger = 3;
    private const int AdVarWChar = 202;
    private const int AdLongVarWChar = 203;
    private const int AdLongVarBinary = 205;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w141-ado-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1410, Standalone: true, 0, 0, 0, 0, 0));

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

    [Fact]
    public void Replay_498e6ea9ae_command_storedproc_actions_and_parameter_appendchunk_matches_ace16()
    {
        string dbPath = Path.Combine(_dir, "q84-ado-cmd-sp-appendchunk.accdb");

        // Calls 3-8: create fresh ACCDB, Docs table, and 2 initial rows via DAO.
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, DbLangGeneral, DbVersion120));
        OkVoid(Method(db0, "Execute", "CREATE TABLE Docs (DocId LONG PRIMARY KEY, Title TEXT(30), Body MEMO, Payload LONGBINARY, Score LONG)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Docs (DocId, Title, Body, Score) VALUES (1, 'First', 'init-body-1', 10)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Docs (DocId, Title, Body, Score) VALUES (2, 'Second', 'init-body-2', 20)", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        // Calls 13-20: reopen and create 3 parameterized action QueryDefs (qUpdateScore, qInsertDoc, qDeleteDoc).
        DaoDatabaseObject dbq = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        _ = As<DaoQueryDefObject>(Method(dbq, "CreateQueryDef", "qUpdateScore", "PARAMETERS pId Long, pScore Long; UPDATE Docs SET Score = pScore WHERE DocId = pId"));
        _ = As<DaoQueryDefObject>(Method(dbq, "CreateQueryDef", "qInsertDoc", "PARAMETERS pId Long, pTitle Text(30), pScore Long; INSERT INTO Docs (DocId, Title, Score) VALUES (pId, pTitle, pScore)"));
        _ = As<DaoQueryDefObject>(Method(dbq, "CreateQueryDef", "qDeleteDoc", "PARAMETERS pId Long; DELETE FROM Docs WHERE DocId = pId"));
        OkVoid(Method(dbq, "Close"));

        // Calls 27-34: open ADODB.Connection via Microsoft.ACE.OLEDB.12.0.
        ConnectionObject cn = OpenAceConnection(dbPath);

        // Calls 35-48: qUpdateScore via Command(adCmdStoredProc, adExecuteNoRecords) -> null dispatch, ByRef RecordsAffected = 1.
        {
            AdoCommandObject cmdUpd = CreateAdoCommand();
            OkVoid(PutRef(cmdUpd, "ActiveConnection", cn));
            OkVoid(Put(cmdUpd, "CommandText", "qUpdateScore"));
            OkVoid(Put(cmdUpd, "CommandType", AdCmdStoredProc));
            AdoParameterObject pu1 = As<AdoParameterObject>(Method(cmdUpd, "CreateParameter", "pId", AdInteger, AdParamInput, 4, 1));
            AdoParameterObject pu2 = As<AdoParameterObject>(Method(cmdUpd, "CreateParameter", "pScore", AdInteger, AdParamInput, 4, 99));
            AdoParametersObject pus = As<AdoParametersObject>(Get(cmdUpd, "Parameters"));
            OkVoid(Method(pus, "Append", pu1));
            OkVoid(Method(pus, "Append", pu2));
            ExecuteExpectNullDispatchAndAffected(cmdUpd, AdExecuteNoRecords, expectedAffected: 1);
        }

        // Calls 49-65: qInsertDoc via Command(adCmdStoredProc, adExecuteNoRecords) -> null dispatch, ByRef RecordsAffected = 1.
        {
            AdoCommandObject cmdIns = CreateAdoCommand();
            OkVoid(PutRef(cmdIns, "ActiveConnection", cn));
            OkVoid(Put(cmdIns, "CommandText", "qInsertDoc"));
            OkVoid(Put(cmdIns, "CommandType", AdCmdStoredProc));
            AdoParameterObject pi1 = As<AdoParameterObject>(Method(cmdIns, "CreateParameter", "pId", AdInteger, AdParamInput, 4, 3));
            AdoParameterObject pi2 = As<AdoParameterObject>(Method(cmdIns, "CreateParameter", "pTitle", AdVarWChar, AdParamInput, 30, "Third"));
            AdoParameterObject pi3 = As<AdoParameterObject>(Method(cmdIns, "CreateParameter", "pScore", AdInteger, AdParamInput, 4, 30));
            AdoParametersObject pis = As<AdoParametersObject>(Get(cmdIns, "Parameters"));
            OkVoid(Method(pis, "Append", pi1));
            OkVoid(Method(pis, "Append", pi2));
            OkVoid(Method(pis, "Append", pi3));
            ExecuteExpectNullDispatchAndAffected(cmdIns, AdExecuteNoRecords, expectedAffected: 1);
        }

        // Calls 66-69: readback after UPDATE + INSERT -> (1, First, 99), (2, Second, 20), (3, Third, 30).
        Assert.Equal(
            [(1, "First", 99), (2, "Second", 20), (3, "Third", 30)],
            ReadDocRows(cn));

        // Calls 70-80: qDeleteDoc via Command(adCmdStoredProc, adExecuteNoRecords) -> null dispatch, ByRef RecordsAffected = 1.
        {
            AdoCommandObject cmdDel = CreateAdoCommand();
            OkVoid(PutRef(cmdDel, "ActiveConnection", cn));
            OkVoid(Put(cmdDel, "CommandText", "qDeleteDoc"));
            OkVoid(Put(cmdDel, "CommandType", AdCmdStoredProc));
            AdoParameterObject pd1 = As<AdoParameterObject>(Method(cmdDel, "CreateParameter", "pId", AdInteger, AdParamInput, 4, 2));
            AdoParametersObject pds = As<AdoParametersObject>(Get(cmdDel, "Parameters"));
            OkVoid(Method(pds, "Append", pd1));
            ExecuteExpectNullDispatchAndAffected(cmdDel, AdExecuteNoRecords, expectedAffected: 1);
        }

        // Calls 81-84: readback after DELETE -> (1, First, 99), (3, Third, 30).
        Assert.Equal(
            [(1, "First", 99), (3, "Third", 30)],
            ReadDocRows(cn));

        // Calls 85-99: Parameter.AppendChunk on adLongVarWChar (203) -> "ChunkOne-" + "ChunkTwo".
        {
            AdoCommandObject cmdMemo = CreateAdoCommand();
            OkVoid(PutRef(cmdMemo, "ActiveConnection", cn));
            OkVoid(Put(cmdMemo, "CommandText", "UPDATE Docs SET Body = ? WHERE DocId = 1"));
            OkVoid(Put(cmdMemo, "CommandType", AdCmdText));
            AdoParameterObject pm1 = As<AdoParameterObject>(Method(cmdMemo, "CreateParameter", "pBody", AdLongVarWChar, AdParamInput, 100));
            Assert.Equal(0, Int32Val(Get(pm1, "Attributes")));
            OkVoid(Put(pm1, "Attributes", AdParamLong));
            OkVoid(Method(pm1, "AppendChunk", "ChunkOne-"));
            OkVoid(Method(pm1, "AppendChunk", "ChunkTwo"));
            AdoParametersObject pms = As<AdoParametersObject>(Get(cmdMemo, "Parameters"));
            OkVoid(Method(pms, "Append", pm1));
            ExecuteExpectNullDispatchAndAffected(cmdMemo, AdExecuteNoRecords, expectedAffected: 1);
        }

        // Calls 100-105: readback Body -> ActualSize = 34, Value = "ChunkOne-ChunkTwo".
        {
            AdoRecordsetObject rsBody = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT DocId, Body FROM Docs WHERE DocId = 1"));
            AdoFieldsObject fsBody = As<AdoFieldsObject>(Get(rsBody, "Fields"));
            Assert.Equal(2, Int32Val(Get(fsBody, "Count")));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(fsBody, "Item", 0));
            Assert.Equal("DocId", Str(Get(f0, "Name")));
            Assert.Equal(4, Int32Val(Get(f0, "ActualSize")));
            Assert.Equal(1, Int32Val(Get(f0, "Value")));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(fsBody, "Item", 1));
            Assert.Equal("Body", Str(Get(f1, "Name")));
            Assert.Equal(34, Int32Val(Get(f1, "ActualSize")));
            Assert.Equal("ChunkOne-ChunkTwo", Str(Get(f1, "Value")));
            OkVoid(Method(rsBody, "Close"));
        }

        // Calls 106-120: Parameter.AppendChunk on adLongVarBinary (205) -> 01020304 + aabbccdd.
        {
            AdoCommandObject cmdBin = CreateAdoCommand();
            OkVoid(PutRef(cmdBin, "ActiveConnection", cn));
            OkVoid(Put(cmdBin, "CommandText", "UPDATE Docs SET Payload = ? WHERE DocId = 1"));
            OkVoid(Put(cmdBin, "CommandType", AdCmdText));
            AdoParameterObject pb1 = As<AdoParameterObject>(Method(cmdBin, "CreateParameter", "pPayload", AdLongVarBinary, AdParamInput, 100));
            Assert.Equal(0, Int32Val(Get(pb1, "Attributes")));
            OkVoid(Put(pb1, "Attributes", AdParamLong));
            OkVoid(Method(pb1, "AppendChunk", new byte[] { 0x01, 0x02, 0x03, 0x04 }));
            OkVoid(Method(pb1, "AppendChunk", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }));
            AdoParametersObject pbs = As<AdoParametersObject>(Get(cmdBin, "Parameters"));
            OkVoid(Method(pbs, "Append", pb1));
            ExecuteExpectNullDispatchAndAffected(cmdBin, AdExecuteNoRecords, expectedAffected: 1);
        }

        // Calls 121-127: readback Payload -> ActualSize = 8, Value = 01020304aabbccdd.
        {
            AdoRecordsetObject rsPay = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT DocId, Payload FROM Docs WHERE DocId = 1"));
            AdoFieldsObject fsPay = As<AdoFieldsObject>(Get(rsPay, "Fields"));
            Assert.Equal(2, Int32Val(Get(fsPay, "Count")));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(fsPay, "Item", 0));
            Assert.Equal("DocId", Str(Get(f0, "Name")));
            Assert.Equal(4, Int32Val(Get(f0, "ActualSize")));
            Assert.Equal(1, Int32Val(Get(f0, "Value")));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(fsPay, "Item", 1));
            Assert.Equal("Payload", Str(Get(f1, "Name")));
            Assert.Equal(8, Int32Val(Get(f1, "ActualSize")));
            Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD }, ByteArrayVal(Get(f1, "Value")));
            OkVoid(Method(rsPay, "Close"));
        }

        OkVoid(Method(cn, "Close"));

        // Reopen fresh ADO Connection to confirm full persistence of all saved-action and AppendChunk writes.
        ConnectionObject cnVerify = OpenAceConnection(dbPath);
        try
        {
            Assert.Equal([(1, "First", 99), (3, "Third", 30)], ReadDocRows(cnVerify));
            AdoRecordsetObject rsV = As<AdoRecordsetObject>(Method(cnVerify, "Execute", "SELECT Body, Payload FROM Docs WHERE DocId = 1"));
            AdoFieldsObject fsV = As<AdoFieldsObject>(Get(rsV, "Fields"));
            Assert.Equal("ChunkOne-ChunkTwo", Str(Get(As<AdoFieldObject>(Get(fsV, "Item", 0)), "Value")));
            Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD }, ByteArrayVal(Get(As<AdoFieldObject>(Get(fsV, "Item", 1)), "Value")));
            OkVoid(Method(rsV, "Close"));
        }
        finally
        {
            OkVoid(Method(cnVerify, "Close"));
        }
    }

    [Fact]
    public void Saved_action_command_and_parameter_appendchunk_gate_unrecorded_neighbors_honestly()
    {
        string accdbPath = Path.Combine(_dir, "neg-accdb.accdb");
        string mdbPath = Path.Combine(_dir, "neg-mdb.mdb");
        DBEngineObject eng = CreateEngine();

        CreateSavedActionFixture(eng, accdbPath, DbVersion120);
        CreateSavedActionFixture(eng, mdbPath, DbVersion40);

        // 1. ACCDB saved action Command boundaries:
        ConnectionObject cnAccdb = OpenAceConnection(accdbPath);
        try
        {
            // (a) Without adExecuteNoRecords -> NotModelled.AdoSavedActionQuery.
            AdoCommandObject cmdNoFlag = CreateStoredProcCommand(cnAccdb, "qUpd", ("pId", AdInteger, 4, 1), ("pScore", AdInteger, 4, 77));
            Failure fNoFlag = Fail(ExecuteWithByRefAffected(cmdNoFlag, options: 0, out _));
            Assert.Equal(HResults.E_NOTIMPL, fNoFlag.Scode);
            Assert.Contains("NotModelled.AdoSavedActionQuery", fNoFlag.Description);

            // (b) Prepared = true -> NotModelled.AdoSavedActionQuery.
            AdoCommandObject cmdPrep = CreateStoredProcCommand(cnAccdb, "qUpd", ("pId", AdInteger, 4, 1), ("pScore", AdInteger, 4, 77));
            OkVoid(Put(cmdPrep, "Prepared", true));
            Failure fPrep = Fail(ExecuteWithByRefAffected(cmdPrep, options: AdExecuteNoRecords, out _));
            Assert.Equal(HResults.E_NOTIMPL, fPrep.Scode);
            Assert.Contains("NotModelled.AdoSavedActionQuery", fPrep.Description);

            // (c) Non-parameterized saved action query via Command(adCmdStoredProc, adExecuteNoRecords) -> NotModelled.AdoSavedActionQuery.
            AdoCommandObject cmdZero = CreateAdoCommand();
            OkVoid(PutRef(cmdZero, "ActiveConnection", cnAccdb));
            OkVoid(Put(cmdZero, "CommandText", "qUpdAll"));
            OkVoid(Put(cmdZero, "CommandType", AdCmdStoredProc));
            Failure fZero = Fail(ExecuteWithByRefAffected(cmdZero, options: AdExecuteNoRecords, out _));
            Assert.Equal(HResults.E_NOTIMPL, fZero.Scode);
            Assert.Contains("NotModelled.AdoSavedActionQuery", fZero.Description);

            // (d) Scalar Parameters argument (not appended Parameters collection) -> NotModelled.AdoSavedActionQuery.
            AdoCommandObject cmdScalar = CreateAdoCommand();
            OkVoid(PutRef(cmdScalar, "ActiveConnection", cnAccdb));
            OkVoid(Put(cmdScalar, "CommandText", "qDelOne"));
            OkVoid(Put(cmdScalar, "CommandType", AdCmdStoredProc));
            MemberDecl execMember = cmdScalar.Declaration.Member("Execute", InvokeKind.Method);
            Failure fScalar = Fail(cmdScalar.Run(execMember, [ByRefEmptyCell(out _), Arg(1), Arg(AdExecuteNoRecords)]));
            Assert.Equal(HResults.E_NOTIMPL, fScalar.Scode);
            Assert.Contains("NotModelled.AdoSavedActionQuery", fScalar.Description);

            // (e) Too few parameters still fails ACE 3061 (r-oledb-odbc/param-edge #123 regression guard).
            AdoCommandObject cmdTooFew = CreateStoredProcCommand(cnAccdb, "qUpd", ("pId", AdInteger, 4, 1));
            Failure fTooFew = Fail(ExecuteWithByRefAffected(cmdTooFew, options: AdExecuteNoRecords, out _));
            Assert.Equal(unchecked((int)0x80040E10), fTooFew.Scode);
            Assert.Contains("Too few parameters. Expected 2.", fTooFew.Description);

            // 2. Parameter.AppendChunk validation boundaries:
            AdoCommandObject cmdChunk = CreateAdoCommand();
            OkVoid(PutRef(cmdChunk, "ActiveConnection", cnAccdb));
            OkVoid(Put(cmdChunk, "CommandText", "UPDATE Docs SET Body = ? WHERE DocId = 1"));
            OkVoid(Put(cmdChunk, "CommandType", AdCmdText));

            // (a) Missing adParamLong (Attributes = 0) -> NotModelled.AdoParameterAppendChunkNotLong.
            AdoParameterObject pNoLong = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p1", AdLongVarWChar, AdParamInput, 100));
            Assert.Contains("NotModelled.AdoParameterAppendChunkNotLong", Fail(Method(pNoLong, "AppendChunk", "abc")).Description);

            // (b) Non-long type (adVarWChar = 202) with adParamLong -> NotModelled.AdoParameterAppendChunkType.
            AdoParameterObject pWrongType = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p2", AdVarWChar, AdParamInput, 100));
            OkVoid(Put(pWrongType, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkType", Fail(Method(pWrongType, "AppendChunk", "abc")).Description);

            // (c) Non-input Direction (adParamOutput = 2) -> NotModelled.AdoParameterAppendChunkDirection.
            AdoParameterObject pOutDir = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p3", AdLongVarWChar, AdParamOutput, 100));
            OkVoid(Put(pOutDir, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkDirection", Fail(Method(pOutDir, "AppendChunk", "abc")).Description);

            // (c2) Size == 0 with adParamLong -> NotModelled.AdoParameterAppendChunkSize.
            AdoParameterObject pZeroSize = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p3z", AdLongVarWChar, AdParamInput, 0));
            OkVoid(Put(pZeroSize, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkSize", Fail(Method(pZeroSize, "AppendChunk", "abc")).Description);

            // (d) Wrong arg types on 203 (Null, I4, empty BSTR, byte[]) -> NotModelled.AdoParameterAppendChunkArg.
            AdoParameterObject pMemoBad = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p4", AdLongVarWChar, AdParamInput, 10));
            OkVoid(Put(pMemoBad, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pMemoBad, "AppendChunk", (object?)null)).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pMemoBad, "AppendChunk", 42)).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pMemoBad, "AppendChunk", "")).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pMemoBad, "AppendChunk", new byte[] { 1, 2 })).Description);

            // (e) Oversize total length on 203 -> NotModelled.AdoParameterAppendChunkOversize.
            OkVoid(Method(pMemoBad, "AppendChunk", "123456"));
            Assert.Contains("NotModelled.AdoParameterAppendChunkOversize", Fail(Method(pMemoBad, "AppendChunk", "78901")).Description);

            // (f) Wrong arg types on 205 (Null, BSTR, empty byte[], non-zero lower-bound SAFEARRAY) -> NotModelled.AdoParameterAppendChunkArg.
            AdoParameterObject pBinBad = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p5", AdLongVarBinary, AdParamInput, 6));
            OkVoid(Put(pBinBad, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pBinBad, "AppendChunk", (object?)null)).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pBinBad, "AppendChunk", "ab")).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(Method(pBinBad, "AppendChunk", Array.Empty<byte>())).Description);
            {
                nint psaOneBased = SafeArrays.Create(VarType.UI1, (1, 2));
                OwnedVariant ovOneBased = OwnedVariant.TakeArray(psaOneBased, VarType.UI1);
                _ownedVariants.Add(ovOneBased);
                MemberDecl appendChunkMember = pBinBad.Declaration.Member("AppendChunk", InvokeKind.Method);
                Assert.Contains("NotModelled.AdoParameterAppendChunkArg", Fail(pBinBad.Run(appendChunkMember, [(nint)ovOneBased.Pointer])).Description);
            }

            // (g) Oversize total length on 205 -> NotModelled.AdoParameterAppendChunkOversize.
            OkVoid(Method(pBinBad, "AppendChunk", new byte[] { 1, 2, 3, 4 }));
            Assert.Contains("NotModelled.AdoParameterAppendChunkOversize", Fail(Method(pBinBad, "AppendChunk", new byte[] { 5, 6, 7 })).Description);

            // (h) AppendChunk after Parameter.Value assignment -> NotModelled.AdoParameterAppendChunkAfterValue.
            AdoParameterObject pAfterVal = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p6", AdLongVarWChar, AdParamInput, 100, "seed"));
            OkVoid(Put(pAfterVal, "Attributes", AdParamLong));
            Assert.Contains("NotModelled.AdoParameterAppendChunkAfterValue", Fail(Method(pAfterVal, "AppendChunk", "more")).Description);

            // (i) AppendChunk after Command.Execute -> NotModelled.AdoParameterAppendChunkAfterExecute;
            //     repeat Command.Execute on the chunked parameter -> NotModelled.AdoParameterAppendChunkRepeatExecute.
            AdoParameterObject pExecOnce = As<AdoParameterObject>(Method(cmdChunk, "CreateParameter", "p7", AdLongVarWChar, AdParamInput, 100));
            OkVoid(Put(pExecOnce, "Attributes", AdParamLong));
            OkVoid(Method(pExecOnce, "AppendChunk", "once"));
            AdoParametersObject pms = As<AdoParametersObject>(Get(cmdChunk, "Parameters"));
            OkVoid(Method(pms, "Append", pExecOnce));
            ExecuteExpectNullDispatchAndAffected(cmdChunk, AdExecuteNoRecords, expectedAffected: 1);
            Assert.Contains("NotModelled.AdoParameterAppendChunkAfterExecute", Fail(Method(pExecOnce, "AppendChunk", "twice")).Description);
            Assert.Contains("NotModelled.AdoParameterAppendChunkRepeatExecute", Fail(ExecuteWithByRefAffected(cmdChunk, AdExecuteNoRecords, out _)).Description);

            // (j) Chunked parameter on non-adCmdText (adCmdStoredProc) -> NotModelled.AdoParameterAppendChunkCommandType.
            AdoCommandObject cmdChunkSp = CreateAdoCommand();
            OkVoid(PutRef(cmdChunkSp, "ActiveConnection", cnAccdb));
            OkVoid(Put(cmdChunkSp, "CommandText", "qUpd"));
            OkVoid(Put(cmdChunkSp, "CommandType", AdCmdStoredProc));
            AdoParameterObject pSpChunk = As<AdoParameterObject>(Method(cmdChunkSp, "CreateParameter", "pBody", AdLongVarWChar, AdParamInput, 100));
            OkVoid(Put(pSpChunk, "Attributes", AdParamLong));
            OkVoid(Method(pSpChunk, "AppendChunk", "chunk"));
            AdoParametersObject psSp = As<AdoParametersObject>(Get(cmdChunkSp, "Parameters"));
            OkVoid(Method(psSp, "Append", pSpChunk));
            Assert.Contains("NotModelled.AdoParameterAppendChunkCommandType", Fail(ExecuteWithByRefAffected(cmdChunkSp, AdExecuteNoRecords, out _)).Description);
        }
        finally
        {
            OkVoid(Method(cnAccdb, "Close"));
        }

        // 3. Jet 4 MDB boundaries: both saved action Command(adCmdStoredProc) and Parameter.AppendChunk execute stay gated.
        byte[] mdbBefore = File.ReadAllBytes(mdbPath);
        ConnectionObject cnMdb = OpenAceConnection(mdbPath);
        try
        {
            AdoCommandObject cmdMdbSp = CreateStoredProcCommand(cnMdb, "qUpd", ("pId", AdInteger, 4, 1), ("pScore", AdInteger, 4, 77));
            Failure fMdbSp = Fail(ExecuteWithByRefAffected(cmdMdbSp, options: AdExecuteNoRecords, out _));
            Assert.Equal(HResults.E_NOTIMPL, fMdbSp.Scode);
            Assert.Contains("NotModelled.AdoSavedActionQuery", fMdbSp.Description);

            AdoCommandObject cmdMdbChunk = CreateAdoCommand();
            OkVoid(PutRef(cmdMdbChunk, "ActiveConnection", cnMdb));
            OkVoid(Put(cmdMdbChunk, "CommandText", "UPDATE Docs SET Body = ? WHERE DocId = 1"));
            OkVoid(Put(cmdMdbChunk, "CommandType", AdCmdText));
            AdoParameterObject pMdbChunk = As<AdoParameterObject>(Method(cmdMdbChunk, "CreateParameter", "pBody", AdLongVarWChar, AdParamInput, 100));
            OkVoid(Put(pMdbChunk, "Attributes", AdParamLong));
            OkVoid(Method(pMdbChunk, "AppendChunk", "mdb-chunk"));
            AdoParametersObject pmsMdb = As<AdoParametersObject>(Get(cmdMdbChunk, "Parameters"));
            OkVoid(Method(pmsMdb, "Append", pMdbChunk));
            Failure fMdbChunk = Fail(ExecuteWithByRefAffected(cmdMdbChunk, options: AdExecuteNoRecords, out _));
            Assert.Equal(HResults.E_NOTIMPL, fMdbChunk.Scode);
            Assert.Contains("NotModelled.AdoParameterAppendChunkMdb", fMdbChunk.Description);
        }
        finally
        {
            OkVoid(Method(cnMdb, "Close"));
        }
        Assert.Equal(mdbBefore, File.ReadAllBytes(mdbPath));
    }

    private void CreateSavedActionFixture(DBEngineObject eng, string path, int version)
    {
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, version));
        OkVoid(Method(db, "Execute", "CREATE TABLE Docs (DocId LONG PRIMARY KEY, Title TEXT(30), Body MEMO, Payload LONGBINARY, Score LONG)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Docs (DocId, Title, Body, Score) VALUES (1, 'First', 'init', 10)", DbFailOnError));
        _ = As<DaoQueryDefObject>(Method(db, "CreateQueryDef", "qUpd", "PARAMETERS pId Long, pScore Long; UPDATE Docs SET Score = pScore WHERE DocId = pId"));
        _ = As<DaoQueryDefObject>(Method(db, "CreateQueryDef", "qUpdAll", "UPDATE Docs SET Score = 50"));
        _ = As<DaoQueryDefObject>(Method(db, "CreateQueryDef", "qDelOne", "PARAMETERS pId Long; DELETE FROM Docs WHERE DocId = pId"));
        OkVoid(Method(db, "Close"));
    }

    private AdoCommandObject CreateStoredProcCommand(ConnectionObject cn, string queryName, params (string Name, int Type, int Size, object Value)[] parameters)
    {
        AdoCommandObject cmd = CreateAdoCommand();
        OkVoid(PutRef(cmd, "ActiveConnection", cn));
        OkVoid(Put(cmd, "CommandText", queryName));
        OkVoid(Put(cmd, "CommandType", AdCmdStoredProc));
        AdoParametersObject ps = As<AdoParametersObject>(Get(cmd, "Parameters"));
        foreach ((string name, int type, int size, object value) in parameters)
        {
            AdoParameterObject p = As<AdoParameterObject>(Method(cmd, "CreateParameter", name, type, AdParamInput, size, value));
            OkVoid(Method(ps, "Append", p));
        }
        return cmd;
    }

    private ConnectionObject OpenAceConnection(string dbPath)
    {
        ConnectionObject cn = CreateAdoConnection();
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private List<(int DocId, string Title, int Score)> ReadDocRows(ConnectionObject cn)
    {
        AdoRecordsetObject rs = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT DocId, Title, Score FROM Docs ORDER BY DocId"));
        var rows = new List<(int, string, int)>();
        while (!BoolVal(Get(rs, "EOF")))
        {
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
            Assert.Equal(3, Int32Val(Get(fs, "Count")));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(fs, "Item", 0));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(fs, "Item", 1));
            AdoFieldObject f2 = As<AdoFieldObject>(Get(fs, "Item", 2));
            rows.Add((Int32Val(Get(f0, "Value")), Str(Get(f1, "Value")), Int32Val(Get(f2, "Value"))));
            OkVoid(Method(rs, "MoveNext"));
        }
        OkVoid(Method(rs, "Close"));
        return rows;
    }

    private void ExecuteExpectNullDispatchAndAffected(AdoCommandObject cmd, int options, int expectedAffected)
    {
        CallResult res = ExecuteWithByRefAffected(cmd, options, out NativeVariant* affectedTarget);
        Assert.True(res.Failure is null, $"Expected S_OK, got {res.Failure?.Scode:X8} {res.Failure?.Source}: {res.Failure?.Description}");
        NativeVariant ret = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
        Assert.Equal(VarType.Dispatch, ret.Type);
        Assert.Equal(0, ret.Pointer);
        res.ReleaseUntaken();
        res.Value?.Dispose();
        Assert.Equal(VarType.I4, affectedTarget->Type);
        Assert.Equal(expectedAffected, unchecked((int)affectedTarget->Int64));
    }

    private CallResult ExecuteWithByRefAffected(AdoCommandObject cmd, int options, out NativeVariant* affectedTarget)
    {
        MemberDecl exec = cmd.Declaration.Member("Execute", InvokeKind.Method);
        nint byRefAffected = ByRefEmptyCell(out affectedTarget);
        nint missingParams = MissingCell();
        nint optCell = Arg(options);
        return cmd.Run(exec, [byRefAffected, missingParams, optCell]);
    }

    private nint ByRefEmptyCell(out NativeVariant* target)
    {
        target = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        target->Vt = (ushort)VarType.Empty;
        _cells.Add((nint)target);

        var wrapper = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        wrapper->Vt = (ushort)(VarType.ByRef | VarType.Variant);
        wrapper->Pointer = (nint)target;
        _cells.Add((nint)wrapper);
        return (nint)wrapper;
    }

    private nint MissingCell()
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        v->Vt = (ushort)VarType.Error;
        v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
        _cells.Add((nint)v);
        return (nint)v;
    }

    private DBEngineObject CreateEngine()
    {
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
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

    private nint Arg(object? value)
    {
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

    private static byte[] ByteArrayVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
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
}
