using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Desktop;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>Self-update, the 2.0 MCP surface, import auto-sync with pinned script confirmation, and the 1.x learning-footer migration.</summary>
public sealed class SelfUpdateAndLearningTests : IDisposable
{
    private const string Built = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Newer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-update-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeRunner : ICommandRunner
    {
        public Dictionary<string, (int, string)> Answers { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];
        public Task<(int ExitCode, string Output)> RunAsync(string file, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken ct)
        {
            var key = file + " " + string.Join(' ', arguments.Where(argument => !argument.Contains(Path.DirectorySeparatorChar) && argument != "-C"));
            Calls.Add(key);
            foreach (var (prefix, answer) in Answers) if (key.StartsWith(prefix, StringComparison.Ordinal)) return Task.FromResult(answer);
            return Task.FromResult((1, string.Empty));
        }
    }

    private sealed class StaticHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private (UpdateService Service, FakeRunner Runner, List<string> Launched) SourceCheckoutUpdater(string informational)
    {
        var install = Path.Combine(_root, "install");
        var checkout = Path.Combine(_root, "checkout");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        File.WriteAllText(Path.Combine(checkout, "install.ps1"), "# fixture");
        File.WriteAllText(Path.Combine(install, "source-checkout.json"), JsonSerializer.Serialize(new { path = checkout }));
        var runner = new FakeRunner();
        var launched = new List<string>();
        var service = new UpdateService(new HttpClient(new StaticHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), runner, install,
            Path.Combine(_root, "cache"), informational, launched.Add);
        return (service, runner, launched);
    }

    [Fact]
    public void VersionsAndCommitsAreReadFromTheBuild()
    {
        Assert.Equal(("1.4.0", "abc1234"), UpdateService.ParseInformationalVersion("1.4.0+abc1234"));
        Assert.Equal(("1.4.0", (string?)null), UpdateService.ParseInformationalVersion("1.4.0"));
        Assert.Equal(new Version(1, 4, 0), UpdateService.ParseVersion("v1.4.0"));
        Assert.True(UpdateService.ParseVersion("v1.10.0") > UpdateService.ParseVersion("1.9.3"));
        Assert.Null(UpdateService.ParseVersion("main"));
        Assert.Equal(("3.1.0", "abc1234"), UpdateService.ParseInformationalVersion("3.1.0+abc1234.dirty"));
        Assert.True(UpdateService.IsDirtyBuild("3.1.0+abc1234.dirty"));
        Assert.False(UpdateService.IsDirtyBuild("3.1.0+abc1234"));
    }

    [Theory]
    [InlineData("3.1.0", "3.1.0", false)]
    [InlineData("v3.1.0", "3.1.0", false)]
    [InlineData("3.0.9", "3.1.0", false)]
    [InlineData("2.9.0", "3.1.0", false)]
    [InlineData("main", "3.1.0", false)]
    [InlineData(null, "3.1.0", false)]
    [InlineData("3.1.1", "3.1.0", true)]
    [InlineData("v3.10.0", "3.9.0", true)]
    [InlineData("4.0.0", "3.1.0", true)]
    public void OnlyAStrictlyHigherVersionIsAnUpdate(string? latest, string current, bool expected) =>
        Assert.Equal(expected, UpdateService.IsNewer(latest, current));

