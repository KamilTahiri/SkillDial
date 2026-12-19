using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using SkillSync.Daemon.Core.Providers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>Discovering AI clients and writing SkillDial's MCP entry into their configuration files.</summary>
public sealed partial class InstallManager
{
    public IReadOnlyList<McpClientConfigTarget> DiscoverMcpClientConfigTargets()
    {
        // Claude Desktop is the one client whose configuration path is resolved in code.
        string claudeDesktopConfigPath;
        if (OperatingSystem.IsWindows())
        {
            // The Microsoft Store app keeps its data outside %APPDATA% (Claude-Data or the package's LocalCache),
            // so resolve the file the installed app actually reads.
            claudeDesktopConfigPath = Watchers.ProviderDiscoveryService.ResolveClaudeDesktopConfigPath(LocalAppDataRoot, _appDataRoot);
        }
        else if (OperatingSystem.IsMacOS())
        {
            claudeDesktopConfigPath = Path.Combine(_userHomeRoot, "Library", "Application Support", "Claude", "claude_desktop_config.json");
        }
        else
        {
            claudeDesktopConfigPath = Path.Combine(_userHomeRoot, ".config", "Claude", "claude_desktop_config.json");
        }
        var candidates = ProviderRegistry.All.SelectMany(provider => provider.McpClients).Select(client => (
            client.Id, client.DisplayName,
            client.HomeRelativePath is { } relative ? Path.Combine(_userHomeRoot, relative.Replace('/', Path.DirectorySeparatorChar)) : claudeDesktopConfigPath,
            client.Toml)).ToList();

        var results = new List<McpClientConfigTarget>(candidates.Count);
        foreach (var (id, name, path, isToml) in candidates)
        {
            var parentDir = Path.GetDirectoryName(path);
            var parentExists = !string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir);
            var fileExists = File.Exists(path);
            var isRegistered = fileExists && (isToml ? IsSkillDialPresentInCodexToml(path) : IsSkillDialPresentInJsonFile(path));

            results.Add(new McpClientConfigTarget(
                id,
                name,
                path,
                parentExists,
                fileExists,
                isRegistered));
        }

