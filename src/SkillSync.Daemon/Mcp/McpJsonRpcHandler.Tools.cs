using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Providers;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Mcp;

/// <summary>The MCP tool implementations behind tools/call.</summary>
public sealed partial class McpJsonRpcHandler
{
    private string ExecuteListSkills(JsonObject args)
    {
        var query = args["query"]?.GetValue<string>();
        var tag = args["tag"]?.GetValue<string>();
        var category = args["category"]?.GetValue<string>();

        var scope = args["scope"]?.GetValue<string>() is { Length: > 0 } requested ? CanonicalSkillModel.NormalizeScope(requested) : null;
        var projectNames = Workspaces.ProjectNamesBySkill();
        var skills = _syncEngine.ListSkills(query, tag, true, category)
            .Where(s => scope is null || !s.IsCatalogOnly && s.Scope == scope)
            .Select(s => new
            {
                name = s.Name,
                title = s.GetEffectiveTitle(),
                version = s.Version,
                source_category = s.SourceCategory,
                origin_provider = s.OriginProvider,
                is_catalog_only = s.IsCatalogOnly,
                description = s.Description,
                when_to_use = s.WhenToUse,
                summary_short = s.SummaryShort,
                tags = s.Tags,
                scope = s.Scope,
                import_source = s.ImportSource,
                projects = projectNames.GetValueOrDefault(s.IsCatalogOnly ? s.CatalogId ?? s.Name : s.Name),
                always_loaded_tokens = ContextBudget.SkillTokens(s),
                provider_tokens = ContextBudget.ForProviders(s),
                enabled_providers = new
                {
                    claude = s.Targets.Claude.Enabled,
                    gemini = s.Targets.Gemini.Enabled,
                    codex = s.Targets.Codex.Enabled
                },
                destinations = s.Destinations
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            count = skills.Count,
            skills
        }, IndentedJson);
    }

    private string ExecuteGetSkill(JsonObject args)
    {
        var name = args["name"]?.GetValue<string>()
            ?? throw new ArgumentException("Parameter 'name' is required.");
        var includeFiles = args["include_files"]?.GetValue<bool>() ?? false;

        var skill = _syncEngine.GetSkill(name)
            ?? throw new KeyNotFoundException($"Skill '{name}' was not found in SkillDial.");

        var response = new
        {
            name = skill.Name,
            title = skill.GetEffectiveTitle(),
            version = skill.Version,
            source_category = skill.SourceCategory,
            origin_provider = skill.OriginProvider,
            is_catalog_only = skill.IsCatalogOnly,
            description = skill.Description,
            when_to_use = skill.WhenToUse,
            summary_short = skill.SummaryShort,
            tags = skill.Tags,
            scope = skill.Scope,
            import_source = skill.ImportSource,
            import_path = skill.Passthrough.GetValueOrDefault("import_path")?.ToString(),
            import_revision = skill.Passthrough.GetValueOrDefault("import_revision")?.ToString(),
            local_modified = SkillImporterService.LocalModified(skill),
            always_loaded_tokens = ContextBudget.SkillTokens(skill),
            provider_tokens = ContextBudget.ForProviders(skill),
            targets = skill.Targets,
            instructions_markdown = skill.InstructionsMarkdown,
            supporting_file_paths = skill.SupportingFiles.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            supporting_files = includeFiles ? skill.SupportingFiles : null,
            revision = skill.Revision,
            content_hash = ContentHasher.ComputeContentHash(skill),
            catalog_id = skill.CatalogId,
            destinations = skill.Destinations
        };

        return JsonSerializer.Serialize(response, IndentedJson);
    }

