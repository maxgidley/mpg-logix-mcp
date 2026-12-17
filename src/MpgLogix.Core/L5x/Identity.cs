using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>
/// The DataExchangeId that Logix Designer v37 and later gives modules, tags and the controller. It must be unique in a
/// project: a copy that keeps its original's id makes the whole project's L5X refuse to import. Left out, Logix
/// assigns a new one.
/// </summary>
public static class Identity
{
    public const string Attribute = "DataExchangeId";

    /// <summary>Removes the DataExchangeId from <paramref name="element"/> and everything inside it.</summary>
    public static void Forget(XElement element)
    {
        foreach (var e in element.DescendantsAndSelf()) e.Attribute(Attribute)?.Remove();
    }

    /// <summary>DataExchangeIds used by more than one element of <paramref name="root"/>, with the elements' names.</summary>
    public static IReadOnlyList<(string Id, IReadOnlyList<string> Names)> Duplicates(XElement root) =>
        root.Descendants()
            .Where(e => e.Attribute(Attribute) is not null)
            .GroupBy(e => e.Attribute(Attribute)!.Value, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => (g.Key, (IReadOnlyList<string>)g.Select(e => $"{e.Name.LocalName} {e.Attribute("Name")?.Value}").ToList()))
            .ToList();
}