        return results;
    }

    /// <summary>
    /// Whether SkillDial may write this client's MCP configuration. Claude is checked against real install evidence
    /// (the Store package, ~/.claude.json, session history) so a leftover folder never offers a Connect button.
    /// </summary>
    public bool CanConfigure(McpClientConfigTarget target)
    {
        if (target.ConfigFileExists) return true;
        return target.ClientId switch
        {
            "claude-code" => ClaudeEvidence().ClaudeCode,
            "claude-desktop" => ClaudeEvidence().ClaudeDesktop,
            _ => target.ParentDirectoryExists
        };
    }

    /// <summary>A short explanation of how a client was detected, for the Connections screen.</summary>
    public string? DescribeInstall(string clientId) => clientId switch
    {
        "claude-code" or "claude-desktop" => ClaudeEvidence().Description,
        _ => null
    };

    private string LocalAppDataRoot => _hasCustomHome || _appDataRoot != Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        ? Path.Combine(Path.GetDirectoryName(_appDataRoot) ?? _appDataRoot, "Local")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private Watchers.ClaudeInstallEvidence ClaudeEvidence() =>
        new Watchers.ProviderDiscoveryService(_hasCustomHome ? _userHomeRoot : null).DetectClaude();

    public McpClientConfigTarget ConfigureClient(string id, string action)
    {
        if (action is not ("connect" or "repair" or "remove" or "acknowledge"))
        {
            throw new ArgumentException("Choose connect, repair, remove, or acknowledge.");
        }
        var target = DiscoverMcpClientConfigTargets().SingleOrDefault(item => item.ClientId == id)
            ?? throw new KeyNotFoundException("This AI client is unknown.");
        if (action == "acknowledge")
        {
            _restartPending.TryRemove(id, out _);
            return target;
        }
        if (!CanConfigure(target))
        {
            throw new KeyNotFoundException("This AI client was not detected.");
        }
        try
        {
            if (action == "remove")
            {
                if (id == "codex") RemoveSkillDialMcpEntryFromCodexToml(target.ConfigFilePath);
                else RemoveSkillDialMcpEntryFromFile(target.ConfigFilePath);
            }
            else
            {
                var (command, args) = BuildMcpStdioCommandSpec();
                if (id == "codex") InjectSkillDialMcpEntryIntoCodexToml(target.ConfigFilePath, command, args);
                else InjectSkillDialMcpEntryIntoFile(target.ConfigFilePath, command, args);
            }
            return DiscoverMcpClientConfigTargets().Single(item => item.ClientId == id);
        }
        catch (Exception exception) when (IsConfigError(exception))
        {
            return target with { Error = exception.Message };
        }
    }

    public IReadOnlyList<McpClientConfigTarget> InjectMcpConfigIntoAllDetectedClients(
        string? overrideExecutablePath = null,
        bool createIfParentExists = true)
    {
        var (command, args) = BuildMcpStdioCommandSpec(overrideExecutablePath);
        var targets = DiscoverMcpClientConfigTargets();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (string.Equals(target.ClientId, "claude-code", StringComparison.OrdinalIgnoreCase))
            {
                var claudeDir = Path.Combine(_userHomeRoot, ".claude");
                if (!target.ConfigFileExists && !Directory.Exists(claudeDir))
                {
                    continue;
                }
            }
            else if (!target.ConfigFileExists && (!createIfParentExists || !target.ParentDirectoryExists))
            {
                continue;
            }

            try
            {
                if (target.ClientId == "codex")
                {
                    InjectSkillDialMcpEntryIntoCodexToml(target.ConfigFilePath, command, args);
                }
                else
                {
                    InjectSkillDialMcpEntryIntoFile(target.ConfigFilePath, command, args);
                }
            }
            catch (Exception exception) when (IsConfigError(exception))
            {
                errors[target.ClientId] = exception.Message;
            }
        }
        return DiscoverMcpClientConfigTargets().Select(target => target with { Error = errors.GetValueOrDefault(target.ClientId) }).ToArray();
    }

    /// <summary>
    /// 3.0 rename: every client that still registers an earlier SkillHub (or SkillSync) install gets the current
    /// <c>skilldial</c> entry, written in the same atomic edit that removes the old one, so agents never list both.
    /// Clients without an old registration are left alone. Returns the clients that were moved over.
    /// </summary>
    public IReadOnlyList<McpClientConfigTarget> MigrateLegacyMcpRegistrations(string? overrideExecutablePath = null)
    {
        var (command, args) = BuildMcpStdioCommandSpec(overrideExecutablePath);
        var moved = new List<McpClientConfigTarget>();
        foreach (var target in DiscoverMcpClientConfigTargets().Where(target => target.ConfigFileExists))
        {
            try
            {
                var text = ConfigFileEditor.Read(target.ConfigFilePath);
                var isToml = target.ClientId == "codex";
                if (!(isToml ? TomlMcpConfigEditor.HasLegacyRegistration(text) : JsonMcpConfigEditor.HasLegacyRegistration(text))) continue;
                if (isToml) InjectSkillDialMcpEntryIntoCodexToml(target.ConfigFilePath, command, args);
                else InjectSkillDialMcpEntryIntoFile(target.ConfigFilePath, command, args);
                moved.Add(target);
            }
            catch (Exception exception) when (IsConfigError(exception))
            {
                moved.Add(target with { Error = exception.Message });
            }
        }
        return moved;
    }

    /// <param name="onlyForExecutable">Remove only entries whose command is this executable, so uninstalling one copy
    /// leaves the registration of another SkillDial install alone. Null removes every SkillDial entry.</param>
    public IReadOnlyList<McpClientConfigTarget> RemoveMcpConfigFromAllClients(string? onlyForExecutable = null)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in DiscoverMcpClientConfigTargets().Where(target => target.ConfigFileExists))
        {
            try
            {
                if (onlyForExecutable is not null)
                {
                    var text = ConfigFileEditor.Read(target.ConfigFilePath);
                    var command = target.ClientId == "codex" ? TomlMcpConfigEditor.RegisteredCommand(text) : JsonMcpConfigEditor.RegisteredCommand(text);
                    if (command is null || !SamePath(command, onlyForExecutable)) continue;
                }
                if (target.ClientId == "codex")
                {
                    RemoveSkillDialMcpEntryFromCodexToml(target.ConfigFilePath);
                }
                else
                {
                    RemoveSkillDialMcpEntryFromFile(target.ConfigFilePath);
                }
            }
            catch (Exception exception) when (IsConfigError(exception))
            {
                errors[target.ClientId] = exception.Message;
            }
        }
        return DiscoverMcpClientConfigTargets().Select(target => target with { Error = errors.GetValueOrDefault(target.ClientId) }).ToArray();
    }

    public static void InjectSkillDialMcpEntryIntoFile(string configFilePath, string command, IReadOnlyList<string> args) =>
        ConfigFileEditor.Edit(configFilePath, text => JsonMcpConfigEditor.Update(text, command, args));

    public static bool RemoveSkillDialMcpEntryFromFile(string configFilePath) =>
        ConfigFileEditor.Edit(configFilePath, JsonMcpConfigEditor.RemoveRegistration);

    public static bool IsSkillDialPresentInJsonFile(string configFilePath) =>
        IsPresent(configFilePath, JsonMcpConfigEditor.Contains);

    public static void InjectSkillDialMcpEntryIntoCodexToml(string tomlFilePath, string command, IReadOnlyList<string> args) =>
        ConfigFileEditor.Edit(tomlFilePath, text => TomlMcpConfigEditor.Update(text, command, args));

    public static bool RemoveSkillDialMcpEntryFromCodexToml(string tomlFilePath) =>
        ConfigFileEditor.Edit(tomlFilePath, TomlMcpConfigEditor.Remove);

    public static bool IsSkillDialPresentInCodexToml(string tomlFilePath) =>
        IsPresent(tomlFilePath, TomlMcpConfigEditor.Contains);

    private static bool IsPresent(string path, Func<string, bool> probe)
    {
        try
        {
            return probe(ConfigFileEditor.Read(path));
        }
        catch (Exception exception) when (IsConfigError(exception))
        {
            return false;
        }
    }

    private static bool SamePath(string command, string executable)
    {
        try
        {
            return Path.IsPathFullyQualified(command) &&
                string.Equals(Path.GetFullPath(command), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsConfigError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException;
}
