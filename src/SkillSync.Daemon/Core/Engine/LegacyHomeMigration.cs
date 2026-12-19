using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>
/// SkillDial 3.0 renamed the product from SkillHub. The library moves from <c>~/.skillhub</c> to <c>~/.skilldial</c> once,
/// before anything reads it: every file (hidden ones such as the sync ledger included) is copied into a staging folder,
/// checked by SHA-256 against its source, and the staging folder is then renamed into place in one step. The old folder is
/// never changed apart from a notice file, so it stays a complete backup; caches, logs and the WebView2 profile are not
/// copied because they rebuild. Nothing happens when <c>~/.skilldial</c> already holds a library, when there is no old
/// folder, or when the old folder carries the notice of an earlier migration.
/// </summary>
public static class LegacyHomeMigration
{
    public const string NoticeFileName = "MOVED-TO-SKILLDIAL.txt";
    public const string RecordFileName = "migrated-from.json";

    /// <summary>Top-level folders of the old library that rebuild on their own and are not copied.</summary>
    private static readonly HashSet<string> Rebuildable = new(StringComparer.OrdinalIgnoreCase) { "cache", "logs", "WebView2Data" };

    /// <summary>WebView2 profile folders that only hold caches.</summary>
    private static readonly HashSet<string> BrowserCaches = new(StringComparer.OrdinalIgnoreCase) { "Cache", "Code Cache", "GPUCache", "Service Worker", "Crashpad" };

    public sealed record Result(string Status, int Files, string Details)
    {
        public bool Failed => Status == "failed";
        public bool Migrated => Status == "migrated";
    }

    /// <summary>True when <see cref="Run"/> would copy the old library (so a caller can stop an old SkillHub first).</summary>
    public static bool IsNeeded(ProviderDiscoveryService discovery) =>
        Directory.Exists(discovery.PreRenameRoot) &&
        !File.Exists(Path.Combine(discovery.PreRenameRoot, NoticeFileName)) &&
        !HoldsLibrary(discovery.SkillDialRoot);

    public static Result Run(ProviderDiscoveryService discovery, string? productVersion = null)
    {
        var legacy = Path.TrimEndingDirectorySeparator(Path.GetFullPath(discovery.PreRenameRoot));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(discovery.SkillDialRoot));
        if (!Directory.Exists(legacy)) return new("not-needed", 0, "No SkillHub library to migrate.");
        if (File.Exists(Path.Combine(legacy, NoticeFileName))) return new("not-needed", 0, "The SkillHub library was migrated earlier.");
        if (HoldsLibrary(target)) return new("not-needed", 0, "The SkillDial library already exists.");

