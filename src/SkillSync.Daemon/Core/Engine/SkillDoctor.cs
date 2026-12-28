using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Transpilers;

namespace SkillSync.Daemon.Core.Engine;

public sealed record DoctorFinding(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("file")] string? File = null,
    [property: JsonPropertyName("line")] int? Line = null);

public sealed record ScriptFinding(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("concerns")] IReadOnlyList<string> Concerns);

public sealed record DoctorReport(
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("findings")] IReadOnlyList<DoctorFinding> Findings,
    [property: JsonPropertyName("scripts")] IReadOnlyList<ScriptFinding> Scripts,
    [property: JsonPropertyName("tokens")] IReadOnlyDictionary<string, TokenBudget> Tokens,
    [property: JsonPropertyName("provider_tokens")] ProviderTokens ProviderTokens);

public sealed record TokenBudget(
    [property: JsonPropertyName("used")] int Used,
    [property: JsonPropertyName("budget")] int Budget,
    [property: JsonPropertyName("label")] string Label);

/// <summary>
/// Skill Doctor: checks a skill for provider compliance, broken bundle links, overlapping triggers with other skills,
/// leaked secrets and executable content. It never changes the skill.
/// </summary>
public static class SkillDoctor
{
    public const int NameLimit = 64;
    private const int BodyLineGuide = 500;

    // Approximate per-provider budgets for what is always loaded (frontmatter description) and for the body.
    public static readonly IReadOnlyDictionary<string, (int Budget, string Label)> TokenBudgets = new Dictionary<string, (int, string)>
    {
        ["description"] = (256, "Largest global provider listing"),
        ["body"] = (5000, "Instructions (loaded when triggered)")
    };

