using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>3.1.2: new umbrella subfolders fill first and alone, renamed folders stay gone, and nothing is missed while closed.</summary>
public sealed class UmbrellaSyncTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-v312-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-v312-projects-" + Guid.NewGuid().ToString("N"));
    private readonly string _umbrella;
    private SyncEngine _engine = null!;
    private WorkspaceService _workspaces = null!;

    public UmbrellaSyncTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        _umbrella = Path.Combine(_projects, "client-projects");
    }

    public async Task InitializeAsync()
    {
        _engine = new SyncEngine(new ProviderDiscoveryService(_root));
        foreach (var name in new[] { "api-design", "release-checklist" })
        {
            await _engine.CreateSkillAsync(new CanonicalSkillModel
            {
                Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = "Example rules. Use when working on an API.",
                InstructionsMarkdown = "Body.", SupportingFiles = new() { ["references/a.md"] = "A.", ["references/b.md"] = "B." }
            }.ProjectOnly(), "test");
        }
        _workspaces = new WorkspaceService(_engine, _engine.Discovery);
    }

    public async Task DisposeAsync()
    {
        _workspaces.Dispose();
        await _engine.DisposeAsync();
        foreach (var folder in new[] { _root, _projects })
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private string Child(string name) => Path.Combine(_umbrella, name);

    private static string Skill(string folder, string name = "api-design", string file = "SKILL.md") =>
        Path.Combine(folder, ".claude", "skills", name, file);

    private static int FileCount(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count(path => !path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}")) : 0;

    private async Task<WorkspaceStatus> ConfigureAsync(params string[] children)
    {
        foreach (var child in children) Directory.CreateDirectory(Child(child));
        return await _workspaces.SetSkillsByPathAsync(_umbrella, ["api-design", "release-checklist"], null, ["claude", "codex"], true, default, true);
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (var waited = 0; waited < 15000 && !done(); waited += 50) await Task.Delay(50);
        Assert.True(done(), what);
    }

    [Fact]
    public async Task ANewSubfolderGetsOnlyItsOwnCopiesWithTheSkillFilesFirst()
    {
        await ConfigureAsync("billing-api", "inventory-api");
        var perFolder = FileCount(Child("billing-api"));
        File.Delete(Skill(Child("billing-api")));
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMilliseconds(200);
        var touched = new List<string>();
        _workspaces.BeforeFile = file => { lock (touched) touched.Add(file); };

        Directory.CreateDirectory(Child("web-portal"));
        await Until(() => FileCount(Child("web-portal")) == perFolder, "the new subfolder was not filled");
        await Task.Delay(400);

        lock (touched)
        {
            Assert.Equal(perFolder, touched.Count);
            Assert.All(touched, file => Assert.StartsWith("web-portal/", file));
            var lastSkillFile = touched.FindLastIndex(file => file.EndsWith("/SKILL.md"));
            var firstOther = touched.FindIndex(file => !file.EndsWith("/SKILL.md"));
            Assert.True(lastSkillFile < firstOther, "SKILL.md files must be written before supporting files");
        }
        // A targeted pass: the other folders were not rewritten.
        Assert.False(File.Exists(Skill(Child("billing-api"))));
        Assert.Equal(perFolder * 3, _workspaces.List().Single().FileCount);
    }

    [Fact]
    public async Task ASubfolderRenamedDuringAPassStaysGoneAndItsNewNameIsFilled()
    {
        var project = await ConfigureAsync("billing-api");
        var perFolder = FileCount(Child("billing-api"));
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMinutes(5); // no watcher passes: this test drives them
        Directory.CreateDirectory(Child("New folder"));
        var seen = 0;
        _workspaces.BeforeFile = file =>
        {
            // The third file is about to be written when the user finishes typing the folder's name.
            if (file.StartsWith("New folder/") && ++seen == 3) Directory.Move(Child("New folder"), Child("reporting-api"));
        };

        await _workspaces.SyncAsync(project.Id);
        Assert.False(Directory.Exists(Child("New folder")), "the old folder name was recreated");
        _workspaces.BeforeFile = null;
        var status = await _workspaces.SyncAsync(project.Id);

        Assert.False(Directory.Exists(Child("New folder")));
        Assert.Equal(perFolder, FileCount(Child("reporting-api")));
        Assert.Equal(perFolder * 2, status.FileCount);
        Assert.Empty(status.Issues);
    }

    [Fact]
    public async Task ASubfolderDeletedDuringAPassStaysDeleted()
    {
        var project = await ConfigureAsync("billing-api");
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMinutes(5);
        Directory.CreateDirectory(Child("scratch"));
        var seen = 0;
        _workspaces.BeforeFile = file =>
        {
            if (file.StartsWith("scratch/") && ++seen == 3) Directory.Delete(Child("scratch"), recursive: true);
        };

        await _workspaces.SyncAsync(project.Id);
        _workspaces.BeforeFile = null;
        var status = await _workspaces.SyncAsync(project.Id);

        Assert.False(Directory.Exists(Child("scratch")));
        Assert.Equal(["billing-api"], status.Children);
        Assert.Equal(FileCount(Child("billing-api")), status.FileCount);
    }

    [Fact]
    public async Task ARenamedSubfolderStillReceivesASkillEditedBeforeTheNextPass()
    {
        var project = await ConfigureAsync("old-name");
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMinutes(5);
        _workspaces.ChangeDebounce = TimeSpan.FromMinutes(5);
        Directory.Move(Child("old-name"), Child("new-name"));
        await _engine.EditSkillAsync("api-design", model => model.InstructionsMarkdown = "Edited body.", "test");

        var status = await _workspaces.SyncAsync(project.Id);

        Assert.Contains("Edited body.", File.ReadAllText(Skill(Child("new-name"))));
        Assert.Empty(status.Issues);
        Assert.False(Directory.Exists(Child("old-name")));
        Assert.Equal(FileCount(Child("new-name")), status.FileCount);
    }

    [Fact]
    public async Task ANewSubfolderJumpsTheQueueOfARunningPass()
    {
        var project = await ConfigureAsync("a-api", "c-api");
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMilliseconds(100);
        var touched = new List<string>();
        _workspaces.BeforeFile = file =>
        {
            touched.Add(file);
            if (touched.Count != 1) return;
            Directory.CreateDirectory(Child("z-portal"));
            Thread.Sleep(600); // the watcher sees it and it settles while the pass is still in the first folder
        };

        await _workspaces.SyncAsync(project.Id);

        var newFolder = touched.FindIndex(file => file.StartsWith("z-portal/"));
        var lastFolder = touched.FindIndex(file => file.StartsWith("c-api/"));
        Assert.InRange(newFolder, 0, lastFolder - 1);
        Assert.True(File.Exists(Skill(Child("z-portal"))));
    }

    [Fact]
    public async Task StartupFillsMissedSubfoldersAndExcludesRepositoriesCreatedWhileClosed()
    {
        await ConfigureAsync("billing-api");
        var perFolder = FileCount(Child("billing-api"));
        _workspaces.Dispose();
        Directory.CreateDirectory(Child("reporting-api"));
        InitRepository(Child("billing-api"));
        _workspaces = new WorkspaceService(_engine, _engine.Discovery);

        Assert.Equal(1, await _workspaces.CatchUpAsync());

        Assert.Equal(perFolder, FileCount(Child("reporting-api")));
        Assert.Contains("/.claude/skills/api-design/", ReadExclude(Child("billing-api")));
        Assert.Equal(0, await _workspaces.CatchUpAsync());
    }

    [Fact]
    public async Task GitInitAfterTheCopiesWereWrittenAddsTheExcludeBlock()
    {
        await ConfigureAsync("billing-api");
        _workspaces.UmbrellaSettleDelay = TimeSpan.FromMilliseconds(200);
        Directory.CreateDirectory(Child("web-portal"));
        await Until(() => File.Exists(Skill(Child("web-portal"), "release-checklist", Path.Combine("references", "b.md"))), "not filled");

        foreach (var child in new[] { "web-portal", "billing-api" })
        {
            InitRepository(Child(child));
            await Until(() => ReadExclude(Child(child)).Contains("/.agents/skills/release-checklist/"), child + " has no exclude block");
            Assert.Contains("/.claude/skills/api-design/", ReadExclude(Child(child)));
        }
    }

    /// <summary>The order "git init" uses: the directory, its template files, then HEAD.</summary>
    private static void InitRepository(string folder)
    {
        var info = Directory.CreateDirectory(Path.Combine(folder, ".git", "info")).FullName;
        File.WriteAllText(Path.Combine(info, "exclude"), "# git ls-files --others --exclude-from=.git/info/exclude\n");
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref: refs/heads/main\n");
    }

    private static string ReadExclude(string folder)
    {
        try { return File.ReadAllText(Path.Combine(folder, ".git", "info", "exclude")); }
        catch (IOException) { return string.Empty; }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("\ttabbed")]
    public void FrontmatterKeepsTextThatLooksLikeSomethingElse(string value)
    {
        var document = FrontmatterParser.SerializeToDocument(new Dictionary<string, object> { ["description"] = value }, "Body.");
        Assert.True(FrontmatterParser.TrySplitFrontmatter(document, out var yaml, out _));
        Assert.Equal(value, FrontmatterParser.ParseYamlToDictionary(yaml)["description"]);
    }

    /// <summary>The shape of CVE-2026-142212: a key that contains itself through an alias must be refused, not hashed.</summary>
    [Fact]
    public void SelfReferencingFrontmatterKeysAreRefused() =>
        Assert.Throws<InvalidDataException>(() => FrontmatterParser.ParseYamlToDictionary("? &a [*a]\n: value"));
}
