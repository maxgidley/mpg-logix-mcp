using System.Xml;
using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Modules;

/// <summary>A connection point of a module type, as its profile declares it.</summary>
/// <param name="DownstreamOnly">The port only leads to modules below (e.g. a drive's internal DSI port).</param>
/// <param name="UpstreamOnly">The port only connects the module to its parent.</param>
/// <param name="Hidden">An internal port the user never sees (e.g. a drive's DSI port).</param>
public sealed record ProfilePort(int Number, string Type, string? Label, bool DownstreamOnly, bool UpstreamOnly, bool Hidden = false)
{
    public bool IsEthernet => Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A major revision a profile supports, with the hardware series it goes with (if any).</summary>
public sealed record ProfileVariant(int Major, string? Series);

/// <summary>One module type from an installed module profile (Add-On Profile).</summary>
public sealed record ModuleProfile(
    string CatalogNumber, string? Description, int Vendor, int ProductType, int ProductCode,
    IReadOnlyList<ProfileVariant> Variants, IReadOnlyList<ProfilePort> Ports, IReadOnlyList<string> Categories, string File)
{
    /// <summary>The catalog number as a project stores it: with "/series" when the revision has one.</summary>
    public string CatalogFor(ProfileVariant v) => v.Series is { Length: > 0 } s ? $"{CatalogNumber}/{s}" : CatalogNumber;
}

/// <summary>
/// The module types installed with Logix Designer, read from the module profile folder
/// (<c>RSLogix 5000\Module Profiles</c>). Each profile XML whose root is <c>ModuleTypeInstall</c> declares one or
/// more <c>ModuleType</c>s with an identity (catalog number, vendor, product type and code, revisions) and ports.
/// </summary>
public sealed class ProfileCatalog
{
    private readonly ILookup<string, ModuleProfile> _byCatalog;

    public IReadOnlyList<ModuleProfile> All { get; }
    public int FilesRead { get; }
    public int FilesSkipped { get; }

    private ProfileCatalog(List<ModuleProfile> all, int read, int skipped)
    {
        All = all.OrderBy(p => p.CatalogNumber, StringComparer.OrdinalIgnoreCase).ToList();
        _byCatalog = All.ToLookup(p => p.CatalogNumber, StringComparer.OrdinalIgnoreCase);
        FilesRead = read;
        FilesSkipped = skipped;
    }

    public static ProfileCatalog Empty { get; } = new([], 0, 0);

