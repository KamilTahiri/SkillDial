using System.IO.Pipes;
using System.Text;
using System.Windows.Forms;
using SkillSync.Daemon.Api;
using SkillSync.Daemon.Core.Engine;
using SkillSync.Daemon.Desktop;
using SkillSync.Daemon.Mcp;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon;

public static class Program
{

    [STAThread]
    public static int Main(string[] args)
    {
        var subcommand = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "app";

        if (subcommand == "generate-ico" && args.Length > 1)
        {
            SkillDialIconRenderer.SaveIconFile(Path.GetFullPath(args[1]));
            return 0;
        }

        // Writes the brand mark everywhere it is checked in: the .ico and the SVG used by the window, README and docs.
        if (subcommand == "generate-brand" && args.Length > 1)
        {
            var repository = Path.GetFullPath(args[1]);
            var daemon = Path.Combine(repository, "src", "SkillSync.Daemon");
            SkillDialIconRenderer.SaveIconFile(Path.Combine(daemon, SkillDialBrand.IconFileName));
            foreach (var svg in new[] { Path.Combine(daemon, "wwwroot", "img", "skilldial-logo.svg"), Path.Combine(repository, "docs", "brand", "skilldial-logo.svg") })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(svg)!);
                File.WriteAllText(svg, SkillDialBrand.Svg());
            }
            return 0;
        }

        if (subcommand == "mcp-stdio")
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            return StdioProxyRunner.RunAsync(args, cts.Token).GetAwaiter().GetResult();
        }

        var port = 45880;
        var explicitPort = false;
        var isBackground = false;
        var launchDesktopAfterInstall = false;
        var noSpawnOnInstall = false;
        string? customHome = null;
        string? binPathOverride = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out var p))
            {
                port = p;
                explicitPort = true;
                i++;
            }
            else if (string.Equals(arg, "--tunnel", StringComparison.OrdinalIgnoreCase))
            {
                InstallManager.AttachParentConsoleIfAvailable();
                Console.Error.WriteLine("Public Quick Tunnel access is disabled.");
                return 2;
            }
            else if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase))
            {
                isBackground = true;
            }
            else if (string.Equals(arg, "--launch-ui", StringComparison.OrdinalIgnoreCase))
            {
                launchDesktopAfterInstall = true;
            }
            else if (string.Equals(arg, "--no-spawn", StringComparison.OrdinalIgnoreCase))
            {
                noSpawnOnInstall = true;
            }
            else if (string.Equals(arg, "--home", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                customHome = args[i + 1];
                i++;
            }
            else if (string.Equals(arg, "--bin-path", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                binPathOverride = args[i + 1];
                i++;
            }
            else if (string.Equals(arg, "--install", StringComparison.OrdinalIgnoreCase))
            {
                subcommand = "install";
            }
            else if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase))
            {
                subcommand = "uninstall";
            }
        }

        if (subcommand == "install")
        {
            InstallManager.AttachParentConsoleIfAvailable();
            return RunInstallCommandAsync(customHome, binPathOverride, port, launchDesktopAfterInstall, noSpawnOnInstall).GetAwaiter().GetResult();
        }

        if (subcommand == "uninstall")
        {
            InstallManager.AttachParentConsoleIfAvailable();
            return args.Any(arg => string.Equals(arg, "--this-install", StringComparison.OrdinalIgnoreCase))
                ? RunSetupUninstallCleanup(customHome)
                : RunUninstallCommand(customHome);
        }

        if (subcommand == "migrate-legacy")
        {
            // Run by SkillDial Setup before it removes an old SkillHub install: copies ~/.skillhub to ~/.skilldial and moves
            // the MCP and sign-in entries over while the old executable still exists. Exits 0 so setup always finishes;
            // the desktop app repeats the same steps (idempotently) on start and refuses to start when the copy failed.
            InstallManager.AttachParentConsoleIfAvailable();
            var migration = MigrateFromSkillHub(customHome);
            Console.WriteLine(migration.Details);
            return 0;
        }

        if (subcommand == "status")
        {
            InstallManager.AttachParentConsoleIfAvailable();
            return RunStatusCommandAsync(customHome, binPathOverride, port).GetAwaiter().GetResult();
        }

        return RunDesktopAndDaemonApp(args, port, isBackground, customHome, explicitPort);
    }

    private static async Task<int> RunInstallCommandAsync(
        string? customHome,
        string? binPathOverride,
        int port,
        bool launchUi,
        bool noSpawn = false)
    {
        Console.WriteLine("=== SkillDial Desktop & MCP Installer ===");

        // Stop any existing running daemon processes so files can be updated cleanly
        InstallManager.StopRunningDaemonProcesses();

        var discovery = new ProviderDiscoveryService(customHome);
        var installManager = new InstallManager(customHome);
        var resolvedExe = installManager.ResolveExecutablePath(binPathOverride);
        var exeDir = Path.GetDirectoryName(resolvedExe);

        // Save custom SkillDial .ico next to the executable for Desktop & Start Menu shortcuts
        if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
        {
            foreach (var oldIco in new[] { "skillhub.ico", "skillhub-v2.ico", "skillhub-v3.ico" })
            {
                try { File.Delete(Path.Combine(exeDir, oldIco)); } catch { }
            }
            SkillDialIconRenderer.SaveIconFile(Path.Combine(exeDir, SkillDialBrand.IconFileName));
        }

        // 1. Seed bootstrap skill & synchronize canonical store (including ~/.codex/skills)
        await using (var engine = new SyncEngine(discovery))
        {
            await BootstrapManager.EnsureBootstrapSkillSeededAsync(engine).ConfigureAwait(false);
            await engine.SynchronizeAllAsync().ConfigureAwait(false);
            var total = engine.ListSkills().Count;
            Console.WriteLine($"[1/5] Canonical store initialized at: {discovery.CanonicalSkillsRoot}");
            Console.WriteLine($"      Synced {total} skill(s) across all detected AI providers.");
        }

        // 2. Create Windows Start Menu & Desktop Shortcuts
        if (OperatingSystem.IsWindows())
        {
            InstallManager.CreateWindowsShortcuts(resolvedExe);
            Console.WriteLine("[2/5] Created 'SkillDial' shortcuts on Desktop and Windows Start Menu.");
        }

        // 3. Register OS Auto-Start on Login
        var (autoOk, method, details) = installManager.RegisterOsAutoStart(resolvedExe, port);
        if (autoOk)
        {
            Console.WriteLine($"[3/5] OS Auto-Start registered via {method}:");
            Console.WriteLine($"      -> {details}");
        }
        else
        {
            Console.WriteLine($"[3/5] Warning: Could not register OS Auto-Start ({method}): {details}");
        }

        // 4. Inject MCP Server configuration into all detected AI clients (including Codex config.toml)
        var clientResults = installManager.InjectMcpConfigIntoAllDetectedClients(resolvedExe);
        var registeredClients = clientResults.Where(c => c.IsSkillDialRegistered).ToList();
        Console.WriteLine($"[4/5] Injected 'skilldial' MCP server into {registeredClients.Count} AI client config(s):");
        foreach (var c in clientResults)
        {
            var badge = c.Error is not null ? "FAILED" : c.IsSkillDialRegistered ? "REGISTERED" : "SKIPPED (not installed)";
            Console.WriteLine($"      - {c.DisplayName,-26} [{badge}] ({c.ConfigFilePath})");
            if (c.Error is not null) Console.Error.WriteLine($"        {c.Error}");
        }

        // 5. Start SkillDial (either showing the Desktop Window or running in the System Tray)
        if (!noSpawn)
        {
            var spawned = InstallManager.SpawnDetachedBackgroundDaemon(resolvedExe, port, showWindow: launchUi, home: customHome);
            Console.WriteLine(spawned
                ? $"[5/5] SkillDial started {(launchUi ? "with Desktop Window & System Tray" : "in System Tray") }."
                : "[5/5] SkillDial ready.");
        }
        else
        {
            Console.WriteLine("[5/5] Configuration complete.");
        }

        if (clientResults.Any(client => client.Error is not null))
        {
            Console.Error.WriteLine("Installation finished with client configuration failures.");
            return 1;
        }
        Console.WriteLine("\nInstallation complete!");
        return 0;
    }

    private static int RunUninstallCommand(string? customHome)
    {
        Console.WriteLine("=== SkillDial Uninstaller ===");
        var installManager = new InstallManager(customHome);

        var (autoOk, autoDetails) = installManager.UnregisterOsAutoStart();
        Console.WriteLine($"[1/4] OS Auto-Start removal: {(autoOk ? "OK" : "Warning")} ({autoDetails})");

        if (OperatingSystem.IsWindows())
        {
            InstallManager.RemoveWindowsShortcuts();
            Console.WriteLine("[2/4] Removed Desktop and Start Menu shortcuts.");
        }

        var clients = installManager.RemoveMcpConfigFromAllClients();
        Console.WriteLine("[3/4] Removed 'skilldial' from AI client MCP configuration files:");
        foreach (var c in clients.Where(x => x.ConfigFileExists))
        {
            Console.WriteLine(c.Error is null ? $"      - Checked: {c.DisplayName} ({c.ConfigFilePath})"
                : $"      - Failed: {c.DisplayName} ({c.ConfigFilePath}) {c.Error}");
        }

        var stopped = InstallManager.StopRunningDaemonProcesses();
        Console.WriteLine($"[4/4] Stopped {stopped} running SkillDial process(es).");
        Console.WriteLine("\nUninstallation complete. (Your canonical skills in ~/.skilldial/skills were preserved.)");
        return 0;
    }

    /// <summary>
    /// <c>uninstall --this-install</c>, run by the setup's uninstaller before it deletes the files: stops the copies of
    /// SkillDial running from this install folder, then removes the sign-in entry and the AI-client MCP entries that
    /// launch this executable. Registrations of any other SkillDial copy, shortcuts and the skill library stay. Always
    /// exits 0 so a cleanup problem never blocks the uninstall.
    /// </summary>
    private static int RunSetupUninstallCleanup(string? customHome)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return 0;
        exe = Path.GetFullPath(exe);
        try
        {
            var stopped = InstallManager.StopRunningDaemonProcesses(Path.GetDirectoryName(exe));
            Console.WriteLine($"Stopped {stopped} running SkillDial process(es) of this install.");
            var installManager = new InstallManager(customHome);
            Console.WriteLine("Sign-in entry: " + installManager.UnregisterOsAutoStart(exe).Details);
            foreach (var client in installManager.RemoveMcpConfigFromAllClients(exe).Where(client => client.ConfigFileExists))
            {
                Console.WriteLine($"MCP {client.DisplayName}: {(client.Error ?? (client.IsSkillDialRegistered ? "kept (another copy)" : "clean"))}");
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Uninstall cleanup failed: " + error.Message);
        }
        return 0;
    }

    private static async Task<int> RunStatusCommandAsync(string? customHome, string? binPathOverride, int port)
    {
        var discovery = new ProviderDiscoveryService(customHome);
        var installManager = new InstallManager(customHome);
        var report = installManager.GetStatusReport(binPathOverride);
        var daemonAlive = await IsDaemonPipeAliveAsync(new LocalDaemonIdentity(customHome)).ConfigureAwait(false);

        Console.WriteLine("=== SkillDial System Status ===");
        Console.WriteLine($"Background Service    : {(daemonAlive ? "ONLINE (skilldial-mcp-v1)" : "OFFLINE")}");
        Console.WriteLine($"Canonical Store       : {discovery.CanonicalSkillsRoot}");
        Console.WriteLine($"OS Auto-Start         : {(report.IsAutoStartRegistered ? "REGISTERED" : "NOT REGISTERED")} ({report.AutoStartMethod})");
        Console.WriteLine($"Auto-Start Target     : {report.AutoStartTarget}");
        Console.WriteLine("\n--- AI Provider Skill Directories ---");
        foreach (var p in discovery.DiscoverProviders())
        {
            Console.WriteLine($"  - {p.DisplayName,-32} [{(p.IsInstalled ? "DETECTED" : "MISSING")}] -> {p.SkillsRootDirectory}");
        }

        Console.WriteLine("\n--- AI Client MCP Configurations ---");
        foreach (var c in report.McpClientConfigs)
        {
            var state = c.IsSkillDialRegistered ? "MCP REGISTERED" : (c.ConfigFileExists ? "NOT REGISTERED" : "FILE NOT PRESENT");
            Console.WriteLine($"  - {c.DisplayName,-32} [{state}] -> {c.ConfigFilePath}");
        }

        return 0;
    }

    private static int RunDesktopAndDaemonApp(
        string[] args,
        int port,
        bool isBackground,
        string? customHome,
        bool explicitPort)
    {
        var identity = new LocalDaemonIdentity(customHome);
        using var mutex = new Mutex(initiallyOwned: true, name: identity.MutexName, out var createdNew);
        if (!createdNew)
        {
            // An instance is already running! If the user launched SkillDial interactively (not --background),
            // signal the running instance to pop up its Desktop window and focus it.
            if (!isBackground)
            {
                TrySignalRunningInstanceToShowWindow(identity);
            }

            return 0;
        }

        // 3.0: SkillHub was renamed to SkillDial. Copy ~/.skillhub to ~/.skilldial (verified) before anything reads the
        // library or decides the first-launch mode, which would otherwise see an empty home and start Inspect-only.
        var migration = MigrateFromSkillHub(customHome);
        if (migration.Failed)
        {
            ReportStartupFailure(migration.Details, isBackground);
            return 1;
        }

        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!File.Exists(Path.Combine(webRoot, "index.html")))
        {
            ReportStartupFailure("SkillDial’s web assets are missing. Restore the complete application bundle.", isBackground);
            return 1;
        }

        // First launch on a PC without a SkillDial library: start Inspect-only, so nothing is written to any AI tool
        // folder until the user chooses Enable sync. A PC that already has a library keeps syncing.
        try { SyncModeFile.DecideOnFirstLaunch(new ProviderDiscoveryService(customHome)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportStartupFailure("SkillDial could not record its sync mode: " + error.Message, isBackground);
            return 1;
        }
        // Shortcuts from older builds may still name a removed icon file; point them at the current one.
        if (OperatingSystem.IsWindows() && customHome is null && Environment.ProcessPath is { } processPath)
        {
            _ = Task.Run(() => InstallManager.RepointShortcutIcons(processPath,
                [Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs)]));
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot
        });
        builder.Logging.ClearProviders();
        if (!explicitPort && System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners().Any(endpoint => endpoint.Port == port))
        {
            port = 0;
        }
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var windowController = new SkillDialWindowController();
        builder.Services.AddSingleton(windowController);
        builder.Services.AddSingleton(_ => new ProviderDiscoveryService(customHome));
        builder.Services.AddSingleton(_ => new InstallManager(customHome));
        builder.Services.AddSingleton<IDesktopStartup>(services => services.GetRequiredService<InstallManager>());
        builder.Services.AddSingleton<SyncEngine>();
        builder.Services.AddSingleton<DesktopPreferencesStore>();
        builder.Services.AddSingleton(sp =>
        {
            var importer = new SkillImporterService(sp.GetRequiredService<SyncEngine>());
            GitHubCredentialsHost.Configure(importer.GitHub, new ProcessCommandRunner());
            return importer;
        });
        builder.Services.AddSingleton<WorkspaceService>();
        builder.Services.AddSingleton<SkillPackService>();
        builder.Services.AddSingleton<IClaudeDesktopProcesses, WindowsClaudeDesktopProcesses>();
        builder.Services.AddSingleton<ClaudeDesktopController>();
        builder.Services.AddSingleton<SkillAppearanceService>();
        builder.Services.AddSingleton(sp => new UpdateService(
            new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, new ProcessCommandRunner(), AppContext.BaseDirectory,
            Path.Combine(sp.GetRequiredService<ProviderDiscoveryService>().SkillDialRoot, "cache")));
        builder.Services.AddSingleton<McpJsonRpcHandler>();
        builder.Services.AddSingleton(sp =>
            new MultiRootFileWatcher(
                sp.GetRequiredService<ProviderDiscoveryService>(),
                sp.GetRequiredService<SyncEngine>(),
                sp.GetRequiredService<ILogger<MultiRootFileWatcher>>()));
        // The MCP pipe starts first: hosted services start in order, and AI clients time out while the library scan runs.
        builder.Services.AddHostedService<NamedPipeMcpServer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MultiRootFileWatcher>());

        var access = new LocalHttpAccess(Environment.GetEnvironmentVariable("SKILLDIAL_HTTP_MCP_TOKEN"));
        var app = builder.Build();
        // Created up front so project workspaces follow library edits from the first change.
        var workspaces = app.Services.GetRequiredService<WorkspaceService>();
        // Projects written by SkillDial 1.x may still own Cursor/Copilot/Windsurf/Cline/Roo copies: withdraw them once.
        _ = Task.Run(async () =>
        {
            try { await workspaces.RetireRemovedTargetsAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException) { }
            // 2.2: finish a promotion a crash interrupted and repair linked-directory copies that drifted from their project.
            try { await workspaces.RepairGroupsAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException) { }
            // 3.0: replace the SkillHub-marked .git/info/exclude blocks with SkillDial blocks, once.
            try { await workspaces.RenameExcludeBlocksAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException) { }
            // 2.1: follow project folders moved or renamed while SkillDial was closed, and record folder identities.
            try { await workspaces.FollowMovedFoldersAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException) { }
            // 3.1.2: fill umbrella subfolders made while SkillDial was closed and exclude copies in folders that ran "git init".
            try { await workspaces.CatchUpAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException) { }
        });

        app.Use(access.InvokeAsync);
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                // Revalidate every asset with the ETag and Last-Modified headers that static files already send.
                // A changed file is picked up on the next load without hand-maintained ?v= query strings.
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
        });

        app.MapSkillRestApi();
        app.MapMcpEndpoints();

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var syncEngine = app.Services.GetRequiredService<SyncEngine>();
            var userData = customHome is null
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkillDial", "WebView2Data")
                : SkillPaths.Resolve(syncEngine.Discovery.SkillDialRoot, "WebView2Data");
            using var mainForm = new SkillDialMainForm(app.Urls.Single(), access.DesktopToken, isBackground,
                syncEngine, windowController, app.Services.GetRequiredService<DesktopPreferencesStore>(), userData);
            using var onStop = app.Lifetime.ApplicationStopping.Register(mainForm.RequestHostShutdown);
            Application.Run(mainForm);
            return 0;
        }
        catch (Exception exception)
        {
            ReportStartupFailure(exception.Message, isBackground);
            return 1;
        }
        finally
        {
            try
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                app.StopAsync(shutdown.Token).GetAwaiter().GetResult();
            }
            finally
            {
                app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    /// <summary>
    /// Moves an earlier SkillHub setup over to SkillDial: stops a running SkillHub when its library still has to be copied,
    /// copies the library (<see cref="LegacyHomeMigration"/>) and the desktop window profile, then replaces the
    /// <c>skillhub</c> MCP entries and the sign-in entry with SkillDial's. Every step is a no-op once done.
    /// </summary>
    internal static LegacyHomeMigration.Result MigrateFromSkillHub(string? customHome)
    {
        var discovery = new ProviderDiscoveryService(customHome);
        if (LegacyHomeMigration.IsNeeded(discovery)) InstallManager.StopPreRenameProcesses();
        var result = LegacyHomeMigration.Run(discovery, typeof(Program).Assembly.GetName().Version?.ToString(3));
        if (result.Failed) return result;
        if (customHome is null && OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            LegacyHomeMigration.CopyBrowserProfile(Path.Combine(local, "SkillHub", "WebView2Data"), Path.Combine(local, "SkillDial", "WebView2Data"));
            if (Environment.ProcessPath is { } exe)
                InstallManager.ReplacePreRenameShortcuts(exe, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        }
        try
        {
            var installManager = new InstallManager(customHome);
            var moved = installManager.MigrateLegacyMcpRegistrations(Environment.ProcessPath);
            var autoStart = installManager.MigrateLegacyAutoStart(Environment.ProcessPath);
            var details = result.Details;
            if (moved.Count > 0) details += $" MCP entry moved to 'skilldial' in: {string.Join(", ", moved.Select(client => client.DisplayName + (client.Error is null ? "" : $" (failed: {client.Error})")))}.";
            if (autoStart) details += " Sign-in entry moved to SkillDial.";
            return result with { Details = details };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return result with { Details = result.Details + " Could not move the MCP or sign-in entries: " + error.Message };
        }
    }

    private static void ReportStartupFailure(string details, bool background)
    {
        Console.Error.WriteLine("SkillDial could not start: " + details);
        if (!background)
        {
            MessageBox.Show(details, "SkillDial could not start", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void TrySignalRunningInstanceToShowWindow(LocalDaemonIdentity identity)
    {
        // The running instance may still be starting (an AI client launched it a moment ago), so keep trying for a while.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < StdioProxyRunner.StartupBudget)
        {
            try
            {
                using var pipe = identity.ConnectStream();
                pipe.Connect(750);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                writer.WriteLine(NamedPipeMcpServer.ShowWindowCommand);
                return;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
            {
                // Not listening yet, or shutting down: retry until the budget runs out.
                Thread.Sleep(200);
            }
        }
    }

    private static async Task<bool> IsDaemonPipeAliveAsync(LocalDaemonIdentity identity)
    {
        await using var client = await StdioProxyRunner.ProbeAsync(identity, 500, CancellationToken.None).ConfigureAwait(false);
        return client is not null;
    }
}
