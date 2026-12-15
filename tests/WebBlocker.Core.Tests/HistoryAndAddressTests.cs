using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class AddressBarTests
{
    [Theory]
    [InlineData("reddit.com/r/all", "reddit.com")]               // Chrome hides the scheme
    [InlineData("https://www.youtube.com/watch?v=1", "www.youtube.com")]   // Opera shows it
    [InlineData("portal.example.edu", "portal.example.edu")]           // Firefox trims it
    [InlineData("HTTP://Example.COM:8080/x", "example.com")]
    [InlineData("example.com:3000/path", "example.com")]
    public void ExtractsHost(string value, string expected) =>
        Assert.Equal(expected, DomainName.HostFromAddressBar(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("how to cook rice")]        // a search being typed
    [InlineData("chrome://settings/help")]
    [InlineData("about:blank")]
    [InlineData("opera://startpage")]
    [InlineData("file:///C:/x.html")]
    [InlineData("localhost:3000")]
    [InlineData("192.168.1.1")]
    public void IgnoresNonWebPages(string? value) =>
        Assert.Null(DomainName.HostFromAddressBar(value));

    [Theory]
    [InlineData("reddit.com", "reddit.com", true)]
    [InlineData("old.reddit.com", "reddit.com", true)]
    [InlineData("notreddit.com", "reddit.com", false)]
    [InlineData("reddit.com.evil.net", "reddit.com", false)]
    public void MatchesSubdomains(string host, string domain, bool expected) =>
        Assert.Equal(expected, DomainName.IsSameOrSubdomain(host, domain));
}

public class HistoryStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "wb-hist-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public void SumsTimeByHostSinceAGivenMoment()
    {
        var t = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        using (var db = new HistoryStore(_path))
        {
            db.Record(new Visit(t.AddDays(-1), t.AddDays(-1).AddMinutes(5), "Chrome", "reddit.com", "reddit.com", "old"));
            db.Record(new Visit(t, t.AddMinutes(2), "Chrome", "reddit.com", "reddit.com/r/a", "a"));
            db.Record(new Visit(t.AddMinutes(3), t.AddMinutes(4), "Firefox", "reddit.com", "reddit.com/r/b", "b"));
            db.Record(new Visit(t.AddMinutes(5), t.AddMinutes(5).AddSeconds(30), "Opera", "youtube.com", "https://youtube.com", "yt"));
        }

        using var reopened = new HistoryStore(_path);
        var byHost = reopened.TimeByHostSince(t);

        Assert.Equal(TimeSpan.FromMinutes(3), byHost["reddit.com"]);
        Assert.Equal(TimeSpan.FromSeconds(30), byHost["youtube.com"]);

        var visits = reopened.VisitsSince(t);
        Assert.Equal(3, visits.Count);
        Assert.Equal("Firefox", visits[1].Browser);
        Assert.Equal(t.AddMinutes(3), visits[1].StartUtc);
    }

    [Fact]
    public void LocalDayStartsAt6AM()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        // 03:00 UTC Dec 15 = 10 pm Eastern Dec 14, so the day started at 6 AM Eastern = 11:00 UTC Dec 14.
        Assert.Equal(new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc),
            LocalDay.StartUtc(new DateTime(2026, 12, 15, 3, 0, 0, DateTimeKind.Utc), eastern));

        // 2 AM Eastern Dec 15 still belongs to Dec 14's day...
        var twoAm = new DateTime(2026, 12, 15, 7, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateOnly(2026, 12, 14), LocalDay.Of(twoAm, eastern));
        Assert.Equal(new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc), LocalDay.StartUtc(twoAm, eastern));
        // ...and 6 AM starts Dec 15's.
        Assert.Equal(new DateOnly(2026, 12, 15), LocalDay.Of(new DateTime(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc), eastern));
    }
}
