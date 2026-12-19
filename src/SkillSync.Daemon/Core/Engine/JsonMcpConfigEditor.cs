using System.Text;
using System.Text.Json;

namespace SkillSync.Daemon.Core.Engine;

internal static class JsonMcpConfigEditor
{
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private sealed record Property(string Name, int KeyStart, int ValueStart, int ValueEnd);
    private sealed record ObjectSlice(int ClosingBrace, IReadOnlyList<Property> Properties)
    {
        public Property? Find(string name) => Properties.SingleOrDefault(property => property.Name == name);
    }

    public static bool Contains(string text)
    {
        text = text.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var root = ReadObject(text, 0);
        return root.Find("mcpServers") is { } servers &&
               ReadObject(text, servers.ValueStart).Find(InstallManager.McpServerKey) is { } server &&
               IsRegistration(text, server, legacy: false);
    }

    /// <summary>The command of the SkillDial registration (an entry that runs mcp-stdio), or null when there is none.</summary>
    public static string? RegisteredCommand(string text)
    {
        text = text.TrimStart('﻿');
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var doc = JsonDocument.Parse(text, Options);
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
               doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object &&
               servers.TryGetProperty(InstallManager.McpServerKey, out var entry) && entry.ValueKind == JsonValueKind.Object &&
               entry.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array &&
               args.EnumerateArray().Any(arg => arg.ValueKind == JsonValueKind.String && arg.GetString() == "mcp-stdio") &&
               entry.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
            ? command.GetString() : null;
    }

    public static string Update(string text, string command, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            text = "{}\n";
        }
        var root = ReadObject(text, 0);
        var registration = JsonSerializer.Serialize(new { command, args });
        if (root.Find("mcpServers") is not { } servers)
        {
            return Set(text, root, "mcpServers", "{\"skilldial\":" + registration + "}");
        }
        text = RemoveLegacy(text, servers.ValueStart);
        var serverMap = ReadObject(text, servers.ValueStart);
        if (serverMap.Find(InstallManager.McpServerKey) is not { } current)
        {
            return Set(text, serverMap, InstallManager.McpServerKey, registration);
        }

