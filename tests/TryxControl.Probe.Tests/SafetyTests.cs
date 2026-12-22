using System.Diagnostics;
using TryxControl.Probe.Logging;
using TryxControl.Probe.Safety;

namespace TryxControl.Probe.Tests;

// ---------------------------------------------------------------- fakes (no real process, no USB)

internal sealed class FakeProcess
{
    public required int Pid { get; init; }
    public required string Name { get; init; }
    public bool HasWindow { get; init; }
    /// <summary>Exits this long after CloseMainWindow; null = ignores the request.</summary>
    public TimeSpan? ExitAfterClose { get; init; }
    /// <summary>Exits when its parent KANALI window is closed (background helper).</summary>
    public bool ExitsWithKanali { get; init; }
    public KillResult KillOutcome { get; init; } = KillResult.Killed;
    /// <summary>Kill() only starts termination: the PID stays listed this long.</summary>
    public TimeSpan TerminationDelay { get; init; } = TimeSpan.Zero;
    public DateTime? ExitAt { get; set; }
}

internal sealed class FakeProcessSystem : IProcessSystem
{
    private readonly List<FakeProcess> _processes;
    public List<string> Calls { get; } = new();
    /// <summary>Started by the fake right after the first Kill() (simulates a respawn).</summary>
    public FakeProcess? RespawnAfterKill { get; init; }

    public FakeProcessSystem(params FakeProcess[] processes) => _processes = processes.ToList();

    private bool Alive(FakeProcess p) => p.ExitAt is null || DateTime.UtcNow < p.ExitAt;

    public IReadOnlyList<ProcessInfo> Find(IEnumerable<string> processNames)
    {
        var names = processNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _processes.Where(p => names.Contains(p.Name) && Alive(p))
            .Select(p => new ProcessInfo(p.Pid, p.Name, p.HasWindow, "running")).ToList();
    }

    public CloseRequestResult RequestClose(int pid)
    {
        Calls.Add($"close:{pid}");
        var p = _processes.Single(x => x.Pid == pid);
        if (!p.HasWindow) return CloseRequestResult.NoWindow;
        if (p.ExitAfterClose is { } delay)
        {
            p.ExitAt = DateTime.UtcNow + delay;
            foreach (var child in _processes.Where(c => c.ExitsWithKanali)) child.ExitAt = p.ExitAt;
        }
        return CloseRequestResult.Sent;
    }

    public bool IsRunning(int pid, string name) => _processes.Any(p => p.Pid == pid && Alive(p));

    public KillResult Kill(int pid, string name)
    {
        Calls.Add($"kill:{pid}");
        var p = _processes.Single(x => x.Pid == pid);
        if (p.KillOutcome == KillResult.Killed) p.ExitAt = DateTime.UtcNow + p.TerminationDelay;
        if (RespawnAfterKill is { } respawn && !_processes.Contains(respawn)) _processes.Add(respawn);
        return p.KillOutcome;
    }
}

internal sealed class FakeConfirmation(bool answer) : IUserConfirmation
{
    public List<string> Questions { get; } = new();
    public bool Confirm(string question)
    {
        Questions.Add(question);
        return answer;
    }
}

internal sealed class FakeLock(bool available) : IDeviceOwnerLock
{
    public bool Acquired { get; private set; }
    public bool TryAcquire() => Acquired = available;
    public void Dispose() { }
}

internal sealed class FakeEnvironment(FakeProcessSystem processes, FakeConfirmation confirmation, int devices = 1, bool lockAvailable = true)
    : IProbeEnvironment
{
    public IProcessSystem Processes => processes;
    public IUserConfirmation Confirmation => confirmation;
    public int CountDevices() => devices;
    public IDeviceOwnerLock CreateOwnerLock() => new FakeLock(lockAvailable);
}

// ---------------------------------------------------------------- tests

