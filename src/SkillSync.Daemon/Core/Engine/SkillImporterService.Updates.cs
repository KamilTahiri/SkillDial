using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Core.Engine;

public sealed record UpstreamUpdate(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("current_revision")] string CurrentRevision,
    [property: JsonPropertyName("latest_revision")] string LatestRevision,
    [property: JsonPropertyName("local_modified")] bool LocalModified,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt,
    [property: JsonPropertyName("check_error")] string? CheckError = null,
    [property: JsonPropertyName("local_revision")] long LocalRevision = 0,
    [property: JsonPropertyName("review_reasons")] IReadOnlyList<string>? ReviewReasons = null)
{
    [JsonPropertyName("safe")] public bool Safe => CheckError is null && !LocalModified && ReviewReasons is { Count: 0 };
}

public sealed record UpdateFileChange(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("change")] string Change);

public sealed record UpstreamUpdateDiff(
    [property: JsonPropertyName("update")] UpstreamUpdate Update,
    [property: JsonPropertyName("local")] string Local,
    [property: JsonPropertyName("upstream")] string Upstream,
    [property: JsonPropertyName("files")] IReadOnlyList<UpdateFileChange> Files,
    [property: JsonPropertyName("upstream_files")] IReadOnlyDictionary<string, string> UpstreamFiles,
    [property: JsonPropertyName("local_files")] IReadOnlyDictionary<string, string> LocalFiles,
    [property: JsonPropertyName("local_revision")] long LocalRevision,
    [property: JsonPropertyName("scripts")] IReadOnlyList<ScriptFinding> Scripts,
    [property: JsonPropertyName("skipped_files")] IReadOnlyList<string> SkippedFiles,
    [property: JsonPropertyName("clears_summary")] bool ClearsSummary);

/// <summary>
/// Upstream update inbox: compares imported skills with their GitHub source. A skill has an update when the source commit
/// moved and the upstream content differs from what was imported (<c>import_hash</c>). Local edits alone do not count.
/// </summary>
public sealed partial class SkillImporterService
{
    private static readonly TimeSpan UpdateCacheLifetime = TimeSpan.FromMinutes(30);
    private readonly object _updatesGate = new();
    private (DateTimeOffset At, IReadOnlyList<UpstreamUpdate> Updates)? _updates;

    internal sealed record UpstreamSkill(CanonicalSkillModel Model, string Raw, string License, IReadOnlyList<string> Skipped, string Hash, HashSet<string> Executables);

    internal async Task<UpstreamSkill> ReadUpstreamSkillAsync(RepositoryIndex index, IndexedDocument document, CancellationToken ct)
    {
        var raw = await _indexer.ReadTextAsync(index, document.Path, ct).ConfigureAwait(false);
        var model = ParseMarkdownToSkillModel(raw, SkillDocumentClassifier.FallbackName(index.Repo, document.Path), $"GitHub ({index.Owner}/{index.Repo})");
        var prefix = RepositoryIndexer.SkillDirectoryPrefix(document.Path);
        var skipped = document.ExcludedFiles.Select(file =>
            $"{file} · {RepositoryIndexer.ExclusionReason(index.Files[prefix + file], file)}").ToList();
        if (index.Truncated) skipped.Add("Repository index truncated · additional files may be missing");
        // Companion files are not stored while indexing: download the missing ones in parallel first.
        await _indexer.WarmFilesAsync(index, document.Files.Select(relative => prefix + relative), ct).ConfigureAwait(false);
        foreach (var relative in document.Files)
        {
            try
            {
                model.SupportingFiles.Add(SkillPaths.SupportingPath(relative), await _indexer.ReadTextAsync(index, prefix + relative, ct).ConfigureAwait(false));
            }
            catch (InvalidDataException exception)
            {
                skipped.Add($"{relative} · {exception.Message}");
            }
        }
        var executables = document.Files.Where(file => index.Files[prefix + file].Executable).ToHashSet(StringComparer.Ordinal);
        if (index.Files[document.Path].Executable) executables.Add("SKILL.md");
        return new UpstreamSkill(model, raw, License(index, document, raw), skipped, SkillHistory.HashOf(raw, model.SupportingFiles), executables);
    }

