namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1 ADO-CURSOR. Vary when the first count is demanded, the
/// route into a query and whether the provider encounters an error downstream.</summary>
public sealed partial class RQ122AdoRecordCount
{
    private static IEnumerable<Probe> Discriminators()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string matrix = "r-q118-r109-matrix-" + format;
            yield return Read("late-" + format, matrix, false,
                "Hold a field across the first RecordCount, after moving to a later row. Compare the recorded position, value and next step.", Late);
            yield return Read("outer-readonly-" + format, matrix, true,
                "Mode=Read. Vary preserved side, UNION duplicate removal and four cursor requests over the same two tables.", OuterReadOnly);
            yield return Read("deferred-trc-" + format, "r-q122-ado-fixtures-trc-" + format, true,
                "Mode=Read, identical five-key inputs. Force a zero divisor on ID 3 using an expression. Count just before or after reaching that row.", TrcError);
            string saved = format == "accdb" ? "r-ado-1b-main" : "r-ado-1b-mdb";
            foreach (bool readOnly in new[] { false, true })
            {
                string suffix = (readOnly ? "read-" : "default-") + format;
                yield return Read("commands-" + suffix, saved, readOnly,
                    "Compare QAll with its SQL on Recordset.Open and Execute, both directly and through Command. Vary cursor location.", Commands);
                yield return Read("binary-" + suffix, "r-oledb-odbc-v2-" + format, readOnly,
                    "Compare Binary and Long Binary on server and client static, direct Execute and Command routes. Read Field.Type without its value.", Binary);
            }
        }
        yield return Read("late-nm-accdb", Nm, false,
            "Read RecordCount for the first time on row 101 of an ordered computation, and on row three of a DISTINCT keyset.", LateNm);
        yield return Read("optimistic-accdb", "r-q118-r109-matrix-accdb", false,
            "Contrast client optimistic joins with server dynamic optimistic plain, filtered and computed projections.", Optimistic);

        foreach (Cursor profile in new[] { Keyset, Static })
        {
            yield return Read("deferred-" + profile.Name + "-accdb", Nm, false,
                "Bad.id=3 divides by zero. Compare first counting at open, on row two and only after the next move. Read the held field and connection errors.",
                p => Deferred(p, profile));
            yield return Read("deferred-read-" + profile.Name + "-accdb", Nm, true,
                "Repeat the Bad division-by-zero matrix with Mode=Read.", p => Deferred(p, profile));
        }
        yield return Read("deferred-bookmark-accdb", Nm, false,
            "Wave 50. Read RecordCount and Bookmark on row two, before the next row raises a WHERE error. Compare no count or bookmark.", DeferredBookmark);
        yield return Read("bookmark-first-accdb", Nm, false,
            "Wave 50. Read Bookmark only, or read it on either side of RecordCount, before moving from row two.", BookmarkFirst);
        yield return Read("kept-errors-accdb", Nm, false,
            "After a failed MoveNext, leave Connection.Errors uncleared until after RecordCount. Compare reading Errors before counting with no read.", KeptErrors);
        yield return Read("error-profiles-accdb", Nm, false,
            "Compare negotiated cursor types, locks and bookmark support before and after counting past a bad WHERE row.", ErrorProfiles);
        yield return Read("forward-error-accdb", Nm, false,
            "Forward-only control. Read count at open, before the bad WHERE row and immediately after an attempted move to it. Inspect the held field and errors.", ForwardError);
        foreach (bool computed in new[] { false, true })
        {
            string projection = computed ? "computed" : "bare";
            yield return Read("forward-" + projection + "-accdb", Nm, false,
                "Forward-only after a WHERE error. Vary the bad row and count reads. Compare consecutive moves with reading EOF, held Value or both between them.",
                p => ForwardMoves(p, computed));
        }
        foreach (Cursor profile in new[] { Keyset, Static })
        {
            yield return Read("ordinal-" + profile.Name + "-accdb", Nm, false,
                "Shift a single zero divisor between Bad IDs 2, 3 and 4 and Nm keys 101, 255 and 256. Read Bookmark immediately before the failing row, with and without RecordCount.",
                p => Ordinals(p, profile));
            yield return Read("backward-" + profile.Name + "-accdb", Nm, false,
                "Count before or after a failed MoveNext. Walk both ways across the omitted Bad row, then return to the start.",
                p => Backward(p, profile));
        }
    }

    private static void ForwardError(P p)
    {
        const string rs = "forward";
        Start(p, Forward, rs, "SELECT id FROM Bad WHERE 1 / z > 0");
        Hold(p, rs);
        for (int i = 0; i < 4; i++)
        {
            if (i > 0)
                p.Call(rs, "MoveNext");
            p.Get(rs, "RecordCount");
            Errors(p);
            p.Get(rs, "EOF").Get("field", "Value");
        }
        CloseHeld(p, rs);
    }

    private static void ForwardMoves(P p, bool computed)
    {
        string column = computed ? "id + 1 AS NextID" : "id";
        foreach (int bad in new[] { 2, 3, 4 })
        {
            string filter = bad == 3 ? "1 / z > 0" : $"1 / (id - {bad}) <> 0";
            foreach (bool count in new[] { false, true })
            {
                foreach (string read in new[] { "direct", "eof", "field", "both" })
                {
                    string rs = read + (count ? "Count" : "Only") + bad;
                    Start(p, Forward, rs, $"SELECT {column} FROM Bad WHERE {filter}");
                    Hold(p, rs);
                    for (int i = 1; i < bad; i++)
                    {
                        if (i > 1)
                            p.Call(rs, "MoveNext");
                        if (count)
                            p.Get(rs, "RecordCount");
                        p.Get("field", "Value");
                    }
                    p.Call(rs, "MoveNext");
                    if (count)
                        p.Get(rs, "RecordCount");
                    if (read is "eof" or "both")
                        p.Get(rs, "EOF");
                    if (read is "field" or "both")
                        p.Get("field", "Value");
                    p.Call(rs, "MoveNext").Get(rs, "EOF").Get("field", "Value");
                    CloseHeld(p, rs);
                }
            }
        }
    }

    private static void Ordinals(P p, Cursor profile)
    {
        foreach (int bad in new[] { 2, 3, 4, 101, 255, 256 })
        {
            string sql = bad < 10
                ? $"SELECT id FROM Bad WHERE 1 / (id - {bad}) <> 0"
                : $"SELECT n FROM Nm WHERE 1 / (n - {bad}) <> 0";
            foreach (bool count in new[] { false, true })
            {
                string rs = (count ? "count" : "only") + bad;
                Start(p, profile, rs, sql);
                Hold(p, rs);
                if (bad == 3)
                    p.Call(rs, "MoveNext");
                else if (bad > 3)
                    p.Call(rs, "Move", A.I4(bad - 2));
                p.Get("field", "Value").Get(rs, "Bookmark");
                if (count)
                    p.Get(rs, "RecordCount").Get(rs, "Bookmark");
                Errors(p);
                p.Call(rs, "MoveNext");
                Errors(p);
                p.Get(rs, "AbsolutePosition").Get(rs, "EOF");
                if (bad != 256 || !count)
                    p.Get("field", "Value");
                if (!count)
                {
                    p.Call(rs, "MoveNext");
                    Errors(p);
                    p.Get(rs, "AbsolutePosition").Get(rs, "EOF");
                    if (bad != 256)
                        p.Get("field", "Value");
                }
                CloseHeld(p, rs);
            }
        }
    }

    private static void Backward(P p, Cursor profile)
    {
        foreach (string rs in new[] { "before", "after" })
        {
            Start(p, profile, rs, "SELECT id FROM Bad WHERE 1 / z > 0");
            Hold(p, rs);
            p.Call(rs, "MoveNext").Get("field", "Value").Get(rs, "Bookmark");
            if (rs == "after")
                p.Call(rs, "MoveNext");
            p.Get(rs, "RecordCount");
            Errors(p);
            Position(p, rs);
            foreach (string move in new[] { "MovePrevious", "MoveNext", "MoveNext", "MovePrevious", "MoveLast", "MovePrevious", "MoveFirst" })
            {
                p.Call(rs, move);
                Position(p, rs);
                p.Get(rs, "Bookmark").Get(rs, "RecordCount");
            }
            CloseHeld(p, rs);
        }
    }

    private static void Late(P p)
    {
        foreach (Cursor profile in new[] { Keyset, Static, Client })
        {
            Later(p, profile, "Plain", "SELECT ID FROM T ORDER BY ID");
            Later(p, profile, "Computed", "SELECT ID + 1 AS X FROM T ORDER BY ID");
            Later(p, profile, "Distinct", "SELECT DISTINCT Tag FROM T ORDER BY Tag");
            Later(p, profile, "Union", "SELECT ID FROM T UNION ALL SELECT ID FROM T ORDER BY ID");
        }
    }

    private static void LateNm(P p)
    {
        Later(p, Keyset, "Computed", Computed, steps: 100);
        Later(p, Keyset, "Distinct", "SELECT DISTINCT n Mod 7 AS k FROM Nm", steps: 2);
        Later(p, Static, "Computed", Computed, steps: 100);
        Later(p, Client, "Computed", Computed, steps: 100);
    }

    private static void Later(P p, Cursor profile, string label, string sql, int steps = 1)
    {
        string rs = profile.Name + label;
        Start(p, profile, rs, sql);
        Hold(p, rs);
        if (steps == 1)
            p.Call(rs, "MoveNext");
        else
            p.Call(rs, "Move", A.I4(steps));
        Position(p, rs);
        p.Get(rs, "RecordCount");
        Position(p, rs);
        p.Call(rs, "MoveNext");
        Position(p, rs);
        p.Get(rs, "RecordCount");
        CloseHeld(p, rs);
    }

    private static void Deferred(P p, Cursor profile)
    {
        const string plain = @"SELECT id FROM Bad WHERE (10 \ z) > 0";
        const string computed = @"SELECT id + 1 AS NextID FROM Bad WHERE (10 \ z) > 0";
        DeferredRead(p, profile, "plain", plain, firstCount: 1);
        DeferredRead(p, profile, "start", computed, firstCount: 0);
        DeferredRead(p, profile, "later", computed, firstCount: 1);
        DeferredRead(p, profile, "after", computed, firstCount: 2);
    }

    private static void TrcError(P p)
    {
        const string sql = @"SELECT ID + 1 AS NextID FROM TRc WHERE (10 \ (3-ID)) <> 0";
        foreach (Cursor profile in new[] { Keyset, Static })
        {
            DeferredRead(p, profile, profile.Name + "Before", sql, firstCount: 1);
            DeferredRead(p, profile, profile.Name + "After", sql, firstCount: 2);
        }
    }

    private static void DeferredRead(P p, Cursor profile, string rs, string sql, int firstCount)
    {
        Start(p, profile, rs, sql);
        Hold(p, rs);
        for (int i = 0; i < 4; i++)
        {
            if (i != 0)
            {
                p.Call(rs, "MoveNext");
                Errors(p);
            }
            Position(p, rs);
            if (i >= firstCount)
            {
                p.Get(rs, "RecordCount");
                Errors(p);
                Position(p, rs);
            }
        }
        CloseHeld(p, rs);
    }

    private static void DeferredBookmark(P p)
    {
        foreach (string rs in new[] { "control", "count", "bookmark" })
        {
            Start(p, Static, rs, "SELECT id FROM Bad WHERE 1 / z > 0");
            Hold(p, rs);
            p.Get(rs, "EOF").Get("field", "Value").Call(rs, "MoveNext").Get(rs, "EOF").Get("field", "Value");
            if (rs != "control")
            {
                p.Get(rs, "RecordCount");
                Errors(p);
            }
            if (rs == "bookmark")
            {
                p.Get(rs, "Bookmark");
                Errors(p);
            }
            p.Get("field", "Value").Call(rs, "MoveNext");
            Errors(p);
            Position(p, rs);
            p.Call(rs, "MoveNext");
            Errors(p);
            Position(p, rs);
            CloseHeld(p, rs);
        }
    }

    private static void BookmarkFirst(P p)
    {
        foreach (string rs in new[] { "only", "around" })
        {
            Start(p, Static, rs, "SELECT id FROM Bad WHERE 1 / z > 0");
            Hold(p, rs);
            p.Get(rs, "EOF").Get("field", "Value").Call(rs, "MoveNext").Get(rs, "EOF").Get("field", "Value")
                .Get(rs, "Bookmark");
            Errors(p);
            if (rs == "around")
            {
                p.Get(rs, "RecordCount").Get(rs, "Bookmark");
                Errors(p);
            }
            p.Get("field", "Value").Call(rs, "MoveNext");
            Errors(p);
            Position(p, rs);
            p.Call(rs, "MoveNext");
            Errors(p);
            Position(p, rs);
            CloseHeld(p, rs);
        }
    }

    private static void KeptErrors(P p)
    {
        const string sql = @"SELECT id + 1 AS NextID FROM Bad WHERE (10 \ z) > 0";
        foreach (Cursor profile in new[] { Keyset, Static })
        {
            foreach (bool inspect in new[] { false, true })
            {
                string rs = profile.Name + (inspect ? "Inspect" : "Direct");
                Start(p, profile, rs, sql);
                Hold(p, rs);
                p.Call(rs, "MoveNext");
                Position(p, rs);
                p.Call(rs, "MoveNext");
                if (inspect)
                    Errors(p, clear: false);
                p.Get(rs, "RecordCount");
                Errors(p);
                Position(p, rs);
                p.Call(rs, "MoveNext");
                Errors(p);
                Position(p, rs);
                CloseHeld(p, rs);
            }
        }
    }

    private static void ErrorProfiles(P p)
    {
        foreach (Cursor profile in new[] { Keyset, Static })
        {
            foreach ((string label, string sql) in new[]
            {
                ("Scalar", "SELECT id FROM Bad WHERE 1 / z > 0"),
                ("Computed", @"SELECT id + 1 AS NextID FROM Bad WHERE (10 \ z) > 0"),
            })
            {
                string rs = profile.Name + label;
                Start(p, profile, rs, sql);
                Profile();
                p.Call(rs, "MoveNext").Get(rs, "RecordCount");
                Profile();
                p.Call(rs, "MoveNext").Get(rs, "AbsolutePosition").Call(rs, "Close").Release(rs);

                void Profile() => p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
                    .Call(rs, "Supports", A.I4(0x2000));
            }
        }
    }

    private static void Hold(P p, string rs) =>
        p.GetBind("fields", rs, "Fields").Item("field", "fields", A.I4(0));

    private static void Position(P p, string rs) =>
        p.Get("field", "Value").Get(rs, "AbsolutePosition").Get(rs, "BOF").Get(rs, "EOF");

    private static void CloseHeld(P p, string rs) =>
        p.Release("field").Release("fields").Call(rs, "Close").Release(rs);

    private static void Errors(P p, bool clear = true)
    {
        p.GetBind("errors", "cn", "Errors")
            .Each("errors", "e", 8, b => b.Get("e", "Number").Get("e", "Description").Get("e", "Source")
                .Get("e", "SQLState").Get("e", "NativeError"));
        if (clear)
            p.Call("errors", "Clear");
        p.Release("errors");
    }

    private static void OuterReadOnly(P p)
    {
        const string arm = "SELECT ID FROM T";
        foreach (Cursor profile in Profiles)
        {
            Joins(p, profile);
            Open(p, profile, "Union", arm + " UNION " + arm);
            Open(p, profile, "UnionAll", arm + " UNION ALL " + arm);
            Open(p, profile, "AllOrder", arm + " UNION ALL " + arm + " ORDER BY ID");
        }
    }

    private static void Joins(P p, Cursor profile)
    {
        const string select = "SELECT T.ID, T2.W FROM T ";
        const string on = " JOIN T2 ON T.ID = T2.FK";
        Open(p, profile, "Inner", select + "INNER" + on);
        Open(p, profile, "Left", select + "LEFT" + on);
        Open(p, profile, "Right", select + "RIGHT" + on);
        Open(p, profile, "LeftOrder", select + "LEFT" + on + " ORDER BY T.ID");
        Open(p, profile, "RightOrder", select + "RIGHT" + on + " ORDER BY T2.ID");
    }

    private static void Optimistic(P p)
    {
        Joins(p, ClientEdit);
        foreach (Cursor profile in new[] { DynamicEdit, ClientEdit })
        {
            Open(p, profile, "Plain", "SELECT ID, V FROM T");
            Open(p, profile, "Ordered", "SELECT ID, V FROM T ORDER BY ID");
            Open(p, profile, "Where", "SELECT ID, V FROM T WHERE ID > 1");
            Open(p, profile, "Computed", "SELECT ID + 1 AS X FROM T");
            Open(p, profile, "Both", "SELECT ID + 1 AS X FROM T WHERE ID > 1");
        }
    }

    private static void Commands(P p)
    {
        const string text = "SELECT ID, Code, L, S FROM T ORDER BY ID";
        foreach ((string name, string source, int option) in new[] { ("Text", text, 1), ("Saved", "QAll", 4) })
        {
            foreach (Cursor profile in Profiles)
            {
                Open(p, profile, name, source, option);
                Command(p, source, option, profile, profile.Name + "Cmd" + name);
            }
        }
        foreach (string location in new[] { "server", "client" })
        {
            if (location == "client")
                p.Put("cn", "CursorLocation", A.I4(3));
            Run(p, location + "TextExec", text);
            Run(p, location + "SavedExec", "QAll", 4);
            RunCommand(p, location + "TextCmdExec", text, 1);
            RunCommand(p, location + "SavedCmdExec", "QAll", 4);
        }
    }

    private static void Binary(P p)
    {
        foreach (string location in new[] { "server", "client" })
        {
            Cursor profile = location == "server" ? Static : Client;
            foreach (string column in new[] { "Bin", "B" })
            {
                string sql = $"SELECT ID, {column} FROM Items ORDER BY ID";
                string rs = location + column;
                Start(p, profile, rs, sql);
                Observe(p, rs, binary: true);
                Command(p, sql, 1, profile, rs + "Command", binary: true);
            }
        }
        foreach (string location in new[] { "server", "client" })
        {
            if (location == "client")
                p.Put("cn", "CursorLocation", A.I4(3));
            foreach (string column in new[] { "Bin", "B" })
            {
                string sql = $"SELECT ID, {column} FROM Items ORDER BY ID";
                Run(p, location + column + "Exec", sql, binary: true);
                RunCommand(p, location + column + "CmdExec", sql, 1, binary: true);
            }
        }
    }

    private static void RunCommand(P p, string rs, string source, int commandType, bool binary = false)
    {
        StartCommand(p, source, commandType);
        p.CallBind(rs, "cmd", "Execute");
        Observe(p, rs, binary: binary);
        p.Release("cmd");
    }
}
