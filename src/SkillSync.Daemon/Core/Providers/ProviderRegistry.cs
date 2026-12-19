using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Transpilers;

namespace SkillSync.Daemon.Core.Providers;

/// <summary>
/// A folder under the user's home (forward slashes) that holds skills. <see cref="FlatExtension"/> marks one file per skill
/// (<c>~/.claude/commands/&lt;slug&gt;.md</c>) instead of <c>&lt;slug&gt;/SKILL.md</c>. A mirror with <see cref="WhenAnyExists"/>
/// is written only while one of those folders exists. A root that is not a <see cref="WriteTarget"/> is watched for edits only.
/// </summary>
public sealed record SkillRoot(string Path, IReadOnlyList<string>? WhenAnyExists = null, bool WriteTarget = true, string? FlatExtension = null);

/// <summary>An MCP configuration file SkillDial can register itself in. A null path is resolved in code (Claude Desktop).</summary>
public sealed record McpClientDefinition(string Id, string DisplayName, string? HomeRelativePath, bool Toml = false);

/// <summary>
/// One AI tool. A tool with a <see cref="Type"/> receives skills in its own folders; a tool without one (Cursor, Copilot) is
/// listed only because it already loads the folders of the tools in <see cref="ReadsSkillsOf"/>, so a separate copy would
/// make it list each skill twice.
/// </summary>
public sealed record ProviderDefinition(
    string Key,
    ProviderType? Type,
    string DisplayName,
    IReadOnlyList<SkillRoot> GlobalRoots,
    string? ProjectFolder,
    string? ProjectLabel,
    IReadOnlyList<string> DetectAny,
    IReadOnlyList<McpClientDefinition> McpClients,
    IReadOnlyList<string> ReadsSkillsOf,
    ISkillTranspiler? Transpiler,
    string Summary)
{
    public bool IsSkillTarget => Type is not null;

    /// <summary>The folder a skill is written to first, e.g. <c>.claude/skills</c>.</summary>
    public string PrimaryRoot => GlobalRoots.First(root => root.WriteTarget).Path;
}

/// <summary>
/// Every AI tool SkillDial knows, in one table: where its skills live globally and in a project, how it is detected and where
/// its MCP configuration is. Changing a tool's folder layout is a change to its row here.
/// </summary>
public static class ProviderRegistry
{
    public static readonly IReadOnlyList<ProviderDefinition> All =
    [
        new("claude", ProviderType.Claude, "Claude",
            [new(".claude/skills"), new(".claude/commands", WriteTarget: false, FlatExtension: ".md")],
            ".claude/skills", "Claude (.claude/skills)",
            // Detected from what Claude Code and Claude Desktop leave behind (ProviderDiscoveryService.DetectClaude),
            // never from a ~/.claude/skills folder, which can be a leftover.
            DetectAny: [],
            [new("claude-desktop", "Claude Desktop", null), new("claude-code", "Claude Code", ".claude.json")],
            ReadsSkillsOf: [], new ClaudeTranspiler(),
            "Claude Code and Claude Desktop load ~/.claude/skills."),
        new("gemini", ProviderType.Gemini, "Gemini & Antigravity",
            [
                new(".gemini/skills"),
                new(".gemini/antigravity/skills", WhenAnyExists: [".gemini/antigravity"]),
                // Antigravity's global customization root, which the IDE and the current CLI read.
                new(".gemini/config/skills", WhenAnyExists: [".gemini/config", ".gemini/antigravity-ide", ".gemini/antigravity-cli"])
            ],
            ".gemini/skills", "Gemini & Antigravity (.gemini/skills)",
            DetectAny: [".gemini"],
            [
                new("gemini-cli", "Google Gemini CLI", ".gemini/settings.json"),
                new("antigravity-ide", "Antigravity IDE & CLI", ".gemini/config/mcp_config.json"),
                new("antigravity", "Google Antigravity (older builds)", ".gemini/antigravity/mcp_config.json")
            ],
            ReadsSkillsOf: [], new GeminiTranspiler(),
            "Gemini CLI loads ~/.gemini/skills; Antigravity also gets a copy in its own folders."),
        // Codex reads ~/.agents/skills. ~/.codex/skills is its deprecated location and Codex does not de-duplicate the two,
        // so SkillDial writes only ~/.agents/skills (its .system built-ins are still listed by BuiltInCatalogScanner).
        new("codex", ProviderType.Codex, "ChatGPT / OpenAI Codex",
            [new(".agents/skills")],
            ".agents/skills", "Codex, Antigravity & agents (.agents/skills)",
            DetectAny: [".codex", ".agents"],
            [new("codex", "ChatGPT / OpenAI Codex", ".codex/config.toml", Toml: true)],
            ReadsSkillsOf: [], new CodexTranspiler(),
            "Codex loads ~/.agents/skills."),
        new("cursor", null, "Cursor",
            [], ".cursor/skills", null,
            DetectAny: [".cursor"],
            [new("cursor", "Cursor", ".cursor/mcp.json")],
            ReadsSkillsOf: ["claude", "codex"], null,
            "Cursor loads skills from ~/.claude/skills and ~/.agents/skills, so it receives every skill synced to Claude or Codex."),
        new("copilot", null, "GitHub Copilot",
            [], ".github/skills", null,
            DetectAny: [".copilot"],
            [],
            ReadsSkillsOf: ["claude"], null,
            "Copilot in VS Code loads ~/.claude/skills, so it receives every skill synced to Claude. " +
            "Copilot reads MCP servers from VS Code's mcp.json: add the command SkillDial.exe with the argument mcp-stdio.")
    ];

