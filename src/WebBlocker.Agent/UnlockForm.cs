using WebBlocker.Core;

namespace WebBlocker.Agent;

/// <summary>
/// "Unlock a site": pick a site and a duration, get a random text from the service, type
/// it by hand, then the unlock starts after the waiting period.
/// </summary>
internal sealed class UnlockForm : Form
{
    private readonly ComboBox _site = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly NumericUpDown _minutes = new() { Minimum = 1, Maximum = 60, Value = ServiceCore.DefaultUnlockMinutes, Width = 70 };
    private readonly Button _getText = new() { Text = "Get the text to type", AutoSize = true };
    private readonly Label _intro = new() { AutoSize = false, Width = 500, Height = 40 };
    private readonly Label _challenge = new()
    {
        AutoSize = false, Width = 500, Height = 130,
        Font = new Font("Consolas", 13f), BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(6),
    };
    private readonly NoPasteTextBox _answer = new() { Width = 500, Font = new Font("Consolas", 12f), Enabled = false };
    private readonly Button _submit = new() { Text = "Submit", AutoSize = true, Enabled = false };
    private readonly Label _result = new() { AutoSize = false, Width = 500, Height = 60 };

    private Challenge? _current;

    public UnlockForm(PipeResponse status)
    {
        Text = "WebBlocker: unlock a site";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        TopMost = true;

        var rules = status.Rules ?? new RuleSet();
        _minutes.Maximum = Math.Max(1, rules.Unlock.MaxUnlockMinutes);
        foreach (var r in rules.Sites.Where(r => r.Enabled).OrderBy(r => r.Domain)) _site.Items.Add(r.Domain);
        if (_site.Items.Count > 0) _site.SelectedIndex = 0;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var pick = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        pick.Controls.AddRange([
            new Label { Text = "Site", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _site,
            new Label { Text = "for", AutoSize = true, Padding = new Padding(6, 6, 0, 0) }, _minutes,
            new Label { Text = "minutes", AutoSize = true, Padding = new Padding(0, 6, 0, 0) },
        ]);
        layout.Controls.AddRange([pick, _getText, _intro, _challenge,
            new Label { Text = "Type it here (pasting is blocked; spaces don't matter):", AutoSize = true },
            _answer, _submit, _result]);
        Controls.Add(layout);

        _intro.Text = $"You'll type a random text by hand. The unlock then starts after {rules.Unlock.DelayMinutes} minutes, " +
                      "and the text gets longer each time today.";
        _getText.Click += (_, _) => GetChallenge();
        _submit.Click += (_, _) => Submit();
        _answer.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Submit(); } };
        AcceptButton = null;
    }

    private void GetChallenge()
    {
        if (_site.SelectedItem is not string domain) return;
        var response = PipeClient.TrySend(new PipeRequest(Commands.Unlock, domain, Minutes: (int)_minutes.Value));
        if (response is null) { _result.Text = "The WebBlocker service isn't running."; return; }
        if (response.Challenge is not { } challenge) { _result.Text = response.Message; return; }

        _current = challenge;
        _challenge.Text = ChallengeText.Group(challenge.Text);
        _answer.Enabled = _submit.Enabled = true;
        _answer.Clear();
        _answer.Focus();
        _site.Enabled = _minutes.Enabled = false;
        _result.Text = "";
    }

    private void Submit()
    {
        if (_current is null) return;
        var response = PipeClient.TrySend(new PipeRequest(Commands.Confirm, ChallengeId: _current.Id, Answer: _answer.Text));
        if (response is null) { _result.Text = "The WebBlocker service isn't running."; return; }
        _result.Text = response.Message;
        if (response.Ok)
        {
            _answer.Enabled = _submit.Enabled = _getText.Enabled = false;
            _current = null;
        }
    }
}

internal static class ChallengeText
{
    /// <summary>Groups of 5, 30 characters to a line, for easier reading.</summary>
    public static string Group(string text)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (i > 0 && i % 30 == 0) sb.Append('\n');
            else if (i > 0 && i % 5 == 0) sb.Append(' ');
            sb.Append(text[i]);
        }
        return sb.ToString();
    }
}

/// <summary>A text box that refuses pasted text: no shortcuts, no WM_PASTE, no multi-character jumps.</summary>
internal sealed class NoPasteTextBox : TextBox
{
    private const int WM_PASTE = 0x0302;
    private string _last = "";

    public NoPasteTextBox()
    {
        ShortcutsEnabled = false;   // no Ctrl+V, Shift+Insert or right-click menu
        AllowDrop = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_PASTE) return;
        base.WndProc(ref m);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        // Typing adds one character at a time; anything bigger came from somewhere else.
        if (Text.Length - _last.Length > 1)
        {
            var caret = Math.Min(_last.Length, SelectionStart);
            Text = _last;
            SelectionStart = caret;
            return;
        }
        _last = Text;
        base.OnTextChanged(e);
    }
}
