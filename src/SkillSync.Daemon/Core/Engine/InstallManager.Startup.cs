using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>Sign-in startup registration, shortcuts and daemon processes on Windows, macOS and Linux.</summary>
public sealed partial class InstallManager
{
    public (bool Success, string Method, string Details) RegisterOsAutoStart(string? overrideExecutablePath = null, int port = 45880)
    {
        var exePath = ResolveExecutablePath(overrideExecutablePath);
        if (_hasCustomHome && OperatingSystem.IsWindows())
        {
            return (false, "Windows Registry", "Auto-start was skipped for the custom home.");
        }

        if (OperatingSystem.IsWindows())
        {
            return RegisterWindowsAutoStart(exePath, port);
        }

        if (OperatingSystem.IsMacOS())
        {
            return RegisterMacLaunchAgent(exePath, port);
        }

        return RegisterLinuxSystemdService(exePath, port);
    }

    public (bool Success, string Details) UnregisterOsAutoStart()
    {
        if (_hasCustomHome && OperatingSystem.IsWindows())
        {
            return (false, "Auto-start was skipped for the custom home.");
        }
        if (OperatingSystem.IsWindows())
        {
            return UnregisterWindowsAutoStart();
        }

        if (OperatingSystem.IsMacOS())
        {
            return UnregisterMacLaunchAgent();
        }

        return UnregisterLinuxSystemdService();
    }

