using System.Buffers.Binary;
using CalcDb.Format;

namespace CalcDb.Catalog;

/// <summary>
/// Parameters for synthesizing a new database image (W-07/new-database-image, II-16 §24).
/// </summary>
/// <param name="Format">Target file format profile (<see cref="FileFormat.Ace2007"/> or <see cref="FileFormat.Jet4"/>).</param>
/// <param name="SortOrder">Database collating sort descriptor (currently General - Legacy <c>(1033, 0, 0)</c>).</param>
/// <param name="CodePage">Database code page (1252 for <c>dbLangGeneral</c>).</param>
/// <param name="CreationDateBits">
/// Per-run 8-byte IEEE 754 OLE Automation <c>DATE</c> written to page 0 <c>[0x0072..0x007A)</c> and every initial
/// <c>MSysObjects</c> row's <c>DateCreate</c>/<c>DateUpdate</c>, from which the empty-password day mask and SID RC4
/// keystream are deterministically derived.
/// </param>
/// <param name="IncrementComplexTypeUpdateUlp">
/// Whether the 8 single-column <c>MSysComplexType_*</c> catalog rows (<c>UnsignedByte</c> through <c>Text</c>,
/// <c>MSysObjects</c> slots 9–16 in ACCDB) carry <c>DateUpdate = CreationDateBits + 1 ULP</c>, matching ACE's observed
/// post-create metadata update on those 8 rows. Ignored for Jet 4 MDB (which has no complex tables).
/// </param>
public sealed record NewDatabaseRequest(
    FileFormat Format,
    TextSortOrder SortOrder,
    ushort CodePage,
    ulong CreationDateBits,
    bool IncrementComplexTypeUpdateUlp = true)
{
    /// <summary>General - Legacy sort order (<c>1033, 0, 0</c>) for <c>dbLangGeneral</c> Jet 4 MDB and ACCDB 2007 databases.</summary>
    public static TextSortOrder GeneralLegacySort { get; } = new(1033, 0, 0);

    /// <summary>General sort order (<c>1033, 0, 1</c>) used by ACE 2010 (<c>dbVersion140</c>, <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder GeneralSort { get; } = new(1033, 0, 1);

    /// <summary>Spanish Traditional sort order (<c>1034, 0, 0</c>, <c>0x040A</c>; <c>r-q51-codecs-props-compact/locale-create-spanish-*</c>).</summary>
    public static TextSortOrder SpanishSort { get; } = new(1034, 0, 0);

    /// <summary>Swedish/Finnish sort order (<c>1053, 0, 0</c>, <c>0x041D</c>; <c>r-q53-conv-abspos-subq-loc/createdb-swedish-041d-*</c>).</summary>
    public static TextSortOrder SwedishSort { get; } = new(1053, 0, 0);

    /// <summary>German sort order (<c>1031, 0, 0</c>, <c>0x0407</c>; <c>r-q53-conv-abspos-subq-loc/createdb-german-0407-*</c>).</summary>
    public static TextSortOrder GermanSort { get; } = new(1031, 0, 0);

    /// <summary>Czech sort order (<c>1029, 0, 0</c>, <c>0x0405</c>, CP 1250; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder CzechSort { get; } = new(1029, 0, 0);

    /// <summary>Danish sort order (<c>1030, 0, 0</c>, <c>0x0406</c>, CP 1252; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder DanishSort { get; } = new(1030, 0, 0);

    /// <summary>Greek sort order (<c>1032, 0, 0</c>, <c>0x0408</c>, CP 1253; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder GreekSort { get; } = new(1032, 0, 0);

    /// <summary>Japanese sort order (<c>1041, 0, 0</c>, <c>0x0411</c>, CP 932; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder JapaneseSort { get; } = new(1041, 0, 0);

    /// <summary>Russian sort order (<c>1049, 0, 0</c>, <c>0x0419</c>, CP 1251; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder RussianSort { get; } = new(1049, 0, 0);

    /// <summary>Turkish sort order (<c>1055, 0, 0</c>, <c>0x041F</c>, CP 1254; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).</summary>
    public static TextSortOrder TurkishSort { get; } = new(1055, 0, 0);

    /// <summary>Lithuanian sort order (<c>1063, 0, 0</c>, <c>0x0427</c>, CP 1257; <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>, <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder LithuanianSort { get; } = new(1063, 0, 0);

    /// <summary>UK English sort order (<c>2057, 0, 0</c>, <c>0x0809</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder UkEnglishSort { get; } = new(2057, 0, 0);

    /// <summary>Estonian sort order (<c>1061, 0, 0</c>, <c>0x0425</c>, CP 1257; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder EstonianSort { get; } = new(1061, 0, 0);

    /// <summary>Latvian sort order (<c>1062, 0, 0</c>, <c>0x0426</c>, CP 1257; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder LatvianSort { get; } = new(1062, 0, 0);

    /// <summary>Norwegian sort order (<c>1044, 0, 0</c>, <c>0x0414</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder NorwegianSort { get; } = new(1044, 0, 0);

    /// <summary>Finnish sort order (<c>1035, 0, 0</c>, <c>0x040B</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder FinnishSort { get; } = new(1035, 0, 0);

    /// <summary>Icelandic sort order (<c>1039, 0, 0</c>, <c>0x040F</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder IcelandicSort { get; } = new(1039, 0, 0);

    /// <summary>Polish sort order (<c>1045, 0, 0</c>, <c>0x0415</c>, CP 1250; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder PolishSort { get; } = new(1045, 0, 0);

    /// <summary>Hungarian sort order (<c>1038, 0, 0</c>, <c>0x040E</c>, CP 1250; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder HungarianSort { get; } = new(1038, 0, 0);

    /// <summary>French sort order (<c>1036, 0, 0</c>, <c>0x040C</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder FrenchSort { get; } = new(1036, 0, 0);

    /// <summary>Dutch sort order (<c>1043, 0, 0</c>, <c>0x0413</c>, CP 1252; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c>).</summary>
    public static TextSortOrder DutchSort { get; } = new(1043, 0, 0);

    /// <summary>Invalid-locale sentinel sort order (<c>65535, 0, 0</c>, <c>0xFFFF</c>, CP 0; <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c> <c>bad-ffff-cp1</c>).</summary>
    public static TextSortOrder InvalidLocaleSort { get; } = new(0xFFFF, 0, 0);

    public const ushort WesternCodePage = 1252;

    /// <summary>Whether <paramref name="order"/> is one of the recorded creation sort orders (<c>0x0409</c>, <c>0x040A</c>, <c>0x041D</c>, <c>0x0407</c>).</summary>
    public static bool IsSupportedSortOrder(TextSortOrder order) =>
        order == GeneralLegacySort || order == SpanishSort || order == SwedishSort || order == GermanSort;

    /// <summary>
    /// Resolves a requested <c>CompactDatabase</c> target sort order and ANSI code page to the page-0 code page
    /// ACE writes (<c>evidence/r-q51-codecs-props-compact/</c>, <c>evidence/r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb</c>:
    /// Czech writes 1250 even when ;CP=1252 is supplied, and Japanese writes 932 even when ;CP=1252 is supplied).
    /// </summary>
    public static bool TryResolveCompactTargetCodePage(TextSortOrder order, ushort requestedCodePage, out ushort writtenCodePage)
    {
        if (IsSupportedSortOrder(order) && requestedCodePage == WesternCodePage)
        {
            writtenCodePage = WesternCodePage;
            return true;
        }
        if (order == CzechSort && requestedCodePage is 1250 or WesternCodePage)
        {
            writtenCodePage = 1250;
            return true;
        }
        if (order == JapaneseSort && requestedCodePage is 932 or WesternCodePage)
        {
            writtenCodePage = 932;
            return true;
        }
        writtenCodePage = 0;
        return false;
    }

    /// <summary>Native ANSI code page recorded in page 0 offset <c>0x003C</c> for a recorded ACCDB creation locale.</summary>
    public static bool TryGetNativeCodePage(TextSortOrder order, out ushort codePage)
    {
        if (order == GeneralLegacySort || order == GeneralSort || order == SpanishSort
            || order == SwedishSort || order == GermanSort || order == DanishSort
            || order == UkEnglishSort || order == NorwegianSort || order == FinnishSort
            || order == IcelandicSort || order == FrenchSort || order == DutchSort)
        {
            codePage = WesternCodePage;
            return true;
        }
        if (order == CzechSort || order == PolishSort || order == HungarianSort) { codePage = 1250; return true; }
        if (order == JapaneseSort) { codePage = 932; return true; }
        if (order == RussianSort) { codePage = 1251; return true; }
        if (order == GreekSort) { codePage = 1253; return true; }
        if (order == TurkishSort) { codePage = 1254; return true; }
        if (order == LithuanianSort || order == EstonianSort || order == LatvianSort) { codePage = 1257; return true; }
        if (order == InvalidLocaleSort) { codePage = 0; return true; }
        codePage = 0;
        return false;
    }

    /// <summary>
    /// Selects the ACCDB file format for <c>dbVersion140</c> (<c>Option=256</c>) creation requests:
    /// only General (<c>0x0409</c>) upgrades to <see cref="FileFormat.Ace2010"/> (<c>14.0</c>); explicit
    /// non-General locales (<c>0x0809</c>, <c>0x0407</c>) remain <see cref="FileFormat.Ace2007"/> (<c>12.0</c>;
    /// <c>r-q62-ready-gate/create-locale-remaining-and-lu-accdb</c> <c>uk-full-256</c>, <c>de-full-256</c>).
    /// </summary>
    public static FileFormat ResolveOption256Format(TextSortOrder order) =>
        order == GeneralLegacySort || order == GeneralSort
            ? FileFormat.Ace2010
            : FileFormat.Ace2007;

    /// <summary>Whether <paramref name="format"/>, <paramref name="order"/>, and <paramref name="codePage"/> form a recorded creation tuple.</summary>
    public static bool IsSupportedCreateRequest(FileFormat format, TextSortOrder order, ushort codePage)
    {
        if (format == FileFormat.Ace2010)
        {
            return order == GeneralSort && codePage == WesternCodePage;
        }
        if (format == FileFormat.Jet4)
        {
            return ((IsSupportedSortOrder(order) || order == UkEnglishSort) && codePage == WesternCodePage)
                || (order == LithuanianSort && codePage == 1257);
        }
        if (format == FileFormat.Ace2007)
        {
            return order != GeneralSort && TryGetNativeCodePage(order, out ushort nativeCp) && codePage == nativeCp;
        }
        return false;
    }

    /// <summary>Create an ACCDB 2007 (<c>dbVersion120</c>) request for a recorded sort order and local timestamp (pass <c>0</c> codePage to select the locale's native ANSI code page).</summary>
    public static NewDatabaseRequest Accdb(TextSortOrder sortOrder, ushort codePage = 0, DateTime? localTimestamp = null)
    {
        DateTime ts = localTimestamp ?? DateTime.Now;
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        ushort resolvedCp = codePage != 0 ? codePage : (TryGetNativeCodePage(sortOrder, out ushort nativeCp) ? nativeCp : WesternCodePage);
        return new NewDatabaseRequest(FileFormat.Ace2007, sortOrder, resolvedCp, oaBits);
    }

    /// <summary>Create an ACCDB 2010 (<c>dbVersion140</c>, option 256, <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>) request for the given local timestamp.</summary>
    public static NewDatabaseRequest Accdb2010(DateTime? localTimestamp = null)
    {
        DateTime ts = localTimestamp ?? DateTime.Now;
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        return new NewDatabaseRequest(FileFormat.Ace2010, GeneralSort, WesternCodePage, oaBits);
    }

    /// <summary>Create a Jet 4 MDB (<c>dbVersion40</c>, option 64) request for a recorded sort order and local timestamp.</summary>
    public static NewDatabaseRequest Jet4Mdb(TextSortOrder sortOrder, ushort codePage = WesternCodePage, DateTime? localTimestamp = null)
    {
        DateTime ts = localTimestamp ?? DateTime.Now;
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        return new NewDatabaseRequest(FileFormat.Jet4, sortOrder, codePage, oaBits, IncrementComplexTypeUpdateUlp: false);
    }

    /// <summary>Create an ACCDB 2007 (<c>dbVersion120</c>) <c>dbLangGeneral</c> request for the given local timestamp.</summary>
    public static NewDatabaseRequest AccdbGeneral(DateTime? localTimestamp = null) => Accdb(GeneralLegacySort, WesternCodePage, localTimestamp);

    /// <summary>Create a Jet 4 MDB (<c>dbVersion40</c>, option 64, <c>r-q38-mdb-new-image</c>) <c>dbLangGeneral</c> request for the given local timestamp.</summary>
    public static NewDatabaseRequest Jet4MdbGeneral(DateTime? localTimestamp = null) => Jet4Mdb(GeneralLegacySort, WesternCodePage, localTimestamp);
}

