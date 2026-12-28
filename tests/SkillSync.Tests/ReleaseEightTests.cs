using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.8.0: the description summary trap, umbrella folder mode, npx skills links and the visible bootstrap skill.</summary>
public sealed class ReleaseEightTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-v18-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-v18-projects-" + Guid.NewGuid().ToString("N"));

    public ReleaseEightTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(_projects);
    }

    private const string GuardedBody = """
        # Git workflow
        - Never force-push to main.
        - Push without asking only if the repository is private.
        - You must run the tests before committing.
        """;

    private static CanonicalSkillModel Skill(string name, string description, string body = GuardedBody, string whenToUse = "") => new()
    {
        Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = description, WhenToUse = whenToUse, InstructionsMarkdown = body
    };

    [Fact]
    public void DoctorFlagsADescriptionThatSummarizesGuardrails()
    {
        var summary = Skill("git-flow", "The user's Git defaults: commit to main and push without asking when private, no branches, never force-push.");
        Assert.Contains(SkillDoctor.Lint(summary).Findings, finding => finding.Code == "description-summary" && finding.Severity == "warning");

        // A trigger + pointer passes, whether the pointer sits in the description or in "When to use".
        var pointer = Skill("git-flow", "Git and release rules. Use whenever you commit, push, tag or release. Read the full SKILL.md before running any git command.");
        Assert.DoesNotContain(SkillDoctor.Lint(pointer).Findings, finding => finding.Code == "description-summary");
        var split = Skill("git-flow", "Never push without the user's rules.", whenToUse: "Use before running any git command; load the full skill first.");
        Assert.DoesNotContain(SkillDoctor.Lint(split).Findings, finding => finding.Code == "description-summary");

        // No strict guardrails in the body: a descriptive sentence is fine.
        var plain = Skill("css-notes", "Always prefer CSS grid for page layouts. Use when styling pages.", "Use grid for two-dimensional layouts.");
        Assert.DoesNotContain(SkillDoctor.Lint(plain).Findings, finding => finding.Code == "description-summary");
        // Guardrails quoted in inline code are examples, not rules.
        var quoted = Skill("shell-tips", "Shell snippets and when they help. Never guess flags.", "Examples: `never` `must` `only if` in shell docs.");
        Assert.DoesNotContain(SkillDoctor.Lint(quoted).Findings, finding => finding.Code == "description-summary");
    }

    [Fact]
    public void BootstrapAndToolSchemasTeachTriggerPlusPointerDescriptions()
    {
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Contains("trigger + pointer, never a summary of the rules", bootstrap.InstructionsMarkdown);
        Assert.Contains("umbrella: true", bootstrap.InstructionsMarkdown);
        Assert.Contains("MUST read its full SKILL.md and relevant references", bootstrap.Description);
        Assert.Empty(bootstrap.WhenToUse);
        Assert.Empty(bootstrap.SummaryShort);
        Assert.Equal(46, ContextBudget.SkillTokens(bootstrap));
        Assert.Equal("system", bootstrap.SourceCategory);
        Assert.False(SyncEngine.IsUserAuthored(bootstrap));
        Assert.DoesNotContain(SkillDoctor.Lint(bootstrap).Findings, finding => finding.Code == "description-summary");

        var tools = McpToolDefinitions.GetToolsJsonArray();
        var description = tools.Single(tool => tool!["name"]!.GetValue<string>() == "save_skill")!["inputSchema"]!["properties"]!["description"]!["description"]!.GetValue<string>();
        Assert.Contains("trigger + pointer", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MUST read the full SKILL.md", description);
        Assert.NotNull(tools.Single(tool => tool!["name"]!.GetValue<string>() == "configure_project")!["inputSchema"]!["properties"]!["umbrella"]);
    }

    [Fact]
    public async Task UmbrellaModeWritesIntoEachChildNeverTheRootAndPicksUpNewSubfolders()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(new CanonicalSkillModel
        {
            Name = "storefront-ui", Title = "Storefront UI", Description = "Storefront navbar layouts. Use when building Storefront UI.", InstructionsMarkdown = "Body."
        }, "test");
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var umbrella = Path.Combine(_projects, "Storefront Portals");
        var billing = Path.Combine(umbrella, "billing");
        var inventory = Path.Combine(umbrella, "inventory");
        Directory.CreateDirectory(Path.Combine(billing, ".git", "info"));
        Directory.CreateDirectory(Path.Combine(inventory, ".git", "info"));
        foreach (var ignored in new[] { ".vs", ".git", "node_modules", ".idea" }) Directory.CreateDirectory(Path.Combine(umbrella, ignored));

        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var created = await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-ui" }, umbrella = true });
        Assert.True(created["project"]!["umbrella"]!.GetValue<bool>());
        Assert.Equal(["billing", "inventory"], Strings(created["project"]!["children"]));

        foreach (var child in new[] { billing, inventory })
        {
            Assert.True(File.Exists(Path.Combine(child, ".claude", "skills", "storefront-ui", "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(child, ".agents", "skills", "storefront-ui", "SKILL.md")));
            var exclude = File.ReadAllText(Path.Combine(child, ".git", "info", "exclude"));
            Assert.Contains("/.claude/skills/storefront-ui/", exclude);
            Assert.DoesNotContain(Path.GetFileName(child) + "/.claude", exclude);
        }
        // Zero files in the umbrella root or in hidden/tooling folders.
        Assert.Empty(Directory.EnumerateFiles(umbrella, "*", SearchOption.TopDirectoryOnly));
        foreach (var folder in new[] { ".claude", ".agents", ".gemini", ".cursor" }) Assert.False(Directory.Exists(Path.Combine(umbrella, folder)));
        foreach (var ignored in new[] { ".vs", "node_modules", ".idea" }) Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(umbrella, ignored)));

        // inspect_project_skills shows the umbrella and its children, and a child sees its skills without a .git boundary warning.
        var inspected = await Call(rpc, "inspect_projects", new { path = umbrella });
        Assert.True(inspected["projects"]![0]!["umbrella"]!.GetValue<bool>());
        Assert.Equal(["billing", "inventory"], Strings(inspected["projects"]![0]!["children"]));
        var inside = await Call(rpc, "inspect_projects", new { path = billing });
        Assert.DoesNotContain(Strings(inside["warnings"]), warning => warning.Contains(".git boundary"));
        Assert.Contains(inside["on_disk"]!.AsArray(), item => item!["slug"]!.GetValue<string>() == "storefront-ui" && item["managed_by_skill_dial"]!.GetValue<bool>());

        // A new subfolder gets the skills from the folder watcher, without a manual sync.
        var webPortal = Path.Combine(umbrella, "web-portal");
        Directory.CreateDirectory(webPortal);
        var deployed = Path.Combine(webPortal, ".claude", "skills", "storefront-ui", "SKILL.md");
        for (var waited = 0; waited < 15000 && !File.Exists(deployed); waited += 100) await Task.Delay(100);
        Assert.True(File.Exists(deployed), "the watcher did not deploy into the new subfolder");

        // Back to a single folder: the children's copies and exclude blocks go, the root gets one copy.
        var single = await Call(rpc, "configure_project", new { path = umbrella, skills = Array.Empty<string>(), umbrella = false });
        Assert.False(single["project"]!["umbrella"]!.GetValue<bool>());
        Assert.False(Directory.Exists(Path.Combine(billing, ".claude", "skills", "storefront-ui")));
        Assert.DoesNotContain("storefront-ui", File.ReadAllText(Path.Combine(billing, ".git", "info", "exclude")));
        Assert.True(File.Exists(Path.Combine(umbrella, ".claude", "skills", "storefront-ui", "SKILL.md")));
    }

    /// <summary>
    /// 1.8.3 regression: update_skill answered "synced" while the umbrella was still being rewritten one subfolder at a
    /// time, so an agent in the alphabetically last child (one that also has its own .git) saw the
    /// old copy and blamed its Git repository. The call must return only once every subfolder holds the new content.
    /// </summary>
    [Fact]
    public async Task UpdateSkillReturnsOnlyAfterEveryUmbrellaSubfolderHasTheNewCopy()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        foreach (var name in new[] { "storefront-ui", "storefront-typescript", "storefront-development" })
            await engine.CreateSkillAsync(new CanonicalSkillModel
            {
                Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Storefront notes. Use when building Storefront portals.", InstructionsMarkdown = "Body."
            }, "test");
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var umbrella = Path.Combine(_projects, "Portals");
        var children = Enumerable.Range(1, 10).Select(index => $"Portal {index:00}").Append("Web Console").ToArray();
        foreach (var child in children) Directory.CreateDirectory(Path.Combine(umbrella, child));
        Directory.CreateDirectory(Path.Combine(umbrella, "Web Console", ".git", "info"));

        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-ui", "storefront-typescript", "storefront-development" }, umbrella = true });

        var updated = await Call(rpc, "save_skill", new
        {
            name = "storefront-development", expected_hash = ContentHasher.ComputeContentHash(engine.GetSkill("storefront-development")!),
            files = new Dictionary<string, string> { ["references/asset-workflow.md"] = "# Assets\n\nLesson one.\n" }
        });

        // No waiting: the copies must already be there when the tool answers.
        foreach (var child in children)
            foreach (var tool in new[] { ".claude", ".agents", ".gemini" })
            {
                var copy = Path.Combine(umbrella, child, tool, "skills", "storefront-development", "references", "asset-workflow.md");
                Assert.True(File.Exists(copy), $"{child}/{tool} has no copy yet");
                Assert.Contains("Lesson one.", File.ReadAllText(copy));
            }
        var project = Assert.Single(updated["projects_updated"]!.AsArray())!;
        Assert.Equal("Portals", project["name"]!.GetValue<string>());
        Assert.Equal(children.Length, project["folders"]!.GetValue<int>());
        Assert.Equal(0, project["issues"]!.GetValue<int>());
        Assert.Contains("/.claude/skills/storefront-development/", File.ReadAllText(Path.Combine(umbrella, "Web Console", ".git", "info", "exclude")));

        // In the live app writing the global copies can outlast the debounce, so the background pass starts during the
        // call. The tool still waits for it and still reports the project.
        workspaces.ChangeDebounce = TimeSpan.Zero;
        var early = await Call(rpc, "save_skill", new
        {
            name = "storefront-development", expected_hash = updated["content_hash"]!.GetValue<string>(),
            files = new Dictionary<string, string> { ["references/asset-workflow.md"] = "# Assets\n\nSecond lesson.\n" }
        });
        Assert.Equal("Portals", Assert.Single(early["projects_updated"]!.AsArray())!["name"]!.GetValue<string>());
        foreach (var child in children)
            Assert.Contains("Second lesson.", File.ReadAllText(Path.Combine(umbrella, child, ".claude", "skills", "storefront-development", "references", "asset-workflow.md")));

        // A skill that no project uses reports no project.
        await engine.CreateSkillAsync(new CanonicalSkillModel
        {
            Name = "css-notes", Title = "CSS notes", Description = "CSS notes. Use when styling pages.", InstructionsMarkdown = "Body."
        }, "test");
        var unrelated = await Call(rpc, "save_skill", new { name = "css-notes", description = "CSS layout notes. Use when styling pages.", expected_hash = ContentHasher.ComputeContentHash(engine.GetSkill("css-notes")!) });
        Assert.Null(unrelated["projects_updated"]);
    }

    /// <summary>
    /// 1.8.4: the stdio proxy tells the daemon which folder the AI client started in, and a skill change is written into
    /// that umbrella subfolder before the others, so the agent's own copy is never the one that lags behind.
    /// </summary>
    [Fact]
    public async Task TheClientsOwnSubfolderIsWrittenFirst()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(new CanonicalSkillModel
        {
            Name = "storefront-typescript", Title = "Storefront Typescript", Description = "Typescript notes. Use when scripting Storefront.", InstructionsMarkdown = "Body."
        }, "test");
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var umbrella = Path.Combine(_projects, "Portals");
        var children = Enumerable.Range(1, 8).Select(index => $"Portal {index:00}").ToArray();
        foreach (var child in children) Directory.CreateDirectory(Path.Combine(umbrella, child, "src"));
        var current = Path.Combine(umbrella, "Portal 08", "src");

        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        var session = new McpSession();
        async Task<JsonNode> Send(object message)
        {
            var response = await rpc.ProcessMessageAsync(JsonSerializer.Serialize(message), session, CancellationToken.None);
            return response is null ? new JsonObject() : JsonNode.Parse(response)!;
        }
        // Exactly what the proxy sends first; it needs no answer.
        Assert.Null(await rpc.ProcessMessageAsync(StdioProxyRunner.ClientFolderNotification(current), session, CancellationToken.None));
        Assert.Equal(current, session.ClientFolder);
        await Send(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18" } });
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-typescript" }, umbrella = true });

        var result = await Send(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "save_skill", arguments = new { name = "storefront-typescript", instructions_markdown = "Updated body.", expected_hash = ContentHasher.ComputeContentHash(engine.GetSkill("storefront-typescript")!) } }
        });
        var payload = JsonNode.Parse(result["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        var project = Assert.Single(payload["projects_updated"]!.AsArray())!;
        Assert.Equal("Portal 08", project["written_first"]!.GetValue<string>());

        DateTime Written(string child) => File.GetLastWriteTimeUtc(Path.Combine(umbrella, child, ".claude", "skills", "storefront-typescript", "SKILL.md"));
        foreach (var child in children)
        {
            Assert.Contains("Updated body.", File.ReadAllText(Path.Combine(umbrella, child, ".claude", "skills", "storefront-typescript", "SKILL.md")));
            if (child != "Portal 08") Assert.True(Written("Portal 08") <= Written(child), $"Portal 08 was written after {child}");
        }

        // A folder outside every project, or an invalid one, changes nothing.
        Assert.Null(WorkspaceService.FocusFolder(umbrella, true, _root));
        Assert.Null(WorkspaceService.FocusFolder(umbrella, true, umbrella));
        Assert.Equal(umbrella, WorkspaceService.FocusFolder(umbrella, false, current));
        session.SetClientFolder("relative\\path");
        Assert.Equal(current, session.ClientFolder);
    }

    [Fact]
    public void UmbrellaChildrenSkipHiddenSystemAndToolingFolders()
    {
        var folder = Path.Combine(_projects, "portals");
        foreach (var name in new[] { "alpha", "Beta", ".git", ".vs", "node_modules", "bin", "obj", "$RECYCLE.BIN" }) Directory.CreateDirectory(Path.Combine(folder, name));
        var hidden = Directory.CreateDirectory(Path.Combine(folder, "secret"));
        hidden.Attributes |= FileAttributes.Hidden;
        Assert.Equal(["alpha", "Beta"], WorkspaceService.UmbrellaChildren(folder));
    }

    [Theory]
    [InlineData("vercel-labs/agent-skills", "vercel-labs/agent-skills")]
    [InlineData("https://github.com/vercel-labs/agent-skills.git", "vercel-labs/agent-skills")]
    [InlineData("github:anthropics/skills", "anthropics/skills")]
    [InlineData("git@github.com:anthropics/skills.git", "anthropics/skills")]
    [InlineData("not a repo", null)]
    public void SkillsCliSourcesNormalizeToOwnerRepo(string source, string? expected) =>
        Assert.Equal(expected, SkillsCliLock.NormalizeSource(source));

    [Fact]
    public async Task SkillsInstalledByNpxSkillsAreLinkedToTheirUpstream()
    {
        var agents = Path.Combine(_root, ".agents");
        Directory.CreateDirectory(Path.Combine(_root, ".codex", "skills"));
        var folder = Path.Combine(agents, "skills", "frontend-design");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "SKILL.md"),
            "---\nname: frontend-design\ndescription: Distinctive frontend design. Use when building web UI.\n---\n\nDesign carefully.\n");
        await File.WriteAllTextAsync(Path.Combine(agents, ".skill-lock.json"), """
            {"version": 3, "skills": {"frontend-design": {"source": "anthropics/skills", "sourceType": "github",
              "sourceUrl": "https://github.com/anthropics/skills.git", "skillPath": "skills/frontend-design/SKILL.md"}}}
            """);

        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.SynchronizeAllAsync();
        var skill = Assert.IsType<CanonicalSkillModel>(engine.GetSkill("frontend-design"));
        Assert.Equal("anthropics/skills", skill.ImportSource);
        Assert.Equal("skills/frontend-design/SKILL.md", skill.Passthrough["import_path"]?.ToString());
        Assert.False(SyncEngine.IsUserAuthored(skill));
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.False(response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null, text);
        return JsonNode.Parse(text)!;
    }

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

    public void Dispose()
    {
        foreach (var path in new[] { _root, _projects })
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
