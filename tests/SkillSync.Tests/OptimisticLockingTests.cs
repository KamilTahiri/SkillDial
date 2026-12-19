using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>save_skill's expected_hash lock (required for updates since 2.0), and writes that stay whole when several agents edit at once.</summary>
public sealed class OptimisticLockingTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-lock-" + Guid.NewGuid().ToString("N"));
    private SyncEngine _engine = null!;
    private McpJsonRpcHandler _rpc = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        _engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await _engine.SynchronizeAllAsync();
        _rpc = new McpJsonRpcHandler(_engine, null, _engine.Discovery);
        await _rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var created = await Ok("save_skill", new
        {
            name = "shared-notes", description = "Shared team notes. Use when editing the team handbook.", instructions_markdown = "Original body."
        });
        Assert.Matches("^[0-9a-f]{16}$", created["content_hash"]!.GetValue<string>());
    }

    private string CanonicalFile => Path.Combine(_engine.Discovery.SkillDialRoot, "skills", "shared-notes", "SKILL.md");
    private string ProviderFile => Path.Combine(_root, ".gemini", "skills", "shared-notes", "SKILL.md");

    private async Task<string> Hash() => (await Ok("get_skill", new { name = "shared-notes" }))["content_hash"]!.GetValue<string>();

    [Fact]
    public async Task MatchingHashUpdatesAndReturnsTheNextHash()
    {
        var hash = await Hash();
        Assert.Equal(hash, await Hash()); // stable while nothing changes

        var updated = await Ok("save_skill", new { name = "shared-notes", instructions_markdown = "Agent A body.", expected_hash = hash });
        var next = updated["content_hash"]!.GetValue<string>();
        Assert.NotEqual(hash, next);
        Assert.Equal(next, await Hash());
        Assert.Contains("Agent A body.", File.ReadAllText(CanonicalFile));

        // The full semantic hash is accepted too, and chaining the returned hash keeps working.
        var full = ContentHasher.ComputeSemanticHash(_engine.GetSkill("shared-notes")!);
        Assert.StartsWith(next, full);
        await Ok("save_skill", new { name = "shared-notes", instructions_markdown = "Agent A second body.", expected_hash = full.ToUpperInvariant() });
    }

    [Fact]
    public async Task StaleHashIsRejectedAndNothingIsWritten()
    {
        var stale = await Hash();
        await Ok("save_skill", new { name = "shared-notes", instructions_markdown = "Agent B body.", expected_hash = stale });
        var before = File.ReadAllText(CanonicalFile);
        var revision = _engine.GetSkill("shared-notes")!.Revision;

        var (isError, text) = await Call("save_skill", new { name = "shared-notes", instructions_markdown = "Agent A body.", expected_hash = stale });
        Assert.True(isError, text);
        Assert.Contains("Conflict", text);
        Assert.Contains("get_skill", text);
        Assert.Contains(await Hash(), text); // tells the agent which hash is current
        Assert.Equal(before, File.ReadAllText(CanonicalFile));
        Assert.Equal(revision, _engine.GetSkill("shared-notes")!.Revision);
        Assert.Contains("Agent B body.", File.ReadAllText(ProviderFile));
        Assert.DoesNotContain("Agent A body.", File.ReadAllText(ProviderFile));
    }

    [Fact]
    public async Task AnEditMadeDirectlyOnDiskAlsoInvalidatesTheHash()
    {
        var stale = await Hash();
        // Another tool rewrites the canonical file without going through MCP.
        File.WriteAllText(CanonicalFile, File.ReadAllText(CanonicalFile).Replace("Original body.", "Edited in an editor."));

        var (isError, text) = await Call("save_skill", new { name = "shared-notes", description = "New description for the notes skill.", expected_hash = stale });
        Assert.True(isError, text);
        Assert.Contains("Edited in an editor.", File.ReadAllText(CanonicalFile));
    }

    [Fact]
    public async Task SavingAnExistingSkillWithoutHashWritesNothing()
    {
        var before = File.ReadAllText(CanonicalFile);
        var (isError, text) = await Call("save_skill", new { name = "shared-notes", description = "A different skill under the same name.", instructions_markdown = "Agent C body." });
        Assert.True(isError, text);
        Assert.Contains("already exists", text);
        Assert.Contains("expected_hash", text);
        Assert.Equal(before, File.ReadAllText(CanonicalFile));

        var updated = await Ok("save_skill", new { name = "shared-notes", instructions_markdown = "Agent C body.", expected_hash = await Hash() });
        Assert.Equal("updated", updated["status"]!.GetValue<string>());
        Assert.Contains("Agent C body.", File.ReadAllText(CanonicalFile));
        Assert.Contains("Shared team notes.", File.ReadAllText(CanonicalFile)); // omitted fields keep their values
    }

    [Fact]
    public async Task NewSkillsNeedDescriptionAndBodyAndCompanionPathsAreChecked()
    {
        var (isError, text) = await Call("save_skill", new { name = "half-made", instructions_markdown = "Body." });
        Assert.True(isError, text);
        Assert.Contains("description", text);
        (isError, text) = await Call("save_skill", new { name = "bad-files", description = "Bad files fixture skill.", instructions_markdown = "Body.", files = new Dictionary<string, string> { ["../escape.txt"] = "x" } });
        Assert.True(isError, text);
        Assert.Null(_engine.GetSkill("bad-files"));

        var created = await Ok("save_skill", new { name = "with-files", description = "Fixture skill with files.", instructions_markdown = "Body.", files = new Dictionary<string, string> { ["scripts/run.py"] = "print(1)", ["references/a.md"] = "A" } });
        Assert.Equal("created", created["status"]!.GetValue<string>());
        var hash = created["content_hash"]!.GetValue<string>();
        await Ok("save_skill", new { name = "with-files", expected_hash = hash, files = new Dictionary<string, string?> { ["scripts/run.py"] = null, ["references/a.md"] = "B" } });
        var files = _engine.GetSkill("with-files")!.SupportingFiles;
        Assert.False(files.ContainsKey("scripts/run.py"));
        Assert.Equal("B", files["references/a.md"]);
    }

    [Fact]
    public async Task MalformedHashIsRejectedBySchemaAndTheToolsTeachTheLock()
    {
        var (isError, text) = await Call("save_skill", new { name = "shared-notes", instructions_markdown = "x", expected_hash = "abc" });
        Assert.True(isError, text);
        Assert.Contains("Original body.", File.ReadAllText(CanonicalFile));

        var tools = McpToolDefinitions.GetToolsJsonArray();
        var update = tools.Single(tool => tool!["name"]!.GetValue<string>() == "save_skill")!;
        Assert.Contains("expected_hash", update["description"]!.GetValue<string>());
        Assert.NotNull(update["inputSchema"]!["properties"]!["expected_hash"]);
        Assert.DoesNotContain("expected_hash", update["inputSchema"]!["required"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task TwoAgentsWithTheSameHashCannotBothWin()
    {
        var hash = await Hash();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(agent =>
            Task.Run(() => Call("save_skill", new { name = "shared-notes", instructions_markdown = $"Agent {agent} body.", expected_hash = hash }))));

        Assert.Single(attempts, attempt => !attempt.IsError);
        Assert.All(attempts.Where(attempt => attempt.IsError), attempt => Assert.Contains("Conflict", attempt.Text));
        var winner = JsonNode.Parse(attempts.Single(attempt => !attempt.IsError).Text)!["content_hash"]!.GetValue<string>();
        Assert.Equal(winner, await Hash());
        AssertWholeSkill(_engine.GetSkill("shared-notes")!.InstructionsMarkdown);
    }

    [Fact]
    public async Task ConcurrentUnlockedEditsLeaveEveryFileWhole()
    {
        var bodies = Enumerable.Range(0, 20).Select(agent => $"Agent {agent} body.\n\n" + new string((char)('a' + agent), 20_000)).ToArray();
        // Unlocked edits (the desktop editor, the file watcher) still race: every file must stay whole.
        await Task.WhenAll(bodies.Select(body =>
            Task.Run(() => _engine.EditSkillAsync("shared-notes", model => model.InstructionsMarkdown = body, "test"))));

        var final = _engine.ParseCanonicalText("shared-notes", File.ReadAllText(CanonicalFile)).InstructionsMarkdown;
        Assert.Contains(final, bodies);
        Assert.Contains(final, File.ReadAllText(ProviderFile));
        Assert.Equal(final, _engine.GetSkill("shared-notes")!.InstructionsMarkdown);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.skillsync-tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ParallelAtomicWritesToOnePathNeverTearTheFile()
    {
        var target = Path.Combine(_root, "race", "SKILL.md");
        var payloads = Enumerable.Range(0, 40).Select(writer => $"writer {writer}\n" + new string((char)('A' + writer % 26), 64_000)).ToArray();
        await Task.WhenAll(payloads.Select(payload => Task.Run(() => AtomicFileWriter.WriteTextAtomicallyAsync(target, payload))));

        Assert.Contains(File.ReadAllText(target, Encoding.UTF8), payloads);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(target)!));
    }

    private static void AssertWholeSkill(string body) =>
        Assert.Matches("^Agent [0-5] body\\.$", body);

    private async Task<JsonNode> Ok(string tool, object arguments)
    {
        var (isError, text) = await Call(tool, arguments);
        Assert.False(isError, text);
        return JsonNode.Parse(text)!;
    }

    private async Task<(bool IsError, string Text)> Call(string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await _rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        return (response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null, text);
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
