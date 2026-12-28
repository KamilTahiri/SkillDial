using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;
using Xunit;

namespace SkillSync.Tests;

/// <summary>1.11.0: highest-scope-wins project delivery, trigger tests over MCP, Explore without the GitHub API quota.</summary>
public sealed class ReleaseElevenTests : IDisposable
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skilldial-v111-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "skilldial-v111-projects-" + Guid.NewGuid().ToString("N"));

    public ReleaseElevenTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "skills"));
        Directory.CreateDirectory(Path.Combine(_root, ".gemini", "skills"));
        Directory.CreateDirectory(_projects);
    }

    private static CanonicalSkillModel Skill(string name, string description, string scope = CanonicalSkillModel.ScopeGlobal)
    {
        var model = new CanonicalSkillModel
        {
            Name = name, Title = CanonicalSkillModel.HumanizeSlug(name), Description = description, InstructionsMarkdown = "Body of " + name + "."
        };
        model.Scope = scope;
        return model;
    }

    private string GlobalCopy(string slug) => Path.Combine(_root, ".gemini", "skills", slug, "SKILL.md");

    private static string Copy(string folder, string slug) => Path.Combine(folder, ".claude", "skills", slug, "SKILL.md");

    [Fact]
    public async Task AGlobalSkillIsServedFromGlobalAndNeverCopiedIntoTheProject()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("git-flow", "Use whenever you commit or push."), "test");
        await engine.CreateSkillAsync(Skill("infra-secrets", "Use when grooming secrets in Infra.", CanonicalSkillModel.ScopeProject), "test");
        await engine.SynchronizeAllAsync();
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Path.Combine(_projects, "Clientwork");
        Directory.CreateDirectory(project);

        var registered = await workspaces.RegisterAsync(project, null);
        var status = await workspaces.UpdateAsync(registered.Id, ["git-flow", "infra-secrets"], null, null);
        Assert.Empty(status.Issues);
        Assert.Equal(["git-flow"], status.AlsoGlobal);
        Assert.True(File.Exists(GlobalCopy("git-flow")), "the global copy stays");
        Assert.False(File.Exists(Copy(project, "git-flow")), "no duplicate project copy of a Global skill");
        Assert.False(File.Exists(Path.Combine(project, ".cursor", "rules", "git-flow.mdc")));
        Assert.True(File.Exists(Copy(project, "infra-secrets")));
        Assert.DoesNotContain(workspaces.Read(registered.Id).Owned.Keys, key => key.Contains("git-flow", StringComparison.Ordinal));

        // Switching it to Project-only moves it: gone from the global folder, written into the project.
        await engine.SetScopeAsync(["git-flow"], CanonicalSkillModel.ScopeProject, "test");
        status = await workspaces.SyncAsync(registered.Id);
        Assert.Empty(status.AlsoGlobal!);
        Assert.True(File.Exists(Copy(project, "git-flow")));
        Assert.False(File.Exists(GlobalCopy("git-flow")));

        // And back to Global: the project copy is removed again, the choice is kept.
        await engine.SetScopeAsync(["git-flow"], CanonicalSkillModel.ScopeGlobal, "test");
        status = await workspaces.SyncAsync(registered.Id);
        Assert.False(File.Exists(Copy(project, "git-flow")));
        Assert.Contains("git-flow", status.Skills);
        Assert.Equal(["git-flow"], status.AlsoGlobal);
    }

    [Fact]
    public async Task AGlobalSkillDisabledForOneToolStillReachesThatToolThroughTheProject()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var model = Skill("ui-polish", "Use when styling pages.");
        model.Targets.Gemini.Enabled = false;
        await engine.CreateSkillAsync(model, "test");
        using var workspaces = new WorkspaceService(engine, engine.Discovery);
        var project = Path.Combine(_projects, "site");
        Directory.CreateDirectory(project);
        var registered = await workspaces.RegisterAsync(project, null);
        await workspaces.UpdateAsync(registered.Id, ["ui-polish"], ["claude", "gemini"], null);

        Assert.False(File.Exists(Copy(project, "ui-polish")));
        Assert.True(File.Exists(Path.Combine(project, ".gemini", "skills", "ui-polish", "SKILL.md")));
    }

    [Fact]
    public async Task AnUmbrellaAndItsChildProjectDeliverASharedSkillOnceFromTheUmbrella()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        foreach (var name in new[] { "storefront-ui", "payroll-lore" })
            await engine.CreateSkillAsync(Skill(name, name + " notes. Use when working on " + name + ".", CanonicalSkillModel.ScopeProject), "test");
        var umbrella = Path.Combine(_projects, "Clientwork");
        var payroll = Path.Combine(umbrella, "Payrollportal");
        Directory.CreateDirectory(payroll);
        using var workspaces = new WorkspaceService(engine, engine.Discovery);

        var parent = await workspaces.RegisterAsync(umbrella, null);
        await workspaces.UpdateAsync(parent.Id, ["storefront-ui"], null, null, umbrella: true);
        var child = await workspaces.RegisterAsync(payroll, null);
        var status = await workspaces.UpdateAsync(child.Id, ["storefront-ui", "payroll-lore"], null, null);

        // One copy on disk, owned by the highest layer (the umbrella); the child owns only its own skill.
        Assert.Empty(status.Issues);
        Assert.Equal(["storefront-ui"], status.ServedByUmbrella);
        Assert.True(File.Exists(Copy(payroll, "storefront-ui")));
        Assert.True(File.Exists(Copy(payroll, "payroll-lore")));
        var childOwned = workspaces.Read(child.Id).Owned.Keys;
        Assert.DoesNotContain(childOwned, key => key.Contains("storefront-ui", StringComparison.Ordinal));
        Assert.Contains(childOwned, key => key.Contains("payroll-lore", StringComparison.Ordinal));
        Assert.Contains(workspaces.Read(parent.Id).Owned.Keys, key => key == "Payrollportal/.claude/skills/storefront-ui/SKILL.md");

        // The umbrella drops the skill: the child still wants it, so the copy stays and the child claims it.
        await workspaces.UpdateAsync(parent.Id, [], null, null);
        Assert.True(File.Exists(Copy(payroll, "storefront-ui")));
        Assert.Contains(workspaces.Read(child.Id).Owned.Keys, key => key == ".claude/skills/storefront-ui/SKILL.md");
        Assert.Empty(workspaces.Get(child.Id).ServedByUmbrella!);

        // The umbrella takes it back: the child hands its copy over instead of deleting it.
        await workspaces.UpdateAsync(parent.Id, ["storefront-ui"], null, null);
        Assert.True(File.Exists(Copy(payroll, "storefront-ui")));
        Assert.DoesNotContain(workspaces.Read(child.Id).Owned.Keys, key => key.Contains("storefront-ui", StringComparison.Ordinal));
        Assert.Empty(workspaces.Get(child.Id).Issues);
    }

    [Fact]
    public async Task TriggerTestsRunOverMcpAndTheServerSaysWhenToUseThem()
    {
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        await engine.CreateSkillAsync(Skill("git-flow", "Use whenever you commit, push or tag a release."), "test");
        await engine.CreateSkillAsync(Skill("storefront-ui", "Use when building a Storefront navbar.", CanonicalSkillModel.ScopeProject), "test");
        var rpc = new McpJsonRpcHandler(engine);
        var init = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}"""))!)!;
        var instructions = init["result"]!["instructions"]!.GetValue<string>();
        Assert.Contains("00-skilldial-bootstrap", instructions);

        var result = await Call(rpc, "test_skill_trigger", new { prompt = "commit and push the release" });
        var top = result["candidates"]![0]!;
        Assert.Equal("git-flow", top["name"]!.GetValue<string>());
        Assert.Equal("likely", top["verdict"]!.GetValue<string>());
        Assert.Contains("push", top["matched_terms"]!.AsArray().Select(term => term!.GetValue<string>()));
        var projectOnly = await Call(rpc, "test_skill_trigger", new { prompt = "make a storefront navbar", include_project_only = true });
        Assert.Equal("storefront-ui", projectOnly["candidates"]![0]!["name"]!.GetValue<string>());
        // 2.0 has no aliases: the plural spelling is neither listed nor accepted.
        Assert.Contains("Unknown tool", await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"test_skill_triggers","arguments":{"prompt":"x"}}}"""));
        var tools = JsonNode.Parse((await rpc.ProcessMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!["result"]!["tools"]!.AsArray();
        Assert.DoesNotContain(tools, tool => tool!["name"]!.GetValue<string>() == "test_skill_triggers");

        var bootstrap = BootstrapManager.CreateBootstrapSkillModel();
        Assert.Contains("skilldial", bootstrap.Tags);
        Assert.Contains("Library audits", bootstrap.InstructionsMarkdown);
        Assert.Contains("`test_skill_trigger` with X", bootstrap.InstructionsMarkdown);
    }

    [Fact]
    public async Task SkillsShListingsNeverTouchTheGitHubApiAndRepeatQueriesComeFromDisk()
    {
        var github = new Fixture();
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var importer = new SkillImporterService(engine, new HttpClient(github));
        var page = await importer.SearchSkillsShPageAsync("pdf", 0, 40);
        Assert.Single(page.Skills);
        Assert.DoesNotContain(github.Requests, uri => uri.Host == "api.github.com");
        Assert.Equal(1, github.Requests.Count(uri => uri.Host == "skills.sh"));

        // A fresh process (new service, same disk cache) answers the same query without asking skills.sh again,
        // and an expired or failing directory still serves the saved answer.
        var offline = new Fixture { SkillsShDown = true };
        var later = new SkillImporterService(engine, new HttpClient(offline));
        Assert.Single((await later.SearchSkillsShPageAsync("pdf", 0, 40)).Skills);
        Assert.Empty(offline.Requests);
        var cache = Path.Combine(engine.Discovery.SkillDialRoot, "cache", "skills-sh");
        foreach (var file in Directory.GetFiles(cache)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var json = File.ReadAllText(Directory.GetFiles(cache).Single());
        File.WriteAllText(Directory.GetFiles(cache).Single(), json.Replace(DateTimeOffset.UtcNow.Year.ToString(), "2000"));
        var stale = new SkillImporterService(engine, new HttpClient(offline));
        Assert.Single((await stale.SearchSkillsShPageAsync("pdf", 0, 40)).Skills);
        Assert.Single(offline.Requests, uri => uri.Host == "skills.sh");
    }

    [Fact]
    public async Task PreviewsResolveRefsWithGitLsRefsAndRawFilesNotTheRestApi()
    {
        var github = new Fixture { LsRefs = true };
        await using var engine = new SyncEngine(new ProviderDiscoveryService(_root));
        var importer = new SkillImporterService(engine, new HttpClient(github));
        Assert.Equal(Commit, await importer.Indexer.ResolveCommitAsync("fixture", "repo", "main", CancellationToken.None));
        Assert.Equal(Commit, await importer.Indexer.ResolveCommitAsync("fixture", "repo", "HEAD", CancellationToken.None));
        Assert.Equal(Commit, await importer.Indexer.ResolveCommitAsync("fixture", "repo", "v1", CancellationToken.None)); // peeled tag
        await Assert.ThrowsAsync<CommunitySourceException>(() => importer.Indexer.ResolveCommitAsync("fixture", "repo", "gone", CancellationToken.None));
        Assert.DoesNotContain(github.Requests, uri => uri.Host == "api.github.com");

        // Without ls-refs (older fixture or proxy), the REST API is the fallback, revalidated with an ETag.
        var rest = new Fixture();
        var indexer = new RepositoryIndexer(new HttpClient(rest), Path.Combine(_root, "rest-cache"), TimeSpan.Zero);
        Assert.Equal(Commit, await indexer.ResolveCommitAsync("fixture", "repo", "main", CancellationToken.None));
        Assert.Equal(Commit, await indexer.ResolveCommitAsync("fixture", "repo", "main", CancellationToken.None));
        Assert.Equal(1, rest.NotModified);
    }

    [Fact]
    public void LsRefsRepliesAreParsedExactly()
    {
        static string Pkt(string line) => (line.Length + 4).ToString("x4") + line;
        var reply = Pkt($"{Commit} HEAD symref-target:refs/heads/main\n") + Pkt($"{new string('b', 40)} refs/heads/main-old\n") +
            Pkt($"{new string('c', 40)} refs/tags/v1 peeled:{Commit}\n") + "0000";
        Assert.Equal(Commit, RepositoryIndexer.PickLsRef(reply, ["HEAD"]));
        Assert.Null(RepositoryIndexer.PickLsRef(reply, ["refs/heads/main"]));
        Assert.Equal(Commit, RepositoryIndexer.PickLsRef(reply, ["refs/heads/v1", "refs/tags/v1"]));
        Assert.Null(RepositoryIndexer.PickLsRef("zz", ["HEAD"]));
    }

    [Fact]
    public async Task GitHubTokensAreEncryptedAndOnlySentToTheRestApi()
    {
        var credentials = new GitHubCredentials(_root)
        {
            Protect = data => data.Select(b => (byte)(b ^ 0x5A)).ToArray(),
            Unprotect = data => data.Select(b => (byte)(b ^ 0x5A)).ToArray()
        };
        Assert.Equal("anonymous", credentials.Status().Mode);
        Assert.Throws<ArgumentException>(() => credentials.SaveToken("not a token"));
        var token = "ghp_" + new string('a', 36);
        credentials.SaveToken(token);
        Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(_root, "github-auth.json")));
        Assert.Equal("token", credentials.Status().Mode);

        using var api = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/a/b");
        await credentials.ApplyAsync(api, CancellationToken.None);
        Assert.Equal("Bearer " + token, api.Headers.Authorization?.ToString());
        foreach (var other in new[] { "https://raw.githubusercontent.com/a/b/c", "https://skills.sh/api/search", "https://codeload.github.com/a/b" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, other);
            await credentials.ApplyAsync(request, CancellationToken.None);
            Assert.Null(request.Headers.Authorization);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = api };
        response.Headers.Add("X-RateLimit-Limit", "5000");
        response.Headers.Add("X-RateLimit-Remaining", "4990");
        credentials.Observe(response);
        Assert.Equal(4990, credentials.Status().RateRemaining);

        // The GitHub CLI sign-in is read on demand; a saved token wins over it, and clearing falls back to the CLI.
        var cli = "gho_" + new string('b', 36);
        credentials.CliTokenSource = _ => Task.FromResult<string?>(cli);
        credentials.SetUseGhCli(true);
        Assert.Equal(token, await credentials.GetTokenAsync(CancellationToken.None));
        credentials.ClearToken();
        Assert.Equal(cli, await credentials.GetTokenAsync(CancellationToken.None));
        Assert.Equal("gh-cli", new GitHubCredentials(_root).Status().Mode);
        credentials.CliTokenSource = _ => Task.FromResult<string?>("");
        credentials.SetUseGhCli(true);
        Assert.Null(await credentials.GetTokenAsync(CancellationToken.None));
        Assert.Contains("gh auth login", credentials.Status().GhCliError);
    }

    private static async Task<JsonNode> Call(McpJsonRpcHandler rpc, string tool, object arguments)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = tool, arguments } });
        var response = JsonNode.Parse((await rpc.ProcessMessageAsync(request))!)!;
        var text = response["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? response.ToJsonString();
        Assert.False(response["result"]?["isError"]?.GetValue<bool>() ?? response["error"] is not null, text);
        return JsonNode.Parse(text)!;
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();
        public bool LsRefs { get; init; }
        public bool SkillsShDown { get; init; }
        public int NotModified;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue(uri);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (uri.Host == "skills.sh")
                return SkillsShDown ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        skills = new object[] { new { id = "fixture/repo/pdf", source = "fixture/repo", skillId = "pdf", name = "pdf", installs = 1234 } }
                    }))
                };
            if (uri.Host == "github.com" && path == "/fixture/repo.git/git-upload-pack" && LsRefs)
            {
                Assert.Equal("version=2", request.Headers.GetValues("Git-Protocol").Single());
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                static string Pkt(string line) => (line.Length + 4).ToString("x4") + line;
                var reply = new StringBuilder();
                if (body.Contains("ref-prefix HEAD\n")) reply.Append(Pkt($"{Commit} HEAD symref-target:refs/heads/main\n"));
                if (body.Contains("ref-prefix refs/heads/main\n")) reply.Append(Pkt($"{Commit} refs/heads/main\n"));
                if (body.Contains("ref-prefix refs/tags/v1\n")) reply.Append(Pkt($"{new string('d', 40)} refs/tags/v1 peeled:{Commit}\n"));
                reply.Append("0000");
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToString()) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-git-upload-pack-result");
                return response;
            }
            if (path == "/repos/fixture/repo/commits/main")
            {
                if (request.Headers.IfNoneMatch.Any(tag => tag.Tag == "\"v1\""))
                {
                    Interlocked.Increment(ref NotModified);
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { sha = Commit })) };
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _projects })
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
