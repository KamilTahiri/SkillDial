using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>The result of renaming, merging or deleting a tag across the library and the projects subscribed to it.</summary>
public sealed record TagChangeResult(int UpdatedSkills, Guid? UndoId, IReadOnlyList<string> Projects);

/// <summary>
/// Tag subscriptions (2.1): a project follows tags, so every library skill with such a tag, now or later, is delivered
/// into it next to the skills chosen by hand. Highest scope wins and the owned-hash rules apply unchanged, because the
/// subscription only widens the set that <see cref="DesiredFiles"/> projects.
/// </summary>
public sealed partial class WorkspaceService
{
    /// <summary>
    /// Every skill key the project receives: the hand-picked skills first, then the managed skills of its subscribed tags
    /// (by name), minus the ones excluded. <paramref name="via"/> collects why each skill is there ("manual", "#tag").
    /// </summary>
    public IReadOnlyList<string> EffectiveSkills(WorkspaceRecord record, Dictionary<string, List<string>>? via = null)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in record.Skills)
        {
            if (!seen.Add(key)) continue;
            keys.Add(key);
            if (via is not null) via[key] = ["manual"];
        }
        if (record.Tags.Count == 0) return keys;
        var tags = record.Tags.Select(ProviderDiscoveryService.NormalizeSlug).Where(tag => tag.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excluded = record.Exclude.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in TaggedLibrary())
        {
            var matching = skill.Tags.Select(ProviderDiscoveryService.NormalizeSlug).Where(tags.Contains).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (matching.Count == 0) continue;
            var manual = seen.Contains(skill.Name);
            if (!manual && excluded.Contains(skill.Name)) continue;
            if (!manual)
            {
                seen.Add(skill.Name);
                keys.Add(skill.Name);
            }
            if (via is not null)
            {
                if (!via.TryGetValue(skill.Name, out var reasons)) via[skill.Name] = reasons = [];
                reasons.AddRange(matching.Select(tag => "#" + tag));
            }
        }
        return keys;
    }

    /// <summary>Managed skills that can be delivered through a tag: never catalog entries or SkillDial's own system skills.</summary>
    private IEnumerable<CanonicalSkillModel> TaggedLibrary() =>
        _engine.ListSkills().Where(skill => !skill.IsCatalogOnly && skill.SourceCategory != "system" && skill.Tags.Count > 0)
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the project owns a copy of the skill in any tool folder (also inside umbrella subfolders).</summary>
    private static bool OwnsCopyOf(WorkspaceRecord record, string slug)
    {
        var segment = "/skills/" + ProviderDiscoveryService.NormalizeSlug(slug) + "/";
        return record.Owned.Keys.Any(key => key.Contains(segment, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> NormalizeTags(IEnumerable<string> tags) =>
        tags.Select(SyncEngine.NormalizeTag).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> NormalizeKeys(IEnumerable<string> keys) =>
        keys.Select(ProviderDiscoveryService.NormalizeSlug).Where(slug => slug.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private readonly object _tagUndoLock = new();
    private (Guid Id, string Old, string? New, IReadOnlyList<string> Projects)? _lastTagChange;

    /// <summary>
    /// Renames (or merges) <paramref name="input"/> into <paramref name="replacement"/>, or deletes it when null, across the
    /// library and every project subscribed to it. A rename subscribes those projects to the new tag before the skills change
    /// and drops the old one afterwards, so no reprojection in between ever sees the skills without a subscribed tag (which
    /// would withdraw their copies and write them again).
    /// </summary>
    public async Task<TagChangeResult> ChangeTagAsync(string input, string? replacement, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        var oldTag = SyncEngine.NormalizeTag(input);
        var newTag = replacement is null ? null : SyncEngine.NormalizeTag(replacement);
        var subscribed = ReadAll().Where(record => record.Tags.Contains(oldTag, StringComparer.OrdinalIgnoreCase)).ToList();
        if (newTag is not null && newTag != oldTag) await EditSubscriptionsAsync(subscribed.Select(record => record.Id), add: newTag, remove: null, ct).ConfigureAwait(false);
        var mutation = await _engine.ChangeTagAsync(oldTag, newTag, ct).ConfigureAwait(false);
        if (newTag != oldTag) await EditSubscriptionsAsync(subscribed.Select(record => record.Id), add: null, remove: oldTag, ct).ConfigureAwait(false);
        // Linked directories share their project's name: each project is named once.
        var projects = subscribed.Select(record => record.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (mutation.UndoId is { } id)
            lock (_tagUndoLock) _lastTagChange = (id, oldTag, newTag, subscribed.Select(record => record.Id).ToList());
        return new TagChangeResult(mutation.UpdatedSkills, mutation.UndoId, projects);
    }

    /// <summary>Undoes the last tag change in the library and puts the projects' subscriptions back the way they were.</summary>
    public async Task<int> UndoTagChangeAsync(Guid id, CancellationToken ct = default)
    {
        (Guid Id, string Old, string? New, IReadOnlyList<string> Projects)? last;
        lock (_tagUndoLock) last = _lastTagChange is { } change && change.Id == id ? change : null;
        if (last is { } undo) await EditSubscriptionsAsync(undo.Projects, add: undo.Old, remove: null, ct).ConfigureAwait(false);
        var updated = await _engine.UndoTagChangeAsync(id, ct).ConfigureAwait(false);
        if (last is { New: { } renamed } done && renamed != done.Old)
        {
            // Projects that followed the new tag before the rename keep it; only the ones the rename moved over drop it.
            await EditSubscriptionsAsync(done.Projects, add: null, remove: renamed, ct).ConfigureAwait(false);
        }
        lock (_tagUndoLock) if (_lastTagChange?.Id == id) _lastTagChange = null;
        return updated;
    }

    /// <summary>Projects subscribed to a tag, for "deleting #backend stops auto-sync in …" warnings.</summary>
    public IReadOnlyList<WorkspaceStatus> SubscribersOf(string tag)
    {
        var normalized = SyncEngine.NormalizeTag(tag);
        // One entry per project: linked directories hold a copy of the primary's tags.
        return ReadAll().Where(record => record.Tags.Contains(normalized, StringComparer.OrdinalIgnoreCase) && PrimaryIdOf(record) == record.Id)
            .OrderBy(record => record.Name, StringComparer.OrdinalIgnoreCase).Select(Status).ToList();
    }

    private async Task EditSubscriptionsAsync(IEnumerable<string> ids, string? add, string? remove, CancellationToken ct)
    {
        foreach (var id in ids.ToList())
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                WorkspaceRecord record;
                try { record = Read(id); }
                catch (KeyNotFoundException) { continue; }
                var next = record.Tags.Where(tag => remove is null || !string.Equals(tag, remove, StringComparison.OrdinalIgnoreCase))
                    .Concat(add is null ? [] : [add]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
                if (next.SequenceEqual(record.Tags, StringComparer.OrdinalIgnoreCase)) continue;
                record.Tags = next;
                await WriteAsync(record).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }
}
