using BackblazeMonitor.Core;

namespace BackblazeMonitor;

/// <summary>Modal box that asks for the time window ("08:00-22:00=3") and its days. Replaces the VisualBasic InputBox.</summary>
internal sealed class ScheduleDialog : Form
{
    private readonly TextBox _text;
    private readonly List<CheckBox> _days = new();

    // What is typed and ticked, as one specification
    private string Spec => Schedule.WithDays(_text.Text.Trim(), _days.Where(d => d.Checked).Sum(d => (int)d.Tag!));

    private ScheduleDialog(Schedule initial, bool topMost, Func<string, string> preview)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = ScheduleTexts.Title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = topMost;
        ClientSize = new Size(400, 210);
        Font = SystemFonts.MessageBoxFont ?? Font;

        // The prompt takes the height its text needs with the system font; the field and the buttons sit below it
        var promptHeight = DialogLayout.TextHeight(ScheduleTexts.Prompt, Font, 376, DeviceDpi);
        var prompt = new Label
        {
            Text = ScheduleTexts.Prompt,
            Location = new Point(12, 12),
            Size = new Size(376, promptHeight),
            AutoSize = false,
        };
        var fieldTop = 12 + promptHeight + 8;
        _text = new TextBox
        {
            Text = initial.Hours,
            Location = new Point(12, fieldTop),
            Size = new Size(376, 23),
            TabIndex = 0,
            AccessibleName = "Time window",
        };
        foreach (var (name, day, bit) in Schedule.Week)
        {
            _days.Add(new CheckBox
            {
                Text = name,
                Tag = bit,
                Checked = (initial.Days & bit) != 0,
                Location = new Point(12 + _days.Count * 54, fieldTop + 30),
                Size = new Size(53, 22),
                TabIndex = 1 + _days.Count,
                AccessibleName = day.ToString(),
            });
        }

        // The finish with the window being typed, before it is applied
        var effect = new Label
        {
            Text = preview(Spec),
            Location = new Point(12, fieldTop + 56),
            Size = new Size(376, 18),
            AutoSize = false,
            AutoEllipsis = true,
        };
        var ok = new Button
        {
            Text = "OK",
            DialogResult = DialogResult.OK,
            Location = new Point(232, fieldTop + 78),
            Size = new Size(75, 26),
            TabIndex = 8,
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(313, fieldTop + 78),
            Size = new Size(75, 26),
            TabIndex = 9,
        };
        ClientSize = new Size(400, fieldTop + 78 + 26 + 8);
        Controls.AddRange(new Control[] { prompt, _text, effect, ok, cancel });
        Controls.AddRange(_days.ToArray<Control>());
        _text.TextChanged += (_, _) => effect.Text = preview(Spec);
        foreach (var d in _days)
        {
            d.CheckedChanged += (_, _) =>
            {
                effect.Text = preview(Spec);
                ok.Enabled = _days.Any(x => x.Checked);
            };
        }

        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        Shown += (_, _) =>
        {
            _text.SelectAll();
            _text.Focus();
        };
    }

    /// <summary>Shows the box. Returns the specification, days included, or <c>null</c> when cancelled.</summary>
    /// <param name="preview">Text shown under the field for what is typed so far.</param>
    public static string? Prompt(IWin32Window? owner, Schedule initial, bool topMost, Func<string, string> preview)
    {
        using var d = new ScheduleDialog(initial, topMost, preview);
        d.StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent; // near the window that asked
        var r = owner is null ? d.ShowDialog() : d.ShowDialog(owner);
        return r == DialogResult.OK ? d.Spec : null;
    }
}

/// <summary>Sizes a dialog to its text.</summary>
internal static class DialogLayout
{
    /// <summary>Height of <paramref name="text"/> wrapped at <paramref name="width"/> in <paramref name="font"/>, never less than the 130 px the box was drawn for.</summary>
    public static int TextHeight(string text, Font font, int width, int dpi) =>
        // The font is already at screen DPI and AutoScale will scale the layout: measure in pixels, answer in 96-DPI units
        Math.Max(130, TextRenderer.MeasureText(text, font, new Size(width * dpi / 96, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height * 96 / dpi + 4);
}

/// <summary>Answer of the start box.</summary>
internal enum StartChoice
{
    Cancel,
    Start,
    StartWithVacation,
}

/// <summary>
/// Start confirmation with a third button that sets the vacation mode first (MessageBox cannot do three
/// custom buttons).
/// </summary>
internal static class StartChoiceDialog
{
    public static StartChoice Show(IWin32Window? owner, string text, bool topMost)
    {
        var choice = StartChoice.Cancel;
        using var f = new Form
        {
            Text = "Confirmation",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            TopMost = topMost,
            ClientSize = new Size(430, 170),
        };
        f.SuspendLayout(); // otherwise AutoScale runs now, before there is any control to scale
        f.AutoScaleDimensions = new SizeF(96f, 96f);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.Font = SystemFonts.MessageBoxFont ?? f.Font;
        var label = new Label { Text = text, Location = new Point(58, 16), Size = new Size(356, 96), AutoSize = false };
        using var warning = SystemIcons.Warning.ToBitmap(); // a PictureBox does not dispose its image: this does, after the dialog
        var icon = new PictureBox { Image = warning, Location = new Point(16, 18), Size = new Size(32, 32) };
        var start = new Button { Text = "Start", Location = new Point(16, 126), Size = new Size(110, 28), TabIndex = 0 };
        var vacation = new Button
        {
            Text = $"Start + vacation {Vacation.DefaultHours} h",
            Location = new Point(134, 126),
            Size = new Size(180, 28),
            TabIndex = 1,
        };
        var cancel = new Button { Text = "Cancel", Location = new Point(322, 126), Size = new Size(90, 28), TabIndex = 2 };
        start.Click += (_, _) =>
        {
            choice = StartChoice.Start;
            f.Close();
        };
        vacation.Click += (_, _) =>
        {
            choice = StartChoice.StartWithVacation;
            f.Close();
        };
        cancel.Click += (_, _) => f.Close();
        f.Controls.AddRange(new Control[] { label, icon, start, vacation, cancel });
        f.ResumeLayout(false);
        f.PerformLayout();
        f.AcceptButton = start;
        f.CancelButton = cancel;
        if (owner is null) f.ShowDialog();
        else f.ShowDialog(owner);
        return choice;
    }
}

/// <summary>The "Progress per disk" window: a read-only monospaced text.</summary>
internal static class VolumeProgressDialog
{
    /// <summary>Shows the text in a modal window.</summary>
    public static void Show(IWin32Window? owner, string text, bool topMost, Font mono)
    {
        using var f = new Form
        {
            Text = "Progress per disk",
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            ClientSize = new Size(560, 250),
            TopMost = topMost,
            ShowInTaskbar = false,
            MinimizeBox = false,
        };
        f.AutoScaleDimensions = new SizeF(96f, 96f);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        var t = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            // The table is monospaced and aligned by spaces: no wrapping, and bars to reach what does not fit
            WordWrap = false,
            ScrollBars = ScrollBars.Both,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            Font = mono,
            Text = text,
            AccessibleName = "Progress per disk",
            BackColor = SystemColors.Window,
        };
        f.Controls.Add(t);
        f.KeyPreview = true;
        f.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) f.Close();
        };
        f.Shown += (_, _) => t.Select(0, 0);
        if (owner is null) f.ShowDialog();
        else f.ShowDialog(owner);
    }
}
