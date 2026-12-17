using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using MpgLogix.Core.L5x;
using MpgLogix.Core.Online;
using MpgLogix.Server.Sessions;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace MpgLogix.Server.Tools;

public sealed record DeviceInfo(string ProductName, string Revision, string SerialNumber);

public sealed record OnlineState(string State, string? Mode, string? CommPath, DeviceInfo? Device, IReadOnlyList<string> Notes, string Message);

public sealed record ProgramEdits(string Program, IReadOnlyList<string> Pending, IReadOnlyList<string> Accepted);

public sealed record OnlineEditsResult(IReadOnlyList<ProgramEdits> Programs, bool Online, string Message);

public sealed record TagReading(string Tag, object? Value, string? DataType, string? Error);

public sealed record TagReadResult(IReadOnlyList<TagReading> Tags, double Seconds, string Message);

public sealed record TagWrite(string Tag, string? Before, string? After);

public sealed record TagWriteResult(IReadOnlyList<TagWrite> Writes, IReadOnlyList<string> Notes, string Message);

public sealed record UploadResult(string SavedTo, string Controller, string? ProcessorType, string? Revision,
    int Programs, int ControllerTags, double Seconds, string Message);

/// <summary>Working with a controller: going online, reading and writing tags, uploading.</summary>
[McpServerToolType]
public static partial class OnlineTools
{
    // ── connection ────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_go_online")]
    [Description("Goes online with the controller the open project belongs to, at commPath or the project's own " +
                 "communications path. The controller must hold the same project (upload it first with logix_upload " +
                 "otherwise). Going online changes nothing on the controller; while online, offline edits to the " +
                 "project are refused.")]
    public static async Task<OnlineState> GoOnline(
        ProjectSessions sessions, ServerSettings settings, IProgress<ProgressNotificationValue> progress,
        [Description("Communications path, e.g. EmulateEthernet\\127.0.0.1. Default: the project's own path.")] string? commPath = null,
        CancellationToken ct = default)
    {
        var s = sessions.Require();
        using var heartbeat = Heartbeat.Start(progress, "Going online");
        var sdk = await s.EnsureSdkAsync(heartbeat.Say, ct).ConfigureAwait(false);
        if (s.IsOnline) return await StateAsync(s, settings, null, ct, $"Already online at {s.OnlinePath}.").ConfigureAwait(false);

        var current = await s.WithSdkAsync(p => p.GetCommunicationsPathAsync(ct), ct).ConfigureAwait(false);
        var wanted = string.IsNullOrWhiteSpace(commPath) ? current : commPath.Trim();
        var (path, device) = await CheckTargetAsync(wanted, settings, ct).ConfigureAwait(false);
        var notes = new List<string>();
        if (!string.Equals(path.ToString(), current, StringComparison.OrdinalIgnoreCase))
        {
            await s.WithSdkAsync(p => p.SetCommunicationsPathAsync(path.ToString(), ct), ct).ConfigureAwait(false);
            s.UnsavedChanges.Add($"communications path set to {path}");
            notes.Add($"The project's communications path was {(string.IsNullOrEmpty(current) ? "empty" : current)}; it is now {path} (an unsaved change).");
        }

        try
        {
            await s.WithSdkAsync(p => p.GoOnlineAsync(ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await QuietOfflineAsync(s).ConfigureAwait(false);
            var text = SdkErrors.Describe(ex);
            if (text.Contains("IMAGES_INCOMPATIBLE", StringComparison.Ordinal) || text.Contains("PROCTYPE", StringComparison.Ordinal))
                throw new ToolException($"The controller at {path} holds a different project than '{s.Name}'" +
                                        (device is null ? "" : $" ({device.ProductName})") +
                                        ". To work with what it runs, upload it with logix_upload. Nothing was changed.", ex);
            throw new ToolException($"Could not go online at {path}: {text}", ex);
        }
        s.OnlinePath = path.ToString();
        // Going online brings the controller's accepted edits into the project: read it again so the tools see them.
        heartbeat.Say("Reading the project as the controller has it…");
        await s.RefreshAsync(ct).ConfigureAwait(false);
        ActivityLog.Write("go online", path.ToString(), s.Name, device is null ? "" : $"{device.ProductName} serial {device.SerialNumber}");
        return await StateAsync(s, settings, device, ct, $"Online with the controller at {path}.", notes).ConfigureAwait(false);
    }

    [McpServerTool(Name = "logix_go_offline")]
    [Description("Goes offline from the controller. Changes nothing on the controller.")]
    public static async Task<OnlineState> GoOffline(ProjectSessions sessions, ServerSettings settings, CancellationToken ct = default)
    {
        var s = sessions.Require();
        if (s.Sdk is null) return new OnlineState("Offline", null, null, null, [], "The project is not online.");
        await s.WithSdkAsync(p => p.GoOfflineAsync(ct), ct).ConfigureAwait(false);
        var was = s.OnlinePath;
        if (was is not null) ActivityLog.Write("go offline", was, s.Name, "");
        s.OnlinePath = null;
        return await StateAsync(s, settings, null, ct, was is null ? "The project was not online." : $"Offline from {was}.").ConfigureAwait(false);
    }

    [McpServerTool(Name = "logix_online_status", ReadOnly = true, Idempotent = true)]
    [Description("Whether the open project is online, the controller's mode (Run, Program, ...) and its " +
                 "communications path, plus what the device at that path says it is.")]
    public static async Task<OnlineState> OnlineStatus(ProjectSessions sessions, ServerSettings settings, CancellationToken ct = default)
    {
        var s = sessions.Require();
        if (s.Sdk is null)
            return new OnlineState("Offline", null, s.Reader.ControllerInfo().CommPath, null, [], "The project is open as a file only (not in the SDK), so it is offline.");
        return await StateAsync(s, settings, null, ct, null).ConfigureAwait(false);
    }

    [McpServerTool(Name = "logix_online_edits", ReadOnly = true, Idempotent = true)]
    [Description("Lists online rung edits in progress: pending ones (in this project only, not on the controller) and " +
                 "accepted ones (on the controller, not yet tested and assembled). A program with accepted edits takes no " +
                 "further online imports until they are resolved in Studio.")]
    public static OnlineEditsResult OnlineEdits(
        ProjectSessions sessions,
        [Description("Only this program (default: all).")] string? program = null)
    {
        var s = sessions.Require();
        var programs = s.Reader.Summary().Programs
            .Where(p => program is null || p.Name.Equals(program.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (program is not null && programs.Count == 0) throw new ToolException($"No program '{program}'.");
        var list = new List<ProgramEdits>();
        foreach (var p in programs)
        {
            var (pending, accepted) = EditTools.EditsIn(s, p.Name);
            if (pending.Count + accepted.Count > 0) list.Add(new ProgramEdits(p.Name, pending, accepted));
        }
        var message = list.Count == 0 ? "No online edits in progress."
            : list.Any(e => e.Accepted.Count > 0)
                ? "Accepted edits wait on the controller: test and assemble, or cancel, them in Studio (Logic > Online Edits); until then those programs take no further online imports."
                : "Pending edits are in this project only; send them with logix_edit_rungs online=finalize, or save the project and review them in Studio.";
        return new OnlineEditsResult(list, s.IsOnline, message);
    }

    // ── tags ──────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_read_tags", ReadOnly = true)]
    [Description("Reads live tag values from the controller while online: whole tags, members, array elements and " +
                 "bits (Motor1.Speed, Hist[3], Drive:I.Status.3, Recipe.Name), aliases followed to their target. " +
                 "Controller scope, or a program's tags first when program is given. Up to 50 tags a call; each " +
                 "whole tag takes about half a second.")]
    public static async Task<TagReadResult> ReadTags(
        ProjectSessions sessions,
        [Description("Tag paths to read.")] string[] tags,
        [Description("Program whose tags are looked up first; omit for controller scope.")] string? program = null,
        CancellationToken ct = default)
    {
        var s = await RequireOnlineAsync(sessions, ct).ConfigureAwait(false);
        if (tags.Length == 0) throw new ToolException("No tags given.");
        if (tags.Length > 50) throw new ToolException($"{tags.Length} tags asked for; read at most 50 a call.");
        var sw = Stopwatch.StartNew();
        var raw = new Dictionary<string, (byte[]? Bytes, object? Typed, string? Error)>(StringComparer.OrdinalIgnoreCase);
        var results = new List<TagReading>();
        foreach (var request in tags)
        {
            ct.ThrowIfCancellationRequested();
            Resolved r;
            try { r = Resolve(s, request, program); }
            catch (ToolException ex) { results.Add(new TagReading(request, null, null, ex.Message)); continue; }

            if (!raw.TryGetValue(r.XPath, out var data))
            {
                try
                {
                    data = r.Kind switch
                    {
                        ReadKind.Atomic => (null, await ReadAtomicAsync(s, r.XPath, r.DataType, ct).ConfigureAwait(false), null),
                        ReadKind.String => (null, await s.WithSdkAsync(p => p.GetTagValueSTRINGAsync(r.XPath, OperationMode.Online), ct).ConfigureAwait(false), null),
                        _ => ((await s.WithSdkAsync(p => p.GetTagValueAsync(r.XPath, OperationMode.Online, DataType.BYTE_ARRAY), ct).ConfigureAwait(false)).ToByteArray(), null, null),
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    data = (null, null, SdkErrors.Describe(ex));
                }
                raw[r.XPath] = data;
            }
            if (data.Error is not null) { results.Add(new TagReading(request, null, r.DataType, data.Error)); continue; }
            if (data.Bytes is null)
            {
                // A whole atomic or STRING tag, or a bit of an integer tag.
                if (r.Member.Length == 0) { results.Add(new TagReading(request, data.Typed, r.DataType, null)); continue; }
                if (Regex.Match(r.Member, @"^\.(\d+)$") is { Success: true } bit && data.Typed is IConvertible c && r.DataType is not ("REAL" or "LREAL" or "BOOL"))
                {
                    var n = int.Parse(bit.Groups[1].Value, CultureInfo.InvariantCulture);
                    var size = TagLayout.IsAtomic(r.DataType) ? s.Layout.ShapeOf(r.DataType).Size * 8 : 0;
                    results.Add(n < size
                        ? new TagReading(request, (c.ToInt64(CultureInfo.InvariantCulture) >> n) & 1, "BOOL", null)
                        : new TagReading(request, null, r.DataType, $"A {r.DataType} has no bit {n}."));
                    continue;
                }
                results.Add(new TagReading(request, null, r.DataType, $"{r.Base} is a {r.DataType}; '{r.Member}' does not apply."));
                continue;
            }
            try
            {
                var value = s.Layout.Read(data.Bytes, r.DataType, r.Dims, r.Member, r.Base);
                results.Add(new TagReading(request, value, r.DataType + (r.Member.Length > 0 ? r.Member : ""), null));
            }
            catch (LayoutException ex) { results.Add(new TagReading(request, null, r.DataType, ex.Message)); }
        }
        var failed = results.Count(x => x.Error is not null);
        return new TagReadResult(results, Math.Round(sw.Elapsed.TotalSeconds, 1),
            failed == 0 ? $"Read {results.Count} tag(s) from the controller." : $"Read {results.Count - failed} of {results.Count} tag(s); see the errors.");
    }

    [McpServerTool(Name = "logix_write_tags", Destructive = true)]
    [Description("Writes values on the controller while online. Whole BOOL, integer, REAL and STRING tags (or aliases " +
                 "of them) are written directly. Members, array elements and bits (Motor1.Speed, Recipe.Steps[2].Time, " +
                 "Flags.3, an AOI's Cfg_ or PSet_ parameters) need rewriteWholeTag=true: the SDK writes whole tags only, " +
                 "so the tag is read, the members changed, and the whole tag written back, which undoes anything the " +
                 "controller changed in that tag in between (about a second). Several members of one tag share one " +
                 "rewrite. Values are checked first and read back after. Off unless the server's live-writes setting is " +
                 "on. The engineer approves the writes in a form first (unless the form is off). This changes the running " +
                 "controller: only on the engineer's explicit request.")]
    public static Task<TagWriteResult> WriteTags(
        McpServer server, ProjectSessions sessions, ServerSettings settings, Approvals approvals,
        [Description("Tags and values, e.g. {tag: \"Motor1.Speed\", value: \"12.5\"}.")] TagValueInput[] values,
        [Description("Program whose tags are looked up first; omit for controller scope.")] string? program = null,
        [Description("Allow member, element and bit writes by rewriting the whole tag (default false).")] bool rewriteWholeTag = false,
        CancellationToken ct = default) =>
        WriteTagsCoreAsync(sessions, settings, values, program, rewriteWholeTag,
            summary => approvals.RequestAsync(server, "Write tag values on the controller", summary, ct), ct);

    /// <summary>
    /// Writes tag values. Everything is checked first; then <paramref name="approve"/>, if given, is asked with a summary
    /// of the writes (it throws when the engineer does not approve). A test passes null: it asked once for the whole test.
    /// </summary>
    internal static async Task<TagWriteResult> WriteTagsCoreAsync(
        ProjectSessions sessions, ServerSettings settings, TagValueInput[] values, string? program, bool rewriteWholeTag,
        Func<string, Task<Approval>>? approve, CancellationToken ct)
    {
        if (!settings.EnableLiveWrites)
            throw new ToolException($"Live tag writes are turned off. They are turned on with {ServerSettings.LiveWritesVariable}=1 in this server's settings (then restart it).");
        var s = await RequireOnlineAsync(sessions, ct).ConfigureAwait(false);
        if (values.Length == 0) throw new ToolException("No values given.");
        if (values.Length > 50) throw new ToolException("Write at most 50 values a call.");

        // Check everything before writing anything, grouped by the tag that is written.
        var groups = new List<(Resolved Tag, List<(TagValueInput Input, Resolved Path, string Value)> Edits)>();
        foreach (var v in values)
        {
            var r = Resolve(s, v.Tag, program);
            if (r.Constant) throw new ToolException($"{r.Base} is a constant tag. Nothing was written.");
            var whole = r.Member.Length == 0 && r.Kind is ReadKind.Atomic or ReadKind.String;
            if (!whole && !rewriteWholeTag)
                throw new ToolException($"{v.Tag}: the SDK writes whole tags only, so writing it means rewriting all of {r.Base} with the values read just before " +
                                        $"(about a second earlier); anything the controller changes in {r.Base} meanwhile is undone. Call again with rewriteWholeTag=true to go ahead. Nothing was written.");
            string value;
            try { value = Check(s, r, v.Value); }
            catch (LayoutException ex) { throw new ToolException($"{v.Tag}: {ex.Message} Nothing was written.", ex); }
            var group = groups.FindIndex(g => g.Tag.XPath == r.XPath);
            if (group < 0) groups.Add((r, [(v, r, value)]));
            else groups[group].Edits.Add((v, r, value));
        }

        string? approvedBy = null;
        if (approve is not null)
        {
            var list = string.Join("; ", values.Select(v => $"{v.Tag} := {v.Value}"));
            var rewrites = groups.Where(g => g.Edits.Any(e => e.Path.Member.Length > 0) || g.Tag.Kind is not (ReadKind.Atomic or ReadKind.String))
                                 .Select(g => g.Tag.Base).ToList();
            var summary = $"Write {values.Length} value(s) on the running controller at {s.OnlinePath} ({s.Name}): {list}." +
                (rewrites.Count > 0 ? $" These tags are read and written back whole, undoing anything the controller changes in them meanwhile (about a second): {string.Join(", ", rewrites)}." : "") +
                " The logic may act on the new values at once.";
            approvedBy = (await approve(summary).ConfigureAwait(false)).By;
        }

        var writes = new List<TagWrite>();
        var notes = new List<string>();
        foreach (var (tag, edits) in groups)
        {
            var done = writes.Count == 0 ? "Nothing was written." : $"Already written: {string.Join(", ", writes.Select(w => w.Tag))}.";
            try
            {
                if (edits.All(e => e.Path.Member.Length == 0) && tag.Kind is ReadKind.Atomic or ReadKind.String)
                {
                    foreach (var (input, r, value) in edits)
                    {
                        var before = await ReadTextAsync(s, r, ct).ConfigureAwait(false);
                        await s.WithSdkAsync(p => r.Kind == ReadKind.String
                            ? p.SetTagValueSTRINGAsync(r.XPath, OperationMode.Online, value)
                            : WriteAtomicAsync(p, r.XPath, r.DataType, value), ct).ConfigureAwait(false);
                        writes.Add(new TagWrite(input.Tag, before, await ReadTextAsync(s, r, ct).ConfigureAwait(false)));
                    }
                    continue;
                }
                var (befores, window, size) = await RewriteAsync(s, tag, edits, ct).ConfigureAwait(false);
                if (tag.Kind == ReadKind.Atomic)
                {
                    var word = Convert.ToInt64(await ReadAtomicAsync(s, tag.XPath, tag.DataType, ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                    for (var i = 0; i < edits.Count; i++)
                        writes.Add(new TagWrite(edits[i].Input.Tag, befores[i], ((word >> int.Parse(edits[i].Path.Member[1..], CultureInfo.InvariantCulture)) & 1).ToString(CultureInfo.InvariantCulture)));
                }
                else
                {
                    var afterBytes = (await s.WithSdkAsync(p => p.GetTagValueAsync(tag.XPath, OperationMode.Online, DataType.BYTE_ARRAY), ct).ConfigureAwait(false)).ToByteArray();
                    for (var i = 0; i < edits.Count; i++)
                        writes.Add(new TagWrite(edits[i].Input.Tag, befores[i], ReadBack(s, tag, edits[i].Path, afterBytes)));
                }
                notes.Add($"Rewrote all of {tag.Base} ({size} bytes); {window} ms passed between reading it and writing it back.");
                if (s.Layout.IsAoi(tag.DataType))
                    notes.Add($"{tag.Base} is an AOI instance: its internal state (timers, one-shot bits, latches) was written back too, as read.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ToolException)
            {
                LogWrites(s, writes, approvedBy);
                throw new ToolException($"Writing {string.Join(", ", edits.Select(e => e.Input.Tag))} failed: {(ex is LayoutException ? ex.Message : SdkErrors.Describe(ex))} {done}", ex);
            }
        }
        LogWrites(s, writes, approvedBy);
        return new TagWriteResult(writes, notes, $"Wrote {writes.Count} value(s) on the controller at {s.OnlinePath}.");
    }

    /// <summary>Checks a value against what a path leads to; returns it as it will be written.</summary>
    private static string Check(ProjectSession s, Resolved r, string value)
    {
        if (r.Member.Length == 0 && r.Kind == ReadKind.String)
            return value.Length <= 82 ? value : throw new LayoutException($"a STRING holds 82 characters; the text has {value.Length}.");
        if (r.Kind == ReadKind.Atomic)
        {
            if (r.Member.Length == 0)
                return DecoratedEditor.Format(r.DataType, "Decimal", value, out var problem) ?? throw new LayoutException(problem!);
            var bit = Regex.Match(r.Member, @"^\.(\d+)$");
            if (!bit.Success || r.DataType is "REAL" or "LREAL" or "BOOL") throw new LayoutException($"{r.Base} is a {r.DataType}; '{r.Member}' does not apply.");
            if (int.Parse(bit.Groups[1].Value, CultureInfo.InvariantCulture) >= s.Layout.ShapeOf(r.DataType).Size * 8) throw new LayoutException($"A {r.DataType} has no bit {bit.Groups[1].Value}.");
            return DecoratedEditor.Format("BOOL", "Decimal", value, out var p2) ?? throw new LayoutException(p2!);
        }
        // Try it on an empty copy of the tag: this checks the path and the value without the controller.
        var scratch = new byte[s.Layout.TagSize(r.DataType, r.Dims)];
        s.Layout.Write(scratch, r.DataType, r.Dims, r.Member, value, r.Base);
        return value;
    }

    /// <summary>Reads the whole tag, changes the members, writes it back; returns each member's value before, and the gap.</summary>
    private static Task<(List<string?> Befores, long WindowMs, int Size)> RewriteAsync(
        ProjectSession s, Resolved tag, List<(TagValueInput Input, Resolved Path, string Value)> edits, CancellationToken ct) =>
        s.WithSdkAsync(async p =>
        {
            var sw = Stopwatch.StartNew();
            var befores = new List<string?>();
            if (tag.Kind == ReadKind.Atomic)
            {
                // Bits of an integer tag: read the integer, set the bits, write it back.
                var word = Convert.ToInt64(await ReadAtomicCoreAsync(p, tag.XPath, tag.DataType).ConfigureAwait(false), CultureInfo.InvariantCulture);
                foreach (var e in edits)
                {
                    var bit = int.Parse(e.Path.Member[1..], CultureInfo.InvariantCulture);
                    befores.Add(((word >> bit) & 1).ToString(CultureInfo.InvariantCulture));
                    word = e.Value == "1" ? word | (1L << bit) : word & ~(1L << bit);
                }
                var size = s.Layout.ShapeOf(tag.DataType).Size;
                var text = (size switch { 1 => (long)unchecked((sbyte)word), 2 => unchecked((short)word), 4 => unchecked((int)word), _ => word }).ToString(CultureInfo.InvariantCulture);
                if (tag.DataType is "USINT" or "UINT" or "UDINT") text = (word & ((1L << (size * 8)) - 1)).ToString(CultureInfo.InvariantCulture);
                await WriteAtomicAsync(p, tag.XPath, tag.DataType, text).ConfigureAwait(false);
                return (befores, sw.ElapsedMilliseconds, size);
            }
            var bytes = (await p.GetTagValueAsync(tag.XPath, OperationMode.Online, DataType.BYTE_ARRAY).ConfigureAwait(false)).ToByteArray();
            foreach (var e in edits) befores.Add(s.Layout.Write(bytes, tag.DataType, tag.Dims, e.Path.Member, e.Value, tag.Base).Before);
            await p.SetTagValueAsync(tag.XPath, OperationMode.Online, bytes, DataType.BYTE_ARRAY).ConfigureAwait(false);
            return (befores, sw.ElapsedMilliseconds, bytes.Length);
        }, ct);

    private static string? ReadBack(ProjectSession s, Resolved tag, Resolved path, byte[] bytes)
    {
        try
        {
            return Convert.ToString(s.Layout.Read(bytes, tag.DataType, tag.Dims, path.Member, tag.Base), CultureInfo.InvariantCulture);
        }
        catch (LayoutException) { return null; }
    }

    // ── upload ────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "logix_upload")]
    [Description("Uploads the project a controller holds, with its current tag values, into a new .ACD file and " +
                 "opens it (offline). Takes a few minutes for a large project. Changes nothing on the controller.")]
    public static async Task<UploadResult> Upload(
        ProjectSessions sessions, ServerSettings settings, IProgress<ProgressNotificationValue> progress,
        [Description("Communications path of the controller, e.g. EmulateEthernet\\127.0.0.1.")] string commPath,
        [Description("The new .ACD file to write; must not exist yet.")] string outputPath,
        [Description("Close the open project even if it has unsaved changes (default false).")] bool discardUnsaved = false,
        CancellationToken ct = default)
    {
        var output = Path.GetFullPath(outputPath.Trim().Trim('"'));
        if (!output.EndsWith(".ACD", StringComparison.OrdinalIgnoreCase)) throw new ToolException("outputPath must be a .ACD file.");
        if (File.Exists(output)) throw new ToolException($"{output} already exists; give a new file name.");
        if (!Directory.Exists(Path.GetDirectoryName(output))) throw new ToolException($"The folder {Path.GetDirectoryName(output)} does not exist.");
        if (output.StartsWith(settings.WorkDirectory, StringComparison.OrdinalIgnoreCase)) throw new ToolException("Write the upload outside the server's work folder.");
        sessions.CheckUnsaved(discardUnsaved);
        var (path, _) = await CheckTargetAsync(commPath, settings, ct).ConfigureAwait(false);

        using var heartbeat = Heartbeat.Start(progress, "Uploading from the controller (a few minutes for a large project)");
        var sw = Stopwatch.StartNew();
        var folder = sessions.NewWorkFolder(Path.GetFileNameWithoutExtension(output));
        var working = Path.Combine(folder, Path.GetFileName(output));
        LogixProject sdk;
        try
        {
            sdk = await LogixProject.UploadToNewProjectAsync(working, path.ToString(), (RockwellAutomation.LogixDesigner.Logging.IOperationEvent?)null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDelete(folder);
            throw new ToolException($"The upload from {path} failed: {SdkErrors.Describe(ex)}", ex);
        }
        try
        {
            using (var src = new FileStream(working, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { sdk.Dispose(); } catch { /* best effort */ }
            TryDelete(folder);
            throw new ToolException($"The upload worked, but {output} could not be written: {ex.Message}", ex);
        }
        ActivityLog.Write("upload", path.ToString(), Path.GetFileName(output), $"saved to {output}");
        heartbeat.Say("Reading the uploaded project…");
        var session = await sessions.AdoptAsync(output, folder, working, sdk, ct).ConfigureAwait(false);
        var info = session.Reader.ControllerInfo();
        var summary = session.Reader.Summary();
        return new UploadResult(output, info.Name, info.ProcessorType, info.Revision, summary.Programs.Count, summary.ControllerTags,
            Math.Round(sw.Elapsed.TotalSeconds, 1),
            $"Uploaded {info.Name} from {path} to {output} and opened it (offline). Go online with logix_go_online.");
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static void LogWrites(ProjectSession s, IEnumerable<TagWrite> writes, string? approvedBy)
    {
        foreach (var w in writes) ActivityLog.Write("write tag", s.OnlinePath, s.Name, $"{w.Tag}: {w.Before} -> {w.After}" + Approved(approvedBy));
    }

    /// <summary>"; approved by NAME" for the activity log, or nothing when no form was filled in.</summary>
    internal static string Approved(string? by) => by is null ? "" : $"; approved by {by}";

    private static async Task<ProjectSession> RequireOnlineAsync(ProjectSessions sessions, CancellationToken ct)
    {
        var s = sessions.Require();
        if (!s.IsOnline || s.Sdk is null) throw new ToolException("The project is not online. Go online with logix_go_online first.");
        if (await s.CheckConnectionAsync(ct).ConfigureAwait(false) is { } lost) throw new ToolException(lost + " Nothing was done.");
        return s;
    }

    /// <summary>Checks the path may be used; returns it with the device found there (null when nobody answered and the check is off).</summary>
    private static async Task<(CommPath Path, DeviceInfo? Device)> CheckTargetAsync(string? commPath, ServerSettings settings, CancellationToken ct)
    {
        var path = CommPath.Parse(commPath);
        if (settings.EchoOnly)
        {
            var problem = EchoCheck.PathProblem(path, EchoCheck.IsLocalAddress, out var ip);
            if (problem is not null) throw new ToolException(problem + " Nothing was changed.");
            DeviceIdentity id;
            try { id = await ListIdentity.QueryAsync(ip!, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw new ToolException($"No controller answered at {ip}. Check that FactoryTalk Logix Echo is running with a controller there.", ex);
            }
            if (EchoCheck.DeviceProblem(id) is { } deviceProblem) throw new ToolException(deviceProblem + " Nothing was changed.");
            return (path!, ToInfo(id));
        }
        if (path is null) throw new ToolException("No communications path is set. Give one such as AB_ETHIP-1\\192.168.1.10\\Backplane\\0.");
        if (IPAddress.TryParse(path.Address, out var any))
            try { return (path, ToInfo(await ListIdentity.QueryAsync(any, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* not every path ends at a device that answers directly */ }
        return (path, null);
    }

    private static DeviceInfo ToInfo(DeviceIdentity id) =>
        new(id.ProductName, $"{id.MajorRevision}.{id.MinorRevision:D3}", $"16#{id.SerialNumber:X8}");

    private static async Task<OnlineState> StateAsync(ProjectSession s, ServerSettings settings, DeviceInfo? device, CancellationToken ct, string? message, List<string>? notes = null)
    {
        notes ??= [];
        var state = await s.WithSdkAsync(p => p.ReadConnectedStateAsync(ct), ct).ConfigureAwait(false);
        string? mode = null;
        if (state == ConnectedState.Online)
            try { mode = (await s.WithSdkAsync(p => p.ReadControllerModeAsync(ct), ct).ConfigureAwait(false)).ToString(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("The controller mode could not be read: " + SdkErrors.Describe(ex)); }
        else if (s.IsOnline)
        {
            notes.Add($"The connection to {s.OnlinePath} was lost.");
            s.OnlinePath = null;
        }
        var path = await s.WithSdkAsync(p => p.GetCommunicationsPathAsync(ct), ct).ConfigureAwait(false);
        if (device is null && CommPath.Parse(path) is { } cp && IPAddress.TryParse(cp.Address, out var ip) && (!settings.EchoOnly || EchoCheck.IsLocalAddress(ip)))
            try { device = ToInfo(await ListIdentity.QueryAsync(ip, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* nobody answering is a fine answer */ }
        return new OnlineState(state.ToString(), mode, path, device, notes,
            message ?? (state == ConnectedState.Online ? $"Online with the controller at {path} ({mode})." : $"{state}."));
    }

    private static async Task QuietOfflineAsync(ProjectSession s)
    {
        try { await s.WithSdkAsync(p => p.GoOfflineAsync(), CancellationToken.None).ConfigureAwait(false); }
        catch { /* it was not online */ }
    }

    private enum ReadKind { Atomic, String, Bytes }

    private sealed record Resolved(string Base, string XPath, string DataType, IReadOnlyList<int> Dims, string Member, ReadKind Kind, bool Constant);

    /// <summary>Finds the tag a path names (program scope first, aliases followed) and how to read it.</summary>
    private static Resolved Resolve(ProjectSession s, string request, string? program)
    {
        var text = request.Trim();
        for (var hops = 0; hops < 8; hops++)
        {
            var m = TagPath().Match(text);
            if (!m.Success) throw new ToolException($"'{request}' is not a tag path such as Motor1.Speed, Hist[3] or Drive:I.Status.3.");
            var name = m.Groups["base"].Value;
            var member = m.Groups["rest"].Value;
            string? programName = null;
            XElement? tag = null;
            if (program is not null)
            {
                programName = s.Reader.Summary().Programs.FirstOrDefault(p => p.Name.Equals(program.Trim(), StringComparison.OrdinalIgnoreCase))?.Name
                              ?? throw new ToolException($"No program '{program}'.");
                tag = s.Reader.TagElement(name, programName);
            }
            if (tag is null) { programName = null; tag = s.Reader.TagElement(name, "Controller"); }
            if (tag is null) throw new ToolException($"There is no tag {name}" + (program is null ? " in controller scope." : $" in program {program} or controller scope."));
            if (tag.Attr("TagType") == "Alias")
            {
                var target = tag.Attr("AliasFor") ?? throw new ToolException($"Alias {name} has no target.");
                text = target + member;
                if (programName is null) program = null; // a controller alias names a controller tag
                continue;
            }
            var type = tag.Attr("DataType") ?? throw new ToolException($"{name} has no data type.");
            var dims = TagLayout.ParseDims(tag.Attr("Dimensions"));
            var xpath = programName is null
                ? $"Controller/Tags/Tag[@Name='{tag.Attr("Name")}']"
                : $"Controller/Programs/Program[@Name='{programName}']/Tags/Tag[@Name='{tag.Attr("Name")}']";
            var kind = dims.Count == 0 && TagLayout.IsAtomic(type) ? ReadKind.Atomic
                : dims.Count == 0 && type.Equals("STRING", StringComparison.OrdinalIgnoreCase) ? ReadKind.String
                : ReadKind.Bytes;
            if (kind == ReadKind.String && member.Length > 0) kind = ReadKind.Bytes;
            return new Resolved(tag.Attr("Name")!, xpath, type, dims, member, kind, tag.Attr("Constant") == "true");
        }
        throw new ToolException($"{request}: too many aliases in a row.");
    }

    private static Task<object?> ReadAtomicAsync(ProjectSession s, string xpath, string type, CancellationToken ct) =>
        s.WithSdkAsync(p => ReadAtomicCoreAsync(p, xpath, type), ct);

    private static async Task<object?> ReadAtomicCoreAsync(LogixProject p, string xpath, string type) => type.ToUpperInvariant() switch
        {
            "BOOL" => (object)(await p.GetTagValueBOOLAsync(xpath, OperationMode.Online).ConfigureAwait(false) ? 1 : 0),
            "SINT" => (object)(await p.GetTagValueSINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "INT" => (object)(await p.GetTagValueINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "DINT" => (object)(await p.GetTagValueDINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "LINT" => (object)(await p.GetTagValueLINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "USINT" => (object)(await p.GetTagValueUSINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "UINT" => (object)(await p.GetTagValueUINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "UDINT" => (object)(await p.GetTagValueUDINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "ULINT" => (object)(await p.GetTagValueULINTAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
            "REAL" => (object)(Tidy(await p.GetTagValueREALAsync(xpath, OperationMode.Online).ConfigureAwait(false))),
            _ => (object)(await p.GetTagValueLREALAsync(xpath, OperationMode.Online).ConfigureAwait(false)),
        };

    private static double Tidy(float f) => double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static async Task<string?> ReadTextAsync(ProjectSession s, Resolved r, CancellationToken ct)
    {
        try
        {
            return r.Kind == ReadKind.String
                ? await s.WithSdkAsync(p => p.GetTagValueSTRINGAsync(r.XPath, OperationMode.Online), ct).ConfigureAwait(false)
                : Convert.ToString(await ReadAtomicAsync(s, r.XPath, r.DataType, ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static Task WriteAtomicAsync(LogixProject p, string xpath, string type, string value) => type.ToUpperInvariant() switch
    {
        "BOOL" => p.SetTagValueBOOLAsync(xpath, OperationMode.Online, value == "1"),
        "SINT" => p.SetTagValueSINTAsync(xpath, OperationMode.Online, sbyte.Parse(value, CultureInfo.InvariantCulture)),
        "INT" => p.SetTagValueINTAsync(xpath, OperationMode.Online, short.Parse(value, CultureInfo.InvariantCulture)),
        "DINT" => p.SetTagValueDINTAsync(xpath, OperationMode.Online, int.Parse(value, CultureInfo.InvariantCulture)),
        "LINT" => p.SetTagValueLINTAsync(xpath, OperationMode.Online, long.Parse(value, CultureInfo.InvariantCulture)),
        "USINT" => p.SetTagValueUSINTAsync(xpath, OperationMode.Online, byte.Parse(value, CultureInfo.InvariantCulture)),
        "UINT" => p.SetTagValueUINTAsync(xpath, OperationMode.Online, ushort.Parse(value, CultureInfo.InvariantCulture)),
        "UDINT" => p.SetTagValueUDINTAsync(xpath, OperationMode.Online, uint.Parse(value, CultureInfo.InvariantCulture)),
        "ULINT" => p.SetTagValueULINTAsync(xpath, OperationMode.Online, ulong.Parse(value, CultureInfo.InvariantCulture)),
        "REAL" => p.SetTagValueREALAsync(xpath, OperationMode.Online, float.Parse(value, CultureInfo.InvariantCulture)),
        _ => p.SetTagValueLREALAsync(xpath, OperationMode.Online, double.Parse(value, CultureInfo.InvariantCulture)),
    };

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); } catch { /* best effort */ }
    }

    [GeneratedRegex(@"^(?<base>[A-Za-z_][A-Za-z0-9_]*(?::[A-Za-z0-9_]+)*)(?<rest>(?:\.[A-Za-z0-9_]+|\[\s*\d+\s*(?:,\s*\d+\s*){0,2}\])*)$")]
    private static partial Regex TagPath();
}
