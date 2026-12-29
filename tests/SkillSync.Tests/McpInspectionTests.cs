using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

public sealed class McpInspectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-inspection-" + Guid.NewGuid().ToString("N"));
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0yYAAAAASUVORK5CYII=";

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments, bool expectError = false)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.True(expectError == (response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null), text);
        return expectError ? JsonValue.Create(text)! : JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task BadgeOnlyEditsCheckHashAndPreserveRevisionAndContent()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var appearance = new SkillAppearanceService(engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, appearance: appearance);
        const string name = "form-check";
        var saved = await Call(rpc, "save_skill", new { name, description = "Review completed forms.", instructions_markdown = "Verify each field.", appearance = new { icon = "book" } });
        Assert.Equal("book", appearance.Get(name)?.Icon);
        var hash = saved["content_hash"]!.GetValue<string>();
        var revision = saved["revision"]!.GetValue<long>();
        await Call(rpc, "save_skill", new { name, expected_hash = new string('0', 64), appearance = new { reset = true } }, true);
        Assert.Equal("book", appearance.Get(name)?.Icon);
        var image = await Call(rpc, "save_skill", new { name, expected_hash = hash, appearance = new { image = Png } });
        Assert.NotNull(appearance.Get(name)?.Image);
        Assert.Equal(hash, image["content_hash"]!.GetValue<string>());
        await Call(rpc, "save_skill", new { name, expected_hash = hash, appearance = new { initials = true } });
        Assert.Null(appearance.Get(name));
        await Call(rpc, "save_skill", new { name, expected_hash = hash, appearance = new { icon = "code" } });
        await Call(rpc, "save_skill", new { name, expected_hash = hash, appearance = new { reset = true } });
        Assert.Null(appearance.Get(name));
        Assert.Equal(revision, engine.GetSkill(name)!.Revision);
        Assert.Null((await Call(rpc, "get_skill", new { name }))["local_modified"]);
    }

    [Fact]
    public async Task InvalidAppearanceIsRejectedBeforeContentChanges()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var rpc = new McpJsonRpcHandler(engine);
        foreach (var appearance in new object[] { new { icon = "unknown" }, new { image = "aGVsbG8=" }, new { reset = false },
            new { icon = "book", initials = true }, new { image = Png, reset = true } })
        {
            await Call(rpc, "save_skill", new { name = "test-badge", description = "Check badges.", instructions_markdown = "Inspect.", appearance }, true);
            Assert.Null(engine.GetSkill("test-badge"));
        }
    }

    [Fact]
    public async Task DiagnosticsGroupDestinationsAndCheckActualTrashOnEveryRead()
    {
        foreach (var path in new[] { "skills", "config/skills", "antigravity/skills" })
            Directory.CreateDirectory(Path.Combine(_root, ".gemini", path));
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var rpc = new McpJsonRpcHandler(engine);
        const string name = "check-data";
        await Call(rpc, "save_skill", new { name, description = "Review data quality.", instructions_markdown = "Check each record." });
        var activity = await Call(rpc, "inspect_diagnostics", new { sections = new[] { "activity" } });
        Assert.Single(activity.AsObject());
        Assert.Contains(activity["activity"]!.AsArray(), row => row?["destinations"]?.AsArray().Count == 3 && row["operation_id"] is not null);
        await engine.DeleteSkillDirectAsync(name);
        var health = await Call(rpc, "inspect_diagnostics", new { });
        Assert.Single(health.AsObject());
        Assert.Equal(1, health["health"]!["trash_count"]!.GetValue<int>());
        var options = new { sections = new[] { "trash", "backups" } };
        var first = await Call(rpc, "inspect_diagnostics", options);
        Assert.NotNull(first["backups"]);
        Assert.True(first["trash"]![0]!["can_restore"]!.GetValue<bool>());
        var folder = Assert.Single(Directory.GetDirectories(engine.Discovery.TrashRoot));
        Directory.Move(folder, Path.Combine(_root, "moved"));
        var missing = (await Call(rpc, "inspect_diagnostics", options))["trash"]![0]!;
        Assert.Equal("missing", missing["state"]!.GetValue<string>());
        Assert.False(missing["can_restore"]!.GetValue<bool>());
        await Call(rpc, "inspect_diagnostics", new { sections = new[] { "trash" }, remove = true }, true);
        Assert.Single((await engine.GetDiagnosticsAsync()).Trash);
    }

    [Fact]
    public async Task SourceChecksReportChangedScriptsAndConcurrentLocalEditsWithoutApplyingAnything()
    {
        var first = new string('a', 40);
        using var github = new WaveOneTests.TwoCommitGitHub { Head = first };
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var importer = new SkillImporterService(engine, new HttpClient(github));
        var rpc = new McpJsonRpcHandler(engine, importer);
        var plan = await importer.PrepareImportAsync(new(Repo: "fixture/repo", Path: "skills/lint/SKILL.md", GitRef: first));
        var saved = await importer.ApplyImportAsync(plan.PlanId, new(plan.Revision, null, []));
        var args = new { name = saved.Name };
        var source = await Call(rpc, "get_skill", args);
        Assert.Equal("fixture/repo", source["import_source"]!.GetValue<string>());
        Assert.Equal("skills/lint/SKILL.md", source["import_path"]!.GetValue<string>());
        Assert.Equal(first, source["import_revision"]!.GetValue<string>());
        Assert.False(source["local_modified"]!.GetValue<bool>());
        async Task<JsonNode> Inspect(object filter) => Assert.Single((await Call(rpc, "inspect_skill_updates", filter))["updates"]!.AsArray())!;
        Assert.Equal("Up to date", (await Inspect(new { }))["status"]!.GetValue<string>());
        github.Head = new string('b', 40);
        var changed = await Inspect(args);
        Assert.Equal("Update available", changed["status"]!.GetValue<string>());
        Assert.Contains(changed["changed_scripts"]!.AsArray(), row => row?["path"]?.GetValue<string>() == "scripts/check.py");
        // A refresh uses a fresh source revision even within the normal ref cache lifetime.
        var local = await engine.EditSkillAsync(saved.Name, item => item.InstructionsMarkdown = "Local rule.", "test");
        var conflict = await Inspect(args);
        Assert.True(conflict["update_available"]!.GetValue<bool>());
        Assert.Equal("Local changes", conflict["status"]!.GetValue<string>());
        Assert.True((await Call(rpc, "get_skill", args))["local_modified"]!.GetValue<bool>());
        github.Offline = true;
        var unavailable = await Inspect(args);
        Assert.Equal("Source unavailable", unavailable["status"]!.GetValue<string>());
        Assert.Null(unavailable["update_available"]);
        Assert.True(unavailable["local_modified"]!.GetValue<bool>());
        await Call(rpc, "inspect_skill_updates", new { name = saved.Name, apply = true }, true);
        Assert.Equal(local.Revision, engine.GetSkill(saved.Name)!.Revision);
        Assert.Equal("Local rule.", engine.GetSkill(saved.Name)!.InstructionsMarkdown.Trim());
    }
}
