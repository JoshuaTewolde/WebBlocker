using System.Diagnostics;
using WebBlocker.Core;

namespace WebBlocker.Agent;

/// <summary>
/// The WebBlocker window: every site with its status and today's time, buttons for
/// everything you can do, and what's waiting. Opened from the tray, the Start menu or "weblock".
/// </summary>
internal sealed class MainForm : Form
{
    private readonly Func<Dictionary<string, TimeSpan>> _usage;
    private readonly Action _openDashboard;

    private readonly Label _status = new() { AutoSize = true, Font = new Font("Segoe UI", 10f), Padding = new Padding(0, 0, 0, 6) };
    private readonly ListView _sites = new()
    {
        View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        Dock = DockStyle.Fill, Font = new Font("Segoe UI", 10f),
    };
    private readonly ListView _waiting = new()
    {
        View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        Dock = DockStyle.Fill, Font = new Font("Segoe UI", 9.5f), HeaderStyle = ColumnHeaderStyle.None,
    };

    private readonly Button _add = Btn("Add a site...");
    private readonly Button _unlock = Btn("Unlock...");
    private readonly Button _relock = Btn("Re-lock now");
    private readonly Button _limit = Btn("Daily limit...");
    private readonly Button _toggle = Btn("Turn off");
    private readonly Button _remove = Btn("Remove...");
    private readonly Button _cancel = Btn("Cancel / re-lock");
    private readonly Button _dashboard = Btn("Open dashboard");

    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 5000 };
    private PipeResponse? _state;

    public MainForm(Func<Dictionary<string, TimeSpan>> usage, Action openDashboard)
    {
        _usage = usage;
        _openDashboard = openDashboard;
        Text = "WebBlocker";
        Icon = SystemIcons.Shield;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(760, 560);
        MinimumSize = new Size(600, 420);
        Font = new Font("Segoe UI", 9.5f);
        Padding = new Padding(12);

        _sites.Columns.Add("Site", 220);
        _sites.Columns.Add("Status", 260);
        _sites.Columns.Add("Today", 90, HorizontalAlignment.Right);
        _waiting.Columns.Add("", 640);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Right, Width = 150, WrapContents = false };
        buttons.Controls.AddRange([_add, Spacer(), _unlock, _relock, _limit, _toggle, _remove, Spacer(), _dashboard]);

        var waitingBox = new Panel { Dock = DockStyle.Fill };
        var waitingButtons = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 150 };
        waitingButtons.Controls.Add(_cancel);
        waitingBox.Controls.Add(_waiting);
        waitingBox.Controls.Add(waitingButtons);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var top = new Panel { Dock = DockStyle.Fill };
        top.Controls.Add(_sites);
        top.Controls.Add(buttons);
        layout.Controls.Add(_status);
        layout.Controls.Add(top);
        layout.Controls.Add(new Label { Text = "Unlocks and waiting changes", AutoSize = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Padding = new Padding(0, 10, 0, 4) });
        layout.Controls.Add(waitingBox);
        layout.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(0, 8, 0, 0),
            Text = "Loosening a block (unlock, remove, turn off, a bigger limit) means typing a random text, then a short wait.",
        });
        Controls.Add(layout);

        _add.Click += (_, _) => AddSite();
        _unlock.Click += (_, _) => { if (Selected() is { } r) Unlock(r); };
        _relock.Click += (_, _) => { if (Selected() is { } r) Do(new PipeRequest(Commands.Relock, r.Domain)); };
        _limit.Click += (_, _) => { if (Selected() is { } r) ChangeLimit(r); };
        _toggle.Click += (_, _) => { if (Selected() is { } r) Do(new PipeRequest(Commands.SetEnabled, r.Domain, Enabled: !r.Enabled)); };
        _remove.Click += (_, _) =>
        {
            if (Selected() is { } r && MessageBox.Show(this, $"Remove {r.Domain}?", "WebBlocker", MessageBoxButtons.YesNo) == DialogResult.Yes)
                Do(new PipeRequest(Commands.Remove, r.Domain));
        };
        _cancel.Click += (_, _) => { if (_waiting.SelectedItems.Count > 0 && _waiting.SelectedItems[0].Tag is PipeRequest req) Do(req); };
        _dashboard.Click += (_, _) => _openDashboard();
        _sites.SelectedIndexChanged += (_, _) => UpdateButtons();
        _sites.DoubleClick += (_, _) => { if (Selected() is { } r) ChangeLimit(r); };
        _waiting.SelectedIndexChanged += (_, _) => UpdateButtons();
        _refresh.Tick += (_, _) => Reload();
        Shown += (_, _) => { Reload(); _refresh.Start(); };
        FormClosed += (_, _) => _refresh.Dispose();
    }

    private static Button Btn(string text) => new() { Text = text, Width = 140, Height = 32, Margin = new Padding(4, 2, 4, 2) };
    private static Control Spacer() => new Panel { Height = 10, Width = 1 };

    // ---- Showing ---------------------------------------------------------------------------

    private void Reload()
    {
        var keep = Selected()?.Domain;
        _state = PipeClient.TrySend(new PipeRequest(Commands.Status));
        var rules = _state?.Rules ?? new RuleSet();
        var usage = _usage();

        _status.Text = _state is null
            ? "⚠ The WebBlocker service isn't running. Run \"webblocker install\" in a terminal."
            : $"Running · {rules.Sites.Count(r => r.Enabled)} sites in effect · {_state.BlockedHostCount} hostnames blocked right now";

        _sites.BeginUpdate();
        _sites.Items.Clear();
        foreach (var r in rules.Sites.OrderBy(r => r.Domain))
        {
            var used = usage.Where(kv => r.Matches(kv.Key)).Aggregate(TimeSpan.Zero, (s, kv) => s + kv.Value);
            var item = new ListViewItem([r.Domain, StatusOf(r), Format(used)]) { Tag = r };
            if (!r.Enabled) item.ForeColor = SystemColors.GrayText;
            _sites.Items.Add(item);
            if (r.Domain == keep) item.Selected = true;
        }
        if (_sites.Items.Count == 0) _sites.Items.Add(new ListViewItem(["No sites yet: click \"Add a site...\"", "", ""]) { ForeColor = SystemColors.GrayText });
        _sites.EndUpdate();

        _waiting.BeginUpdate();
        _waiting.Items.Clear();
        foreach (var u in _state?.Unlocked ?? [])
            _waiting.Items.Add(new ListViewItem($"◔  {u.Domain} is unlocked until {u.UntilUtc.ToLocalTime():h:mm tt}") { Tag = new PipeRequest(Commands.Relock, u.Domain) });
        foreach (var p in _state?.Pending ?? [])
            _waiting.Items.Add(new ListViewItem($"⧗  Waiting: {p.Description} at {p.ActivateAtUtc.ToLocalTime():h:mm tt}") { Tag = new PipeRequest(Commands.Cancel, PendingId: p.Id) });
        if (_waiting.Items.Count == 0) _waiting.Items.Add(new ListViewItem("Nothing waiting.") { ForeColor = SystemColors.GrayText });
        _waiting.EndUpdate();

        UpdateButtons();
    }

    private string StatusOf(BlockRule r)
    {
        var unlock = _state?.Unlocked?.FirstOrDefault(u => u.Domain.Equals(r.Domain, StringComparison.OrdinalIgnoreCase));
        if (!r.Enabled) return "Off";
        if (unlock is not null) return $"Unlocked until {unlock.UntilUtc.ToLocalTime():h:mm tt}";
        if (r.DailyLimitMinutes is not { } m) return "Blocked";
        return (_state?.LimitReached ?? []).Contains(r.Domain, StringComparer.OrdinalIgnoreCase)
            ? $"Time's up ({m} min a day)" : $"{m} min a day";
    }

    private BlockRule? Selected() => _sites.SelectedItems.Count > 0 ? _sites.SelectedItems[0].Tag as BlockRule : null;

    private bool IsUnlocked(BlockRule r) =>
        _state?.Unlocked?.Any(u => u.Domain.Equals(r.Domain, StringComparison.OrdinalIgnoreCase)) == true;

    private void UpdateButtons()
    {
        var r = Selected();
        var up = _state is not null;
        _add.Enabled = up;
        _unlock.Enabled = up && r is { Enabled: true } && !IsUnlocked(r);
        _relock.Enabled = up && r is not null && IsUnlocked(r);
        _limit.Enabled = _toggle.Enabled = _remove.Enabled = up && r is not null;
        _toggle.Text = r is { Enabled: false } ? "Turn on" : "Turn off";
        _cancel.Enabled = up && _waiting.SelectedItems.Count > 0 && _waiting.SelectedItems[0].Tag is PipeRequest;
    }

    // ---- Actions ---------------------------------------------------------------------------

    private void AddSite()
    {
        using var dlg = new AddSiteForm();
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        Do(new PipeRequest(Commands.Add, dlg.Domain, LimitMinutes: dlg.LimitMinutes));
    }

    private void Unlock(BlockRule r)
    {
        var max = _state?.Rules?.Unlock.MaxUnlockMinutes ?? 60;
        var m = AskNumber.Show(this, $"Unlock {r.Domain}", $"Unlock for how many minutes? (1 to {max})", Math.Min(ServiceCore.DefaultUnlockMinutes, max), 1, max);
        if (m is { } minutes) Do(new PipeRequest(Commands.Unlock, r.Domain, Minutes: minutes));
    }

    private void ChangeLimit(BlockRule r)
    {
        var m = AskNumber.Show(this, $"Daily limit for {r.Domain}",
            "Minutes a day before it's blocked. 0 = always blocked.", r.DailyLimitMinutes ?? 0, 0, 1440);
        if (m is { } minutes) Do(new PipeRequest(Commands.SetLimit, r.Domain, LimitMinutes: minutes));
    }

    /// <summary>Sends a request; loosening ones show the typing dialog first.</summary>
    private void Do(PipeRequest request)
    {
        var response = PipeClient.TrySend(request);
        if (response is null)
            MessageBox.Show(this, "The WebBlocker service isn't running.", "WebBlocker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else if (response.Challenge is { } challenge)
        {
            using var dlg = new ChallengeForm(challenge);
            dlg.ShowDialog(this);
        }
        else if (!response.Ok)
            MessageBox.Show(this, response.Message, "WebBlocker", MessageBoxButtons.OK, MessageBoxIcon.Information);
        Reload();
    }

    private static string Format(TimeSpan t) =>
        t == TimeSpan.Zero ? "" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";
}

