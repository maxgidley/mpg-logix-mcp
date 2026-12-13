using System.ComponentModel;
using ModelContextProtocol.Server;
using MpgLogix.Core.L5x;
using MpgLogix.Server.Sessions;

namespace MpgLogix.Server.Tools;

/// <summary>Read-only views of the open project. All names are case-insensitive.</summary>
[McpServerToolType]
public static class BrowseTools
{
    [McpServerTool(Name = "logix_get_routine", ReadOnly = true)]
    [Description("A program routine's logic: ladder rungs (number, neutral text, comment) or structured text lines, " +
                 "a page at a time. FBD and SFC routines are not shown as text yet.")]
    public static RoutineContent GetRoutine(
        ProjectSessions sessions,
        [Description("Program name.")] string program,
        [Description("Routine name.")] string routine,
        [Description("First rung or line to return (default 0).")] int offset = 0,
        [Description("How many rungs or lines to return (default 100, max 1000).")] int limit = 100) =>
        Lookup(() => sessions.Require().Reader.Routine(program, routine, offset, limit));

    [McpServerTool(Name = "logix_find_tags", ReadOnly = true)]
    [Description("Finds tags in the open project (offline values from the project file). Filters combine. " +
                 "Returns name, scope, data type, dimensions, alias target, description and, for atomic tags, the value.")]
    public static TagList FindTags(
        ProjectSessions sessions,
        [Description("Name filter: a substring, or a pattern with * and ? (e.g. 'Motor*_Run').")] string? name = null,
        [Description("'Controller', a program name, or omit for every scope.")] string? scope = null,
        [Description("Exact data type, e.g. TIMER or a UDT name.")] string? dataType = null,
        [Description("Substring of the description.")] string? description = null,
        [Description("Skip this many matches (default 0).")] int offset = 0,
        [Description("Maximum matches to return (default 200).")] int limit = 200) =>
        Lookup(() => sessions.Require().Reader.FindTags(scope, name, dataType, description, offset, limit));

    [McpServerTool(Name = "logix_get_tag", ReadOnly = true)]
    [Description("One tag with its full offline value from the project file: structures as member maps, arrays as lists.")]
    public static TagDetail GetTag(
        ProjectSessions sessions,
        [Description("Tag name (the base tag, without members or indexes).")] string name,
        [Description("'Controller' or a program name; needed only when the name exists in several scopes.")] string? scope = null) =>
        Lookup(() => sessions.Require().Reader.Tag(name, scope));

    [McpServerTool(Name = "logix_list_datatypes", ReadOnly = true)]
    [Description("The project's user-defined data types (UDTs) with member counts. includeAll=true adds the " +
                 "product-defined and module (IO) types Logix Designer exports with them.")]
    public static IReadOnlyList<DataTypeInfo> ListDataTypes(
        ProjectSessions sessions,
        [Description("Also list product-defined and module types (default false).")] bool includeAll = false) =>
        sessions.Require().Reader.ListDataTypes(includeAll);

    [McpServerTool(Name = "logix_get_datatype", ReadOnly = true)]
    [Description("A user-defined data type's members: name, type, array size, radix, bit number and description.")]
    public static DataTypeDetail GetDataType(ProjectSessions sessions, [Description("Data type name.")] string name) =>
        Lookup(() => sessions.Require().Reader.DataType(name));

    [McpServerTool(Name = "logix_list_aois", ReadOnly = true)]
    [Description("The project's Add-On Instruction definitions with revision and parameter count.")]
    public static IReadOnlyList<AoiInfo> ListAois(ProjectSessions sessions) => sessions.Require().Reader.ListAois();

    [McpServerTool(Name = "logix_get_aoi", ReadOnly = true)]
    [Description("An Add-On Instruction definition: parameters, local tags and (unless source-protected) its routines' logic.")]
    public static AoiDetail GetAoi(
        ProjectSessions sessions,
        [Description("AOI name.")] string name,
        [Description("Include the routines' rungs and lines (default true).")] bool includeLogic = true) =>
        Lookup(() => sessions.Require().Reader.Aoi(name, includeLogic));

    [McpServerTool(Name = "logix_list_modules", ReadOnly = true)]
    [Description("The I/O configuration as a tree from the controller (Local): catalog number, revision, parent, " +
                 "slot or IP address, inhibit state, and the input tag prefix. depth gives the nesting level.")]
    public static IReadOnlyList<ModuleInfo> ListModules(ProjectSessions sessions) => sessions.Require().Reader.ListModules();

    private static T Lookup<T>(Func<T> read)
    {
        try { return read(); }
        catch (ProjectLookupException ex) { throw new ToolException(ex.Message, ex); }
    }
}
