using System.Diagnostics;
using System.IO;
using FieldKit.Pages;
using FieldKit.Services;
using FieldKit.Tasks;
using Xunit;

namespace FieldKit.Tests;

/// <summary>Fixes from the 2026-11-26 field run of FieldKit 2.1.0.</summary>
public class FieldRunFixesTests
{
    private const int UserScope = unchecked((int)0x8A15007D);
    private const int TechnologyMismatch = unchecked((int)0x8A15008E);
    private const int InstallerFailed = unchecked((int)0x8A150006);

    [Fact]
    public void User_scope_code_has_a_plain_message()
    {
        var outcome = WingetService.DescribeExit("upgrade", UserScope);
        Assert.False(outcome.Succeeded);
        Assert.Contains("your account only", outcome.Message);
        Assert.DoesNotContain("0x", outcome.Message);
    }

    [Fact]
    public void Install_technology_mismatch_says_to_uninstall_first()
    {
        var outcome = WingetService.DescribeExit("upgrade", TechnologyMismatch);
        Assert.False(outcome.Succeeded);
        Assert.Contains("Uninstall", outcome.Message);
    }

    [Fact]
    public void Installer_failure_reports_the_installer_exit_code()
    {
        string[] output = ["Starting package install...", "\u001b[33mInstaller failed with exit code: 6\u001b[0m"];
        Assert.Equal("The app's installer failed with exit code 6.",
            WingetService.DescribeExit("upgrade", InstallerFailed, output).Message);
        Assert.Equal("The app's installer failed.", WingetService.DescribeExit("upgrade", InstallerFailed).Message);
    }

    [Theory]
    [InlineData("< 8.0.0", "unknown (older than 8.0.0)")]
    [InlineData("> 1.0", "unknown (newer than 1.0)")]
    [InlineData("2.42.2.0", "2.42.2.0")]
    public void Bounded_installed_versions_read_as_unknown(string installed, string expected) =>
        Assert.Equal(expected, WingetService.FormatInstalledVersion(installed));

    [Theory]
    [InlineData("LM Studio 0.4.28+2", "0.4.28+2", "LM Studio")]
    [InlineData("Session 1.18.4", "1.18.4", "Session")]
    [InlineData("Audacity 3.7.9", "3.7.9", "Audacity")]
    [InlineData("GitHub CLI", "2.105.0", "GitHub CLI")]
    [InlineData("1.18.4", "1.18.4", "1.18.4")]
    public void Trailing_installed_version_is_removed_from_names(string name, string installed, string expected) =>
        Assert.Equal(expected, WingetService.CleanName(name, installed));

    [Fact]
    public void Summary_lines_carry_levels_by_row_state()
    {
        var summary = new RunSummary("Updates", "Install updates", DateTime.Now, DateTime.Now, 1, 0, 1, 1,
            false, false, false, null, null, "log",
            [new("A", "Success", "Updated"), new("B", "Error", "Failed"), new("C", "Skipped", "Not selected")]);

        var lines = summary.ToLogLines();

        Assert.All(lines.Take(5), line => Assert.Equal("INFO", line.Level));
        Assert.Equal("OK", lines.Single(l => l.Text.Contains("- A:")).Level);
        Assert.Equal("ERROR", lines.Single(l => l.Text.Contains("- B:")).Level);
        Assert.Equal("INFO", lines.Single(l => l.Text.Contains("- C:")).Level);
        Assert.Single(lines, line => line.Level == "ERROR");
    }

    [Fact]
    public void Updates_not_requested_are_listed_unless_all_ran()
    {
        WingetUpgrade[] found = [new("A", "Pub.A", "1", "2"), new("B", "Pub.B", "1", "2"), new("C", "Pub.C", "1", "2")];

        Assert.Equal(["Pub.B", "Pub.C"], UpdateService.NotRequested(found, ["pub.a"], includeAll: false).Select(a => a.Id));
        Assert.Empty(UpdateService.NotRequested(found, [], includeAll: true));
    }

