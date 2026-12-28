using System.Text.Json.Serialization;

namespace SkillSync.Daemon.Core.Models;

public enum SyncChangeKind
{
    CreatedOrModified = 0,
    Deleted = 1
}

public sealed record SyncActivityNotification(
    [property: JsonPropertyName("timestamp_utc")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("skill_slug")] string SkillSlug,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("details")] string Details,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("operation_id")] Guid? OperationId = null,
    [property: JsonPropertyName("revision")] long? Revision = null,
    [property: JsonPropertyName("destination")] string? Destination = null,
    [property: JsonPropertyName("outcome")] string? Outcome = null,
    [property: JsonPropertyName("destinations")] IReadOnlyList<SyncActivityNotification>? Destinations = null
)
{
    // One result per path within the same command, skill, revision and provider. Never infer identity from timestamps.
    public static IEnumerable<SyncActivityNotification> RecentOperations(IEnumerable<SyncActivityNotification> source)
    {
        foreach (var group in source.OrderByDescending(item => item.Sequence).GroupBy(item => new
        {
            item.OperationId, item.SkillSlug, item.Source, item.Revision,
            Single = item.OperationId is null || item.Destination is null || item.Revision is null
                ? (long?)item.Sequence : null
        }))
        {
            var newest = group.First();
            if (group.Key.Single is not null) { yield return newest; continue; }

            var paths = group.DistinctBy(item => item.Destination, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(item => item.Outcome == "failed").ToArray();
            if (paths.Length == 1) { yield return newest; continue; }
            var failed = paths.Count(item => item.Outcome == "failed");
            var synced = paths.Count(item => item.Outcome == "synced");
            var removed = paths.Length - failed - synced;
            var summary = new List<string>();
            if (synced > 0 || removed == 0) summary.Add($"{synced}/{paths.Length} synced");
            if (removed > 0) summary.Add($"{removed}/{paths.Length} removed");
            if (failed > 0) summary.Add($"{failed} failed");
            yield return newest with
            {
                Action = failed > 0 ? "error" : newest.Action,
                Outcome = failed > 0 ? "failed" : newest.Outcome,
                Destination = null, Destinations = paths, Details = string.Join(" · ", summary)
            };
        }
    }
}



public sealed record SyncReconciliationReport(Guid OperationId, int ManagedSkills, int Projected,
    int SyncedDestinations, int ConflictedDestinations, int FailedDestinations, int MissingDestinations);
