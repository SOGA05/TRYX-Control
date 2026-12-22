using System.IO;
using System.Text.Json;

namespace TryxControl.App;

/// <summary>User choices kept between runs (overlay), in %LOCALAPPDATA%\TryxControl\settings.json.</summary>
internal sealed class AppSettings
{
    public bool OverlayEnabled { get; set; }
    public List<string> OverlayMetrics { get; set; } = ["cpu_usage", "gpu_usage", "gpu_temp"];
    public uint OverlayColor { get; set; } = 0x00FFFFFF;

    private static string FilePath => Path.Combine(Program.DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Program.DataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
