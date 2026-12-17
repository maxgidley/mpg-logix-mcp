using System.Text;
using System.Text.RegularExpressions;

namespace MpgLogix.Core.Logic;

/// <summary>What a rung refers to, and what it gets wrong.</summary>
public sealed record RungCheck(
    IReadOnlyList<string> Instructions,
    IReadOnlyList<string> UnknownInstructions,
    IReadOnlyList<string> UnknownTags,
    IReadOnlyList<string> UnknownRoutines,
    string? SyntaxProblem,
    IReadOnlyList<string>? OperandProblems = null)
{
    public bool Ok => UnknownInstructions.Count == 0 && UnknownTags.Count == 0 && UnknownRoutines.Count == 0 && SyntaxProblem is null &&
                      (OperandProblems is null || OperandProblems.Count == 0);
}

/// <summary>What a rung may refer to in its routine's scope.</summary>
/// <param name="Tags">Base tag names visible to the routine: controller tags plus its program's tags.</param>
/// <param name="Aois">Add-On Instruction names in the project.</param>
/// <param name="Routines">Routine names in the program (JSR targets).</param>
/// <param name="AoiOperands">For each AOI, how many operands a call gives: the instance tag plus its required parameters.</param>
public sealed record RungScope(ISet<string> Tags, ISet<string> Aois, ISet<string> Routines, IReadOnlyDictionary<string, int>? AoiOperands = null);

/// <summary>
/// Checks ladder rung text against the project before it is imported. Logix Designer's import rejects only
/// syntax errors; a rung naming a tag or an instruction that does not exist imports without complaint and
/// leaves the routine unverifiable. This catches those. It is a guard, not a full verifier: it understands
/// neutral rung text (instructions, branches, operands, array indexes and CPT/CMP expressions).
/// </summary>
public static partial class RungChecker
{
    public static RungCheck Check(string rungText, RungScope scope)
    {
        var text = rungText.Trim().TrimEnd(';');
        var instructions = new List<string>();
        var unknownInstr = new List<string>();
        var unknownTags = new List<string>();
        var unknownRoutines = new List<string>();
        var operandProblems = new List<string>();

        if (Balance(text) is { } balanceProblem)
            return new RungCheck([], [], [], [], balanceProblem);

        foreach (var (name, operands) in Parse(text))
        {
            instructions.Add(name);
            var upper = name.ToUpperInvariant();
            var isAoi = scope.Aois.Contains(name);
            if (isAoi && scope.AoiOperands is { } counts && counts.TryGetValue(name, out var expected))
            {
                if (operands.Count != expected)
                    operandProblems.Add($"{name} takes {expected} operand(s) (the instance tag and its required parameters), not {operands.Count}");
                var missing = operands.Select((o, i) => (o.Trim(), i)).Where(x => x.Item1 == "?").Select(x => x.i + 1).ToList();
                if (missing.Count > 0) operandProblems.Add($"{name} operand(s) {string.Join(", ", missing)} are ? (not given)");
            }
            if (!isAoi && !LogixInstructions.Ladder.Contains(upper))
            {
                unknownInstr.Add(name);
                continue;
            }

            for (var i = 0; i < operands.Count; i++)
            {
                var operand = operands[i].Trim();
                if (operand.Length == 0 || operand == "?") continue;

                if (!isAoi && LogixInstructions.NameOperands.TryGetValue(upper, out var named) && named.Contains(i))
                {
                    if (upper == "JSR" && i == 0 && !scope.Routines.Contains(operand)) unknownRoutines.Add(operand);
                    continue;
                }

                // A safety instruction's fixed choices (Emergency Stop, Manual ...) are not tags; its first operand always is.
                if (!isAoi && i > 0 && LogixInstructions.SafetyInstructions.Contains(upper) && !scope.Tags.Contains(operand) && LogixInstructions.IsSafetyChoice(operand))
                    continue;

                // Fixed words such as PCMD's Start or FSC's ALL mode.
                if (!isAoi && !scope.Tags.Contains(operand) && LogixInstructions.IsChoice(upper, i, operand))
                    continue;

                var expression = !isAoi && LogixInstructions.ExpressionOperands.TryGetValue(upper, out var exprAt) && exprAt.Contains(i);
                foreach (var tag in TagNames(operand, expression))
                    if (!scope.Tags.Contains(tag)) unknownTags.Add(tag);
            }
        }

        return new RungCheck(instructions.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            unknownInstr.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            unknownTags.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            unknownRoutines.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            instructions.Count == 0 && text.Length > 0 ? "No instruction found in the rung." : null,
            operandProblems);
    }

