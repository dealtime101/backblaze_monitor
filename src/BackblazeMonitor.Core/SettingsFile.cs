using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BackblazeMonitor.Core;

/// <summary>
/// User preferences saved next to the program in settings.txt (UTF-8 without BOM, CR LF; plain keys are the same bytes as ASCII):
/// <c>TopMost</c>, <c>Units</c>, <c>Period</c>, <c>StallAlertMin</c>, <c>CompleteAlertDays</c>, <c>Schedule</c>, <c>FreeUntil</c> and <c>FreeBack</c> during a break of the limit, <c>UpdateCheck</c> and <c>UpdateChecked</c> when the weekly check is on, and the optional keys typed by hand:
/// <c>VacationHost</c>, <c>VacationKey</c>, <c>AlertUrl</c>, <c>DiskAlertDays</c>, <c>IgnoreDisks</c>.
/// The launch-at-sign-in state is deliberately not here: it is the Startup shortcut itself.
/// </summary>
public sealed class Settings
{
    // Each key must start its line (spaces allowed): a commented line or a value that contains another key's text is not a setting
    private static readonly RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline;
    private const string Start = "^[ \t]*";
    private const string Eq = "[ \t]*=[ \t]*"; // "Key = value" is how many people type it
    private static readonly Regex UnitsBytes = new(Start + "Units" + Eq + "bytes", Opt);
    private static readonly Regex PeriodRx = new(Start + "Period" + Eq + "([0-9]+)", Opt);
    private static readonly Regex StallRx = new(Start + "StallAlertMin" + Eq + "([0-9]+)", Opt);
    private static readonly Regex CompleteRx = new(Start + "CompleteAlertDays" + Eq + "([0-9]+)", Opt);
    private static readonly Regex ScheduleRx = new(Start + "Schedule" + Eq + "([^\r\n]*)", Opt);
    private static readonly Regex FreeRx = new(Start + "FreeUntil" + Eq + "([^ \t\r\n]*)", Opt);
    private static readonly Regex FreeBackRx = new(Start + "FreeBack" + Eq + "([0-9]+)", Opt);
    private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private static readonly Regex UpdateRx = new(Start + "UpdateCheck" + Eq + "weekly[ \t\r]*$", Opt);
    private static readonly Regex UpdatedRx = new(Start + "UpdateChecked" + Eq + "([^ \t\r\n]*)", Opt);
    private static readonly Regex TopMostRx = new(Start + "TopMost" + Eq + "True", Opt);
    private static readonly Regex VacHostRx = new(Start + "VacationHost" + Eq + "([^\r\n]*)", Opt);
    private static readonly Regex KnownKey = new(Start + "(TopMost|Units|Period|StallAlertMin|CompleteAlertDays|Schedule|FreeUntil|FreeBack|VacationHost|VacationKey|AlertUrl|DiskAlertDays|IgnoreDisks|UpdateCheck|UpdateChecked)" + Eq, Opt);
    private static readonly Regex VacKeyRx = new(Start + "VacationKey" + Eq + "([^\r\n]*)", Opt);

    private static readonly Regex AlertUrlRx = new(Start + "AlertUrl" + Eq + "([^\r\n]*)", Opt);

    private static readonly Regex DiskDaysRx = new(Start + "DiskAlertDays" + Eq + "([0-9]+)", Opt);
    private static readonly Regex IgnoreDisksRx = new(Start + "IgnoreDisks" + Eq + "([^\r\n]*)", Opt);

    // Properties set since the load: the others still hold what was read, or the defaults if nothing could be read
    private readonly HashSet<string> _changed = new();

