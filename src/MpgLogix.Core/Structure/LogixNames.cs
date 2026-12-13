using System.Text.RegularExpressions;

namespace MpgLogix.Core.Structure;

/// <summary>Logix Designer naming rules for controllers, programs, routines, tasks, tags and modules.</summary>
public static partial class LogixNames
{
    /// <summary>The rule in words, for refusal messages.</summary>
    public const string Rule =
        "Letters, digits and underscores; starts with a letter or underscore; no two underscores in a row; " +
        "does not end with an underscore; at most 40 characters.";

    /// <summary>True when <paramref name="name"/> is a valid Logix component name.</summary>
    public static bool IsValid(string? name) =>
        name is not null && name.Length <= 40 && Shape().IsMatch(name) && !name.Contains("__") && !name.EndsWith('_');

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Shape();
}
