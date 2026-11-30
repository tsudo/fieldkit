using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FieldKit.Services;

/// <summary>
/// Where the .NET host unpacks FieldKit's native DLLs (wpfgfx, PresentationNative,
/// vcruntime140 and others).
///
/// By default that is %LOCALAPPDATA%\Temp\.net\FieldKit\&lt;build&gt;. Two problems
/// with that location: Storage Sense, Disk Cleanup or any temp cleaner can delete
/// a DLL a long session has not loaded yet, and FieldKit 2.1.0 then crashed on
/// exit with DllNotFoundException; and the folder is writable at medium
/// integrity, so something could swap a DLL that an elevated FieldKit later loads.
///
/// The host reads DOTNET_BUNDLE_EXTRACT_BASE_DIR only at process start, so a
/// release restarts itself once with that variable pointing at
/// C:\FieldKit\.runtime, which only Administrators and SYSTEM can write to.
/// The restart happens before any WPF code loads and needs no second elevation
/// prompt, because the child inherits this process's token.
/// </summary>
public static class RuntimeFolder
{
    internal const string ExtractVariable = "DOTNET_BUNDLE_EXTRACT_BASE_DIR";
    internal const string RelaunchedVariable = "FIELDKIT_RUNTIME_RELAUNCHED";
    internal const string FolderName = ".runtime";

    /// <summary>One line for the session log: where the DLLs came from, and why.</summary>
    public static string Description { get; private set; } = "";

