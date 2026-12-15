using WebBlocker.Cli;
using WebBlocker.Core;

var argList = args.ToList();
var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
StreamWriter? childLog = null;

// Elevated copy started by Elevation.RelaunchElevated: send output to the parent's log file,
// and use the original user's AppData (for Firefox profiles) rather than the admin account's.
if (argList.Count >= 2 && argList[0] == Elevation.ChildFlag)
{
    childLog = new StreamWriter(argList[1]) { AutoFlush = true };
    Console.SetOut(childLog);
    Console.SetError(childLog);
    argList.RemoveRange(0, 2);
}
if (argList.Count >= 2 && argList[0] == "--appdata")
{
    appData = argList[1];
    argList.RemoveRange(0, 2);
}

try
{
    return Cli.Run(argList, appData);
}
catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Error: {e.Message}");
    return 1;
}
catch (Exception e) when (childLog is not null)
{
    // The elevated copy has no visible window, so make sure crashes reach the parent.
    Console.Error.WriteLine($"Unexpected error: {e}");
    return 1;
}
finally
{
    childLog?.Dispose();
}

internal static class Cli
{
    public static int Run(List<string> args, string appData)
    {
        // No command in a real terminal: the interactive menu.
        if (args.Count == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected) return WebBlocker.Cli.Tui.Run();
        var command = args.Count > 0 ? args[0].ToLowerInvariant() : "help";
        var rest = args.Skip(1).ToList();

        return command switch
        {
            "list" => List(),
            "status" => Status(appData),
            "today" => Today(),
            "add" => Send(args, appData, ParseAdd(rest)),
            "remove" => Send(args, appData, new PipeRequest(Commands.Remove, Site(rest))),
            "enable" => Send(args, appData, new PipeRequest(Commands.SetEnabled, Site(rest), Enabled: true)),
            "disable" => Send(args, appData, new PipeRequest(Commands.SetEnabled, Site(rest), Enabled: false)),
            "limit" => Send(args, appData, ParseLimit(rest)),
            "apply" => Send(args, appData, new PipeRequest(Commands.Apply)),
            "unlock" => Send(args, appData, ParseUnlock(rest)),
            "relock" => Send(args, appData, new PipeRequest(Commands.Relock, Site(rest))),
            "pending" => Pending(),
            "menu" or "ui" => WebBlocker.Cli.Tui.Run(),
            "cancel" => Send(args, appData, new PipeRequest(Commands.Cancel, PendingId: rest.Count > 0 ? rest[0] : null)),
            "dashboard" => OpenDashboard(rest.Contains("--no-open")),
            "sync" => Sync(rest),
            "install" => Installer.Install(appData),
            "uninstall" => Installer.Uninstall(appData),
            Installer.SystemInstallCommand => Installer.InstallSystem(),
            Installer.SystemUninstallCommand => Installer.UninstallSystem(),
            "help" or "-h" or "--help" or "/?" => Help(),
            _ => Fail($"Unknown command '{command}'. Run 'webblocker help'."),
        };
    }

    private static int Help()
    {
        Console.WriteLine("""
            WebBlocker - block websites and limit time on them, in every browser.

            Usage:
              weblock                                Open the interactive menu (arrow keys, no commands needed)
              webblocker list                        Show rules
              webblocker status                      Show rules, service, hosts file and Firefox state
              webblocker today                       Time spent on each site today
              webblocker add <site> [--sub a,b] [--limit N]
                                                     Block a site (and www., m., any --sub).
                                                     With --limit, allow N minutes a day first.
              webblocker limit <site> <minutes|off>  Set or remove a site's daily limit
              webblocker remove <site>               Delete a rule
              webblocker disable <site>              Keep the rule but stop enforcing it
              webblocker enable <site>               Turn a disabled rule back on
              webblocker apply                       Rewrite the hosts file from the rules

              webblocker unlock <site> [minutes]     Allow a blocked site for a while (default 15 min)
              webblocker relock <site>               End an unlock early
              webblocker pending                     Show unlocks and changes waiting to happen
              webblocker cancel [id]                 Cancel waiting changes (all, or one by id)
              webblocker dashboard                   Open charts of your browsing in the browser

              webblocker sync                        Show whether rules sync with your phone
              webblocker sync new                    Make a pairing code to type into the phone app
              webblocker sync join <code>            Pair with a code made elsewhere
              webblocker sync now                    Sync right away (it also runs every 2 minutes)
              webblocker sync off                    Stop syncing (rules stay as they are)

            Loosening a block (unlock, remove, disable, a bigger limit) means typing a random
            text by hand, then waiting a few minutes. The text gets longer each time that day.

              webblocker install                     Install the background service and tray app
              webblocker uninstall                   Remove them and all blocks (rules and history are kept)

            Once installed, changes go through the WebBlocker service (no admin prompt).
            """);
        return 0;
    }

