using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SkillSync.Daemon.Mcp;

public static class McpToolDefinitions
{
    /// <summary>Tools that only read: clients may auto-approve them (MCP readOnlyHint).</summary>
    internal static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "list_skills", "get_skill", "list_tags", "inspect_projects", "find_community_skills", "preview_community_skill", "audit", "test_skill_trigger",
        "inspect_diagnostics", "inspect_skill_updates"
    };

    private static readonly JsonArray CachedToolsArray = BuildToolsArray();

    public static JsonArray GetToolsJsonArray() => JsonNode.Parse(CachedToolsArray.ToJsonString())!.AsArray();

    private static readonly Dictionary<string, JsonObject> InputSchemas = CachedToolsArray
        .OfType<JsonObject>().ToDictionary(tool => tool["name"]!.GetValue<string>(), tool => tool["inputSchema"]!.AsObject());

    internal static string? ValidateArguments(string name, JsonObject args) =>
        InputSchemas.TryGetValue(name, out var schema) ? ValidateValue(args, schema, "arguments") : $"Unknown tool '{name}'.";

    private static string? ValidateValue(JsonNode? value, JsonObject schema, string path)
    {
        var type = schema["type"]!.GetValue<string>();
        var kind = value?.GetValueKind();
        var valid = type switch
        {
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            "string" => kind == JsonValueKind.String,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "integer" => kind == JsonValueKind.Number && ((JsonValue)value!).TryGetValue<long>(out _),
            _ => false
        };
        if (!valid) return $"{path} must be of type {type}.";
        if (schema["enum"] is JsonArray choices && !choices.Any(choice => JsonNode.DeepEquals(value, choice)))
            return $"{path} is not one of the supported values.";

        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
                foreach (var field in required)
                    if (!obj.ContainsKey(field!.GetValue<string>())) return $"{path}.{field.GetValue<string>()} is required.";
            var properties = schema["properties"] as JsonObject;
            foreach (var (key, field) in obj)
            {
                if (properties?[key] is JsonObject property)
                {
                    if (ValidateValue(field, property, $"{path}.{key}") is { } error) return error;
                }
                else if (schema["additionalProperties"] is JsonValue closed && !closed.GetValue<bool>())
                    return $"{path}.{key} is not supported.";
            }
        }
        if (value is JsonArray array && schema["items"] is JsonObject items)
        {
            for (var index = 0; index < array.Count; index++)
                if (ValidateValue(array[index], items, $"{path}[{index}]") is { } error) return error;
        }
        if (type == "string")
        {
            var input = value!.GetValue<string>();
            var length = input.EnumerateRunes().Count();
            if (schema["minLength"] is JsonValue min && length < min.GetValue<int>() ||
                schema["maxLength"] is JsonValue max && length > max.GetValue<int>())
                return $"{path} is outside the allowed length.";
            if (schema["pattern"] is JsonValue pattern &&
                !Regex.IsMatch(input, pattern.GetValue<string>(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                return $"{path} does not match the required format.";
        }
        if (type == "integer" && schema["minimum"] is JsonValue minimum &&
            value!.GetValue<long>() < minimum.GetValue<long>())
            return $"{path} is below the allowed minimum.";
        return null;
    }

    private static JsonArray BuildToolsArray()
    {
        const string schemaJson =
            """
            [
              {
                "name": "list_skills",
                "description": "Lists library skills with metadata (no bodies). Check it before creating a skill.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string", "description": "Substring filter on name, title, description, instructions or tags." },
                    "tag": { "type": "string" },
                    "scope": { "type": "string", "enum": ["global", "project", "off"] },
                    "category": { "type": "string", "enum": ["all", "user", "synced", "template", "system", "plugin"], "description": "user: personal skills; synced: everything delivered; template: built-ins." }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "get_skill",
                "description": "Reads metadata, import origin, local edits, body, file paths and content_hash for save_skill.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "pattern": "^[a-z0-9]+(-[a-z0-9]+)*$" },
                    "include_files": { "type": "boolean", "description": "Also return the text of companion files." }
                  },
                  "required": ["name"],
                  "additionalProperties": false
                }
              },
              {
                "name": "save_skill",
                "description": "Create and sync (needs description and instructions_markdown), or edit with expected_hash from get_skill. Omitted fields stay unchanged. On conflict re-read, merge and retry.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "pattern": "^[a-z0-9]+(-[a-z0-9]+)*$", "minLength": 2, "maxLength": 64, "description": "Kebab-case slug." },
                    "expected_hash": { "type": "string", "pattern": "^[0-9a-fA-F]{16,64}$", "description": "Required to update an existing skill." },
                    "title": { "type": "string", "maxLength": 100 },
                    "description": { "type": "string", "minLength": 10, "maxLength": 500, "description": "Trigger + pointer, never a summary of the rules. If the body has guardrails, say the AI MUST read the full SKILL.md before acting." },
                    "when_to_use": { "type": "string", "maxLength": 500 },
                    "summary_short": { "type": "string", "maxLength": 1024, "description": "Short summary for Codex." },
                    "instructions_markdown": { "type": "string", "minLength": 1, "description": "Markdown body without frontmatter." },
                    "tags": { "type": "array", "items": { "type": "string" }, "description": "Replaces all tags: 1-3 existing lowercase tags (list_tags). Omit on minor edits." },
                    "appearance": {
                      "type": "object", "description": "One badge: initials or reset true, icon, or base64 PNG/JPEG/WebP up to 256 KiB.",
                      "properties": {
                        "initials": { "type": "boolean" }, "reset": { "type": "boolean" },
                        "icon": { "type": "string", "enum": ["pencil", "terminal", "code", "git-branch", "cube", "gamepad", "globe", "shield", "database", "sparkles", "wrench", "book", "layers", "palette", "layout", "bug", "rocket", "folder", "chart", "cloud", "lock", "chat", "zap", "flask", "puzzle", "cpu", "image", "music", "compass", "robot", "mail", "calendar", "search", "heart", "star", "box"] },
                        "image": { "type": "string", "maxLength": 350000 }
                      },
                      "additionalProperties": false
                    },
                    "allowed_tools": { "type": "array", "items": { "type": "string" }, "description": "Claude allowed-tools patterns." },
                    "files": { "type": "object", "description": "Companion files keyed by path under scripts/, resources/, references/ or examples/; value is the text, or null to delete." }
                  },
                  "required": ["name"],
                  "additionalProperties": false
                },
                "annotations": { "destructiveHint": false }
              },
              {
                "name": "delete_skill",
                "description": "Deletes a skill from SkillDial and every AI tool (it goes to SkillDial's trash).",
                "inputSchema": {
                  "type": "object",
                  "properties": { "name": { "type": "string", "pattern": "^[a-z0-9]+(-[a-z0-9]+)*$" } },
                  "required": ["name"],
                  "additionalProperties": false
                },
                "annotations": { "destructiveHint": true }
              },
              {
                "name": "set_skill_delivery",
                "description": "Sets where skills are delivered. Select by names, tags and/or sources (tags plus sources keep skills matching both). scope: global (every chat, costs always-loaded tokens), project (only projects that choose it) or off. providers turns single AI tools on or off; enabling a built-in template activates it.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "names": { "type": "array", "items": { "type": "string" } },
                    "tags": { "type": "array", "items": { "type": "string" } },
                    "sources": { "type": "array", "items": { "type": "string" }, "description": "owner/repo, 'personal' or 'built-in:<Provider>'." },
                    "scope": { "type": "string", "enum": ["global", "project", "off"] },
                    "providers": {
                      "type": "object",
                      "properties": { "claude": { "type": "boolean" }, "gemini": { "type": "boolean" }, "codex": { "type": "boolean" } },
                      "additionalProperties": false,
                      "description": "Cursor and Copilot load the Claude and Codex folders."
                    }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "list_tags",
                "description": "Tag audit without skill bodies: tags with counts and skills, each skill's {slug, scope, source, tags}, and issues (untagged, near-duplicates, single-use, unused). Check it before tagging.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "tag": { "type": "string", "description": "Only this tag." },
                    "include_skills": { "type": "boolean", "description": "Per-skill list (default true)." }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "manage_tags",
                "description": "Batch tag edits. add/remove: tags on skills (and/or every skill of a source). rename/merge: from -> into across the library. delete: remove tags everywhere. History keeps previous versions.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "action": { "type": "string", "enum": ["add", "remove", "rename", "merge", "delete"] },
                    "skills": { "type": "array", "items": { "type": "string" } },
                    "source": { "type": "string", "description": "add/remove: also every skill from this owner/repo or 'personal'." },
                    "tags": { "type": "array", "items": { "type": "string" }, "description": "add/remove/delete: the tags." },
                    "from": { "type": "array", "items": { "type": "string" }, "description": "rename/merge: tags to replace." },
                    "into": { "type": "string", "description": "rename/merge: the tag to keep." }
                  },
                  "required": ["action"],
                  "additionalProperties": false
                }
              },
              {
                "name": "inspect_projects",
                "description": "Without arguments: lists projects with their skills, targets, directories, umbrella children and also_global (Global skills served from global folders). With path or project: what reaches the AI tools in that folder (skills incl. inherited from an umbrella, files on disk, Git root, projects_below, umbrella hints). Use project when you work outside its folder, then load its skills with get_skill.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1, "description": "Absolute folder path." },
                    "project": { "type": "string", "minLength": 1, "description": "Project id or name." }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "configure_project",
                "description": "Confirm the affected folders and skills with the user first. Registers a project folder if needed and chooses its skills, written into the project's AI folders (kept out of Git by default). Select skills by names, tags and/or sources. Tags are followed by default: skills that get the tag later arrive too. umbrella: true writes into each direct subfolder instead (for a folder of separate repositories). join_project adds path as another directory of a project: same skills, tags and exclusions, its own folder settings.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1, "description": "Absolute path of the project or umbrella folder." },
                    "skills": { "type": "array", "items": { "type": "string" } },
                    "tags": { "type": "array", "items": { "type": "string" } },
                    "tag_mode": { "type": "string", "enum": ["follow", "once"], "description": "follow (default): subscribe to the tags. once: add today's matches only. With sources, tags are always once." },
                    "previous_path": { "type": "string", "description": "The project's old folder when it moved to another drive or was copied: relocates the project to path, keeping its settings." },
                    "join_project": { "type": "string", "description": "Project id, name or folder that path joins as a linked directory." },
                    "sources": { "type": "array", "items": { "type": "string" } },
                    "mode": { "type": "string", "enum": ["add", "remove", "replace"], "description": "Default add." },
                    "make_project_only": { "type": "boolean", "description": "Also move the selected skills to Project-only scope." },
                    "targets": { "type": "array", "items": { "type": "string", "enum": ["claude", "codex", "gemini"] }, "description": "Default all three." },
                    "keep_local": { "type": "boolean", "description": "List generated folders in .git/info/exclude (default true)." },
                    "umbrella": { "type": "boolean" },
                    "name": { "type": "string", "description": "Display name of a new project." },
                    "create_folder": { "type": "boolean" }
                  },
                  "required": ["path"],
                  "additionalProperties": false
                }
              },
              {
                "name": "find_community_skills",
                "description": "Searches skills.sh, curated and pinned GitHub repositories and the offline catalog; with repo, lists or searches inside any public GitHub repository. Rows carry repo, path and git_ref for preview_community_skill.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string" },
                    "repo": { "type": "string", "description": "owner/repo, GitHub URL or skills.sh link." },
                    "source": { "type": "string", "enum": ["all", "skills.sh", "curated", "catalog"] },
                    "kind": { "type": "string", "enum": ["skill", "command", "rule", "agent", "doc"] },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 500 },
                    "offset": { "type": "integer", "minimum": 0 }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "preview_community_skill",
                "description": "Reads a community skill before importing: SKILL.md, license, pinned revision, companion files and a script review. Changes nothing.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "repo": { "type": "string" },
                    "path": { "type": "string" },
                    "git_ref": { "type": "string" },
                    "file": { "type": "string", "description": "One companion file to read." },
                    "include_files": { "type": "boolean", "description": "Also read companion files (up to 20 files, 200 KB)." },
                    "max_chars": { "type": "integer", "minimum": 1000, "maximum": 200000 }
                  },
                  "required": ["repo", "path"],
                  "additionalProperties": false
                }
              },
              {
                "name": "import_skill",
                "description": "Imports a community skill and places it in one call. projects without scope means Project-only. On needs_confirmation, show scripts and exclusions. Ask first, then repeat with the pinned revision and requested confirmations.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "source": { "type": "string", "description": "GitHub URL, owner/repo/path, skills.sh link or local/catalog id." },
                    "repo": { "type": "string", "description": "Instead of source: repo and path from a search or preview." },
                    "path": { "type": "string" },
                    "revision": { "type": "string", "description": "Commit to pin (from preview or needs_confirmation)." },
                    "name": { "type": "string", "description": "Save under this slug." },
                    "scope": { "type": "string", "enum": ["project", "global", "off"], "description": "Default: project when projects is given, else global." },
                    "projects": { "type": "array", "items": { "type": "string" }, "description": "Project ids, names or absolute folder paths." },
                    "tags": { "type": "array", "items": { "type": "string" } },
                    "providers": { "type": "array", "items": { "type": "string", "enum": ["claude", "gemini", "codex"] }, "description": "Default: the detected AI tools. [] keeps it in SkillDial only." },
                    "confirm_scripts": { "type": "boolean", "description": "Only after the user agreed to import its scripts." },
                    "confirm_skipped": { "type": "boolean", "description": "User approved the listed omissions." }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "inspect_diagnostics",
                "description": "Read sync health, grouped activity, recovery copies or Trash. Defaults to health.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "sections": { "type": "array", "items": { "type": "string", "enum": ["health", "activity", "backups", "trash"] } }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "inspect_skill_updates",
                "description": "Check one or all GitHub imports for updates, local edits and changed scripts.",
                "inputSchema": {
                  "type": "object",
                  "properties": { "name": { "type": "string", "minLength": 1 } },
                  "additionalProperties": false
                }
              },
              {
                "name": "audit",
                "description": "Skill Doctor. Without skill: library score, per-skill findings, trigger collisions, missing companion skills, always-loaded token budget by pack, and connected AI tools. With skill: findings for that skill.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "skill": { "type": "string" },
                    "include_clean_skills": { "type": "boolean" }
                  },
                  "additionalProperties": false
                }
              },
              {
                "name": "test_skill_trigger",
                "description": "Ranks which skills would most likely load for a sample prompt, with matched terms and ties. Re-run after editing descriptions.",
                "inputSchema": {
                  "type": "object",
                  "properties": {
                    "prompt": { "type": "string", "minLength": 1 },
                    "include_project_only": { "type": "boolean" },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 20 }
                  },
                  "required": ["prompt"],
                  "additionalProperties": false
                }
              }
            ]
            """;

        var tools = JsonNode.Parse(schemaJson)!.AsArray();
        foreach (var tool in tools.OfType<JsonObject>())
        {
            if (ReadOnlyTools.Contains(tool["name"]!.GetValue<string>()))
                tool["annotations"] = new JsonObject { ["readOnlyHint"] = true };
        }
        return tools;
    }
}