/// <summary>Type the random text by hand to confirm a loosening.</summary>
internal sealed class ChallengeForm : Form
{
    public ChallengeForm(Challenge challenge)
    {
        Text = "WebBlocker: type to confirm";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 9.5f);

        var intro = new Label { AutoSize = false, Width = 520, Height = 40,
            Text = $"To {challenge.Description}, type this text by hand. Then it happens after {challenge.DelayMinutes} minutes." };
        var text = new Label { AutoSize = false, Width = 520, Height = 30 + 26 * ((challenge.Text.Length + 29) / 30),
            Font = new Font("Consolas", 13f), BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(6),
            Text = ChallengeText.Group(challenge.Text) };
        var answer = new NoPasteTextBox { Width = 520, Font = new Font("Consolas", 12f) };
        var result = new Label { AutoSize = false, Width = 520, Height = 40, ForeColor = Color.Firebrick };
        var submit = new Button { Text = "Submit", AutoSize = true };
        var close = new Button { Text = "Never mind", AutoSize = true, DialogResult = DialogResult.Cancel };

        void Submit()
        {
            var r = PipeClient.TrySend(new PipeRequest(Commands.Confirm, ChallengeId: challenge.Id, Answer: answer.Text));
            if (r is { Ok: true })
            {
                MessageBox.Show(this, r.Message, "WebBlocker");
                DialogResult = DialogResult.OK;
            }
            else result.Text = r?.Message ?? "The WebBlocker service isn't running.";
        }
        submit.Click += (_, _) => Submit();
        answer.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Submit(); } };

        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange([submit, close]);
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.AddRange([intro, text, new Label { Text = "Type it here (pasting is blocked; spaces don't matter):", AutoSize = true }, answer, result, buttons]);
        Controls.Add(layout);
        CancelButton = close;
        Shown += (_, _) => answer.Focus();
    }
}

