using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.10.0: umbrella + subfolder project merging, project discovery from any folder.</summary>
public sealed class ReleaseTenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-v110-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-v110-projects-" + Guid.NewGuid().ToString("N"));

    public ReleaseTenTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(_projects);
    }

    private static async Task CreateAsync(SyncEngine engine, string name) => await engine.CreateSkillAsync(new CanonicalSkillModel
    {
        Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = name + " notes. Use when working on " + name + ".",
        InstructionsMarkdown = "Body of " + name + "."
    }, "test");

    [Fact]
    public async Task AnUmbrellaAndAProjectInOneOfItsSubfoldersMergeTheirSkillsAndExcludeBlocks()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        foreach (var name in new[] { "storefront-ui", "portal-design", "payroll-lore" }) await CreateAsync(engine, name);
        await TestSkillScopes.AllProjectOnlyAsync(engine);
        var umbrella = Path.Combine(_projects, "Clientwork");
        var payroll = Path.Combine(umbrella, "Payrollportal");
        var other = Path.Combine(umbrella, "Billing");
        Directory.CreateDirectory(Path.Combine(payroll, ".git", "info"));
        Directory.CreateDirectory(Path.Combine(other, ".git", "info"));
        // A block an older umbrella wrote without its tag: cleared on the next sync because no project owns Billing.
        var otherExclude = Path.Combine(other, ".git", "info", "exclude");
        File.WriteAllText(otherExclude, GitExclude.Begin + "\n/.claude/skills/stale/\n" + GitExclude.End + "\n");

        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-ui", "portal-design" }, umbrella = true });
        var child = await Call(rpc, "configure_project", new { path = payroll, skills = new[] { "payroll-lore", "portal-design" } });
        Assert.True(child["project"]!["issues"]!.AsArray().Count == 0, child["project"]!["issues"]!.ToJsonString());
        Assert.Equal("umbrella", child["project"]!["shared_with"]![0]!["relation"]!.GetValue<string>());

        string Skill(string folder, string slug) => Path.Combine(folder, ".claude", "skills", slug, "SKILL.md");
        foreach (var slug in new[] { "storefront-ui", "portal-design", "payroll-lore" }) Assert.True(File.Exists(Skill(payroll, slug)), slug);
        Assert.True(File.Exists(Skill(other, "storefront-ui")));
        Assert.False(File.Exists(Skill(other, "payroll-lore")));

        // Both blocks live side by side in the child's exclude file; neither erases the other.
        var umbrellaRecord = workspaces.FindByPath(umbrella)!;
        await workspaces.SyncAsync(umbrellaRecord.Id);
        await workspaces.SyncAsync(workspaces.FindByPath(payroll)!.Id);
        var exclude = File.ReadAllText(Path.Combine(payroll, ".git", "info", "exclude"));
        Assert.Contains(GitExclude.Begin + " [umbrella Clientwork]", exclude);
        Assert.Contains("\n" + GitExclude.Begin + "\n", "\n" + exclude);
        Assert.Contains("/.claude/skills/storefront-ui/", exclude);
        Assert.Contains("/.claude/skills/payroll-lore/", exclude);
        Assert.Empty(workspaces.Get(umbrellaRecord.Id).Issues);
        Assert.Empty(workspaces.FindByPath(payroll)!.Issues);
        var cleaned = File.ReadAllText(otherExclude);
        Assert.DoesNotContain("stale", cleaned);
        Assert.Contains("[umbrella Clientwork]", cleaned);

        // Removing the shared skill from the child keeps the umbrella's copy.
        await Call(rpc, "configure_project", new { path = payroll, skills = new[] { "portal-design" }, mode = "remove" });
        Assert.True(File.Exists(Skill(payroll, "portal-design")));
        Assert.Empty(workspaces.FindByPath(payroll)!.Issues);
        // Removing a skill from the umbrella keeps the child's own skills.
        await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "storefront-ui" }, mode = "remove" });
        Assert.False(File.Exists(Skill(payroll, "storefront-ui")));
        Assert.False(File.Exists(Skill(other, "storefront-ui")));
        Assert.True(File.Exists(Skill(payroll, "payroll-lore")));
        // The child takes portal-design back while the umbrella still delivers it, then the umbrella drops it: the child keeps it.
        await Call(rpc, "configure_project", new { path = payroll, skills = new[] { "portal-design" } });
        await Call(rpc, "configure_project", new { path = umbrella, skills = new[] { "portal-design" }, mode = "remove" });
        Assert.True(File.Exists(Skill(payroll, "portal-design")));
        Assert.False(File.Exists(Skill(other, "portal-design")));
        Assert.Empty(workspaces.Get(umbrellaRecord.Id).Issues);
        Assert.Empty(workspaces.FindByPath(payroll)!.Issues);
        exclude = File.ReadAllText(Path.Combine(payroll, ".git", "info", "exclude"));
        Assert.Contains("/.claude/skills/portal-design/", exclude);
        Assert.Contains("/.claude/skills/payroll-lore/", exclude);
        Assert.DoesNotContain("storefront-ui", exclude);

        // An edit made in the project is still protected.
        File.WriteAllText(Skill(payroll, "payroll-lore"), "edited by hand");
        await Call(rpc, "configure_project", new { path = payroll, skills = new[] { "payroll-lore" }, mode = "remove" });
        Assert.Equal("edited by hand", File.ReadAllText(Skill(payroll, "payroll-lore")));
    }

    [Fact]
    public async Task ProjectSkillsCanBeInspectedFromOutsideTheProjectFolder()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await CreateAsync(engine, "payroll-lore");
        var umbrella = Path.Combine(_projects, "Clientwork");
        var payroll = Path.Combine(umbrella, "Payrollportal");
        Directory.CreateDirectory(payroll);
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        await Call(rpc, "configure_project", new { path = payroll, skills = new[] { "payroll-lore" } });

        // Started in a parent folder: the project below is listed with its skills.
        var parent = await Call(rpc, "inspect_projects", new { path = umbrella });
        Assert.Empty(parent["projects"]!.AsArray());
        var below = Assert.Single(parent["projects_below"]!.AsArray())!;
        Assert.Equal("Payrollportal", below["name"]!.GetValue<string>());
        Assert.Contains("payroll-lore", Strings(below["skills"]));
        Assert.Contains("get_skill", parent["guidance"]!.GetValue<string>());

        // Started somewhere unrelated: the project can be named instead of a path.
        foreach (var arguments in new object[] { new { project = "payrollportal" }, new { path = "Payrollportal" } })
        {
            var named = await Call(rpc, "inspect_projects", arguments);
            Assert.Equal(payroll, named["path"]!.GetValue<string>());
            Assert.Equal("payroll-lore", named["skills"]![0]!["slug"]!.GetValue<string>());
        }
        // The user folder itself is fine to inspect and gets no umbrella hints.
        var home = await Call(rpc, "inspect_projects", new { path = _root });
        Assert.Null(home["umbrella"]);

        var listed = await Call(rpc, "inspect_projects", new { });
        Assert.Equal("Payrollportal", listed["projects"]![0]!["name"]!.GetValue<string>());

        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Contains("Working outside a project folder", bootstrap.InstructionsMarkdown);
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