    private static (string Repo, string Path, string Revision)? ImportOrigin(CanonicalSkillModel skill)
    {
        var repo = skill.Passthrough.GetValueOrDefault("import_source")?.ToString();
        var path = skill.Passthrough.GetValueOrDefault("import_path")?.ToString();
        var revision = skill.Passthrough.GetValueOrDefault("import_revision")?.ToString();
        return repo is not null && path is not null && revision is not null &&
            Regex.IsMatch(repo, @"\A[A-Za-z0-9-]{1,100}/[A-Za-z0-9_.-]{1,100}\z") && Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z")
            ? (repo, path, revision) : null;
    }

    internal static string? UpdateSource(CanonicalSkillModel skill) =>
        ImportOrigin(skill) is { } origin ? origin.Repo + "/" + origin.Path : null;

    /// <summary>Checks every skill imported from GitHub. Results are cached for 30 minutes unless forced.</summary>
    public async Task<IReadOnlyList<UpstreamUpdate>> CheckUpdatesAsync(bool force = false, CancellationToken ct = default)
    {
        lock (_updatesGate)
        {
            if (!force && _updates is { } cached && DateTimeOffset.UtcNow - cached.At < UpdateCacheLifetime) return cached.Updates;
        }
        var results = new ConcurrentBag<UpstreamUpdate>();
        await CheckImportsAsync(null, false, force, (_, check) =>
        {
            if (check.Change is not null || check.Info.CheckError is not null) results.Add(check.Info);
        }, ct).ConfigureAwait(false);
        var list = results.OrderBy(update => update.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        lock (_updatesGate) _updates = (DateTimeOffset.UtcNow, list);
        return list;
    }

    private sealed record UpdateCheck(UpstreamUpdate Info, UpstreamSkill? Change, bool Ignored);

    // Keep only the result needed by each caller. Never retain all downloaded bundles in the inbox cache.
    private async Task CheckImportsAsync(string? name, bool includeIgnored, bool revalidate, Action<CanonicalSkillModel, UpdateCheck> collect, CancellationToken ct)
    {
        var imports = name is null
            ? _engine.ListSkills().Where(item => !item.IsCatalogOnly).Select(item => _engine.GetSkill(item.Name))
                .OfType<CanonicalSkillModel>().Where(item => ImportOrigin(item) is not null).ToArray()
            : _engine.GetSkill(name) is { IsCatalogOnly: false } skill && ImportOrigin(skill) is not null
                ? [skill] : throw new ArgumentException("Choose a skill imported from GitHub.");
        // Refresh HEAD once per repository, even when a whole pack is inspected together.
        var heads = new ConcurrentDictionary<string, Lazy<Task<string>>>(StringComparer.OrdinalIgnoreCase);
        Task<string> Resolve(string repo) => heads.GetOrAdd(repo, key => new(() => ResolveHeadAsync(key, ct, revalidate))).Value;
        await Parallel.ForEachAsync(imports, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (item, token) =>
        {
            UpdateCheck check;
            try { check = await ProbeUpdateAsync(item, includeIgnored, token, Resolve).ConfigureAwait(false); }
            catch (Exception error) when (!token.IsCancellationRequested && error is SkillConflictException or CommunitySourceException or InvalidDataException
                or KeyNotFoundException or ArgumentException or IOException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                var (repo, path, revision) = ImportOrigin(item)!.Value;
                check = new(new UpstreamUpdate(item.Name, item.GetEffectiveTitle(), repo, path, revision, "", LocalModified(item) ?? true,
                    DateTimeOffset.UtcNow, error is OperationCanceledException ? "Source check timed out." : error.Message), null, false);
            }
            collect(item, check);
        }).ConfigureAwait(false);
    }

    private Task<string> ResolveHeadAsync(string repo, CancellationToken ct, bool revalidate)
    {
        var parts = repo.Split('/');
        return _indexer.ResolveCommitAsync(parts[0], parts[1], "HEAD", ct, revalidate);
    }

    private async Task<UpdateCheck> ProbeUpdateAsync(CanonicalSkillModel skill, bool includeIgnored, CancellationToken ct,
        Func<string, Task<string>>? resolve = null)
    {
        var (repo, path, revision) = ImportOrigin(skill) ?? throw new ArgumentException("This skill was not imported from GitHub.");
        var parts = repo.Split('/');
        var latest = await (resolve?.Invoke(repo) ?? ResolveHeadAsync(repo, ct, false)).ConfigureAwait(false);
        var ignored = skill.Passthrough.GetValueOrDefault("import_ignored_revision")?.ToString() == latest;
        var info = new UpstreamUpdate(skill.Name, skill.GetEffectiveTitle(), repo, path, revision, latest,
            LocalModified(skill) ?? true, DateTimeOffset.UtcNow, LocalRevision: skill.Revision);
        if (latest == revision || (ignored && !includeIgnored)) return new(info, null, ignored);
        var index = await _indexer.GetIndexAsync(parts[0], parts[1], latest, ct).ConfigureAwait(false);
        var document = UpdateDocument(index, path);
        var upstream = await ReadUpstreamSkillAsync(index, document, ct).ConfigureAwait(false);
        var importedHash = skill.Passthrough.GetValueOrDefault("import_hash")?.ToString();
        if (importedHash == upstream.Hash) return new(info, null, ignored);
        return new(info with { Path = document.Path, ReviewReasons = ReviewReasons(skill, upstream) }, upstream, ignored);
    }

    internal static bool? LocalModified(CanonicalSkillModel skill) =>
        skill.Passthrough.GetValueOrDefault("import_content_hash")?.ToString() is { Length: > 0 } hash
            ? hash != ContentFingerprint(skill) : null;

    internal sealed record ImportInspection(string Name, string Status, string CurrentRevision, string? LatestRevision,
        bool? LocalModified, bool? UpdateAvailable, bool Ignored, IReadOnlyList<ScriptFinding> ChangedScripts,
        IReadOnlyList<string> SkippedFiles, string? CheckError);

    internal async Task<ImportInspection[]> InspectUpdatesAsync(string? name, CancellationToken ct)
    {
        var results = new ConcurrentBag<ImportInspection>();
        await CheckImportsAsync(name, true, true, (skill, check) =>
        {
            var (info, change, ignored) = check;
            var unavailable = info.CheckError is not null;
            bool? local = skill.Passthrough.GetValueOrDefault("import_content_hash")?.ToString() is { Length: > 0 }
                ? info.LocalModified : null;
            var status = unavailable ? "Source unavailable" : local == true ? "Local changes"
                : change is not null ? "Update available" : "Up to date";
            results.Add(new(skill.Name, status, info.CurrentRevision, unavailable ? null : info.LatestRevision,
                local, unavailable ? null : change is not null, ignored, change is null ? [] : ChangedScripts(skill, change),
                change?.Skipped ?? [], info.CheckError));
        }, ct).ConfigureAwait(false);
        return results.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Fingerprint of the parts an update replaces, stored at import so later local edits can be recognised.</summary>
    internal static string ContentFingerprint(CanonicalSkillModel skill) =>
        SkillHistory.HashOf(Comparable(skill), skill.SupportingFiles.ToDictionary(pair => pair.Key, pair => Normalize(pair.Value), StringComparer.Ordinal));

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    /// <summary>The parts of a skill that an upstream update replaces, in a form that diffs cleanly.</summary>
    private static string Comparable(CanonicalSkillModel skill) =>
        "description: " + skill.Description.Trim() + "\n" +
        (string.IsNullOrWhiteSpace(skill.WhenToUse) ? string.Empty : "when_to_use: " + skill.WhenToUse.Trim() + "\n") +
        "\n" + Normalize(skill.InstructionsMarkdown) + "\n";

    private static bool TriggerChanged(CanonicalSkillModel local, CanonicalSkillModel remote) =>
        local.Description != remote.Description || local.WhenToUse != remote.WhenToUse;

    private static IndexedDocument UpdateDocument(RepositoryIndex index, string path)
    {
        var document = SelectDocument(index, path);
        if (document.Path != path && document.Path != path.TrimEnd('/') + "/SKILL.md")
            throw new SkillConflictException("The imported path moved. Review the source in Explore.");
        return document;
    }

    // Only known documentation formats qualify without review. File extensions alone do not catch
    // executable Markdown, extensionless scripts, shebangs or code embedded in instructions.
    private static readonly Regex ExecutableText = new(
        @"^[ \t]*(?:\x60{3,}|~{3,}|#!)|<script\b|javascript:|" +
        @"^[ \t]*(?:\$ +)?(?:bash|sh|pwsh|powershell|python\d*|node|npx|curl|wget|sudo|chmod|cmd\.exe)\s+\S",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.IgnoreCase |
        RegexOptions.NonBacktracking);

    private static IReadOnlyList<ScriptFinding> ChangedScripts(CanonicalSkillModel local, UpstreamSkill upstream)
    {
        var remote = upstream.Model;
        var files = remote.SupportingFiles
            .Where(file => !local.SupportingFiles.TryGetValue(file.Key, out var previous) || file.Value != previous)
            .ToDictionary(file => file.Key, file => (string?)file.Value);
        var instructions = local.InstructionsMarkdown == remote.InstructionsMarkdown ? "" : remote.InstructionsMarkdown;
        var trigger = TriggerChanged(local, remote) ? remote.Description + "\n" + remote.WhenToUse : "";
        var findings = SkillDoctor.InspectScripts(files, instructions, trigger).ToList();
        void Flag(string path, string why)
        {
            if (!findings.Any(item => item.Path == path))
                findings.Add(new ScriptFinding(path, "Review required", [why]));
        }
        if (upstream.Executables.Contains("SKILL.md") || ExecutableText.IsMatch(trigger + "\n" + instructions))
            Flag("SKILL.md", "May contain executable instructions");
        foreach (var (path, text) in files)
        {
            if (upstream.Executables.Contains(path) || path.Split('/').Contains("scripts", StringComparer.OrdinalIgnoreCase) ||
                Path.GetExtension(path).ToLowerInvariant() is not (".md" or ".markdown" or ".txt" or ".rst") ||
                ExecutableText.IsMatch(text!))
                Flag(path, "Not verified as plain documentation");
        }
        return findings;
    }

    private static string[] ReviewReasons(CanonicalSkillModel local, UpstreamSkill upstream)
    {
        var reasons = new List<string>();
        if (LocalModified(local) != false) reasons.Add("Local edits or missing baseline");
        if (!string.IsNullOrEmpty(local.SummaryShort) && TriggerChanged(local, upstream.Model))
            reasons.Add("Replaces a local summary");
        if (ChangedScripts(local, upstream).Count > 0) reasons.Add("Scripts or executable content");
        if (upstream.Skipped.Count > 0) reasons.Add("Files skipped by the importer");
        return reasons.ToArray();
    }

    public async Task<UpstreamUpdateDiff> GetUpdateDiffAsync(string name, CancellationToken ct = default)
    {
        var skill = _engine.GetSkill(name) ?? throw new KeyNotFoundException("That skill was not found.");
        var check = await ProbeUpdateAsync(skill, false, ct).ConfigureAwait(false);
        var update = check.Info;
        var upstream = check.Change ?? throw new KeyNotFoundException("This skill is up to date.");
        var files = upstream.Model.SupportingFiles.Keys.Union(skill.SupportingFiles.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => new UpdateFileChange(path,
                !skill.SupportingFiles.TryGetValue(path, out var local) ? "added"
                : !upstream.Model.SupportingFiles.TryGetValue(path, out var remote) ? "removed"
                : local == remote ? "unchanged" : "changed"))
            .Where(change => change.Change != "unchanged").ToArray();
        return new UpstreamUpdateDiff(update, Comparable(skill), Comparable(upstream.Model), files,
            upstream.Model.SupportingFiles.Where(pair => files.Any(change => change.Path == pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value),
            skill.SupportingFiles.Where(pair => files.Any(change => change.Path == pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value),
            skill.Revision, ChangedScripts(skill, upstream), upstream.Skipped,
            !string.IsNullOrEmpty(skill.SummaryShort) && TriggerChanged(skill, upstream.Model));
    }

    /// <summary>
    /// Applies the upstream version (instructions, description and bundle files) while keeping the local name, tags and
    /// provider choices, or records that the user keeps the local version of this upstream revision.
    /// </summary>
    public Task<CanonicalSkillModel> ResolveUpdateAsync(string name, string action, string latestRevision,
        long localRevision, bool confirmScripts = false, bool confirmSkipped = false, CancellationToken ct = default) =>
        ResolveAsync(new(name, latestRevision, localRevision, true, confirmScripts, confirmSkipped), action, false, ct);

    private async Task<CanonicalSkillModel> ResolveAsync(UpdateSelection selection, string action, bool automatic, CancellationToken ct)
    {
        var (name, latestRevision, localRevision, reviewed, confirmScripts, confirmSkipped) = selection;
        var skill = _engine.GetSkill(name) ?? throw new KeyNotFoundException("That skill was not found.");
        if (localRevision != skill.Revision)
            throw new SkillConflictException("The local skill changed. Review the update again.");
        var origin = ImportOrigin(skill) ?? throw new ArgumentException("This skill was not imported from GitHub.");
        if (!Regex.IsMatch(latestRevision, @"\A[0-9a-f]{40}\z")) throw new ArgumentException("Choose an upstream revision.");
        CanonicalSkillModel saved;
        if (action == "keep")
        {
            saved = await _engine.EditSkillAsync(name, current => current.Passthrough["import_ignored_revision"] = latestRevision,
                "webui:update-keep-local", ct, localRevision).ConfigureAwait(false);
        }
        else if (action == "apply")
        {
            var parts = origin.Repo.Split('/');
            var index = await _indexer.GetIndexAsync(parts[0], parts[1], latestRevision, ct).ConfigureAwait(false);
            var upstream = await ReadUpstreamSkillAsync(index, UpdateDocument(index, origin.Path), ct).ConfigureAwait(false);
            SkillStorage.ValidateModel(upstream.Model);
            saved = await _engine.ApplyUpstreamAsync(name, localRevision, latestRevision, automatic, current =>
            {
                if (ImportOrigin(current) != origin || current.Passthrough.GetValueOrDefault("import_ignored_revision")?.ToString() == latestRevision)
                    throw new SkillConflictException("The import changed. Review the update again.");
                if ((automatic || !reviewed) && ReviewReasons(current, upstream).Length != 0)
                    throw new SkillConflictException("Manual review required for this update.");
                if (ImportReview.MissingApproval(ChangedScripts(current, upstream), upstream.Skipped,
                    confirmScripts, confirmSkipped) is { } warning)
                    throw new SkillConflictException(warning);
                if (TriggerChanged(current, upstream.Model)) current.SummaryShort = string.Empty;
                current.Description = upstream.Model.Description;
                current.WhenToUse = upstream.Model.WhenToUse;
                current.InstructionsMarkdown = upstream.Model.InstructionsMarkdown;
                current.SupportingFiles = new Dictionary<string, string>(upstream.Model.SupportingFiles, StringComparer.Ordinal);
                current.Passthrough["import_revision"] = latestRevision;
                current.Passthrough["import_hash"] = upstream.Hash;
                current.Passthrough["import_content_hash"] = ContentFingerprint(current);
                current.Passthrough.Remove("import_ignored_revision");
            }, ct).ConfigureAwait(false);
        }
        else throw new ArgumentException("Choose apply or keep.");
        lock (_updatesGate) _updates = _updates is { } cached ? (cached.At, cached.Updates.Where(update => update.Name != name).ToArray()) : null;
        return saved;
    }
}
