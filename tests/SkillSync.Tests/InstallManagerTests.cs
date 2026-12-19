using System.Text.Json.Nodes;
using SkillSync.Daemon.Core.Engine;
using Xunit;

namespace SkillSync.Tests;

public sealed class InstallManagerTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string _tempAppData;

    public InstallManagerTests()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"skilldial-install-tests-{Guid.NewGuid():N}");
        _tempHome = Path.Combine(baseDir, "home");
        _tempAppData = Path.Combine(baseDir, "appdata");

        Directory.CreateDirectory(_tempHome);
        Directory.CreateDirectory(_tempAppData);
    }

    [Fact]
    public void InjectMcpConfig_PreservesExistingServersAndRootSettings_AcrossAllProvidersIncludingCodexToml()
    {
        // 1. Seed existing provider config files with pre-existing MCP servers, legacy "skillsync", & custom user settings
        var claudeDesktopDir = OperatingSystem.IsWindows()
            ? Path.Combine(_tempAppData, "Claude")
            : (OperatingSystem.IsMacOS()
                ? Path.Combine(_tempHome, "Library", "Application Support", "Claude")
                : Path.Combine(_tempHome, ".config", "Claude"));
        Directory.CreateDirectory(claudeDesktopDir);
        var claudeDesktopPath = Path.Combine(claudeDesktopDir, "claude_desktop_config.json");
        File.WriteAllText(claudeDesktopPath, """
        {
          "globalShortcut": "Ctrl+Space",
          "mcpServers": {
            "filesystem": {
              "command": "npx",
              "args": ["-y", "@modelcontextprotocol/server-filesystem", "/tmp"]
            },
            "skillsync": {
              "command": "old-skillsync",
              "args": ["mcp-stdio"]
            }
          }
        }
        """);

        // Claude Code (~/.claude.json)
        var claudeCodePath = Path.Combine(_tempHome, ".claude.json");
        File.WriteAllText(claudeCodePath, """
        {
          "numStartups": 42,
          "theme": "dark",
          "mcpServers": {
            "github": {
              "command": "github-mcp-server",
              "args": ["stdio"]
            }
          }
        }
        """);

        // Gemini CLI (~/.gemini/settings.json)
        var geminiDir = Path.Combine(_tempHome, ".gemini");
        Directory.CreateDirectory(geminiDir);
        var geminiSettingsPath = Path.Combine(geminiDir, "settings.json");
        File.WriteAllText(geminiSettingsPath, """
        {
          "selectedAuthType": "oauth-personal",
          "mcpServers": {
            "postgres": {
              "command": "pg-mcp",
              "args": []
            }
          }
        }
        """);

        // Antigravity (~/.gemini/antigravity/mcp_config.json)
        var antigravityDir = Path.Combine(_tempHome, ".gemini", "antigravity");
        Directory.CreateDirectory(antigravityDir);
        var antigravityPath = Path.Combine(antigravityDir, "mcp_config.json");
        File.WriteAllText(antigravityPath, """
        {
          "mcpServers": {
            "google-calendar": {
              "command": "gcal-mcp",
              "args": []
            }
          }
        }
        """);

        // Cursor (~/.cursor/mcp.json) - parent directory exists, file does not exist yet
        var cursorDir = Path.Combine(_tempHome, ".cursor");
        Directory.CreateDirectory(cursorDir);
        var cursorMcpPath = Path.Combine(cursorDir, "mcp.json");

        // OpenAI Codex (~/.codex/config.toml)
        var codexDir = Path.Combine(_tempHome, ".codex");
        Directory.CreateDirectory(codexDir);
        var codexTomlPath = Path.Combine(codexDir, "config.toml");
        File.WriteAllText(codexTomlPath, """
        model = "gpt-6.1-sol"

        [desktop]
        sansFontSize = 14

        [mcp_servers.node_repl]
        command = "node_repl.exe"
        args = []
        """);

        var manager = new InstallManager(_tempHome, _tempAppData);
        var fakeExe = Path.Combine(_tempHome, ".skilldial", "bin", OperatingSystem.IsWindows() ? "SkillDial.exe" : "SkillDial");

        // 2. Inject across all 6 detected clients
        var results = manager.InjectMcpConfigIntoAllDetectedClients(fakeExe);

        Assert.Equal(6, results.Count(r => r.IsSkillDialRegistered));

        // Verify Claude Desktop preserved 'globalShortcut' and 'filesystem' server, removed legacy 'skillsync', and added 'skilldial'
        var cdRoot = JsonNode.Parse(File.ReadAllText(claudeDesktopPath))!.AsObject();
        Assert.Equal("Ctrl+Space", cdRoot["globalShortcut"]!.GetValue<string>());
        Assert.NotNull(cdRoot["mcpServers"]!["filesystem"]);
        Assert.Null(cdRoot["mcpServers"]!["skillsync"]);
        Assert.Equal(fakeExe, cdRoot["mcpServers"]!["skilldial"]!["command"]!.GetValue<string>());
        Assert.Equal("mcp-stdio", cdRoot["mcpServers"]!["skilldial"]!["args"]![0]!.GetValue<string>());

        // Verify Claude Code preserved 'numStartups', 'theme', and 'github' server
        var ccRoot = JsonNode.Parse(File.ReadAllText(claudeCodePath))!.AsObject();
        Assert.Equal(42, ccRoot["numStartups"]!.GetValue<int>());
        Assert.Equal("dark", ccRoot["theme"]!.GetValue<string>());
        Assert.NotNull(ccRoot["mcpServers"]!["github"]);
        Assert.NotNull(ccRoot["mcpServers"]!["skilldial"]);

        // Verify Gemini CLI preserved 'selectedAuthType' and 'postgres' server
        var gemRoot = JsonNode.Parse(File.ReadAllText(geminiSettingsPath))!.AsObject();
        Assert.Equal("oauth-personal", gemRoot["selectedAuthType"]!.GetValue<string>());
        Assert.NotNull(gemRoot["mcpServers"]!["postgres"]);
        Assert.NotNull(gemRoot["mcpServers"]!["skilldial"]);

        // Verify Antigravity preserved 'google-calendar'
        var agRoot = JsonNode.Parse(File.ReadAllText(antigravityPath))!.AsObject();
        Assert.NotNull(agRoot["mcpServers"]!["google-calendar"]);
        Assert.NotNull(agRoot["mcpServers"]!["skilldial"]);

        // Verify Cursor mcp.json was created cleanly
        Assert.True(File.Exists(cursorMcpPath));
        var curRoot = JsonNode.Parse(File.ReadAllText(cursorMcpPath))!.AsObject();
        Assert.NotNull(curRoot["mcpServers"]!["skilldial"]);

        // Verify Codex config.toml preserved existing settings and added [mcp_servers.skilldial]
        var codexToml = File.ReadAllText(codexTomlPath);
        Assert.Contains("[mcp_servers.node_repl]", codexToml);
        Assert.Contains("[mcp_servers.skilldial]", codexToml);

        // 3. Now test Uninstall removal: must remove 'skilldial' while preserving all other MCP servers & settings
        var afterRemoval = manager.RemoveMcpConfigFromAllClients();
        Assert.Equal(0, afterRemoval.Count(r => r.IsSkillDialRegistered));

        var cdAfter = JsonNode.Parse(File.ReadAllText(claudeDesktopPath))!.AsObject();
        Assert.Equal("Ctrl+Space", cdAfter["globalShortcut"]!.GetValue<string>());
        Assert.NotNull(cdAfter["mcpServers"]!["filesystem"]);
        Assert.Null(cdAfter["mcpServers"]!["skilldial"]);

        var codexTomlAfter = File.ReadAllText(codexTomlPath);
        Assert.Contains("[mcp_servers.node_repl]", codexTomlAfter);
        Assert.DoesNotContain("[mcp_servers.skilldial]", codexTomlAfter);
    }

    [Fact]
    public void RepointShortcutIcons_UpdatesOnlySkillDialShortcutsForThisExecutable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var app = Path.Combine(_tempHome, "app");
        var other = Path.Combine(_tempHome, "other");
        var desktop = Path.Combine(_tempHome, "desktop");
        var programs = Path.Combine(_tempHome, "programs");
        foreach (var directory in new[] { app, other, desktop, programs }) Directory.CreateDirectory(directory);
        var exe = Path.Combine(app, "SkillDial.exe");
        File.WriteAllBytes(exe, []);
        File.WriteAllBytes(Path.Combine(app, "skilldial.ico"), []);
        File.WriteAllBytes(Path.Combine(other, "SkillDial.exe"), []);

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        void Shortcut(string directory, string target, string icon)
        {
            dynamic shortcut = shell.CreateShortcut(Path.Combine(directory, "SkillDial.lnk"));
            shortcut.TargetPath = target;
            shortcut.IconLocation = icon;
            shortcut.Save();
        }
        string Icon(string directory) => shell.CreateShortcut(Path.Combine(directory, "SkillDial.lnk")).IconLocation;

        // A legacy shortcut naming the removed icon, and a shortcut to a different SkillDial copy that must stay as it is.
        Shortcut(desktop, exe, Path.Combine(app, "skillhub-v2.ico") + ",0");
        Shortcut(programs, Path.Combine(other, "SkillDial.exe"), Path.Combine(other, "skillhub-v2.ico") + ",0");

        Assert.Equal(1, InstallManager.RepointShortcutIcons(exe, [desktop, programs, Path.Combine(_tempHome, "missing")]));
        Assert.Equal(Path.Combine(app, "skilldial.ico") + ",0", Icon(desktop), ignoreCase: true);
        Assert.Equal(Path.Combine(other, "skillhub-v2.ico") + ",0", Icon(programs), ignoreCase: true);
        Assert.Equal(0, InstallManager.RepointShortcutIcons(exe, [desktop]));
    }

    [Fact]
    public void RemoveMcpConfig_ForOneExecutable_KeepsEntriesOfAnotherCopyAndOtherServers()
    {
        var thisCopy = Path.Combine(_tempHome, "Install A", "SkillDial.exe");
        var otherCopy = Path.Combine(_tempHome, "Install B", "SkillDial.exe");
        var claudeCode = Path.Combine(_tempHome, ".claude.json");
        var gemini = Path.Combine(_tempHome, ".gemini", "settings.json");
        var codex = Path.Combine(_tempHome, ".codex", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(gemini)!);
        Directory.CreateDirectory(Path.GetDirectoryName(codex)!);
        File.WriteAllText(claudeCode, """{ "theme": "dark", "mcpServers": { "github": { "command": "gh" } } }""");
        File.WriteAllText(gemini, "{}");
        File.WriteAllText(codex, "[mcp_servers.node_repl]\ncommand = \"node\"\n");
        InstallManager.InjectSkillDialMcpEntryIntoFile(claudeCode, thisCopy, ["mcp-stdio"]);
        InstallManager.InjectSkillDialMcpEntryIntoCodexToml(codex, thisCopy, ["mcp-stdio"]);
        InstallManager.InjectSkillDialMcpEntryIntoFile(gemini, otherCopy, ["mcp-stdio"]);
        Assert.Equal(thisCopy, TomlCommand(codex));

        var manager = new InstallManager(_tempHome, _tempAppData);
        var after = manager.RemoveMcpConfigFromAllClients(thisCopy.ToUpperInvariant());

        Assert.All(after, target => Assert.Null(target.Error));
        var claudeRoot = JsonNode.Parse(File.ReadAllText(claudeCode))!.AsObject();
        Assert.Null(claudeRoot["mcpServers"]!["skilldial"]);
        Assert.NotNull(claudeRoot["mcpServers"]!["github"]);
        Assert.Equal("dark", claudeRoot["theme"]!.GetValue<string>());
        Assert.DoesNotContain("[mcp_servers.skilldial]", File.ReadAllText(codex));
        Assert.Contains("[mcp_servers.node_repl]", File.ReadAllText(codex));
        Assert.Equal(otherCopy, JsonNode.Parse(File.ReadAllText(gemini))!["mcpServers"]!["skilldial"]!["command"]!.GetValue<string>());

        static string? TomlCommand(string path) => TomlMcpConfigEditor.RegisteredCommand(File.ReadAllText(path));
    }

    [Fact]
    public void LaunchesExecutable_MatchesOnlyTheQuotedPathOfThisCopy()
    {
        var exe = Path.Combine(_tempHome, "SkillDial", "SkillDial.exe");
        Assert.True(InstallManager.LaunchesExecutable($"\"{exe.ToUpperInvariant()}\" --background --port 45880", exe));
        Assert.False(InstallManager.LaunchesExecutable($"\"{exe}.old\" --background", exe));
        Assert.False(InstallManager.LaunchesExecutable($"\"{Path.Combine(_tempHome, "Other", "SkillDial.exe")}\" --background", exe));
    }

    [Fact]
    public void GenerateStartupConfigs_ProducesValidMacPlistAndLinuxSystemdUnit()
    {
        var manager = new InstallManager(_tempHome, _tempAppData);
        var plist = manager.GenerateMacLaunchAgentPlistContent("/Users/dev/.skilldial/bin/SkillDial", 45880);
        Assert.Contains("<string>com.skilldial.daemon</string>", plist);
        Assert.Contains("<string>--background</string>", plist);

        var systemdUnit = InstallManager.GenerateLinuxSystemdUnitContent("/home/dev/.skilldial/bin/SkillDial", 45880);
        Assert.Contains("ExecStart=\"/home/dev/.skilldial/bin/SkillDial\" daemon --background --port 45880", systemdUnit);
        Assert.Contains("WantedBy=default.target", systemdUnit);
    }


    [Fact]
    public void RepairCodexToml_PreservesFollowingTablesCommentsOverridesAndExactBackup()
    {
        var config = Path.Combine(_tempHome, "config.toml");
        var preamble = "# leading comment\r\n";
        var section = "[ mcp_servers . 'skilldial' ] # preserve header\r\n" +
            "command = 'old.exe' # preserve command comment\r\n" +
            "args = [\r\n  'mcp-stdio',\r\n] # preserve args comment\r\n" +
            "startup_timeout_sec = 40 # preserve override\r\n";
        var following = "\r\n[mcp_servers.skilldial.env]\r\nRUNTIME = 'custom'\r\n\r\n" +
            "[unrelated]\r\ntext = \"\"\"\r\n[mcp_servers.skilldial]\r\nthis is literal text\r\n\"\"\"\r\n" +
            "setting = 42\r\n";
        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        File.WriteAllText(config, preamble + section + following, utf8);
        var original = File.ReadAllBytes(config);
        const string command = "C:\\Test Folder\\O'Brien\\SkillDial.exe";

        InstallManager.InjectSkillDialMcpEntryIntoCodexToml(config, command, new[] { "mcp-stdio" });

        var edited = File.ReadAllText(config);
        Assert.StartsWith(preamble, edited);
        Assert.EndsWith(following, edited);
        Assert.Contains("command = \"C:\\\\Test Folder\\\\O'Brien\\\\SkillDial.exe\" # preserve command comment", edited);
        Assert.Contains("args = [\"mcp-stdio\"] # preserve args comment", edited);
        Assert.Contains("startup_timeout_sec = 40 # preserve override\r\n", edited);
        Assert.Equal(original, File.ReadAllBytes(config + ".bak"));
        Assert.True(InstallManager.IsSkillDialPresentInCodexToml(config));

        InstallManager.InjectSkillDialMcpEntryIntoCodexToml(config, command, new[] { "mcp-stdio" });
        Assert.Equal(original, File.ReadAllBytes(config + ".bak"));
    }

    [Fact]
    public void RepairJson_PreservesCommentsUserFieldsAndExactBackup()
    {
        var config = Path.Combine(_tempHome, "client.json");
        var original = "{\r\n  // This comment stays.\r\n  \"mcpServers\": { \"skilldial\": { \"command\": \"old\", " +
            "\"args\": [\"mcp-stdio\"], \"env\": {\"KEY\": \"preserved\"} }, \"custom\": { \"command\": \"untouched\" } },\r\n" +
            "  \"theme\": \"dark\"\r\n}";
        File.WriteAllText(config, original);

        InstallManager.InjectSkillDialMcpEntryIntoFile(config, "new", new[] { "mcp-stdio" });

        Assert.Equal(original.Replace("\"command\": \"old\"", "\"command\": \"new\""), File.ReadAllText(config));
        Assert.Equal(original, File.ReadAllText(config + ".bak"));
    }

    [Theory]
    [InlineData("{ \"mcpServers\": [] }")]
    [InlineData("{ \"mcpServers\": { \"skilldial\": null } }")]
    [InlineData("{ \"mcpServers\": ")]
    public void RepairJson_InvalidConfigRemainsByteIdentical(string original)
    {
        var config = Path.Combine(_tempHome, "client.json");
        File.WriteAllText(config, original);
        Assert.ThrowsAny<Exception>(() => InstallManager.InjectSkillDialMcpEntryIntoFile(config, "new", new[] { "mcp-stdio" }));
        Assert.Equal(original, File.ReadAllText(config));
        Assert.False(File.Exists(config + ".bak"));
    }

    [Fact]
    public void RepairCodexToml_RefusesAmbiguousInlineRegistrationWithoutWriting()
    {
        var config = Path.Combine(_tempHome, "config.toml");
        const string original = "[mcp_servers]\nskilldial = { command = \"existing\", args = [] }\n";
        File.WriteAllText(config, original);
        Assert.Throws<InvalidDataException>(() => InstallManager.InjectSkillDialMcpEntryIntoCodexToml(config, "new", new[] { "mcp-stdio" }));
        Assert.Equal(original, File.ReadAllText(config));
        Assert.False(File.Exists(config + ".bak"));
    }

    public void Dispose()
    {
        try
        {
            var parent = Path.GetDirectoryName(_tempHome);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }
        catch
        {
        }
    }
}
