using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Providers;

namespace SkillSync.Daemon.Watchers;

public sealed record ProviderDirectoryInfo(
    ProviderType Provider,
    string DisplayName,
    string ProviderRootDirectory,
    string SkillsRootDirectory,
    bool IsInstalled,
    string FilePatternDescription
);

public sealed record CatalogSkillDescriptor(
    string Slug,
    string SkillMdPath,
    string SourceCategory,
    string OriginProvider,
    IReadOnlyList<string> SuggestedTags,
    string Id,
    Version? CacheVersion
);

/// <summary>
/// Turns <see cref="ProviderRegistry"/> rows into absolute paths for this user, tells which tools are installed and maps a
/// changed file back to the skill it belongs to.
/// </summary>
public sealed class ProviderDiscoveryService
{
    public const string LegacyBootstrapSkillName = "00-skillsync-bootstrap";
    /// <summary>The bootstrap skill seeded before the 3.0 rename to SkillDial; withdrawn once, never adopted again.</summary>
    public const string PreRenameBootstrapSkillName = "00-skillhub-bootstrap";
    /// <summary>The data folder used before the 3.0 rename (<c>~/.skillhub</c>); copied once by <see cref="LegacyHomeMigration"/>.</summary>
    public const string PreRenameRootFolderName = ".skillhub";

