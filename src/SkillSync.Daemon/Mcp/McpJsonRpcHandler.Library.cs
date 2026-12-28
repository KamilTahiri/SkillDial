using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Mcp;

/// <summary>Library-wide tools: context budget, scope, Skill Doctor for the whole library, trigger tester and project workspaces.</summary>
public sealed partial class McpJsonRpcHandler
{
    /// <summary>Skill Doctor for one skill, or for the whole library with the always-loaded budget and connected AI tools.</summary>
    private string ExecuteAudit(JsonObject args)
    {
        if (args["skill"]?.GetValue<string>() is { Length: > 0 } name)
        {
            var skill = _syncEngine.GetSkill(name) ?? throw new KeyNotFoundException($"Skill '{name}' was not found.");
            return JsonSerializer.Serialize(SkillDoctor.Lint(skill, _syncEngine.ListSkills()), IndentedJson);
        }
        var report = LibraryDoctor.Audit(_syncEngine.ListLibraryWithContents());
        var budget = ContextBudget.Calculate(_syncEngine.ListLibraryWithContents());
        var all = args["include_clean_skills"]?.GetValue<bool>() ?? false;
        return JsonSerializer.Serialize(new
        {
            report.Score, report.SkillsChecked, report.Errors, report.Warnings,
            budget = new
            {
                budget.Tokens, budget.ProviderTokens, budget.State, budget.Message, budget.SafeTokens, budget.LimitTokens,
                budget.GlobalSkills, budget.ProjectOnlySkills, budget.OffSkills,
                packs = budget.Packs.Select(pack => new { pack.Pack, pack.Label, pack.Tokens, pack.GlobalSkills, pack.ProjectOnlySkills }),
                next_step = budget.State == "ok" ? null
                    : "Suggest making niche packs Project-only: set_skill_delivery (scope: project, sources: [<pack>]), then configure_project per repository."
            },
            collisions = report.Collisions,
            missing_references = report.MissingReferences,
            // SkillDial 2.0 stopped writing some folders; copies there that someone edited were left in place.
            retired_copies_kept = _syncEngine.RetiredCopies is { Kept.Count: > 0 } retired ? retired.Kept : null,
            skills = report.Skills.Where(skill => all || skill.Findings.Count > 0).Select(skill => new
            {
                skill.Name, skill.Score, skill.Scope, skill.Pack,
                findings = skill.Findings.Select(finding => new { finding.Severity, finding.Code, finding.Message })
            }),
            status = SyncStatus()
        }, SnakeJson);
    }

    private string ExecuteTestSkillTrigger(JsonObject args)
    {
        var prompt = args["prompt"]?.GetValue<string>() ?? throw new ArgumentException("prompt is required.");
        var result = TriggerTester.Rank(prompt, _syncEngine.ListLibraryWithContents(),
            args["include_project_only"]?.GetValue<bool>() ?? false, (int)Math.Clamp(args["limit"]?.GetValue<long>() ?? 5, 1, 20));
        return JsonSerializer.Serialize(result, SnakeJson);
    }

    /// <summary>list_projects without arguments; inspect_project_skills with a path or project.</summary>
    private string ExecuteInspectProjects(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>();
        var reference = args["project"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(reference)) return ExecuteListProjects();
        // A project name instead of a folder ("billing-api"): an agent started outside the project can still inspect it.
        if (!string.IsNullOrWhiteSpace(reference) || !Path.IsPathFullyQualified(path!.Trim().Trim('"')))
        {
            var name = string.IsNullOrWhiteSpace(reference) ? path! : reference;
            path = (Workspaces.FindByNameOrId(name) ?? throw new ArgumentException(
                $"No project matches '{name}'. inspect_projects without arguments lists every project with its id, name and path.")).Path;
        }
        return JsonSerializer.Serialize(Workspaces.Inspect(path!), SnakeJson);
    }