        var entry = ReadObject(text, current.ValueStart);
        text = Set(text, entry, "command", JsonSerializer.Serialize(command));
        entry = ReadObject(text, current.ValueStart);
        return Set(text, entry, "args", JsonSerializer.Serialize(args));
    }

    public static string RemoveRegistration(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        var root = ReadObject(text, 0);
        if (root.Find("mcpServers") is not { } servers)
        {
            return text;
        }
        var serverMap = ReadObject(text, servers.ValueStart);
        if (serverMap.Find(InstallManager.McpServerKey) is { } current && IsRegistration(text, current, legacy: false))
        {
            text = Remove(text, serverMap, current);
        }
        return RemoveLegacy(text, servers.ValueStart);
    }

    /// <summary>True when the file still holds a registration under an earlier product's key (SkillHub, SkillSync).</summary>
    public static bool HasLegacyRegistration(string text)
    {
        text = text.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(text)) return false;
        var root = ReadObject(text, 0);
        if (root.Find("mcpServers") is not { } servers) return false;
        var serverMap = ReadObject(text, servers.ValueStart);
        return InstallManager.LegacyMcpServerKeys.Any(key => serverMap.Find(key) is { } legacy && IsRegistration(text, legacy, legacy: true));
    }

    /// <summary>Removes every registration under an earlier product's key; entries someone else named that way stay.</summary>
    private static string RemoveLegacy(string text, int serversStart)
    {
        foreach (var key in InstallManager.LegacyMcpServerKeys)
        {
            var serverMap = ReadObject(text, serversStart);
            if (serverMap.Find(key) is { } legacy && IsRegistration(text, legacy, legacy: true))
            {
                text = Remove(text, serverMap, legacy);
            }
        }
        return text;
    }

    private static bool IsRegistration(string text, Property property, bool legacy)
    {
        using var doc = JsonDocument.Parse(text[property.ValueStart..property.ValueEnd], Options);
        var entry = doc.RootElement;
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array ||
            !args.EnumerateArray().Any(arg => arg.ValueKind == JsonValueKind.String && arg.GetString() == "mcp-stdio"))
        {
            return false;
        }
        return !legacy || entry.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String &&
            IsLegacyCommand(command.GetString());
    }

    /// <summary>A command of an earlier SkillHub or SkillSync install (the executable path names the product).</summary>
    internal static bool IsLegacyCommand(string? command) =>
        command is not null && (command.Contains("skillhub", StringComparison.OrdinalIgnoreCase) ||
                                command.Contains("skillsync", StringComparison.OrdinalIgnoreCase));

    private static ObjectSlice ReadObject(string text, int start)
    {
        var bytes = Encoding.UTF8.GetBytes(text[start..]);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            AllowTrailingCommas = Options.AllowTrailingCommas,
            CommentHandling = Options.CommentHandling
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidDataException("The client configuration and MCP entries must be JSON objects.");
        }

        int Offset(long index) => start + Encoding.UTF8.GetCharCount(bytes.AsSpan(0, checked((int)index)));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var properties = new List<Property>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            var key = Offset(reader.TokenStartIndex);
            if (!names.Add(name) || !reader.Read())
            {
                throw new InvalidDataException($"Duplicate or incomplete JSON property '{name}'.");
            }
            var value = Offset(reader.TokenStartIndex);
            reader.Skip();
            properties.Add(new Property(name, key, value, Offset(reader.BytesConsumed)));
        }
        if (reader.TokenType != JsonTokenType.EndObject)
        {
            throw new InvalidDataException("The client configuration has an incomplete object.");
        }
        var closing = Offset(reader.TokenStartIndex);
        if (start == 0 && reader.Read())
        {
            throw new InvalidDataException("Unexpected content after the client configuration.");
        }
        return new ObjectSlice(closing, properties);
    }

    private static string Set(string text, ObjectSlice target, string name, string value)
    {
        if (target.Find(name) is { } property)
        {
            return text[..property.ValueStart] + value + text[property.ValueEnd..];
        }

        var previous = target.Properties.LastOrDefault();
        var position = previous?.ValueEnd ?? target.ClosingBrace;
        var prefix = previous is null ? string.Empty : ",";
        return text.Insert(position, $"{prefix}\n  {JsonSerializer.Serialize(name)}: {value}");
    }

    private static string Remove(string text, ObjectSlice target, Property property)
    {
        var next = target.Properties.FirstOrDefault(other => other.KeyStart > property.KeyStart);
        var previous = target.Properties.LastOrDefault(other => other.KeyStart < property.KeyStart);
        var comma = FindComma(text, property.ValueEnd, next?.KeyStart ?? target.ClosingBrace);
        if (comma < 0 && previous is not null)
        {
            comma = FindComma(text, previous.ValueEnd, property.KeyStart);
        }

        if (comma >= property.ValueEnd)
        {
            text = text.Remove(comma, 1);
        }
        text = text.Remove(property.KeyStart, property.ValueEnd - property.KeyStart);
        return comma >= 0 && comma < property.KeyStart ? text.Remove(comma, 1) : text;
    }

    private static int FindComma(string text, int start, int end)
    {
        while (start < end)
        {
            if (text[start] == ',')
            {
                return start;
            }
            if (start + 1 < end && text[start] == '/' && text[start + 1] is '/' or '*')
            {
                var multiline = text[start + 1] == '*';
                var close = text.IndexOf(multiline ? "*/" : "\n", start + 2, StringComparison.Ordinal);
                start = close < 0 ? end : close + (multiline ? 2 : 1);
            }
            else
            {
                start++;
            }
        }
        return -1;
    }
}
