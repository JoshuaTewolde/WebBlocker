namespace WebBlocker.Core;

/// <summary>What the browser watcher saw in the foreground window at one moment.</summary>
/// <param name="AddressBar">Text in the address bar, e.g. "reddit.com/r/all".</param>
/// <param name="AddressBarFocused">True while the user is typing in the address bar.</param>
/// <param name="PlayingAudio">True while the browser is playing sound (a video, say), so idle time still counts.</param>
public sealed record BrowserSnapshot(nint Window, string Browser, string? AddressBar, string Title, bool AddressBarFocused, bool PlayingAudio = false);

public abstract record TrackerAction;
public sealed record CloseTab(nint Window, string Host, string Reason) : TrackerAction;
public sealed record Notify(string Title, string Message) : TrackerAction;
public sealed record ReportLimitReached(string Domain) : TrackerAction;

/// <summary>
/// Turns once-a-second snapshots into browsing history, daily usage per site, limit
/// warnings and "close this tab" decisions. Pure logic: the agent supplies the snapshots
/// and carries out the actions.
/// </summary>
public sealed class Tracker(IHistorySink history, TimeZoneInfo? zone = null)
{
    /// <summary>No mouse or keyboard input for this long: stop counting time.</summary>
    public static readonly TimeSpan IdleCutoff = TimeSpan.FromMinutes(5);

    /// <summary>A gap longer than this between ticks (sleep, a stall) is not counted.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(3);

    /// <summary>Long visits are written in pieces so a crash loses at most this much.</summary>
    public static readonly TimeSpan MaxSegment = TimeSpan.FromSeconds(60);

    /// <summary>After closing a tab, wait before closing another (the next tab needs time to show).</summary>
    public static readonly TimeSpan CloseCooldown = TimeSpan.FromSeconds(2);

    private readonly TimeZoneInfo _zone = zone ?? TimeZoneInfo.Local;
    private RuleSet _rules = new();
    private readonly HashSet<string> _limitReached = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unlocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _usageByHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warned5 = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warned1 = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _day;
    private Segment? _current;
    private (nint Window, string? Address)? _pendingClose;
    private DateTime _cooldownUntil;

    private sealed class Segment
    {
        public required nint Window;
        public required string Browser;
        public required string Address;
        public required string Host;
        public required string Title;
        public required DateTime StartUtc;
        public required DateTime EndUtc;
    }

    public IReadOnlyCollection<string> LimitReachedDomains => _limitReached;

    /// <summary>
    /// The latest rules, which limited sites the service says are used up today, and which
    /// sites are temporarily unlocked (left alone; their time still counts).
    /// </summary>
    public void SetPolicy(RuleSet rules, IEnumerable<string> limitReached, IEnumerable<string>? unlocked = null)
    {
        _rules = rules;
        _limitReached.Clear();
        _limitReached.UnionWith(limitReached);
        _unlocked.Clear();
        _unlocked.UnionWith(unlocked ?? []);
    }

    /// <summary>Today's time per host so far (from history), so limits survive a restart.</summary>
    public void SeedUsage(DateOnly day, IReadOnlyDictionary<string, TimeSpan> byHost)
    {
        _day = day;
        _usageByHost.Clear();
        foreach (var (host, time) in byHost) _usageByHost[host] = time;
    }

    public TimeSpan UsageFor(BlockRule rule) =>
        _usageByHost.Where(kv => rule.Matches(kv.Key)).Aggregate(TimeSpan.Zero, (sum, kv) => sum + kv.Value);

    public IReadOnlyDictionary<string, TimeSpan> UsageByHost => _usageByHost;

