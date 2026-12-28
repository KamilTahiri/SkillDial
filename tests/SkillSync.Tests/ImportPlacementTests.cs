using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>import_skill takes scope, projects and tags in one call, projects imply Project-only, and the rules taught to AI clients.</summary>
public sealed class ImportPlacementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-importplace-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-importplace-projects-" + Guid.NewGuid().ToString("N"));

    public ImportPlacementTests()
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

    private const string Markdown = """
        ---
        name: storefront-navbar
        description: Use when building a Storefront navbar.
        ---

        # Storefront navbar

        Build HUDs with ScreenGui.
        """;

    private const string Sha = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string Source = "acme/skills/storefront-navbar";

    /// <summary>A public GitHub repository acme/skills holding one script-free skill.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };
            if (path == "/repos/acme/skills") return Task.FromResult(Ok(new StringContent("""{"stargazers_count":12}""")));
            if (path.StartsWith("/repos/acme/skills/commits/", StringComparison.Ordinal))
                return Task.FromResult(Ok(new StringContent(JsonSerializer.Serialize(new { sha = Sha }))));
            if (uri.Host == "raw.githubusercontent.com" && path == $"/acme/skills/{Sha}/storefront-navbar/SKILL.md")
                return Task.FromResult(Ok(new StringContent(Markdown)));
            if (uri.Host == "codeload.github.com" && path == $"/acme/skills/tar.gz/{Sha}")
            {
                using var output = new MemoryStream();
                using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"skills-{Sha}/storefront-navbar/SKILL.md") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(Markdown)) });
                return Task.FromResult(Ok(new ByteArrayContent(output.ToArray())));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private async Task<(SyncEngine Engine, McpJsonRpcHandler Rpc)> SetupAsync()
    {
        var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(new CanonicalSkillModel
        {
            Name = "storefront-ui", Title = "Storefront UI", Description = "Use for Storefront UI.", InstructionsMarkdown = "Body.", Tags = ["storefront"]
        }, "test");
        var rpc = new McpJsonRpcHandler(engine, new SkillImporterService(engine, new HttpClient(new FakeGitHub())), engine.Discovery);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        return (engine, rpc);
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

    private string GlobalCopy(string slug) => Path.Combine(_root, ".gemini", "skills", slug, "SKILL.md");

    [Fact]
    public async Task ProjectsWithoutScopeImportProjectOnlyAttachedAndTaggedInOneCall()
    {
        var (engine, rpc) = await SetupAsync();
        await using var _ = engine;
        var portal = Path.Combine(_projects, "billing");
        Directory.CreateDirectory(portal);
        await Call(rpc, "configure_project", new { path = portal, name = "Billing Portal" });

        var result = await Call(rpc, "import_skill", new
        {
            source = Source, providers = new[] { "claude", "gemini" }, projects = new[] { "billing portal" }, tags = new[] { "storefront", "UI" }
        });

        Assert.Equal("project", result["scope"]!.GetValue<string>());
        Assert.Equal("projects", result["scope_source"]!.GetValue<string>());
        Assert.Equal("Billing Portal", result["attached_projects"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(["storefront", "ui"], Strings(result["applied_tags"]));
        Assert.Equal(["ui"], Strings(result["new_tags"]));
        Assert.NotNull(result["global_budget"]!["state"]);
        Assert.False(result["global_budget"]!["near_or_over_threshold"]!.GetValue<bool>());
        Assert.Null(result["untagged"]);
        Assert.Empty(result["synced_to"]!.AsArray());

        var saved = engine.GetSkill("storefront-navbar")!;
        Assert.Equal(CanonicalSkillModel.ScopeProject, saved.Scope);
        Assert.True(File.Exists(Path.Combine(portal, ".claude", "skills", "storefront-navbar", "SKILL.md")));
        // Project-only from the first write: the tools' global folders never receive it.
        Assert.False(File.Exists(GlobalCopy("storefront-navbar")));
        // The tags are SkillDial metadata, not upstream content: the update inbox still sees an unmodified import.
        Assert.Equal(SkillImporterService.ContentFingerprint(saved), saved.Passthrough["import_content_hash"]?.ToString());
    }

    [Fact]
    public async Task CallsWithoutPlacementStayGlobal()
    {
        var (engine, rpc) = await SetupAsync();
        await using var _ = engine;
        var result = await Call(rpc, "import_skill", new { repo = "acme/skills", path = "storefront-navbar/SKILL.md", revision = Sha, providers = new[] { "gemini" } });

        Assert.Equal("storefront-navbar", result["skills"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(Sha, result["revision"]!.GetValue<string>());
        Assert.Equal("global", result["scope"]!.GetValue<string>());
        Assert.Equal("default", result["scope_source"]!.GetValue<string>());
        Assert.Empty(result["attached_projects"]!.AsArray());
        Assert.Contains("Global", result["placement_note"]!.GetValue<string>());
        Assert.Equal(["storefront-navbar"], Strings(result["untagged"]));
        Assert.Contains("ask the user only before inventing", result["tag_hint"]!.GetValue<string>());
        Assert.Equal(CanonicalSkillModel.ScopeGlobal, engine.GetSkill("storefront-navbar")!.Scope);
        Assert.True(File.Exists(GlobalCopy("storefront-navbar")));

        // The positional request used by the desktop UI and REST API keeps compiling and means "no placement".
        var legacy = new SkillImportApplyRequest("rev", null, []);
        Assert.Null(legacy.Scope);
        Assert.Null(legacy.Tags);
    }

    [Fact]
    public async Task ProjectsMatchByIdOrPathAndExplicitScopeWins()
    {
        var (engine, rpc) = await SetupAsync();
        await using var _ = engine;
        var registered = Path.Combine(_projects, "registered");
        var fresh = Path.Combine(_projects, "fresh");
        Directory.CreateDirectory(registered);
        Directory.CreateDirectory(fresh);
        var created = await Call(rpc, "configure_project", new { path = registered });
        var id = created["project"]!["id"]!.GetValue<string>();

        var result = await Call(rpc, "import_skill", new { source = Source, scope = "global", projects = new[] { id, fresh }, providers = Array.Empty<string>() });

        Assert.Equal("global", result["scope"]!.GetValue<string>());
        Assert.Equal("argument", result["scope_source"]!.GetValue<string>());
        Assert.Equal(2, result["attached_projects"]!.AsArray().Count);
        // Global but synced to no tool (no providers chosen): the projects still need their own copies.
        Assert.Contains("own copies", result["placement_note"]!.GetValue<string>());
        // An unregistered folder given by path is registered on attach, like configure_project.
        var listed = (await Call(rpc, "inspect_projects", new { }))["projects"]!.AsArray().Select(project => project!["path"]!.GetValue<string>());
        Assert.Contains(listed, path => string.Equals(path, fresh, StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(fresh, ".claude", "skills", "storefront-navbar", "SKILL.md")));
    }

    [Fact]
    public async Task InvalidPlacementFailsBeforeAnythingIsImported()
    {
        var (engine, rpc) = await SetupAsync();
        await using var _ = engine;
        var portal = Path.Combine(_projects, "portal");
        Directory.CreateDirectory(portal);

        var unknown = await Call(rpc, "import_skill", new { source = Source, projects = new[] { "no-such-project" } }, expectError: true);
        Assert.Contains("inspect_projects", unknown.GetValue<string>());
        var off = await Call(rpc, "import_skill", new { source = Source, scope = "off", projects = new[] { portal } }, expectError: true);
        Assert.Contains("off", off.GetValue<string>());
        var relative = await Call(rpc, "import_skill", new { source = Source, projects = new[] { "C:portal" } }, expectError: true);
        Assert.Contains("inspect_projects", relative.GetValue<string>());
        var offFirst = await Call(rpc, "import_skill", new { source = Source, scope = "off", projects = new[] { "no-such-project" } }, expectError: true);
        Assert.Contains("'off'", offFirst.GetValue<string>());
        await Call(rpc, "import_skill", new { source = Source, tags = new[] { "skilldial" } }, expectError: true);
        await Call(rpc, "import_skill", new { source = Source, scope = "everywhere" }, expectError: true);
        await Call(rpc, "import_skill", new { repo = "acme/skills" }, expectError: true);
        Assert.Null(engine.GetSkill("storefront-navbar"));

        // A valid call after the rejected ones imports normally.
        var ok = await Call(rpc, "import_skill", new { source = Source, scope = "project" });
        Assert.Equal("project", ok["scope"]!.GetValue<string>());
        Assert.Contains("configure_project", ok["placement_note"]!.GetValue<string>());
    }

    [Fact]
    public void ImportSchemaIsOneToolWithPlacement()
    {
        var tools = McpToolDefinitions.GetToolsJsonArray();
        var tool = tools.Single(tool => tool!["name"]!.GetValue<string>() == "import_skill")!;
        var properties = tool["inputSchema"]!["properties"]!;
        Assert.Equal(["global", "off", "project"], Strings(properties["scope"]!["enum"]));
        Assert.Equal("array", properties["projects"]!["type"]!.GetValue<string>());
        Assert.Equal("array", properties["tags"]!["type"]!.GetValue<string>());
        Assert.NotNull(properties["revision"]);
        Assert.Contains("Project-only", tool["description"]!.GetValue<string>());
        Assert.Contains("revision", tool["description"]!.GetValue<string>());
        Assert.DoesNotContain(tools, item => item!["name"]!.GetValue<string>() is "prepare_skill_import" or "apply_skill_import" or "import_community_skill");
    }

    [Fact]
    public void BootstrapRequiresApprovalBeforeProjectChanges()
    {
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        var text = bootstrap.InstructionsMarkdown;
        Assert.Equal("3.0.0", bootstrap.Version);
        Assert.Contains("`inspect_projects`", text);
        Assert.Contains("`list_tags`", text);
        Assert.DoesNotContain("Do this without asking", text);
        Assert.Contains("Require explicit confirmation before linking or changing projects", text);
        Assert.Contains("join_project", text);
        Assert.Contains("include_files: true", text);
        Assert.Contains("umbrella: false", text);
        Assert.Contains("Global import", text);
        Assert.Contains("`global_budget`", text);
        Assert.Contains("`confirm_scripts: true`", text);
    }
}