    /// <summary>Tools that received their own copies before SkillDial 2.0, with what to use instead.</summary>
    public static readonly IReadOnlyDictionary<string, string> RemovedProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["cursor"] = "Cursor loads ~/.claude/skills and ~/.agents/skills: use claude or codex.",
        ["copilot"] = "GitHub Copilot loads ~/.claude/skills: use claude.",
        ["windsurf"] = "Windsurf was removed in SkillDial 2.0.",
        ["cline"] = "Cline was removed in SkillDial 2.0.",
        ["roocode"] = "Roo Code was removed in SkillDial 2.0."
    };

    /// <summary>Global folders SkillDial 1.x wrote for tools it no longer writes to; the 2.0 migration retires its copies there.</summary>
    public static readonly IReadOnlyList<SkillRoot> RetiredRoots =
    [
        new(".codex/skills"), new(".cursor/rules", FlatExtension: ".mdc"), new(".copilot/skills"),
        new(".codeium/windsurf/skills"), new("Documents/Cline/Rules", FlatExtension: ".md"), new(".roo/rules", FlatExtension: ".md")
    ];

    public static IEnumerable<ProviderDefinition> SkillTargets => All.Where(provider => provider.IsSkillTarget);

    public static ProviderDefinition Get(ProviderType type) =>
        All.FirstOrDefault(provider => provider.Type == type) ?? throw new ArgumentOutOfRangeException(nameof(type), type, "Not a provider.");

    public static ProviderDefinition? Find(string key) =>
        All.FirstOrDefault(provider => string.Equals(provider.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The provider type behind a skill-target key such as <c>claude</c>; null for unknown, removed or read-only tools.</summary>
    public static ProviderType? TargetType(string key) => Find(key)?.Type;

    /// <summary>
    /// Splits provider names from a caller into known skill targets and retired names. Unknown names throw. A call naming
    /// only retired tools throws too, so it never succeeds as a silent no-op.
    /// </summary>
    public static (IReadOnlyList<string> Known, IReadOnlyList<string> Notes) ResolveRequested(IEnumerable<string> requested, string what = "provider")
    {
        var known = new List<string>();
        var notes = new List<string>();
        var names = requested.Select(name => name.Trim()).Where(name => name.Length > 0).ToList();
        foreach (var name in names)
        {
            if (TargetType(name) is not null) { if (!known.Contains(name.ToLowerInvariant())) known.Add(name.ToLowerInvariant()); }
            else if (RemovedProviders.TryGetValue(name, out var note)) notes.Add($"'{name.ToLowerInvariant()}' is no longer a separate {what}. {note}");
            else throw new ArgumentException($"Unknown {what}: {name}. Use {string.Join(", ", SkillTargets.Select(item => item.Key))}.");
        }
        if (known.Count == 0 && notes.Count > 0)
            throw new ArgumentException(string.Join(" ", notes) + $" Name at least one of {string.Join(", ", SkillTargets.Select(item => item.Key))}.");
        return (known, notes);
    }
}