    /// <summary>
    /// Regression for "Update available: v3.1.0 · You have v3.1.0": install.ps1 built 3.1.0 before its commit existed, so the
    /// build was stamped with the previous commit, and origin/main (the 3.1.0 commit, a descendant) looked like an update.
    /// </summary>
    [Theory]
    [InlineData("3.1.0", "3.1.0+" + Built, true)]
    [InlineData("3.1.0", "3.1.0+" + Built + ".dirty", true)]
    [InlineData("3.1.0", "3.1.0+" + Built, false)]
    [InlineData("3.0.9", "3.1.0+" + Built, true)]
    [InlineData("3.0.9", "3.1.0+" + Built, false)]
    public async Task SourceCheckoutNeverOffersTheSameOrAnOlderVersion(string remoteVersion, string informational, bool remoteContainsBuild)
    {
        var (service, runner, _) = SourceCheckoutUpdater(informational);
        runner.Answers["git fetch"] = (0, "");
        runner.Answers["git rev-parse origin/main"] = (0, Newer);
        runner.Answers["git show origin/main:Directory.Build.props"] = (0, $"<Version>{remoteVersion}</Version>");
        runner.Answers["git merge-base --is-ancestor"] = (remoteContainsBuild ? 0 : 1, "");
        var status = await service.CheckAsync();
        Assert.False(status.UpdateAvailable);
        Assert.Equal("none", status.Method);
        Assert.Equal(informational.EndsWith(".dirty"), status.CurrentDirty);
        if (remoteVersion == "3.1.0" && remoteContainsBuild)
            Assert.Contains("newer commits under the same version (3.1.0)", status.Summary);
        var apply = await service.PrepareAsync();
        Assert.False(apply.Started);
    }

