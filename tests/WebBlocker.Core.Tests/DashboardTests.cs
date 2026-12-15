using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class DashboardTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), "wb-dash-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        foreach (var f in new[] { _db, _db + "-wal", _db + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public void CollectsThirtyDaysByDayHostBrowserAndHour()
    {
        var now = new DateTime(2026, 12, 14, 18, 0, 0, DateTimeKind.Utc);
        using var history = new HistoryStore(_db);
        history.Record(new Visit(now.AddHours(-2), now.AddHours(-2).AddMinutes(10), "Chrome", "www.youtube.com", "youtube.com/x", "</script><b>"));
        history.Record(new Visit(now.AddHours(-1), now.AddHours(-1).AddMinutes(5), "Firefox", "youtube.com", "youtube.com/y", "Y"));
        history.Record(new Visit(now.AddDays(-3), now.AddDays(-3).AddMinutes(1), "Opera", "reddit.com", "reddit.com", "R"));
        history.Record(new Visit(now.AddDays(-40), now.AddDays(-40).AddMinutes(1), "Opera", "old.com", "old.com", "too old"));

        var rules = new RuleSet();
        rules.Sites.Add(new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 30 });
        var events = new[] { new BlockEvent(now.AddMinutes(-30), EventKinds.UnlockStarted, "reddit.com", "Unlocked until 6:15 PM") };

        var data = Dashboard.Collect(history, rules, [], ["youtube.com"], events, now, TimeZoneInfo.Utc);

        Assert.Equal(30, data.Days.Count);
        Assert.Equal("2026-12-14", data.Days[^1]);
        Assert.DoesNotContain("old.com", data.Hosts);
        Assert.Contains("youtube.com", data.Hosts);            // www. folded in
        Assert.DoesNotContain("www.youtube.com", data.Hosts);

        var yt = data.Hosts.IndexOf("youtube.com");
        Assert.Equal(15 * 60, data.HostRows.Where(r => r[0] == 29 && r[1] == yt).Sum(r => r[2]));
        Assert.Equal(3, data.Browsers.Count);
        Assert.Equal(10 * 60, data.HourRows.Single(r => r[0] == 29 && r[1] == 16)[2]);

        var limit = Assert.Single(data.Limits);
        Assert.Equal(15 * 60, limit.UsedSeconds, 0);
        Assert.True(limit.Unlocked);
        Assert.Single(data.Events);
        Assert.Equal(2, data.Recent.Count);

        var html = Dashboard.Render(data);
        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.DoesNotContain("/*DATA*/", html);
        Assert.DoesNotContain("</script><b>", html);           // page titles can't break out of the script
    }
}
