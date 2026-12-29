using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Core.Providers;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>Where a project receives its skills: the project folder of every skill target in <see cref="ProviderRegistry"/>.</summary>
public static class WorkspaceTargets
{
    public static readonly IReadOnlyList<string> All =
        ProviderRegistry.SkillTargets.Where(provider => provider.ProjectFolder is not null).Select(provider => provider.Key).ToArray();

    /// <summary>Written for a new project unless the user changes it.</summary>
    public static readonly IReadOnlyList<string> Defaults = All;

    public static string Label(string target) => ProviderRegistry.Find(target)?.ProjectLabel ?? target;

    /// <summary>
    /// Keeps the targets SkillDial still writes. A record that named only retired tools (Cursor, Copilot, ...) falls back to
    /// the defaults: Cursor and Copilot read those folders, so the project keeps reaching them.
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? targets)
    {
        var requested = (targets ?? []).ToList();
        var kept = requested.Where(All.Contains).Distinct().ToList();
        return kept.Count == 0 && requested.Count > 0 ? [.. Defaults] : kept;
    }

    /// <summary>Project folders SkillDial 1.x wrote for tools it no longer writes to (Cursor, Copilot, Windsurf, Cline, Roo Code).</summary>
    public static readonly IReadOnlyList<string> RetiredFolders = [".cursor/rules/", ".github/skills/", ".windsurf/skills/", ".clinerules/", ".roo/rules/"];

    /// <summary>True for an owned project-relative path (umbrella keys start with the child folder) inside a retired folder.</summary>
    public static bool IsRetiredPath(string relative)
    {
        var path = "/" + relative.Replace('\\', '/');
        return RetiredFolders.Any(folder => path.Contains("/" + folder, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class WorkspaceRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("skills")] public List<string> Skills { get; set; } = [];
    [JsonPropertyName("targets")] public List<string> Targets { get; set; } = [.. WorkspaceTargets.Defaults];
    /// <summary>Files SkillDial wrote, by project-relative path, with the normalized hash it wrote.</summary>
    [JsonPropertyName("owned")] public Dictionary<string, string> Owned { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Keep the generated skill folders out of Git by listing them in <c>.git/info/exclude</c> (never committed).
    /// Null means the default: on. Turn it off to commit the skills so a team shares them.
    /// </summary>
    [JsonPropertyName("keep_local")] public bool? KeepLocal { get; set; }
    /// <summary>
    /// Umbrella folder: the skills go into every direct subfolder (each child project or repository), never into this folder itself.
    /// Owned paths then start with the child's folder name. A folder watcher picks up new subfolders.
    /// </summary>
    [JsonPropertyName("umbrella")] public bool? Umbrella { get; set; }
    /// <summary>
    /// Subscribed tags (2.1): every managed library skill carrying one of them is delivered here, including skills that get
    /// the tag later. <see cref="Skills"/> stays the list of skills chosen by hand.
    /// </summary>
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
    /// <summary>Skills a subscribed tag would deliver that the user excluded from this project. Ignored for hand-picked skills.</summary>
    [JsonPropertyName("exclude")] public List<string> Exclude { get; set; } = [];
    /// <summary>NTFS/ReFS identity of the folder (2.1), so a move or rename on the same volume is followed automatically.</summary>
    [JsonPropertyName("folder_id")] public FolderIdentity? FolderId { get; set; }
    /// <summary>The path before SkillDial last followed or relocated the folder, shown once as a notice.</summary>
    [JsonPropertyName("moved_from")] public string? MovedFrom { get; set; }
    [JsonPropertyName("moved_at")] public DateTimeOffset? MovedAt { get; set; }
    /// <summary>
    /// Linked directory (2.2): the id of the project this folder belongs to. The record keeps its own folder, owned hashes,
    /// umbrella flag and exclude blocks, and holds a copy of the project's skills, tags, exclusions, targets and name, so a
    /// build that ignores this field (or a missing primary) still delivers the same skills. Null for a project's primary folder.
    /// </summary>
    [JsonPropertyName("follows")] public string? Follows { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("last_synced_at")] public DateTimeOffset? LastSyncedAt { get; set; }
}

public sealed record WorkspaceIssue(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("problem")] string Problem);

public sealed record WorkspaceStatus(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("skills")] IReadOnlyList<string> Skills,
    [property: JsonPropertyName("targets")] IReadOnlyList<string> Targets,
    [property: JsonPropertyName("file_count")] int FileCount,
    [property: JsonPropertyName("last_synced_at")] DateTimeOffset? LastSyncedAt,
    [property: JsonPropertyName("issues")] IReadOnlyList<WorkspaceIssue> Issues,
    [property: JsonPropertyName("missing_skills")] IReadOnlyList<string> MissingSkills,
    [property: JsonPropertyName("keep_local")] bool KeepLocal = true,
    [property: JsonPropertyName("git_repo")] bool GitRepo = false,
    [property: JsonPropertyName("also_global")] IReadOnlyList<string>? AlsoGlobal = null,
    [property: JsonPropertyName("off_skills")] IReadOnlyList<string>? OffSkills = null,
    [property: JsonPropertyName("umbrella")] bool Umbrella = false,
    [property: JsonPropertyName("children")] IReadOnlyList<string>? Children = null,
    [property: JsonPropertyName("shared_with")] IReadOnlyList<SharedProject>? SharedWith = null,
    [property: JsonPropertyName("served_by_umbrella")] IReadOnlyList<string>? ServedByUmbrella = null,
    [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags = null,
    [property: JsonPropertyName("exclude")] IReadOnlyList<string>? Exclude = null,
    // Every skill the project receives (hand-picked plus subscribed tags), and why: "manual" and/or "#tag".
    [property: JsonPropertyName("delivered")] IReadOnlyList<string>? Delivered = null,
    [property: JsonPropertyName("delivered_by")] IReadOnlyDictionary<string, IReadOnlyList<string>>? DeliveredBy = null,
    // ok, missing (cannot be found), recycled (found in the Recycle Bin) or moved (found elsewhere; inspect-only mode reports it).
    [property: JsonPropertyName("folder_state")] string FolderState = "ok",
    [property: JsonPropertyName("moved_from")] string? MovedFrom = null,
    [property: JsonPropertyName("moved_at")] DateTimeOffset? MovedAt = null,
    [property: JsonPropertyName("moved_to")] string? MovedTo = null,
    // Linked directory (2.2): the primary record of the project this folder belongs to; null for a primary or standalone project.
    [property: JsonPropertyName("follows")] string? Follows = null);

/// <summary>
/// Another project that writes into the same folder: the umbrella above a project registered in one of its subfolders, or
/// such a project seen from its umbrella. Their skills merge in that folder; <see cref="Skills"/> are the other project's.
/// </summary>
public sealed record SharedProject(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("relation")] string Relation,
    [property: JsonPropertyName("skills")] IReadOnlyList<string> Skills);

