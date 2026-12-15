using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

internal sealed class ListSink : IHistorySink
{
    public List<Visit> Visits { get; } = [];
    public void Record(Visit visit) => Visits.Add(visit);
}

public class TrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Active = TimeSpan.FromSeconds(1);

    private readonly ListSink _sink = new();
    private readonly Tracker _tracker;

    public TrackerTests()
    {
        _tracker = new Tracker(_sink, TimeZoneInfo.Utc);
        _tracker.SeedUsage(DateOnly.FromDateTime(T0), new Dictionary<string, TimeSpan>());
    }

    private static BrowserSnapshot Page(string address, nint window = 1, bool typing = false) =>
        new(window, "Chrome", address, "title", typing);

    private static RuleSet Rules(params BlockRule[] rules)
    {
        var set = new RuleSet();
        set.Sites.AddRange(rules);
        return set;
    }

    /// <summary>Ticks once a second for <paramref name="seconds"/> seconds starting at <paramref name="start"/>.</summary>
    private List<TrackerAction> Run(DateTime start, int seconds, BrowserSnapshot? snap, TimeSpan? idle = null)
    {
        var actions = new List<TrackerAction>();
        for (var i = 0; i < seconds; i++)
            actions.AddRange(_tracker.Tick(start.AddSeconds(i), snap, idle ?? Active));
        return actions;
    }

    [Fact]
    public void RecordsTimeOnEachPage()
    {
        Run(T0, 11, Page("reddit.com/r/all"));              // 10 s of reddit
        Run(T0.AddSeconds(11), 6, Page("https://news.ycombinator.com/"));   // then 5 s of HN
        _tracker.Flush();

        Assert.Equal(2, _sink.Visits.Count);
        Assert.Equal("reddit.com", _sink.Visits[0].Host);
        Assert.Equal(TimeSpan.FromSeconds(10), _sink.Visits[0].Duration);
        Assert.Equal("news.ycombinator.com", _sink.Visits[1].Host);
        Assert.Equal(TimeSpan.FromSeconds(5), _sink.Visits[1].Duration);
        Assert.Equal(TimeSpan.FromSeconds(10), _tracker.UsageByHost["reddit.com"]);
    }

    [Fact]
    public void SplitsLongVisitsAndKeepsUsageExact()
    {
        Run(T0, 151, Page("youtube.com/watch?v=x"));       // 150 s
        _tracker.Flush();

        Assert.True(_sink.Visits.Count >= 3);
        Assert.Equal(TimeSpan.FromSeconds(150), _sink.Visits.Aggregate(TimeSpan.Zero, (s, v) => s + v.Duration));
        Assert.Equal(TimeSpan.FromSeconds(150), _tracker.UsageByHost["youtube.com"]);
    }

    [Fact]
    public void DoesNotCountIdleTimeTypingOrNonBrowsers()
    {
        Run(T0, 10, Page("reddit.com"), idle: TimeSpan.FromMinutes(6));
        Run(T0.AddSeconds(10), 10, Page("reddit.com", typing: true));
        Run(T0.AddSeconds(20), 10, null);
        Run(T0.AddSeconds(30), 10, Page("chrome://settings"));
        _tracker.Flush();

        Assert.Empty(_sink.Visits);
        Assert.Empty(_tracker.UsageByHost);
    }

    [Fact]
    public void DoesNotCountGapsLikeSleep()
    {
        _tracker.Tick(T0, Page("reddit.com"), Active);
        _tracker.Tick(T0.AddSeconds(1), Page("reddit.com"), Active);
        _tracker.Tick(T0.AddMinutes(30), Page("reddit.com"), Active);   // laptop slept
        _tracker.Tick(T0.AddMinutes(30).AddSeconds(1), Page("reddit.com"), Active);
        _tracker.Flush();

        Assert.Equal(TimeSpan.FromSeconds(2), _tracker.UsageByHost["reddit.com"]);
    }

    [Fact]
    public void ClosesBlockedTabAfterTwoMatchingTicks()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "reddit.com" }), []);

        var first = _tracker.Tick(T0, Page("old.reddit.com/r/x"), Active);
        var second = _tracker.Tick(T0.AddSeconds(1), Page("old.reddit.com/r/x"), Active);

        Assert.Empty(first);
        var close = Assert.IsType<CloseTab>(Assert.Single(second));
        Assert.Equal("old.reddit.com", close.Host);
        Assert.Contains("blocked", close.Reason);
    }

    [Fact]
    public void WaitsAfterClosingBeforeClosingAgain()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "reddit.com" }), []);
        Run(T0, 2, Page("reddit.com"));                      // closes at T0+1

        var during = Run(T0.AddSeconds(2), 1, Page("reddit.com/new"));
        Assert.DoesNotContain(during, a => a is CloseTab);
    }

    [Fact]
    public void NeverClosesWhileTypingOrOnAllowedSites()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "reddit.com" }, new BlockRule { Domain = "x.com", Enabled = false }), []);

        Assert.Empty(Run(T0, 5, Page("reddit.com", typing: true)));
        Assert.Empty(Run(T0.AddSeconds(5), 5, Page("notreddit.com")));
        Assert.Empty(Run(T0.AddSeconds(10), 5, Page("x.com")));
    }

    [Fact]
    public void ResetsPendingCloseWhenTabChanges()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "reddit.com" }), []);

        _tracker.Tick(T0, Page("reddit.com/a"), Active);
        var actions = _tracker.Tick(T0.AddSeconds(1), Page("reddit.com/b"), Active);   // different page: not yet
        Assert.Empty(actions);
    }

    [Fact]
    public void WarnsThenReportsWhenLimitIsUsedUp()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 10 }), []);

        var actions = Run(T0, 10 * 60 + 2, Page("youtube.com/watch?v=x"));

        var notes = actions.OfType<Notify>().Select(n => n.Title).ToList();
        Assert.Equal(["5 minutes left", "1 minute left", "Time's up"], notes);
        Assert.Equal("youtube.com", Assert.Single(actions.OfType<ReportLimitReached>()).Domain);
        Assert.Contains("youtube.com", _tracker.LimitReachedDomains);

        // Next ticks close the tab.
        var after = Run(T0.AddSeconds(10 * 60 + 2), 3, Page("youtube.com/watch?v=x"));
        Assert.Contains(after, a => a is CloseTab c && c.Reason.Contains("6 AM"));
    }

    [Fact]
    public void LimitCountsAllSubdomainsAndSeededTime()
    {
        _tracker.SeedUsage(DateOnly.FromDateTime(T0), new Dictionary<string, TimeSpan>
        {
            ["www.youtube.com"] = TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(50),
        });
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 10 }), []);

        var actions = Run(T0, 12, Page("m.youtube.com/watch"));

        Assert.Single(actions.OfType<ReportLimitReached>());
    }

    [Fact]
    public void PlayingAudioKeepsCountingWhileIdle()
    {
        var video = Page("youtube.com/watch?v=x") with { PlayingAudio = true };
        Run(T0, 11, video, idle: TimeSpan.FromMinutes(20));
        _tracker.Flush();

        Assert.Equal(TimeSpan.FromSeconds(10), _tracker.UsageByHost["youtube.com"]);
    }

    [Fact]
    public void UnlockedSitesAreLeftAloneButStillCounted()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "reddit.com" },
                                 new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 1 }), [], ["reddit.com", "youtube.com"]);

        var actions = Run(T0, 70, Page("reddit.com"));
        actions.AddRange(Run(T0.AddSeconds(70), 70, Page("youtube.com")));

        Assert.DoesNotContain(actions, a => a is CloseTab or ReportLimitReached);
        Assert.Equal(TimeSpan.FromSeconds(69), _tracker.UsageByHost["reddit.com"]);

        // When the unlock ends, the used-up limit is reported and the tab closed.
        _tracker.SetPolicy(_rulesWithYoutubeLimit, [], []);
        var after = Run(T0.AddSeconds(140), 3, Page("youtube.com"));
        Assert.Contains(after, a => a is ReportLimitReached);
        Assert.Contains(after, a => a is CloseTab);
    }

    private static readonly RuleSet _rulesWithYoutubeLimit = Rules(new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 1 });

    [Fact]
    public void NewDayResetsUsage()
    {
        _tracker.SetPolicy(Rules(new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 10 }), ["youtube.com"]);
        Run(T0, 5, Page("reddit.com"));

        // Just past midnight is still the same day (days start at 6 AM)...
        _tracker.Tick(new DateTime(2026, 12, 15, 0, 0, 1, DateTimeKind.Utc), Page("reddit.com"), Active);
        Assert.NotEmpty(_tracker.UsageByHost);
        Assert.Contains("youtube.com", _tracker.LimitReachedDomains);

        // ...and 6 AM starts the next one.
        var nextDay = new DateTime(2026, 12, 15, 6, 0, 1, DateTimeKind.Utc);
        _tracker.Tick(nextDay, Page("reddit.com"), Active);

        Assert.Empty(_tracker.UsageByHost);
        Assert.Empty(_tracker.LimitReachedDomains);
        Assert.Single(_sink.Visits);    // yesterday's visit was written out
    }
}