internal sealed class AddSiteForm : Form
{
    private readonly TextBox _site = new() { Width = 300 };
    private readonly RadioButton _always = new() { Text = "Always blocked", Checked = true, AutoSize = true };
    private readonly RadioButton _limited = new() { Text = "Allow", AutoSize = true };
    private readonly NumericUpDown _minutes = new() { Minimum = 1, Maximum = 1440, Value = 30, Width = 70, Enabled = false };

    public string Domain { get; private set; } = "";
    public int? LimitMinutes => _limited.Checked ? (int)_minutes.Value : null;

    public AddSiteForm()
    {
        Text = "Add a site";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 9.5f);

        var ok = new Button { Text = "Block it", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var error = new Label { AutoSize = true, ForeColor = Color.Firebrick };
        _limited.CheckedChanged += (_, _) => _minutes.Enabled = _limited.Checked;
        ok.Click += (_, _) =>
        {
            try { Domain = DomainName.Normalize(_site.Text); DialogResult = DialogResult.OK; }
            catch (ArgumentException e) { error.Text = e.Message; }
        };

        var limitRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        limitRow.Controls.AddRange([_limited, _minutes, new Label { Text = "minutes a day, then block", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }]);
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange([ok, cancel]);
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.AddRange([new Label { Text = "Site (e.g. reddit.com):", AutoSize = true }, _site, _always, limitRow, error, buttons]);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}

internal static class AskNumber
{
    public static int? Show(IWin32Window owner, string title, string question, int initial, int min, int max)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(16), Font = new Font("Segoe UI", 9.5f),
        };
        var number = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(initial, min, max), Width = 90 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange([ok, cancel]);
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.AddRange([new Label { Text = question, AutoSize = true }, number, buttons]);
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(owner) == DialogResult.OK ? (int)number.Value : null;
    }
}
