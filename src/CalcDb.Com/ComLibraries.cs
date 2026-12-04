using CalcDb.Com.Com;
using CalcDb.Com.Declarations;

namespace CalcDb.Com;

/// <summary>
/// Ensures the DAO, ADO, and companion ADOX declaration libraries are registered with
/// <see cref="DeclarationIndex"/> in deterministic order before type-library export or activation uses them.
/// </summary>
internal static class ComLibraries
{
    internal static void EnsureRegistered()
    {
        DeclarationIndex.Register(DaoTypes.Library);
        DeclarationIndex.Register(AdoTypes.Library);
        DeclarationIndex.RegisterCompanion(AdoxTypes.Library);
    }
}
