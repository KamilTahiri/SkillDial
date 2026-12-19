using System.Text;
using SkillSync.Daemon.Core.Parsing;

namespace SkillSync.Daemon.Core.Engine;

public static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int[] BackoffDelaysMs = [20, 40, 80, 160, 320];

    /// <summary>
    /// Striped per-path locks: two writers that target the same file (two agents, or the engine and a project sync) take
    /// turns at the replace step instead of racing two renames onto one target. A fixed stripe count keeps memory bounded
    /// however many paths the app touches; unrelated paths that share a stripe only wait for one short rename.
    /// </summary>
    private static readonly SemaphoreSlim[] PathLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim LockFor(string targetPath) =>
        PathLocks[(StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(targetPath)) & int.MaxValue) % PathLocks.Length];

    public static bool IsTemporaryOrIgnoredPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        return fileName.EndsWith(".skillsync-tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("~", StringComparison.Ordinal)
            || fileName.EndsWith(".swp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".swo", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(".#", StringComparison.Ordinal)
            || path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Writes through a temp file and a rename, so readers see the old or the new file and never a partial one. With
    /// <paramref name="durable"/> the bytes are flushed to the disk before the rename; generated copies that SkillDial can
    /// always write again (project folders) skip that flush, which costs tens of milliseconds per file on Windows.
    /// </summary>
    public static async Task WriteTextAtomicallyAsync(string targetPath, string content, CancellationToken ct = default, bool durable = true)
    {
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException($"Invalid target path: {targetPath}", nameof(targetPath));

        SkillPaths.AssertNoReparsePoints(targetPath);
        Directory.CreateDirectory(directory);

        var fileName = Path.GetFileName(targetPath);
        var tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.skillsync-tmp");
        var normalized = ContentHasher.NormalizeLineEndings(content);
        var bytes = Utf8NoBom.GetBytes(normalized);

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                if (durable) fs.Flush(flushToDisk: true);
            }

            // The content is complete in the temp file before this point, so readers only ever see the old or the new file.
            var gate = LockFor(targetPath);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        SkillPaths.AssertNoReparsePoints(targetPath);
                        File.Move(tempPath, targetPath, overwrite: true);
                        break;
                    }
                    // A reader or antivirus holding the target briefly shows up as either exception on Windows.
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < BackoffDelaysMs.Length)
                    {
                        await Task.Delay(BackoffDelaysMs[attempt], ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore cleanup failure
                }
            }
        }
    }

}
