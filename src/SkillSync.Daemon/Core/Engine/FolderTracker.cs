using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>A folder's identity on an NTFS or ReFS volume: the volume serial and the 128-bit file id, both as hex.</summary>
public sealed record FolderIdentity(
    [property: JsonPropertyName("volume")] string Volume,
    [property: JsonPropertyName("id")] string Id);

/// <summary>Where a folder identity resolves now: its current path, or why it cannot be used.</summary>
public sealed record FolderResolution(string? Path, bool InRecycleBin);

/// <summary>
/// Follows a project folder that was moved or renamed on the same volume. The file id stays with the folder through any
/// move or rename on its volume, and <c>OpenFileById</c> with a handle to the volume root resolves it without elevation.
/// A copy (or a move to another drive) creates a new folder with a new id, so those are not followed. A folder sent to the
/// Recycle Bin keeps its id too and resolves into <c>$Recycle.Bin</c>; callers must treat that as deleted.
/// </summary>
public static class FolderTracker
{
    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const int FileIdInfoClass = 18;
    private const int ExtendedFileIdType = 2;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong VolumeSerialNumber; public ulong IdLow; public ulong IdHigh; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdDescriptor { public uint Size; public int Type; public ulong IdLow; public ulong IdHigh; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref FileIdDescriptor id, uint access, uint share, IntPtr security, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string name);

    private static SafeFileHandle? Open(string path)
    {
        var handle = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        return null;
    }

    private static FileIdInfo? Info(SafeFileHandle handle) =>
        GetFileInformationByHandleEx(handle, FileIdInfoClass, out var info, (uint)Marshal.SizeOf<FileIdInfo>()) ? info : null;

    /// <summary>True on volumes whose file ids survive moves and renames (NTFS, ReFS).</summary>
    private static bool StableIds(string path)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            var format = new DriveInfo(root).DriveFormat;
            return format.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The identity of an existing folder, or null off Windows, on a network share, on FAT/exFAT, and for a junction or
    /// symbolic link (its target could move without the link, so a link's project is only ever found by its path).
    /// </summary>
    public static FolderIdentity? Capture(string folder)
    {
        if (!OperatingSystem.IsWindows() || !StableIds(folder)) return null;
        try
        {
            var full = System.IO.Path.GetFullPath(folder);
            var attributes = GetFileAttributesW(full);
            if (attributes == uint.MaxValue || (attributes & FileAttributeDirectory) == 0 || (attributes & FileAttributeReparsePoint) != 0) return null;
            using var handle = Open(full);
            if (handle is null || Info(handle) is not { } info) return null;
            return new FolderIdentity(info.VolumeSerialNumber.ToString("X16"), info.IdHigh.ToString("X16") + info.IdLow.ToString("X16"));
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The folder's current path, found by its id on the volume with the same serial (whatever drive letter it has now).
    /// Null when the folder no longer exists there, is no longer a directory, or the id is malformed.
    /// </summary>
    public static FolderResolution? Resolve(FolderIdentity identity)
    {
        if (!OperatingSystem.IsWindows() || identity.Id.Length != 32) return null;
        ulong high, low, volume;
        try
        {
            high = Convert.ToUInt64(identity.Id[..16], 16);
            low = Convert.ToUInt64(identity.Id[16..], 16);
            volume = Convert.ToUInt64(identity.Volume, 16);
        }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException) { return null; }

        foreach (var drive in Drives())
        {
            using var root = Open(drive);
            if (root is null || Info(root) is not { } rootInfo || rootInfo.VolumeSerialNumber != volume) continue;
            var descriptor = new FileIdDescriptor { Size = (uint)Marshal.SizeOf<FileIdDescriptor>(), Type = ExtendedFileIdType, IdHigh = high, IdLow = low };
            using var handle = OpenFileById(root, ref descriptor, FileReadAttributes, ShareAll, IntPtr.Zero, BackupSemantics);
            if (handle.IsInvalid) return null;
            var buffer = new StringBuilder(1024);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) return null;
            var path = buffer.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            var attributes = GetFileAttributesW(path);
            if (attributes == uint.MaxValue || (attributes & FileAttributeDirectory) == 0) return null;
            return new FolderResolution(path.TrimEnd('\\'), IsInRecycleBin(path));
        }
        return null;
    }

    /// <summary>True for a path inside any drive's <c>$Recycle.Bin</c>: a deleted folder, never a live project.</summary>
    public static bool IsInRecycleBin(string path) =>
        path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || part.Equals("RECYCLER", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Drives()
    {
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var drive in drives)
        {
            bool usable;
            try { usable = drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { usable = false; }
            if (usable) yield return drive.RootDirectory.FullName;
        }
    }
}
