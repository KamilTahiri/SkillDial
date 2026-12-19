using System.Security.Cryptography;
using System.Text;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Watchers;

/// <summary>
/// Lists the read-only skills the AI tools ship or cache (Codex system skills and plugins, Antigravity built-ins, Claude
/// plugins and Claude Desktop's "From Anthropic and partners" skills) for Built-in &amp; Templates. Nothing here is written.
/// </summary>
public sealed class BuiltInCatalogScanner(string userHomeRoot, string localAppDataRoot, string roamingAppDataRoot)
{
    private readonly string _userHomeRoot = userHomeRoot;

    private static readonly EnumerationOptions CatalogScan = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MaxRecursionDepth = 24
    };

    /// <summary>
    /// Discovers System Skills (.system) and Built-in / Template / Plugin Skills across Codex, Gemini/Antigravity and Claude.
    /// Ordered by priority so official OpenAI Templates, OpenAI Built-in capabilities, and Antigravity Built-in skills take precedence.
    /// </summary>
    public IReadOnlyList<CatalogSkillDescriptor> Scan()
    {
        var results = new List<CatalogSkillDescriptor>();
        var seenPaths = new HashSet<string>(SkillPaths.Comparer);

        void TryAddSkillFile(string skillMdPath, string sourceCategory, string originProvider, IEnumerable<string>? tags = null, string? identityKey = null)
        {
            try
            {
                SkillPaths.AssertNoReparsePoints(skillMdPath);
            }
            catch (IOException)
            {
                return;
            }
            if (!File.Exists(skillMdPath))
            {
                return;
            }

            var parentDir = Path.GetDirectoryName(skillMdPath);
            var folderName = string.IsNullOrEmpty(parentDir) ? string.Empty : Path.GetFileName(parentDir);
            if (string.IsNullOrWhiteSpace(folderName) ||
                string.Equals(folderName, "index", StringComparison.OrdinalIgnoreCase))
            {
                // If folder is "index" inside a plugin, prepend the grandparent plugin name
                var grandParent = string.IsNullOrEmpty(parentDir) ? null : Path.GetDirectoryName(parentDir);
                var pluginParent = string.IsNullOrEmpty(grandParent) ? null : Path.GetDirectoryName(grandParent);
                var pluginName = string.IsNullOrEmpty(pluginParent) ? null : Path.GetFileName(pluginParent);
                if (!string.IsNullOrWhiteSpace(pluginName))
                {
                    folderName = $"{pluginName}-{folderName}";
                }
            }

            var slug = ProviderDiscoveryService.NormalizeSlug(folderName);
            if (string.IsNullOrEmpty(slug) ||
                ProviderDiscoveryService.IsLegacyBootstrap(slug) ||
                !seenPaths.Add(skillMdPath))
            {
                return;
            }

            var tagList = new List<string>();
            if (tags is not null)
            {
                foreach (var t in tags)
                {
                    var cleanTag = ProviderDiscoveryService.NormalizeSlug(t);
                    if (!string.IsNullOrEmpty(cleanTag) && !tagList.Contains(cleanTag, StringComparer.OrdinalIgnoreCase))
                    {
                        tagList.Add(cleanTag);
                    }
                }
            }

            var relative = Path.GetRelativePath(_userHomeRoot, skillMdPath).Replace('\\', '/');
            var segments = relative.Split('/').ToList();
            Version? cacheVersion = null;
            if (segments.Count > 7 && segments[0] == ".codex" && segments[1] == "plugins" && segments[2] == "cache" &&
                Version.TryParse(segments[5].Split('-')[0], out cacheVersion))
            {
                segments.RemoveAt(5);
                relative = string.Join('/', segments);
            }
            var identitySource = identityKey ?? (OperatingSystem.IsWindows() ? relative.ToLowerInvariant() : relative);
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identitySource))).ToLowerInvariant();
            results.Add(new CatalogSkillDescriptor(slug, skillMdPath, sourceCategory, originProvider, tagList, $"catalog-{identity}", cacheVersion));
        }

        // 1. Codex System Skills (~/.codex/skills/.system/<slug>/SKILL.md and ~/.agents/skills/.system/<slug>/SKILL.md)
        foreach (var sysRoot in new[]
        {
            Path.Combine(_userHomeRoot, ".codex", "skills", ".system"),
            Path.Combine(_userHomeRoot, ".agents", "skills", ".system")
        })
        {
            if (!Directory.Exists(sysRoot))
            {
                continue;
            }

            try
            {
                foreach (var dir in EnumerateCatalogDirectories(sysRoot))
                {
                    TryAddSkillFile(Path.Combine(dir, "SKILL.md"), "system", "Codex System");
                }
            }
            catch
            {
            }
        }

        // 2. Official OpenAI Artifact Templates (~/.codex/plugins/cache/openai-curated-remote/openai-templates/<ver>/skills/<slug>/SKILL.md)
        var openAiTemplatesRoot = Path.Combine(_userHomeRoot, ".codex", "plugins", "cache", "openai-curated-remote", "openai-templates");
        if (Directory.Exists(openAiTemplatesRoot))
        {
            try
            {
                foreach (var file in EnumerateCatalogFiles(openAiTemplatesRoot))
                {
                    TryAddSkillFile(file, "template", "OpenAI Template");
                }
            }
            catch
            {
            }
        }

        // 3. OpenAI Primary Runtime & Bundled Capabilities (~/.codex/plugins/cache/openai-primary-runtime, openai-bundled, openai-curated-remote)
        foreach (var cacheSub in new[] { "openai-primary-runtime", "openai-bundled", "openai-curated-remote" })
        {
            var cacheDir = Path.Combine(_userHomeRoot, ".codex", "plugins", "cache", cacheSub);
            if (!Directory.Exists(cacheDir))
            {
                continue;
            }

            try
            {
                foreach (var pluginDir in EnumerateCatalogDirectories(cacheDir))
                {
                    var pluginName = Path.GetFileName(pluginDir);
                    if (string.Equals(pluginName, "openai-templates", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (var file in EnumerateCatalogFiles(pluginDir))
                    {
                        TryAddSkillFile(file, "template", "OpenAI Built-in");
                    }
                }
            }
            catch
            {
            }
        }

        // 4. OpenAI Bundled Marketplace Capabilities (~/.codex/.tmp/bundled-marketplaces/openai-bundled/plugins/<plugin>/skills/<slug>/SKILL.md)
        var bundledMarketplaceRoot = Path.Combine(_userHomeRoot, ".codex", ".tmp", "bundled-marketplaces", "openai-bundled", "plugins");
        if (Directory.Exists(bundledMarketplaceRoot))
        {
            try
            {
                foreach (var pluginDir in EnumerateCatalogDirectories(bundledMarketplaceRoot))
                {
                    foreach (var file in EnumerateCatalogFiles(pluginDir))
                    {
                        TryAddSkillFile(file, "template", "OpenAI Built-in");
                    }
                }
            }
            catch
            {
            }
        }

        // 5. Gemini & Antigravity Built-in Skills (~/.gemini/antigravity*/builtin/skills/<slug>/SKILL.md & ~/.gemini/skills/.system)
        foreach (var agFolder in new[] { "antigravity", "antigravity-cli", "antigravity-ide" })
        {
            var agBuiltin = Path.Combine(_userHomeRoot, ".gemini", agFolder, "builtin", "skills");
            if (!Directory.Exists(agBuiltin))
            {
                continue;
            }

            try
            {
                foreach (var dir in EnumerateCatalogDirectories(agBuiltin))
                {
                    // Each install can ship its own version of a built-in; say which one this copy came from.
                    TryAddSkillFile(Path.Combine(dir, "SKILL.md"), "template", agFolder switch
                    {
                        "antigravity-cli" => "Antigravity CLI Built-in",
                        "antigravity-ide" => "Antigravity IDE Built-in",
                        _ => "Antigravity Built-in"
                    });
                }
            }
            catch
            {
            }
        }

        var geminiSysRoot = Path.Combine(_userHomeRoot, ".gemini", "skills", ".system");
        if (Directory.Exists(geminiSysRoot))
        {
            try
            {
                foreach (var dir in EnumerateCatalogDirectories(geminiSysRoot))
                {
                    TryAddSkillFile(Path.Combine(dir, "SKILL.md"), "system", "Gemini System");
                }
            }
            catch
            {
            }
        }

        // 5b. Claude Installed Plugins (~/.claude/plugins/**/SKILL.md)
        var claudePlugins = Path.Combine(_userHomeRoot, ".claude", "plugins");
        if (Directory.Exists(claudePlugins))
        {
            try
            {
                foreach (var file in EnumerateCatalogFiles(claudePlugins))
                {
                    TryAddSkillFile(file, "template", "Claude Built-in");
                }
            }
            catch
            {
            }
        }

        // 5c. Claude Desktop "From Anthropic and partners" skills. The desktop app keeps them in a managed plugin under
        // <data>/local-agent-mode-sessions/skills-plugin/<account>/<org>/skills/<slug>/SKILL.md, described by manifest.json.
        // Their identity is keyed by slug so a new account or organisation folder never duplicates them.
        foreach (var dataRoot in ProviderDiscoveryService.ClaudeDesktopDataRoots(localAppDataRoot, roamingAppDataRoot))
        {
            var pluginRoot = Path.Combine(dataRoot, "local-agent-mode-sessions", "skills-plugin");
            if (!Directory.Exists(pluginRoot))
            {
                continue;
            }

            try
            {
                foreach (var file in EnumerateCatalogFiles(pluginRoot))
                {
                    var slugFolder = Path.GetFileName(Path.GetDirectoryName(file)) ?? string.Empty;
                    var skillsFolder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file)) ?? string.Empty);
                    if (!string.Equals(skillsFolder, "skills", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    TryAddSkillFile(file, "template", "Claude Built-in", ["claude", "anthropic"],
                        identityKey: "claude-desktop/anthropic-skills/" + slugFolder.ToLowerInvariant());
                }
            }
            catch
            {
            }
        }

        // 6. Codex Plugin Catalog Skills (~/.codex/.tmp/plugins/plugins/<plugin>/skills/.../SKILL.md)
        // Categorized separately as "plugin" so uninstalled marketplace plugins never clutter "My Skills" or "Built-in & Templates"
        var codexPluginsCatalog = Path.Combine(_userHomeRoot, ".codex", ".tmp", "plugins", "plugins");
        if (Directory.Exists(codexPluginsCatalog))
        {
            try
            {
                foreach (var pluginDir in EnumerateCatalogDirectories(codexPluginsCatalog))
                {
                    var pluginName = Path.GetFileName(pluginDir);
                    var skillsSubDir = Path.Combine(pluginDir, "skills");
                    if (!Directory.Exists(skillsSubDir))
                    {
                        continue;
                    }

                    foreach (var file in EnumerateCatalogFiles(skillsSubDir))
                    {
                        TryAddSkillFile(file, "plugin", $"Plugin: {CanonicalSkillModel.HumanizeSlug(pluginName)}");
                    }
                }
            }
            catch
            {
            }
        }

        var unique = results.GroupBy(item => item.Id, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.CacheVersion)
                .ThenBy(item => item.SkillMdPath, SkillPaths.Comparer).First()).ToList();
        // The same built-in often ships in several installs (Antigravity's antigravity, antigravity-cli and antigravity-ide
        // folders). Identical copies from one origin are listed once; the first one found keeps its id, so a template that
        // was already activated stays linked.
        var order = results.Select((item, index) => (item.Id, index)).GroupBy(pair => pair.Id).ToDictionary(group => group.Key, group => group.Min(pair => pair.index));
        return unique.OrderBy(item => order[item.Id])
            .GroupBy(item => (Family: item.OriginProvider.StartsWith("Antigravity", StringComparison.Ordinal) ? "Antigravity" : item.OriginProvider,
                item.Slug, Hash: SkillFileHash(item.SkillMdPath)))
            .Select(group => group.First()).ToArray();
    }

    private static string SkillFileHash(string path)
    {
        try { return Core.Parsing.ContentHasher.ComputeRawFileHash(File.ReadAllBytes(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return path; }
    }

    private static IEnumerable<string> EnumerateCatalogDirectories(string root)
    {
        SkillPaths.AssertNoReparsePoints(root);
        return Directory.EnumerateDirectories(root, "*", new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        });
    }

    private static IEnumerable<string> EnumerateCatalogFiles(string root)
    {
        SkillPaths.AssertNoReparsePoints(root);
        return Directory.EnumerateFiles(root, "SKILL.md", CatalogScan);
    }
}
