using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TryxControl.App;

/// <summary>Movement: the cube as status light, preview cross-fades and the looping clip. Honours Windows' "animation effects" setting.</summary>
public partial class MainWindow
{
    private static bool Moves => SystemParameters.ClientAreaAnimation;
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };
    private bool _lidOpen, _crossLit;
    private string? _clipFor;
    private CancellationTokenSource? _clipCancel;

    public void StopClip() => _clipCancel?.Cancel();

    private static void Animate(IAnimatable target, DependencyProperty property, double to, int ms, IEasingFunction? ease = null) =>
        target.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(Moves ? ms : 0)) { EasingFunction = ease ?? Ease });

    /// <summary>Cross red when connected; lid open and floating while the application is working.</summary>
    private void UpdateCube(bool connected, bool working)
    {
        if (connected != _crossLit)
        {
            _crossLit = connected;
            CrossFill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(
                connected ? Color.FromRgb(0xD7, 0x11, 0x34) : Color.FromRgb(0x5A, 0x5C, 0x62), TimeSpan.FromMilliseconds(Moves ? 350 : 0)));
            if (connected) PopCross(0.2);
        }
        if (working == _lidOpen) return;
        _lidOpen = working;
        if (working && Moves)
        {
            LidMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-18, -62, TimeSpan.FromMilliseconds(620))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        }
        else Animate(LidMove, TranslateTransform.YProperty, working ? -40 : 0, 320, new BounceEase { Bounces = 1, Bounciness = 4, EasingMode = EasingMode.EaseOut });
    }

    /// <summary>The cross springs back to size: something was just applied on the display.</summary>
    private void PopCross(double from)
    {
        if (!Moves) return;
        foreach (var p in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            CrossScale.BeginAnimation(p, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(620)) { EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 5 } });
    }

    private void ShowProgress(double? part)
    {
        Animate(Progress, OpacityProperty, part is null ? 0 : 1, 200);
        if (part is { } p) Animate(ProgressScale, ScaleTransform.ScaleXProperty, p, 220);
        else if (Progress.Opacity == 0) Animate(ProgressScale, ScaleTransform.ScaleXProperty, 0, 0);
    }

    private void SetPicture(ImageSource? picture)
    {
        if (ReferenceEquals(PreviewImage.Source, picture)) return;
        PreviewOld.Source = PreviewImage.Source;
        PreviewImage.Source = picture;
        if (Moves && PreviewOld.Source is not null) PreviewOld.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(280)));
    }

    // ---- Light of the display ----------------------------------------------------------------

    private BitmapSource? _glowOf;

    /// <summary>Colours the light around the preview from the picture's average; computed once per picture.</summary>
    private void UpdateGlow(BitmapSource? picture, double strength)
    {
        Animate(Glow, OpacityProperty, picture is null ? 0 : strength * 0.55, 450);
        if (picture is null || ReferenceEquals(picture, _glowOf)) return;
        _glowOf = picture;
        var color = AverageColor(picture);
        foreach (var (stop, alpha) in new[] { (Glow0, 255), (Glow1, 85), (Glow2, 0) })
            stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb((byte)alpha, color.R, color.G, color.B), TimeSpan.FromMilliseconds(Moves ? 500 : 0)));
    }

    private static Color AverageColor(BitmapSource picture)
    {
        var small = new FormatConvertedBitmap(new TransformedBitmap(picture, new ScaleTransform(24.0 / picture.PixelWidth, 12.0 / picture.PixelHeight)), PixelFormats.Bgr32, null, 0);
        var pixels = new byte[small.PixelWidth * small.PixelHeight * 4];
        small.CopyPixels(pixels, small.PixelWidth * 4, 0);
        double r = 0, g = 0, b = 0, weight = 0.001;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            // Vivid pixels count more, so the light keeps a hue instead of turning grey.
            int max = Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])), min = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
            double w = 1 + (max - min) / 16.0;
            (b, g, r, weight) = (b + pixels[i] * w, g + pixels[i + 1] * w, r + pixels[i + 2] * w, weight + w);
        }
        return Color.FromRgb((byte)(r / weight), (byte)(g / weight), (byte)(b / weight));
    }

    // ---- Looping clip in the preview ---------------------------------------------------------

    private string? _pausedClip;

    /// <summary>Another window has the focus: stop decoding and keep the last frame, so a game or a film gets everything.</summary>
    private void PauseClip()
    {
        if (_demo || _clipFor is null) return;
        _pausedClip = PreviewClip.Source is null ? null : _clipFor;
        _clipFor = null;
        _clipCancel?.Cancel();
    }

    /// <summary>Plays the media in the preview when it moves and its file is known on this PC; the still picture stays otherwise.</summary>
    private async void PlayClip(string? deviceName)
    {
        if (!IsVisible || WindowState == WindowState.Minimized || !Moves) deviceName = null;
        else if (!IsActive && !_demo)
        {
            if (deviceName == _pausedClip) return;
            deviceName = null; // starts when the window gets the focus
        }
        if (deviceName == _clipFor && _pausedClip is null) return;
        bool resuming = deviceName is not null && deviceName == _pausedClip;
        _pausedClip = null;
        _clipFor = deviceName;
        _clipCancel?.Cancel();
        if (!resuming)
        {
            PreviewClip.BeginAnimation(OpacityProperty, null);
            PreviewClip.Opacity = 0;
            PreviewClip.Source = null;
        }
        if (deviceName is null) return;
        var cancel = _clipCancel = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, cancel.Token); // skip media the user only passes over
            string? clip = await MediaTile.ClipAsync(deviceName, cancel.Token);
            if (clip is null || cancel.IsCancellationRequested) return;
            var surface = new WriteableBitmap(MediaConverter.ClipWidth, MediaConverter.ClipHeight, 96, 96, PixelFormats.Bgr32, null);
            bool first = true;
            await MediaConverter.PlayAsync(clip, frame => Dispatcher.InvokeAsync(() =>
            {
                if (cancel.IsCancellationRequested) return;
                surface.WritePixels(new Int32Rect(0, 0, surface.PixelWidth, surface.PixelHeight), frame, surface.PixelWidth * 4, 0);
                if (!first) return;
                first = false;
                PreviewClip.Source = surface;
                Animate(PreviewClip, OpacityProperty, 1, 250);
            }).Task, cancel.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _log.Warn($"Preview clip unavailable: {ex.Message} {ex.InnerException?.Message}");
        }
    }

    // ---- Smooth wheel on the media strip -----------------------------------------------------

    private static readonly DependencyProperty StripOffsetProperty = DependencyProperty.Register("StripOffset", typeof(double), typeof(MainWindow),
        new PropertyMetadata(0.0, (o, e) => FindScroll(((MainWindow)o).Media)?.ScrollToHorizontalOffset((double)e.NewValue)));
    private double _stripTarget;
    private DateTime _stripUntil;

    private void ScrollStrip(ScrollViewer scroll, double by)
    {
        double start = DateTime.UtcNow < _stripUntil ? _stripTarget : scroll.HorizontalOffset;
        _stripTarget = Math.Clamp(start + by, 0, scroll.ScrollableWidth);
        _stripUntil = DateTime.UtcNow.AddMilliseconds(260);
        BeginAnimation(StripOffsetProperty, new DoubleAnimation(scroll.HorizontalOffset, _stripTarget, TimeSpan.FromMilliseconds(Moves ? 260 : 0)) { EasingFunction = Ease });
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnHide(object sender, RoutedEventArgs e) => Close();

    /// <summary>Lets animations and media advance while rendering a design check.</summary>
    private void Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until) { Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); Thread.Sleep(10); }
    }
}
