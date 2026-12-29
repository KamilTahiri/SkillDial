using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Mcp;

public sealed partial class McpJsonRpcHandler
{
    private static readonly JsonSerializerOptions InspectionJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<string> ExecuteDiagnosticsAsync(JsonObject args, CancellationToken ct)
    {
        var sections = args["sections"]?.AsArray().Select(value => value!.GetValue<string>()).ToHashSet() ?? [];
        if (sections.Count == 0) sections.Add("health");
        var result = new Dictionary<string, object>();
        if (sections.Contains("activity"))
            result["activity"] = SyncActivityNotification.RecentOperations(_syncEngine.GetRecentActivity()).Take(40);
        if (sections.Any(section => section != "activity"))
        {
            var data = await _syncEngine.GetDiagnosticsAsync(ct).ConfigureAwait(false);
            if (sections.Contains("health"))
            {
                var watcher = _watcher?.GetHealth();
                result["health"] = new
                {
                    watcher = watcher is { } state ? new { state.Running, state.Roots, state.LastError } : null,
                    issues = data.Issues,
                    backup_count = data.Conflicts.Count,
                    trash_count = data.Trash.Count
                };
            }
            if (sections.Contains("backups")) result["backups"] = data.Conflicts;
            if (sections.Contains("trash")) result["trash"] = data.Trash.Select(item => new
            {
                item.Name, item.Title, item.DeletedAt, item.Scope, item.RestoreTargets, item.State, can_restore = item.State == "ready"
            });
        }
        return JsonSerializer.Serialize(result, InspectionJson);
    }

    private async Task<string> ExecuteSkillUpdatesAsync(JsonObject args, CancellationToken ct)
    {
        var updates = await _importer.InspectUpdatesAsync(args["name"]?.GetValue<string>(), ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { updates }, InspectionJson);
    }
}