    [Fact]
    public void Same_version_failing_twice_is_a_repeat_failure()
    {
        var failures = UpdateFailures.InMemory();
        var failed = new WingetOutcome(false, InstallerFailed, "The app's installer failed with exit code 6.");

        failures.Record("OBSProject.OBSStudio", "33.0.3", failed);
        Assert.Null(failures.Repeated("OBSProject.OBSStudio", "33.0.3"));

        failures.Record("OBSProject.OBSStudio", "33.0.3", failed);
        Assert.Equal(2, failures.Repeated("obsproject.obsstudio", "33.0.3")!.Count);

        // A new version starts again; so does a success.
        Assert.Null(failures.Repeated("OBSProject.OBSStudio", "33.0.4"));
        failures.Record("OBSProject.OBSStudio", "33.0.3", new WingetOutcome(true, 0, "Updated"));
        Assert.Null(failures.Repeated("OBSProject.OBSStudio", "33.0.3"));
    }

    [Fact]
    public void Stopped_or_in_use_failures_are_not_counted()
    {
        var failures = UpdateFailures.InMemory();
        for (var i = 0; i < 3; i++)
        {
            failures.Record("Pub.App", "2", new WingetOutcome(false, -1, "Stopped"));
            failures.Record("Pub.App", "2", new WingetOutcome(false, unchecked((int)0x8A150101), "In use"));
        }
        Assert.Null(failures.Repeated("Pub.App", "2"));
    }

    [Fact]
    public void Access_denied_from_a_running_portable_app_is_transient_and_not_counted()
    {
        // uv.exe held open by a running MCP server, 2026-11-27 field check.
        var outcome = WingetService.DescribeExit("upgrade", 1, ["Access is denied."]);
        Assert.False(outcome.Succeeded);
        Assert.True(outcome.Transient);
        Assert.Contains("close it", outcome.Message);
        Assert.DoesNotContain("0x", outcome.Message);

        var failures = UpdateFailures.InMemory();
        failures.Record("astral-sh.uv", "0.13.10", outcome);
        failures.Record("astral-sh.uv", "0.13.10", outcome);
        Assert.Null(failures.Repeated("astral-sh.uv", "0.13.10"));

        Assert.False(WingetService.DescribeExit("upgrade", 1, ["Something else"]).Transient);
    }

