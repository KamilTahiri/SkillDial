namespace SkillSync.Daemon.Core.Engine;

/// <summary>What relocating a project to another folder would keep: how many of its SkillDial copies are already there.</summary>
public sealed record RelocatePreview(string Path, int OwnedFiles, int Found, int Edited, bool Umbrella, IReadOnlyList<string>? Children);

/// <summary>
/// Moved project folders (2.1). A project remembers its folder's NTFS/ReFS identity, so a move or rename on the same volume
/// is followed automatically: the record keeps its skills, tags, owned hashes and umbrella flag and only its path changes.
/// A folder moved to another drive, or copied and deleted, gets a new identity; the project then shows "Folder missing"
/// and Relocate points it at the new folder, where the owned-hash rules decide what to rewrite.
/// </summary>
public sealed partial class WorkspaceService
{
    private readonly Dictionary<string, (string State, string? MovedTo)> _folderStates = new(StringComparer.Ordinal);

    private (string State, string? MovedTo) FolderStateOf(WorkspaceRecord record, bool exists)
    {
        if (exists) return ("ok", null);
        lock (_folderStates) return _folderStates.TryGetValue(record.Id, out var state) ? state : ("missing", null);
    }

    private void SetFolderState(string id, string state, string? movedTo = null)
    {
        lock (_folderStates)
        {
            if (state == "ok") _folderStates.Remove(id);
            else _folderStates[id] = (state, movedTo);
        }
    }

    /// <summary>
    /// The folder a missing project moved to, when its identity resolves to a usable project folder. Records why it does not
    /// (missing, or in the Recycle Bin, which is a deleted folder and never followed).
    /// </summary>
    private string? FindMovedFolder(WorkspaceRecord record)
    {
        if (record.FolderId is null || FolderTracker.Resolve(record.FolderId) is not { Path: { } path } found)
        {
            SetFolderState(record.Id, "missing");
            return null;
        }
        if (found.InRecycleBin)
        {
            SetFolderState(record.Id, "recycled");
            return null;
        }
        if (MoveProblem(record, path) is not null)
        {
            SetFolderState(record.Id, "missing");
            return null;
        }
        return path;
    }

    /// <summary>Why the project cannot live in <paramref name="path"/>, or null when it can.</summary>
    private string? MoveProblem(WorkspaceRecord record, string path)
    {
        if (FolderTracker.IsInRecycleBin(path)) return "That folder is in the Recycle Bin.";
        try { path = ValidateProjectPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return error.Message; }
        return ReadAll().Any(other => other.Id != record.Id && SamePath(other.Path, path))
            ? "Another project already uses that folder." : null;
    }

    /// <summary>
    /// Points the record at its new folder. The owned paths are relative, so they carry over; exclude blocks the old
    /// location left behind are cleared (a repository above the old path, an umbrella's blocks tagged with its old name).
    /// The caller projects and writes the record.
    /// </summary>
    private void MoveRecord(WorkspaceRecord record, string newPath)
    {
        var old = Full(record.Path);
        var next = Full(newPath);
        var oldName = Path.GetFileName(old);
        TryClearExclude(old, null);
        if (record.Umbrella == true && !string.Equals(oldName, Path.GetFileName(next), StringComparison.OrdinalIgnoreCase))
            foreach (var child in UmbrellaChildren(next)) TryClearExclude(Path.Combine(next, child), "umbrella " + oldName);
        record.Path = next;
        record.MovedFrom = old;
        record.MovedAt = DateTimeOffset.UtcNow;
        record.FolderId = FolderTracker.Capture(next) ?? record.FolderId;
        SetFolderState(record.Id, "ok");
    }

    private static void TryClearExclude(string folder, string? owner)
    {
        try { GitExclude.Write(folder, [], owner); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// Finds every registered project whose folder is missing and follows the ones that moved on the same volume; records
    /// the identity of folders that do not have one yet (projects from before 2.1). In inspect-only mode nothing is written:
    /// a moved folder is only reported (folder_state "moved", moved_to).
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceStatus>> FollowMovedFoldersAsync(CancellationToken ct = default)
    {
        var followed = new List<WorkspaceStatus>();
        foreach (var record in ReadAll().ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(record.Path))
            {
                SetFolderState(record.Id, "ok");
                if (record.FolderId is null && !_engine.IsInspectOnly) await BackfillIdentityAsync(record.Id, ct).ConfigureAwait(false);
                continue;
            }
            if (FindMovedFolder(record) is not { } moved) continue;
            if (_engine.IsInspectOnly)
            {
                SetFolderState(record.Id, "moved", moved);
                continue;
            }
            try { followed.Add(await SyncAsync(record.Id, ct).ConfigureAwait(false)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException) { }
        }
        return followed;
    }

    private async Task BackfillIdentityAsync(string id, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            if (record.FolderId is not null || !Directory.Exists(record.Path) || FolderTracker.Capture(record.Path) is not { } identity) return;
            record.FolderId = identity;
            await WriteAsync(record).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or KeyNotFoundException) { }
        finally { _gate.Release(); }
    }

    /// <summary>How many of the project's SkillDial copies already sit in <paramref name="path"/> (unchanged or edited).</summary>
    public RelocatePreview PreviewRelocate(string id, string path)
    {
        var record = Read(id);
        var full = ValidateProjectPath(path);
        if (MoveProblem(record, full) is { } problem) throw new ArgumentException(problem);
        int found = 0, edited = 0;
        foreach (var (relative, hash) in record.Owned)
        {
            string file;
            try { file = SkillPaths.Within(full, relative); }
            catch (Exception error) when (error is ArgumentException or IOException) { continue; }
            var onDisk = ReadHash(file);
            if (onDisk == hash) found++;
            else if (onDisk is not null) edited++;
        }
        return new RelocatePreview(full, record.Owned.Count, found, edited, record.Umbrella == true,
            record.Umbrella == true ? UmbrellaChildren(full) : null);
    }

    /// <summary>
    /// Points a project whose folder is gone at <paramref name="path"/> (a move to another drive, a copy), keeping its skills,
    /// tags, settings and owned hashes. Copies found unchanged stay SkillDial's, missing ones are written again and edited
    /// ones are left alone and reported, exactly as on any sync.
    /// </summary>
    public async Task<WorkspaceStatus> RelocateAsync(string id, string path, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        var full = ValidateProjectPath(path);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            if (!SamePath(record.Path, full))
            {
                if (Directory.Exists(record.Path))
                    throw new ArgumentException($"The project folder still exists at {record.Path}. Move the folder first, or remove this project and add the new folder.");
                if (MoveProblem(record, full) is { } problem) throw new ArgumentException(problem);
                MoveRecord(record, full);
            }
            await ProjectAsync(record, ct).ConfigureAwait(false);
            await ReprojectChildrenAsync(record, ct).ConfigureAwait(false);
            RefreshUmbrellaWatchers();
            _engine.PublishNotice("projects", "relocated", $"Project {record.Name} now uses {record.Path}.");
            return Status(record);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Forgets the "moved from" notice once the user has seen it.</summary>
    public async Task<WorkspaceStatus> DismissMoveNoticeAsync(string id, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = Read(id);
            if (record.MovedFrom is not null)
            {
                record.MovedFrom = null;
                record.MovedAt = null;
                await WriteAsync(record).ConfigureAwait(false);
            }
            return Status(record);
        }
        finally { _gate.Release(); }
    }
}
