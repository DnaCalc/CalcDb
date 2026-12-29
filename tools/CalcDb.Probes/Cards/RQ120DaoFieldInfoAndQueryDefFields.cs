namespace CalcDb.Probes.Cards;

/// <summary>
/// R-DAO-1 (DAO-QUERY, DAO-PROP, DAO-META) / R-SQL-3 (SQL-META) / R-CURSOR-1 (CUR-PROV) — Wave 216 Cluster 2 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins (plus ACCDB-only calculated columns) covering:
/// (1) QueryDef.Fields lifecycle on saved &amp; temp QueryDefs (plain, parameterized, SELECT *, fixed &amp; inferred TRANSFORM):
///     first access before OpenRecordset, while open, and after Close, Refresh, Fields.Append, Fields.Delete,
///     case-insensitive lookup/_NewEnum/errors, and ALTER TABLE ADD/DROP COLUMN schema refresh (with kept page bytes);
/// (2) SelectRecordset.Fields &amp; DAO-field-info (Name, Type, Size, Attributes, DataUpdatable, SourceTable, SourceField,
///     Required, AllowZeroLength, DefaultValue, Properties inventory, Precision/Scale) across Dynaset, Snapshot, and
///     ForwardOnly (writable, read-only DB, dbReadOnly option) over base types, AutoNumber, NOT NULL, calculated fields,
///     aliased columns, scalar/IIf/Null expressions, aggregates, GROUP BY, DISTINCT, INNER/LEFT joins, derived tables,
///     and UNION / UNION ALL.
/// </summary>
public sealed class RQ120DaoFieldInfoAndQueryDefFields : ICard
{
    private const string Card = "r-q120-dao-field-info-and-querydef-fields";
    private static readonly string[] Refs = ["R-DAO-1", "DAO-QUERY", "DAO-PROP", "DAO-META", "R-SQL-3", "SQL-META", "R-CURSOR-1", "CUR-PROV"];

    private enum Timing { Before, During, After }

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string qdfFx = $"r-fmt-1-{format}-querydef";
            string cursorFx = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string richFx = format == "accdb" ? "r-dao-1b-rich" : "r-dao-1b-rich-mdb";

            yield return Read("qdf-lifecycle-" + format, qdfFx,
                "Saved & temp QueryDef (plain & parameterized SELECT *): QueryDef.Fields before OpenRecordset, while open, and after Close (Dynaset & Snapshot), held Field/Fields across reopen & Refresh, lookup/_NewEnum/errors, plus Fields.Append & Fields.Delete.",
                QdfLifecycle);

            yield return Read("qdf-transform-projections-" + format, cursorFx,
                "Temp QueryDef on fixed & inferred TRANSFORM (plain & parameterized) plus expression, DISTINCT, GROUP BY, LEFT JOIN, UNION, and derived UNION ALL: Fields before param, after param, while open, after Close, and after Refresh.",
                QdfTransformProjections);

            yield return new Probe(Card, "qdf-schema-alter-" + format, Refs,
                "Saved & temp SELECT * QueryDef.Fields across ALTER TABLE ADD COLUMN and DROP COLUMN (acquired before open vs after Close, deferred Count, Refresh, and held Field identity by name vs ordinal), keeping before/after page bytes.",
                QdfSchemaAlter) { Fixtures = [("main", qdfFx)] };

            yield return Read("field-info-base-" + format, richFx,
                "DAO Field metadata (Type, Size, Attributes, DataUpdatable, SourceTable, SourceField, Required, AllowZeroLength, DefaultValue) across Dynaset/Snapshot/ForwardOnly (writable, read-only DB, dbReadOnly) for AutoNumber, NOT NULL, Memo, GUID, LongBinary, aliased, DISTINCT, GROUP BY, UNION/UNION ALL, IIf-Null, derived, and LEFT JOIN nullable side.",
                FieldInfoBase);

