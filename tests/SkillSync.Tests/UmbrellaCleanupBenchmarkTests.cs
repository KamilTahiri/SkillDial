using System.Diagnostics;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Watchers;
using Xunit;
using Xunit.Abstractions;

namespace SkillSync.Tests;

/// <summary>
/// The 2.0 upgrade withdraws 1.x copies for retired tools from project folders. On an umbrella that owns thousands of
/// files this must touch only the retired copies, not rebuild every subfolder.
/// </summary>
public sealed class UmbrellaCleanupBenchmarkTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-umbrella-bench-" + Guid.NewGuid().ToString("N"));

    private static CanonicalSkillModel Skill(string name) => new()
    {
        Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Fixture " + name + ".",
        WhenToUse = "Use when testing " + name + ".", InstructionsMarkdown = "Body of " + name + "."
    };

    private async Task<(WorkspaceService Workspaces, SyncEngine Engine, string Umbrella, string Id, List<string> Rules)> UmbrellaAsync(int skills, int children, int retiredChildren)
    {
        foreach (var folder in new[] { Path.Combine(".claude", "skills"), Path.Combine(".gemini", "skills"), ".codex" })
            Directory.CreateDirectory(Path.Combine(_root, folder));
        var discovery = new ProviderDiscoveryService(_root);
        var engine = new SyncEngine(discovery);
        var names = Enumerable.Range(0, skills).Select(index => $"skill-{index:00}").ToArray();
        foreach (var name in names) await engine.CreateSkillAsync(Skill(name), "test");
        await engine.SetScopeAsync(names, CanonicalSkillModel.ScopeProject, "test");
        var workspaces = new WorkspaceService(engine, discovery);
        var umbrella = Path.Combine(_root, "projects", "portals");
        for (var child = 0; child < children; child++) Directory.CreateDirectory(Path.Combine(umbrella, $"child-{child:00}"));
        var registered = await workspaces.RegisterAsync(umbrella, null);
        await workspaces.UpdateAsync(registered.Id, names, ["claude", "codex", "gemini"], null, umbrella: true);

        var file = Path.Combine(workspaces.Root, registered.Id + ".json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        var rules = new List<string>();
        for (var child = 0; child < retiredChildren; child++)
        {
            foreach (var name in names)
            {
                var relative = $"child-{child:00}/.cursor/rules/{name}.mdc";
                var path = Path.Combine(umbrella, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "rule from 1.x\n");
                json["owned"]![relative] = ContentHasher.ComputeRawFileHash("rule from 1.x\n");
                rules.Add(path);
            }
        }
        json["targets"] = new JsonArray("claude", "codex", "gemini", "cursor");
        await File.WriteAllTextAsync(file, json.ToJsonString());
        return (workspaces, engine, umbrella, registered.Id, rules);
    }

    [Fact]
    public async Task RetiredCleanupLeavesCurrentCopiesUntouched()
    {
        var (workspaces, engine, umbrella, id, rules) = await UmbrellaAsync(skills: 3, children: 4, retiredChildren: 2);
        await using var _ = engine;
        using var __ = workspaces;
        var current = workspaces.Read(id).Owned.Keys.Where(key => !WorkspaceTargets.IsRetiredPath(key))
            .Select(key => Path.Combine(umbrella, key.Replace('/', Path.DirectorySeparatorChar))).ToArray();
        var stamps = current.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        await Task.Delay(50);

        Assert.Equal(1, await workspaces.RetireRemovedTargetsAsync());

        Assert.All(rules, rule => Assert.False(File.Exists(rule)));
        Assert.All(rules, rule => Assert.False(Directory.Exists(Path.GetDirectoryName(rule))));
        Assert.All(current, path => Assert.Equal(stamps[path], File.GetLastWriteTimeUtc(path)));
        var record = workspaces.Read(id);
        Assert.DoesNotContain(record.Owned.Keys, WorkspaceTargets.IsRetiredPath);
        Assert.Equal(current.Length, record.Owned.Count);
        Assert.Equal(["claude", "codex", "gemini"], record.Targets);
        Assert.Empty(workspaces.Get(id).Issues);
        Assert.Equal(0, await workspaces.RetireRemovedTargetsAsync());
    }

    /// <summary>Opt-in timing on a ~4,000-file umbrella: set SKILLDIAL_BENCH=1.</summary>
    [Fact]
    public async Task RetiredCleanupOnLargeUmbrellaIsFast()
    {
        if (Environment.GetEnvironmentVariable("SKILLDIAL_BENCH") != "1") return;
        var setup = Stopwatch.StartNew();
        var (workspaces, engine, _, id, rules) = await UmbrellaAsync(skills: 34, children: 40, retiredChildren: 10);
        await using var _engine = engine;
        using var _workspaces = workspaces;
        output.WriteLine($"setup: {workspaces.Read(id).Owned.Count} owned files ({rules.Count} retired) in {setup.Elapsed.TotalSeconds:0.0}s");

        var cleanup = Stopwatch.StartNew();
        Assert.Equal(1, await workspaces.RetireRemovedTargetsAsync());
        output.WriteLine($"cleanup: {cleanup.Elapsed.TotalSeconds:0.00}s");
        Assert.All(rules, rule => Assert.False(File.Exists(rule)));

        var resync = Stopwatch.StartNew();
        await workspaces.SyncAsync(id, null);
        output.WriteLine($"full resync with nothing to change: {resync.Elapsed.TotalSeconds:0.00}s");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
