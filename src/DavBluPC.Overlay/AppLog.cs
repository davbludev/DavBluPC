using System.Globalization;
using System.IO;

namespace DavBluPC.Overlay;

/// <summary>Appends problems of the application itself to a log file. Thread-safe, and never throws.</summary>
internal static class AppLog
{
    private static readonly Lock Gate = new();

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DavBluPC", "logs", "davblupc.log");

    public static void Warning(string message, Exception? exception = null) => Write("WARN", message, exception);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        var entry = $"{timestamp} [{level}] {message}{Environment.NewLine}";
        if (exception is not null)
        {
            entry += exception + Environment.NewLine;
        }

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // There is nowhere left to report this.
        }
    }
}
