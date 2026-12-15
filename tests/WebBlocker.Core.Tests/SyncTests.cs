using System.Net;
using System.Text;
using System.Text.Json;
using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class SyncCodeAndKeyTests
{
    // Shared with the phone app's SyncCryptoTest: both must derive and open the same.
    internal const string Code = "ABCD-EFGH-JKLM-NPQR";
    internal const string KeyHex = "925f908206e788f7465ba0b1101ce96c0fd3637523d6db287242d55ec5583811";
    internal const string Topic = "wbbf08f3d327c54ab2879a3ced23a6dffd";
    internal const string Sealed = "AQIDBAUGBwgJCgsMSpSp+BLD0fONJAO0nl/3HGlDm145TvEIbc4Tjp1kyCVOFqVrF1yCNKZqDK7y7y5gOv0sJ4gKeSE9FdQ=";

    [Fact]
    public void CodesAreNormalizedAndChecked()
    {
        Assert.Equal("ABCDEFGHJKLMNPQR", SyncCode.Normalize(" abcd efgh-jklm-npqr "));
        Assert.Null(SyncCode.Normalize("ABCD-EFGH-JKLM-NPQ"));      // too short
        Assert.Null(SyncCode.Normalize("ABCD-EFGH-JKLM-NPQ0"));     // 0 isn't used
        Assert.Equal(Code, SyncCode.Format("abcdefghjklmnpqr"));
        var fresh = SyncCode.New();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", fresh);
        Assert.NotEqual(fresh, SyncCode.New());
    }

    [Fact]
    public void KeyAndTopicComeFromTheCode()
    {
        var key = SyncKey.FromCode("abcd efgh jklm npqr");
        Assert.Equal(KeyHex, Convert.ToHexString(key.Key).ToLowerInvariant());
        Assert.Equal(Topic, key.Topic);
    }

    [Fact]
    public void SealAndOpen()
    {
        var key = SyncKey.FromCode(Code);
        Assert.Equal("""{"hello":"phone","n":1}""", key.Open(Sealed));

        var text = string.Concat(Enumerable.Repeat("reddit.com youtube.com ", 200));
        var a = key.Seal(text);
        Assert.NotEqual(a, key.Seal(text));                         // fresh nonce each time
        Assert.Equal(text, key.Open(a));
        Assert.True(a.Length < text.Length / 5);                    // gzip keeps posts small

        Assert.Null(SyncKey.FromCode("ZZZZ-ZZZZ-ZZZZ-ZZZZ").Open(a)); // wrong code
        Assert.Null(key.Open("not base64!"));
        var tampered = Convert.FromBase64String(a); tampered[20] ^= 1;
        Assert.Null(key.Open(Convert.ToBase64String(tampered)));
    }
}

