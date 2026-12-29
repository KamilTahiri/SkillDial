using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>2.2.0: one project, several folders. Linked directories share the selection and keep their own folder state.</summary>
public sealed class LinkedDirectoryTests : IDisposable
{
    private static readonly TimeSpan NoDeadlock = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-linked-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-linked-projects-" + Guid.NewGuid().ToString("N"));

    public LinkedDirectoryTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(_projects);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _root, _projects })
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static CanonicalSkillModel Skill(string name, params string[] tags) => new CanonicalSkillModel
    {
        Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Use for " + name + ".", InstructionsMarkdown = "Body.", Tags = [.. tags]
    }.ProjectOnly();

    private async Task<SyncEngine> LibraryAsync()
    {
        var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("backend-core", "backend"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff"), "test");
        await engine.CreateSkillAsync(Skill("infra-core"), "test");
        return engine;
    }

    private string Folder(params string[] parts)
    {
        var path = Path.Combine([_projects, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Copy(string folder, string skill) => Path.Combine(folder, ".claude", "skills", skill, "SKILL.md");

    private string RecordFile(string id) => Path.Combine(_root, ".skilldial", "workspaces", id + ".json");

    /// <summary>A project "Clientwork" on one folder with a hand-picked skill and a followed tag.</summary>
    private static async Task<WorkspaceStatus> PrimaryAsync(WorkspaceService workspaces, string path)
    {
        var status = await workspaces.SetSkillsByPathAsync(path, ["chat-handoff"], "add", null, null, followTags: ["backend"]);
        return await workspaces.UpdateAsync(status.Id, null, null, "Clientwork");
    }

    [Fact]
    public async Task AnAddedDirectoryMirrorsTheProjectAndFollowsEveryChange()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var first = Folder("Clientwork");
        var second = Folder("Projects", "Portals");
        var primary = await PrimaryAsync(workspaces, first);

        var linked = await workspaces.AddDirectoryAsync(primary.Id, second);
        Assert.Equal(primary.Id, linked.Follows);
        Assert.Equal("Clientwork", linked.Name);
        Assert.Equal(["backend"], linked.Tags);
        Assert.True(File.Exists(Copy(second, "chat-handoff")));
        Assert.True(File.Exists(Copy(second, "backend-core")));
        Assert.Null(workspaces.Get(primary.Id).Follows);
        Assert.Equal([primary.Id, linked.Id], workspaces.DirectoryIds(linked.Id));

        // A change through the linked folder's path changes the whole project, inside one gate pass (no deadlock).
        var changed = await workspaces.SetSkillsByPathAsync(second, ["infra-core"], "add", null, null).WaitAsync(NoDeadlock);
        Assert.Equal(linked.Id, changed.Id);
        Assert.Contains("infra-core", workspaces.Get(primary.Id).Skills);
        Assert.True(File.Exists(Copy(first, "infra-core")));
        Assert.True(File.Exists(Copy(second, "infra-core")));

        // Removing a skill on the primary withdraws it from both folders; a skill tagged later reaches both.
        await workspaces.UpdateAsync(primary.Id, ["chat-handoff"], null, null).WaitAsync(NoDeadlock);
        Assert.False(File.Exists(Copy(second, "infra-core")));
        await engine.CreateSkillAsync(Skill("backend-audio", "backend"), "test");
        await workspaces.FlushAsync().WaitAsync(NoDeadlock);
        Assert.True(File.Exists(Copy(first, "backend-audio")));
        Assert.True(File.Exists(Copy(second, "backend-audio")));

        // Renaming the project renames every directory; umbrella mode stays per folder.
        await workspaces.UpdateAsync(linked.Id, null, null, "Portals", umbrella: true).WaitAsync(NoDeadlock);
        Assert.Equal("Portals", workspaces.Get(primary.Id).Name);
        Assert.False(workspaces.Get(primary.Id).Umbrella);
        Assert.True(workspaces.Get(linked.Id).Umbrella);
        Assert.Equal(primary.Id, (await workspaces.SyncProjectAsync(primary.Id).WaitAsync(NoDeadlock)).Id);
    }

    [Fact]
    public async Task RemovingThePrimaryPromotesTheOldestDirectoryAndKeepsTheName()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var first = Folder("Clientwork");
        var second = Folder("Portals");
        var third = Folder("Mods");
        var primary = await PrimaryAsync(workspaces, first);
        var older = await workspaces.AddDirectoryAsync(primary.Id, second);
        var newer = await workspaces.AddDirectoryAsync(primary.Id, third);

        await workspaces.RemoveAsync(primary.Id, removeFiles: true).WaitAsync(NoDeadlock);
        Assert.False(File.Exists(Copy(first, "chat-handoff")));
        Assert.False(File.Exists(RecordFile(primary.Id)));
        var promoted = workspaces.Get(older.Id);
        Assert.Null(promoted.Follows);
        Assert.Equal("Clientwork", promoted.Name);
        Assert.Equal(["backend"], promoted.Tags);
        Assert.Equal(older.Id, workspaces.Get(newer.Id).Follows);
        Assert.True(File.Exists(Copy(second, "chat-handoff")));
        Assert.True(File.Exists(Copy(third, "backend-core")));

        // The project still changes as one.
        await workspaces.UpdateAsync(newer.Id, ["infra-core"], null, null).WaitAsync(NoDeadlock);
        Assert.True(File.Exists(Copy(second, "infra-core")));
        Assert.False(File.Exists(Copy(third, "chat-handoff")));
    }

    [Fact]
    public async Task RemoveDirectoryCleansOnlyThatFolderAndRemoveProjectCleansAll()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var first = Folder("Clientwork");
        var second = Folder("Portals");
        Directory.CreateDirectory(Path.Combine(first, ".git"));
        Directory.CreateDirectory(Path.Combine(second, ".git"));
        var primary = await PrimaryAsync(workspaces, first);
        var linked = await workspaces.AddDirectoryAsync(primary.Id, second);
        var firstExclude = Path.Combine(first, ".git", "info", "exclude");
        var secondExclude = Path.Combine(second, ".git", "info", "exclude");
        Assert.Contains(GitExclude.Begin, File.ReadAllText(secondExclude));

        await workspaces.RemoveAsync(linked.Id, removeFiles: true).WaitAsync(NoDeadlock);
        Assert.False(File.Exists(Copy(second, "chat-handoff")));
        Assert.DoesNotContain(GitExclude.Begin, File.ReadAllText(secondExclude));
        Assert.True(File.Exists(Copy(first, "chat-handoff")));
        Assert.Contains(GitExclude.Begin, File.ReadAllText(firstExclude));
        Assert.Single(workspaces.List());

        var again = await workspaces.AddDirectoryAsync(primary.Id, second);
        await workspaces.RemoveAsync(again.Id, removeFiles: true, wholeProject: true).WaitAsync(NoDeadlock);
        Assert.Empty(workspaces.List());
        Assert.False(File.Exists(Copy(first, "chat-handoff")));
        Assert.False(File.Exists(Copy(second, "chat-handoff")));
        Assert.DoesNotContain(GitExclude.Begin, File.ReadAllText(firstExclude));
    }

    [Fact]
    public async Task AProjectIsNamedOnceWhateverItsDirectories()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var primary = await PrimaryAsync(workspaces, Folder("Clientwork"));
        await workspaces.AddDirectoryAsync(primary.Id, Folder("Portals"));

        Assert.Equal(["Clientwork"], workspaces.ProjectNamesBySkill()["chat-handoff"]);
        var summaries = workspaces.WithProjects(engine.ListSkillSummaries());
        foreach (var name in new[] { "chat-handoff", "backend-core" })
        {
            var summary = Assert.Single(summaries, item => item.Name == name);
            Assert.Equal(["Clientwork"], summary.ProjectTargets!["claude"]);
        }
        Assert.Single(workspaces.SubscribersOf("backend"));
        Assert.Equal(primary.Id, workspaces.FindByNameOrId("Clientwork")!.Id);
        var renamed = await workspaces.ChangeTagAsync("backend", "portals");
        Assert.Equal(["Clientwork"], renamed.Projects);
        Assert.All(workspaces.List(), status => Assert.Equal(["portals"], status.Tags));
    }

    [Fact]
    public async Task AFolderInsideAnUmbrellaOfTheSameProjectIsRefused()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var umbrella = Folder("Clientwork");
        var child = Folder("Clientwork", "billing");
        var outside = Folder("Portals");
        var primary = await workspaces.UpdateAsync((await PrimaryAsync(workspaces, umbrella)).Id, null, null, null, umbrella: true);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => workspaces.AddDirectoryAsync(primary.Id, child));
        Assert.Contains("umbrella directory of this project", error.Message);
        Assert.Single(workspaces.List());

        // Turning umbrella mode on where a linked directory sits directly inside is refused too, and changes nothing.
        await workspaces.UpdateAsync(primary.Id, null, null, null, umbrella: false);
        var linked = await workspaces.AddDirectoryAsync(primary.Id, child);
        await Assert.ThrowsAsync<ArgumentException>(() => workspaces.UpdateAsync(primary.Id, null, null, null, umbrella: true));
        Assert.False(workspaces.Get(primary.Id).Umbrella);

        // Mixed umbrella and single folders are fine when they do not overlap.
        var mixed = await workspaces.AddDirectoryAsync(primary.Id, outside, umbrella: true);
        Assert.True(mixed.Umbrella);
        Assert.Equal(3, workspaces.DirectoryIds(linked.Id).Count);
    }

    [Fact]
    public async Task DetachAndJoinMoveAFolderBetweenProjects()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var first = Folder("Clientwork");
        var second = Folder("Portals");
        var primary = await PrimaryAsync(workspaces, first);
        var linked = await workspaces.AddDirectoryAsync(primary.Id, second);

        var detached = await workspaces.DetachAsync(linked.Id);
        Assert.Null(detached.Follows);
        Assert.Equal("Portals", detached.Name);
        Assert.Equal(["backend"], detached.Tags);
        await workspaces.UpdateAsync(primary.Id, ["infra-core"], null, null);
        Assert.False(File.Exists(Copy(second, "infra-core")));
        Assert.True(File.Exists(Copy(second, "chat-handoff")));

        // An existing standalone project joins and takes the project's selection.
        var joined = await workspaces.AddDirectoryAsync(primary.Id, second);
        Assert.Equal(linked.Id, joined.Id);
        Assert.Equal(primary.Id, joined.Follows);
        Assert.Equal("Clientwork", joined.Name);
        Assert.True(File.Exists(Copy(second, "infra-core")));
        Assert.False(File.Exists(Copy(second, "chat-handoff")));

        // Detaching the primary promotes the other directory, which keeps the project's name.
        var alone = await workspaces.DetachAsync(primary.Id);
        Assert.Equal("Clientwork", alone.Name);
        Assert.Null(workspaces.Get(joined.Id).Follows);
        Assert.Equal("Clientwork", workspaces.Get(joined.Id).Name);
        await Assert.ThrowsAsync<ArgumentException>(() => workspaces.DetachAsync(joined.Id));
    }

    [Fact]
    public async Task RepairFinishesAnInterruptedPromotionAndFixesDriftedCopies()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var first = Folder("Clientwork");
        var second = Folder("Portals");
        var third = Folder("Mods");
        var primary = await PrimaryAsync(workspaces, first);
        var older = await workspaces.AddDirectoryAsync(primary.Id, second);
        var newer = await workspaces.AddDirectoryAsync(primary.Id, third);

        // A crash after the primary's record was deleted: the links point nowhere, yet the copied selection still delivers.
        File.Delete(RecordFile(primary.Id));
        Assert.Null(workspaces.Get(older.Id).Follows);
        await workspaces.SyncAsync(older.Id);
        Assert.True(File.Exists(Copy(second, "chat-handoff")));

        // A copy that drifted (an older build edited it) is rewritten from the primary.
        var stale = JsonNode.Parse(File.ReadAllText(RecordFile(newer.Id)))!;
        stale["skills"] = new JsonArray();
        File.WriteAllText(RecordFile(newer.Id), stale.ToJsonString());

        // Two links repointed, one drifted copy rewritten and projected.
        Assert.Equal(3, await workspaces.RepairGroupsAsync().WaitAsync(NoDeadlock));
        Assert.Null(workspaces.Get(older.Id).Follows);
        Assert.Equal("Clientwork", workspaces.Get(older.Id).Name);
        Assert.Equal(older.Id, workspaces.Get(newer.Id).Follows);
        Assert.Equal(["chat-handoff"], workspaces.Get(newer.Id).Skills);
        Assert.True(File.Exists(Copy(third, "chat-handoff")));
        Assert.Equal(0, await workspaces.RepairGroupsAsync());
    }

    [Fact]
    public async Task InspectOnlyModeNeverLinksDetachesRemovesOrRepairs()
    {
        var discovery = new ProviderDiscoveryService(_root);
        var first = Folder("Clientwork");
        var second = Folder("Portals");
        var third = Folder("Mods");
        string primaryId, linkedId;
        await using (var engine = await LibraryAsync())
        {
            using var workspaces = new WorkspaceService(engine, engine.Discovery);
            primaryId = (await PrimaryAsync(workspaces, first)).Id;
            linkedId = (await workspaces.AddDirectoryAsync(primaryId, second)).Id;
        }
        File.Delete(RecordFile(primaryId));
        var before = File.ReadAllText(RecordFile(linkedId));
        SyncModeFile.Write(discovery, SyncModeFile.Inspect);

        await using (var engine = new SyncEngine(discovery))
        {
            Assert.True(engine.IsInspectOnly);
            using var workspaces = new WorkspaceService(engine, discovery);
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => workspaces.AddDirectoryAsync(linkedId, third));
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => workspaces.DetachAsync(linkedId));
            await Assert.ThrowsAsync<ReadOnlyModeException>(() => workspaces.RemoveAsync(linkedId, true));
            Assert.Equal(0, await workspaces.RepairGroupsAsync());
        }
        Assert.Equal(before, File.ReadAllText(RecordFile(linkedId)));
        Assert.True(File.Exists(Copy(second, "chat-handoff")));
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments, bool expectError = false)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.True(expectError == (response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null), text);
        return expectError ? JsonValue.Create(text)! : JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task ConfigureProjectJoinsAFolderAndInspectProjectsListsItsDirectories()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var first = Folder("Clientwork");
        var second = Path.Combine(_projects, "Portals");
        await PrimaryAsync(workspaces, first);

        var joined = await Call(rpc, "configure_project", new { path = second, join_project = "Clientwork", create_folder = true, umbrella = true });
        Assert.Equal("joined", joined["status"]!.GetValue<string>());
        Assert.Equal(2, joined["project"]!["directories"]!.AsArray().Count);
        Assert.True(joined["project"]!["umbrella"]!.GetValue<bool>());

        // Skills named for the linked folder change the whole project.
        var added = await Call(rpc, "configure_project", new { path = second, skills = new[] { "infra-core" } });
        Assert.Contains("infra-core", added["added"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.True(File.Exists(Copy(first, "infra-core")));

        var listed = await Call(rpc, "inspect_projects", new { });
        var project = Assert.Single(listed["projects"]!.AsArray())!;
        Assert.Equal("Clientwork", project["name"]!.GetValue<string>());
        var directories = project["directories"]!.AsArray();
        Assert.Equal(2, directories.Count);
        Assert.True(directories[0]!["primary"]!.GetValue<bool>());
        Assert.True(directories[1]!["umbrella"]!.GetValue<bool>());

        var error = await Call(rpc, "configure_project", new { path = Folder("Other"), join_project = "Nope" }, expectError: true);
        Assert.Contains("inspect_projects", error.GetValue<string>());
        Assert.Equal(16, McpToolDefinitions.GetToolsJsonArray().Count);
    }
}
