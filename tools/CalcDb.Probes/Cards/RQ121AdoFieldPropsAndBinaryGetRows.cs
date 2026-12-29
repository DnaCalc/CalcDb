namespace CalcDb.Probes.Cards;

/// <summary>
/// R-ADO-1 (ADO-CURSOR, ADO-CONN) / R-ERR-1 — Wave 217 Cluster 3 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins covering:
/// (1) ADO <c>Field.Properties</c> across server <c>(2,0,1)</c>, <c>(2,1,1)</c>, <c>(2,1,3)</c>, <c>(2,3,1)</c>
///     and client <c>(3,3,1)</c>, <c>(3,3,3)</c>, <c>(3,3,4)</c>: base columns, aliases, literals/constants,
///     single- and multi-column expressions, <c>DISTINCT</c>, aggregates/<c>GROUP BY</c>, <c>INNER JOIN</c>,
///     composite PK, non-PK <c>UNIQUE</c>, manual PK, heap table, <c>adCmdTable</c>, saved query,
///     <c>Connection.Execute</c>, <c>OPTIMIZE</c> put writability, and missing-property lookups;
/// (2) ADO Binary (<c>adBinary</c>/<c>adVarBinary</c> 204) and OLE (<c>adLongVarBinary</c> 205) <c>GetRows</c>,
///     <c>Field.Value</c>, and <c>Field.ActualSize</c> across server <c>(2,0,1)</c>, <c>(2,1,1)</c>, <c>(2,3,1)</c>
///     and client <c>(3,3,1)</c>, <c>(3,3,4)</c>, <c>Connection.Execute</c>, and <c>adCmdTable</c> over non-null,
///     SQL NULL, 0-byte empty, and 12 KB cells, plus <c>GetRows(0)</c> side effects and lazy <c>CacheSize=-1</c> edges.
/// </summary>
public sealed class RQ121AdoFieldPropsAndBinaryGetRows : ICard
{
    private const string Card = "r-q121-ado-field-props-and-binary-getrows";
    private const string Ace = "Microsoft.ACE.OLEDB.12.0";
    private static readonly string[] Refs = ["R-ADO-1", "ADO-CURSOR", "ADO-CONN", "R-ERR-1"];

    private readonly record struct Profile(string Name, int Location, int Type, int Lock);

    private static readonly Profile Forward = new("forward", 2, 0, 1);
    private static readonly Profile KeysetRo = new("keysetRo", 2, 1, 1);
    private static readonly Profile KeysetOpt = new("keysetOpt", 2, 1, 3);
    private static readonly Profile StaticRo = new("staticRo", 2, 3, 1);
    private static readonly Profile ClientRo = new("clientRo", 3, 3, 1);
    private static readonly Profile ClientOpt = new("clientOpt", 3, 3, 3);
    private static readonly Profile ClientBatch = new("clientBatch", 3, 3, 4);

    private static readonly Profile[] ServerProfiles = [Forward, KeysetRo, KeysetOpt, StaticRo];
    private static readonly Profile[] ClientProfiles = [ClientRo, ClientOpt, ClientBatch];
    private static readonly Profile[] AllSevenProfiles = [Forward, KeysetRo, KeysetOpt, StaticRo, ClientRo, ClientOpt, ClientBatch];
    private static readonly Profile[] BinaryProfiles = [Forward, KeysetRo, StaticRo, ClientRo, ClientBatch];
    private static readonly Profile[] ZeroProfiles = [Forward, KeysetRo, KeysetOpt, StaticRo, ClientRo, ClientBatch];

    private const string AllTypesSql = "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID";
    private const string ItemsBinSql = "SELECT ID, Bin FROM Items ORDER BY ID";
    private const string ItemsOleSql = "SELECT ID, B FROM Items ORDER BY ID";
    private const string ItemsBothSql = "SELECT ID, Bin, B FROM Items ORDER BY ID";
    private const string ItemsMixedSql = "SELECT ID, B, Bin, M, Txt FROM Items ORDER BY ID";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string oledbFx = "r-oledb-odbc-v2-" + format;
            string catFx = $"r-cat-1-{format}-catalog";
            string q54Fx = "r-q54-src-" + format;