public class SyncMergeTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddDays(1);

    private static BlockRule Site(string d, DateTime? at, int? limit = null, bool enabled = true) =>
        new() { Domain = d, UpdatedUtc = at, DailyLimitMinutes = limit, Enabled = enabled };

    private static RuleSet Set(IEnumerable<BlockRule> sites, IEnumerable<RemovedSite>? removed = null) =>
        new() { Sites = sites.ToList(), Removed = (removed ?? []).ToList() };

    [Fact]
    public void SitesFromBothSidesAreKept()
    {
        var merged = SyncMerge.Merge(Set([Site("a.com", T0)]), [Site("b.com", T0)], [], Now);
        Assert.Equal(["a.com", "b.com"], merged.Sites.Select(s => s.Domain));
    }

    [Fact]
    public void NewerChangeWins()
    {
        var local = Set([Site("youtube.com", T0, limit: 30)]);
        var merged = SyncMerge.Merge(local, [Site("youtube.com", T0.AddMinutes(1), limit: 10)], [], Now);
        Assert.Equal(10, merged.Sites.Single().DailyLimitMinutes);

        merged = SyncMerge.Merge(local, [Site("youtube.com", T0.AddMinutes(-1), limit: 60)], [], Now);
        Assert.Equal(30, merged.Sites.Single().DailyLimitMinutes);
    }

    [Fact]
    public void NewerRemovalWinsAndOlderRemovalDoesNot()
    {
        var local = Set([Site("reddit.com", T0)]);
        var removed = SyncMerge.Merge(local, [], [new RemovedSite("reddit.com", T0.AddMinutes(5))], Now);
        Assert.Empty(removed.Sites);
        Assert.Equal("reddit.com", removed.Removed.Single().Domain);

        var kept = SyncMerge.Merge(local, [], [new RemovedSite("reddit.com", T0.AddMinutes(-5))], Now);
        Assert.Single(kept.Sites);
        Assert.Empty(kept.Removed);
    }

    [Fact]
    public void RulesFromBeforeSyncLoseToAnyRemoval()
    {
        var merged = SyncMerge.Merge(Set([Site("reddit.com", null)]), [], [new RemovedSite("reddit.com", T0)], Now);
        Assert.Empty(merged.Sites);
    }

    [Fact]
    public void SameMomentPicksTheSameOnBothSides()
    {
        var x = Site("youtube.com", T0, limit: 30);
        var y = Site("youtube.com", T0, limit: 60);
        var one = SyncMerge.Merge(Set([x]), [y], [], Now);
        var two = SyncMerge.Merge(Set([y]), [x], [], Now);
        Assert.Equal(SyncMerge.Digest(one), SyncMerge.Digest(two));
    }

    [Fact]
    public void MergingIsStableSoDevicesStopTalking()
    {
        var pc = Set([Site("a.com", T0), Site("b.com", T0.AddHours(1), limit: 20)], [new RemovedSite("c.com", T0)]);
        var phone = Set([Site("c.com", T0.AddHours(-1)), Site("d.com", T0.AddHours(2))]);

        var onPc = SyncMerge.Merge(pc, phone.Sites, phone.Removed, Now);
        var onPhone = SyncMerge.Merge(phone, onPc.Sites, onPc.Removed, Now);
        Assert.Equal(SyncMerge.Digest(onPc), SyncMerge.Digest(onPhone));
        Assert.Equal(SyncMerge.Digest(onPc), SyncMerge.Digest(SyncMerge.Merge(onPc, onPhone.Sites, onPhone.Removed, Now)));
        Assert.Equal(["a.com", "b.com", "d.com"], onPc.Sites.Select(s => s.Domain));
    }

    [Fact]
    public void OldRemovalMarkersAreForgotten()
    {
        var merged = SyncMerge.Merge(Set([], [new RemovedSite("old.com", Now.AddDays(-61))]), [], [], Now);
        Assert.Empty(merged.Removed);
    }

    // The phone app's SyncMergeTest checks the same digest for the same sites.
    [Fact]
    public void DigestMatchesThePhone()
    {
        var set = Set(
            [new BlockRule { Domain = "reddit.com", UpdatedUtc = DateTime.UnixEpoch.AddMilliseconds(1765724400123) },
             new BlockRule { Domain = "youtube.com", DailyLimitMinutes = 30 }],
            [new RemovedSite("x.com", DateTime.UnixEpoch.AddMilliseconds(1765720000000))]);
        Assert.Equal("1D9DDBCB68DAF38B", SyncMerge.Digest(set));
    }

    [Fact]
    public void ReadsThePhonesMessages()
    {
        // As the phone app's SyncJson writes it.
        const string json = """{"v":1,"device":"a1b2c3","name":"Phone (Pixel 8)","sentUtc":"2025-12-14T15:00:00.123Z","sites":[{"domain":"reddit.com","subdomains":["www","m"],"enabled":true,"updatedUtc":"2025-12-14T15:00:00.123Z"},{"domain":"youtube.com","subdomains":["www","m"],"enabled":true,"dailyLimitMinutes":30}],"removed":[{"domain":"x.com","removedUtc":"2025-12-14T13:46:40Z"}]}""";
        var msg = JsonSerializer.Deserialize<SyncMessage>(json, JsonFiles.Compact)!;
        Assert.Equal("Phone (Pixel 8)", msg.Name);
        Assert.Equal("1D9DDBCB68DAF38B", SyncMerge.Digest(msg.Sites, msg.Removed));
        Assert.Equal(DateTimeKind.Utc, msg.Sites[0].UpdatedUtc!.Value.Kind);
    }

    [Fact]
    public void TimesAreKeptToTheMillisecond()
    {
        var precise = T0.AddTicks(1234567);
        var merged = SyncMerge.Merge(Set([Site("a.com", precise)]), [], [], Now);
        Assert.Equal(T0.AddMilliseconds(123), merged.Sites.Single().UpdatedUtc);
    }
}