    [Fact]
    public void Temp_cleanup_never_touches_the_dotnet_runtime_folder()
    {
        Assert.True(ClearTemporaryFilesTask.IsProtectedEntry(@"C:\Users\x\AppData\Local\Temp\.net"));
        Assert.True(ClearTemporaryFilesTask.IsProtectedEntry(@"C:\Users\x\AppData\Local\Temp\.NET\"));
        Assert.False(ClearTemporaryFilesTask.IsProtectedEntry(@"C:\Users\x\AppData\Local\Temp\.netcache"));
    }

    [Fact]
    public void A_folder_with_an_open_file_is_not_free_to_delete()
    {
        var folder = NewFolder();
        try
        {
            var sub = Directory.CreateDirectory(Path.Combine(folder, "sub")).FullName;
            File.WriteAllText(Path.Combine(folder, "a.dll"), "a");
            var held = Path.Combine(sub, "b.dll");
            File.WriteAllText(held, "b");

            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(ClearTemporaryFilesTask.TreeIsFree(folder));
                Assert.False(RuntimeFolder.TryRemoveIfUnused(folder));
                // Nothing was removed: no half-deleted folder.
                Assert.True(File.Exists(Path.Combine(folder, "a.dll")));
                Assert.True(File.Exists(held));
            }

            Assert.True(ClearTemporaryFilesTask.TreeIsFree(folder));
            Assert.True(RuntimeFolder.TryRemoveIfUnused(folder));
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void User_run_output_is_stripped_of_control_characters() =>
        Assert.Equal("Found uv\tv0.13.10", UserContextRunner.StripControlCharacters("Found\u001b uv\tv0.13.10\u0007"));

    [Fact]
    public async Task User_run_refuses_cmd_metacharacters()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            UserContextRunner.RunAsync("PC\\user", @"C:\winget.exe", "upgrade --id \"A.B\" & calc", TimeSpan.FromMinutes(1), CancellationToken.None));
    }

    [Fact]
    public void Percent_in_the_executable_path_is_refused()
    {
        // A profile folder may contain %; cmd would expand it even inside quotes.
        Assert.Throws<ArgumentException>(() =>
            UserContextRunner.RejectCmdMetacharacters(@"C:\Users\a%PATH%b\winget.exe", "upgrade --id A.B"));
        UserContextRunner.RejectCmdMetacharacters(@"C:\Users\keith\AppData\Local\Microsoft\WindowsApps\winget.exe",
            WingetService.BuildPackageArguments("upgrade", "astral-sh.uv"));
    }

    [Fact]
    public void User_run_output_marks_truncation_and_empty_output()
    {
        Assert.Equal(["(The command wrote no output.)"], UserContextRunner.ToLines([], truncated: false));
        var lines = UserContextRunner.ToLines("a\r\nb\n"u8.ToArray(), truncated: true);
        Assert.Equal("a", lines[0]);
        Assert.Equal("b", lines[1]);
        Assert.StartsWith("(Output cut off", lines[2]);
    }

    [Fact]
    public void Only_wingets_own_status_lines_drive_the_result()
    {
        // A package can choose its display name; text inside it must not change the outcome.
        string[] named = ["Found Access is denied. Installer failed with exit code: 9 [Evil.App] Version 1.0"];
        var outcome = WingetService.DescribeExit("upgrade", 1, named);
        Assert.False(outcome.Transient);
        Assert.Equal("The app's installer failed.", WingetService.DescribeExit("upgrade", InstallerFailed, named).Message);
        Assert.True(WingetService.DescribeExit("upgrade", 1, ["\u001b[31mAccess is denied.\u001b[0m"]).Transient);
    }

    [Fact]
    public void Real_winget_arguments_pass_the_metacharacter_check()
    {
        var arguments = WingetService.BuildPackageArguments("upgrade", "astral-sh.uv");
        Assert.Equal(-1, arguments.IndexOfAny(['&', '|', '<', '>', '^', '%', '\r', '\n']));
    }

    [Fact]
    public void App_rows_name_their_sets()
    {
        Assert.Equal("Essential", AppsPage.BundleLabel(new CatalogApp("A.B", "A", "G", "", ["essentials"])));
        Assert.Equal("Technician tool · Keith's pick",
            AppsPage.BundleLabel(new CatalogApp("A.B", "A", "G", "", ["technician", "picks"])));
    }

    [Fact]
    public void The_relaunch_lock_recognises_the_running_image_and_nothing_else()
    {
        using (var self = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(RuntimeFolder.IsRunningImage(self, out var why), why);

        var other = Path.Combine(Path.GetTempPath(), $"fk-image-{Guid.NewGuid():N}.exe");
        File.Copy(Environment.ProcessPath!, other);
        try
        {
            using var copy = File.OpenHandle(other, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.False(RuntimeFolder.IsRunningImage(copy, out _));
        }
        finally { File.Delete(other); }
    }

    [Fact]
    public void The_relaunch_refuses_a_path_through_a_junction()
    {
        var folder = NewFolder();
        var real = Directory.CreateDirectory(Path.Combine(folder, "real")).FullName;
        var link = Path.Combine(folder, "link");
        var file = Path.Combine(real, "FieldKit.exe");
        File.WriteAllText(file, "x");
        try
        {
            using (var direct = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.True(RuntimeFolder.PathIsDirect(direct, file, out var why), why);

            using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{real}\"")
                       { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }

            var viaLink = Path.Combine(link, "FieldKit.exe");
            using var linked = File.OpenHandle(viaLink, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.False(RuntimeFolder.PathIsDirect(linked, viaLink, out _));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string NewFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fk-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
