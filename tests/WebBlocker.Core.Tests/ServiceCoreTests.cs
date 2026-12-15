using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

internal sealed class FakeClock(DateTime utc) : TimeProvider
{
    public DateTime Utc { get; set; } = utc;
    public override DateTimeOffset GetUtcNow() => new(Utc, TimeSpan.Zero);
    public void Advance(TimeSpan by) => Utc += by;
}

/// <summary>End to end against temp files standing in for the hosts file, rules, state and events.</summary>
public class ServiceCoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wb-svc-" + Guid.NewGuid().ToString("N"));
    private readonly string _hostsPath;
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 14, 15, 0, 0, DateTimeKind.Utc));
    private readonly EventLog _events;
    private readonly ServiceCore _core;

    public ServiceCoreTests()
    {
        Directory.CreateDirectory(_dir);
        _hostsPath = Path.Combine(_dir, "hosts");
        File.WriteAllText(_hostsPath, "# stock hosts\r\n");
        _events = new EventLog(Path.Combine(_dir, "events.jsonl"));
        _core = new ServiceCore(
            new RulesStore(Path.Combine(_dir, "rules.json")),
            new StateStore(Path.Combine(_dir, "state.json")),
            new HostsFileManager(_hostsPath),
            _events,
            _clock,
            TimeZoneInfo.Utc);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private IReadOnlyList<string> Blocked() => _core.Hosts.ReadBlocked();

    private PipeResponse Send(PipeRequest r) => _core.Handle(r);

    /// <summary>Asks for a loosening, types the challenge, and waits out the delay.</summary>
    private PipeResponse Loosen(PipeRequest r)
    {
        var challenge = Send(r).Challenge ?? throw new Xunit.Sdk.XunitException("expected a challenge");
        var accepted = Send(new PipeRequest(Commands.Confirm, ChallengeId: challenge.Id, Answer: challenge.Text));
        Assert.True(accepted.Ok, accepted.Message);
        _clock.Advance(TimeSpan.FromMinutes(challenge.DelayMinutes));
        _core.Tick();
        return Send(new PipeRequest(Commands.Status));
    }

    // ---- Tightening: immediate -------------------------------------------------------------

    [Fact]
    public void AddBlocksSiteAndSubdomains()
    {
        var r = Send(new PipeRequest(Commands.Add, "https://www.Reddit.com/r/all", ["old"]));

        Assert.True(r.Ok, r.Message);
        Assert.Null(r.Challenge);
        Assert.Equal(["m.reddit.com", "old.reddit.com", "reddit.com", "www.reddit.com"], Blocked());
        Assert.True(File.Exists(_hostsPath + ".webblocker.bak"));
    }

    [Fact]
    public void TighteningNeverNeedsAChallenge()
    {
        Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));
        Assert.True(Send(new PipeRequest(Commands.SetLimit, "youtube.com", LimitMinutes: 10)).Ok);   // lower
        Assert.True(Send(new PipeRequest(Commands.SetLimit, "youtube.com", LimitMinutes: 0)).Ok);    // always blocked
        Assert.Contains("youtube.com", Blocked());
    }

    [Fact]
    public void ChangingADisabledRuleIsFree()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        Loosen(new PipeRequest(Commands.SetEnabled, "reddit.com", Enabled: false));

        // Nothing is enforced for a disabled rule, so removing it costs nothing...
        Assert.True(Send(new PipeRequest(Commands.Remove, "reddit.com")).Ok);
        // ...and turning a rule back on is tightening.
        Send(new PipeRequest(Commands.Add, "x.com"));
        Loosen(new PipeRequest(Commands.SetEnabled, "x.com", Enabled: false));
        Assert.True(Send(new PipeRequest(Commands.SetEnabled, "x.com", Enabled: true)).Ok);
        Assert.Contains("x.com", Blocked());
    }

    // ---- Loosening: challenge, then delay --------------------------------------------------

    [Theory]
    [InlineData(Commands.Remove, null, null)]
    [InlineData(Commands.SetEnabled, false, null)]
    [InlineData(Commands.SetLimit, null, 30)]
    public void LooseningNeedsAChallengeAndChangesNothingYet(string command, bool? enabled, int? limit)
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));

        var r = Send(new PipeRequest(command, "reddit.com", Enabled: enabled, LimitMinutes: limit));

        Assert.False(r.Ok);
        Assert.NotNull(r.Challenge);
        Assert.Equal(40, r.Challenge!.Text.Length);
        Assert.Contains("reddit.com", Blocked());
    }

    [Fact]
    public void RaisingALimitIsLoosening()
    {
        Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));
        Assert.NotNull(Send(new PipeRequest(Commands.SetLimit, "youtube.com", LimitMinutes: 60)).Challenge);
        Assert.NotNull(Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 45)).Challenge);
    }

    [Fact]
    public void ChangeHappensOnlyAfterTheDelay()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        var challenge = Send(new PipeRequest(Commands.Remove, "reddit.com")).Challenge!;

        var wrong = Send(new PipeRequest(Commands.Confirm, ChallengeId: challenge.Id, Answer: "nope"));
        Assert.False(wrong.Ok);

        // Spaces are ignored, so the grouped text can be typed as shown.
        var spaced = string.Join(' ', challenge.Text.Chunk(5).Select(c => new string(c)));
        var accepted = Send(new PipeRequest(Commands.Confirm, ChallengeId: challenge.Id, Answer: spaced));
        Assert.True(accepted.Ok, accepted.Message);
        Assert.Single(accepted.Pending!);
        Assert.Contains("reddit.com", Blocked());

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.False(_core.Tick());
        Assert.Contains("reddit.com", Blocked());

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(_core.Tick());
        Assert.Empty(Blocked());
        Assert.Empty(Send(new PipeRequest(Commands.Status)).Rules!.Sites);

        var kinds = _events.ReadSince(DateTime.MinValue).Select(e => e.Kind).ToList();
        Assert.Equal([EventKinds.ChallengePassed, EventKinds.ChangeApplied], kinds);
    }

    [Fact]
    public void ChallengeCanOnlyBeUsedOnceAndExpires()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        var c = Send(new PipeRequest(Commands.Remove, "reddit.com")).Challenge!;
        Assert.True(Send(new PipeRequest(Commands.Confirm, ChallengeId: c.Id, Answer: c.Text)).Ok);
        Assert.False(Send(new PipeRequest(Commands.Confirm, ChallengeId: c.Id, Answer: c.Text)).Ok);

        var late = Send(new PipeRequest(Commands.SetEnabled, "reddit.com", Enabled: false)).Challenge!;
        _clock.Advance(ServiceCore.ChallengeLifetime + TimeSpan.FromSeconds(1));
        var r = Send(new PipeRequest(Commands.Confirm, ChallengeId: late.Id, Answer: late.Text));
        Assert.False(r.Ok);
        Assert.Contains("expired", r.Message);
    }

    [Fact]
    public void ChallengeGetsLongerEachTimeToday()
    {
        Send(new PipeRequest(Commands.Add, "a.com"));
        Send(new PipeRequest(Commands.Add, "b.com"));
        Send(new PipeRequest(Commands.Add, "c.com"));

        Assert.Equal(40, Send(new PipeRequest(Commands.Unlock, "a.com")).Challenge!.Text.Length);
        Loosen(new PipeRequest(Commands.Unlock, "a.com"));
        Assert.Equal(60, Send(new PipeRequest(Commands.Unlock, "b.com")).Challenge!.Text.Length);
        Loosen(new PipeRequest(Commands.Unlock, "b.com"));
        Assert.Equal(80, Send(new PipeRequest(Commands.Unlock, "c.com")).Challenge!.Text.Length);

        // A new day starts short again.
        _clock.Utc = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        Assert.Equal(40, Send(new PipeRequest(Commands.Unlock, "c.com")).Challenge!.Text.Length);
    }

    [Fact]
    public void CancelStopsAPendingChange()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        var c = Send(new PipeRequest(Commands.Remove, "reddit.com")).Challenge!;
        Send(new PipeRequest(Commands.Confirm, ChallengeId: c.Id, Answer: c.Text));

        var r = Send(new PipeRequest(Commands.Cancel));
        Assert.True(r.Ok, r.Message);
        Assert.Empty(r.Pending!);

        _clock.Advance(TimeSpan.FromMinutes(10));
        _core.Tick();
        Assert.Contains("reddit.com", Blocked());
    }

    // ---- Unlocks ---------------------------------------------------------------------------

    [Fact]
    public void UnlockOpensTheSiteForAWhileThenBlocksAgain()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));

        var status = Loosen(new PipeRequest(Commands.Unlock, "reddit.com", Minutes: 15));
        Assert.Empty(Blocked());
        var unlock = Assert.Single(status.Unlocked!);
        Assert.Equal(_clock.Utc.AddMinutes(15), unlock.UntilUtc);

        _clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(_core.Tick());
        Assert.Contains("reddit.com", Blocked());
        Assert.Contains(_events.ReadSince(DateTime.MinValue), e => e.Kind == EventKinds.UnlockEnded);
    }

    [Fact]
    public void RelockEndsAnUnlockEarly()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        Loosen(new PipeRequest(Commands.Unlock, "reddit.com"));

        var r = Send(new PipeRequest(Commands.Relock, "reddit.com"));
        Assert.True(r.Ok, r.Message);
        Assert.Contains("reddit.com", Blocked());
    }

    [Fact]
    public void UnlockRejectsBadRequestsBeforeAnyChallenge()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        Assert.Null(Send(new PipeRequest(Commands.Unlock, "notblocked.com")).Challenge);
        Assert.Null(Send(new PipeRequest(Commands.Unlock, "reddit.com", Minutes: 600)).Challenge);
        Assert.False(Send(new PipeRequest(Commands.Unlock, "reddit.com", Minutes: 600)).Ok);
    }

    [Fact]
    public void ZeroDelayAppliesRightAway()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        var rulesPath = Path.Combine(_dir, "rules.json");
        var store = new RulesStore(rulesPath);
        var set = store.Load();
        set.Unlock.DelayMinutes = 0;
        store.Save(set);

        var c = Send(new PipeRequest(Commands.Remove, "reddit.com")).Challenge!;
        Assert.True(Send(new PipeRequest(Commands.Confirm, ChallengeId: c.Id, Answer: c.Text)).Ok);
        Assert.Empty(Blocked());
    }

    // ---- Limits ----------------------------------------------------------------------------

    [Fact]
    public void LimitedSiteIsNotBlockedUntilLimitReached()
    {
        Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));
        Assert.Empty(Blocked());

        var r = Send(new PipeRequest(Commands.LimitReached, "youtube.com"));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(["youtube.com"], r.LimitReached);
        Assert.Contains("youtube.com", Blocked());
    }

    [Fact]
    public void LimitBlockLiftsAt6AM()
    {
        Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));
        Send(new PipeRequest(Commands.LimitReached, "youtube.com"));

        _clock.Utc = new DateTime(2026, 12, 15, 0, 0, 30, DateTimeKind.Utc);   // past midnight: still blocked
        Assert.False(_core.Tick());
        Assert.NotEmpty(Blocked());

        _clock.Utc = new DateTime(2026, 12, 15, 5, 59, 0, DateTimeKind.Utc);
        Assert.False(_core.Tick());
        Assert.NotEmpty(Blocked());

        _clock.Utc = new DateTime(2026, 12, 15, 6, 0, 30, DateTimeKind.Utc);
        Assert.True(_core.Tick());
        Assert.Empty(Blocked());
    }

    [Fact]
    public void RaisingALimitAfterTheChallengeClearsTodaysBlock()
    {
        Send(new PipeRequest(Commands.Add, "youtube.com", LimitMinutes: 30));
        Send(new PipeRequest(Commands.LimitReached, "youtube.com"));

        var status = Loosen(new PipeRequest(Commands.SetLimit, "youtube.com", LimitMinutes: 60));

        Assert.Empty(status.LimitReached!);
        Assert.Empty(Blocked());
        Assert.Equal(60, status.Rules!.Find("youtube.com")!.DailyLimitMinutes);
    }

    [Fact]
    public void LimitReachedIsRefusedForSitesWithoutALimit()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        Assert.False(Send(new PipeRequest(Commands.LimitReached, "reddit.com")).Ok);
        Assert.False(Send(new PipeRequest(Commands.LimitReached, "unknown.com")).Ok);
    }

    // ---- Misc ------------------------------------------------------------------------------

    [Fact]
    public void BadRequestsReturnErrors()
    {
        Assert.False(Send(new PipeRequest(Commands.Add, "not a site")).Ok);
        Assert.False(Send(new PipeRequest(Commands.Remove, "missing.com")).Ok);
        Assert.False(Send(new PipeRequest("explode")).Ok);
        Assert.False(Send(new PipeRequest(Commands.Cancel)).Ok);
    }

    [Fact]
    public void RemoveAllBlocksKeepsRules()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        _core.RemoveAllBlocks();

        Assert.Empty(Blocked());
        Assert.Single(Send(new PipeRequest(Commands.Status)).Rules!.Sites);
    }

    [Fact]
    public void StateSurvivesReload()
    {
        Send(new PipeRequest(Commands.Add, "reddit.com"));
        Loosen(new PipeRequest(Commands.Unlock, "reddit.com"));

        var reloaded = new StateStore(Path.Combine(_dir, "state.json")).Load();
        Assert.True(reloaded.UnlockedUntilUtc.ContainsKey("REDDIT.com"));   // case-insensitive after reload
    }

    [Fact]
    public void RulesRoundTripThroughJson()
    {
        var store = new RulesStore(Path.Combine(_dir, "rt.json"));
        var rules = new RuleSet();
        rules.Sites.Add(new BlockRule { Domain = "reddit.com", Subdomains = ["www", "old"], Enabled = false, DailyLimitMinutes = 15 });
        rules.Unlock.DelayMinutes = 9;
        store.Save(rules);

        var loaded = store.Load();
        var r = Assert.Single(loaded.Sites);
        Assert.Equal("reddit.com", r.Domain);
        Assert.Equal(["www", "old"], r.Subdomains);
        Assert.False(r.Enabled);
        Assert.Equal(15, r.DailyLimitMinutes);
        Assert.Equal(9, loaded.Unlock.DelayMinutes);
    }

    [Fact]
    public void NextDayStartHandlesTimeZones()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        // 8 pm Eastern on Dec 14 = 01:00 UTC Dec 15; next 6 AM Eastern = 11:00 UTC Dec 15.
        var next = BlockState.NextDayStartUtc(new DateTime(2026, 12, 15, 1, 0, 0, DateTimeKind.Utc), eastern);
        Assert.Equal(new DateTime(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc), next);
        // 2 AM Eastern Dec 15 (07:00 UTC) is still Dec 14's day: the block lasts until 6 AM that morning.
        Assert.Equal(next, BlockState.NextDayStartUtc(new DateTime(2026, 12, 15, 7, 0, 0, DateTimeKind.Utc), eastern));
    }
}
