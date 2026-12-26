using System.ComponentModel;
using System.Runtime.InteropServices;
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
    /// With <paramref name="within"/>, only folders below it are created: when that folder is gone the write fails with
    /// <see cref="DirectoryNotFoundException"/> instead of bringing it back.
    /// </summary>
    public static async Task WriteTextAtomicallyAsync(string targetPath, string content, CancellationToken ct = default, bool durable = true,
        string? within = null)
    {
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException($"Invalid target path: {targetPath}", nameof(targetPath));

        SkillPaths.AssertNoReparsePoints(targetPath);
        if (within is null) Directory.CreateDirectory(directory);
        else CreateBelow(within, directory);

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
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < BackoffDelaysMs.Length
                        && File.Exists(tempPath))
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

    /// <summary>
    /// Creates the folders from <paramref name="within"/> down to <paramref name="directory"/> one level at a time, never
    /// <paramref name="within"/> itself or anything above it (<see cref="Directory.CreateDirectory(string)"/> would).
    /// </summary>
    private static void CreateBelow(string within, string directory)
    {
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(within));
        var relative = Path.GetRelativePath(current, Path.GetFullPath(directory));
        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal))
            throw new ArgumentException($"{directory} is not inside {within}.", nameof(directory));
        if (!Directory.Exists(current)) throw new DirectoryNotFoundException("The folder no longer exists: " + current);
        if (relative == ".") return;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) CreateOneFolder(current);
        }
    }

    private static void CreateOneFolder(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException("The folder no longer exists: " + path);
            Directory.CreateDirectory(path);
            return;
        }
        // CreateDirectoryW creates exactly one level and fails when the parent is missing, with no gap to race in.
        var longPath = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        if (CreateDirectoryW(longPath, IntPtr.Zero)) return;
        var error = Marshal.GetLastWin32Error();
        if (Directory.Exists(path)) return;
        var message = $"Could not create the folder {path}: {new Win32Exception(error).Message}";
        if (error is 2 or 3) throw new DirectoryNotFoundException(message);
        if (error == 5) throw new UnauthorizedAccessException(message);
        throw new IOException(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}
