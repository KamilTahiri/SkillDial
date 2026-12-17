namespace SkillSync.Daemon.Core.Engine;

/// <summary>
/// Linked directories (2.2): one project, several folders. Each folder stays its own <see cref="WorkspaceRecord"/> (path,
/// folder identity, owned hashes, umbrella flag, watcher and exclude blocks), so every path-safety rule applies unchanged.
/// A linked record points at the project's primary record with <see cref="WorkspaceRecord.Follows"/> and holds a copy of
/// the shared selection (skills, tags, exclusions, targets, name). The primary is authoritative: every selection change
/// goes through <see cref="UpdateAsync"/>, which writes it to all directories, and <see cref="RepairGroupsAsync"/> repairs
/// a copy that drifted or a group whose primary disappeared.
/// </summary>
public sealed partial class WorkspaceService
{
    private bool RecordExists(string id)
    {
        try { return File.Exists(RecordPath(id)); }
        catch (KeyNotFoundException) { return false; }
    }

    /// <summary>The id of the project's primary record: <see cref="WorkspaceRecord.Follows"/> while that record exists, else its own.</summary>
    private string PrimaryIdOf(WorkspaceRecord record) =>
        record.Follows is { Length: > 0 } primary && primary != record.Id && RecordExists(primary) ? primary : record.Id;

    /// <summary>
    /// Every directory of <paramref name="record"/>'s project, primary first, then linked directories oldest first.
    /// <paramref name="record"/> itself is the instance in the list, so changes made to it are the ones written.
    /// </summary>
    private List<WorkspaceRecord> GroupOf(WorkspaceRecord record)
    {
        var root = PrimaryIdOf(record);
        var members = ReadAll().Where(item => item.Id == root || item.Follows == root && item.Id != root)
            .Select(item => item.Id == record.Id ? record : item)
            .OrderBy(item => item.Id == root ? 0 : 1).ThenBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToList();
        if (!members.Any(item => item.Id == record.Id)) members.Add(record);
        return members;
    }

    /// <summary>The ids of every directory of the project that <paramref name="id"/> belongs to, primary first.</summary>
    public IReadOnlyList<string> DirectoryIds(string id) => GroupOf(Read(id)).Select(item => item.Id).ToList();

    private static void CopySelection(WorkspaceRecord from, WorkspaceRecord to)
    {
        to.Skills = [.. from.Skills];
        to.Tags = [.. from.Tags];
        to.Exclude = [.. from.Exclude];
        to.Targets = [.. from.Targets];
        to.Name = from.Name;
    }

    private static bool SameSelection(WorkspaceRecord left, WorkspaceRecord right) =>
        left.Skills.SequenceEqual(right.Skills, StringComparer.OrdinalIgnoreCase) && left.Tags.SequenceEqual(right.Tags, StringComparer.OrdinalIgnoreCase) &&
        left.Exclude.SequenceEqual(right.Exclude, StringComparer.OrdinalIgnoreCase) && left.Targets.SequenceEqual(right.Targets, StringComparer.OrdinalIgnoreCase) &&
        string.Equals(left.Name, right.Name, StringComparison.Ordinal);

    /// <summary>
    /// Why these directories cannot belong to one project, or null. A folder directly inside an umbrella directory of the
    /// same project would receive exactly the skills that umbrella already writes there, so it would never hold a copy.
    /// </summary>
    private static string? SameGroupConflict(IReadOnlyList<WorkspaceRecord> members)
    {
        foreach (var umbrella in members.Where(item => item.Umbrella == true))
        {
            foreach (var other in members.Where(item => item.Id != umbrella.Id))
            {
                var full = Full(other.Path);
                if (Path.GetDirectoryName(full) is { } parent && SamePath(parent, umbrella.Path) && !IsIgnoredName(Path.GetFileName(full)))
                    return $"{full} is a direct subfolder of {Full(umbrella.Path)}, an umbrella directory of this project that already writes these skills there. " +
                        "Add the umbrella's parent folder instead, or turn umbrella mode off.";
            }
        }
        return null;
    }