    private static readonly (string Name, Regex Pattern)[] SecretPatterns =
    [
        ("OpenAI or Anthropic API key", new Regex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{24,}", RegexOptions.Compiled)),
        ("GitHub token", new Regex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{40,}", RegexOptions.Compiled)),
        ("Google API key", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.Compiled)),
        ("AWS access key", new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.Compiled)),
        ("Slack token", new Regex(@"\bxox[abprs]-[A-Za-z0-9-]{10,}", RegexOptions.Compiled)),
        ("Stripe secret key", new Regex(@"\b[rs]k_live_[A-Za-z0-9]{20,}", RegexOptions.Compiled)),
        ("Private key", new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----", RegexOptions.Compiled))
    ];

    private static readonly Dictionary<string, string> ScriptLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".py"] = "Python", [".sh"] = "Shell", [".bash"] = "Shell", [".zsh"] = "Shell", [".ps1"] = "PowerShell", [".psm1"] = "PowerShell",
        [".bat"] = "Batch", [".cmd"] = "Batch", [".js"] = "JavaScript", [".mjs"] = "JavaScript", [".cjs"] = "JavaScript",
        [".ts"] = "TypeScript", [".rb"] = "Ruby", [".pl"] = "Perl", [".php"] = "PHP", [".go"] = "Go", [".rs"] = "Rust", [".lua"] = "Lua"
    };

    private static readonly (string Concern, Regex Pattern)[] RiskyPatterns =
    [
        (DownloadsAndRuns, new Regex(@"(curl|wget|iwr|irm|Invoke-WebRequest|Invoke-RestMethod)\b[^\n|]{0,200}\|\s*(sh|bash|zsh|python\d?|iex|Invoke-Expression|pwsh|powershell)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Evaluates dynamic code", new Regex(@"\b(eval\s*\(|exec\s*\(|new Function\s*\()|(?i:\bInvoke-Expression\b|\biex\s*[\(\$'""]|\|\s*iex\b)", RegexOptions.Compiled)),
        (EncodedCommand, new Regex(@"-(enc|EncodedCommand)\s+[A-Za-z0-9+/=]{20,}|base64\s+(-d|--decode)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Deletes files recursively", new Regex(@"\brm\s+-[a-z]*r[a-z]*f|\bRemove-Item\b[^\n]*-Recurse|\brmdir\s+/s\b|shutil\.rmtree", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Elevates privileges", new Regex(@"\bsudo\b|\bRunAs\b|-Verb\s+RunAs|\bchmod\s+\+s\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Reads credential stores", new Regex(@"\.ssh[\\/]|\.aws[\\/]credentials|\.netrc|\bKeychain\b|Credential Manager|id_rsa", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("Sends data over the network", new Regex(@"\b(requests\.(post|put)|fetch\(|curl\s+[^\n]*-d\b|Invoke-RestMethod|urllib\.request|axios\.(post|put))", RegexOptions.IgnoreCase | RegexOptions.Compiled))
    ];

    private static readonly Regex InlineCode = new(@"(`+)[^`]*?\1", RegexOptions.Compiled);
    private static readonly Regex MarkdownLink =new(@"\[[^\]\n]*\]\((?!https?:|mailto:|#|/)<?([^)\s>]+)>?(?:\s+""[^""]*"")?\)", RegexOptions.Compiled);
    private static readonly Regex ShellFence = new(@"^\s*(```|~~~)\s*(bash|sh|shell|zsh|powershell|pwsh|ps1|cmd|bat|console)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
    public static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);

    private const string DownloadsAndRuns = "Downloads and runs remote code";
    private const string EncodedCommand = "Encoded command";
    public const string HiddenCharactersConcern = "Hidden or direction-changing characters";

    /// <summary>
    /// Characters a reader cannot see but an agent reads: zero-width characters, bidi embeddings, overrides and isolates
    /// ("Trojan Source"), invisible Unicode tag characters (U+E0000–E007F, used to smuggle text) and a byte order mark
    /// inside the text. A zero-width (non-)joiner between two non-ASCII characters is normal script or emoji use and is allowed.
    /// </summary>
    private static readonly Regex HiddenCharacter = new(@"[\u200B-\u200F\u202A-\u202E\u2060-\u2064\u2066-\u2069\uFEFF]|\uDB40[\uDC00-\uDC7F]", RegexOptions.Compiled);

    /// <summary>Hidden characters in <paramref name="text"/>: the line, the code points and whether any can reorder or smuggle text.</summary>
    public static IReadOnlyList<(int Line, string CodePoints, bool Dangerous)> FindHiddenCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var byLine = new SortedDictionary<int, (SortedSet<string> Points, bool Dangerous)>();
        foreach (Match match in HiddenCharacter.Matches(text))
        {
            var value = char.ConvertToUtf32(match.Value, 0);
            if (value == 0xFEFF && match.Index == 0) continue;
            if (value is 0x200C or 0x200D && match.Index > 0 && match.Index + 1 < text.Length && text[match.Index - 1] > 0x7F && text[match.Index + 1] > 0x7F) continue;
            var line = 1;
            for (var i = 0; i < match.Index; i++) if (text[i] == '\n') line++;
            var dangerous = value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or >= 0xE0000;
            if (!byLine.TryGetValue(line, out var entry)) byLine[line] = entry = (new SortedSet<string>(StringComparer.Ordinal), false);
            entry.Points.Add($"U+{value:X4}");
            byLine[line] = (entry.Points, entry.Dangerous || dangerous);
        }
        return byLine.Select(pair => (pair.Key, string.Join(" ", pair.Value.Points), pair.Value.Dangerous)).ToList();
    }

    private static List<string> ConcernsIn(string text, bool allPatterns)
    {
        var concerns = RiskyPatterns.Where(item => (allPatterns || item.Concern is DownloadsAndRuns or EncodedCommand) && item.Pattern.IsMatch(text))
            .Select(item => item.Concern).ToList();
        if (FindHiddenCharacters(text).Count > 0) concerns.Add(HiddenCharactersConcern);
        return concerns;
    }

    /// <summary>
    /// Lists what to review before an agent uses a bundle: every executable file with the risky patterns found in it, any
    /// other text file that hides characters, and SKILL.md (with its description) when it shows shell commands or holds
    /// the strongest warning signs (remote code piped into a shell, encoded commands, hidden characters).
    /// </summary>
    public static IReadOnlyList<ScriptFinding> InspectScripts(IReadOnlyDictionary<string, string?> files, string? instructions = null, string? description = null)
    {
        var results = new List<ScriptFinding>();
        foreach (var (path, content) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (ScriptLanguages.TryGetValue(Path.GetExtension(path), out var language))
                results.Add(new ScriptFinding(path, language, content is null ? [] : ConcernsIn(content, allPatterns: true)));
            else if (content is not null && FindHiddenCharacters(content).Count > 0)
                results.Add(new ScriptFinding(path, "Text file", [HiddenCharactersConcern]));
        }
        var skillText = (description ?? "") + "\n" + (instructions ?? "");
        if (!string.IsNullOrWhiteSpace(skillText))
        {
            var shell = !string.IsNullOrEmpty(instructions) && ShellFence.IsMatch(instructions);
            var concerns = ConcernsIn(skillText, allPatterns: shell);
            if (shell || concerns.Count > 0)
                results.Insert(0, new ScriptFinding("SKILL.md", shell ? "Shell commands in instructions" : "Instructions", concerns));
        }
        return results;
    }

    private static readonly Regex Guardrail = new(@"\b(never|only if|only when|must not|must|do not|don't|unless|under no circumstances)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RuleWords = new(@"\b(never|always|must|without asking|do not|don't|only if|only when|autonomous(ly)?|no (force|branches?)|forbid(den)?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReadPointer = new(
        @"\b(read|open|load|follow|consult|check)\b[^.]{0,40}\b(full|whole|entire|complete|this skill|skill\.md|instructions|guardrails|rules)\b|\bbefore (acting|running|you|any|making|doing|starting|using|editing|changing|committing)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The "description summary trap": a body with strict guardrails whose description restates rules (or reads like a
    /// multi-sentence summary) but never tells the agent to read the full skill. Agents that only see the description act on it.
    /// </summary>
    public static bool SummarizesGuardrails(CanonicalSkillModel skill)
    {
        var description = (skill.Description ?? string.Empty).Trim();
        if (description.Length == 0) return false;
        var body = InlineCode.Replace(skill.InstructionsMarkdown ?? string.Empty, " ");
        if (Guardrail.Matches(body).Count < 2) return false;
        var trigger = description + " " + (skill.WhenToUse ?? string.Empty);
        if (ReadPointer.IsMatch(trigger)) return false;
        var sentences = Regex.Matches(description, @"[.!?;:](\s|$)").Count;
        return RuleWords.IsMatch(description) || sentences >= 3;
    }

    public static DoctorReport Lint(CanonicalSkillModel skill, IEnumerable<CanonicalSkillModel>? others = null)
    {
        var findings = new List<DoctorFinding>();

        // 1. Provider frontmatter compliance and budgets.
        if (string.IsNullOrWhiteSpace(skill.Name) || !Regex.IsMatch(skill.Name, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            findings.Add(new("name-format", "error", "Name must use lowercase letters, digits and single hyphens (Claude, Codex and Copilot reject other names)."));
        if (skill.Name.Length > NameLimit)
            findings.Add(new("name-length", "error", $"Name is {skill.Name.Length} characters; providers allow at most {NameLimit}."));
        if (string.IsNullOrWhiteSpace(skill.Description))
            findings.Add(new("description-missing", "error", "Description is empty. Agents use it to decide when to load the skill."));
        else
        {
            // A project may choose its own targets independently of global delivery.
            bool Applies(bool enabled) => skill.Scope == CanonicalSkillModel.ScopeProject || enabled;
            var claude = ContextBudget.DescriptionCharacters(skill) - skill.Name.Length - 2;
            if (Applies(skill.Targets.Claude.Enabled) && claude > ClaudeTranspiler.ListingLimit)
                findings.Add(new("claude-listing-length", "warning",
                    $"Claude lists only the first {ClaudeTranspiler.ListingLimit} of {claude} description and trigger characters."));
            var gemini = GeminiTranspiler.BuildSingleLineDescription(skill.Description, skill.WhenToUse);
            if (Applies(skill.Targets.Gemini.Enabled) && gemini.Length > GeminiTranspiler.DescriptionLimit)
                findings.Add(new(string.IsNullOrWhiteSpace(skill.WhenToUse) ? "description-length" : "description-combined-length",
                    "error", $"Gemini / Antigravity description ({gemini.Length} characters including any trigger separator) exceeds the portable {GeminiTranspiler.DescriptionLimit} character limit."));
            var codex = CodexTranspiler.DescriptionBeforeTruncation(skill);
            if (Applies(skill.Targets.Codex.Enabled) && codex.Length > CodexTranspiler.MaxDescriptionLength)
                findings.Add(new("codex-description-length", "warning",
                    $"Codex export shortens {codex.Length} characters to at most {CodexTranspiler.MaxDescriptionLength}. Check the concise summary or combined description."));
            if (skill.Description.Length < 40)
                findings.Add(new("description-short", "warning", "Description is very short. Say what the skill does and when to use it so agents trigger it reliably."));
            if (!Regex.IsMatch(skill.Description + " " + skill.WhenToUse, @"\b(use|when|whenever|if)\b", RegexOptions.IgnoreCase))
                findings.Add(new("description-trigger", "info", "Neither the description nor “When to use” says when to use the skill (for example “Use when …”)."));
            if (skill.Description.Contains('<') || skill.Description.Contains('>'))
                findings.Add(new("description-angle", "warning", "Description contains angle brackets, which some providers strip from frontmatter."));
            if (SummarizesGuardrails(skill))
                findings.Add(new("description-summary", "warning",
                    "The instructions contain strict guardrails (never, must, only if), but the description summarizes the rules without telling the AI to read the full skill first. " +
                    "Agents may act on the summary and skip the guardrails. Make the description a trigger + pointer, e.g. “Use whenever … Read the full SKILL.md before …”."));
        }

        var lines = (skill.InstructionsMarkdown ?? string.Empty).Split('\n').Length;
        if (lines > BodyLineGuide)
            findings.Add(new("body-length", "warning", $"Instructions are {lines} lines. Keep SKILL.md under {BodyLineGuide} lines and move detail into bundled reference files."));
        if (string.IsNullOrWhiteSpace(skill.InstructionsMarkdown))
            findings.Add(new("body-empty", "error", "The skill has no instructions."));

        // 2. Broken relative links to bundle files.
        var available = new HashSet<string>(skill.SupportingFiles.Keys, StringComparer.OrdinalIgnoreCase) { "SKILL.md" };
        void CheckLinks(string file, string text)
        {
            var directory = file.Contains('/') ? file[..file.LastIndexOf('/')] : string.Empty;
            var lineNumber = 0;
            var inFence = false;
            foreach (var raw in text.Split('\n'))
            {
                lineNumber++;
                var trimmed = raw.TrimStart();
                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence) continue;
                // Link syntax shown as an example inside inline code is not a link.
                var line = InlineCode.Replace(raw, string.Empty);
                foreach (Match match in MarkdownLink.Matches(line))
                {
                    var target = Uri.UnescapeDataString(match.Groups[1].Value.Split('#')[0].Split('?')[0]);
                    if (target.Length == 0) continue;
                    var resolved = Resolve(directory, target);
                    if (resolved is null || !available.Contains(resolved) && !available.Any(path => path.StartsWith(resolved + "/", StringComparison.OrdinalIgnoreCase)))
                        findings.Add(new("broken-link", "error", $"Link to “{target}” points to a file that is not in the bundle.", file, lineNumber));
                }
            }
        }
        CheckLinks("SKILL.md", skill.InstructionsMarkdown ?? string.Empty);
        foreach (var (path, content) in skill.SupportingFiles.Where(pair => pair.Key.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
            CheckLinks(path, content);

        // 3. Triggers that overlap with other active skills, and references to companion skills that are not installed.
        if (others is not null)
        {
            var library = others.Where(other => other.Name != skill.Name).ToList();
            var active = library.Where(other => !other.IsCatalogOnly && other.SourceCategory != "system" && other.Scope != CanonicalSkillModel.ScopeOff)
                .Append(skill).ToList();
            var corpus = new SkillTextSignals.Corpus(active);
            var overlapping = active.Where(other => other.Name != skill.Name)
                .Select(other => (other.Name, Overlaps: SkillTextSignals.Overlaps(corpus, skill.Name, other.Name, out var similarity), Similarity: similarity))
                .Where(item => item.Overlaps).OrderByDescending(item => item.Similarity).Select(item => item.Name).ToList();
            if (overlapping.Count > 0) findings.Add(OverlapFinding(overlapping));
            var known = library.Select(other => other.Name).Append(skill.Name).ToHashSet(StringComparer.Ordinal);
            var families = SkillTextSignals.Families(library.Where(other => !other.IsCatalogOnly).Select(other => other.Name).Append(skill.Name));
            var missing = SkillTextSignals.MissingReferences(skill, known, families);
            if (missing.Count > 0) findings.Add(MissingCompanionFinding(missing));
        }

        // 4. Secrets in instructions or bundle files.
        void CheckSecrets(string file, string text)
        {
            foreach (var (name, pattern) in SecretPatterns)
            {
                var match = pattern.Match(text);
                if (!match.Success) continue;
                var line = text[..match.Index].Count(character => character == '\n') + 1;
                findings.Add(new("secret", "error", $"Possible {name} found. Remove it before syncing; skills are copied into several folders.", file, line));
            }
        }
        CheckSecrets("SKILL.md", skill.InstructionsMarkdown + "\n" + skill.Description + "\n" + skill.WhenToUse);
        foreach (var (path, content) in skill.SupportingFiles) CheckSecrets(path, content);

        // 5. Hidden characters: invisible to the reader, read by the agent. Bidi overrides and tag characters are errors.
        void CheckHidden(string file, string? text)
        {
            foreach (var (line, points, dangerous) in FindHiddenCharacters(text))
                findings.Add(new("hidden-characters", dangerous ? "error" : "warning",
                    $"Hidden characters ({points}) {(dangerous ? "can reorder or smuggle text an agent reads" : "are invisible here but read by the agent")}. Remove them unless you put them there on purpose.",
                    file, line));
        }
        CheckHidden("description", skill.Description + "\n" + skill.WhenToUse);
        CheckHidden("SKILL.md", skill.InstructionsMarkdown);
        foreach (var (path, content) in skill.SupportingFiles) CheckHidden(path, content);

        // 6. Executable content (hidden characters are reported above).
        var scripts = InspectScripts(skill.SupportingFiles.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), skill.InstructionsMarkdown, skill.Description + "\n" + skill.WhenToUse);
        foreach (var script in scripts)
        {
            var concerns = script.Concerns.Where(concern => concern != HiddenCharactersConcern).ToList();
            if (concerns.Count > 0) findings.Add(new("script-risk", "warning", $"{script.Path}: {string.Join(", ", concerns)}.", script.Path));
        }

        var providerTokens = ContextBudget.ForProviders(skill);
        var tokens = new Dictionary<string, TokenBudget>
        {
            ["description"] = new(providerTokens.Peak, TokenBudgets["description"].Budget, TokenBudgets["description"].Label),
            ["body"] = new(EstimateTokens(skill.InstructionsMarkdown), TokenBudgets["body"].Budget, TokenBudgets["body"].Label)
        };
        if (tokens["description"].Used > tokens["description"].Budget)
            findings.Add(new("description-tokens", "warning", $"The largest global listing takes about {providerTokens.Peak} tokens. Aim for under {tokens["description"].Budget}."));
        if (tokens["body"].Used > tokens["body"].Budget)
            findings.Add(new("body-tokens", "warning", $"Instructions are about {tokens["body"].Used} tokens. Move reference material into bundle files the agent reads on demand."));

        return new DoctorReport(ScoreOf(findings), findings, scripts, tokens, providerTokens);
    }

    public static int ScoreOf(IEnumerable<DoctorFinding> findings) =>
        Math.Max(0, 100 - findings.Sum(finding => finding.Severity switch { "error" => 25, "warning" => 8, _ => 2 }));

    public static DoctorFinding OverlapFinding(IReadOnlyList<string> others) => new("trigger-overlap", "warning",
        $"Its trigger competes with {string.Join(", ", others.Take(5))}{(others.Count > 5 ? $" and {others.Count - 5} more" : string.Empty)}; agents may load the wrong one. Narrow the descriptions, merge them, or make the niche ones Project-only.");

    public static DoctorFinding MissingCompanionFinding(IReadOnlyList<string> missing) => new("missing-companion", "warning",
        $"It refers to {missing.Count} skill{(missing.Count == 1 ? string.Empty : "s")} that are not in your library: {string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? ", …" : string.Empty)}. Import them from the same pack or remove the references.");

    private static string? Resolve(string directory, string target)
    {
        var parts = new List<string>(directory.Length == 0 ? [] : directory.Split('/'));
        foreach (var segment in target.Replace('\\', '/').Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(segment);
        }
        return parts.Count == 0 ? null : string.Join('/', parts);
    }

}
