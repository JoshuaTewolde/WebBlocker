using System.Security.Cryptography;

namespace WebBlocker.Core;

/// <summary>
/// The service's logic: keeps rules.json, state.json and the hosts file in step.
///
/// Tightening (add, enable, lower a limit) happens at once. Loosening (remove, disable,
/// raise or add a limit, unlock for a while) first needs a random text typed by hand, and
/// then waits <see cref="UnlockSettings.DelayMinutes"/> before it happens. The text gets
/// longer with every loosening on the same day.
/// </summary>
public sealed class ServiceCore(
    RulesStore rules, StateStore state, HostsFileManager hosts, EventLog events,
    TimeProvider? clock = null, TimeZoneInfo? zone = null)
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(15);
    public const int DefaultUnlockMinutes = 15;

    // Letters and digits that can't be confused with each other (no 0/O, 1/l/I).
    public const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeZoneInfo _zone = zone ?? TimeZoneInfo.Local;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Challenge Challenge, PipeRequest Request, DateTime ExpiresUtc)> _challenges = [];

    public RulesStore Rules => rules;
    public HostsFileManager Hosts => hosts;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>Raised after the rules file changes (for sync to send the new rules).</summary>
    public event Action? RulesChanged;

    public PipeResponse Handle(PipeRequest request)
    {
        lock (_lock)
        {
            try
            {
                return request.Command switch
                {
                    Commands.Status => Status("OK"),
                    Commands.Apply => ApplyAndReport(),
                    Commands.LimitReached => LimitReached(request),
                    Commands.Confirm => Confirm(request),
                    Commands.Cancel => Cancel(request),
                    Commands.Relock => Relock(request),
                    Commands.Add or Commands.Remove or Commands.SetEnabled or Commands.SetLimit or Commands.Unlock
                        => ChangeOrChallenge(request),
                    _ => PipeResponse.Error($"Unknown command '{request.Command}'."),
                };
            }
            catch (ArgumentException e)
            {
                return PipeResponse.Error(e.Message);
            }
        }
    }

    /// <summary>
    /// Called every few seconds: carries out pending changes that are due, and ends
    /// unlocks and limit blocks that have run out. Returns true if anything changed.
    /// </summary>
    public bool Tick()
    {
        lock (_lock)
        {
            var now = Now;
            var s = state.Load();
            var changed = false;

            foreach (var p in s.TakeDue(now))
            {
                state.Save(s);   // so Execute (which reloads state) doesn't see it any more
                var message = Execute(p.Request);
                events.Write(new BlockEvent(now, EventKinds.ChangeApplied, p.Request.Domain, message));
                s = state.Load();
                changed = true;
            }

            foreach (var (domain, until) in s.UnlockedUntilUtc.Where(kv => kv.Value <= now).ToList())
                events.Write(new BlockEvent(now, EventKinds.UnlockEnded, domain, $"Unlock ended at {Local(until)}"));
            if (s.Expire(now))
            {
                state.Save(s);
                changed = true;
            }

            foreach (var id in _challenges.Where(c => c.Value.ExpiresUtc <= now).Select(c => c.Key).ToList())
                _challenges.Remove(id);

            if (changed) Apply();
            return changed;
        }
    }

    /// <summary>Writes the hosts file from the rules, used-up limits and unlocks.</summary>
    public int Apply()
    {
        lock (_lock)
        {
            var s = state.Load();
            var names = rules.Load().BlockedHostNames(s.LimitReached(Now), s.Unlocked(Now));
            hosts.Apply(names.ToList());
            return names.Count;
        }
    }

    /// <summary>Takes all of WebBlocker's lines out of the hosts file. Rules are kept.</summary>
    public void RemoveAllBlocks()
    {
        lock (_lock) hosts.Apply([]);
    }

    // ---- Status ----------------------------------------------------------------------------

    private PipeResponse Status(string message, Challenge? challenge = null, bool ok = true)
    {
        var s = state.Load();
        var now = Now;
        return new PipeResponse(
            ok, message, rules.Load(), [.. s.LimitReached(now)], hosts.ReadBlocked().Count, challenge,
            s.UnlockedUntilUtc.Where(kv => kv.Value > now).Select(kv => new UnlockInfo(kv.Key, kv.Value)).ToList(),
            s.Pending.Select(p => new PendingInfo(p.Id, p.Description, p.ActivateAtUtc)).ToList());
    }

    private PipeResponse ApplyAndReport()
    {
        Apply();
        return Status("Hosts file updated.");
    }

    // ---- Changes ---------------------------------------------------------------------------

    private PipeResponse ChangeOrChallenge(PipeRequest r)
    {
        var request = Validate(r);
        var set = rules.Load();
        if (!IsLoosening(request, set))
            return Status(Execute(request));

        var length = Math.Min(set.Unlock.MaxChallengeLength,
            set.Unlock.ChallengeLength + set.Unlock.ChallengeStep * LooseningsToday());
        var challenge = new Challenge(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
            RandomNumberGenerator.GetString(Alphabet, length),
            Describe(request),
            set.Unlock.DelayMinutes);
        _challenges[challenge.Id] = (challenge, request, Now + ChallengeLifetime);
        return Status($"To {challenge.Description}, type the text below. Then it happens after {set.Unlock.DelayMinutes} minutes.",
            challenge, ok: false);
    }

    /// <summary>Normalizes the request and rejects ones that can't work, before any challenge.</summary>
    private PipeRequest Validate(PipeRequest r)
    {
        var domain = DomainName.Normalize(r.Domain ?? "");
        var set = rules.Load();
        var rule = set.Find(domain);
        switch (r.Command)
        {
            case Commands.Add:
                return r with
                {
                    Domain = domain,
                    Subdomains = (r.Subdomains ?? []).Select(DomainName.NormalizeSubdomain).ToList(),
                };
            case Commands.Unlock:
                if (rule is not { Enabled: true }) throw new ArgumentException($"{domain} isn't blocked.");
                var minutes = r.Minutes ?? DefaultUnlockMinutes;
                if (minutes < 1 || minutes > set.Unlock.MaxUnlockMinutes)
                    throw new ArgumentException($"Unlock for 1 to {set.Unlock.MaxUnlockMinutes} minutes.");
                return r with { Domain = domain, Minutes = minutes };
            default:
                if (rule is null) throw new ArgumentException($"{domain} is not in the list.");
                return r with { Domain = domain };
        }
    }

    /// <summary>True if the request would let you reach a site you can't reach now.</summary>
    internal static bool IsLoosening(PipeRequest r, RuleSet set)
    {
        var rule = set.Find(r.Domain!);
        if (r.Command == Commands.Unlock) return true;
        if (rule is not { Enabled: true }) return false;   // nothing is being enforced yet

        int? newLimit = r.LimitMinutes is > 0 ? r.LimitMinutes : null;
        return r.Command switch
        {
            Commands.Remove => true,
            Commands.SetEnabled => r.Enabled == false,
            Commands.SetLimit => IsLooserLimit(rule.DailyLimitMinutes, newLimit),
            Commands.Add => newLimit is not null && IsLooserLimit(rule.DailyLimitMinutes, newLimit),
            _ => false,
        };

        // Always blocked → any limit is looser; a bigger limit is looser; "no limit" means always blocked.
        static bool IsLooserLimit(int? current, int? next) =>
            next is not null && (current is null || next > current);
    }

    /// <summary>Carries out a validated change. Returns what happened.</summary>
    private string Execute(PipeRequest r)
    {
        var domain = r.Domain!;
        var set = rules.Load();
        var rule = set.Find(domain);
        string message;

        switch (r.Command)
        {
            case Commands.Add:
                if (rule is null)
                {
                    rule = new BlockRule { Domain = domain };
                    set.Sites.Add(rule);
                    message = $"Blocking {domain}";
                }
                else
                {
                    rule.Enabled = true;
                    message = $"{domain} was already in the list; turned on";
                }
                foreach (var sub in (r.Subdomains ?? []).Where(sub => !rule.Subdomains.Contains(sub)))
                    rule.Subdomains.Add(sub);
                if (r.LimitMinutes is > 0) rule.DailyLimitMinutes = r.LimitMinutes;
                if (rule.DailyLimitMinutes is { } m) message += $" after {m} min a day";
                break;

            case Commands.Remove when rule is not null:
                set.Sites.Remove(rule);
                set.Removed.RemoveAll(x => x.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase));
                set.Removed.Add(new RemovedSite(domain, SyncMerge.Truncate(Now)));
                message = $"Removed {domain}";
                break;

            case Commands.SetEnabled when rule is not null:
                rule.Enabled = r.Enabled ?? true;
                message = $"{domain} {(rule.Enabled ? "on" : "off")}";
                break;

            case Commands.SetLimit when rule is not null:
                rule.DailyLimitMinutes = r.LimitMinutes is > 0 ? r.LimitMinutes : null;
                message = rule.DailyLimitMinutes is { } lm
                    ? $"{domain}: limited to {lm} min a day"
                    : $"{domain}: no limit (always blocked)";
                break;

            case Commands.Unlock:
                var s = state.Load();
                var until = Now.AddMinutes(r.Minutes ?? DefaultUnlockMinutes);
                s.UnlockedUntilUtc[domain] = until;
                state.Save(s);
                events.Write(new BlockEvent(Now, EventKinds.UnlockStarted, domain, $"Unlocked until {Local(until)}"));
                Apply();
                return $"{domain} unlocked until {Local(until)}";

            default:
                return $"{domain} is no longer in the list; nothing to do.";
        }

        if (set.Find(domain) is { } changed)
        {
            changed.UpdatedUtc = SyncMerge.Truncate(Now);
            set.Removed.RemoveAll(x => x.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase));
        }
        rules.Save(set);
        RulesChanged?.Invoke();
        // Any change to a rule restarts today's "used up" state; the agent reports it again if still over.
        var st = state.Load();
        if (st.LimitReachedUntilUtc.Remove(domain)) state.Save(st);
        Apply();
        return message;
    }

    // ---- Sync ------------------------------------------------------------------------------

    /// <summary>The rules as they are now.</summary>
    public RuleSet CurrentRules()
    {
        lock (_lock) return rules.Load();
    }

    /// <summary>
    /// Merges another device's rules into these (newest change per site wins) and updates
    /// the hosts file. The other device already made you type and wait for any loosening.
    /// Returns what changed, or null if nothing did.
    /// </summary>
    public string? MergeRemote(List<BlockRule> sites, List<RemovedSite> removed, string from)
    {
        lock (_lock)
        {
            var local = rules.Load();
            var merged = SyncMerge.Merge(local, sites, removed, Now);
            if (SyncMerge.Digest(merged) == SyncMerge.Digest(local)) return null;

            var summary = SyncMerge.Describe(local, merged);
            rules.Save(merged);
            var s = state.Load();
            var touched = false;
            foreach (var d in s.LimitReachedUntilUtc.Keys.Concat(s.UnlockedUntilUtc.Keys).Distinct().ToList())
            {
                var before = local.Find(d);
                var after = merged.Find(d);
                if (after is null) touched |= s.UnlockedUntilUtc.Remove(d) | s.LimitReachedUntilUtc.Remove(d);
                else if (before?.DailyLimitMinutes != after.DailyLimitMinutes) touched |= s.LimitReachedUntilUtc.Remove(d);
            }
            if (touched) state.Save(s);
            events.Write(new BlockEvent(Now, EventKinds.Synced, null, $"From {from}: {summary}"));
            Apply();
            return summary;
        }
    }

    // ---- Challenges, pending changes, unlocks ----------------------------------------------

    private PipeResponse Confirm(PipeRequest r)
    {
        if (r.ChallengeId is null || !_challenges.TryGetValue(r.ChallengeId, out var entry) || entry.ExpiresUtc <= Now)
            return PipeResponse.Error("That challenge has expired. Start again.");

        var typed = string.Concat((r.Answer ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (!string.Equals(typed, entry.Challenge.Text, StringComparison.Ordinal))
            return PipeResponse.Error("That doesn't match. Check it and try again (the same text still works).");

        _challenges.Remove(r.ChallengeId);
        events.Write(new BlockEvent(Now, EventKinds.ChallengePassed, entry.Request.Domain, entry.Challenge.Description));

        var delay = Math.Max(0, rules.Load().Unlock.DelayMinutes);
        if (delay == 0) return Status(Execute(entry.Request));

        var s = state.Load();
        var pending = new PendingChange
        {
            Id = r.ChallengeId,
            Description = entry.Challenge.Description,
            ActivateAtUtc = Now.AddMinutes(delay),
            Request = entry.Request,
        };
        s.Pending.Add(pending);
        state.Save(s);
        return Status($"Accepted. Will {pending.Description} at {Local(pending.ActivateAtUtc)} (in {delay} min). " +
                      "Changed your mind? webblocker cancel");
    }

    private PipeResponse Cancel(PipeRequest r)
    {
        var s = state.Load();
        var cancelled = s.Pending.Where(p => r.PendingId is null || p.Id == r.PendingId).ToList();
        if (cancelled.Count == 0) return PipeResponse.Error("Nothing pending to cancel.");
        foreach (var p in cancelled)
        {
            s.Pending.Remove(p);
            events.Write(new BlockEvent(Now, EventKinds.Cancelled, p.Request.Domain, p.Description));
        }
        state.Save(s);
        return Status($"Cancelled: {string.Join("; ", cancelled.Select(p => p.Description))}");
    }

    private PipeResponse Relock(PipeRequest r)
    {
        var domain = DomainName.Normalize(r.Domain ?? "");
        var s = state.Load();
        if (!s.UnlockedUntilUtc.Remove(domain)) return PipeResponse.Error($"{domain} isn't unlocked.");
        state.Save(s);
        events.Write(new BlockEvent(Now, EventKinds.UnlockEnded, domain, "Re-locked early"));
        Apply();
        return Status($"{domain} is blocked again.");
    }

    private PipeResponse LimitReached(PipeRequest r)
    {
        var domain = DomainName.Normalize(r.Domain ?? "");
        var rule = rules.Load().Find(domain);
        if (rule is not { IsLimited: true })
            return PipeResponse.Error($"{domain} has no daily limit.");

        var s = state.Load();
        s.LimitReachedUntilUtc[domain] = BlockState.NextDayStartUtc(Now, _zone);
        state.Save(s);
        events.Write(new BlockEvent(Now, EventKinds.LimitReached, domain, $"Used {rule.DailyLimitMinutes} min"));
        Apply();
        return Status($"{domain}: daily limit reached, blocked until {LocalDay.StartText}");
    }

    private int LooseningsToday() =>
        events.ReadSince(LocalDay.StartUtc(Now, _zone)).Count(e => e.Kind == EventKinds.ChallengePassed);

    private static string Describe(PipeRequest r) => r.Command switch
    {
        Commands.Unlock => $"unlock {r.Domain} for {r.Minutes} minute{(r.Minutes == 1 ? "" : "s")}",
        Commands.Remove => $"remove {r.Domain}",
        Commands.SetEnabled => $"turn off {r.Domain}",
        Commands.SetLimit or Commands.Add => $"allow {r.Domain} for {r.LimitMinutes} minutes a day",
        _ => $"{r.Command} {r.Domain}",
    };

    private string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, _zone).ToString("h:mm tt");
}
