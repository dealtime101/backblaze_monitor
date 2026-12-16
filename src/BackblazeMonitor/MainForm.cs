using System.Diagnostics;
using BackblazeMonitor.Core;

namespace BackblazeMonitor;

/// <summary>
/// The tile. State and event handling; the controls are built in MainForm.Layout.cs and the logic that can be
/// tested lives in BackblazeMonitor.Core.
/// </summary>
internal sealed partial class MainForm : Form, ITrayHost
{
    private const int HeavyReadChars = 4 * 1024 * 1024;

    private readonly Settings _settings;
    private readonly List<QosChoice> _choices = QosChoices.All.ToList();
    private readonly LogMonitor _monitor = new(BzPaths.LogDir, AppPaths.History, AppPaths.Daily);
    private readonly PastDays _pastDays;
    private readonly RemainingTracker _remaining = new();
    private readonly BzInfoSync _bzSync = new();
    private readonly VolumeSampleStore _volumes = new(AppPaths.Volumes);
    private readonly CompleteBackup _complete = new(AppPaths.Complete);
    private readonly AlertTracker _alerts = new();
    private readonly EventJournal _events = new(AppPaths.Events); // UI thread only
    private List<(float X, JournalEvent Event)> _marks = new();
    private readonly AlertPush _push;
    private string? _newVersion;
    private bool _updateBusy;
    private bool _updateFailed; // the last check had no answer
    private bool _updateSilentSaid;
    private DateTime _updateNotBefore; // UTC: no answer, tried again an hour later
    private readonly LimitMessageState _limitMsg = new();
    private readonly QosReadPacer _qosPacer = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = BzConstants.TickMs };
    private readonly HashSet<string> _loggedErrors = new();
    private DateTime _loggedErrorsSince = DateTime.UtcNow;
    private readonly TrayController _tray;

    private double? _usualRate; // bytes/s with no limit, as of the last pass
    private const string RemainTip = "Click or Enter: progress per disk";
    private IReadOnlyList<DiskAlert> _diskAlerts = Array.Empty<DiskAlert>(); // set by the worker, read once its pass is over

    private bool _busy;          // a tick is running (its worker thread owns the monitor objects)
    private bool _workerRunning; // BackgroundPass is running on its worker thread: the monitor collections are not readable
    private bool _acting;        // a privileged action or bzcli is running
    private bool _syncing;       // programmatic update of the limit menu
    private bool _qosReading;
    private bool _diagnosing;    // the diagnostic is being gathered or shown
    private double _qosBits = -1; // policy rate read last, -1 = not read yet
    private VacationState? _vac;  // last known state of the optional vacation mode
    private int _vacLeft = 1;     // ticks before the next state read
    private bool _vacBusy;        // a state read is running
    private bool _filesOpen;
    private string _filesKey = "";
    private int? _hoverX;
    private HistoryResult? _hist;
    private string _tipText = "";
    private string _tipHelp = "";
    private bool _canStart;
    private bool _canStop;
    private bool _canRestart;

    private sealed record PassResult(
        DateTime Now,
        BzInfoSyncResult? Bz,
        ServiceSnapshot? Service,
        bool ServiceFailed,
        PauseWitness? Witness);

    public MainForm()
    {
        _settings = Settings.Load(AppPaths.Settings);
        _pastDays = new PastDays(_monitor.Daily, from => DoneFiles.Read(BzPaths.DoneDir, from));
        _push = new AlertPush(_settings.AlertUrl, Environment.MachineName);
        BuildLayout();

        // Preferences first (units, period, pin), handlers after: checking the pin must not save
        _alerts.StallMin = _settings.StallAlertMin;
        _alerts.CompleteDays = _settings.CompleteAlertDays;
        _btnPin.Checked = _settings.TopMost;
        TopMost = _settings.TopMost;
        _graph.CurveFailed += ex => LogOnce("chart", ex);
        ReadFailures.Reported += (path, ex) => LogOnce("read " + Path.GetFileName(path), ex);
        _monitor.LoadHistory();
        _volumes.Load();
        _events.Load();
        Step("service log", () => _events.Import(
            ServiceLog.Read(BzPaths.ServiceLogDir, DateTime.UtcNow.AddDays(-7)), PauseWitness.Read(BzPaths.PauseWitnessPath), DateTime.Now));
        _events.Add(DateTime.Now, EventKind.Info, "Monitor started");

        _tray = new TrayController(this, AppIcon.Load(SystemInformation.SmallIconSize) ?? Icon);
        _tray.SetStatus(UiStyle.Gray, "Backblaze");

        WireEvents();
        ApplyLimitMessage();
    }

    // ---------- ITrayHost ----------
    bool ITrayHost.CanStart => _canStart;

    bool ITrayHost.CanStop => _canStop;

    bool ITrayHost.CanRestart => _canRestart;

    public bool ShowBits => _settings.ShowBits;

    int ITrayHost.Period => _settings.Period;

    public void ShowTile()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    public void RunService(ServiceAction action) => ConfirmServiceAction(action);

    bool ITrayHost.VacationEnabled => _settings.VacationEnabled;

    bool ITrayHost.CanFreeLimit => _qosBits > 0 || _settings.Schedule is not null;

    DateTime? ITrayHost.LimitFreeUntil => _settings.FreeUntil;

    void ITrayHost.FreeLimit(int hours)
    {
        if (_acting) return;
        var outcome = ApplyQos(LimitBreak.GetElevatedScript(hours), _settings.Schedule, LimitBreak.Request(hours), hours);
        if (LimitBreak.GetNotice(hours, outcome) is { } notice) _tray.Balloon(notice.Title, notice.Text, notice.IsError ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    string ITrayHost.VacationMenuText => Vacation.MenuText(_vac);

    bool ITrayHost.VacationStopEnabled => Vacation.StopEnabled(_vac);

    void ITrayHost.SetVacation(int hours) => SetVacation(hours);

    void ITrayHost.RefreshVacation() => _ = ReadVacationAsync();

    public void ToggleUnits()
    {
        _settings.ShowBits = !_settings.ShowBits;
        SaveSettings();
        RenderNetworkIfIdle();
    }

    public void SetPeriod(int period)
    {
        _settings.Period = Math.Clamp(period, 0, Periods.Count - 1);
        SaveSettings();
        RenderNetworkIfIdle();
    }

    public void ShowVolumes() => _ = ShowVolumesAsync();

    void ITrayHost.ShowEvents() => TextDialog.Show(Visible ? this : null, "Events of the last 7 days", _events.GetText(), TopMost, _style.Mono);

    // The three reports are read off the UI thread; the dialog opens once they are in.
    private async Task ShowVolumesAsync()
    {
        try
        {
            var vols = await Task.Run(() => BackupReports.ReadVolumes(
                SharedFile.ReadText(BzPaths.TotalPath),
                SharedFile.ReadText(BzPaths.RemainPath),
                SharedFile.ReadText(BzPaths.InfoPath)));
            if (IsDisposed) return;
            var text = VolumeSamples.GetText(vols, _volumes.Samples, DateTime.Now, _diskAlerts);
            TextDialog.Show(Visible ? this : null, "Progress per disk", text, TopMost, _style.Mono);
        }
        catch (Exception ex)
        {
            LogOnce("progress per disk", ex);
        }
    }

    void ITrayHost.ShowDiagnostic() => _ = ShowDiagnosticAsync();

    private async Task ShowDiagnosticAsync()
    {
        if (_diagnosing) return;
        _diagnosing = true;
        try
        {
            // Windows set by version 1.3 or before: their task is hidden from a standard account until they are applied again
            var hidden = _settings.Schedule is null ? "not installed"
                : "deleted, or hidden from this account: choose \"Time window...\" in the limit menu and press OK to install it again";
            // The slow reads (service, tasks, policy, files) are off the UI thread
            var (versions, service, tasks, errors) = await Task.Run(() =>
            {
                var v = new[]
                {
                    AppInfo.Title,
                    "Windows " + Environment.OSVersion.Version,
                    ".NET " + Environment.Version,
                    "Backblaze " + BackblazeVersion(),
                };
                var t = new[] { "Agent: " + PrivilegedRunner.DescribeAgent(), "Time windows: " + AgentTaskClient.Describe(BzConstants.ScheduleTask, hidden) };
                return (v, DescribeService(), t, Diagnostic.Tail(File.Exists(AppPaths.ErrorLog) ? SharedFile.ReadText(AppPaths.ErrorLog) : null));
            });
            while (_workerRunning) await Task.Delay(30); // the monitor collections are the worker's until then
            if (IsDisposed) return;

            var now = DateTime.Now;
            var newest = _monitor.Logs.Values.Max(e => e.Stamp);
            var schedule = _settings.Schedule;
            var text = Diagnostic.Build(
                versions,
                new (string, IEnumerable<string>)[]
                {
                    ("Service", new[] { service, _bzSync.Info.StateText, "Backblaze schedule: " + (_bzSync.Info.Schedule.Length > 0 ? _bzSync.Info.Schedule : "unknown") }),
                    ("Limit", new[]
                    {
                        "In place: " + (_qosBits < 0 ? "not read" : _qosBits == 0 ? "none" : QosChoices.LabelFor(_qosBits)),
                        "Time windows: " + (schedule is null ? "none" : schedule.Text + (_settings.FreeUntil is not null ? " (limit lifted for now)" : schedule.IsApplied(now, _qosBits) ? "" : " (NOT applied)")),
                    }),
                    ("Scheduled tasks", tasks),
                    ("Logs", new[]
                    {
                        $"Logs read: {_monitor.Logs.Count}, the newest written {Diagnostic.Age(newest?.ToLocalTime(), now)}",
                        "Last file sent: " + Diagnostic.Age(_monitor.LastSent, now),
                        "Network: " + _monitor.State,
                        Formatting.GetRemainingText(_remaining.Bytes, _remaining.Files, 0, now) + ", report written " + Diagnostic.Age(_remaining.StampUtc?.ToLocalTime(), now),
                        _complete.GetText(now.ToUniversalTime()),
                    }),
                    ("settings.txt", Diagnostic.SettingsLines(_settings)),
                    ("error.log", new[] { errors }),
                },
                Diagnostic.Secrets(_settings).Concat(new[]
                {
                    (AppPaths.Dir.TrimEnd('\\'), "<tile folder>"),
                    (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<user folder>"),
                    (Environment.UserName, "<user>"),
                    (Environment.MachineName, "<computer>"),
                }));
            TextDialog.Show(
                Visible ? this : null, "Diagnostic", text, TopMost, _style.Mono,
                "Nothing is sent. Check the text, delete what you like, then copy it into your message.");
        }
        catch (Exception ex)
        {
            LogOnce("diagnostic", ex);
        }
        finally
        {
            _diagnosing = false;
        }
    }

    private static string DescribeService()
    {
        try
        {
            var s = ServiceMonitor.Query(BzConstants.ServiceName);
            return s.Exists ? $"{BzConstants.ServiceName}: {s.Status}, start type {s.StartType}" : BzConstants.ServiceName + ": not found";
        }
        catch (Exception ex)
        {
            return $"{BzConstants.ServiceName}: not readable ({ex.GetType().Name})";
        }
    }

    private static string BackblazeVersion()
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(AppPaths.BzCli).FileVersion ?? "version unknown";
        }
        catch
        {
            return "version unknown (bzcli.exe not found)";
        }
    }

    public bool IsStartupEnabled() => StartupShortcut.IsEnabled();

    public void ToggleStartup() => StartupShortcut.Toggle();

    public void Quit() => Close();

    // ---------- Wiring ----------
    private void WireEvents()
    {
        _btnPin.CheckedChanged += (_, _) =>
        {
            TopMost = _btnPin.Checked;
            _settings.TopMost = _btnPin.Checked;
            SaveSettings();
        };

        // Left click: Mbps <-> MB/s; right click: next chart period
        MouseEventHandler toggleView = (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _settings.ShowBits = !_settings.ShowBits;
            else if (e.Button == MouseButtons.Right) _settings.Period = (_settings.Period + 1) % Periods.Count;
            else return;
            SaveSettings();
            RenderNetworkIfIdle();
        };
        _lblSpeed.MouseUp += toggleView;
        _lblUpIcon.MouseUp += toggleView;
        _graph.MouseUp += toggleView;
        _graph.MouseMove += (_, e) =>
        {
            if (e.X == _hoverX) return;
            _hoverX = e.X;
            UpdateHover();
        };
        _graph.MouseLeave += (_, _) =>
        {
            _hoverX = null;
            UpdateHover();
        };

        _lblRemain.Click += (_, _) => Guarded("progress per disk", ShowVolumes);
        _lblRemain.Activated += (_, _) => Guarded("progress per disk", ShowVolumes);
        // Keyboard: Enter or Space = left click (Mbps <-> MB/s), P = right click (next chart period)
        _lblSpeed.Activated += (_, _) =>
        {
            _settings.ShowBits = !_settings.ShowBits;
            SaveSettings();
            RenderNetworkIfIdle();
        };
        KeyEventHandler nextPeriod = (_, e) =>
        {
            if (e.KeyCode != Keys.P) return;
            e.Handled = true;
            _settings.Period = (_settings.Period + 1) % Periods.Count;
            SaveSettings();
            RenderNetworkIfIdle();
        };
        _lblSpeed.KeyDown += nextPeriod;
        _graph.KeyDown += nextPeriod;
        _graph.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Space) || e.Modifiers != Keys.None) return;
            e.Handled = true;
            _settings.ShowBits = !_settings.ShowBits;
            SaveSettings();
            RenderNetworkIfIdle();
        };
        _lblBzState.LinkClicked += (_, _) => Guarded("backblaze auto", SetBackblazeAuto);
        // On a closed drop-down list, an arrow or a letter commits the neighbouring entry at once, and a commit here
        // is a privileged action. So those keys only open the list, and the choice is applied when the list closes
        // (Escape leaves nothing committed) (BAC597.11).
        var limitCommitted = false;
        var limitOpenedAt = -1;
        _cboLimit.KeyDown += (_, e) =>
        {
            if (_cboLimit.DroppedDown || e.Alt) return;
            if (e.KeyCode is not (Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)) return;
            e.Handled = e.SuppressKeyPress = true;
            _cboLimit.DroppedDown = true;
        };
        _cboLimit.KeyPress += (_, e) =>
        {
            if (_cboLimit.DroppedDown || char.IsControl(e.KeyChar)) return;
            e.Handled = true;
            _cboLimit.DroppedDown = true;
        };
        _cboLimit.DropDown += (_, _) =>
        {
            limitCommitted = false;
            limitOpenedAt = _cboLimit.SelectedIndex;
        };
        _cboLimit.SelectionChangeCommitted += (_, _) => limitCommitted = true;
        // Deferred: the commit notification and the close notification do not come in a guaranteed order
        _cboLimit.DropDownClosed += (_, _) => BeginInvoke(() =>
        {
            if (!limitCommitted) return;
            limitCommitted = false;
            var i = _cboLimit.SelectedIndex;
            // Same entry as before: nothing to do, except "Time window..." which opens its dialog again
            if (i == limitOpenedAt && (i < 0 || i >= _choices.Count || _choices[i].Bits >= 0)) return;
            Guarded("limit", OnLimitCommitted);
        });
        // The mouse wheel over a drop-down list would change the limit unintentionally
        _cboLimit.MouseWheel += (_, e) =>
        {
            if (e is HandledMouseEventArgs h) h.Handled = true;
        };

        _btnStart.Click += (_, _) => Guarded("start", () => ConfirmServiceAction(ServiceAction.Start));
        _btnStop.Click += (_, _) => Guarded("stop", () => ConfirmServiceAction(ServiceAction.Stop));
        _btnRestart.Click += (_, _) => Guarded("restart", () => ConfirmServiceAction(ServiceAction.Restart));

        _btnFiles.Click += (_, _) => Guarded("files", ToggleRecentList);
        _lvFiles.ItemActivate += (_, _) => _ = OpenSelectedFileAsync();

        // When minimized, the tile leaves the taskbar for the notification area
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized) Hide();
        };
        FormClosing += (_, e) =>
        {
            if (_acting && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        };
        FormClosed += (_, _) => OnClosed();

        // The timer starts once the window is laid out and shown
        Shown += (_, _) =>
        {
            Guarded("startup shortcut", StartupShortcut.RepairIfStale);
            _timer.Start();
            _ = TickAsync();
        };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    private void Guarded(string where, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(where, ex);
        }
    }

    private void SaveSettings() => _settings.Save(AppPaths.Settings);

    private void OnClosed()
    {
        _timer.Stop();
        _events.Add(DateTime.Now, EventKind.Info, "Monitor closed");
        _tray.Dispose();
        // The process ends with the window, so a running tick's own save would never come: wait for its worker
        // (a few seconds at most), then save. If it does not finish, leave the file alone rather than race it.
        if (!_workerRunning || UiWait.Until(() => !_workerRunning, 5_000, 30)) _monitor.SaveHistory();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _components.Dispose();
            _push.Dispose();
        }

        base.Dispose(disposing);
        if (disposing)
        {
            _style.Dispose();
            _appIcon?.Dispose();
        }
    }

    // ---------- Tick ----------
    private async Task TickAsync()
    {
        if (_busy || _acting) return;
        _busy = true;
        try
        {
            _workerRunning = true;
            PassResult pass;
            try
            {
                pass = await Task.Run(BackgroundPass);
            }
            finally
            {
                _workerRunning = false;
            }

            // A pass that outlived the wait of BeginExclusive says nothing now: the service state it read may be
            // the action's own stop, before MarkAsked. The first tick after the action reads again
            if (_acting) return;
            ApplyPass(pass);
        }
        catch (Exception ex)
        {
            LogOnce("tick", ex);
            try
            {
                _lblUpdated.Text = "Update failed - retrying";
            }
            catch
            {
                // The window may be closing
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private void LogOnce(string where, Exception ex)
    {
        // Disk and process errors repeat every tick: one line per place and exception type (the message often carries
        // a path or a value, which would use any quota up), and the set starts over every hour so a later outage still shows.
        // Called from the UI thread and from the worker: the set is guarded, the write stays outside the lock
        bool first;
        lock (_loggedErrors)
        {
            if (DateTime.UtcNow - _loggedErrorsSince > TimeSpan.FromHours(1))
            {
                _loggedErrors.Clear();
                _loggedErrorsSince = DateTime.UtcNow;
            }

            first = _loggedErrors.Add(where + "|" + ex.GetType().Name);
        }

        if (first) ErrorLog.Write(where, ex);
    }

    private static DateTime? StampUtc(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LastWriteTimeUtc : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Everything that touches disk or the service manager, on a worker thread: the UI thread never waits on it
    /// (the first log read can take seconds). Each step is isolated: one failing does not stop the others.
    /// </summary>
    private PassResult BackgroundPass()
    {
        var now = DateTime.Now;
        var read = 0;
        Step("log sample", () => read = _monitor.Sample(now));
        Step("log refresh", () => _monitor.Refresh(now));
        Step("past days", () => _pastDays.Tick(now));
        Step("remaining", () =>
        {
            var r = _remaining.Refresh(StampUtc(BzPaths.RemainPath), () => SharedFile.ReadText(BzPaths.RemainPath));
            if (r == RemainingRefresh.Updated) RecordVolumes();
        });

        Step("complete backup", () => _complete.Note(_remaining.Bytes, _remaining.StampUtc, now.ToUniversalTime()));

        // A failed volumes.txt write is retried every pass, whatever the report does
        Step("volumes retry", _volumes.RetryPending);

        BzInfoSyncResult? bz = null;
        Step("bzinfo", () => bz = _bzSync.Sync(StampUtc(BzPaths.InfoPath), () => SharedFile.ReadText(BzPaths.InfoPath)));

        ServiceSnapshot? svc = null;
        var failed = false;
        try
        {
            svc = ServiceMonitor.Query(BzConstants.ServiceName);
        }
        catch (Exception ex)
        {
            failed = true;
            LogOnce("service query", ex);
        }

        // The first pass churns through hundreds of MB of text that the GC then keeps: give it back
        if (read > HeavyReadChars) GC.Collect();
        return new PassResult(now, bz, svc, failed, PauseWitness.Read(BzPaths.PauseWitnessPath));
    }

    private void Step(string where, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LogOnce(where, ex);
        }
    }

    // Called when the report changes (about once an hour): one extra read per hour
    private void RecordVolumes()
    {
        var info = SharedFile.ReadText(BzPaths.InfoPath);
        // Backblaze may keep an unplugged disk in its reports: without a sample, its last one says when it was last there
        var vols = BackupReports.ReadVolumes(SharedFile.ReadText(BzPaths.TotalPath), SharedFile.ReadText(BzPaths.RemainPath), info)
            .Where(v => Disks.IsConnected(v.Drive)).ToList();
        _volumes.ForgetRemoved(BackupReports.ReadChosen(info), Disks.IsConnected);
        _volumes.Record(vols, DateTimeOffset.Now.ToUnixTimeSeconds());
        if (vols.Count > 0) _diskAlerts = VolumeSamples.GetAlerts(_volumes.Samples, vols, _settings.DiskAlertDays, _settings.IgnoreDisks);
    }

    private void ApplyPass(PassResult r)
    {
        var now = r.Now;
        RenderNetwork(now);
        _ = UpdateRecentListAsync();
        RenderRemaining(now);
        RenderService(r.Service, r.ServiceFailed, now, r.Witness);
        _events.OnPass(now);
        SyncQos(now);
        RenderBzState(r.Bz);

        // One state read per ~5 min, off the UI thread: ssh can take seconds
        if (_settings.VacationEnabled && --_vacLeft <= 0)
        {
            _vacLeft = Vacation.ReadEveryTicks;
            _ = ReadVacationAsync();
        }

        var stall =_alerts.CheckStall(_monitor.LastSent, _remaining.Files, _bzSync.Info.Schedule, now);
        if (stall is not null) RaiseAlert(Alerts.StallTitle, stall, now);
        var incomplete = _alerts.CheckComplete(_complete, now.ToUniversalTime());
        if (incomplete is not null) RaiseAlert(Alerts.CompleteTitle, incomplete, now);
        var disks = _alerts.CheckDisks(_diskAlerts);
        if (disks.Raised is not null) RaiseAlert(Alerts.DiskTitle, disks.Raised, now);
        // The end of an alert is only sent away: on this screen the tile already shows it
        foreach (var over in _alerts.TakeRecoveries(_monitor.LastSent, _remaining.Files, _complete).Concat(disks.Over))
        {
            _push.Add(Alerts.RecoveredTitle, over, now);
            if (over != Alerts.RunningAgain) _events.Add(now, EventKind.Info, over); // the service has its own events
        }

        _ = FlushAlertsAsync();
        if (_settings.UpdateWeekly && DateTime.UtcNow >= _updateNotBefore && UpdateCheck.IsDue(_settings.UpdateChecked, DateTime.UtcNow)) _ = CheckUpdateAsync(asked: false);
    }

    private void RaiseAlert(string title, string text, DateTime now)
    {
        _tray.Balloon(title, text, ToolTipIcon.Warning);
        _push.Add(title, text, now); // leaves at the end of the pass
        if (title != Alerts.StopTitle) _events.Add(now, EventKind.Fault, title + ": " + text); // the service has its own events
    }

    private async Task FlushAlertsAsync()
    {
        try
        {
            if (await _push.FlushAsync(DateTime.UtcNow) is { } error) LogOnce("alert address", error);
        }
        catch (Exception ex)
        {
            LogOnce("alert address", ex);
        }
    }

    bool ITrayHost.AlertUrlEnabled => _push.Enabled;

    void ITrayHost.TestAlertUrl() => _ = TestAlertUrlAsync();

    private async Task TestAlertUrlAsync()
    {
        try
        {
            var error = await _push.TestAsync(DateTime.Now);
            if (IsDisposed) return;
            if (error is null) _tray.Balloon("Test alert sent", "Check that it arrived.", ToolTipIcon.Info);
            else _tray.Balloon("Test alert not sent", error, ToolTipIcon.Error);
        }
        catch (Exception ex)
        {
            LogOnce("alert test", ex);
        }
    }

    // ---------- New version ----------
    string ITrayHost.UpdateMenuText => UpdateCheck.MenuText(_newVersion, _updateFailed, _settings.UpdateChecked);

    bool ITrayHost.UpdateWeekly => _settings.UpdateWeekly;

    void ITrayHost.CheckUpdate() => _ = CheckUpdateAsync(asked: true);

    void ITrayHost.ToggleUpdateWeekly()
    {
        _settings.UpdateWeekly = !_settings.UpdateWeekly;
        _updateNotBefore = default;
        SaveSettings();
    }

    // asked: from the menu, so every result gets a box. The weekly check only speaks when there is a newer version.
    private async Task CheckUpdateAsync(bool asked)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        try
        {
            var found = await UpdateCheck.GetLatestAsync();
            if (IsDisposed) return;
            _updateFailed = found.Latest is null;
            if (found.Latest is not { } latest)
            {
                _updateNotBefore = DateTime.UtcNow.AddHours(1);
                if (asked)
                {
                    Msg("The check could not be done.\n\n" + found.Errors, "Updates", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                LogOnce("update check", new InvalidOperationException(found.Errors));
                if (_updateSilentSaid || !UpdateCheck.IsSilent(_settings.UpdateChecked, DateTime.UtcNow)) return;
                _updateSilentSaid = true; // once per run
                _tray.Balloon("No news of updates", "The weekly check has had no answer for a month. Click to open the download page.", ToolTipIcon.Warning, () => OpenUpdatePage(found.Page));
                return;
            }

            _newVersion = UpdateCheck.IsNewer(latest, AppInfo.Version) ? latest : null;
            _settings.UpdateChecked = DateTime.UtcNow;
            if (_settings.UpdateWeekly) SaveSettings();
            if (!asked)
            {
                if (_newVersion is not null) _tray.Balloon($"Version {latest} is available", "Click to open the download page.", ToolTipIcon.Info, () => OpenUpdatePage(found.Page));
            }
            else if (_newVersion is null)
            {
                Msg(UpdateCheck.GetUpToDate(found), "Updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (Msg(UpdateCheck.GetAsk(latest), "Updates", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                OpenUpdatePage(found.Page);
            }
        }
        catch (Exception ex)
        {
            LogOnce("update check", ex);
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private static void OpenUpdatePage(string page)
    {
        using var p = Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
    }

    // ---------- Rendering ----------
    private void RenderNetworkIfIdle()
    {
        // While a tick runs, its worker owns the monitor: the tick renders the new setting itself
        if (!_busy) RenderNetwork(DateTime.Now);
    }

    private void RenderNetwork(DateTime now)
    {
        var m = _monitor;
        var bits = _settings.ShowBits;
        var period = _settings.Period;
        var sending = m.State == NetState.Ok;

        _lblSpeed.Text = Formatting.FormatRate(m.Rate, bits);
        _lblSpeed.AccessibleName = "Upload rate: " + _lblSpeed.Text;
        _lblSpeed.ForeColor = sending ? UiStyle.Accent : UiStyle.IdleSpeed;
        _lblUpIcon.ForeColor = sending ? UiStyle.Accent : UiStyle.IdleIcon;
        _lblNetTag.Text = NetworkTexts.GetTag(m.State);

        _hist = m.GetHistory(period, now);
        _lblNetStats.Text = NetworkTexts.GetStatsText(m.State, period, _hist, m.Peak, m.Total, bits);
        _graph.AccessibleDescription = Periods.At(period).Tip + " : " + _lblNetStats.Text;

        // Tooltip: the current file, without flickering on every tick
        _tipHelp = NetworkTexts.GetTipHelp(period);
        var tip = NetworkTexts.GetTip(m.State, m.CurrentFile, _tipHelp);
        if (tip != _tipText)
        {
            _tipText = tip;
            _tipNet.SetToolTip(_lblSpeed, tip);
        }

        _graph.Points = m.Points;
        _graph.History = _hist;
        _graph.Period = period;
        _graph.State = m.State;
        _marks = EventJournal.GetMarks(_events.Events, _hist, period, _graph.ClientSize.Width, now);
        _graph.Marks = _marks.Select(k => new GraphMark(k.X, k.Event.Kind)).ToList();
        UpdateHover();
        _graph.Invalidate();
    }

    // Chart tooltip and marker: the hovered block first, then the help. Rewritten only when the pointed
    // block changes, otherwise the tooltip flickers.
    private void UpdateHover()
    {
        // The worker is rewriting the points: keep the last hit, the pass applied next redraws it.
        if (_workerRunning && _hoverX is not null) return;
        GraphHit? hit = null;
        if (_hoverX is { } x)
        {
            hit = GraphCurve.GetHit(_monitor.Points, _hist, _settings.Period, x, _graph.ClientSize.Width, DateTime.Now, _settings.ShowBits);
        }

        _graph.Hover = hit;
        var near = _hoverX is { } at ? EventJournal.GetHover(_marks, at, _graph.ClientSize.Width) : "";
        var tip = NetworkTexts.GetChartTip(hit, _tipHelp, _tipText, near);
        if (!string.Equals(tip, _tipNet.GetToolTip(_graph), StringComparison.Ordinal))
        {
            _tipNet.SetToolTip(_graph, tip);
            _graph.Invalidate();
        }
    }

    private void RenderRemaining(DateTime now)
    {
        var live = _monitor.Total / BzConstants.WindowSec;
        _usualRate = _monitor.GetUsualRate(_settings.Schedule, now);
        // A window saved but not applied (its task is gone) has no say in the finish
        double? seconds = null;
        if (_remaining.Bytes is > 0 and var bytes && _usualRate is { } usual)
        {
            if (_settings.FreeUntil is { } until) seconds = FinishEstimate.GetBreakSeconds(bytes, _settings.Schedule, _settings.FreeBack, usual, live, until.ToLocalTime(), now);
            else if (_settings.Schedule is { } window && window.IsApplied(now, _qosBits)) seconds = FinishEstimate.GetSeconds(bytes, window, usual, live, now);
        }

        _lblRemain.Text = Formatting.GetRemainingText(_remaining.Bytes, _remaining.Files, live, now, seconds);
        // Orange, and said in words too: a "!" on the line, the disks in the tooltip and for a screen reader
        var disks = string.Join("\n", _diskAlerts.Select(a => a.Text));
        if (disks.Length > 0) _lblRemain.Text = "! " + _lblRemain.Text;
        _lblRemain.ForeColor = disks.Length > 0 ? UiStyle.LinkAmber : UiStyle.Muted;
        _lblRemain.AccessibleName = disks.Length > 0 ? _lblRemain.Text + "\n" + disks : _lblRemain.Text;
        var tip = disks.Length > 0 ? disks + "\n" + RemainTip : RemainTip;
        if (_tipGeneral.GetToolTip(_lblRemain) != tip) _tipGeneral.SetToolTip(_lblRemain, tip);
        _lblComplete.Text = _complete.GetText(now.ToUniversalTime());
    }

    private void RenderService(ServiceSnapshot? snap, bool failed, DateTime now, PauseWitness? rawWitness)
    {
        string? statusForAlerts = null;
        Color color;
        var witness = _alerts.Effective(rawWitness);
        string? stopReason = null;
        if (snap is null)
        {
            // The query threw: show a harmless state and leave the alert tracker alone
            color = UiStyle.Gray;
            _lblStatus.Text = failed ? "Status unavailable" : "Loading...";
            _lblDetails.Text = failed ? "PID ?" : "";
            _canStart = _canStop = _canRestart = false;
        }
        else
        {
            var kind = ServiceText.Classify(snap.StatusOrNull);
            statusForAlerts = snap.Exists ? snap.Status : "";
            _lblStatus.Text = ServiceText.GetStatusText(snap.StatusOrNull);
            switch (kind)
            {
                case ServiceStatusKind.NotFound:
                    color = UiStyle.Gray;
                    _canStart = _canStop = _canRestart = false;
                    _lblDetails.Text = ServiceText.NotFoundDetails;
                    break;
                case ServiceStatusKind.Running:
                    color = UiStyle.Green;
                    (_canStart, _canStop, _canRestart) = (false, true, true);
                    break;
                case ServiceStatusKind.Stopped:
                    if (witness is not null)
                    {
                        // Wanted: not the red of a failure
                        color = UiStyle.Orange;
                        _lblStatus.Text = ServiceText.PausedByWitness;
                        stopReason = witness.Why;
                    }
                    else
                    {
                        color = UiStyle.Red;
                    }

                    (_canStart, _canStop, _canRestart) = (true, false, false);
                    break;
                case ServiceStatusKind.Paused:
                    // Stable, and it stays so until someone acts: not the all-disabled look of a transition
                    color = UiStyle.Orange;
                    (_canStart, _canStop, _canRestart) = (false, true, true);
                    break;
                default:
                    color = UiStyle.Orange;
                    _canStart = _canStop = _canRestart = false;
                    break;
            }

            if (snap.Exists) _lblDetails.Text = ServiceText.GetDetails(snap.StartType, snap.ProcessId, snap.WorkingSet, snap.PidFailed, stopReason);
        }

        _lblStatus.ForeColor = color;
        _dot.DotColor = color;
        _dot.AccessibleName = "Service status: " + _lblStatus.Text; // the colour alone says nothing to a screen reader
        _btnStart.Enabled = _canStart;
        _btnStop.Enabled = _canStop;
        _btnRestart.Enabled = _canRestart;
        _lblUpdated.Text = "Updated " + now.ToString("HH':'mm':'ss", BzConstants.Invariant);
        _tray.SetStatus(color, Formatting.GetTrayText(_lblStatus.Text, _lblSpeed.Text, _vac is { Active: true } ? _vac.Text : null));

        if (statusForAlerts is not null)
        {
            _events.OnService(statusForAlerts, now, witness);
            var msg = _alerts.OnServiceStatus(statusForAlerts, now, witness);
            if (msg is not null) RaiseAlert(Alerts.StopTitle, msg, now);
        }
    }

    private void RenderBzState(BzInfoSyncResult? result)
    {
        switch (result)
        {
            case BzInfoSyncResult.NotFound:
                _lblBzState.Text = BzInfo.NotFoundText;
                _lblBzState.LinkArea = new LinkArea(0, 0);
                // If the file comes back with the timestamp we last read, the line must still refresh
                _bzSync.Invalidate();
                break;
            case BzInfoSyncResult.Updated:
                var info = _bzSync.Info;
                _lblBzState.Text = info.StateText;
                _lblBzState.LinkArea = info.HasLink ? new LinkArea(0, _lblBzState.Text.Length) : new LinkArea(0, 0);
                break;
        }
    }

    // ---------- Limit ----------
    private void ApplyLimitMessage()
    {
        _lblLimitMsg.ForeColor = _limitMsg.Tone switch
        {
            MessageTone.Good => UiStyle.Green,
            MessageTone.Bad => UiStyle.Red,
            _ => UiStyle.Muted,
        };
        _lblLimitMsg.Text = _limitMsg.Text;
    }

    private void SetLimitMessage(string text, bool ok)
    {
        _limitMsg.Set(text, ok);
        ApplyLimitMessage();
    }

    private void SyncQos(DateTime now)
    {
        if (_settings.FreeUntil is not null && !LimitBreak.IsActive(_settings.FreeUntil, DateTime.UtcNow)) EndBreak();
        if (_limitMsg.Tick(_settings.Schedule, now, _qosBits, _settings.FreeUntil)) ApplyLimitMessage();
        if (_qosPacer.Due()) _ = ReadQosAsync();
    }

    // Windows brings the limit back by itself: here it is only said
    private void EndBreak()
    {
        _settings.FreeUntil = null;
        SaveSettings();
        _qosPacer.RequestSoon();
    }

    // The read runs in a hidden PowerShell: off the UI thread, one at a time
    private async Task ReadQosAsync()
    {
        if (_qosReading) return;
        _qosReading = true;
        try
        {
            var (bits, changedAt) = await Task.Run(() => (QosReader.Read(), QosReader.ChangedAt()));
            if (bits is { } b && !_acting) ApplyQosBits(b, changedAt);
        }
        catch (Exception ex)
        {
            LogOnce("qos read", ex);
        }
        finally
        {
            _qosReading = false;
        }
    }

    private void ApplyQosBits(double bits, DateTime? changedAt)
    {
        bits = Math.Round(bits);
        _qosBits = bits;
        if (bits > 0 && _settings.FreeUntil is not null) EndBreak(); // a limit set from elsewhere
        _events.OnLimit(bits, _settings.FreeUntil is null ? _settings.Schedule : null, DateTime.Now, changedAt);
        var idx = QosChoices.IndexOf(_choices, bits);
        // Policy set elsewhere with a value missing from the list: show its rate as is, in one custom entry
        // at the end that the next such value replaces (the menu does not pile up stale rates)
        if (idx < 0)
        {
            var text = QosChoices.LabelFor(bits);
            var custom = new QosChoice(text, (long)bits);
            idx = QosChoices.All.Count;
            if (_choices.Count > idx)
            {
                _choices[idx] = custom;
                _cboLimit.Items[idx] = text;
            }
            else
            {
                _choices.Add(custom);
                _cboLimit.Items.Add(text);
            }
        }

        if (_cboLimit.SelectedIndex == idx) return;
        _syncing = true;
        try
        {
            _cboLimit.SelectedIndex = idx;
        }
        finally
        {
            _syncing = false;
        }
    }

    // SelectionChangeCommitted fires only on a choice made in the drop-down, never on a resync
    private void OnLimitCommitted()
    {
        if (_syncing || _acting) return;
        var i = _cboLimit.SelectedIndex;
        if (i < 0 || i >= _choices.Count) return;
        var bits = _choices[i].Bits;
        if (bits >= 0)
        {
            ApplyQos(QosCommands.GetCommand(bits), null, bits.ToString(BzConstants.Invariant));
            return;
        }

        var was = _settings.Schedule ?? Schedule.Parse(ScheduleTexts.DefaultSpec)!;
        var txt = ScheduleDialog.Prompt(
            Visible ? this : null, was, TopMost, typed => FinishEstimate.GetPreview(typed, _remaining.Bytes, _usualRate, DateTime.Now));
        var s = Schedule.Parse(txt);
        if (s is not null)
        {
            ApplyQos(ScheduleCommands.GetSetup(s, DateTime.Today, AppPaths.PsHome, PrivilegedRunner.UserSid()), s, null);
            return;
        }

        if (!string.IsNullOrEmpty(txt)) SetLimitMessage(LimitMessages.InvalidWindow, false);
        _qosPacer.RequestSoon(); // cancelled or invalid: the menu goes back to the real state
    }

    // s: the window installed by the command, null for a fixed step (which removed it).
    // request: the step in bits for the agent, null for a window.
    // freeHours: the limit is lifted for that long; 0 = it is back, or another one ends the break.
    private ActionOutcome ApplyQos(string command, Schedule? s, string? request, int freeHours = 0)
    {
        _cboLimit.Enabled = false;
        _limitMsg.SetWorking();
        ApplyLimitMessage();
        Refresh();
        ActionOutcome outcome;
        try
        {
            outcome = RunPrivileged(request, command);
        }
        catch
        {
            SetLimitMessage(LimitMessages.Failed, false); // "working..." has no end of its own
            throw;
        }
        finally
        {
            _cboLimit.Enabled = true;
        }

        if (outcome == ActionOutcome.Done)
        {
            SetLimitMessage(LimitMessages.Applied, true);
            _settings.Schedule = s;
            if (_settings.FreeUntil is null) _settings.FreeBack = (long)Math.Max(0, _qosBits); // a longer break brings back the same limit
            _settings.FreeUntil = freeHours > 0 ? DateTime.UtcNow.AddHours(freeHours) : null;
            SaveSettings();
            if (freeHours > 0) _events.Add(DateTime.Now, EventKind.Info, $"Limit lifted for {freeHours} h from the tile", EventSource.Limit, "0");
        }
        else
        {
            SetLimitMessage(outcome == ActionOutcome.Unknown ? LimitMessages.Unfinished : LimitMessages.Failed, false);
        }

        _qosPacer.RequestSoon(); // re-read the real state on the next tick
        return outcome;
    }

    // ---------- Privileged actions ----------
    // For the duration of the action neither the window nor the tray menu accepts clicks (restart, Quit) and
    // the timer stops: a stop seen before AskedAt is recorded would raise a "Backblaze stopped" alert.
    private void BeginExclusive()
    {
        _acting = true;
        UiWait.Until(() => !_busy, 30_000, 30);
        Enabled = false;
        _tray.Enabled = false;
        _timer.Stop();
    }

    private void EndExclusive()
    {
        Enabled = true;
        _tray.Enabled = true;
        _timer.Start();
        _acting = false;
    }

    private ActionOutcome RunPrivileged(string? request, string command)
    {
        BeginExclusive();
        try
        {
            return PrivilegedRunner.Run(request, command);
        }
        finally
        {
            EndExclusive();
        }
    }

    private DialogResult Msg(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) =>
        Visible && WindowState != FormWindowState.Minimized
            ? MessageBox.Show(this, text, caption, buttons, icon)
            : MessageBox.Show(text, caption, buttons, icon);

    // Start and Stop ask for confirmation; Restart is bare by decision. Also called by the tray menu.
    private void ConfirmServiceAction(ServiceAction action)
    {
        if (_acting) return;
        var ask = ServiceCommands.GetConfirmation(action);
        if (action == ServiceAction.Start && _settings.VacationEnabled)
        {
            // Starting alone may be undone by whatever stopped the service: offer to hold that off first
            var choice = StartChoiceDialog.Show(Visible ? this : null, Vacation.StartAsk, TopMost);
            if (choice == StartChoice.Cancel) return;
            // Set BEFORE the start: otherwise the other tool may stop it again in between. A failed pose is
            // said here (the tile's message is lost when it is hidden), and the choice stays the user's.
            if (choice == StartChoice.StartWithVacation && !SetVacation(Vacation.DefaultHours) &&
                Msg(Vacation.PoseFailedAsk, "Vacation mode", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }
        }
        else if (ask is not null && Msg(ask, "Confirmation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        RunServiceAction(action);
    }

    // ---------- Vacation mode (optional, over ssh) ----------
    private async Task ReadVacationAsync()
    {
        if (!_settings.VacationEnabled || _vacBusy || _acting) return;
        _vacBusy = true;
        try
        {
            var (host, key) = (_settings.VacationHost, _settings.VacationKey);
            var (ok, text, code) = await Task.Run(() => VacationSsh.Run(host, key, "status"));
            _vac = Vacation.FromStatusCall(ok, text, code);
            _tray.UpdateVacation();
        }
        catch (Exception ex)
        {
            LogOnce("vacation", ex);
        }
        finally
        {
            _vacBusy = false;
        }
    }

    // 0 hours stops the mode. The window and the tray menu are locked meanwhile, the wait pumps messages. The
    // result is said where the limit messages are said.
    private bool SetVacation(int hours)
    {
        var command = Vacation.Command(hours);
        if (command is null || _acting || !_settings.VacationEnabled) return false;
        var (host, key) = (_settings.VacationHost, _settings.VacationKey);
        bool ok;
        BeginExclusive();
        try
        {
            var call = Task.Run(() => VacationSsh.Run(host, key, command));
            ok = UiWait.Until(() => call.IsCompleted, Vacation.TimeoutMs + 10_000) && call.Result.Ok;
        }
        finally
        {
            EndExclusive();
        }

        SetLimitMessage(Vacation.ResultMessage(hours, ok), ok);
        _vacLeft = 1; // read the state again on the next tick
        return ok;
    }

    // Waits for the action to finish: the state re-read afterwards is the real one. Refusal and failure are
    // reported in a balloon, since the action can also start from the tray menu with the tile hidden.
    private void RunServiceAction(ServiceAction action)
    {
        var outcome = RunPrivileged(ServiceCommands.RequestName(action), ServiceCommands.GetElevatedScript(action));
        // Recorded AFTER the action, at the time it ended: the 5 minutes of silence count from the stop, not from
        // the click (a UAC prompt left open for a few minutes would eat the guard). The timer is stopped meanwhile,
        // so no tick can see the stop before this. A failed stop or restart can leave the service stopped, and that
        // stop is ours; only a declined UAC prompt (nothing attempted) records nothing.
        if (action != ServiceAction.Start && ActionOutcomes.CountsAsAsked(outcome))
        {
            _alerts.MarkAsked(DateTime.Now);
            // A restart that worked stopped and started with the timer off, no pass saw it; otherwise the stop is still to be seen
            if (action == ServiceAction.Restart && outcome == ActionOutcome.Done) _events.Add(DateTime.Now, EventKind.Info, "Service restarted from the tile", EventSource.Service, "Running");
            else _events.MarkAsked(DateTime.Now);
        }

        try
        {
            RenderService(ServiceMonitor.Query(BzConstants.ServiceName), false, DateTime.Now, PauseWitness.Read(BzPaths.PauseWitnessPath));
        }
        catch (Exception ex)
        {
            LogOnce("service query", ex);
        }

        var notice = ActionNotices.ForServiceAction(action, outcome, _lblStatus.Text);
        if (notice is not null)
        {
            _tray.Balloon(notice.Title, notice.Text, notice.IsError ? ToolTipIcon.Error : ToolTipIcon.Warning);
        }
    }

    // Switches Backblaze to "Automatic Threading/Throttle": it then manages threads and slider itself, and our
    // QoS policy remains the cap.
    private void SetBackblazeAuto()
    {
        if (_acting) return;
        if (!BzCli.Exists())
        {
            Msg(BzAutoCommands.MissingText, BzAutoCommands.MissingTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (Msg(BzAutoCommands.ConfirmText, BzAutoCommands.ConfirmTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        BzAutoOutcome outcome;
        BeginExclusive();
        try
        {
            outcome = BzCli.EnableAuto();
        }
        finally
        {
            EndExclusive();
        }

        var (text, ok) = LimitMessages.ForAuto(outcome);
        SetLimitMessage(text, ok);
        _bzSync.Invalidate(); // force a re-read of bzinfo.xml
    }

    // ---------- Last files sent ----------
    // When opened, the window grows downward, or moves up rather than leaving the screen; when reopened, the
    // list is rebuilt (sizes re-read).
    private void ToggleRecentList()
    {
        _filesOpen = !_filesOpen;
        _lvFiles.Visible = _filesOpen;
        var h = _filesOpen ? _lvFiles.Bottom + 14 : _btnFiles.Bottom + 6;
        ClientSize = new Size(ClientSize.Width, h);
        _btnFiles.Text = FilesButtonText + (_filesOpen ? ArrowUp : ArrowDown);
        // The arrow is a drawing for a screen reader: the state is said in words
        _btnFiles.AccessibleDescription = _filesOpen ? "Expanded" : "Collapsed";
        var wa = Screen.FromRectangle(Bounds).WorkingArea;
        if (Bottom > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
        _filesKey = "";
        if (!_busy) _ = UpdateRecentListAsync();
    }

    private static string SizeText(string path)
    {
        var size = "";
        try
        {
            var fi = new FileInfo(path);
            size = "missing";
            if (fi.Exists) size = Formatting.FormatSize(fi.Length);
        }
        catch
        {
            // A path .NET refuses: the cell says so instead of staying empty (BAC466.488)
            size = "unreadable";
        }

        return size;
    }

    // Rebuilt only while open, and only when it changes. The size is read from disk (the log gives it neither
    // for batches nor for dedup; missing = moved or deleted since), off the UI thread: a disconnected network
    // drive would otherwise freeze the window.
    private async Task UpdateRecentListAsync()
    {
        try
        {
            if (!_filesOpen) return;
            var rows = _monitor.Recent.Rows();
            var key = _monitor.Recent.Key();
            if (key == _filesKey) return;
            _filesKey = key;
            var sizes = await Task.Run(() => rows.Select(r => SizeText(r.Path)).ToList());
            if (!_filesOpen || _filesKey != key) return;

            var today = DateTime.Today;
            // The rows are recreated: the reader keeps their place (selection, focus, scroll) by path
            var selected = _lvFiles.SelectedItems.Count > 0 ? _lvFiles.SelectedItems[0].Tag as string : null;
            var focused = _lvFiles.FocusedItem?.Tag as string;
            var top = _lvFiles.Items.Count > 0 ? _lvFiles.TopItem?.Tag as string : null;
            var atTop = _lvFiles.Items.Count == 0 || _lvFiles.TopItem?.Index == 0;
            _lvFiles.BeginUpdate();
            try
            {
                _lvFiles.Items.Clear();
                for (var i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    var item = new ListViewItem(Formatting.FormatWhen(r.Time, today));
                    item.SubItems.Add(RecentFileSet.FileName(r.Path));
                    item.SubItems.Add(sizes[i]);
                    item.Tag = r.Path;
                    item.ToolTipText = r.Path;
                    _lvFiles.Items.Add(item);
                }
            }
            finally
            {
                _lvFiles.EndUpdate();
            }

            foreach (ListViewItem item in _lvFiles.Items)
            {
                var p = (string)item.Tag!;
                if (p == selected) item.Selected = true;
                if (p == focused) item.Focused = true;
            }

            // A list left at the top keeps showing the newest file
            if (!atTop && _lvFiles.Items.Cast<ListViewItem>().FirstOrDefault(i => (string)i.Tag! == top) is { } first) _lvFiles.TopItem = first;

            // The time column gets its natural width, the name takes the rest
            _lvFiles.Columns[0].Width = -2;
            _lvFiles.Columns[1].Width = Math.Max(40, _lvFiles.ClientSize.Width - _lvFiles.Columns[0].Width - _lvFiles.Columns[2].Width);
        }
        catch (Exception ex)
        {
            LogOnce("recent list", ex);
        }
    }

    // Double-click or Enter: the folder in Explorer with the file selected; if the file is gone, its folder
    // The disk is asked off the UI thread: a disconnected network drive takes seconds to answer
    private async Task OpenSelectedFileAsync()
    {
        try
        {
            if (_lvFiles.SelectedItems.Count == 0 || _lvFiles.SelectedItems[0].Tag is not string path) return;
            var dir = path.Substring(0, path.LastIndexOf('\\') + 1);
            var (file, folder) = await Task.Run(() => File.Exists(path) ? (true, true) : (false, Directory.Exists(dir)));
            if (IsDisposed) return;
            if (file)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            }
            else if (folder)
            {
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
            else
            {
                Msg("The file and its folder can no longer be found:\n" + path, "Last files sent", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            LogOnce("open file", ex);
        }
    }
}
