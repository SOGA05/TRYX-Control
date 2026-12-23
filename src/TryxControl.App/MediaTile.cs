using TryxControl.Core;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TryxControl.App;

/// <summary>One media stored on the display, with a readable title and, when found on this PC, a picture.</summary>
public sealed partial class MediaTile : System.ComponentModel.INotifyPropertyChanged
{
    public required string DeviceName { get; init; }
    public required string Title { get; init; }
    public ImageSource? Picture { get; init; }
    /// <summary>Tile background: the picture, or a transparent one that lets the drawn cross show.</summary>
    public ImageSource Backdrop => Picture ?? Clear;
    private static readonly ImageSource Clear = MakeClear();
    private static DrawingImage MakeClear() { var i = new DrawingImage(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new(0, 0, 1, 1)))); i.Freeze(); return i; }

    private bool _onScreen;
    public bool OnScreen
    {
        get => _onScreen;
        set { if (_onScreen == value) return; _onScreen = value; PropertyChanged?.Invoke(this, new(nameof(OnScreen))); }
    }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d)-\d+\.(\w+)")]
    private static partial Regex UserName();
    [GeneratedRegex(@"^default_(\d+)\.")]
    private static partial Regex PresetName();

    public static MediaTile Create(string deviceName) =>
        new() { DeviceName = deviceName, Title = Describe(deviceName), Picture = LoadPicture(deviceName) };

    private static string ThumbPath(string deviceName)
    {
        int cut = deviceName.IndexOf(".h264", StringComparison.OrdinalIgnoreCase);
        return Path.Combine(Program.DataDir, "thumbs", Path.GetFileName(cut > 0 ? deviceName[..cut] : deviceName) + ".jpg");
    }

    /// <summary>Keeps the picture and the original file name of a media sent from this application.</summary>
    public static void Remember(string deviceName, string title, string jpeg)
    {
        string thumb = ThumbPath(deviceName);
        Directory.CreateDirectory(Path.GetDirectoryName(thumb)!);
        File.Copy(jpeg, thumb, overwrite: true);
        File.WriteAllText(thumb + ".txt", title);
    }

    /// <summary>Small looping video for the preview, made once from KANALI's original; null when nothing moves or no source is left.</summary>
    public static async Task<string?> ClipAsync(string deviceName, CancellationToken cancel)
    {
        string clip = Path.ChangeExtension(ThumbPath(deviceName), ".mp4");
        if (File.Exists(clip)) return clip;
        string original = Path.GetFileNameWithoutExtension(clip);
        string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KANALI", "media", original);
        if (!original.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && !original.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) return null;
        await MakeClipAsync(deviceName, source, cancel);
        return clip;
    }

    public static async Task MakeClipAsync(string deviceName, string source, CancellationToken cancel)
    {
        string clip = Path.ChangeExtension(ThumbPath(deviceName), ".mp4");
        if (clip.EndsWith(".png.mp4", StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(clip)!);
        string part = Path.Combine(Path.GetDirectoryName(clip)!, $"{Guid.NewGuid():N}.part");
        try
        {
            await MediaConverter.ClipAsync(source, part, cancel);
            File.Move(part, clip, overwrite: true);
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    private static string Describe(string name)
    {
        try
        {
            string title = ThumbPath(name) + ".txt";
            if (File.Exists(title) && File.ReadAllText(title).Trim() is { Length: > 0 } known) return known;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (UserName().Match(name) is { Success: true } user &&
            DateTime.TryParseExact(user.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            string kind = user.Groups[2].Value.ToLowerInvariant() switch
            {
                "gif" => "GIF",
                "png" or "jpg" or "jpeg" or "webp" or "bmp" => "Image",
                _ => Lang.T("Vidéo", "Video"),
            };
            return $"{kind}{Lang.T(" du ", ", ")}{at.ToString("d MMMM", Lang.Culture)}";
        }
        if (PresetName().Match(name) is { Success: true } preset) return $"TRYX {int.Parse(preset.Groups[1].Value)}";
        if (name.StartsWith("screensaver.", StringComparison.Ordinal)) return Lang.T("Veille TRYX", "TRYX standby");
        if (name.StartsWith("start.", StringComparison.Ordinal)) return Lang.T("Démarrage TRYX", "TRYX start-up");
        return name;
    }

    /// <summary>First frame of the original file kept by KANALI on this PC, cached small so it survives KANALI's removal.</summary>
    private static BitmapSource? LoadPicture(string deviceName)
    {
        try
        {
            string cache = ThumbPath(deviceName);
            string original = Path.GetFileNameWithoutExtension(cache);
            if (File.Exists(cache)) return Decode(cache, 0);

            string source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KANALI", "media", original);
            if (!File.Exists(source)) return null;
            var picture = Decode(source, 900);
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(picture));
            using var file = File.Create(cache);
            encoder.Save(file);
            return picture;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        {
            return null;
        }
    }

    internal static BitmapImage Decode(string path, int width)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (width > 0) image.DecodePixelWidth = width;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