    private void Change<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        field = value;
        _changed.Add(name);
    }

    /// <summary>Always on top (the pin).</summary>
    public bool TopMost { get => _topMost; set => Change(ref _topMost, value); }
    private bool _topMost;

    /// <summary>true = Mbps (megabits), false = MB/s (megabytes).</summary>
    public bool ShowBits { get => _showBits; set => Change(ref _showBits, value); }
    private bool _showBits = true;

    /// <summary>Chart period, index into <see cref="Periods.All"/>.</summary>
    public int Period { get => _period; set => Change(ref _period, value); }
    private int _period;

    /// <summary>Minutes without sending before the alert; 0 = never.</summary>
    public int StallAlertMin { get => _stallAlertMin; set => Change(ref _stallAlertMin, value); }
    private int _stallAlertMin = 120;

    /// <summary>Days without a complete backup before the alert; 0 = never.</summary>
    public int CompleteAlertDays { get => _completeAlertDays; set => Change(ref _completeAlertDays, value); }
    private int _completeAlertDays = 7;

    /// <summary>Time window in place; <c>null</c> = none.</summary>
    public Schedule? Schedule { get => _schedule; set => Change(ref _schedule, value); }
    private Schedule? _schedule;

    /// <summary>The limit is lifted until then (UTC), see <see cref="LimitBreak"/>; <c>null</c> = it is not.</summary>
    public DateTime? FreeUntil { get => _freeUntil; set => Change(ref _freeUntil, value); }
    private DateTime? _freeUntil;

    /// <summary>Limit that comes back then, bits per second, for the estimated finish only; 0 = none or not known.</summary>
    public long FreeBack { get => _freeBack; set => Change(ref _freeBack, value); }
    private long _freeBack;

    /// <summary>Look for a new version every week, see <see cref="BackblazeMonitor.Core.UpdateCheck"/>. Off unless chosen.</summary>
    public bool UpdateWeekly { get => _updateWeekly; set => Change(ref _updateWeekly, value); }
    private bool _updateWeekly;

    /// <summary>Last time GitHub answered that check (UTC).</summary>
    public DateTime? UpdateChecked { get => _updateChecked; set => Change(ref _updateChecked, value); }
    private DateTime? _updateChecked;

    /// <summary>Host of the optional vacation mode (ssh); empty = the feature is off. Edited by hand.</summary>
    public string VacationHost { get => _vacationHost; set => Change(ref _vacationHost, value); }
    private string _vacationHost = "";

    /// <summary>Path of the ssh key of the vacation mode. Edited by hand.</summary>
    public string VacationKey { get => _vacationKey; set => Change(ref _vacationKey, value); }
    private string _vacationKey = "";

    /// <summary>Address that receives the alerts by POST; empty = none. Edited by hand.</summary>
    public string AlertUrl { get => _alertUrl; set => Change(ref _alertUrl, value); }
    private string _alertUrl = "";

    /// <summary>Days before a disk that makes no progress, or left the reports, is pointed out; 0 = never. Edited by hand.</summary>
    public int DiskAlertDays { get => _diskAlertDays; set => Change(ref _diskAlertDays, value); }
    private int _diskAlertDays = DiskAlertDefault;
    private const int DiskAlertDefault = 7;

    /// <summary>Letters of the disks never pointed out ("E,F"). Edited by hand.</summary>
    public string IgnoreDisks { get => _ignoreDisks; set => Change(ref _ignoreDisks, value); }
    private string _ignoreDisks = "";

    /// <summary>Whether the vacation mode is set up (both keys present and usable).</summary>
    public bool VacationEnabled => Vacation.IsConfigured(VacationHost, VacationKey);

    /// <summary>Parses the text of settings.txt; anything missing or invalid keeps its default.</summary>
    public static Settings Parse(string? text)
    {
        var s = new Settings();
        var cfg = text ?? "";
        if (UnitsBytes.IsMatch(cfg)) s.ShowBits = false;
        var m = PeriodRx.Match(cfg);
        // Only a period that exists is kept; anything else (a stale or mistyped value) leaves the default, it is not folded into range
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var period) && period < Periods.Count) s.Period = period;
        m = StallRx.Match(cfg);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var stall)) s.StallAlertMin = stall;
        m = CompleteRx.Match(cfg);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var complete)) s.CompleteAlertDays = complete;
        m = ScheduleRx.Match(cfg);
        if (m.Success) s.Schedule = Schedule.Parse(m.Groups[1].Value);
        m = FreeRx.Match(cfg);
        s.FreeUntil = ParseUtc(m);
        m = FreeBackRx.Match(cfg);
        if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var back)) s.FreeBack = back;
        s.UpdateWeekly = UpdateRx.IsMatch(cfg);
        s.UpdateChecked = ParseUtc(UpdatedRx.Match(cfg));
        if (TopMostRx.IsMatch(cfg)) s.TopMost = true;
        m = VacHostRx.Match(cfg);
        if (m.Success) s.VacationHost = m.Groups[1].Value.Trim();
        m = VacKeyRx.Match(cfg);
        if (m.Success) s.VacationKey = m.Groups[1].Value.Trim();
        m = AlertUrlRx.Match(cfg);
        if (m.Success) s.AlertUrl = m.Groups[1].Value.Trim();
        m = DiskDaysRx.Match(cfg);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var diskDays)) s.DiskAlertDays = diskDays;
        m = IgnoreDisksRx.Match(cfg);
        if (m.Success) s.IgnoreDisks = m.Groups[1].Value.Trim();
        s._changed.Clear();
        return s;
    }

    private static DateTime? ParseUtc(Match m) =>
        m.Success && DateTime.TryParseExact(m.Groups[1].Value, UtcFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;

    /// <summary>The lines of settings.txt.</summary>
    public IReadOnlyList<string> ToLines()
    {
        var lines = new List<string>
        {
            "TopMost=" + (TopMost ? "True" : "False"),
            "Units=" + (ShowBits ? "bits" : "bytes"),
            "Period=" + Period.ToString(CultureInfo.InvariantCulture),
            "StallAlertMin=" + StallAlertMin.ToString(CultureInfo.InvariantCulture),
            "CompleteAlertDays=" + CompleteAlertDays.ToString(CultureInfo.InvariantCulture),
            "Schedule=" + (Schedule?.Text ?? ""),
        };
        if (FreeUntil is { } until) lines.Add("FreeUntil=" + until.ToString(UtcFormat, CultureInfo.InvariantCulture));
        if (FreeUntil is not null && FreeBack > 0) lines.Add("FreeBack=" + FreeBack.ToString(CultureInfo.InvariantCulture));
        if (UpdateWeekly) lines.Add("UpdateCheck=weekly");
        if (UpdateWeekly && UpdateChecked is { } at) lines.Add("UpdateChecked=" + at.ToString(UtcFormat, CultureInfo.InvariantCulture));
        // Hand-edited, kept as found: written back only when present, so a plain file stays plain
        if (VacationHost.Length > 0) lines.Add("VacationHost=" + VacationHost);
        if (VacationKey.Length > 0) lines.Add("VacationKey=" + VacationKey);
        if (AlertUrl.Length > 0) lines.Add("AlertUrl=" + AlertUrl);
        if (DiskAlertDays != DiskAlertDefault) lines.Add("DiskAlertDays=" + DiskAlertDays.ToString(CultureInfo.InvariantCulture));
        if (IgnoreDisks.Length > 0) lines.Add("IgnoreDisks=" + IgnoreDisks);
        return lines;
    }

    /// <summary>The text of settings.txt: lines each ended by CR LF.</summary>
    public string ToFileText() => string.Concat(ToLines().Select(l => l + "\r\n"));

    /// <summary>
    /// The file exists but could not be read (locked for a moment by an antivirus or a sync): these are the
    /// defaults, and saving them over the file would erase what was typed by hand. <see cref="Save"/> reads the
    /// file again first and does not write until it can.
    /// </summary>
    public bool LoadFailed { get; private set; }

    /// <summary>Loads settings.txt; missing gives the defaults, unreadable gives them with <see cref="LoadFailed"/>.</summary>
    public static Settings Load(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : new Settings();
        }
        catch (Exception ex)
        {
            ReadFailures.Report(path, ex);
            return new Settings { LoadFailed = true };
        }
    }

    /// <summary>
    /// Writes settings.txt (UTF-8 without BOM). Returns whether it was written. After a failed load it first reads the file
    /// again: the hand-edited keys (vacation, AlertUrl, disks) are taken from it when they are empty here, and nothing is written
    /// while it cannot be read.
    /// </summary>
    public bool Save(string path)
    {
        // Read again even after a good load: the optional keys are edited by hand, possibly while this runs
        var kept = "";
        if (LoadFailed || File.Exists(path))
        {
            try
            {
                var text = File.Exists(path) ? File.ReadAllText(path) : "";
                // Comments and lines that are not ours go back as they were, after the keys
                kept = string.Concat(text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !KnownKey.IsMatch(l)).Select(l => l + "\r\n"));
                var disk = Parse(text);
                if (LoadFailed && !_changed.Contains(nameof(TopMost))) _topMost = disk.TopMost;
                if (LoadFailed && !_changed.Contains(nameof(ShowBits))) _showBits = disk.ShowBits;
                if (LoadFailed && !_changed.Contains(nameof(Period))) _period = disk.Period;
                if (LoadFailed && !_changed.Contains(nameof(StallAlertMin))) _stallAlertMin = disk.StallAlertMin;
                if (LoadFailed && !_changed.Contains(nameof(CompleteAlertDays))) _completeAlertDays = disk.CompleteAlertDays;
                if (LoadFailed && !_changed.Contains(nameof(Schedule))) _schedule = disk.Schedule;
                if (LoadFailed && !_changed.Contains(nameof(FreeUntil))) _freeUntil = disk.FreeUntil;
                if (LoadFailed && !_changed.Contains(nameof(FreeBack))) _freeBack = disk.FreeBack;
                if (LoadFailed && !_changed.Contains(nameof(UpdateWeekly))) _updateWeekly = disk.UpdateWeekly;
                if (LoadFailed && !_changed.Contains(nameof(UpdateChecked))) _updateChecked = disk.UpdateChecked;
                if (!_changed.Contains(nameof(VacationHost))) _vacationHost = disk.VacationHost;
                if (!_changed.Contains(nameof(VacationKey))) _vacationKey = disk.VacationKey;
                if (!_changed.Contains(nameof(AlertUrl))) _alertUrl = disk.AlertUrl;
                if (!_changed.Contains(nameof(DiskAlertDays))) _diskAlertDays = disk.DiskAlertDays;
                if (!_changed.Contains(nameof(IgnoreDisks))) _ignoreDisks = disk.IgnoreDisks;
                LoadFailed = false;
            }
            catch (Exception ex)
            {
                ReadFailures.Report(path, ex);
                return false;
            }
        }

        try
        {
            // UTF-8 without BOM: the same bytes as ASCII for the plain keys, and a key path with an accent
            // (a user profile name) survives the round trip
            AtomicFile.WriteAllText(path, ToFileText() + kept, new UTF8Encoding(false)); // temp file then replace: a cut leaves the old file whole
            return true;
        }
        catch (Exception ex)
        {
            ReadFailures.Report(path, ex, reading: false);
            return false;
        }
    }
}
