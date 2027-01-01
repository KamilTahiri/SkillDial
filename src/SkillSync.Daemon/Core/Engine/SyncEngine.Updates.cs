using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Core.Engine;

public sealed partial class SyncEngine
{
    internal Task<string[]> AutoUpdateNamesAsync(CancellationToken ct) => RunReadAsync(() =>
        Task.FromResult(_managed.Values.Where(skill =>
            _ledger.Skills.GetValueOrDefault(skill.Name)?.AutoUpdateSource is { } consent &&
            consent == SkillImporterService.UpdateSource(skill)).Select(skill => skill.Name).ToArray()), ct);

    internal Task<bool> SetAutoUpdateAsync(string name, long revision, bool enabled, CancellationToken ct = default)
    {
        var slug = RequireSlug(name);
        return RunAsync(async () =>
        {
            var current = await LoadForEditAsync(slug, "webui:auto-update", revision, null).ConfigureAwait(false);
            var source = SkillImporterService.UpdateSource(current)
                ?? throw new ArgumentException("Choose a skill imported from GitHub.");
            var entry = GetEntry(slug);
            var previous = entry.AutoUpdateSource;
            entry.AutoUpdateSource = enabled ? source : null;
            try { await PersistAsync().ConfigureAwait(false); }
            catch { entry.AutoUpdateSource = previous; throw; }
            return enabled;
        }, ct);
    }

    // Re-read the canonical files and check consent on the writer queue, after all network I/O.
    internal Task<CanonicalSkillModel> ApplyUpstreamAsync(string name, long revision, string commit,
        bool automatic, Action<CanonicalSkillModel> patch, CancellationToken ct)
    {
        var slug = RequireSlug(name);
        return RunAsync(async () =>
        {
            var reason = automatic ? "auto-update" : "webui:update-apply";
            var current = await LoadForEditAsync(slug, reason, revision, null).ConfigureAwait(false);
            if (automatic && (GetEntry(slug).AutoUpdateSource is not { } consent ||
                consent != SkillImporterService.UpdateSource(current)))
                throw new SkillConflictException("Automatic updates are off for this source.");
            patch(current);
            SkillStorage.ValidateModel(current);
            // Require a restorable copy even if this skill predates History, or History is unavailable.
            var before = SkillStorage.Read(_storage.CanonicalPath(slug));
            if (before.Markdown is null) throw new SkillConflictException("The skill is no longer available.");
            _history.Record(slug, revision, before.Markdown, before.Files);
            var saved = await SaveAndProjectAsync(slug, current, reason).ConfigureAwait(false);
            if (automatic)
                PublishActivity(slug, reason, "auto_updated",
                    $"Applied a text-only GitHub update at {commit[..7]}. Revision {revision} is available in History.", revision: saved.Revision);
            return saved;
        }, ct);
    }
}
