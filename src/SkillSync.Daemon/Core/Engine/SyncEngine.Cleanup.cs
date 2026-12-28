using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

public sealed partial class SyncEngine
{
    private bool IsProtectedCopy(string id) => _ledger.Skills.Values.Any(entry => entry.Targets.Values.Any(target =>
        SkillPaths.Comparer.Equals(target.Pending?.RestoreSnapshotId, id) ||
        !entry.Deleted && target.State == "synced" && target.Replacement is { } undo &&
        undo.Revision == entry.Revision && SkillPaths.Comparer.Equals(undo.SnapshotId, id)));

    private string TrashFolder(string slug, SkillLedgerEntry entry)
    {
        if (!entry.Deleted || entry.Tombstone is not { } key || RequireSlug(slug) != slug ||
            ProviderDiscoveryService.IsLegacyBootstrap(slug) || !key.StartsWith(slug + "-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(key[(slug.Length + 1)..], "N", out _))
            throw new SkillConflictException("Invalid Trash entry.");
        return SkillPaths.Resolve(_discovery.TrashRoot, key);
    }

    // Include every descendant, even files outside the supported bundle format. Do not follow links.
    private static string TrashRevision(string folder)
    {
        var root = new DirectoryInfo(folder);
        var manifest = new List<string> { root.Name };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            SkillPaths.AssertNoReparsePoints(directory.FullName);
            foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                if (manifest.Count > 8192 || item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Unable to safely inspect this Trash folder.");
                manifest.Add($"{Path.GetRelativePath(folder, item.FullName)}|{item.LastWriteTimeUtc.Ticks}|{(item as FileInfo)?.Length}");
                if (item is DirectoryInfo child) pending.Push(child);
            }
        }
        return ContentHasher.ComputeFileRevisionHash(string.Join('\n', manifest));
    }

    private TrashSkill ReadTrashSkill(string slug, SkillLedgerEntry entry, HashSet<string> installed)
    {
        var fallback = new TrashSkill(slug, CanonicalSkillModel.HumanizeSlug(slug), null, entry.DeletedAt, [],
            "unavailable", null, null);
        try
        {
            var folder = TrashFolder(slug, entry);
            try
            {
                if (!File.GetAttributes(folder).HasFlag(FileAttributes.Directory)) return fallback;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return fallback with { State = "missing", Revision = ContentHasher.ComputeFileRevisionHash("missing:" + entry.Tombstone) };
            }
            var revision = TrashRevision(folder);
            fallback = fallback with { State = "invalid", Revision = revision };
            var snapshot = SkillStorage.Read(SkillPaths.Resolve(folder, "SKILL.md"));
            if (string.IsNullOrWhiteSpace(snapshot.Markdown)) return fallback;
            var model = ParseCanonical(slug, snapshot, null);
            if (model.Name != slug) return fallback;
            var destination = Path.GetDirectoryName(_storage.CanonicalPath(slug))!;
            var occupied = Directory.Exists(destination) || File.Exists(destination);
            var targets = _transpilers.Keys.Where(provider => installed.Contains(ProviderName(provider)) && model.IsEnabledFor(provider))
                .Select(ProviderName).ToArray();
            return new(slug, model.GetEffectiveTitle(), model.OriginProvider, entry.DeletedAt, targets,
                occupied ? "occupied" : "ready", model.Scope, revision);
        }
        catch (Exception error) when (IsDiskOrInputFailure(error) || error is InvalidDataException) { return fallback; }
    }

    // Both single and bulk cleanup use an explicit reviewed selection. Never enumerate new entries to empty Trash.
    public Task<CleanupResult> RemoveReviewedAsync(IReadOnlyList<CleanupItem> items, bool trash, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            if (items is not { Count: > 0 } || items.Any(item => item is null || string.IsNullOrEmpty(item.Revision) ||
                string.IsNullOrWhiteSpace(item.Id))) throw new ArgumentException("Select the entries to remove.");
            var removed = 0;
            var errors = new List<string>();
            foreach (var item in items.DistinctBy(item => item.Id, SkillPaths.Comparer))
            {
                try
                {
                    if (trash)
                    {
                        if (!_ledger.Skills.TryGetValue(item.Id, out var entry) || !entry.Deleted || entry.Tombstone is null)
                            throw new SkillConflictException("Trash entry no longer exists.");
                        var current = ReadTrashSkill(item.Id, entry, InstalledProviderNames());
                        if (current.Revision != item.Revision)
                            throw new SkillConflictException("Trash changed or is inaccessible. Reload before removing it.");
                        if (current.State != "missing")
                        {
                            var folder = TrashFolder(item.Id, entry);
                            Directory.Delete(folder, recursive: true);
                        }
                        // Keep the deletion marker so a stale provider projection cannot resurrect the skill.
                        entry.Tombstone = null;
                    }
                    else
                    {
                        var id = SkillPaths.NormalizeRelative(item.Id);
                        if (id != item.Id || IsProtectedCopy(id))
                            throw new SkillConflictException("A recovery copy used by Undo cannot be removed.");
                        if (ContentHasher.ComputeFileRevisionHash(ReadConflict(id)) != item.Revision)
                            throw new SkillConflictException("Recovery copy changed. Review it again.");
                        File.Delete(SkillPaths.Resolve(_discovery.ConflictsRoot, id));
                    }
                    removed++;
                }
                catch (Exception error) when (IsDiskOrInputFailure(error) || error is KeyNotFoundException or InvalidDataException)
                {
                    errors.Add($"{item.Id} · {error.Message}");
                }
            }
            if (trash && removed > 0) await PersistAsync().ConfigureAwait(false);
            return new CleanupResult(removed, errors);
        }, ct);
}
