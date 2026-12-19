using System.Text.Json;
using System.Text.Json.Serialization;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>A write SkillDial refused because the user has not enabled sync yet (Inspect-only mode).</summary>
public sealed class ReadOnlyModeException() : SkillConflictException(Text)
{
    public const string Text =
        "SkillDial is in Inspect-only mode: it has not written anything to your AI tool folders yet. Open SkillDial and choose Enable sync to allow changes.";
}

/// <summary>
/// Whether SkillDial may write (<c>active</c>) or only looks at the skills already on the PC (<c>inspect</c>). Stored in
/// <c>~/.skilldial/sync-mode.json</c>. Only the desktop app chooses Inspect-only, on a first launch with no library yet
/// (<see cref="DecideOnFirstLaunch"/>); a missing file means active, so existing installs, the <c>install</c> command
/// and every library user that never ran the app keep syncing as before.
/// </summary>
public static class SyncModeFile
{
    public const string Inspect = "inspect";
    public const string Active = "active";

    private sealed record State(
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("changed_at")] DateTimeOffset ChangedAt);

    public static string PathFor(ProviderDiscoveryService discovery) => Path.Combine(discovery.SkillDialRoot, "sync-mode.json");

    /// <summary>The stored mode; <see cref="Active"/> when the file is missing or unreadable.</summary>
    public static string Read(ProviderDiscoveryService discovery)
    {
        try
        {
            var path = PathFor(discovery);
            if (!File.Exists(path)) return Active;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            return state?.Mode == Inspect ? Inspect : Active;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return Active;
        }
    }

    public static void Write(ProviderDiscoveryService discovery, string mode)
    {
        if (mode is not (Inspect or Active)) throw new ArgumentException("The sync mode is 'inspect' or 'active'.");
        SkillPaths.AssertNoReparsePoints(discovery.SkillDialRoot);
        Directory.CreateDirectory(discovery.SkillDialRoot);
        AtomicFileWriter.WriteTextAtomicallyAsync(PathFor(discovery), JsonSerializer.Serialize(new State(mode, DateTimeOffset.UtcNow)))
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Called by the desktop app before the library loads. A PC that already has a SkillDial library (a ledger, canonical
    /// skills or project records) is recorded as active; an empty one starts Inspect-only.
    /// </summary>
    public static string DecideOnFirstLaunch(ProviderDiscoveryService discovery)
    {
        if (File.Exists(PathFor(discovery))) return Read(discovery);
        var mode = HasLibrary(discovery) ? Active : Inspect;
        Write(discovery, mode);
        return mode;
    }

    private static bool HasLibrary(ProviderDiscoveryService discovery)
    {
        static bool Any(string folder, string pattern) =>
            Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder, pattern).Any(entry => !Path.GetFileName(entry).StartsWith('.'));
        return File.Exists(discovery.LedgerFilePath)
            || Any(discovery.CanonicalSkillsRoot, "*")
            || Any(Path.Combine(discovery.SkillDialRoot, "workspaces"), "*.json")
            || Directory.Exists(Path.Combine(discovery.UserHomeRoot, ".skillsync", "skills"));
    }
}