            yield return Read("field-info-expr-agg-join-" + format, cursorFx,
                "DAO Field metadata across Dynaset/Snapshot/ForwardOnly (writable & read-only) for expressions (ID+1, ID+N, Left(S,3), S&'x', IIf(True,Null,Null) alone & preceded, IIf(ID>0,S,Null), Null, 0xFF), aggregates (Count(*)/Count/Sum/Min/Max), GROUP BY, DISTINCT, INNER/LEFT joins, and UNION/UNION ALL.",
                FieldInfoExprAggJoin);

            yield return Read("field-properties-" + format, cursorFx,
                "Complete Field.Properties inventory (Count, Name, Type, Value), Precision/Scale before & after Field.Value, and absent DecimalPlaces across Dynaset/Snapshot/ForwardOnly (writable & read-only) for base, aliased, Memo, computed, aggregate, GROUP BY, LEFT JOIN, and UNION/UNION ALL.",
                FieldProperties);
        }

        // ACCDB only: calculated columns (MDB does not support calculated fields)
        yield return Read("field-info-calculated-accdb", "r-cplx-rebuild-cx-calc",
            "ACCDB calculated columns (C_long, C_double, C_div, C_text, C_bool, C_dec, C_iif) alongside base columns (ID, A, S) across Dynaset, Snapshot, and ForwardOnly (writable & read-only): Field metadata, Expression, and Properties inventory.",
            FieldInfoCalculated);
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new(Card, name, Refs, description, p =>
        {
            p.Files("before").Create().Modules("after-create");
            run(p);
            p.Release("eng").Files("after").Modules("end");
        }) { Fixtures = [("main", fixture)] };

    // -----------------------------------------------------------------------------------------------
    // 1. QueryDef.Fields lifecycle (before / during / after open, Refresh, Append, Delete, lookup)

    private static void QdfLifecycle(P p)
    {
        const string plain = "SELECT ID, V FROM T ORDER BY ID;";
        const string param = "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;";

        foreach (bool readOnly in new[] { true, false })
        {
            p.OpenDb(readOnly: readOnly);

            foreach (bool saved in new[] { true, false })
            foreach (bool isParam in new[] { false, true })
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (Timing when in Enum.GetValues<Timing>())
            {
                // Run full Timing matrix on Snapshot; on Dynaset cover During & After (primary open question)
                if (type == Dao.OpenDynaset && when == Timing.Before)
                    continue;

                if (saved)
                    p.GetBind("defs", "db", "QueryDefs").Item("q", "defs", A.Str(isParam ? "QParam" : "QSelect")).Release("defs");
                else
                    p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(isParam ? param : plain));

                if (when == Timing.Before)
                    HoldQdfFields(p);
                if (isParam)
                    BindParam(p, "pId", 1);

                p.CallBind("rs", "q", "OpenRecordset", A.I4(type));
                if (when == Timing.During)
                    HoldQdfFields(p);
                else if (when == Timing.Before)
                    CheckHeldQdf(p);

                p.Call("rs", "Close").Release("rs");
                if (when == Timing.After)
                    HoldQdfFields(p);
                else
                    CheckHeldQdf(p);

                // Second OpenRecordset & Refresh while holding Fields + Field
                p.CallBind("rs", "q", "OpenRecordset", A.I4(type));
                CheckHeldQdf(p);
                p.Call("rs", "Close").Release("rs")
                    .Call("fs", "Refresh").Errors();
                CheckHeldQdf(p);

                p.GetBind("again", "q", "Fields").Get("again", "Count")
                    .Item("fresh", "again", A.Str("v")).Get("fresh", "Name").Get("fresh", "Type").Release("fresh")
                    .Release("again").Release("held").Release("fs").Call("q", "Close").Release("q");
            }

            // Lookup by case-insensitive name before Count, _NewEnum, absent name, out-of-range ordinal, Append & Delete
            if (!readOnly)
            {
                p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str("SELECT ID, V AS Title FROM T"))
                    .CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                    .Call("rs", "Close").Release("rs")
                    .GetBind("fs", "q", "Fields")
                    .Item("alias", "fs", A.Str("title")).Get("alias", "Name").Get("alias", "Type").Release("alias")
                    .Enumerate("fs", "f", 5, b => b.Get("f", "Name").Get("f", "Type"))
                    .Get("fs", "Item", A.Str("absent")).Errors()
                    .Get("fs", "Item", A.I4(2)).Errors()
                    .Get("fs", "Count");

                // QueryDef.Fields.Append (with a real CreateField, with Missing, with Null) and Delete
                p.GetBind("tdfs", "db", "TableDefs").Item("td", "tdfs", A.Str("T"))
                    .CallBind("nf", "td", "CreateField", A.Str("Extra"), A.I4(4))
                    .Call("fs", "Append", A.Obj("nf")).Errors()
                    .Call("fs", "Append", A.Missing).Errors()
                    .Call("fs", "Append", A.Null).Errors()
                    .Call("fs", "Delete", A.Str("ID")).Errors()
                    .Release("nf").Release("td").Release("tdfs")
                    .Release("fs").Call("q", "Close").Release("q");
            }

            p.Call("db", "Close").Release("db");
        }
    }

    private static void HoldQdfFields(P p)
    {
        p.GetBind("fs", "q", "Fields").Get("fs", "Count")
            .Item("f0", "fs", A.I4(0)).Get("f0", "Name").Get("f0", "Type").Release("f0")
            .Item("held", "fs", A.I4(1));
        QdfFieldMeta(p, "held");
    }

    private static void CheckHeldQdf(P p) =>
        p.Get("fs", "Count").Get("held", "Name").Get("held", "Type").Get("held", "DataUpdatable");

    private static void QdfFieldMeta(P p, string f) =>
        p.Get(f, "Name").Get(f, "Type").Get(f, "Size").Get(f, "Attributes").Get(f, "DataUpdatable")
            .Get(f, "Required").Get(f, "SourceTable").Get(f, "SourceField")
            .GetBind("fps", f, "Properties").Get("fps", "Count").Release("fps");

    private static void BindParam(P p, string name, int value) =>
        p.GetBind("ps", "q", "Parameters").Item("pm", "ps", A.Str(name)).Put("pm", "Value", A.I4(value))
            .Release("pm").Release("ps");

    // -----------------------------------------------------------------------------------------------
    // 2. QueryDef.Fields on TRANSFORM (fixed & inferred) and complex SQL projections

    private static void QdfTransformProjections(P p)
    {
        p.OpenDb(readOnly: false);

        // A. TRANSFORM fixed & inferred (plain & parameterized): before param, after param, while open, after Close, Refresh
        foreach (bool isParam in new[] { false, true })
        foreach (bool fixedHeadings in new[] { false, true })
        {
            string sql = (isParam ? "PARAMETERS pId Long; " : "")
                + "TRANSFORM Sum(ID) SELECT N FROM T "
                + (isParam ? "WHERE ID >= pId " : "")
                + "GROUP BY N PIVOT Cd" + (fixedHeadings ? " IN ('c1','c2')" : "");

            // Variant 1: access QueryDef.Fields BEFORE OpenRecordset (and before param binding)
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .GetBind("fs", "q", "Fields").Get("fs", "Count").Errors();
            if (isParam)
            {
                BindParam(p, "pId", 1);
                p.Get("fs", "Count").Errors();
            }
            p.CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .GetBind("rfs", "rs", "Fields").Each("rfs", "f", 12, b => b.Get("f", "Name").Get("f", "Type")).Release("rfs")
                .Get("fs", "Count").Errors()
                .Call("rs", "Close").Release("rs")
                .Call("fs", "Refresh").Errors()
                .Get("fs", "Count").Errors()
                .Release("fs").Call("q", "Close").Release("q");

            // Variant 2: first access QueryDef.Fields WHILE OPEN, then after Close and Refresh
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql));
            if (isParam)
                BindParam(p, "pId", 1);
            p.CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .GetBind("fs", "q", "Fields").Each("fs", "f", 12, b => b.Get("f", "Name").Get("f", "Type"))
                .Call("rs", "Close").Release("rs")
                .Get("fs", "Count")
                .Call("fs", "Refresh").Errors()
                .Each("fs", "f", 12, b => b.Get("f", "Name").Get("f", "Type"))
                .Release("fs").Call("q", "Close").Release("q");
        }

        // B. Complex SQL projections on temp QueryDef: compare before OpenRecordset vs while open vs after Close
        foreach ((string label, string sql) in new[]
        {
            ("expr", "SELECT ID AS Key1, ID + N AS SumTwo, Left(S, 3) AS LeftS, IIf(True, Null, Null) AS Unrec FROM T"),
            ("dist", "SELECT DISTINCT N, S FROM T"),
            ("grp", "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS FirstS FROM T GROUP BY N"),
            ("ljoin", "SELECT PA.ID, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID"),
            ("union", "SELECT S FROM T UNION SELECT V FROM PA"),
            ("nested", "SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U"),
        })
        {
            // Held before open, re-read during Snapshot and after Close
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .GetBind("fs", "q", "Fields").Each("fs", "f", 8, b => QdfFieldMeta(b, "f"))
                .CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .Each("fs", "f", 8, b => QdfFieldMeta(b, "f"))
                .Call("rs", "Close").Release("rs")
                .Each("fs", "f", 8, b => b.Get("f", "Name").Get("f", "Type").Get("f", "DataUpdatable"))
                .Release("fs").Call("q", "Close").Release("q");

            // First accessed during Snapshot, then after Close & Refresh
            p.CallBind("q2", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .CallBind("rs2", "q2", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .GetBind("fs2", "q2", "Fields").Each("fs2", "f", 8, b => QdfFieldMeta(b, "f"))
                .Call("rs2", "Close").Release("rs2")
                .Call("fs2", "Refresh").Errors()
                .Each("fs2", "f", 8, b => b.Get("f", "Name").Get("f", "Type"))
                .Release("fs2").Call("q2", "Close").Release("q2");
        }

        p.Call("db", "Close").Release("db");
    }

    // -----------------------------------------------------------------------------------------------
    // 3. QueryDef.Fields across ALTER TABLE ADD / DROP COLUMN (with kept before/after page bytes)

    private static void QdfSchemaAlter(P p)
    {
        p.Files("before").Create().Modules("after-create");
        InputPages(p, "input");
        p.OpenDb(readOnly: false);
        InputPages(p, "opened");

        // Create saved QStar = SELECT * FROM T; and temp qTemp = SELECT * FROM T;
        p.CallBind("qStar", "db", "CreateQueryDef", A.Str("QStar"), A.Str("SELECT * FROM T;"))
            .CallBind("qTemp", "db", "CreateQueryDef", A.Str(""), A.Str("SELECT * FROM T;"));
        InputPages(p, "created-qstar");

        // Read QStar.Fields before first open; hold qTemp.Fields acquired after first Snapshot close (without reading Count yet)
        p.GetBind("fsStar", "qStar", "Fields").Each("fsStar", "f", 10, b => b.Get("f", "Name").Get("f", "Type"));
        SnapshotNames(p, "qStar", read: false);
        SnapshotNames(p, "qTemp", read: true);
        p.GetBind("fsTemp", "qTemp", "Fields");
        InputPages(p, "before-add-x");

        // Hold field ordinal 1 (V) on a second temp QueryDef to test identity across ADD and DROP
        p.CallBind("qDrop", "db", "CreateQueryDef", A.Str(""), A.Str("SELECT * FROM T;"))
            .GetBind("fsDrop", "qDrop", "Fields")
            .Item("heldV", "fsDrop", A.I4(1)).Get("heldV", "Name").Get("heldV", "Type");

        // 1) ALTER TABLE T ADD COLUMN X LONG
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN X LONG"), A.I4(Dao.FailOnError));
        InputPages(p, "after-add-x");

        p.Each("fsStar", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Each("fsTemp", "f", 10, b => b.Get("f", "Name").Get("f", "Type"));
        SnapshotNames(p, "qStar", read: true);
        p.Call("fsStar", "Refresh").Each("fsStar", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Call("fsDrop", "Refresh").Get("fsDrop", "Count")
            .Item("heldX", "fsDrop", A.I4(2)).Get("heldX", "Name").Get("heldX", "Type")
            .Get("heldV", "Name").Get("heldV", "Type");

        // 2) ALTER TABLE T ADD COLUMN Y TEXT(5)
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN Y TEXT(5)"), A.I4(Dao.FailOnError));
        InputPages(p, "after-add-y");

        // Observe fsTemp before & after Refresh, and fresh qTemp.Fields
        p.Each("fsTemp", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .GetBind("fsTempAgain", "qTemp", "Fields")
            .Each("fsTempAgain", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Call("fsTemp", "Refresh")
            .Each("fsTemp", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Each("fsTempAgain", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Release("fsTempAgain");

        // 3) ALTER TABLE T DROP COLUMN V — compare held Field identity (heldV, heldX) after Refresh
        p.Call("db", "Execute", A.Str("ALTER TABLE T DROP COLUMN V"), A.I4(Dao.FailOnError));
        InputPages(p, "after-drop-v");

        p.Call("fsDrop", "Refresh").Get("fsDrop", "Count")
            .Each("fsDrop", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
            .Get("heldV", "Name").Errors().Get("heldV", "Type").Errors()
            .Get("heldX", "Name").Errors().Get("heldX", "Type").Errors();

        p.Release("heldX").Release("heldV").Release("fsDrop").Call("qDrop", "Close").Release("qDrop")
            .Release("fsTemp").Call("qTemp", "Close").Release("qTemp")
            .Release("fsStar").Call("qStar", "Close").Release("qStar")
            .Call("db", "Close").Release("db").Release("eng");
        InputPages(p, "closed");
        p.Files("after", true).Modules("end");

        static void SnapshotNames(P p, string q, bool read)
        {
            p.CallBind("rs", q, "OpenRecordset", A.I4(Dao.OpenSnapshot));
            if (read)
                p.GetBind("rfs", "rs", "Fields").Each("rfs", "f", 10, b => b.Get("f", "Name").Get("f", "Type")).Release("rfs");
            p.Call("rs", "Close").Release("rs");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 4. SelectRecordset.Fields & DAO-field-info on base types, AutoNumber, NOT NULL, UNION, IIf-Null, derived

    private static void FieldInfoBase(P p)
    {
        const string typedCols = "SELECT K, TLong, TText, TMemo, TCur, TBool, TByte, TSingle, TDate, TOle, TGuid FROM Typed";

        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);

            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            {
                SelectMeta(p, "typed", type, typedCols, 11);
                SelectMeta(p, "req", type, "SELECT ID, [Name], Qty FROM Parent", 3);
            }

            if (!readOnly)
            {
                SelectMeta(p, "optRo", Dao.OpenDynaset, "SELECT K, TLong, TText FROM Typed", 3, A.I4(Dao.ReadOnly));
                foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
                {
                    SelectMeta(p, "alias", type, "SELECT K AS AutoK, TLong AS LongAlias, [Name] AS ReqAlias FROM Typed, Parent WHERE Typed.K = Parent.ID", 3);
                    SelectMeta(p, "dist", type, "SELECT DISTINCT K, TLong FROM Typed", 2);
                    SelectMeta(p, "grp", type, "SELECT K, TLong, Count(*) AS C FROM Typed GROUP BY K, TLong", 3);
                    SelectMeta(p, "aggCur", type, "SELECT Sum(TCur) AS SumC, Avg(TCur) AS AvgC, Min(TBool) AS MinB, Min(TByte) AS MinY, Min(TSingle) AS MinS FROM Typed", 5);
                    SelectMeta(p, "iifNull", type, "SELECT IIf(K = 1, TBool, Null) AS B, IIf(K = 1, TByte, Null) AS Y, IIf(K = 1, TSingle, Null) AS S, IIf(K = 1, TCur, Null) AS C, IIf(K = 1, TGuid, Null) AS G, IIf(K = 1, TOle, Null) AS O FROM Typed", 6);
                    SelectMeta(p, "uAll", type, "SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed UNION ALL SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed", 10);
                    SelectMeta(p, "uDist", type, "SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed UNION SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed", 10);
                    SelectMeta(p, "drvPass", type, "SELECT K, TLong FROM (SELECT K, TLong FROM Typed) AS Q", 2);
                    SelectMeta(p, "drvDist", type, "SELECT K, TLong FROM (SELECT DISTINCT K, TLong FROM Typed) AS Q", 2);
                    SelectMeta(p, "drvGrp", type, "SELECT K, TLong, C FROM (SELECT K, TLong, Count(*) AS C FROM Typed GROUP BY K, TLong) AS Q", 3);
                    // NOT NULL Text (Parent.[Name]) on the nullable side of a LEFT JOIN
                    SelectMeta(p, "ljoinReq", type, "SELECT Grand.GID, Parent.[Name] FROM Grand LEFT JOIN Parent ON Grand.GID = Parent.ID + 10", 2);
                }
            }

            p.Call("db", "Close").Release("db");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 5. SelectRecordset.Fields & DAO-field-info on expressions, aggregates, GROUP BY, DISTINCT, joins, UNION

    private static void FieldInfoExprAggJoin(P p)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);

            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            {
                SelectMeta(p, "expr", type, "SELECT ID, ID + 1 AS NextId, ID + N AS SumTwo, Left(S, 3) AS LeftS, S & 'x' AS JoinedS, IIf(ID > 0, S, Null) AS CondS FROM T", 6);
                SelectMeta(p, "nullAlone", type, "SELECT IIf(True, Null, Null) AS Unrec FROM T WHERE ID = 1", 1);
                SelectMeta(p, "nullAfter", type, "SELECT ID, CInt(1) AS A5, Null AS LitNull, IIf(True, Null, Null) AS Unrec, 0xFF AS BinLit FROM T WHERE ID = 1", 5);
                SelectMeta(p, "agg", type, "SELECT Count(*) AS CntAll, Count(N) AS CntN, Sum(N) AS SumN, Min(S) AS MinS, Max(N) AS MaxN FROM T", 5);
                SelectMeta(p, "grp", type, "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS MinS FROM T GROUP BY N", 4);
                SelectMeta(p, "dist", type, "SELECT DISTINCT N, S FROM T", 2);
                SelectMeta(p, "ijoin", type, "SELECT PA.ID AS PAID, CH.ID AS CHID, PA.V, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID", 4);
                SelectMeta(p, "ljoin", type, "SELECT PA.ID AS PAID, CH.ID AS CHID, PA.V, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID", 4);
                SelectMeta(p, "union", type, "SELECT S FROM T UNION SELECT V FROM PA", 1);
                SelectMeta(p, "unionAll", type, "SELECT ID FROM T UNION ALL SELECT ID FROM PA", 1);
            }

            p.Call("db", "Close").Release("db");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 6. Field.Properties inventory + Precision/Scale before & after Field.Value

    private static void FieldProperties(P p)
    {
        (string Label, string Sql, int Width)[] queries =
        [
            ("base", "SELECT ID, S AS Title, N, Mm FROM T", 4),
            ("comp", "SELECT ID + 1 AS NextId, Left(S, 3) AS LeftS, S & 'x' AS JoinedS FROM T", 3),
            ("agg", "SELECT Count(*) AS CntAll, Count(N) AS CntN, Sum(N) AS SumN, Min(S) AS MinS, Max(N) AS MaxN FROM T", 5),
            ("grp", "SELECT N, Count(*) AS C FROM T GROUP BY N", 2),
            ("ljoin", "SELECT PA.ID, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID", 2),
            ("union", "SELECT S FROM T UNION SELECT V FROM PA", 1),
            ("uAll", "SELECT ID FROM T UNION ALL SELECT ID FROM PA", 1),
        ];

        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);

            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            {
                // Full Properties inventory on each query shape (on readOnly, run Snapshot & ForwardOnly + Dynaset on base/agg)
                foreach (var (label, sql, width) in queries)
                {
                    if (readOnly && type == Dao.OpenDynaset && label is not ("base" or "agg"))
                        continue;

                    string rs = $"{label}{type}";
                    p.OpenRs(rs, "db", sql, type).Get(rs, "Type").GetBind("fs", rs, "Fields").Get("fs", "Count");
                    for (int i = 0; i < width; i++)
                    {
                        p.Item("f", "fs", A.I4(i)).Get("f", "Name")
                            .GetBind("ps", "f", "Properties").Get("ps", "Count")
                            .Each("ps", "pr", 40, b => b.Get("pr", "Name").Get("pr", "Type").Get("pr", "Value"))
                            .Item("absent", "ps", A.Str("DecimalPlaces")).Errors()
                            .Release("ps").Release("f");
                    }
                    p.Release("fs").Call(rs, "Close").Release(rs);
                }

                // Precision & Scale before vs after Field.Value on Count(*), Count(N), Sum(N)
                if (!readOnly)
                {
                    foreach (string agg in new[] { "Count(*)", "Count(N)", "Sum(N)" })
                    {
                        p.OpenRs("rs", "db", $"SELECT {agg} AS X FROM T", type)
                            .GetBind("fs", "rs", "Fields").Item("f", "fs", A.I4(0)).GetBind("ps", "f", "Properties");
                        ReadPrecScale(p);
                        p.Get("f", "Value");
                        ReadPrecScale(p);
                        p.Release("ps").Release("f").Release("fs").Call("rs", "Close").Release("rs");
                    }
                }
            }

            p.Call("db", "Close").Release("db");
        }

        static void ReadPrecScale(P p)
        {
            foreach (string name in new[] { "Precision", "Scale" })
                p.Item("pr", "ps", A.Str(name)).Get("pr", "Value").Release("pr");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 7. ACCDB calculated columns Field metadata & Properties inventory

    private static void FieldInfoCalculated(P p)
    {
        const string sql = "SELECT ID, A, S, C_long, C_double, C_div, C_text, C_bool, C_dec, C_iif FROM T ORDER BY ID";

        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);

            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            {
                string rs = "calc" + type;
                p.OpenRs(rs, "db", sql, type).GetBind("fs", rs, "Fields").Get("fs", "Count");
                for (int i = 0; i < 10; i++)
                {
                    p.Item("f", "fs", A.I4(i));
                    FieldMeta(p, "f");
                    p.Get("f", "Expression").Errors();
                    if (!readOnly && type == Dao.OpenDynaset && i is 1 or 6)
                    {
                        p.GetBind("ps", "f", "Properties").Get("ps", "Count")
                            .Each("ps", "pr", 40, b => b.Get("pr", "Name").Get("pr", "Type").Get("pr", "Value"))
                            .Release("ps");
                    }
                    p.Release("f");
                }
                p.Release("fs").Call(rs, "Close").Release(rs);
            }

            p.Call("db", "Close").Release("db");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void SelectMeta(P p, string name, int type, string sql, int width, params Arg[] options)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type, options)
            .GetBind("fs", rs, "Fields").Get("fs", "Count");
        for (int i = 0; i < width; i++)
        {
            p.Item("f", "fs", A.I4(i));
            FieldMeta(p, "f");
            p.Release("f");
        }
        p.Release("fs").Call(rs, "Close").Release(rs);
    }

    private static void FieldMeta(P p, string f) =>
        p.Get(f, "Name").Get(f, "Type").Get(f, "Size").Get(f, "Attributes")
            .Get(f, "DataUpdatable").Get(f, "SourceTable").Get(f, "SourceField")
            .Get(f, "Required").Get(f, "AllowZeroLength").Get(f, "DefaultValue");

    private static void InputPages(P p, string label) =>
        p.FilePages(label).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");
}
