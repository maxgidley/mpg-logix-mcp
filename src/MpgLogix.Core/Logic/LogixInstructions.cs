namespace MpgLogix.Core.Logic;

/// <summary>Logix 5000 ladder instruction mnemonics, and which operands are names rather than tags.</summary>
public static class LogixInstructions
{
    /// <summary>Instructions available in ladder (RLL) routines.</summary>
    public static readonly HashSet<string> Ladder = new(StringComparer.OrdinalIgnoreCase)
    {
        // bit
        "XIC", "XIO", "OTE", "OTL", "OTU", "ONS", "OSR", "OSF",
        // timers and counters
        "TON", "TOF", "RTO", "TONR", "TOFR", "RTOR", "CTU", "CTD", "CTUD", "RES",
        // compare
        "CMP", "EQU", "NEQ", "LES", "LEQ", "GRT", "GEQ", "LIM", "MEQ",
        // IEC names Logix Designer v32+ also accepts (and exports)
        "EQ", "NE", "LT", "LE", "GT", "GE", "LIMIT", "MOVE",
        // compute and math
        "CPT", "ADD", "SUB", "MUL", "DIV", "MOD", "SQR", "SQRT", "NEG", "ABS", "SIN", "COS", "TAN", "ASN", "ACS", "ATN",
        "LN", "LOG", "XPY", "DEG", "RAD", "TRN", "TRUNC",
        // move and logical
        "MOV", "MVM", "BTD", "BTDT", "CLR", "SWPB", "AND", "OR", "XOR", "NOT", "BAND", "BOR", "BXOR", "BNOT",
        // array and file
        "FAL", "FSC", "COP", "CPS", "FLL", "AVE", "SRT", "STD", "SIZE", "BSL", "BSR", "FFL", "FFU", "LFL", "LFU", "DDT", "FBC",
        // sequencers
        "SQI", "SQO", "SQL",
        // program control
        "JMP", "LBL", "JXR", "JSR", "SBR", "RET", "TND", "MCR", "UID", "UIE", "SFR", "SFP", "EVENT", "AFI", "NOP", "EOT", "IOT",
        // special
        "GSV", "SSV", "PID", "MSG", "DTR", "TOD", "FRD", "ALMD", "ALMA",
        // string and ASCII
        "CONCAT", "DELETE", "FIND", "INSERT", "MID", "STOD", "STOR", "DTOS", "RTOS", "UPPER", "LOWER",
        "ABL", "ACB", "ACL", "AHL", "ARD", "ARL", "AWA", "AWT",
        // equipment phase
        "PSC", "PCMD", "PFL", "PCLF", "PXRQ", "PRNP", "PPD", "PATT", "PDET", "POVR",
        // motion state, move, event, group and coordinated
        "MSO", "MSF", "MASD", "MASR", "MDO", "MDF", "MDS", "MAFR", "MAS", "MAH", "MAJ", "MAM", "MAG", "MCD", "MRP",
        "MCCP", "MCSV", "MAPC", "MATC", "MDAC", "MGS", "MGSD", "MGSR", "MGSP", "MAW", "MDW", "MAR", "MDR", "MAOC", "MDOC",
        "MRAT", "MAHD", "MRHD", "MCS", "MCLM", "MCCM", "MCCD", "MCT", "MCTP", "MCTO", "MCTPO", "MDCC", "MCPM", "MDSC",
        // safety (GuardLogix)
        "DCS", "DCST", "DCSTL", "DCSTM", "DCSRT", "DCM", "DCA", "DCAF", "SMAT", "THRS", "THRSE", "TSAM", "TSSM",
        "CROUT", "DIN", "EMSTP", "ENPEN", "FPMS", "FSBM", "LC", "MMVC", "RIN", "ROUT", "ESTOP", "OSFI", "OSRI", "SAFETYMASK",
        // timers with high accuracy, misc
        "TONR", "TOFR", "RTOR", "SETD", "CTUD",
    };

