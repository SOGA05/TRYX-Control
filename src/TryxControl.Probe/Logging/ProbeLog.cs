using System.Text;

namespace TryxControl.Probe.Logging;

/// <summary>Thread-safe log written line by line to the console and to a file.
/// Every line is flushed immediately so the trace survives a crash.</summary>
public sealed class ProbeLog : IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter? _file;
    private readonly bool _verboseConsole;

    public string? FilePath { get; }

    public ProbeLog(string? filePath, bool verboseConsole)
    {
        _verboseConsole = verboseConsole;
        if (filePath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            _file = new StreamWriter(filePath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            FilePath = filePath;
        }
    }

    public void Info(string message) => Write("INFO ", message, console: true);
    public void Warn(string message) => Write("WARN ", message, console: true);
    public void Error(string message) => Write("ERROR", message, console: true);
    public void Detail(string message) => Write("DEBUG", message, console: _verboseConsole);

    /// <summary>Above this size (media chunks), only the first bytes and a SHA-256 are kept.</summary>
    private const int MaxDumpedBytes = 128 * 1024;

    /// <summary>Logs raw bytes as a hex dump (always to the file).</summary>
    public void Hex(string label, ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        sb.Append(label).Append(" (").Append(data.Length).Append(" bytes)");
        bool large = data.Length > MaxDumpedBytes;
        if (large) sb.Append(", first 64 shown, SHA-256 ").Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
        sb.Append(Environment.NewLine).Append(HexDump.Format(large ? data[..64] : data, "        "));
        Write("HEX  ", sb.ToString(), console: _verboseConsole);
    }

    private void Write(string level, string message, bool console)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [T{Environment.CurrentManagedThreadId:D2}] {message}";
        lock (_gate)
        {
            _file?.WriteLine(line);
            if (console)
            {
                Console.WriteLine(line);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _file?.Dispose();
        }
    }
}

public static class HexDump
{
    public static string Compact(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    public static string Spaced(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 3);
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        return sb.ToString();
    }

    public static string Format(ReadOnlySpan<byte> data, string indent = "")
    {
        var sb = new StringBuilder();
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            int count = Math.Min(16, data.Length - offset);
            sb.Append(indent).Append(offset.ToString("X6")).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                sb.Append(i < count ? data[offset + i].ToString("X2") + " " : "   ");
                if (i == 7) sb.Append(' ');
            }
            sb.Append(" |");
            for (int i = 0; i < count; i++)
            {
                byte b = data[offset + i];
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }
            sb.Append('|');
            if (offset + 16 < data.Length) sb.Append(Environment.NewLine);
        }
        return sb.ToString();
    }
}
