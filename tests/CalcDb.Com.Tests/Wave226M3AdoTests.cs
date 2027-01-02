using System.Globalization;
using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Catalog;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 226 Phase L1A Track B (<c>M3-core</c> ADO, <c>W-09</c>, <c>R-ADO-1</c>, <c>II-12</c>):
/// <list type="bullet">
///   <item><c>ADODB.Recordset.Open</c> action DML (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>SELECT ... INTO</c>,
///     explicit AutoNumber <c>INSERT</c>), <c>ADODB.Command</c> source, and saved action QueryDefs (<c>QActIns</c>,
///     <c>QActUpd</c>, <c>QActDel</c>) across server/client cursors on ACCDB and Jet 4 MDB
///     (<c>evidence/r-q127-dao-ado-cursor/ado-rs-open-action-dml-accdb</c>,
///     <c>evidence/r-q127-dao-ado-cursor/ado-rs-open-action-dml-mdb</c>).</item>
///   <item><c>ADODB.Recordset.Open</c> DDL (<c>CREATE</c>/<c>ALTER</c>/<c>DROP TABLE</c>, <c>CREATE</c>/<c>DROP INDEX</c>),
///     <c>adExecuteNoRecords</c> (<c>0x800A0BB9</c> with zero mutation), and failing <c>3010</c>/<c>3376</c>/<c>3022</c>/<c>3134</c>
///     on ACCDB and Jet 4 MDB
///     (<c>evidence/r-q127-dao-ado-cursor/ado-rs-open-action-ddl-accdb</c>,
///     <c>evidence/r-q127-dao-ado-cursor/ado-rs-open-action-ddl-mdb</c>).</item>
///   <item><c>Connection.Properties("Jet OLEDB:Page Timeout")</c> closed absence (<c>0x800A0CC1</c>), open initial
///     <c>0</c>, positive coercible puts preserving <c>Errors</c> and updating <c>EffectivePageTimeoutMs</c>,
///     non-positive <c>0x80040E21</c> + 2 <c>Errors</c>, non-coercible <c>0x800A0D5D</c> clearing <c>Errors</c>,
///     and post-<c>Close</c> <c>0x800A0D5C</c> preserving <c>Errors</c> on ACCDB and Jet 4 MDB
///     (<c>evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-accdb</c>,
///     <c>evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-mdb</c>).</item>
///   <item><see cref="AdoBulk.GetString"/> full scalar/binary type formatting across ACCDB and Jet 4 MDB
///     (<c>r-q130</c> <c>ado-getstring-types-accdb</c>, <c>ado-getstring-types-mdb</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave226M3AdoTests : ComManagedTestBase
{
    private const string R127AccdbFixture = "4bcf1229bc5e2dc482b95b6e99cec7b8dfeed206de3c015a2495bd77361f6ee9";
    private const string R127MdbFixture = "31fb0a2d6db484f421e256a135199a1239b72f263da10a3928e77aafca2735ca";

    private const int AdCmdText = 1;
    private const int AdCmdStoredProc = 4;
    private const int AdCmdUnknown = 8;
    private const int AdExecuteNoRecords = 128;

    private static readonly Guid IidRecordset = new("00001556-0000-0010-8000-00AA006D2EA4");

    private AdoConnectionObject OpenDefaultModeConnection(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private void AssertClosedActionRecordset(
        AdoRecordsetObject rs,
        AdoConnectionObject cn,
        int expectedLoc,
        int expectedCursor,
        int expectedLock,
        int expectedErrorsCount = 0)
    {
        Assert.Equal(0, Int32Value(Ok(Get(rs, "State"))));
        Assert.Equal(expectedLoc, Int32Value(Ok(Get(rs, "CursorLocation"))));
        Assert.Equal(expectedCursor, Int32Value(Ok(Get(rs, "CursorType"))));
        Assert.Equal(expectedLock, Int32Value(Ok(Get(rs, "LockType"))));

        foreach (string prop in new[] { "BOF", "EOF", "RecordCount" })
        {
            Failure closedFail = Fail(Get(rs, prop));
            Assert.Equal(unchecked((int)0x800A0E78), closedFail.Scode);
            Assert.Equal("ADODB.Recordset", closedFail.Source);
            Assert.Equal(1240653, closedFail.HelpContext);
            Assert.True(closedFail.PublishesErrorInfo);
            Assert.Equal(IidRecordset, closedFail.ErrorInfoIid);
        }

        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(0, Int32Value(Ok(Get(flds, "Count"))));

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(expectedErrorsCount, Int32Value(Ok(Get(errs, "Count"))));
    }

    private static uint ReadTableAutoNumber(string dbPath, string tableName)
    {
        byte[] bytes = File.ReadAllBytes(dbPath);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var source = new ImagePageSource(bytes, d.PageSize);
        var cache = new PageCache(source, 1, d.PageSize, 64);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, source.PageCount, out CatalogFailure? catFail);
        Assert.True(catalog is not null, catFail?.ToString());
        CatalogEntry entry = Assert.Single(catalog!.Entries, e => e.Type == 1 && string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView? view = TableDefSegmentView.Open(
            (uint)entry.Id,
            p =>
            {
                using PagePin? pin = cache.Pin(p).Pin;
                return pin?.Bytes.ToArray();
            },
            d,
            (int)source.PageCount,
            out string? segFail);
        Assert.True(view is not null, segFail);
        TableDefinition? table = TableDefDecoder.Decode(view!, (uint)entry.Id, d, out string? tFail);
        Assert.True(table is not null, tFail);
        return table!.AutoNumber;
    }

    // =========================================================================
    // 1. ADODB.Recordset.Open(actionSql) DML (ACCDB & Jet 4 MDB)
    // =========================================================================

    [Theory]
    [InlineData(R127AccdbFixture, ".accdb")]
    [InlineData(R127MdbFixture, ".mdb")]
    public void Recordset_Open_action_DML_Command_and_saved_QueryDefs_match_r127_oracle(string fixtureSha, string ext)
    {
        string dbPath = CopyFixture(fixtureSha, ext);
        AdoConnectionObject cn = OpenDefaultModeConnection(dbPath);

        // ins-s01-def: INSERT server (2,0,1), omitted options
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (10, 'ins-s01', 100)", cn, 0, 1));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // ins-s13-txt: INSERT server (2,1,3, opt=1)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (11, 'ins-s13', 110)", cn, 1, 3, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 1, 3);
        }

        // ins-s31-nor: adExecuteNoRecords (129) server -> 0x800A0BB9 with IErrorInfo, preserves CursorType/LockType, 0 DB mutation
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (12, 'ins-s31', 120)", cn, 3, 1, AdCmdText | AdExecuteNoRecords));
            Assert.Equal(unchecked((int)0x800A0BB9), f.Scode);
            Assert.Equal("ADODB.Recordset", f.Source);
            Assert.Equal(1240641, f.HelpContext);
            Assert.True(f.PublishesErrorInfo);
            Assert.Equal(IidRecordset, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 2, 3, 1);
        }

        // ins-c33-txt: INSERT client (3,3,3, opt=1)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (13, 'ins-c33', 130)", cn, 3, 3, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 3, 3, 3);
        }

        // ins-c34-nor: adExecuteNoRecords (129) client -> 0x800A0BB9 with IErrorInfo, preserves CursorType=3/LockType=4, 0 DB mutation
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Failure f = Fail(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (14, 'ins-c34', 140)", cn, 3, 4, AdCmdText | AdExecuteNoRecords));
            Assert.Equal(unchecked((int)0x800A0BB9), f.Scode);
            Assert.Equal("ADODB.Recordset", f.Source);
            Assert.Equal(1240641, f.HelpContext);
            Assert.True(f.PublishesErrorInfo);
            Assert.Equal(IidRecordset, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 3, 3, 4);
        }

        // upd-s01-txt & upd-c33-def
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "UPDATE TAct SET Val = Val + 5 WHERE Id = 1", cn, 0, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "UPDATE TAct SET Val = Val + 5 WHERE Id = 2", cn, 3, 3));
            AssertClosedActionRecordset(rs, cn, 3, 3, 3);
        }

        // del-s13-txt & del-c31-txt
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "DELETE FROM TAct WHERE Id = 11", cn, 1, 3, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 1, 3);
        }
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "DELETE FROM TAct WHERE Id = 13", cn, 3, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 3, 3, 1);
        }

        // selinto-s01: SELECT ... INTO
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "SELECT Id, Name, Val INTO TActCopy FROM TAct WHERE Id <= 3", cn, 0, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // auto-ok: explicit AutoNumber INSERT (Id = 10 -> TableDef offset 20 advances 2 -> 10)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "INSERT INTO TActAuto (Id, Tag) VALUES (10, 'exp10')", cn, 0, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // auto-dup: explicit AutoNumber dup-key INSERT (Id = 1) -> 3022 (0x80004005, IID_ICommand) and reseeds offset 20 from 10 -> 1
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "INSERT INTO TActAuto (Id, Tag) VALUES (1, 'dup1')", cn, 0, 1, AdCmdText));
            Assert.Equal(unchecked((int)0x80004005), f.Scode);
            Assert.Equal(AceErrorSource, f.Source);
            Assert.Equal(5003022, f.HelpContext);
            Assert.Equal(AdoObject.IidCommand, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // err-dup-s & err-dup-c: duplicate PK 3022 on server and client
        foreach ((int loc, int ct, int lt) in new[] { (2, 0, 1), (3, 3, 3) })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", loc));
            Failure f = Fail(Method(rs, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (1, 'dup', 1)", cn, ct, lt, AdCmdText));
            Assert.Equal(unchecked((int)0x80004005), f.Scode);
            Assert.Equal(AceErrorSource, f.Source);
            Assert.Equal(5003022, f.HelpContext);
            Assert.Equal(AdoObject.IidCommand, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, loc, ct, lt);
        }

        // err-syn-s: syntax error 3134 -> 0x80040E14 (IID_ICommandText), Fields.Count re-throws 0x80040E14 and populates cn.Errors[0]
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "INSERT INTO TAct (Id VALUES (99)", cn, 0, 1, AdCmdText));
            Assert.Equal(unchecked((int)0x80040E14), f.Scode);
            Assert.Equal(AceErrorSource, f.Source);
            Assert.Equal(5003134, f.HelpContext);
            Assert.Equal(AdoObject.IidCommandText, f.ErrorInfoIid);
            Assert.Equal("Syntax error in INSERT INTO statement.", f.Description);

            Assert.Equal(0, Int32Value(Ok(Get(rs, "State"))));
            Assert.Equal(unchecked((int)0x800A0E78), Fail(Get(rs, "BOF")).Scode);
            Assert.Equal(unchecked((int)0x800A0E78), Fail(Get(rs, "EOF")).Scode);
            Assert.Equal(unchecked((int)0x800A0E78), Fail(Get(rs, "RecordCount")).Scode);

            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Failure cntFail = Fail(Get(flds, "Count"));
            Assert.Equal(unchecked((int)0x80040E14), cntFail.Scode);
            Assert.Equal(5003134, cntFail.HelpContext);
            Assert.Equal(AdoObject.IidCommandText, cntFail.ErrorInfoIid);

            DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
            Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
            DispatchObject e0 = Item(errs, 0);
            Assert.Equal(unchecked((int)0x80040E14), Int32Value(Ok(Get(e0, "Number"))));
            Assert.Equal("Syntax error in INSERT INTO statement.", TextValue(Ok(Get(e0, "Description"))));
            Assert.Equal(AceErrorSource, TextValue(Ok(Get(e0, "Source"))));
            Assert.Equal(-524815790, Int32Value(Ok(Get(e0, "NativeError"))));
            Assert.Equal("3000", TextValue(Ok(Get(e0, "SQLState"))));
        }

        // cmd-ins-s & cmd-ins-c: ADODB.Command source (server & client, omitted cursor/lock preserves CursorType=0, LockType=1)
        foreach ((int loc, int id, string name, int val) in new[] { (2, 20, "cmd-s", 200), (3, 21, "cmd-c", 210) })
        {
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", $"INSERT INTO TAct (Id, Name, Val) VALUES ({id}, '{name}', {val})"));
            Ok(Put(cmd, "CommandType", AdCmdText));
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", loc));
            Ok(Method(rs, "Open", cmd));
            AssertClosedActionRecordset(rs, cn, loc, 0, 1);
        }

        // cmd-qins: ADODB.Command saved action QueryDef QActIns (CommandType=4)
        {
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", "QActIns"));
            Ok(Put(cmd, "CommandType", AdCmdStoredProc));
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", cmd));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // qdef-qupd: saved action QueryDef QActUpd (opt=4 adCmdStoredProc)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "QActUpd", cn, 0, 1, AdCmdStoredProc));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // qdef-qdel: saved action QueryDef QActDel (opt=8 adCmdUnknown)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "QActDel", cn, 0, 1, AdCmdUnknown));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // Verify final TAct, TActAuto, and TActCopy contents exactly match r-q127 oracle records.
        {
            AdoRecordsetObject verTact = CreateAdoRecordset();
            Ok(Method(verTact, "Open", "SELECT Id, Name, Val FROM TAct ORDER BY Id", cn, 3, 1, AdCmdText));
            Assert.Equal("1|one|16\n2|two|25\n3|three|30\n10|ins-s01|100\n20|cmd-s|200\n21|cmd-c|210\n",
                TextValue(Ok(Method(verTact, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(verTact, "Close"));

            AdoRecordsetObject verAuto = CreateAdoRecordset();
            Ok(Method(verAuto, "Open", "SELECT Id, Tag FROM TActAuto ORDER BY Id", cn, 3, 1, AdCmdText));
            Assert.Equal("1|a\n2|b\n10|exp10\n",
                TextValue(Ok(Method(verAuto, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(verAuto, "Close"));

            AdoRecordsetObject verCopy = CreateAdoRecordset();
            Ok(Method(verCopy, "Open", "SELECT Id, Name, Val FROM TActCopy ORDER BY Id", cn, 3, 1, AdCmdText));
            Assert.Equal("1|one|15\n2|two|25\n3|three|30\n",
                TextValue(Ok(Method(verCopy, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(verCopy, "Close"));
        }

        Ok(Method(cn, "Close"));

        // Verify explicit AutoNumber duplicate-key side effect persisted on TActAuto TableDef offset 20 (10 -> 1).
        Assert.Equal(1u, ReadTableAutoNumber(dbPath, "TActAuto"));
    }

    // =========================================================================
    // 2. ADODB.Recordset.Open(actionSql) DDL (ACCDB & Jet 4 MDB)
    // =========================================================================

    [Theory]
    [InlineData(R127AccdbFixture, ".accdb")]
    [InlineData(R127MdbFixture, ".mdb")]
    public void Recordset_Open_action_DDL_and_Command_DDL_match_r127_oracle(string fixtureSha, string ext)
    {
        string dbPath = CopyFixture(fixtureSha, ext);
        AdoConnectionObject cn = OpenDefaultModeConnection(dbPath);

        // create-tbl (omitted options)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "CREATE TABLE TDdl (Id INTEGER CONSTRAINT PK_TDdl PRIMARY KEY, Name TEXT(20))", cn, 0, 1));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // alter-tbl (server 1,3,1)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "ALTER TABLE TDdl ADD COLUMN Tag TEXT(30)", cn, 1, 3, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 1, 3);
        }

        // create-idx (client 3,3,1): ACCDB succeeds; Jet 4 MDB propagates CalcDb.Catalog's pre-existing ADO CREATE INDEX guard (M4 engine scope).
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            CallResult idxRes = Method(rs, "Open", "CREATE INDEX IX_TDdl_Name ON TDdl (Name)", cn, 3, 3, AdCmdText);
            if (ext == ".accdb")
            {
                Ok(idxRes);
                AssertClosedActionRecordset(rs, cn, 3, 3, 3);
            }
            else
            {
                Failure idxFail = Fail(idxRes);
                Assert.Equal(FailureKind.NotModelled, idxFail.Kind);
                Assert.Contains("NotModelled.SchemaWriter", idxFail.Description, StringComparison.Ordinal);
            }
        }

        // ins-ddl & verify
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", "INSERT INTO TDdl (Id, Name, Tag) VALUES (1, 'a', 't1')", cn, 0, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);

            AdoRecordsetObject ver = CreateAdoRecordset();
            Ok(Method(ver, "Open", "SELECT Id, Name, Tag FROM TDdl ORDER BY Id", cn, 3, 1, AdCmdText));
            Assert.Equal("1|a|t1\n", TextValue(Ok(Method(ver, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(ver, "Close"));
        }

        // drop-idx-nor (opt=129) -> 0x800A0BB9, 0 mutation
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "DROP INDEX IX_TDdl_Name ON TDdl", cn, 0, 1, AdCmdText | AdExecuteNoRecords));
            Assert.Equal(unchecked((int)0x800A0BB9), f.Scode);
            Assert.Equal("ADODB.Recordset", f.Source);
            Assert.Equal(1240641, f.HelpContext);
            Assert.True(f.PublishesErrorInfo);
            Assert.Equal(IidRecordset, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // drop-idx (opt=1): ACCDB reaches CalcDb.Sql DdlBinder's ADO DROP INDEX guard (NotModelled.DdlDropIndex);
        // MDB (where IX_TDdl_Name was not created due to CalcDb.Catalog's MDB CREATE INDEX guard) fails NotModelled.
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure dropIdxFail = Fail(Method(rs, "Open", "DROP INDEX IX_TDdl_Name ON TDdl", cn, 0, 1, AdCmdText));
            Assert.Equal(FailureKind.NotModelled, dropIdxFail.Kind);
            if (ext == ".accdb")
            {
                Assert.Contains("NotModelled.DdlDropIndex", dropIdxFail.Description, StringComparison.Ordinal);
            }
        }

        // drop-tbl (client 3,1,1)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "DROP TABLE TDdl", cn, 3, 1, AdCmdText));
            AssertClosedActionRecordset(rs, cn, 3, 3, 1);
        }

        // err-exists: 3010 -> 0x80040E14, helpContext 5003010, IID_ICommand, Fields.Count == 0
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "CREATE TABLE TAct (Id INTEGER)", cn, 0, 1, AdCmdText));
            Assert.Equal(unchecked((int)0x80040E14), f.Scode);
            Assert.Equal(AceErrorSource, f.Source);
            Assert.Equal("Table 'TAct' already exists.", f.Description);
            Assert.Equal(5003010, f.HelpContext);
            Assert.Equal(AdoObject.IidCommand, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // err-nosuch: 3376 -> 0x80040E37, helpContext 5003011, IID_ICommand, Fields.Count == 0
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Failure f = Fail(Method(rs, "Open", "DROP TABLE NoSuchTable", cn, 0, 1, AdCmdText));
            Assert.Equal(unchecked((int)0x80040E37), f.Scode);
            Assert.Equal(AceErrorSource, f.Source);
            Assert.Equal("Table 'NoSuchTable' does not exist.", f.Description);
            Assert.Equal(5003011, f.HelpContext);
            Assert.Equal(AdoObject.IidCommand, f.ErrorInfoIid);
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // cmd-create & cmd-drop via ADODB.Command source
        foreach (string ddl in new[] { "CREATE TABLE TDdlCmd (Id INTEGER)", "DROP TABLE TDdlCmd" })
        {
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", ddl));
            Ok(Put(cmd, "CommandType", AdCmdText));
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 2));
            Ok(Method(rs, "Open", cmd));
            AssertClosedActionRecordset(rs, cn, 2, 0, 1);
        }

        // Negative boundaries: unrecorded Command ALTER TABLE, CREATE VIEW, and BeginTrans refuse by name.
        {
            AdoCommandObject cmdAlter = CreateAdoCommand();
            Ok(Put(cmdAlter, "ActiveConnection", cn));
            Ok(Put(cmdAlter, "CommandText", "ALTER TABLE TAct ADD COLUMN Extra TEXT(10)"));
            Ok(Put(cmdAlter, "CommandType", AdCmdText));
            AdoRecordsetObject rsCmdAlter = CreateAdoRecordset();
            Ok(Put(rsCmdAlter, "CursorLocation", 2));
            Failure cmdAlterFail = Fail(Method(rsCmdAlter, "Open", cmdAlter));
            Assert.Equal(FailureKind.NotModelled, cmdAlterFail.Kind);
            Assert.Contains("NotModelled.AdoRecordsetOpenDdl", cmdAlterFail.Description, StringComparison.Ordinal);

            AdoRecordsetObject rsView = CreateAdoRecordset();
            Ok(Put(rsView, "CursorLocation", 2));
            Failure viewFail = Fail(Method(rsView, "Open", "CREATE VIEW VNoRec AS SELECT Id FROM TAct", cn, 0, 1, AdCmdText));
            Assert.Equal(FailureKind.NotModelled, viewFail.Kind);
            Assert.Contains("NotModelled.AdoRecordsetOpenDdl", viewFail.Description, StringComparison.Ordinal);

            Ok(Method(cn, "BeginTrans"));
            try
            {
                AdoRecordsetObject rsTxn = CreateAdoRecordset();
                Ok(Put(rsTxn, "CursorLocation", 2));
                Failure txnFail = Fail(Method(rsTxn, "Open", "INSERT INTO TAct (Id, Name, Val) VALUES (99, 'txn', 1)", cn, 0, 1, AdCmdText));
                Assert.Equal(FailureKind.NotModelled, txnFail.Kind);
                Assert.Contains("NotModelled.AdoRecordsetOpenActionInTransaction", txnFail.Description, StringComparison.Ordinal);
            }
            finally
            {
                Ok(Method(cn, "RollbackTrans"));
            }
        }

        Ok(Method(cn, "Close"));
    }

    // =========================================================================
    // 3. Connection.Properties("Jet OLEDB:Page Timeout") (ACCDB & Jet 4 MDB)
    // =========================================================================

    [Theory]
    [InlineData(R127AccdbFixture, ".accdb")]
    [InlineData(R127MdbFixture, ".mdb")]
    public void Connection_Properties_PageTimeout_put_validation_and_close_match_r127_oracle(string fixtureSha, string ext)
    {
        string dbPath = CopyFixture(fixtureSha, ext);

        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject p0 = Recover<DispatchObject>(Ok(Get(cn, "Properties")));

        // Absent before Open -> 0x800A0CC1, IErrorInfo absent
        Failure preOpenMiss = Fail(Get(p0, "Item", "Jet OLEDB:Page Timeout"));
        Assert.Equal(unchecked((int)0x800A0CC1), preOpenMiss.Scode);
        Assert.Equal("ADODB.Properties", preOpenMiss.Source);
        Assert.False(preOpenMiss.PublishesErrorInfo);

        DispatchObject ds = Item(p0, "Data Source");
        Ok(Put(ds, "Value", dbPath));
        Ok(Method(cn, "Open"));

        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        Assert.Equal(p0.Identity, props.Identity);
        DispatchObject pt = Item(props, "Jet OLEDB:Page Timeout");

        Assert.Equal("Jet OLEDB:Page Timeout", TextValue(Ok(Get(pt, "Name"))));
        Assert.Equal(3, Int32Value(Ok(Get(pt, "Type"))));
        Assert.Equal(1537, Int32Value(Ok(Get(pt, "Attributes"))));
        Assert.Equal(0, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(AdoOpenSession.DefaultPageTimeoutMs, cn.EffectivePageTimeoutMs);

        // Populate cn.Errors with 3078 before putting positive values
        Failure err3078 = Fail(Method(cn, "Execute", "SELECT * FROM NoSuchTableForErr"));
        Assert.Equal(unchecked((int)0x80040E37), err3078.Scode);
        AssertSingle3078Error(cn);

        // VT_I4 1000 -> succeeds, preserves cn.Errors, updates EffectivePageTimeoutMs
        Ok(Put(pt, "Value", 1000));
        Assert.Equal(1000, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(1000, cn.EffectivePageTimeoutMs);
        AssertSingle3078Error(cn);

        // VT_I2 2000 -> succeeds, reads back VT_I4 2000, preserves cn.Errors
        Ok(Put(pt, "Value", (short)2000));
        CallResult vtCheck = Ok(Get(pt, "Value"));
        Assert.NotNull(vtCheck.Value);
        Assert.Equal(VarType.I4, vtCheck.Value!.Type);
        Assert.Equal(2000, Int32Value(vtCheck));
        Assert.Equal(2000, cn.EffectivePageTimeoutMs);
        AssertSingle3078Error(cn);

        // VT_I4 0 and -1 -> 0x80040E21 (IErrorInfo absent), 2 cn.Errors, value unchanged 2000
        foreach (int invalidInt in new[] { 0, -1 })
        {
            Failure f = Fail(Put(pt, "Value", invalidInt));
            AssertInvalidPageTimeoutValueFailure(f);
            Assert.Equal(2000, Int32Value(Ok(Get(pt, "Value"))));
            Assert.Equal(2000, cn.EffectivePageTimeoutMs);
            AssertTwoInvalidPropertyErrors(cn);
        }

        // VT_BSTR "abc" -> 0x800A0D5D (IErrorInfo absent), clears cn.Errors to 0, value unchanged 2000
        {
            Failure f = Fail(Put(pt, "Value", "abc"));
            AssertWrongTypePageTimeoutFailure(f);
            Assert.Equal(2000, Int32Value(Ok(Get(pt, "Value"))));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        }

        // VT_BSTR "1500" -> succeeds, reads back 1500
        Ok(Put(pt, "Value", "1500"));
        Assert.Equal(1500, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(1500, cn.EffectivePageTimeoutMs);

        // VT_NULL -> 0x800A0D5D (IErrorInfo absent), clears cn.Errors to 0, value unchanged 1500
        {
            Failure f = Fail(Put(pt, "Value", DbNull()));
            AssertWrongTypePageTimeoutFailure(f);
            Assert.Equal(1500, Int32Value(Ok(Get(pt, "Value"))));
            Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
        }

        // VT_EMPTY (-> 0) and VT_BOOL True (-1) -> 0x80040E21 + 2 cn.Errors, value unchanged 1500
        foreach (object nonPos in new object[] { Empty(), true })
        {
            Failure f = Fail(Put(pt, "Value", nonPos));
            AssertInvalidPageTimeoutValueFailure(f);
            Assert.Equal(1500, Int32Value(Ok(Get(pt, "Value"))));
            AssertTwoInvalidPropertyErrors(cn);
        }

        // VT_R8 2500.5 -> banker's rounding to 2500, preserves 2 cn.Errors
        Ok(Put(pt, "Value", 2500.5));
        Assert.Equal(2500, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(2500, cn.EffectivePageTimeoutMs);
        AssertTwoInvalidPropertyErrors(cn);

        // VT_I4 3000 -> 3000, preserves 2 cn.Errors
        Ok(Put(pt, "Value", 3000));
        Assert.Equal(3000, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(3000, cn.EffectivePageTimeoutMs);
        AssertTwoInvalidPropertyErrors(cn);

        // Close() immediately invalidates held Property wrapper (0x800A0D5C on get and put) AND preserves 2 cn.Errors
        Ok(Method(cn, "Close"));

        Failure closedGet = Fail(Get(pt, "Value"));
        Assert.Equal(unchecked((int)0x800A0D5C), closedGet.Scode);
        Assert.Equal("ADODB.Property", closedGet.Source);
        Assert.Equal("Object is no longer valid.", closedGet.Description);
        Assert.Equal(1240651, closedGet.HelpContext);
        Assert.False(closedGet.PublishesErrorInfo);

        Failure closedPut = Fail(Put(pt, "Value", 500));
        Assert.Equal(unchecked((int)0x800A0D5C), closedPut.Scode);
        Assert.Equal("ADODB.Property", closedPut.Source);
        Assert.Equal(1240651, closedPut.HelpContext);
        Assert.False(closedPut.PublishesErrorInfo);

        AssertTwoInvalidPropertyErrors(cn);

        // Calling Close() a second time on an already-closed Connection fails 0x800A0E78 and clears Connection.Errors
        // (evidence/r-dao-1-err-1/ado-connection-errors calls 63-66).
        Failure closedAgain = Fail(Method(cn, "Close"));
        Assert.Equal(unchecked((int)0x800A0E78), closedAgain.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));
    }

    [Fact]
    public void Connection_Properties_PageTimeout_put_propagates_to_live_disk_refresh_window()
    {
        string path = TempPath(".accdb");
        var daoDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(daoDb, "Execute", "CREATE TABLE K (ID LONG PRIMARY KEY, L LONG)"));
        Ok(Method(daoDb, "Execute", "INSERT INTO K (ID, L) VALUES (1, 10)"));
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject ca = OpenAceConnection(path);
        AdoConnectionObject cb = OpenAceConnection(path);

        DispatchObject props = Recover<DispatchObject>(Ok(Get(ca, "Properties")));
        DispatchObject pt = Item(props, "Jet OLEDB:Page Timeout");

        // Putting 1000 via COM Property.Value updates EffectivePageTimeoutMs so 1100ms (< 5000ms default) refreshes.
        Ok(Put(pt, "Value", 1000));
        Assert.Equal(1000, Int32Value(Ok(Get(pt, "Value"))));
        Assert.Equal(1000, ca.EffectivePageTimeoutMs);

        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 2));
        Ok(Method(rs, "Open", "SELECT ID, L FROM K WHERE ID = 1", ca, 1, 3, AdCmdText));
        Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "L"), "Value"))));

        Ok(Method(cb, "Execute", "UPDATE K SET L = 42 WHERE ID = 1", Missing(), AdCmdText | AdExecuteNoRecords));
        ca.OpenSession!.Core.AdvanceDiskRefreshClockForTest(500);
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(10, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "L"), "Value"))));

        ca.OpenSession.Core.AdvanceDiskRefreshClockForTest(600);
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(42, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "L"), "Value"))));

        // Negative boundary: other open session properties, overflow BSTR/R8, and Mode=1 read-only puts stay refused cleanly.
        DispatchObject lockDelay = Item(props, "Jet OLEDB:Lock Delay");
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(lockDelay, "Value", 100)).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(pt, "Value", 1e20)).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(pt, "Value", "999999999999")).Kind);

        AdoConnectionObject roCn = CreateAdoConnection();
        Ok(Put(roCn, "Mode", 1));
        Ok(Method(roCn, "Open", $"Provider={AceProvider};Data Source={path}"));
        DispatchObject roProps = Recover<DispatchObject>(Ok(Get(roCn, "Properties")));
        DispatchObject roPt = Item(roProps, "Jet OLEDB:Page Timeout");
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(roPt, "Value", 1000)).Kind);
        Ok(Method(roCn, "Close"));

        Ok(Method(rs, "Close"));
        Ok(Method(cb, "Close"));
        Ok(Method(ca, "Close"));
    }

    private void AssertSingle3078Error(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject e0 = Item(errs, 0);
        Assert.Equal(unchecked((int)0x80040E37), Int32Value(Ok(Get(e0, "Number"))));
        Assert.Equal("3078", TextValue(Ok(Get(e0, "SQLState"))));
        Assert.Equal(-524420377, Int32Value(Ok(Get(e0, "NativeError"))));
    }

    private static void AssertInvalidPageTimeoutValueFailure(Failure f)
    {
        Assert.Equal(unchecked((int)0x80040E21), f.Scode);
        Assert.Equal("ADODB.Property", f.Source);
        Assert.Equal("Property value is invalid. Make sure the value is typed correctly.", f.Description);
        Assert.Equal(1240640, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private static void AssertWrongTypePageTimeoutFailure(Failure f)
    {
        Assert.Equal(unchecked((int)0x800A0D5D), f.Scode);
        Assert.Equal("ADODB.Property", f.Source);
        Assert.Equal("Application uses a value of the wrong type for the current operation.", f.Description);
        Assert.Equal(1240652, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private void AssertTwoInvalidPropertyErrors(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(2, Int32Value(Ok(Get(errs, "Count"))));

        DispatchObject e0 = Item(errs, 0);
        Assert.Equal(unchecked((int)0x80040E21), Int32Value(Ok(Get(e0, "Number"))));
        Assert.Equal(AdoObject.MultipleStepDescription, TextValue(Ok(Get(e0, "Description"))));
        Assert.Equal(AceErrorSource, TextValue(Ok(Get(e0, "Source"))));
        Assert.Equal(0, Int32Value(Ok(Get(e0, "NativeError"))));
        Assert.Equal("", TextValue(Ok(Get(e0, "SQLState"))));

        DispatchObject e1 = Item(errs, 1);
        Assert.Equal(unchecked((int)0x80040E21), Int32Value(Ok(Get(e1, "Number"))));
        Assert.Equal(AdoObject.InvalidPropertyValueDescription, TextValue(Ok(Get(e1, "Description"))));
        Assert.Equal("ADODB.Property", TextValue(Ok(Get(e1, "Source"))));
        Assert.Equal(unchecked((int)0x80040E21), Int32Value(Ok(Get(e1, "NativeError"))));
        Assert.Equal("", TextValue(Ok(Get(e1, "SQLState"))));
    }

    // =========================================================================
    // 4. AdoBulk.GetString Type Expansion (r-q130 ado-getstring-types)
    // =========================================================================

    private static string FormatOleVariantForHostLocale(NativeVariant src)
    {
        using OwnedVariant? converted = OwnedVariant.ChangeType(&src, VarType.Bstr, SessionLocale.Lcid, out int hr);
        Assert.True(converted is not null, $"VariantChangeTypeEx({(VarType)src.Vt} -> VT_BSTR) failed: 0x{hr:X8}");
        nint ptr = converted!.Pointer->Pointer;
        return ptr == 0 ? "" : Bstrs.Chars(ptr).ToString();
    }

    private static string FormatOleDateForHostLocale(double oaDate) =>
        FormatOleVariantForHostLocale(new NativeVariant { Vt = (ushort)VarType.Date, Double = oaDate });

    private static string FormatOleDoubleForHostLocale(double value) =>
        FormatOleVariantForHostLocale(new NativeVariant { Vt = (ushort)VarType.R8, Double = value });

    [Theory]
    [InlineData(DbVersion120, ".accdb")]
    [InlineData(DbVersion40, ".mdb")]
    public void AdoBulk_GetString_formats_all_recorded_scalar_and_binary_types_matching_live_ace16(int dbVersion, string ext)
    {
        string dbPath = TempPath(ext);
        var daoDb = CreateDaoDatabase(dbPath, dbVersion);
        Ok(Method(daoDb, "Close"));

        AdoConnectionObject cn = OpenDefaultModeConnection(dbPath);
        Ok(Method(cn, "Execute",
            "CREATE TABLE TScalars (" +
            "Id LONG CONSTRAINT PK_TScalars PRIMARY KEY, " +
            "CLong LONG, CInt SHORT, CByte BYTE, CSng SINGLE, CDbl DOUBLE, " +
            "CCur CURRENCY, CDate DATETIME, CBit YESNO, CDec DECIMAL(18, 4), " +
            "CTxt TEXT(40), CMemo MEMO, CBin BINARY(4), CVarBin VARBINARY(8), CGuid GUID)",
            Missing(), AdCmdText | AdExecuteNoRecords));

        // Seed 8 rows matching r-q130 ado-getstring-types-accdb & ado-getstring-types-mdb.
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo, CGuid) " +
            "VALUES (1, 0, 0, 0, 0, 0, 0, #1899-12-30 00:00:00#, False, 0, '', '', '{11223344-5566-7788-99AA-BBCCDDEEFF00}')",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo, CGuid) " +
            "VALUES (2, 42, -32768, 255, 1.5, 5, 12.34, #2024-03-15#, True, 12.34, 'abc', 'memo text', '{00000000-0000-0000-0000-000000000000}')",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo, CGuid) " +
            "VALUES (3, -100000, 1234, 1, -0.25, 1.25, -99.95, #14:30:05#, False, -0.0005, 'a|b', 'line1', NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo) " +
            "VALUES (4, 1, 1, 1, 0, -0.5, 1.2345, #2024-03-15 14:30:05#, True, 1234567.89, 'x', NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo) " +
            "VALUES (5, 2, 2, 2, 0, 1234567.89, 1234567.89, #1899-12-28 06:00:00#, False, -123456.789, 'y', NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo) " +
            "VALUES (6, 3, 3, 3, 0, 0.000001, 0, #2024-03-15#, True, 0, 'z', NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo) " +
            "VALUES (7, 4, 4, 4, 0, 1E+16, 0, #2024-03-15#, False, 0, 'w', NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));
        Ok(Method(cn, "Execute",
            "INSERT INTO TScalars (Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo) " +
            "VALUES (8, NULL, NULL, NULL, NULL, NULL, NULL, NULL, False, NULL, NULL, NULL)",
            Missing(), AdCmdText | AdExecuteNoRecords));

        // Populate Binary & VarBinary on rows 1 & 2 via Keyset edit (row 3 stays NULL).
        {
            AdoRecordsetObject edit = CreateAdoRecordset();
            Ok(Put(edit, "CursorLocation", 2));
            Ok(Method(edit, "Open", "SELECT Id, CBin, CVarBin FROM TScalars WHERE Id IN (1, 2) ORDER BY Id", cn, 1, 3, AdCmdText));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(edit, "Fields")));
            Ok(Put(Item(flds, "CBin"), "Value", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }));
            Ok(Put(Item(flds, "CVarBin"), "Value", new byte[] { 0x01, 0x02, 0x03 }));
            Ok(Method(edit, "Update"));
            Ok(Method(edit, "MoveNext"));
            Ok(Put(Item(flds, "CBin"), "Value", new byte[] { 0x00, 0x00, 0x00, 0x00 }));
            Ok(Put(Item(flds, "CVarBin"), "Value", Array.Empty<byte>()));
            Ok(Method(edit, "Update"));
            Ok(Method(edit, "Close"));
        }

        string d0 = FormatOleDateForHostLocale(0.0);
        string dDate = FormatOleDateForHostLocale(new DateTime(2024, 3, 15).ToOADate());
        string dTime = FormatOleDateForHostLocale(new TimeSpan(14, 30, 5).TotalDays);
        string dDateTime = FormatOleDateForHostLocale(new DateTime(2024, 3, 15, 14, 30, 5).ToOADate());
        string dNeg = FormatOleDateForHostLocale(new DateTime(1899, 12, 28, 6, 0, 0).ToOADate());
        string s1_5 = FormatOleDoubleForHostLocale(1.5);
        string s12_34 = FormatOleDoubleForHostLocale(12.34);
        string sNeg0_25 = FormatOleDoubleForHostLocale(-0.25);
        string s1_25 = FormatOleDoubleForHostLocale(1.25);
        string sNeg99_95 = FormatOleDoubleForHostLocale(-99.95);
        string sNeg0_0005 = FormatOleDoubleForHostLocale(-0.0005);
        string sNeg0_5 = FormatOleDoubleForHostLocale(-0.5);
        string s1_2345 = FormatOleDoubleForHostLocale(1.2345);
        string s1234567_89 = FormatOleDoubleForHostLocale(1234567.89);
        string sNeg123456_789 = FormatOleDoubleForHostLocale(-123456.789);
        string s1e_6 = FormatOleDoubleForHostLocale(1e-6);
        string s1e16 = FormatOleDoubleForHostLocale(1e16);

        string expectedPipe =
            $"1|0|0|0|0|0|0|{d0}|0|0|<NULL>|<NULL>\n" +
            $"2|42|-32768|255|{s1_5}|5|{s12_34}|{dDate}|-1|{s12_34}|abc|memo text\n" +
            $"3|-100000|1234|1|{sNeg0_25}|{s1_25}|{sNeg99_95}|{dTime}|0|{sNeg0_0005}|a|b|line1\n" +
            $"4|1|1|1|0|{sNeg0_5}|{s1_2345}|{dDateTime}|-1|{s1234567_89}|x|<NULL>\n" +
            $"5|2|2|2|0|{s1234567_89}|{s1234567_89}|{dNeg}|0|{sNeg123456_789}|y|<NULL>\n" +
            $"6|3|3|3|0|{s1e_6}|0|{dDate}|-1|0|z|<NULL>\n" +
            $"7|4|4|4|0|{s1e16}|0|{dDate}|0|0|w|<NULL>\n" +
            $"8|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|0|<NULL>|<NULL>|<NULL>\n";

        string expectedDefault =
            $"1\t0\t0\t0\t0\t0\t0\t{d0}\t0\t0\t\t\r" +
            $"2\t42\t-32768\t255\t{s1_5}\t5\t{s12_34}\t{dDate}\t-1\t{s12_34}\tabc\tmemo text\r" +
            $"3\t-100000\t1234\t1\t{sNeg0_25}\t{s1_25}\t{sNeg99_95}\t{dTime}\t0\t{sNeg0_0005}\ta|b\tline1\r" +
            $"4\t1\t1\t1\t0\t{sNeg0_5}\t{s1_2345}\t{dDateTime}\t-1\t{s1234567_89}\tx\t\r" +
            $"5\t2\t2\t2\t0\t{s1234567_89}\t{s1234567_89}\t{dNeg}\t0\t{sNeg123456_789}\ty\t\r" +
            $"6\t3\t3\t3\t0\t{s1e_6}\t0\t{dDate}\t-1\t0\tz\t\r" +
            $"7\t4\t4\t4\t0\t{s1e16}\t0\t{dDate}\t0\t0\tw\t\r" +
            $"8\t\t\t\t\t\t\t\t0\t\t\t\r";

        string expectedFirstTwo =
            $"1|0|0|0|0|0|0|{d0}|0|0|<NULL>|<NULL>\n" +
            $"2|42|-32768|255|{s1_5}|5|{s12_34}|{dDate}|-1|{s12_34}|abc|memo text\n";

        // Server static (2, 3, 1) and Client static (3, 3, 1)
        foreach (int loc in new[] { 2, 3 })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", loc));
            Ok(Method(rs, "Open",
                "SELECT Id, CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CBit, CDec, CTxt, CMemo FROM TScalars ORDER BY Id",
                cn, 3, 1));

            Assert.Equal(expectedDefault, TextValue(Ok(Method(rs, "GetString"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(expectedPipe, TextValue(Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(expectedDefault, TextValue(Ok(Method(rs, "GetString", 2, -1, "", "", ""))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(expectedFirstTwo, TextValue(Ok(Method(rs, "GetString", 2, 2, "|", "\n", "<NULL>"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Ok(Method(rs, "Close"));
        }

        // Binary & VarBinary emit nullExpr (NOT throwing!)
        foreach (string col in new[] { "CBin", "CVarBin" })
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", $"SELECT Id, {col} FROM TScalars WHERE Id IN (1, 2, 3) ORDER BY Id", cn, 3, 1));
            Assert.Equal("1|<NULL>\n2|<NULL>\n3|<NULL>\n", TextValue(Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(rs, "Close"));
        }

        // GUID emits uppercase braced string or nullExpr
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", "SELECT Id, CGuid FROM TScalars WHERE Id IN (1, 2, 3) ORDER BY Id", cn, 3, 1));
            Assert.Equal(
                "1|{11223344-5566-7788-99AA-BBCCDDEEFF00}\n2|{00000000-0000-0000-0000-000000000000}\n3|<NULL>\n",
                TextValue(Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(rs, "Close"));
        }

        // All-NULL row
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", "SELECT CLong, CInt, CByte, CSng, CDbl, CCur, CDate, CDec, CTxt, CMemo, CBin, CVarBin, CGuid FROM TScalars WHERE Id = 8", cn, 3, 1));
            Assert.Equal("<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>|<NULL>\n",
                TextValue(Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(rs, "Close"));
        }

        // rsbnull: LEFT JOIN NULL-extended YESNO emits "0" (not nullExpr) (r-q130 calls 52-53)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", "SELECT a.Id, b.CBit FROM TScalars AS a LEFT JOIN TScalars AS b ON a.Id = b.Id + 100 WHERE a.Id = 1", cn, 3, 1));
            Assert.Equal("1|0\n", TextValue(Ok(Method(rs, "GetString", 2, -1, "|", "\n", "<NULL>"))));
            Ok(Method(rs, "Close"));
        }

        // Empty recordset -> 0x800A0BCD
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", "SELECT Id, CLong, CTxt FROM TScalars WHERE 1 = 0", cn, 3, 1));
            Failure f = Fail(Method(rs, "GetString"));
            Assert.Equal(unchecked((int)0x800A0BCD), f.Scode);
            Assert.Equal("ADODB.Recordset", f.Source);
            Ok(Method(rs, "Close"));
        }

        // Negative boundaries: StringFormat != 2, adVarBinary on client static (3,3,1), and ACCDB BIGINT (adBigInt=20) stay refused.
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", "SELECT Id FROM TScalars WHERE Id = 1", cn, 3, 1));
            Failure fmtFail = Fail(Method(rs, "GetString", 1));
            Assert.Equal(FailureKind.NotImplemented, fmtFail.Kind);
            Ok(Method(rs, "Close"));

            AdoRecordsetObject rsClientBin = CreateAdoRecordset();
            Ok(Put(rsClientBin, "CursorLocation", 3));
            Ok(Method(rsClientBin, "Open", "SELECT Id, CBin FROM TScalars WHERE Id = 1", cn, 3, 1));
            Failure binClientFail = Fail(Method(rsClientBin, "GetString"));
            Assert.Equal(FailureKind.NotModelled, binClientFail.Kind);
            Assert.Contains("NotModelled.AdoVarBinaryGetStringCursor", binClientFail.Description, StringComparison.Ordinal);
            Ok(Method(rsClientBin, "Close"));

            if (dbVersion == DbVersion120)
            {
                Ok(Method(cn, "Execute", "CREATE TABLE TBig (Id LONG PRIMARY KEY, B BIGINT)", Missing(), AdCmdText | AdExecuteNoRecords));
                Ok(Method(cn, "Execute", "INSERT INTO TBig (Id, B) VALUES (1, 123456789012)", Missing(), AdCmdText | AdExecuteNoRecords));
                AdoRecordsetObject rsBig = CreateAdoRecordset();
                Ok(Method(rsBig, "Open", "SELECT Id, B FROM TBig", cn, 3, 1));
                Failure bigFail = Fail(Method(rsBig, "GetString"));
                Assert.Equal(FailureKind.NotModelled, bigFail.Kind);
                Assert.Contains("NotModelled.AdoBigIntGetString", bigFail.Description, StringComparison.Ordinal);
                Ok(Method(rsBig, "Close"));
            }
        }

        Ok(Method(cn, "Close"));
    }
}