    // ---- Changes ---------------------------------------------------------------------------

    /// <summary>Through the service if it's running; otherwise directly, as administrator.</summary>
    private static int Send(List<string> originalArgs, string appData, PipeRequest request)
    {
        var response = PipeClient.TrySend(request);
        if (response is null)
        {
            if (!Elevation.IsAdmin())
            {
                Console.WriteLine("The WebBlocker service isn't running (run 'webblocker install' to set it up).");
                return Elevation.RelaunchElevated(originalArgs, appData);
            }
            response = Defaults.CreateServiceCore().Handle(request);
        }

        if (response is { Ok: false, Challenge: { } challenge })
        {
            if (Elevation.IsAdmin() && PipeClient.TrySend(new PipeRequest(Commands.Status)) is null)
                return Fail("Loosening a block needs the WebBlocker service. Run 'webblocker install'.");
            response = AnswerChallenge(response.Message, challenge);
            if (response is null) return Fail("Cancelled; nothing changed.");
        }

        if (!response.Ok) return Fail(response.Message);
        Console.WriteLine(response.Message);
        Console.WriteLine($"Hosts file: {response.BlockedHostCount} hostnames blocked right now.");
        if (response.Rules is { Sites.Count: > 0 }) EnsureFirefoxRespectsBlocks(appData);
        return 0;
    }

    /// <summary>Shows the challenge and sends answers until one is accepted or the user gives up.</summary>
    internal static PipeResponse? AnswerChallenge(string intro, Challenge challenge)
    {
        Console.WriteLine(intro);
        while (true)
        {
            var answer = ChallengePrompt.Read(challenge.Text);
            if (answer is null) return null;
            var response = PipeClient.TrySend(new PipeRequest(Commands.Confirm, ChallengeId: challenge.Id, Answer: answer))
                           ?? PipeResponse.Error("Lost contact with the WebBlocker service.");
            if (response.Ok || !response.Message.StartsWith("That doesn't match")) return response;
            Console.WriteLine(response.Message);
        }
    }

    private static void EnsureFirefoxRespectsBlocks(string appData)
    {
        var changed = new FirefoxDohManager(appData).TurnOffDoh();
        if (changed.Count == 0) return;
        Console.WriteLine($"Turned off Firefox's DNS-over-HTTPS in {changed.Count} profiles so it respects the blocks.");
        if (System.Diagnostics.Process.GetProcessesByName("firefox").Length > 0)
            Console.WriteLine("  Restart Firefox for that to take effect.");
    }

    // ---- Reading ---------------------------------------------------------------------------

    internal sealed record Snapshot(RuleSet Rules, List<string> LimitReached, List<UnlockInfo> Unlocked, List<PendingInfo> Pending, bool ViaService);

    internal static Snapshot LoadState()
    {
        var status = PipeClient.TrySend(new PipeRequest(Commands.Status));
        if (status is { Ok: true, Rules: { } rules })
            return new(rules, status.LimitReached ?? [], status.Unlocked ?? [], status.Pending ?? [], true);

        var now = DateTime.UtcNow;
        var s = new StateStore(StateStore.DefaultPath).Load();
        return new(new RulesStore(RulesStore.DefaultPath).Load(), [.. s.LimitReached(now)],
            s.UnlockedUntilUtc.Where(kv => kv.Value > now).Select(kv => new UnlockInfo(kv.Key, kv.Value)).ToList(),
            s.Pending.Select(p => new PendingInfo(p.Id, p.Description, p.ActivateAtUtc)).ToList(), false);
    }

    private static int List()
    {
        var snap = LoadState();
        PrintRules(snap, UsageToday());
        return 0;
    }