    private static readonly System.Text.RegularExpressions.Regex CompanionPath =
        new(@"\A(scripts|resources|references|examples)/[a-zA-Z0-9._/-]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The <c>files</c> map of save_skill: companion path to text, or to null to delete the file.</summary>
    private static List<(string Path, string? Content)> ReadFileEdits(JsonObject args)
    {
        var edits = new List<(string, string?)>();
        if (args["files"] is not JsonObject files) return edits;
        foreach (var (key, value) in files)
        {
            if (!CompanionPath.IsMatch(key))
                throw new ArgumentException($"files: '{key}' must be a path under scripts/, resources/, references/ or examples/.");
            string? content = value switch
            {
                null => null,
                JsonValue text when text.TryGetValue<string>(out var body) => body,
                _ => throw new ArgumentException($"files: '{key}' must map to the file text, or to null to delete it.")
            };
            edits.Add((SkillPaths.SupportingPath(key), content));
        }
        return edits;
    }

    private static List<string> ReadTags(JsonNode? node) =>
        ReadStringList(node).Select(SyncEngine.NormalizeTag).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Creates a skill, or updates an existing one. An update must carry the content_hash the caller last read
    /// (expected_hash), so neither a name collision nor a concurrent edit by another agent is ever silently overwritten.
    /// </summary>
    private async Task<string> ExecuteSaveSkillAsync(JsonObject args, CancellationToken ct)
    {
        var slug = args["name"]?.GetValue<string>() ?? throw new ArgumentException("Parameter 'name' is required.");
        var expectedHash = args["expected_hash"]?.GetValue<string>();
        var files = ReadFileEdits(args);
        var appearance = PrepareAppearance(args["appearance"] as JsonObject);
        var existing = _syncEngine.GetSkill(slug);
        if (existing is not null && !existing.IsCatalogOnly)
        {
            if (string.IsNullOrWhiteSpace(expectedHash))
                throw new ArgumentException($"Skill '{slug}' already exists. Read it with get_skill and pass its content_hash as expected_hash to update it " +
                    "(or choose another name for a new skill). Nothing was written.");
            if (appearance is not null && args.All(field => field.Key is "name" or "expected_hash" or "appearance"))
            {
                var current = await _syncEngine.EditAppearanceAsync(slug, expectedHash, appearance, ct).ConfigureAwait(false);
                return SaveResult(current, "updated", "Badge updated. Skill content and delivery unchanged.", null);
            }
            var saved = await _syncEngine.EditSkillAsync(slug, updated =>
            {
                if (args["title"] is { } title) updated.Title = title.GetValue<string>().Trim();
                if (args["description"] is { } description) updated.Description = description.GetValue<string>().Trim();
                if (args["when_to_use"] is { } when) updated.WhenToUse = when.GetValue<string>().Trim();
                if (args["summary_short"] is { } summary) updated.SummaryShort = summary.GetValue<string>().Trim();
                if (args["instructions_markdown"] is { } body) updated.InstructionsMarkdown = body.GetValue<string>().Trim();
                if (args["tags"] is { } tags) updated.Tags = ReadTags(tags);
                if (args["allowed_tools"] is { } tools) updated.Targets.Claude.AllowedTools = ReadStringList(tools);
                foreach (var (path, content) in files)
                {
                    if (content is null) updated.SupportingFiles.Remove(path);
                    else updated.SupportingFiles[path] = content;
                }
            }, "mcp:save_skill", ct, null, expectedHash).ConfigureAwait(false);
            return SaveResult(saved, "updated", $"Skill '{saved.Name}' updated and synced.", appearance);
        }

        var model = new CanonicalSkillModel
        {
            Name = slug,
            Title = args["title"]?.GetValue<string>()?.Trim() ?? CanonicalSkillModel.HumanizeSlug(slug),
            Version = "1.0.0",
            SourceCategory = "user",
            OriginProvider = "My Skill",
            Description = (args["description"]?.GetValue<string>()
                ?? throw new ArgumentException("A new skill needs a description (trigger + pointer).")).Trim(),
            WhenToUse = args["when_to_use"]?.GetValue<string>()?.Trim() ?? string.Empty,
            SummaryShort = args["summary_short"]?.GetValue<string>()?.Trim() ?? string.Empty,
            InstructionsMarkdown = (args["instructions_markdown"]?.GetValue<string>()
                ?? throw new ArgumentException("A new skill needs instructions_markdown.")).Trim(),
            Tags = ReadTags(args["tags"])
        };
        if (ReadStringList(args["allowed_tools"]) is { Count: > 0 } allowed) model.Targets.Claude.AllowedTools = allowed;
        foreach (var (path, content) in files)
        {
            if (content is not null && !model.SupportingFiles.TryAdd(path, content))
                throw new ArgumentException($"Duplicate companion file '{path}'.");
        }

        var created = await _syncEngine.CreateSkillAsync(model, "mcp:save_skill", ct).ConfigureAwait(false);
        return SaveResult(created, "created", $"Skill '{created.Name}' created and synced to every enabled AI tool.", appearance);
    }

    private static string SaveResult(CanonicalSkillModel skill, string status, string message, Action<string>? appearance)
    {
        try { appearance?.Invoke(skill.Name); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // A sidecar failure cannot roll back a completed skill save. Return the new hash for a badge-only retry.
            message += " The badge could not be saved. Retry with appearance and the returned content_hash.";
            status = "appearance_failed";
        }
        return JsonSerializer.Serialize(new
        {
            status, name = skill.Name, revision = skill.Revision, content_hash = ContentHasher.ComputeContentHash(skill), message
        }, IndentedJson);
    }

    private Action<string>? PrepareAppearance(JsonObject? input)
    {
        if (input is null) return null;
        if (input.Count == 1)
        {
            if (input["reset"]?.GetValue<bool>() == true || input["initials"]?.GetValue<bool>() == true)
                return key => _appearance.Reset(key);
            if (input["icon"]?.GetValue<string>() is { } icon) return key => _appearance.SetIcon(key, icon);
            if (input["image"]?.GetValue<string>() is { } image)
            {
                SkillAppearanceService.DecodeImage(image, out _); // Validate before writing any skill content.
                return key => _appearance.SetImage(key, image);
            }
        }
        throw new ArgumentException("Choose exactly one appearance: icon, image, initials true or reset true.");
    }

    /// <summary>
    /// Scope and per-tool delivery for a selection of skills. Enabling a tool for a built-in template activates the
    /// template first (it stays a template and keeps its catalog link).
    /// </summary>
    private async Task<string> ExecuteSetSkillDeliveryAsync(JsonObject args, CancellationToken ct)
    {
        var scope = args["scope"]?.GetValue<string>();
        var providers = new List<(ProviderType Provider, bool Enabled)>();
        if (args["providers"] is JsonObject requested)
        {
            foreach (var (key, value) in requested)
                providers.Add((ProviderRegistry.TargetType(key) ?? throw new ArgumentException($"Unknown AI tool '{key}'."), value!.GetValue<bool>()));
        }
        if (scope is null && providers.Count == 0) throw new ArgumentException("Give scope and/or providers.");
        var names = ResolveSkillSelection(args, required: true);
        var before = ContextBudget.Calculate(_syncEngine.ListLibraryWithContents()).Tokens;

        var activated = new List<string>();
        var toolChanges = new List<object>();
        var skipped = new List<object>();
        if (providers.Count > 0)
        {
            for (var index = 0; index < names.Count; index++)
            {
                var name = names[index];
                var current = _syncEngine.GetSkill(name);
                if (current is null || current.IsCatalogOnly)
                {
                    var template = _syncEngine.ListSkills().FirstOrDefault(skill => skill.IsCatalogOnly &&
                        (string.Equals(skill.CatalogId, name, StringComparison.OrdinalIgnoreCase) || string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase)));
                    if (template is null) { skipped.Add(new { name, reason = "not in your library" }); continue; }
                    if (!providers.Any(item => item.Enabled)) { skipped.Add(new { name, reason = "a built-in template that is not active" }); continue; }
                    current = await _syncEngine.MaterializeCatalogSkillAsync(template.CatalogId ?? template.Name, null, true, "mcp:set_skill_delivery", ct)
                        .ConfigureAwait(false);
                    activated.Add(current.Name);
                    names[index] = name = current.Name;
                }
                var saved = await _syncEngine.EditSkillAsync(name, model =>
                {
                    foreach (var (provider, enabled) in providers) model.SetEnabledFor(provider, enabled);
                }, "mcp:set_skill_delivery", ct).ConfigureAwait(false);
                toolChanges.Add(new
                {
                    name = saved.Name,
                    enabled = new
                    {
                        claude = saved.Targets.Claude.Enabled, gemini = saved.Targets.Gemini.Enabled,
                        codex = saved.Targets.Codex.Enabled
                    }
                });
            }
        }

        ScopeChangeResult? scopeResult = null;
        if (scope is not null)
            scopeResult = await _syncEngine.SetScopeAsync(names, scope, "mcp:set_skill_delivery", ct).ConfigureAwait(false);
        var after = ContextBudget.Calculate(_syncEngine.ListLibraryWithContents());
        return JsonSerializer.Serialize(new
        {
            status = (scopeResult?.Changed.Count ?? 0) > 0 || toolChanges.Count > 0 ? "updated" : "unchanged",
            scope = scopeResult is null ? null : new { scopeResult.Scope, scopeResult.Changed, scopeResult.Unchanged, scopeResult.Skipped },
            ai_tools = toolChanges.Count > 0 ? toolChanges : null,
            activated_templates = activated.Count > 0 ? activated : null,
            skipped = skipped.Count > 0 ? skipped : null,
            always_loaded_tokens_before = before,
            always_loaded_tokens_after = after.Tokens,
            budget_state = after.State,
            message = scopeResult?.Scope == CanonicalSkillModel.ScopeProject
                ? "These skills left the tools' global folders. Enable them for a repository with configure_project."
                : null
        }, SnakeJson);
    }
    private async Task<string> ExecuteDeleteSkillAsync(JsonObject args, CancellationToken ct)
    {
        var rawName = args["name"]?.GetValue<string>()
            ?? throw new ArgumentException("Parameter 'name' is required.");
        var slug = rawName;

        var deleted = await _syncEngine.DeleteSkillDirectAsync(slug, "mcp:delete_skill", ct).ConfigureAwait(false);
        if (!deleted)
        {
            throw new KeyNotFoundException($"Skill '{slug}' was not found.");
        }

        return JsonSerializer.Serialize(new
        {
            status = "deleted",
            name = slug,
            message = $"Skill '{slug}' removed from canonical store and all AI providers."
        }, IndentedJson);
    }

