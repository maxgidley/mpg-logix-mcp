using System.Xml.Linq;
using MpgLogix.Core.L5x;

namespace MpgLogix.Core.Downgrade;

/// <summary>One count, before and after.</summary>
public sealed record CountPair(string What, int Before, int After)
{
    public bool Same => Before == After;
}

/// <summary>What a converted project lost or changed, compared with the L5X it was made from.</summary>
public sealed record ProjectComparison(
    IReadOnlyList<CountPair> Counts,
    IReadOnlyList<string> ChangedRungs,
    int ChangedRungCount,
    IReadOnlyList<string> DataTypesGone,
    IReadOnlyList<string> TagTypeChanges,
    int TagTypeChangeCount)
{
    /// <summary>True when the logic (programs, routines, rungs, AOIs, tasks) came through unchanged.</summary>
    public bool LogicUnchanged =>
        ChangedRungCount == 0 && Counts.Where(c => c.What is "programs" or "routines" or "rungs" or "AOIs" or "tasks").All(c => c.Same);

    private const int Examples = 10;

    /// <summary>Compares <paramref name="before"/> (what was imported) with <paramref name="after"/> (an export of the result).</summary>
    public static ProjectComparison Compare(XDocument before, XDocument after)
    {
        var b = before.Root!.Element("Controller")!;
        var a = after.Root!.Element("Controller")!;
        var counts = new List<CountPair>
        {
            Count("programs", b, a, c => c.Elements("Programs").Elements("Program")),
            Count("routines", b, a, c => c.Elements("Programs").Elements("Program").Elements("Routines").Elements("Routine")),
            Count("rungs", b, a, c => c.Descendants("Rung")),
            Count("AOIs", b, a, c => c.Elements("AddOnInstructionDefinitions").Elements("AddOnInstructionDefinition")),
            Count("controller tags", b, a, c => c.Elements("Tags").Elements("Tag")),
            Count("program tags", b, a, c => c.Elements("Programs").Elements("Program").Elements("Tags").Elements("Tag")),
            Count("modules", b, a, c => c.Elements("Modules").Elements("Module")),
            Count("tasks", b, a, c => c.Elements("Tasks").Elements("Task")),
        };

        // Rungs by place: program or AOI, routine, number.
        var rungsAfter = Rungs(a);
        var changed = new List<string>();
        var changedCount = 0;
        foreach (var (key, text) in Rungs(b))
        {
            if (rungsAfter.TryGetValue(key, out var now) && Normal(now) == Normal(text)) continue;
            changedCount++;
            if (changed.Count < Examples) changed.Add(rungsAfter.ContainsKey(key) ? $"{key}: {text} became {now}" : $"{key}: missing");
        }

        var typesAfter = a.Elements("DataTypes").Elements("DataType").Select(d => d.Attr("Name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = b.Elements("DataTypes").Elements("DataType").Select(d => d.Attr("Name"))
            .Where(n => n is not null && !typesAfter.Contains(n)).Select(n => n!).ToList();

        var tagsAfter = a.Elements("Tags").Elements("Tag").ToDictionary(t => t.Attr("Name") ?? "", t => t.Attr("DataType"), StringComparer.OrdinalIgnoreCase);
        var typeChanges = b.Elements("Tags").Elements("Tag")
            .Where(t => tagsAfter.TryGetValue(t.Attr("Name") ?? "", out var dt) && dt is not null && t.Attr("DataType") is { } was && !string.Equals(was, dt, StringComparison.OrdinalIgnoreCase))
            .Select(t => $"{t.Attr("Name")}: {t.Attr("DataType")} became {tagsAfter[t.Attr("Name")!]}").ToList();

        return new ProjectComparison(counts, changed, changedCount, gone, typeChanges.Take(Examples).ToList(), typeChanges.Count);
    }

    private static CountPair Count(string what, XElement before, XElement after, Func<XElement, IEnumerable<XElement>> pick) =>
        new(what, pick(before).Count(), pick(after).Count());

    private static Dictionary<string, string> Rungs(XElement controller)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rung in controller.Descendants("Rung"))
        {
            var routine = rung.Ancestors("Routine").FirstOrDefault();
            var owner = rung.Ancestors("Program").FirstOrDefault()?.Attr("Name") is { } p
                ? p : "AOI " + rung.Ancestors("AddOnInstructionDefinition").FirstOrDefault()?.Attr("Name");
            var key = $"{owner}/{routine?.Attr("Name")} rung {rung.Attr("Number")}";
            map[key] = rung.Element("Text") is { } t ? t.CData() : "";
        }
        return map;
    }

    private static string Normal(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
