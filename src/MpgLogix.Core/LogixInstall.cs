using System.Globalization;
using System.Text.RegularExpressions;

namespace MpgLogix.Core;

/// <summary>Facts about the Rockwell software installed on this PC, read from fixed install locations.</summary>
public static partial class LogixInstall
{
    /// <summary>The oldest Logix Designer major revision the SDK works with.</summary>
    public const int MinSdkMajorRevision = 31;

    private static string ProgramFilesX86 =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    /// <summary>Logix Designer's install folder; each installed major revision has a <c>ENU\vNN</c> folder in it.</summary>
    public static string LogixDesignerDirectory =>
        Path.Combine(ProgramFilesX86, "Rockwell Software", "Studio 5000", "Logix Designer");

    /// <summary>The Logix Designer SDK service install folder.</summary>
    public static string SdkServiceDirectory =>
        Path.Combine(ProgramFilesX86, "Rockwell Software", "Studio 5000", "Logix Designer SDK");

    /// <summary>Where the SDK installer puts the client packages, examples and docs.</summary>
    public static string SdkPublicDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Studio 5000", "Logix Designer SDK");

    /// <summary>Installed module profiles (vendor, product type, product code, revisions per catalog number).</summary>
    public static string ModuleProfilesDirectory =>
        Path.Combine(ProgramFilesX86, "Rockwell Software", "RSLogix 5000", "Module Profiles");

    /// <summary>Windows service name of the Logix Designer SDK server.</summary>
    public const string SdkServiceName = "LdSdkService";

    /// <summary>Major revisions of Logix Designer installed on this PC, ascending.</summary>
    public static IReadOnlyList<int> InstalledMajorRevisions()
    {
        var enu = Path.Combine(LogixDesignerDirectory, "ENU");
        if (!Directory.Exists(enu)) return [];
        return ParseVersionFolders(Directory.EnumerateDirectories(enu).Select(Path.GetFileName).OfType<string>());
    }

    /// <summary>Turns folder names like <c>v33</c> into major revisions; other names are ignored.</summary>
    public static IReadOnlyList<int> ParseVersionFolders(IEnumerable<string> folderNames) =>
        folderNames
            .Select(n => VersionFolder().Match(n))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct()
            .Order()
            .ToList();

    [GeneratedRegex(@"^[vV](\d{2,3})$")]
    private static partial Regex VersionFolder();
}
