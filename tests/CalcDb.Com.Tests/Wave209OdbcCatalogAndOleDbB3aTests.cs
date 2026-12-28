using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Host;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Evidence;
using CalcDb.Values;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 209 Track 2 — Phase B Batch 3A parity tests for <c>W-L6</c> (<c>ACEODBC.DLL</c>) and
/// <c>W-L5</c> (<c>ACEOLEDB.DLL</c>), aligned strictly to sealed records under
/// <c>evidence/r-odbc-1-dm/</c> and <c>evidence/r-oledb-1-native/</c> (<c>bdf2d1b2</c>).
/// </summary>
public sealed unsafe class Wave209OdbcCatalogAndOleDbB3aTests
{
    private const string OleDbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string OleDbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";

    private static readonly OdbcFunctionTable Api = OdbcExports.GetFunctionTable();

    // =========================================================================
    // 1. W-L6: All 7 ACEODBC Catalog Functions + SQLGetFunctions (ACCDB & MDB)
    // =========================================================================

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void OdbcCatalog_AllSevenFunctions_MatchSealedAceOdbc_OnAccdbAndMdb(string formatKind)
    {
        // Verify SQLPrimaryKeysW and SQLForeignKeysW are intentionally NOT exported on OdbcExports
        // (matching ACEODBC.DLL where odbc32.dll DM returns IM001).
        MethodInfo[] exports = typeof(OdbcExports).GetMethods(BindingFlags.Public | BindingFlags.Static);
        Assert.DoesNotContain(exports, m => m.Name.Contains("PrimaryKeys", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(exports, m => m.Name.Contains("ForeignKeys", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(exports, m => m.Name == "SQLTablesW");
        Assert.Contains(exports, m => m.Name == "SQLColumnsW");
        Assert.Contains(exports, m => m.Name == "SQLStatisticsW");
        Assert.Contains(exports, m => m.Name == "SQLGetTypeInfoW");
        Assert.Contains(exports, m => m.Name == "SQLSpecialColumnsW");
        Assert.Contains(exports, m => m.Name == "SQLProceduresW");
        Assert.Contains(exports, m => m.Name == "SQLProcedureColumnsW");
        Assert.Contains(exports, m => m.Name == "SQLSetPos");

        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w209-odbccat-{formatKind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = ExtractFixture(tempDir, $"v2.{formatKind}", formatKind == "accdb" ? OleDbV2AccdbSha : OleDbV2MdbSha);
            (nint hEnv, nint hDbc, nint hStmt) = OpenOdbcStmt(dbPath, readOnly: true);
            try
            {
                // --- SQLGetFunctions ---
                ushort sup = 0;
                foreach (ushort supportedId in new ushort[]
                {
                    SQL_API_SQLTABLES, SQL_API_SQLCOLUMNS, SQL_API_SQLSTATISTICS,
                    SQL_API_SQLGETTYPEINFO, SQL_API_SQLSPECIALCOLUMNS,
                    SQL_API_SQLPROCEDURES, SQL_API_SQLPROCEDURECOLUMNS, SQL_API_SQLSETPOS,
                })
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, supportedId, &sup));
                    Assert.Equal((ushort)SQL_TRUE, sup);
                }
                foreach (ushort unsupportedId in new ushort[] { SQL_API_SQLPRIMARYKEYS, SQL_API_SQLFOREIGNKEYS })
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetFunctions(hDbc, unsupportedId, &sup));
                    Assert.Equal((ushort)SQL_FALSE, sup);
                }

                // --- (1) SQLTablesW ---
                // (a) All objects (null args) — exact match to sealed r-odbc-1-dm/odbc-catalog-functions-accdb-mdb.
                string[] expectedTables = formatKind == "accdb"
                    ? ["Child", "Cmp", "Items", "Req", "Seq"]
                    : ["Child", "Items", "Req", "Seq"];
                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, null, null, null));
                (string[] tCols, List<string?[]> allTables) = DrainCursorAsStrings(hStmt);
                Assert.Equal(["TABLE_CAT", "TABLE_SCHEM", "TABLE_NAME", "TABLE_TYPE", "REMARKS"], tCols);
                Assert.Equal(formatKind == "accdb" ? 14 : 12, allTables.Count);
                foreach (string expectedTbl in expectedTables)
                {
                    Assert.Contains(allTables, r => r[2] == expectedTbl && r[3] == "TABLE");
                }
                Assert.Contains(allTables, r => r[2] == "QSel" && r[3] == "VIEW");
                Assert.Contains(allTables, r => r[2] == "QParam" && r[3] == "VIEW");
                Assert.Contains(allTables, r => r[2] == "QMulti" && r[3] == "VIEW");
                Assert.Contains(allTables, r => r[2] == "QEmpty" && r[3] == "VIEW");
                Assert.DoesNotContain(allTables, r => r[2] == "QAction");
                Assert.Contains(allTables, r => r[3] == "SYSTEM TABLE");

