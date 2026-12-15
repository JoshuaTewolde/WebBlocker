using System.Text.Json;

namespace WebBlocker.Core;

/// <summary>A loosening that has passed its challenge and is waiting out the delay.</summary>
public sealed class PendingChange
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime ActivateAtUtc { get; set; }
    public PipeRequest Request { get; set; } = new(Commands.Status);
}

/// <summary>The service's moving parts, kept in C:\ProgramData\WebBlocker\state.json.</summary>
public sealed class BlockState
{
    /// <summary>Limited sites whose daily time is used up, and when that ends (the next day's start, 6 AM).</summary>
    public Dictionary<string, DateTime> LimitReachedUntilUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sites temporarily unlocked, and when the unlock ends.</summary>
    public Dictionary<string, DateTime> UnlockedUntilUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<PendingChange> Pending { get; set; } = [];

    public IReadOnlyList<string> LimitReached(DateTime nowUtc) => Active(LimitReachedUntilUtc, nowUtc);

    public IReadOnlyList<string> Unlocked(DateTime nowUtc) => Active(UnlockedUntilUtc, nowUtc);

    /// <summary>Drops limit blocks and unlocks that have run out. Returns true if any did.</summary>
    public bool Expire(DateTime nowUtc) => Expire(LimitReachedUntilUtc, nowUtc) | Expire(UnlockedUntilUtc, nowUtc);

    /// <summary>Takes the pending changes that are due out of the list.</summary>
    public List<PendingChange> TakeDue(DateTime nowUtc)
    {
        var due = Pending.Where(p => p.ActivateAtUtc <= nowUtc).OrderBy(p => p.ActivateAtUtc).ToList();
        Pending.RemoveAll(p => p.ActivateAtUtc <= nowUtc);
        return due;
    }

    private static IReadOnlyList<string> Active(Dictionary<string, DateTime> map, DateTime nowUtc) =>
        map.Where(kv => kv.Value > nowUtc).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();

    private static bool Expire(Dictionary<string, DateTime> map, DateTime nowUtc)
    {
        var done = map.Where(kv => kv.Value <= nowUtc).Select(kv => kv.Key).ToList();
        foreach (var d in done) map.Remove(d);
        return done.Count > 0;
    }

    /// <summary>When the next day starts (6 AM local) after <paramref name="nowUtc"/>, in UTC.</summary>
    public static DateTime NextDayStartUtc(DateTime nowUtc, TimeZoneInfo zone) =>
        LocalDay.StartUtc(nowUtc, zone, daysAhead: 1);
}

public sealed class StateStore(string path)
{
    public static string DefaultPath => System.IO.Path.Combine(AppPaths.SharedDir, "state.json");

    public string Path { get; } = path;

    public BlockState Load()
    {
        var s = JsonFiles.Load<BlockState>(Path);
        // Deserializing loses the case-insensitive comparer; put it back.
        s.LimitReachedUntilUtc = new(s.LimitReachedUntilUtc, StringComparer.OrdinalIgnoreCase);
        s.UnlockedUntilUtc = new(s.UnlockedUntilUtc, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    public void Save(BlockState state) => JsonFiles.Save(Path, state);
}

/// <summary>Something worth showing on the dashboard: unlocks, loosened rules, limits reached.</summary>
public sealed record BlockEvent(DateTime TimeUtc, string Kind, string? Domain, string Detail);

public static class EventKinds
{
    public const string ChallengePassed = "challenge-passed";
    public const string ChangeApplied = "change-applied";
    public const string UnlockStarted = "unlock-started";
    public const string UnlockEnded = "unlock-ended";
    public const string Cancelled = "cancelled";
    public const string LimitReached = "limit-reached";
    public const string Synced = "synced";
}

/// <summary>Append-only log, one JSON object per line (C:\ProgramData\WebBlocker\events.jsonl).</summary>
public sealed class EventLog(string path)
{
    public static string DefaultPath => System.IO.Path.Combine(AppPaths.SharedDir, "events.jsonl");

    public string Path { get; } = path;

    public void Write(BlockEvent e)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        File.AppendAllText(Path, JsonSerializer.Serialize(e, JsonFiles.Compact) + Environment.NewLine);
    }

    public IReadOnlyList<BlockEvent> ReadSince(DateTime sinceUtc)
    {
        if (!File.Exists(Path)) return [];
        var list = new List<BlockEvent>();
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<BlockEvent>(line, JsonFiles.Compact) is { } e && e.TimeUtc >= sinceUtc)
                    list.Add(e);
            }
            catch (JsonException) { /* skip a damaged line */ }
        }
        return list;
    }
}
