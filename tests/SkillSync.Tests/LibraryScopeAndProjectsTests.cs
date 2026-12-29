using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.5.0: learning note only on user-authored skills, scope and the always-loaded budget, project workspaces, library Doctor and trigger tester.</summary>
public sealed class LibraryScopeAndProjectsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-scope-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-projects-" + Guid.NewGuid().ToString("N"));

    public LibraryScopeAndProjectsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(_projects);
    }

    private string GeminiCopy(string name) => Path.Combine(_root, ".gemini", "skills", name, "SKILL.md");

    private static CanonicalSkillModel Skill(string name, string description, string? importSource = null, string body = "Do the work.", string whenToUse = "")
    {
        var model = new CanonicalSkillModel { Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = description, WhenToUse = whenToUse, InstructionsMarkdown = body };
        if (importSource is not null)
        {
            model.Passthrough["import_source"] = importSource;
            model.Passthrough["import_path"] = "skills/" + name + "/SKILL.md";
        }
        return model;
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.False(response["result"]?["isError"]?.GetValue<bool>() ?? false, text);
        return JsonNode.Parse(text)!;
    }

    private static async Task<McpJsonRpcHandler> Initialized(SyncEngine engine, WorkspaceService? workspaces = null)
    {
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        return rpc;
    }

    [Fact]
    public async Task NoCopyCarriesALearningNoteAndAuthorshipStillFollowsProvenance()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("my-notes", "Takes notes for the user"), "test");
        await engine.CreateSkillAsync(Skill("vendor-audio", "Adds sound to portals", "acme/portal-skills"), "test");
        await engine.CreateSkillAsync(Skill("vendor-late", "Adds lighting to portals"), "test");
        await engine.SynchronizeAllAsync();
        foreach (var name in new[] { "my-notes", "vendor-audio", "vendor-late" })
            Assert.DoesNotContain(LearningFooter.Start, File.ReadAllText(GeminiCopy(name)));

        await engine.EditSkillAsync("vendor-late", model => model.Passthrough["import_source"] = "acme/portal-skills", "test");
        Assert.True(SyncEngine.IsUserAuthored(engine.GetSkill("my-notes")!));
        Assert.False(SyncEngine.IsUserAuthored(engine.GetSkill("vendor-late")!));
        Assert.Equal("user", engine.GetSkill("vendor-late")!.SourceCategory);
    }

    [Fact]
    public void BootstrapTellsAgentsToSuggestProjectOnlyPacks()
    {
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Contains("Project-only", bootstrap.InstructionsMarkdown);
        Assert.Contains("When `audit` reports a budget `warning` or `over`, suggest this once.", bootstrap.InstructionsMarkdown);
        Assert.Contains("offer once to attach it", bootstrap.InstructionsMarkdown);
        Assert.DoesNotContain("CONTINUOUS SKILL LEARNING", bootstrap.InstructionsMarkdown);
    }

    [Fact]
    public async Task ProjectOnlyScopeWithdrawsGlobalCopiesAndShrinksTheBudget()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("web-runtime", "Start web projects on a free port"), "test");
        var bundled = Skill("storefront-ui", new string('r', 600), "acme/storefront");
        bundled.SupportingFiles["references/layout.md"] = "# Layout\n";
        await engine.CreateSkillAsync(bundled, "test");
        await engine.CreateSkillAsync(Skill("storefront-audio", new string('a', 400), "acme/storefront"), "test");
        await engine.SynchronizeAllAsync();
        Assert.True(File.Exists(Path.Combine(_root, ".gemini", "skills", "storefront-ui", "references", "layout.md")));
        var before = ContextBudget.Calculate(engine.ListLibraryWithContents());
        Assert.Equal("acme/storefront", before.Packs[0].Pack);
        Assert.True(before.Packs[0].Tokens > 250);
        Assert.True(File.Exists(GeminiCopy("storefront-ui")));

        var result = await engine.SetScopeAsync(engine.SelectPack(null, "acme/storefront").Select(skill => skill.Name), "project", "test");
        Assert.Equal(["storefront-audio", "storefront-ui"], result.Changed.Order().ToArray());
        Assert.False(File.Exists(GeminiCopy("storefront-ui")));
        // No empty references/ skeleton is left behind in the provider folder.
        Assert.False(Directory.Exists(Path.Combine(_root, ".gemini", "skills", "storefront-ui")));
        Assert.True(File.Exists(GeminiCopy("web-runtime")));
        var after = ContextBudget.Calculate(engine.ListLibraryWithContents());
        Assert.Equal(before.Tokens - before.Packs[0].Tokens, after.Tokens);
        Assert.Equal(2, after.ProjectOnlySkills);
        Assert.Equal("project", engine.GetSkill("storefront-ui")!.Scope);
        Assert.Contains("scope: project", File.ReadAllText(Path.Combine(_root, ".skilldial", "skills", "storefront-ui", "SKILL.md")));

        // Idempotent, and global brings the copies back.
        Assert.Empty((await engine.SetScopeAsync(["storefront-ui"], "project", "test")).Changed);
        await engine.SetScopeAsync(["storefront-ui"], "global", "test");
        Assert.True(File.Exists(GeminiCopy("storefront-ui")));
        Assert.False(engine.GetSkill("storefront-ui")!.Passthrough.ContainsKey(CanonicalSkillModel.ScopeKey));
    }

    [Fact]
    public void BudgetUsesEnabledProvidersAndActualCodexSummary()
    {
        var item = Skill("test", new string('a', 50));
        item.SummaryShort = "Go";
        item.Targets.Gemini.Enabled = false;
        var other = Skill("next", "Go");
        other.Targets.Claude.Enabled = other.Targets.Codex.Enabled = false;
        var project = Skill("local", "Only here");
        project.Passthrough["scope"] = "project";
        var budget = ContextBudget.Calculate([item, other, project]);
        Assert.Equal(new ProviderTokens(14, 2, 2), budget.ProviderTokens);
        Assert.Equal(new ProviderTokens(14, 0, 2), budget.Packs.Single().Skills.First().ProviderTokens);
        Assert.Equal(new ProviderTokens(0, 0, 0), ContextBudget.ForProviders(project));
        project.Targets.Claude.Enabled = false;
        Assert.Equal(new ProviderTokens(4, 4, 4), ContextBudget.ListingCosts(project));
        Assert.Equal(budget.ProviderTokens, ContextBudget.Calculate([item, other, project]).ProviderTokens);
    }

    [Fact]
    public void DoctorMeasuresEachExportAndTheBudgetWarnsOnTheLargestProvider()
    {
        var item = Skill("export-limits", new string('a', 1014), whenToUse: "b");
        item.SummaryShort = new string('c', 1024);
        var report = SkillDoctor.Lint(item);
        Assert.Contains(report.Findings, f => f.Code == "description-combined-length");
        Assert.DoesNotContain(report.Findings, f => f.Code is "codex-description-length" or "claude-listing-length");
        Assert.Equal(ContextBudget.ForProviders(item), report.ProviderTokens);
        item.Targets.Gemini.Enabled = false;
        item.Description = new string('d', 1534);
        Assert.DoesNotContain(SkillDoctor.Lint(item).Findings, f => f.Code.EndsWith("-length", StringComparison.Ordinal));
        item.Description += "e";
        item.SummaryShort += "e";
        var longer = SkillDoctor.Lint(item);
        Assert.Contains(longer.Findings, f => f.Code == "claude-listing-length");
        Assert.Contains(longer.Findings, f => f.Code == "codex-description-length");
        Assert.DoesNotContain(longer.Findings, f => f.Code == "description-combined-length");
        item.Targets.Claude.Enabled = false;
        item.SummaryShort = "Short.";
        var budget = ContextBudget.Calculate(Enumerable.Range(0, 14).Select(i =>
        {
            var next = item.Clone();
            next.Name = "skill-" + i;
            return next;
        }));
        Assert.True(budget.Tokens > budget.LimitTokens);
        Assert.Equal("ok", budget.State);
        Assert.Equal(budget.ProviderTokens.Codex, budget.ProviderTokens.Peak);
    }

    [Fact]
    public async Task BudgetWarnsWhenDescriptionsOutgrowTheListingBudget()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        for (var index = 0; index < 18; index++)
            await engine.CreateSkillAsync(Skill("pack-skill-" + index, new string('x', 1000), "acme/big"), "test");
        var budget = ContextBudget.Calculate(engine.ListLibraryWithContents());
        Assert.Equal("over", budget.State);
        Assert.Contains("Project-only", budget.Message);
        await engine.SetScopeAsync(engine.SelectPack(null, "acme/big").Select(skill => skill.Name), "project", "test");
        Assert.Equal("ok", ContextBudget.Calculate(engine.ListLibraryWithContents()).State);
    }

    [Fact]
    public async Task McpScopeBudgetAndListFiltersWork()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("infra-export", "Export Infra scenes to FBX and glTF", "acme/infra"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff", "Prepare a handoff for a new chat"), "test");
        var rpc = await Initialized(engine);
        var list = await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        foreach (var tool in new[] { "audit", "set_skill_delivery", "test_skill_trigger", "inspect_projects", "configure_project" })
            Assert.Contains("\"" + tool + "\"", list);

        var budget = (await Call(rpc, "audit", new { }))["budget"]!;
        Assert.Contains(budget["packs"]!.AsArray(), pack => pack!["pack"]!.GetValue<string>() == "acme/infra");
        var scoped = await Call(rpc, "set_skill_delivery", new { scope = "project", sources = new[] { "acme/infra" } });
        Assert.Equal("infra-export", scoped["scope"]!["changed"]![0]!.GetValue<string>());
        Assert.True(scoped["always_loaded_tokens_after"]!.GetValue<int>() < scoped["always_loaded_tokens_before"]!.GetValue<int>());
        var listing = (await Call(rpc, "list_skills", new { scope = "global", query = "chat-handoff" }))["skills"]![0]!;
        var single = await Call(rpc, "get_skill", new { name = "chat-handoff" });
        Assert.True(JsonNode.DeepEquals(single["provider_tokens"], listing["provider_tokens"]));
        Assert.True(listing["provider_tokens"]!["codex"]!.GetValue<int>() > 0);
        var projectOnly = await Call(rpc, "list_skills", new { scope = "project" });
        Assert.Equal(0, projectOnly["skills"]![0]!["provider_tokens"]!["claude"]!.GetValue<int>());
        Assert.Equal(1, projectOnly["count"]!.GetValue<int>());
        Assert.Equal("acme/infra", projectOnly["skills"]![0]!["import_source"]!.GetValue<string>());
        var personal = await Call(rpc, "set_skill_delivery", new { scope = "off", names = new[] { "chat-handoff" } });
        Assert.Equal("off", personal["scope"]!["scope"]!.GetValue<string>());
    }

    [Fact]
    public async Task ProjectsWriteSkillsKeepThemOutOfGitAndFlagGlobalDuplicates()
    {
        var project = Path.Combine(_projects, "portal");
        Directory.CreateDirectory(Path.Combine(project, ".git", "info"));
        File.WriteAllText(Path.Combine(project, ".git", "info", "exclude"), "# git ls-files --others --exclude-from=.git/info/exclude\n*.log\n");
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("storefront-ui", "Storefront navbar layout", "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("storefront-audio", "Storefront sound design", "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff", "Prepare a handoff for a new chat"), "test");
        await engine.SynchronizeAllAsync();
        // One WorkspaceService, as in the app: a second instance would reproject from its own cached record after removal.
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = await Initialized(engine, workspaces);

        // Without make_project_only the pack stays Global: highest scope wins, so it is served from the global folders,
        // reported as also_global, and no duplicate copy is written into the project.
        var first = await Call(rpc, "configure_project", new { path = project, sources = new[] { "acme/storefront" } });
        Assert.Equal(2, first["project"]!["also_global"]!.AsArray().Count);
        Assert.Contains("make_project_only", first["message"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(project, ".claude", "skills", "storefront-ui", "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(project, ".agents", "skills", "storefront-audio", "SKILL.md")));
        Assert.True(File.Exists(GeminiCopy("storefront-ui")));

        // Fix: move the pack to Project-only from the same call; now the project gets its copies.
        var second = await Call(rpc, "configure_project", new { path = project, sources = new[] { "acme/storefront" }, make_project_only = true });
        Assert.Empty(second["project"]!["also_global"]!.AsArray());
        Assert.True(File.Exists(Path.Combine(project, ".agents", "skills", "storefront-audio", "SKILL.md")));
        var exclude = File.ReadAllText(Path.Combine(project, ".git", "info", "exclude"));
        Assert.Contains("*.log", exclude);
        Assert.Contains(GitExclude.Begin, exclude);
        Assert.Contains("/.claude/skills/storefront-ui/", exclude);
        Assert.Contains("/.agents/skills/storefront-audio/", exclude);
        Assert.False(File.Exists(GeminiCopy("storefront-ui")));
        Assert.True(File.Exists(Path.Combine(project, ".gemini", "skills", "storefront-ui", "SKILL.md")));
        Assert.DoesNotContain(LearningFooter.Start, File.ReadAllText(Path.Combine(project, ".claude", "skills", "storefront-ui", "SKILL.md")));

        var projects = await Call(rpc, "inspect_projects", new { });
        Assert.Equal(["storefront-audio", "storefront-ui"], projects["projects"]![0]!["skills"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.True(projects["projects"]![0]!["git_repo"]!.GetValue<bool>());

        // Off skills are not written; keep_local false removes the exclude block; removing the project cleans up.
        await engine.SetScopeAsync(["storefront-audio"], "off", "test");
        var id = workspaces.FindByPath(project)!.Id;
        var status = await workspaces.SyncAsync(id);
        Assert.False(File.Exists(Path.Combine(project, ".claude", "skills", "storefront-audio", "SKILL.md")));
        Assert.Contains("storefront-audio", status.OffSkills!);
        await workspaces.UpdateAsync(id, null, null, null, keepLocal: false);
        Assert.DoesNotContain(GitExclude.Begin, File.ReadAllText(Path.Combine(project, ".git", "info", "exclude")));
        await workspaces.UpdateAsync(id, null, null, null, keepLocal: true);
        Assert.Contains(GitExclude.Begin, File.ReadAllText(Path.Combine(project, ".git", "info", "exclude")));
        await workspaces.RemoveAsync(id, removeFiles: true);
        Assert.Equal("# git ls-files --others --exclude-from=.git/info/exclude\n*.log\n", File.ReadAllText(Path.Combine(project, ".git", "info", "exclude")));
        Assert.False(Directory.Exists(Path.Combine(project, ".claude", "skills", "storefront-ui")));
    }

    [Fact]
    public void GitExcludeHandlesSubfoldersAndWorktreeFiles()
    {
        var repo = Path.Combine(_projects, "mono");
        var app = Path.Combine(repo, "apps", "web");
        Directory.CreateDirectory(app);
        var gitDir = Path.Combine(_projects, "mono.git", "worktrees", "mono");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..");
        File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: " + gitDir);
        GitExclude.Write(app, GitExclude.EntriesFor([".claude/skills/a/SKILL.md", ".claude/skills/a/references/x.md", ".cursor/rules/a.mdc"]));
        var text = File.ReadAllText(Path.Combine(_projects, "mono.git", "info", "exclude"));
        Assert.Contains("/apps/web/.claude/skills/a/\n", text);
        Assert.Contains("/apps/web/.cursor/rules/a.mdc\n", text);
        Assert.DoesNotContain("references", text);
    }

    [Fact]
    public async Task LibraryDoctorFindsCollisionsMissingCompanionsAndLongDescriptions()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("storefront-ui", "Storefront UI with ScreenGui: navbar, shop and settings menus, safe areas and gamepad focus.", "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui-layout", "Place Storefront navbar buttons and panels for phone, tablet and console: reserved zones and safe insets.", "acme/storefront",
            "Fonts stay in `storefront-ui-typography`; the sci-fi look is in `storefront-ui-genre-scifi`."), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui-typography", "Fonts and text sizes for Storefront navbar and menus on phones.", "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff", "Prepare a durable task handoff and a copyable starting prompt when the user moves to a new chat."), "test");
        await engine.CreateSkillAsync(Skill("long-trigger", new string('d', 700) + " deploy", whenToUse: "Use when " + new string('w', 400)), "test");

        var report = LibraryDoctor.Audit(engine.ListLibraryWithContents());
        var cluster = Assert.Single(report.Collisions);
        Assert.Equal(["storefront-ui", "storefront-ui-layout", "storefront-ui-typography"], cluster.Skills);
        Assert.Contains("navbar", cluster.SharedTerms);
        var missing = Assert.Single(report.MissingReferences);
        Assert.Equal("storefront-ui-layout", missing.Skill);
        Assert.Equal(["storefront-ui-genre-scifi"], missing.Missing);
        Assert.Contains(report.Skills.Single(skill => skill.Name == "long-trigger").Findings, finding => finding.Code == "description-combined-length");
        Assert.DoesNotContain(report.Skills.Single(skill => skill.Name == "chat-handoff").Findings, finding => finding.Code == "trigger-overlap");
        Assert.InRange(report.Score, 1, 99);

        // The single-skill Doctor reports the same overlap and missing companion.
        var single = SkillDoctor.Lint(engine.GetSkill("storefront-ui-layout")!, engine.ListSkills());
        Assert.Contains(single.Findings, finding => finding.Code == "trigger-overlap");
        Assert.Contains(single.Findings, finding => finding.Code == "missing-companion" && finding.Message.Contains("storefront-ui-genre-scifi"));

        var rpc = await Initialized(engine);
        var viaMcp = await Call(rpc, "audit", new { });
        Assert.Equal(report.Score, viaMcp["score"]!.GetValue<int>());
        Assert.Single(viaMcp["collisions"]!.AsArray());
    }

    [Fact]
    public async Task TriggerTesterRanksTheRightSkillAndFlagsTies()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("web-project-runtime", "Make web projects start reliably with automatic development port selection.", whenToUse: "Use when creating or running web applications."), "test");
        await engine.CreateSkillAsync(Skill("git-autonomous-workflow", "Commit and push to main after tests pass; new projects get a private GitHub repository."), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui", "Storefront navbar, shop and menus.", "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("portal-ui-ux", "Portal navbar and menus for any engine.", "acme/backend"), "test");

        var web = TriggerTester.Rank("Start a new web project", engine.ListLibraryWithContents());
        Assert.Equal("web-project-runtime", web.Candidates[0].Name);
        Assert.False(web.Collision);
        var navbar = TriggerTester.Rank("Make a navbar with menus", engine.ListLibraryWithContents());
        Assert.True(navbar.Collision);
        Assert.Equal(["portal-ui-ux", "storefront-ui"], navbar.Candidates.Where(candidate => candidate.Verdict == "tie").Select(candidate => candidate.Name).Order().ToArray());

        await engine.SetScopeAsync(["storefront-ui"], "project", "test");
        var global = TriggerTester.Rank("Make a Storefront navbar", engine.ListLibraryWithContents());
        Assert.DoesNotContain(global.Candidates, candidate => candidate.Name == "storefront-ui");
        Assert.Contains("storefront-ui", global.ProjectOnlyMatches);
        var inProject = TriggerTester.Rank("Make a Storefront navbar", engine.ListLibraryWithContents(), includeProjectOnly: true);
        Assert.Equal("storefront-ui", inProject.Candidates[0].Name);

        var rpc = await Initialized(engine);
        var viaMcp = await Call(rpc, "test_skill_trigger", new { prompt = "commit and push my changes" });
        Assert.Equal("git-autonomous-workflow", viaMcp["candidates"]![0]!["name"]!.GetValue<string>());
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _projects })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
