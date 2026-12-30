using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FieldKit.Services;

/// <summary>
/// One file or folder, opened so that it can be checked and then deleted as the
/// same object. A path can come to mean something else between a check and a
/// delete; an open handle cannot. A link is opened as the link, never followed.
/// </summary>
internal sealed class HeldEntry : IDisposable
{
    /// <summary>
    /// Makes Windows take a path exactly as written. Without it a folder named
    /// "..." or ". " means its parent, and "foo." means "foo".
    /// </summary>
    public const string Exact = @"\\?\";

    private readonly SafeFileHandle _handle;
    private readonly string _path;

    private HeldEntry(SafeFileHandle handle, string path) => (_handle, _path) = (handle, path);

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Opens a folder and keeps it, and every folder above it, from being renamed
    /// or removed while it is held. An emptied folder can still be made a link, so
    /// what is reached through its path is checked with <see cref="IsAt"/>.
    /// </summary>
    public static HeldEntry Folder(string path) => Open(path, FileShare.Read, folder: true);

    /// <summary>Opens a file. Programs that share their file for deleting do not block this, as with File.Delete.</summary>
    public static HeldEntry File(string path) => Open(path, FileShare.ReadWrite | FileShare.Delete, folder: false);

    private static HeldEntry Open(string path, FileShare share, bool folder)
    {
        var handle = CreateFileW(path.StartsWith(Exact, StringComparison.Ordinal) ? path : Exact + Path.GetFullPath(path), Delete | ReadData | ReadAttributes | Synchronize, share, 0,
            OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid) throw Failed(path);
        try
        {
            var attributes = System.IO.File.GetAttributes(handle);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != folder)
                throw new IOException($"{path} is a link or has changed.");
            return new HeldEntry(handle, path);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>False when a link higher up in the path leads somewhere else.</summary>
    public bool IsAt(string expected) => string.Equals(FinalPath(_handle), WithoutExact(expected), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes this file, or this folder with everything in it. Check
    /// <see cref="IsAt"/> first. A link inside, or a folder that becomes one
    /// meanwhile, stops it; links are never followed.
    /// </summary>
    public void DeleteTree()
    {
        if (System.IO.File.GetAttributes(_handle).HasFlag(FileAttributes.Directory))
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new IOException($"{_path} is nested too deep.");
            foreach (var entry in new DirectoryInfo(_path).GetFileSystemInfos())
            {
                using var child = entry is DirectoryInfo ? Folder(entry.FullName) : File(entry.FullName);
                // Asked of the open child itself, so a link anywhere above it shows.
                if (!child.IsAt(entry.FullName)) throw new IOException($"{entry.FullName} is not where it should be.");
                child.DeleteTree();
            }
        }

        var flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly;
        if (!SetFileInformationByHandle(_handle, FileDispositionInfoEx, ref flags, sizeof(uint))) throw Failed(_path);
    }

    /// <summary>
    /// The folder's full path in long names, or null when the folder is a link or
    /// is reached through one.
    /// </summary>
    public static string? PathWithoutLinks(string folder)
    {
        var name = new StringBuilder(32768);
        if (GetLongPathNameW(Path.GetFullPath(folder), name, (uint)name.Capacity) == 0) return null;
        var expected = Path.TrimEndingDirectorySeparator(name.ToString());
        using var handle = CreateFileW(Exact + expected, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, BackupSemantics, 0);
        return !handle.IsInvalid && string.Equals(FinalPath(handle), expected, StringComparison.OrdinalIgnoreCase) ? expected : null;
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var name = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
        if (length == 0 || length >= name.Capacity) return null;
        return WithoutExact(name.ToString());
    }

    private static string WithoutExact(string path) => path.StartsWith(Exact, StringComparison.Ordinal) ? path[Exact.Length..] : path;

    private static IOException Failed(string path) =>
        new($"{path}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

    private const uint ReadData = 0x1, ReadAttributes = 0x80, Delete = 0x10000, Synchronize = 0x100000;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x200000, BackupSemantics = 0x2000000;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1, DispositionPosix = 0x2, DispositionIgnoreReadOnly = 0x10;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref uint information, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string path, StringBuilder longPath, uint length);
}
