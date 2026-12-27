using System;
using System.Diagnostics;
using System.IO;

namespace PrimeWatcher;

internal static class AppLog
{
    private static readonly object Gate = new();

    internal static string LogDirectory { get; set; } = AppSettings.DirectoryPath;

    public static void Write(string operation, Exception? exception = null)
    {
        string entry = $"[{DateTimeOffset.Now:O}] {typeof(AppLog).Assembly.GetName().Version?.ToString(3)} {operation}{Environment.NewLine}";
        if (exception is not null)
            entry += exception + Environment.NewLine;
        Trace.WriteLine(entry);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                string path = Path.Combine(LogDirectory, "errors.log");
                if (new FileInfo(path) is { Exists: true, Length: >= 256 * 1024 })
                    File.Move(path, path + ".previous", overwrite: true);
                File.AppendAllText(path, entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
        }
    }
}
