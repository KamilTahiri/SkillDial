using Xunit;
using System.Text.RegularExpressions;
using SkillSync.Daemon.Core.Engine;

namespace SkillSync.Tests;

/// <summary>
/// SkillDial is a public developer tool: UI text, tips, placeholders, examples, MCP descriptions, the bootstrap skill,
/// docs and test fixtures stay audience-neutral (AGENTS.md invariant 18). This guards against personal or hobby-specific
/// examples slipping back in. File-format markers that only detect a project type (.rbxlx, .blend, project.godot) are
/// not copy and do not match these words.
/// </summary>
public sealed class NeutralCopyTests
{
    private static readonly Regex Niche = new(
        @"\b(roblox\w*|blender\w*|luau|bpy|videogames?|gamedev|vampire\w*|obby|tycoon|minecraft|polyforge)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] Extensions = [".cs", ".js", ".mjs", ".html", ".css", ".md", ".ps1", ".iss", ".json", ".svg"];

    [Fact]
    public void PublicCopyAndFixturesUseNeutralExamples()
    {
        var root = RepositoryRoot();
        var roots = new[] { "src", "docs", "tests", "installer" }.Select(folder => Path.Combine(root, folder));
        var files = roots.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Where(file => Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            .Where(file => !file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "bin" or "obj" or "node_modules"))
            .Where(file => !string.Equals(Path.GetFileName(file), nameof(NeutralCopyTests) + ".cs", StringComparison.Ordinal))
            .Concat(new[] { "README.md", "AGENTS.md" }.Select(name => Path.Combine(root, name)).Where(File.Exists));

        var hits = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var index = 0; index < lines.Length; index++)
                foreach (Match match in Niche.Matches(lines[index]))
                    hits.Add($"{Path.GetRelativePath(root, file)}:{index + 1}: {match.Value}");
        }
        Assert.True(hits.Count == 0, "Use general software examples (client-projects, billing-api, \"Add an HTTP endpoint\") instead of:\n" +
            string.Join('\n', hits.Take(40)));
    }

    /// <summary>
    /// 3.0 renamed SkillHub to SkillDial. The old name may only appear where SkillDial reads or removes what an earlier
    /// install left (AGENTS.md invariant 19), in the upgrade notes and in the tests of that migration.
    /// </summary>
    private static readonly string[] PreRenameAliasFiles =
    [
        "AGENTS.md", "README.md", "docs/architecture.md", "installer/SkillDial.iss", "install.ps1",
        "src/SkillSync.Daemon/Program.cs", "src/SkillSync.Daemon/wwwroot/js/main.js",
        "src/SkillSync.Daemon/Core/Engine/LegacyHomeMigration.cs", "src/SkillSync.Daemon/Core/Engine/InstallManager.cs",
        "src/SkillSync.Daemon/Core/Engine/InstallManager.Startup.cs", "src/SkillSync.Daemon/Core/Engine/InstallManager.McpClients.cs",
        "src/SkillSync.Daemon/Core/Engine/JsonMcpConfigEditor.cs",
        "src/SkillSync.Daemon/Core/Engine/TomlMcpConfigEditor.cs", "src/SkillSync.Daemon/Core/Engine/WorkspaceService.cs",
        "src/SkillSync.Daemon/Core/Engine/BootstrapManager.cs", "src/SkillSync.Daemon/Core/Engine/SkillPackService.cs",
        "src/SkillSync.Daemon/Core/Engine/SyncEngine.cs", "src/SkillSync.Daemon/Core/Engine/SyncEngine.Tags.cs",
        "src/SkillSync.Daemon/Core/Engine/SyncEngine.Diagnostics.cs", "src/SkillSync.Daemon/Core/Engine/TagHygiene.cs",
        "src/SkillSync.Daemon/Watchers/ProviderDiscoveryService.cs",
        "tests/SkillSync.Tests/RenameMigrationTests.cs", "tests/SkillSync.Tests/NeutralCopyTests.cs",
        "tests/SkillSync.Tests/InstallManagerTests.cs", "tests/SkillSync.Tests/SkillAppearanceAndBrandTests.cs",
        "tests/live/demo-harness.mjs"
    ];

    [Fact]
    public void ThePreRenameNameOnlyAppearsInMigrationCode()
    {
        var root = RepositoryRoot();
        var allowed = PreRenameAliasFiles.Select(path => Path.GetFullPath(Path.Combine(root, path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new[] { "src", "docs", "tests", "installer", ".github" }.Select(folder => Path.Combine(root, folder))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Where(file => Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) || file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            .Where(file => !file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules"))
            .Concat(new[] { "README.md", "SECURITY.md", "NOTICE", "CONTRIBUTING.md", "THIRD_PARTY_NOTICES.md", "install.ps1", "install.sh", "build-installer.ps1", "Directory.Build.props" }
                .Select(name => Path.Combine(root, name)).Where(File.Exists))
            .Where(file => !allowed.Contains(Path.GetFullPath(file)));
        var hits = files.SelectMany(file => File.ReadLines(file).Select((line, index) => (file, line, index)))
            .Where(hit => hit.line.Contains("skillhub", StringComparison.OrdinalIgnoreCase))
            .Select(hit => $"{Path.GetRelativePath(root, hit.file)}:{hit.index + 1}").ToList();
        Assert.True(hits.Count == 0, "Use SkillDial, or add the file to PreRenameAliasFiles if it reads what SkillHub left:\n" + string.Join('\n', hits.Take(40)));
    }

    [Fact]
    public void BootstrapSkillExamplesAreNeutral()
    {
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.DoesNotMatch(Niche, bootstrap.InstructionsMarkdown);
        Assert.DoesNotMatch(Niche, bootstrap.Description);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "SkillSync.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("SkillSync.sln was not found above " + AppContext.BaseDirectory);
    }
}