/// <summary>
/// Projects chosen library skills into a project's own AI folders (<c>.claude/skills</c>, <c>.agents/skills</c>,
/// <c>.gemini/skills</c>). Projection is one way: SkillDial stays the
/// source of truth. Like the provider ledger, a workspace only overwrites or deletes files whose content still matches
/// what SkillDial wrote, so files a person created or edited in the project are never lost. Records live as JSON files
/// in <c>~/.skilldial/workspaces/</c>.
/// </summary>
public sealed partial class WorkspaceService : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly SyncEngine _engine;
    private readonly ProviderDiscoveryService _discovery;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, List<WorkspaceIssue>> _issues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounce;

    public WorkspaceService(SyncEngine engine, ProviderDiscoveryService discovery)
    {
        _engine = engine;
        _discovery = discovery;
        _debounce = new Timer(_ => _ = RunReprojectionAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _engine.SkillChanged += OnSkillChanged;
        RefreshUmbrellaWatchers();
    }

    private readonly Dictionary<string, UmbrellaWatch> _umbrellaWatchers = new(StringComparer.Ordinal);
    private bool _disposed;

    // Umbrella subfolders that were created or renamed and still wait for their copies: record id, then folder name and the
    // tick count of its last change (a folder settles before SkillDial writes into it).
    private readonly Dictionary<string, Dictionary<string, long>> _newFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rescan = new(StringComparer.Ordinal);

    /// <summary>Called with each project-relative file a pass is about to write or compare. For tests.</summary>
    internal Action<string>? BeforeFile { get; set; }

    /// <summary>How long a new umbrella subfolder settles (a clone or an Explorer rename) before SkillDial writes into it.</summary>
    public TimeSpan UmbrellaSettleDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

    private sealed record UmbrellaWatch(string Path, FileSystemWatcher Watcher, Timer Timer);

    /// <summary>Folders inside an umbrella that never receive skills: tooling, build output and dependency folders.</summary>
    private static readonly HashSet<string> IgnoredChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "packages", "vendor", "__pycache__", "venv", "env", "dist", "build", "out", "target",
        "System Volume Information"
    };

    /// <summary>Names of the direct subfolders an umbrella project writes into, sorted. Hidden, system and tooling folders are skipped.</summary>
    public static IReadOnlyList<string> UmbrellaChildren(string folder)
    {
        var result = new List<string>();
        try
        {
            foreach (var child in new DirectoryInfo(folder).EnumerateDirectories())
            {
                if (IsIgnoredChild(child)) continue;
                result.Add(child.Name);
                if (result.Count >= 500) break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return result.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsIgnoredName(string name) => name.StartsWith('.') || name.StartsWith('$') || IgnoredChildren.Contains(name);

    private static bool IsIgnoredChild(DirectoryInfo child)
    {
        if (IsIgnoredName(child.Name)) return true;
        try { return (child.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Keeps one folder watcher per umbrella project, so a new subfolder gets the skills without a manual sync.</summary>
    private void RefreshUmbrellaWatchers()
    {
        lock (_umbrellaWatchers)
        {
            if (_disposed) return;
            var wanted = ReadAll().Where(record => record.Umbrella == true && Directory.Exists(record.Path))
                .ToDictionary(record => record.Id, record => Path.GetFullPath(record.Path), StringComparer.Ordinal);
            foreach (var (id, watch) in _umbrellaWatchers.ToArray())
            {
                if (wanted.TryGetValue(id, out var path) && string.Equals(path, watch.Path, StringComparison.OrdinalIgnoreCase)) continue;
                watch.Watcher.Dispose();
                watch.Timer.Dispose();
                _umbrellaWatchers.Remove(id);
            }
            foreach (var (id, path) in wanted)
            {
                if (_umbrellaWatchers.ContainsKey(id)) continue;
                try
                {
                    var timer = new Timer(_ => _ = SyncNewFoldersAsync(id), null, Timeout.Infinite, Timeout.Infinite);
                    // Recursive only to see "git init" in a subfolder; everything else deeper than a subfolder is ignored.
                    var watcher = new FileSystemWatcher(path)
                    {
                        IncludeSubdirectories = true, NotifyFilter = NotifyFilters.DirectoryName, InternalBufferSize = 64 * 1024
                    };
                    void Schedule()
                    {
                        try { timer.Change(UmbrellaSettleDelay, Timeout.InfiniteTimeSpan); }
                        catch (ObjectDisposedException) { }
                    }
                    void Changed(string fullPath, bool exists)
                    {
                        var parts = System.IO.Path.GetRelativePath(path, fullPath).Split('\\', '/');
                        if (parts.Length <= 2 && parts[^1].Equals(".git", StringComparison.OrdinalIgnoreCase))
                        {
                            if (exists) _ = ExcludeInNewRepositoryAsync(id, fullPath);
                            return;
                        }
                        if (parts.Length != 1 || IsIgnoredName(parts[0])) return;
                        NoteFolder(id, parts[0], exists);
                        Schedule();
                    }
                    watcher.Created += (_, args) => Changed(args.FullPath, true);
                    watcher.Renamed += (_, args) => { Changed(args.OldFullPath, false); Changed(args.FullPath, true); };
                    watcher.Deleted += (_, args) => Changed(args.FullPath, false);
                    // Too many changes at once (a package install) drops events: look for unfilled subfolders instead.
                    watcher.Error += (_, _) => { lock (_newFolders) _rescan.Add(id); Schedule(); };
                    watcher.EnableRaisingEvents = true;
                    _umbrellaWatchers[id] = new UmbrellaWatch(path, watcher, timer);
                }
                catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
            }
        }
    }

    private void NoteFolder(string id, string name, bool exists)
    {
        lock (_newFolders)
        {
            if (!_newFolders.TryGetValue(id, out var waiting))
                _newFolders[id] = waiting = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (exists) waiting[name] = Environment.TickCount64;
            else waiting.Remove(name);
        }
    }

    /// <summary>The waiting subfolders of an umbrella that have not changed for the settle delay.</summary>
    private Dictionary<string, long> SettledFolders(string id)
    {
        lock (_newFolders)
        {
            var before = Environment.TickCount64 - (long)UmbrellaSettleDelay.TotalMilliseconds + 50;
            return _newFolders.TryGetValue(id, out var waiting)
                ? waiting.Where(item => item.Value <= before).ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void ForgetFolder(string id, string name, long seen)
    {
        lock (_newFolders)
        {
            // A folder that changed again meanwhile keeps waiting.
            if (_newFolders.TryGetValue(id, out var waiting) && waiting.GetValueOrDefault(name) == seen) waiting.Remove(name);
        }
    }

    /// <summary>Subfolders of an umbrella that have none of its copies yet.</summary>
    private static List<string> UnfilledFolders(WorkspaceRecord record) =>
        UmbrellaChildren(record.Path).Except(OwnedChildren(record), StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Fills the new or renamed subfolders of an umbrella, and only those.</summary>
    private async Task SyncNewFoldersAsync(string id)
    {
        if (_engine.IsInspectOnly) return;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var record = Read(id);
                if (record.Umbrella != true || !Directory.Exists(record.Path)) return;
                bool rescan;
                lock (_newFolders) rescan = _rescan.Remove(id);
                var waiting = SettledFolders(id);
                var folders = UmbrellaChildren(record.Path).Where(child => waiting.ContainsKey(child)).ToList();
                if (rescan) folders = folders.Union(UnfilledFolders(record), StringComparer.OrdinalIgnoreCase).ToList();
                // With nothing to fill, a pass still forgets the copies of deleted or renamed subfolders.
                if (folders.Count > 0 || OwnedChildren(record).Any(child => !Directory.Exists(System.IO.Path.Combine(record.Path, child))))
                    await FillFoldersAsync(record, folders, CancellationToken.None).ConfigureAwait(false);
                foreach (var (name, seen) in waiting) ForgetFolder(id, name, seen);
            }
            finally { _gate.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException
            or InvalidDataException or JsonException or ObjectDisposedException) { }
    }

    /// <summary>Projects just these subfolders of an umbrella, and the projects registered in them. Caller holds the gate.</summary>
    private async Task FillFoldersAsync(WorkspaceRecord record, IReadOnlyList<string> folders, CancellationToken ct)
    {
        await ProjectAsync(record, ct, only: folders).ConfigureAwait(false);
        foreach (var childId in ChildProjects(record))
        {
            var child = Read(childId);
            if (Directory.Exists(child.Path) && folders.Contains(System.IO.Path.GetFileName(Full(child.Path)), StringComparer.OrdinalIgnoreCase))
                await ProjectAsync(child, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What may have happened while SkillDial was not running: umbrella subfolders created then get their copies, and
    /// folders where "git init" ran get their exclude block. Returns how many subfolders were filled.
    /// </summary>
    public async Task<int> CatchUpAsync(CancellationToken ct = default)
    {
        if (_engine.IsInspectOnly) return 0;
        var filled = 0;
        foreach (var id in ReadAll().Select(record => record.Id).ToList())
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var record = Read(id);
                if (!Directory.Exists(record.Path)) continue;
                if (record.Umbrella == true && DesiredFiles(record, []).Count > 0 && UnfilledFolders(record) is { Count: > 0 } unfilled)
                {
                    await FillFoldersAsync(record, unfilled, ct).ConfigureAwait(false);
                    filled += unfilled.Count;
                }
                WriteExcludeBlocks(record, ExcludeFolders(record, OwnedChildren(record)), []);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException
                or InvalidDataException or JsonException) { }
            finally { _gate.Release(); }
        }
        return filled;
    }

    /// <summary>
    /// "git init" ran in an umbrella or one of its subfolders: write the exclude blocks before the skill copies can be
    /// committed. Runs outside the gate, so a long pass over the project does not delay it.
    /// </summary>
    private async Task ExcludeInNewRepositoryAsync(string id, string dotGit)
    {
        if (_engine.IsInspectOnly) return;
        // git writes HEAD after copying its templates (info/exclude among them), so wait for it before editing that file.
        for (var waited = 0; waited < 5000 && Directory.Exists(dotGit) && !File.Exists(System.IO.Path.Combine(dotGit, "HEAD")); waited += 20)
            await Task.Delay(20).ConfigureAwait(false);
        try
        {
            lock (_excludeLock)
            {
                if (!Directory.Exists(dotGit)) return;
                var record = Read(id);
                WriteExcludeBlocks(record, ExcludeFolders(record, OwnedChildren(record)), []);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException
            or InvalidDataException or JsonException) { }
    }

    public string Root => System.IO.Path.Combine(_discovery.SkillDialRoot, "workspaces");

    /// <summary>How long skill changes coalesce before the project folders are rewritten in the background.</summary>
    public TimeSpan ChangeDebounce { get; set; } = TimeSpan.FromMilliseconds(600);

    private void OnSkillChanged(string slug)
    {
        lock (_changed) _changed.Add(slug);
        try { _debounce.Change(ChangeDebounce, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private readonly object _reprojectionLock = new();
    private Task<IReadOnlyList<WorkspaceStatus>> _reprojection = Task.FromResult<IReadOnlyList<WorkspaceStatus>>([]);

    /// <summary>Queues one pass over the changed skills behind any pass already running, so passes never overlap.</summary>
    private Task<IReadOnlyList<WorkspaceStatus>> RunReprojectionAsync()
    {
        lock (_reprojectionLock)
        {
            _reprojection = _reprojection.ContinueWith(_ => ReprojectChangedAsync(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            return _reprojection;
        }
    }

    /// <summary>
    /// Writes every pending skill change into the project folders now instead of after the debounce, and waits until
    /// that is done. An umbrella project rewrites each subfolder in turn, which takes seconds, so a caller that reports a
    /// skill as synced must wait here first: otherwise the last subfolders still hold the old copy when it checks.
    /// Returns the projects that were rewritten.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceStatus>> FlushAsync(CancellationToken ct = default)
    {
        try { _debounce.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { return []; }
        try { await RunReprojectionAsync().WaitAsync(ct).ConfigureAwait(false); }
        finally { _focus = null; }
        lock (_report)
        {
            // A slow write can outlast the debounce, so a pass may have started (and finished) during the call itself.
            var synced = _report.Values.ToList();
            _report.Clear();
            return synced;
        }
    }

    /// <summary>Projects rewritten since <see cref="StartReport"/>, returned by <see cref="FlushAsync"/>.</summary>
    private readonly Dictionary<string, WorkspaceStatus> _report = new(StringComparer.Ordinal);

    private volatile string? _focus;

    /// <summary>
    /// Starts collecting the projects that background passes rewrite, for the next <see cref="FlushAsync"/>. Until then,
    /// passes write the project that contains <paramref name="focus"/> (the folder the AI client works in) first, and in an
    /// umbrella the subfolder that contains it first, so the agent's own copy is never the one that lags behind.
    /// </summary>
    public void StartReport(string? focus = null)
    {
        lock (_report) _report.Clear();
        _focus = focus;
    }

    /// <summary>
    /// The folder of a project that contains <paramref name="focus"/>: for an umbrella the name of the subfolder it lies
    /// in, otherwise the project folder itself; null when the focus is outside the project.
    /// </summary>
    public static string? FocusFolder(string projectPath, bool umbrella, string? focus)
    {
        if (string.IsNullOrWhiteSpace(focus)) return null;
        try
        {
            var root = Path.GetFullPath(projectPath).TrimEnd('\\', '/');
            var full = Path.GetFullPath(focus).TrimEnd('\\', '/');
            if (string.Equals(root, full, StringComparison.OrdinalIgnoreCase)) return umbrella ? null : root;
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            return umbrella ? full[(root.Length + 1)..].Split(Path.DirectorySeparatorChar)[0] : root;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private async Task<IReadOnlyList<WorkspaceStatus>> ReprojectChangedAsync()
    {
        // Inspect-only: library skills are only shown, never written into projects.
        if (_engine.IsInspectOnly) { lock (_changed) _changed.Clear(); return []; }
        string[] changed;
        lock (_changed)
        {
            changed = [.. _changed];
            _changed.Clear();
        }
        var synced = new List<WorkspaceStatus>();
        if (changed.Length == 0) return synced;
        var focus = _focus;
        // The project the AI works in goes first, then the others.
        // A project is affected when it receives the skill (by hand or through a subscribed tag) or still owns a copy of it,
        // so a skill that lost a subscribed tag (or was deleted) is withdrawn.
        var affected = ReadAll().Where(item => EffectiveSkills(item).Any(skill => changed.Contains(skill, StringComparer.OrdinalIgnoreCase)) ||
                changed.Any(slug => OwnsCopyOf(item, slug)))
            .OrderBy(item => FocusFolder(item.Path, item.Umbrella == true, focus) is null ? 1 : 0).ToList();
        foreach (var workspace in affected)
        {
            try
            {
                var status = await SyncAsync(workspace.Id, focus).ConfigureAwait(false);
                synced.Add(status);
                lock (_report) _report[status.Id] = status;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException or ObjectDisposedException) { }
        }
        return synced;
    }

    /// <summary>Project names per chosen skill key (library name or catalog id), for "Project-only · billing-api, SkillDial" labels.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ProjectNamesBySkill() =>
        ReadAll().SelectMany(record => EffectiveSkills(record).Select(skill => (Skill: skill, record.Name)))
            .GroupBy(item => item.Skill, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(item => item.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds the project names to listed skills.</summary>
    public IReadOnlyList<SkillSummary> WithProjects(IEnumerable<SkillSummary> skills)
    {
        var projects = ReadAll().SelectMany(record => EffectiveSkills(record).Select(key => (key, record)))
            .ToLookup(item => item.key, item => item.record, StringComparer.OrdinalIgnoreCase);
        return skills.Select(skill =>
        {
            var key = skill.IsCatalogOnly ? skill.CatalogId ?? skill.Name : skill.Name;
            var records = projects[projects.Contains(key) ? key : skill.Name].ToList();
            if (records.Count == 0) return skill;
            var names = records.Select(record => record.Name).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var targets = skill.Scope == "project" ? records
                .SelectMany(record => record.Targets.Select(target => (target, record.Name)))
                .GroupBy(item => item.target)
                .ToDictionary(group => group.Key, group => group.Select(item => item.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray()) : null;
            return skill with { Projects = names, ProjectTargets = targets };
        }).ToList();
    }

    public IReadOnlyList<WorkspaceStatus> List() => ReadAll().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(Status).ToArray();

    public WorkspaceStatus Get(string id) => Status(Read(id));

    /// <summary>The workspace registered for this folder, or null.</summary>
    public WorkspaceStatus? FindByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Choose a project folder.");
        var full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');
        var record = ReadAll().FirstOrDefault(item =>
            string.Equals(Path.GetFullPath(item.Path).TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase));
        return record is null ? null : Status(record);
    }

    /// <summary>
    /// Chooses skills for the project at <paramref name="path"/>, registering it first when needed. <paramref name="mode"/>
    /// is add (default), remove or replace. Returns the workspace after its files were written.
    /// </summary>
    public async Task<WorkspaceStatus> SetSkillsByPathAsync(string path, IReadOnlyList<string> skills, string? mode,
        IReadOnlyList<string>? targets, bool? keepLocal, CancellationToken ct = default, bool? umbrella = null,
        IReadOnlyList<string>? followTags = null)
    {
        var existing = FindByPath(path) ?? await RegisterAsync(path, null, ct).ConfigureAwait(false);
        // A linked directory shares its project's selection: start from the primary's (its copy can only lag behind).
        var selection = Read(existing.Follows ?? existing.Id);
        var current = selection.Skills.ToList();
        var currentTags = selection.Tags.ToList();
        var exclude = selection.Exclude.ToList();
        var follow = followTags ?? [];
        List<string> chosen, tags;
        switch ((mode ?? "add").Trim().ToLowerInvariant())
        {
            case "add":
                chosen = current.Concat(skills).ToList();
                tags = currentTags.Concat(follow).ToList();
                exclude = exclude.Where(key => !skills.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList();
                break;
            case "remove":
                chosen = current.Where(skill => !skills.Contains(skill, StringComparer.OrdinalIgnoreCase)).ToList();
                tags = currentTags.Where(tag => !follow.Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
                // A named skill that a subscribed tag still delivers is excluded, so "remove" really removes it.
                exclude = exclude.Concat(skills).ToList();
                break;
            case "replace":
                chosen = skills.ToList();
                // Replace means the project receives exactly this selection: tags not named are unfollowed, exclusions reset.
                tags = follow.ToList();
                exclude = [];
                break;
            default:
                throw new ArgumentException("mode must be add, remove or replace.");
        }
        return await UpdateAsync(existing.Id, chosen, targets, null, ct, keepLocal, umbrella, tags, exclude).ConfigureAwait(false);
    }

    public async Task<WorkspaceStatus> RegisterAsync(string path, string? name, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        var full = ValidateProjectPath(path);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ReadAll().Any(item => string.Equals(System.IO.Path.GetFullPath(item.Path), full, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("This project folder is already a workspace.");
            var record = new WorkspaceRecord
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(full.TrimEnd('\\', '/')) : name.Trim(),
                Path = full,
                FolderId = FolderTracker.Capture(full)
            };
            await WriteAsync(record).ConfigureAwait(false);
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Changes a project. Skills, tags, exclusions, targets and the name are the project's selection: for a project with linked
    /// directories they are written to every directory and each one is projected. Keep local and umbrella belong to the folder
    /// <paramref name="id"/> names. Every directory is projected inside this one gate pass (never through <see cref="SyncAsync(string, CancellationToken)"/>,
    /// which takes the gate again and would deadlock).
    /// </summary>
    public async Task<WorkspaceStatus> UpdateAsync(string id, IReadOnlyList<string>? skills, IReadOnlyList<string>? targets, string? name,
        CancellationToken ct = default, bool? keepLocal = null, bool? umbrella = null,
        IReadOnlyList<string>? tags = null, IReadOnlyList<string>? exclude = null)
    {
        _engine.EnsureWritable();
        // Validated before the gate: an invalid or reserved tag must not leave a half-updated project.
        var nextTags = tags is null ? null : NormalizeTags(tags);
        var nextTargets = targets is null ? null
            : ProviderRegistry.ResolveRequested(targets, "project target").Known.Where(WorkspaceTargets.All.Contains).ToList();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            var members = GroupOf(record);
            var primary = members[0];
            if (umbrella is not null && (record.Umbrella == true) != umbrella.Value)
            {
                var before = record.Umbrella;
                record.Umbrella = umbrella.Value ? true : null;
                var conflict = SameGroupConflict(members);
                record.Umbrella = before;
                if (conflict is not null) throw new ArgumentException(conflict);
            }
            var childrenBefore = members.ToDictionary(member => member.Id, ChildProjects, StringComparer.Ordinal);
            var selectionChanged = skills is not null || nextTags is not null || exclude is not null || nextTargets is not null || !string.IsNullOrWhiteSpace(name);
            if (skills is not null) primary.Skills = NormalizeKeys(skills);
            if (nextTags is not null) primary.Tags = nextTags;
            if (exclude is not null) primary.Exclude = NormalizeKeys(exclude);
            // A hand-picked skill is never excluded.
            primary.Exclude = primary.Exclude.Where(key => !primary.Skills.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList();
            if (nextTargets is not null) primary.Targets = nextTargets;
            if (!string.IsNullOrWhiteSpace(name)) primary.Name = name.Trim();
            foreach (var member in members.Skip(1)) CopySelection(primary, member);
            if (keepLocal is not null) record.KeepLocal = keepLocal;
            var watchChanged = umbrella is not null && (record.Umbrella == true) != umbrella.Value;
            if (umbrella is not null) record.Umbrella = umbrella.Value ? true : null;
            foreach (var member in members.Where(member => selectionChanged || member.Id == record.Id))
            {
                await ProjectAsync(member, ct).ConfigureAwait(false);
                await ReprojectChildrenAsync(member, ct, childrenBefore[member.Id]).ConfigureAwait(false);
            }
            if (watchChanged) RefreshUmbrellaWatchers();
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    public Task<WorkspaceStatus> SyncAsync(string id, CancellationToken ct = default) => SyncAsync(id, null, ct);

    /// <summary>Rewrites a project; in an umbrella the subfolder that contains <paramref name="focus"/> goes first.</summary>
    /// <summary>
    /// SkillDial 2.0: re-syncs once every project that still owns files in a retired tool folder, so copies nobody edited
    /// are removed and edited ones are reported (the normal withdrawal rules). Called at startup; a no-op afterwards.
    /// </summary>
    public async Task<int> RetireRemovedTargetsAsync(CancellationToken ct = default)
    {
        if (_engine.IsInspectOnly) return 0;
        var count = 0;
        foreach (var id in ReadAll().Where(record => record.Owned.Keys.Any(WorkspaceTargets.IsRetiredPath)).Select(record => record.Id).ToList())
        {
            try
            {
                await WithdrawRetiredAsync(id, ct).ConfigureAwait(false);
                count++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Shown with the project (inspect_projects, Projects screen) instead of failing silently in the background.
                _issues[id] = [new("retired tool folders", "SkillDial could not remove copies for tools it no longer supports: " + error.Message)];
            }
        }
        return count;
    }

    /// <summary>
    /// Deletes only the copies a project owns in retired tool folders (unedited ones; edited ones stay and are reported)
    /// and rewrites the exclude blocks of the folders that held them. The current copies are not touched: on an umbrella
    /// with thousands of files a full sync here took minutes during the 2.0 upgrade.
    /// </summary>
    private async Task WithdrawRetiredAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            if (!Directory.Exists(record.Path)) return;
            var issues = new List<WorkspaceIssue>();
            var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var relative in record.Owned.Keys.Where(WorkspaceTargets.IsRetiredPath).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                var child = ChildOf(relative);
                if (child is not null) touched.Add(child);
                var path = SkillPaths.Resolve(record.Path, relative, verified);
                var onDisk = ReadHash(path);
                if (onDisk is not null && onDisk != record.Owned[relative])
                {
                    record.Owned.Remove(relative);
                    issues.Add(new(relative, "SkillDial no longer writes this tool's folder, but the copy was edited in the project, so SkillDial left it in place."));
                    continue;
                }
                try
                {
                    if (onDisk is not null) File.Delete(path);
                    record.Owned.Remove(relative);
                    PruneEmptyFolders(child is null ? record.Path : Path.Combine(record.Path, child), Path.GetDirectoryName(path)!);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new(relative, error.Message));
                }
            }
            var folders = new List<string> { record.Path };
            folders.AddRange(touched.Order(StringComparer.OrdinalIgnoreCase).Select(child => Path.Combine(record.Path, child)).Where(Directory.Exists));
            WriteExcludeBlocks(record, folders, issues);
            var earlier = (_issues.GetValueOrDefault(record.Id) ?? []).Where(issue => !WorkspaceTargets.IsRetiredPath(issue.Path) && issue.Path != "retired tool folders");
            _issues[record.Id] = [.. earlier, .. issues];
            await WriteAsync(record).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// SkillDial 3.0: rewrites every project's <c>.git/info/exclude</c> blocks once, so blocks written with the SkillHub
    /// markers are replaced in place by SkillDial blocks with the same entries (no stale block stays behind). Project
    /// files are not touched. A marker file in the library makes it a no-op afterwards.
    /// </summary>
    public async Task<int> RenameExcludeBlocksAsync(CancellationToken ct = default)
    {
        if (_engine.IsInspectOnly) return 0;
        var marker = Path.Combine(_discovery.SkillDialRoot, ".exclude-markers-renamed");
        if (File.Exists(marker)) return 0;
        var count = 0;
        var failed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var record in ReadAll())
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(record.Path)) continue;
                var issues = new List<WorkspaceIssue>();
                WriteExcludeBlocks(record, ExcludeFolders(record, OwnedChildren(record)), issues);
                if (issues.Count > 0) { failed = true; _issues[record.Id] = [.. _issues.GetValueOrDefault(record.Id) ?? [], .. issues]; }
                count++;
            }
        }
        finally { _gate.Release(); }
        if (!failed)
        {
            Directory.CreateDirectory(_discovery.SkillDialRoot);
            await AtomicFileWriter.WriteTextAtomicallyAsync(marker, "Exclude blocks use the SkillDial markers.\n").ConfigureAwait(false);
        }
        return count;
    }

    public async Task<WorkspaceStatus> SyncAsync(string id, string? focus, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            await ProjectAsync(record, ct, focus).ConfigureAwait(false);
            await ReprojectChildrenAsync(record, ct).ConfigureAwait(false);
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Forgets one directory (<paramref name="wholeProject"/> false) or every directory of its project. With
    /// <paramref name="removeFiles"/>, SkillDial first deletes the unedited files it wrote there. Removing a project's primary
    /// directory promotes its oldest linked directory, which keeps the project's name, skills and tags.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceIssue>> RemoveAsync(string id, bool removeFiles, CancellationToken ct = default, bool wholeProject = false)
    {
        _engine.EnsureWritable();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            var members = GroupOf(record);
            var kept = new List<WorkspaceIssue>();
            if (wholeProject)
            {
                // Linked directories first, so a crash midway never leaves them without their primary for long.
                foreach (var member in members.AsEnumerable().Reverse())
                    kept.AddRange(await RemoveOneAsync(member, removeFiles, ct).ConfigureAwait(false));
            }
            else
            {
                kept.AddRange(await RemoveOneAsync(record, removeFiles, ct).ConfigureAwait(false));
                // The primary's record is gone first: a crash before the promotion leaves linked directories that still hold
                // the selection, and RepairGroupsAsync promotes one at the next start.
                if (members[0].Id == record.Id && members.Count > 1) await PromoteAsync(members.Skip(1).ToList()).ConfigureAwait(false);
            }
            RefreshUmbrellaWatchers();
            return kept;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Withdraws one record's files (optionally), clears its exclude blocks and deletes the record. Caller holds the gate.</summary>
    private async Task<List<WorkspaceIssue>> RemoveOneAsync(WorkspaceRecord record, bool removeFiles, CancellationToken ct)
    {
        var kept = new List<WorkspaceIssue>();
        if (removeFiles && Directory.Exists(record.Path))
        {
            record.Skills.Clear();
            record.Tags.Clear();
            await ProjectAsync(record, ct).ConfigureAwait(false);
            kept.AddRange(_issues.GetValueOrDefault(record.Id) ?? []);
        }
        if (Directory.Exists(record.Path))
        {
            foreach (var folder in ExcludeFolders(record, OwnedChildren(record)))
            {
                try { GitExclude.Write(folder, [], ExcludeOwner(record, folder)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { kept.Add(new(".git/info/exclude", error.Message)); }
            }
        }
        File.Delete(RecordPath(record.Id));
        _issues.Remove(record.Id);
        return kept;
    }

    /// <summary>Every file the workspace should contain, keyed by project-relative path with forward slashes.</summary>
    public Dictionary<string, string> DesiredFiles(WorkspaceRecord record, List<string> missing, List<WorkspaceIssue>? notes = null)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in EffectiveSkills(record))
        {
            // Keys are library names, or catalog ids for built-ins whose name exists in several tools.
            var model = _engine.GetSkill(key);
            if (model is null) { missing.Add(key); continue; }
            if (model.Scope == CanonicalSkillModel.ScopeOff)
            {
                // A subscribed tag quietly skips its Off skills; a hand-picked Off skill is reported.
                if (record.Skills.Contains(key, StringComparer.OrdinalIgnoreCase)) notes?.Add(new(key, "This skill is turned Off in SkillDial, so it was not written. Set it to Project-only or Global to use it here."));
                continue;
            }
            var slug = ProviderDiscoveryService.NormalizeSlug(model.Name);
            if (slug.Length == 0 || !names.Add(slug))
            {
                notes?.Add(new(key, $"Another chosen skill is also named '{slug}', so this one was not written."));
                continue;
            }
            model.Name = slug;
            foreach (var target in record.Targets)
            {
                // Highest scope wins: a Global skill already reaches this tool from its global folder, so a project copy
                // would only make the tool list it twice. The project keeps the choice (the copy returns when the skill
                // turns Project-only) and the status reports it as served from Global.
                if (IsGlobalFor(model, target)) continue;
                // Each tool's documented project folder, from the provider registry.
                if (ProviderRegistry.Find(target) is not { Type: { } provider, ProjectFolder: { } projectFolder }) continue;
                var folder = projectFolder + "/";
                files[folder + slug + "/SKILL.md"] = _engine.RenderForProvider(provider, model);
                foreach (var (relative, content) in model.SupportingFiles ?? [])
                    files[folder + slug + "/" + SkillPaths.NormalizeRelative(relative)] = content;
            }
        }
        return files;
    }

    /// <summary>True when the tools already load this skill from their global folders (Global scope, synced, listed).</summary>
    public static bool ServedGlobally(CanonicalSkillModel model) => !model.IsCatalogOnly && ContextBudget.SkillTokens(model) > 0;

    /// <summary>True when global sync already delivers this skill to the tool behind a project target.</summary>
    public static bool IsGlobalFor(CanonicalSkillModel model, string target) =>
        ProviderRegistry.TargetType(target) is { } provider && model.IsGlobal && model.IsEnabledFor(provider);

    /// <summary>
    /// Writes a project's skill copies. <paramref name="only"/> (umbrella projects) limits the pass to these subfolders:
    /// the others are left as they are, and only ones that are gone are forgotten.
    /// </summary>
    private async Task ProjectAsync(WorkspaceRecord record, CancellationToken ct, string? focus = null, IReadOnlyList<string>? only = null)
    {
        _engine.EnsureWritable();
        var issues = new List<WorkspaceIssue>();
        var missing = new List<string>();
        string? movedFrom = null;
        if (!Directory.Exists(record.Path))
        {
            // Moved or renamed on the same volume: follow it and project into the new folder.
            if (FindMovedFolder(record) is not { } movedTo)
            {
                var state = FolderStateOf(record, false).State;
                issues.Add(new(record.Path, state == "recycled"
                    ? "The project folder is in the Recycle Bin. Restore it, or remove this project."
                    : "The project folder was not found. If you moved it to another drive or copied it, use Relocate folder to point the project at it."));
                _issues[record.Id] = issues;
                return;
            }
            movedFrom = record.Path;
            MoveRecord(record, movedTo);
        }
        var umbrella = record.Umbrella == true;
        // SKILL.md files first: a tool that opens a folder during the pass lists every skill as early as possible.
        var files = DesiredFiles(record, missing, issues)
            .OrderBy(file => file.Key.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        foreach (var slug in missing) issues.Add(new(slug, "This skill is no longer in your library."));
        AddSameGroupNotes(record, issues);
        var children = umbrella ? UmbrellaChildren(record.Path) : [];
        if (umbrella && children.Count == 0)
            issues.Add(new(record.Path, "This umbrella folder has no subfolders yet. New subfolders get the skills automatically."));
        var previousChildren = OwnedChildren(record);
        // Subfolders that were already gone when the pass started. One renamed or deleted during the pass is not forgotten
        // yet: its owned hashes let the next pass recognise the copies that moved with it.
        var gone = previousChildren.Where(child => !Directory.Exists(Path.Combine(record.Path, child))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moved = record.Owned.Where(item => ChildOf(item.Key) is { } child && gone.Contains(child))
            .Select(item => MovedKey(item.Key[(ChildOf(item.Key)!.Length + 1)..], item.Value)).ToHashSet(StringComparer.Ordinal);
        // An umbrella and a project registered in one of its subfolders write into the same folder: their skills merge
        // there, and neither overwrites as "foreign" nor deletes a copy the other still wants.
        var shared = NeighbourFiles(record, (umbrella ? children : [""])
            .SelectMany(folder => files.Select(file => SkillPaths.Within(record.Path, InFolder(folder, file.Key))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        // Thousands of copies live under the same few folders: each folder is checked for reparse points once per pass.
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var first = umbrella ? FocusFolder(record.Path, true, focus) : null;
        var folders = !umbrella ? [""] : (only ?? children)
            .OrderBy(child => string.Equals(child, first, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var promoted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < folders.Count; index++)
        {
            // A subfolder made or renamed while this pass runs goes next instead of waiting for the whole pass.
            if (umbrella) PromoteNewFolders(record, folders, index, written, promoted);
            var folder = folders[index];
            var root = folder.Length == 0 ? record.Path : Path.Combine(record.Path, folder);
            written.Add(folder);
            foreach (var (file, content) in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = InFolder(folder, file);
                BeforeFile?.Invoke(relative);
                // Renamed or deleted while we write: never bring it back.
                if (!Directory.Exists(root)) break;
                var path = SkillPaths.Resolve(record.Path, relative, verified);
                // Highest layer wins: a file the umbrella above already delivers into this folder belongs to the umbrella, so
                // this project does not claim (or rewrite) it; a copy it owned before is handed over below.
                if (shared.Above.Contains(path)) continue;
                desired.Add(relative);
                var hash = ContentHasher.ComputeRawFileHash(content);
                var onDisk = ReadHash(path);
                if (onDisk == hash)
                {
                    record.Owned[relative] = hash;
                    continue;
                }
                var owned = record.Owned.GetValueOrDefault(relative);
                if (onDisk is not null && onDisk != owned && !shared.IsTheirs(path, onDisk) && !moved.Contains(MovedKey(file, onDisk)))
                {
                    issues.Add(new(relative, owned is null
                        ? "A file the project already had is in the way. SkillDial left it untouched."
                        : "This copy was edited in the project. SkillDial kept the edit; edit the skill in SkillDial instead."));
                    continue;
                }
                try
                {
                    SkillPaths.AssertNoReparsePoints(Path.GetDirectoryName(path)!, verified);
                    // A project copy is regenerated from the library on every sync, so it skips the flush to disk.
                    await AtomicFileWriter.WriteTextAtomicallyAsync(path, content, ct, durable: false, within: root).ConfigureAwait(false);
                    record.Owned[relative] = hash;
                }
                catch (DirectoryNotFoundException) when (!Directory.Exists(root)) { break; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new(relative, error.Message));
                }
            }
            if (promoted.Remove(folder, out var seen)) ForgetFolder(record.Id, folder, seen);
        }

        // The project folder itself went away during the pass: leave the record alone, the next pass follows it.
        if (!Directory.Exists(record.Path)) return;
        foreach (var relative in record.Owned.Keys.Where(key => !desired.Contains(key)).ToArray())
        {
            var child = ChildOf(relative);
            if (child is not null && gone.Contains(child))
            {
                record.Owned.Remove(relative);
                continue;
            }
            // A targeted pass leaves other folders alone; a folder that vanished during this pass waits for the next one.
            if (only is not null && (child is null || !written.Contains(child))) continue;
            if (child is not null && umbrella && !Directory.Exists(Path.Combine(record.Path, child))) continue;
            var path = SkillPaths.Resolve(record.Path, relative, verified);
            if (shared.Wanted.Contains(Path.GetFullPath(path)))
            {
                // The neighbouring project still delivers this copy: hand it over instead of deleting it.
                record.Owned.Remove(relative);
                continue;
            }
            var onDisk = ReadHash(path);
            if (onDisk is null || onDisk == record.Owned[relative] || shared.IsTheirs(path, onDisk))
            {
                try
                {
                    if (onDisk is not null) File.Delete(path);
                    record.Owned.Remove(relative);
                    PruneEmptyFolders(child is null ? record.Path : Path.Combine(record.Path, child), Path.GetDirectoryName(path)!);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new(relative, error.Message));
                }
            }
            else
            {
                record.Owned.Remove(relative);
                issues.Add(new(relative, "Removed from the workspace, but the file was edited in the project, so SkillDial left it in place."));
            }
        }
        record.LastSyncedAt = DateTimeOffset.UtcNow;
        // Recorded on every sync: projects from before 2.1 get their identity, and a folder replaced at the same path takes over.
        record.FolderId = FolderTracker.Capture(record.Path) ?? record.FolderId;
        // Saved before the exclude blocks, so a "git init" handled right now reads the same owned files.
        await WriteAsync(record).ConfigureAwait(false);
        // Each child repository of an umbrella gets its own exclude block, and the umbrella's own block is cleared (and vice versa).
        WriteExcludeBlocks(record, only is null
            ? ExcludeFolders(record, previousChildren.Concat(OwnedChildren(record)))
            : written.Select(folder => Path.Combine(record.Path, folder)).ToList(), issues);
        // A targeted pass replaces only what it looked at; the notes about other subfolders stay.
        _issues[record.Id] = only is null ? issues :
        [
            .. (_issues.GetValueOrDefault(record.Id) ?? []).Where(issue => ChildOf(issue.Path) is { } child && !written.Contains(child) &&
                Directory.Exists(Path.Combine(record.Path, child))),
            .. issues
        ];
        if (movedFrom is not null)
        {
            RefreshUmbrellaWatchers();
            _engine.PublishNotice("projects", "moved", $"Project {record.Name} moved from {movedFrom} to {record.Path}; SkillDial followed it.");
        }
    }

    /// <summary>Puts subfolders that appeared while a pass runs at the front of its queue.</summary>
    private void PromoteNewFolders(WorkspaceRecord record, List<string> folders, int index, IReadOnlySet<string> written,
        Dictionary<string, long> promoted)
    {
        var waiting = SettledFolders(record.Id);
        if (waiting.Count == 0) return;
        foreach (var child in UmbrellaChildren(record.Path))
        {
            if (written.Contains(child) || !waiting.TryGetValue(child, out var seen)) continue;
            var queued = folders.FindIndex(index, item => string.Equals(item, child, StringComparison.OrdinalIgnoreCase));
            if (queued >= 0) folders.RemoveAt(queued);
            folders.Insert(index, child);
            promoted[child] = seen;
        }
    }

    private static string InFolder(string folder, string file) => folder.Length == 0 ? file : folder + "/" + file;

    private static string MovedKey(string file, string hash) => file.ToUpperInvariant() + "\n" + hash;

    private readonly object _excludeLock = new();

    /// <summary>Writes the project's <c>.git/info/exclude</c> block in each folder (the project folder, umbrella children).</summary>
    private void WriteExcludeBlocks(WorkspaceRecord record, IEnumerable<string> folders, List<WorkspaceIssue> issues)
    {
        lock (_excludeLock)
        {
            var keep = record.KeepLocal != false;
            var others = ReadAll().Where(other => other.Id != record.Id).Select(other => other.Path).ToArray();
            foreach (var folder in folders.Where(Directory.Exists))
            {
                var child = string.Equals(folder, record.Path, StringComparison.OrdinalIgnoreCase) ? null : Path.GetFileName(folder);
                IReadOnlyList<string> entries = !keep ? [] : child is null
                    ? GitExclude.EntriesFor(record.Owned.Keys.Where(key => ChildOf(key) is null))
                    : GitExclude.EntriesFor(record.Owned.Keys.Where(key => string.Equals(ChildOf(key), child, StringComparison.OrdinalIgnoreCase))
                        .Select(key => key[(child.Length + 1)..]));
                try
                {
                    var owner = ExcludeOwner(record, folder);
                    GitExclude.Write(folder, entries, owner);
                    // Before 1.10 an umbrella wrote its subfolder blocks without its own tag. Clear such a block unless it
                    // belongs to a project registered in that subfolder.
                    if (owner is not null && !others.Any(other => SamePath(other, folder)))
                        GitExclude.Write(folder, [], null);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new(".git/info/exclude", "Could not keep the skill folders out of Git: " + error.Message));
                }
            }
        }
    }

    /// <summary>The umbrella's per-subfolder copies: one per direct subfolder, none in the umbrella folder itself, the
    /// subfolder the AI works in first (so its copy is current as early as possible), then alphabetical.</summary>
    private static Dictionary<string, string> ExpandUmbrella(WorkspaceRecord record, Dictionary<string, string> desired, string? focus = null)
    {
        if (record.Umbrella != true) return desired;
        var first = FocusFolder(record.Path, true, focus);
        return UmbrellaChildren(record.Path)
            .OrderBy(child => string.Equals(child, first, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .SelectMany(child => desired.Select(file => (Key: child + "/" + file.Key, file.Value)))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string Full(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');

    private static bool SamePath(string left, string right) => string.Equals(Full(left), Full(right), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="inner"/> is registered on a direct, non-hidden subfolder of the umbrella <paramref name="umbrella"/>,
    /// so both write skill copies into that one folder.
    /// </summary>
    private static bool WritesInto(WorkspaceRecord umbrella, WorkspaceRecord inner)
    {
        if (umbrella.Umbrella != true || inner.Umbrella == true) return false;
        var parent = Path.GetDirectoryName(Full(inner.Path));
        return parent is not null && SamePath(parent, umbrella.Path) && !IsIgnoredName(Path.GetFileName(Full(inner.Path)));
    }

    /// <summary>Projects that write into the same folders as <paramref name="record"/>.</summary>
    private IEnumerable<(WorkspaceRecord Other, string Relation)> Neighbours(WorkspaceRecord record)
    {
        foreach (var other in ReadAll().Where(item => item.Id != record.Id))
        {
            if (WritesInto(other, record)) yield return (other, "umbrella");
            else if (WritesInto(record, other)) yield return (other, "subfolder_project");
        }
    }

    private sealed record SharedFiles(Dictionary<string, string> Owned, HashSet<string> Wanted, HashSet<string> Above)
    {
        /// <summary>The file on disk is exactly what a neighbouring project wrote, so it is SkillDial's and may be replaced.</summary>
        public bool IsTheirs(string path, string hash) => Owned.TryGetValue(Path.GetFullPath(path), out var theirs) && theirs == hash;
    }

    /// <summary>
    /// The files neighbouring projects own (with the hash they wrote), the files they currently want and, of those, the
    /// ones an umbrella above <paramref name="record"/> delivers, by full path. A subfolder project below an umbrella
    /// record does not want what <paramref name="mine"/> (the umbrella's own files) already covers.
    /// </summary>
    private SharedFiles NeighbourFiles(WorkspaceRecord record, IReadOnlySet<string>? mine = null)
    {
        var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var above = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (other, relation) in Neighbours(record))
        {
            if (!Directory.Exists(other.Path)) continue;
            foreach (var (relative, hash) in other.Owned)
                owned[SkillPaths.Within(other.Path, relative)] = hash;
            foreach (var relative in ExpandUmbrella(other, DesiredFiles(other, [])).Keys)
            {
                var full = SkillPaths.Within(other.Path, relative);
                if (relation == "subfolder_project" && mine is not null && mine.Contains(full)) continue;
                wanted.Add(full);
                if (relation == "umbrella") above.Add(full);
            }
        }
        return new SharedFiles(owned, wanted, above);
    }

    private IReadOnlyList<string> ChildProjects(WorkspaceRecord record) =>
        Neighbours(record).Where(item => item.Relation == "subfolder_project").Select(item => item.Other.Id).ToArray();

    /// <summary>Skills of this project that an umbrella above delivers into its folder, so the project itself writes no copy.</summary>
    private IReadOnlyList<string> ServedByUmbrella(WorkspaceRecord record)
    {
        var above = Neighbours(record).Where(item => item.Relation == "umbrella")
            .SelectMany(item => EffectiveSkills(item.Other)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return EffectiveSkills(record).Where(key => above.Contains(key) && _engine.GetSkill(key) is { } model && !ServedGlobally(model)).ToArray();
    }

    /// <summary>After an umbrella changes, the projects in its subfolders claim (or hand back) the copies it no longer (or now) delivers.</summary>
    private async Task ReprojectChildrenAsync(WorkspaceRecord record, CancellationToken ct, IReadOnlyList<string>? alsoIds = null)
    {
        foreach (var id in ChildProjects(record).Concat(alsoIds ?? []).Distinct(StringComparer.Ordinal).ToArray())
        {
            WorkspaceRecord child;
            try { child = Read(id); }
            catch (Exception error) when (error is KeyNotFoundException or IOException or System.Text.Json.JsonException) { continue; }
            if (!Directory.Exists(child.Path)) continue;
            try { await ProjectAsync(child, ct).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The tag of an umbrella's exclude block in one of its subfolders, so it never shares markers with the block of a
    /// project registered in that subfolder (each would erase the other's entries). Only umbrella copies live in subfolders
    /// (also right after umbrella mode was turned off, when those blocks are cleared). Null for a project's own folder.
    /// </summary>
    private static string? ExcludeOwner(WorkspaceRecord record, string folder) =>
        !SamePath(folder, record.Path) ? "umbrella " + Path.GetFileName(Full(record.Path)) : null;

    /// <summary>The umbrella child a project-relative path belongs to, or null for a path in the project folder itself
    /// (those start with a tool folder such as <c>.claude</c>; umbrella children never start with a dot).</summary>
    private static string? ChildOf(string relative)
    {
        var slash = relative.IndexOf('/');
        return slash > 0 && relative[0] != '.' ? relative[..slash] : null;
    }

    private static HashSet<string> OwnedChildren(WorkspaceRecord record) =>
        record.Owned.Keys.Select(ChildOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The project folder plus every existing child folder whose exclude block may need writing.</summary>
    private static List<string> ExcludeFolders(WorkspaceRecord record, IEnumerable<string> children)
    {
        var names = children.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (record.Umbrella == true) names.UnionWith(UmbrellaChildren(record.Path));
        var folders = new List<string> { record.Path };
        folders.AddRange(names.Order(StringComparer.OrdinalIgnoreCase).Select(name => Path.Combine(record.Path, name)).Where(Directory.Exists));
        return folders;
    }

    private static void PruneEmptyFolders(string projectRoot, string directory)
    {
        var root = Path.GetFullPath(projectRoot).TrimEnd('\\', '/');
        var current = Path.GetFullPath(directory);
        // Remove the now-empty skill folder and its empty parents, but never a top-level folder like .claude itself.
        while (current.Length > root.Length && SkillPaths.IsInside(root, current) && Directory.Exists(current) &&
               !Directory.EnumerateFileSystemEntries(current).Any() &&
               Path.GetDirectoryName(current) is { } parent && !string.Equals(Path.GetFullPath(parent).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Delete(current);
            current = parent;
        }
    }

    private static string? ReadHash(string path)
    {
        if (!File.Exists(path)) return null;
        try { return ContentHasher.ComputeRawFileHash(File.ReadAllBytes(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "unreadable"; }
    }

    /// <summary>Checks that a folder could become a project (exists, not a drive, the user folder or an AI tool folder) without registering it.</summary>
    public string CheckProjectPath(string path) => ValidateProjectPath(path);

    private string ValidateProjectPath(string path, bool mustExist = true)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Choose a project folder.");
        var full = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');
        if (mustExist && !Directory.Exists(full)) throw new ArgumentException("That folder does not exist: " + full);
        if (Path.GetPathRoot(full)?.TrimEnd('\\', '/') == full) throw new ArgumentException("Choose a project folder, not a whole drive.");
        var home = Path.GetFullPath(_discovery.UserHomeRoot).TrimEnd('\\', '/');
        // The user folder holds the global AI folders; projecting there would fight the global sync.
        if (string.Equals(full, home, StringComparison.OrdinalIgnoreCase) || SkillPaths.IsInside(full, home))
            throw new ArgumentException("Your user folder already receives the global library. Choose a project folder inside it instead.");
        if (SkillPaths.IsInside(_discovery.SkillDialRoot, full) ||
            ProviderRegistry.All.SelectMany(provider => provider.DetectAny.Concat(provider.GlobalRoots.Select(root => root.Path.Split('/')[0])))
                .Append(".claude").Append(".codex").Distinct()
                .Any(folder => SkillPaths.IsInside(Path.Combine(home, folder), full)))
            throw new ArgumentException("That folder belongs to SkillDial or an AI tool. Choose your project's own folder.");
        SkillPaths.AssertNoReparsePoints(full);
        return full;
    }

    private WorkspaceStatus Status(WorkspaceRecord record)
    {
        var issues = _issues.GetValueOrDefault(record.Id) ?? [];
        var via = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var delivered = EffectiveSkills(record, via);
        var models = delivered.Select(key => (Key: key, Model: _engine.GetSkill(key))).ToArray();
        var missing = models.Where(item => item.Model is null).Select(item => item.Key).ToArray();
        // Chosen here but Global: served from the tools' global folders, so no project copy is written.
        var alsoGlobal = models.Where(item => item.Model is { } model && ServedGlobally(model)).Select(item => item.Key).ToArray();
        var off = models.Where(item => item.Model?.Scope == CanonicalSkillModel.ScopeOff).Select(item => item.Key).ToArray();
        var exists = Directory.Exists(record.Path);
        var umbrella = record.Umbrella == true;
        var children = umbrella && exists ? UmbrellaChildren(record.Path) : null;
        var git = exists && (GitExclude.FindRepository(record.Path) is not null ||
            children is not null && children.Any(child => IsGitRoot(Path.Combine(record.Path, child))));
        var shared = Neighbours(record).Select(item => new SharedProject(item.Other.Id, item.Other.Name, item.Other.Path, item.Relation, EffectiveSkills(item.Other))).ToList();
        var (state, movedTo) = FolderStateOf(record, exists);
        return new WorkspaceStatus(record.Id, record.Name, record.Path, exists, record.Skills, record.Targets,
            record.Owned.Count, record.LastSyncedAt, issues, missing, record.KeepLocal != false,
            git, alsoGlobal, off, umbrella, children, shared.Count > 0 ? shared : null, ServedByUmbrella(record),
            record.Tags, record.Exclude, delivered,
            via.ToDictionary(item => item.Key, item => (IReadOnlyList<string>)item.Value, StringComparer.OrdinalIgnoreCase),
            state, record.MovedFrom, record.MovedAt, movedTo, PrimaryIdOf(record) is var root && root != record.Id ? root : null);
    }

    private string RecordPath(string id)
    {
        if (id.Length is 0 or > 40 || !id.All(char.IsAsciiLetterOrDigit)) throw new KeyNotFoundException("This workspace does not exist.");
        return Path.Combine(Root, id + ".json");
    }

    public WorkspaceRecord Read(string id)
    {
        var path = RecordPath(id);
        if (!File.Exists(path)) throw new KeyNotFoundException("This workspace does not exist.");
        var record = JsonSerializer.Deserialize<WorkspaceRecord>(File.ReadAllText(path)) ?? throw new InvalidDataException("The workspace record is empty.");
        record.Owned = new Dictionary<string, string>(record.Owned ?? [], StringComparer.OrdinalIgnoreCase);
        record.Skills ??= [];
        record.Tags ??= [];
        record.Exclude ??= [];
        // Records from SkillDial 1.x may name tools that no longer get project copies; their owned files are withdrawn on the next sync.
        record.Targets = WorkspaceTargets.Normalize(record.Targets);
        return record;
    }

    private IEnumerable<WorkspaceRecord> ReadAll()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var file in Directory.EnumerateFiles(Root, "*.json"))
        {
            WorkspaceRecord? record = null;
            try { record = Read(Path.GetFileNameWithoutExtension(file)); }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidDataException) { }
            if (record is not null) yield return record;
        }
    }

    private async Task WriteAsync(WorkspaceRecord record)
    {
        _engine.EnsureWritable();
        Directory.CreateDirectory(Root);
        await AtomicFileWriter.WriteTextAtomicallyAsync(RecordPath(record.Id), JsonSerializer.Serialize(record, Json)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_umbrellaWatchers)
        {
            _disposed = true;
            foreach (var watch in _umbrellaWatchers.Values) { watch.Watcher.Dispose(); watch.Timer.Dispose(); }
            _umbrellaWatchers.Clear();
        }
        _engine.SkillChanged -= OnSkillChanged;
        _debounce.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// Keeps SkillDial's generated project skill folders out of Git through the repository's <c>info/exclude</c> file, which
/// works like .gitignore but is never committed. SkillDial only edits its own marked block.
/// </summary>
public static class GitExclude
{
    public const string Begin = "# >>> SkillDial project skills (managed by SkillDial; edit in the Projects tab) >>>";
    public const string End = "# <<< SkillDial project skills <<<";
    /// <summary>Markers written before the 3.0 rename. A block that starts with one is read as SkillDial's own block for
    /// the same path and owner, and the next write replaces it with the current markers.</summary>
    public const string PreRenameBegin = "# >>> SkillHub project skills (managed by SkillHub; edit in the Projects tab) >>>";
    public const string PreRenameEnd = "# <<< SkillHub project skills <<<";

    /// <summary>One entry per generated skill folder or rule file, relative to the project folder.</summary>
    public static IReadOnlyList<string> EntriesFor(IEnumerable<string> ownedFiles)
    {
        var entries = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ownedFiles)
        {
            var parts = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var skills = Array.FindIndex(parts, part => part.Equals("skills", StringComparison.OrdinalIgnoreCase));
            entries.Add(skills >= 0 && skills + 1 < parts.Length - 1 ? string.Join('/', parts[..(skills + 2)]) + "/" : string.Join('/', parts));
        }
        return [.. entries];
    }

    /// <summary>The repository root and the exclude file for a folder inside a Git work tree, or null.</summary>
    public static (string Root, string ExcludePath)? FindRepository(string folder)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(folder)); current is not null; current = current.Parent)
        {
            var dotGit = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(dotGit)) return (current.FullName, Path.Combine(dotGit, "info", "exclude"));
            if (!File.Exists(dotGit)) continue;
            // A linked worktree or submodule: ".git" is a file that points at the real Git directory.
            var line = File.ReadLines(dotGit).FirstOrDefault(text => text.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
            if (line is null) return null;
            var gitDir = Path.GetFullPath(Path.Combine(current.FullName, line["gitdir:".Length..].Trim()));
            var common = Path.Combine(gitDir, "commondir");
            if (File.Exists(common)) gitDir = Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(common).Trim()));
            return (current.FullName, Path.Combine(gitDir, "info", "exclude"));
        }
        return null;
    }

    /// <summary>The marker lines of one project's block. A project in a subfolder of the repository gets its own block,
    /// so several SkillDial projects inside one repository (a monorepo, an umbrella repo) never erase each other's entries.</summary>
    public static (string Begin, string End) MarkersFor(string prefix, string? owner = null)
    {
        var suffix = (prefix.Length == 0 ? string.Empty : " /" + prefix.TrimEnd('/')) + (string.IsNullOrEmpty(owner) ? string.Empty : " [" + owner + "]");
        return (Begin + suffix, End + suffix);
    }

    /// <summary>Replaces this project's block with <paramref name="entries"/>; an empty list removes it. Outside Git: nothing to do.</summary>
    /// <param name="owner">Tags the block when the folder can hold several SkillDial blocks for the same path, as an umbrella's
    /// block next to the block of a project registered in that subfolder.</param>
    public static void Write(string projectFolder, IReadOnlyList<string> entries, string? owner = null)
    {
        if (FindRepository(projectFolder) is not { } repository) return;
        var prefix = Path.GetRelativePath(repository.Root, Path.GetFullPath(projectFolder)).Replace('\\', '/');
        prefix = prefix == "." ? string.Empty : prefix.TrimEnd('/') + "/";
        var (begin, end) = MarkersFor(prefix, owner);
        var suffix = begin[Begin.Length..];
        var legacyBegin = PreRenameBegin + suffix;
        var existing = File.Exists(repository.ExcludePath) ? File.ReadAllText(repository.ExcludePath) : string.Empty;
        var kept = new List<string>();
        List<string>? block = null;
        var blockIsOurs = false;
        foreach (var line in existing.Replace("\r\n", "\n").Split('\n'))
        {
            if (block is null && (line.StartsWith(Begin, StringComparison.Ordinal) || line.StartsWith(PreRenameBegin, StringComparison.Ordinal)))
            {
                block = [line];
                blockIsOurs = line == begin || line == legacyBegin;
                continue;
            }
            if (block is null) { kept.Add(line); continue; }
            block.Add(line);
            if (!line.StartsWith(End, StringComparison.Ordinal) && !line.StartsWith(PreRenameEnd, StringComparison.Ordinal)) continue;
            // A block written before per-project markers (1.5.x) belongs to this project when all its entries do.
            var body = block.Skip(1).Take(block.Count - 2).Where(entry => entry.Length > 0).ToList();
            var legacyOurs = owner is null && (block[0] == Begin || block[0] == PreRenameBegin) && prefix.Length > 0 && body.Count > 0 &&
                body.All(entry => entry.StartsWith("/" + prefix, StringComparison.OrdinalIgnoreCase));
            if (!blockIsOurs && !legacyOurs) kept.AddRange(block);
            block = null;
        }
        if (block is not null && !blockIsOurs) kept.AddRange(block);
        while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);
        if (entries.Count > 0)
        {
            if (kept.Count > 0) kept.Add(string.Empty);
            kept.Add(begin);
            kept.AddRange(entries.Select(entry => "/" + prefix + entry.TrimStart('/')));
            kept.Add(end);
        }
        var next = kept.Count == 0 ? string.Empty : string.Join('\n', kept) + "\n";
        if (next == existing.Replace("\r\n", "\n") || next.Length == 0 && !File.Exists(repository.ExcludePath)) return;
        // Never recreates a repository that was renamed or deleted meanwhile: only "info" may be missing.
        var gitDirectory = Path.GetDirectoryName(Path.GetDirectoryName(repository.ExcludePath))!;
        AtomicFileWriter.WriteTextAtomicallyAsync(repository.ExcludePath, next, within: gitDirectory).GetAwaiter().GetResult();
    }
}
