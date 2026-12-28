using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>2.1.0: projects that follow tags (live auto-sync) and project folders that were moved, renamed or relocated.</summary>
public sealed class TagFollowAndRelocateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-follow-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-follow-projects-" + Guid.NewGuid().ToString("N"));

    public TagFollowAndRelocateTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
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
        await engine.CreateSkillAsync(Skill("infra-core", "infra"), "test");
        await engine.CreateSkillAsync(Skill("infra-monitoring", "infra"), "test");
        await engine.CreateSkillAsync(Skill("chat-handoff"), "test");
        return engine;
    }

    private string Project(string name)
    {
        var path = Path.Combine(_projects, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Copy(string project, string skill) => Path.Combine(project, ".claude", "skills", skill, "SKILL.md");

    [Fact]
    public async Task AFollowedTagDeliversFutureSkillsAndWithdrawsUntaggedOnes()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Project("portal");

        var status = await workspaces.SetSkillsByPathAsync(project, ["chat-handoff"], "add", null, null, followTags: ["infra"]);
        Assert.Equal(["infra"], status.Tags);
        Assert.Equal(["chat-handoff", "infra-core", "infra-monitoring"], status.Delivered!.Order(StringComparer.Ordinal));
        Assert.Equal(["#infra"], status.DeliveredBy!["infra-core"]);
        Assert.Equal(["chat-handoff"], status.Skills);
        Assert.True(File.Exists(Copy(project, "infra-monitoring")));

        // A skill that gets the tag later arrives on its own.
        await engine.CreateSkillAsync(Skill("infra-networking", "infra"), "test");
        await workspaces.FlushAsync();
        Assert.True(File.Exists(Copy(project, "infra-networking")));

        // Removing the tag from a skill withdraws its project copy; hand-picked skills stay.
        await engine.EditTagsAsync(["infra-core"], [], ["infra"], "test");
        await workspaces.FlushAsync();
        Assert.False(File.Exists(Copy(project, "infra-core")));
        Assert.True(File.Exists(Copy(project, "chat-handoff")));

        // Removing one tag-delivered skill excludes it, and the tag keeps delivering the rest.
        status = await workspaces.SetSkillsByPathAsync(project, ["infra-monitoring"], "remove", null, null);
        Assert.Equal(["infra-monitoring"], status.Exclude);
        Assert.Equal(["infra"], status.Tags);
        Assert.False(File.Exists(Copy(project, "infra-monitoring")));
        Assert.True(File.Exists(Copy(project, "infra-networking")));

        // Adding it back by name lifts the exclusion.
        status = await workspaces.SetSkillsByPathAsync(project, ["infra-monitoring"], "add", null, null);
        Assert.Empty(status.Exclude!);
        Assert.True(File.Exists(Copy(project, "infra-monitoring")));

        // Replace makes the project receive exactly the selection: the tag is unfollowed.
        status = await workspaces.SetSkillsByPathAsync(project, ["chat-handoff"], "replace", null, null);
        Assert.Empty(status.Tags!);
        Assert.False(File.Exists(Copy(project, "infra-networking")));
    }

    [Fact]
    public async Task RenamingATagKeepsItsSubscribersAndDeletingItUnfollows()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Project("portal");
        var id = (await workspaces.SetSkillsByPathAsync(project, [], "add", null, null, followTags: ["infra"])).Id;

        var renamed = await workspaces.ChangeTagAsync("infra", "cloudinfra");
        Assert.Equal(2, renamed.UpdatedSkills);
        Assert.Equal(["portal"], renamed.Projects);
        await workspaces.FlushAsync();
        Assert.Equal(["cloudinfra"], workspaces.Get(id).Tags);
        // The copies never left during the rename.
        Assert.True(File.Exists(Copy(project, "infra-core")));

        Assert.Equal(2, await workspaces.UndoTagChangeAsync(renamed.UndoId!.Value));
        await workspaces.FlushAsync();
        Assert.Equal(["infra"], workspaces.Get(id).Tags);
        Assert.True(File.Exists(Copy(project, "infra-core")));

        var deleted = await workspaces.ChangeTagAsync("infra", null);
        Assert.Equal(["portal"], deleted.Projects);
        await workspaces.FlushAsync();
        Assert.Empty(workspaces.Get(id).Tags!);
        Assert.False(File.Exists(Copy(project, "infra-core")));
    }

    [Fact]
    public async Task AMovedOrRenamedProjectFolderIsFollowed()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Project("portal");
        var id = (await workspaces.SetSkillsByPathAsync(project, ["chat-handoff"], "add", null, null)).Id;
        Assert.NotNull(FolderTracker.Capture(project));

        var renamed = Path.Combine(_projects, "nested", "portal-renamed");
        Directory.CreateDirectory(Path.GetDirectoryName(renamed)!);
        Directory.Move(project, renamed);
        // An inspection cannot adopt a new location or backfill an identity.
        var record = Path.Combine(_root, ".skilldial", "workspaces", id + ".json");
        var before = File.ReadAllBytes(record);
        var modified = File.GetLastWriteTimeUtc(record);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await Call(rpc, "inspect_projects", new { });
        await Call(rpc, "inspect_projects", new { project = id });
        await Call(rpc, "inspect_projects", new { path = renamed });
        Assert.Equal(before, File.ReadAllBytes(record));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(record));
        Assert.Equal(project, workspaces.Read(id).Path);

        var followed = await workspaces.FollowMovedFoldersAsync();

        var status = Assert.Single(followed);
        Assert.Equal(id, status.Id);
        Assert.Equal(Path.GetFullPath(renamed), status.Path, ignoreCase: true);
        Assert.Equal(project, status.MovedFrom, ignoreCase: true);
        Assert.Equal("ok", status.FolderState);
        Assert.True(File.Exists(Copy(renamed, "chat-handoff")));
        Assert.Empty(status.Issues);

        await workspaces.DismissMoveNoticeAsync(id);
        Assert.Null(workspaces.Get(id).MovedFrom);
    }

    [Fact]
    public async Task RelocatingACopiedFolderKeepsItsSkillDialCopies()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Project("portal");
        var id = (await workspaces.SetSkillsByPathAsync(project, ["chat-handoff"], "add", null, null, followTags: ["infra"])).Id;

        // A copy to another place (as to another drive) gets a new file ID: it cannot be followed automatically.
        var copy = Path.Combine(_projects, "portal-copy");
        foreach (var file in Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(copy, Path.GetRelativePath(project, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        Directory.Delete(project, recursive: true);
        Assert.Empty(await workspaces.FollowMovedFoldersAsync());
        Assert.Equal("missing", workspaces.Get(id).FolderState);

        var preview = workspaces.PreviewRelocate(id, copy);
        Assert.True(preview.OwnedFiles > 0);
        Assert.Equal(preview.OwnedFiles, preview.Found);
        Assert.Equal(0, preview.Edited);

        var status = await workspaces.RelocateAsync(id, copy);
        Assert.Equal(Path.GetFullPath(copy), status.Path, ignoreCase: true);
        Assert.Equal(["infra"], status.Tags);
        Assert.Empty(status.Issues);
        Assert.True(File.Exists(Copy(copy, "infra-core")));

        // The old folder must really be gone: relocating a project whose folder still exists is refused.
        var other = Project("other");
        var otherId = (await workspaces.SetSkillsByPathAsync(other, ["chat-handoff"], "add", null, null)).Id;
        await Assert.ThrowsAsync<ArgumentException>(() => workspaces.RelocateAsync(otherId, Project("elsewhere")));
    }

    [Fact]
    public void RecycleBinFoldersAreNeverFollowed()
    {
        Assert.True(FolderTracker.IsInRecycleBin(@"C:\$Recycle.Bin\S-1-5-21-1\$R7JP5RG"));
        Assert.True(FolderTracker.IsInRecycleBin(@"D:\RECYCLER\S-1-5\Dc1"));
        Assert.False(FolderTracker.IsInRecycleBin(@"C:\Users\someone\Projects\portal"));
    }

    [Fact]
    public async Task InspectOnlyModeReportsAMoveWithoutWritingIt()
    {
        var discovery = new ProviderDiscoveryService(_root);
        var project = Project("portal");
        string id;
        await using (var engine = await LibraryAsync())
        {
            using var workspaces = new WorkspaceService(engine, engine.Discovery);
            id = (await workspaces.SetSkillsByPathAsync(project, ["chat-handoff"], "add", null, null)).Id;
        }
        SyncModeFile.Write(discovery, SyncModeFile.Inspect);
        var record = Path.Combine(discovery.SkillDialRoot, "workspaces", id + ".json");
        var before = File.ReadAllText(record);
        var moved = Path.Combine(_projects, "portal-moved");
        Directory.Move(project, moved);

        await using (var engine = new SyncEngine(discovery))
        {
            Assert.True(engine.IsInspectOnly);
            using var workspaces = new WorkspaceService(engine, discovery);
            Assert.Empty(await workspaces.FollowMovedFoldersAsync());
            var status = workspaces.Get(id);
            Assert.Equal("moved", status.FolderState);
            Assert.Equal(Path.GetFullPath(moved), status.MovedTo, ignoreCase: true);
            Assert.Equal(project, status.Path, ignoreCase: true);
        }
        Assert.Equal(before, File.ReadAllText(record));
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
    public async Task ConfigureProjectFollowsTagsByDefaultAndCopiesThemOnceOnRequest()
    {
        await using var engine = await LibraryAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery, workspaces);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");

        var followed = await Call(rpc, "configure_project", new { path = Project("follow"), tags = new[] { "infra" } });
        Assert.Equal("follow", followed["tag_mode"]!.GetValue<string>());
        Assert.Equal("infra", followed["project"]!["followed_tags"]![0]!.GetValue<string>());
        Assert.Equal(2, followed["matched"]!["tag:infra"]!.GetValue<int>());
        Assert.Equal(2, followed["added"]!.AsArray().Count);

        var once = await Call(rpc, "configure_project", new { path = Project("once"), tags = new[] { "infra" }, tag_mode = "once" });
        Assert.Equal("once", once["tag_mode"]!.GetValue<string>());
        Assert.Null(once["project"]!["followed_tags"]);
        Assert.Equal(2, once["project"]!["skills"]!.AsArray().Count);

        // Only the following project receives a skill tagged later.
        await engine.CreateSkillAsync(Skill("infra-networking", "infra"), "test");
        await workspaces.FlushAsync();
        Assert.True(File.Exists(Copy(Path.Combine(_projects, "follow"), "infra-networking")));
        Assert.False(File.Exists(Copy(Path.Combine(_projects, "once"), "infra-networking")));

        var listed = await Call(rpc, "inspect_projects", new { });
        var follow = listed["projects"]!.AsArray().Single(item => item!["name"]!.GetValue<string>() == "follow")!;
        Assert.Equal(3, follow["from_tags"]!.AsObject().Count);

        // A typo is never silently followed; the tool surface stays at 14 tools.
        var error = await Call(rpc, "configure_project", new { path = Project("typo"), tags = new[] { "infrx" } }, expectError: true);
        Assert.Contains("list_tags", error.GetValue<string>());
        Assert.Equal(14, McpToolDefinitions.GetToolsJsonArray().Count);
    }
}