    public IReadOnlyList<TrackerAction> Tick(DateTime nowUtc, BrowserSnapshot? snap, TimeSpan idle)
    {
        var actions = new List<TrackerAction>();

        var today = LocalDay.Of(nowUtc, _zone);
        if (today != _day)
        {
            Flush();
            _day = today;
            _usageByHost.Clear();
            _warned5.Clear();
            _warned1.Clear();
            _limitReached.Clear();   // the service lifts these when the day starts too
        }

        var host = snap is null ? null : DomainName.HostFromAddressBar(snap.AddressBar);
        var looking = snap is not null && host is not null && !snap.AddressBarFocused;
        // Idle (no input) stops the clock, unless the browser is playing sound: watching a video counts.
        var active = looking && (idle < IdleCutoff || snap!.PlayingAudio);

        // History and usage: time only counts while the same page stays in front.
        if (active)
        {
            if (_current is { } c && c.Window == snap!.Window && c.Address == snap.AddressBar
                && nowUtc >= c.EndUtc && nowUtc - c.EndUtc <= MaxGap)
            {
                _usageByHost[c.Host] = _usageByHost.GetValueOrDefault(c.Host) + (nowUtc - c.EndUtc);
                c.EndUtc = nowUtc;
                c.Title = snap.Title;
                if (c.EndUtc - c.StartUtc >= MaxSegment)
                {
                    Flush();
                    StartSegment(snap, host!, nowUtc);
                }
            }
            else
            {
                Flush();
                StartSegment(snap!, host!, nowUtc);
            }
        }
        else Flush();

        // Limits: warn at 5 and 1 minutes left, report when used up.
        if (active && _rules.Match(host!) is { IsLimited: true } limited
            && !_limitReached.Contains(limited.Domain) && !_unlocked.Contains(limited.Domain))
        {
            var left = TimeSpan.FromMinutes(limited.DailyLimitMinutes!.Value) - UsageFor(limited);
            if (left <= TimeSpan.Zero)
            {
                _limitReached.Add(limited.Domain);
                actions.Add(new ReportLimitReached(limited.Domain));
                actions.Add(new Notify("Time's up", $"You've used your {limited.DailyLimitMinutes} minutes on {limited.Domain} today."));
            }
            else if (left <= TimeSpan.FromMinutes(1) && _warned1.Add(limited.Domain))
                actions.Add(new Notify("1 minute left", $"1 minute left on {limited.Domain} today."));
            else if (left <= TimeSpan.FromMinutes(5) && _warned5.Add(limited.Domain))
                actions.Add(new Notify("5 minutes left", $"{Math.Ceiling(left.TotalMinutes):0} minutes left on {limited.Domain} today."));
        }

        // Enforcement: close a blocked site's tab once it has been in front for two ticks in a row
        // (so a stale reading right after a tab change never closes the wrong tab).
        var rule = looking ? _rules.Match(host!) : null;
        var blocked = rule is not null && !_unlocked.Contains(rule.Domain)
                      && (rule.IsAlwaysBlocked || (rule.IsLimited && _limitReached.Contains(rule.Domain)));
        if (blocked && nowUtc >= _cooldownUntil)
        {
            var key = (snap!.Window, snap.AddressBar);
            if (_pendingClose == key)
            {
                var reason = rule!.IsAlwaysBlocked
                    ? $"{rule.Domain} is blocked."
                    : $"{rule.Domain} is blocked until {LocalDay.StartText} (daily limit used up).";
                actions.Add(new CloseTab(snap.Window, host!, reason));
                _pendingClose = null;
                _cooldownUntil = nowUtc + CloseCooldown;
            }
            else _pendingClose = key;
        }
        else if (!blocked) _pendingClose = null;

        return actions;
    }

    /// <summary>Writes the visit in progress to history (call on exit, too).</summary>
    public void Flush()
    {
        if (_current is { } c && c.EndUtc > c.StartUtc)
            history.Record(new Visit(c.StartUtc, c.EndUtc, c.Browser, c.Host, c.Address, c.Title));
        _current = null;
    }

    private void StartSegment(BrowserSnapshot snap, string host, DateTime nowUtc) =>
        _current = new Segment
        {
            Window = snap.Window,
            Browser = snap.Browser,
            Address = snap.AddressBar!,
            Host = host,
            Title = snap.Title,
            StartUtc = nowUtc,
            EndUtc = nowUtc,
        };
}