    private static int Pending()
    {
        var snap = LoadState();
        if (snap.Unlocked.Count == 0 && snap.Pending.Count == 0)
        {
            Console.WriteLine("No unlocks and nothing waiting.");
            return 0;
        }
        foreach (var u in snap.Unlocked)
            Console.WriteLine($"  Unlocked: {u.Domain} until {u.UntilUtc.ToLocalTime():h:mm tt}   (webblocker relock {u.Domain})");
        foreach (var p in snap.Pending)
            Console.WriteLine($"  Waiting:  {p.Description} at {p.ActivateAtUtc.ToLocalTime():h:mm tt}   (webblocker cancel {p.Id})");
        return 0;
    }

    private static void PrintRules(Snapshot snap, Dictionary<string, TimeSpan>? usage)
    {
        var (rules, limitReached) = (snap.Rules, snap.LimitReached);
        if (rules.Sites.Count == 0)
        {
            Console.WriteLine("No rules yet. Try: webblocker add reddit.com   or   webblocker add youtube.com --limit 30");
            return;
        }
        foreach (var r in rules.Sites.OrderBy(r => r.Domain))
        {
            var unlock = snap.Unlocked.FirstOrDefault(u => u.Domain.Equals(r.Domain, StringComparison.OrdinalIgnoreCase));
            var state = !r.Enabled ? "[off]    "
                : unlock is not null ? $"[unlocked until {unlock.UntilUtc.ToLocalTime():h:mm tt}]"
                : r.DailyLimitMinutes is null ? "[blocked]"
                : limitReached.Contains(r.Domain, StringComparer.OrdinalIgnoreCase) ? "[time up]" : "[limited]";
            var detail = "";
            if (r.DailyLimitMinutes is { } m)
            {
                var used = usage?.Where(kv => r.Matches(kv.Key)).Aggregate(TimeSpan.Zero, (s, kv) => s + kv.Value) ?? TimeSpan.Zero;
                detail = $"  {Format(used)} of {m}m today";
            }
            var subs = r.Subdomains.Count > 0 ? $"  (+ {string.Join(", ", r.Subdomains.Select(s => s + "."))})" : "";
            Console.WriteLine($"  {state} {r.Domain}{detail}{subs}");
        }
    }

