namespace FieldKit.Services;

public sealed class UpdateScan
{
    internal IReadOnlyList<WindowsPackage> WindowsPackages { get; set; } = [];
    public IReadOnlyList<string> WindowsTitles => WindowsPackages.Select(p => p.Title).ToList();
    public IReadOnlyList<WingetUpgrade> Apps { get; internal set; } = [];
    /// <summary>Package IDs whose offered version failed on the last two runs, with the last result.</summary>
    public IReadOnlyDictionary<string, string> RepeatFailures { get; internal set; } = new Dictionary<string, string>();
    public string? WindowsProblem { get; internal set; }
    public string? AppsProblem { get; internal set; }
    public string? HistoryProblem { get; internal set; }
    public bool RestartPending { get; internal set; }
    public DateTime CheckedAt { get; internal set; }
}

/// <summary>The GUI and command line use the same discovery, install and history paths.</summary>
public sealed class UpdateService(Logger logger)
{
    private const string WindowsSource = "Windows Update";
    private const string AppsSource = "App updates (winget)";

    public async Task<UpdateScan> ScanAsync(bool windows, bool apps, CancellationToken ct)
    {
        using var log = logger.CreateUpdateLog();
        logger.LogJob("Check for updates", "started", log.LogFilePath);
        var started = DateTime.Now;
        var scan = new UpdateScan();
        var items = new List<RunItem>();
        var stopped = false;
        async Task ScanWindows()
        {
            try
            {
                log.Log("Checking Windows Update...");
                scan.WindowsPackages = await Task.Run(new WindowsUpdates().Scan, ct)
                    .WaitAsync(TimeSpan.FromMinutes(5), ct);
                foreach (var title in scan.WindowsTitles) log.Log($"Pending Windows update: {title}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                scan.WindowsProblem = ex is TimeoutException ? "Windows Update did not respond within five minutes." : ex.Message;
            }
        }
        async Task ScanApps()
        {
            try
            {
                var preferences = UpdatePreferences.Load();
                log.Log("Checking winget for app updates...");
                var (found, problem) = await new WingetService(log).ListUpgradesAsync(ct);
                scan.Apps = found.Where(app => !preferences.IsSkipped(app.Id))
                    .DistinctBy(app => app.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(app => app with { Name = WingetService.CleanName(app.Name, app.InstalledVersion) })
                    .ToList();
                scan.AppsProblem = problem;
                var failures = UpdateFailures.Load(log);
                var repeated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var app in scan.Apps)
                {
                    log.Log($"Pending app update: {app.Id} {WingetService.FormatInstalledVersion(app.InstalledVersion)} → {app.AvailableVersion}");
                    if (failures.Repeated(app.Id, app.AvailableVersion) is { } entry)
                    {
                        repeated[app.Id] = entry.LastMessage;
                        log.Log($"  {app.Id} {app.AvailableVersion} has failed {entry.Count} times. Last result: {entry.LastMessage}", "WARN");
                    }
                }
                scan.RepeatFailures = repeated;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { scan.AppsProblem = ex.Message; }
        }
        try
        {
            await Task.WhenAll(windows ? ScanWindows() : Task.CompletedTask, apps ? ScanApps() : Task.CompletedTask);
            scan.RestartPending = SystemInfo.HasPendingReboot();
            if (windows) items.Add(ScanResult(WindowsSource, scan.WindowsTitles.Count, scan.WindowsProblem));
            if (apps) items.Add(ScanResult(AppsSource, scan.Apps.Count, scan.AppsProblem));
            return scan;
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            items.Add(new("Update check", "Skipped", "Stopped before the check completed."));
            throw;
        }
        finally
        {
            scan.CheckedAt = DateTime.Now;
            var history = Finish("Check for updates", started, items, true, stopped, scan.RestartPending, log);
            scan.HistoryProblem = history.Items.LastOrDefault(i => i.Name == "Update history")?.Summary;
        }
    }

    private static RunItem ScanResult(string source, int count, string? problem) =>
        new(source, problem is null ? "Success" : "Error",
            problem is null ? $"{count} eligible update(s)." : $"{count} confirmed. {problem}");

    public async Task<RunSummary> ApplyAsync(UpdateScan scan, bool windows, IReadOnlyCollection<string> appIds,
        CancellationToken ct, bool includeApps = false)
    {
        using var log = logger.CreateUpdateLog();
        logger.LogJob("Install updates", "started", log.LogFilePath);
        var started = DateTime.Now;
        var items = new List<RunItem>();
        bool reboot = scan.RestartPending, stopped = false;
        void Record(RunItem item)
        {
            items.Add(item);
            log.Log($"{item.Name}: {item.Summary}", item.State == "Error" ? "ERROR" : "INFO");
        }
        try
        {
            if (scan.HistoryProblem is not null) Record(new("Update history", "Error", scan.HistoryProblem));
            using var lease = AcquireLease();
            ct.ThrowIfCancellationRequested();
            if (windows)
            {
                if (scan.WindowsProblem is not null) Record(new(WindowsSource, "Error", scan.WindowsProblem));
                else if (scan.WindowsPackages.Count == 0) Record(new(WindowsSource, "Success", "No eligible updates."));
                else
                {
                    try
                    {
                        await Task.Run(() => new WindowsUpdates().Install(scan.WindowsPackages, Record,
                            () => reboot = true, log, ct), ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Record(new(WindowsSource, "Error", ex.Message));
                    }
                }
            }
            else if (scan.WindowsPackages.Count > 0)
            {
                Record(new(WindowsSource, "Skipped", $"Not selected: {scan.WindowsPackages.Count} Windows update(s) left for later."));
            }
            if (includeApps || appIds.Count > 0)
            {
                if (scan.AppsProblem is not null) Record(new(AppsSource, "Error", scan.AppsProblem));
                else if (appIds.Count == 0) Record(new(AppsSource, "Success", "No eligible app updates."));
                var preferences = UpdatePreferences.Load();
                var failures = UpdateFailures.Load(log);
                var winget = new WingetService(log);
                try
                {
                    foreach (var app in SelectApps(scan.Apps, appIds))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (preferences.IsSkipped(app.Id))
                        {
                            Record(new(app.Name, "Skipped", $"{app.Id} is excluded in config.json."));
                            continue;
                        }
                        // "Update all" leaves out what keeps failing; picking it by hand still runs it.
                        if (includeApps && scan.RepeatFailures.TryGetValue(app.Id, out var last))
                        {
                            Record(new(app.Name, "Skipped",
                                $"Failed {UpdateFailures.RepeatThreshold} times for version {app.AvailableVersion}: {last} Install it manually, or select it to try again."));
                            continue;
                        }
                        try
                        {
                            log.Log($"Upgrading {app.Name} [{app.Id}] {WingetService.FormatInstalledVersion(app.InstalledVersion)} → {app.AvailableVersion}");
                            var outcome = await winget.UpgradeAsync(app.Id, ct);
                            failures.Record(app.Id, app.AvailableVersion, outcome);
                            failures.Save(log); // Each result is kept even if the run ends abruptly.
                            reboot |= outcome.Message.Contains("Restart", StringComparison.Ordinal);
                            var message = outcome.Succeeded && outcome.Message.StartsWith("Updated", StringComparison.Ordinal)
                                ? $"{outcome.Message}: {WingetService.FormatInstalledVersion(app.InstalledVersion)} → {app.AvailableVersion}"
                                : outcome.Message;
                            Record(new(app.Name, outcome.Succeeded ? "Success" : "Error", message));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Record(new(app.Name, "Error", ex.Message));
                        }
                    }
                }
                finally { failures.Save(log); }
            }
            foreach (var app in NotRequested(scan.Apps, appIds, includeApps))
                Record(new(app.Name, "Skipped", $"Not selected: {app.Id} {WingetService.FormatInstalledVersion(app.InstalledVersion)} → {app.AvailableVersion}"));
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            Record(new("Updates", "Skipped", "Stopped before the run completed. Check again for remaining updates."));
        }
        catch (Exception ex) { Record(new("Updates", "Error", ex.Message)); }
        return Finish("Install updates", started, items, false, stopped, reboot, log);
    }

    internal static IReadOnlyList<WingetUpgrade> SelectApps(IReadOnlyList<WingetUpgrade> found, IReadOnlyCollection<string> requested)
    {
        var ids = requested.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = found.Where(app => ids.Remove(app.Id)).ToList();
        if (ids.Count != 0)
            throw new InvalidOperationException($"Package was not in this update check: {string.Join(", ", ids)}");
        return selected;
    }

    /// <summary>App updates the check found that this run was not asked to install.</summary>
    internal static IReadOnlyList<WingetUpgrade> NotRequested(IReadOnlyList<WingetUpgrade> found,
        IReadOnlyCollection<string> requested, bool includeAll)
    {
        if (includeAll) return [];
        var ids = requested.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return found.Where(app => !ids.Contains(app.Id)).ToList();
    }

    private static FileStream AcquireLease()
    {
        if (AppPaths.IsTemporaryRoot)
            throw new InvalidOperationException("A permanent FieldKit folder is required to coordinate update runs.");
        try
        {
            return new FileStream(Path.Combine(AppPaths.Root, ".update-running.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            throw new InvalidOperationException("Another FieldKit update run is already active on this PC.", ex);
        }
    }

    private RunSummary Finish(string title, DateTime started, IReadOnlyList<RunItem> items,
        bool preview, bool stopped, bool reboot, Logger log)
    {
        var result = FinishRun(title, started, items, preview, stopped, reboot, log);
        logger.LogJob(title, $"finished: {result.CountsText}", log.LogFilePath);
        return result;
    }

    private static RunSummary FinishRun(string title, DateTime started, IReadOnlyList<RunItem> items,
        bool preview, bool stopped, bool reboot, Logger log)
    {
        var summary = new RunSummary("Updates", title, started, DateTime.Now,
            items.Count(i => i.State == "Success"), items.Count(i => i.State == "Warning"),
            items.Count(i => i.State == "Error"), items.Count(i => i.State == "Skipped"),
            preview, stopped, reboot, null, null, log.LogFilePath, items);
        log.LogSummary(summary);
        if (log.WriteFailed)
            summary = WithHistoryError(summary, $"Could not write the full update log to {log.LogFilePath}.");
        if (!RunHistory.Save(summary, log))
            summary = WithHistoryError(summary, "Could not save this run in update history.");
        try { UpdatePreferences.Load().PruneUpdateLogs(AppPaths.Logs); }
        catch (Exception ex) { log.Log($"Could not apply update-log retention: {ex.Message}", "WARN"); }
        return summary;
    }

    private static RunSummary WithHistoryError(RunSummary run, string problem) =>
        run with { Error = run.Error + 1, Items = [.. run.Items, new("Update history", "Error", problem)] };
}