    /// <summary>
    /// Adds <paramref name="path"/> to the project <paramref name="projectId"/> belongs to. A new folder becomes a linked
    /// directory with the project's selection; a folder that is already a standalone project (without directories of its own)
    /// joins and takes the project's selection. Returns the directory after its files were written.
    /// </summary>
    public async Task<WorkspaceStatus> AddDirectoryAsync(string projectId, string path, bool? umbrella = null, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        var full = ValidateProjectPath(path);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var members = GroupOf(Read(projectId));
            var primary = members[0];
            var all = ReadAll().ToList();
            var record = all.FirstOrDefault(item => SamePath(item.Path, full));
            IReadOnlyList<string> childrenBefore = [];
            if (record is not null)
            {
                if (members.Any(item => item.Id == record.Id)) return Status(members.First(item => item.Id == record.Id));
                if (PrimaryIdOf(record) != record.Id)
                    throw new ArgumentException($"{full} is already a directory of the project '{record.Name}'. Detach it there first.");
                if (all.Any(item => item.Follows == record.Id && item.Id != record.Id))
                    throw new ArgumentException($"{full} is the project '{record.Name}', which has directories of its own. Remove or detach them first.");
                childrenBefore = ChildProjects(record);
            }
            else
            {
                record = new WorkspaceRecord
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Path = full,
                    FolderId = FolderTracker.Capture(full),
                    KeepLocal = primary.KeepLocal
                };
            }
            record.Follows = primary.Id;
            CopySelection(primary, record);
            if (umbrella is not null) record.Umbrella = umbrella.Value ? true : null;
            if (SameGroupConflict([.. members, record]) is { } conflict) throw new ArgumentException(conflict);
            await ProjectAsync(record, ct).ConfigureAwait(false);
            await ReprojectChildrenAsync(record, ct, childrenBefore).ConfigureAwait(false);
            RefreshUmbrellaWatchers();
            _engine.PublishNotice("projects", "directory-added", $"{full} now gets the skills of project {primary.Name}.");
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Turns a directory into its own project, named after its folder, with the selection it has now. Detaching the primary
    /// promotes the oldest linked directory, which keeps the project's name. No file changes: the selection is the same.
    /// </summary>
    public async Task<WorkspaceStatus> DetachAsync(string id, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            var members = GroupOf(record);
            if (members.Count < 2) throw new ArgumentException("This folder is not linked to other directories.");
            if (members[0].Id == record.Id) await PromoteAsync(members.Skip(1).ToList()).ConfigureAwait(false);
            record.Follows = null;
            record.Name = Path.GetFileName(Full(record.Path));
            await WriteAsync(record).ConfigureAwait(false);
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Makes the first of <paramref name="followers"/> (oldest) the project's primary and points the others at it. The promoted
    /// record already holds the selection and the project's name, so nothing is renamed or reprojected (a copy that drifted is
    /// left to <see cref="RepairGroupsAsync"/>, which also projects it). Caller holds the gate.
    /// </summary>
    private async Task PromoteAsync(IReadOnlyList<WorkspaceRecord> followers)
    {
        if (followers.Count == 0) return;
        var promoted = followers[0];
        promoted.Follows = null;
        await WriteAsync(promoted).ConfigureAwait(false);
        foreach (var other in followers.Skip(1))
        {
            other.Follows = promoted.Id;
            await WriteAsync(other).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Startup repair: a group whose primary is gone (a crash between removing it and promoting) promotes its oldest directory;
    /// a link to a linked directory is pointed at that directory's primary; a copy that differs from the primary's selection is
    /// rewritten and projected. Inspect-only mode changes nothing. Returns how many records were repaired.
    /// </summary>
    public async Task<int> RepairGroupsAsync(CancellationToken ct = default)
    {
        if (_engine.IsInspectOnly) return 0;
        var repaired = 0;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = ReadAll().ToList();
            var byId = all.ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var orphans in all.Where(item => item.Follows is { Length: > 0 } primary && primary != item.Id && !byId.ContainsKey(primary))
                         .GroupBy(item => item.Follows!, StringComparer.Ordinal).ToList())
            {
                await PromoteAsync(orphans.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToList()).ConfigureAwait(false);
                repaired += orphans.Count();
            }
            all = ReadAll().ToList();
            byId = all.ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var record in all.Where(item => item.Follows is { Length: > 0 }))
            {
                ct.ThrowIfCancellationRequested();
                if (record.Follows == record.Id || !byId.TryGetValue(record.Follows!, out var primary)) { record.Follows = null; await WriteAsync(record).ConfigureAwait(false); repaired++; continue; }
                // Links always point at a primary: flatten a link to a linked directory.
                if (primary.Follows is { Length: > 0 } above && byId.TryGetValue(above, out var top) && top.Follows is null)
                {
                    record.Follows = top.Id;
                    primary = top;
                }
                if (SameSelection(primary, record) && record.Follows == primary.Id) continue;
                CopySelection(primary, record);
                try { await ProjectAsync(record, ct).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await WriteAsync(record).ConfigureAwait(false); }
                repaired++;
            }
        }
        finally { _gate.Release(); }
        if (repaired > 0) RefreshUmbrellaWatchers();
        return repaired;
    }

    /// <summary>Syncs every directory of the project <paramref name="id"/> belongs to, one gate pass each; returns <paramref name="id"/>'s status.</summary>
    public async Task<WorkspaceStatus> SyncProjectAsync(string id, CancellationToken ct = default)
    {
        WorkspaceStatus? result = null;
        foreach (var member in DirectoryIds(id))
        {
            var status = await SyncAsync(member, ct).ConfigureAwait(false);
            if (member == id) result = status;
        }
        return result ?? Get(id);
    }

    /// <summary>A linked directory that sits directly inside an umbrella directory of its own project receives nothing of its own.</summary>
    private void AddSameGroupNotes(WorkspaceRecord record, List<WorkspaceIssue> issues)
    {
        var root = PrimaryIdOf(record);
        foreach (var (other, relation) in Neighbours(record))
        {
            if (relation != "umbrella" || PrimaryIdOf(other) != root) continue;
            issues.Add(new(record.Path, $"This directory now sits directly inside {other.Path}, an umbrella directory of the same project that already writes these skills here. Remove this directory, or move it out."));
        }
    }
}
