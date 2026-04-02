using System.IO;

namespace InstantTranslateWin.App.Services;

public static class AppDiagnostics
{
    private static readonly object SyncRoot = new();

    public static string LogDirectoryPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstantTranslateWin"
        );

    public static string RuntimeErrorLogPath => Path.Combine(LogDirectoryPath, "runtime-errors.log");

    public static string DiagnosticLogPath => Path.Combine(LogDirectoryPath, "diagnostic.log");

    public static void LogInfo(string source, string message)
    {
        WriteLine(DiagnosticLogPath, source, message);
    }

    public static void LogException(string source, Exception exception)
    {
        WriteLine(RuntimeErrorLogPath, source, exception.ToString());
    }

    public static void LogHandledException(string source, Exception exception)
    {
        WriteLine(DiagnosticLogPath, source, exception.ToString());
    }

    private static void WriteLine(string path, string source, string message)
    {
        try
        {
            Directory.CreateDirectory(LogDirectoryPath);
            var line =
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {source}{Environment.NewLine}{message}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}";

            lock (SyncRoot)
            {
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // Never throw from logging path.
        }
    }
}
