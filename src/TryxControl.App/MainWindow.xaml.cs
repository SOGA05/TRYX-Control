using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Google.Protobuf;
using TryxControl.Core;
using TryxControl.Core.Device;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;
using Path = System.IO.Path;

namespace TryxControl.App;

/// <summary>Control panel. Device work runs on the session thread; every change is verified by readback.</summary>
public partial class MainWindow : Window
{
    private static readonly uint[] TextColors = [0xFFFFFF, 0x111214, 0xD71134, 0xFFC857, 0x7FE3EC];

    private readonly TryxSession _session;
    private readonly ProbeLog _log;
    private readonly SystemMetrics _metrics = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly List<(CheckBox box, OverlayMetric metric)> _choices = [];
    private readonly DispatcherTimer _brightnessDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _overlayDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private UserConfiguration? _config;
    private string? _backupPath;
    private bool _loading = true, _demo, _busy;
    private string? _newFile, _newPreview;
    private bool _fill = true;
    private CancellationTokenSource? _newCancel;

    /// <summary>A media is being written to the display: the application must not quit now.</summary>
    public bool IsSending { get; private set; }
    private static string TempDir => Path.Combine(Program.DataDir, "temp");

    public bool AllowClose { get; set; }

    public MainWindow(TryxSession session, ProbeLog log)
    {
        _session = session;
        _log = log;
        InitializeComponent();

        foreach (var metric in SystemMetrics.Available(_metrics.HasGpu))
        {
            var box = new CheckBox
            {
                Style = (Style)Resources["Switch"], Content = Row(metric),
                IsChecked = _settings.OverlayEnabled && _settings.OverlayMetrics.Contains(metric.Key),
            };
            box.Click += (_, _) => OnOverlayChoice(box);
            _choices.Add((box, metric));
            OverlayChoices.Children.Add(box);
        }
        BuildSwatches();
        AutostartBox.IsChecked = Autostart.IsEnabled;

        _brightnessDelay.Tick += (_, _) =>
        {
            // One write once the slider rests, never a write per step.
            if (Mouse.LeftButton == MouseButtonState.Pressed && Brightness.IsMouseCaptureWithin) return;
            _brightnessDelay.Stop();
            ApplyBrightness((int)Brightness.Value);
        };
        _overlayDelay.Tick += (_, _) => { _overlayDelay.Stop(); ApplyOverlay(); };
        _clock.Tick += (_, _) => { if (WindowState != WindowState.Minimized) { DrawOverlay(); ReadValues(); } };
        IsVisibleChanged += (_, _) => { if (IsVisible) { DrawOverlay(); ReadValues(); _clock.Start(); } else _clock.Stop(); UpdatePreview(); };
        StateChanged += (_, _) => UpdatePreview();
        Activated += (_, _) => UpdatePreview();
        Deactivated += (_, _) => PauseClip();

        session.StateChanged += () => Dispatcher.BeginInvoke(RefreshState);
        session.Connected += OnConnected;
        session.OverlayRejected += reason => Dispatcher.BeginInvoke(() =>
        {
            foreach (var (box, _) in _choices) box.IsChecked = false;
            SaveOverlay();
            DrawOverlay();
            Say(Lang.T($"L'écran a refusé les infos, elles sont désactivées ({reason}).", $"The display refused the info; it has been turned off ({reason})."), error: true);
        });
        _loading = false;
        RefreshState();
        UpdatePreview();
    }

    // ---- Device -> window ------------------------------------------------------------------

    /// <summary>Session thread, after each (re)connection.</summary>
    private void OnConnected(TryxDevice device)
    {
        var config = device.QueryUserConfiguration();
        var catalog = device.QueryMediaCatalog();
        string dir = Path.Combine(Program.DataDir, "backups");
        Directory.CreateDirectory(dir);
        string backup = Path.Combine(dir, $"original-{device.Information.SerialNumber}.json");
        if (!File.Exists(backup)) File.WriteAllText(backup, JsonFormatter.Default.Format(config));
        _backupPath = backup;
        var names = catalog.MediaFileList.Concat(catalog.PresetFileList).Select(TryxDevice.MediaName).ToList();
        Dispatcher.BeginInvoke(() =>
        {
            LoadDevice(config, names);
            if (_settings.OverlayEnabled) ApplyOverlay();
        });
    }

    private void LoadDevice(UserConfiguration config, List<string> names)
    {
        if (!names.SequenceEqual(Media.Items.Cast<MediaTile>().Select(t => t.DeviceName)))
        {
            Media.ItemsSource = names.Select(MediaTile.Create).ToList();
        }
        ShowConfig(config);
    }