        var staging = target + ".migrating-" + Guid.NewGuid().ToString("N")[..8];
        int files;
        try
        {
            SkillPaths.AssertNoReparsePoints(legacy);
            files = CopyVerified(legacy, staging);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true); // empty, or only logs (see HoldsLibrary)
            Directory.Move(staging, target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException)
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return new("failed", 0, $"SkillDial could not copy your library from {legacy} to {target}: {error.Message} " +
                "Your SkillHub library is unchanged. Close any program using it and start SkillDial again.");
        }

        RewriteLibraryPaths(target, legacy);
        var record = new { from = legacy, to = target, at = DateTimeOffset.UtcNow, files, version = productVersion };
        TryWrite(Path.Combine(target, RecordFileName), JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        TryWrite(Path.Combine(legacy, NoticeFileName),
            $"SkillHub was renamed to SkillDial. This library was copied to {target} on {DateTimeOffset.Now:yyyy-MM-dd HH:mm}.\n" +
            "SkillDial does not read this folder any more; it stays here as a backup and can be deleted once SkillDial works.\n");
        return new("migrated", files, $"Copied {files} file(s) from {legacy} to {target}.");
    }

    /// <summary>
    /// Copies the old desktop window profile (local storage with unsaved drafts and list preferences) next to the new
    /// executable, without its caches, when the new profile does not exist yet. Best effort: a failure only resets the
    /// window preferences. Returns whether a profile was copied.
    /// </summary>
    public static bool CopyBrowserProfile(string legacyProfile, string newProfile)
    {
        try
        {
            if (!Directory.Exists(legacyProfile) || Directory.Exists(newProfile)) return false;
            var staging = Path.TrimEndingDirectorySeparator(newProfile) + ".migrating-" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                CopyVerified(legacyProfile, staging, BrowserCaches, anyDepth: true, verify: false);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(newProfile))!);
                Directory.Move(staging, newProfile);
                return true;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>A folder holds a library unless it is missing, empty, or only has logs (written before migration ran).</summary>
    private static bool HoldsLibrary(string root) =>
        Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { AttributesToSkip = 0 })
            .Any(entry => !string.Equals(Path.GetFileName(entry), "logs", StringComparison.OrdinalIgnoreCase));

    private static int CopyVerified(string source, string destination) => CopyVerified(source, destination, Rebuildable, anyDepth: false, verify: true);

    private static int CopyVerified(string source, string destination, HashSet<string> skippedFolders, bool anyDepth, bool verify)
    {
        var count = 0;
        var pending = new Stack<(string From, string To, bool Top)>();
        pending.Push((source, destination, true));
        Directory.CreateDirectory(destination);
        var everything = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        while (pending.Count > 0)
        {
            var (from, to, top) = pending.Pop();
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", everything))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (!verify) continue;
                    throw new InvalidDataException($"'{entry.FullName}' is a link. Move what it points to into the folder, or remove the link.");
                }
                var next = Path.Combine(to, entry.Name);
                if (entry is DirectoryInfo)
                {
                    if ((top || anyDepth) && skippedFolders.Contains(entry.Name)) continue;
                    Directory.CreateDirectory(next);
                    pending.Push((entry.FullName, next, false));
                    continue;
                }
                File.Copy(entry.FullName, next, overwrite: false);
                if (verify && !SameBytes(entry.FullName, next))
                    throw new InvalidDataException($"The copy of '{entry.FullName}' does not match the original.");
                count++;
            }
        }
        return count;
    }

    private static bool SameBytes(string first, string second)
    {
        static byte[] Hash(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return SHA256.HashData(stream);
        }
        return Hash(first).AsSpan().SequenceEqual(Hash(second));
    }

    /// <summary>
    /// A few side files record absolute paths inside the library (the trash folders of retired tool copies, conflict
    /// snapshots). They are pointed at the new folder; skill files, history and the ledger never hold such paths.
    /// </summary>
    private static void RewriteLibraryPaths(string target, string legacy)
    {
        var candidates = Directory.EnumerateFiles(target, "*.json", new EnumerationOptions { AttributesToSkip = 0 }).ToList();
        var conflicts = Path.Combine(target, "conflicts");
        if (Directory.Exists(conflicts))
            candidates.AddRange(Directory.EnumerateFiles(conflicts, "*.json", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }));
        static string Json(string path) => JsonEncodedText.Encode(path).ToString();
        var replacements = new[]
        {
            (Json(legacy), Json(target)),
            (Json(legacy.Replace('\\', '/')), Json(target.Replace('\\', '/')))
        }.Distinct().ToArray();
        foreach (var file in candidates)
        {
            if (Path.GetFileName(file).Equals(RecordFileName, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var text = File.ReadAllText(file);
                var next = text;
                foreach (var (from, to) in replacements)
                    next = ReplaceFolder(next, from, to);
                if (next != text) AtomicFileWriter.WriteTextAtomicallyAsync(file, next).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Replaces <paramref name="from"/> only where it is the whole folder name (followed by a separator, a quote or the end).</summary>
    private static string ReplaceFolder(string text, string from, string to)
    {
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (true)
        {
            var found = text.IndexOf(from, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;
            var after = found + from.Length;
            var boundary = after == text.Length || text[after] is '\\' or '/' or '"';
            builder.Append(text, index, found - index).Append(boundary ? to : text.Substring(found, from.Length));
            index = after;
        }
        return builder.Append(text, index, text.Length - index).ToString();
    }

    private static void TryWrite(string path, string text)
    {
        try { File.WriteAllText(path, text, new UTF8Encoding(false)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