    private string ExecuteListProjects()
    {
        try { Workspaces.FollowMovedFoldersAsync().GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        var all = Workspaces.List();
        return JsonSerializer.Serialize(new
        {
            // Linked directories are listed under their project (directories), never as projects of their own.
            projects = all.Where(project => project.Follows is null).Select(project => new
            {
                project.Id, project.Name, project.Path, project.Exists, directories = DirectoriesOf(project, all),
                folder_state = project.FolderState == "ok" ? null : project.FolderState, moved_to = project.MovedTo, moved_from = project.MovedFrom,
                skills = project.Delivered ?? project.Skills, followed_tags = project.Tags is { Count: > 0 } ? project.Tags : null,
                from_tags = FromTags(project), excluded = project.Exclude is { Count: > 0 } ? project.Exclude : null,
                project.Targets, project.KeepLocal, project.GitRepo,
                project.Umbrella, project.Children, also_global = project.AlsoGlobal, served_by_umbrella = project.ServedByUmbrella, project.MissingSkills, project.OffSkills, project.LastSyncedAt,
                issues = project.Issues, shared_with = project.SharedWith
            }),
            targets = WorkspaceTargets.All,
            hint = "Choose skills (or whole tag/source packs) for a repository with configure_project. " +
                "Outside a project folder: inspect the project the user means (inspect_projects with project: its name) and load its skills with get_skill."
        }, SnakeJson);
    }

    /// <summary>
    /// The linked directories of a project (2.2), each with its own folder settings and state; null for a single-folder
    /// project. <paramref name="project"/> may be any directory: the list names every other one.
    /// </summary>
    private static object[]? DirectoriesOf(WorkspaceStatus project, IReadOnlyList<WorkspaceStatus> all)
    {
        var root = project.Follows ?? project.Id;
        // Primary first, then linked directories in the order they were listed.
        var members = all.Where(item => item.Id == root || item.Follows == root).OrderBy(item => item.Id == root ? 0 : 1).ToList();
        if (members.Count < 2) return null;
        return members.Select(item => (object)new
        {
            item.Id, item.Path, primary = item.Follows is null ? true : (bool?)null, item.Umbrella, item.Children,
            folder_state = item.FolderState == "ok" ? null : item.FolderState, moved_to = item.MovedTo,
            files_written = item.FileCount, issues = item.Issues.Count > 0 ? item.Issues : null
        }).ToArray();
    }

    /// <summary>Skills a project receives through a followed tag, with the tags that deliver each; null when none.</summary>
    private static Dictionary<string, IReadOnlyList<string>>? FromTags(WorkspaceStatus project)
    {
        var viaTags = (project.DeliveredBy ?? new Dictionary<string, IReadOnlyList<string>>())
            .Where(item => item.Value.Any(reason => reason.StartsWith('#')))
            .ToDictionary(item => item.Key, item => (IReadOnlyList<string>)item.Value.Where(reason => reason.StartsWith('#')).ToList(), StringComparer.OrdinalIgnoreCase);
        return viaTags.Count > 0 ? viaTags : null;
    }

    /// <summary>
    /// create_project and set_project_skills in one tool: a folder that is not a project yet is registered (with its umbrella
    /// hint and .git boundary warnings), an existing one gets its skills and folder settings changed.
    /// </summary>
    private async Task<string> ExecuteConfigureProjectAsync(JsonObject args, CancellationToken ct)
    {
        var path = args["path"]?.GetValue<string>() ?? throw new ArgumentException("path is required: the project folder.");
        var mode = args["mode"]?.GetValue<string>() ?? "add";
        var targets = args["targets"] is JsonArray ? ReadStringList(args["targets"]) : null;
        var keepLocal = args["keep_local"]?.GetValue<bool>();
        var umbrella = args["umbrella"]?.GetValue<bool>();
        // A folder moved to another drive (or copied): point the existing project at its new folder first.
        WorkspaceStatus? relocated = null;
        if (args["previous_path"]?.GetValue<string>() is { Length: > 0 } previousPath)
        {
            var previous = Workspaces.FindByPath(previousPath) ?? throw new ArgumentException(
                $"No project is registered at '{previousPath}'. inspect_projects lists every project with its path.");
            relocated = await Workspaces.RelocateAsync(previous.Id, path, ct).ConfigureAwait(false);
        }
        // follow (default): tags become subscriptions, so skills that get the tag later arrive too. once: copy today's matches.
        var tagMode = (args["tag_mode"]?.GetValue<string>() ?? "follow").Trim().ToLowerInvariant();
        if (tagMode is not ("follow" or "once")) throw new ArgumentException("tag_mode must be follow or once.");
        var requestedTags = ReadStringOrList(args, "tag", "tags").Select(SyncEngine.NormalizeTag).Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var hasSources = ReadStringOrList(args, "source", "sources").Count > 0;
        // Tags combined with sources select their intersection, which cannot be followed: those stay a one-time selection.
        List<string>? follow = tagMode == "follow" && !hasSources && requestedTags.Count > 0 ? requestedTags : null;
        var selection = args;
        if (follow is not null)
        {
            selection = (JsonObject)args.DeepClone();
            selection.Remove("tag");
            selection.Remove("tags");
        }
        // + Add directory: the folder joins an existing project (linked directory) before any skill change, which then applies to the whole project.
        WorkspaceStatus? joined = null;
        if (args["join_project"]?.GetValue<string>() is { Length: > 0 } joinRef)
        {
            var target = Workspaces.FindByNameOrId(joinRef) ??
                (Path.IsPathFullyQualified(joinRef.Trim().Trim('"')) ? Workspaces.FindByPath(joinRef) : null) ??
                throw new ArgumentException($"No project matches '{joinRef}'. inspect_projects without arguments lists every project with its id, name and path.");
            var full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');
            if (!Directory.Exists(full))
            {
                if (args["create_folder"]?.GetValue<bool>() != true) throw new ArgumentException("That folder does not exist: " + full + ". Pass create_folder: true to create it.");
                Workspaces.CheckProjectPath(Path.GetDirectoryName(full) ?? full);
                Directory.CreateDirectory(full);
            }
            joined = await Workspaces.AddDirectoryAsync(target.Follows ?? target.Id, full, umbrella, ct).ConfigureAwait(false);
            umbrella = null;
        }
        var existing = Workspaces.FindByPath(path);
        var followMatches = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in follow ?? [])
        {
            // A typo never silently subscribes to nothing; unfollowing a tag the project follows works even when no skill has it any more.
            var count = _syncEngine.SelectPack(tag, null).Count;
            var unfollowing = mode == "remove" && existing?.Tags?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true;
            if (count == 0 && !unfollowing) throw new ArgumentException($"No library skills have the tag '{tag}'. list_tags shows the tags in use.");
            followMatches["tag:" + tag] = count;
        }
        // Registering a folder, or changing only folder settings (umbrella mode, Keep local, targets), needs no skill names.
        var settingsOnly = existing is null || umbrella is not null || keepLocal is not null || targets is not null || follow is not null;
        var names = ResolveSkillSelection(selection, required: false, out var matched);
        foreach (var (key, count) in followMatches) matched[key] = count;
        if (existing is not null && names.Count == 0 && !settingsOnly && mode != "replace")
        {
            // Registering a folder twice is idempotent: report the project as it is (or as it was just relocated).
            return JsonSerializer.Serialize(new
            {
                status = joined is not null ? "joined" : relocated is not null ? "relocated" : "unchanged",
                relocated_from = relocated?.MovedFrom,
                project = new
                {
                    existing.Id, existing.Name, existing.Path, skills = existing.Delivered ?? existing.Skills,
                    followed_tags = existing.Tags is { Count: > 0 } ? existing.Tags : null, existing.Targets, existing.KeepLocal, existing.GitRepo,
                    also_global = existing.AlsoGlobal, existing.Issues, existing.Umbrella, existing.Children, shared_with = existing.SharedWith,
                    directories = DirectoriesOf(existing, Workspaces.List())
                },
                message = joined is not null
                    ? $"This folder is now a directory of the project {existing.Name}: it gets the same skills, followed tags and exclusions, and keeps its own umbrella and Git settings."
                    : relocated is not null
                    ? "The project now uses this folder. Its skills, followed tags and settings were kept, and its copies were checked."
                    : "This folder is already a SkillDial project. Name skills, tags or sources to change its skills."
            }, SnakeJson);
        }
        ScopeChangeResult? scope = null;
        var scoped = follow is null ? names : names.Concat(follow.SelectMany(tag => _syncEngine.SelectPack(tag, null)).Select(skill => skill.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (args["make_project_only"]?.GetValue<bool>() == true && mode != "remove" && scoped.Count > 0)
            scope = await _syncEngine.SetScopeAsync(scoped, CanonicalSkillModel.ScopeProject, "mcp:configure_project", ct).ConfigureAwait(false);

        WorkspaceStatus project;
        ProjectLocation? location = null;
        var before = (existing?.Delivered ?? existing?.Skills)?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existing is null)
        {
            if (mode == "remove") names = [];
            var created = await Workspaces.CreateAsync(path, args["name"]?.GetValue<string>(), names, targets, keepLocal,
                args["create_folder"]?.GetValue<bool>() ?? false, ct, umbrella, mode == "remove" ? null : follow).ConfigureAwait(false);
            project = created.Project;
            location = created.Location;
        }
        else
        {
            project = await Workspaces.SetSkillsByPathAsync(path, names, mode, targets, keepLocal, ct, umbrella, follow).ConfigureAwait(false);
        }
        var delivered = project.Delivered ?? project.Skills;
        return JsonSerializer.Serialize(new
        {
            status = existing is null ? "created" : "synced",
            relocated_from = relocated?.MovedFrom,
            project = new
            {
                project.Id, project.Name, project.Path, skills = delivered, followed_tags = project.Tags is { Count: > 0 } ? project.Tags : null,
                from_tags = FromTags(project), excluded = project.Exclude is { Count: > 0 } ? project.Exclude : null,
                project.Targets, project.KeepLocal, project.GitRepo,
                files_written = project.FileCount, also_global = project.AlsoGlobal, project.Issues, project.Umbrella, project.Children, shared_with = project.SharedWith,
                directories = DirectoriesOf(project, Workspaces.List())
            },
            joined = joined is not null ? true : (bool?)null,
            mode,
            tag_mode = requestedTags.Count > 0 ? (follow is not null ? "follow" : "once") : null,
            selected = names.Count > 0 && matched.Count > 0 ? names : null,
            matched = matched.Count > 0 ? matched : null,
            added = delivered.Where(skill => !before.Contains(skill)).ToList(),
            removed = before.Where(skill => !delivered.Contains(skill, StringComparer.OrdinalIgnoreCase)).OrderBy(skill => skill, StringComparer.Ordinal).ToList(),
            made_project_only = scope?.Changed,
            untagged_in_project = UntaggedAmong(delivered),
            umbrella = location?.Umbrella,
            warnings = location?.Warnings,
            message = project.AlsoGlobal is { Count: > 0 } alsoGlobal
                ? $"{alsoGlobal.Count} of these skills are Global, so they are served from the tools' global folders and no project copy is written. Pass make_project_only: true (or set_skill_delivery scope project) to deliver them only in projects."
                : project.KeepLocal && project.GitRepo ? "Written and kept out of Git through .git/info/exclude." : "Written."
        }, SnakeJson);
    }

    private string ExecuteListTags(JsonObject args)
    {
        var report = _syncEngine.TagReport();
        var filter = args["tag"]?.GetValue<string>() is { Length: > 0 } wanted ? SyncEngine.NormalizeTag(wanted) : null;
        var includeSkills = args["include_skills"]?.GetValue<bool>() ?? true;
        var tags = report.Tags.Where(tag => filter is null || tag.Tag == filter).ToList();
        var skills = report.Skills.Where(skill => filter is null || skill.Tags.Contains(filter)).ToList();
        return JsonSerializer.Serialize(new
        {
            tag_count = report.Tags.Count,
            skill_count = report.Skills.Count,
            tags = tags.Select(tag => new { tag.Tag, tag.Count, tag.Skills, registered_only = tag.Count == 0 ? true : (bool?)null }),
            skills = includeSkills ? skills.Select(skill => new { skill.Slug, skill.Name, skill.Scope, skill.Source, skill.Tags }) : null,
            issues = new
            {
                untagged = report.Untagged,
                near_duplicates = report.NearDuplicates,
                single_use = report.SingleUse,
                unused = report.Unused
            },
            next_step = "Fix with manage_tags (add/remove on skills, rename, merge, delete). Ask the user before merging \"narrower\" pairs or deleting a tag whose purpose is unclear."
        }, SnakeJson);
    }

    private async Task<string> ExecuteManageTagsAsync(JsonObject args, CancellationToken ct)
    {
        var action = (args["action"]?.GetValue<string>() ?? throw new ArgumentException("action is required: add, remove, rename, merge or delete."))
            .Trim().ToLowerInvariant();
        const string originator = "mcp:manage_tags";
        var tags = ReadStringList(args["tags"]).Select(SyncEngine.NormalizeTag).Where(tag => tag.Length > 0).Distinct().ToList();
        switch (action)
        {
            case "add":
            case "remove":
            {
                var skills = ReadStringList(args["skills"]);
                if (args["source"]?.GetValue<string>() is { Length: > 0 } source) skills.AddRange(_syncEngine.SelectPack(null, source).Select(skill => skill.Name));
                if (skills.Count == 0) throw new ArgumentException("skills is required: the skill slugs to tag (or a source pack).");
                if (tags.Count == 0) throw new ArgumentException("tags is required.");
                var result = await _syncEngine.EditTagsAsync(skills, action == "add" ? tags : [], action == "remove" ? tags : [], originator, ct)
                    .ConfigureAwait(false);
                return JsonSerializer.Serialize(new
                {
                    action, status = result.Changed.Count > 0 ? "updated" : "unchanged",
                    tags, result.Changed, result.Unchanged, result.Skipped
                }, SnakeJson);
            }
            case "rename":
            case "merge":
            {
                var into = SyncEngine.NormalizeTag(args["into"]?.GetValue<string>() ?? throw new ArgumentException("into is required: the tag to keep."));
                var sources = ReadStringList(args["from"]).Select(SyncEngine.NormalizeTag).Where(tag => tag.Length > 0 && tag != into).Distinct().ToList();
                if (sources.Count == 0) throw new ArgumentException("from is required: the tag (or tags) to rename or merge.");
                var existed = _syncEngine.ListTags().Any(tag => tag.Tag == into && tag.SkillCount > 0);
                var updated = new Dictionary<string, int>();
                var projects = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var source in sources)
                {
                    var change = await Workspaces.ChangeTagAsync(source, into, ct).ConfigureAwait(false);
                    updated[source] = change.UpdatedSkills;
                    projects.UnionWith(change.Projects);
                }
                return JsonSerializer.Serialize(new
                {
                    action, status = updated.Values.Sum() > 0 ? "updated" : "unchanged", into,
                    merged_into_existing = existed, updated_skills = updated,
                    projects_following = projects.Count > 0 ? projects : null
                }, SnakeJson);
            }
            case "delete":
            {
                if (tags.Count == 0) throw new ArgumentException("tags is required: the tags to delete.");
                var updated = new Dictionary<string, int>();
                var unfollowed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tag in tags)
                {
                    var change = await Workspaces.ChangeTagAsync(tag, null, ct).ConfigureAwait(false);
                    updated[tag] = change.UpdatedSkills;
                    unfollowed.UnionWith(change.Projects);
                }
                return JsonSerializer.Serialize(new
                {
                    action, status = updated.Values.Sum() > 0 ? "deleted" : "unchanged", tags, updated_skills = updated,
                    // These projects followed a deleted tag: its skills no longer reach them.
                    projects_unfollowed = unfollowed.Count > 0 ? unfollowed : null
                }, SnakeJson);
            }
            default:
                throw new ArgumentException("action must be add, remove, rename, merge or delete.");
        }
    }

    /// <summary>Managed skills among these names that carry no tag: a passive hint, never a reason to interrupt other work.</summary>
    private List<string>? UntaggedAmong(IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var untagged = _syncEngine.ListSkills().Where(skill => !skill.IsCatalogOnly && skill.SourceCategory != "system" &&
            wanted.Contains(skill.Name) && skill.Tags.Count == 0).Select(skill => skill.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
        return untagged.Count > 0 ? untagged : null;
    }

    /// <summary>
    /// Skill names from "names"/"skills", plus whole packs: every skill of "tag"/"tags" and/or "source"/"sources"
    /// (an owner/repo, "personal" or "built-in:Provider"). Several tags (or sources) add up; giving tags and sources together keeps the
    /// skills that match both (e.g. the testing-tagged skills of one pack).
    /// </summary>
    private List<string> ResolveSkillSelection(JsonObject args, bool required) => ResolveSkillSelection(args, required, out _);

    private List<string> ResolveSkillSelection(JsonObject args, bool required, out Dictionary<string, int> matched)
    {
        var names = ReadStringList(args["names"]).Concat(ReadStringList(args["skills"])).ToList();
        matched = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tags = ReadStringOrList(args, "tag", "tags").Select(SyncEngine.NormalizeTag).Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sources = ReadStringOrList(args, "source", "sources").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tags.Count > 0 || sources.Count > 0)
        {
            HashSet<string>? byTag = null, bySource = null;
            foreach (var tag in tags)
            {
                var pack = _syncEngine.SelectPack(tag, null);
                if (pack.Count == 0) throw new ArgumentException($"No library skills have the tag '{tag}'. list_tags shows the tags in use.");
                matched["tag:" + tag] = pack.Count;
                (byTag ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(pack.Select(skill => skill.Name));
            }
            foreach (var source in sources)
            {
                var pack = _syncEngine.SelectPack(null, source);
                if (pack.Count == 0) throw new ArgumentException($"No library skills come from source '{source}'.");
                matched["source:" + source] = pack.Count;
                (bySource ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(pack.Select(skill => skill.Name));
            }
            var selected = byTag is not null && bySource is not null ? byTag.Intersect(bySource, StringComparer.OrdinalIgnoreCase).ToList()
                : (byTag ?? bySource)!.ToList();
            if (selected.Count == 0)
                throw new ArgumentException($"No library skill matches both tag(s) {string.Join(", ", tags)} and source(s) {string.Join(", ", sources)}.");
            names.AddRange(selected.OrderBy(name => name, StringComparer.Ordinal));
        }
        if (required && names.Count == 0) throw new ArgumentException("Name the skills, or give tags or sources to select whole packs.");
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Values of a single-string argument and its array twin ("tag" and "tags"); a bare string for the array is accepted too.</summary>
    private static List<string> ReadStringOrList(JsonObject args, string single, string plural)
    {
        var values = ReadStringList(args[plural]);
        if (args[plural] is JsonValue lone && lone.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) values.Add(text.Trim());
        if (args[single] is JsonValue one && one.TryGetValue<string>(out var value) && !string.IsNullOrWhiteSpace(value)) values.Add(value.Trim());
        return values;
    }

    private static readonly JsonSerializerOptions SnakeJson = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };
}