/// <summary>ServiceCore keeps change times and removal markers, and merges with hosts updated.</summary>
public class ServiceCoreSyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wb-sync-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 14, 15, 0, 0, DateTimeKind.Utc).AddTicks(9999));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    internal ServiceCore Core(string name, FakeClock? clock = null)
    {
        var d = Path.Combine(_dir, name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "hosts"), "");
        var rules = new RulesStore(Path.Combine(d, "rules.json"));
        var set = new RuleSet();
        set.Unlock.DelayMinutes = 0;
        rules.Save(set);
        return new ServiceCore(rules, new StateStore(Path.Combine(d, "state.json")),
            new HostsFileManager(Path.Combine(d, "hosts")), new EventLog(Path.Combine(d, "events.jsonl")),
            clock ?? _clock, TimeZoneInfo.Utc);
    }

    [Fact]
    public void ChangesAreTimedAndRemovalsMarked()
    {
        var core = Core("a");
        var changed = 0;
        core.RulesChanged += () => changed++;

        core.Handle(new PipeRequest(Commands.Add, "reddit.com"));
        Assert.Equal(SyncMerge.Truncate(_clock.Utc), core.CurrentRules().Sites.Single().UpdatedUtc);

        _clock.Advance(TimeSpan.FromMinutes(1));
        var c = core.Handle(new PipeRequest(Commands.Remove, "reddit.com")).Challenge!;
        core.Handle(new PipeRequest(Commands.Confirm, ChallengeId: c.Id, Answer: c.Text));
        var rules = core.CurrentRules();
        Assert.Empty(rules.Sites);
        Assert.Equal("reddit.com", rules.Removed.Single().Domain);
        Assert.Equal(2, changed);

        core.Handle(new PipeRequest(Commands.Add, "reddit.com"));
        Assert.Empty(core.CurrentRules().Removed);
    }

    [Fact]
    public void MergeRemoteUpdatesTheHostsFile()
    {
        var core = Core("b");
        var summary = core.MergeRemote([new BlockRule { Domain = "x.com", UpdatedUtc = _clock.Utc }], [], "Phone");
        Assert.Equal("added x.com", summary);
        Assert.Contains("x.com", core.Hosts.ReadBlocked());
        Assert.Null(core.MergeRemote([new BlockRule { Domain = "x.com", UpdatedUtc = _clock.Utc }], [], "Phone"));
    }
}

/// <summary>Two devices syncing through a pretend ntfy.sh.</summary>
public class SyncManagerTests : IDisposable
{
    private readonly ServiceCoreSyncTests _cores = new();
    private readonly FakeNtfy _ntfy = new();

    public void Dispose() => _cores.Dispose();

    private (ServiceCore Core, SyncManager Sync) Device(string name)
    {
        var core = _cores.Core(name, new FakeClock(DateTime.UtcNow));
        var sync = new SyncManager(core, Path.Combine(Path.GetTempPath(), $"wb-sync-{Guid.NewGuid():N}.json"),
            new HttpClient(_ntfy), "https://ntfy.test") { DeviceName = name };
        return (core, sync);
    }

    [Fact]
    public async Task TwoDevicesEndUpWithTheSameRules()
    {
        var pc = Device("PC");
        var phone = Device("Phone");
        var code = pc.Sync.Handle(new PipeRequest(Commands.SyncNew)).Sync!.Code!;
        Assert.True(phone.Sync.Handle(new PipeRequest(Commands.SyncJoin, Answer: code.ToLowerInvariant())).Ok);

        pc.Core.Handle(new PipeRequest(Commands.Add, "reddit.com"));
        phone.Core.Handle(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));

        await pc.Sync.RunOnceAsync(default);       // PC posts reddit
        await phone.Sync.RunOnceAsync(default);    // phone reads it, merges, posts both
        await pc.Sync.RunOnceAsync(default);       // PC reads phone's

        var a = pc.Core.CurrentRules();
        var b = phone.Core.CurrentRules();
        Assert.Equal(["reddit.com", "youtube.com"], a.Sites.Select(s => s.Domain).Order());
        Assert.Equal(SyncMerge.Digest(a), SyncMerge.Digest(b));
        Assert.Contains("reddit.com", phone.Core.Hosts.ReadBlocked());

        // Quiet once they agree: no more posts.
        var posts = _ntfy.Posts;
        await pc.Sync.RunOnceAsync(default);
        await phone.Sync.RunOnceAsync(default);
        await pc.Sync.RunOnceAsync(default);
        Assert.Equal(posts, _ntfy.Posts);

        // Everything on the wire is encrypted.
        Assert.DoesNotContain(_ntfy.Bodies, body => body.Contains("reddit"));
        Assert.StartsWith("Phone, last heard", pc.Sync.Status("").Sync!.Peers.Single());
    }

    [Fact]
    public async Task ErrorsAreReportedNotThrown()
    {
        var pc = Device("PC");
        pc.Sync.Handle(new PipeRequest(Commands.SyncNew));
        _ntfy.Down = true;
        await pc.Sync.RunOnceAsync(default);
        Assert.NotNull(pc.Sync.Status("").Sync!.LastError);
    }

    private sealed class FakeNtfy : HttpMessageHandler
    {
        private readonly List<(long Time, string Topic, string Body)> _messages = [];
        private long _clock = 1_800_000_000;
        public bool Down { get; set; }
        public int Posts { get; private set; }
        public IEnumerable<string> Bodies => _messages.Select(m => m.Body);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var path = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
            if (request.Method == HttpMethod.Post)
            {
                _messages.Add((++_clock, path[0], await request.Content!.ReadAsStringAsync(ct)));
                Posts++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var since = long.TryParse(query["since"], out var s) ? s : 0;
            var lines = _messages.Where(m => m.Topic == path[0] && m.Time >= since)
                .Select(m => JsonSerializer.Serialize(new { id = "x" + m.Time, time = m.Time, @event = "message", topic = m.Topic, message = m.Body }));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8) };
        }
    }
}
