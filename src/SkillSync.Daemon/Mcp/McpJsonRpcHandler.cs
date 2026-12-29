using System.Text.Json;
using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Providers;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Mcp;

public sealed partial class McpJsonRpcHandler
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly SyncEngine _syncEngine;
    private readonly SkillImporterService _importer;
    private readonly ProviderDiscoveryService _discovery;
    private readonly SkillAppearanceService _appearance;
    private readonly MultiRootFileWatcher? _watcher;

    public McpJsonRpcHandler(
        SyncEngine syncEngine,
        SkillImporterService? importer = null,
        ProviderDiscoveryService? discovery = null,
        WorkspaceService? workspaces = null,
        SkillAppearanceService? appearance = null,
        MultiRootFileWatcher? watcher = null)
    {
        _syncEngine = syncEngine;
        _importer = importer ?? new SkillImporterService(syncEngine);
        _discovery = discovery ?? syncEngine.Discovery;
        _workspaceService = workspaces;
        _appearance = appearance ?? new SkillAppearanceService(_discovery);
        _watcher = watcher;
    }

    private WorkspaceService? _workspaceService;

    /// <summary>Project workspaces; the host passes its shared instance, tests get their own.</summary>
    private WorkspaceService Workspaces => _workspaceService ??= new WorkspaceService(_syncEngine, _discovery);

    /// <summary>
    /// Processes a single JSON-RPC 2.0 request or notification line.
    /// Returns null for JSON-RPC notifications (messages without an "id" property).
    /// </summary>
    public Task<string?> ProcessMessageAsync(string rawJsonMessage, CancellationToken ct = default) =>
        ProcessMessageAsync(rawJsonMessage, null, ct);

    internal async Task<string?> ProcessMessageAsync(string rawJsonMessage, McpSession? session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawJsonMessage))
        {
            return null;
        }

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(rawJsonMessage);
            if (rootNode is JsonObject obj) _ = obj.Count;
        }
        catch (JsonException)
        {
            return SerializeError(null, -32700, "Invalid JSON.");
        }
        catch (ArgumentException)
        {
            return SerializeError(null, -32600, "JSON-RPC request keys must be unique.");
        }

        if (rootNode is not JsonObject requestObj)
        {
            return SerializeError(null, -32600, "Invalid Request: expected JSON object.");
        }

        var hasId = requestObj.TryGetPropertyValue("id", out var idNode);
        if (requestObj["jsonrpc"] is not JsonValue version || !version.TryGetValue<string>(out var protocol) || protocol != "2.0" ||
            requestObj["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method) ||
            string.IsNullOrWhiteSpace(method) || hasId && (idNode is null ||
            idNode.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number)))
        {
            return SerializeError(null, -32600, "Invalid JSON-RPC 2.0 request.");
        }

        var paramsObj = requestObj["params"] as JsonObject;
        if (requestObj.TryGetPropertyValue("params", out _) && paramsObj is null)
        {
            return hasId ? SerializeError(idNode, -32602, "MCP parameters must be a JSON object.") : null;
        }
        if (!hasId)
        {
            if (method == "notifications/initialized") session?.MarkInitialized();
            if (method == "notifications/cancelled") session?.Cancel(paramsObj?["requestId"]);
            if (method == StdioProxyRunner.ClientFolderMethod && paramsObj?["path"] is JsonValue folder && folder.TryGetValue<string>(out var path))
                session?.SetClientFolder(path);
            return null;
        }
        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return SerializeError(idNode, -32600, "Notifications cannot have an ID.");
        }
        if (session is not null && !session.IsReady && method is not ("initialize" or "ping"))
        {
            return SerializeError(idNode, -32002, "Complete MCP initialization before calling this method.");
        }
        var responseId = idNode!;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (session is not null && !session.Track(responseId, request))
        {
            return SerializeError(responseId, -32600, "This request ID is already in use.");
        }
        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(responseId, paramsObj, session),
                "ping" => SerializeResult(responseId, new JsonObject()),
                "tools/list" => HandleToolsList(responseId),
                "tools/call" => await HandleToolsCallAsync(responseId, paramsObj, session?.Version, request.Token, session?.ClientFolder).ConfigureAwait(false),
                "resources/list" => HandleResourcesList(responseId),
                "resources/templates/list" => HandleResourceTemplatesList(responseId),
                "resources/read" => HandleResourcesRead(responseId, paramsObj),
                "prompts/list" => HandlePromptsList(responseId),
                "prompts/get" => HandlePromptsGet(responseId, paramsObj),
                _ => SerializeError(responseId, -32601, $"Method not found: '{method}'")
            };
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception)
        {
            return SerializeError(responseId, -32603, "The request could not be processed.");
        }
        finally
        {
            session?.Complete(responseId);
        }
    }

    internal static bool IsCancellationNotification(string message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("id", out _) &&
                root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String &&
                method.GetString() == "notifications/cancelled";
        }
        catch (JsonException) { return false; }
    }

    public static bool IsSupportedVersion(string version) => version is "2024-11-05" or "2025-06-18";

    private static string HandleInitialize(JsonNode idNode, JsonObject? paramsObj, McpSession? session)
    {
        if (paramsObj?["protocolVersion"] is not JsonValue proposed || !proposed.TryGetValue<string>(out var clientProtocolVersion)
            || string.IsNullOrWhiteSpace(clientProtocolVersion))
        {
            return SerializeError(idNode, -32602, "A protocolVersion string is required.");
        }
        var negotiatedVersion = session?.TransportVersion ?? (IsSupportedVersion(clientProtocolVersion)
            ? clientProtocolVersion : "2025-06-18");

        if (session is not null && !session.TryInitialize(negotiatedVersion))
        {
            return SerializeError(idNode, -32600, "This MCP session is already initialized.");
        }
        var result = new JsonObject
        {
            ["protocolVersion"] = negotiatedVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false
                },
                ["prompts"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "skilldial",
                ["version"] = ProductVersion.Current
            },
            ["instructions"] = "SkillDial is the single source of truth for AI skills on this machine (Claude, Gemini/Antigravity, Codex, and Cursor and Copilot through those folders). " +
                "Create, edit, tag, import and place skills only through these tools, never by copying SKILL.md files between tool folders. " +
                "Before an import or any skill or project change, read the 00-skilldial-bootstrap skill: it holds the placement, scope and tagging rules."
        };

        return SerializeResult(idNode, result);
    }

    private static string HandleToolsList(JsonNode idNode)
    {
        var result = new JsonObject
        {
            ["tools"] = McpToolDefinitions.GetToolsJsonArray()
        };

        return SerializeResult(idNode, result);
    }

    private async Task<string> HandleToolsCallAsync(JsonNode idNode, JsonObject? paramsObj, string? version, CancellationToken ct,
        string? clientFolder = null)
    {
        if (paramsObj?["name"] is not JsonValue tool || !tool.TryGetValue<string>(out var toolName) ||
            string.IsNullOrWhiteSpace(toolName))
        {
            return SerializeError(idNode, -32602, "A tool name string is required.");
        }
        if (paramsObj.TryGetPropertyValue("arguments", out var supplied) && supplied is not JsonObject)
        {
            return SerializeError(idNode, -32602, "Tool arguments must be an object.");
        }
        // Inspect-only first launch: reads work, every writing tool waits for the user to enable sync in the app.
        if (_syncEngine.IsInspectOnly && !McpToolDefinitions.ReadOnlyTools.Contains(toolName))
        {
            return SerializeToolCallError(idNode, ReadOnlyModeException.Text);
        }

        var arguments = supplied as JsonObject ?? new JsonObject();
        IReadOnlyList<string> retiredNotes;
        try
        {
            retiredNotes = StripRetiredArguments(toolName, arguments);
        }
        catch (ArgumentException ex)
        {
            return SerializeToolCallError(idNode, ex.Message);
        }
        if (McpToolDefinitions.ValidateArguments(toolName, arguments) is { } validationError)
        {
            return SerializeError(idNode, -32602, validationError);
        }

        try
        {
            if (LibraryWritingTools.Contains(toolName)) _workspaceService?.StartReport(clientFolder);
            var payload = toolName switch
            {
                "list_skills" => ExecuteListSkills(arguments),
                "get_skill" => ExecuteGetSkill(arguments),
                "save_skill" => await ExecuteSaveSkillAsync(arguments, ct).ConfigureAwait(false),
                "delete_skill" => await ExecuteDeleteSkillAsync(arguments, ct).ConfigureAwait(false),
                "set_skill_delivery" => await ExecuteSetSkillDeliveryAsync(arguments, ct).ConfigureAwait(false),
                "list_tags" => ExecuteListTags(arguments),
                "manage_tags" => await ExecuteManageTagsAsync(arguments, ct).ConfigureAwait(false),
                "inspect_projects" => ExecuteInspectProjects(arguments),
                "configure_project" => await ExecuteConfigureProjectAsync(arguments, ct).ConfigureAwait(false),
                "find_community_skills" => await ExecuteFindCommunitySkillsAsync(arguments, ct).ConfigureAwait(false),
                "preview_community_skill" => await ExecutePreviewCommunitySkillAsync(arguments, ct).ConfigureAwait(false),
                "import_skill" => await ExecuteImportSkillAsync(arguments, ct).ConfigureAwait(false),
                "inspect_diagnostics" => await ExecuteDiagnosticsAsync(arguments, ct).ConfigureAwait(false),
                "inspect_skill_updates" => await ExecuteSkillUpdatesAsync(arguments, ct).ConfigureAwait(false),
                "audit" => ExecuteAudit(arguments),
                "test_skill_trigger" => ExecuteTestSkillTrigger(arguments),
                _ => throw new ArgumentException($"Unknown tool '{toolName}'.")
            };
            if (LibraryWritingTools.Contains(toolName)) payload = await WithProjectCopiesAsync(payload, clientFolder, ct).ConfigureAwait(false);
            if (retiredNotes.Count > 0 && JsonNode.Parse(payload) is JsonObject withNotes)
            {
                withNotes["notes"] = new JsonArray(retiredNotes.Select(note => (JsonNode)JsonValue.Create(note)!).ToArray());
                payload = withNotes.ToJsonString(IndentedJson);
            }

            return SerializeToolCallSuccess(idNode, payload, version != "2024-11-05");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or KeyNotFoundException or FormatException)
        {
            return SerializeToolCallError(idNode, ex.Message);
        }
    }

    /// <summary>
    /// Agents with a schema cached from SkillDial 1.x may still name tools that no longer get their own copies (cursor,
    /// copilot, windsurf, cline, roocode) or send Cursor rule fields. Those are removed before validation and reported as
    /// notes. A call that names only retired tools fails with a clear message instead of succeeding as a no-op.
    /// </summary>
    internal static IReadOnlyList<string> StripRetiredArguments(string toolName, JsonObject args)
    {
        var notes = new List<string>();
        void StripArray(string field, string what)
        {
            if (args[field] is not JsonArray list) return;
            var names = list.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null).ToList();
            if (!names.Any(name => name is not null && ProviderRegistry.RemovedProviders.ContainsKey(name.Trim()))) return;
            notes.AddRange(ProviderRegistry.ResolveRequested(names.OfType<string>(), what).Notes);
            for (var index = list.Count - 1; index >= 0; index--)
                if (names[index] is { } name && ProviderRegistry.RemovedProviders.ContainsKey(name.Trim())) list.RemoveAt(index);
        }
        switch (toolName)
        {
            case "set_skill_delivery" when args["providers"] is JsonObject providers:
                var keys = providers.Select(pair => pair.Key).ToList();
                if (!keys.Any(ProviderRegistry.RemovedProviders.ContainsKey)) break;
                notes.AddRange(ProviderRegistry.ResolveRequested(keys, "AI tool").Notes);
                foreach (var key in keys.Where(ProviderRegistry.RemovedProviders.ContainsKey)) providers.Remove(key);
                break;
            case "import_skill":
                StripArray("providers", "provider");
                break;
            case "configure_project":
                StripArray("targets", "project target");
                break;
            case "save_skill" when args.Remove("cursor_globs") | args.Remove("cursor_always_apply"):
                notes.Add("cursor_globs and cursor_always_apply were ignored: Cursor loads skills from ~/.claude/skills and ~/.agents/skills.");
                break;
        }
        return notes;
    }

    /// <summary>Tools that change library skills, whose project copies must be current before the tool reports success.</summary>
    private static readonly HashSet<string> LibraryWritingTools = new(StringComparer.Ordinal)
    {
        "save_skill", "delete_skill", "set_skill_delivery", "import_skill", "manage_tags"
    };

    /// <summary>How long a tool call waits for project folders (an umbrella with many subfolders takes several seconds).</summary>
    internal TimeSpan ProjectFlushTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Waits until SkillDial has written the change into every project folder that uses the skill, then lists those
    /// projects in the result. Without this wait an agent that checks its project right after the call can still see the
    /// old copy in an umbrella's last subfolders.
    /// </summary>
    private async Task<string> WithProjectCopiesAsync(string payload, string? clientFolder, CancellationToken ct)
    {
        if (_workspaceService is null || JsonNode.Parse(payload) is not JsonObject result) return payload;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProjectFlushTimeout);
        try
        {
            var synced = await _workspaceService.FlushAsync(timeout.Token).ConfigureAwait(false);
            if (synced.Count == 0) return payload;
            result["projects_updated"] = JsonSerializer.SerializeToNode(synced.Select(project => new
            {
                name = project.Name,
                path = project.Path,
                folders = project.Umbrella ? project.Children?.Count ?? 0 : 1,
                issues = project.Issues.Count,
                // The folder this AI works in, written before the project's other folders.
                written_first = WorkspaceService.FocusFolder(project.Path, project.Umbrella, clientFolder)
            }), IndentedJson);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result["projects_note"] = "SkillDial is still writing this change into your project folders; check them again in a minute.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            result["projects_note"] = "The skill is saved, but updating the project folders failed: " + error.Message;
        }
        return result.ToJsonString(IndentedJson);
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        if (node is not JsonArray arr)
        {
            return [];
        }

        return arr
            .Select(x => x?.GetValue<string>()?.Trim() ?? string.Empty)
            .Where(x => !string.IsNullOrEmpty(x))
            .ToList();
    }

    private static string SerializeToolCallSuccess(JsonNode idNode, string textPayload, bool includeStructured)
    {
        var structured = JsonNode.Parse(textPayload);
        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = structured?.ToJsonString(CompactJson) ?? textPayload
                }
            },
            ["isError"] = false
        };

        if (includeStructured && structured is JsonObject) result["structuredContent"] = structured;
        return SerializeResult(idNode, result);
    }

    private static string SerializeToolCallError(JsonNode idNode, string errorMessage)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"Error: {errorMessage}"
                }
            },
            ["isError"] = true
        };

        return SerializeResult(idNode, result);
    }

    private static string SerializeResult(JsonNode idNode, JsonObject resultObj)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode.DeepClone(),
            ["result"] = resultObj
        };

        return envelope.ToJsonString(CompactJson);
    }

    private static string SerializeError(JsonNode? idNode, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };

        return envelope.ToJsonString(CompactJson);
    }
}