/// <summary>
/// Synthesizes a complete empty database image purely through <see cref="CalcDb.Format"/> emitters
/// (W-07/new-database-image; II-16 §24): 42-page (172,032-byte) ACE 2007 ACCDB (<see cref="FileFormat.Ace2007"/>,
/// <c>dbVersion120</c>) or 19-page (77,824-byte) Jet 4 MDB (<see cref="FileFormat.Jet4"/>, <c>dbVersion40</c>,
/// <c>r-q38-mdb-new-image</c>, <c>r-fmt-1/create-mdb-empty</c>, <c>r-cat-1/create-mdb-empty</c>,
/// <c>r-cat-1/create-accdb-ext-v40</c>), both with <c>dbLangGeneral</c>. Produces 0 byte differences against native
/// ACE empty images when replayed with the same <see cref="NewDatabaseRequest.CreationDateBits"/>.
/// </summary>
public static class NewDatabaseSynthesizer
{
    /// <summary>Initial page count of an empty ACE 2007 ACCDB image (42 pages = 172,032 bytes).</summary>
    public const int Accdb2007PageCount = 42;

    /// <summary>Initial page count of an empty Jet 4 MDB image (19 pages = 77,824 bytes; <c>r-q38-mdb-new-image</c>).</summary>
    public const int Jet4MdbPageCount = 19;

    private const int Jet4InitialObjectCount = 8;

    private const byte SystemTableType = 0x53; // 'S'
    private const byte ComplexTableType = 0x4E; // 'N'

    // Built-in Jet/ACE 2-byte SIDs before XOR with the per-database RC4 SID keystream: observed in the four retained
    // empty ACCDB fixtures and the ten retained empty Jet 4 MDB images (r-q38-mdb-new-image, r-fmt-1-mdb-empty,
    // r-cat-1-mdb-empty, r-cat-1-accdb-ext-v40).
    private static readonly byte[] SidEngine = DefaultAdminSecurity.Engine.ToArray();
    private static readonly byte[] SidAdmin = DefaultAdminSecurity.Admin.ToArray();
    private static readonly byte[] SidUsers = DefaultAdminSecurity.Users.ToArray();
    private static readonly byte[] SidAdmins = DefaultAdminSecurity.Admins.ToArray();

    internal const int SystemObjectFlag = unchecked((int)0x80000000);
    internal const int ComplexTypeObjectFlag = unchecked((int)0x80030000);

    internal const int TablesContainerId = 0x0F000001;
    internal const int DatabasesContainerId = 0x0F000002;
    internal const int RelationshipsContainerId = 0x0F000003;
    internal const int MSysDbId = 0x10000000;

    internal sealed record ObjectSeed(
        int Id,
        int ParentId,
        string Name,
        short Type,
        int Flags,
        byte[]? PlaintextOwnerSid,
        bool UpdatePlusOneUlp = false);

    internal sealed record AceSeed(int ObjectId, byte[] PlaintextSid, int Acm, bool Inheritable);

