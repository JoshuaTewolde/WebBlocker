using System.Diagnostics;
using System.IO;
using WebBlocker.Core;

namespace WebBlocker.Agent;

/// <summary>
/// The tray icon, plus a background thread that once a second reads the browser in front,
/// feeds the tracker, and carries out what it decides (close a tab, warn, report a used-up limit).
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private static readonly TimeSpan PolicyRefresh = TimeSpan.FromSeconds(10);

    private readonly NotifyIcon _icon;
    private readonly Control _ui = new();          // for running code on the UI thread
    private readonly HistoryStore _history;
    private readonly Tracker _tracker;
    private readonly BrowserWatcher _watcher = new();
    private readonly AudioMonitor _audio = new();
    private readonly Thread _loop;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _stateLock = new();
    private readonly Log _log = new(Path.Combine(AppPaths.UserDir, "agent.log"));

    private RuleSet _rules = new();
    private PipeResponse? _lastStatus;
    private Dictionary<string, DateTime> _unlocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unlockWarned = new(StringComparer.OrdinalIgnoreCase);
    private bool _serviceRunning;
    private bool _firefoxChecked;

    public const string OpenEventName = @"Local\WebBlocker.Agent.Open";
    private readonly EventWaitHandle _openSignal = new(false, EventResetMode.AutoReset, OpenEventName);

    public TrayContext(bool openWindow = false)
    {
        _ui.CreateControl();
        _history = new HistoryStore(HistoryStore.DefaultPath);
        _tracker = new Tracker(_history);
        _tracker.SeedUsage(LocalDay.Of(DateTime.UtcNow), _history.TimeByHostSince(LocalDay.StartUtc(DateTime.UtcNow)));

        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => BuildMenu(menu);
        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "WebBlocker",
            Visible = true,
            ContextMenuStrip = menu,
        };
        BuildMenu(menu);
        _icon.DoubleClick += (_, _) => ShowMain();

        // "weblock" / the Start menu start a second copy with --open, which signals this one.
        new Thread(() =>
        {
            while (WaitHandle.WaitAny([_openSignal, _stop.Token.WaitHandle]) == 0) OnUi(ShowMain);
        }) { IsBackground = true, Name = "WebBlocker open signal" }.Start();
        if (openWindow) OnUi(ShowMain);

        _loop = new Thread(Loop) { IsBackground = true, Name = "WebBlocker watcher" };
        _loop.SetApartmentState(ApartmentState.MTA);
        _loop.Start();
        _log.Write("Agent started");
    }

    private void Loop()
    {
        var nextRefresh = DateTime.MinValue;
        while (!_stop.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                if (started >= nextRefresh)
                {
                    RefreshPolicy();
                    nextRefresh = started + PolicyRefresh;
                }

                var snap = _watcher.ReadForeground();
                var idle = Native.IdleTime();
                // Only ask Windows about sound when it matters: no input for a while.
                if (snap is not null && idle >= Tracker.IdleCutoff)
                    snap = snap with { PlayingAudio = _audio.PlayingProcesses().Any(p => BrowserWatcher.DisplayName(p) == snap.Browser) };
                IReadOnlyList<TrackerAction> actions;
                lock (_stateLock) actions = _tracker.Tick(DateTime.UtcNow, snap, idle);
                foreach (var action in actions) Carry(action);
            }
            catch (Exception e)
            {
                _log.Write($"Tick failed: {e}");
            }

            var wait = TimeSpan.FromSeconds(1) - (DateTime.UtcNow - started);
            if (wait > TimeSpan.Zero) _stop.Token.WaitHandle.WaitOne(wait);
        }
    }

    private void RefreshPolicy()
    {
        var status = PipeClient.TrySend(new PipeRequest(Commands.Status));
        _serviceRunning = status is { Ok: true };
        if (status is { Ok: true, Rules: { } rules })
        {
            _rules = rules;
            _lastStatus = status;
            var unlocks = (status.Unlocked ?? []).ToDictionary(u => u.Domain, u => u.UntilUtc, StringComparer.OrdinalIgnoreCase);
            lock (_stateLock) _tracker.SetPolicy(rules, status.LimitReached ?? [], unlocks.Keys);
            AnnounceUnlockChanges(unlocks);
        }
        else if (!_serviceRunning)
        {
            // No service: still enforce what's in rules.json by closing tabs.
            try
            {
                _rules = new RulesStore(RulesStore.DefaultPath).Load();
                lock (_stateLock) _tracker.SetPolicy(_rules, _tracker.LimitReachedDomains.ToList());
            }
            catch (IOException) { }
        }

        // Firefox's own encrypted DNS skips the hosts file; turn it off once there's something to block.
        if (!_firefoxChecked && _rules.Sites.Count > 0)
        {
            _firefoxChecked = true;
            try
            {
                var changed = new FirefoxDohManager(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)).TurnOffDoh();
                if (changed.Count > 0)
                    Notify("Firefox", "Turned off Firefox's own DNS-over-HTTPS so blocks apply. Restart Firefox.");
            }
            catch (Exception e) { _log.Write($"Firefox setting failed: {e.Message}"); }
        }
    }

    private void AnnounceUnlockChanges(Dictionary<string, DateTime> now)
    {
        foreach (var (domain, until) in now)
        {
            if (!_unlocks.ContainsKey(domain))
                Notify("Unlocked", $"{domain} is unlocked until {until.ToLocalTime():h:mm tt}.");
            else if (until - DateTime.UtcNow <= TimeSpan.FromMinutes(1) && _unlockWarned.Add(domain))
                Notify("1 minute left", $"{domain} locks again in about a minute.");
        }
        foreach (var domain in _unlocks.Keys.Where(d => !now.ContainsKey(d)))
        {
            _unlockWarned.Remove(domain);
            Notify("Blocked again", $"{domain} is blocked again.");
        }
        _unlocks = now;
    }

    private void Carry(TrackerAction action)
    {
        switch (action)
        {
            case CloseTab close:
                if (CloseIfStillShowing(close))
                {
                    _log.Write($"Closed tab: {close.Host}");
                    Notify("Blocked", close.Reason);
                }
                break;
            case Notify n:
                Notify(n.Title, n.Message);
                break;
            case ReportLimitReached r:
                var response = PipeClient.TrySend(new PipeRequest(Commands.LimitReached, r.Domain));
                _log.Write($"Limit reached: {r.Domain} (service: {response?.Message ?? "not running"})");
                break;
        }
    }

    /// <summary>Re-reads the window right before pressing Ctrl+W, so the wrong tab is never closed.</summary>
    private bool CloseIfStillShowing(CloseTab close)
    {
        var snap = _watcher.ReadForeground();
        if (snap is null || snap.Window != close.Window || snap.AddressBarFocused) return false;
        if (!string.Equals(DomainName.HostFromAddressBar(snap.AddressBar), close.Host, StringComparison.OrdinalIgnoreCase)) return false;
        Native.PressCtrlW();
        return true;
    }

    private void Notify(string title, string message) =>
        OnUi(() => _icon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info));

    private void OnUi(Action action)
    {
        if (_ui.IsHandleCreated) _ui.BeginInvoke(action);
    }

    private void BuildMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var open = new ToolStripMenuItem("Open WebBlocker", null, (_, _) => ShowMain()) { Font = new Font(menu.Font, FontStyle.Bold) };
        menu.Items.Add(open);
        menu.Items.Add(new ToolStripMenuItem(_serviceRunning ? "WebBlocker: running" : "WebBlocker: service not running") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        var today = new ToolStripMenuItem("Today");
        Dictionary<string, TimeSpan> usage;
        lock (_stateLock) usage = new(_tracker.UsageByHost);
        foreach (var (host, time) in usage.OrderByDescending(kv => kv.Value).Take(15))
            today.DropDownItems.Add(new ToolStripMenuItem($"{Format(time),8}   {host}") { Enabled = false });
        if (today.DropDownItems.Count == 0) today.DropDownItems.Add(new ToolStripMenuItem("Nothing yet") { Enabled = false });
        menu.Items.Add(today);

        var sites = new ToolStripMenuItem("Rules");
        foreach (var rule in _rules.Sites.OrderBy(r => r.Domain))
        {
            string text;
            if (!rule.Enabled) text = $"{rule.Domain}  (off)";
            else if (_unlocks.TryGetValue(rule.Domain, out var until)) text = $"{rule.Domain}  (unlocked until {until.ToLocalTime():h:mm tt})";
            else if (rule.DailyLimitMinutes is { } m)
            {
                TimeSpan used;
                lock (_stateLock) used = _tracker.UsageFor(rule);
                text = $"{rule.Domain}  {Format(used)} of {m}m";
            }
            else text = $"{rule.Domain}  (blocked)";
            sites.DropDownItems.Add(new ToolStripMenuItem(text) { Enabled = false });
        }
        if (sites.DropDownItems.Count == 0) sites.DropDownItems.Add(new ToolStripMenuItem("No rules yet") { Enabled = false });
        menu.Items.Add(sites);

        menu.Items.Add(new ToolStripSeparator());
        var status = _lastStatus;
        foreach (var u in status?.Unlocked ?? [])
        {
            var domain = u.Domain;
            menu.Items.Add($"{domain} unlocked until {u.UntilUtc.ToLocalTime():h:mm tt}: re-lock now", null,
                (_, _) => Request(new PipeRequest(Commands.Relock, domain)));
        }
        foreach (var p in status?.Pending ?? [])
        {
            var id = p.Id;
            menu.Items.Add($"Waiting: {p.Description} at {p.ActivateAtUtc.ToLocalTime():h:mm tt}: cancel", null,
                (_, _) => Request(new PipeRequest(Commands.Cancel, PendingId: id)));
        }
        var unlock = menu.Items.Add("Unlock a site...", null, (_, _) => ShowUnlock());
        unlock.Enabled = _serviceRunning && _rules.Sites.Any(r => r.Enabled);
        menu.Items.Add("Open dashboard", null, (_, _) => OpenDashboard());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open data folder", null, (_, _) =>
            Process.Start(new ProcessStartInfo(AppPaths.UserDir) { UseShellExecute = true }));
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
    }

    private MainForm? _main;

    private void ShowMain()
    {
        if (_main is { IsDisposed: false })
        {
            if (_main.WindowState == FormWindowState.Minimized) _main.WindowState = FormWindowState.Normal;
            _main.Activate();
            return;
        }
        _main = new MainForm(() => { lock (_stateLock) return new Dictionary<string, TimeSpan>(_tracker.UsageByHost); }, OpenDashboard);
        _main.Show();
        _main.Activate();
    }

    private UnlockForm? _unlockForm;

    private void ShowUnlock()
    {
        if (_unlockForm is { IsDisposed: false }) { _unlockForm.Activate(); return; }
        var status = PipeClient.TrySend(new PipeRequest(Commands.Status));
        if (status is null) { Notify("WebBlocker", "The service isn't running."); return; }
        _unlockForm = new UnlockForm(status);
        _unlockForm.Show();
    }

    private void Request(PipeRequest request)
    {
        var response = PipeClient.TrySend(request);
        Notify("WebBlocker", response?.Message ?? "The service isn't running.");
        _lastStatus = response is { Rules: not null } ? response : _lastStatus;
    }

    private void OpenDashboard()
    {
        try
        {
            var status = _lastStatus;
            var path = Dashboard.Write(_rules, status?.LimitReached ?? [], (status?.Unlocked ?? []).Select(u => u.Domain));
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            _log.Write($"Dashboard failed: {e}");
            Notify("WebBlocker", "Couldn't build the dashboard; see agent.log.");
        }
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";

    protected override void ExitThreadCore()
    {
        _stop.Cancel();
        _loop.Join(TimeSpan.FromSeconds(3));
        lock (_stateLock) _tracker.Flush();
        _history.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _log.Write("Agent stopped");
        base.ExitThreadCore();
    }
}

internal sealed class Log(string path)
{
    private readonly Lock _lock = new();

    public void Write(string message)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
    }
}