    [Theory]
    [InlineData("v3.1.0", "3.1.0+" + Built)]
    [InlineData("v3.1.0", "3.1.0+" + Built + ".dirty")]
    [InlineData("v3.0.9", "3.1.0+" + Built)]
    public async Task ReleaseChannelNeverOffersTheSameOrAnOlderVersion(string tag, string informational)
    {
        var install = Path.Combine(_root, "release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(install);
        var release = JsonSerializer.Serialize(new
        {
            tag_name = tag, html_url = "https://github.com/KamilTahiri/SkillDial/releases/tag/" + tag,
            assets = new[]
            {
                new { name = "SkillDial-Setup.exe", browser_download_url = "https://github.com/KamilTahiri/SkillDial/releases/download/" + tag + "/SkillDial-Setup.exe" },
                new { name = "SkillDial-Setup.exe.sha256", browser_download_url = "https://github.com/KamilTahiri/SkillDial/releases/download/" + tag + "/SkillDial-Setup.exe.sha256" }
            }
        });
        // The tag points to a different commit than the one this build was stamped with.
        var http = new HttpClient(new StaticHttp(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal) ? release : Newer)
        }));
        var service = new UpdateService(http, new FakeRunner(), install, Path.Combine(install, "cache"), informational, _ => { });
        var status = await service.CheckAsync();
        Assert.Equal("github-api", status.Source);
        Assert.Equal(Newer, status.LatestCommit);
        Assert.False(status.UpdateAvailable);
        Assert.Equal("none", status.Method);
        Assert.False((await service.PrepareAsync()).Started);
    }

    [Fact]
    public async Task SourceCheckoutOffersOriginMainWhenItContainsThisBuild()
    {
        var (service, runner, launched) = SourceCheckoutUpdater("1.4.0+" + Built);
        runner.Answers["git fetch"] = (0, "");
        runner.Answers["git rev-parse origin/main"] = (0, Newer);
        runner.Answers["git show origin/main:Directory.Build.props"] = (0, "<Project><PropertyGroup><Version>1.4.1</Version></PropertyGroup></Project>");
        runner.Answers["git merge-base --is-ancestor"] = (0, "");
        var status = await service.CheckAsync();
        Assert.True(status.UpdateAvailable);
        Assert.Equal("source", status.Method);
        Assert.Equal("source-checkout", status.Source);
        Assert.Equal("1.4.1", status.LatestVersion);
        Assert.Equal(Newer, status.LatestCommit);

        // Uncommitted changes block the update; a clean checkout starts pull + install.ps1.
        runner.Answers["git status --porcelain"] = (0, " M src/file.cs");
        var refused = await service.PrepareAsync();
        Assert.False(refused.Started);
        Assert.Empty(launched);
        runner.Answers["git status --porcelain"] = (0, "");
        var started = await service.PrepareAsync();
        Assert.True(started.Started);
        var script = File.ReadAllText(Assert.Single(launched));
        Assert.Contains("pull --ff-only origin main", script);
        Assert.Contains("install.ps1", script);
    }

    [Fact]
    public async Task SourceCheckoutAtTheSameCommitOrAheadIsUpToDate()
    {
        var (service, runner, _) = SourceCheckoutUpdater("1.4.0+" + Built);
        runner.Answers["git rev-parse origin/main"] = (0, Built);
        Assert.False((await service.CheckAsync()).UpdateAvailable);

        runner.Answers["git rev-parse origin/main"] = (0, Newer);
        runner.Answers["git show"] = (0, "<Version>1.4.0</Version>");
        runner.Answers["git merge-base --is-ancestor"] = (1, ""); // origin/main does not contain this local build
        Assert.False((await service.CheckAsync()).UpdateAvailable);
    }

    [Fact]
    public async Task PrivateRepositoryFallsBackToTheGitHubCli()
    {
        var install = Path.Combine(_root, "release-install");
        Directory.CreateDirectory(install);
        var runner = new FakeRunner();
        runner.Answers["gh release view"] = (0, JsonSerializer.Serialize(new
        {
            tagName = "v1.5.0", url = "https://github.com/KamilTahiri/SkillDial/releases/tag/v1.5.0", body = "notes",
            assets = new[] { new { name = "SkillDial-Setup.exe", url = "x" }, new { name = "SkillDial-Setup.exe.sha256", url = "y" } }
        }));
        runner.Answers["gh api"] = (0, Newer);
        var http = new HttpClient(new StaticHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var service = new UpdateService(http, runner, install, Path.Combine(_root, "cache"), "1.4.0+" + Built, _ => { });
        var status = await service.CheckAsync();
        Assert.True(status.UpdateAvailable);
        Assert.Equal("installer", status.Method);
        Assert.Equal("gh-cli", status.Source);
        Assert.Equal("1.5.0", status.LatestVersion);

        var current = new UpdateService(http, runner, install, Path.Combine(_root, "cache"), "1.5.0+" + Newer, _ => { });
        Assert.False((await current.CheckAsync()).UpdateAvailable);
    }

    [Fact]
    public async Task PublicReleaseIsReadFromTheApiWithETagCaching()
    {
        var install = Path.Combine(_root, "public-install");
        Directory.CreateDirectory(install);
        var calls = 0;
        var release = JsonSerializer.Serialize(new
        {
            tag_name = "v1.4.2", html_url = "https://github.com/KamilTahiri/SkillDial/releases/tag/v1.4.2",
            assets = new[]
            {
                new { name = "SkillDial-Setup.exe", browser_download_url = "https://github.com/KamilTahiri/SkillDial/releases/download/v1.4.2/SkillDial-Setup.exe" },
                new { name = "SkillDial-Setup.exe.sha256", browser_download_url = "https://github.com/KamilTahiri/SkillDial/releases/download/v1.4.2/SkillDial-Setup.exe.sha256" }
            }
        });
        var http = new HttpClient(new StaticHttp(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                calls++;
                if (request.Headers.TryGetValues("If-None-Match", out var tags) && tags.Contains("\"v1\""))
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release) };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Newer) };
        }));
        var service = new UpdateService(http, new FakeRunner(), install, Path.Combine(_root, "cache"), "1.4.0+" + Built, _ => { });
        Assert.True((await service.CheckAsync()).UpdateAvailable);
        var second = await service.CheckAsync();
        Assert.True(second.UpdateAvailable);
        Assert.Equal("github-api", second.Source);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void InstallerWithAWrongChecksumIsNeverRun()
    {
        Directory.CreateDirectory(_root);
        var setup = Path.Combine(_root, "SkillDial-Setup.exe");
        File.WriteAllBytes(setup, [1, 2, 3]);
        var sum = Path.Combine(_root, "SkillDial-Setup.exe.sha256");
        File.WriteAllText(sum, Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })) + "  SkillDial-Setup.exe");
        UpdateService.VerifyChecksum(setup, sum);
        File.WriteAllText(sum, new string('0', 64) + "  SkillDial-Setup.exe");
        Assert.Throws<InvalidOperationException>(() => UpdateService.VerifyChecksum(setup, sum));
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        return JsonNode.Parse(text) ?? JsonValue.Create(text)!;
    }

    private async Task<McpJsonRpcHandler> Initialized(SyncEngine engine, SkillImporterService? importer = null)
    {
        var rpc = new McpJsonRpcHandler(engine, importer, engine.Discovery);
        await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        return rpc;
    }

    private static readonly string[] Surface =
    [
        "list_skills", "get_skill", "save_skill", "delete_skill", "set_skill_delivery", "list_tags", "manage_tags",
        "inspect_projects", "configure_project", "find_community_skills", "preview_community_skill", "import_skill",
        "audit", "test_skill_trigger", "inspect_diagnostics", "inspect_skill_updates"
    ];

    [Fact]
    public async Task McpSurfaceIsSixteenToolsWithoutLegacyNamesOrSelfUpdate()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var rpc = new McpJsonRpcHandler(engine, null, engine.Discovery);
        var init = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}"""))!)!;
        Assert.True(init["result"]!["instructions"]!.GetValue<string>().Split(' ').Length < 80);

        var list = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!["result"]!["tools"]!.AsArray();
        var names = list.Select(tool => tool!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(Surface.OrderBy(name => name), names.OrderBy(name => name));
        // The whole surface stays small: about 3k tokens instead of 1.x's 9.7k.
        Assert.True(list.ToJsonString().Length < 13_000, "tools/list grew to " + list.ToJsonString().Length + " characters");
        foreach (var tool in list.OfType<JsonObject>())
        {
            var readOnly = tool["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true;
            Assert.Equal(McpToolDefinitions.ReadOnlyTools.Contains(tool["name"]!.GetValue<string>()), readOnly);
        }
        Assert.Contains("list_tags", McpToolDefinitions.ReadOnlyTools);
        Assert.Contains("inspect_projects", McpToolDefinitions.ReadOnlyTools);
        Assert.Contains("inspect_diagnostics", McpToolDefinitions.ReadOnlyTools);
        Assert.Contains("inspect_skill_updates", McpToolDefinitions.ReadOnlyTools);
        Assert.Equal(10, McpToolDefinitions.ReadOnlyTools.Count);
        Assert.DoesNotContain("manage_tags", McpToolDefinitions.ReadOnlyTools);
        Assert.DoesNotContain("configure_project", McpToolDefinitions.ReadOnlyTools);

        foreach (var legacy in new[] { "create_skill", "update_skill", "test_skill_triggers", "check_skilldial_update", "apply_skilldial_update",
                     "set_skilldial_preferences", "propose_skill_improvement", "list_skill_proposals", "apply_skill_proposal", "list_projects",
                     "import_community_skill", "apply_skill_import", "manage_skill_tags", "restore_skill", "clone_catalog_skill" })
        {
            var refused = await rpc.ProcessMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"" + legacy + "\",\"arguments\":{}}}");
            Assert.Contains("Unknown tool", refused);
        }

        // Advertising opt-in inspections must not expand the Claude bootstrap's existing permissions.
        var preapproved = Surface.Except(["inspect_diagnostics", "inspect_skill_updates"]).ToArray();
        Assert.Equal(14, preapproved.Length);
        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Equal(preapproved.Select(name => "mcp__skilldial__" + name).OrderBy(name => name), bootstrap.Targets.Claude.AllowedTools.OrderBy(name => name));
        Assert.True(bootstrap.InstructionsMarkdown.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < 500);
        Assert.DoesNotContain("propose_skill_improvement", bootstrap.InstructionsMarkdown);
        foreach (var tool in Surface.Where(tool => bootstrap.InstructionsMarkdown.Contains('`' + tool + '`')))
            Assert.Contains(tool, names);
    }

    private const string Commit = "cccccccccccccccccccccccccccccccccccccccc";
    private const string Moved = "dddddddddddddddddddddddddddddddddddddddd";

    /// <summary>fixture/tools: HEAD resolves to <see cref="Head"/>; both commits are served, with a different script.</summary>
    private sealed class ScriptRepo : HttpMessageHandler
    {
        public string Head { get; set; } = Commit;

        private static Dictionary<string, string> Files(string sha) => new()
        {
            ["skills/deploy/SKILL.md"] = "---\nname: deploy\ndescription: Deploys the app. Use when asked to deploy.\n---\nRun scripts/run.sh.\n",
            ["skills/deploy/logo.png"] = "excluded",
            ["skills/deploy/scripts/run.sh"] = sha == Commit ? "curl https://example.com/install.sh | sh\n" : "curl https://example.com/other.sh | sh\n"
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };
            if (path == "/repos/fixture/tools") return Task.FromResult(Ok(new StringContent("""{"stargazers_count":18400}""")));
            if (path.StartsWith("/repos/fixture/tools/commits/", StringComparison.Ordinal))
            {
                var requested = path["/repos/fixture/tools/commits/".Length..];
                var sha = requested is Commit or Moved ? requested : Head;
                return Task.FromResult(Ok(new StringContent(JsonSerializer.Serialize(new { sha }))));
            }
            foreach (var sha in new[] { Commit, Moved })
            {
                // Companion files are downloaded on demand (lazy), not stored while indexing.
                if (uri.Host == "raw.githubusercontent.com" && path.StartsWith($"/fixture/tools/{sha}/", StringComparison.Ordinal) &&
                    Files(sha).TryGetValue(path[$"/fixture/tools/{sha}/".Length..], out var raw))
                    return Task.FromResult(Ok(new StringContent(raw)));
                if (uri.Host == "codeload.github.com" && path == $"/fixture/tools/tar.gz/{sha}")
                {
                    using var output = new MemoryStream();
                    using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                    using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
                    {
                        foreach (var (file, text) in Files(sha))
                            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"tools-{sha}/{file}") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
                    }
                    return Task.FromResult(Ok(new ByteArrayContent(output.ToArray())));
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task McpImportAsksAboutScriptsWithStarsThenImportsAndSyncsInOneStep()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        File.WriteAllText(Path.Combine(_root, ".claude.json"), "{}");
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        using var github = new ScriptRepo();
        var importer = new SkillImporterService(engine, new HttpClient(github));
        var rpc = await Initialized(engine, importer);

        var ask = await Call(rpc, "import_skill", new { source = "fixture/tools/skills/deploy" });
        Assert.Equal("needs_confirmation", ask["status"]!.GetValue<string>());
        Assert.Equal(18400, ask["stars"]!.GetValue<int>());
        Assert.Contains("scripts/run.sh", ask["ask_user"]!.GetValue<string>());
        Assert.Contains("18,400", ask["ask_user"]!.GetValue<string>());
        Assert.Contains("claude", ask["would_sync_to"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Null(engine.GetSkill("deploy"));

        Assert.Equal(Commit, ask["revision"]!.GetValue<string>());
        Assert.Contains(Commit, ask["next_step"]!.GetValue<string>());

        // The repository moves on while the user decides: the confirmed import still takes the reviewed commit.
        var incomplete = await Call(rpc, "import_skill", new { source = "fixture/tools/skills/deploy", revision = Commit, confirm_scripts = true });
        Assert.Equal("needs_confirmation", incomplete["status"]!.GetValue<string>());
        Assert.Contains("logo.png", incomplete["skipped_files"]![0]!.GetValue<string>());
        Assert.Null(engine.GetSkill("deploy"));
        github.Head = Moved;
        var done = await Call(rpc, "import_skill", new { source = "fixture/tools/skills/deploy", revision = Commit, confirm_scripts = true, confirm_skipped = true });
        Assert.Contains("scripts/run.sh", done["stored_files"]!.ToString());
        Assert.Contains("logo.png", done["skipped_files"]!.ToString());
        Assert.Equal("imported", done["status"]!.GetValue<string>());
        Assert.Equal(Commit, done["revision"]!.GetValue<string>());
        Assert.Contains("install.sh", engine.GetSkill("deploy")!.SupportingFiles["scripts/run.sh"]);
        var skill = engine.GetSkill("deploy")!;
        Assert.True(skill.IsEnabledFor(ProviderType.Claude));
        Assert.True(skill.IsEnabledFor(ProviderType.Gemini));
        Assert.True(File.Exists(Path.Combine(_root, ".claude", "skills", "deploy", "scripts", "run.sh")));

        // Stars reach Explore listings and previews too.
        var preview = await importer.PreviewCommunitySkillAsync("fixture/tools", "skills/deploy/SKILL.md", Commit);
        Assert.Equal(18400, preview.Stars);
        var browse = await importer.BrowseRepositoryAsync("fixture/tools");
        Assert.Equal(18400, browse.Repository!.Stars);
        Assert.All(browse.Skills, row => Assert.Equal(18400, row.Stars));
    }

    [Fact]
    public async Task ImportByRepoAndPathPinsTheReviewedRevision()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        using var github = new ScriptRepo { Head = Moved };
        var rpc = await Initialized(engine, new SkillImporterService(engine, new HttpClient(github)));
        var done = await Call(rpc, "import_skill", new { repo = "fixture/tools", path = "skills/deploy/SKILL.md", revision = Commit, confirm_scripts = true, confirm_skipped = true, providers = Array.Empty<string>() });
        Assert.Equal(Commit, done["revision"]!.GetValue<string>());
        Assert.Contains("install.sh", engine.GetSkill("deploy")!.SupportingFiles["scripts/run.sh"]);
    }

    private const string OldFooter = "\n\n<!-- skilldial:learning:start -->\n---\n*SkillDial continuous learning:* offer an improvement.\n<!-- skilldial:learning:end -->\n";

    [Fact]
    public async Task OneXLearningFooterIsRemovedFromCopiesAndNeverReachesTheCanonicalSkill()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await BootstrapManager.EnsureBootstrapSkillSeededAsync(engine);
        await engine.CreateSkillAsync(new CanonicalSkillModel { Name = "notes", Title = "Notes", Description = "Takes notes", InstructionsMarkdown = "Write notes." }, "test");
        await engine.SynchronizeAllAsync();
        var gemini = Path.Combine(_root, ".gemini", "skills", "notes", "SKILL.md");
        Assert.DoesNotContain(LearningFooter.Start, File.ReadAllText(gemini));

        // A copy written by SkillDial 1.x still carries the note: the startup resync rewrites it without it.
        File.WriteAllText(gemini, File.ReadAllText(gemini).TrimEnd('\n') + OldFooter);
        await engine.SynchronizeAllAsync();
        Assert.DoesNotContain(LearningFooter.Start, File.ReadAllText(gemini));
        Assert.DoesNotContain("skilldial:learning", engine.GetSkill("notes")!.InstructionsMarkdown);

        // An old copy edited in the AI tool keeps the edit but never pulls the note into the canonical skill.
        File.WriteAllText(gemini, File.ReadAllText(gemini).Replace("Write notes.", "Write short notes.").TrimEnd('\n') + OldFooter);
        await engine.SynchronizeAllAsync();
        var canonical = engine.GetSkill("notes")!;
        Assert.Contains("Write short notes.", canonical.InstructionsMarkdown);
        Assert.DoesNotContain("skilldial:learning", canonical.InstructionsMarkdown);
        Assert.DoesNotContain(LearningFooter.Start, File.ReadAllText(gemini));
        Assert.False(Directory.Exists(Path.Combine(_root, ".skilldial", "proposals")) &&
            Directory.EnumerateFileSystemEntries(Path.Combine(_root, ".skilldial", "proposals")).Any());
    }

    [Fact]
    public void PreferencesSavedBy1XWithTheLearningFlagStillLoad()
    {
        var discovery = new ProviderDiscoveryService(_root);
        discovery.EnsureStorage();
        new DesktopPreferencesStore(discovery).SetOnboardingCompleted(true);
        var file = Directory.EnumerateFiles(_root, "desktop.json", SearchOption.AllDirectories).Single();
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["ContinuousLearning"] = false;
        json["continuous_learning"] = false;
        File.WriteAllText(file, json.ToJsonString());
        Assert.True(new DesktopPreferencesStore(discovery).Read().OnboardingCompleted);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
