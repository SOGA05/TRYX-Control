using System.ComponentModel;
using System.Diagnostics;

namespace TryxControl.Probe.Safety;

public sealed record ProcessInfo(int Pid, string Name, bool HasMainWindow, string State);

public enum CloseRequestResult { Sent, NoWindow, Refused, AlreadyExited }

public enum KillResult { Killed, AccessDenied, AlreadyExited, Failed }

/// <summary>Process operations, abstracted so the shutdown logic is testable without real processes.</summary>
public interface IProcessSystem
{
    IReadOnlyList<ProcessInfo> Find(IEnumerable<string> processNames);
    CloseRequestResult RequestClose(int pid);
    bool IsRunning(int pid, string name);
    KillResult Kill(int pid, string name);
}

/// <summary>Asks the user. A refusal or an unreadable answer is always "no".</summary>
public interface IUserConfirmation
{
    bool Confirm(string question);
}

/// <summary>The processes Probe must never share the device with.</summary>
public static class TryxProcesses
{
    /// <summary>Official application and its USB bridge: may be closed with --close-kanali.</summary>
    public static readonly string[] Closable = ["KANALI", "Screen", "TryxMiddleware", "UDB"];

    /// <summary>Firmware tools: NEVER closed (interrupting a flash can brick the display).</summary>
    public static readonly string[] FlashTools = ["usb_dl", "fwupdate", "rkdeveloptool", "upgrade_tool"];

    public static IEnumerable<string> All => Closable.Concat(FlashTools);

    public static bool IsFlashTool(string name) =>
        FlashTools.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class WindowsProcessSystem : IProcessSystem
{
    public IReadOnlyList<ProcessInfo> Find(IEnumerable<string> processNames)
    {
        var result = new List<ProcessInfo>();
        foreach (string name in processNames)
        {
            foreach (Process p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    bool hasWindow = false;
                    string state;
                    try
                    {
                        hasWindow = p.MainWindowHandle != IntPtr.Zero;
                        state = hasWindow ? (p.Responding ? "running, window responding" : "running, window NOT responding")
                                          : "running, no window (background)";
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        state = "running, state unreadable (higher privileges?)";
                    }
                    result.Add(new ProcessInfo(p.Id, p.ProcessName, hasWindow, state));
                }
            }
        }
        return result;
    }

    public CloseRequestResult RequestClose(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            if (p.MainWindowHandle == IntPtr.Zero) return CloseRequestResult.NoWindow;
            return p.CloseMainWindow() ? CloseRequestResult.Sent : CloseRequestResult.Refused;
        }
        catch (ArgumentException)
        {
            return CloseRequestResult.AlreadyExited;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return CloseRequestResult.Refused;
        }
    }

    /// <summary>
    /// True while the PID still appears in the system process list under this image name,
    /// i.e. the same source <see cref="Find"/> uses. A process being terminated stays
    /// "running" until Windows removes it from that list; an unreadable process (higher
    /// privileges, terminating) is never treated as stopped.
    /// </summary>
    public bool IsRunning(int pid, string name)
    {
        Process[] snapshot = Process.GetProcessesByName(name);
        try
        {
            return snapshot.Any(p => p.Id == pid);
        }
        finally
        {
            foreach (Process p in snapshot) p.Dispose();
        }
    }

    public KillResult Kill(int pid, string name)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) return KillResult.AlreadyExited;
            p.Kill(entireProcessTree: false);
            return KillResult.Killed;
        }
        catch (ArgumentException)
        {
            return KillResult.AlreadyExited;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            return KillResult.AccessDenied;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return KillResult.Failed;
        }
    }
}

public sealed class ConsoleConfirmation : IUserConfirmation
{
    public bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
        {
            Console.WriteLine($"{question}{Environment.NewLine}  -> No interactive console: answered NO.");
            return false;
        }
        Console.Write($"{question}{Environment.NewLine}  Type OUI to confirm (anything else cancels): ");
        string? answer = Console.ReadLine();
        return string.Equals(answer?.Trim(), "OUI", StringComparison.OrdinalIgnoreCase);
    }
}