    private async Task<string> ExecuteSearchCommunitySkillsAsync(JsonObject args, CancellationToken ct)
    {
        var query = args["query"]?.GetValue<string>();
        var repo = args["repo"]?.GetValue<string>();
        var source = args["source"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "all";
        var (limit, offset) = ReadPage(args, 50, 200);

        CommunityBrowseResult browse;
        if (!string.IsNullOrWhiteSpace(repo))
        {
            browse = await _importer.BrowseRepositoryAsync(repo, query, ct).ConfigureAwait(false);
        }
        else if (source is "skills.sh" or "skillssh")
        {
            browse = await _importer.BrowseRepositoryAsync(SkillsShDirectory.SourceId, query, ct).ConfigureAwait(false);
        }
        else if (source == "catalog")
        {
            browse = await _importer.BrowseRepositoryAsync("local/catalog", query, ct).ConfigureAwait(false);
        }
        else
        {
            browse = await _importer.SearchCommunityAsync(query, ct).ConfigureAwait(false);
            if (source == "curated")
            {
                browse = browse with
                {
                    Skills = browse.Skills.Where(skill => skill.Source != SkillsShDirectory.SourceId && skill.Repo != "local/catalog").ToList()
                };
            }
        }

        var rows = FilterKind(browse.Skills, args["kind"]?.GetValue<string>());
        var page = rows.Skip(offset).Take(limit).ToList();
        return JsonSerializer.Serialize(new
        {
            count = rows.Count,
            returned = page.Count,
            offset,
            has_more = offset + page.Count < rows.Count,
            searched = string.IsNullOrWhiteSpace(repo)
                ? source switch
                {
                    "skills.sh" or "skillssh" => new[] { "skills.sh" },
                    "catalog" => new[] { "local/catalog" },
                    "curated" => SkillImporterService.GetCuratedRepositories().Select(item => item.Repo).ToArray(),
                    _ => new[] { "skills.sh", "local/catalog" }.Concat(SkillImporterService.GetCuratedRepositories().Select(item => item.Repo)).ToArray()
                }
                : [browse.Repository?.Repo ?? repo],
            still_indexing = browse.PendingSources ?? [],
            repository = browse.Repository,
            curated_repositories = SkillImporterService.GetCuratedRepositories(),
            next_step = page.Count > 0
                ? "Call preview_community_skill with a result's repo, path and git_ref to read it before importing."
                : "Try other keywords, a specific repo, or source 'skills.sh'.",
            skills = page
        }, IndentedJson);
    }

    private async Task<string> ExecuteBrowseCommunityRepoAsync(JsonObject args, CancellationToken ct)
    {
        var repo = args["repo"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(repo)) throw new ArgumentException("Parameter 'repo' is required, for example 'anthropics/skills'.");
        var (limit, offset) = ReadPage(args, 100, 500);
        var browse = await _importer.BrowseRepositoryAsync(repo, args["query"]?.GetValue<string>(), ct).ConfigureAwait(false);
        var rows = FilterKind(browse.Skills, args["kind"]?.GetValue<string>());
        var page = rows.Skip(offset).Take(limit).ToList();
        return JsonSerializer.Serialize(new
        {
            repository = browse.Repository,
            count = rows.Count,
            returned = page.Count,
            offset,
            has_more = offset + page.Count < rows.Count,
            by_kind = rows.GroupBy(row => row.Kind).ToDictionary(group => group.Key, group => group.Count()),
            bundles = rows.Count(row => row.FileCount > 0),
            next_step = "Call preview_community_skill with an entry's repo, path and git_ref to read its SKILL.md and files.",
            skills = page.Select(row => new
            {
                row.Slug, row.Title, row.Description, row.Kind, row.Group, row.Repo, row.Path, row.GitRef,
                companion_files = row.FileCount, files_known = row.FilesKnown, row.IsInstalled, row.ExistingName, row.Topic
            })
        }, StructuredJson);
    }

    private async Task<string> ExecutePreviewCommunitySkillAsync(JsonObject args, CancellationToken ct)
    {
        var repo = args["repo"]?.GetValue<string>();
        var path = args["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Parameters 'repo' and 'path' are required. Use the values from find_community_skills.");
        var gitRef = args["git_ref"]?.GetValue<string>();
        var preview = await _importer.PreviewCommunitySkillAsync(repo, path, string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef, ct).ConfigureAwait(false);
        var maxChars = Math.Clamp(args["max_chars"]?.GetValue<int>() ?? 60000, 1000, 200000);
        var file = args["file"]?.GetValue<string>();
        var includeFiles = args["include_files"]?.GetValue<bool>() ?? false;

        async Task<string> ReadFile(string relative) =>
            await _importer.ReadPreviewFileAsync(preview.Repo, preview.Path, preview.Revision, relative, ct).ConfigureAwait(false);

        string? requestedText = null;
        if (!string.IsNullOrWhiteSpace(file))
        {
            if (!preview.SupportingPaths.Contains(file, StringComparer.Ordinal))
                throw new ArgumentException($"'{file}' is not part of this skill. Choose one of: {string.Join(", ", preview.SupportingPaths.Take(30))}.");
            requestedText = await ReadFile(file).ConfigureAwait(false);
        }
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        if (includeFiles)
        {
            var budget = 200 * 1024;
            foreach (var relative in preview.SupportingPaths.Take(20))
            {
                if (budget <= 0) break;
                try
                {
                    var text = await ReadFile(relative).ConfigureAwait(false);
                    contents[relative] = text.Length > budget ? text[..budget] + "\n… (truncated)" : text;
                    budget -= text.Length;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or KeyNotFoundException or ArgumentException or CommunitySourceException)
                {
                    contents[relative] = "(could not read: " + error.Message + ")";
                }
            }
        }

        var instructions = preview.InstructionsMarkdown.Length > maxChars
            ? preview.InstructionsMarkdown[..maxChars] + "\n… (truncated; raise max_chars to read more)"
            : preview.InstructionsMarkdown;
        return JsonSerializer.Serialize(new
        {
            preview.Slug, preview.Title, preview.Repo, preview.Path, preview.Variants, preview.Source, revision = preview.Revision, preview.License,
            preview.Kind, preview.Description, preview.WhenToUse,
            bundle = new
            {
                total_files = preview.SupportingPaths.Count + 1,
                is_single_file = preview.SupportingPaths.Count == 0,
                main_file = preview.Path.Split('/')[^1],
                companion_files = preview.SupportingPaths,
                not_importable = preview.ExcludedPaths ?? []
            },
            script_review = preview.Scripts ?? [],
            already_in_library = preview.IsInstalled, preview.ExistingName, preview.NameExists,
            instructions_markdown = instructions,
            file = requestedText is null ? null : new { path = file, text = requestedText },
            files = includeFiles ? contents : null,
            next_step = preview.IsInstalled
                ? "This skill is already in the library as '" + (preview.ExistingName ?? preview.Slug) + "'."
                : "To import, call import_skill with repo '" + preview.Repo + "', path '" + preview.Path + "' and revision '" + preview.Revision + "'."
        }, StructuredJson);
    }

    private static (int Limit, int Offset) ReadPage(JsonObject args, int fallback, int maximum)
    {
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? fallback, 1, maximum);
        var offset = Math.Max(0, args["offset"]?.GetValue<int>() ?? 0);
        return (limit, offset);
    }