    /// <summary>The instructions of a rung, in order, with their operands. Branch brackets and commas are skipped.</summary>
    internal static IEnumerable<(string Name, List<string> Operands)> Parse(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                var name = text[start..i];
                while (i < text.Length && text[i] == ' ') i++;
                if (i < text.Length && text[i] == '(')
                {
                    var (operands, end) = Operands(text, i);
                    i = end;
                    yield return (name, operands);
                }
                else
                {
                    yield return (name, []); // an instruction without operands would be odd; let the name be judged
                }
                continue;
            }
            i++; // branch structure ( [ , ] ) and spaces
        }
    }

    /// <summary>Splits the operand list starting at the '(' at <paramref name="open"/>; returns the operands and the index after ')'.</summary>
    private static (List<string> Operands, int End) Operands(string text, int open)
    {
        var operands = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var inString = false;
        for (var i = open + 1; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'' ) inString = !inString;
            if (!inString)
            {
                if (c is '(' or '[') depth++;
                else if (c == ']') depth--;
                else if (c == ')')
                {
                    if (depth == 0)
                    {
                        operands.Add(current.ToString());
                        return (operands.Count == 1 && operands[0].Trim().Length == 0 ? [] : operands, i + 1);
                    }
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    operands.Add(current.ToString());
                    current.Clear();
                    continue;
                }
            }
            current.Append(c);
        }
        operands.Add(current.ToString());
        return (operands, text.Length);
    }

    /// <summary>
    /// Base tag names in one operand: the name before any member or index, plus tags used as array indexes.
    /// In an expression operand (CPT, CMP, FAL ...) every identifier that is not an operator or function is a tag.
    /// Literals, module tags (containing ':') and cross-program references (starting with '\') are skipped.
    /// </summary>
    internal static IEnumerable<string> TagNames(string operand, bool expression)
    {
        if (operand.StartsWith('\'')) yield break;
        foreach (Match m in Reference().Matches(operand))
        {
            var word = m.Groups["name"].Value;
            if (m.Index > 0 && operand[m.Index - 1] is '.' or '\\' or ':' or '#') continue; // member, cross-program, module or radix literal
            var after = m.Index + m.Length;
            if (after < operand.Length && operand[after] == ':') continue; // module tag such as Local:1:I
            if (expression && LogixInstructions.ExpressionWords.Contains(word.ToUpperInvariant())) continue;
            if (IsRadixPrefix(operand, m.Index)) continue;
            yield return word;
        }
    }

    private static bool IsRadixPrefix(string s, int at) =>
        at > 0 && char.IsDigit(s[at - 1]); // e.g. the "e" of 1.5e3 or "C" of 16#FC

    /// <summary>Unbalanced parentheses or brackets, as a message; null when balanced.</summary>
    private static string? Balance(string text)
    {
        int paren = 0, bracket = 0;
        var inString = false;
        foreach (var c in text)
        {
            if (c == '\'') inString = !inString;
            if (inString) continue;
            if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            if (paren < 0 || bracket < 0) break;
        }
        return paren != 0 ? "Unbalanced parentheses in the rung." : bracket != 0 ? "Unbalanced [ ] in the rung." : null;
    }

    [GeneratedRegex(@"(?<name>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex Reference();
}
