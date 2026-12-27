using System.IO;
using System.Text;

namespace MaiTape.Core.System;

public static class CrashLogger
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object WriteLock = new();

    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Mai-Tape",
        "logs");

    private static readonly string LogFilePath = Path.Combine(LogDirectory, "error.log");

    public static void Log(string context, Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        LogMessage(context, exception.ToString());
    }

    public static void LogMessage(string context, string message)
    {
        try
        {
            lock (WriteLock)
            {
                Directory.CreateDirectory(LogDirectory);

                if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > MaxLogBytes)
                {
                    string backupPath = Path.Combine(LogDirectory, "error.old.log");
                    try
                    {
                        File.Move(LogFilePath, backupPath, overwrite: true);
                    }
                    catch
                    {
                        File.WriteAllText(LogFilePath, string.Empty, global::System.Text.Encoding.UTF8);
                    }
                }

                string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{context}] {message}{Environment.NewLine}{Environment.NewLine}";
                File.AppendAllText(LogFilePath, entry, global::System.Text.Encoding.UTF8);
            }
        }
        catch
        {
            // El registro de errores nunca debe provocar una excepción secundaria.
        }
    }
}