    private void ShowConfig(UserConfiguration config)
    {
        _config = config;
        _loading = true;
        Brightness.Value = Math.Min(100, config.DisplayConfig?.BacklightBrightness ?? 100);
        Backlight.IsChecked = config.DisplayConfig?.BacklightEnable ?? true;
        Media.SelectedItem = Media.Items.Cast<MediaTile>().FirstOrDefault(t => t.DeviceName == config.WorkConfig?.SingleModeMediaFile);
        if (Media.SelectedItem is not null) Media.ScrollIntoView(Media.SelectedItem);
        _loading = false;
        UpdatePreview();
    }

    private void RefreshState()
    {
        bool connected = _demo || _session.State == SessionState.Connected;
        StatusText.Text = connected ? Lang.T("Écran connecté", "Display connected") : _session.StatusText;
        StatusText.ToolTip = _session.StatusText;
        StatusText.Foreground = !connected && _session.IsUnstable ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0xBF)) : new SolidColorBrush(Color.FromRgb(0xCF, 0xD0, 0xD4));
        Controls.IsEnabled = connected;
        RestoreButton.IsEnabled = connected;
        UpdatePreview();
    }

    // ---- Preview ---------------------------------------------------------------------------

    private void UpdatePreview()
    {
        bool isNew = _newFile is not null;
        bool connected = _demo || _session.State == SessionState.Connected;
        UpdateCube(connected, _busy || (!_demo && _session.State == SessionState.Connecting));
        if (!IsSending) ShowProgress(null);
        foreach (MediaTile t in Media.Items) t.OnScreen = connected && Backlight.IsChecked == true && t.DeviceName == _config?.WorkConfig?.SingleModeMediaFile;
        FitButton.Visibility = CancelButton.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        FitButton.Content = _fill ? Lang.T("Montrer en entier", "Fit whole image") : Lang.T("Remplir l'écran", "Fill the display");
        FitButton.IsEnabled = !_busy;
        CancelButton.IsEnabled = !IsSending;
        AddButton.IsEnabled = Media.IsEnabled = !(_busy && isNew) && !IsSending;
        ShowButton.Content = isNew ? Lang.T("Envoyer à l'écran", "Send to display") : Lang.T("Afficher sur l'écran", "Show on display");
        if (isNew)
        {
            BrightnessValue.Text = _config is null ? "–" : $"{(int)Brightness.Value} %";
            ShowButton.Visibility = Visibility.Visible;
            ShowButton.IsEnabled = !_busy && _newPreview is not null && connected;
            PreviewTitle.Text = Path.GetFileNameWithoutExtension(_newFile);
            Animate(PreviewDim, OpacityProperty, 0, 180);
            PlayClip(null);
            UpdateGlow(PreviewImage.Source as BitmapSource, 1);
            DrawOverlay();
            return;
        }
        var tile = Media.SelectedItem as MediaTile;
        bool onScreen = tile is not null && tile.DeviceName == _config?.WorkConfig?.SingleModeMediaFile;
        SetPicture(tile?.Picture);
        FallbackTitle.Text = tile?.Title ?? "";
        PreviewFallback.Visibility = tile?.Picture is null ? Visibility.Visible : Visibility.Collapsed;
        PlayClip(Backlight.IsChecked == false && onScreen ? null : tile?.DeviceName);
        UpdateGlow(tile?.Picture as BitmapSource, !connected || Backlight.IsChecked == false ? 0 : 0.35 + Brightness.Value / 100 * 0.65);
        PreviewTitle.Text = tile?.Title ?? Lang.T("Aucun média choisi", "No media selected");
        PreviewState.Text = tile is null ? Lang.T("Les médias de l'écran apparaissent ici une fois connecté", "Media from the display appears here once connected")
            : onScreen ? (!connected ? Lang.T("Dernier fond choisi", "Last media shown") : Backlight.IsChecked == true ? Lang.T("Affiché en ce moment", "Showing now") : Lang.T("Choisi, écran éteint", "Selected, display off"))
            : Lang.T("Aperçu, pas encore affiché", "Preview, not shown yet");
        ShowButton.Visibility = tile is not null && !onScreen ? Visibility.Visible : Visibility.Hidden;
        ShowButton.IsEnabled = connected && !_busy;
        BrightnessValue.Text = _config is null ? "–" : $"{(int)Brightness.Value} %";
        Animate(PreviewDim, OpacityProperty, Backlight.IsChecked == false && _config is not null ? 1 : (100 - (_config is null ? 100 : Brightness.Value)) / 100 * 0.45, 180);
        DrawOverlay();
    }

    /// <summary>Same three-row placement as the layout sent to the display.</summary>
    private void DrawOverlay()
    {
        PreviewOverlay.Children.Clear();
        var metrics = Selected();
        if (metrics.Count == 0) return;
        var brush = new SolidColorBrush(ToColor(_settings.OverlayColor));
        var layout = OverlayBuilder.Build(metrics, _settings.OverlayColor, _metrics.Read);
        foreach (var group in layout.LabelGroups)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var label in group.Labels.Where(l => l.Line == 0))
                row.Children.Add(new TextBlock { Text = label.Text, FontSize = label.TextSize, Foreground = brush, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 10, label.TextSize < 100 ? 28 : 0) });
            var title = group.Labels.FirstOrDefault(l => l.Line == 1);
            var stack = new StackPanel { Children = { row } };
            if (title is not null) stack.Children.Add(new TextBlock { Text = title.Text, FontSize = title.TextSize, Foreground = brush, Margin = new Thickness(13, -12, 0, 0) });
            Canvas.SetLeft(stack, group.GroupX);
            Canvas.SetTop(stack, group.GroupY);
            PreviewOverlay.Children.Add(stack);
        }
    }

    // ---- Actions ---------------------------------------------------------------------------

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdatePreview();
        _brightnessDelay.Stop();
        _brightnessDelay.Start();
    }

    public void ApplyBrightness(int percent) => Run(Lang.T($"Luminosité réglée à {percent} %", $"Brightness set to {percent}%"), d => d.SetBrightness(percent));

    private void OnBacklight(object sender, RoutedEventArgs e)
    {
        ApplyBacklight(Backlight.IsChecked == true);
    }

    // For the tray panel.
    internal bool IsConnected => _demo || _session.State == SessionState.Connected;
    internal string StatusLine => StatusText.Text;
    internal bool IsLit => Backlight.IsChecked == true;
    internal int BrightnessPercent => (int)Brightness.Value;

    internal void ApplyBacklight(bool on)
    {
        Run(on ? Lang.T("Écran allumé", "Display on") : Lang.T("Écran éteint", "Display off"), d => d.SetBacklight(on));
    }

    private void OnMediaSelected(object sender, SelectionChangedEventArgs e) { if (!_loading) { if (_newFile is not null) CloseNew(); else UpdatePreview(); } }

    private void OnMediaWheel(object sender, MouseWheelEventArgs e)
    {
        if (FindScroll(Media) is not { } scroll) return;
        ScrollStrip(scroll, -e.Delta * 1.4);
        e.Handled = true;
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer found) return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScroll(VisualTreeHelper.GetChild(root, i)) is { } inner) return inner;
        return null;
    }

    // ---- Own media ---------------------------------------------------------------------------

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = Lang.T("Choisir un fond pour l'écran", "Choose media for the display"), Filter = MediaConverter.DialogFilter };
        if (dialog.ShowDialog(this) == true) _ = PreviewNewAsync(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_busy && DroppedFile(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropFile(object sender, DragEventArgs e) { if (!_busy && DroppedFile(e) is { } file) _ = PreviewNewAsync(file); }

    private static string? DroppedFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && MediaConverter.Supports(files[0]) ? files[0] : null;

    private void OnToggleFit(object sender, RoutedEventArgs e)
    {
        if (_newFile is null) return;
        _fill = !_fill;
        _ = PreviewNewAsync(_newFile);
    }

    private void OnCancelNew(object sender, RoutedEventArgs e) { CloseNew(); Say(""); }

    private void CloseNew()
    {
        _newCancel?.Cancel();
        _newFile = _newPreview = null;
        UpdatePreview();
    }

    /// <summary>Shows the file exactly as it will be framed on the display. Nothing is sent yet.</summary>
    private async Task PreviewNewAsync(string file)
    {
        _newCancel?.Cancel();
        var cancel = _newCancel = new CancellationTokenSource();
        if (_newFile != file) SetPicture(null);
        _newFile = file;
        _newPreview = null;
        PreviewFallback.Visibility = Visibility.Collapsed;
        PreviewState.Text = Lang.T("Préparation de l'aperçu…", "Preparing preview…");
        UpdatePreview();
        try
        {
            Directory.CreateDirectory(TempDir);
            string jpeg = Path.Combine(TempDir, $"{Guid.NewGuid():N}.jpg");
            await MediaConverter.PreviewAsync(file, _fill, jpeg, cancel.Token);
            if (cancel.IsCancellationRequested) return;
            SetPicture(MediaTile.Decode(jpeg, 0));
            _newPreview = jpeg;
            PreviewState.Text = Lang.T("Aperçu, pas encore envoyé", "Preview, not sent yet");
            UpdatePreview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            _log.Warn($"Preview failed: {ex.Message} {ex.InnerException?.Message}");
            CloseNew();
            Say(ex.Message, error: true);
        }
    }

    private async Task SendNewAsync()
    {
        if (_demo || _newFile is not { } file || _newPreview is not { } preview) return;
        string title = Path.GetFileNameWithoutExtension(file);
        string output = Path.Combine(TempDir, $"{Guid.NewGuid():N}.h264");
        var cancel = _newCancel!;
        _busy = true;
        UpdatePreview();
        try
        {
            PreviewState.Text = Lang.T("Conversion…", "Converting…");
            await MediaConverter.ConvertAsync(file, _fill, output,
                s => Dispatcher.BeginInvoke(() => { if (_busy && !IsSending) PreviewState.Text = Lang.T($"Conversion… {s} s", $"Converting… {s} s"); }), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();

            IsSending = true;
            UpdatePreview();
            PreviewState.Text = Lang.T("Envoi… 0 %", "Sending… 0%");
            ShowProgress(0);
            string name = TryxDevice.NewMediaName(DateTime.Now, MediaConverter.Extension(file)!);
            var names = await _session.RunAsync(d =>
            {
                using var content = File.OpenRead(output);
                int last = -1;
                d.SendMedia(name, content, (sent, total) =>
                {
                    int percent = (int)(sent * 100 / total);
                    if (percent == last) return;
                    last = percent;
                    Dispatcher.BeginInvoke(() => { if (!IsSending) return; PreviewState.Text = Lang.T($"Envoi… {percent} %", $"Sending… {percent}%"); ShowProgress(percent / 100.0); });
                });
                var catalog = d.QueryMediaCatalog();
                return catalog.MediaFileList.Concat(catalog.PresetFileList).Select(TryxDevice.MediaName).ToList();
            });
            MediaTile.Remember(name, title, preview);
            await RememberClipAsync(name, output);
            var config = await _session.RunAsync(d => d.PlayMedia(name, WorkConfiguration.Types.LoopMode.LoopSingle));
            _newFile = _newPreview = null;
            LoadDevice(config, names);
            Say(Lang.T($"{title} envoyé et affiché", $"{title} sent and shown"));
            PopCross(0.55);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Warn($"Sending own media failed: {ex.Message} {ex.InnerException?.Message}");
            PreviewState.Text = Lang.T("Aperçu, pas affiché", "Preview, not shown");
            Say(Lang.T($"Le fond n'a pas pu être affiché : {ex.Message}", $"The media could not be shown: {ex.Message}"), error: true);
        }
        finally
        {
            _busy = IsSending = false;
            try { File.Delete(output); } catch (IOException) { }
            UpdatePreview();
        }
    }

    private async Task RememberClipAsync(string name, string converted)
    {
        try { await MediaTile.MakeClipAsync(name, converted, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { _log.Warn($"Preview clip not made: {ex.Message}"); }
    }

    private void OnShowMedia(object sender, RoutedEventArgs e)
    {
        if (_newFile is not null) { _ = SendNewAsync(); return; }
        if (Media.SelectedItem is not MediaTile tile) return;
        // Single media only: Loop/Shuffle of still images can freeze firmware v2.0.6 until power-off (DXVSI issue #37).
        Run(Lang.T($"{tile.Title} affiché", $"{tile.Title} shown"), d => d.PlayMedia(tile.DeviceName, WorkConfiguration.Types.LoopMode.LoopSingle));
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        if (_backupPath is null || !File.Exists(_backupPath)) { Say(Lang.T("Aucune sauvegarde trouvée.", "No backup found."), error: true); return; }
        var backup = UserConfiguration.Parser.ParseJson(File.ReadAllText(_backupPath));
        string media = MediaTile.Create(backup.WorkConfig.SingleModeMediaFile).Title;
        if (MessageBox.Show(this, Lang.T($"Rétablir la luminosité à {backup.DisplayConfig.BacklightBrightness} % et afficher « {media} » ?", $"Set brightness back to {backup.DisplayConfig.BacklightBrightness}% and show \"{media}\"?"),
                Lang.T("Rétablir mes réglages d'origine", "Restore original settings"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Run(Lang.T("Réglages d'origine rétablis", "Original settings restored"), d => d.Restore(backup));
    }

    private void OnAutostart(object sender, RoutedEventArgs e) => Autostart.Set(AutostartBox.IsChecked == true);

    private List<OverlayMetric> Selected() => _choices.Where(c => c.box.IsChecked == true).Select(c => c.metric).ToList();

    private void OnOverlayChoice(CheckBox changed)
    {
        bool tooMany = Selected().Count > OverlayBuilder.MaxMetrics;
        if (tooMany) changed.IsChecked = false;
        OverlayHint.Foreground = (Brush)Resources[tooMany ? "Alert" : "Muted"];
        OverlayHint.Text = tooMany ? Lang.T("Désactive-en une d'abord", "Turn one off first") : Lang.T("3 au maximum", "Up to 3");
        if (tooMany) return;
        DrawOverlay();
        _overlayDelay.Stop();
        _overlayDelay.Start();
    }

    private void SaveOverlay()
    {
        var selected = Selected();
        _settings.OverlayEnabled = selected.Count > 0;
        if (selected.Count > 0) _settings.OverlayMetrics = selected.Select(m => m.Key).ToList();
        _settings.Save();
    }

    private async void ApplyOverlay()
    {
        if (_demo) return;
        SaveOverlay();
        var selected = Selected();
        try
        {
            await _session.SetOverlayAsync(selected.Count == 0 ? null : new TryxSession.OverlayPlan(selected, _settings.OverlayColor, _metrics.Read));
            Say(selected.Count == 0 ? Lang.T("Infos retirées de l'écran", "Info removed from the display") : Lang.T("Infos envoyées à l'écran", "Info sent to the display"));
        }
        catch (Exception ex)
        {
            _log.Warn($"Overlay failed: {ex.Message}");
            Say(Lang.T($"Les infos n'ont pas pu être envoyées : {ex.Message}", $"The info could not be sent: {ex.Message}"), error: true);
        }
    }

    private void BuildSwatches()
    {
        Swatches.Children.Clear();
        foreach (uint color in TextColors)
        {
            bool chosen = color == _settings.OverlayColor;
            var swatch = new RadioButton
            {
                GroupName = "color", IsChecked = chosen, Cursor = Cursors.Hand, Margin = new Thickness(8, 0, 0, 0),
                ToolTip = Lang.T("Couleur du texte", "Text colour"), FocusVisualStyle = (Style)Resources["Focus"],
                Template = SwatchTemplate(color, chosen),
            };
            swatch.Click += (_, _) =>
            {
                _settings.OverlayColor = color;
                _settings.Save();
                BuildSwatches();
                DrawOverlay();
                if (Selected().Count > 0) { _overlayDelay.Stop(); _overlayDelay.Start(); }
            };
            Swatches.Children.Add(swatch);
        }
    }

    private ControlTemplate SwatchTemplate(uint color, bool chosen)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(WidthProperty, 26.0);
        border.SetValue(HeightProperty, 26.0);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(chosen ? 2 : 1));
        border.SetValue(Border.BorderBrushProperty, Resources[chosen ? "Text" : "Muted"]);
        border.SetValue(Border.PaddingProperty, new Thickness(chosen ? 2 : 0));
        var dot = new FrameworkElementFactory(typeof(Ellipse));
        dot.SetValue(Shape.FillProperty, new SolidColorBrush(ToColor(color)));
        border.AppendChild(dot);
        return new ControlTemplate(typeof(RadioButton)) { VisualTree = border };
    }

    private async void Run(string done, Func<TryxDevice, UserConfiguration> action)
    {
        if (_demo) return;
        _busy = true;
        Say(Lang.T("Envoi à l'écran…", "Sending to the display…"));
        UpdatePreview();
        try
        {
            ShowConfig(await _session.RunAsync(action));
            Say(done);
            PopCross(0.55);
        }
        catch (Exception ex)
        {
            _log.Warn($"\"{done}\" failed: {ex.Message}");
            if (_config is not null) ShowConfig(_config);
            Say(Lang.T($"Le réglage n'a pas été appliqué : {ex.Message}", $"The setting was not applied: {ex.Message}"), error: true);
        }
        finally
        {
            _busy = false;
            UpdatePreview();
        }
    }

    private void Say(string text, bool error = false)
    {
        Message.Foreground = (Brush)Resources[error ? "Alert" : "Muted"];
        Message.Text = text;
        if (Moves) Message.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    private static Color ToColor(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private readonly List<(TextBlock text, OverlayMetric metric)> _values = [];

    /// <summary>Live reading beside each choice, once per second while the window is shown.</summary>
    private void ReadValues()
    {
        foreach (var (text, metric) in _values)
        {
            var (value, unit) = _metrics.Read(metric);
            string shown = metric.DateTime ? unit : $"{value} {unit}";
            if (text.Text == shown) continue;
            text.Text = shown;
            bool hot = metric.Key == "gpu_temp" && int.TryParse(value, out int degrees) && degrees >= 80;
            text.Foreground = (Brush)Resources[hot ? "Alert" : "Text"];
        }
    }

    private DockPanel Row(OverlayMetric m)
    {
        string glyph = m.Key switch { "cpu_usage" => "\uEEA1", "gpu_usage" => "\uE7F4", "gpu_temp" => "\uE9CA", "mem_usage" => "\uEEA0", "clock" => "\uE121", _ => "\uE9D9" };
        var value = new TextBlock { FontFamily = (FontFamily)Resources["Dial"], FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(value, Dock.Right);
        _values.Add((value, m));
        return new DockPanel
        {
            Children =
            {
                value,
                new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, Width = 28, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Resources["Muted"] },
                new TextBlock { Text = Describe(m), VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }

    private static string Describe(OverlayMetric m) => m.Key switch
    {
        "cpu_usage" => Lang.T("Processeur", "Processor"),
        "gpu_usage" => Lang.T("Carte graphique", "Graphics card"),
        "gpu_temp" => Lang.T("Température GPU", "GPU temperature"),
        "mem_usage" => Lang.T("Mémoire", "Memory"),
        "clock" => Lang.T("Date et heure", "Date and time"),
        _ => m.Title,
    };

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true; // stays in the tray: the display shows the media only while it is driven
            Hide();
        }
        else PlayClip(null);
        base.OnClosing(e);
    }

    // ---- Design check: renders the window with a saved configuration, without any device access --------

    internal void RenderDemo(string configPath, string pngPath, string? newFile = null)
    {
        _demo = newFile != "offline";
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher));
        var config = UserConfiguration.Parser.ParseJson(File.ReadAllText(configPath));
        bool ownFile = File.Exists(newFile); // screenshots for the README: no personal media in the strip
        LoadDevice(config, [.. ownFile ? Array.Empty<string>() : ["2026-12-02_20-48-11-697.png.h264_2240x1080", "2026-12-02_20-57-02-761.gif.h264_1120x1080",
            "2026-12-04_17-22-10-304.gif.h264_2240x1080"], "default_01.mp4.h264_2240x1080", "default_02.mp4.h264_2240x1080",
            "default_03.mp4.h264_2240x1080", "screensaver.mp4.h264_2240x1080"]);
        foreach (var (box, metric) in _choices) box.IsChecked = metric.Key is "cpu_usage" or "gpu_temp" or "clock";
        RefreshState();
        Say(Lang.T("Luminosité réglée à 55 %", "Brightness set to 55%"));
        if (newFile == "sending")
        {
            _busy = IsSending = true;
            UpdatePreview();
            PreviewState.Text = Lang.T("Envoi… 62 %", "Sending… 62%");
            ShowProgress(0.62);
        }
        else if (newFile is not null and not "offline" and not "clip" and not "menu")
        {
            var preview = PreviewNewAsync(newFile);
            while (!preview.IsCompleted) { Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); Thread.Sleep(10); }
        }
        Pump(newFile == "clip" ? 16000 : 1500);
        UpdateLayout();
        FrameworkElement shown = Root;
        if (newFile == "menu")
        {
            var panel = new TrayPanel(this, () => { }, () => { }) ;
            panel.Popup();
            Pump(600);
            var area = SystemParameters.WorkArea;
            _log.Info($"Panel visible={panel.IsVisible} opacity={panel.Opacity} at {panel.Left:0},{panel.Top:0} size {panel.ActualWidth:0}x{panel.ActualHeight:0}, primary work area {area}");
            shown = (FrameworkElement)panel.Content;
        }
        var bitmap = new RenderTargetBitmap((int)((shown.ActualWidth + shown.Margin.Left * 2) * 1.5), (int)((shown.ActualHeight + shown.Margin.Top * 2) * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(shown);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(pngPath);
        encoder.Save(file);
    }
}