    /// <summary>True for a bootstrap skill name of an earlier product name (SkillSync, SkillHub).</summary>
    public static bool IsLegacyBootstrap(string? slug) =>
        string.Equals(slug, LegacyBootstrapSkillName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(slug, PreRenameBootstrapSkillName, StringComparison.OrdinalIgnoreCase);

    private readonly string _userHomeRoot;
    private readonly string _skillDialRoot;
    private readonly bool _isCustomHome;

    public ProviderDiscoveryService(string? customUserHomeRoot = null, string? customSkillDialRoot = null)
    {
        _isCustomHome = !string.IsNullOrWhiteSpace(customUserHomeRoot);
        _userHomeRoot = _isCustomHome
            ? Path.GetFullPath(customUserHomeRoot!)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        _skillDialRoot = string.IsNullOrWhiteSpace(customSkillDialRoot)
            ? Path.Combine(_userHomeRoot, ".skilldial")
            : Path.GetFullPath(customSkillDialRoot);
    }

    public string UserHomeRoot => _userHomeRoot;
    /// <summary>Where the library lived before the rename: <c>~/.skillhub</c> next to the current root.</summary>
    public string PreRenameRoot => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_skillDialRoot))!, PreRenameRootFolderName);
    public string SkillSyncRoot => _skillDialRoot;
    public string SkillDialRoot => _skillDialRoot;
    public string CanonicalSkillsRoot => Path.Combine(_skillDialRoot, "skills");
    public string ConflictsRoot => Path.Combine(_skillDialRoot, "conflicts");
    public string LedgerFilePath => Path.Combine(_skillDialRoot, ".sync-ledger.json");
    public string TrashRoot => Path.Combine(_skillDialRoot, "trash");

    /// <summary>An absolute path for a home-relative registry path such as <c>.claude/skills</c>.</summary>
    public string Home(string relative) => Path.Combine(_userHomeRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    private string LocalAppDataRoot => _isCustomHome ? Path.Combine(_userHomeRoot, "AppData", "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private string RoamingAppDataRoot => _isCustomHome ? Path.Combine(_userHomeRoot, "AppData", "Roaming") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>The canonical store and every tool that receives skills, with its primary folder and whether it is installed.</summary>
    public IReadOnlyList<ProviderDirectoryInfo> DiscoverProviders()
    {
        var providers = new List<ProviderDirectoryInfo>
        {
            new(ProviderType.Canonical, "SkillDial Canonical Store", _skillDialRoot, CanonicalSkillsRoot, true, "~/.skilldial/skills/<name>/SKILL.md")
        };
        foreach (var definition in ProviderRegistry.SkillTargets)
        {
            var skills = Home(definition.PrimaryRoot);
            providers.Add(new ProviderDirectoryInfo(definition.Type!.Value, definition.DisplayName, Path.GetDirectoryName(skills)!, skills,
                IsInstalled(definition), $"~/{definition.PrimaryRoot}/<name>/SKILL.md"));
        }
        return providers;
    }

    /// <summary>True when the tool is on this PC. Claude is judged from what its apps leave behind, the others from their folders.</summary>
    public bool IsInstalled(ProviderDefinition definition) => definition.Type == ProviderType.Claude
        ? DetectClaude().Installed
        : definition.DetectAny.Any(relative => Directory.Exists(Home(relative)));

    public IReadOnlyList<CatalogSkillDescriptor> DiscoverExternalCatalogSkills() =>
        new BuiltInCatalogScanner(_userHomeRoot, LocalAppDataRoot, RoamingAppDataRoot).Scan();

    /// <summary>
    /// Detects Claude from evidence that the apps themselves leave behind, not from a <c>~/.claude/skills</c> folder,
    /// which can be a leftover. Claude Code writes <c>~/.claude.json</c> and session history under <c>~/.claude</c>;
    /// Claude Desktop installs as a Microsoft Store package or under <c>%LOCALAPPDATA%\AnthropicClaude</c>.
    /// </summary>
    public ClaudeInstallEvidence DetectClaude()
    {
        var claudeHome = Path.Combine(_userHomeRoot, ".claude");
        var code = File.Exists(Path.Combine(_userHomeRoot, ".claude.json")) ||
            new[] { "projects", "sessions", "statsig", "todos" }.Any(name => Directory.Exists(Path.Combine(claudeHome, name))) ||
            File.Exists(Path.Combine(claudeHome, "settings.json"));
        var localAppData = LocalAppDataRoot;
        var packages = Path.Combine(localAppData, "Packages");
        var desktopPackage = Directory.Exists(packages) &&
            Directory.EnumerateDirectories(packages, "Claude_*").Any();
        var desktop = desktopPackage ||
            Directory.Exists(Path.Combine(localAppData, "AnthropicClaude")) ||
            ClaudeDesktopDataRoots(localAppData, RoamingAppDataRoot).Any(root =>
                File.Exists(Path.Combine(root, "claude_desktop_config.json")) || File.Exists(Path.Combine(root, "config.json")));
        var description = (code, desktop) switch
        {
            (true, true) => "Claude Desktop and Claude Code found on this PC",
            (false, true) => desktopPackage ? "Claude Desktop (Microsoft Store app) found" : "Claude Desktop found",
            (true, false) => "Claude Code found (~/.claude.json)",
            _ => Directory.Exists(claudeHome) ? "Only a leftover ~/.claude folder was found; no Claude app is installed" : "Not installed"
        };
        return new ClaudeInstallEvidence(code || desktop, code, desktop, description);
    }

    /// <summary>
    /// Every folder where Claude Desktop keeps its data on Windows, most authoritative first:
    /// the Store app's data folder <c>%LOCALAPPDATA%\Claude-Data\claude_&lt;package&gt;</c>, the Store package's
    /// redirected roaming folder <c>%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude</c>, and the classic
    /// <c>%APPDATA%\Claude</c>. Only folders that exist are returned.
    /// </summary>
    public static IReadOnlyList<string> ClaudeDesktopDataRoots(string localAppData, string roamingAppData)
    {
        var roots = new List<string>();
        void AddMatches(string parent, string pattern, string? child = null)
        {
            try
            {
                if (!Directory.Exists(parent)) return;
                foreach (var dir in Directory.EnumerateDirectories(parent, pattern).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var candidate = child is null ? dir : Path.Combine(dir, child);
                    if (Directory.Exists(candidate)) roots.Add(candidate);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        AddMatches(Path.Combine(localAppData, "Claude-Data"), "claude_*");
        AddMatches(Path.Combine(localAppData, "Packages"), "Claude_*", Path.Combine("LocalCache", "Roaming", "Claude"));
        var classic = Path.Combine(roamingAppData, "Claude");
        if (Directory.Exists(classic)) roots.Add(classic);
        return roots;
    }

    /// <summary>
    /// The <c>claude_desktop_config.json</c> that the installed Claude Desktop actually reads. A data folder that already
    /// holds the file wins; otherwise the first folder with Claude's own <c>config.json</c>; otherwise <c>%APPDATA%\Claude</c>.
    /// </summary>
    public static string ResolveClaudeDesktopConfigPath(string localAppData, string roamingAppData)
    {
        var roots = ClaudeDesktopDataRoots(localAppData, roamingAppData);
        var withConfig = roots.FirstOrDefault(root => File.Exists(Path.Combine(root, "claude_desktop_config.json")))
            ?? roots.FirstOrDefault(root => File.Exists(Path.Combine(root, "config.json")));
        return Path.Combine(withConfig ?? Path.Combine(roamingAppData, "Claude"), "claude_desktop_config.json");
    }

    public ProviderDirectoryInfo GetProviderInfo(ProviderType provider) => DiscoverProviders().First(p => p.Provider == provider);

    public void EnsureProviderSkillsDirectoryExists(ProviderType provider)
    {
        if (provider == ProviderType.Canonical)
        {
            Directory.CreateDirectory(CanonicalSkillsRoot);
            return;
        }
        Directory.CreateDirectory(Home(ProviderRegistry.Get(provider).PrimaryRoot));
    }

    private string SkillsRoot(ProviderType provider) =>
        provider == ProviderType.Canonical ? CanonicalSkillsRoot : Home(ProviderRegistry.Get(provider).PrimaryRoot);

    public string GetSkillPrimaryFilePath(ProviderType provider, string skillSlug) =>
        Path.Combine(SkillsRoot(provider), NormalizeSlug(skillSlug), "SKILL.md");

    public string GetSkillDirectoryPath(ProviderType provider, string skillSlug) => Path.Combine(SkillsRoot(provider), NormalizeSlug(skillSlug));

    /// <summary>
    /// Every SKILL.md a provider receives for one skill: its primary folder and each mirror whose tool left its folder on
    /// this machine (Antigravity's <c>~/.gemini/antigravity/skills</c> and <c>~/.gemini/config/skills</c>).
    /// </summary>
    public IReadOnlyList<string> GetSkillFilePaths(ProviderType provider, string skillSlug)
    {
        var slug = NormalizeSlug(skillSlug);
        return ProviderRegistry.Get(provider).GlobalRoots
            .Where(root => root.WriteTarget && (root.WhenAnyExists is null || root.WhenAnyExists.Any(relative => Directory.Exists(Home(relative)))))
            .Select(root => Path.Combine(Home(root.Path), slug, "SKILL.md")).ToArray();
    }

    /// <summary>Every folder whose edits flow back into the library: the canonical store and all folders of every skill target.</summary>
    public IReadOnlyList<(ProviderType Provider, string Root)> GetObservableRoots() =>
    [
        (ProviderType.Canonical, CanonicalSkillsRoot),
        .. ProviderRegistry.SkillTargets.SelectMany(definition => definition.GlobalRoots.Select(root => (definition.Type!.Value, Home(root.Path))))
    ];

    private static string? FlatExtensionOf(ProviderType provider, string root, Func<string, string> home) => provider == ProviderType.Canonical
        ? null
        : ProviderRegistry.Get(provider).GlobalRoots.FirstOrDefault(item => SkillPaths.Comparer.Equals(home(item.Path), root))?.FlatExtension;

    public ObservedSkillPath? ResolveObservedPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || AtomicFileWriter.IsTemporaryOrIgnoredPath(fullPath))
        {
            return null;
        }

        var path = Path.GetFullPath(fullPath);
        foreach (var (provider, root) in GetObservableRoots())
        {
            if (!SkillPaths.IsInside(root, path))
            {
                continue;
            }

            var segments = SkillPaths.NormalizeRelative(Path.GetRelativePath(root, path)).Split('/');
            if (segments.Any(segment => segment.StartsWith('.')))
            {
                return null;
            }

            var flatExtension = FlatExtensionOf(provider, root, Home);
            for (var index = 1; index < segments.Length - 1; index++)
            {
                if (SkillPaths.IsSupportingFolder(segments[index]))
                {
                    var primary = SkillPaths.Resolve(root, string.Join('/', segments.Take(index).Append("SKILL.md")));
                    return Observed(provider, segments[index - 1], primary, string.Join('/', segments.Skip(index)));
                }
            }

            if (segments.Length >= 2 && segments[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                return Observed(provider, segments[^2], path, null);
            }

            // Any other file in a skill folder (reference.md, rules/async-parallel.md) belongs to the nearest SKILL.md.
            if (flatExtension is null)
            {
                for (var depth = segments.Length - 1; depth >= 1; depth--)
                {
                    var primary = SkillPaths.Resolve(root, string.Join('/', segments.Take(depth).Append("SKILL.md")));
                    var relative = string.Join('/', segments.Skip(depth));
                    if (File.Exists(primary) && SkillPaths.IsBundleFile(relative))
                        return Observed(provider, segments[depth - 1], primary, relative);
                }
                return null;
            }

            // Flat roots (~/.claude/commands) hold one Markdown file per skill.
            return Path.GetExtension(path).Equals(flatExtension, StringComparison.OrdinalIgnoreCase)
                ? Observed(provider, Path.GetFileNameWithoutExtension(path), path, null)
                : null;
        }

        return null;
    }

    private static ObservedSkillPath? Observed(ProviderType provider, string slug, string primary, string? supporting)
    {
        var normalized = NormalizeSlug(slug);
        return normalized.Length == 0 || normalized == LegacyBootstrapSkillName
            ? null
            : new ObservedSkillPath(provider, normalized, primary, supporting);
    }

    public static string NormalizeSlug(string slugOrTitle)
    {
        if (string.IsNullOrWhiteSpace(slugOrTitle))
        {
            return string.Empty;
        }

        var cleaned = slugOrTitle.Trim().ToLowerInvariant()
            .Replace("c#", "csharp", StringComparison.Ordinal)
            .Replace("f#", "fsharp", StringComparison.Ordinal)
            .Replace("c++", "cpp", StringComparison.Ordinal)
            .Replace(".net", "dotnet", StringComparison.Ordinal);

        var chars = cleaned.Select(c => (char.IsLetterOrDigit(c) || c == '-') ? c : '-').ToArray();
        var joined = new string(chars);
        while (joined.Contains("--", StringComparison.Ordinal))
        {
            joined = joined.Replace("--", "-", StringComparison.Ordinal);
        }

        return joined.Trim('-');
    }

    public void EnsureStorage()
    {
        SkillPaths.AssertNoReparsePoints(_skillDialRoot);
        SkillPaths.AssertNoReparsePoints(CanonicalSkillsRoot);
        Directory.CreateDirectory(CanonicalSkillsRoot);
    }
}

public sealed record ClaudeInstallEvidence(bool Installed, bool ClaudeCode, bool ClaudeDesktop, string Description);

public sealed record ObservedSkillPath(ProviderType Provider, string Slug, string PrimaryPath, string? SupportingPath);
