using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 71 / <c>r-q77-lab-ready-gate</c> parity tests for Estonian (<c>1061</c>/<c>0x0425</c>), mixed-case
/// digraph contractions (<c>0x0406</c>, <c>0x0414</c>, <c>0x0405</c>, <c>0x040A</c>), Turkish uppercase diacritics
/// (<c>0x041F</c>), SQL <c>Replace</c> default compare, <c>DATETIME2</c> readback, and <c>GUID</c> <c>WHERE</c>
/// predicates (<c>ee68f07012.a1</c>, <c>c92cc58be8.a1</c>).
/// </summary>
public sealed class Wave71R77SqlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R77CollationsRelPath =
        @"evidence\r-q77-lab-ready-gate\estonian-1061-and-digraph-case-collations\r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json";

    private const string R77SqlGuidDt2RelPath =
        @"evidence\r-q77-lab-ready-gate\sql-replace-default-dt2-forms-and-guid-where\r-q77-lab-ready-gate.sql-replace-default-dt2-forms-and-guid-where.c92cc58be8.a1.json";

    [Theory]
    [InlineData(
        "pet1",
        LocaleTextKeys.EstonianId,
        new[]
        {
            "1:A", "27:a", "2:B", "28:b", "3:C", "29:c", "4:D", "30:d", "5:E", "31:e",
            "6:F", "32:f", "7:G", "33:g", "8:H", "34:h", "9:I", "35:i", "10:J", "36:j",
            "11:K", "37:k", "12:L", "38:l", "13:M", "39:m", "14:N", "40:n", "15:O", "41:o",
            "16:P", "42:p", "17:Q", "43:q", "18:R", "44:r", "19:S", "45:s", "62:š", "63:Š",
            "26:Z", "52:z", "64:ž", "65:Ž", "20:T", "46:t", "21:U", "47:u", "22:V", "48:v",
            "23:W", "49:w", "53:VBA", "54:õ", "55:Õ", "56:ä", "57:Ä", "58:ö", "59:Ö",
            "60:ü", "61:Ü", "24:X", "50:x", "25:Y", "51:y",
        },
        new[] { "S|19|S", "Z|26|Z", "T|20|T", "V|22|V", "W|23|W", "VBA|53|VBA", "X|24|X", "Y|25|Y", "õ|54|õ", "Õ|54|õ", "ä|56|ä", "ö|58|ö", "ü|60|ü", "š|62|š", "ž|64|ž" })]
    [InlineData(
        "pda1",
        LocaleTextKeys.DanishId,
        new[] { "1:aA", "2:ab", "3:az", "4:DataAccessPages", "5:Datb", "6:za", "7:aa", "8:Aa", "9:AA" },
        new[] { "aA|1|aA", "DataAccessPages|4|DataAccessPages", "aa|7|aa" })]
    [InlineData(
        "pnb1",
        LocaleTextKeys.NorwegianId,
        new[] { "1:aA", "2:ab", "3:az", "4:DataAccessPages", "5:Datb", "6:za", "7:aa", "8:Aa", "9:AA" },
        new[] { "aA|1|aA", "DataAccessPages|4|DataAccessPages" })]
    [InlineData(
        "pcs1",
        LocaleTextKeys.CzechId,
        new[] { "1:cH", "9:ci", "10:cz", "5:č", "11:h", "2:ch", "3:Ch", "4:CH", "12:i", "6:ř", "8:ý", "7:ž" },
        new[] { "cH|1|cH", "č|5|č", "ř|6|ř", "ž|7|ž", "ý|8|ý" })]
    [InlineData(
        "pes1",
        LocaleTextKeys.SpanishId,
        new[] { "1:cH", "9:ci", "10:cz", "2:ch", "3:Ch", "4:CH", "11:d", "5:lL", "12:lm", "13:lz", "6:ll", "7:Ll", "8:LL", "14:m" },
        new[] { "cH|1|cH", "lL|5|lL" })]
    [InlineData(
        "ptr1",
        LocaleTextKeys.TurkishId,
        new[] { "10:C", "1:Ç", "11:G", "2:Ğ", "7:ı", "9:I", "6:İ", "8:i", "12:O", "3:Ö", "13:S", "4:Ş", "14:U", "5:Ü" },
        new[] { "Ç|1|Ç", "Ğ|2|Ğ", "Ö|3|Ö", "Ş|4|Ş", "Ü|5|Ü", "İ|6|İ", "ı|7|ı" })]
    public void R_q77_collations_order_by_seek_and_btree_validation_match_ace16_ee68(
        string handleName,
        ushort expectedLcid,
        string[] expectedOrdered,
        string[] seekChecks)
    {
        // evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations/r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json
        // (II-04, R-SORT-3): verify ACE 16 retained snapshot (ORDER BY, IX_W Seek, BTree key verification) and clean synthesis.
        byte[] aceBytes = ReadHandle(R77CollationsRelPath, handleName);
        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceBytes, D);
        Assert.DoesNotContain(aceReport.Findings, static f => f.Severity == StructuralSeverity.Fault);
        using (var aceDb = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            Assert.Equal(expectedLcid, aceDb.SchemaSortOrder!.Value.Identifier);
            AssertOrderAndSeek(aceDb, expectedOrdered, seekChecks);
        }

        TextSortOrder sortOrder = new(expectedLcid, 0, 0);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort cp));
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2027, 1, 1).ToOADate());
        byte[] blank = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, sortOrder, cp, ts), D);
        using var db = new WritableSqlFixture(blank);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (Id LONG PRIMARY KEY, W TEXT(40))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_W ON T (W)", db).Succeeded);

        using (var aceRead = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            foreach (CapturedValue[] row in aceRead.ReadSelect("SELECT Id, W FROM T ORDER BY Id"))
            {
                string escaped = row[1].Text!.Replace("'", "''", StringComparison.Ordinal);
                ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO T (Id, W) VALUES ({row[0].Integer}, '{escaped}')", db);
                Assert.True(ins.Succeeded, ins.Failure?.ToString());
            }
        }

        AssertOrderAndSeek(db, expectedOrdered, seekChecks);
        NativeImageReport calcDbReport = NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D);
        Assert.DoesNotContain(calcDbReport.Findings, static f => f.Severity == StructuralSeverity.Fault);
    }

    [Fact]
    public void R_q77_replace_default_dt2_and_guid_where_match_ace16_c92c()
    {
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where/r-q77-lab-ready-gate.sql-replace-default-dt2-forms-and-guid-where.c92cc58be8.a1.json
        // (R-EXPR-1, R-SQL-1, R-FMT-2, calls 40..195).
        byte[] baseBytes = ReadHandle(R77SqlGuidDt2RelPath, "p0");
        using var db = new WritableSqlFixture(baseBytes, readOnly: true);

        // Calls 40..67: Replace defaults to 1 (text compare) and admits explicit 0/1/2.
        Assert.Equal("XbCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X') AS R3 FROM T1")[0][0].Text);
        Assert.Equal("bCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',2) AS R4 FROM T1")[0][0].Text);
        Assert.Equal("XbCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',1,-1) AS R5a FROM T1")[0][0].Text);
        Assert.Equal("XbCaBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',1,1) AS R5c1 FROM T1")[0][0].Text);
        Assert.Equal("AbCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',1,-1,0) AS R6_0 FROM T1")[0][0].Text);
        Assert.Equal("XbCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',1,-1,1) AS R6_1 FROM T1")[0][0].Text);
        Assert.Equal("XbCXBc", db.ReadSelect("SELECT Replace('AbCaBc','a','X',1,-1,2) AS R6_2 FROM T1")[0][0].Text);

        // Calls 68..103: InStr & StrComp keep compare=2 failing with 5 (0x800A0005).
        Assert.Equal("1", db.ReadSelect("SELECT InStr('AbCaBc','a') AS I2 FROM T1")[0][0].Integer);
        Assert.Equal("1", db.ReadSelect("SELECT InStr(1,'AbCaBc','a') AS I3 FROM T1")[0][0].Integer);
        Assert.Equal("4", db.ReadSelect("SELECT InStr(1,'AbCaBc','a',0) AS I4_0 FROM T1")[0][0].Integer);
        Assert.Equal("1", db.ReadSelect("SELECT InStr(1,'AbCaBc','a',1) AS I4_1 FROM T1")[0][0].Integer);
        AssertSelectOpenFails(db, "SELECT InStr(1,'AbCaBc','a',2) AS I4_2 FROM T1", 5);

        Assert.Equal("0", db.ReadSelect("SELECT StrComp('AbC','abc') AS S2 FROM T1")[0][0].Integer);
        Assert.Equal("-1", db.ReadSelect("SELECT StrComp('AbC','abc',0) AS S3_0 FROM T1")[0][0].Integer);
        Assert.Equal("0", db.ReadSelect("SELECT StrComp('AbC','abc',1) AS S3_1 FROM T1")[0][0].Integer);
        AssertSelectOpenFails(db, "SELECT StrComp('AbC','abc',2) AS S3_2 FROM T1", 5);

        // Calls 104..151: GUID WHERE comparisons (= and <>) across {guid {...}}, 'hello', '', '{1111...}', '1111...', '{guid {...}}'.
        Assert.Equal([1], ReadIds(db, "SELECT Id FROM TG WHERE R = {guid {11111111-2222-3333-4444-555555555555}} ORDER BY Id"));
        Assert.Equal([2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> {guid {11111111-2222-3333-4444-555555555555}} ORDER BY Id"));
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TG WHERE R = 'hello' ORDER BY Id"));
        Assert.Equal([1, 2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> 'hello' ORDER BY Id"));
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TG WHERE R = '' ORDER BY Id"));
        Assert.Equal([1, 2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> '' ORDER BY Id"));
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TG WHERE R = '{11111111-2222-3333-4444-555555555555}' ORDER BY Id"));
        Assert.Equal([2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> '{11111111-2222-3333-4444-555555555555}' ORDER BY Id"));
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TG WHERE R = '11111111-2222-3333-4444-555555555555' ORDER BY Id"));
        Assert.Equal([1, 2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> '11111111-2222-3333-4444-555555555555' ORDER BY Id"));
        Assert.Equal([], ReadIds(db, "SELECT Id FROM TG WHERE R = '{guid {11111111-2222-3333-4444-555555555555}}' ORDER BY Id"));
        Assert.Equal([1, 2, 3], ReadIds(db, "SELECT Id FROM TG WHERE R <> '{guid {11111111-2222-3333-4444-555555555555}}' ORDER BY Id"));

        // Unprobed GUID text shapes stay refused by name as NotModelled.FieldType.
        AssertSelectNotModelled(db, "SELECT Id FROM TG WHERE R = '(11111111-2222-3333-4444-555555555555)' ORDER BY Id", "NotModelled.FieldType");
        AssertSelectNotModelled(db, "SELECT Id FROM TG WHERE R = '11111111222233334444555555555555' ORDER BY Id", "NotModelled.FieldType");

        // Calls 152..180: PARAMETERS R Text(50) shadowing and TG.R = R.
        Assert.Equal([], ReadParamIds(db, "PARAMETERS R Text(50); SELECT Id, TG.R AS ColR, R AS ParamR FROM TG WHERE TG.R = R ORDER BY Id", "{11111111-2222-3333-4444-555555555555}"));
        Assert.Equal([], ReadParamIds(db, "PARAMETERS R Text(50); SELECT Id, TG.R AS ColR, R AS ParamR FROM TG WHERE TG.R = R ORDER BY Id", "hello"));
        Assert.Equal([], ReadParamIds(db, "PARAMETERS R Text(50); SELECT Id FROM TG WHERE TG.R = R ORDER BY Id", "{guid {11111111-2222-3333-4444-555555555555}}"));
        Assert.Equal([1, 2, 3, 4], ReadParamIds(db, "PARAMETERS R Text(50); SELECT Id, R FROM TG WHERE R = '{11111111-2222-3333-4444-555555555555}' ORDER BY Id", "{11111111-2222-3333-4444-555555555555}"));
        AssertSelectNotModelled(db, "SELECT Id FROM TG WHERE TG.R = UndeclaredP ORDER BY Id", "NotModelled.FieldType");
        AssertParamSelectNotModelled(db, "PARAMETERS R Text(50); SELECT Id FROM TG WHERE TG.R = R ORDER BY Id", "11111111222233334444555555555555", "NotModelled.FieldType");

        // Calls 186..195: DATETIME2 DAO/SQL readback from p1 (after-dt2-dao-close).
        byte[] dt2Bytes = ReadHandle(R77SqlGuidDt2RelPath, "p1");
        using var dt2Db = new WritableSqlFixture(dt2Bytes, readOnly: true);
        Assert.Equal(
            [
                "1:06/01/2026 08:09:10.0000000",
                "2:06/02/2026 00:00:00.0000000",
                "3:01/01/0001 00:00:00.0000000",
                "4:12/31/9999 23:59:59.9999999",
                "5:03/05/2026 13:45:01.0000000",
                "6:03/05/2026 00:00:00.0000000",
                "7:NULL",
            ],
            ReadDt2Rows(dt2Db));
    }

    private static void AssertOrderAndSeek(WritableSqlFixture db, string[] expectedOrdered, string[] seekChecks)
    {
        List<CapturedValue[]> ordered = db.ReadSelect("SELECT Id, W FROM T ORDER BY W, Id");
        Assert.Equal<string>(expectedOrdered, [.. ordered.Select(r => $"{r[0].Integer}:{r[1].Text}")]);

        TableDefinition tDef = db.Table("T")!;
        using TableCursor? cursor = db.OpenCursor(tDef, out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(IndexRefusal.None, cursor!.SetIndex("IX_W"));

        foreach (string spec in seekChecks)
        {
            string[] parts = spec.Split('|');
            string arg = parts[0];
            long expectedId = long.Parse(parts[1]);
            string expectedW = parts[2];

            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(arg.AsMemory()))], out bool found));
            Assert.True(found, $"Seek('=' '{arg}') failed");
            Assert.Equal(expectedId, cursor.Read("Id").Value!.Integer);
            Assert.Equal(expectedW, cursor.Read("W").Value!.Text);
        }
    }

    private static List<int> ReadIds(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        Assert.Null(sf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var ids = new List<int>();
        if (cur!.MoveFirst() == MoveOutcome.Moved)
        {
            do
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                ids.Add((int)v.Int64);
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
        }
        return ids;
    }

    private static unsafe List<int> ReadParamIds(WritableSqlFixture db, string sql, string paramValue)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        Assert.Null(sf);
        nint bstr = Bstrs.FromUnits(paramValue.Length, paramValue, static (dest, src) => src.AsSpan().CopyTo(dest));
        try
        {
            var pv = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [pv], out SqlFailure? of);
            Assert.Null(of);
            var ids = new List<int>();
            if (cur!.MoveFirst() == MoveOutcome.Moved)
            {
                do
                {
                    Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                    ids.Add((int)v.Int64);
                }
                while (cur.MoveNext() == MoveOutcome.Moved);
            }
            return ids;
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    private static void AssertSelectOpenFails(WritableSqlFixture db, string sql, int expectedAceNumber)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        Assert.Null(sf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.Equal(expectedAceNumber, of!.Number);
    }

    private static void AssertSelectNotModelled(WritableSqlFixture db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        if (sf is not null)
        {
            Assert.Equal(expectedNotModelled, sf.NotModelled);
            return;
        }
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.Equal(expectedNotModelled, of!.NotModelled);
    }

    private static unsafe void AssertParamSelectNotModelled(WritableSqlFixture db, string sql, string paramValue, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        Assert.Null(sf);
        nint bstr = Bstrs.FromUnits(paramValue.Length, paramValue, static (dest, src) => src.AsSpan().CopyTo(dest));
        try
        {
            var pv = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [pv], out SqlFailure? of);
            Assert.Null(cur);
            Assert.NotNull(of);
            Assert.Equal(expectedNotModelled, of!.NotModelled);
        }
        finally
        {
            Bstrs.Free(bstr);
        }
    }

    private static unsafe string[] ReadDt2Rows(WritableSqlFixture db)
    {
        using BoundSelect? plan = BoundSelect.Prepare("SELECT Id, D FROM TDT2 ORDER BY Id", db, out SqlFailure? sf);
        Assert.Null(sf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var actual = new List<string>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant idVal, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant dVal, out SqlFailure? rf1), rf1?.ToString());
            string formatted;
            if ((VarType)dVal.Vt == VarType.Null)
            {
                formatted = "NULL";
            }
            else
            {
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), dVal.Vt);
                (int lower, int count)[] shape = SafeArrays.Shape(dVal.Pointer);
                Assert.Single(shape);
                Assert.Equal(ExtendedDateTimeCodec.PayloadBytes, shape[0].count);
                ReadOnlySpan<byte> payload = new(SafeArrays.ElementPointer(dVal.Pointer, shape[0].lower), ExtendedDateTimeCodec.PayloadBytes);
                Assert.True(ExtendedDateTimeCodec.TryDecode(payload, out ExtendedDateTimeValue dt2));
                formatted = dt2.FormatDao();
            }
            actual.Add($"{idVal.Int64}:{formatted}");
        }
        Assert.Null(cur.FetchFailure);
        return [.. actual];
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }
}
