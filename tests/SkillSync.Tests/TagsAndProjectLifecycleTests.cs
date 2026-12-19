using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.6.0: metadata-only tag tools, project lifecycle over MCP, multi-project sharing, umbrella folders and the new rules.</summary>
public sealed class TagsAndProjectLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-tags-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-lifecycle-" + Guid.NewGuid().ToString("N"));

    public TagsAndProjectLifecycleTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(_projects);
    }

    private static CanonicalSkillModel Skill(string name, string description, string[] tags, string? importSource = null, string body = "Secret body text.")
    {
        var model = new CanonicalSkillModel
        {
            Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = description, InstructionsMarkdown = body, Tags = [.. tags]
        };
        if (importSource is not null)
        {
            model.Passthrough["import_source"] = importSource;
            model.Passthrough["import_path"] = "skills/" + name + "/SKILL.md";
        }
        return model;
    }

    private static async Task<(McpJsonRpcHandler Rpc, JsonNode Init)> Initialized(SyncEngine engine)
    {
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery);
        var init = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}"""))!)!;
        return (rpc, init);
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments, bool expectError = false)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.Equal(expectError, response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null);
        return expectError ? JsonValue.Create(text)! : JsonNode.Parse(text)!;
    }

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

    private async Task<SyncEngine> LibraryAsync()
    {
        var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("infra-core", "Infra basics", ["infra", "ops"], "acme/infra"), "test");
        await engine.CreateSkillAsync(Skill("infra-monitoring", "Monitoring for Infra", ["infra", "ops-alerts", "ops-metrics"], "acme/infra"), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui", "Storefront navbar layouts", ["storefront", "ui", "UI"], "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff", "Hand a task to a new chat", []), "test");
        await engine.CreateSkillAsync(Skill("portal-feel", "Juice and feedback", ["backend", "portals"]), "test");
        return engine;
    }

    [Fact]
    public void TagHygieneClassifiesNearDuplicates()
    {
        Assert.Equal("separator", TagHygiene.Relation("ops-alerts", "opsalerts"));
        Assert.Equal("plural", TagHygiene.Relation("portal", "portals"));
        Assert.Equal("typo", TagHygiene.Relation("infra", "infrx"));
        Assert.Equal("narrower", TagHygiene.Relation("ops", "ops-metrics"));
        Assert.Null(TagHygiene.Relation("storefront", "infra"));
        Assert.Null(TagHygiene.Relation("ui", "ux"));
    }

    [Fact]
    public async Task ListTagsReturnsMetadataOnlyWithHygieneIssues()
    {
        await using var engine = await LibraryAsync();
        var (rpc, _) = await Initialized(engine);
        var result = await Call(rpc, "list_tags", new { });

        // Never bodies or companion files.
        Assert.DoesNotContain("Secret body text", result.ToJsonString());
        Assert.DoesNotContain("instructions_markdown", result.ToJsonString());

        var tags = result["tags"]!.AsArray();
        var infra = tags.Single(tag => tag!["tag"]!.GetValue<string>() == "infra")!;
        Assert.Equal(2, infra["count"]!.GetValue<int>());
        Assert.Equal(["infra-core", "infra-monitoring"], Strings(infra["skills"]));
        var ui = tags.Single(tag => tag!["tag"]!.GetValue<string>() == "ui")!;
        Assert.Equal(1, ui["count"]!.GetValue<int>());

        var monitoring = result["skills"]!.AsArray().Single(skill => skill!["slug"]!.GetValue<string>() == "infra-monitoring")!;
        Assert.Equal("Infra Monitoring", monitoring["name"]!.GetValue<string>());
        Assert.Equal("global", monitoring["scope"]!.GetValue<string>());
        Assert.Equal("acme/infra", monitoring["source"]!.GetValue<string>());
        Assert.Equal(["infra", "ops-alerts", "ops-metrics"], Strings(monitoring["tags"]));
        Assert.Equal("personal", result["skills"]!.AsArray().Single(skill => skill!["slug"]!.GetValue<string>() == "portal-feel")!["source"]!.GetValue<string>());

        var issues = result["issues"]!;
        Assert.Contains("chat-handoff", Strings(issues["untagged"]));
        Assert.Contains("ops-alerts", Strings(issues["single_use"]));
        var pairs = issues["near_duplicates"]!.AsArray();
        Assert.Contains(pairs, pair => pair!["tag"]!.GetValue<string>() == "ops" && pair["other"]!.GetValue<string>() == "ops-metrics" && pair["kind"]!.GetValue<string>() == "narrower");
        Assert.Contains(pairs, pair => pair!["kind"]!.GetValue<string>() == "spelling" && pair["tag"]!.GetValue<string>() == "ui");

        var filtered = await Call(rpc, "list_tags", new { tag = "storefront", include_skills = false });
        Assert.Single(filtered["tags"]!.AsArray());
        Assert.Null(filtered["skills"]);
    }

    [Fact]
    public async Task ManageTagsAddsRemovesRenamesMergesAndDeletesInBatch()
    {
        await using var engine = await LibraryAsync();
        var (rpc, _) = await Initialized(engine);
        var revision = engine.GetSkill("infra-core")!.Revision;

        var added = await Call(rpc, "manage_tags", new { action = "add", skills = new[] { "infra-core", "infra-monitoring", "chat-handoff", "missing-skill" }, tags = new[] { "Art Tools" } });
        Assert.Equal(["infra-core", "infra-monitoring", "chat-handoff"], Strings(added["changed"]));
        Assert.Equal("missing-skill", added["skipped"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("art-tools", engine.GetSkill("chat-handoff")!.Tags);
        Assert.True(engine.GetSkill("infra-core")!.Revision > revision);
        // History keeps the previous version for every changed skill.
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(_root, ".skilldial", "history", "infra-core")));
        // Provider copies follow.
        Assert.Contains("art-tools", File.ReadAllText(Path.Combine(_root, ".skilldial", "skills", "infra-core", "SKILL.md")));

        var again = await Call(rpc, "manage_tags", new { action = "add", skills = new[] { "infra-core" }, tags = new[] { "art-tools" } });
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());

        var removed = await Call(rpc, "manage_tags", new { action = "remove", source = "acme/infra", tags = new[] { "art-tools" } });
        Assert.Equal(["infra-core", "infra-monitoring"], Strings(removed["changed"]));
        Assert.DoesNotContain("art-tools", engine.GetSkill("infra-monitoring")!.Tags);

        var merged = await Call(rpc, "manage_tags", new { action = "merge", from = new[] { "ops-alerts", "ops-metrics" }, into = "ops" });
        Assert.True(merged["merged_into_existing"]!.GetValue<bool>());
        Assert.Equal(["infra", "ops"], engine.GetSkill("infra-monitoring")!.Tags.ToArray());

        var renamed = await Call(rpc, "manage_tags", new { action = "rename", from = new[] { "backend" }, into = "portal-dev" });
        Assert.Equal(1, renamed["updated_skills"]!["backend"]!.GetValue<int>());
        Assert.Contains("portal-dev", engine.GetSkill("portal-feel")!.Tags);

        var deleted = await Call(rpc, "manage_tags", new { action = "delete", tags = new[] { "portals" } });
        Assert.Equal(1, deleted["updated_skills"]!["portals"]!.GetValue<int>());
        Assert.DoesNotContain("portals", engine.GetSkill("portal-feel")!.Tags);

        var after = await Call(rpc, "list_tags", new { include_skills = false });
        Assert.DoesNotContain("ops-alerts", after["tags"]!.AsArray().Select(tag => tag!["tag"]!.GetValue<string>()));
        await Call(rpc, "manage_tags", new { action = "explode" }, expectError: true);
    }

    [Fact]
    public async Task OneSkillServesSeveralProjectsIndependently()
    {
        await using var engine = await LibraryAsync();
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var (rpc, _) = await Initialized(engine);
        var modelling = Path.Combine(_projects, "ops-runbooks");
        var portals = Path.Combine(_projects, "storefront-portals");
        Directory.CreateDirectory(modelling);
        Directory.CreateDirectory(portals);

        await Call(rpc, "configure_project", new { path = modelling, skills = new[] { "infra-core" } });
        await Call(rpc, "configure_project", new { path = portals, skills = new[] { "infra-core", "storefront-ui" } });
        string Copy(string project) => Path.Combine(project, ".claude", "skills", "infra-core", "SKILL.md");
        Assert.True(File.Exists(Copy(modelling)));
        Assert.True(File.Exists(Copy(portals)));

        // Editing the skill reaches every project that uses it.
        await engine.EditSkillAsync("infra-core", model => model.InstructionsMarkdown = "Updated Infra guidance.", "test");
        for (var i = 0; i < 50 && !(File.ReadAllText(Copy(modelling)).Contains("Updated Infra guidance") &&
                                     File.ReadAllText(Copy(portals)).Contains("Updated Infra guidance")); i++)
            await Task.Delay(100);
        Assert.Contains("Updated Infra guidance", File.ReadAllText(Copy(modelling)));
        Assert.Contains("Updated Infra guidance", File.ReadAllText(Copy(portals)));

        // Removing it from one project leaves the other untouched.
        await Call(rpc, "configure_project", new { path = portals, skills = new[] { "infra-core" }, mode = "remove" });
        Assert.False(File.Exists(Copy(portals)));
        Assert.True(File.Exists(Path.Combine(portals, ".claude", "skills", "storefront-ui", "SKILL.md")));
        Assert.True(File.Exists(Copy(modelling)));
        var projects = await Call(rpc, "inspect_projects", new { });
        var byName = projects["projects"]!.AsArray().ToDictionary(project => project!["name"]!.GetValue<string>(), project => Strings(project!["skills"]));
        Assert.Equal(["infra-core"], byName["ops-runbooks"]);
        Assert.Equal(["storefront-ui"], byName["storefront-portals"]);
    }

    [Fact]
    public async Task CreateProjectRegistersWithDefaultsAndIsIdempotent()
    {
        await using var engine = await LibraryAsync();
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var (rpc, _) = await Initialized(engine);
        var folder = Path.Combine(_projects, "new-portal");
        await Call(rpc, "configure_project", new { path = folder }, expectError: true);

        var created = await Call(rpc, "configure_project", new { path = folder, create_folder = true, sources = new[] { "acme/storefront" } });
        Assert.Equal("created", created["status"]!.GetValue<string>());
        Assert.Equal("new-portal", created["project"]!["name"]!.GetValue<string>());
        Assert.True(created["project"]!["keep_local"]!.GetValue<bool>());
        Assert.Equal(["claude", "gemini", "codex"], Strings(created["project"]!["targets"]));
        Assert.True(File.Exists(Path.Combine(folder, ".claude", "skills", "storefront-ui", "SKILL.md")));

        var again = await Call(rpc, "configure_project", new { path = folder });
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(["storefront-ui"], Strings(again["project"]!["skills"]));
        Assert.Single((await Call(rpc, "inspect_projects", new { }))["projects"]!.AsArray());

        await Call(rpc, "configure_project", new { path = _root }, expectError: true);
    }

    [Fact]
    public async Task InspectFindsInheritedSkillsUmbrellasAndGitBoundaries()
    {
        await using var engine = await LibraryAsync();
        await engine.SetScopeAsync(["storefront-ui"], CanonicalSkillModel.ScopeProject, "test");
        var (rpc, _) = await Initialized(engine);
        var umbrella = Path.Combine(_projects, "Storefront Portals");
        var billing = Path.Combine(umbrella, "billing");
        var inventory = Path.Combine(umbrella, "inventory");
        Directory.CreateDirectory(Path.Combine(billing, ".git", "info"));
        Directory.CreateDirectory(Path.Combine(inventory, ".git", "info"));
        File.WriteAllText(Path.Combine(inventory, "default.project.json"), "{}");

        // Before anything is registered: the portal folder points at its umbrella and the .git boundary.
        var before = await Call(rpc, "inspect_projects", new { path = billing });
        Assert.Empty(before["skills"]!.AsArray());
        Assert.Equal(umbrella, before["umbrella"]!["path"]!.GetValue<string>());
        Assert.Equal(["billing", "inventory"], Strings(before["umbrella"]!["projects"]));
        Assert.Equal(["billing", "inventory"], Strings(before["umbrella"]!["separate_git_repos"]));
        Assert.Contains("ask the user", before["umbrella"]!["advice"]!.GetValue<string>());
        Assert.Equal(billing, before["git_root"]!.GetValue<string>());

        // Registering the umbrella warns about the repositories inside it.
        var created = await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-ui", "infra-core" } });
        Assert.Contains(Strings(created["warnings"]), warning => warning.Contains(".git boundary") && warning.Contains("billing"));

        // A portal inside it inherits the umbrella's skills, metadata only, with a boundary warning.
        var inside = await Call(rpc, "inspect_projects", new { path = billing });
        Assert.DoesNotContain("Secret body text", inside.ToJsonString());
        var skills = inside["skills"]!.AsArray();
        var ui = skills.Single(skill => skill!["slug"]!.GetValue<string>() == "storefront-ui")!;
        Assert.True(ui["inherited"]!.GetValue<bool>());
        Assert.Equal(umbrella, ui["via"]!.GetValue<string>());
        Assert.Equal("project", ui["scope"]!.GetValue<string>());
        Assert.Equal("Storefront navbar layouts", ui["description"]!.GetValue<string>());
        Assert.Equal(["storefront", "ui"], Strings(ui["tags"]));
        var core = skills.Single(skill => skill!["slug"]!.GetValue<string>() == "infra-core")!;
        Assert.True(core["also_global"]!.GetValue<bool>());
        Assert.Contains(Strings(inside["warnings"]), warning => warning.Contains(".git boundary") && warning.Contains("Antigravity IDE"));
        Assert.Contains(Strings(inside["warnings"]), warning => warning.Contains("served from the global folders") && warning.Contains("infra-core"));
        Assert.Contains("ask the user", inside["guidance"]!.GetValue<string>());
        Assert.Contains("infra-core", Strings(inside["global_skills"]));
        Assert.DoesNotContain("storefront-ui", Strings(inside["global_skills"]));

        // The umbrella itself: its own projected files are reported as SkillDial-managed; a hand-made skill is flagged.
        Directory.CreateDirectory(Path.Combine(umbrella, ".claude", "skills", "hand-made"));
        File.WriteAllText(Path.Combine(umbrella, ".claude", "skills", "hand-made", "SKILL.md"), "---\nname: hand-made\n---\nMine.");
        var top = await Call(rpc, "inspect_projects", new { path = umbrella });
        Assert.False(top["projects"]![0]!["inherited"]!.GetValue<bool>());
        var onDisk = top["on_disk"]!.AsArray();
        Assert.Contains(onDisk, item => item!["slug"]!.GetValue<string>() == "storefront-ui" && item["managed_by_skill_dial"]!.GetValue<bool>());
        Assert.Contains(onDisk, item => item!["slug"]!.GetValue<string>() == "hand-made" && !item["managed_by_skill_dial"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GenericContainersAreNeverSuggestedAsUmbrellas()
    {
        await using var engine = await LibraryAsync();
        var (rpc, _) = await Initialized(engine);
        var desktop = Path.Combine(_projects, "Desktop");
        foreach (var name in new[] { "app-one", "app-two" })
            Directory.CreateDirectory(Path.Combine(desktop, name, ".git"));
        var result = await Call(rpc, "inspect_projects", new { path = Path.Combine(desktop, "app-one") });
        Assert.Null(result["umbrella"]);
    }

    [Fact]
    public async Task TwoProjectsInOneRepositoryKeepTheirOwnExcludeBlocks()
    {
        await using var engine = await LibraryAsync();
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var (rpc, _) = await Initialized(engine);
        var repo = Path.Combine(_projects, "monorepo");
        Directory.CreateDirectory(Path.Combine(repo, ".git", "info"));
        Directory.CreateDirectory(Path.Combine(repo, "portal"));
        Directory.CreateDirectory(Path.Combine(repo, "art"));
        await Call(rpc, "configure_project", new { path = Path.Combine(repo, "portal"), skills = new[] { "storefront-ui" } });
        await Call(rpc, "configure_project", new { path = Path.Combine(repo, "art"), skills = new[] { "infra-core" } });
        var exclude = File.ReadAllText(Path.Combine(repo, ".git", "info", "exclude"));
        Assert.Contains("/portal/.claude/skills/storefront-ui/", exclude);
        Assert.Contains("/art/.claude/skills/infra-core/", exclude);

        await Call(rpc, "configure_project", new { path = Path.Combine(repo, "portal"), skills = new[] { "storefront-ui" }, mode = "remove" });
        exclude = File.ReadAllText(Path.Combine(repo, ".git", "info", "exclude"));
        Assert.DoesNotContain("/portal/", exclude);
        Assert.Contains("/art/.claude/skills/infra-core/", exclude);
    }

    [Fact]
    public async Task BootstrapAndMcpInstructionsCarryUmbrellaAndAskRules()
    {
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Contains("`umbrella: true`", bootstrap.InstructionsMarkdown);
        Assert.Contains("`.git` boundary", bootstrap.InstructionsMarkdown);
        Assert.Contains("ask about those specific skills", bootstrap.InstructionsMarkdown);
        Assert.Contains("`list_tags`", bootstrap.InstructionsMarkdown);
        Assert.Contains("mcp__skilldial__inspect_projects", bootstrap.Targets.Claude.AllowedTools);
        Assert.Contains("mcp__skilldial__manage_tags", bootstrap.Targets.Claude.AllowedTools);

        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var (rpc, init) = await Initialized(engine);
        var instructions = init["result"]!["instructions"]!.GetValue<string>();
        // The server instructions stay short and point at the bootstrap skill, which holds the rules.
        Assert.Contains("00-skilldial-bootstrap", instructions);

        var tools = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!["result"]!["tools"]!.AsArray()
            .Select(tool => tool!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("list_tags", tools);
        Assert.Contains("manage_tags", tools);
        Assert.Contains("configure_project", tools);
        Assert.Contains("inspect_projects", tools);
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _projects })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