    /// <summary>Operand positions (0-based) that hold a name that is not a tag: a routine, label, object class or attribute.</summary>
    public static readonly Dictionary<string, int[]> NameOperands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["JSR"] = [0, 1], // routine name, parameter count
        ["JMP"] = [0],
        ["LBL"] = [0],
        ["GSV"] = [0, 1, 2], // class, instance, attribute
        ["SSV"] = [0, 1, 2],
        ["EVENT"] = [0], // task
        ["SFR"] = [0, 1], // routine, step
        ["SFP"] = [0, 1],
        ["MSG"] = [], // the message tag is a tag
        ["PXRQ"] = [1], // external request: Download Input Parameters, Upload All ... (many, several words)
    };

    /// <summary>
    /// Operand positions (0-based) that take one of a few fixed words rather than a tag, compared like
    /// <see cref="IsSafetyChoice"/>. A word not in the list is still checked as a tag, so a typo is reported.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<int, HashSet<string>>> ChoiceOperands = new(StringComparer.OrdinalIgnoreCase)
    {
        // PCMD(phase, command, result) and POVR(phase, command, result)
        ["PCMD"] = new() { [1] = ["start", "stop", "hold", "restart", "abort", "reset", "pause", "autopause", "resume"] },
        ["POVR"] = new() { [1] = ["hold", "stop", "abort"] },
        // FAL(control, length, position, mode, dest, expression) and FSC(control, length, position, mode, expression)
        ["FAL"] = new() { [3] = ["all", "inc"] },
        ["FSC"] = new() { [3] = ["all", "inc"] },
    };

    /// <summary>Whether operand <paramref name="index"/> of <paramref name="instruction"/> is one of its fixed words rather than a tag.</summary>
    public static bool IsChoice(string instruction, int index, string operand) =>
        ChoiceOperands.TryGetValue(instruction, out var at) && at.TryGetValue(index, out var words) && words.Contains(Normalize(operand));

    private static string Normalize(string operand) =>
        new(operand.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>GuardLogix safety instructions.</summary>
    public static readonly HashSet<string> SafetyInstructions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DCS", "DCST", "DCSTL", "DCSTM", "DCSRT", "DCM", "DCA", "DCAF", "SMAT", "THRS", "THRSE", "TSAM", "TSSM",
        "CROUT", "DIN", "EMSTP", "ENPEN", "FPMS", "FSBM", "LC", "MMVC", "RIN", "ROUT", "ESTOP",
    };

    /// <summary>
    /// Fixed choices that safety instructions take as operands (safety function, input type, restart and cold-start
    /// type), compared without case, spaces or punctuation: Logix accepts "Emergency Stop", "EmergencyStop" and
    /// "EMERGENCY_STOP" alike.
    /// </summary>
    private static readonly HashSet<string> SafetyChoices =
    [
        "emergencystop", "doormonitor", "lightcurtain", "enablependant", "safetymat", "safetygate", "twohandrunstation",
        "equivalentactivehigh", "equivalentactivelow", "complementary", "manual", "automatic",
    ];

    /// <summary>Whether an operand of a safety instruction is one of its fixed choices rather than a tag.</summary>
    public static bool IsSafetyChoice(string operand) =>
        SafetyChoices.Contains(Normalize(operand));

    /// <summary>Operand positions that are expressions (identifiers inside may be functions and operators).</summary>
    public static readonly Dictionary<string, int[]> ExpressionOperands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CPT"] = [1],
        ["CMP"] = [0],
        ["FAL"] = [5],
        ["FSC"] = [4], // FSC has no destination operand, so its expression comes one earlier than FAL's
    };

    /// <summary>Operators and functions that may appear inside expressions.</summary>
    public static readonly HashSet<string> ExpressionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "XOR", "NOT", "MOD", "ABS", "SQR", "SQRT", "SIN", "COS", "TAN", "ASN", "ACS", "ATN", "LN", "LOG",
        "DEG", "RAD", "TRN", "TRUNC", "FRD", "TOD",
    };
}