            yield return Read("field-props-server-" + format, oledbFx,
                "Server cursors (2,0,1), (2,1,1), (2,1,3), (2,3,1) + Connection.Execute (ReadWrite & Mode=Read): Field.Properties over base, aliased, literal/constant, single/multi-col expressions, DISTINCT, aggregates/GROUP BY, INNER JOIN, non-PK UNIQUE, manual PK, AutoNumber-only PK, adCmdTable, and saved query QSel.",
                FieldPropsServer, readOnly: false);

            yield return Read("field-props-client-" + format, oledbFx,
                "Client cursors (3,3,1), (3,3,3), (3,3,4) + client Connection.Execute: Field.Properties over base, aliased, literal/constant, expression ordering & repeated keys, DISTINCT, aggregates/GROUP BY, INNER JOIN, non-PK UNIQUE, manual PK, AutoNumber-only PK, adCmdTable, saved query QSel, and OPTIMIZE put True/False writability.",
                FieldPropsClient, readOnly: false);

            yield return Read("field-props-keys-and-miss-" + format, catFx,
                "Composite PK (P2), heap table (H), single manual PK (T), and saved query (QSel) Field.Properties across server & client cursors, plus missing property lookups Item(-1), Item(Count), Item('NoSuchProp') on all 7 cursor tuples and forward-only Recordset.Properties miss.",
                FieldPropsKeysAndMiss, readOnly: false);

            yield return Read("binary-getrows-alltypes-" + format, q54Fx,
                "AllTypes (ID, BN Binary(8), VB VarBinary(16), OL LongBinary) across (2,0,1), (2,1,1), (2,3,1), (3,3,1), (3,3,4): Field.Value & ActualSize on non-null & Null rows, GetRows(), GetRows(-1), GetRows(1)+continuation, GetRows(2)+remainder, GetRows(2, adBookmarkFirst, fieldArray), single named fields, and adCmdTable.",
                BinaryGetRowsAllTypes, readOnly: true);

            yield return Read("binary-getrows-items-routes-" + format, oledbFx,
                "Items (non-null, SQL NULL, 0-byte empty, 12 KB OLE, and Binary(16)) across (2,0,1), (2,1,1), (2,3,1), (3,3,1), (3,3,4), server & client Connection.Execute, and adCmdTable: row-by-row Field.Value & ActualSize, GetRows(-1), GetRows(2)+remainder, mixed OLE/Binary/Memo/Text, and named binary adCmdTable GetRows.",
                BinaryGetRowsItemsRoutes, readOnly: true);