    private static List<CommunitySkillSummary> FilterKind(IEnumerable<CommunitySkillSummary> rows, string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? rows.ToList()
            : rows.Where(row => string.Equals(row.Kind, kind.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (kind.Trim().Equals("doc", StringComparison.OrdinalIgnoreCase) && row.Group == "docs")).ToList();

    private static readonly JsonSerializerOptions StructuredJson = new(CompactJson)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    /// <summary>Tier-1 AI tools found on this PC: what an import syncs to unless the caller says otherwise.</summary>
    private IReadOnlyList<string> DetectedDefaultProviders() =>
        ProviderRegistry.SkillTargets.Where(_discovery.IsInstalled).Select(provider => provider.Key).ToArray();

    /// <summary>search_community_skills and browse_community_repo in one tool: a repo lists (or searches) that repository.</summary>
    private Task<string> ExecuteFindCommunitySkillsAsync(JsonObject args, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(args["repo"]?.GetValue<string>())
            ? ExecuteSearchCommunitySkillsAsync(args, ct)
            : ExecuteBrowseCommunityRepoAsync(args, ct);

    /// <summary>
    /// Imports one community skill and places it (scope, projects, tags) in the same call. A skill with scripts is
    /// imported only after confirm_scripts; the confirmation answer carries the resolved commit, and a call with that
    /// revision imports exactly that commit even if the repository moved on in between.
    /// </summary>
    private async Task<string> ExecuteImportSkillAsync(JsonObject args, CancellationToken ct)
    {
        var source = args["source"]?.GetValue<string>();
        var repo = args["repo"]?.GetValue<string>();
        var path = args["path"]?.GetValue<string>();
        var revision = args["revision"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Give source, or repo and path from find_community_skills.");
        if (string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path is required with repo.");
        var confirmScripts = args["confirm_scripts"]?.GetValue<bool>() ?? false;
        IReadOnlyList<string> providers = args["providers"] is JsonArray ? ReadStringList(args["providers"]) : DetectedDefaultProviders();
        // Validated before anything is downloaded, so a wrong project or tag never leaves a half-placed import behind.
        var placement = ReadImportPlacement(args);
        var global = (placement.Scope ?? CanonicalSkillModel.ScopeGlobal) == CanonicalSkillModel.ScopeGlobal;

        var catalog = source?.Trim().StartsWith("local/", StringComparison.OrdinalIgnoreCase) == true;
        if (catalog && args["providers"] is not JsonArray) providers = [];
        var confirmSkipped = args["confirm_skipped"]?.GetValue<bool>() ?? false;
        var selection = string.IsNullOrWhiteSpace(source)
            ? new SkillImportSelection(Repo: repo, Path: path, GitRef: string.IsNullOrWhiteSpace(revision) ? null : revision)
            : new SkillImportSelection(Source: source?.Trim());
        var plan = await _importer.PrepareImportAsync(selection, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(revision) && !string.Equals(plan.Revision, revision, StringComparison.OrdinalIgnoreCase))
        {
            if (plan.Repository is null)
                throw new ArgumentException($"This source changed since revision {revision} was reviewed. Preview it again.");
            plan = await _importer.PrepareImportAsync(new SkillImportSelection(Repo: plan.Repository, Path: plan.Path, GitRef: revision), ct).ConfigureAwait(false);
            if (!string.Equals(plan.Revision, revision, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Revision {revision} could not be pinned (resolved {plan.Revision}). Nothing was imported.");
        }
        var stars = plan.Repository is { } repository ? await _importer.GetStarsAsync(repository, ct).ConfigureAwait(false) : null;
        var scripts = plan.Scripts ?? [];
        var pinned = !string.IsNullOrWhiteSpace(revision);
        if (ImportReview.MissingApproval(scripts, plan.SkippedFiles, pinned && confirmScripts, pinned && confirmSkipped) is not null)
        {
            // Hands-free confirmation: the assistant asks in chat, then calls again with confirm_scripts and this revision.
            var starsText = stars is { } count ? " (★ " + count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " stars)" : string.Empty;
            var risky = scripts.SelectMany(script => script.Concerns).Distinct().Take(5).ToArray();
            var where = placement.Projects.Count > 0
                ? " as Project-only for " + string.Join(", ", placement.Projects.Select(project => project.Label))
                : !global ? " with scope " + placement.Scope
                : providers.Count > 0 ? " and sync it to " + string.Join(", ", providers) : string.Empty;
            var question = "This skill from " + (plan.Repository ?? source ?? repo) + starsText + " contains " + scripts.Count +
                " item(s) to review (scripts, shell commands or hidden characters): " + string.Join(", ", scripts.Take(8).Select(script => script.Path)) +
                (risky.Length > 0 ? " (warnings: " + string.Join("; ", risky) + ")" : string.Empty) +
                (plan.SkippedFiles.Count > 0 ? ". Excluded: " + string.Join("; ", plan.SkippedFiles) : string.Empty) +
                ". Do you want me to import it" + where + " anyway?";
            return JsonSerializer.Serialize(new
            {
                status = "needs_confirmation",
                skill = plan.Name,
                title = plan.Title,
                repository = plan.Repository,
                stars,
                license = plan.License,
                revision = plan.Revision,
                scripts = scripts.Select(script => new { path = script.Path, language = script.Language, risk_flags = script.Concerns }),
                skipped_files = plan.SkippedFiles,
                would_sync_to = global ? providers : [],
                would_apply = placement.Describe(),
                ask_user = question,
                next_step = "If the user agrees, call import_skill again with the same arguments plus revision: '" + plan.Revision +
                    "'" + (scripts.Count > 0 ? ", confirm_scripts: true" : "") +
                    (plan.SkippedFiles.Count > 0 ? ", confirm_skipped: true" : "") + "."
            }, StructuredJson);
        }
        var receipt = await _importer.ApplyReviewedImportAsync(plan.PlanId,
            new SkillImportApplyRequest(plan.Revision, args["name"]?.GetValue<string>() ?? (catalog ? plan.Name + "-copy" : null),
                providers, placement.Scope, placement.Tags, confirmScripts, confirmSkipped), ct).ConfigureAwait(false);
        var saved = receipt.Skill;
        var report = new Dictionary<string, object?>
        {
            ["status"] = "imported",
            ["imported_count"] = 1,
            ["stored_files"] = receipt.StoredFiles,
            ["skipped_files"] = receipt.SkippedFiles,
            ["skills"] = new[] { new { name = saved.Name, title = saved.GetEffectiveTitle(), origin = saved.OriginProvider } },
            // Scope decides delivery: a Project-only skill keeps its provider choices for later but reaches no global folder.
            ["synced_to"] = saved.Scope == CanonicalSkillModel.ScopeGlobal ? providers : Array.Empty<string>(),
            ["repository"] = plan.Repository,
            ["stars"] = stars,
            ["revision"] = plan.Revision
        };
        var placed = await CompleteImportPlacementAsync([saved.Name], placement, appliedAtImport: true, ct).ConfigureAwait(false);
        foreach (var (key, value) in placed) report[key] = value;
        var title = saved.GetEffectiveTitle();
        report["message"] = saved.Scope switch
        {
            CanonicalSkillModel.ScopeProject => "Imported '" + title + "' as Project-only" +
                (placement.Projects.Count > 0 ? " for " + string.Join(", ", placement.Projects.Select(project => project.Label)) : string.Empty) + ".",
            CanonicalSkillModel.ScopeOff => "Imported '" + title + "' with scope off: it is not delivered to any AI tool.",
            _ => providers.Count > 0
                ? "Imported '" + title + "' and synced it to " + string.Join(", ", providers) + "."
                : "Imported '" + title + "' into SkillDial without syncing it to any AI tool."
        };
        AddUntaggedHint(report, saved.Name);
        return SerializeReport(report, IndentedJson);
    }
    private void AddUntaggedHint(Dictionary<string, object?> report, params string[] names)
    {
        var hint = UntaggedImportHint(names.Select(name => _syncEngine.GetSkill(name)).OfType<CanonicalSkillModel>());
        report["untagged"] = hint?.Skills;
        report["tag_hint"] = hint?.Hint;
    }

    private static string SerializeReport(Dictionary<string, object?> report, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(report.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value), options);

    /// <summary>Imported skills without tags, with the one-line rule the assistant follows: reuse fitting tags directly, ask only before inventing one.</summary>
    internal static (IReadOnlyList<string> Skills, string Hint)? UntaggedImportHint(IEnumerable<CanonicalSkillModel> imported)
    {
        var untagged = imported.Where(skill => skill.Tags.Count == 0).Select(skill => skill.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (untagged.Count == 0) return null;
        return (untagged, "These imported skills have no tags. Check list_tags: when existing tags clearly fit, add them right away with " +
            "manage_tags (action add) and mention it in one line; ask the user only before inventing a brand-new tag. " +
            "Next time pass tags in the import call itself.");
    }

    /// <summary>Connected AI tools and library counts, reported by audit.</summary>
    private object SyncStatus()
    {
        var allSkills = _syncEngine.ListSkills();
        return new
        {
            canonical_skills_root = _discovery.CanonicalSkillsRoot,
            counts = new
            {
                my_skills = allSkills.Count(s => string.Equals(s.SourceCategory, "user", StringComparison.OrdinalIgnoreCase)),
                active_and_synced = _syncEngine.ListSkills(category: "synced").Count,
                templates = allSkills.Count(s => string.Equals(s.SourceCategory, "template", StringComparison.OrdinalIgnoreCase)),
                total_discovered = allSkills.Count
            },
            ai_tools = _discovery.DiscoverProviders()
                .Where(p => p.Provider != ProviderType.Canonical && p.IsInstalled)
                .Select(p => new { provider = p.Provider.ToString().ToLowerInvariant(), skills_directory = p.SkillsRootDirectory }),
            recent_activity = _syncEngine.GetRecentActivity().Reverse().Take(5)
        };
    }
}
