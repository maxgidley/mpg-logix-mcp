using System.Text.RegularExpressions;
using System.Xml.Linq;
using MpgLogix.Core.L5x;
using RockwellAutomation.LogixDesigner;
using RockwellAutomation.LogixDesigner.Logging;
using ImportCollisionOptions = RockwellAutomation.LogixDesigner.LogixProject.ImportCollisionOptions;
using PartialImportOption = RockwellAutomation.LogixDesigner.LogixProject.PartialImportOption;

namespace MpgLogix.Server.Sessions;

/// <summary>Partial export and import through the SDK, via temporary files in the session's work folder.</summary>
public static partial class SdkXml
{
    /// <summary>Exports the element at <paramref name="xpath"/> (e.g. <c>Controller/Modules</c>) and parses it.</summary>
    public static async Task<XDocument> ExportAsync(LogixProject project, string workFolder, string xpath, CancellationToken ct)
    {
        var temp = TempFile(workFolder, "export");
        try
        {
            await project.PartialExportToXmlFileAsync(xpath, temp, ct).ConfigureAwait(false);
            return L5xText.Load(temp);
        }
        finally { TryDelete(temp); }
    }

    /// <summary>
    /// Imports <paramref name="doc"/> at <paramref name="xpath"/>, overwriting a component of the same name.
    /// Throws <see cref="SdkImportException"/> with the SDK's import messages when it fails.
    /// </summary>
    public static Task<IReadOnlyList<string>> ImportAsync(LogixProject project, string workFolder, string xpath, XDocument doc, CancellationToken ct,
                                                       ImportCollisionOptions collision = ImportCollisionOptions.OverwriteOnColl) =>
        Capture(project, workFolder, doc, file =>
            project.PartialImportFromXmlFileAsync(xpath, file, collision, false, ct));

    /// <summary>
    /// Imports the rungs in <paramref name="doc"/> into the routine at <paramref name="routineXPath"/>: they go in at
    /// <paramref name="insertAt"/>, after <paramref name="replaceCount"/> rungs from there are removed.
    /// </summary>
    public static Task<IReadOnlyList<string>> ImportRungsAsync(LogixProject project, string workFolder, string routineXPath, uint insertAt, uint replaceCount,
                                        XDocument doc, PartialImportOption onlineOption, CancellationToken ct) =>
        Capture(project, workFolder, doc, file =>
            project.PartialImportRungsFromXmlFileAsync(routineXPath, insertAt, replaceCount, file, onlineOption, ct));

    /// <returns>The warnings in the import log (empty when there are none).</returns>
    private static async Task<IReadOnlyList<string>> Capture(LogixProject project, string workFolder, XDocument doc, Func<string, Task> import)
    {
        var temp = TempFile(workFolder, "import");
        var capture = new EventCapture();
        try
        {
            doc.Save(temp);
            project.AddEventHandler(capture);
            await import(temp).ConfigureAwait(false);
            // The import log can arrive after the call returns, and an import the SDK reports as succeeded can still
            // have dropped what failed (a module whose profile database is missing is imported, then deleted).
            await capture.WaitForImportLogAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            if (capture.ImportLogErrors() > 0)
                throw new SdkImportException("The import finished with errors.", capture.ImportProblems(), null, partial: true);
            return capture.ImportLogWarnings();
        }
        catch (SdkImportException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SdkImportException(SdkErrors.Describe(ex), capture.ImportProblems(), ex);
        }
        finally
        {
            project.RemoveEventHandler(capture);
            TryDelete(temp);
        }
    }

