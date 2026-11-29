using System.Text.Json;
using System.Text.Json.Serialization;

namespace FieldKit.Services;

public sealed record RunItem(string Name, string State, string Summary);

/// <summary>What one job did, written beside the log so the Reports page can list past runs.</summary>
public sealed record RunSummary(
    string Kind,
    string Title,
    DateTime Started,
    DateTime Finished,
    int Success,
    int Warning,
    int Error,
    int Skipped,
    bool Preview,
    bool Stopped,
    bool RebootRecommended,
    double? FreeGbBefore,
    double? FreeGbAfter,
    string LogFile,
    IReadOnlyList<RunItem> Items)
{
    [JsonIgnore]
    public TimeSpan Duration => Finished - Started;

    [JsonIgnore]
    public string CountsText
    {
        get
        {
            var parts = new List<string>();
            if (Success > 0) parts.Add($"{Success} done");
            if (Warning > 0) parts.Add($"{Warning} to check");
            if (Error > 0) parts.Add($"{Error} failed");
            if (Skipped > 0) parts.Add($"{Skipped} skipped");
            return parts.Count == 0 ? "Nothing ran" : string.Join(", ", parts);
        }
    }

    [JsonIgnore]
    public string Tone => Error > 0 ? "Error" : Warning > 0 || Stopped ? "Warn" : "Ok";

    public string ToLogText() => string.Concat(ToLogLines().Select(line => line.Text + Environment.NewLine));

    /// <summary>
    /// The summary block with a level per line. Only the rows that failed or need
    /// checking carry ERROR or WARN, so filtering a log by level finds them and
    /// not the "Started:" and "Elapsed:" lines around them.
    /// </summary>
    public IReadOnlyList<(string Text, string Level)> ToLogLines()
    {
        var lines = new List<(string, string)>
        {
            ($"{Title}: {(Stopped ? "stopped early" : Preview ? "preview complete" : "complete")}", "INFO"),
            ($"  Started:   {Started:yyyy-MM-dd HH:mm:ss}", "INFO"),
            ($"  Finished:  {Finished:yyyy-MM-dd HH:mm:ss}", "INFO"),
            ($"  Elapsed:   {RowViewModel.FormatClock(Duration)}", "INFO"),
            ($"  Result:    {CountsText}", "INFO")
        };
        foreach (var item in Items)
            lines.Add(($"    - {item.Name}: {item.State} - {item.Summary}", LevelFor(item.State)));
        if (FreeGbBefore is { } before && FreeGbAfter is { } after)
            lines.Add(($"  System drive: {before:F2} GB -> {after:F2} GB ({after - before:+0.00;-0.00;0.00} GB)", "INFO"));
        if (RebootRecommended)
            lines.Add(("  Restart the PC before relying on repair results.", "WARN"));
        return lines;
    }

    internal static string LevelFor(string state) => state switch
    {
        "Error" => "ERROR",
        "Warning" => "WARN",
        "Success" => "OK",
        _ => "INFO"
    };
}

public static class RunHistory
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Saves the summary as JSON in the log folder. Returns false and logs if it cannot.</summary>
    public static bool Save(RunSummary summary, Logger logger)
    {
        try
        {
            var name = $"run-{summary.Started:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}-{Slug(summary.Kind)}.json";
            var destination = Path.Combine(AppPaths.Logs, name);
            var staging = destination + ".tmp";
            try
            {
                File.WriteAllText(staging, Serialize(summary));
                File.Move(staging, destination);
            }
            finally { File.Delete(staging); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log($"Could not save the run summary for the Reports page: {ex.Message}", "WARN");
            return false;
        }
    }

    /// <summary>Newest first. Files that cannot be read are counted, not thrown.</summary>
    public static (IReadOnlyList<RunSummary> Runs, int Unreadable) LoadAll()
    {
        var runs = new List<RunSummary>();
        var unreadable = 0;

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(AppPaths.Logs, "run-*.json").ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (runs, 0); }

        foreach (var file in files)
        {
            try
            {
                var run = Deserialize(File.ReadAllText(file));
                if (run is not null) runs.Add(run);
                else unreadable++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable++;
            }
        }

        return (runs.OrderByDescending(run => run.Started).ToList(), unreadable);
    }

    internal static string Serialize(RunSummary summary) => JsonSerializer.Serialize(summary, Options);

    internal static RunSummary? Deserialize(string json) => JsonSerializer.Deserialize<RunSummary>(json);

    private static string Slug(string value) =>
        new(value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
}
