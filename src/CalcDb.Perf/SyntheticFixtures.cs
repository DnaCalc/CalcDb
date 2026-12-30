using System.Globalization;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Perf;

/// <summary>
/// Deterministically authors and caches large synthetic ACE 16 ACCDB fixtures under
/// <c>%LOCALAPPDATA%\CalcDb\perf-fixtures\&lt;recipe&gt;\fixture.accdb</c> with a SHA-256 <c>manifest.json</c>
/// (W-01/dao-cost, v1.3.1-master-plan §4.1). Fixtures are generated once via live ACE 16 (<c>ACEDAO.DLL</c>) and
/// copied per sample with SHA-256 verification so ACE 16 and CalcDb always run on byte-identical databases without
/// committing multi-megabyte binary fixtures to Git.
/// </summary>
internal static unsafe class SyntheticFixtures
{
    private const string DbLocale = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbMaxLocksPerFile = 62;
    private const int BatchCommitRows = 5000;

    public const string Wide100k = "wide-100k-v1";
    public const string DerivedJoin880x447k = "derived-join-880x447k-v1";
    public const string StarJoin4Way200k = "star-join-4way-200k-v1";
    public const string Big500k = "big-500k-v1";
    public const string QdfParam1000 = "qdf-param-1000-v1";

    private static readonly HashSet<string> KnownRecipes = new(StringComparer.Ordinal)
    {
        Wide100k,
        DerivedJoin880x447k,
        StarJoin4Way200k,
        Big500k,
        QdfParam1000,
    };

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CalcDb",
        "perf-fixtures");

    public static bool IsKnownRecipe(string recipe) => KnownRecipes.Contains(recipe);

    public sealed record ResolvedFixture(string Path, string Sha256, long Length);

    private sealed record FixtureManifest(string Recipe, string Sha256, long Length, string CreatedUtc);

    /// <summary>
    /// Ensures the synthetic ACE 16 fixture for <paramref name="recipe"/> exists in the local cache and matches its
    /// recorded SHA-256 manifest, building it atomically once via live ACE 16 if absent or corrupted.
    /// </summary>
    public static ResolvedFixture EnsureFixture(string recipe)
    {
        if (!IsKnownRecipe(recipe))
        {
            throw new InvalidDataException("unknown fixture recipe " + recipe);
        }

        string dir = Path.Combine(CacheRoot, recipe);
        string finalPath = Path.Combine(dir, "fixture.accdb");
        string manifestPath = Path.Combine(dir, "manifest.json");

        if (TryReadVerified(finalPath, manifestPath, recipe, out ResolvedFixture? existing))
        {
            return existing!;
        }

        Directory.CreateDirectory(CacheRoot);
        string stagingDir = Path.Combine(CacheRoot, $".staging-{recipe}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        string stagingDb = Path.Combine(stagingDir, "fixture.accdb");

        try
        {
            Console.WriteLine($"[perf-fixture] authoring synthetic ACE 16 fixture '{recipe}' -> {finalPath} ...");
            BuildWithAceOnSta(stagingDb, recipe);
            string sha256 = Hashing.Sha256File(stagingDb);
            long length = new FileInfo(stagingDb).Length;

            Directory.CreateDirectory(dir);
            if (!TryReadVerified(finalPath, manifestPath, recipe, out existing))
            {
                File.Move(stagingDb, finalPath, overwrite: true);
                var manifest = new FixtureManifest(recipe, sha256, length, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                string manifestJson = JsonSerializer.Serialize(manifest, IndentedJson);
                string stagingManifest = Path.Combine(stagingDir, "manifest.json");
                File.WriteAllText(stagingManifest, manifestJson);
                File.Move(stagingManifest, manifestPath, overwrite: true);
                Console.WriteLine($"[perf-fixture] sealed '{recipe}' ({length:N0} bytes, sha256={sha256[..12]}...).");
                return new ResolvedFixture(finalPath, sha256, length);
            }
            return existing!;
        }
        catch (IOException) when (TryReadVerified(finalPath, manifestPath, recipe, out existing))
        {
            return existing!;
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
                // Best-effort cleanup of staging directory.
            }
        }
    }

    private static bool TryReadVerified(string dbPath, string manifestPath, string expectedRecipe, out ResolvedFixture? resolved)
    {
        resolved = null;
        if (!File.Exists(dbPath) || !File.Exists(manifestPath))
        {
            return false;
        }
        try
        {
            FixtureManifest? manifest = JsonSerializer.Deserialize<FixtureManifest>(File.ReadAllText(manifestPath));
            if (manifest is null || manifest.Recipe != expectedRecipe || string.IsNullOrEmpty(manifest.Sha256))
            {
                return false;
            }
            long actualLen = new FileInfo(dbPath).Length;
            if (actualLen != manifest.Length)
            {
                return false;
            }
            string actualSha = Hashing.Sha256File(dbPath);
            if (!string.Equals(actualSha, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            resolved = new ResolvedFixture(dbPath, manifest.Sha256, manifest.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void BuildWithAceOnSta(string path, string recipe)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            BuildWithAceCore(path, recipe);
            return;
        }
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                BuildWithAceCore(path, recipe);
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
            throw new InvalidOperationException($"Failed to build synthetic ACE 16 fixture '{recipe}'.", failure);
        }
    }

    private static void BuildWithAceCore(string path, string recipe)
    {
        int coHr = Native.CoInitializeEx(0, 2); // COINIT_APARTMENTTHREADED
        // S_FALSE (1) means already initialized on this STA thread, which is fine.
        bool shouldUninit = coHr >= 0;
        nint engine = 0, workspaces = 0, ws = 0, db = 0;
        try
        {
            if (coHr < 0 && coHr != unchecked((int)0x80010106))
            {
                throw new InvalidOperationException("CoInitializeEx failed: " + Native.Hr(coHr));
            }
            int hr = Native.CLSIDFromProgID("DAO.DBEngine.120", out Guid clsid);
            hr = hr < 0 ? hr : Native.CoCreateInstance(clsid, 0, 1, Native.IidIDispatch, out engine);
            if (hr < 0)
            {
                throw new MeasuredCallException("create DAO.DBEngine.120 for fixture authoring", hr);
            }
            string mod = Native.ModuleOfObject(engine) ?? "(unknown)";
            if (!mod.EndsWith("ACEDAO.DLL", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Synthetic fixture authoring requires live ACE 16 (ACEDAO.DLL), got '{mod}'.");
            }

            // Raise ACE's per-file lock ceiling for large 500k-row tables.
            InvokeVoidArgs(engine, "SetOption", [I4(DbMaxLocksPerFile), I4(200_000)]);

            workspaces = InvokePropObject(engine, "Workspaces");
            ws = SampleRun.InvokeObject(workspaces, "Item", [I4(0)], Native.DispatchMethod | Native.DispatchPropertyGet);
            db = SampleRun.InvokeObject(ws, "CreateDatabase", [Bstr(path), Bstr(DbLocale), I4(DbVersion120)]);

            switch (recipe)
            {
                case Wide100k:
                    PopulateWide100k(ws, db);
                    break;
                case DerivedJoin880x447k:
                    PopulateDerivedJoin880x447k(ws, db);
                    break;
                case StarJoin4Way200k:
                    PopulateStarJoin4Way200k(ws, db);
                    break;
                case Big500k:
                    PopulateBig500k(ws, db);
                    break;
                case QdfParam1000:
                    PopulateQdfParam1000(ws, db);
                    break;
                default:
                    throw new InvalidDataException("unknown fixture recipe " + recipe);
            }

            InvokeVoidArgs(db, "Close", []);
        }
        finally
        {
            Release(ref db);
            Release(ref ws);
            Release(ref workspaces);
            Release(ref engine);
            if (shouldUninit)
            {
                Native.CoUninitialize();
            }
        }
    }

    private static void PopulateWide100k(nint ws, nint db)
    {
        ExecuteDdl(db,
            "CREATE TABLE Wide100k (" +
            "Id LONG CONSTRAINT PK_Wide100k PRIMARY KEY, " +
            "I4 LONG, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt1 TEXT(40), " +
            "Txt2 TEXT(40), " +
            "OptLong LONG, " +
            "OptTxt TEXT(30), " +
            "Flag YESNO)");

        double baseDate = new DateTime(2020, 1, 1).ToOADate();
        string[] groups = new string[1000];
        for (int g = 0; g < groups.Length; g++)
        {
            groups[g] = $"Grp-{g:D4}";
        }

        PopulateTableBatched(ws, db, "Wide100k",
            ["Id", "I4", "Dbl", "Cur", "Dt", "Txt1", "Txt2", "OptLong", "OptTxt", "Flag"],
            100_000,
            (fields, i) =>
            {
                PutI4(fields[0], i);
                PutI4(fields[1], (i * 37) % 100_000);
                PutR8(fields[2], (i % 10_000) * 0.25);
                PutCy(fields[3], ((long)(i % 50_000) * 10_000L) + ((i % 4) * 2500L));
                PutDate(fields[4], baseDate + (i % 1825));
                PutBstr(fields[5], $"Row-{i:D6}");
                PutBstr(fields[6], groups[i % 1000]);
                if (i % 7 == 0)
                {
                    PutNull(fields[7]);
                }
                else
                {
                    PutI4(fields[7], i * 3);
                }
                if (i % 5 == 0)
                {
                    PutNull(fields[8]);
                }
                else
                {
                    PutBstr(fields[8], $"Opt-{i % 500:D3}");
                }
                PutBool(fields[9], (i & 1) == 0);
            });
    }

    private static void PopulateDerivedJoin880x447k(nint ws, nint db)
    {
        ExecuteDdl(db,
            "CREATE TABLE Shareholders (" +
            "ShareholderId LONG CONSTRAINT PK_Shareholders PRIMARY KEY, " +
            "HolderName TEXT(40), " +
            "CountryCode LONG)");
        ExecuteDdl(db,
            "CREATE TABLE Holdings (" +
            "HoldingId LONG CONSTRAINT PK_Holdings PRIMARY KEY, " +
            "ShareholderId LONG, " +
            "Shares DOUBLE)");

        // 447,385 PK rows in Shareholders (real-world customer cardinality).
        PopulateTableBatched(ws, db, "Shareholders",
            ["ShareholderId", "HolderName", "CountryCode"],
            447_385,
            (fields, i) =>
            {
                PutI4(fields[0], i);
                PutBstr(fields[1], $"Holder-{i:D6}");
                PutI4(fields[2], 1 + (i % 195));
            });

        // 8,800 holdings rows distributed across exactly 880 distinct ShareholderIds (10 holdings each).
        // Exact binary64 quarter-increments guarantee deterministic SUM(Shares) across ACE 16 and CalcDb.
        PopulateTableBatched(ws, db, "Holdings",
            ["HoldingId", "ShareholderId", "Shares"],
            8_800,
            (fields, i) =>
            {
                int g = (i - 1) % 880;
                int lot = (i - 1) / 880;
                int shareholderId = 1 + ((g * 503) % 447_385);
                double shares = ((g + 1) * 10.0) + (lot * 0.25);
                PutI4(fields[0], i);
                PutI4(fields[1], shareholderId);
                PutR8(fields[2], shares);
            });
    }

    private static void PopulateStarJoin4Way200k(nint ws, nint db)
    {
        ExecuteDdl(db, "CREATE TABLE DimRegion (RegionId LONG CONSTRAINT PK_DimRegion PRIMARY KEY, RegionCode TEXT(12), Active LONG)");
        ExecuteDdl(db, "CREATE TABLE DimProduct (ProductId LONG CONSTRAINT PK_DimProduct PRIMARY KEY, CategoryCode TEXT(12), Tier LONG)");
        ExecuteDdl(db, "CREATE TABLE DimChannel (ChannelId LONG CONSTRAINT PK_DimChannel PRIMARY KEY, ChannelName TEXT(16), IsOnline LONG)");
        ExecuteDdl(db,
            "CREATE TABLE FactSales (" +
            "SaleId LONG CONSTRAINT PK_FactSales PRIMARY KEY, " +
            "RegionId LONG, " +
            "ProductId LONG, " +
            "ChannelId LONG, " +
            "Amount DOUBLE, " +
            "Units LONG)");
        ExecuteDdl(db, "CREATE INDEX IX_FactSales_Region ON FactSales (RegionId)");
        ExecuteDdl(db, "CREATE INDEX IX_FactSales_Product ON FactSales (ProductId)");
        ExecuteDdl(db, "CREATE INDEX IX_FactSales_Channel ON FactSales (ChannelId)");

        // 50 regions, 5 active (10%).
        PopulateTableBatched(ws, db, "DimRegion", ["RegionId", "RegionCode", "Active"], 50, (fields, i) =>
        {
            PutI4(fields[0], i);
            PutBstr(fields[1], $"REG-{i:D3}");
            PutI4(fields[2], i <= 5 ? 1 : 0);
        });

        // 500 products, 50 tier 1 (10%).
        PopulateTableBatched(ws, db, "DimProduct", ["ProductId", "CategoryCode", "Tier"], 500, (fields, i) =>
        {
            PutI4(fields[0], i);
            PutBstr(fields[1], $"CAT-{i % 25:D3}");
            PutI4(fields[2], i <= 50 ? 1 : 2);
        });

        // 20 channels, 4 online (20%).
        PopulateTableBatched(ws, db, "DimChannel", ["ChannelId", "ChannelName", "IsOnline"], 20, (fields, i) =>
        {
            PutI4(fields[0], i);
            PutBstr(fields[1], $"CHN-{i:D2}");
            PutI4(fields[2], i <= 4 ? 1 : 0);
        });

        // 200,000 fact rows; combined selectivity 0.10 * 0.10 * 0.20 = 0.002 (~400 matching rows).
        PopulateTableBatched(ws, db, "FactSales",
            ["SaleId", "RegionId", "ProductId", "ChannelId", "Amount", "Units"],
            200_000,
            (fields, i) =>
            {
                PutI4(fields[0], i);
                PutI4(fields[1], 1 + ((i * 7) % 50));
                PutI4(fields[2], 1 + ((i * 13) % 500));
                PutI4(fields[3], 1 + ((i * 3) % 20));
                PutR8(fields[4], ((i % 2000) + 1) * 0.5);
                PutI4(fields[5], 1 + (i % 10));
            });
    }

    private static void PopulateBig500k(nint ws, nint db)
    {
        ExecuteDdl(db,
            "CREATE TABLE Big500k (" +
            "Id LONG CONSTRAINT PK_Big500k PRIMARY KEY, " +
            "Val LONG, " +
            "GrpKey LONG, " +
            "Tag TEXT(20))");

        // 500,000 rows: pseudo-random permutation for Val (TOP 50 ORDER BY Val DESC) and 50,000 distinct GrpKey values.
        PopulateTableBatched(ws, db, "Big500k",
            ["Id", "Val", "GrpKey", "Tag"],
            500_000,
            (fields, i) =>
            {
                // Knuth multiplicative hash mod 500,000 -> unique spread across [0, 500000).
                int val = (int)(((long)i * 2654435761L) % 500_000L);
                if (val < 0) val += 500_000;
                int grp = (i - 1) % 50_000;
                PutI4(fields[0], i);
                PutI4(fields[1], val);
                PutI4(fields[2], grp);
                PutBstr(fields[3], $"Tag-{i % 1000:D3}");
            });
    }

    private static void PopulateQdfParam1000(nint ws, nint db)
    {
        ExecuteDdl(db,
            "CREATE TABLE Items (" +
            "ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, " +
            "CategoryId LONG, " +
            "Amount DOUBLE, " +
            "Code TEXT(24))");
        ExecuteDdl(db, "CREATE INDEX IX_Items_Category ON Items (CategoryId)");

        // 20,000 rows across 1,000 categories (20 rows per CategoryId).
        PopulateTableBatched(ws, db, "Items",
            ["ItemId", "CategoryId", "Amount", "Code"],
            20_000,
            (fields, i) =>
            {
                PutI4(fields[0], i);
                PutI4(fields[1], 1 + ((i - 1) % 1000));
                PutR8(fields[2], (i % 500) * 0.5);
                PutBstr(fields[3], $"ITEM-{i:D6}");
            });

        nint qdf = SampleRun.InvokeObject(db, "CreateQueryDef",
            [Bstr("Q_ByCategory"), Bstr("PARAMETERS pCat Long; SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;")]);
        Release(ref qdf);
    }

    private static void PopulateTableBatched(nint ws, nint db, string table, string[] columns, int totalRows, Action<nint[], int> assign)
    {
        nint rsDisp = 0, rs = 0, fieldsDisp = 0, fieldsTyped = 0;
        nint[] fieldPtrs = new nint[columns.Length];
        try
        {
            rsDisp = SampleRun.InvokeObject(db, "OpenRecordset", [Bstr(table), I4(1)]); // dbOpenTable
            Check(Native.QueryInterface(rsDisp, VtableLane.IidRecordset, out rs), "QI Recordset");
            fieldsDisp = InvokePropObject(rsDisp, "Fields");
            Check(Native.QueryInterface(fieldsDisp, VtableLane.IidFields, out fieldsTyped), "QI Fields");

            for (int c = 0; c < columns.Length; c++)
            {
                Variant nameVar = Bstr(columns[c]);
                try
                {
                    nint f = 0;
                    int hr = ((delegate* unmanaged<nint, Variant, nint*, int>)(*(nint**)fieldsTyped)[96 / 8])(fieldsTyped, nameVar, &f);
                    Check(hr, "Fields.Item " + columns[c]);
                    fieldPtrs[c] = f;
                }
                finally
                {
                    Native.SysFreeString(nameVar.Pointer);
                }
            }

            var addNew = (delegate* unmanaged<nint, int>)(*(nint**)rs)[384 / 8];
            var update = (delegate* unmanaged<nint, int, short, int>)(*(nint**)rs)[712 / 8];

            for (int start = 1; start <= totalRows; start += BatchCommitRows)
            {
                int end = Math.Min(totalRows, start + BatchCommitRows - 1);
                InvokeVoidArgs(ws, "BeginTrans", []);
                bool committed = false;
                try
                {
                    for (int i = start; i <= end; i++)
                    {
                        Check(addNew(rs), "AddNew");
                        assign(fieldPtrs, i);
                        Check(update(rs, 1, 0), "Update");
                    }
                    InvokeVoidArgs(ws, "CommitTrans", [I4(0)]);
                    committed = true;
                }
                finally
                {
                    if (!committed)
                    {
                        try { InvokeVoidArgs(ws, "Rollback", []); } catch { }
                    }
                }
            }

            InvokeVoidArgs(rsDisp, "Close", []);
        }
        finally
        {
            for (int c = 0; c < fieldPtrs.Length; c++)
            {
                Release(ref fieldPtrs[c]);
            }
            Release(ref fieldsTyped);
            Release(ref fieldsDisp);
            Release(ref rs);
            Release(ref rsDisp);
        }
    }

    private static void ExecuteDdl(nint db, string sql) =>
        InvokeVoidArgs(db, "Execute", [Bstr(sql), I4(DbFailOnError)]);

    private static void PutI4(nint field, int value)
    {
        var v = new Variant { Vt = Native.VtI4, Int64 = value };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue I4");
    }

    private static void PutR8(nint field, double value)
    {
        var v = new Variant { Vt = Native.VtR8, Int64 = BitConverter.DoubleToInt64Bits(value) };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue R8");
    }

    private static void PutCy(nint field, long scaled10000)
    {
        var v = new Variant { Vt = Native.VtCy, Int64 = scaled10000 };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue CY");
    }

    private static void PutDate(nint field, double oaDate)
    {
        var v = new Variant { Vt = Native.VtDate, Int64 = BitConverter.DoubleToInt64Bits(oaDate) };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue Date");
    }

    private static void PutBool(nint field, bool value)
    {
        var v = new Variant { Vt = Native.VtBool, Int64 = value ? -1 : 0 };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue Bool");
    }

    private static void PutNull(nint field)
    {
        var v = new Variant { Vt = Native.VtNull };
        Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue Null");
    }

    private static void PutBstr(nint field, string text)
    {
        nint bstr = Native.SysAllocString(text);
        try
        {
            var v = new Variant { Vt = Native.VtBstr, Pointer = bstr };
            Check(((delegate* unmanaged<nint, Variant, int>)(*(nint**)field)[144 / 8])(field, v), "PutValue BSTR");
        }
        finally
        {
            Native.SysFreeString(bstr);
        }
    }

    private static Variant Bstr(string text) => new() { Vt = Native.VtBstr, Pointer = Native.SysAllocString(text) };

    private static Variant I4(int value) => new() { Vt = Native.VtI4, Int64 = value };

    private static nint InvokePropObject(nint target, string member)
    {
        Check(Native.GetId(target, member, out int id), "GetIDsOfNames " + member);
        Variant r = default;
        Check(Native.Invoke(target, id, Native.DispatchPropertyGet, [], &r), member);
        return r.Pointer;
    }

    private static void InvokeVoidArgs(nint target, string member, Variant[] args)
    {
        Variant r = default;
        int hr;
        try
        {
            Check(Native.GetId(target, member, out int id), "GetIDsOfNames " + member);
            hr = Native.Invoke(target, id, Native.DispatchMethod, args, &r);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Vt == Native.VtBstr && args[i].Pointer != 0)
                {
                    Native.SysFreeString(args[i].Pointer);
                    args[i].Pointer = 0;
                }
            }
            _ = Native.VariantClear(&r);
        }
        Check(hr, member);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new MeasuredCallException(what, hr);
        }
    }

    private static void Release(ref nint p)
    {
        if (p != 0)
        {
            _ = Native.Release(p);
            p = 0;
        }
    }
}