                // (b) Filtered TABLE only
                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, null, null, "TABLE"));
                (_, List<string?[]> onlyTables) = DrainCursorAsStrings(hStmt);
                Assert.Equal(expectedTables, onlyTables.Select(r => r[2]!).ToArray());
                Assert.All(onlyTables, r => Assert.Equal("TABLE", r[3]));

                // (c) Filtered VIEW only + wildcard Q%
                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, null, "Q%", "VIEW"));
                (_, List<string?[]> onlyViews) = DrainCursorAsStrings(hStmt);
                Assert.Equal(["QEmpty", "QMulti", "QParam", "QSel"], onlyViews.Select(r => r[2]!).ToArray());
                Assert.All(onlyViews, r => Assert.Equal("VIEW", r[3]));

                // (d) All-table-types enumeration ("", "", "", "%")
                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, "", "", "", "%"));
                (_, List<string?[]> typeEnum) = DrainCursorAsStrings(hStmt);
                Assert.Equal(["SYNONYM", "SYSTEM TABLE", "TABLE", "VIEW"], typeEnum.Select(r => r[3]!).ToArray());

                // (e) Non-matching schema & escaped wildcard pattern check
                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, "dbo", "%", null));
                (_, List<string?[]> noSchema) = DrainCursorAsStrings(hStmt);
                Assert.Empty(noSchema);

                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, null, @"Item\_", "TABLE"));
                (_, List<string?[]> escapedUnderscore) = DrainCursorAsStrings(hStmt);
                Assert.Empty(escapedUnderscore);

                Assert.Equal(SQL_SUCCESS, CallTablesW(hStmt, null, null, "Item_", "TABLE"));
                (_, List<string?[]> unescapedUnderscore) = DrainCursorAsStrings(hStmt);
                Assert.Single(unescapedUnderscore);
                Assert.Equal("Items", unescapedUnderscore[0][2]);

                // --- (2) SQLColumnsW (19 columns) ---
                Assert.Equal(SQL_SUCCESS, CallColumnsW(hStmt, null, null, "Items", null));
                (string[] cCols, List<string?[]> itemCols) = DrainCursorAsStrings(hStmt);
                Assert.Equal(19, cCols.Length);
                Assert.Equal(
                    [
                        "TABLE_CAT", "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME",
                        "DATA_TYPE", "TYPE_NAME", "COLUMN_SIZE", "BUFFER_LENGTH",
                        "DECIMAL_DIGITS", "NUM_PREC_RADIX", "NULLABLE", "REMARKS",
                        "COLUMN_DEF", "SQL_DATA_TYPE", "SQL_DATETIME_SUB",
                        "CHAR_OCTET_LENGTH", "ORDINAL_POSITION", "IS_NULLABLE", "ORDINAL",
                    ],
                    cCols);
                Assert.Equal(16, itemCols.Count);

                // Verify exact sealed ACEODBC.DLL type mapping for all 16 columns on Items.
                Dictionary<string, string?[]> byCol = itemCols.ToDictionary(r => r[3]!, StringComparer.OrdinalIgnoreCase);
                Assert.Equal("4", byCol["ID"][4]);
                Assert.Equal("COUNTER", byCol["ID"][5]);
                Assert.Equal("0", byCol["ID"][10]); // NOT NULL
                Assert.Equal("1", byCol["ID"][16]);
                Assert.Equal("1", byCol["ID"][18]);

                Assert.Equal("-9", byCol["Code"][4]);
                Assert.Equal("VARCHAR", byCol["Code"][5]);
                Assert.Equal("10", byCol["Code"][6]);
                Assert.Equal("20", byCol["Code"][7]);

                Assert.Equal("4", byCol["L"][4]);
                Assert.Equal("INTEGER", byCol["L"][5]);

                Assert.Equal("8", byCol["D"][4]);
                Assert.Equal("DOUBLE", byCol["D"][5]);
                Assert.Equal("53", byCol["D"][6]);
                Assert.Equal("2", byCol["D"][9]);

                Assert.Equal("2", byCol["C"][4]);
                Assert.Equal("CURRENCY", byCol["C"][5]);
                Assert.Equal("19", byCol["C"][6]);
                Assert.Equal("4", byCol["C"][8]);

                Assert.Equal("93", byCol["Dt"][4]);
                Assert.Equal("DATETIME", byCol["Dt"][5]);
                Assert.Equal("9", byCol["Dt"][13]);
                Assert.Equal("3", byCol["Dt"][14]);

                Assert.Equal("-9", byCol["Txt"][4]);
                Assert.Equal("VARCHAR", byCol["Txt"][5]);
                Assert.Equal("50", byCol["Txt"][6]);

                Assert.Equal("-10", byCol["M"][4]);
                Assert.Equal("LONGCHAR", byCol["M"][5]);

                Assert.Equal("-4", byCol["B"][4]);
                Assert.Equal("LONGBINARY", byCol["B"][5]);

                Assert.Equal("-2", byCol["Bin"][4]);
                Assert.Equal("BINARY", byCol["Bin"][5]);
                Assert.Equal("16", byCol["Bin"][6]);

                Assert.Equal("-7", byCol["Y"][4]);
                Assert.Equal("BIT", byCol["Y"][5]);
                Assert.Equal("0", byCol["Y"][10]);

                Assert.Equal("5", byCol["Sh"][4]);
                Assert.Equal("SMALLINT", byCol["Sh"][5]);

                Assert.Equal("-6", byCol["Bt"][4]);
                Assert.Equal("BYTE", byCol["Bt"][5]);

                Assert.Equal("7", byCol["Sg"][4]);
                Assert.Equal("REAL", byCol["Sg"][5]);
                Assert.Equal("24", byCol["Sg"][6]);
                Assert.Equal("2", byCol["Sg"][9]);

                Assert.Equal("-11", byCol["G"][4]);
                Assert.Equal("GUID", byCol["G"][5]);

                Assert.Equal("2", byCol["N"][4]);
                Assert.Equal("DECIMAL", byCol["N"][5]);
                Assert.Equal("38", byCol["N"][6]);
                Assert.Equal("0", byCol["N"][8]);

                // View columns (QSel) + round-trip Windows CatalogName (containing '\') from SQLTablesW into SQLColumnsW.
                string returnedCat = onlyTables[0][0]!;
                Assert.Contains('\\', returnedCat);
                Assert.Equal(SQL_SUCCESS, CallColumnsW(hStmt, returnedCat, null, "QSel", null));
                (_, List<string?[]> qSelCols) = DrainCursorAsStrings(hStmt);
                Assert.Equal(["ID", "Code"], qSelCols.Select(r => r[3]!).ToArray());

                // --- (3) SQLStatisticsW (13 columns) ---
                Assert.Equal(SQL_SUCCESS, CallStatisticsW(hStmt, null, null, "Items", SQL_INDEX_UNIQUE, SQL_QUICK));
                (string[] sCols, List<string?[]> uniqueStats) = DrainCursorAsStrings(hStmt);
                Assert.Equal(
                    [
                        "TABLE_CAT", "TABLE_SCHEM", "TABLE_NAME", "NON_UNIQUE",
                        "INDEX_QUALIFIER", "INDEX_NAME", "TYPE", "ORDINAL_POSITION",
                        "COLUMN_NAME", "ASC_OR_DESC", "CARDINALITY", "PAGES", "FILTER_CONDITION",
                    ],
                    sCols);
                // Leading SQL_TABLE_STAT row (TYPE=0) + unique indexes (PK_Items, UX_Items_Code).
                Assert.Equal("0", uniqueStats[0][6]);
                Assert.Equal("Items", uniqueStats[0][4]);
                Assert.Equal("5", uniqueStats[0][10]);
                Assert.Equal("1", uniqueStats[0][11]);
                Assert.Contains(uniqueStats, r => r[5] == "PK_Items" && r[3] == "0" && r[8] == "ID" && r[10] == "0");
                Assert.Contains(uniqueStats, r => r[5] == "UX_Items_Code" && r[3] == "0" && r[8] == "Code" && r[10] == "0");
                Assert.DoesNotContain(uniqueStats, r => r[3] == "1");

                // SQL_INDEX_ALL + SQL_ENSURE includes compound index IX_Items_LD (L DESC ordinal 1, D ASC ordinal 2).
                Assert.Equal(SQL_SUCCESS, CallStatisticsW(hStmt, null, null, "Items", SQL_INDEX_ALL, SQL_ENSURE));
                (_, List<string?[]> allStats) = DrainCursorAsStrings(hStmt);
                List<string?[]> ixLd = allStats.Where(r => r[5] == "IX_Items_LD").ToList();
                Assert.Equal(2, ixLd.Count);
                Assert.Equal("1", ixLd[0][3]); // NON_UNIQUE = 1
                Assert.Equal("1", ixLd[0][7]); // ORDINAL_POSITION = 1
                Assert.Equal("L", ixLd[0][8]);
                Assert.Equal("D", ixLd[0][9]); // DESC
                Assert.Equal("5", ixLd[0][10]); // CARDINALITY = 5
                Assert.Equal("2", ixLd[1][7]); // ORDINAL_POSITION = 2
                Assert.Equal("D", ixLd[1][8]);
                Assert.Equal("A", ixLd[1][9]); // ASC

                // --- (4) SQLGetTypeInfoW (19 columns, 16 ACEODBC.DLL types) ---
                Assert.Equal(SQL_SUCCESS, Api.SQLGetTypeInfoW(hStmt, SQL_ALL_TYPES));
                (string[] tiCols, List<string?[]> allTypes) = DrainCursorAsStrings(hStmt);
                Assert.Equal(19, tiCols.Length);
                Assert.Equal("TYPE_NAME", tiCols[0]);
                Assert.Equal("INTERVAL_PRECISION", tiCols[18]);
                Assert.Equal(16, allTypes.Count);
                Assert.Equal(
                    [
                        "GUID", "LONGCHAR", "VARCHAR", "CHAR", "BIT", "BYTE",
                        "LONGBINARY", "VARBINARY", "BINARY", "CURRENCY",
                        "INTEGER", "COUNTER", "SMALLINT", "REAL", "DOUBLE", "DATETIME",
                    ],
                    allTypes.Select(r => r[0]!).ToArray());

                Assert.Equal(SQL_SUCCESS, Api.SQLGetTypeInfoW(hStmt, SQL_INTEGER));
                (_, List<string?[]> intTypes) = DrainCursorAsStrings(hStmt);
                Assert.Equal(2, intTypes.Count);
                Assert.Equal("INTEGER", intTypes[0][0]);
                Assert.Equal("0", intTypes[0][11]); // AUTO_UNIQUE_VALUE = 0
                Assert.Equal("COUNTER", intTypes[1][0]);
                Assert.Equal("1", intTypes[1][11]); // AUTO_UNIQUE_VALUE = 1

                // --- (5) SQLSpecialColumnsW (8 columns) ---
                Assert.Equal(SQL_SUCCESS, CallSpecialColumnsW(hStmt, SQL_BEST_ROWID, null, null, "Items", SQL_SCOPE_CURROW, (ushort)SQL_NULLABLE));
                (string[] scCols, List<string?[]> bestRowId) = DrainCursorAsStrings(hStmt);
                Assert.Equal(
                    ["SCOPE", "COLUMN_NAME", "DATA_TYPE", "TYPE_NAME", "COLUMN_SIZE", "BUFFER_LENGTH", "DECIMAL_DIGITS", "PSEUDO_COLUMN"],
                    scCols);
                Assert.Equal(["Code", "ID"], bestRowId.Select(r => r[1]!).ToArray());
                Assert.All(bestRowId, r =>
                {
                    Assert.Equal("0", r[0]); // SQL_SCOPE_CURROW
                    Assert.Equal("1", r[7]); // SQL_PC_NOT_PSEUDO
                });

                Assert.Equal(SQL_SUCCESS, CallSpecialColumnsW(hStmt, SQL_ROWVER, null, null, "Items", SQL_SCOPE_CURROW, (ushort)SQL_NULLABLE));
                (_, List<string?[]> rowVer) = DrainCursorAsStrings(hStmt);
                Assert.Empty(rowVer);

                // --- (6) SQLProceduresW (8 columns) ---
                Assert.Equal(SQL_SUCCESS, CallProceduresW(hStmt, null, null, null));
                (string[] pCols, List<string?[]> procs) = DrainCursorAsStrings(hStmt);
                Assert.Equal(
                    ["PROCEDURE_CAT", "PROCEDURE_SCHEM", "PROCEDURE_NAME", "NUM_INPUT_PARAMS", "NUM_OUTPUT_PARAMS", "NUM_RESULT_SETS", "REMARKS", "PROCEDURE_TYPE"],
                    pCols);
                Assert.Equal(["QAction", "QMulti", "QParam"], procs.Select(r => r[2]!).ToArray());
                Assert.Equal(["2", "5", "1"], procs.Select(r => r[3]!).ToArray());
                Assert.All(procs, r => Assert.Equal("1", r[7])); // SQL_PT_PROCEDURE

                // --- (7) SQLProcedureColumnsW (19 columns) + round-trip Windows PROCEDURE_CAT ---
                string returnedProcCat = procs[0][0]!;
                Assert.Equal(SQL_SUCCESS, CallProcedureColumnsW(hStmt, returnedProcCat, null, "QParam", null));
                (string[] pcCols, List<string?[]> qParamCols) = DrainCursorAsStrings(hStmt);
                Assert.Equal(19, pcCols.Length);
                Assert.Equal("PROCEDURE_CAT", pcCols[0]);
                Assert.Equal("IS_NULLABLE", pcCols[18]);
                Assert.Equal(4, qParamCols.Count);
                // Input param FIRST with ordinal = resultCols + 1 = 4.
                Assert.Equal("pCode", qParamCols[0][3]);
                Assert.Equal("1", qParamCols[0][4]); // SQL_PARAM_INPUT
                Assert.Equal("-9", qParamCols[0][5]); // SQL_WVARCHAR
                Assert.Equal("4", qParamCols[0][17]);
                // Result columns NEXT with ordinals 1..3.
                Assert.Equal(["ID", "Code", "Txt"], qParamCols.Skip(1).Select(r => r[3]!).ToArray());
                Assert.Equal(["1", "2", "3"], qParamCols.Skip(1).Select(r => r[17]!).ToArray());
                Assert.All(qParamCols.Skip(1), r => Assert.Equal("3", r[4])); // SQL_RESULT_COL

                // QMulti: 5 input params (ordinals 7..11) FIRST, then 6 result cols (ordinals 1..6), VARCHAR reported as 255/510/510.
                Assert.Equal(SQL_SUCCESS, CallProcedureColumnsW(hStmt, null, null, "QMulti", null));
                (_, List<string?[]> qMultiCols) = DrainCursorAsStrings(hStmt);
                Assert.Equal(11, qMultiCols.Count);
                Assert.Equal(5, qMultiCols.Take(5).Count(r => r[4] == "1"));
                Assert.Equal(["7", "8", "9", "10", "11"], qMultiCols.Take(5).Select(r => r[17]!).ToArray());
                Assert.Equal(6, qMultiCols.Skip(5).Count(r => r[4] == "3"));
                Assert.Equal(["1", "2", "3", "4", "5", "6"], qMultiCols.Skip(5).Select(r => r[17]!).ToArray());
                string?[] codeResultCol = qMultiCols.Single(r => r[4] == "3" && r[3] == "Code");
                Assert.Equal("255", codeResultCol[7]);
                Assert.Equal("510", codeResultCol[8]);
                Assert.Equal("510", codeResultCol[16]);
            }
            finally
            {
                CloseOdbc(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // 2. W-L6: Batch 3A Attributes, Block-Rowset SQLGetData/SQLSetPos,
    //    SQL_PARAM_INPUT_OUTPUT, SQL_OV_ODBC2, and SQL_ATTR_NOSCAN {fn ...}
    // =========================================================================

    [Fact]
    public void OdbcAttributes_MetadataId_TxnIsolation_ParamSet_InOut_Noscan_And_BlockRowsetGetData()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w209-odbcattr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);

            // (A) SQL_OV_ODBC2 accepted and connects cleanly.
            nint hEnv2 = 0, hDbc2 = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv2));
            try
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv2, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC2, 0));
                Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv2, &hDbc2));
                string cs = $"DBQ={{{accdbPath}}};ReadOnly=1;";
                fixed (char* pCs = cs)
                {
                    short outLen = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLDriverConnectW(hDbc2, 0, (ushort*)pCs, (short)cs.Length, null, 0, &outLen, SQL_DRIVER_NOPROMPT));
                }
                Assert.Equal(SQL_SUCCESS, Api.SQLDisconnect(hDbc2));
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc2));
            }
            finally
            {
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv2));
            }

            (nint hEnv, nint hDbc, nint hStmt) = OpenOdbcStmt(accdbPath, readOnly: true);
            try
            {
                // (B) SQL_ATTR_METADATA_ID: ACEODBC does not implement SQL_ATTR_METADATA_ID at all ->
                //     HYC00 (native 106) on Get and Set (both SQL_FALSE and SQL_TRUE) on BOTH connect & stmt!
                uint metaOut = 999;
                Assert.Equal(SQL_ERROR, Api.SQLGetConnectAttrW(hDbc, SQL_ATTR_METADATA_ID, &metaOut, 0, null));
                (string st, int nat) = ReadOdbcDiag(SQL_HANDLE_DBC, hDbc);
                Assert.Equal("HYC00", st);
                Assert.Equal(106, nat);

                foreach (uint metaVal in new[] { (uint)SQL_FALSE, (uint)SQL_TRUE })
                {
                    Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_METADATA_ID, (void*)metaVal, 0));
                    (st, nat) = ReadOdbcDiag(SQL_HANDLE_DBC, hDbc);
                    Assert.Equal("HYC00", st);
                    Assert.Equal(106, nat);
                }

                Assert.Equal(SQL_ERROR, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_METADATA_ID, &metaOut, 0, null));
                (st, nat) = ReadOdbcDiag(SQL_HANDLE_STMT, hStmt);
                Assert.Equal("HYC00", st);
                Assert.Equal(106, nat);

                foreach (uint metaVal in new[] { (uint)SQL_FALSE, (uint)SQL_TRUE })
                {
                    Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_METADATA_ID, (void*)metaVal, 0));
                    (st, nat) = ReadOdbcDiag(SQL_HANDLE_STMT, hStmt);
                    Assert.Equal("HYC00", st);
                    Assert.Equal(106, nat);
                }

                // (C) SQL_ATTR_TXN_ISOLATION: 2 ok; 1, 4, 8 -> SQL_ERROR / HYC00 (native 106), no NotModelled refusal.
                Assert.Equal(SQL_SUCCESS, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_TXN_ISOLATION, (void*)SQL_TXN_READ_COMMITTED, 0));
                foreach (uint badIso in new[] { SQL_TXN_READ_UNCOMMITTED, SQL_TXN_REPEATABLE_READ, SQL_TXN_SERIALIZABLE })
                {
                    Assert.Equal(SQL_ERROR, Api.SQLSetConnectAttrW(hDbc, SQL_ATTR_TXN_ISOLATION, (void*)badIso, 0));
                    (st, nat) = ReadOdbcDiag(SQL_HANDLE_DBC, hDbc);
                    Assert.Equal("HYC00", st);
                    Assert.Equal(106, nat);
                }

                // (D) SQL_ATTR_PARAMSET_SIZE > 1 -> HYC00 (106); SQL_PARAM_OUTPUT -> HYC00 (106); SQL_PARAM_INPUT_OUTPUT -> SQL_SUCCESS!
                Assert.Equal(SQL_ERROR, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_PARAMSET_SIZE, (void*)2, 0));
                (st, nat) = ReadOdbcDiag(SQL_HANDLE_STMT, hStmt);
                Assert.Equal("HYC00", st);
                Assert.Equal(106, nat);

                int pVal = 3;
                nint pInd = sizeof(int);
                Assert.Equal(SQL_ERROR, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &pVal, 0, &pInd));
                (st, nat) = ReadOdbcDiag(SQL_HANDLE_STMT, hStmt);
                Assert.Equal("HYC00", st);
                Assert.Equal(106, nat);

                Assert.Equal(SQL_SUCCESS, Api.SQLBindParameter(hStmt, 1, SQL_PARAM_INPUT_OUTPUT, SQL_C_SLONG, SQL_INTEGER, 10, 0, &pVal, 0, &pInd));
                Assert.Equal(SQL_SUCCESS, ExecDirectOdbc(hStmt, "SELECT Code FROM Items WHERE ID = ?"));
                (_, List<string?[]> inOutRows) = DrainCursorAsStrings(hStmt);
                Assert.Single(inOutRows);
                Assert.Equal("b3", inOutRows[0][0]);
                Assert.Equal(SQL_SUCCESS, Api.SQLFreeStmt(hStmt, SQL_RESET_PARAMS));

                // (E) SQL_ATTR_NOSCAN = 0 and 1 both accepted; {fn UCASE('abc')} returns "ABC" under both!
                foreach (uint noscanVal in new[] { SQL_NOSCAN_OFF, SQL_NOSCAN_ON })
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, (void*)noscanVal, 0));
                    uint gotNoscan = 999;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetStmtAttrW(hStmt, SQL_ATTR_NOSCAN, &gotNoscan, 0, null));
                    Assert.Equal(noscanVal, gotNoscan);

                    Assert.Equal(SQL_SUCCESS, ExecDirectOdbc(hStmt, "SELECT{fn UCASE('abc')}AS U FROM Items WHERE ID = 1"));
                    (_, List<string?[]> fnRows) = DrainCursorAsStrings(hStmt);
                    Assert.Single(fnRows);
                    Assert.Equal("ABC", fnRows[0][0]);
                }

                // (F) Block-rowset SQLGetData + SQLSetPos(SQL_POSITION, SQL_LOCK_NO_CHANGE) on BOTH forward-only and static cursors!
                ushort* tinyBuf = stackalloc ushort[2]; // fits 1 char + NUL -> truncates "a2"
                foreach (uint cursorType in new[] { SQL_CURSOR_FORWARD_ONLY, SQL_CURSOR_STATIC })
                {
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_CURSOR_TYPE, (void*)cursorType, 0));
                    Assert.Equal(SQL_SUCCESS, Api.SQLSetStmtAttrW(hStmt, SQL_ATTR_ROW_ARRAY_SIZE, (void*)3, 0));
                    Assert.Equal(SQL_SUCCESS, ExecDirectOdbc(hStmt, "SELECT ID, Code FROM Items ORDER BY ID"));

                    // Block 1: rows 1, 2, 3.
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                    Assert.Equal(1, GetDataInt(hStmt, 1));
                    Assert.Equal("a1", GetDataString(hStmt, 2));

                    Assert.Equal(SQL_SUCCESS, Api.SQLSetPos(hStmt, 2, SQL_POSITION, SQL_LOCK_NO_CHANGE));
                    Assert.Equal(2, GetDataInt(hStmt, 1));
                    // Verify truncation diagnostic after SQLSetPos(2) reports SQL_DIAG_ROW_NUMBER == 2 (not 1).
                    nint tinyInd = 0;
                    Assert.Equal(SQL_SUCCESS_WITH_INFO, Api.SQLGetData(hStmt, 2, SQL_C_WCHAR, tinyBuf, 2 * sizeof(ushort), &tinyInd));
                    Assert.Equal("a", new string((char*)tinyBuf));
                    nint diagRow = 0;
                    Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagFieldW(SQL_HANDLE_STMT, hStmt, 1, SQL_DIAG_ROW_NUMBER, &diagRow, 0, null));
                    Assert.Equal((nint)2, diagRow);
                    Assert.Equal("2", GetDataString(hStmt, 2));

                    Assert.Equal(SQL_SUCCESS, Api.SQLSetPos(hStmt, 3, SQL_POSITION, SQL_LOCK_NO_CHANGE));
                    Assert.Equal(3, GetDataInt(hStmt, 1));
                    Assert.Equal("b3", GetDataString(hStmt, 2));

                    // Out-of-range rowNumber -> HY107; unsupported operation -> HYC00.
                    Assert.Equal(SQL_ERROR, Api.SQLSetPos(hStmt, 0, SQL_POSITION, SQL_LOCK_NO_CHANGE));
                    Assert.Equal("HY107", ReadOdbcDiag(SQL_HANDLE_STMT, hStmt).SqlState);
                    Assert.Equal(SQL_ERROR, Api.SQLSetPos(hStmt, 4, SQL_POSITION, SQL_LOCK_NO_CHANGE));
                    Assert.Equal("HY107", ReadOdbcDiag(SQL_HANDLE_STMT, hStmt).SqlState);
                    Assert.Equal(SQL_ERROR, Api.SQLSetPos(hStmt, 1, SQL_UPDATE, SQL_LOCK_NO_CHANGE));
                    Assert.Equal("HYC00", ReadOdbcDiag(SQL_HANDLE_STMT, hStmt).SqlState);

                    // Block 2: next fetch resets default position to row 1 of block 2 (ID = 4).
                    Assert.Equal(SQL_SUCCESS, Api.SQLFetch(hStmt));
                    Assert.Equal(4, GetDataInt(hStmt, 1));
                    Assert.Equal("b4", GetDataString(hStmt, 2));

                    Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
                }
            }
            finally
            {
                CloseOdbc(hEnv, hDbc, hStmt);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // 3. W-L5: OLE DB Batch 3A — Schema E_INVALIDARG, Multi-Set SELECT vs INSERT,
    //    and IRowsetChange::SetData DBTYPE_IUNKNOWN -> DB_E_NOTSUPPORTED
    // =========================================================================

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void OleDbBatch3A_SchemaInvalidArg_MultiSetSelectVsAction_And_SetDataIUnknownNotSupported(string formatKind)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w209-oledb-{formatKind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string dbPath = ExtractFixture(tempDir, $"v2.{formatKind}", formatKind == "accdb" ? OleDbV2AccdbSha : OleDbV2MdbSha);
            (nint dso, nint session) = OpenOleDbSession(dbPath, OleDbConstants.DB_MODE_READWRITE);
            try
            {
                // (A) Unsupported schema GUID -> E_INVALIDARG (0x80070057)
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBSchemaRowset, out nint sr));
                try
                {
                    Guid bogus = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
                    Assert.Equal(HResults.E_INVALIDARG, SchemaGetRowset(sr, 0, bogus, 0, null, OleDbIids.IRowset, 0, null, out nint rsNone));
                    Assert.Equal(0, rsNone);
                }
                finally { Release(sr); }

                // (B) Multi-set SELECT (cParamSets > 1) -> E_INVALIDARG (0x80070057);
                //     Multi-set INSERT (cParamSets = 2) -> S_OK, rowsAffected == 2, both rows persisted!
                Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
                Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
                Assert.Equal(HResults.S_OK, Qi(cmd, OleDbIids.IAccessor, out nint cmdAcc));
                try
                {
                    Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "CREATE TABLE B3A (ID LONG PRIMARY KEY, Body MEMO)"));
                    Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, null, out _, out _));

                    // Multi-set SELECT -> E_INVALIDARG
                    var selBind = new DbBinding
                    {
                        Ordinal = 1,
                        ObStatus = 0,
                        ObValue = 4,
                        ParamIO = OleDbConstants.DBPARAMIO_INPUT,
                        Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE,
                        Type = OleDbConstants.DBTYPE_I4,
                    };
                    Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 1, &selBind, 8, out nuint hSelAcc));
                    try
                    {
                        byte* selData = stackalloc byte[16];
                        Unsafe.WriteUnaligned(selData + 0, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(selData + 4, 1);
                        Unsafe.WriteUnaligned(selData + 8, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(selData + 12, 2);

                        var selParams = new DbParams { Data = selData, ParamSets = 2, Accessor = hSelAcc };
                        Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "SELECT ID FROM Items WHERE ID = ?"));
                        Assert.Equal(HResults.E_INVALIDARG, CmdExecute(cmd, 0, OleDbIids.IRowset, &selParams, out _, out nint selRs));
                        Assert.Equal(0, selRs);
                    }
                    finally { _ = AccRelease(cmdAcc, hSelAcc, out _); }

                    // Multi-set INSERT -> S_OK, rowsAffected == 2
                    var insBinds = stackalloc DbBinding[2];
                    insBinds[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 4, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                    insBinds[1] = new DbBinding { Ordinal = 2, ObStatus = 8, ObValue = 16, MaxLen = 32, ParamIO = OleDbConstants.DBPARAMIO_INPUT, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                    Assert.Equal(HResults.S_OK, AccCreate(cmdAcc, OleDbConstants.DBACCESSOR_PARAMETERDATA, 2, insBinds, 48, out nuint hInsAcc));
                    try
                    {
                        byte* insData = stackalloc byte[96];
                        new Span<byte>(insData, 96).Clear();
                        Unsafe.WriteUnaligned(insData + 0, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(insData + 4, 10);
                        Unsafe.WriteUnaligned(insData + 8, OleDbConstants.DBSTATUS_S_OK);
                        "RowTen\0".AsSpan().CopyTo(new Span<char>(insData + 16, 16));

                        Unsafe.WriteUnaligned(insData + 48, OleDbConstants.DBSTATUS_S_OK);
                        Unsafe.WriteUnaligned(insData + 52, 20);
                        Unsafe.WriteUnaligned(insData + 56, OleDbConstants.DBSTATUS_S_OK);
                        "RowTwenty\0".AsSpan().CopyTo(new Span<char>(insData + 64, 16));

                        var insParams = new DbParams { Data = insData, ParamSets = 2, Accessor = hInsAcc };
                        Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, "INSERT INTO B3A (ID, Body) VALUES (?, ?)"));
                        Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, Guid.Empty, &insParams, out long affected, out _));
                        Assert.Equal(2L, affected);
                    }
                    finally { _ = AccRelease(cmdAcc, hInsAcc, out _); }

                    Assert.Equal([(10, "RowTen"), (20, "RowTwenty")], QueryOleDbIdAndText(session, "SELECT ID, Body FROM B3A ORDER BY ID"));

                    // (C) IRowsetChange::SetData with DBTYPE_IUNKNOWN -> DB_E_NOTSUPPORTED (0x80040E53) with 0 stream reads!
                    Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IOpenRowset, out nint or));
                    try
                    {
                        nint rs = 0;
                        fixed (char* pTbl = "B3A")
                        {
                            DbId tblId = DbId.FromName(pTbl);
                            var prop = new DbProp { PropertyId = OleDbPropIds.IRowsetChange, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBool(true) };
                            var propSet = new DbPropSet { Properties = &prop, PropertyCount = 1, PropertySetGuid = OleDbPropSetGuids.Rowset };
                            Assert.Equal(HResults.S_OK, OpenRowset(or, 0, &tblId, null, OleDbIids.IRowset, 1, &propSet, out rs));
                        }

                        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IRowsetChange, out nint rc));
                        Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint rsAcc));
                        nuint hStmAcc = 0;
                        try
                        {
                            var stmObj = new DbObject { Flags = OleDbConstants.STGM_READ, Iid = OleDbIids.ISequentialStream };
                            var stmBind = new DbBinding
                            {
                                Ordinal = 2,
                                ObStatus = 0,
                                ObValue = 8,
                                Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE,
                                Type = OleDbConstants.DBTYPE_IUNKNOWN,
                                Object = &stmObj,
                            };
                            Assert.Equal(HResults.S_OK, AccCreate(rsAcc, OleDbConstants.DBACCESSOR_ROWDATA, 1, &stmBind, 16, out hStmAcc));

                            nuint* hRows = null;
                            Assert.Equal(HResults.S_OK, RsGetNextRows(rs, 0, 0, 1, out ulong got, ref hRows));
                            Assert.Equal(1UL, got);
                            try
                            {
                                var spyStream = SpySequentialStream.Create(Encoding.Unicode.GetBytes("ShouldNeverBeRead"), out nint stmPtr);
                                try
                                {
                                    byte* rowBuf = stackalloc byte[16];
                                    Unsafe.WriteUnaligned(rowBuf + 0, OleDbConstants.DBSTATUS_S_OK);
                                    Unsafe.WriteUnaligned(rowBuf + 8, stmPtr);

                                    Assert.Equal(OleDbHResults.DB_E_NOTSUPPORTED, RsChangeSetData(rc, hRows[0], hStmAcc, rowBuf));
                                    Assert.Equal(0, spyStream.ReadCalls);
                                }
                                finally { Release(stmPtr); }
                            }
                            finally
                            {
                                Assert.Equal(HResults.S_OK, RsReleaseRows(rs, 1, hRows));
                                OleDbTaskMem.CoTaskMemFree(hRows);
                            }
                        }
                        finally
                        {
                            if (hStmAcc != 0) _ = AccRelease(rsAcc, hStmAcc, out _);
                            Release(rsAcc);
                            Release(rc);
                            Release(rs);
                        }
                    }
                    finally { Release(or); }
                }
                finally
                {
                    Release(cmdAcc);
                    Release(cmd);
                    Release(cc);
                }
            }
            finally
            {
                Release(session);
                Release(dso);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // 4. W-L5: OLE DB ITransactionLocal — Isolation Levels, 3-Level Nesting,
    //    Retaining Commit/Abort, Commit Flags, and 2PL External Lock Retention
    // =========================================================================

    [Fact]
    public void OleDbBatch3A_Transactions_IsolationLevels_Nested3Level_Retaining_Options_And_2PlLockRetention()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w209-oledbtxn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string accdbPath = ExtractFixture(tempDir, "v2.accdb", OleDbV2AccdbSha);
            (nint dso1, nint session1) = OpenOleDbSession(accdbPath, OleDbConstants.DB_MODE_READWRITE);
            try
            {
                ExecOleDb(session1, "CREATE TABLE T209 (ID LONG PRIMARY KEY, Txt TEXT(40))");
                ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (1, 'Seed')");

                Assert.Equal(HResults.S_OK, Qi(session1, OleDbIids.ITransactionLocal, out nint tx));
                try
                {
                    // (A) Commit/Abort when inactive -> XACT_E_NOTRANSACTION (0x8004D00E)
                    Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnCommit(tx));
                    Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnAbort(tx));

                    // (B) Isolation levels: CHAOS/READUNCOMMITTED/READCOMMITTED -> S_OK;
                    //     REPEATABLEREAD/SERIALIZABLE/UNSPECIFIED -> XACT_E_ISOLATIONLEVEL (0x8004D008)
                    foreach (int badIso in new[]
                    {
                        OleDbConstants.ISOLATIONLEVEL_REPEATABLEREAD,
                        OleDbConstants.ISOLATIONLEVEL_SERIALIZABLE,
                        OleDbConstants.ISOLATIONLEVEL_UNSPECIFIED,
                    })
                    {
                        Assert.Equal(OleDbHResults.XACT_E_ISOLATIONLEVEL, TxnStart(tx, badIso, 0, 0, out _));
                    }

                    foreach (int okIso in new[]
                    {
                        OleDbConstants.ISOLATIONLEVEL_CHAOS,
                        OleDbConstants.ISOLATIONLEVEL_READUNCOMMITTED,
                        OleDbConstants.ISOLATIONLEVEL_READCOMMITTED,
                    })
                    {
                        Assert.Equal(HResults.S_OK, TxnStart(tx, okIso, 0, 0, out uint lvl));
                        Assert.Equal(1u, lvl);
                        Assert.Equal(HResults.S_OK, TxnGetInfo(tx, out XactTransInfo info));
                        Assert.Equal(okIso, info.IsoLevel);
                        Assert.Equal(OleDbConstants.XACTTC_SYNC, info.GrfTcSupported);
                        Assert.Equal(0u, info.GrfTcSupportedRetaining);
                        Assert.Equal(HResults.S_OK, TxnAbort(tx));
                    }

                    // (C) Commit flags: NONE (0), SYNC_PHASEONE (1), SYNC (2), ASYNC (4) all return S_OK;
                    //     contradictory combinations (e.g. SYNC | ASYNC) refuse XACT_E_NOTSUPPORTED.
                    Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                    Assert.Equal(OleDbHResults.XACT_E_NOTSUPPORTED, TxnCommit(tx, fRetaining: 0, grfTC: OleDbConstants.XACTTC_SYNC | OleDbConstants.XACTTC_ASYNC));
                    Assert.Equal(HResults.S_OK, TxnAbort(tx));

                    foreach (uint tcFlag in new[]
                    {
                        OleDbConstants.XACTTC_NONE,
                        OleDbConstants.XACTTC_SYNC_PHASEONE,
                        OleDbConstants.XACTTC_SYNC,
                        OleDbConstants.XACTTC_ASYNC,
                    })
                    {
                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                        Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 0, grfTC: tcFlag));
                        Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnCommit(tx));
                    }

                    // (D) Retaining Commit(fRetaining=1) & Abort(fRetaining=1)
                    Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out _));
                    ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (10, 'RetainCommit')");
                    Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 1));
                    ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (11, 'RetainAbort')");
                    Assert.Equal(HResults.S_OK, TxnAbort(tx, fRetaining: 1));
                    ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (12, 'AfterRetainAbort')");
                    Assert.Equal(HResults.S_OK, TxnCommit(tx, fRetaining: 0));
                    Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnCommit(tx));

                    Assert.Equal(
                        [(1, "Seed"), (10, "RetainCommit"), (12, "AfterRetainAbort")],
                        QueryOleDbIdAndText(session1, "SELECT ID, Txt FROM T209 ORDER BY ID"));

                    // (E) 3-level nested transaction + Wave 207 Track 1 2PL external lock retention across inner commits!
                    (nint dso2, nint session2) = OpenOleDbSession(accdbPath, OleDbConstants.DB_MODE_READWRITE);
                    try
                    {
                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint l1));
                        Assert.Equal(1u, l1);
                        ExecOleDb(session1, "UPDATE T209 SET Txt = 'L1Locked' WHERE ID = 1");

                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint l2));
                        Assert.Equal(2u, l2);
                        ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (20, 'Level2Keep')");

                        Assert.Equal(HResults.S_OK, TxnStart(tx, OleDbConstants.ISOLATIONLEVEL_READCOMMITTED, 0, 0, out uint l3));
                        Assert.Equal(3u, l3);
                        ExecOleDb(session1, "INSERT INTO T209 (ID, Txt) VALUES (30, 'Level3Drop')");

                        // Abort level 3 -> row 30 disappears, rows 1 ('L1Locked') & 20 remain.
                        Assert.Equal(HResults.S_OK, TxnAbort(tx));
                        List<(int Id, string Txt)> afterL3Abort = QueryOleDbIdAndText(session1, "SELECT ID, Txt FROM T209 ORDER BY ID");
                        Assert.DoesNotContain(afterL3Abort, r => r.Id == 30);
                        Assert.Contains((20, "Level2Keep"), afterL3Abort);

                        // Commit level 2 -> folds into level 1, MUST NOT release 2PL external page lock yet!
                        Assert.Equal(HResults.S_OK, TxnCommit(tx));

                        // Verify 2PL lock is STILL held by session1: session2 UPDATE on ID=1 must fail with lock conflict!
                        int conflictHr = TryExecOleDb(session2, "UPDATE T209 SET Txt = 'Session2Blocked' WHERE ID = 1");
                        Assert.NotEqual(HResults.S_OK, conflictHr);

                        // Commit outermost level 1 -> persists L1 & L2 writes AND releases 2PL external lock!
                        Assert.Equal(HResults.S_OK, TxnCommit(tx));
                        Assert.Equal(OleDbHResults.XACT_E_NOTRANSACTION, TxnCommit(tx));

                        // Independent reopen verifies committed rows persisted to disk (L1 & L2 kept, L3 dropped).
                        (nint dsoVerify, nint sessionVerify) = OpenOleDbSession(accdbPath, OleDbConstants.DB_MODE_READ);
                        try
                        {
                            List<(int Id, string Txt)> persisted = QueryOleDbIdAndText(sessionVerify, "SELECT ID, Txt FROM T209 ORDER BY ID");
                            Assert.Contains((1, "L1Locked"), persisted);
                            Assert.Contains((20, "Level2Keep"), persisted);
                            Assert.DoesNotContain(persisted, r => r.Id == 30);
                        }
                        finally
                        {
                            Release(sessionVerify);
                            Release(dsoVerify);
                        }

                        // Now session2 can acquire the write lock and update ID=1 cleanly (proving 2PL lock was released on outermost commit)!
                        ExecOleDb(session2, "UPDATE T209 SET Txt = 'Session2AfterCommit' WHERE ID = 1");
                        Assert.Contains((1, "Session2AfterCommit"), QueryOleDbIdAndText(session2, "SELECT ID, Txt FROM T209 ORDER BY ID"));
                    }
                    finally
                    {
                        Release(session2);
                        Release(dso2);
                    }
                }
                finally { Release(tx); }
            }
            finally
            {
                Release(session1);
                Release(dso1);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // ODBC Helpers
    // =========================================================================

    private static (nint HEnv, nint HDbc, nint HStmt) OpenOdbcStmt(string dbPath, bool readOnly)
    {
        nint hEnv = 0, hDbc = 0, hStmt = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_ENV, SQL_NULL_HANDLE, &hEnv));
        Assert.Equal(SQL_SUCCESS, Api.SQLSetEnvAttr(hEnv, SQL_ATTR_ODBC_VERSION, (void*)SQL_OV_ODBC3_80, 0));
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_DBC, hEnv, &hDbc));
        string cs = readOnly ? $"DBQ={{{dbPath}}};ReadOnly=1;" : $"DBQ={{{dbPath}}};";
        fixed (char* pCs = cs)
        {
            short outLen = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLDriverConnectW(hDbc, 0, (ushort*)pCs, (short)cs.Length, null, 0, &outLen, SQL_DRIVER_NOPROMPT));
        }
        Assert.Equal(SQL_SUCCESS, Api.SQLAllocHandle(SQL_HANDLE_STMT, hDbc, &hStmt));
        return (hEnv, hDbc, hStmt);
    }

    private static void CloseOdbc(nint hEnv, nint hDbc, nint hStmt)
    {
        if (hStmt != 0) _ = Api.SQLFreeHandle(SQL_HANDLE_STMT, hStmt);
        if (hDbc != 0)
        {
            _ = Api.SQLDisconnect(hDbc);
            _ = Api.SQLFreeHandle(SQL_HANDLE_DBC, hDbc);
        }
        if (hEnv != 0) _ = Api.SQLFreeHandle(SQL_HANDLE_ENV, hEnv);
    }

    private static short ExecDirectOdbc(nint hStmt, string sql)
    {
        fixed (char* p = sql)
        {
            return Api.SQLExecDirectW(hStmt, (ushort*)p, sql.Length);
        }
    }

    private static short CallTablesW(nint hStmt, string? cat, string? schem, string? tbl, string? types)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pTbl = tbl)
        fixed (char* pTypes = types)
        {
            return Api.SQLTablesW(
                hStmt,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                tbl is null ? null : (ushort*)pTbl, tbl is null ? (short)0 : (short)tbl.Length,
                types is null ? null : (ushort*)pTypes, types is null ? (short)0 : (short)types.Length);
        }
    }

    private static short CallColumnsW(nint hStmt, string? cat, string? schem, string? tbl, string? col)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pTbl = tbl)
        fixed (char* pCol = col)
        {
            return Api.SQLColumnsW(
                hStmt,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                tbl is null ? null : (ushort*)pTbl, tbl is null ? (short)0 : (short)tbl.Length,
                col is null ? null : (ushort*)pCol, col is null ? (short)0 : (short)col.Length);
        }
    }

    private static short CallStatisticsW(nint hStmt, string? cat, string? schem, string tbl, ushort unique, ushort reserved)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pTbl = tbl)
        {
            return Api.SQLStatisticsW(
                hStmt,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                (ushort*)pTbl, (short)tbl.Length,
                unique,
                reserved);
        }
    }

    private static short CallSpecialColumnsW(nint hStmt, ushort idType, string? cat, string? schem, string tbl, ushort scope, ushort nullable)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pTbl = tbl)
        {
            return Api.SQLSpecialColumnsW(
                hStmt,
                idType,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                (ushort*)pTbl, (short)tbl.Length,
                scope,
                nullable);
        }
    }

    private static short CallProceduresW(nint hStmt, string? cat, string? schem, string? proc)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pProc = proc)
        {
            return Api.SQLProceduresW(
                hStmt,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                proc is null ? null : (ushort*)pProc, proc is null ? (short)0 : (short)proc.Length);
        }
    }

    private static short CallProcedureColumnsW(nint hStmt, string? cat, string? schem, string? proc, string? col)
    {
        fixed (char* pCat = cat)
        fixed (char* pSchem = schem)
        fixed (char* pProc = proc)
        fixed (char* pCol = col)
        {
            return Api.SQLProcedureColumnsW(
                hStmt,
                cat is null ? null : (ushort*)pCat, cat is null ? (short)0 : (short)cat.Length,
                schem is null ? null : (ushort*)pSchem, schem is null ? (short)0 : (short)schem.Length,
                proc is null ? null : (ushort*)pProc, proc is null ? (short)0 : (short)proc.Length,
                col is null ? null : (ushort*)pCol, col is null ? (short)0 : (short)col.Length);
        }
    }

    private static (string[] ColumnNames, List<string?[]> Rows) DrainCursorAsStrings(nint hStmt)
    {
        short numCols = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLNumResultCols(hStmt, &numCols));
        string[] names = new string[numCols];
        ushort* nameBuf = stackalloc ushort[128];
        for (ushort c = 1; c <= numCols; c++)
        {
            short nameLen = 0, dt = 0, dd = 0, nul = 0;
            nuint cs = 0;
            Assert.Equal(SQL_SUCCESS, Api.SQLDescribeColW(hStmt, c, nameBuf, 128, &nameLen, &dt, &cs, &dd, &nul));
            names[c - 1] = new string((char*)nameBuf, 0, nameLen);
        }

        List<string?[]> rows = [];
        ushort* valBuf = stackalloc ushort[512];
        while (true)
        {
            short frc = Api.SQLFetch(hStmt);
            if (frc == SQL_NO_DATA)
            {
                break;
            }
            Assert.Equal(SQL_SUCCESS, frc);
            string?[] row = new string?[numCols];
            for (ushort c = 1; c <= numCols; c++)
            {
                nint ind = 0;
                short grc = Api.SQLGetData(hStmt, c, SQL_C_WCHAR, valBuf, 512 * sizeof(ushort), &ind);
                Assert.True(grc is SQL_SUCCESS or SQL_SUCCESS_WITH_INFO);
                row[c - 1] = ind == SQL_NULL_DATA ? null : new string((char*)valBuf);
            }
            rows.Add(row);
        }
        Assert.Equal(SQL_SUCCESS, Api.SQLCloseCursor(hStmt));
        return (names, rows);
    }

    private static int GetDataInt(nint hStmt, ushort col)
    {
        int val = 0;
        nint ind = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, col, SQL_C_SLONG, &val, 0, &ind));
        return val;
    }

    private static string? GetDataString(nint hStmt, ushort col)
    {
        ushort* buf = stackalloc ushort[128];
        nint ind = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetData(hStmt, col, SQL_C_WCHAR, buf, 128 * sizeof(ushort), &ind));
        return ind == SQL_NULL_DATA ? null : new string((char*)buf);
    }

    private static (string SqlState, int NativeError) ReadOdbcDiag(short handleType, nint handle)
    {
        ushort* state = stackalloc ushort[6];
        ushort* msg = stackalloc ushort[256];
        int native = 0;
        short len = 0;
        Assert.Equal(SQL_SUCCESS, Api.SQLGetDiagRecW(handleType, handle, 1, state, &native, msg, 256, &len));
        return (new string((char*)state, 0, 5), native);
    }

    // =========================================================================
    // OLE DB Helpers
    // =========================================================================

    private static int Qi(nint punk, in Guid iid, out nint ppv)
    {
        Guid g = iid;
        nint res = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)punk)[0])(punk, &g, &res);
        ppv = res;
        return hr;
    }

    private static uint Release(nint punk) =>
        punk == 0 ? 0u : ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)punk)[2])(punk);

    private static int SetProperties(nint props, uint count, DbPropSet* sets) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int>)(*(nint**)props)[5])(props, count, sets);

    private static int InitDso(nint init) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)init)[3])(init);

    private static int CreateSession(nint cs, nint outer, in Guid riid, out nint session)
    {
        Guid g = riid;
        nint s = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)cs)[3])(cs, outer, &g, &s);
        session = s;
        return hr;
    }

    private static int SchemaGetRowset(nint sr, nint outer, in Guid schema, uint nRestr, NativeVariant* restr, in Guid riid, uint nProps, DbPropSet* props, out nint rs)
    {
        Guid sg = schema, rg = riid;
        nint r = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, NativeVariant*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)sr)[3])(
            sr, outer, &sg, nRestr, restr, &rg, nProps, props, &r);
        rs = r;
        return hr;
    }

    private static int CreateCommand(nint cc, nint outer, in Guid riid, out nint cmd)
    {
        Guid g = riid;
        nint c = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)cc)[3])(cc, outer, &g, &c);
        cmd = c;
        return hr;
    }

    private static int CmdSetText(nint cmd, in Guid dialect, string sql)
    {
        Guid g = dialect;
        fixed (char* p = sql)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, char*, int>)(*(nint**)cmd)[7])(cmd, &g, p);
        }
    }

    private static int CmdExecute(nint cmd, nint outer, in Guid riid, DbParams* prms, out long affected, out nint rs)
    {
        Guid g = riid;
        long aff = 0;
        nint r = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, DbParams*, long*, nint*, int>)(*(nint**)cmd)[4])(cmd, outer, &g, prms, &aff, &r);
        affected = aff;
        rs = r;
        return hr;
    }

    private static int AccCreate(nint acc, uint flags, nuint count, DbBinding* binds, nuint rowSize, out nuint hAcc)
    {
        nuint h = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nuint, DbBinding*, nuint, nuint*, uint*, int>)(*(nint**)acc)[4])(acc, flags, count, binds, rowSize, &h, null);
        hAcc = h;
        return hr;
    }

    private static int AccRelease(nint acc, nuint hAcc, out uint refCount)
    {
        uint rc = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nuint, uint*, int>)(*(nint**)acc)[6])(acc, hAcc, &rc);
        refCount = rc;
        return hr;
    }

    private static int OpenRowset(nint or, nint outer, DbId* tblId, DbId* idxId, in Guid riid, uint nProps, DbPropSet* props, out nint rs)
    {
        Guid g = riid;
        nint r = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, DbId*, DbId*, Guid*, uint, DbPropSet*, nint*, int>)(*(nint**)or)[3])(or, outer, tblId, idxId, &g, nProps, props, &r);
        rs = r;
        return hr;
    }

    private static int RsGetData(nint rs, nuint hRow, nuint hAcc, byte* buf) =>
        ((delegate* unmanaged[Stdcall]<nint, nuint, nuint, byte*, int>)(*(nint**)rs)[4])(rs, hRow, hAcc, buf);

    private static int RsGetNextRows(nint rs, nuint hChapter, long lOffset, long cRows, out ulong obtained, ref nuint* hRows)
    {
        ulong got = 0;
        nuint* p = hRows;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nuint, long, long, ulong*, nuint**, int>)(*(nint**)rs)[5])(rs, hChapter, lOffset, cRows, &got, &p);
        obtained = got;
        hRows = p;
        return hr;
    }

    private static int RsReleaseRows(nint rs, nuint count, nuint* hRows) =>
        ((delegate* unmanaged[Stdcall]<nint, nuint, nuint*, uint*, uint*, uint*, int>)(*(nint**)rs)[6])(rs, count, hRows, null, null, null);

    private static int RsChangeSetData(nint rc, nuint hRow, nuint hAcc, byte* buf) =>
        ((delegate* unmanaged[Stdcall]<nint, nuint, nuint, byte*, int>)(*(nint**)rc)[4])(rc, hRow, hAcc, buf);

    private static int TxnCommit(nint tx, int fRetaining = 0, uint grfTC = OleDbConstants.XACTTC_SYNC) =>
        ((delegate* unmanaged[Stdcall]<nint, int, uint, uint, int>)(*(nint**)tx)[3])(tx, fRetaining, grfTC, 0);

    private static int TxnAbort(nint tx, int fRetaining = 0) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int>)(*(nint**)tx)[4])(tx, 0, fRetaining, 0);

    private static int TxnGetInfo(nint tx, out XactTransInfo info)
    {
        XactTransInfo x = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, XactTransInfo*, int>)(*(nint**)tx)[5])(tx, &x);
        info = x;
        return hr;
    }

    private static int TxnStart(nint tx, int isoLevel, uint isoFlags, nint options, out uint level)
    {
        uint lvl = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, nint, uint*, int>)(*(nint**)tx)[7])(tx, isoLevel, isoFlags, options, &lvl);
        level = lvl;
        return hr;
    }

    private static (nint Dso, nint Session) OpenOleDbSession(string dbPath, int mode)
    {
        Guid clsid = OleDbDataSourceObject.OwnClsid;
        Guid iidInit = OleDbIids.IDBInitialize;
        Guid iidFactory = ComIids.IClassFactory;
        nint dso = 0;
        nint factory = 0;
        delegate* unmanaged<Guid*, Guid*, nint*, int> getClassObj = &Exports.DllGetClassObject;
        Assert.Equal(HResults.S_OK, getClassObj(&clsid, &iidFactory, &factory));
        try
        {
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3])(factory, 0, &iidInit, &dso));
        }
        finally { Release(factory); }

        Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBProperties, out nint props));
        try
        {
            var p = stackalloc DbProp[2];
            p[0] = new DbProp { PropertyId = OleDbPropIds.InitDataSource, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromBstr(dbPath) };
            p[1] = new DbProp { PropertyId = OleDbPropIds.InitMode, Options = OleDbConstants.DBPROPOPTIONS_REQUIRED, Value = OleDbVariantHelper.FromI4(mode) };
            var ps = new DbPropSet { Properties = p, PropertyCount = 2, PropertySetGuid = OleDbPropSetGuids.DbInit };
            try
            {
                Assert.Equal(HResults.S_OK, SetProperties(props, 1, &ps));
            }
            finally
            {
                OleDbTaskMem.ClearVariant(&p[0].Value);
                OleDbTaskMem.ClearVariant(&p[1].Value);
            }
        }
        finally { Release(props); }

        Assert.Equal(HResults.S_OK, InitDso(dso));
        Assert.Equal(HResults.S_OK, Qi(dso, OleDbIids.IDBCreateSession, out nint cs));
        nint session;
        try
        {
            Assert.Equal(HResults.S_OK, CreateSession(cs, 0, OleDbIids.IOpenRowset, out session));
        }
        finally { Release(cs); }
        return (dso, session);
    }

    private static void ExecOleDb(nint session, string sql) =>
        Assert.Equal(HResults.S_OK, TryExecOleDb(session, sql));

    private static int TryExecOleDb(nint session, string sql)
    {
        Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
        Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
        try
        {
            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, sql));
            return CmdExecute(cmd, 0, Guid.Empty, null, out _, out _);
        }
        finally
        {
            Release(cmd);
            Release(cc);
        }
    }

    private static List<(int Id, string Txt)> QueryOleDbIdAndText(nint session, string sql)
    {
        Assert.Equal(HResults.S_OK, Qi(session, OleDbIids.IDBCreateCommand, out nint cc));
        Assert.Equal(HResults.S_OK, CreateCommand(cc, 0, OleDbIids.ICommandText, out nint cmd));
        try
        {
            Assert.Equal(HResults.S_OK, CmdSetText(cmd, OleDbDialectGuids.Sql, sql));
            Assert.Equal(HResults.S_OK, CmdExecute(cmd, 0, OleDbIids.IRowset, null, out _, out nint rs));
            Assert.Equal(HResults.S_OK, Qi(rs, OleDbIids.IAccessor, out nint acc));
            nuint hAcc = 0;
            try
            {
                var binds = stackalloc DbBinding[2];
                binds[0] = new DbBinding { Ordinal = 1, ObStatus = 0, ObValue = 4, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_I4 };
                binds[1] = new DbBinding { Ordinal = 2, ObStatus = 8, ObValue = 16, MaxLen = 128, Part = OleDbConstants.DBPART_STATUS | OleDbConstants.DBPART_VALUE, Type = OleDbConstants.DBTYPE_WSTR };
                Assert.Equal(HResults.S_OK, AccCreate(acc, OleDbConstants.DBACCESSOR_ROWDATA, 2, binds, 144, out hAcc));

                List<(int, string)> list = [];
                byte* buf = stackalloc byte[144];
                while (true)
                {
                    nuint* hRows = null;
                    int hr = RsGetNextRows(rs, 0, 0, 16, out ulong got, ref hRows);
                    Assert.True(hr is HResults.S_OK or OleDbHResults.DB_S_ENDOFROWSET);
                    if (got == 0)
                    {
                        break;
                    }
                    try
                    {
                        for (ulong i = 0; i < got; i++)
                        {
                            new Span<byte>(buf, 144).Clear();
                            Assert.Equal(HResults.S_OK, RsGetData(rs, hRows[i], hAcc, buf));
                            int id = Unsafe.ReadUnaligned<int>(buf + 4);
                            string txt = Unsafe.ReadUnaligned<uint>(buf + 8) == OleDbConstants.DBSTATUS_S_ISNULL
                                ? string.Empty
                                : new string((char*)(buf + 16));
                            list.Add((id, txt));
                        }
                    }
                    finally
                    {
                        Assert.Equal(HResults.S_OK, RsReleaseRows(rs, (nuint)got, hRows));
                        OleDbTaskMem.CoTaskMemFree(hRows);
                    }
                }
                return list;
            }
            finally
            {
                if (hAcc != 0) _ = AccRelease(acc, hAcc, out _);
                Release(acc);
                Release(rs);
            }
        }
        finally
        {
            Release(cmd);
            Release(cc);
        }
    }

    private sealed class SpySequentialStream
    {
        private static readonly nint* Vtbl = BuildVtbl();
        private readonly byte[] _data;
        private int _pos;
        private int _refCount = 1;
        public int ReadCalls { get; private set; }

        private SpySequentialStream(byte[] data) => _data = data;

        public static SpySequentialStream Create(byte[] data, out nint ptr)
        {
            var inst = new SpySequentialStream(data);
            nint* mem = (nint*)Marshal.AllocCoTaskMem(sizeof(nint) * 2);
            mem[0] = (nint)Vtbl;
            mem[1] = GCHandle.ToIntPtr(GCHandle.Alloc(inst));
            ptr = (nint)mem;
            return inst;
        }

        private static SpySequentialStream Recover(nint self) =>
            (SpySequentialStream)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;

        private static nint* BuildVtbl()
        {
            nint* v = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SpySequentialStream), sizeof(nint) * 5);
            v[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QiImpl;
            v[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRefImpl;
            v[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&ReleaseImpl;
            v[3] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)&ReadImpl;
            v[4] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)&WriteImpl;
            return v;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QiImpl(nint self, Guid* riid, nint* ppv)
        {
            if (ppv is null) return HResults.E_POINTER;
            if (*riid == ComIids.IUnknown || *riid == OleDbIids.ISequentialStream)
            {
                Interlocked.Increment(ref Recover(self)._refCount);
                *ppv = self;
                return HResults.S_OK;
            }
            *ppv = 0;
            return HResults.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefImpl(nint self) => (uint)Interlocked.Increment(ref Recover(self)._refCount);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseImpl(nint self)
        {
            int next = Interlocked.Decrement(ref Recover(self)._refCount);
            if (next == 0)
            {
                GCHandle.FromIntPtr(((nint*)self)[1]).Free();
                Marshal.FreeCoTaskMem(self);
            }
            return (uint)next;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int ReadImpl(nint self, byte* pv, uint cb, uint* pcbRead)
        {
            SpySequentialStream inst = Recover(self);
            inst.ReadCalls++;
            int avail = Math.Min((int)cb, inst._data.Length - inst._pos);
            if (avail > 0)
            {
                inst._data.AsSpan(inst._pos, avail).CopyTo(new Span<byte>(pv, avail));
                inst._pos += avail;
            }
            if (pcbRead is not null) *pcbRead = (uint)avail;
            return avail < (int)cb ? OleDbHResults.S_FALSE : HResults.S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WriteImpl(nint self, byte* pv, uint cb, uint* pcbWritten) => OleDbHResults.STG_E_ACCESSDENIED;
    }

    private static string ExtractFixture(string destDir, string fileName, string sha256)
    {
        byte[] bytes = ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256);
        string destPath = Path.Combine(destDir, fileName);
        File.WriteAllBytes(destPath, bytes);
        return destPath;
    }
}
