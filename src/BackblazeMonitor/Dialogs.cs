using System.Runtime.InteropServices;
using BackblazeMonitor.Core;

namespace BackblazeMonitor;

/// <summary>Modal box that asks for the time windows: one per line ("08:00-22:00=3"), each with its days.</summary>
internal sealed class ScheduleDialog : Form
{
    private const int TextWidth = 120;
    private const int DayWidth = 54;
    private const int RowHeight = 28;
    private const int InnerWidth = TextWidth + 8 + 7 * DayWidth;

    private readonly List<(TextBox Text, CheckBox[] Days)> _rows = new();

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
        Font = SystemFonts.MessageBoxFont ?? Font;

        // The prompt takes the height its text needs with the system font; the lines and the buttons sit below it
        var promptHeight = DialogLayout.TextHeight(ScheduleTexts.Prompt, Font, InnerWidth, DeviceDpi);
        Controls.Add(new Label
        {
            Text = ScheduleTexts.Prompt,
            Location = new Point(12, 12),
            Size = new Size(InnerWidth, promptHeight),
            AutoSize = false,
        });
        var top = 12 + promptHeight + 8;
        var tab = 0;
        for (var i = 0; i < Math.Max(ScheduleTexts.Lines, initial.Windows.Count); i++, top += RowHeight)
        {
            var window = i < initial.Windows.Count ? initial.Windows[i] : null;
            var text = new TextBox
            {
                Text = window?.Hours ?? "",
                Location = new Point(12, top),
                Size = new Size(TextWidth, 23),
                TabIndex = tab++,
                AccessibleName = $"Time window {i + 1}",
            };
            var days = LimitWindow.Week.Select((d, n) => new CheckBox
            {
                Text = d.Name,
                Tag = d.Bit,
                Checked = ((window?.Days ?? LimitWindow.EveryDay) & d.Bit) != 0,
                Location = new Point(12 + TextWidth + 8 + n * DayWidth, top + 1),
                Size = new Size(DayWidth - 1, 22),
                TabIndex = tab++,
                AccessibleName = $"{d.Day}, time window {i + 1}",
            }).ToArray();
            _rows.Add((text, days));
            Controls.Add(text);
            Controls.AddRange(days);
        }

        // The finish with the windows being typed, before they are applied; or the line that is not right
        var effect = new Label
        {
            Location = new Point(12, top + 2),
            Size = new Size(InnerWidth, 18),
            AutoSize = false,
            AutoEllipsis = true,
        };
        top += 24;
        var ok = new Button
        {
            Text = "OK",
            DialogResult = DialogResult.OK,
            Location = new Point(12 + InnerWidth - 156, top),
            Size = new Size(75, 26),
            TabIndex = tab++,
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(12 + InnerWidth - 75, top),
            Size = new Size(75, 26),
            TabIndex = tab,
        };
        ClientSize = new Size(InnerWidth + 24, top + 26 + 8);
        Controls.AddRange(new Control[] { effect, ok, cancel });
        AcceptButton = ok;
        CancelButton = cancel;

        void Recheck()
        {
            var wrong = Lines.FirstOrDefault(l => LimitWindow.Parse(l) is null);
            effect.Text = wrong is null ? preview(Spec) : "Not a time window: " + wrong;
            ok.Enabled = Schedule.Parse(Spec) is not null;
        }

        foreach (var (text, days) in _rows)
        {
            text.TextChanged += (_, _) => Recheck();
            foreach (var d in days) d.CheckedChanged += (_, _) => Recheck();
        }

        Recheck();
        ResumeLayout(false);
        Shown += (_, _) =>
        {
            _rows[0].Text.SelectAll();
            _rows[0].Text.Focus();
        };
    }

    // The lines filled in, days included
    private IEnumerable<string> Lines => _rows
        .Where(r => !string.IsNullOrWhiteSpace(r.Text.Text))
        .Select(r => LimitWindow.WithDays(r.Text.Text.Trim(), r.Days.Where(d => d.Checked).Sum(d => (int)d.Tag!)));

    private string Spec => string.Join("; ", Lines);

    /// <summary>Shows the box. Returns the specification, days included, or <c>null</c> when cancelled.</summary>
    /// <param name="preview">Text shown under the lines for what is typed so far.</param>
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

/// <summary>A window with a monospaced text: read-only, or to be checked, cut down and copied.</summary>
internal static class TextDialog
{
    /// <summary>Shows the text in a modal window.</summary>
    /// <param name="copyHint">What to say next to a Copy button, which takes the text as edited; <c>null</c> = no button, read-only.</param>
    public static void Show(IWin32Window? owner, string title, string text, bool topMost, Font mono, string? copyHint = null)
    {
        using var f = new Form
        {
            Text = title,
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            ClientSize = copyHint is null ? new Size(560, 250) : new Size(720, 480),
            TopMost = topMost,
            ShowInTaskbar = false,
            MinimizeBox = false,
        };
        f.AutoScaleDimensions = new SizeF(96f, 96f);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        var t = new TextBox
        {
            Multiline = true,
            ReadOnly = copyHint is null,
            // The table is monospaced and aligned by spaces: no wrapping, and bars to reach what does not fit
            WordWrap = false,
            ScrollBars = ScrollBars.Both,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            Font = mono,
            Text = text,
            AccessibleName = title,
            BackColor = SystemColors.Window,
        };
        f.Controls.Add(t); // first, so that it fills what the bar leaves
        if (copyHint is not null)
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(6), WrapContents = false };
            var copy = new Button { Text = "Copy", AutoSize = true };
            var hint = new Label { Text = copyHint, AutoSize = true, Anchor = AnchorStyles.Left };
            copy.Click += (_, _) =>
            {
                try
                {
                    if (t.TextLength > 0) Clipboard.SetText(t.Text);
                    hint.Text = "Copied.";
                }
                catch (ExternalException)
                {
                    hint.Text = "Another program holds the clipboard: try again.";
                }
            };
            bar.Controls.AddRange(new Control[] { copy, hint });
            f.Controls.Add(bar);
        }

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
