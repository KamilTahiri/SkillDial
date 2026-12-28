using System.Text.Json.Serialization;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Core.Providers;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>A skill found in an AI tool folder while SkillDial only inspects.</summary>
public sealed record InspectedCopy(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("path")] string Path);

/// <summary>Something the user should know before enabling sync.</summary>
public sealed record InspectionFinding(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("skill")] string Skill,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("paths")] IReadOnlyList<string> Paths);

public sealed record InspectionToolCount(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("skills_found")] int SkillsFound,
    [property: JsonPropertyName("copies_to_write")] int CopiesToWrite);

/// <summary>What choosing Enable sync will do, computed without touching the disk.</summary>
public sealed record EnableSyncPreview(
    [property: JsonPropertyName("skills_to_adopt")] int SkillsToAdopt,
    [property: JsonPropertyName("copies_to_write")] int CopiesToWrite,
    [property: JsonPropertyName("reviews_needed")] int ReviewsNeeded,
    [property: JsonPropertyName("bootstrap_tools")] IReadOnlyList<string> BootstrapTools,
    [property: JsonPropertyName("library_path")] string LibraryPath,
    [property: JsonPropertyName("steps")] IReadOnlyList<string> Steps);

public sealed record InspectionReport(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("inspected_at")] DateTimeOffset InspectedAt,
    [property: JsonPropertyName("skill_count")] int SkillCount,
    [property: JsonPropertyName("budget")] ContextBudgetReport Budget,
    [property: JsonPropertyName("tools")] IReadOnlyList<InspectionToolCount> Tools,
    [property: JsonPropertyName("findings")] IReadOnlyList<InspectionFinding> Findings,
    [property: JsonPropertyName("enable_sync")] EnableSyncPreview EnableSync);

public sealed partial class SyncEngine
{
    /// <summary>The state of a skill that is only shown, not managed, while SkillDial inspects.</summary>
    public const string InspectedState = "found";

    private volatile bool _inspectOnly;
    private InspectionReport? _inspection;

    /// <summary>True until the user enables sync on a first launch: SkillDial then writes nothing outside its own settings.</summary>
    public bool IsInspectOnly => _inspectOnly;

    public string SyncMode => _inspectOnly ? SyncModeFile.Inspect : SyncModeFile.Active;

    /// <summary>Throws <see cref="ReadOnlyModeException"/> while SkillDial only inspects.</summary>
    public void EnsureWritable()
    {
        if (_inspectOnly) throw new ReadOnlyModeException();
    }

    /// <summary>The last inspection, or null once sync is enabled.</summary>
    public InspectionReport? Inspection => _inspectOnly ? _inspection : null;

    /// <summary>Reads every AI tool folder again and rebuilds the in-memory library and the report. Writes nothing.</summary>
    public Task<InspectionReport?> RefreshInspectionAsync(CancellationToken ct = default) =>
        RunReadAsync(() => Task.FromResult(_inspectOnly ? Inspect() : null), ct);

    /// <summary>
    /// Leaves Inspect-only mode: records the choice, drops the in-memory skills and runs the first real synchronization,
    /// which adopts the skills found into <c>~/.skilldial/skills</c> and copies them to every installed tool.
    /// </summary>
    public async Task<SyncReconciliationReport?> EnableSyncAsync(CancellationToken ct = default)
    {
        var enabled = await RunReadAsync(() =>
        {
            if (!_inspectOnly) return Task.FromResult(false);
            SyncModeFile.Write(_discovery, SyncModeFile.Active);
            _inspectOnly = false;
            _inspection = null;
            foreach (var name in _managed.Keys.ToArray())
            {
                _managed.TryRemove(name, out _);
                RaiseSkillChanged(name);
            }
            LoadCanonicalSkills();
            return Task.FromResult(true);
        }, ct).ConfigureAwait(false);
        if (!enabled) return null;
        PublishActivity(string.Empty, "sync-mode", "enabled", "Sync enabled: SkillDial now manages the skills it found.");
        var report = await SynchronizeAllAsync(ct).ConfigureAwait(false);
        await BootstrapManager.EnsureBootstrapSkillSeededAsync(this, ct).ConfigureAwait(false);
        return report;
    }

