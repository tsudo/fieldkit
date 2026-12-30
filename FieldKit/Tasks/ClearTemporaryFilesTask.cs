using FieldKit.Services;

namespace FieldKit.Tasks;

public sealed class ClearTemporaryFilesTask : MaintenanceTask
{
    /// <summary>
    /// Entries changed more recently than this are left alone. A running installer
    /// or an open app often has working files in temp that it still needs.
    /// </summary>
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

    public ClearTemporaryFilesTask() : base(
        "Clear temporary files",
        "Removes temp files older than 24 hours. Files in use are left alone.",
        "Clean up",
        "Under 1 min")
    {
    }

    public override Task<TaskResult> ExecuteAsync(bool dryRun, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            // Known-folder paths, not the TEMP and TMP environment variables: a
            // per-user environment value must not choose what an elevated process deletes.
            var userTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
            var sharedTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

            var cutoff = DateTime.Now - MinimumAge;
            var counts = new Counts();

            // Folder trees are deleted only where nobody but this account and
            // administrators can write. That is the default for a profile's temp,
            // but software can widen it (sandbox accounts are a real example), and
            // then it gets the same loose-files-only treatment as the shared temp.
            var userTempIsPrivate = Services.AppPaths.IsWritableOnlyByThisAccount(userTemp);
            if (!userTempIsPrivate)
                Log($"Other accounts can write to {userTemp}, so only loose files are removed there.", "INFO");
            Clean(userTemp, includeDirectories: userTempIsPrivate, countSkippedOld: true, dryRun, cutoff, counts, ct);

            // C:\Windows\Temp is writable by every user. Deleting a folder tree there
            // by path can be redirected mid-walk by swapping a subfolder for a
            // junction, which would turn this into deleting an arbitrary folder as
            // administrator. So only loose files are removed here; folders are left.
            Clean(sharedTemp, includeDirectories: false, countSkippedOld: false, dryRun, cutoff, counts, ct);

            Log($"{(dryRun ? "Would remove" : "Removed")} {counts.Removed} item(s). Left alone: {counts.Recent} newer than 24 hours, " +
                $"{counts.InUse} in use, {counts.Links} link(s), {counts.SharedFolders} folder(s) that other accounts can write to " +
                $"({counts.SkippedOld} of them old and in this account's temp folder), " +
                $"{counts.Protected} .NET runtime folder(s).", "INFO");

            var result = Summarize(dryRun, counts.Removed, counts.InUse, counts.Recent + counts.SharedFolders - counts.SkippedOld, counts.SkippedOld);
            if (counts.MovedRoots == 0) return result;

            Log("A temp folder is a link to another place, or could not be checked, so it was not cleaned. Delete old files there by hand.", "WARN");
            return TaskResult.Warn($"{result.Summary.TrimEnd('.')}. A temp folder was left alone: it is a link to another place, or could not be checked.");
        }, ct);
    }

    internal sealed class Counts
    {
        public int Removed, InUse, Recent, Links, SharedFolders, Protected;

        /// <summary>Temp folders left alone because they are links, or sit behind one.</summary>
        public int MovedRoots;

        /// <summary>Those of SharedFolders the user would expect to be gone: in their own temp, nothing written inside since the cutoff.</summary>
        public int SkippedOld;
    }

    /// <summary>
    /// %TEMP%\.net is where single-file .NET apps, FieldKit 2.1 and earlier among
    /// them, unpack their native DLLs. Deleting from it under a running app makes
    /// that app crash when it next needs a DLL, so it is never cleaned here.
    /// FieldKit removes its own stale copies at startup instead.
    /// </summary>
    internal static bool IsProtectedEntry(string entry) =>
        Path.GetFileName(entry.TrimEnd(Path.DirectorySeparatorChar)).Equals(".net", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when every file under the folder can be opened for exclusive write,
    /// and every subfolder for deleting, so nothing (including a DLL loaded by a
    /// running program, or a program working in the folder) holds it. A
    /// recursive delete of a folder that fails this would remove the free files,
    /// stop at the first held one, and leave the owner with a half-deleted folder.
    /// A link anywhere in the tree also returns false.
    /// </summary>
    internal static bool TreeIsFree(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        try
        {
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                    if (entry is DirectoryInfo)
                    {
                        using (HeldEntry.Folder(entry.FullName)) { }
                        pending.Push(entry.FullName);
                        continue;
                    }
                    if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) return false;
                    using var probe = new FileStream(entry.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable subfolder or a file in use: not free, so leave the tree.
            return false;
        }
        return true;
    }

    internal static void Clean(string root, bool includeDirectories, bool countSkippedOld, bool dryRun, DateTime cutoff, Counts counts, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return;

        // A temp folder that is a link, or sits behind one, is not cleaned: the
        // link could be changed to lead to any folder.
        if (HeldEntry.PathWithoutLinks(root) is not { } realRoot)
        {
            counts.MovedRoots++;
            return;
        }

        foreach (var entry in EnumerateEntries(HeldEntry.Exact + realRoot))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attrs = File.GetAttributes(entry);

                // Never follow symlinks, junctions, or reparse points.
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    counts.Links++;
                    continue;
                }

                var isDirectory = attrs.HasFlag(FileAttributes.Directory);
                if (isDirectory && IsProtectedEntry(entry))
                {
                    counts.Protected++;
                    continue;
                }
                if (isDirectory && !includeDirectories)
                {
                    counts.SharedFolders++;
                    if (countSkippedOld && IsOldTree(entry, cutoff)) counts.SkippedOld++;
                    continue;
                }

                var lastWrite = isDirectory ? NewestWriteUnder(entry) : File.GetLastWriteTime(entry);
                if (lastWrite > cutoff)
                {
                    counts.Recent++;
                    continue;
                }

                // From here to the delete it is one open file or folder, not a path.
                using var held = isDirectory ? HeldEntry.Folder(entry) : HeldEntry.File(entry);
                if (!held.IsAt(entry))
                {
                    counts.Links++;
                    continue;
                }

                // A folder whose own ACL lets someone else write gets the same
                // treatment as the shared temp, wherever it sits.
                if (isDirectory && !Services.AppPaths.IsWritableOnlyByThisAccount(entry))
                {
                    counts.SharedFolders++;
                    if (countSkippedOld) counts.SkippedOld++;
                    continue;
                }

                if (isDirectory && !TreeIsFree(entry))
                {
                    counts.InUse++;
                    continue;
                }

                if (!dryRun) held.DeleteTree();
                counts.Removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked or protected: expected for anything a running program holds open.
                counts.InUse++;
            }
        }
    }

    /// <summary>
    /// The most recent write anywhere in a folder tree. A folder's own timestamp
    /// only moves when its direct children are added or removed, so a folder that
    /// looks old can still hold a file something wrote a minute ago.
    /// </summary>
    internal static DateTime NewestWriteUnder(string directory)
    {
        var newest = Directory.GetLastWriteTime(directory);
        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos())
            {
                if (entry.LastWriteTime > newest) newest = entry.LastWriteTime;
                if (entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    pending.Push(entry.FullName);
            }
        }

        return newest;
    }

    /// <summary>
    /// True when nothing in the folder was written after the cutoff. A folder that
    /// cannot be read is not called old: the count must not claim what it cannot see.
    /// </summary>
    internal static bool IsOldTree(string directory, DateTime cutoff)
    {
        try { return NewestWriteUnder(directory) <= cutoff; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static TaskResult Summarize(bool dryRun, int removed, int inUse, int kept, int skippedOld = 0)
    {
        // Old folders in the user's own temp are what this step is for. Leaving
        // them is the safe choice, but it is not "done", so say it first.
        if (skippedOld > 0)
        {
            var others = inUse + kept > 0 ? $" Also kept: {inUse + kept:N0} recent, in use or in the shared Windows temp folder." : "";
            return TaskResult.Warn((dryRun
                    ? $"Would remove {removed:N0} item(s) and leave {skippedOld:N0} old folder(s)."
                    : $"Removed {removed:N0} item(s). Left {skippedOld:N0} old folder(s).") +
                $" Other accounts may be able to write to those folders, so deleting them as administrator is not safe.{others}");
        }

        var left = inUse + kept;
        var keptNote = left > 0 ? $", {left} kept (recent, in use or shared folders)" : "";

        if (dryRun)
            return TaskResult.Ok($"Would remove {removed} item(s){keptNote}");

        // Files in use are normal. Only call it a warning when nothing at all
        // could be removed and something was blocked.
        if (removed == 0 && inUse > 0)
            return TaskResult.Warn($"Nothing removed; {inUse} item(s) were in use");

        return TaskResult.Ok($"Removed {removed} item(s){keptNote}");
    }

    private static IEnumerable<string> EnumerateEntries(string root)
    {
        IEnumerable<string> directories;
        IEnumerable<string> files;

        try { directories = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { directories = []; }

        try { files = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = []; }

        return directories.Concat(files);
    }
}
