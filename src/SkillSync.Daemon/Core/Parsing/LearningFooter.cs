using System.Text.RegularExpressions;

namespace SkillSync.Daemon.Core.Parsing;

/// <summary>
/// Migration guard for the continuous-learning note that SkillDial 1.x appended to provider copies of personal skills.
/// SkillDial 2.0 no longer writes it: the startup resync rewrites old copies, and inbound edits strip it so an old copy
/// edited in an AI tool never pulls the note into the canonical skill. Remove in 2.1.
/// </summary>
public static partial class LearningFooter
{
    public const string Start = "<!-- skilldial:learning:start -->";

    [GeneratedRegex(@"(?:\r?\n)*<!-- skilldial:learning:start -->[\s\S]*?<!-- skilldial:learning:end -->(?:\r?\n)*", RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    /// <summary>Removes the note (and the blank lines around it) wherever it appears.</summary>
    public static string Strip(string markdown) =>
        markdown.Contains(Start, StringComparison.Ordinal) ? Block().Replace(markdown, "\n").TrimEnd('\r', '\n') + "\n" : markdown;
}
