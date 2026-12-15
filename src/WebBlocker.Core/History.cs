using System.Globalization;
using Microsoft.Data.Sqlite;

namespace WebBlocker.Core;

/// <summary>Time spent with one page in front, in one browser window.</summary>
public sealed record Visit(DateTime StartUtc, DateTime EndUtc, string Browser, string Host, string Url, string Title)
{
    public TimeSpan Duration => EndUtc - StartUtc;
}

public interface IHistorySink
{
    void Record(Visit visit);
}

/// <summary>Browsing history in a SQLite file (by default %LOCALAPPDATA%\WebBlocker\history.db).</summary>
public sealed class HistoryStore : IHistorySink, IDisposable
{
    public static string DefaultPath => Path.Combine(AppPaths.UserDir, "history.db");

    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();

    public HistoryStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS visits (
                id        INTEGER PRIMARY KEY,
                start_utc TEXT NOT NULL,
                end_utc   TEXT NOT NULL,
                seconds   REAL NOT NULL,
                browser   TEXT NOT NULL,
                host      TEXT NOT NULL,
                url       TEXT NOT NULL,
                title     TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS visits_start ON visits(start_utc);
            CREATE INDEX IF NOT EXISTS visits_host  ON visits(host);
            """);
    }

    public void Record(Visit v)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO visits (start_utc, end_utc, seconds, browser, host, url, title)
                VALUES ($s, $e, $sec, $b, $h, $u, $t)
                """;
            cmd.Parameters.AddWithValue("$s", Iso(v.StartUtc));
            cmd.Parameters.AddWithValue("$e", Iso(v.EndUtc));
            cmd.Parameters.AddWithValue("$sec", v.Duration.TotalSeconds);
            cmd.Parameters.AddWithValue("$b", v.Browser);
            cmd.Parameters.AddWithValue("$h", v.Host);
            cmd.Parameters.AddWithValue("$u", v.Url);
            cmd.Parameters.AddWithValue("$t", v.Title);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Total time per host for visits that started at or after <paramref name="sinceUtc"/>.</summary>
    public Dictionary<string, TimeSpan> TimeByHostSince(DateTime sinceUtc)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT host, SUM(seconds) FROM visits WHERE start_utc >= $since GROUP BY host";
            cmd.Parameters.AddWithValue("$since", Iso(sinceUtc));
            using var r = cmd.ExecuteReader();
            var result = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
            while (r.Read()) result[r.GetString(0)] = TimeSpan.FromSeconds(r.GetDouble(1));
            return result;
        }
    }

    public IReadOnlyList<Visit> VisitsSince(DateTime sinceUtc)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT start_utc, end_utc, browser, host, url, title FROM visits
                WHERE start_utc >= $since ORDER BY start_utc
                """;
            cmd.Parameters.AddWithValue("$since", Iso(sinceUtc));
            using var r = cmd.ExecuteReader();
            var list = new List<Visit>();
            while (r.Read())
                list.Add(new Visit(Parse(r.GetString(0)), Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
            return list;
        }
    }

    public void Dispose() => _db.Dispose();

    // Fixed-width ISO 8601 in UTC, so text comparison in SQL matches time order.
    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTime Parse(string s) =>
        DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

/// <summary>
/// WebBlocker's days start at 6 AM, not midnight: time after midnight still counts toward
/// the evening before, and used-up limits come back at 6 AM. (Same as the phone app's Day.kt.)
/// </summary>
public static class LocalDay
{
    public const int StartHour = 6;
    public const string StartText = "6 AM";

    /// <summary>Which day <paramref name="utc"/> belongs to (named by the date it starts on).</summary>
    public static DateOnly Of(DateTime utc, TimeZoneInfo? zone = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone ?? TimeZoneInfo.Local).AddHours(-StartHour));

    /// <summary>
    /// The UTC instant the current day started (6 AM local), or with <paramref name="daysAhead"/>,
    /// the start of a day that many days later/earlier.
    /// </summary>
    public static DateTime StartUtc(DateTime nowUtc, TimeZoneInfo? zone = null, int daysAhead = 0)
    {
        zone ??= TimeZoneInfo.Local;
        var start = DateTime.SpecifyKind(Of(nowUtc, zone).AddDays(daysAhead).ToDateTime(new TimeOnly(StartHour, 0)), DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(start)) start = start.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(start, zone);
    }
}
