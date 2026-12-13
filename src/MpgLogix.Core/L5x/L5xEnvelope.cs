using System.Xml.Linq;

namespace MpgLogix.Core.L5x;

/// <summary>Builds import files from SDK partial exports.</summary>
public static class L5xEnvelope
{
    /// <summary>
    /// A copy of <paramref name="export"/> (an SDK export of e.g. <c>Controller/Tasks</c>) whose
    /// <paramref name="collection"/> element holds only <paramref name="items"/>. The export's root and
    /// controller attributes are kept, which the SDK needs to accept the file for import.
    /// </summary>
    public static XDocument WithOnly(XDocument export, string collection, params XElement[] items)
    {
        var copy = new XDocument(export);
        var controller = copy.Root?.Element("Controller")
                         ?? throw new InvalidOperationException("The export has no <Controller> element.");
        var target = controller.Element(collection);
        if (target is null)
        {
            target = new XElement(collection);
            controller.Add(target);
        }
        target.RemoveNodes();
        foreach (var item in items) target.Add(new XElement(item));
        return copy;
    }

    /// <summary>
    /// A copy of a collection export (e.g. <c>Controller/Tags</c> or a program's <c>Tags</c>) whose target collection,
    /// the element marked <c>Use="Target"</c>, holds only <paramref name="items"/>.
    /// </summary>
    public static XDocument WithOnlyInTarget(XDocument export, params XElement[] items)
    {
        var copy = new XDocument(export);
        var target = copy.Descendants().FirstOrDefault(e => e.Attr("Use") == "Target")
                     ?? throw new InvalidOperationException("The export has no element marked Use=\"Target\".");
        target.RemoveNodes();
        foreach (var item in items) target.Add(new XElement(item));
        return copy;
    }
}
