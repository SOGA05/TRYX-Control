using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using TryxControl.Core;
using TryxControl.Core.Device;

namespace TryxControl.App;

/// <summary>Converts a picture, GIF or video to the raw H.264 2240x1080 stream the display plays, with a local ffmpeg.</summary>
internal static class MediaConverter
{
    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".bmp", ".webp"];
    private static readonly string[] Videos = [".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v"];
    private const int StillSeconds = 60;

    public static string DialogFilter =>
        $"{Lang.T("Images, GIF et vidéos", "Pictures, GIFs and videos")}|{string.Join(";", Pictures.Append(".gif").Concat(Videos).Select(e => "*" + e))}";

    public static bool Supports(string path) => Extension(path) is not null;

    /// <summary>Extension used in the stored name, as KANALI does: png for pictures, gif, or mp4 for videos.</summary>
    public static string? Extension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gif" => "gif",
        var e when Pictures.Contains(e) => "png",
        var e when Videos.Contains(e) => "mp4",
        _ => null,
    };

    private static string FfmpegPath()
    {
        string own = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        string kanali = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KANALI", "resources", "Connect", "ffmpeg", "ffmpeg.exe");
        return File.Exists(own) ? own : File.Exists(kanali) ? kanali
            : throw new FileNotFoundException(Lang.T("Le convertisseur vidéo (dossier « ffmpeg ») est absent à côté de l'application.", "ffmpeg is missing: put ffmpeg.exe in a folder named \"ffmpeg\" next to TryxControl.exe."));
    }

    private static string Filter(string path, bool fill)
    {
        // Transparent areas become black, as on the screen; anamorphic videos get square pixels.
        string alpha = Extension(path) is "png" or "gif" ? "format=gbrap,premultiply=inplace=1," : "";
        string square = "scale='if(lte(sar,0),iw,max(1,round(iw*sar)))':ih,setsar=1,";
        string fit = fill
            ? "scale=2240:1080:force_original_aspect_ratio=increase:force_divisible_by=2,crop=2240:1080"
            : "scale=2240:1080:force_original_aspect_ratio=decrease:force_divisible_by=2,pad=2240:1080:(ow-iw)/2:(oh-ih)/2:black";
        return $"{alpha}{square}{fit},scale=out_range=tv,setsar=1,format=yuv420p";
    }

    private static List<string> Input(string path) => Extension(path) == "png"
        ? ["-f", "image2", "-pattern_type", "none", "-framerate", "30", "-i", path]
        : ["-i", path];

    /// <summary>One frame, framed exactly as it will be on the display.</summary>
    public static Task PreviewAsync(string source, bool fill, string jpeg, CancellationToken cancel) =>
        RunAsync([.. Input(source), "-map", "0:v:0", "-vf", Filter(source, fill) + ",scale=1120:540", "-frames:v", "1", "-q:v", "2", "-update", "1", jpeg], null, cancel);

    public static async Task ConvertAsync(string source, bool fill, string output, Action<int>? seconds, CancellationToken cancel)
    {
        string filter = Filter(source, fill);
        List<string> args;
        if (Extension(source) == "png" || IsSingleFrameGif(source))
        {
            // The display plays streams only: a still picture is one minute of the same frame.
            int frames = StillSeconds * 30;
            args = [.. Input(source), "-map", "0:v:0", "-vf", $"{filter},loop=loop={frames - 1}:size=1:start=0,setpts=N/30/TB", "-r", "30", "-frames:v", $"{frames}"];
        }
        else
        {
            args = [.. Input(source), "-map", "0:v:0", "-vf", filter + ",fps=30"];
        }
        args.AddRange(["-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-f", "h264", "-fs", $"{TryxDevice.MaxMediaSize}", output]);
        await RunAsync(args, seconds, cancel);
        long size = new FileInfo(output).Length;
        if (size == 0) throw new InvalidDataException(Lang.T("La conversion n'a rien produit.", "The conversion produced nothing."));
        // ffmpeg stops close to the -fs limit: never send a silently shortened video.
        if (size > TryxDevice.MaxMediaSize - 4 * 1024 * 1024) throw new InvalidDataException(Lang.T("Cette vidéo est trop longue pour l'écran (200 Mo au maximum une fois convertie).", "This video is too long for the display (200 MB at most once converted)."));
    }

    /// <summary>First 15 s, small, for the preview in the window.</summary>
    public static Task ClipAsync(string source, string mp4, CancellationToken cancel) =>
        RunAsync([.. source.EndsWith(".h264", StringComparison.OrdinalIgnoreCase) ? new[] { "-f", "h264", "-framerate", "30" } : [], "-i", source, "-map", "0:v:0", "-t", "15",
            "-vf", "fps=20,scale=896:432:force_original_aspect_ratio=increase:force_divisible_by=2,crop=896:432,setsar=1,scale=out_range=tv,format=yuv420p",
            "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-movflags", "+faststart", "-f", "mp4", mp4], null, cancel);

    public const int ClipWidth = 896, ClipHeight = 432;

    /// <summary>Loops a preview clip in real time until cancelled. ffmpeg decodes it: Windows Media Player may be absent from the PC.</summary>
    public static async Task PlayAsync(string clip, Func<byte[], Task> show, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(FfmpegPath()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-nostdin", "-loglevel", "quiet", "-threads", "1", "-re", "-stream_loop", "-1", "-i", clip, "-an", "-f", "rawvideo", "-pix_fmt", "bgr0", "pipe:1" }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        using var stop = cancel.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } });
        var frame = new byte[ClipWidth * ClipHeight * 4];
        try
        {
            while (await process.StandardOutput.BaseStream.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false, cancel) == frame.Length) await show(frame);
        }
        finally
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
        }
    }

    private static bool IsSingleFrameGif(string path)
    {
        if (Extension(path) != "gif") return false;
        using var stream = File.OpenRead(path);
        return new GifBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames.Count == 1;
    }

    private static async Task RunAsync(IEnumerable<string> args, Action<int>? seconds, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(FfmpegPath()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-progress", "pipe:1" }.Concat(args)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancel) is { } line)
            {
                if (seconds is not null && line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line[12..], out long us)) seconds((int)(us / 1_000_000));
            }
            await process.WaitForExitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(Lang.T("Ce fichier est illisible ou son format n'est pas pris en charge.", "This file cannot be read or its format is not supported."), new IOException((await errors).Trim()));
        }
    }
}
