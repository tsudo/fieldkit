using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace FieldKit.Services;

/// <summary>
/// Runs one command as the signed-in user without administrator rights.
///
/// winget refuses to update a package installed for one user (code 0x8A15007D)
/// while it runs elevated. FieldKit always runs elevated, so for those packages it
/// hands the same winget command to Task Scheduler: a one-off task registered
/// for this account at the lowest run level (TASK_RUNLEVEL_LUA), with the S4U
/// logon type so no window opens on the desktop and no password is stored. The
/// task is deleted when the command finishes.
///
/// Only used when the account FieldKit runs as is the account signed in at the
/// desktop. When a different administrator approved the elevation prompt, the
/// user-scope packages winget sees belong to that administrator, and running
/// as the desktop user would not reach them.
///
/// Security notes: the command runs with less privilege than FieldKit, never
/// more. Its output comes back through a named pipe that FieldKit creates and
/// reads; FieldKit never opens or deletes a file by path in a folder the
/// non-elevated account can write to. A folder there could be swapped for a
/// junction, and an elevated read or delete would then follow it. The output is
/// used only for the log and the result message.
/// </summary>
public static class UserContextRunner
{
    private const int TaskCreate = 2;
    private const int LogonS4U = 2;
    private const int RunLevelLua = 0;
    private const int ActionExec = 0;
    private const int StateReady = 3;
    private const int StateRunning = 4;
    private const int StateQueued = 2;
    private const int HasNotRun = 0x00041303;
    private const int StillRunning = 0x00041301;
    internal const int MaxOutputBytes = 1024 * 1024;
    private static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(10);

    /// <summary>True when commands can be run as the signed-in user; otherwise <paramref name="reason"/> says why not.</summary>
    public static bool IsAvailable(out string user, out string reason)
    {
        user = "";
        if (!SystemInfo.IsRunningAsAdministrator())
        {
            reason = "FieldKit is not elevated, so winget already runs as you.";
            return false;
        }
        if (Shell.RunsAsDifferentUser(out var interactive, out var current))
        {
            reason = $"FieldKit is running as {current}, not {interactive}. Update it while signed in as its owner.";
            return false;
        }
        if (string.IsNullOrEmpty(interactive))
        {
            reason = "FieldKit could not tell who is signed in at the desktop.";
            return false;
        }
        user = current;
        reason = "";
        return true;
    }

    /// <summary>
    /// Runs <paramref name="executable"/> with <paramref name="arguments"/> as
    /// <paramref name="user"/>. Returns the exit code and the combined output.
    /// Arguments must already be validated: they are passed to cmd.exe so its
    /// output can be captured, and must not contain cmd metacharacters.
    /// </summary>
    /// <exception cref="InvalidOperationException">Task Scheduler could not run the command, or it never started.</exception>
    /// <exception cref="TimeoutException">The command ran past <paramref name="timeout"/> and was stopped.</exception>
    public static async Task<CommandResult> RunAsync(string user, string executable, string arguments,
        TimeSpan timeout, CancellationToken ct)
    {
        RejectCmdMetacharacters(executable, arguments);

        var pipeName = $"FieldKit-UserRun-{Guid.NewGuid():N}";
        var taskName = pipeName;
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // cmd /c strips the first and last quote when the line starts with one,
        // leaving: "exe" args > "\\.\pipe\name" 2>&1
        var cmdArguments = $"/d /c \"\"{executable}\" {arguments} > \"\\\\.\\pipe\\{pipeName}\" 2>&1\"";

        using var pipe = CreatePipe(pipeName);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = ReadPipeAsync(pipe, readCts.Token);

        var notes = new List<string>();
        int exitCode;
        try
        {
            exitCode = await Task.Run(() => RunTask(taskName, user, cmd, cmdArguments, timeout, notes, ct), ct);
        }
        catch (Exception)
        {
            // Stop waiting for output, then let the original failure through.
            readCts.Cancel();
            await ObserveAsync(reader);
            throw;
        }

        // cmd has exited, so a connected pipe reaches end of file promptly.
        // An unconnected one means cmd never ran the command.
        if (!pipe.IsConnected) readCts.CancelAfter(TimeSpan.FromSeconds(2));
        else readCts.CancelAfter(DrainGrace);
        var output = await ObserveAsync(reader);

        if (output is null)
            throw new InvalidOperationException(
                $"The run as {user} produced no output; Task Scheduler reported 0x{exitCode:X8}. " +
                "The account may lack the \"Log on as a batch job\" right.");

        return new CommandResult(exitCode, output, notes);
    }

    internal static void RejectCmdMetacharacters(string executable, string arguments)
    {
        char[] interpreted = ['&', '|', '<', '>', '^', '%', '\r', '\n'];
        if (arguments.IndexOfAny(interpreted) >= 0 || executable.IndexOfAny([.. interpreted, '"']) >= 0)
            throw new ArgumentException("The command contains characters cmd.exe would interpret.", nameof(arguments));
    }

