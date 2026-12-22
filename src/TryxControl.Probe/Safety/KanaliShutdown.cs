using System.Diagnostics;
using TryxControl.Probe.Logging;

namespace TryxControl.Probe.Safety;

public enum ShutdownOutcome
{
    NothingRunning,
    Closed,
    FlashToolRunning,
    ForceKillDeclined,
    CouldNotClose,
}

public sealed record ShutdownResult(ShutdownOutcome Outcome, string Message)
{
    public bool Success => Outcome is ShutdownOutcome.NothingRunning or ShutdownOutcome.Closed;
}

/// <summary>
/// Closes KANALI and its USB bridge before Probe runs:
///  1. list every related process (PID, state);
///  2. refuse outright if a firmware tool is running (never interrupted);
///  3. ask windowed processes to close (CloseMainWindow), wait up to the grace period;
///  4. only if something is still running, ask the user for explicit confirmation, then Kill;
///  5. re-scan: anything still running aborts the launch.
/// Nothing is ever killed without a "yes" from the user.
/// </summary>
public sealed class KanaliShutdown(
    IProcessSystem processes,
    IUserConfirmation confirmation,
    ProbeLog log,
    TimeSpan gracePeriod,
    TimeSpan? pollInterval = null)
{
    private readonly TimeSpan _poll = pollInterval ?? TimeSpan.FromMilliseconds(100);

    public ShutdownResult Execute()
    {
        var found = processes.Find(TryxProcesses.All);
        if (found.Count == 0)
        {
            log.Info("Close KANALI: no KANALI-related process running.");
            return new ShutdownResult(ShutdownOutcome.NothingRunning, "Nothing to close.");
        }

        log.Info($"Close KANALI: {found.Count} related process(es) detected:");
        foreach (var p in found) log.Info($"  PID {p.Pid,-6} {p.Name}.exe  [{p.State}]");

        var flashTools = found.Where(p => TryxProcesses.IsFlashTool(p.Name)).ToList();
        if (flashTools.Count > 0)
        {
            string names = string.Join(", ", flashTools.Select(p => $"{p.Name}.exe (PID {p.Pid})"));
            log.Error($"Close KANALI: firmware tool running: {names}. It will NOT be closed (a flash must never be interrupted). Aborting.");
            return new ShutdownResult(ShutdownOutcome.FlashToolRunning, $"Firmware tool running: {names}");
        }

        // --- Graceful close: windowed processes first (KANALI main window).
        foreach (var p in found.Where(p => p.HasMainWindow))
        {
            CloseRequestResult r = processes.RequestClose(p.Pid);
            log.Info($"  CloseMainWindow -> PID {p.Pid} {p.Name}.exe: {Describe(r)}");
        }
        foreach (var p in found.Where(p => !p.HasMainWindow))
        {
            log.Info($"  PID {p.Pid} {p.Name}.exe has no window: graceful close not possible, waiting for it to exit with KANALI.");
        }

        log.Info($"Close KANALI: waiting up to {gracePeriod.TotalSeconds:0.#} s for the processes to exit...");
        var remaining = WaitForExit(found, gracePeriod);
        if (remaining.Count == 0)
        {
            return FinalCheck(found, "All KANALI processes exited after a graceful close.");
        }

        log.Warn($"Close KANALI: {remaining.Count} process(es) still running after {gracePeriod.TotalSeconds:0.#} s:");
        foreach (var p in remaining) log.Warn($"  PID {p.Pid,-6} {p.Name}.exe");

        // --- Forced stop: only with explicit confirmation.
        string list = string.Join(", ", remaining.Select(p => $"{p.Name}.exe (PID {p.Pid})"));
        bool confirmed = confirmation.Confirm(
            $"Graceful close failed. Force-stop (Kill) these processes: {list}?");
        if (!confirmed)
        {
            log.Error("Close KANALI: forced stop declined by the user. Probe will not start.");
            return new ShutdownResult(ShutdownOutcome.ForceKillDeclined, "Forced stop declined.");
        }

        bool accessDenied = false;
        foreach (var p in remaining)
        {
            KillResult r = processes.Kill(p.Pid, p.Name);
            accessDenied |= r == KillResult.AccessDenied;
            log.Warn($"  Kill -> PID {p.Pid} {p.Name}.exe: {r}");
        }

        // Kill() only starts termination: wait (up to the grace period) until every
        // killed PID has really left the process list.
        log.Info($"Close KANALI: waiting up to {gracePeriod.TotalSeconds:0.#} s for the killed processes to disappear...");
        var stillRunning = WaitForExit(remaining, gracePeriod);
        if (stillRunning.Count > 0)
        {
            string hint = accessDenied
                ? " Access denied: KANALI runs with higher privileges; run Probe from an administrator terminal or close KANALI from its tray icon."
                : string.Empty;
            string names = string.Join(", ", stillRunning.Select(p => $"{p.Name}.exe (PID {p.Pid})"));
            log.Error($"Close KANALI: could not stop {names}.{hint} Probe will not start.");
            return new ShutdownResult(ShutdownOutcome.CouldNotClose, $"Still running: {names}.{hint}");
        }
        return FinalCheck(found, "Remaining KANALI processes stopped after confirmed forced stop.");
    }

    /// <summary>
    /// Re-scan everything, by PID. A known PID still listed is a process that has not
    /// finished terminating (never treated as stopped); an unknown PID is a new process.
    /// </summary>
    private ShutdownResult FinalCheck(IReadOnlyList<ProcessInfo> known, string successMessage)
    {
        var knownPids = known.Select(p => p.Pid).ToHashSet();
        var again = processes.Find(TryxProcesses.All);
        if (again.Count > 0)
        {
            var terminating = again.Where(p => knownPids.Contains(p.Pid)).ToList();
            var restarted = again.Where(p => !knownPids.Contains(p.Pid)).ToList();
            var parts = new List<string>();
            if (terminating.Count > 0)
                parts.Add("still present (not finished terminating): " + string.Join(", ", terminating.Select(p => $"{p.Name}.exe (PID {p.Pid})")));
            if (restarted.Count > 0)
                parts.Add("running again under a new PID: " + string.Join(", ", restarted.Select(p => $"{p.Name}.exe (PID {p.Pid})")));
            string message = string.Join("; ", parts);
            log.Error($"Close KANALI: {message}. Probe will not start.");
            return new ShutdownResult(ShutdownOutcome.CouldNotClose, message);
        }
        log.Info($"Close KANALI: {successMessage}");
        return new ShutdownResult(ShutdownOutcome.Closed, successMessage);
    }

    private List<ProcessInfo> WaitForExit(IReadOnlyList<ProcessInfo> targets, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var alive = targets.Where(p => processes.IsRunning(p.Pid, p.Name)).ToList();
            if (alive.Count == 0 || timer.Elapsed >= timeout) return alive;
            Thread.Sleep(_poll);
        }
    }

    private static string Describe(CloseRequestResult r) => r switch
    {
        CloseRequestResult.Sent => "close request sent",
        CloseRequestResult.NoWindow => "no main window",
        CloseRequestResult.Refused => "close request refused (higher privileges or window not accepting it)",
        CloseRequestResult.AlreadyExited => "already exited",
        _ => r.ToString(),
    };
}
