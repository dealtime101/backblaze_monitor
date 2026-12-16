# Backblaze Monitor

A small Windows tile that watches the **Backblaze** backup service (`bzserv`): status, real upload rate, history graph, remaining files, and an adjustable upload limit.

> **Unofficial tool**, not affiliated with Backblaze, Inc. "Backblaze" is a trademark of its owner. This tool only **reads** Backblaze's local logs and reports, and controls its Windows service.

## What it shows

- **Service status** (running, stopped, ...), with Start / Stop / Restart.
- **Current upload rate**, all threads combined (sum of the bytes completed over 2 minutes), in Mbps or MB/s (click to switch).
- **Graph** over 30 min, 24 h or 7 days, or volume sent per day (30 days) and per month (12 months), with the total of the period (right-click to switch) and a tooltip per slice. **Marks on the graph** tell why a dip is there: red = the service stopped by itself or an alert, amber = a wanted pause or the computer asleep, grey = the rest (limit changed, service running again, monitor started or closed). The tooltip gives the date and the reason; the whole list is in the menu of the notification-area icon, *Events of the last 7 days…*.
- **Remaining files and bytes**, with an estimated finish time that counts the limit time windows to come and the end of a break of the limit (the window box shows it before you confirm); **progress per disk** (click the "Remaining" line); **date of the last complete backup**.
- **A disk to look at**: the "Remaining" line turns orange and an alert rings when a disk has made no progress for 7 days while others do, or has been unplugged or out of the Backblaze reports for 7 days. Time with the computer or the tile off does not count as "no progress". A disk you take out of the backup while it is connected is forgotten. `DiskAlertDays=` in `settings.txt` sets 1 to 30 days (0 = never), `IgnoreDisks=E,F` leaves disks out; both are read at launch.
- **Upload limit** by step, or by **time windows** (up to 4 in the box, each on the days ticked: for example 3 Mbps from 8 am to 10 pm on weekdays and 10 Mbps all day at the weekend), applied through a Windows QoS policy. **No limit for 1, 2 or 4 hours** (menu of the notification-area icon) lifts it for an urgent upload: Windows brings back the step or the time windows by itself, even with the tile closed or after a restart.
- **Alerts**: the service stopped without going through the tile, or nothing has been sent for a threshold while files are waiting, or no backup has been complete for 7 days (`CompleteAlertDays=` in `settings.txt`, 0 = never; read at launch).
- Notification-area icon, list of the last files sent, start at sign-in.

## Requirements

- Windows 10 or 11 (64-bit).
- The **[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)** (free, from Microsoft).
- The **Backblaze** backup client installed on the machine (it writes the logs and reports the tile reads).

## Installation

1. Download the zip from the [Releases](../../releases) page (or from the Downloads page of dealtimeworlds.com) and unzip it anywhere.
2. Double-click **`BackblazeMonitor.exe`**.

The exe is **not code-signed**, so on first launch Windows SmartScreen may show a blue "Windows protected your PC" box: click *More info* → *Run anyway*. If the zip was downloaded from the web, you can also right-click it → Properties → *Unblock* before unzipping.

## New versions

Right-click the notification-area icon → *Updates* → *Check for updates…* compares this version with the last one published on GitHub and on dealtimeworlds.com, and offers to open the download page. *Check every week* does it by itself; it is off unless you tick it. Without an answer it tries again every hour, the menu says since when, and a balloon comes after a month. Nothing is downloaded or replaced, and the requests say nothing about your computer (both sites see its IP address, like any site).

## Administrator rights

Starting or stopping the service and setting a limit need administrator rights: Windows shows a **UAC prompt**. For the limit and time windows, the first prompt creates a SYSTEM scheduled task that handles the following ones without asking again. Nothing runs without that prompt.

## Optional: service stopped on purpose by another tool

Both are off unless you set them up; most people never need them.

- **Pause witness.** A tool of yours that stops `bzserv` on purpose can write `C:\ProgramData\BackblazeMonitor\arr-watch.txt` just before (reason on the first line) and delete it before it starts the service again. While it exists, the tile shows an orange "Paused (arr-watch)" with the reason, and no "Backblaze stopped" alert rings.
- **Vacation mode.** Over `ssh`, the tile can ask another machine to hold off that tool for 1 h to 14 days (tray menu, and a "Start + vacation 48 h" button in the Start box). Add two lines to `settings.txt`:

  ```ini
  VacationHost=my-host
  VacationKey=C:\Users\me\.ssh\my_key
  ```

  The remote end must answer `status`, `off` and `on <hours>` (hours from 1, 4, 8, 12, 24, 48, 72, 336) and nothing else: the tile sends nothing outside that list. `ssh.exe` (Windows OpenSSH, found in `System32\\OpenSSH` or in a folder of the PATH other than the program's folder) is run by its full path.

## Optional: alerts on your phone

Off by default. Add one line to `settings.txt` while the tile is closed, then start it:

```ini
AlertUrl=https://ntfy.sh/a-long-name-nobody-can-guess
```

Each alert, and then its end, is sent there by POST: plain text (for example for the free **ntfy** phone app), or the JSON that **Discord** and **Slack** webhooks expect. The message holds the computer's name, the time, the alert and at most a number of waiting files or a drive letter: never a file name or a path. Without a connection, it is tried again every 5 minutes as long as the tile runs. Right-click the notification-area icon → *Send a test alert* to check the address. Keep the address to yourself: on a public ntfy server, whoever knows it can read the alerts.

The tile has to be running, and the computer on: a computer that is off sends nothing.

## Files written

Next to the exe: `settings.txt` (preferences), `historique.txt` (15-minute slices of the last 7 days), `daily.txt` (total sent per day, kept a little over a year; past days, and days when the tile was closed, are filled in from the dates and sizes in Backblaze's own list of finished files), `volumes.txt` (per-disk progress), `events.txt` (events of the last 7 days; the service stops that happened while the tile was closed are filled in from Backblaze's own service log, which goes back two or three days), `complete.txt` (date of the last complete backup), and `error.log` if something goes wrong. They are specific to each machine; delete them to start from scratch.

## Build and test

Requires the .NET 10 SDK or later.

```powershell
dotnet test BackblazeMonitor.slnx
dotnet publish src/BackblazeMonitor/BackblazeMonitor.csproj -c Release -o publish
```

`publish/BackblazeMonitor.exe` is a single framework-dependent exe. The logic (log parsing, rates, history, schedules, command building) lives in `src/BackblazeMonitor.Core` and is covered by the unit tests; the Windows interface is in `src/BackblazeMonitor`.

## Support

Questions or bugs: **<support@dealtimeworlds.com>**.

Right-click the notification-area icon → *Copy diagnostic…* gathers what helps: versions, service, limit, scheduled tasks, age of the logs, settings and the end of `error.log`. Personal paths, the account and computer names, `VacationHost`, `VacationKey` and `AlertUrl` are hidden. The text is shown first and can be edited; nothing is sent until you paste it in a message.

## License

[MIT](LICENSE).