    private static int Status(string appData)
    {
        var snap = LoadState();
        Console.WriteLine(snap.ViaService
            ? "Service: running"
            : "Service: not running (changes need an admin prompt; run 'webblocker install')");
        Console.WriteLine($"Rules file: {RulesStore.DefaultPath}");
        PrintRules(snap, UsageToday());
        if (snap.Unlocked.Count > 0 || snap.Pending.Count > 0)
        {
            Console.WriteLine();
            Pending();
        }

        var hosts = new HostsFileManager();
        var wanted = snap.Rules.BlockedHostNames(snap.LimitReached, snap.Unlocked.Select(u => u.Domain));
        var actual = hosts.ReadBlocked();
        Console.WriteLine();
        Console.WriteLine($"Hosts file: {actual.Count} hostnames blocked by WebBlocker");
        if (!wanted.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine("  Out of date: run 'webblocker apply'.");

        var firefox = new FirefoxDohManager(appData);
        var profiles = firefox.Profiles();
        var missing = firefox.ProfilesMissingFix();
        Console.WriteLine($"Firefox: {profiles.Count} profiles, {profiles.Count - missing.Count} with DNS-over-HTTPS turned off by WebBlocker");

        var agent = System.Diagnostics.Process.GetProcessesByName("WebBlocker.Agent").Length > 0;
        Console.WriteLine($"Tray app (URL watcher): {(agent ? "running" : "not running")}");
        return 0;
    }

    private static int Sync(List<string> rest)
    {
        var sub = rest.Count > 0 ? rest[0].ToLowerInvariant() : "status";
        PipeRequest request = sub switch
        {
            "status" => new(Commands.SyncStatus),
            "new" => new(Commands.SyncNew),
            "join" when rest.Count > 1 => new(Commands.SyncJoin, Answer: string.Concat(rest.Skip(1))),
            "now" => new(Commands.SyncNow),
            "off" => new(Commands.SyncOff),
            _ => throw new ArgumentException("Usage: webblocker sync [new | join <code> | now | off]"),
        };
        var r = PipeClient.TrySend(request);
        if (r is null) return Fail("The WebBlocker service isn't running. Install it first: webblocker install");

        Console.WriteLine(r.Message);
        if (r.Sync is { Paired: true } info)
        {
            static string When(DateTime? t) => t is { } v ? v.ToLocalTime().ToString("ddd h:mm tt") : "never";
            Console.WriteLine();
            Console.WriteLine($"  Pairing code:   {info.Code}");
            Console.WriteLine($"  Last checked:   {When(info.LastCheckUtc)}");
            Console.WriteLine($"  Last sent:      {When(info.LastSentUtc)}");
            Console.WriteLine($"  Last received:  {When(info.LastReceivedUtc)}");
            foreach (var p in info.Peers) Console.WriteLine($"  Device:         {p}");
            if (info.LastError is { } e) Console.WriteLine($"  Last problem:   {e}");
            Console.WriteLine();
            Console.WriteLine("  Keep the code private: anyone with it can change your rules.");
        }
        return r.Ok ? 0 : 1;
    }

    private static int OpenDashboard(bool noOpen)
    {
        var snap = LoadState();
        var path = Dashboard.Write(snap.Rules, snap.LimitReached, snap.Unlocked.Select(u => u.Domain));
        if (!noOpen) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        Console.WriteLine($"{(noOpen ? "Wrote" : "Opened")} {path}");
        return 0;
    }

    private static int Today()
    {
        var usage = UsageToday();
        if (usage is null || usage.Count == 0)
        {
            Console.WriteLine("No browsing recorded today yet (the tray app records it).");
            return 0;
        }
        var total = usage.Values.Aggregate(TimeSpan.Zero, (s, t) => s + t);
        Console.WriteLine($"Today: {Format(total)} in the browser");
        foreach (var (host, time) in usage.OrderByDescending(kv => kv.Value).Take(25))
            Console.WriteLine($"  {Format(time),9}  {host}");
        return 0;
    }

    internal static Dictionary<string, TimeSpan>? UsageToday()
    {
        if (!File.Exists(HistoryStore.DefaultPath)) return null;
        using var history = new HistoryStore(HistoryStore.DefaultPath);
        return history.TimeByHostSince(LocalDay.StartUtc(DateTime.UtcNow));
    }

    // ---- Arguments -------------------------------------------------------------------------

    private static PipeRequest ParseAdd(List<string> rest)
    {
        string? site = null;
        int? limit = null;
        var subs = new List<string>();
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--sub" or "--subs":
                    if (++i >= rest.Count) throw new ArgumentException("--sub needs a value, e.g. --sub old,new");
                    subs.AddRange(rest[i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(DomainName.NormalizeSubdomain));
                    break;
                case "--limit":
                    if (++i >= rest.Count) throw new ArgumentException("--limit needs minutes, e.g. --limit 30");
                    limit = Minutes(rest[i]);
                    break;
                default:
                    if (site is not null) throw new ArgumentException($"Unexpected argument '{rest[i]}'.");
                    site = rest[i];
                    break;
            }
        }
        var domain = DomainName.Normalize(site ?? throw new ArgumentException("Which site? e.g. webblocker add reddit.com"));
        return new PipeRequest(Commands.Add, domain, subs, limit);
    }

    private static PipeRequest ParseUnlock(List<string> rest)
    {
        var parts = rest.Where(a => a != "--minutes").ToList();
        if (parts.Count is < 1 or > 2) throw new ArgumentException("Usage: webblocker unlock <site> [minutes]");
        int? minutes = parts.Count == 2 ? Minutes(parts[1]) : null;
        return new PipeRequest(Commands.Unlock, DomainName.Normalize(parts[0]), Minutes: minutes);
    }

    private static PipeRequest ParseLimit(List<string> rest)
    {
        if (rest.Count != 2) throw new ArgumentException("Usage: webblocker limit <site> <minutes|off>");
        var minutes = rest[1].Equals("off", StringComparison.OrdinalIgnoreCase) ? 0 : Minutes(rest[1]);
        return new PipeRequest(Commands.SetLimit, DomainName.Normalize(rest[0]), LimitMinutes: minutes);
    }

    private static int Minutes(string s) =>
        int.TryParse(s, out var m) && m is > 0 and <= 24 * 60
            ? m
            : throw new ArgumentException($"'{s}' is not a number of minutes (1-1440).");

    private static string Site(List<string> rest) => rest.Count == 1
        ? DomainName.Normalize(rest[0])
        : throw new ArgumentException("Give exactly one site, e.g. reddit.com");

    internal static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";

    internal static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
