using System.Diagnostics;
using Spectre.Console;
using WebBlocker.Core;

namespace WebBlocker.Cli;

/// <summary>
/// The interactive menu you get from "weblock" (or "webblocker" with nothing after it):
/// arrow keys and Enter, no commands to remember.
/// </summary>
internal static class Tui
{
    private const string Back = "← Back";

    public static int Run()
    {
        while (true)
        {
            AnsiConsole.Clear();
            var snap = global::Cli.LoadState();
            var usage = global::Cli.UsageToday() ?? [];
            DrawHeader(snap, usage);

            var choices = new List<string> { "Add a site", "Change a site", "Unlock a site" };
            if (snap.Unlocked.Count + snap.Pending.Count > 0) choices.Add("Waiting changes and unlocks");
            choices.AddRange(["Today's usage", "Open dashboard (charts)", "Open the WebBlocker window", "Quit"]);

            var pick = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title("What do you want to do?")
                .HighlightStyle(new Style(Color.DodgerBlue1, decoration: Decoration.Bold))
                .AddChoices(choices));

            switch (pick)
            {
                case "Add a site": AddSite(); break;
                case "Change a site": ChangeSite(snap); break;
                case "Unlock a site": UnlockSite(snap); break;
                case "Waiting changes and unlocks": Waiting(snap); break;
                case "Today's usage": Today(usage); break;
                case "Open dashboard (charts)":
                    var path = Dashboard.Write(snap.Rules, snap.LimitReached, snap.Unlocked.Select(u => u.Domain));
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    break;
                case "Open the WebBlocker window": OpenWindow(); break;
                default: AnsiConsole.Clear(); return 0;
            }
        }
    }

    // ---- Screens ---------------------------------------------------------------------------

    private static void DrawHeader(global::Cli.Snapshot snap, Dictionary<string, TimeSpan> usage)
    {
        var status = snap.ViaService ? "[green]● running[/]" : "[red]● service not running[/] (run [bold]webblocker install[/])";
        AnsiConsole.Write(new Rule($"[bold]WebBlocker[/]  {status}").LeftJustified().RuleStyle("grey"));
        AnsiConsole.WriteLine();

        if (snap.Rules.Sites.Count == 0)
            AnsiConsole.MarkupLine("  [grey]No sites yet. Pick \"Add a site\" to start.[/]");
        else
        {
            var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey)
                .AddColumn("Site").AddColumn("Status").AddColumn(new TableColumn("Today").RightAligned());
            foreach (var r in snap.Rules.Sites.OrderBy(r => r.Domain))
                table.AddRow(Markup.Escape(r.Domain), StatusOf(snap, r), Markup.Escape(global::Cli.Format(Used(r, usage))));
            AnsiConsole.Write(table);
        }

        foreach (var u in snap.Unlocked)
            AnsiConsole.MarkupLine($"  [dodgerblue1]◔[/] {Markup.Escape(u.Domain)} unlocked until {u.UntilUtc.ToLocalTime():h:mm tt}");
        foreach (var p in snap.Pending)
            AnsiConsole.MarkupLine($"  [yellow]⧗[/] Waiting: {Markup.Escape(p.Description)} at {p.ActivateAtUtc.ToLocalTime():h:mm tt}");
        AnsiConsole.WriteLine();
    }

    private static string StatusOf(global::Cli.Snapshot snap, BlockRule r)
    {
        var unlock = snap.Unlocked.FirstOrDefault(u => u.Domain.Equals(r.Domain, StringComparison.OrdinalIgnoreCase));
        if (!r.Enabled) return "[grey]off[/]";
        if (unlock is not null) return $"[dodgerblue1]unlocked until {unlock.UntilUtc.ToLocalTime():h:mm tt}[/]";
        if (r.DailyLimitMinutes is not { } m) return "[red]blocked[/]";
        return snap.LimitReached.Contains(r.Domain, StringComparer.OrdinalIgnoreCase)
            ? $"[red]time up[/] ({m} min a day)"
            : $"[green]{m} min a day[/]";
    }

    private static TimeSpan Used(BlockRule r, Dictionary<string, TimeSpan> usage) =>
        usage.Where(kv => r.Matches(kv.Key)).Aggregate(TimeSpan.Zero, (s, kv) => s + kv.Value);

    private static void AddSite()
    {
        var site = AnsiConsole.Prompt(new TextPrompt<string>("Site to block (e.g. [grey]reddit.com[/]), or empty to go back:").AllowEmpty());
        if (string.IsNullOrWhiteSpace(site)) return;
        string domain;
        try { domain = DomainName.Normalize(site); }
        catch (ArgumentException e) { Pause($"[red]{Markup.Escape(e.Message)}[/]"); return; }

        var kind = AnsiConsole.Prompt(new SelectionPrompt<string>()
            .Title($"How should [bold]{Markup.Escape(domain)}[/] be blocked?")
            .AddChoices("Always blocked", "Allow some minutes a day, then block", Back));
        if (kind == Back) return;
        int? limit = kind == "Always blocked" ? null : AskMinutes("Minutes a day:", 30, 1440);
        Do(new PipeRequest(Commands.Add, domain, LimitMinutes: limit));
    }

    private static void ChangeSite(global::Cli.Snapshot snap)
    {
        var rule = PickSite(snap.Rules.Sites, "Which site?");
        if (rule is null) return;

        var actions = new List<string>();
        var unlocked = snap.Unlocked.Any(u => u.Domain.Equals(rule.Domain, StringComparison.OrdinalIgnoreCase));
        if (rule.Enabled && !unlocked) actions.Add("Unlock for a while");
        if (unlocked) actions.Add("Re-lock now");
        actions.Add(rule.DailyLimitMinutes is null ? "Give it a daily limit instead" : "Change the daily limit");
        if (rule.DailyLimitMinutes is not null) actions.Add("Always block it (no limit)");
        actions.Add(rule.Enabled ? "Turn off (keep in list)" : "Turn back on");
        actions.AddRange(["Remove", Back]);

        var a = AnsiConsole.Prompt(new SelectionPrompt<string>().Title($"[bold]{Markup.Escape(rule.Domain)}[/]").AddChoices(actions));
        switch (a)
        {
            case "Unlock for a while": Unlock(rule.Domain, snap.Rules.Unlock.MaxUnlockMinutes); break;
            case "Re-lock now": Do(new PipeRequest(Commands.Relock, rule.Domain)); break;
            case "Give it a daily limit instead" or "Change the daily limit":
                Do(new PipeRequest(Commands.SetLimit, rule.Domain, LimitMinutes: AskMinutes("Minutes a day:", rule.DailyLimitMinutes ?? 30, 1440)));
                break;
            case "Always block it (no limit)": Do(new PipeRequest(Commands.SetLimit, rule.Domain, LimitMinutes: 0)); break;
            case "Turn off (keep in list)": Do(new PipeRequest(Commands.SetEnabled, rule.Domain, Enabled: false)); break;
            case "Turn back on": Do(new PipeRequest(Commands.SetEnabled, rule.Domain, Enabled: true)); break;
            case "Remove":
                if (AnsiConsole.Confirm($"Remove {Markup.Escape(rule.Domain)}?", defaultValue: false))
                    Do(new PipeRequest(Commands.Remove, rule.Domain));
                break;
        }
    }

    private static void UnlockSite(global::Cli.Snapshot snap)
    {
        var open = snap.Unlocked.Select(u => u.Domain).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rule = PickSite(snap.Rules.Sites.Where(r => r.Enabled && !open.Contains(r.Domain)), "Unlock which site?");
        if (rule is not null) Unlock(rule.Domain, snap.Rules.Unlock.MaxUnlockMinutes);
    }

    private static void Unlock(string domain, int max) =>
        Do(new PipeRequest(Commands.Unlock, domain, Minutes: AskMinutes($"Unlock for how many minutes? (1-{max})", Math.Min(ServiceCore.DefaultUnlockMinutes, max), max)));

    private static void Waiting(global::Cli.Snapshot snap)
    {
        var items = new Dictionary<string, PipeRequest>();
        foreach (var u in snap.Unlocked)
            items[$"Re-lock {u.Domain} now (unlocked until {u.UntilUtc.ToLocalTime():h:mm tt})"] = new PipeRequest(Commands.Relock, u.Domain);
        foreach (var p in snap.Pending)
            items[$"Cancel: {p.Description} at {p.ActivateAtUtc.ToLocalTime():h:mm tt}"] = new PipeRequest(Commands.Cancel, PendingId: p.Id);
        var pick = AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Pick one").AddChoices([.. items.Keys.Select(Markup.Escape), Back]));
        var match = items.FirstOrDefault(kv => Markup.Escape(kv.Key) == pick);
        if (match.Value is not null) Do(match.Value);
    }

    private static void Today(Dictionary<string, TimeSpan> usage)
    {
        AnsiConsole.Clear();
        if (usage.Count == 0) { Pause("Nothing recorded today yet."); return; }
        var total = usage.Values.Aggregate(TimeSpan.Zero, (s, t) => s + t);
        AnsiConsole.MarkupLine($"[bold]Today: {(global::Cli.Format(total))}[/] in the browser\n");
        var chart = new BarChart().Width(70);
        foreach (var (host, t) in usage.OrderByDescending(kv => kv.Value).Take(15))
            chart.AddItem(Markup.Escape(host), Math.Round(t.TotalMinutes, 1), Color.DodgerBlue1);
        AnsiConsole.Write(chart);
        AnsiConsole.MarkupLine("[grey](minutes)[/]");
        Pause();
    }

    private static void OpenWindow()
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "WebBlocker.Agent.exe");
        if (!File.Exists(agent)) { Pause("[red]Couldn't find the tray app next to webblocker.exe.[/]"); return; }
        Process.Start(new ProcessStartInfo(agent, "--open") { UseShellExecute = true });
    }

    // ---- Helpers ---------------------------------------------------------------------------

    /// <summary>Sends a request; if it needs typing, shows the challenge right here.</summary>
    private static void Do(PipeRequest request)
    {
        var response = PipeClient.TrySend(request);
        if (response is null) { Pause("[red]The WebBlocker service isn't running.[/] Run [bold]webblocker install[/]."); return; }
        if (response is { Ok: false, Challenge: { } challenge })
        {
            AnsiConsole.WriteLine();
            response = global::Cli.AnswerChallenge(response.Message, challenge);
            if (response is null) { Pause("Cancelled; nothing changed."); return; }
        }
        Pause(response.Ok ? $"[green]✓[/] {Markup.Escape(response.Message)}" : $"[red]{Markup.Escape(response.Message)}[/]");
    }

    private static BlockRule? PickSite(IEnumerable<BlockRule> rules, string title)
    {
        var list = rules.OrderBy(r => r.Domain).ToList();
        if (list.Count == 0) { Pause("No sites to pick from."); return null; }
        var pick = AnsiConsole.Prompt(new SelectionPrompt<string>().Title(title).PageSize(15)
            .AddChoices([.. list.Select(r => r.Domain), Back]));
        return list.FirstOrDefault(r => r.Domain == pick);
    }

    private static int AskMinutes(string question, int initial, int max) =>
        AnsiConsole.Prompt(new TextPrompt<int>(question).DefaultValue(initial)
            .Validate(m => m >= 1 && m <= max ? ValidationResult.Success() : ValidationResult.Error($"Pick 1 to {max}.")));

    private static void Pause(string? message = null)
    {
        if (message is not null) AnsiConsole.MarkupLine(message);
        AnsiConsole.MarkupLine("[grey]Press any key...[/]");
        Console.ReadKey(intercept: true);
    }
}
