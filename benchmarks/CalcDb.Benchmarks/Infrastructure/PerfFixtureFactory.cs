using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Infrastructure;

/// <summary>
/// Deterministically generates and caches immutable ACE-authored ACCDB fixtures under
/// %LOCALAPPDATA%\CalcDb\benchmark-fixtures so ACE and CalcDb always run against byte-identical inputs.
/// </summary>
public static class PerfFixtureFactory
{
    private const string RecipeVersion = "calcdb-bench-v1";
    private const string DbLocale = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CalcDb",
        "benchmark-fixtures");

    public static string GetRelationalFixture(int n) =>
        EnsureFixture($"relational-n{n}", db => BuildRelational(db, n));

    public static string GetDaoOpsFixture(int n) =>
        EnsureFixture($"dao-ops-n{n}", db => BuildDaoOps(db, n));

    public static string GetTransactionFixture(int pages) =>
        EnsureFixture($"txn-p{pages}", db => BuildTransaction(db, pages));

    public static string GetForeignKeyFixture(int n) =>
        EnsureFixture($"fk-n{n}", db => BuildForeignKey(db, n, cascadeMode: false));

    public static string GetCascadeFixture(int n) =>
        EnsureFixture($"cascade-n{n}", db => BuildForeignKey(db, n, cascadeMode: true));

    public static string GetLongValueFixture(int sizeBytes) =>
        EnsureFixture($"lval-b{sizeBytes}", db => BuildLongValue(db, sizeBytes));

    public static string GetCatalogFixture(int objects) =>
        EnsureFixture($"catalog-c{objects}", db => BuildCatalog(db, objects));

    public static string GetExprAliasFixture() =>
        EnsureFixture("expr-alias", BuildExprAlias);

    public static string GetWideFixture(int n) =>
        EnsureFixture($"wide-n{n}", db => BuildWide(db, n));

    public static string GetPreparedQueryFixture(int categories, int rowsPerCategory) =>
        EnsureFixture($"qdf-c{categories}-r{rowsPerCategory}", db => BuildPreparedQuery(db, categories, rowsPerCategory));

    public static string GetLargeJoinFixture(int n) =>
        EnsureFixture($"largejoin-n{n}", db => BuildLargeJoin(db, n));

    public static void EnsureAllDefaultFixtures()
    {
        foreach (int n in new[] { 500, 2000 })
        {
            _ = GetRelationalFixture(n);
            _ = GetDaoOpsFixture(n);
            _ = GetForeignKeyFixture(n);
            _ = GetCascadeFixture(n);
        }
        foreach (int p in new[] { 128, 512 })
        {
            _ = GetTransactionFixture(p);
        }
        foreach (int b in new[] { 65536, 262144 })
        {
            _ = GetLongValueFixture(b);
        }
        foreach (int c in new[] { 50, 200 })
        {
            _ = GetCatalogFixture(c);
        }
        _ = GetExprAliasFixture();
        foreach (int n in new[] { 500, 1000, 4000 })
        {
            _ = GetWideFixture(n);
        }
        _ = GetPreparedQueryFixture(200, 10);
        foreach (int n in new[] { 2000, 5000 })
        {
            _ = GetLargeJoinFixture(n);
        }
    }

    private static string EnsureFixture(string name, Action<Pia.Database> populate)
    {
        string key = $"{RecipeVersion}-{name}";
        string dir = Path.Combine(CacheRoot, key);
        string finalPath = Path.Combine(dir, "fixture.accdb");
        string manifestPath = Path.Combine(dir, "manifest.json");
        if (File.Exists(finalPath) && File.Exists(manifestPath))
        {
            return finalPath;
        }

        Directory.CreateDirectory(CacheRoot);
        string stagingDir = Path.Combine(CacheRoot, $".staging-{key}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        string stagingDb = Path.Combine(stagingDir, "fixture.accdb");

        try
        {
            BuildWithAceOnSta(stagingDb, populate);
            string sha256 = Sha256File(stagingDb);
            long length = new FileInfo(stagingDb).Length;

            Directory.CreateDirectory(dir);
            if (!File.Exists(finalPath))
            {
                File.Move(stagingDb, finalPath, overwrite: false);
                string manifestJson = JsonSerializer.Serialize(
                    new { recipe = key, sha256, length, createdUtc = DateTime.UtcNow.ToString("O") },
                    IndentedJson);
                File.WriteAllText(manifestPath, manifestJson);
            }
            return finalPath;
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            return finalPath;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort staging cleanup.
            }
        }
    }

    private static void BuildWithAceOnSta(string path, Action<Pia.Database> populate)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            BuildWithAceCore(path, populate);
            return;
        }
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                BuildWithAceCore(path, populate);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException($"Failed to build ACE fixture '{path}'.", failure);
        }
    }

    private static void BuildWithAceCore(string path, Action<Pia.Database> populate)
    {
        Pia._DBEngine? engine = null;
        Pia.Workspaces? workspaces = null;
        Pia.Workspace? ws = null;
        Pia.Database? db = null;
        try
        {
            engine = DaoEngineFactory.Create(EngineKind.Ace, out _);
            workspaces = engine.Workspaces;
            ws = workspaces[0];
            db = ws.CreateDatabase(path, DbLocale, DbVersion120);
            ws.BeginTrans();
            try
            {
                populate(db);
                ws.CommitTrans(0);
            }
            catch
            {
                try { ws.Rollback(); } catch { }
                throw;
            }
        }
        finally
        {
            DaoRelease.CloseAndReleaseDatabase(ref db);
            DaoRelease.Release(ref ws);
            DaoRelease.Release(ref workspaces);
            DaoRelease.Release(ref engine);
        }
    }

    private static void BuildRelational(Pia.Database db, int n)
    {
        db.Execute("CREATE TABLE L (Id LONG CONSTRAINT PK_L PRIMARY KEY, K LONG, V LONG, Txt TEXT(200))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE R (Id LONG CONSTRAINT PK_R PRIMARY KEY, K LONG, V LONG, Txt TEXT(200))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE Miss (Id LONG CONSTRAINT PK_Miss PRIMARY KEY, V LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE H (Id LONG, K LONG, V LONG, S TEXT(120), Pat TEXT(16))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE TL (Id LONG CONSTRAINT PK_TL PRIMARY KEY, Txt TEXT(200))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE TR (Id LONG CONSTRAINT PK_TR PRIMARY KEY, Txt TEXT(200))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_TL_Txt ON TL (Txt)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_TR_Txt ON TR (Txt)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE J1 (Id LONG CONSTRAINT PK_J1 PRIMARY KEY, K LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE J2 (Id LONG CONSTRAINT PK_J2 PRIMARY KEY, K LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE J3 (Id LONG CONSTRAINT PK_J3 PRIMARY KEY, K LONG)", Pia.RecordsetOptionEnum.dbFailOnError);

        string padA160 = new('a', 160);
        string padB160 = new('b', 160);
        string padA80 = new('a', 80);

        PopulateTable(db, "L", ["Id", "K", "V", "Txt"], n, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = n + 1 - i;
            f[2].Value = i % 97;
            f[3].Value = padA160 + i.ToString("D8");
        });
        PopulateTable(db, "R", ["Id", "K", "V", "Txt"], n, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = n + 1 - i;
            f[2].Value = i % 97;
            f[3].Value = padB160 + i.ToString("D8");
        });
        PopulateTable(db, "Miss", ["Id", "V"], n, (f, i) =>
        {
            f[0].Value = n + i;
            f[1].Value = i % 97;
        });
        PopulateTable(db, "H", ["Id", "K", "V", "S", "Pat"], n, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = n + 1 - i;
            f[2].Value = i % 97;
            f[3].Value = padA80 + i.ToString("D8");
            f[4].Value = (i % 5) switch
            {
                0 => "a*0",
                1 => "a*1",
                2 => "a*2",
                3 => "a*3",
                _ => "a*7",
            };
        });

        int half = Math.Max(100, n / 4);
        PopulateTable(db, "TL", ["Id", "Txt"], half, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = padA160 + i.ToString("D8");
        });
        PopulateTable(db, "TR", ["Id", "Txt"], half, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = padB160 + i.ToString("D8");
        });

        int m = Math.Max(25, n / 20);
        PopulateTable(db, "J1", ["Id", "K"], m, (f, i) => { f[0].Value = i; f[1].Value = 1; });
        PopulateTable(db, "J2", ["Id", "K"], m, (f, i) => { f[0].Value = i; f[1].Value = 1; });
        PopulateTable(db, "J3", ["Id", "K"], m, (f, i) => { f[0].Value = i; f[1].Value = 1; });
    }

    private static void BuildDaoOps(Pia.Database db, int n)
    {
        db.Execute("CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, D LONG, Flag LONG, S TEXT(160))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_T_D ON T (D)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE AddT (Id LONG CONSTRAINT PK_AddT PRIMARY KEY, V LONG, D LONG, Flag LONG, S TEXT(160))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_AddT_D ON AddT (D)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE DelT (Id LONG CONSTRAINT PK_DelT PRIMARY KEY, V LONG, D LONG, Flag LONG, S TEXT(160))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_DelT_D ON DelT (D)", Pia.RecordsetOptionEnum.dbFailOnError);

        string padX = new('x', 112);
        void Fill(Pia.Field[] f, int i)
        {
            f[0].Value = i;
            f[1].Value = i % 97;
            f[2].Value = 1;
            f[3].Value = i % 2;
            f[4].Value = padX + i.ToString("D8");
        }

        PopulateTable(db, "T", ["Id", "V", "D", "Flag", "S"], n, Fill);
        PopulateTable(db, "DelT", ["Id", "V", "D", "Flag", "S"], n, Fill);
    }

    private static void BuildTransaction(Pia.Database db, int pages)
    {
        db.Execute("CREATE TABLE Wide (Id LONG CONSTRAINT PK_Wide PRIMARY KEY, Marker LONG, P1 TEXT(240), P2 TEXT(240), P3 TEXT(240), P4 TEXT(240), P5 TEXT(240))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE WideDst (Id LONG CONSTRAINT PK_WideDst PRIMARY KEY, Marker LONG, P1 TEXT(240), P2 TEXT(240), P3 TEXT(240), P4 TEXT(240), P5 TEXT(240))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(120))", Pia.RecordsetOptionEnum.dbFailOnError);

        // Noncompressible BMP characters (2 bytes/char in Jet4/ACE) -> 5 * 240 * 2 = 2400 bytes/row -> 1 row per 4KB page.
        string p1 = new('\u4E00', 240);
        string p2 = new('\u4E01', 240);
        string p3 = new('\u4E02', 240);
        string p4 = new('\u4E03', 240);
        string p5 = new('\u4E04', 240);

        PopulateTable(db, "Wide", ["Id", "Marker", "P1", "P2", "P3", "P4", "P5"], pages, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = 0;
            f[2].Value = p1;
            f[3].Value = p2;
            f[4].Value = p3;
            f[5].Value = p4;
            f[6].Value = p5;
        });

        string pad = new('s', 80);
        PopulateTable(db, "T", ["Id", "V", "S"], 512, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = i % 97;
            f[2].Value = pad + i.ToString("D8");
        });
    }

    private static void BuildForeignKey(Pia.Database db, int n, bool cascadeMode)
    {
        db.Execute("CREATE TABLE ParentT (Id LONG CONSTRAINT PK_ParentT PRIMARY KEY, Pad TEXT(160))", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE ChildT (Id LONG CONSTRAINT PK_ChildT PRIMARY KEY, ParentId LONG, V LONG)", Pia.RecordsetOptionEnum.dbFailOnError);

        // Enforced RI + CascadeDelete (dbRelationDeleteCascade = 4096) via DAO Relation so ACE creates the FK index properly.
        Pia.Relations? rels = null;
        Pia.Relation? rel = null;
        Pia.Fields? relFields = null;
        Pia.Field? relField = null;
        try
        {
            rel = db.CreateRelation("FK_Child_Parent", "ParentT", "ChildT", (int)Pia.RelationAttributeEnum.dbRelationDeleteCascade);
            relField = rel.CreateField("Id");
            relField.ForeignName = "ParentId";
            relFields = rel.Fields;
            relFields.Append(relField);
            rels = db.Relations;
            rels.Append(rel);
        }
        finally
        {
            DaoRelease.Release(ref relField);
            DaoRelease.Release(ref relFields);
            DaoRelease.Release(ref rel);
            DaoRelease.Release(ref rels);
        }

        string pad = new('p', 140);
        if (cascadeMode)
        {
            PopulateTable(db, "ParentT", ["Id", "Pad"], 1, (f, i) => { f[0].Value = i; f[1].Value = pad + i.ToString("D8"); });
            PopulateTable(db, "ChildT", ["Id", "ParentId", "V"], n, (f, i) => { f[0].Value = i; f[1].Value = 1; f[2].Value = i % 97; });
        }
        else
        {
            PopulateTable(db, "ParentT", ["Id", "Pad"], n, (f, i) => { f[0].Value = i; f[1].Value = pad + i.ToString("D8"); });
        }
    }

    private static void BuildLongValue(Pia.Database db, int sizeBytes)
    {
        db.Execute("CREATE TABLE LongT (Id LONG CONSTRAINT PK_LongT PRIMARY KEY, M MEMO, B LONGBINARY)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE SearchT (Id LONG CONSTRAINT PK_SearchT PRIMARY KEY, M MEMO)", Pia.RecordsetOptionEnum.dbFailOnError);

        byte[] blob = MakeDeterministicBytes(sizeBytes);
        string memo = MakeDeterministicMemo(sizeBytes / 2);

        PopulateTable(db, "LongT", ["Id", "M", "B"], 1, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = memo;
            f[2].Value = blob;
        });

        int searchLen = sizeBytes <= 65536 ? 64 : 256;
        string subject = new string('a', searchLen / 2) + new string('ß', searchLen / 2);
        PopulateTable(db, "SearchT", ["Id", "M"], 16, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = subject;
        });
    }

    private static void BuildCatalog(Pia.Database db, int objects)
    {
        // Create tables and saved QueryDefs in descending name order to expose O(N^2) insertion sorting.
        for (int i = objects; i >= 1; i--)
        {
            string name = $"T{i:D4}";
            db.Execute(
                $"CREATE TABLE [{name}] (Id LONG CONSTRAINT PK_{name} PRIMARY KEY, V LONG, F01 LONG, F02 LONG, F03 LONG, F04 LONG, F05 LONG, F06 LONG, F07 LONG, F08 LONG, Pad TEXT(160))",
                Pia.RecordsetOptionEnum.dbFailOnError);
        }

        string pad = new('c', 120);
        int rows = Math.Min(400, 4 * objects);
        PopulateTable(db, "T0001", ["Id", "V", "F01", "F02", "F03", "F04", "F05", "F06", "F07", "F08", "Pad"], rows, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = i % 97;
            f[2].Value = i;
            f[3].Value = i * 2;
            f[4].Value = i * 3;
            f[5].Value = i * 4;
            f[6].Value = i * 5;
            f[7].Value = i * 6;
            f[8].Value = i * 7;
            f[9].Value = i * 8;
            f[10].Value = pad + i.ToString("D8");
        });

        for (int i = objects; i >= 1; i--)
        {
            string qName = $"Q{i:D4}";
            Pia.QueryDef? qd = null;
            try
            {
                qd = db.CreateQueryDef(qName, "SELECT Id, V, F01, F02 FROM T0001 WHERE V >= 0 ORDER BY Id");
            }
            finally
            {
                DaoRelease.Release(ref qd);
            }
        }
    }

    private static void BuildExprAlias(Pia.Database db)
    {
        db.Execute("CREATE TABLE ExprT (Id LONG CONSTRAINT PK_ExprT PRIMARY KEY, X DOUBLE)", Pia.RecordsetOptionEnum.dbFailOnError);
        PopulateTable(db, "ExprT", ["Id", "X"], 16, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = i / 16.0;
        });
    }

    private static void BuildWide(Pia.Database db, int n)
    {
        db.Execute(
            "CREATE TABLE WideT (" +
            "Id LONG CONSTRAINT PK_WideT PRIMARY KEY, " +
            "I4 LONG, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt1 TEXT(40), " +
            "Txt2 TEXT(40), " +
            "OptLong LONG, " +
            "OptTxt TEXT(30), " +
            "Flag YESNO)",
            Pia.RecordsetOptionEnum.dbFailOnError);

        DateTime baseDate = new(2020, 1, 1);
        PopulateTable(db, "WideT", ["Id", "I4", "Dbl", "Cur", "Dt", "Txt1", "Txt2", "OptLong", "OptTxt", "Flag"], n, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = (i * 37) % 100_000;
            f[2].Value = (i % 10_000) * 0.25;
            f[3].Value = (decimal)((i % 50_000) + ((i % 4) * 0.25));
            f[4].Value = baseDate.AddDays(i % 1825);
            f[5].Value = $"Row-{i:D6}";
            f[6].Value = $"Grp-{i % 250:D4}";
            f[7].Value = i % 7 == 0 ? DBNull.Value : i * 3;
            f[8].Value = i % 5 == 0 ? DBNull.Value : $"Opt-{i % 100:D3}";
            f[9].Value = (i & 1) == 0;
        });
    }

    private static void BuildPreparedQuery(Pia.Database db, int categories, int rowsPerCategory)
    {
        db.Execute(
            "CREATE TABLE Items (ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, CategoryId LONG, Amount DOUBLE, Code TEXT(24))",
            Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_Items_Category ON Items (CategoryId)", Pia.RecordsetOptionEnum.dbFailOnError);

        int total = categories * rowsPerCategory;
        PopulateTable(db, "Items", ["ItemId", "CategoryId", "Amount", "Code"], total, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = 1 + ((i - 1) % categories);
            f[2].Value = (i % 500) * 0.5;
            f[3].Value = $"ITEM-{i:D6}";
        });

        Pia.QueryDef? qd = null;
        try
        {
            qd = db.CreateQueryDef("Q_ByCategory", "PARAMETERS pCat Long; SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;");
        }
        finally
        {
            DaoRelease.Release(ref qd);
        }
    }

    private static void BuildLargeJoin(Pia.Database db, int n)
    {
        db.Execute("CREATE TABLE Shareholders (ShareholderId LONG CONSTRAINT PK_Shareholders PRIMARY KEY, HolderName TEXT(40), CountryCode LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE Holdings (HoldingId LONG CONSTRAINT PK_Holdings PRIMARY KEY, ShareholderId LONG, Shares DOUBLE)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE DimRegion (RegionId LONG CONSTRAINT PK_DimRegion PRIMARY KEY, RegionCode TEXT(12), Active LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE DimProduct (ProductId LONG CONSTRAINT PK_DimProduct PRIMARY KEY, CategoryCode TEXT(12), Tier LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE DimChannel (ChannelId LONG CONSTRAINT PK_DimChannel PRIMARY KEY, ChannelName TEXT(16), IsOnline LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE FactSales (SaleId LONG CONSTRAINT PK_FactSales PRIMARY KEY, RegionId LONG, ProductId LONG, ChannelId LONG, Amount DOUBLE, Units LONG)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_FactSales_Region ON FactSales (RegionId)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_FactSales_Product ON FactSales (ProductId)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE INDEX IX_FactSales_Channel ON FactSales (ChannelId)", Pia.RecordsetOptionEnum.dbFailOnError);
        db.Execute("CREATE TABLE BigT (Id LONG CONSTRAINT PK_BigT PRIMARY KEY, Val LONG, GrpKey LONG, Tag TEXT(20))", Pia.RecordsetOptionEnum.dbFailOnError);

        int shareholders = n * 4;
        int groups = Math.Max(40, n / 20);
        PopulateTable(db, "Shareholders", ["ShareholderId", "HolderName", "CountryCode"], shareholders, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = $"Holder-{i:D6}";
            f[2].Value = 1 + (i % 195);
        });
        PopulateTable(db, "Holdings", ["HoldingId", "ShareholderId", "Shares"], groups * 5, (f, i) =>
        {
            int g = (i - 1) % groups;
            int lot = (i - 1) / groups;
            int shId = 1 + ((g * 31) % shareholders);
            f[0].Value = i;
            f[1].Value = shId;
            f[2].Value = ((g + 1) * 10.0) + (lot * 0.25);
        });

        PopulateTable(db, "DimRegion", ["RegionId", "RegionCode", "Active"], 20, (f, i) => { f[0].Value = i; f[1].Value = $"REG-{i:D2}"; f[2].Value = i <= 2 ? 1 : 0; });
        PopulateTable(db, "DimProduct", ["ProductId", "CategoryCode", "Tier"], 100, (f, i) => { f[0].Value = i; f[1].Value = $"CAT-{i % 10:D2}"; f[2].Value = i <= 10 ? 1 : 2; });
        PopulateTable(db, "DimChannel", ["ChannelId", "ChannelName", "IsOnline"], 10, (f, i) => { f[0].Value = i; f[1].Value = $"CHN-{i:D2}"; f[2].Value = i <= 2 ? 1 : 0; });
        PopulateTable(db, "FactSales", ["SaleId", "RegionId", "ProductId", "ChannelId", "Amount", "Units"], n, (f, i) =>
        {
            f[0].Value = i;
            f[1].Value = 1 + ((i * 7) % 20);
            f[2].Value = 1 + ((i * 13) % 100);
            f[3].Value = 1 + ((i * 3) % 10);
            f[4].Value = ((i % 1000) + 1) * 0.5;
            f[5].Value = 1 + (i % 10);
        });

        int distinctGroups = Math.Max(100, n / 5);
        PopulateTable(db, "BigT", ["Id", "Val", "GrpKey", "Tag"], n, (f, i) =>
        {
            int val = (int)(((long)i * 2654435761L) % n);
            if (val < 0) val += n;
            f[0].Value = i;
            f[1].Value = val;
            f[2].Value = (i - 1) % distinctGroups;
            f[3].Value = $"Tag-{i % 100:D2}";
        });
    }

    public static byte[] MakeDeterministicBytes(int sizeBytes)
    {
        byte[] data = new byte[sizeBytes];
        for (int i = 0; i < sizeBytes; i++)
        {
            data[i] = (byte)(((i * 31) + 17) & 0xFF);
        }
        return data;
    }

    public static string MakeDeterministicMemo(int charCount)
    {
        const string sample = "CalcDb-Perf-ÅÄÖß-日本語-0123456789-";
        var sb = new StringBuilder(charCount);
        while (sb.Length < charCount)
        {
            int take = Math.Min(sample.Length, charCount - sb.Length);
            sb.Append(sample, 0, take);
        }
        return sb.ToString();
    }

    private static void PopulateTable(Pia.Database db, string tableName, string[] columns, int count, Action<Pia.Field[], int> assign)
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field?[] cached = new Pia.Field?[columns.Length];
        try
        {
            rs = db.OpenRecordset(tableName, Pia.RecordsetTypeEnum.dbOpenTable);
            fields = rs.Fields;
            for (int c = 0; c < columns.Length; c++)
            {
                cached[c] = fields[columns[c]];
            }
            Pia.Field[] nonNull = Array.ConvertAll(cached, f => f!);
            for (int i = 1; i <= count; i++)
            {
                rs.AddNew();
                assign(nonNull, i);
                rs.Update();
            }
        }
        finally
        {
            for (int c = 0; c < cached.Length; c++)
            {
                DaoRelease.Release(ref cached[c]);
            }
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    private static string Sha256File(string path)
    {
        using FileStream stream = File.OpenRead(path);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
