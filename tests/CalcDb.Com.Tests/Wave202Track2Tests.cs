using System.Xml.Linq;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 202 Track 2 regression tests:
/// <list type="bullet">
/// <item>Deployment manifest parity: <c>ADOX.Key</c> (<c>{00000621-0000-0010-8000-00AA006D2EA4}</c>) and every class in
/// <see cref="ActivationProfile.Classes"/> match <c>CalcDb.Compat.manifest</c> and <c>CalcDb.Own.manifest</c> 1:1
/// (<c>evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb</c> <c>8efbd67ea8.a1</c> calls 256, 264, 401, 409).</item>
/// <item>Jet 4 MDB attached <c>Field.DefaultValue = "=Timer()"</c> on <c>DOUBLE</c> plus full <c>TD</c> default-value replay
/// (<c>evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb</c> <c>1e75b79cd3.a1</c> ACCDB calls 321–339, MDB calls 865–883),
/// while unrecorded non-<c>DOUBLE</c> MDB <c>=Timer()</c> defaults stay refused by name.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave202Track2Tests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    private static readonly Guid AdoxKeyClsid = new("00000621-0000-0010-8000-00AA006D2EA4");

    [Fact]
    public void AdoxKey_and_all_ActivationProfile_classes_match_deployment_manifests_1_to_1()
    {
        // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 calls 256, 264, 401, 409):
        // ADOX.Key ({00000621-0000-0010-8000-00AA006D2EA4}) must be declared in CalcDb.Compat.manifest so CoCreateInstance
        // routes to CalcDb.dll under an Active host binding instead of loading system msadox.dll.
        string root = DeclarationGenerationTests.Root();
        XNamespace asm = "urn:schemas-microsoft-com:asm.v1";

        XDocument compatDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Compat.manifest"));
        XDocument ownDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Own.manifest"));

        List<(Guid Clsid, string ProgId, string ThreadingModel)> compatEntries = compatDoc
            .Descendants(asm + "comClass")
            .Select(e => (
                Guid.Parse((string)e.Attribute("clsid")!),
                (string)e.Attribute("progid")!,
                (string)e.Attribute("threadingModel")!))
            .ToList();

        List<(Guid Clsid, string ProgId, string ThreadingModel)> ownEntries = ownDoc
            .Descendants(asm + "comClass")
            .Select(e => (
                Guid.Parse((string)e.Attribute("clsid")!),
                (string)e.Attribute("progid")!,
                (string)e.Attribute("threadingModel")!))
            .ToList();

        // Explicit check for ADOX.Key in CalcDb.Compat.manifest and no ADOX.* entries in CalcDb.Own.manifest.
        var keyEntry = Assert.Single(compatEntries, e => string.Equals(e.ProgId, "ADOX.Key", StringComparison.Ordinal));
        Assert.Equal(AdoxKeyClsid, keyEntry.Clsid);
        Assert.Equal("Apartment", keyEntry.ThreadingModel);
        Assert.DoesNotContain(ownEntries, e => e.ProgId.StartsWith("ADOX.", StringComparison.OrdinalIgnoreCase));

        // 1:1 parity between ActivationProfile.Classes and both deployment manifests.
        ClassDescriptor[] expectedCompat = ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Compatibility).ToArray();
        ClassDescriptor[] expectedOwn = ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Own).ToArray();

        Assert.Equal(expectedCompat.Length, compatEntries.Count);
        foreach (ClassDescriptor desc in expectedCompat)
        {
            var entry = Assert.Single(compatEntries, e => e.Clsid == desc.Clsid);
            Assert.Equal(desc.ProgId, entry.ProgId);
            Assert.Equal("Apartment", entry.ThreadingModel);
        }

        Assert.Equal(expectedOwn.Length, ownEntries.Count);
        foreach (ClassDescriptor desc in expectedOwn)
        {
            var entry = Assert.Single(ownEntries, e => e.Clsid == desc.Clsid);
            Assert.Equal(desc.ProgId, entry.ProgId);
            Assert.Equal("Apartment", entry.ThreadingModel);
        }
    }

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void R_q108_TD_attached_DefaultValue_including_Timer_on_double_succeeds_accdb_and_mdb(string ext, int dbVersion)
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1):
        // ACCDB calls 157, 321..339 and MDB calls 703, 865..883:
        // CREATE TABLE TD (ID LONG CONSTRAINT PK_TD PRIMARY KEY, C1 DOUBLE, C2 DOUBLE, C3 DATETIME, C4 DATETIME, C5 DATETIME, C6 DOUBLE, C7 LONG)
        // followed by Field.DefaultValue puts on C1..C7 including C6.DefaultValue = "=Timer()".
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);

        Ok(Method(db, "Execute",
            "CREATE TABLE TD (ID LONG CONSTRAINT PK_TD PRIMARY KEY, C1 DOUBLE, C2 DOUBLE, C3 DATETIME, C4 DATETIME, C5 DATETIME, C6 DOUBLE, C7 LONG)",
            DbFailOnError));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject td = Item(tds, "TD");
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));

        (string Column, string DefaultExpr)[] defaults =
        [
            ("C1", "=Sin(0)"),
            ("C2", "=Round(1.23, 1)"),
            ("C3", "=Date()"),
            ("C4", "=Now()"),
            ("C5", "=Time()"),
            ("C6", "=Timer()"),
            ("C7", "=Switch(True, 7)"),
        ];

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        foreach ((string col, string expr) in defaults)
        {
            DispatchObject f = Item(fields, col);
            Ok(Put(f, "DefaultValue", expr));
            Assert.Equal(0, Int16Value(Ok(Get(errs, "Count"))));
            Assert.Equal(expr, TextValue(Ok(Get(f, "DefaultValue"))));
        }

        Ok(Method(db, "Close"));
    }

    [Theory]
    [InlineData("CLong")]
    [InlineData("CText")]
    [InlineData("CDate")]
    [InlineData("CCur")]
    public void Mdb_Timer_DefaultValue_refuses_unrecorded_non_double_column_types_by_name(string columnName)
    {
        // Only MDB DOUBLE DefaultValue = "=Timer()" is recorded (1e75b79cd3.a1 call 880);
        // other MDB column types must stay refused with NotModelled.Function.
        string path = TempPath(".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion40, engine: eng);

        Ok(Method(db, "Execute",
            "CREATE TABLE TNeg (ID LONG CONSTRAINT PK_TNeg PRIMARY KEY, CLong LONG, CText TEXT(20), CDate DATETIME, CCur CURRENCY)",
            DbFailOnError));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject td = Item(tds, "TNeg");
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject f = Item(fields, columnName);

        CallResult res = Put(f, "DefaultValue", "=Timer()");
        Assert.NotNull(res.Failure);
        Assert.Equal(FailureKind.NotModelled, res.Failure!.Kind);
        Assert.StartsWith("NotModelled.Function:", res.Failure.Description, StringComparison.Ordinal);

        // Gate 4 Finding 5: compound expression where Date() precedes Timer() in AST pre-order must still refuse Timer().
        CallResult compound = Put(f, "DefaultValue", "=Date() + Timer()");
        Assert.NotNull(compound.Failure);
        Assert.Equal(FailureKind.NotModelled, compound.Failure!.Kind);
        Assert.StartsWith("NotModelled.Function:", compound.Failure.Description, StringComparison.Ordinal);
        Assert.Contains("Timer()", compound.Failure.Description, StringComparison.Ordinal);

        Ok(Method(db, "Close"));
    }
}