    private InspectionReport Inspect()
    {
        var installed = _discovery.DiscoverProviders()
            .Where(info => info.Provider != ProviderType.Canonical && info.IsInstalled).Select(info => info.Provider).ToHashSet();
        var bySkill = DiscoverSkillPaths();
        var findings = new List<InspectionFinding>();
        var models = new Dictionary<string, CanonicalSkillModel>(StringComparer.OrdinalIgnoreCase);
        var copiesByTool = new Dictionary<ProviderType, int>();
        var foundByTool = new Dictionary<ProviderType, int>();
        var reviews = 0;
        var order = ProviderRegistry.SkillTargets.Select(definition => definition.Type!.Value).ToList();

        foreach (var (slug, observed) in bySkill.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (slug == BootstrapSkillName) continue;
            var parsed = new List<(ObservedSkillPath Path, CanonicalSkillModel Model, string Hash)>();
            foreach (var path in observed.Where(item => item.Provider != ProviderType.Canonical)
                         .OrderBy(item => order.IndexOf(item.Provider)).ThenBy(item => item.PrimaryPath, SkillPaths.Comparer))
            {
                try
                {
                    var destination = new Destination(path.Provider, path.PrimaryPath);
                    var snapshot = ReadDestination(destination);
                    if (snapshot.Markdown is null) continue;
                    var model = _transpilers[path.Provider].MergeInbound(slug, LearningFooter.Strip(snapshot.Markdown), null);
                    if (destination.HasBundle)
                        model.SupportingFiles = new Dictionary<string, string>(snapshot.Files, SkillPaths.Comparer);
                    parsed.Add((path, model, ContentHasher.ComputeSemanticHash(model)));
                    foundByTool[path.Provider] = foundByTool.GetValueOrDefault(path.Provider) + 1;
                }
                catch (Exception exception) when (IsDiskOrInputFailure(exception))
                {
                    findings.Add(new("unreadable", slug, "SkillDial could not read this copy: " + exception.Message, [path.PrimaryPath]));
                }
            }
            if (parsed.Count == 0) continue;

            var (first, chosen, hash) = parsed[0];
            chosen.OriginProvider = first.Provider.ToString();
            chosen.SourcePath = first.PrimaryPath.Replace('\\', '/');
            var differing = parsed.Skip(1).Where(item => item.Hash != hash).ToList();
            if (differing.Count > 0)
            {
                reviews += differing.Count;
                findings.Add(new("differs", slug,
                    $"{parsed.Count} tools have a skill named '{slug}' with different text. Enabling sync keeps the " +
                    $"{ProviderRegistry.Get(first.Provider).DisplayName} copy and asks you to review the others; nothing is overwritten.",
                    parsed.Select(item => item.Path.PrimaryPath).ToArray()));
            }
            else if (parsed.Select(item => item.Path.Provider).Distinct().Count() > 1)
            {
                findings.Add(new("shared", slug,
                    $"The same skill is already copied into {parsed.Select(item => item.Path.Provider).Distinct().Count()} tools. Enabling sync links the copies so an edit in one reaches the others.",
                    parsed.Select(item => item.Path.PrimaryPath).ToArray()));
            }

            var destinations = new List<SyncDestinationStatus>();
            foreach (var provider in installed.OrderBy(order.IndexOf))
            {
                foreach (var path in _discovery.GetSkillFilePaths(provider, slug))
                {
                    var full = Path.GetFullPath(path);
                    var present = parsed.Any(item => SkillPaths.Comparer.Equals(Path.GetFullPath(item.Path.PrimaryPath), full));
                    if (!present) copiesByTool[provider] = copiesByTool.GetValueOrDefault(provider) + 1;
                    destinations.Add(new SyncDestinationStatus(ProviderName(provider), full, present ? InspectedState : "not-synced", 0, null));
                }
            }
            chosen.Destinations = destinations;
            models[chosen.Name] = chosen;
        }

        // Codex lists both ~/.agents/skills and its old ~/.codex/skills folder, so a skill in both shows up twice there.
        var legacyCodex = _discovery.Home(".codex/skills");
        if (Directory.Exists(legacyCodex))
        {
            foreach (var folder in Directory.EnumerateDirectories(legacyCodex, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var name = Path.GetFileName(folder);
                if (name.StartsWith('.') || !File.Exists(Path.Combine(folder, "SKILL.md"))) continue;
                var twin = _discovery.Home(".agents/skills/" + name + "/SKILL.md");
                findings.Add(File.Exists(twin)
                    ? new("codex-twice", name, "Codex lists this skill twice: it is in both ~/.agents/skills and the old ~/.codex/skills folder. SkillDial only writes ~/.agents/skills; you can remove the old copy yourself.", [Path.Combine(folder, "SKILL.md"), twin])
                    : new("codex-legacy", name, "This skill is in Codex's old ~/.codex/skills folder, which SkillDial does not manage. Move it to ~/.agents/skills to manage it here.", [Path.Combine(folder, "SKILL.md")]));
            }
        }

        foreach (var name in _managed.Keys.Where(name => !models.ContainsKey(name)).ToArray())
        {
            _managed.TryRemove(name, out _);
            RaiseSkillChanged(name);
        }
        foreach (var model in models.Values)
        {
            var changed = !_managed.TryGetValue(model.Name, out var before) || ContentHasher.ComputeSemanticHash(before) != ContentHasher.ComputeSemanticHash(model);
            _managed[model.Name] = model;
            if (changed) RaiseSkillChanged(model.Name);
        }

        var bootstrapTools = installed.OrderBy(order.IndexOf).Select(provider => ProviderRegistry.Get(provider).DisplayName).ToArray();
        var copies = copiesByTool.Values.Sum();
        var steps = new List<string>
        {
            $"Copy {models.Count} skill{(models.Count == 1 ? "" : "s")} into your SkillDial library at {_discovery.CanonicalSkillsRoot}.",
            copies == 0 ? "Every installed tool already has every skill: no new copies are written."
                : $"Write {copies} missing cop{(copies == 1 ? "y" : "ies")} so each installed tool has the same skills.",
            bootstrapTools.Length == 0 ? "No AI tool was found yet, so nothing else is written."
                // SkillDial's own skill costs always-loaded tokens too: say how many, since the inspected budget does not include it yet.
                : $"Add the 00-skilldial-bootstrap skill (how agents use SkillDial, about {ContextBudget.SkillTokens(BootstrapManager.CreateBootstrapSkillModel())} always-loaded tokens) to {string.Join(", ", bootstrapTools)}.",
            "Existing files are never deleted or overwritten: copies that differ wait for your review."
        };
        if (reviews > 0) steps.Add($"{reviews} cop{(reviews == 1 ? "y differs" : "ies differ")} from the copy SkillDial keeps and will be listed for review.");

        var tools = ProviderRegistry.SkillTargets.Select(definition => new InspectionToolCount(definition.Key, definition.DisplayName,
            installed.Contains(definition.Type!.Value), foundByTool.GetValueOrDefault(definition.Type!.Value),
            copiesByTool.GetValueOrDefault(definition.Type!.Value))).ToArray();
        var report = new InspectionReport(SyncModeFile.Inspect, DateTimeOffset.UtcNow, models.Count,
            ContextBudget.Calculate(models.Values), tools,
            findings.OrderBy(item => item.Kind switch { "differs" => 0, "codex-twice" => 1, "unreadable" => 2, "codex-legacy" => 3, _ => 4 })
                .ThenBy(item => item.Skill, StringComparer.OrdinalIgnoreCase).ToArray(),
            new EnableSyncPreview(models.Count, copies, reviews, bootstrapTools, _discovery.CanonicalSkillsRoot, steps));
        _inspection = report;
        PublishActivity(string.Empty, "inspect", "inspected", $"Inspect-only: found {SkillQuantity(models.Count)} in your AI tool folders. Nothing was written.");
        return report;
    }
}
