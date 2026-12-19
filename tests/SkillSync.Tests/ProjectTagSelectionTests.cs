using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.9.0: attach and detach project skills by tags and sources over MCP, and the tag hygiene rules taught to AI clients.</summary>
public sealed class ProjectTagSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-tagsel-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-tagsel-projects-" + Guid.NewGuid().ToString("N"));

    public ProjectTagSelectionTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(_projects);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _root, _projects })
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static CanonicalSkillModel Skill(string name, string[] tags, string? importSource = null)
    {
        var model = new CanonicalSkillModel
        {
            Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Use for " + name + ".", InstructionsMarkdown = "Body.", Tags = [.. tags]
        };
        if (importSource is not null)
        {
            model.Passthrough["import_source"] = importSource;
            model.Passthrough["import_path"] = "skills/" + name + "/SKILL.md";
        }
        return model;
    }

    private async Task<SyncEngine> LibraryAsync()
    {
        var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("infra-core", ["infra", "ops"], "acme/infra"), "test");
        await engine.CreateSkillAsync(Skill("infra-monitoring", ["infra"], "acme/infra"), "test");
        await engine.CreateSkillAsync(Skill("metrics-tools", ["ops"], "other/metrics"), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui", ["storefront"], "acme/storefront"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff", []), "test");
        await engine.CreateSkillAsync(Skill("portal-feel", ["backend"]), "test");
        return engine;
    }

    private static async Task<McpJsonRpcHandler> Initialized(SyncEngine engine)
    {
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        return rpc;
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments, bool expectError = false)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.True(expectError == (response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null), text);
        return expectError ? JsonValue.Create(text)! : JsonNode.Parse(text)!;
    }

    private static string[] Strings(JsonNode? node) => node!.AsArray().Select(item => item!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task SetProjectSkillsAttachesAndDetachesWholeTagsAndSources()
    {
        await using var engine = await LibraryAsync();
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var rpc = await Initialized(engine);
        var project = Path.Combine(_projects, "portal");
        Directory.CreateDirectory(project);

        // One call, two tags: every skill carrying either tag.
        var first = await Call(rpc, "configure_project", new { path = project, tags = new[] { "infra", "storefront" } });
        Assert.Equal(["infra-core", "infra-monitoring", "storefront-ui"], Strings(first["project"]!["skills"]));
        Assert.Equal(2, first["matched"]!["tag:infra"]!.GetValue<int>());
        Assert.Equal(1, first["matched"]!["tag:storefront"]!.GetValue<int>());
        Assert.Equal(["infra-core", "infra-monitoring", "storefront-ui"], Strings(first["added"]));
        Assert.Empty(first["removed"]!.AsArray());
        Assert.True(File.Exists(Path.Combine(project, ".claude", "skills", "infra-monitoring", "SKILL.md")));

        // Detach by tag: only that tag's skills leave, files included.
        var removed = await Call(rpc, "configure_project", new { path = project, tags = new[] { "infra" }, mode = "remove" });
        Assert.Equal(["storefront-ui"], Strings(removed["project"]!["skills"]));
        Assert.Equal(["infra-core", "infra-monitoring"], Strings(removed["removed"]));
        Assert.False(File.Exists(Path.Combine(project, ".claude", "skills", "infra-monitoring", "SKILL.md")));

        // Sources work the same way; untagged skills in the project are reported passively.
        var personal = await Call(rpc, "configure_project", new { path = project, sources = new[] { "personal" } });
        Assert.Equal(["chat-handoff", "portal-feel", "storefront-ui"], Strings(personal["project"]!["skills"]));
        Assert.Equal(["chat-handoff"], Strings(personal["untagged_in_project"]));

        // Tags plus sources keep only skills matching both.
        var narrow = await Call(rpc, "configure_project", new { path = project, tags = new[] { "ops" }, sources = new[] { "acme/infra" }, mode = "replace" });
        Assert.Equal(["infra-core"], Strings(narrow["project"]!["skills"]));
        Assert.Equal(["infra-core"], Strings(narrow["selected"]));
        Assert.Null(narrow["untagged_in_project"]);

        // 2.0 dropped the single tag/source spellings: the schema rejects them instead of guessing.
        await Call(rpc, "configure_project", new { path = project, tag = "ops" }, expectError: true);
        var plural = await Call(rpc, "configure_project", new { path = project, tags = new[] { "ops" } });
        Assert.Equal(["infra-core", "metrics-tools"], Strings(plural["project"]!["skills"]));

        // A typo never silently does nothing.
        var error = await Call(rpc, "configure_project", new { path = project, tags = new[] { "infrx" } }, expectError: true);
        Assert.Contains("list_tags", error.GetValue<string>());
    }

    [Fact]
    public async Task ScopeAndCreateProjectAcceptTagAndSourceLists()
    {
        await using var engine = await LibraryAsync();
        var rpc = await Initialized(engine);

        var scope = await Call(rpc, "set_skill_delivery", new { scope = "project", sources = new[] { "acme/infra", "acme/storefront" } });
        Assert.Equal(["infra-core", "infra-monitoring", "storefront-ui"], Strings(scope["scope"]!["changed"]));

        var created = await Call(rpc, "configure_project", new { path = Path.Combine(_projects, "art"), create_folder = true, tags = new[] { "ops", "backend" } });
        Assert.Equal(["infra-core", "metrics-tools", "portal-feel"], Strings(created["project"]!["skills"]));
    }

    [Fact]
    public void ToolSchemasAndInstructionsTeachTagHygiene()
    {
        var tools = McpToolDefinitions.GetToolsJsonArray();
        JsonNode Tool(string name) => tools.Single(tool => tool!["name"]!.GetValue<string>() == name)!;
        foreach (var name in new[] { "configure_project", "set_skill_delivery" })
        {
            var properties = Tool(name)["inputSchema"]!["properties"]!;
            Assert.Equal("array", properties["tags"]!["type"]!.GetValue<string>());
            Assert.Equal("array", properties["sources"]!["type"]!.GetValue<string>());
            Assert.Null(properties["tag"]);
            Assert.Null(properties["source"]);
        }
        Assert.Equal(["add", "remove", "replace"], Tool("configure_project")["inputSchema"]!["properties"]!["mode"]!["enum"]!.AsArray().Select(node => node!.GetValue<string>()));

        var tags = Tool("save_skill")["inputSchema"]!["properties"]!["tags"]!["description"]!.GetValue<string>();
        Assert.Contains("1-3 existing lowercase tags", tags);
        Assert.Contains("list_tags", tags);
        Assert.Contains("Omit on minor edits", tags);
        Assert.Contains("Check it before tagging", Tool("list_tags")["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task InitializeInstructionsAndBootstrapCarryTheTaggingRules()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery);
        var init = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}"""))!)!;
        var instructions = init["result"]!["instructions"]!.GetValue<string>();
        Assert.Contains("00-skilldial-bootstrap", instructions);

        var bootstrap = BootstrapManager.CreateBootstrapSkillModel().InstructionsMarkdown;
        Assert.Contains("## Tags", bootstrap);
        Assert.Contains("Reuse existing tags", bootstrap);
        Assert.Contains("1-3 short lowercase tags", bootstrap);
        Assert.Contains("leave tags alone on minor edits", bootstrap);
        Assert.Contains("Never interrupt unrelated work about tags", bootstrap);
        Assert.DoesNotContain("CONTINUOUS SKILL LEARNING", bootstrap);
    }

    [Fact]
    public void ImportResultsFlagUntaggedSkills()
    {
        Assert.Null(McpJsonRpcHandler.UntaggedImportHint([Skill("tagged", ["infra"])]));
        var hint = McpJsonRpcHandler.UntaggedImportHint([Skill("tagged", ["infra"]), Skill("bare", [])]);
        Assert.NotNull(hint);
        Assert.Equal(["bare"], hint.Value.Skills);
        Assert.Contains("manage_tags", hint.Value.Hint);
        Assert.Contains("list_tags", hint.Value.Hint);
    }
}
