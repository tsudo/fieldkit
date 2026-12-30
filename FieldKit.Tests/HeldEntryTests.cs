using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using FieldKit.Services;
using FieldKit.Tasks;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FieldKit.Tests;

/// <summary>What Clear temporary files deletes, and what a link or a swapped folder cannot make it delete.</summary>
public sealed class HeldEntryTests : IDisposable
{
    private static readonly DateTime LongAgo = DateTime.Now.AddDays(-9);
    private readonly string _base = HeldEntry.PathWithoutLinks(Directory.CreateTempSubdirectory("fieldkit-held-").FullName)!;
    private string Root => Path.Combine(_base, "Temp");
    private string Outside => Path.Combine(_base, "outside");

    public HeldEntryTests()
    {
        // Only this account, administrators and the system: what a profile's temp looks like.
        foreach (var folder in new[] { Root, Outside })
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(folder);
            new DirectoryInfo(folder).SetAccessControl(security);
        }
        OldFile(Path.Combine(Outside, "keep.txt"));
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    private static string OldFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        File.SetLastWriteTime(path, LongAgo);
        return path;
    }

    private string OldFolder(string name)
    {
        var folder = Path.Combine(Root, name);
        OldFile(Path.Combine(folder, "sub", "deep.tmp"));
        OldFile(Path.Combine(folder, "file.tmp"));
        Directory.SetLastWriteTime(Path.Combine(folder, "sub"), LongAgo);
        Directory.SetLastWriteTime(folder, LongAgo);
        return folder;
    }

    private static void Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    private static ClearTemporaryFilesTask.Counts Clean(string root, bool dryRun = false)
    {
        var counts = new ClearTemporaryFilesTask.Counts();
        ClearTemporaryFilesTask.Clean(root, includeDirectories: true, countSkippedOld: true, dryRun,
            DateTime.Now - ClearTemporaryFilesTask.MinimumAge, counts, CancellationToken.None);
        return counts;
    }

    [Fact]
    public void Old_files_and_whole_old_folders_go_and_new_ones_stay()
    {
        var folder = OldFolder("old [1] folder");
        var file = OldFile(Path.Combine(Root, "old.tmp"));
        var readOnly = OldFile(Path.Combine(Root, "readonly.tmp"));
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var fresh = Path.Combine(Root, "new.tmp");
        File.WriteAllText(fresh, "x");

        Assert.Equal(3, Clean(Root, dryRun: true).Removed);
        Assert.True(File.Exists(Path.Combine(folder, "sub", "deep.tmp")) && File.Exists(file) && File.Exists(readOnly));

        var counts = Clean(Root);
        Assert.Equal((3, 1, 0), (counts.Removed, counts.Recent, counts.InUse));
        Assert.Equal([fresh], Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public void A_folder_that_another_account_owns_is_not_private()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var other = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        DirectorySecurity OwnedBy(SecurityIdentifier owner)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new(me, FileSystemRights.FullControl, AccessControlType.Allow));
            security.SetOwner(owner);
            return security;
        }

        Assert.True(AppPaths.OwnedAndWritableOnlyBy(OwnedBy(me), me));
        Assert.True(AppPaths.OwnedAndWritableOnlyBy(OwnedBy(new(WellKnownSidType.BuiltinAdministratorsSid, null)), me));
        Assert.False(AppPaths.OwnedAndWritableOnlyBy(OwnedBy(other), me));
        // The same check on real folders: this one is mine, the other belongs to the Windows installer.
        Assert.True(AppPaths.IsWritableOnlyByThisAccount(Root));
        Assert.False(AppPaths.IsWritableOnlyByThisAccount(Environment.SystemDirectory));
    }

    [Fact]
    public void A_temp_folder_that_is_a_link_or_behind_one_is_left_alone()
    {
        var link = Path.Combine(_base, "link");
        Junction(link, Outside);
        OldFile(Path.Combine(Outside, "inner", "keep.txt"));

        Assert.Equal((1, 0), (Clean(link).MovedRoots, Clean(link).Removed));
        Assert.Equal((1, 0), (Clean(Path.Combine(link, "inner")).MovedRoots, Clean(Path.Combine(link, "inner")).Removed));
        Assert.True(File.Exists(Path.Combine(Outside, "keep.txt")) && File.Exists(Path.Combine(Outside, "inner", "keep.txt")));
        Directory.Delete(link);
    }

    [Fact]
    public void A_folder_that_holds_a_link_stays_whole_and_the_link_is_not_followed()
    {
        var folder = OldFolder("linked");
        var link = Path.Combine(folder, "sub", "link");
        Junction(link, Outside);
        Directory.SetLastWriteTime(Path.Combine(folder, "sub"), LongAgo);
        Directory.SetLastWriteTime(folder, LongAgo);

        Assert.Equal(0, Clean(Root).Removed);
        Assert.True(File.Exists(Path.Combine(folder, "file.tmp")));

        // Even when the check before it is missed.
        using (var held = HeldEntry.Folder(folder)) Assert.Throws<IOException>(held.DeleteTree);
        Assert.True(File.Exists(Path.Combine(Outside, "keep.txt")));
        Directory.Delete(link);
    }

    [Fact]
    public void A_held_folder_and_those_above_it_cannot_be_swapped()
    {
        var folder = OldFolder("held");
        using var held = HeldEntry.Folder(folder);

        Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-moved"));
        Assert.ThrowsAny<IOException>(() => Directory.Move(Root, Root + "-moved"));
        Assert.True(held.IsAt(folder));

        held.DeleteTree();
        held.Dispose();
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_folder_reached_through_a_link_is_not_where_it_should_be()
    {
        var link = Path.Combine(_base, "way");
        Junction(link, Root);
        var folder = OldFolder("inside");

        using (var held = HeldEntry.Folder(Path.Combine(link, "inside")))
        {
            Assert.False(held.IsAt(Path.Combine(link, "inside")));
            Assert.True(held.IsAt(folder));
        }
        Directory.Delete(link);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sub")]
    public void A_held_folder_that_is_made_a_link_does_not_lead_the_delete_elsewhere(string inner)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "emptied", inner)).FullName;
        OldFile(Path.Combine(Outside, "sub", "keep.txt"));
        using (var held = HeldEntry.Folder(folder))
        {
            MakeLink(folder, Outside);
            Assert.Equal(2, Directory.GetFileSystemEntries(folder).Length); // the path leads outside now
            Assert.Throws<IOException>(held.DeleteTree);
        }
        Assert.True(File.Exists(Path.Combine(Outside, "keep.txt")) && File.Exists(Path.Combine(Outside, "sub", "keep.txt")));
        Directory.Delete(folder);
    }

    /// <summary>Makes an existing empty folder a junction, through a handle that no share mode blocks.</summary>
    private static void MakeLink(string folder, string target)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(@"\??\" + target);
        using var data = new MemoryStream();
        using (var w = new BinaryWriter(data, System.Text.Encoding.Unicode, leaveOpen: true))
        {
            w.Write(0xA0000003u);                      // mount point
            w.Write((ushort)(8 + name.Length + 4));    // bytes after this header
            w.Write((ushort)0);
            w.Write((ushort)0);                        // target: offset, length
            w.Write((ushort)name.Length);
            w.Write((ushort)(name.Length + 2));        // shown name: offset, length
            w.Write((ushort)0);
            w.Write(name);
            w.Write(0u);                               // two terminators
        }
        using var handle = CreateFileW(folder, 0x100 /* write attributes */, 7, 0, 3, 0x02200000, 0);
        Assert.False(handle.IsInvalid);
        Assert.True(DeviceIoControl(handle, 0x900A4, data.ToArray(), (uint)data.Length, 0, 0, out _, 0),
            new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);

    [Theory]
    [InlineData("...")]
    [InlineData(". ")]
    [InlineData(".. ")]
    [InlineData("foo.")]
    [InlineData("foo ")]
    public void Odd_names_are_taken_as_written(string name)
    {
        OldFolder("foo");
        foreach (var parent in new[] { Root, OldFolder("other") })
        {
            var odd = HeldEntry.Exact + Path.Combine(parent, "x")[..^1] + name;
            Directory.CreateDirectory(odd);
            File.WriteAllText(odd + @"\in.tmp", "x");
            File.SetLastWriteTime(odd + @"\in.tmp", LongAgo);
            Directory.SetLastWriteTime(odd, LongAgo);
        }
        Directory.SetLastWriteTime(Path.Combine(Root, "other"), LongAgo);

        Assert.Equal((3, 0), (Clean(Root).Removed, Clean(Root).InUse));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
        Assert.True(File.Exists(Path.Combine(Outside, "keep.txt")));
    }

    [Fact]
    public void A_folder_that_a_program_works_in_stays_whole()
    {
        var folder = OldFolder("workplace");
        // Runs until its input closes, with the subfolder as its current folder.
        using var program = Process.Start(new ProcessStartInfo("cmd.exe", "/q /k") { WorkingDirectory = Path.Combine(folder, "sub"), CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.Equal((0, 1), (Clean(Root).Removed, Clean(Root).InUse));
            Assert.True(File.Exists(Path.Combine(folder, "file.tmp")));
        }
        finally
        {
            program.StandardInput.Close();
            program.WaitForExit();
        }
    }

    [Fact]
    public void A_folder_with_a_file_in_use_stays_whole()
    {
        var folder = OldFolder("busy");
        using (new FileStream(Path.Combine(folder, "sub", "deep.tmp"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var counts = Clean(Root);
            Assert.Equal((0, 1), (counts.Removed, counts.InUse));
            Assert.Equal((0, 1), (Clean(Root, dryRun: true).Removed, Clean(Root, dryRun: true).InUse));
        }
        Assert.True(File.Exists(Path.Combine(folder, "file.tmp")));
    }
}
