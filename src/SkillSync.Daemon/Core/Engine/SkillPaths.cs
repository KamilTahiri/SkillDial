namespace SkillSync.Daemon.Core.Engine;

public static class SkillPaths
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    public static IReadOnlyList<string> SupportingFolders { get; } =
        Array.AsReadOnly(new[] { "scripts", "resources", "references", "examples", "assets", "agents" });

    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsSupportingFolder(string folder) => SupportingFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);

    // Binary formats never belong in a text bundle. Everything else is checked for UTF-8 text when it is read.
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tif", ".tiff", ".pdf", ".zip", ".gz", ".tgz", ".tar", ".7z", ".rar",
        ".exe", ".dll", ".so", ".dylib", ".bin", ".woff", ".woff2", ".ttf", ".otf", ".eot", ".mp3", ".mp4", ".mov", ".wav", ".ogg",
        ".webm", ".jar", ".class", ".pyc", ".docx", ".xlsx", ".pptx", ".psd", ".sqlite", ".db", ".wasm"
    };

    // Dependency and cache folders are never part of a skill even when they sit inside its directory.
    private static readonly HashSet<string> ExcludedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "__pycache__", "venv", ".venv", "site-packages"
    };

    /// <summary>
    /// True for a file that belongs to a skill bundle: any safe relative path inside the skill folder, at any depth
    /// (<c>reference.md</c>, <c>rules/async-parallel.md</c>, <c>scripts/run.py</c>), except SKILL.md itself, hidden files and
    /// folders, dependency folders and binary formats.
    /// </summary>
    public static bool IsBundleFile(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return false;
        string normalized;
        try { normalized = NormalizeRelative(relative); }
        catch (ArgumentException) { return false; }
        var segments = normalized.Split('/');
        if (segments.Length == 1 && segments[0].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)) return false;
        if (segments.Any(segment => segment.StartsWith('.')) || segments[..^1].Any(ExcludedFolders.Contains)) return false;
        return !BinaryExtensions.Contains(Path.GetExtension(segments[^1]));
    }

    /// <summary>Kept for callers that only consider files directly beside SKILL.md.</summary>
    public static bool IsRootSiblingFile(string name) => !name.Contains('/') && !name.Contains('\\') && IsBundleFile(name);

    public static string SupportingPath(string input)
    {
        var normalized = NormalizeRelative(input);
        if (!IsBundleFile(normalized))
        {
            throw new ArgumentException($"Supporting file '{input}' must be a non-hidden text file inside the skill folder.");
        }

        return normalized;
    }

    public static string NormalizeRelative(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || Path.IsPathRooted(input))
        {
            throw new ArgumentException("A nonempty relative path is required.");
        }

        var normalized = input.Replace('\\', '/');
        foreach (var segment in normalized.Split('/'))
        {
            ValidateSegment(segment);
        }

        return normalized;
    }

    public static void ValidateSegment(string segment)
    {
        if (segment.Length is 0 or > 255 || segment is "." or ".." ||
            segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Any(character => char.IsControl(character) || "<>:\"/\\|?*".Contains(character)) ||
            ReservedNames.Contains(segment.Split('.')[0].TrimEnd()))
        {
            throw new ArgumentException($"Unsafe path segment '{segment}'.");
        }
    }

    public static string Resolve(string root, string relative) => Resolve(root, relative, null);

    /// <summary>
    /// Like <see cref="Resolve(string, string)"/>; folders listed in <paramref name="verified"/> were already found free of
    /// reparse points during the same pass and are not asked about again (a project sync resolves thousands of paths
    /// under the same few folders).
    /// </summary>
    public static string Resolve(string root, string relative, ISet<string>? verified)
    {
        var candidate = Within(root, relative);
        AssertNoReparsePoints(candidate, verified);
        return candidate;
    }

    /// <summary>The full path of <paramref name="relative"/> strictly inside <paramref name="root"/>, by path arithmetic
    /// alone: for comparing paths. Anything that reads, writes or deletes the file uses <see cref="Resolve(string, string)"/>.</summary>
    public static string Within(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, NormalizeRelative(relative)));
        var relation = Path.GetRelativePath(fullRoot, candidate);
        if (Path.IsPathRooted(relation) || relation == "." || relation == ".." ||
            relation.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new ArgumentException("The path must be strictly inside the configured directory.");
        }
        return candidate;
    }

    public static void AssertNoReparsePoints(string path) => AssertNoReparsePoints(path, null);

    /// <summary>Throws when the path or any folder above it is a reparse point. Existing folders that pass are added to
    /// <paramref name="verified"/> (when given) and skipped on later calls with the same set.</summary>
    public static void AssertNoReparsePoints(string path, ISet<string>? verified)
    {
        var ancestors = new Stack<string>();
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (verified is not null && verified.Contains(current)) break;
            ancestors.Push(current);
        }
        var leaf = Path.GetFullPath(path);
        foreach (var current in ancestors)
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"SkillDial cannot access reparse point '{current}'.");
                }
                // Only folders are remembered: a file can be replaced by a link at any time, a folder chain is re-checked
                // by the next pass.
                if (verified is not null && (attributes & FileAttributes.Directory) != 0 && !string.Equals(current, leaf, StringComparison.OrdinalIgnoreCase))
                {
                    verified.Add(current);
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }

    public static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && relative != ".." && !Path.IsPathRooted(relative) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
