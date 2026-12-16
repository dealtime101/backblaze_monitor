using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using BackblazeMonitor.Core;

namespace BackblazeMonitor;

/// <summary>
/// Client of the on-demand SYSTEM scheduled task (the "agent") through the Task Scheduler COM object,
/// late-bound: no interop package. Every call is short; the caller pumps messages between calls.
/// </summary>
internal static class AgentTaskClient
{
    // Every COM object obtained along the way is released when the scope ends, in reverse order: left to the
    // finalizer, each poll (up to 240 per action) would pile up new wrappers.
    private sealed class ComScope : IDisposable
    {
        private readonly List<object> _objects = new();

        public dynamic Track(object? com)
        {
            if (com is not null) _objects.Add(com);
            return com!;
        }

        public void Dispose()
        {
            for (var i = _objects.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Marshal.IsComObject(_objects[i])) Marshal.FinalReleaseComObject(_objects[i]);
                }
                catch
                {
                    // Nothing to do
                }
            }

            _objects.Clear();
        }
    }

    private static dynamic? Connect(ComScope com)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null) return null;
        dynamic svc = com.Track(Activator.CreateInstance(type));
        svc.Connect();
        return svc;
    }

    private static dynamic GetTask(ComScope com, string name = BzConstants.AgentTask)
    {
        dynamic svc = Connect(com) ?? throw new InvalidOperationException("Task Scheduler unavailable");
        dynamic folder = com.Track(svc.GetFolder("\\"));
        return com.Track(folder.GetTask(name));
    }

    /// <summary>Arguments of the task's first action, or <c>null</c> when the task does not exist or cannot be read.</summary>
    public static string? GetArguments()
    {
        try
        {
            using var com = new ComScope();
            dynamic task = GetTask(com);
            dynamic definition = com.Track(task.Definition);
            dynamic actions = com.Track(definition.Actions);
            dynamic action;
            try
            {
                action = com.Track(actions.Item(1));
            }
            catch
            {
                action = com.Track(actions[1]);
            }

            return (string?)action.Arguments;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>State of a task in words, for the diagnostic. Never throws.</summary>
    /// <param name="hidden">What to say when there is no such task, or it is hidden from this account: the scheduler does not tell which.</param>
    public static string Describe(string name, string hidden = "not installed")
    {
        try
        {
            using var com = new ComScope();
            dynamic task = GetTask(com, name);
            return Diagnostic.TaskText((int)task.State, (DateTime)task.LastRunTime, (int)task.LastTaskResult, DateTime.Now);
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException)
        {
            return hidden;
        }
        catch (Exception ex)
        {
            return $"not readable (0x{ex.HResult:X8})";
        }
    }

    /// <summary>Last run time and last result of the task. Throws if unreadable.</summary>
    public static (DateTime LastRun, int LastResult) GetLastRun()
    {
        using var com = new ComScope();
        dynamic task = GetTask(com);
        DateTime lastRun = task.LastRunTime;
        int lastResult = task.LastTaskResult;
        return (lastRun, lastResult);
    }

    /// <summary>Starts the task. Throws if it cannot start.</summary>
    public static void Start()
    {
        using var com = new ComScope();
        dynamic task = GetTask(com);
        com.Track(task.Run(null)); // returns the running instance
    }
}

/// <summary>
/// Runs privileged actions: first through the SYSTEM agent when it is installed and current (no UAC
/// prompt), otherwise through an elevated PowerShell (UAC) that also installs the agent. All waits pump
/// messages so the window stays alive; the caller disables the form and the timer around the call.
/// </summary>
internal static class PrivilegedRunner
{
    private const int AgentPollMs = 250;
    private const int AgentPolls = 240;
    private const int ElevatedTimeoutMs = 10 * 60 * 1000;

    // The elevated PowerShell that outlived its wait, if any
    private static Process? _lingering;

    // The agent run that outlived its wait, if any: the task's last run time from before it, and how long ago
    private static (DateTime Before, Stopwatch Since)? _agentRun;

    private static bool AgentStillRunning()
    {
        if (_agentRun is not { } run) return false;
        (DateTime, int)? last = null;
        try
        {
            last = AgentTaskClient.GetLastRun();
        }
        catch
        {
            // Unreadable: pending until the task's own time limit has passed
        }

        if (AgentRun.IsPending(run.Before, last, run.Since.Elapsed)) return true;
        _agentRun = null;
        return false;
    }

    /// <summary>An elevated PowerShell or an agent run from an earlier action is still going: no new privileged action.</summary>
    public static bool StillRunning
    {
        get
        {
            if (AgentStillRunning()) return true;
            if (_lingering is null) return false;
            try
            {
                if (!_lingering.HasExited) return true;
            }
            catch
            {
                // Cannot tell: treat it as gone rather than lock the tile for good
            }

            _lingering.Dispose();
            _lingering = null;
            return false;
        }
    }

    /// <summary>
    /// Runs the action. <paramref name="request"/> is the agent request (service verb or bit rate), or
    /// <c>null</c> for an action the agent cannot do (the time window): UAC alone, the agent is installed at
    /// the next action. <paramref name="elevatedCommand"/> is the full PowerShell command for the UAC route.
    /// </summary>
    public static ActionOutcome Run(string? request, string elevatedCommand)
    {
        if (StillRunning) return ActionOutcome.Unknown;
        var command = elevatedCommand;
        if (request is not null)
        {
            var agent = RunAgent(request);
            if (agent is not null) return agent.Value;
            command = GetAgentSetup() + command;
        }

        var outcome = RunElevated(command);
        if (request is not null) LogAgentSetupFailure();
        return outcome;
    }

    // The elevated setup leaves the reason of a failed installation in a file (it cannot fail the action that
    // follows): put it in error.log, once, and remove the file.
    private static void LogAgentSetupFailure()
    {
        try
        {
            var file = AgentCommands.ErrorFile(AppPaths.AgentFile);
            if (!File.Exists(file)) return;
            var text = File.ReadAllText(file).Trim();
            File.Delete(file);
            if (text.Length > 0) ErrorLog.Write("agent setup", new InvalidOperationException(text));
        }
        catch
        {
            // Unreadable now: the next action tries again
        }
    }

    /// <summary>State of the agent task in words, for the diagnostic.</summary>
    public static string DescribeAgent()
    {
        var installed = AgentTaskClient.GetArguments();
        var text = AgentTaskClient.Describe(BzConstants.AgentTask);
        return installed is null || AgentCommands.IsCurrent(installed, AppPaths.AgentFile, AgentBits()) ? text : text + ", from another version or folder";
    }

    private static IReadOnlyList<long> AgentBits() => QosChoices.AgentBits(QosChoices.All).ToList();

    /// <summary>SID of the tile's user, empty when unknown.</summary>
    public static string UserSid()
    {
        try
        {
            return WindowsIdentity.GetCurrent().User?.Value ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string GetAgentSetup() => AgentCommands.GetSetup(AppPaths.AgentFile, AgentBits(), UserSid(), AppPaths.PsHome);

    /// <summary>
    /// Runs the request through the agent: done or failed according to its result, unknown when it has not finished
    /// in time, <c>null</c> when the agent is
    /// missing, is no longer the one for this version (folder moved, new build) or refuses to start: it must
    /// be (re)installed. Wait capped at 60 s.
    /// </summary>
    private static ActionOutcome? RunAgent(string request)
    {
        var installed = AgentTaskClient.GetArguments();
        if (installed is null || !AgentCommands.IsCurrent(installed, AppPaths.AgentFile, AgentBits())) return null;
        DateTime before;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(AppPaths.AgentFile, request);
                (before, _) = AgentTaskClient.GetLastRun();
                var gap = AgentRun.GetStartGapMs(before, DateTime.Now);
                if (gap > 0) UiWait.Pump((int)Math.Ceiling(gap));
                AgentTaskClient.Start();
                break;
            }
            catch (Exception ex)
            {
                // A passing error of the Task Scheduler or of the file is not "agent missing": once more before
                // the UAC prompt and the reinstall, and the cause goes to the error log either way
                if (attempt < 2)
                {
                    UiWait.Pump(400);
                    continue;
                }

                ErrorLog.Write("agent request", ex);
                return null;
            }
        }

        for (var n = 0; n < AgentPolls; n++)
        {
            UiWait.Pump(AgentPollMs);
            try
            {
                var (lastRun, lastResult) = AgentTaskClient.GetLastRun();
                if (AgentRun.IsFinished(before, lastRun, lastResult))
                {
                    if (lastResult == 1) LogAgentFailure(before);
                    return AgentRun.Succeeded(lastResult) ? ActionOutcome.Done : ActionOutcomes.FromExitCode(lastResult);
                }
            }
            catch
            {
                // Transient read failure: poll again
            }
        }

        // It may yet apply the change: not a failure, and no new request is written over this one meanwhile
        _agentRun = (before, Stopwatch.StartNew());
        return ActionOutcome.Unknown;
    }

    // The agent leaves the reason of a failed request in the Application event log: copy it to error.log
    private static void LogAgentFailure(DateTime since)
    {
        try
        {
            using var log = new EventLog("Application");
            var entries = log.Entries;
            for (int i = entries.Count - 1, seen = 0; i >= 0 && seen < 500; i--, seen++)
            {
                var e = entries[i];
                if (e.TimeGenerated < since) break;
                if (e.Source != AgentCommands.EventSource) continue;
                ErrorLog.Write("agent action", new InvalidOperationException(e.Message.Trim()));
                return;
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Write("agent action, cause not readable", ex);
        }
    }

    /// <summary>
    /// Elevated PowerShell with -EncodedCommand (immune to quoting problems). Not waited on with a blocking
    /// call: the wait pumps messages, then WaitForExit makes the exit code valid.
    /// </summary>
    private static ActionOutcome RunElevated(string command)
    {
        try
        {
            var psi = new ProcessStartInfo(AppPaths.PowerShellExe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = "-NoProfile -EncodedCommand " + EncodedCommand.Encode(command),
            };
            var p = Process.Start(psi);
            if (p is null) return ActionOutcome.NotStarted;
            if (!UiWait.Until(() => p.HasExited, ElevatedTimeoutMs))
            {
                // Still running (elevated: this process cannot stop it). Not a failure: it may yet apply the
                // change. It stays tracked, and StillRunning refuses new actions until it has exited.
                _lingering = p;
                return ActionOutcome.Unknown;
            }

            using (p)
            {
                p.WaitForExit();
                return ActionOutcomes.FromExitCode(p.ExitCode);
            }
        }
        catch (Win32Exception ex)
        {
            return ActionOutcomes.FromNativeError(ex.NativeErrorCode);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("elevated action", ex);
            return ActionOutcome.Failed;
        }
    }
}
