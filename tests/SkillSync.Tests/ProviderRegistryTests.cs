using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Core.Providers;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>SkillDial 2.0: one provider registry, retired provider names, and the ledger v2 → v3 migration.</summary>
public sealed class ProviderRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-registry-" + Guid.NewGuid().ToString("N"));

    public ProviderRegistryTests()
    {
        foreach (var folder in new[] { Path.Combine(".claude", "skills"), Path.Combine(".claude", "projects"), Path.Combine(".gemini", "skills"), ".codex" })
            Directory.CreateDirectory(Path.Combine(_root, folder));
    }

    private static CanonicalSkillModel Skill(string name) => new()
    {
        Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Fixture " + name + ".",
        WhenToUse = "Use when testing " + name + ".", InstructionsMarkdown = "Body of " + name + "."
    };

    [Fact]
    public void RegistryListsThreeSkillTargetsAndTwoReaders()
    {
        Assert.Equal(["claude", "gemini", "codex"], ProviderRegistry.SkillTargets.Select(provider => provider.Key));
        Assert.Equal(".agents/skills", Assert.Single(ProviderRegistry.Get(ProviderType.Codex).GlobalRoots).Path);
        Assert.Equal(["claude", "codex"], ProviderRegistry.Find("cursor")!.ReadsSkillsOf);
        Assert.Equal(["claude"], ProviderRegistry.Find("copilot")!.ReadsSkillsOf);
        Assert.False(ProviderRegistry.Find("cursor")!.IsSkillTarget);
        Assert.Null(ProviderRegistry.TargetType("cursor"));
        Assert.Equal(ProviderType.Codex, ProviderRegistry.TargetType("CODEX"));
        Assert.Equal(["claude", "gemini", "codex"], WorkspaceTargets.All);
    }

    [Fact]
    public void RetiredNamesAreNotedWhenMixedAndRefusedAlone()
    {
        var (known, notes) = ProviderRegistry.ResolveRequested(["codex", "windsurf", "Cursor"]);
        Assert.Equal(["codex"], known);
        Assert.Equal(2, notes.Count);
        Assert.Contains(notes, note => note.Contains("windsurf") && note.Contains("2.0"));

        var cursorOnly = Assert.Throws<ArgumentException>(() => ProviderRegistry.ResolveRequested(["cursor"]));
        Assert.Contains("claude", cursorOnly.Message);
        Assert.Contains("codex", cursorOnly.Message);
        var removedOnly = Assert.Throws<ArgumentException>(() => ProviderRegistry.ResolveRequested(["cline", "roocode"]));
        Assert.Contains("2.0", removedOnly.Message);
        Assert.Throws<ArgumentException>(() => ProviderRegistry.ResolveRequested(["notepad"]));

        // A stored project that only had retired targets falls back to the defaults instead of writing nothing.
        Assert.Equal(WorkspaceTargets.Defaults, WorkspaceTargets.Normalize(["cursor", "windsurf"]));
        Assert.Equal(["claude"], WorkspaceTargets.Normalize(["claude", "cline"]));
    }

    [Fact]
    public async Task McpRefusesCallsThatNameOnlyRetiredProvidersAndNotesMixedOnes()
    {
        var discovery = new ProviderDiscoveryService(_root);
        await using var engine = new SyncEngine(discovery);
        await engine.CreateSkillAsync(Skill("probe"), "test");
        var rpc = new McpJsonRpcHandler(engine, discovery: discovery);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");

        async Task<JsonNode> Delivery(object providers) => JsonNode.Parse((await rpc.ProcessMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "set_skill_delivery", arguments = new { names = new[] { "probe" }, providers } }
        })))!)!["result"]!;

        var cursorOnly = await Delivery(new { cursor = true });
        Assert.True(cursorOnly["isError"]!.GetValue<bool>());
        var message = cursorOnly["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("claude", message);
        Assert.Contains("codex", message);

        var windsurfOnly = await Delivery(new { windsurf = true });
        Assert.True(windsurfOnly["isError"]!.GetValue<bool>());
        Assert.Contains("2.0", windsurfOnly["content"]![0]!["text"]!.GetValue<string>());
        Assert.True(engine.GetSkill("probe")!.Targets.Codex.Enabled);

        var mixed = await Delivery(new { codex = false, cline = true });
        Assert.False(mixed["isError"]?.GetValue<bool>() ?? false);
        Assert.Contains("cline", mixed["content"]![0]!["text"]!.GetValue<string>());
        Assert.False(engine.GetSkill("probe")!.Targets.Codex.Enabled);
    }

    [Fact]
    public async Task LedgerV3MovesUntouchedRetiredCopiesToTrashAndKeepsEditedOnes()
    {
        var discovery = new ProviderDiscoveryService(_root);
        string agentsCopy;
        await using (var first = new SyncEngine(discovery))
        {
            await first.CreateSkillAsync(Skill("untouched"), "test");
            await first.CreateSkillAsync(Skill("edited"), "test");
            await first.CreateSkillAsync(Skill("with-metadata"), "test");
            agentsCopy = await File.ReadAllTextAsync(discovery.GetSkillPrimaryFilePath(ProviderType.Codex, "untouched"));
        }

        // What SkillDial 1.x left behind: a ~/.codex/skills mirror and a Cursor rule, both owned by the ledger.
        var codexCopy = Path.Combine(_root, ".codex", "skills", "untouched", "SKILL.md");
        var cursorRule = Path.Combine(_root, ".cursor", "rules", "edited.mdc");
        Directory.CreateDirectory(Path.GetDirectoryName(codexCopy)!);
        Directory.CreateDirectory(Path.GetDirectoryName(cursorRule)!);
        await File.WriteAllTextAsync(codexCopy, agentsCopy);
        // A copy whose SKILL.md is untouched but which also holds a file SkillDial never wrote (Codex UI metadata).
        var metadataCopy = Path.Combine(_root, ".codex", "skills", "with-metadata", "SKILL.md");
        var metadataText = await File.ReadAllTextAsync(discovery.GetSkillPrimaryFilePath(ProviderType.Codex, "with-metadata"));
        var metadataYaml = Path.Combine(_root, ".codex", "skills", "with-metadata", "agents", "openai.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(metadataYaml)!);
        await File.WriteAllTextAsync(metadataCopy, metadataText);
        await File.WriteAllTextAsync(metadataYaml, "interface:\n  display_name: Mine\n");
        await File.WriteAllTextAsync(cursorRule, "---\ndescription: written by 1.x\n---\nBody of edited.\n");
        var ledger = JsonSerializer.Deserialize<SyncLedger>(await File.ReadAllTextAsync(discovery.LedgerFilePath))!;
        ledger.Version = 2;
        ledger.Skills["untouched"].Targets[codexCopy] = new TargetFileLedger
        {
            Path = codexCopy, Provider = "codex", Owned = true, State = "synced", LastWrittenRawHash = ContentHasher.ComputeFileRevisionHash(agentsCopy)
        };
        ledger.Skills["with-metadata"].Targets[metadataCopy] = new TargetFileLedger
        {
            Path = metadataCopy, Provider = "codex", Owned = true, State = "synced", LastWrittenRawHash = ContentHasher.ComputeFileRevisionHash(metadataText)
        };
        ledger.Skills["edited"].Targets[cursorRule] = new TargetFileLedger
        {
            Path = cursorRule, Provider = "cursor", Owned = true, State = "synced",
            LastWrittenRawHash = ContentHasher.ComputeFileRevisionHash(await File.ReadAllTextAsync(cursorRule))
        };
        await File.WriteAllTextAsync(discovery.LedgerFilePath, JsonSerializer.Serialize(ledger));
        await File.AppendAllTextAsync(cursorRule, "My own Cursor tweak.\n");

        await using var engine = new SyncEngine(discovery);
        await engine.SynchronizeAllAsync();

        Assert.False(Directory.Exists(Path.GetDirectoryName(codexCopy)));
        var trashed = Assert.Single(Directory.GetFiles(discovery.TrashRoot, "SKILL.md", SearchOption.AllDirectories),
            path => path.Contains("retired-providers-") && path.Contains(Path.Combine(".codex", "skills", "untouched")));
        Assert.Single(Directory.GetFiles(discovery.TrashRoot, "SKILL.md", SearchOption.AllDirectories),
            path => path.Contains("retired-providers-") && path.Contains(Path.Combine(".codex", "skills", "with-metadata")));
        Assert.Equal(agentsCopy, await File.ReadAllTextAsync(trashed));
        Assert.Contains("My own Cursor tweak.", await File.ReadAllTextAsync(cursorRule));

        var report = Assert.IsType<RetiredCopiesReport>(engine.RetiredCopies);
        Assert.Equal([Path.GetDirectoryName(codexCopy)!, Path.GetDirectoryName(metadataCopy)!], report.Moved.Order());
        Assert.Equal([Path.GetDirectoryName(metadataCopy)!], report.LeftFiles);
        Assert.False(File.Exists(metadataCopy));
        Assert.Equal("interface:\n  display_name: Mine\n", await File.ReadAllTextAsync(metadataYaml));
        Assert.Equal([cursorRule], report.Kept);
        var migrated = JsonSerializer.Deserialize<SyncLedger>(await File.ReadAllTextAsync(discovery.LedgerFilePath))!;
        Assert.Equal(SyncEngine.CurrentLedgerVersion, migrated.Version);
        Assert.DoesNotContain(migrated.Skills.Values.SelectMany(entry => entry.Targets.Keys), path => path == codexCopy || path == cursorRule);
        Assert.True(File.Exists(discovery.GetSkillPrimaryFilePath(ProviderType.Codex, "untouched")));
    }

    [Fact]
    public async Task ProjectsWithdrawUntouchedCopiesInRetiredFoldersOnce()
    {
        var discovery = new ProviderDiscoveryService(_root);
        await using var engine = new SyncEngine(discovery);
        await engine.CreateSkillAsync(Skill("site-rules"), "test");
        await engine.SetScopeAsync(["site-rules"], CanonicalSkillModel.ScopeProject, "test");
        using var workspaces = new WorkspaceService(engine, discovery);
        var project = Path.Combine(_root, "projects", "site");
        Directory.CreateDirectory(project);
        var registered = await workspaces.RegisterAsync(project, null);
        await workspaces.UpdateAsync(registered.Id, ["site-rules"], ["claude"], null);

        // A record written by SkillDial 1.x: a Cursor target and two Cursor rules it owns, one edited since.
        var untouched = Path.Combine(project, ".cursor", "rules", "site-rules.mdc");
        var edited = Path.Combine(project, ".github", "skills", "site-rules", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(untouched)!);
        Directory.CreateDirectory(Path.GetDirectoryName(edited)!);
        await File.WriteAllTextAsync(untouched, "rule from 1.x\n");
        await File.WriteAllTextAsync(edited, "skill from 1.x\n");
        var file = Path.Combine(workspaces.Root, registered.Id + ".json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        json["targets"] = new JsonArray("claude", "cursor", "copilot");
        json["owned"]![".cursor/rules/site-rules.mdc"] = ContentHasher.ComputeRawFileHash("rule from 1.x\n");
        json["owned"]![".github/skills/site-rules/SKILL.md"] = ContentHasher.ComputeRawFileHash("skill from 1.x\n");
        await File.WriteAllTextAsync(file, json.ToJsonString());
        await File.AppendAllTextAsync(edited, "my edit\n");

        Assert.Equal(1, await workspaces.RetireRemovedTargetsAsync());
        Assert.False(File.Exists(untouched));
        Assert.Contains("my edit", await File.ReadAllTextAsync(edited));
        var record = workspaces.Read(registered.Id);
        Assert.Equal(["claude"], record.Targets);
        Assert.DoesNotContain(record.Owned.Keys, WorkspaceTargets.IsRetiredPath);
        Assert.True(File.Exists(Path.Combine(project, ".claude", "skills", "site-rules", "SKILL.md")));
        Assert.Equal(0, await workspaces.RetireRemovedTargetsAsync());
    }

    [Fact]
    public async Task UmbrellaProjectsWithdrawRetiredCopiesInEachChild()
    {
        var discovery = new ProviderDiscoveryService(_root);
        await using var engine = new SyncEngine(discovery);
        await engine.CreateSkillAsync(Skill("portal-rules"), "test");
        await engine.SetScopeAsync(["portal-rules"], CanonicalSkillModel.ScopeProject, "test");
        using var workspaces = new WorkspaceService(engine, discovery);
        var umbrella = Path.Combine(_root, "projects", "portals");
        Directory.CreateDirectory(Path.Combine(umbrella, "billing"));
        var registered = await workspaces.RegisterAsync(umbrella, null);
        await workspaces.UpdateAsync(registered.Id, ["portal-rules"], ["claude", "codex", "gemini"], null, umbrella: true);

        var rule = Path.Combine(umbrella, "billing", ".cursor", "rules", "portal-rules.mdc");
        Directory.CreateDirectory(Path.GetDirectoryName(rule)!);
        await File.WriteAllTextAsync(rule, "rule from 1.x\n");
        var file = Path.Combine(workspaces.Root, registered.Id + ".json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        json["targets"] = new JsonArray("claude", "codex", "gemini", "cursor");
        json["owned"]!["billing/.cursor/rules/portal-rules.mdc"] = ContentHasher.ComputeRawFileHash("rule from 1.x\n");
        await File.WriteAllTextAsync(file, json.ToJsonString());

        Assert.Equal(1, await workspaces.RetireRemovedTargetsAsync());
        Assert.False(File.Exists(rule));
        Assert.DoesNotContain(workspaces.Read(registered.Id).Owned.Keys, WorkspaceTargets.IsRetiredPath);
        Assert.True(File.Exists(Path.Combine(umbrella, "billing", ".claude", "skills", "portal-rules", "SKILL.md")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
