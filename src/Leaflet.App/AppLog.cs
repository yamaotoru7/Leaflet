using System.IO;
using System.Text;

namespace Leaflet.App;

/// <summary>
/// leaflet.log next to the settings: when the app started and ended and why, and the exceptions nobody caught,
/// so that an app that is gone can be explained afterwards. Writing it never throws.
/// </summary>
internal static class AppLog
{
    private const long MaxLength = 1024 * 1024;
    private const string EndMark = "終了しました";
    private static readonly object Gate = new();

    /// <summary>%LOCALAPPDATA%\Leaflet\settings.json, or where the LEAFLET_SETTINGS environment variable points.</summary>
    public static readonly string SettingsPath =
        Environment.GetEnvironmentVariable("LEAFLET_SETTINGS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Leaflet", "settings.json");

    public static readonly string LogPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(SettingsPath))!, "leaflet.log");

    /// <summary>Notes the start, and that the last run ended without saying so (killed, or a crash that left no word).</summary>
    public static void Started()
    {
        // With another Leaflet running, the last line may be its own start: nothing can be said of the last run.
        var last = OthersRunning() ? null : LastLine();
        if (last is not null && !last.Contains(EndMark, StringComparison.Ordinal))
        {
            Write("前回は終了の記録がないまま終わっています（強制終了か、記録の前に落ちた）");
        }
        var version = typeof(AppLog).Assembly.GetName().Version;
        Write($"起動しました（版 {version}、{Environment.ProcessPath}）");
    }

    public static void Ended() => Write(EndMark);

    public static void Error(string where, Exception error) => Write($"{where}: {error}");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var file = new FileInfo(LogPath);
                if (file.Exists && file.Length > MaxLength) File.Move(LogPath, LogPath + ".old", overwrite: true);
                File.AppendAllText(LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (Exception)
        {
            // The log is a help, never a reason to fail.
        }
    }

    private static bool OthersRunning()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var all = System.Diagnostics.Process.GetProcessesByName(self.ProcessName);
            var others = all.Any(p => p.Id != self.Id);
            foreach (var p in all) p.Dispose();
            return others;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? LastLine()
    {
        try
        {
            if (!File.Exists(LogPath)) return null;
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(Math.Max(0, stream.Length - 64 * 1024), SeekOrigin.Begin);
            var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
            // Only the lines that start a record (a stack trace runs over several lines).
            return text.Split('\n').Select(l => l.TrimEnd('\r')).LastOrDefault(l => l.Length > 24 && l[4] == '-' && l[10] == ' ');
        }
        catch (Exception)
        {
            return null;
        }
    }
}