    /// <summary>
    /// Starts a child FieldKit with the extraction folder set, waits for it, and
    /// returns true with its exit code. Returns false when this process should
    /// carry on itself: not a single-file release, not elevated, already
    /// relaunched, no trusted kit folder, or the child could not be started.
    /// </summary>
    public static bool TryRelaunch(string[] args, out int exitCode)
    {
        exitCode = 0;
        var current = Environment.GetEnvironmentVariable(ExtractVariable);

        // The marker counts only alongside the folder FieldKit itself would
        // choose. Both can be set in the user's environment, and a marker alone
        // would skip the relaunch and leave the DLLs in %TEMP%.
        if (Environment.GetEnvironmentVariable(RelaunchedVariable) == "1" && current is not null
            && !AppPaths.IsTemporaryRoot
            && Path.TrimEndingDirectorySeparator(current).Equals(Path.Combine(AppPaths.Root, FolderName), StringComparison.OrdinalIgnoreCase))
        {
            Description = $"Runtime files: {current} (kit folder).";
            return false;
        }
        if (!IsSingleFileRelease())
        {
            Description = "Runtime files: beside the program (development build).";
            return false;
        }
        if (!SystemInfo.IsRunningAsAdministrator())
        {
            Description = "Runtime files: %TEMP%\\.net (not elevated).";
            return false;
        }

        string folder;
        try
        {
            if (AppPaths.IsTemporaryRoot)
            {
                Description = "Runtime files: %TEMP%\\.net (no permanent kit folder this session).";
                return false;
            }
            folder = AppPaths.EnsureSubfolder(FolderName);
            // It inherits the kit folder's protected ACL. A folder that does not
            // (created by hand, or before 2.2) is not trusted to hold DLLs.
            if (!AppPaths.IsAdminOnly(folder))
            {
                Description = $"Runtime files: %TEMP%\\.net ({folder} can be changed by other accounts).";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Description = $"Runtime files: %TEMP%\\.net (could not prepare {FolderName}: {ex.Message}).";
            return false;
        }

        // The child is started by path with this process's elevated token and no
        // prompt. A program running as this user without elevation can rename a
        // running exe in a folder it can write to (Downloads, say) and put its own
        // file in its place. So the path is locked against rename and write, and
        // the locked file must be the image this process is running from.
        var path = Environment.ProcessPath!;
        SafeFileHandle image;
        try
        {
            image = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Description = $"Runtime files: %TEMP%\\.net (could not lock {path} for the relaunch: {ex.Message}).";
            return false;
        }

        using (image)
        {
            if (!IsRunningImage(image, out var why) || !PathIsDirect(image, path, out why))
            {
                Description = $"Runtime files: %TEMP%\\.net (relaunch skipped: {why}).";
                return false;
            }
            return StartChild(path, folder, args, image, out exitCode);
        }
    }

    /// <summary>
    /// Whether <paramref name="locked"/> is the file this process's exe was
    /// mapped from. Windows reports the image's current name, so a renamed image
    /// no longer matches the path that was locked.
    /// </summary>
    internal static bool IsRunningImage(SafeFileHandle locked, out string reason)
    {
        var lockedName = new StringBuilder(1024);
        if (GetFinalPathNameByHandleW(locked, lockedName, (uint)lockedName.Capacity, VolumeNameNt) is 0 or > 1024)
        {
            reason = $"could not read the locked file's name (error {Marshal.GetLastPInvokeError()})";
            return false;
        }

        var imageName = new StringBuilder(1024);
        try
        {
            using var self = Process.GetCurrentProcess();
            var imageBase = self.MainModule?.BaseAddress ?? 0;
            if (imageBase == 0 || K32GetMappedFileNameW(self.Handle, imageBase, imageName, (uint)imageName.Capacity) == 0)
            {
                reason = $"could not read this process's image name (error {Marshal.GetLastPInvokeError()})";
                return false;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            reason = $"could not find this process's image: {ex.Message}";
            return false;
        }

        if (!string.Equals(lockedName.ToString(), imageName.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            reason = "the file at the program's path is no longer the one that was started";
            return false;
        }
        reason = "";
        return true;
    }

    /// <summary>
    /// Whether <paramref name="path"/> reaches the locked file without passing
    /// through a junction, symbolic link, mapped drive or short name. The lock
    /// stops the file being renamed or replaced, but a link's target can still
    /// be changed, and the child is started by path. When the path is the
    /// file's own final path, every folder in it holds an open file and cannot
    /// be renamed, so the path can only open the locked file.
    /// </summary>
    internal static bool PathIsDirect(SafeFileHandle locked, string path, out string reason)
    {
        var finalName = new StringBuilder(1024);
        if (GetFinalPathNameByHandleW(locked, finalName, (uint)finalName.Capacity, VolumeNameDos) is 0 or > 1024)
        {
            reason = $"could not read the locked file's path (error {Marshal.GetLastPInvokeError()})";
            return false;
        }

        var final = finalName.ToString();
        if (final.StartsWith(@"\\?\", StringComparison.Ordinal) && !final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            final = final[4..];

        if (!string.Equals(final, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            reason = $"the program's path goes through a link or alias ({path} is {final})";
            return false;
        }
        reason = "";
        return true;
    }

    private const uint VolumeNameDos = 0x0;
    private const uint VolumeNameNt = 0x2;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint K32GetMappedFileNameW(nint process, nint address, StringBuilder name, uint size);

    private static bool StartChild(string path, string folder, string[] args, SafeFileHandle image, out int exitCode)
    {
        exitCode = 0;
        try
        {
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment[ExtractVariable] = folder;
            start.Environment[RelaunchedVariable] = "1";

            using var child = Process.Start(start);
            // The child has mapped its image now, which blocks overwriting it.
            // Releasing the lock lets Install FieldKit refresh this copy later.
            image.Dispose();
            if (child is null)
            {
                Description = "Runtime files: %TEMP%\\.net (relaunch returned no process).";
                return false;
            }
            child.WaitForExit();
            exitCode = child.ExitCode;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Description = $"Runtime files: %TEMP%\\.net (relaunch failed: {ex.Message}).";
            return false;
        }
    }

    /// <summary>
    /// True for a published single-file exe. Assemblies served from a bundle have
    /// no file of their own, so their Location is empty.
    /// </summary>
#pragma warning disable IL3000 // The empty Location in a single-file app is the signal being tested for.
    private static bool IsSingleFileRelease() =>
        string.IsNullOrEmpty(typeof(RuntimeFolder).Assembly.Location)
        && Path.GetFileName(Environment.ProcessPath ?? "").Equals("FieldKit.exe", StringComparison.OrdinalIgnoreCase);
#pragma warning restore IL3000

    /// <summary>
    /// Removes unpack folders left by earlier FieldKit builds in the kit's
    /// .runtime folder. A folder is removed only when every file in it can be
    /// opened for exclusive write, which a DLL loaded by any running process
    /// cannot. That keeps this from half-deleting the folder of another FieldKit
    /// that is still open.
    ///
    /// Folders older builds left in %TEMP%\.net\FieldKit are not touched. Any
    /// program running as this account can put a junction anywhere on that path
    /// (at .net itself, say, pointing at C:\), and an elevated recursive delete
    /// would follow it into the kit folder. Only the kit folder's own tree, which
    /// only Administrators can change, is cleaned.
    /// </summary>
    public static void RemoveStale(Logger logger)
    {
        if (AppPaths.IsTemporaryRoot) return;
        var runtime = Path.Combine(AppPaths.Root, FolderName);
        var root = Path.Combine(runtime, "FieldKit");
        if (!Directory.Exists(root)) return;
        if (!AppPaths.IsAdminOnly(runtime) || !AppPaths.IsAdminOnly(root))
        {
            logger.Log($"Left old runtime folders in {root}: the folder is a link or others can write to it.", "WARN");
            return;
        }

        // This process's own folder is never a candidate, even for DLLs it has
        // not loaded yet: those are exactly the ones a deletion would break.
        var ownFolders = LoadedModuleFolders();
        if (ownFolders is null)
        {
            logger.Log("Left old runtime folders in place: could not list this process's loaded DLLs.", "INFO");
            return;
        }

        List<string> folders;
        try { folders = Directory.EnumerateDirectories(root).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log($"Could not list {root}: {ex.Message}", "WARN");
            return;
        }

        int removed = 0, inUse = 0;
        foreach (var folder in folders)
        {
            if (ownFolders.Any(own => own.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)))
                continue;
            if (TryRemoveIfUnused(folder)) removed++;
            else inUse++;
        }

        if (removed > 0 || inUse > 0)
            logger.Log($"Old runtime folders: removed {removed}, left {inUse} in use.", "INFO");
    }

    private static IReadOnlyList<string>? LoadedModuleFolders()
    {
        var folders = new List<string>();
        try
        {
            using var self = Process.GetCurrentProcess();
            foreach (ProcessModule module in self.Modules)
            {
                if (Path.GetDirectoryName(module.FileName) is { } dir)
                    folders.Add(dir + Path.DirectorySeparatorChar);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
        return folders;
    }

    internal static bool TryRemoveIfUnused(string folder)
    {
        try
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                if (AppPaths.IsReparsePoint(dir)) return false;
                files.AddRange(Directory.EnumerateFiles(dir));
                foreach (var sub in Directory.EnumerateDirectories(dir)) pending.Push(sub);
            }

            foreach (var file in files)
            {
                if (AppPaths.IsReparsePoint(file)) return false;
                using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }

            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
