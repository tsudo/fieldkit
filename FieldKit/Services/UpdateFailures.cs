using System.Text.Json;

namespace FieldKit.Services;

/// <summary>
/// Remembers app updates that failed, per package and target version, in
/// update-failures.json in the kit folder. OBS failed with the same installer
/// exit code on two runs and FieldKit offered it again each time as if it were
/// new; after two failures for the same version the update is marked as needing
/// a manual install and "Update all" leaves it out.
/// </summary>
public sealed class UpdateFailures
{
    public sealed record Entry(string Version, int Count, string LastMessage, DateTime LastFailed);

    internal const int RepeatThreshold = 2;
    private const string FileName = "update-failures.json";
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly Dictionary<string, Entry> _entries;

    private UpdateFailures(string? path, Dictionary<string, Entry> entries)
    {
        _path = path;
        _entries = entries;
    }

    internal static UpdateFailures InMemory() => new(null, new(StringComparer.OrdinalIgnoreCase));

    /// <summary>Loads the file. A missing, linked or unreadable file starts an empty record; the problem is logged.</summary>
    public static UpdateFailures Load(Logger logger)
    {
        if (AppPaths.IsTemporaryRoot) return InMemory();
        var path = Path.Combine(AppPaths.Root, FileName);
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path))
            {
                if (AppPaths.IsReparsePoint(path))
                {
                    logger.Log($"Ignored {path}: it is a link.", "WARN");
                    return new(null, entries);
                }
                var saved = JsonSerializer.Deserialize<Dictionary<string, Entry?>>(File.ReadAllText(path), Format);
                var skipped = 0;
                foreach (var (id, entry) in saved ?? [])
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Version) || entry.Count < 1)
                    {
                        skipped++;
                        continue;
                    }
                    entries[id] = entry with { LastMessage = entry.LastMessage ?? "" };
                }
                if (skipped > 0) logger.Log($"Ignored {skipped} unreadable entries in {path}.", "WARN");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Not saved back this session: a passing read error must not erase the history.
            logger.Log($"Could not read {path}, so earlier update failures are not counted this time: {ex.Message}", "WARN");
            return new(null, entries);
        }
        return new(path, entries);
    }

    /// <summary>The failure record when this exact version has failed at least twice; otherwise null.</summary>
    public Entry? Repeated(string id, string version) =>
        _entries.TryGetValue(id, out var entry) && entry.Count >= RepeatThreshold
        && entry.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
            ? entry
            : null;

    /// <summary>
    /// Records one result. Success clears the package. A failure the user caused
    /// or can fix by closing the app (stopped, app in use) is not counted.
    /// </summary>
    public void Record(string id, string version, WingetOutcome outcome)
    {
        if (outcome.Succeeded)
        {
            _entries.Remove(id);
            return;
        }
        if (outcome.Transient || !CountsTowardRepeat(outcome.ExitCode)) return;

        var count = _entries.TryGetValue(id, out var previous)
                    && previous.Version.Equals(version, StringComparison.OrdinalIgnoreCase)
            ? previous.Count + 1
            : 1;
        _entries[id] = new Entry(version, count, outcome.Message, DateTime.Now);
    }

    internal static bool CountsTowardRepeat(int exitCode) =>
        exitCode is not (-1) && exitCode != unchecked((int)0x8A15010C) && exitCode != unchecked((int)0x8A150101);

    public void Save(Logger logger)
    {
        if (_path is null) return;
        var staging = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(_entries, Format));
            File.Move(staging, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log($"Could not save update failures to {_path}: {ex.Message}", "WARN");
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Log($"Could not remove {staging}: {ex.Message}", "WARN");
            }
        }
    }
}