    /// <summary>
    /// Removes the Windows sign-in entry only when it launches <paramref name="executable"/>, so uninstalling one copy
    /// (or a smoke-test copy) never removes the entry of another SkillDial install. The path check makes this safe with a
    /// custom home too, which the unscoped overload skips.
    /// </summary>
    public (bool Success, string Details) UnregisterOsAutoStart(string executable)
    {
        if (!OperatingSystem.IsWindows()) return UnregisterOsAutoStart();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryPath, writable: true);
            var removed = new List<string>();
            foreach (var name in LegacyWindowsRunValueNames.Prepend(WindowsRunValueName))
            {
                if (key?.GetValue(name) is string command && LaunchesExecutable(command, executable))
                {
                    key.DeleteValue(name, throwOnMissingValue: false);
                    removed.Add(name);
                }
            }
            return (true, removed.Count == 0 ? "No sign-in entry launches this copy." : $"Removed '{string.Join("', '", removed)}' from HKCU\\{WindowsRunRegistryPath}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 3.0 rename: when the sign-in list still starts SkillHub (or SkillSync), SkillDial takes over the entry, so the
    /// choice to start at sign-in carries over and the old entry is removed. Returns whether an entry was moved.
    /// </summary>
    public bool MigrateLegacyAutoStart(string? executable = null)
    {
        if (_hasCustomHome || !OperatingSystem.IsWindows()) return false;
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryPath))
            {
                if (key is null || !LegacyWindowsRunValueNames.Any(name => key.GetValue(name) is string)) return false;
            }
            return RegisterOsAutoStart(executable).Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Whether a Run command line starts <paramref name="executable"/> (commands always quote the path).</summary>
    internal static bool LaunchesExecutable(string commandLine, string executable) =>
        commandLine.Contains('"' + Path.GetFullPath(executable) + '"', StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    public static void CreateWindowsShortcuts(string targetExecutablePath)
    {
        try
        {
            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var startMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);

            var shortcutPaths = new List<string>();
            if (!string.IsNullOrEmpty(desktopDir) && Directory.Exists(desktopDir))
            {
                shortcutPaths.Add(Path.Combine(desktopDir, "SkillDial.lnk"));
            }

            if (!string.IsNullOrEmpty(startMenuDir) && Directory.Exists(startMenuDir))
            {
                shortcutPaths.Add(Path.Combine(startMenuDir, "SkillDial.lnk"));
            }

            // Remove shortcuts of earlier product names (SkillSync, SkillHub).
            foreach (var dir in new[] { desktopDir, startMenuDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                foreach (var oldName in new[] { "SkillSync.lnk", "SkillHub.lnk" })
                {
                    var oldLnk = Path.Combine(dir, oldName);
                    if (File.Exists(oldLnk))
                    {
                        try { File.Delete(oldLnk); } catch { }
                    }
                }
            }

            var workDir = Path.GetDirectoryName(targetExecutablePath) ?? "";
            foreach (var staleIcon in new[] { "skillhub.ico", "skillhub-v2.ico", "skillhub-v3.ico" })
            {
                try { File.Delete(Path.Combine(workDir, staleIcon)); } catch { }
            }

            var iconPath = Path.Combine(workDir, "skilldial.ico" /* SkillDialBrand.IconFileName (Desktop is not part of SkillDial.Core) */);
            var iconLocation = File.Exists(iconPath) ? $"{iconPath},0" : $"{targetExecutablePath},0";

            foreach (var lnkPath in shortcutPaths)
            {
                if (File.Exists(lnkPath))
                {
                    try { File.Delete(lnkPath); } catch { }
                }

                CreateShortcutViaWScript(lnkPath, targetExecutablePath, workDir, iconLocation);
            }

            FlushWindowsIconCache();
        }
        catch
        {
        }
    }

    [SupportedOSPlatform("windows")]
    public static void FlushWindowsIconCache()
    {
        try
        {
            // Notify Windows Shell that file/shortcut associations & icons changed (SHCNE_ASSOCCHANGED = 0x08000000)
            SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Points existing SkillDial.lnk shortcuts in <paramref name="directories"/> that launch <paramref name="executablePath"/>
    /// at the icon file shipped next to it. Shortcuts made by older builds (or by <c>SkillDial.exe install</c>) keep the path
    /// of an icon the installer has since removed, which Windows would show as a blank icon. Nothing is created or deleted.
    /// Returns how many shortcuts were updated.
    /// </summary>
    /// <summary>
    /// 3.0 rename: removes <c>SkillHub.lnk</c> shortcuts from the desktop and the Start menu folder (made by
    /// <c>SkillHub.exe install</c>; Setup's own Start menu entry is removed by the old uninstaller). A desktop shortcut is
    /// replaced by <c>SkillDial.lnk</c>, so the icon the user placed there keeps working. Returns how many were replaced.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static int ReplacePreRenameShortcuts(string executablePath, string desktopDirectory, string programsDirectory)
    {
        var replaced = 0;
        foreach (var directory in new[] { desktopDirectory, programsDirectory })
        {
            if (string.IsNullOrEmpty(directory)) continue;
            var old = Path.Combine(directory, "SkillHub.lnk");
            if (!File.Exists(old)) continue;
            try
            {
                File.Delete(old);
                replaced++;
                var current = Path.Combine(directory, "SkillDial.lnk");
                if (directory == desktopDirectory && !File.Exists(current))
                {
                    var workDir = Path.GetDirectoryName(executablePath) ?? "";
                    var icon = Path.Combine(workDir, "skilldial.ico");
                    CreateShortcutViaWScript(current, executablePath, workDir, File.Exists(icon) ? $"{icon},0" : $"{executablePath},0");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (replaced > 0) FlushWindowsIconCache();
        return replaced;
    }

    [SupportedOSPlatform("windows")]
    public static int RepointShortcutIcons(string executablePath, IEnumerable<string> directories)
    {
        var updated = 0;
        try
        {
            var workDir = Path.GetDirectoryName(executablePath) ?? "";
            var iconPath = Path.Combine(workDir, "skilldial.ico" /* SkillDialBrand.IconFileName (Desktop is not part of SkillDial.Core) */);
            var iconLocation = File.Exists(iconPath) ? $"{iconPath},0" : $"{executablePath},0";
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return 0;
            dynamic shell = Activator.CreateInstance(shellType)!;
            foreach (var directory in directories)
            {
                var lnkPath = string.IsNullOrEmpty(directory) ? "" : Path.Combine(directory, "SkillDial.lnk");
                if (!File.Exists(lnkPath)) continue;
                try
                {
                    dynamic shortcut = shell.CreateShortcut(lnkPath);
                    string target = shortcut.TargetPath;
                    string current = shortcut.IconLocation;
                    if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(current, iconLocation, StringComparison.OrdinalIgnoreCase)) continue;
                    shortcut.IconLocation = iconLocation;
                    shortcut.Save();
                    updated++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        if (updated > 0) FlushWindowsIconCache();
        return updated;
    }

    [SupportedOSPlatform("windows")]
    public static void RemoveWindowsShortcuts()
    {
        try
        {
            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var startMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);

            foreach (var dir in new[] { desktopDir, startMenuDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                foreach (var name in new[] { "SkillDial.lnk", "SkillSync.lnk" })
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p))
                    {
                        try { File.Delete(p); } catch { }
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static void CreateShortcutViaWScript(string shortcutPath, string targetPath, string workingDirectory, string iconLocation)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDirectory;
            shortcut.Description = "SkillDial — AI Agent Skills Manager";
            shortcut.IconLocation = iconLocation;
            shortcut.Save();
        }
        catch
        {
        }
    }

    public bool IsRegistered => CheckAutoStartRegistration().IsRegistered;

    public InstallStatusReport GetStatusReport(string? overrideExecutablePath = null)
    {
        var exePath = ResolveExecutablePath(overrideExecutablePath);
        var (isReg, method, target) = CheckAutoStartRegistration();
        var clients = DiscoverMcpClientConfigTargets();

        return new InstallStatusReport(
            isReg,
            method,
            target,
            exePath,
            clients);
    }

    public static bool SpawnDetachedBackgroundDaemon(string? overrideExecutablePath = null, int port = 45880, bool showWindow = false, string? home = null)
    {
        try
        {
            var processPath = overrideExecutablePath ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return false;
            }

            var modeFlag = showWindow ? "" : "--background ";
            var args = $"daemon {modeFlag}--port {port}";
            if (processPath.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) ||
                processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                var entryAssembly = Path.Combine(AppContext.BaseDirectory, "SkillDial.dll");
                if (File.Exists(entryAssembly))
                {
                    args = $"\"{entryAssembly}\" daemon {modeFlag}--port {port}";
                }
            }
            else if (processPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                args = $"\"{processPath}\" daemon {modeFlag}--port {port}";
                processPath = "dotnet";
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            if (!string.IsNullOrWhiteSpace(home))
                startInfo.Arguments += $" --home \"{Path.GetFullPath(home)}\"";
            using var proc = Process.Start(startInfo);
            return proc is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <param name="onlyInDirectory">Stop only processes started from this folder (one install), and wait until they
    /// have exited so their files can be deleted. Null stops every SkillDial process.</param>
    public static int StopRunningDaemonProcesses(string? onlyInDirectory = null) =>
        StopProcesses(onlyInDirectory, ["SkillDial", "SkillHub", "skillsync"]);

    /// <summary>Stops a running SkillHub (the product before the 3.0 rename) so its library can be copied safely.
    /// SkillDial processes are left alone.</summary>
    public static int StopPreRenameProcesses() => StopProcesses(null, ["SkillHub", "skillsync"]);

    private static int StopProcesses(string? onlyInDirectory, string[] names)
    {
        var currentPid = Environment.ProcessId;
        var stoppedCount = 0;
        var folder = onlyInDirectory is null ? null : Path.GetFullPath(onlyInDirectory).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

        foreach (var procName in names)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        if (proc.Id == currentPid)
                        {
                            continue;
                        }

                        try
                        {
                            if (folder is not null)
                            {
                                var file = proc.MainModule?.FileName;
                                if (file is null || !Path.GetFullPath(file).StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
                            }
                            proc.Kill(entireProcessTree: true);
                            if (folder is not null) proc.WaitForExit(10_000);
                            stoppedCount++;
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return stoppedCount;
    }

    public string GenerateMacLaunchAgentPlistContent(string executablePath, int port = 45880)
    {
        var isDll = executablePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var programArgsXml = isDll
            ? $"""
                  <string>dotnet</string>
                  <string>{SecurityElementEscape(executablePath)}</string>
                  <string>daemon</string>
                  <string>--background</string>
                  <string>--port</string>
                  <string>{port}</string>
              """
            : $"""
                  <string>{SecurityElementEscape(executablePath)}</string>
                  <string>daemon</string>
                  <string>--background</string>
                  <string>--port</string>
                  <string>{port}</string>
              """;

        var logDir = Path.Combine(_userHomeRoot, ".skilldial", "logs");
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key>
              <string>com.skilldial.daemon</string>
              <key>ProgramArguments</key>
              <array>
            {programArgsXml}
              </array>
              <key>RunAtLoad</key>
              <true/>
              <key>KeepAlive</key>
              <true/>
              <key>StandardOutPath</key>
              <string>{SecurityElementEscape(Path.Combine(logDir, "daemon.out.log"))}</string>
              <key>StandardErrorPath</key>
              <string>{SecurityElementEscape(Path.Combine(logDir, "daemon.err.log"))}</string>
            </dict>
            </plist>
            """;
    }

    public static string GenerateLinuxSystemdUnitContent(string executablePath, int port = 45880)
    {
        var execStart = executablePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? $"/usr/bin/env dotnet \"{executablePath}\" daemon --background --port {port}"
            : $"\"{executablePath}\" daemon --background --port {port}";

        return $"""
            [Unit]
            Description=SkillDial AI Skill Manager and Local MCP Server
            After=network.target

            [Service]
            Type=simple
            ExecStart={execStart}
            Restart=always
            RestartSec=3

            [Install]
            WantedBy=default.target
            """;
    }

    [SupportedOSPlatform("windows")]
    private (bool Success, string Method, string Details) RegisterWindowsAutoStart(string exePath, int port)
    {
        try
        {
            var commandLine = BuildDaemonLaunchCommandLine(exePath, port);
            using var key = Registry.CurrentUser.CreateSubKey(WindowsRunRegistryPath, writable: true);
            foreach (var legacy in LegacyWindowsRunValueNames) key.DeleteValue(legacy, throwOnMissingValue: false);
            key.SetValue(WindowsRunValueName, commandLine, RegistryValueKind.String);
            return (true, "Windows Registry (HKCU\\...\\Run)", commandLine);
        }
        catch (Exception ex)
        {
            return (false, "Windows Registry", ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static (bool Success, string Details) UnregisterWindowsAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryPath, writable: true);
            key?.DeleteValue(WindowsRunValueName, throwOnMissingValue: false);
            foreach (var legacy in LegacyWindowsRunValueNames) key?.DeleteValue(legacy, throwOnMissingValue: false);
            return (true, $"Removed '{WindowsRunValueName}' from HKCU\\{WindowsRunRegistryPath}.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private (bool Success, string Method, string Details) RegisterMacLaunchAgent(string exePath, int port)
    {
        try
        {
            var launchAgentsDir = Path.Combine(_userHomeRoot, "Library", "LaunchAgents");
            var logDir = Path.Combine(_userHomeRoot, ".skilldial", "logs");
            Directory.CreateDirectory(launchAgentsDir);
            Directory.CreateDirectory(logDir);

            var plistPath = Path.Combine(launchAgentsDir, MacLaunchAgentFileName);
            var content = GenerateMacLaunchAgentPlistContent(exePath, port);
            File.WriteAllText(plistPath, content, new UTF8Encoding(false));

            TryRunProcess("launchctl", $"unload \"{plistPath}\"");
            TryRunProcess("launchctl", $"load -w \"{plistPath}\"");

            return (true, "macOS LaunchAgent", plistPath);
        }
        catch (Exception ex)
        {
            return (false, "macOS LaunchAgent", ex.Message);
        }
    }

    private (bool Success, string Details) UnregisterMacLaunchAgent()
    {
        try
        {
            var plistPath = Path.Combine(_userHomeRoot, "Library", "LaunchAgents", MacLaunchAgentFileName);
            if (File.Exists(plistPath))
            {
                TryRunProcess("launchctl", $"unload \"{plistPath}\"");
                File.Delete(plistPath);
            }

            return (true, $"Removed {plistPath}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private (bool Success, string Method, string Details) RegisterLinuxSystemdService(string exePath, int port)
    {
        try
        {
            var systemdDir = Path.Combine(_userHomeRoot, ".config", "systemd", "user");
            Directory.CreateDirectory(systemdDir);

            var unitPath = Path.Combine(systemdDir, LinuxSystemdServiceName);
            var content = GenerateLinuxSystemdUnitContent(exePath, port);
            File.WriteAllText(unitPath, content, new UTF8Encoding(false));

            TryRunProcess("systemctl", "--user daemon-reload");
            TryRunProcess("systemctl", $"--user enable --now {LinuxSystemdServiceName}");

            return (true, "Linux systemd user service", unitPath);
        }
        catch (Exception ex)
        {
            return (false, "Linux systemd user service", ex.Message);
        }
    }

    private (bool Success, string Details) UnregisterLinuxSystemdService()
    {
        try
        {
            var unitPath = Path.Combine(_userHomeRoot, ".config", "systemd", "user", LinuxSystemdServiceName);
            TryRunProcess("systemctl", $"--user disable --now {LinuxSystemdServiceName}");
            if (File.Exists(unitPath))
            {
                File.Delete(unitPath);
            }

            TryRunProcess("systemctl", "--user daemon-reload");
            return (true, $"Removed {unitPath}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private (bool IsRegistered, string Method, string Target) CheckAutoStartRegistration()
    {
        if (_hasCustomHome && OperatingSystem.IsWindows())
        {
            return (false, "Windows Registry", "Not checked for the custom home");
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(WindowsRunRegistryPath, writable: false);
                var val = key?.GetValue(WindowsRunValueName) as string;
                return (!string.IsNullOrWhiteSpace(val), "Windows Registry (HKCU\\...\\Run)", val ?? "Not registered");
            }
            catch
            {
                return (false, "Windows Registry", "Not registered");
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            var plistPath = Path.Combine(_userHomeRoot, "Library", "LaunchAgents", MacLaunchAgentFileName);
            return (File.Exists(plistPath), "macOS LaunchAgent", plistPath);
        }

        var unitPath = Path.Combine(_userHomeRoot, ".config", "systemd", "user", LinuxSystemdServiceName);
        return (File.Exists(unitPath), "Linux systemd user service", unitPath);
    }

    private static void TryRunProcess(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(3000);
        }
        catch
        {
        }
    }

    private static string SecurityElementEscape(string input)
    {
        return input
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }
}