    public static ProfileCatalog Load(string folder)
    {
        var all = new List<ModuleProfile>();
        int read = 0, skipped = 0;
        if (!Directory.Exists(folder)) return Empty;
        foreach (var file in Directory.EnumerateFiles(folder, "*.xml", SearchOption.AllDirectories))
        {
            try
            {
                if (!IsModuleTypeFile(file)) continue;
                all.AddRange(Parse(L5xText.Load(file), file));
                read++;
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
        return new ProfileCatalog(all, read, skipped);
    }

    public static ProfileCatalog From(IEnumerable<ModuleProfile> profiles) => new(profiles.ToList(), 0, 0);

    private const int CacheFormat = 2;
    private sealed record CacheFile(int Format, string Signature, List<ModuleProfile> Profiles);

    /// <summary>
    /// Like <see cref="Load"/>, but keeps the result in <paramref name="cacheFile"/>. A cold scan of the profile folder can
    /// take a minute (thousands of files); the cache is used while the profile folders are unchanged, which is what
    /// installing or removing a profile changes.
    /// </summary>
    public static ProfileCatalog LoadCached(string folder, string cacheFile)
    {
        if (!Directory.Exists(folder)) return Empty;
        var signature = Signature(folder);
        try
        {
            if (File.Exists(cacheFile) &&
                System.Text.Json.JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(cacheFile)) is { Format: CacheFormat } cached &&
                cached.Signature == signature)
                return new ProfileCatalog(cached.Profiles, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }

        var fresh = Load(folder);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            var temp = cacheFile + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(new CacheFile(CacheFormat, signature, fresh.All.ToList())));
            File.Move(temp, cacheFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return fresh;
    }

    /// <summary>Each profile folder's name and last-write time: a profile install adds a folder or files in one.</summary>
    internal static string Signature(string folder) =>
        string.Join("|", Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase)
            .Select(d => $"{Path.GetFileName(d)}={Directory.GetLastWriteTimeUtc(d).Ticks}"));

    /// <summary>Profiles for a catalog number, with or without its "/series" suffix (case ignored).</summary>
    public IReadOnlyList<ModuleProfile> Find(string catalogNumber)
    {
        var (bare, _) = SplitSeries(catalogNumber);
        var exact = _byCatalog[catalogNumber.Trim()].ToList();
        return exact.Count > 0 ? exact : _byCatalog[bare].ToList();
    }

    /// <summary>Profiles whose catalog number or description contains every word of <paramref name="text"/>.</summary>
    public IReadOnlyList<ModuleProfile> Search(string? text, string? category, int limit, out int total)
    {
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = All.Where(p =>
                words.All(w => p.CatalogNumber.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                               (p.Description?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false)) &&
                (string.IsNullOrWhiteSpace(category) ||
                 p.Categories.Any(c => c.Contains(category.Trim(), StringComparison.OrdinalIgnoreCase))))
            .ToList();
        total = hits.Count;
        // Catalog numbers that start with the search come first: "1756-IB16" before "1756-IB16D".
        var first = words.FirstOrDefault() ?? "";
        return hits.OrderByDescending(p => p.CatalogNumber.StartsWith(first, StringComparison.OrdinalIgnoreCase))
                   .ThenBy(p => p.CatalogNumber.Length)
                   .ThenBy(p => p.CatalogNumber, StringComparer.OrdinalIgnoreCase)
                   .Take(limit).ToList();
    }

    /// <summary>"1734-AENT/C" → ("1734-AENT", "C"); "PowerFlex 525-EENET" → (itself, null).</summary>
    public static (string Bare, string? Series) SplitSeries(string catalogNumber)
    {
        var t = catalogNumber.Trim();
        var slash = t.LastIndexOf('/');
        return slash > 0 && slash >= t.Length - 3 && slash < t.Length - 1 ? (t[..slash], t[(slash + 1)..]) : (t, null);
    }

    /// <summary>Reads only as far as the root element, so the many other XML files in the folder are cheap to skip.</summary>
    private static bool IsModuleTypeFile(string file)
    {
        using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        reader.MoveToContent();
        return reader.LocalName == "ModuleTypeInstall";
    }

    internal static IEnumerable<ModuleProfile> Parse(XDocument doc, string file)
    {
        foreach (var type in doc.Descendants("ModuleType"))
        {
            var id = type.Element("Identity");
            var catalog = L5xText.Clean(id?.Element("CatalogNumber")?.Value);
            var name = id?.Element("ProductName");
            if (id is null || catalog is null || name is null) continue;
            if (!int.TryParse(id.Element("VendorID")?.Value.Trim(), out var vendor) ||
                !int.TryParse(id.Element("ProductType")?.Value.Trim(), out var productType) ||
                name.IntAttr("ProductCode") is not { } productCode) continue;

            var variants = id.Elements("Variant")
                .Select(v => v.IntAttr("MajorRev") is { } major ? new ProfileVariant(major, L5xText.Clean(v.Element("Series")?.Value)) : null)
                .OfType<ProfileVariant>().DistinctBy(v => v.Major).OrderBy(v => v.Major).ToList();
            if (variants.Count == 0) continue;

            var ports = type.Element("Ports")?.Elements("Port")
                .Select(p => p.IntAttr("Number") is { } n && L5xText.Clean(p.Element("Type")?.Value) is { } t
                    ? new ProfilePort(n, t, L5xText.Clean(p.Element("Label")?.Value),
                        p.Element("ExtendedProperties")?.Element("DownstreamOnly") is not null,
                        p.Element("ExtendedProperties")?.Element("UpstreamOnly") is not null,
                        p.Element("ExtendedProperties")?.Element("Hidden") is not null)
                    : null)
                .OfType<ProfilePort>().DistinctBy(p => p.Number).ToList() ?? [];

            var description = id.Elements("Description").FirstOrDefault(d => d.Attr("LCID") == "1033")?.Value
                              ?? id.Elements("Description").FirstOrDefault()?.Value;
            var categories = type.Element("Categories")?.Elements().Select(e => e.Name.LocalName).ToList() ?? [];
            yield return new ModuleProfile(catalog, L5xText.Clean(description), vendor, productType, productCode, variants, ports, categories, file);
        }
    }
}
