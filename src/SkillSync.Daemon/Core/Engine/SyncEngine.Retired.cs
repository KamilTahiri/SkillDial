using System.Text.Json;
using System.Text.Json.Serialization;
using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Core.Parsing;
using SkillSync.Daemon.Core.Providers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>What the 2.0 migration did with copies SkillDial 1.x wrote for tools it no longer writes to.</summary>
public sealed record RetiredCopiesReport(
    [property: JsonPropertyName("migrated_at")] DateTimeOffset MigratedAt,
    [property: JsonPropertyName("trash")] string? Trash,
    [property: JsonPropertyName("moved")] IReadOnlyList<string> Moved,
    [property: JsonPropertyName("kept")] IReadOnlyList<string> Kept,
    [property: JsonPropertyName("left_files")] IReadOnlyList<string>? LeftFiles = null);

public sealed partial class SyncEngine
{
    /// <summary>The ledger version that knows the 2.0 provider registry.</summary>
    public const int CurrentLedgerVersion = 3;

    private bool _rehashSemantics;

    private string RetiredReportPath => SkillPaths.Resolve(_discovery.SkillDialRoot, "retired-copies.json");

    /// <summary>The 2.0 migration's report, or null when nothing was retired on this PC.</summary>
    public RetiredCopiesReport? RetiredCopies
    {
        get
        {
            try
            {
                return File.Exists(RetiredReportPath)
                    ? JsonSerializer.Deserialize<RetiredCopiesReport>(File.ReadAllText(RetiredReportPath)) : null;
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Ledger v2 → v3 (SkillDial 2.0). SkillDial stopped writing <c>~/.codex/skills</c> (Codex reads <c>~/.agents/skills</c>
    /// and listed both) and the folders of Cursor, Copilot, Windsurf, Cline and Roo Code. Copies SkillDial wrote there and
    /// nobody changed since move to <c>~/.skilldial/trash/retired-providers-*</c> (files someone else added to such a folder stay);
    /// edited copies stay where they are and are listed in <see cref="RetiredCopies"/>. Semantic hashes are recomputed once, because the Cursor fields
    /// left the hash.
    /// </summary>
    private void RetireRemovedProviderCopies()
    {
        if (_ledger.Version >= CurrentLedgerVersion) return;
        var roots = ProviderRegistry.RetiredRoots.Select(root => (Root: _discovery.Home(root.Path), Flat: root.FlatExtension is not null)).ToArray();
        var trash = SkillPaths.Resolve(_discovery.TrashRoot, $"retired-providers-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}");
        var moved = new List<string>();
        var kept = new List<string>();
        var left = new List<string>();
        foreach (var (slug, entry) in _ledger.Skills)
        {
            foreach (var (path, target) in entry.Targets.ToArray())
            {
                var (root, flat) = roots.FirstOrDefault(item => SkillPaths.IsInside(item.Root, path));
                if (root is null) continue;
                entry.Targets.Remove(path);
                if (!target.Owned || !File.Exists(path)) continue;
                try
                {
                    var item = flat ? path : Path.GetDirectoryName(path)!;
                    var owned = OwnedUntouched(path, target, flat);
                    if (owned is null)
                    {
                        kept.Add(item);
                        PublishActivity(slug, target.Provider, "retired-kept",
                            $"SkillDial no longer writes to '{root}'. The copy at '{item}' was changed outside SkillDial, so it was left in place.");
                        continue;
                    }
                    var destination = Path.Combine(trash, Path.GetRelativePath(_discovery.UserHomeRoot, item));
                    if (flat || !HasOtherFiles(item, owned))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        if (flat) File.Move(item, destination);
                        else Directory.Move(item, destination);
                    }
                    else
                    {
                        // Files SkillDial never wrote (for example a Codex agents/openai.yaml) stay where they are; only
                        // SkillDial's own files go, so the tool stops listing the skill a second time.
                        foreach (var relative in owned)
                        {
                            var file = Path.Combine(item, relative.Replace('/', Path.DirectorySeparatorChar));
                            var moveTo = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(moveTo)!);
                            File.Move(file, moveTo);
                        }
                        left.Add(item);
                    }
                    moved.Add(item);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    kept.Add(path);
                    PublishActivity(slug, target.Provider, "retired-kept", $"Could not move '{path}' to SkillDial trash: {exception.Message}");
                }
            }
        }
        _ledger.Version = CurrentLedgerVersion;
        _rehashSemantics = true;
        if (moved.Count + kept.Count > 0)
        {
            var report = new RetiredCopiesReport(DateTimeOffset.UtcNow, moved.Count > 0 ? trash : null, moved, kept, left);
            AtomicFileWriter.WriteTextAtomicallyAsync(RetiredReportPath, JsonSerializer.Serialize(report)).GetAwaiter().GetResult();
            PublishActivity(string.Empty, "migration", "retired",
                $"SkillDial 2.0 moved {moved.Count} copies from folders it no longer writes to into '{trash}'" +
                (left.Count > 0 ? $"; your own files in {left.Count} of those folders stayed" : "") +
                (kept.Count > 0 ? $" and left {kept.Count} edited copies in place." : "."));
        }
        _storage.SaveLedgerAsync(_ledger).GetAwaiter().GetResult();
    }

    /// <summary>
    /// SkillDial's own files in the copy (relative paths, main file first) when none of them changed since SkillDial wrote
    /// them; null when the main file or a bundle file SkillDial wrote was edited or removed. Files someone else added are
    /// not SkillDial's: they stay in place (<see cref="HasOtherFiles"/>).
    /// </summary>
    private static IReadOnlyList<string>? OwnedUntouched(string path, TargetFileLedger target, bool flat)
    {
        var snapshot = SkillStorage.Read(path, includeBundle: !flat);
        if (snapshot.Hash is null || snapshot.Hash != target.LastWrittenRawHash) return null;
        if (flat) return [Path.GetFileName(path)];
        var files = snapshot.FileHashes();
        if (!target.OwnedFiles.All(pair => files.TryGetValue(pair.Key, out var hash) && hash == pair.Value)) return null;
        return [Path.GetFileName(path), .. target.OwnedFiles.Keys];
    }

    /// <summary>True when the folder holds files besides <paramref name="owned"/>, such as a Codex agents/openai.yaml.</summary>
    private static bool HasOtherFiles(string directory, IReadOnlyList<string> owned) =>
        Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
        }).Count() > owned.Count;

    /// <summary>After the v3 migration, store semantic hashes computed without the removed Cursor fields.</summary>
    private void RefreshSemanticHash(SkillLedgerEntry entry, CanonicalSkillModel model, SkillDiskSnapshot snapshot)
    {
        if (_rehashSemantics && snapshot.Hash == entry.CanonicalDiskHash)
            entry.CanonicalSemanticHash = ContentHasher.ComputeSemanticHash(model);
    }
}
