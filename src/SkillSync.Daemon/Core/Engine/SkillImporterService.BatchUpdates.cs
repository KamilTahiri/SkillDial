using System.Text.Json.Serialization;

namespace SkillSync.Daemon.Core.Engine;

public sealed record UpdateSelection(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("local_revision")] long LocalRevision,
    [property: JsonPropertyName("reviewed")] bool Reviewed = false,
    [property: JsonPropertyName("confirm_scripts")] bool ConfirmScripts = false,
    [property: JsonPropertyName("confirm_skipped")] bool ConfirmSkipped = false);

public sealed record UpdateOutcome(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("error")] string? Error);

public sealed partial class SkillImporterService
{
    // The desktop's periodic check is the only automatic writer. GET and MCP inspection stay read-only.
    internal async Task<UpdateOutcome[]> RunPeriodicCheckAsync(CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        var updates = await CheckUpdatesAsync(true, ct).ConfigureAwait(false);
        var enabled = await _engine.AutoUpdateNamesAsync(ct).ConfigureAwait(false);
        var selected = updates.Where(item => item.Safe && enabled.Contains(item.Name))
            .Select(item => new UpdateSelection(item.Name, item.LatestRevision, item.LocalRevision));
        return await ApplySelectionsAsync(selected, true, ct).ConfigureAwait(false);
    }

    internal Task<UpdateOutcome[]> ApplyBatchAsync(UpdateSelection[] items, CancellationToken ct = default)
    {
        _engine.EnsureWritable();
        if (items is not { Length: > 0 } || items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Name) ||
            string.IsNullOrWhiteSpace(item.Revision)) || items.DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new ArgumentException("Choose each update once.");
        return ApplySelectionsAsync(items, false, ct);
    }

    private async Task<UpdateOutcome[]> ApplySelectionsAsync(IEnumerable<UpdateSelection> items, bool automatic, CancellationToken ct)
    {
        var results = new List<UpdateOutcome>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ResolveAsync(item, "apply", automatic, ct).ConfigureAwait(false);
                results.Add(new(item.Name, null));
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is InvalidOperationException or InvalidDataException
                or KeyNotFoundException or ArgumentException or IOException or HttpRequestException or OperationCanceledException
                or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                results.Add(new(item.Name, error.Message));
            }
        }
        return results.ToArray();
    }
}