    internal static string TempFile(string workFolder, string what)
    {
        var dir = Path.Combine(workFolder, "tmp");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{what}-{Guid.NewGuid():N}.L5X");
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>
    /// The readable lines of the SDK's import log (it arrives one XML line per status event, each prefixed
    /// <c>ImportLog</c>): the text inside each <c>&lt;Exception&gt;</c> or <c>&lt;Error&gt;</c> block, without the
    /// element markup.
    /// </summary>
    internal static List<string> ProblemsFromImportLog(IEnumerable<string> statusLines)
    {
        var problems = new List<string>();
        string? reason = null, where = null;
        var texts = new List<string>();
        var inBlock = false;
        foreach (var raw in statusLines)
        {
            if (!raw.StartsWith("ImportLog", StringComparison.Ordinal)) continue;
            var line = raw["ImportLog".Length..].Trim();
            if (OpenBlock().Match(line) is { Success: true } open)
            {
                inBlock = true;
                texts.Clear();
                where = null;
                var secondary = AttrValue(open.Value, "SecondaryMnemonic");
                reason = secondary is null || secondary == "S_OK" ? AttrValue(open.Value, "Mnemonic") : secondary;
                continue;
            }
            if (!inBlock) continue;
            if (CloseBlock().IsMatch(line))
            {
                inBlock = false;
                // A block often repeats itself ("Module import failed" then "Module import failed: why"): keep the fuller text.
                var kept = texts.Where((t, i) => !texts.Where((u, j) => j != i && u.Length > t.Length).Any(u => u.StartsWith(t.TrimEnd('.', ':', ' '), StringComparison.Ordinal))).ToList();
                var text = kept.Count > 0 ? string.Join(" ", kept) : "error";
                problems.Add((where is null ? "" : where + ": ") + text + (reason is null ? "" : $" [{reason}]"));
                continue;
            }
            // CDATA may span lines ("<![CDATA[Module import failed: " then "The databases ... installed.]]>"): drop its markers.
            var decoded = System.Net.WebUtility.HtmlDecode(Cdata().Replace(line, m => m.Groups[1].Value)
                .Replace("<![CDATA[", "", StringComparison.Ordinal).Replace("]]>", "", StringComparison.Ordinal));
            if (RungNumber().Match(decoded) is { Success: true } rung) { where = "rung " + rung.Groups[1].Value + " of the edit"; continue; }
            if (decoded.StartsWith("RSLogix5000Content", StringComparison.Ordinal)) continue;
            var plain = Markup().Replace(decoded, " ").Trim();
            if (plain.Length > 0) texts.Add(plain);
        }
        return problems.Distinct().Take(20).ToList();
    }

    private static string? AttrValue(string tag, string name)
    {
        var m = Regex.Match(tag, name + @"\s*=\s*['""]([^'""]*)['""]");
        return m.Success ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^<(Exception|Error)\b[^>]*>")]
    private static partial Regex OpenBlock();
    [GeneratedRegex(@"^</(Exception|Error)>")]
    private static partial Regex CloseBlock();
    [GeneratedRegex(@"<!\[CDATA\[(.*?)\]\]>")]
    private static partial Regex Cdata();
    [GeneratedRegex(@"Rung\[@Number=""(\d+)""\]")]
    private static partial Regex RungNumber();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Markup();

    /// <summary>Collects the SDK's status and error messages during one call.</summary>
    internal sealed class EventCapture : IOperationEvent
    {
        private readonly List<string> _errors = [];
        private readonly List<string> _status = [];

        public void LogProgress(bool logProgressNew) { }
        public void Progress(string projectFile, int value) { }
        public void LogStatus(bool logStatusNew) { }
        public void Status(string projectFile, string msg) { lock (_status) _status.Add(msg); }
        public void LogError(bool logErrorNew) { }
        public void Error(string projectFile, string msg) { lock (_errors) _errors.Add(msg); }

        /// <summary>Every message, errors first, without the import-log XML lines.</summary>
        public IReadOnlyList<string> Messages()
        {
            lock (_errors) lock (_status)
                return _errors.Concat(_status.Where(m => !m.StartsWith("ImportLog", StringComparison.Ordinal))).ToList();
        }

        /// <summary>Waits until the import log's closing line has arrived, or the timeout passes.</summary>
        public async Task WaitForImportLogAsync(TimeSpan timeout, CancellationToken ct)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                lock (_status) if (_status.Any(m => m.StartsWith("ImportLog", StringComparison.Ordinal) && m.Contains("</ImportLog>"))) return;
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        /// <summary>The import log's blocks when it has warnings and no errors.</summary>
        public IReadOnlyList<string> ImportLogWarnings()
        {
            List<string> status;
            lock (_status) status = [.. _status];
            return status.Any(m => m.StartsWith("ImportLog", StringComparison.Ordinal) && Regex.IsMatch(m, "Warnings\\s*=\\s*\"[1-9]"))
                ? ProblemsFromImportLog(status) : [];
        }

        /// <summary>The Errors count of the import log's Summary line (0 when there is none).</summary>
        public int ImportLogErrors()
        {
            lock (_status)
                return _status.Where(m => m.StartsWith("ImportLog", StringComparison.Ordinal) && m.Contains("<Summary"))
                    .Select(m => Regex.Match(m, "Errors\\s*=\\s*\"(\\d+)\"")).Where(x => x.Success)
                    .Sum(x => int.Parse(x.Groups[1].Value));
        }

        public IReadOnlyList<string> ImportProblems()
        {
            List<string> status;
            lock (_status) status = [.. _status];
            var problems = ProblemsFromImportLog(status);
            if (problems.Count == 0)
                lock (_errors) problems.AddRange(_errors.Take(5));
            return problems;
        }
    }
}

/// <summary>An SDK import that failed, with the problems the SDK logged.</summary>
public sealed class SdkImportException(string message, IReadOnlyList<string> log, Exception? inner, bool partial = false) : Exception(message, inner)
{
    /// <summary>The SDK reported success, but its import log has errors: some of the import may have been kept.</summary>
    public bool Partial { get; } = partial;

    public IReadOnlyList<string> Log { get; } = log;

    /// <summary>The failure and the logged problems, in one line.</summary>
    public string Explain() => Log.Count == 0 ? Message : Message + " Details: " + string.Join(" | ", Log);
}