public class KanaliShutdownTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);
    private static ProbeLog Log() => new(null, verboseConsole: false);

    private static FakeProcess Kanali(TimeSpan? exitAfterClose) =>
        new() { Pid = 100, Name = "KANALI", HasWindow = true, ExitAfterClose = exitAfterClose };

    private static FakeProcess Udb(bool exitsWithKanali = true, KillResult kill = KillResult.Killed) =>
        new() { Pid = 200, Name = "UDB", ExitsWithKanali = exitsWithKanali, KillOutcome = kill };

    [Fact]
    public void DetectsKanaliAndBridgeProcesses()
    {
        var ps = new FakeProcessSystem(Kanali(null), Udb(),
            new FakeProcess { Pid = 300, Name = "Screen" },
            new FakeProcess { Pid = 400, Name = "TryxMiddleware" },
            new FakeProcess { Pid = 500, Name = "notepad" });
        var found = ps.Find(TryxProcesses.All).Select(p => p.Name).ToList();
        Assert.Equal(new[] { "KANALI", "UDB", "Screen", "TryxMiddleware" }, found);
        Assert.DoesNotContain("notepad", found);
    }

    [Fact]
    public void NothingRunningSucceedsWithoutAnyAction()
    {
        var ps = new FakeProcessSystem();
        var result = new KanaliShutdown(ps, new FakeConfirmation(true), Log(), Grace).Execute();
        Assert.Equal(ShutdownOutcome.NothingRunning, result.Outcome);
        Assert.Empty(ps.Calls);
    }

    [Fact]
    public void GracefulCloseStopsEverythingWithoutAskingOrKilling()
    {
        var ps = new FakeProcessSystem(Kanali(TimeSpan.FromMilliseconds(50)), Udb());
        var confirm = new FakeConfirmation(true);
        var result = new KanaliShutdown(ps, confirm, Log(), Grace).Execute();

        Assert.Equal(ShutdownOutcome.Closed, result.Outcome);
        Assert.Contains("close:100", ps.Calls);
        Assert.DoesNotContain(ps.Calls, c => c.StartsWith("kill:"));
        Assert.Empty(confirm.Questions);
    }

    [Fact]
    public void WaitsUpToTheGracePeriodThenGivesUpOnGracefulClose()
    {
        var ps = new FakeProcessSystem(Kanali(exitAfterClose: null)); // ignores the close request
        var confirm = new FakeConfirmation(false);
        var timer = Stopwatch.StartNew();
        var result = new KanaliShutdown(ps, confirm, Log(), Grace).Execute();
        timer.Stop();

        Assert.True(timer.Elapsed >= Grace, $"waited only {timer.ElapsedMilliseconds} ms");
        Assert.True(timer.Elapsed < Grace + TimeSpan.FromSeconds(2));
        Assert.Single(confirm.Questions); // asked only after the grace period
        Assert.Equal(ShutdownOutcome.ForceKillDeclined, result.Outcome);
    }

    [Fact]
    public void ProcessThatExitsLateButWithinGraceIsNotKilled()
    {
        var ps = new FakeProcessSystem(Kanali(TimeSpan.FromMilliseconds(200)), Udb());
        var confirm = new FakeConfirmation(true);
        var result = new KanaliShutdown(ps, confirm, Log(), TimeSpan.FromSeconds(2)).Execute();
        Assert.Equal(ShutdownOutcome.Closed, result.Outcome);
        Assert.Empty(confirm.Questions);
    }

    [Fact]
    public void KillRequiresExplicitConfirmation_DeclinedMeansNoKill()
    {
        var ps = new FakeProcessSystem(Kanali(null), Udb(exitsWithKanali: false));
        var confirm = new FakeConfirmation(false);
        var result = new KanaliShutdown(ps, confirm, Log(), Grace).Execute();

        Assert.Equal(ShutdownOutcome.ForceKillDeclined, result.Outcome);
        Assert.Single(confirm.Questions);
        Assert.Contains("KANALI.exe (PID 100)", confirm.Questions[0]);
        Assert.Contains("UDB.exe (PID 200)", confirm.Questions[0]);
        Assert.DoesNotContain(ps.Calls, c => c.StartsWith("kill:"));
    }

    [Fact]
    public void KillHappensOnlyAfterConfirmation()
    {
        var ps = new FakeProcessSystem(Kanali(null), Udb(exitsWithKanali: false));
        var confirm = new FakeConfirmation(true);
        var result = new KanaliShutdown(ps, confirm, Log(), Grace).Execute();

        Assert.Equal(ShutdownOutcome.Closed, result.Outcome);
        Assert.Single(confirm.Questions);
        Assert.Contains("kill:100", ps.Calls);
        Assert.Contains("kill:200", ps.Calls);
    }

    [Fact]
    public void RefusesWhenAProcessStaysAliveAfterKill()
    {
        var ps = new FakeProcessSystem(Kanali(null), Udb(exitsWithKanali: false, kill: KillResult.AccessDenied));
        var result = new KanaliShutdown(ps, new FakeConfirmation(true), Log(), Grace).Execute();

        Assert.Equal(ShutdownOutcome.CouldNotClose, result.Outcome);
        Assert.False(result.Success);
        Assert.Contains("UDB.exe", result.Message);
        Assert.Contains("administrator", result.Message);
    }

    [Fact]
    public void NeverClosesOrKillsAFirmwareTool()
    {
        var ps = new FakeProcessSystem(Kanali(TimeSpan.Zero), new FakeProcess { Pid = 900, Name = "fwupdate" });
        var confirm = new FakeConfirmation(true);
        var result = new KanaliShutdown(ps, confirm, Log(), Grace).Execute();

        Assert.Equal(ShutdownOutcome.FlashToolRunning, result.Outcome);
        Assert.Empty(ps.Calls);           // not even KANALI is touched
        Assert.Empty(confirm.Questions);
    }
}

