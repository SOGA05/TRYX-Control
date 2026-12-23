using System.IO;
using System.Windows;
using TryxControl.Core;
using TryxControl.Core.Device;
using TryxControl.Probe.Logging;
using Forms = System.Windows.Forms;

namespace TryxControl.App;

internal static class Program
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TryxControl");

    [STAThread]
    private static void Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        if (args is ["--convert", var source, var fit, var target]) // conversion only: no device access
        {
            Task.Run(() => MediaConverter.ConvertAsync(source, fit == "fill", target, null, CancellationToken.None)).GetAwaiter().GetResult();
            return;
        }
        if (args is ["--render", var config, var png, ..])
        {
            using var none = new ProbeLog(null, verboseConsole: false);
            using var idle = new TryxSession(none); // never started: no device access
            var demo = new MainWindow(idle, none) { AllowClose = true, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000 };
            demo.Show();
            demo.RenderDemo(config, png, args.ElementAtOrDefault(3));
            demo.Close();
            return;
        }

        using var guard = new DeviceGuard();
        if (!guard.TryAcquire())
        {
            MessageBox.Show(Lang.T("TRYX Control est déjà ouvert. Son icône est près de l'horloge.", "TRYX Control is already open. Its icon is near the clock."), "TRYX Control", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string logDir = Path.Combine(DataDir, "logs");
        Directory.CreateDirectory(logDir);
        foreach (var old in Directory.EnumerateFiles(logDir, "app-*.log").Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-3)))
        {
            try { File.Delete(old); } catch (IOException) { }
        }
        string temp = Path.Combine(DataDir, "temp"); // previews and conversions left by the previous run
        if (Directory.Exists(temp)) foreach (var old in Directory.EnumerateFiles(temp)) { try { File.Delete(old); } catch (IOException) { } }
        using var log = new ProbeLog(Path.Combine(logDir, $"app-{DateTime.Now:yyyyMMdd-HHmmss}.log"), verboseConsole: false);
        using var session = new TryxSession(log);
        var window = new MainWindow(session, log);

        void Open()
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        var panel = new TrayPanel(window, Open, () =>
        {
            if (window.IsSending) MessageBox.Show(Lang.T("Un fond est en cours d'envoi. Attends la fin avant de quitter.", "Media is being sent. Wait until it finishes before quitting."), "TRYX Control", MessageBoxButton.OK, MessageBoxImage.Information);
            else app.Shutdown();
        });
        using var iconFile = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        using var icon = new System.Drawing.Icon(iconFile, Forms.SystemInformation.SmallIconSize); // the size drawn for the tray
        using var tray = new Forms.NotifyIcon { Icon = icon, Text = "TRYX Control", Visible = true };
        tray.MouseUp += (_, e) => { if (e.Button == Forms.MouseButtons.Right) panel.Popup(); else if (e.Button == Forms.MouseButtons.Left) Open(); };
        session.StateChanged += () => app.Dispatcher.BeginInvoke(() =>
        {
            string text = $"TRYX Control : {session.StatusText}";
            tray.Text = text.Length > 63 ? text[..63] : text;
        });

        app.SessionEnding += (_, _) => app.Shutdown();
        app.Exit += (_, _) => { window.AllowClose = true; window.StopClip(); };
        session.Start();
        if (!args.Contains("--minimized")) Open();
        app.Run();
        tray.Visible = false;
        log.Info("TRYX Control exiting.");
    }
}
