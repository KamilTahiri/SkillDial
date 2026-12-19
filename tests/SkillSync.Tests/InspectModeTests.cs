using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using SkillSync.Daemon.Api;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>2.0 Inspect-only first launch: a fresh PC is read, never written, until the user enables sync.</summary>
public sealed class InspectModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-inspect-" + Guid.NewGuid().ToString("N"));

    public InspectModeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "projects"));
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".codex"));
        Write(".claude/skills/pdf-forms/SKILL.md", Skill("pdf-forms", "Fill PDF forms.", "Read the form, then fill it."));
        Write(".claude/skills/pdf-forms/reference.md", "Field names.\n");
        Write(".claude/skills/react-testing/SKILL.md", Skill("react-testing", "Test React components.", "Use Testing Library."));
        Write(".agents/skills/react-testing/SKILL.md", Skill("react-testing", "Test React components.", "Use Vitest instead."));
        Write(".agents/skills/sql-review/SKILL.md", Skill("sql-review", "Review SQL migrations.", "Check locks."));
        Write(".codex/skills/sql-review/SKILL.md", Skill("sql-review", "Review SQL migrations.", "Check locks."));
    }

    private static string Skill(string name, string description, string body) =>
        $"---\nname: {name}\ndescription: {description}\n---\n\n{body}\n";

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Every file and folder outside ~/.skilldial, with a content hash and write time.</summary>
    private Dictionary<string, string> ToolFolders()
    {
        var skillDial = Path.Combine(_root, ".skilldial");
        var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
        {
            if (entry.StartsWith(skillDial, StringComparison.OrdinalIgnoreCase)) continue;
            state[entry] = File.Exists(entry)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry))) + "@" + File.GetLastWriteTimeUtc(entry).Ticks
                : "dir";
        }
        return state;
    }

    [Fact]
    public async Task FirstLaunchInspectsWithoutWritingAnything()
    {
        var discovery = new ProviderDiscoveryService(_root);
        var before = ToolFolders();
        Assert.Equal(SyncModeFile.Inspect, SyncModeFile.DecideOnFirstLaunch(discovery));

        await using (var engine = new SyncEngine(discovery))
        {
            using var workspaces = new WorkspaceService(engine, discovery);
            Assert.True(engine.IsInspectOnly);
            await engine.SynchronizeAllAsync();
            await BootstrapManager.EnsureBootstrapSkillSeededAsync(engine);
            Assert.Equal(0, await workspaces.RetireRemovedTargetsAsync());

            // The skills found are browsable read-only, with their real always-loaded cost.
            var report = engine.Inspection!;
            Assert.Equal(3, report.SkillCount);
            Assert.Equal(["pdf-forms", "react-testing", "sql-review"], engine.ListSkills().Where(skill => skill.SourceCategory == "user").Select(skill => skill.Name).Order());
            Assert.True(report.Budget.Tokens > 0);
            Assert.Equal(3, report.Budget.GlobalSkills);
            Assert.Equal("Field names.\n", engine.GetSkill("pdf-forms")!.SupportingFiles["reference.md"]);
            Assert.Contains(engine.GetSkill("pdf-forms")!.Destinations, target => target.State == SyncEngine.InspectedState);
            Assert.Contains(report.Findings, item => item.Kind == "differs" && item.Skill == "react-testing");
            Assert.Contains(report.Findings, item => item.Kind == "codex-twice" && item.Skill == "sql-review");
            Assert.Equal(1, report.EnableSync.ReviewsNeeded);
            Assert.True(report.EnableSync.CopiesToWrite > 0);
            Assert.Contains("Claude", report.EnableSync.BootstrapTools);

            // Every write is refused, through the engine, projects and MCP.
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => engine.CreateSkillAsync(new CanonicalSkillModel
            {
                Name = "new-skill", Title = "New", Description = "New.", WhenToUse = "Never.", InstructionsMarkdown = "Body."
            }, "test"));
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => engine.SetScopeAsync(["pdf-forms"], CanonicalSkillModel.ScopeProject, "test"));
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => workspaces.RegisterAsync(Path.Combine(_root, ".claude"), null));
            var rpc = new McpJsonRpcHandler(engine, null, discovery, workspaces);
            await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");
            async Task<JsonNode> Call(string name, object arguments) => JsonNode.Parse((await rpc.ProcessMessageAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments }
            }))) ?? "null")!["result"]!;
            var save = await Call("save_skill", new { name = "pdf-forms", description = "x", instructions = "y" });
            Assert.True(save["isError"]!.GetValue<bool>());
            Assert.Contains("Inspect-only", save["content"]![0]!["text"]!.GetValue<string>());
            var list = await Call("list_skills", new { });
            Assert.False(list["isError"]?.GetValue<bool>() ?? false);
            Assert.Contains("react-testing", list["content"]![0]!["text"]!.GetValue<string>());
        }

        Assert.Equal(before, ToolFolders());
        Assert.False(File.Exists(discovery.LedgerFilePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(discovery.CanonicalSkillsRoot));
        // Only SkillDial's own mode file (and its lock) were written.
        Assert.Equal(SyncModeFile.Inspect, SyncModeFile.Read(discovery));
    }

    [Fact]
    public async Task EnableSyncAdoptsTheSkillsAndWritesTheMissingCopies()
    {
        var discovery = new ProviderDiscoveryService(_root);
        SyncModeFile.DecideOnFirstLaunch(discovery);
        await using var engine = new SyncEngine(discovery);
        await engine.SynchronizeAllAsync();
        var preview = engine.Inspection!.EnableSync;

        var report = await engine.EnableSyncAsync();

        Assert.NotNull(report);
        Assert.False(engine.IsInspectOnly);
        Assert.Null(engine.Inspection);
        Assert.Equal(SyncModeFile.Active, SyncModeFile.Read(discovery));
        Assert.True(File.Exists(Path.Combine(discovery.CanonicalSkillsRoot, "pdf-forms", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_root, ".agents", "skills", "pdf-forms", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_root, ".agents", "skills", "pdf-forms", "reference.md")));
        Assert.True(File.Exists(Path.Combine(_root, ".claude", "skills", "sql-review", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(_root, ".claude", "skills", SyncEngine.BootstrapSkillName, "SKILL.md")));
        // The differing Codex copy was not overwritten: it waits for review.
        Assert.Contains("Use Vitest instead.", File.ReadAllText(Path.Combine(_root, ".agents", "skills", "react-testing", "SKILL.md")));
        Assert.Equal(3, preview.SkillsToAdopt);
        // SkillDial's own skill is never a hidden cost: the preview names its tokens, and the active budget counts it.
        var bootstrapTokens = ContextBudget.SkillTokens(BootstrapManager.CreateBootstrapSkillModel());
        Assert.InRange(bootstrapTokens, 1, 90);
        Assert.Contains(preview.Steps, step => step.Contains($"about {bootstrapTokens} always-loaded tokens", StringComparison.Ordinal));
        var budget = ContextBudget.Calculate(engine.ListLibraryWithContents());
        Assert.Equal(bootstrapTokens, Assert.Single(budget.Packs, pack => pack.Kind == "system").Tokens);
        // The adopted original stays Claude's (never overwritten) and is reported as such, next to the copy SkillDial wrote,
        // so the Library shows the source tool as present instead of looking unsynced.
        var adopted = engine.GetSkill("pdf-forms")!.Destinations;
        var original = Assert.Single(adopted, target => target.Provider == "claude");
        Assert.Equal("external", original.State);
        Assert.True(original.Original);
        Assert.Contains(adopted, target => target.Provider == "codex" && target.State == "synced" && !target.Original);
        Assert.Contains("\"original\":true", JsonSerializer.Serialize(original));
        Assert.DoesNotContain("original", JsonSerializer.Serialize(adopted.First(target => target.Provider == "codex")));
        Assert.Null(await engine.EnableSyncAsync());
    }

    [Fact]
    public async Task ExistingLibrariesStayActive()
    {
        var discovery = new ProviderDiscoveryService(_root);
        await using (var engine = new SyncEngine(discovery))
        {
            // No mode file: the library behaves as before (tests, the install command, upgrades).
            Assert.False(engine.IsInspectOnly);
            await engine.SynchronizeAllAsync();
        }
        Assert.True(File.Exists(discovery.LedgerFilePath));
        Assert.Equal(SyncModeFile.Active, SyncModeFile.DecideOnFirstLaunch(discovery));
        Assert.Equal(SyncModeFile.Active, SyncModeFile.DecideOnFirstLaunch(discovery));
        await using var again = new SyncEngine(discovery);
        Assert.False(again.IsInspectOnly);
    }

    [Theory]
    [InlineData("GET", "/api/v1/skills", true)]
    [InlineData("PATCH", "/api/v1/preferences/theme", true)]
    [InlineData("POST", "/api/v1/sync-mode/enable", true)]
    [InlineData("POST", "/api/v1/imports/prepare", true)]
    [InlineData("POST", "/api/v1/skills/pdf-forms/destination-review", true)]
    [InlineData("POST", "/api/v1/skills", false)]
    [InlineData("PUT", "/api/v1/skills/pdf-forms", false)]
    [InlineData("POST", "/api/v1/imports/7f1c0a52-0d1b-4f43-9b1a-0b7d4c1d2e3f/apply", false)]
    [InlineData("POST", "/api/v1/workspaces", false)]
    [InlineData("POST", "/api/v1/mcp-clients/claude-code", false)]
    [InlineData("POST", "/api/v1/skill-appearance", false)]
    [InlineData("DELETE", "/api/v1/skills/pdf-forms", false)]
    public void RestAllowsOnlyReadsAndOwnSettingsWhileInspecting(string method, string path, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        Assert.Equal(allowed, SkillRestEndpoints.InspectOnlyAllows(context.Request));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
