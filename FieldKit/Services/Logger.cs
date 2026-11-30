using System.IO;

namespace FieldKit.Services;

public class Logger : IDisposable
{
    private readonly string _logFilePath;
    private StreamWriter? _writer;
    private readonly object _lock = new();
    private bool _disposed;
    private bool _writeFailed;

    public event Action<string, string>? LogWritten; // message, level

    public string LogFilePath => _logFilePath;

    /// <summary>True once a line could not be written to the file (disk full, file removed).</summary>
    public bool WriteFailed => _writeFailed;

    public Logger() : this($"FieldKit-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log") { }

    /// <summary>For CLI progress forwarding; update checks and installs each own their durable log.</summary>
    public static Logger ForProgress() => new(null);

    internal Logger CreateUpdateLog()
    {
        var run = new Logger($"FieldKit-Update-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log", kitOnly: true);
        run.LogWritten += (entry, level) => LogWritten?.Invoke(entry, level);
        return run;
    }

    private Logger(string? logFileName, bool kitOnly = false)
    {
        if (logFileName is null)
        {
            _logFilePath = "";
            return;
        }
        var candidates = new List<string>();

        // AppPaths.Logs is outside %TEMP% on purpose: Clear Temporary Files used
        // to trip over the open log and delete the logs of earlier runs.
        try { candidates.Add(Path.Combine(AppPaths.Logs, logFileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!kitOnly) candidates.Add(Path.Combine(AppContext.BaseDirectory, logFileName));

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                // FileShare.ReadWrite lets "Zip for sharing" read the live log.
                var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(stream) { AutoFlush = true };
                _logFilePath = candidate;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Try the next location. If none works the app still runs and
                // shows output on screen; LogFilePath then names a file that
                // does not exist, which the Reports page tells the user.
            }
        }

        _logFilePath = candidates.LastOrDefault() ?? Path.Combine(AppPaths.Root, "Logs", logFileName);
        _writeFailed = true;
    }

    public void Log(string message, string level = "INFO")
    {
        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var entry = $"[{timestamp}] [{level}] {message}";

        lock (_lock)
        {
            if (!_disposed)
            {
                try { _writer?.WriteLine(entry); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { _writeFailed = true; }
            }
        }

        LogWritten?.Invoke(entry, level);
    }

    public void LogLines(string text, string level = "INFO")
    {
        foreach (var line in text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
            Log(line, level);
    }

    public void LogSummary(RunSummary summary)
    {
        foreach (var (text, level) in summary.ToLogLines())
            Log(text, level);
    }

    /// <summary>
    /// The first lines of a session log. A session that only runs updates writes
    /// everything else to per-run logs, so without these the session log stayed
    /// empty and a crashed session left no trace of having run.
    /// </summary>
    public void LogSessionStart()
    {
        Log($"FieldKit {SystemInfo.GetDisplayVersion()} started. Process {Environment.ProcessId}, {Environment.ProcessPath}.");
        Log($"Windows {Environment.OSVersion.Version}; elevated: {(SystemInfo.IsRunningAsAdministrator() ? "yes" : "no")}.");
        var current = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var interactive = Shell.GetInteractiveUser() ?? "unknown";
        Log($"Running as {current}; signed in at the desktop: {interactive}.");
        Log($"Kit folder: {AppPaths.Root}{(AppPaths.IsTemporaryRoot ? " (temporary for this session)" : "")}.");
        if (RuntimeFolder.Description.Length > 0) Log(RuntimeFolder.Description);
    }

    /// <summary>Marks a clean exit. A session log without this line ended in a crash or a forced close.</summary>
    public void LogSessionEnd() => Log("FieldKit closed normally.");

    /// <summary>One line in the session log pointing at a job's own log.</summary>
    public void LogJob(string title, string state, string logFile) =>
        Log($"{title} {state}. Log: {logFile}");

    public void Dispose()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _writer?.Dispose();
                _writer = null;
            }
        }
        GC.SuppressFinalize(this);
    }
}
