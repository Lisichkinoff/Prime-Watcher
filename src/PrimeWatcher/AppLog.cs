using System;
using System.Diagnostics;
using System.IO;

namespace PrimeWatcher;

internal static class AppLog
{
    private static readonly object Gate = new();

    public static void Write(string operation, Exception exception)
    {
        string entry = $"[{DateTimeOffset.Now:O}] {operation}{Environment.NewLine}{exception}{Environment.NewLine}";
        Trace.WriteLine(entry);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.DirectoryPath);
                string path = Path.Combine(AppSettings.DirectoryPath, "errors.log");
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