            yield return Read("getrows-zero-and-edges-" + format, q54Fx,
                "GetRows(0) side effects (EOF, BOF, AbsolutePosition, Errors.Count, and retry GetRows(1)) across (2,0,1), (2,1,1), (2,1,3), (2,3,1), (3,3,1), (3,3,4) on first row, at EOF, on empty result, and at BOF, plus server forward-only CacheSize=1 vs CacheSize=-1 first-read ordering.",
                GetRowsZeroAndEdges, readOnly: false);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run, bool readOnly) =>
        new(Card, name, Refs, description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create");
            ConfigureConnection(p, "cn", readOnly, clientLocation: false);
            p.Call("cn", "Open").Get("cn", "Mode");
            run(p);
            p.Call("cn", "Close").Release("cn").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void ConfigureConnection(P p, string cn, bool readOnly, bool clientLocation)
    {
        p.Put(cn, "Provider", A.Str(Ace))
            .GetBind("props", cn, "Properties").Item("ds", "props", A.Str("Data Source"))
            .Put("ds", "Value", A.In()).Release("ds").Release("props");
        if (readOnly)
            p.Put(cn, "Mode", A.I4(1));
        if (clientLocation)
            p.Put(cn, "CursorLocation", A.I4(3));
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Server Field.Properties matrix + Connection.Execute (ReadWrite & Mode=Read)

    private static void FieldPropsServer(P p)
    {
        foreach (Profile profile in ServerProfiles)
        {
            FieldPropsItemsMatrix(p, profile, includeKeyOrderVariants: false);
        }

        // Connection.Execute on ReadWrite connection
        ExecObserveProps(p, "cn", "execRwBase", "SELECT ID, Code, Txt FROM Items ORDER BY ID");
        ExecObserveProps(p, "cn", "execRwExpr", "SELECT ID + 1 AS NextId, L * 2 AS DoubleL FROM Items");

        // Connection.Execute on Mode=Read connection
        p.Create("ADODB.Connection", "cnRo");
        ConfigureConnection(p, "cnRo", readOnly: true, clientLocation: false);
        p.Call("cnRo", "Open").Get("cnRo", "Mode");
        ExecObserveProps(p, "cnRo", "execRoBase", "SELECT ID, Code, Txt FROM Items ORDER BY ID");
        ExecObserveProps(p, "cnRo", "execRoExpr", "SELECT ID + 1 AS NextId, L * 2 AS DoubleL FROM Items");
        p.Call("cnRo", "Close").Release("cnRo");
    }

    // -----------------------------------------------------------------------------------------------
    // 2. Client Field.Properties matrix + client Connection.Execute + OPTIMIZE writability

    private static void FieldPropsClient(P p)
    {
        foreach (Profile profile in ClientProfiles)
        {
            FieldPropsItemsMatrix(p, profile, includeKeyOrderVariants: true);
        }

        // Client-cursor Connection.Execute
        p.Create("ADODB.Connection", "cnCli");
        ConfigureConnection(p, "cnCli", readOnly: false, clientLocation: true);
        p.Call("cnCli", "Open").Get("cnCli", "CursorLocation");
        ExecObserveProps(p, "cnCli", "execCliBase", "SELECT ID, Code, Txt FROM Items ORDER BY ID");
        ExecObserveProps(p, "cnCli", "execCliExpr", "SELECT ID + 1 AS NextId, L * 2 AS DoubleL FROM Items");
        p.Call("cnCli", "Close").Release("cnCli");

        // OPTIMIZE property writability across (3,3,1), (3,3,3), (3,3,4) on PK (ID), non-PK UNIQUE (Code), and plain (Txt)
        foreach (Profile profile in ClientProfiles)
        {
            string rs = "opt_" + profile.Name;
            OpenPropsRs(p, "cn", profile, rs, "SELECT ID, Code, Txt FROM Items ORDER BY ID", cmdOptions: 1);
            p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
                .GetBind("fields", rs, "Fields");
            foreach (string col in new[] { "Txt", "Code", "ID" })
            {
                p.Item("f", "fields", A.Str(col))
                    .GetBind("fp", "f", "Properties")
                    .Item("op", "fp", A.Str("OPTIMIZE"))
                    .Get("op", "Value")
                    .Put("op", "Value", A.Bool(true))
                    .Get("op", "Value")
                    .Put("op", "Value", A.Bool(false))
                    .Get("op", "Value")
                    .Release("op").Release("fp").Release("f");
                AdoErrorsCount(p, "cn");
            }
            p.Release("fields").Call(rs, "Close").Release(rs);
        }
    }

    private static void FieldPropsItemsMatrix(P p, Profile profile, bool includeKeyOrderVariants)
    {
        void Query(string label, string sql, int opts = 1)
        {
            string rs = $"{profile.Name}_{label}";
            OpenPropsRs(p, "cn", profile, rs, sql, opts);
            ObserveFieldProps(p, rs);
        }

        Query("base", "SELECT ID, Code, L, Txt FROM Items ORDER BY ID");
        Query("alias", "SELECT ID AS CId, Txt AS FullName, C AS Amt FROM Items");
        Query("litConst", "SELECT 1 AS OneVal, 1 + 1 AS ConstVal FROM Items");
        Query("singleExpr", "SELECT ID + 1 AS NextId, L * 2 AS DoubleL, Left(Txt, 3) AS ShortTxt, L + L AS Twice FROM Items");
        Query("multiExpr", "SELECT Txt & CStr(L) AS Combined FROM Items");
        Query("distinctPk", "SELECT DISTINCT ID FROM Items");
        Query("distinctTxt", "SELECT DISTINCT Txt FROM Items");
        Query("agg", "SELECT Count(*) AS Cnt, Sum(L) AS SumL FROM Items");
        Query("groupBy", "SELECT Code, Count(*) AS C FROM Items GROUP BY Code");
        Query("join", "SELECT a.ID, b.ID AS Cid, a.Txt, a.ID + b.ID AS SumId FROM Items AS a INNER JOIN Child AS b ON a.ID = b.TID");
        Query("uniqOnly", "SELECT Code FROM Items");
        Query("uniqReord", "SELECT Code, ID FROM Items");
        Query("manualPk", "SELECT ID, [Note] FROM Child");
        Query("manualExpr", "SELECT ID + 1 AS NextId FROM Child");
        Query("autoOnly", "SELECT ID, V FROM Seq");
        Query("cmdTable", "Items", opts: 2);
        Query("savedTbl", "QSel", opts: 2);
        Query("savedSql", "SELECT * FROM QSel", opts: 1);

        if (includeKeyOrderVariants)
        {
            Query("keyFirst", "SELECT ID, ID + 1 AS NextId FROM Items");
            Query("exprFirst", "SELECT ID + 1 AS NextId, ID FROM Items");
            Query("twoKeys", "SELECT ID AS K1, ID AS K2 FROM Items");
            Query("uniqAlias", "SELECT Code AS AliasCode FROM Items");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 3. Composite PK (P2), heap (H), manual PK (T), saved query (QSel) + Missing property lookups

    private static void FieldPropsKeysAndMiss(P p)
    {
        foreach (Profile profile in new[] { Forward, KeysetOpt, StaticRo, ClientRo, ClientOpt, ClientBatch })
        {
            void Query(string label, string sql, int opts = 1)
            {
                string rs = $"{profile.Name}_{label}";
                OpenPropsRs(p, "cn", profile, rs, sql, opts);
                ObserveFieldProps(p, rs);
            }

            Query("compAll", "SELECT K1, K2 FROM P2");
            Query("compK1", "SELECT K1 FROM P2");
            Query("compK2", "SELECT K2 FROM P2");
            Query("compAlias", "SELECT K2 AS Y, K1 AS X FROM P2");
            Query("compExpr", "SELECT K1 + 1 AS NextK1, K2 FROM P2");
            Query("heap", "SELECT ID FROM H");
            Query("singlePk", "SELECT ID, A FROM T");
            Query("singleExpr", "SELECT ID + 1 AS NextId, A FROM T");
            Query("savedTbl", "QSel", opts: 2);
        }

        // Missing property lookups across all 7 cursor tuples (field 0 & field 1) + forward-only Recordset.Properties miss
        foreach (Profile profile in AllSevenProfiles)
        {
            string rs = "miss_" + profile.Name;
            OpenPropsRs(p, "cn", profile, rs, "SELECT ID, A FROM T ORDER BY ID", cmdOptions: 1);
            p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
                .GetBind("fields", rs, "Fields");
            int pastEnd = profile.Location == 2 ? 5 : 9;
            for (int i = 0; i < 2; i++)
            {
                p.Item("f", "fields", A.I4(i))
                    .GetBind("fp", "f", "Properties")
                    .Get("fp", "Count")
                    .Get("fp", "Item", A.I4(-1))
                    .Get("fp", "Item", A.I4(pastEnd))
                    .Get("fp", "Item", A.Str("NoSuchProp"))
                    .Release("fp").Release("f");
                AdoErrorsCount(p, "cn");
            }
            p.Release("fields");
            if (profile == Forward)
            {
                p.GetBind("rp", rs, "Properties")
                    .Get("rp", "Item", A.Str("NoSuchProp"))
                    .Release("rp");
                AdoErrorsCount(p, "cn");
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 4. AllTypes Binary(8) / VarBinary(16) / LongBinary GetRows, Value, and ActualSize

    private static void BinaryGetRowsAllTypes(P p)
    {
        foreach (Profile profile in BinaryProfiles)
        {
            // Field metadata + row 1 (non-null) & row 2 (Null) Value + ActualSize
            string meta = profile.Name + "_meta";
            OpenBinRs(p, "cn", profile, meta, AllTypesSql, table: false);
            p.GetBind("fields", meta, "Fields")
                .Each("fields", "f", 8, b => b.Get("f", "Name").Get("f", "Type").Get("f", "DefinedSize").Get("f", "Attributes"))
                .Until(meta, "EOF", 4, b =>
                {
                    b.Each("fields", "f", 8, c => c.Get("f", "ActualSize").Get("f", "Value"))
                        .Call(meta, "MoveNext");
                })
                .Release("fields").Call(meta, "Close").Release(meta);

            // GetRows() omitted args
            string r0 = profile.Name + "_omit";
            OpenBinRs(p, "cn", profile, r0, AllTypesSql, table: false);
            FinishGetRows(p, r0);

            // GetRows(-1)
            string rAll = profile.Name + "_all";
            OpenBinRs(p, "cn", profile, rAll, AllTypesSql, table: false);
            FinishGetRows(p, rAll, A.I4(-1));

            // GetRows(1) + continuation GetRows(-1)
            string rOne = profile.Name + "_one";
            OpenBinRs(p, "cn", profile, rOne, AllTypesSql, table: false);
            FetchGetRows(p, rOne, A.I4(1));
            FinishGetRows(p, rOne, A.I4(-1));

            // GetRows(2) + remainder GetRows(4)
            string rTwo = profile.Name + "_two";
            OpenBinRs(p, "cn", profile, rTwo, AllTypesSql, table: false);
            FetchGetRows(p, rTwo, A.I4(2));
            FinishGetRows(p, rTwo, A.I4(4));

            // GetRows(-1, adBookmarkFirst)
            string rFirst = profile.Name + "_first";
            OpenBinRs(p, "cn", profile, rFirst, AllTypesSql, table: false);
            FinishGetRows(p, rFirst, A.I4(-1), A.I4(1));

            // GetRows(2, adBookmarkFirst, fieldArray)
            string rArr1 = profile.Name + "_arr1";
            OpenBinRs(p, "cn", profile, rArr1, AllTypesSql, table: false);
            FinishGetRows(p, rArr1, A.I4(2), A.I4(1), A.VariantArray(A.Str("ID"), A.Str("BN")));

            string rArr2 = profile.Name + "_arr2";
            OpenBinRs(p, "cn", profile, rArr2, AllTypesSql, table: false);
            FinishGetRows(p, rArr2, A.I4(2), A.I4(1), A.VariantArray(A.Str("VB"), A.Str("OL")));

            // Single named fields (BN, VB, OL, and ID control)
            foreach (string col in new[] { "BN", "VB", "OL", "ID" })
            {
                string rCol = $"{profile.Name}_{col}";
                OpenBinRs(p, "cn", profile, rCol, AllTypesSql, table: false);
                FinishGetRows(p, rCol, A.I4(-1), A.Missing, A.Str(col));
            }
        }

        // adCmdTable on AllTypes (server forward-only & client static) with fieldArray
        foreach (Profile profile in new[] { Forward, ClientRo })
        {
            string rTbl = profile.Name + "_tblArr";
            OpenBinRs(p, "cn", profile, rTbl, "AllTypes", table: true);
            FinishGetRows(p, rTbl, A.I4(2), A.I4(1), A.VariantArray(A.Str("ID"), A.Str("BN"), A.Str("OL")));
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 5. Items (non-null, SQL NULL, 0-byte empty, 12 KB OLE, Binary(16)) + Execute + adCmdTable

    private static void BinaryGetRowsItemsRoutes(P p)
    {
        foreach (Profile profile in BinaryProfiles)
        {
            // Row-by-row Value & ActualSize across all 5 rows (non-null, Null, 0-byte empty, 12 KB, Null+10B)
            string walk = profile.Name + "_walk";
            OpenBinRs(p, "cn", profile, walk, ItemsBothSql, table: false);
            p.GetBind("fields", walk, "Fields")
                .Item("fId", "fields", A.Str("ID"))
                .Item("fBin", "fields", A.Str("Bin"))
                .Item("fOle", "fields", A.Str("B"))
                .Until(walk, "EOF", 8, b =>
                {
                    b.Get("fId", "Value")
                        .Get("fBin", "ActualSize").Get("fBin", "Value")
                        .Get("fOle", "ActualSize").Get("fOle", "Value")
                        .Call(walk, "MoveNext");
                })
                .Release("fOle").Release("fBin").Release("fId").Release("fields")
                .Call(walk, "Close").Release(walk);

            // SQL GetRows(-1) on Bin, B, and mixed B+Bin+M+Txt
            string rBin = profile.Name + "_bin";
            OpenBinRs(p, "cn", profile, rBin, ItemsBinSql, table: false);
            FinishGetRows(p, rBin, A.I4(-1));

            string rOle = profile.Name + "_ole";
            OpenBinRs(p, "cn", profile, rOle, ItemsOleSql, table: false);
            FinishGetRows(p, rOle, A.I4(-1));

            string rMix = profile.Name + "_mix";
            OpenBinRs(p, "cn", profile, rMix, ItemsMixedSql, table: false);
            FinishGetRows(p, rMix, A.I4(-1));

            // adCmdTable "Items": GetRows(2) + remainder GetRows(16)
            string rTbl = profile.Name + "_tbl";
            OpenBinRs(p, "cn", profile, rTbl, "Items", table: true);
            FetchGetRows(p, rTbl, A.I4(2));
            FinishGetRows(p, rTbl, A.I4(16));
        }

        // Client static adCmdTable named binary columns
        foreach (string col in new[] { "B", "Bin" })
        {
            string rNamed = "cliTbl_" + col;
            OpenBinRs(p, "cn", ClientRo, rNamed, "Items", table: true);
            FinishGetRows(p, rNamed, A.I4(-1), A.I4(1), A.Str(col));
        }

        // Connection.Execute on server connection (cn) and client connection (cnCli)
        ExecBinaryItems(p, "cn", "srv");

        p.Create("ADODB.Connection", "cnCli");
        ConfigureConnection(p, "cnCli", readOnly: true, clientLocation: true);
        p.Call("cnCli", "Open").Get("cnCli", "CursorLocation");
        ExecBinaryItems(p, "cnCli", "cli");
        p.Call("cnCli", "Close").Release("cnCli");
    }

    private static void ExecBinaryItems(P p, string cn, string tag)
    {
        foreach ((string name, string sql) in new[] { ("bin", ItemsBinSql), ("ole", ItemsOleSql) })
        {
            string rsAll = $"{tag}_{name}_all";
            p.CallBind(rsAll, cn, "Execute", A.Str(sql), A.Missing, A.I4(1));
            ObserveCursorPos(p, rsAll);
            FinishGetRows(p, rsAll, A.I4(-1));

            string rsSplit = $"{tag}_{name}_split";
            p.CallBind(rsSplit, cn, "Execute", A.Str(sql), A.Missing, A.I4(1));
            ObserveCursorPos(p, rsSplit);
            FetchGetRows(p, rsSplit, A.I4(2));
            FinishGetRows(p, rsSplit, A.I4(16));
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 6. GetRows(0) side effects (live, EOF, empty, BOF) + ForwardOnly CacheSize=-1 lazy ordering

    private static void GetRowsZeroAndEdges(P p)
    {
        foreach (Profile profile in ZeroProfiles)
        {
            // Live first row: GetRows(0) -> EOF/BOF/AbsolutePosition/Errors -> retry GetRows(1)
            string live = profile.Name + "_live";
            OpenBinRs(p, "cn", profile, live, AllTypesSql, table: false);
            FetchGetRows(p, live, A.I4(0));
            AdoErrorsCount(p, "cn");
            FinishGetRows(p, live, A.I4(1));

            // At EOF: GetRows(-1), then GetRows(1), GetRows(0), GetRows(-1, adBookmarkFirst)
            string eof = profile.Name + "_eof";
            OpenBinRs(p, "cn", profile, eof, AllTypesSql, table: false);
            FetchGetRows(p, eof, A.I4(-1));
            FetchGetRows(p, eof, A.I4(1));
            FetchGetRows(p, eof, A.I4(0));
            FinishGetRows(p, eof, A.I4(-1), A.I4(1));

            // Empty resultset: GetRows(0), then GetRows(-1)
            string empty = profile.Name + "_empty";
            OpenBinRs(p, "cn", profile, empty, "SELECT ID, BN, VB, OL FROM AllTypes WHERE ID < 0 ORDER BY ID", table: false);
            FetchGetRows(p, empty, A.I4(0));
            FinishGetRows(p, empty, A.I4(-1));

            // At BOF (scrollable cursors only): MovePrevious, GetRows(0), GetRows(-1)
            if (profile != Forward)
            {
                string bof = profile.Name + "_bof";
                OpenBinRs(p, "cn", profile, bof, AllTypesSql, table: false);
                p.Call(bof, "MovePrevious");
                Position(p, bof);
                FetchGetRows(p, bof, A.I4(0));
                FinishGetRows(p, bof, A.I4(-1));
            }
        }

        // Server forward-only CacheSize=1 vs CacheSize=-1: vary first member read after GetRows(0)
        foreach (bool cacheNeg1 in new[] { false, true })
        {
            foreach (string firstRead in new[] { "bof", "eof", "pos", "fetch", "next", "value" })
            {
                string rs = (cacheNeg1 ? "cm1_" : "c1_") + firstRead;
                p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(2))
                    .Call(rs, "Open", A.Str(AllTypesSql), A.Obj("cn"), A.I4(0), A.I4(1), A.I4(1));
                if (cacheNeg1)
                    p.Put(rs, "CacheSize", A.I4(-1)).Get(rs, "CacheSize");
                if (firstRead == "value")
                    p.GetBind("fields", rs, "Fields").Item("f0", "fields", A.I4(0));
                p.Call(rs, "GetRows", A.I4(0));
                switch (firstRead)
                {
                    case "bof": p.Get(rs, "BOF"); break;
                    case "eof": p.Get(rs, "EOF"); break;
                    case "pos": p.Get(rs, "AbsolutePosition"); break;
                    case "fetch": p.Call(rs, "GetRows", A.I4(1)); break;
                    case "next": p.Call(rs, "MoveNext"); break;
                    case "value": p.Get("f0", "Value").Release("f0").Release("fields"); break;
                }
                Position(p, rs);
                AdoErrorsCount(p, "cn");
                FinishGetRows(p, rs, A.I4(1));
            }
        }
    }

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void OpenPropsRs(P p, string cn, Profile profile, string rs, string source, int cmdOptions) =>
        p.Create("ADODB.Recordset", rs)
            .Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Str(source), A.Obj(cn), A.I4(profile.Type), A.I4(profile.Lock), A.I4(cmdOptions));

    private static void ExecObserveProps(P p, string cn, string rs, string sql)
    {
        p.CallBind(rs, cn, "Execute", A.Str(sql), A.Missing, A.I4(1));
        ObserveFieldProps(p, rs);
    }

    private static void ObserveFieldProps(P p, string rs) =>
        p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
            .GetBind("fields", rs, "Fields")
            .Each("fields", "field", 20, b => b.Get("field", "Name").Get("field", "Type")
                .GetBind("fp", "field", "Properties")
                .Each("fp", "prop", 32, c => c.Get("prop", "Name").Get("prop", "Type")
                    .Get("prop", "Attributes").Get("prop", "Value"))
                .Release("fp"))
            .Release("fields").Call(rs, "Close").Release(rs);

    private static void OpenBinRs(P p, string cn, Profile profile, string rs, string source, bool table)
    {
        p.Create("ADODB.Recordset", rs)
            .Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Str(source), A.Obj(cn), A.I4(profile.Type), A.I4(profile.Lock), A.I4(table ? 2 : 1));
        ObserveCursorPos(p, rs);
    }

    private static void ObserveCursorPos(P p, string rs)
    {
        p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType");
        Position(p, rs);
    }

    private static void Position(P p, string rs) =>
        p.Get(rs, "EOF").Get(rs, "BOF").Get(rs, "AbsolutePosition");

    private static void FetchGetRows(P p, string rs, params Arg[] args)
    {
        p.Call(rs, "GetRows", args);
        Position(p, rs);
    }

    private static void FinishGetRows(P p, string rs, params Arg[] args)
    {
        FetchGetRows(p, rs, args);
        p.Call(rs, "Close").Release(rs);
    }

    private static void AdoErrorsCount(P p, string cn) =>
        p.GetBind("errs", cn, "Errors").Get("errs", "Count").Release("errs");
}