    internal static readonly ObjectSeed[] InitialObjects =
    [
        new(TablesContainerId, 0x0F000000, "Tables", 3, SystemObjectFlag, SidEngine),
        new(DatabasesContainerId, 0x0F000000, "Databases", 3, SystemObjectFlag, SidEngine),
        new(RelationshipsContainerId, 0x0F000000, "Relationships", 3, SystemObjectFlag, SidEngine),
        new(MSysDbId, DatabasesContainerId, "MSysDb", 2, SystemObjectFlag, SidAdmin),
        new(2, TablesContainerId, "MSysObjects", 1, SystemObjectFlag, SidEngine),
        new(3, TablesContainerId, "MSysACEs", 1, SystemObjectFlag, SidEngine),
        new(4, TablesContainerId, "MSysQueries", 1, SystemObjectFlag, SidEngine),
        new(5, TablesContainerId, "MSysRelationships", 1, SystemObjectFlag, SidEngine),
        new(18, TablesContainerId, "MSysComplexColumns", 1, SystemObjectFlag, null),
        new(23, TablesContainerId, "MSysComplexType_UnsignedByte", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(25, TablesContainerId, "MSysComplexType_Short", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(27, TablesContainerId, "MSysComplexType_Long", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(29, TablesContainerId, "MSysComplexType_IEEESingle", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(31, TablesContainerId, "MSysComplexType_IEEEDouble", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(33, TablesContainerId, "MSysComplexType_GUID", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(35, TablesContainerId, "MSysComplexType_Decimal", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(37, TablesContainerId, "MSysComplexType_Text", 1, ComplexTypeObjectFlag, null, UpdatePlusOneUlp: true),
        new(39, TablesContainerId, "MSysComplexType_Attachment", 1, ComplexTypeObjectFlag, null),
    ];

    internal static readonly ObjectSeed[] Jet4InitialObjects = InitialObjects[..Jet4InitialObjectCount];

    internal static readonly AceSeed[] InitialAces =
    [
        new(2, SidAdmin, 0x00060000, false),
        new(18, SidAdmin, 0x00060000, false),
        new(23, SidAdmin, 0x00060000, false),
        new(25, SidAdmin, 0x00060000, false),
        new(27, SidAdmin, 0x00060000, false),
        new(29, SidAdmin, 0x00060000, false),
        new(31, SidAdmin, 0x00060000, false),
        new(33, SidAdmin, 0x00060000, false),
        new(35, SidAdmin, 0x00060000, false),
        new(37, SidAdmin, 0x00060000, false),
        new(39, SidAdmin, 0x00060000, false),
        new(3, SidAdmin, 0x00060000, false),
        new(4, SidAdmin, 0x00060000, false),
        new(5, SidAdmin, 0x000E0000, false),
        new(TablesContainerId, SidAdmins, 0x000F00FE, true),
        new(TablesContainerId, SidAdmin, 0x00060001, false),
        new(RelationshipsContainerId, SidAdmins, 0x000F00FE, true),
        new(RelationshipsContainerId, SidAdmin, 0x00060001, false),
        new(DatabasesContainerId, SidAdmin, 0x00060000, false),
        new(MSysDbId, SidAdmin, 0x0006000E, false),
        new(MSysDbId, SidUsers, 0x0000000E, false),
        new(4, SidUsers, 0x00000014, false),
        new(5, SidUsers, 0x00000014, false),
        new(2, SidUsers, 0x00000014, false),
        new(18, SidUsers, 0x00000014, false),
        new(23, SidUsers, 0x00000014, false),
        new(25, SidUsers, 0x00000014, false),
        new(27, SidUsers, 0x00000014, false),
        new(29, SidUsers, 0x00000014, false),
        new(31, SidUsers, 0x00000014, false),
        new(33, SidUsers, 0x00000014, false),
        new(35, SidUsers, 0x00000014, false),
        new(37, SidUsers, 0x00000014, false),
        new(39, SidUsers, 0x00000014, false),
        new(TablesContainerId, SidUsers, 0x000FFEFF, true),
        new(RelationshipsContainerId, SidUsers, 0x000FFFFF, true),
    ];

    // Jet 4 MDB carries only the 16 ACEs belonging to the 8 non-complex catalog objects, in the same slot order
    // (r-q38-mdb-new-image pages 10 and 18).
    internal static readonly AceSeed[] Jet4InitialAces = BuildJet4InitialAces();

    private static AceSeed[] BuildJet4InitialAces()
    {
        HashSet<int> jet4ObjectIds = [.. Jet4InitialObjects.Select(static o => o.Id)];
        return [.. InitialAces.Where(a => jet4ObjectIds.Contains(a.ObjectId))];
    }

    /// <summary>Synthesize the full database image as a single contiguous byte array.</summary>
    public static byte[] SynthesizeImage(NewDatabaseRequest request, FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        byte[][] pages = SynthesizePages(request, d);
        byte[] image = new byte[pages.Length * d.PageSize];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].CopyTo(image, i * d.PageSize);
        }
        return image;
    }

    /// <summary>Synthesize all pages of an empty Jet 4 MDB (19 pages) or ACE 2007/2010 ACCDB (42 pages) database.</summary>
    public static byte[][] SynthesizePages(NewDatabaseRequest request, FormatDescriptor? descriptor = null)
    {
        if (request.Format is not (FileFormat.Ace2007 or FileFormat.Ace2010 or FileFormat.Jet4))
        {
            throw new NotSupportedException($"NewDatabaseSynthesizer currently supports {FileFormat.Jet4}, {FileFormat.Ace2007}, and {FileFormat.Ace2010}, not {request.Format}.");
        }
        if (!NewDatabaseRequest.IsSupportedCreateRequest(request.Format, request.SortOrder, request.CodePage))
        {
            throw new NotSupportedException($"NewDatabaseSynthesizer does not have a retained creation record for {request.Format} {request.SortOrder} CP {request.CodePage}.");
        }

        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        uint sortTypeInfo = PackSortOrder(request.SortOrder);
        bool isJet4 = request.Format == FileFormat.Jet4;
        int pageCount = isJet4 ? Jet4MdbPageCount : Accdb2007PageCount;
        uint acesDataPage = isJet4 ? 18u : 41u;
        ReadOnlySpan<ObjectSeed> objects = isJet4 ? Jet4InitialObjects : InitialObjects;
        ReadOnlySpan<AceSeed> aces = isJet4 ? Jet4InitialAces : InitialAces;

        var pages = new byte[pageCount][];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i] = new byte[d.PageSize];
        }

        // Page 0: Database header + derived 2-byte SID RC4 keystream.
        Span<byte> sidKeystream = stackalloc byte[2];
        DatabaseHeaderEncoder.Encode(pages[0], request.Format, request.SortOrder, request.CodePage, request.CreationDateBits, d, sidKeystream);

        // Page 1: Global usage map (owner 1; slot 0 = free pages [pageCount..512), slot 1 = empty).
        DataPages.Initialize(pages[1], owner: 1, d);
        AppendMap(pages[1], MapDeclaration.EncodeInlineRange(0, (uint)pageCount, 512, d), d);
        AppendMap(pages[1], MapDeclaration.EncodeInline(0, [], d), d);

        // TableDefs & their usage maps.
        TableDefEncoder.Encode(pages[2], MSysObjectsSpec(sortTypeInfo, (uint)objects.Length), d);
        WriteUsageMapPage(pages[6], d,
            [17], [17], // table owned/free
            [], [], [], [], [], [], [], [], [], [], [], [], [], [], // 7 LVAL columns x (owned, free)
            [7], [8]); // 2 physical indexes

        TableDefEncoder.Encode(pages[3], MSysAcesSpec(sortTypeInfo, (uint)aces.Length, (uint)objects.Length), d);
        WriteUsageMapPage(pages[9], d, [acesDataPage], [acesDataPage], [10]);

        TableDefEncoder.Encode(pages[4], MSysQueriesSpec(sortTypeInfo), d);
        WriteUsageMapPage(pages[11], d, [], [], [], [], [12]);

        TableDefEncoder.Encode(pages[5], MSysRelationshipsSpec(sortTypeInfo), d);
        WriteUsageMapPage(pages[13], d, [], [], [14], [15], [16]);

        if (!isJet4)
        {
            TableDefEncoder.Encode(pages[18], MSysComplexColumnsSpec(sortTypeInfo), d);
            WriteUsageMapPage(pages[19], d, [], [], [20], [21], [22]);

            WriteComplexScalarTable(pages, 23, 24, NativeTypes.Byte, sortTypeInfo, flags: 0x03, length: 1, isVariable: false, d);
            WriteComplexScalarTable(pages, 25, 26, NativeTypes.Integer, sortTypeInfo, flags: 0x03, length: 2, isVariable: false, d);
            WriteComplexScalarTable(pages, 27, 28, NativeTypes.Long, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            WriteComplexScalarTable(pages, 29, 30, NativeTypes.Single, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            WriteComplexScalarTable(pages, 31, 32, NativeTypes.Double, sortTypeInfo, flags: 0x03, length: 8, isVariable: false, d);
            WriteComplexScalarTable(pages, 33, 34, NativeTypes.Guid, sortTypeInfo, flags: 0x03, length: 16, isVariable: false, d);
            // Decimal complex type: precision 18, scale 0 (TypeInfo = 0x00000012), variable flag 0x02, declared length 9.
            WriteComplexScalarTable(pages, 35, 36, NativeTypes.Numeric, typeInfo: 0x00000012u, flags: 0x02, length: 9, isVariable: true, d);
            WriteComplexScalarTable(pages, 37, 38, NativeTypes.Text, sortTypeInfo, flags: 0x02, length: 510, isVariable: true, d);

            TableDefEncoder.Encode(pages[39], MSysComplexAttachmentSpec(sortTypeInfo), d);
            WriteUsageMapPage(pages[40], d, [], [], [], [], [], []);
        }

        // Decode the synthesized MSysObjects and MSysACEs TableDefs so row & index encoding uses the single schema path.
        TableDefinition objectsDef = DecodeSinglePageTableDef(pages[2], 2, d);
        TableDefinition acesDef = DecodeSinglePageTableDef(pages[3], 3, d);

        // Page 17: MSysObjects data page (8 rows in Jet 4 MDB, 18 rows in ACCDB).
        WriteMSysObjectsDataPage(pages[17], objectsDef, objects, request, sidKeystream, d);

        // MSysACEs data page: page 18 (16 rows) in Jet 4 MDB, page 41 (36 rows) in ACCDB.
        WriteMSysAcesDataPage(pages[acesDataPage], acesDef, aces, sidKeystream, d);

        // Index leaf pages (3 populated + 4 empty in Jet 4 MDB, + 3 complex empty in ACCDB).
        WriteMSysObjectsParentIdNameIndex(pages[7], request.SortOrder, objects, d);
        WriteMSysObjectsIdIndex(pages[8], objects, d);
        WriteMSysAcesObjectIdIndex(pages[10], aces, acesDataPage, d);

        IndexPages.InitializeLeaf(pages[12], owner: 4, d);
        IndexPages.InitializeLeaf(pages[14], owner: 5, d);
        IndexPages.InitializeLeaf(pages[15], owner: 5, d);
        IndexPages.InitializeLeaf(pages[16], owner: 5, d);
        if (!isJet4)
        {
            IndexPages.InitializeLeaf(pages[20], owner: 18, d);
            IndexPages.InitializeLeaf(pages[21], owner: 18, d);
            IndexPages.InitializeLeaf(pages[22], owner: 18, d);
        }

        return pages;
    }

    internal static uint PackSortOrder(TextSortOrder order) =>
        (uint)order.Identifier | ((uint)order.Reserved << 16) | ((uint)(byte)order.Version << 24);

    internal static void WriteUsageMapPage(Span<byte> page, FormatDescriptor d, params uint[][] slotPages) => MapPages.Initialize(page, slotPages, d);

    private static void AppendMap(Span<byte> page, byte[] mapBytes, FormatDescriptor d)
    {
        if (!DataPages.TryAppendRow(page, mapBytes, d, out _, out string? failure))
        {
            throw new InvalidOperationException($"Failed to append usage map row: {failure}");
        }
    }

    internal static void WriteComplexScalarTable(
        IList<byte[]> pages,
        uint tdefPage,
        uint mapPage,
        byte typeCode,
        uint typeInfo,
        byte flags,
        ushort length,
        bool isVariable,
        FormatDescriptor d)
    {
        var spec = new TableDefSpec(
            TableType: ComplexTableType,
            RowCount: 0,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: isVariable ? (ushort)1 : (ushort)0,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: [new ColumnSpec("Value", typeCode, 0, 0, 0, typeInfo, flags, 0x00, 0, length)],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(pages[(int)tdefPage], spec, d);
        WriteUsageMapPage(pages[(int)mapPage], d, [], []);
    }

    internal static TableDefinition DecodeSinglePageTableDef(byte[] pageBytes, uint pageNumber, FormatDescriptor d)
    {
        ReadOnlyMemory<byte> mem = pageBytes;
        TableDefSegmentView? stream = TableDefSegmentView.Open(pageNumber, p => p == pageNumber ? mem : null, d, 1, out string? streamFailure);
        if (stream is null)
        {
            throw new InvalidOperationException($"Synthesized TableDef page {pageNumber} failed segment open: {streamFailure}");
        }
        TableDefinition? def = TableDefDecoder.Decode(stream, pageNumber, d, out string? decodeFailure);
        return def ?? throw new InvalidOperationException($"Synthesized TableDef page {pageNumber} failed decode: {decodeFailure}");
    }

    private static void WriteMSysObjectsDataPage(
        Span<byte> page,
        TableDefinition def,
        ReadOnlySpan<ObjectSeed> objects,
        NewDatabaseRequest request,
        ReadOnlySpan<byte> sidKeystream,
        FormatDescriptor d)
    {
        DataPages.Initialize(page, owner: 2, d);
        byte[] dateCreate = EncodeUInt64LE(request.CreationDateBits);
        byte[] dateUpdateSame = dateCreate;
        byte[] dateUpdatePlus1 = EncodeUInt64LE(request.IncrementComplexTypeUpdateUlp ? request.CreationDateBits + 1 : request.CreationDateBits);

        foreach (ObjectSeed row in objects)
        {
            if (!TextCodec.TryEncode(row.Name, unicodeCompression: false, out byte[]? nameBytes, out string? textFailure) || nameBytes is null)
            {
                throw new InvalidOperationException($"Failed to encode catalog name '{row.Name}': {textFailure}");
            }

            // Column order matches MSysObjects TableDef alphabetical column blocks:
            // 0:Connect, 1:Database, 2:DateCreate, 3:DateUpdate, 4:Flags, 5:ForeignName, 6:Id,
            // 7:Lv, 8:LvExtra, 9:LvModule, 10:LvProp, 11:Name, 12:Owner, 13:ParentId,
            // 14:RmtInfoLong, 15:RmtInfoShort, 16:Type.
            EncodedField[] fields =
            [
                EncodedField.Null,
                EncodedField.Null,
                EncodedField.OfBytes(dateCreate),
                EncodedField.OfBytes(row.UpdatePlusOneUlp ? dateUpdatePlus1 : dateUpdateSame),
                EncodedField.OfBytes(EncodeInt32LE(row.Flags)),
                EncodedField.Null,
                EncodedField.OfBytes(EncodeInt32LE(row.Id)),
                EncodedField.Null,
                EncodedField.Null,
                EncodedField.Null,
                EncodedField.Null,
                EncodedField.OfBytes(nameBytes),
                row.PlaintextOwnerSid is { } sid ? EncodedField.OfBytes(DefaultAdminSecurity.Mask(sid, sidKeystream)) : EncodedField.Null,
                EncodedField.OfBytes(EncodeInt32LE(row.ParentId)),
                EncodedField.Null,
                EncodedField.Null,
                EncodedField.OfBytes(EncodeInt16LE(row.Type)),
            ];

            if (!RowEncoder.TryEncode(def, fields, d, out byte[]? body, out string? rowFailure) || body is null)
            {
                throw new InvalidOperationException($"Failed to encode MSysObjects row '{row.Name}': {rowFailure}");
            }
            if (!DataPages.TryAppendRow(page, body, d, out _, out string? pageFailure))
            {
                throw new InvalidOperationException($"Failed to append MSysObjects row '{row.Name}': {pageFailure}");
            }
        }
    }

    private static void WriteMSysAcesDataPage(
        Span<byte> page,
        TableDefinition def,
        ReadOnlySpan<AceSeed> aces,
        ReadOnlySpan<byte> sidKeystream,
        FormatDescriptor d)
    {
        DataPages.Initialize(page, owner: 3, d);
        foreach (AceSeed ace in aces)
        {
            // Column order matches MSysACEs TableDef alphabetical column blocks:
            // 0:ACM, 1:FInheritable, 2:ObjectId, 3:SID.
            EncodedField[] fields =
            [
                EncodedField.OfBytes(EncodeInt32LE(ace.Acm)),
                EncodedField.OfBoolean(ace.Inheritable),
                EncodedField.OfBytes(EncodeInt32LE(ace.ObjectId)),
                EncodedField.OfBytes(DefaultAdminSecurity.Mask(ace.PlaintextSid, sidKeystream)),
            ];

            if (!RowEncoder.TryEncode(def, fields, d, out byte[]? body, out string? rowFailure) || body is null)
            {
                throw new InvalidOperationException($"Failed to encode MSysACEs row for object {ace.ObjectId}: {rowFailure}");
            }
            if (!DataPages.TryAppendRow(page, body, d, out _, out string? pageFailure))
            {
                throw new InvalidOperationException($"Failed to append MSysACEs row for object {ace.ObjectId}: {pageFailure}");
            }
        }
    }

    private static void WriteMSysObjectsParentIdNameIndex(Span<byte> page, TextSortOrder sortOrder, ReadOnlySpan<ObjectSeed> objects, FormatDescriptor d)
    {
        IndexPages.InitializeLeaf(page, owner: 2, d);

        var entries = new List<byte[]>(objects.Length);
        int maxTextPayload = Math.Max(SortDescriptors.GeneralLegacy.MaxPayloadBytes, SortDescriptors.General.MaxPayloadBytes);
        byte[] scratch = new byte[IndexKeys.MaxFieldBytes + 1 + maxTextPayload + d.IndexPage.LeafTrailerBytes];
        for (int slot = 0; slot < objects.Length; slot++)
        {
            ObjectSeed row = objects[slot];
            if (!IndexKeys.TryWriteField(scratch, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: row.ParentId), out int n1))
            {
                throw new InvalidOperationException("Failed to encode ParentId index key.");
            }
            if (!TryEncodeLocaleTextKey(sortOrder, row.Name.AsSpan(), ascending: true, scratch.AsSpan(n1), out int n2))
            {
                throw new InvalidOperationException($"Failed to encode Name index key for '{row.Name}' under {sortOrder}.");
            }
            int len = n1 + n2;
            WriteLeafTrailer(scratch.AsSpan(len, 4), dataPage: 17, slot: (byte)slot);
            entries.Add(scratch.AsSpan(0, len + 4).ToArray());
        }
        entries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        if (!IndexPages.TryWriteEntries(page, entries, prefixLength: 0, d, out string? failure))
        {
            throw new InvalidOperationException($"Failed to write MSysObjects.ParentIdName index page: {failure}");
        }
    }

    /// <summary>
    /// Encodes a non-null Text/Memo index key field (direction marker + payload) for the General family
    /// (<c>1033/0, 1033/1, 1033/-1</c>) and the recorded non-General locales:
    /// <list type="bullet">
    ///   <item>German (<c>1031/0</c>, <c>r-q53-conv-abspos-subq-loc/createdb-german-0407-*</c>, <c>qualified.md</c> R-SORT-3): identical to General Legacy on ASCII and recorded German letters (<c>ä/Ä, ö/Ö, ü/Ü, ß</c>).</item>
    ///   <item>Spanish Traditional (<c>1034/0</c>, <c>r-q51-codecs-props-compact/locale-create-spanish-*</c>, <c>compact-dstlocale-spanish-*</c>): General Legacy weights with the recorded <c>ch</c> digraph weight <c>0x4E 0x04</c> (refuses unrecorded Spanish-special <c>ll</c>/<c>ñ</c> or non-ASCII characters).</item>
    ///   <item>Swedish/Finnish (<c>1053/0</c>, <c>r-q53-conv-abspos-subq-loc/createdb-swedish-041d-*</c>): General Legacy weights with the recorded Swedish primary weights <c>å/Å -> 0x79 0x05</c>, <c>ä/Ä -> 0x79 0x07</c>, <c>ö/Ö -> 0x79 0x08</c> (refuses other non-ASCII characters).</item>
    ///   <item>Czech (<c>1029/0</c>, <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c> p7): General Legacy ASCII with <c>ch -> 0x58 0x03</c>; refuses unrecorded <c>Ch</c>/<c>CH</c> and non-ASCII.</item>
    ///   <item>Turkish (<c>1055/0</c>, <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c> p7): General Legacy ASCII with <c>I -> 0x58 0x06</c> (<c>i</c> stays <c>0x59</c>); refuses non-ASCII.</item>
    ///   <item>Lithuanian (<c>1063/0</c>, <c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c> p7): General Legacy ASCII with <c>y -> 0x5A 0x02</c>; refuses unrecorded <c>Y</c> and non-ASCII.</item>
    ///   <item>Japanese (<c>1041/0</c>), Russian (<c>1049/0</c>), Greek (<c>1032/0</c>), Danish (<c>1030/0</c>) (<c>r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c> p7): General Legacy on recorded ASCII; refuses non-ASCII and unrecorded Danish <c>aa</c>.</item>
    /// </list>
    /// </summary>
    public static bool TryEncodeLocaleTextKey(TextSortOrder sortOrder, ReadOnlySpan<char> text, bool ascending, Span<byte> destination, out int written)
    {
        written = 0;
        if (SortDescriptors.For(sortOrder, out _) is { } generalSort)
        {
            return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, generalSort), ascending, KeyValue.OfText(text.ToArray()), out written);
        }

        // Trim indexed prefix (255 code units) and trailing U+0020 spaces per II-05 §6 / TextKeyExtent.IndexedPrefix.
        int len = Math.Min(text.Length, 255);
        while (len > 0 && text[len - 1] == ' ')
        {
            len--;
        }
        ReadOnlySpan<char> trimmed = text[..len];

        if (sortOrder == NewDatabaseRequest.GermanSort)
        {
            foreach (char c in trimmed)
            {
                if (c >= 0x80 && c is not ('ä' or 'Ä' or 'ö' or 'Ö' or 'ü' or 'Ü' or 'ß' or 'å' or 'č' or 'あ' or 'ア' or '亜'))
                {
                    return false;
                }
            }
            return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
        }

        if (sortOrder == NewDatabaseRequest.SpanishSort)
        {
            // Verify every character is ASCII and contains no unrecorded Spanish 'll' digraph.
            bool hasCh = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c >= 0x80)
                {
                    return false;
                }
                if (i + 1 < trimmed.Length)
                {
                    char next = trimmed[i + 1];
                    if ((c is 'c' or 'C') && (next is 'h' or 'H'))
                    {
                        hasCh = true;
                    }
                    else if ((c is 'l' or 'L') && (next is 'l' or 'L'))
                    {
                        return false; // 'll' Spanish Traditional weight bytes are not retained in any kept-page record.
                    }
                }
            }
            if (!hasCh)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.SwedishSort)
        {
            bool hasSwedishSpecial = false;
            bool hasNonAsciiGeneral = false;
            foreach (char c in trimmed)
            {
                if (c is 'å' or 'Å' or 'ä' or 'Ä' or 'ö' or 'Ö')
                {
                    hasSwedishSpecial = true;
                }
                else if (c is 'w' or 'W')
                {
                    // Swedish Traditional (1053/0) tailors W with V; no retained kept-page record decides Swedish 'w'/'W' weight bytes.
                    return false;
                }
                else if (c is 'č' or 'ß' or 'あ' or 'ア' or '亜')
                {
                    // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 sv-128 P44): non-Swedish tokens encode with GeneralLegacy.
                    hasNonAsciiGeneral = true;
                }
                else if (c >= 0x80)
                {
                    return false;
                }
            }
            if (!hasSwedishSpecial)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            if (hasNonAsciiGeneral)
            {
                return false;
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.CzechSort)
        {
            bool hasOverride = false;
            bool hasNonAsciiGeneral = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c is 'č' or 'ä' or 'ö')
                {
                    hasOverride = true;
                    continue;
                }
                if (c is 'å' or 'ß' or 'あ' or 'ア' or '亜')
                {
                    // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 cz-1250-128 P44): non-Czech tokens encode with GeneralLegacy.
                    hasNonAsciiGeneral = true;
                    continue;
                }
                if (c >= 0x80)
                {
                    return false;
                }
                if (i + 1 < trimmed.Length && (c is 'c' or 'C') && (trimmed[i + 1] is 'h' or 'H'))
                {
                    if (c != 'c' || trimmed[i + 1] != 'h')
                    {
                        return false; // Only lowercase 'ch' (0x58 0x03) is recorded in r-q60-ready-gate/locale-v256-and-extra-locales-accdb p7.
                    }
                    hasOverride = true;
                }
            }
            if (!hasOverride)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            if (hasNonAsciiGeneral)
            {
                return false;
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.JapaneseSort)
        {
            bool hasKanjiOverride = false;
            bool hasNonAsciiGeneral = false;
            foreach (char c in trimmed)
            {
                if (c == '亜')
                {
                    hasKanjiOverride = true;
                }
                else if (c is 'ä' or 'ö' or 'å' or 'č' or 'ß' or 'あ' or 'ア')
                {
                    // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 jp-932-128 P44): Kana and European tokens encode with GeneralLegacy.
                    hasNonAsciiGeneral = true;
                }
                else if (c >= 0x80)
                {
                    return false;
                }
            }
            if (!hasKanjiOverride)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            if (hasNonAsciiGeneral)
            {
                return false;
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.TurkishSort)
        {
            bool hasCapitalI = false;
            foreach (char c in trimmed)
            {
                if (c >= 0x80)
                {
                    return false;
                }
                if (c == 'I')
                {
                    hasCapitalI = true;
                }
            }
            if (!hasCapitalI)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.LithuanianSort)
        {
            bool hasLowerY = false;
            foreach (char c in trimmed)
            {
                if (c >= 0x80 || c == 'Y')
                {
                    return false;
                }
                if (c == 'y')
                {
                    hasLowerY = true;
                }
            }
            if (!hasLowerY)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.HungarianSort)
        {
            bool hasTy = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c >= 0x80)
                {
                    return false;
                }
                if (i + 1 < trimmed.Length)
                {
                    char u1 = char.ToUpperInvariant(c);
                    char u2 = char.ToUpperInvariant(trimmed[i + 1]);
                    if ((c is 't' or 'T') && trimmed[i + 1] == 'y')
                    {
                        hasTy = true;
                        i++;
                        continue;
                    }
                    if ((u1 == 'T' && u2 == 'Y')
                        || (u1 == 'C' && u2 == 'S')
                        || (u1 == 'D' && u2 == 'Z')
                        || (u1 == 'G' && u2 == 'Y')
                        || (u1 == 'L' && u2 == 'Y')
                        || (u1 == 'N' && u2 == 'Y')
                        || (u1 == 'S' && u2 == 'Z')
                        || (u1 == 'Z' && u2 == 'S'))
                    {
                        return false; // Unrecorded Hungarian digraph weight bytes.
                    }
                }
            }
            if (!hasTy)
            {
                return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
            }
            return TryEncodePrimaryWithOverrides(trimmed, sortOrder, ascending, destination, out written);
        }

        if (sortOrder == NewDatabaseRequest.RussianSort
            || sortOrder == NewDatabaseRequest.GreekSort
            || sortOrder == NewDatabaseRequest.DanishSort
            || sortOrder == NewDatabaseRequest.NorwegianSort
            || sortOrder == NewDatabaseRequest.DutchSort
            || sortOrder == NewDatabaseRequest.UkEnglishSort
            || sortOrder == NewDatabaseRequest.EstonianSort
            || sortOrder == NewDatabaseRequest.LatvianSort
            || sortOrder == NewDatabaseRequest.FinnishSort
            || sortOrder == NewDatabaseRequest.IcelandicSort
            || sortOrder == NewDatabaseRequest.PolishSort
            || sortOrder == NewDatabaseRequest.FrenchSort
            || sortOrder == NewDatabaseRequest.InvalidLocaleSort)
        {
            bool refuseAa = sortOrder == NewDatabaseRequest.DanishSort || sortOrder == NewDatabaseRequest.NorwegianSort;
            bool refuseIj = sortOrder == NewDatabaseRequest.DutchSort;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c >= 0x80)
                {
                    return false;
                }
                if (refuseAa && i + 1 < trimmed.Length && (c is 'a' or 'A') && (trimmed[i + 1] is 'a' or 'A'))
                {
                    return false; // Danish/Norwegian 'aa' digraph weight bytes are not retained in any kept-page record.
                }
                if (refuseIj && i + 1 < trimmed.Length && (c is 'i' or 'I') && (trimmed[i + 1] is 'j' or 'J'))
                {
                    return false; // Dutch 'ij' digraph weight bytes are not retained in any kept-page record.
                }
            }
            return IndexKeys.TryWriteField(destination, new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy), ascending, KeyValue.OfText(trimmed.ToArray()), out written);
        }

        return false;
    }

    private static bool TryEncodePrimaryWithOverrides(ReadOnlySpan<char> trimmed, TextSortOrder sortOrder, bool ascending, Span<byte> destination, out int written)
    {
        written = 0;
        if (destination.Length < 4)
        {
            return false;
        }
        var legacyCodec = new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy);
        int p = 0;
        destination[p++] = ascending ? (byte)0x7F : (byte)0x80;
        Span<byte> unitBuf = stackalloc byte[32];
        char[] single = new char[1];
        bool isSpanish = sortOrder == NewDatabaseRequest.SpanishSort;
        bool isSwedish = sortOrder == NewDatabaseRequest.SwedishSort;
        bool isCzech = sortOrder == NewDatabaseRequest.CzechSort;
        bool isJapanese = sortOrder == NewDatabaseRequest.JapaneseSort;
        bool isTurkish = sortOrder == NewDatabaseRequest.TurkishSort;
        bool isLithuanian = sortOrder == NewDatabaseRequest.LithuanianSort;
        bool isHungarian = sortOrder == NewDatabaseRequest.HungarianSort;
        Span<byte> secondary = trimmed.Length <= 255 ? stackalloc byte[255] : new byte[trimmed.Length];
        int secLen = 0;
        int lastNonPlaceholder = -1;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (isHungarian && (c is 't' or 'T') && i + 1 < trimmed.Length && trimmed[i + 1] == 'y')
            {
                // r-q62-ready-gate/create-locale-remaining-and-lu-accdb (3cdb3850c2.a1 hu-full-128 p7): 'ty'/'Ty' -> 6E 06.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x6E;
                destination[p++] = 0x06;
                secondary[secLen++] = 0x02;
                i++;
                continue;
            }
            if (isSpanish && (c is 'c' or 'C') && i + 1 < trimmed.Length && (trimmed[i + 1] is 'h' or 'H'))
            {
                // r-q51-codecs-props-compact/locale-create-spanish-accdb p7/p45 & compact-dstlocale-spanish-accdb p44: 'ch' -> 4E 04.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x4E;
                destination[p++] = 0x04;
                secondary[secLen++] = 0x02;
                i++;
                continue;
            }
            if (isCzech && c == 'c' && i + 1 < trimmed.Length && trimmed[i + 1] == 'h')
            {
                // r-q60-ready-gate/locale-v256-and-extra-locales-accdb (after-cz-1250/1252 p7): 'ch' -> 58 03.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x58;
                destination[p++] = 0x03;
                secondary[secLen++] = 0x02;
                i++;
                continue;
            }
            if (isCzech && c == 'č')
            {
                // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 cz-1250-128 P44): 'č' -> 4E 03.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x4E;
                destination[p++] = 0x03;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isCzech && c is 'ä' or 'ö')
            {
                // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 cz-1250-128 P44): 'ä' -> 4A (sec 05), 'ö' -> 64 (sec 05).
                if (p + 1 > destination.Length) return false;
                destination[p++] = c == 'ä' ? (byte)0x4A : (byte)0x64;
                lastNonPlaceholder = secLen;
                secondary[secLen++] = 0x05;
                continue;
            }
            if (isJapanese && c == '亜')
            {
                // r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1 jp-932-128 P44): '亜' -> 81 08.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x81;
                destination[p++] = 0x08;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isTurkish && c == 'I')
            {
                // r-q60-ready-gate/locale-v256-and-extra-locales-accdb (after-tr-1254/1252 p7): 'I' -> 58 06 ('i' stays 59).
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x58;
                destination[p++] = 0x06;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isLithuanian && c == 'y')
            {
                // r-q60-ready-gate/locale-v256-and-extra-locales-accdb (after-lt-1257/1252 p7): 'y' -> 5A 02.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x5A;
                destination[p++] = 0x02;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isSwedish && c is 'å' or 'Å')
            {
                // r-q53-conv-abspos-subq-loc/createdb-swedish-041d-accdb p45: 'å' -> 79 05.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x79;
                destination[p++] = 0x05;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isSwedish && c is 'ä' or 'Ä')
            {
                // r-q53-conv-abspos-subq-loc/createdb-swedish-041d-accdb p45: 'ä' -> 79 07.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x79;
                destination[p++] = 0x07;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (isSwedish && c is 'ö' or 'Ö')
            {
                // r-q53-conv-abspos-subq-loc/createdb-swedish-041d-accdb p45: 'ö' -> 79 08.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x79;
                destination[p++] = 0x08;
                secondary[secLen++] = 0x02;
                continue;
            }
            if (c == ' ')
            {
                // General Legacy primary weight for internal U+0020 space is 0x07 0x02 (third_party/jackcess/index_codes_genleg.txt);
                // cannot pass single ' ' to IndexKeys.TryWriteField because TextKeys.KeyUnits trims trailing spaces.
                if (p + 2 > destination.Length) return false;
                destination[p++] = 0x07;
                destination[p++] = 0x02;
                secondary[secLen++] = 0x02;
                continue;
            }
            // Encode single ASCII character through GeneralLegacy and extract its primary bytes between marker 0x7F and level terminator 0x01 0x00.
            single[0] = c;
            if (!IndexKeys.TryWriteField(unitBuf, legacyCodec, ascending: true, KeyValue.OfText(single), out int n, TextKeyExtent.WholeSeekArgument)
                || n < 3 || unitBuf[0] != 0x7F || unitBuf[n - 2] != 0x01 || unitBuf[n - 1] != 0x00)
            {
                return false; // Character carries secondary/unprintable weights not supported in override path.
            }
            int primaryLen = n - 3;
            if (p + primaryLen > destination.Length)
            {
                return false;
            }
            unitBuf.Slice(1, primaryLen).CopyTo(destination[p..]);
            p += primaryLen;
            secondary[secLen++] = 0x02;
        }

        int usedSec = lastNonPlaceholder >= 0 ? lastNonPlaceholder + 1 : 0;
        int trailerBytes = 1 + usedSec + 1 + (ascending ? 0 : 1);
        if (p + trailerBytes > destination.Length)
        {
            return false;
        }
        destination[p++] = 0x01;
        if (usedSec > 0)
        {
            secondary[..usedSec].CopyTo(destination[p..]);
            p += usedSec;
        }
        destination[p++] = 0x00;
        if (!ascending)
        {
            for (int i = 1; i < p; i++)
            {
                destination[i] = (byte)~destination[i];
            }
            destination[p++] = 0x00;
        }
        written = p;
        return true;
    }

    private static void WriteMSysObjectsIdIndex(Span<byte> page, ReadOnlySpan<ObjectSeed> objects, FormatDescriptor d)
    {
        IndexPages.InitializeLeaf(page, owner: 2, d);
        var entries = new List<byte[]>(objects.Length);
        byte[] scratch = new byte[IndexKeys.MaxFieldBytes + d.IndexPage.LeafTrailerBytes];
        for (int slot = 0; slot < objects.Length; slot++)
        {
            ObjectSeed row = objects[slot];
            if (!IndexKeys.TryWriteField(scratch, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: row.Id), out int n))
            {
                throw new InvalidOperationException("Failed to encode Id index key.");
            }
            WriteLeafTrailer(scratch.AsSpan(n, 4), dataPage: 17, slot: (byte)slot);
            entries.Add(scratch.AsSpan(0, n + 4).ToArray());
        }
        entries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        if (!IndexPages.TryWriteEntries(page, entries, prefixLength: 0, d, out string? failure))
        {
            throw new InvalidOperationException($"Failed to write MSysObjects.Id index page: {failure}");
        }
    }

    private static void WriteMSysAcesObjectIdIndex(Span<byte> page, ReadOnlySpan<AceSeed> aces, uint acesDataPage, FormatDescriptor d)
    {
        IndexPages.InitializeLeaf(page, owner: 3, d);
        var entries = new List<byte[]>(aces.Length);
        byte[] scratch = new byte[IndexKeys.MaxFieldBytes + d.IndexPage.LeafTrailerBytes];
        for (int slot = 0; slot < aces.Length; slot++)
        {
            AceSeed ace = aces[slot];
            if (!IndexKeys.TryWriteField(scratch, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: ace.ObjectId), out int n))
            {
                throw new InvalidOperationException("Failed to encode MSysACEs.ObjectId index key.");
            }
            WriteLeafTrailer(scratch.AsSpan(n, 4), dataPage: acesDataPage, slot: (byte)slot);
            entries.Add(scratch.AsSpan(0, n + 4).ToArray());
        }
        entries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        if (!IndexPages.TryWriteEntries(page, entries, prefixLength: 0, d, out string? failure))
        {
            throw new InvalidOperationException($"Failed to write MSysACEs.ObjectId index page: {failure}");
        }
    }

    internal static void WriteLeafTrailer(Span<byte> trailer, uint dataPage, byte slot)
    {
        trailer[0] = (byte)(dataPage >> 16);
        trailer[1] = (byte)(dataPage >> 8);
        trailer[2] = (byte)dataPage;
        trailer[3] = slot;
    }

    internal static byte[] EncodeInt16LE(short value)
    {
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(bytes, value);
        return bytes;
    }

    internal static byte[] EncodeInt32LE(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    internal static byte[] EncodeUInt64LE(ulong value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return bytes;
    }

    internal static TableDefSpec MSysObjectsSpec(uint sortTypeInfo, uint rowCount) => new(
        TableType: SystemTableType,
        RowCount: rowCount,
        AutoNumber: 0,
        MaxColumns: 17,
        VariableColumns: 11,
        OwnedMap: new RowLocator(6, 0),
        FreeMap: new RowLocator(6, 1),
        Columns:
        [
            new("Connect", NativeTypes.Memo, 9, 3, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("Database", NativeTypes.Memo, 8, 2, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("DateCreate", NativeTypes.DateTime, 4, 1, 0, sortTypeInfo, 0x13, 0x00, 10, 8),
            new("DateUpdate", NativeTypes.DateTime, 5, 1, 0, sortTypeInfo, 0x13, 0x00, 18, 8),
            new("Flags", NativeTypes.Long, 7, 2, 0, sortTypeInfo, 0x13, 0x00, 26, 4),
            new("ForeignName", NativeTypes.Text, 10, 4, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("Id", NativeTypes.Long, 0, 0, 0, sortTypeInfo, 0x13, 0x00, 0, 4),
            new("Lv", NativeTypes.Ole, 13, 7, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("LvExtra", NativeTypes.Ole, 16, 10, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("LvModule", NativeTypes.Ole, 15, 9, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("LvProp", NativeTypes.Ole, 14, 8, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("Name", NativeTypes.Text, 2, 0, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("Owner", NativeTypes.Binary, 6, 1, 0, sortTypeInfo, 0x32, 0x00, 0, 510),
            new("ParentId", NativeTypes.Long, 1, 0, 0, sortTypeInfo, 0x13, 0x00, 4, 4),
            new("RmtInfoLong", NativeTypes.Ole, 12, 6, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("RmtInfoShort", NativeTypes.Binary, 11, 5, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("Type", NativeTypes.Integer, 3, 1, 0, sortTypeInfo, 0x13, 0x00, 8, 2),
        ],
        PhysicalIndexes:
        [
            new([new(1, true, 0x01), new(2, true, 0x01)], new RowLocator(6, 16), 7, 0x81, EntryCount: 0, UniqueEntryCount: rowCount),
            new([new(0, true, 0x01)], new RowLocator(6, 17), 8, 0x81, EntryCount: 0, UniqueEntryCount: rowCount),
        ],
        LogicalIndexes:
        [
            new("Id", 1, 1, IndexType: 1),
            new("ParentIdName", 0, 0, IndexType: 0),
        ],
        LvalColumnMaps:
        [
            new(9, new RowLocator(6, 4), new RowLocator(6, 5)),
            new(8, new RowLocator(6, 2), new RowLocator(6, 3)),
            new(13, new RowLocator(6, 8), new RowLocator(6, 9)),
            new(16, new RowLocator(6, 14), new RowLocator(6, 15)),
            new(15, new RowLocator(6, 12), new RowLocator(6, 13)),
            new(14, new RowLocator(6, 10), new RowLocator(6, 11)),
            new(12, new RowLocator(6, 6), new RowLocator(6, 7)),
        ]);

    internal static TableDefSpec MSysAcesSpec(uint sortTypeInfo, uint rowCount, uint uniqueObjectCount) => new(
        TableType: SystemTableType,
        RowCount: rowCount,
        AutoNumber: 0,
        MaxColumns: 4,
        VariableColumns: 1,
        OwnedMap: new RowLocator(9, 0),
        FreeMap: new RowLocator(9, 1),
        Columns:
        [
            new("ACM", NativeTypes.Long, 2, 1, 0, sortTypeInfo, 0x13, 0x00, 4, 4),
            new("FInheritable", NativeTypes.Boolean, 3, 1, 0, sortTypeInfo, 0x13, 0x00, 0, 1),
            new("ObjectId", NativeTypes.Long, 0, 0, 0, sortTypeInfo, 0x13, 0x00, 0, 4),
            new("SID", NativeTypes.Binary, 1, 0, 0, sortTypeInfo, 0x32, 0x00, 0, 510),
        ],
        PhysicalIndexes:
        [
            new([new(0, true, 0x01)], new RowLocator(9, 2), 10, 0x88, EntryCount: 0, UniqueEntryCount: uniqueObjectCount),
        ],
        LogicalIndexes:
        [
            new("ObjectId", 0, 0, IndexType: 0),
        ],
        LvalColumnMaps: []);

    internal static TableDefSpec MSysQueriesSpec(uint sortTypeInfo, uint rowCount = 0, uint uniqueCount = 0) => new(
        TableType: SystemTableType,
        RowCount: rowCount,
        AutoNumber: 0,
        MaxColumns: 8,
        VariableColumns: 4,
        OwnedMap: new RowLocator(11, 0),
        FreeMap: new RowLocator(11, 1),
        Columns:
        [
            new("Attribute", NativeTypes.Byte, 1, 0, 0, sortTypeInfo, 0x13, 0x00, 4, 1),
            new("Expression", NativeTypes.Memo, 5, 3, 0, sortTypeInfo, 0x12, 0x00, 0, 0),
            new("Flag", NativeTypes.Integer, 6, 4, 0, sortTypeInfo, 0x13, 0x00, 5, 2),
            new("LvExtra", NativeTypes.Long, 7, 4, 0, sortTypeInfo, 0x13, 0x00, 7, 4),
            new("Name1", NativeTypes.Text, 3, 1, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("Name2", NativeTypes.Text, 4, 2, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("ObjectId", NativeTypes.Long, 0, 0, 0, sortTypeInfo, 0x13, 0x00, 0, 4),
            new("Order", NativeTypes.Binary, 2, 0, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
        ],
        PhysicalIndexes:
        [
            new([new(0, true, 0x01), new(1, true, 0x01), new(2, true, 0x01)], new RowLocator(11, 4), 12, 0x81, EntryCount: 0, UniqueEntryCount: uniqueCount),
        ],
        LogicalIndexes:
        [
            new("ObjectIdAttribute", 0, 0, IndexType: 1),
        ],
        LvalColumnMaps:
        [
            new(5, new RowLocator(11, 2), new RowLocator(11, 3)),
        ]);

    internal static TableDefSpec MSysRelationshipsSpec(uint sortTypeInfo, uint rowCount = 0, uint relUnique = 0, uint objUnique = 0, uint refObjUnique = 0) => new(
        TableType: SystemTableType,
        RowCount: rowCount,
        AutoNumber: 0,
        MaxColumns: 8,
        VariableColumns: 5,
        OwnedMap: new RowLocator(13, 0),
        FreeMap: new RowLocator(13, 1),
        Columns:
        [
            new("ccolumn", NativeTypes.Long, 2, 1, 0, sortTypeInfo, 0x13, 0x00, 4, 4),
            new("grbit", NativeTypes.Long, 1, 1, 0, sortTypeInfo, 0x13, 0x00, 0, 4),
            new("icolumn", NativeTypes.Long, 3, 1, 0, sortTypeInfo, 0x13, 0x00, 8, 4),
            new("szColumn", NativeTypes.Text, 5, 2, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("szObject", NativeTypes.Text, 4, 1, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("szReferencedColumn", NativeTypes.Text, 7, 4, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("szReferencedObject", NativeTypes.Text, 6, 3, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("szRelationship", NativeTypes.Text, 0, 0, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
        ],
        PhysicalIndexes:
        [
            new([new(0, true, 0x01)], new RowLocator(13, 2), 14, 0x82, EntryCount: 0, UniqueEntryCount: relUnique),
            new([new(4, true, 0x01)], new RowLocator(13, 3), 15, 0x82, EntryCount: 0, UniqueEntryCount: objUnique),
            new([new(6, true, 0x01)], new RowLocator(13, 4), 16, 0x82, EntryCount: 0, UniqueEntryCount: refObjUnique),
        ],
        LogicalIndexes:
        [
            new("szObject", 1, 1, IndexType: 0),
            new("szReferencedObject", 2, 2, IndexType: 0),
            new("szRelationship", 0, 0, IndexType: 0),
        ],
        LvalColumnMaps: []);

    internal static TableDefSpec MSysComplexColumnsSpec(uint sortTypeInfo, uint rowCount = 0) => new(
        TableType: ComplexTableType,
        RowCount: rowCount,
        AutoNumber: 0,
        MaxColumns: 5,
        VariableColumns: 1,
        OwnedMap: new RowLocator(19, 0),
        FreeMap: new RowLocator(19, 1),
        Columns:
        [
            new("ColumnName", NativeTypes.Text, 0, 0, 0, sortTypeInfo, 0x12, 0x00, 0, 510),
            new("ComplexID", NativeTypes.Long, 4, 1, 0, sortTypeInfo, 0x17, 0x00, 12, 4),
            new("ComplexTypeObjectID", NativeTypes.Long, 1, 1, 0, sortTypeInfo, 0x13, 0x00, 0, 4),
            new("ConceptualTableID", NativeTypes.Long, 3, 1, 0, sortTypeInfo, 0x13, 0x00, 8, 4),
            new("FlatTableID", NativeTypes.Long, 2, 1, 0, sortTypeInfo, 0x13, 0x00, 4, 4),
        ],
        PhysicalIndexes:
        [
            new([new(4, true, 0x01)], new RowLocator(19, 2), 20, 0x8B),
            new([new(3, true, 0x01)], new RowLocator(19, 3), 21, 0x8A),
            new([new(2, true, 0x01)], new RowLocator(19, 4), 22, 0x8A),
        ],
        LogicalIndexes:
        [
            new("IdxConceptualTableID", 1, 1, IndexType: 0),
            new("IdxFlatTableID", 2, 2, IndexType: 0),
            new("IdxID", 0, 0, IndexType: 1),
        ],
        LvalColumnMaps: []);

    internal static TableDefSpec MSysComplexAttachmentSpec(uint sortTypeInfo) => new(
        TableType: ComplexTableType,
        RowCount: 0,
        AutoNumber: 0,
        MaxColumns: 6,
        VariableColumns: 4,
        OwnedMap: new RowLocator(40, 0),
        FreeMap: new RowLocator(40, 1),
        Columns:
        [
            new("FileData", NativeTypes.Ole, 3, 3, 0, sortTypeInfo, 0x02, 0x10, 0, 0),
            new("FileFlags", NativeTypes.Long, 5, 4, 0, sortTypeInfo, 0x03, 0x10, 8, 4),
            new("FileName", NativeTypes.Text, 1, 1, 0, sortTypeInfo, 0x02, 0x10, 0, 510),
            new("FileTimeStamp", NativeTypes.DateTime, 4, 4, 0, sortTypeInfo, 0x03, 0x10, 0, 8),
            new("FileType", NativeTypes.Text, 2, 2, 0, sortTypeInfo, 0x02, 0x10, 0, 510),
            new("FileURL", NativeTypes.Memo, 0, 0, 0, sortTypeInfo, 0x02, 0x10, 0, 0),
        ],
        PhysicalIndexes: [],
        LogicalIndexes: [],
        LvalColumnMaps:
        [
            new(3, new RowLocator(40, 4), new RowLocator(40, 5)),
            new(0, new RowLocator(40, 2), new RowLocator(40, 3)),
        ]);
}
