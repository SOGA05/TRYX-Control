using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;

namespace TryxControl.App;

/// <summary>Quick panel shown by a right click on the tray icon, in place of the Windows menu.</summary>
public partial class TrayPanel : Window
{
    private readonly MainWindow _main;
    private readonly Action _open, _quit;
    private DateTime _hiddenAt;

    public TrayPanel(MainWindow main, Action open, Action quit)
    {
        (_main, _open, _quit) = (main, open, quit);
        Resources.MergedDictionaries.Add(main.Resources); // same colours, shapes and switch as the main window
        InitializeComponent();
        Resources.MergedDictionaries.Add(main.Resources);
        foreach (int level in new[] { 25, 50, 75, 100 })
        {
            var button = new RadioButton { Style = (Style)Resources["Level"], Content = $"{level} %", Tag = level };
            button.Click += (_, _) => { Dismiss(); _main.ApplyBrightness(level); };
            Levels.Children.Add(button);
        }
        Deactivated += (_, _) => Dismiss();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
    }

    internal void Refresh()
    {
        bool connected = _main.IsConnected;
        Status.Text = _main.StatusLine;
        Cross.Fill = connected ? (Brush)Resources["Red"] : new SolidColorBrush(Color.FromRgb(0x5A, 0x5C, 0x62));
        Controls.IsEnabled = connected;
        Backlight.IsChecked = _main.IsLit;
        foreach (RadioButton b in Levels.Children) b.IsChecked = connected && (int)b.Tag == _main.BrightnessPercent;
    }

    /// <summary>Opens above the pointer, inside the working area. A click on the icon while it is open closes it.</summary>
    public void Popup()
    {
        if (IsVisible || DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(250)) return;
        Refresh();
        var pointer = Forms.Cursor.Position;
        var area = Forms.Screen.FromPoint(pointer).WorkingArea;
        Opacity = 0;
        Show();
        UpdateLayout();
        var toUnits = PresentationSource.FromVisual(this)!.CompositionTarget.TransformFromDevice;
        Point at = toUnits.Transform(new Point(pointer.X, pointer.Y)), min = toUnits.Transform(new Point(area.Left, area.Top)), max = toUnits.Transform(new Point(area.Right, area.Bottom));
        Left = Math.Max(min.X, Math.Min(at.X - ActualWidth / 2, max.X - ActualWidth));
        Top = Math.Max(min.Y, Math.Min(at.Y - ActualHeight, max.Y - ActualHeight));
        Activate();
        var time = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 170 : 0);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time));
        Rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, time) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void Dismiss()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        Hide();
    }

    private void OnBacklight(object sender, RoutedEventArgs e) => _main.ApplyBacklight(Backlight.IsChecked == true);
    private void OnOpen(object sender, RoutedEventArgs e) { Dismiss(); _open(); }
    private void OnQuit(object sender, RoutedEventArgs e) { Dismiss(); _quit(); }
}