public class DelayedTerminationTests
{
    private static ProbeLog Log() => new(null, verboseConsole: false);

    private static FakeProcess IgnoringKanali(TimeSpan terminationDelay) =>
        new() { Pid = 13512, Name = "KANALI", HasWindow = true, TerminationDelay = terminationDelay };

    private static FakeProcess Udb(TimeSpan terminationDelay) =>
        new() { Pid = 13360, Name = "UDB", TerminationDelay = terminationDelay };

    [Fact]
    public void WaitsForKilledProcessesThatTerminateLate_ThenSucceeds()
    {
        // Reproduces the 2026-12-16 run: the PIDs stayed listed for a while after Kill().
        var delay = TimeSpan.FromMilliseconds(400);
        var ps = new FakeProcessSystem(IgnoringKanali(delay), Udb(delay));
        var timer = Stopwatch.StartNew();
        var result = new KanaliShutdown(ps, new FakeConfirmation(true), Log(), TimeSpan.FromSeconds(2)).Execute();

        Assert.Equal(ShutdownOutcome.Closed, result.Outcome);
        Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(300) + delay,
            $"declared closed after {timer.ElapsedMilliseconds} ms, before the PIDs disappeared");
    }

    [Fact]
    public void ProcessStillTerminatingAfterTimeoutIsNeverTreatedAsStopped()
    {
        var grace = TimeSpan.FromMilliseconds(300);
        var ps = new FakeProcessSystem(IgnoringKanali(TimeSpan.FromSeconds(30)), Udb(TimeSpan.Zero));
        var result = new KanaliShutdown(ps, new FakeConfirmation(true), Log(), grace).Execute();

        Assert.Equal(ShutdownOutcome.CouldNotClose, result.Outcome);
        Assert.Contains("KANALI.exe (PID 13512)", result.Message);
        Assert.DoesNotContain("UDB.exe", result.Message);
        Assert.False(new ProbeLauncher(new FakeEnvironment(ps, new FakeConfirmation(true)), Log(), grace)
            .Run(false, () => 0) == 0, "Probe must refuse while a PID is still terminating");
    }

    [Fact]
    public void NewPidAfterKillIsReportedAsRestarted_NotAsTheOldOne()
    {
        var ps = new FakeProcessSystem(IgnoringKanali(TimeSpan.Zero))
        {
            RespawnAfterKill = new FakeProcess { Pid = 20000, Name = "UDB" },
        };
        var result = new KanaliShutdown(ps, new FakeConfirmation(true), Log(), TimeSpan.FromMilliseconds(300)).Execute();

        Assert.Equal(ShutdownOutcome.CouldNotClose, result.Outcome);
        Assert.Contains("new PID", result.Message);
        Assert.Contains("UDB.exe (PID 20000)", result.Message);
        Assert.DoesNotContain("PID 13512", result.Message);
    }

    [Fact]
    public void RealWindowsProcess_IsRunningUntilItLeavesTheProcessList()
    {
        // Harmless real process (no USB): ping loops on localhost.
        using var ping = Process.Start(new ProcessStartInfo("ping", "-n 60 127.0.0.1")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        var system = new WindowsProcessSystem();
        string name = ping.ProcessName;
        Assert.True(system.IsRunning(ping.Id, name));
        Assert.Contains(system.Find([name]), p => p.Pid == ping.Id);

        Assert.Equal(KillResult.Killed, system.Kill(ping.Id, name));

        var timer = Stopwatch.StartNew();
        while (system.IsRunning(ping.Id, name) && timer.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
        Assert.False(system.IsRunning(ping.Id, name));
        // Consistency: once IsRunning is false, Find no longer lists the PID either.
        Assert.DoesNotContain(system.Find([name]), p => p.Pid == ping.Id);
    }
}

public class ProbeLauncherTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);
    private static ProbeLog Log() => new(null, verboseConsole: false);

    private static int Launch(FakeEnvironment env, bool closeKanali, out bool usbStageCalled)
    {
        bool called = false;
        int code = new ProbeLauncher(env, Log(), Grace).Run(closeKanali, () => { called = true; return 0; });
        usbStageCalled = called;
        return code;
    }

    [Fact]
    public void WithoutCloseKanali_RefusesExactlyAsBefore_AndTouchesNoProcess()
    {
        var ps = new FakeProcessSystem(
            new FakeProcess { Pid = 100, Name = "KANALI", HasWindow = true, ExitAfterClose = TimeSpan.Zero },
            new FakeProcess { Pid = 200, Name = "UDB" });
        var confirm = new FakeConfirmation(true);
        int code = Launch(new FakeEnvironment(ps, confirm), closeKanali: false, out bool usb);

        Assert.Equal(2, code);
        Assert.False(usb);
        Assert.Empty(ps.Calls);
        Assert.Empty(confirm.Questions);
    }

    [Fact]
    public void WithoutCloseKanali_NothingRunning_RunsUsbStage()
    {
        int code = Launch(new FakeEnvironment(new FakeProcessSystem(), new FakeConfirmation(false)), false, out bool usb);
        Assert.Equal(0, code);
        Assert.True(usb);
    }

    [Fact]
    public void CloseKanaliFailure_NeverRunsUsbStage()
    {
        var ps = new FakeProcessSystem(new FakeProcess { Pid = 100, Name = "KANALI", HasWindow = true });
        int code = Launch(new FakeEnvironment(ps, new FakeConfirmation(false)), closeKanali: true, out bool usb);
        Assert.Equal(ProbeExitCodes.CloseKanaliFailed, code);
        Assert.False(usb);
    }

    [Fact]
    public void CloseKanaliWithFlashTool_NeverRunsUsbStage()
    {
        var ps = new FakeProcessSystem(new FakeProcess { Pid = 900, Name = "usb_dl" });
        int code = Launch(new FakeEnvironment(ps, new FakeConfirmation(true)), closeKanali: true, out bool usb);
        Assert.Equal(ProbeExitCodes.ForbiddenProcessRunning, code);
        Assert.False(usb);
        Assert.Empty(ps.Calls);
    }

    [Fact]
    public void CloseKanaliSuccess_RunsUsbStageAfterAllGates()
    {
        var ps = new FakeProcessSystem(
            new FakeProcess { Pid = 100, Name = "KANALI", HasWindow = true, ExitAfterClose = TimeSpan.FromMilliseconds(30) },
            new FakeProcess { Pid = 200, Name = "UDB", ExitsWithKanali = true });
        int code = Launch(new FakeEnvironment(ps, new FakeConfirmation(false)), closeKanali: true, out bool usb);
        Assert.Equal(0, code);
        Assert.True(usb);
    }

    [Fact]
    public void DeviceMissing_StopsBeforeUsbStage()
    {
        int code = Launch(new FakeEnvironment(new FakeProcessSystem(), new FakeConfirmation(true), devices: 0), true, out bool usb);
        Assert.Equal(ProbeExitCodes.DeviceNotPresent, code);
        Assert.False(usb);
    }

    [Fact]
    public void AnotherOwner_StopsBeforeUsbStage()
    {
        int code = Launch(new FakeEnvironment(new FakeProcessSystem(), new FakeConfirmation(true), lockAvailable: false), true, out bool usb);
        Assert.Equal(ProbeExitCodes.AnotherOwner, code);
        Assert.False(usb);
    }
}