    /// <summary>
    /// An inbound pipe this account can open, and nobody else but SYSTEM and
    /// Administrators. cmd.exe opens a redirection target for read and write,
    /// so the account needs both rights; data still flows only into FieldKit.
    /// FirstPipeInstance makes creation fail if the name is already taken.
    /// </summary>
    private static NamedPipeServerStream CreatePipe(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(identity.User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    /// <summary>
    /// Waits for cmd to connect, then reads to end of file. Keeps the first
    /// <see cref="MaxOutputBytes"/> and drains the rest, so a chatty command is
    /// never blocked on a full pipe. Returns null if nothing ever connected.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> ReadPipeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await pipe.WaitForConnectionAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        var kept = new MemoryStream();
        bool truncated = false, unfinished = false;
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await pipe.ReadAsync(buffer, ct)) > 0)
            {
                var room = MaxOutputBytes - (int)kept.Length;
                if (room > 0) kept.Write(buffer, 0, Math.Min(read, room));
                if (read > room) truncated = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Something still held the pipe open after cmd ended (a process winget left running).
            unfinished = true;
        }
        catch (IOException)
        {
            // The writer went away mid-write (stopped or timed out); keep what arrived.
        }
        return ToLines(kept.ToArray(), truncated, unfinished);
    }

    internal static IReadOnlyList<string> ToLines(byte[] bytes, bool truncated, bool unfinished = false)
    {
        var lines = Encoding.UTF8.GetString(bytes)
            .Split(["\r\n", "\n", "\r"], StringSplitOptions.RemoveEmptyEntries)
            .Select(StripControlCharacters)
            .Where(line => line.Trim().Length > 0)
            .ToList();
        if (lines.Count == 0) lines.Add("(The command wrote no output.)");
        if (truncated) lines.Add($"(Output cut off after {MaxOutputBytes / 1024} KB.)");
        if (unfinished) lines.Add("(Stopped reading: the output was still open after the command finished.)");
        return lines;
    }

    private static async Task<IReadOnlyList<string>?> ObserveAsync(Task<IReadOnlyList<string>?> reader)
    {
        try { return await reader; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return [$"(Could not read the output: {ex.Message})"];
        }
    }

    private static int RunTask(string taskName, string user, string cmd, string arguments,
        TimeSpan timeout, List<string> notes, CancellationToken ct)
    {
        var serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(serviceType)!;
        service.Connect();
        dynamic folder = service.GetFolder("\\");
        dynamic? registered = null;
        try
        {
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description =
                "FieldKit: one update run as the signed-in user, without administrator rights. Deleted when it finishes.";
            definition.Principal.UserId = user;
            definition.Principal.LogonType = LogonS4U;
            definition.Principal.RunLevel = RunLevelLua;
            definition.Settings.Enabled = true;
            definition.Settings.Hidden = true;
            definition.Settings.AllowDemandStart = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = $"PT{(int)Math.Ceiling(timeout.TotalMinutes) + 5}M";
            dynamic action = definition.Actions.Create(ActionExec);
            action.Path = cmd;
            action.Arguments = arguments;
            action.WorkingDirectory = Environment.SystemDirectory;

            registered = folder.RegisterTaskDefinition(taskName, definition, TaskCreate, user, null, LogonS4U, null);
            registered.Run(null);

            var started = DateTime.UtcNow;
            var deadline = started + timeout;
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    registered.Stop(0);
                    ct.ThrowIfCancellationRequested();
                }
                if (DateTime.UtcNow > deadline)
                {
                    registered.Stop(0);
                    throw new TimeoutException($"The run as {user} did not finish within {timeout.TotalMinutes:0} minutes and was stopped.");
                }

                int state = registered.State;
                int result = registered.LastTaskResult;
                if (state == StateReady && result == HasNotRun && DateTime.UtcNow - started > StartGrace)
                    throw new InvalidOperationException(
                        $"Task Scheduler did not start the run as {user} within {StartGrace.TotalSeconds:0} seconds.");
                if (state != StateRunning && state != StateQueued && result != HasNotRun && result != StillRunning)
                    return result;
                Thread.Sleep(500);
            }
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException($"Task Scheduler could not run the command as {user}: {ex.Message}", ex);
        }
        finally
        {
            if (registered is not null)
            {
                try { folder.DeleteTask(taskName, 0); }
                catch (COMException ex)
                {
                    notes.Add($"Could not delete the scheduled task {taskName}: {ex.Message}. Remove it in Task Scheduler.");
                }
            }
        }
    }

    internal static string StripControlCharacters(string line) =>
        new(line.Where(c => c == '\t' || !char.IsControl(c)).ToArray());
}
