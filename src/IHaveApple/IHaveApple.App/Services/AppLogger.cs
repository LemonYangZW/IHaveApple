using System.Diagnostics;

namespace IHaveApple.Services;

/// <summary>
/// 线程安全、自动轮转（上限 1.5 MB）的本地诊断日志，绝不撑爆磁盘。
/// </summary>
public static class AppLogger
{
    private const long MaxLogBytes = 1536 * 1024;
    private static readonly object Gate = new();

    public static string LogDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IHaveApple");

    public static string LogPath => Path.Combine(LogDir, "app.log");

    public static void Info(string message) => Write("INF", message);
    public static void Warn(string message) => Write("WRN", message);
    public static void Error(string message) => Write("ERR", message);

    public static void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            Process.Start(new ProcessStartInfo { FileName = LogDir, UseShellExecute = true });
        }
        catch { }
    }

    private static void Write(string level, string message)
    {
        Debug.WriteLine($"[{level}] {message}");
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                {
                    var old = LogPath + ".old";
                    File.Move(LogPath, old, overwrite: true);
                }
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}
