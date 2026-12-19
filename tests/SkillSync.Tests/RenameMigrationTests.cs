using System.Diagnostics;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>3.0 renamed SkillHub to SkillDial: library folder, MCP keys, exclude blocks and the bootstrap skill move over once.</summary>
public sealed class RenameMigrationTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "skilldial-rename-" + Guid.NewGuid().ToString("N"));

    public RenameMigrationTests() => Directory.CreateDirectory(_home);

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Legacy(params string[] parts) => Path.Combine([_home, ".skillhub", .. parts]);
    private string Current(params string[] parts) => Path.Combine([_home, ".skilldial", .. parts]);

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void SeedLegacyLibrary()
    {
        Write(Legacy("skills", "billing-api", "SKILL.md"), "---\nname: billing-api\ndescription: Billing\n---\nBody.\n");
        Write(Legacy("skills", "billing-api", "references", "guide.md"), "Guide.\n");
        Write(Legacy(".sync-ledger.json"), "{\"Version\":3,\"Skills\":{}}");
        File.SetAttributes(Legacy(".sync-ledger.json"), FileAttributes.Hidden);
        Write(Legacy("workspaces", "work-repos.json"), "{\"id\":\"work-repos\",\"folder_id\":\"1234:abcd\",\"owned\":{\".claude/skills/billing-api/SKILL.md\":\"ff\"}}");
        Write(Legacy("tags.json"), "{\"tags\":[\"backend\"]}");
        Write(Legacy("history", "billing-api", "1.json"), "{}");
        Write(Legacy("cache", "github", "index.json"), "{}");
        Write(Legacy("logs", "daemon.log"), "log");
        var escaped = Legacy("trash", "retired-providers-1").Replace("\\", "\\\\");
        Write(Legacy("retired-copies.json"), $"{{\"copies\":[{{\"trash\":\"{escaped}\",\"other\":\"{escaped.Replace(".skillhub", ".skillhubby")}\"}}]}}");
    }

    [Fact]
    public void LibraryIsCopiedVerifiedAndTheOldFolderStaysAsBackup()
    {
        SeedLegacyLibrary();
        var discovery = new ProviderDiscoveryService(_home);
        Assert.True(LegacyHomeMigration.IsNeeded(discovery));

        var result = LegacyHomeMigration.Run(discovery, "3.0.0");

        Assert.True(result.Migrated, result.Details);
        Assert.Equal(7, result.Files);
        Assert.Equal(File.ReadAllText(Legacy("skills", "billing-api", "SKILL.md")), File.ReadAllText(Current("skills", "billing-api", "SKILL.md")));
        Assert.True(File.Exists(Current("skills", "billing-api", "references", "guide.md")));
        Assert.True(File.Exists(Current(".sync-ledger.json")), "hidden files are part of the library");
        Assert.Contains("1234:abcd", File.ReadAllText(Current("workspaces", "work-repos.json")));
        Assert.True(File.Exists(Current("history", "billing-api", "1.json")));
        Assert.False(Directory.Exists(Current("cache")), "caches rebuild");
        Assert.False(Directory.Exists(Current("logs")));
        Assert.True(File.Exists(Current(LegacyHomeMigration.RecordFileName)));
        var retired = File.ReadAllText(Current("retired-copies.json"));
        Assert.Contains(Current("trash", "retired-providers-1").Replace("\\", "\\\\"), retired);
        Assert.Contains(".skillhubby", retired);

        // The old folder is untouched apart from the notice, so it is a complete backup.
        Assert.True(File.Exists(Legacy("skills", "billing-api", "SKILL.md")));
        Assert.True(File.Exists(Legacy("cache", "github", "index.json")));
        Assert.True(File.Exists(Legacy(LegacyHomeMigration.NoticeFileName)));
        Assert.Empty(Directory.EnumerateDirectories(_home, ".skilldial.migrating-*"));

        Assert.False(LegacyHomeMigration.IsNeeded(discovery));
        Assert.Equal("not-needed", LegacyHomeMigration.Run(discovery).Status);
    }

    [Fact]
    public void AnExistingSkillDialLibraryIsNeverOverwritten()
    {
        SeedLegacyLibrary();
        Write(Current("skills", "own-skill", "SKILL.md"), "---\nname: own-skill\n---\nMine.\n");

        var result = LegacyHomeMigration.Run(new ProviderDiscoveryService(_home));

        Assert.Equal("not-needed", result.Status);
        Assert.False(Directory.Exists(Current("skills", "billing-api")));
        Assert.False(File.Exists(Legacy(LegacyHomeMigration.NoticeFileName)));
    }

    [Fact]
    public void AFolderWithOnlyLogsIsReplacedByTheMigratedLibrary()
    {
        SeedLegacyLibrary();
        Write(Current("logs", "early.log"), "x");

        var result = LegacyHomeMigration.Run(new ProviderDiscoveryService(_home));

        Assert.True(result.Migrated, result.Details);
        Assert.True(File.Exists(Current("tags.json")));
    }

    [Fact]
    public void ALinkInsideTheOldLibraryStopsTheMigrationAndLeavesNothingHalfCopied()
    {
        SeedLegacyLibrary();
        var outside = Path.Combine(_home, "elsewhere");
        Directory.CreateDirectory(outside);
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Legacy("skills", "linked")}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false }))
            mklink!.WaitForExit();
        Assert.True(Directory.Exists(Legacy("skills", "linked")));

        var result = LegacyHomeMigration.Run(new ProviderDiscoveryService(_home));

        Assert.True(result.Failed);
        Assert.Contains("unchanged", result.Details);
        Assert.False(Directory.Exists(Current()));
        Assert.Empty(Directory.EnumerateDirectories(_home, ".skilldial.migrating-*"));
        Assert.False(File.Exists(Legacy(LegacyHomeMigration.NoticeFileName)));
    }

    [Fact]
    public void BrowserProfileIsCopiedWithoutCachesOnlyOnce()
    {
        var oldProfile = Path.Combine(_home, "old", "WebView2Data");
        var newProfile = Path.Combine(_home, "new", "WebView2Data");
        Write(Path.Combine(oldProfile, "EBWebView", "Default", "Local Storage", "leveldb", "000003.log"), "drafts");
        Write(Path.Combine(oldProfile, "EBWebView", "Default", "Cache", "data_0"), "cache");

        Assert.True(LegacyHomeMigration.CopyBrowserProfile(oldProfile, newProfile));
        Assert.True(File.Exists(Path.Combine(newProfile, "EBWebView", "Default", "Local Storage", "leveldb", "000003.log")));
        Assert.False(Directory.Exists(Path.Combine(newProfile, "EBWebView", "Default", "Cache")));
        Assert.False(LegacyHomeMigration.CopyBrowserProfile(oldProfile, newProfile));
    }

    [Fact]
    public void SkillHubShortcutsAreRemovedAndTheDesktopOneIsReplaced()
    {
        var app = Path.Combine(_home, "app");
        var desktop = Path.Combine(_home, "desktop");
        var programs = Path.Combine(_home, "programs");
        foreach (var directory in new[] { app, desktop, programs }) Directory.CreateDirectory(directory);
        var exe = Path.Combine(app, "SkillDial.exe");
        File.WriteAllBytes(exe, []);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        foreach (var directory in new[] { desktop, programs })
        {
            dynamic shortcut = shell.CreateShortcut(Path.Combine(directory, "SkillHub.lnk"));
            shortcut.TargetPath = Path.Combine(_home, "gone", "SkillHub.exe");
            shortcut.Save();
        }

        Assert.Equal(2, InstallManager.ReplacePreRenameShortcuts(exe, desktop, programs));

        Assert.False(File.Exists(Path.Combine(desktop, "SkillHub.lnk")));
        Assert.False(File.Exists(Path.Combine(programs, "SkillHub.lnk")));
        Assert.Equal(exe, (string)shell.CreateShortcut(Path.Combine(desktop, "SkillDial.lnk")).TargetPath, ignoreCase: true);
        Assert.False(File.Exists(Path.Combine(programs, "SkillDial.lnk")), "Setup already has a Start menu entry");
        Assert.Equal(0, InstallManager.ReplacePreRenameShortcuts(exe, desktop, programs));
    }

    [Fact]
    public void JsonClientsSwapTheSkillHubEntryForSkillDialAndKeepForeignEntries()
    {
        const string text = """
            {
              "mcpServers": {
                "skillhub": { "command": "C:\\Users\\dev\\AppData\\Local\\SkillHub\\SkillHub.exe", "args": ["mcp-stdio"] },
                "other": { "command": "npx", "args": ["other-server"] }
              }
            }
            """;
        Assert.True(JsonMcpConfigEditor.HasLegacyRegistration(text));

        var updated = JsonMcpConfigEditor.Update(text, @"C:\Users\dev\AppData\Local\SkillDial\SkillDial.exe", ["mcp-stdio"]);

        Assert.DoesNotContain("\"skillhub\"", updated);
        Assert.Contains("\"skilldial\"", updated);
        Assert.Contains("other-server", updated);
        Assert.False(JsonMcpConfigEditor.HasLegacyRegistration(updated));
        Assert.Equal(@"C:\Users\dev\AppData\Local\SkillDial\SkillDial.exe", JsonMcpConfigEditor.RegisteredCommand(updated));

        // An unrelated server someone happened to call "skillhub" is not ours and stays.
        const string foreign = """{ "mcpServers": { "skillhub": { "command": "npx", "args": ["mcp-stdio"] } } }""";
        Assert.False(JsonMcpConfigEditor.HasLegacyRegistration(foreign));
        Assert.Contains("\"skillhub\"", JsonMcpConfigEditor.Update(foreign, "SkillDial.exe", ["mcp-stdio"]));
    }

    [Fact]
    public void CodexSwapsTheSkillHubTableForSkillDial()
    {
        const string text = "model = \"gpt\"\n\n[mcp_servers.skillhub]\ncommand = \"C:\\\\Apps\\\\SkillHub\\\\SkillHub.exe\"\nargs = [\"mcp-stdio\"]\n\n[mcp_servers.other]\ncommand = \"npx\"\nargs = [\"x\"]\n";
        Assert.True(TomlMcpConfigEditor.HasLegacyRegistration(text));

        var updated = TomlMcpConfigEditor.Update(text, @"C:\Apps\SkillDial\SkillDial.exe", ["mcp-stdio"]);

        Assert.DoesNotContain("[mcp_servers.skillhub]", updated);
        Assert.Contains("[mcp_servers.skilldial]", updated);
        Assert.Contains("[mcp_servers.other]", updated);
        Assert.Contains("model = \"gpt\"", updated);
        Assert.Equal(@"C:\Apps\SkillDial\SkillDial.exe", TomlMcpConfigEditor.RegisteredCommand(updated));
        Assert.False(TomlMcpConfigEditor.HasLegacyRegistration(updated));

        // Removing SkillDial (uninstall) also removes a leftover SkillHub table.
        Assert.DoesNotContain("skillhub", TomlMcpConfigEditor.Remove(text));
    }

    [Fact]
    public void ClientsWithAnOldEntryAreMovedOverAndOthersAreLeftAlone()
    {
        var claudeCode = Path.Combine(_home, ".claude.json");
        Write(claudeCode, """{ "mcpServers": { "skillhub": { "command": "C:\\Old\\SkillHub.exe", "args": ["mcp-stdio"] } } }""");
        var gemini = Path.Combine(_home, ".gemini", "settings.json");
        Write(gemini, """{ "theme": "dark" }""");
        var manager = new InstallManager(_home);

        var moved = manager.MigrateLegacyMcpRegistrations(@"C:\New\SkillDial.exe");

        Assert.Contains(moved, client => client.ClientId == "claude-code" && client.Error is null);
        Assert.DoesNotContain(moved, client => client.ClientId.StartsWith("gemini", StringComparison.Ordinal));
        Assert.Equal(@"C:\New\SkillDial.exe", JsonMcpConfigEditor.RegisteredCommand(File.ReadAllText(claudeCode)));
        Assert.DoesNotContain("skillhub", File.ReadAllText(claudeCode));
        Assert.Equal("""{ "theme": "dark" }""", File.ReadAllText(gemini));
        Assert.Empty(manager.MigrateLegacyMcpRegistrations(@"C:\New\SkillDial.exe"));
    }

    [Fact]
    public void ExcludeBlocksWithSkillHubMarkersAreReplacedInPlace()
    {
        var repo = Path.Combine(_home, "billing-api");
        Directory.CreateDirectory(Path.Combine(repo, ".git", "info"));
        var exclude = Path.Combine(repo, ".git", "info", "exclude");
        File.WriteAllText(exclude, string.Join('\n',
            "# user rule", "*.log", "",
            GitExclude.PreRenameBegin, "/.claude/skills/old-skill/", GitExclude.PreRenameEnd, "",
            GitExclude.PreRenameBegin + " [work-repos]", "/.claude/skills/umbrella-skill/", GitExclude.PreRenameEnd + " [work-repos]", ""));

        GitExclude.Write(repo, ["/.claude/skills/new-skill/"]);
        GitExclude.Write(repo, ["/.claude/skills/umbrella-skill/"], "work-repos");

        var text = File.ReadAllText(exclude);
        Assert.DoesNotContain("SkillHub", text);
        Assert.DoesNotContain("old-skill", text);
        Assert.Contains("# user rule\n*.log", text);
        Assert.Single(text.Split('\n'), line => line == GitExclude.Begin);
        Assert.Single(text.Split('\n'), line => line == GitExclude.Begin + " [work-repos]");
        Assert.Contains("/.claude/skills/new-skill/", text);
        Assert.Contains("/.claude/skills/umbrella-skill/", text);
    }

    [Fact]
    public async Task TheSkillHubBootstrapIsWithdrawnWhenTheSkillDialOneIsSeeded()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".gemini"));
        var discovery = new ProviderDiscoveryService(_home);
        var legacyCopy = Path.Combine(_home, ".gemini", "skills", ProviderDiscoveryService.PreRenameBootstrapSkillName, "SKILL.md");
        await using (var engine = new SyncEngine(discovery))
        {
            await engine.SynchronizeAllAsync();
            var old = BootstrapManager.CreateBootstrapSkillModel();
            old.Name = ProviderDiscoveryService.PreRenameBootstrapSkillName;
            await engine.UpsertSkillDirectAsync(old, "bootstrap-seed");
            Assert.True(File.Exists(legacyCopy));
        }

        await using (var restarted = new SyncEngine(discovery))
        {
            await restarted.SynchronizeAllAsync();
            await BootstrapManager.EnsureBootstrapSkillSeededAsync(restarted);

            Assert.NotNull(restarted.GetSkill(SyncEngine.BootstrapSkillName));
            Assert.Null(restarted.GetSkill(ProviderDiscoveryService.PreRenameBootstrapSkillName));
            Assert.False(Directory.Exists(Path.Combine(discovery.CanonicalSkillsRoot, ProviderDiscoveryService.PreRenameBootstrapSkillName)));
            Assert.False(File.Exists(legacyCopy));
            Assert.True(File.Exists(Path.Combine(_home, ".gemini", "skills", SyncEngine.BootstrapSkillName, "SKILL.md")));
        }

        // A later start finds nothing left to withdraw and never adopts the old name again.
        await using var third = new SyncEngine(discovery);
        await third.SynchronizeAllAsync();
        await BootstrapManager.EnsureBootstrapSkillSeededAsync(third);
        Assert.Null(third.GetSkill(ProviderDiscoveryService.PreRenameBootstrapSkillName));
        Assert.Throws<ArgumentException>(() => SyncEngine.NormalizeTag("skillhub"));
    }
}
