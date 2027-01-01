using System.Text.Json.Serialization;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Api;

public sealed record RestoreRevisionRequest([property: JsonPropertyName("revision")] long? Revision);
public sealed record AutoUpdateRequest(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("local_revision")] long LocalRevision);
public sealed record ScopeRequest(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("names")] IReadOnlyList<string>? Names,
    [property: JsonPropertyName("tag")] string? Tag,
    [property: JsonPropertyName("source")] string? Source);
public sealed record TriggerTestRequest(
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("include_project_only")] bool? IncludeProjectOnly);
public sealed record ResolveUpdateRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("local_revision")] long LocalRevision,
    [property: JsonPropertyName("confirm_scripts")] bool ConfirmScripts = false,
    [property: JsonPropertyName("confirm_skipped")] bool ConfirmSkipped = false);

/// <summary>Skill Doctor, revision history and the upstream update inbox.</summary>
public static class SkillInsightEndpoints
{
    public static void MapSkillInsightEndpoints(this RouteGroupBuilder api)
    {
        // Skill Doctor for a saved skill, and for an unsaved draft from the editor.
        api.MapGet("/skills/{name}/doctor", (string name, SyncEngine engine) =>
        {
            var skill = engine.GetSkill(name) ?? throw new KeyNotFoundException("That skill was not found.");
            return Results.Ok(SkillDoctor.Lint(skill, engine.ListSkills()));
        });
        api.MapPost("/doctor", (CanonicalSkillModel draft, SyncEngine engine) =>
        {
            draft.SupportingFiles ??= [];
            return Results.Ok(SkillDoctor.Lint(draft, engine.ListSkills().Where(skill => skill.Name != draft.Name)));
        });

        // Always-loaded budget, scope (global / project / off), the library-wide Doctor and the trigger tester.
        api.MapGet("/context-budget", (SyncEngine engine) => Results.Ok(ContextBudget.Calculate(engine.ListLibraryWithContents())));
        api.MapPost("/skills/scope", async (ScopeRequest request, SyncEngine engine, CancellationToken ct) =>
        {
            var names = (request.Names ?? []).ToList();
            if (!string.IsNullOrWhiteSpace(request.Tag) || !string.IsNullOrWhiteSpace(request.Source))
                names.AddRange(engine.SelectPack(request.Tag, request.Source).Select(skill => skill.Name));
            if (names.Count == 0) throw new ArgumentException("Choose skills, a tag or a source.");
            var result = await engine.SetScopeAsync(names, request.Scope, "webui:scope", ct).ConfigureAwait(false);
            return Results.Ok(new { result, budget = ContextBudget.Calculate(engine.ListLibraryWithContents()) });
        });
        api.MapGet("/doctor/scores", (bool? catalog, SyncEngine engine, CancellationToken ct) =>
            Results.Ok(engine.DoctorScores(catalog == true, ct)));
        api.MapGet("/doctor/library", (SyncEngine engine) => Results.Ok(LibraryDoctor.Audit(engine.ListLibraryWithContents())));
        api.MapPost("/trigger-test", (TriggerTestRequest request, SyncEngine engine) =>
            Results.Ok(TriggerTester.Rank(request.Prompt, engine.ListLibraryWithContents(), request.IncludeProjectOnly ?? false)));

        api.MapGet("/skills/{name}/history", (string name, SyncEngine engine) =>
            Results.Ok(new { revisions = engine.ListRevisions(name) }));
        api.MapGet("/skills/{name}/history/{id}", (string name, string id, SyncEngine engine) =>
            Results.Ok(engine.GetRevision(name, id) ?? throw new KeyNotFoundException("That revision is no longer in history.")));
        api.MapPost("/skills/{name}/history/{id}/restore", async (string name, string id, RestoreRevisionRequest request, SyncEngine engine,
            CancellationToken ct) => Results.Ok(new { skill = await engine.RestoreRevisionAsync(name, id, request.Revision, ct).ConfigureAwait(false) }));

        api.MapGet("/updates", async (bool? force, SkillImporterService importer, CancellationToken ct) =>
            Inbox(await importer.CheckUpdatesAsync(force == true, ct).ConfigureAwait(false), []));
        api.MapPost("/updates/check", async (SkillImporterService importer, CancellationToken ct) =>
        {
            var applied = await importer.RunPeriodicCheckAsync(ct).ConfigureAwait(false);
            return Inbox(await importer.CheckUpdatesAsync(false, ct).ConfigureAwait(false), applied);
        });
        api.MapPost("/updates/apply", async (UpdateSelection[] items, SkillImporterService importer, CancellationToken ct) =>
            Results.Ok(new { results = await importer.ApplyBatchAsync(items, ct).ConfigureAwait(false) }));
        api.MapGet("/updates/preferences", async (SyncEngine engine, CancellationToken ct) =>
            Results.Ok(new { enabled = await engine.AutoUpdateNamesAsync(ct).ConfigureAwait(false) }));
        api.MapPost("/skills/{name}/auto-update", async (string name, AutoUpdateRequest request, SyncEngine engine, CancellationToken ct) =>
            Results.Ok(new { enabled = await engine.SetAutoUpdateAsync(name, request.LocalRevision, request.Enabled, ct).ConfigureAwait(false) }));
        static IResult Inbox(IReadOnlyList<UpstreamUpdate> results, UpdateOutcome[] automatic) =>
            Results.Ok(new { updates = results.Where(item => item.CheckError is null),
                failures = results.Where(item => item.CheckError is not null), automatic });

        api.MapGet("/skills/{name}/update", async (string name, SkillImporterService importer, CancellationToken ct) =>
            Results.Ok(await importer.GetUpdateDiffAsync(name, ct).ConfigureAwait(false)));
        api.MapPost("/skills/{name}/update", async (string name, ResolveUpdateRequest request, SkillImporterService importer, CancellationToken ct) =>
            Results.Ok(new { skill = await importer.ResolveUpdateAsync(name, request.Action, request.Revision,
                request.LocalRevision, request.ConfirmScripts, request.ConfirmSkipped, ct).ConfigureAwait(false) }));
    }
}
