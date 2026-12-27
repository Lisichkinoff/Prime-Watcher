using System;
using System.IO;
using System.Text.Json;

namespace PrimeWatcher;

internal static class JsonStorage
{
    internal static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };

    // File.Exists also returns false for access errors. Only a genuinely missing file is empty.
    internal static T? Read<T>(string path) where T : class
    {
        try
        {
            using var input = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(input, Options) ?? throw new JsonException("Пустой документ JSON.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static T? Load<T>(string path, out bool damaged) where T : class
    {
        damaged = false;
        try { return Read<T>(path); }
        catch (JsonException ex)
        {
            // If either the backup or the archive is inaccessible, keep writes blocked.
            damaged = true;
            var backup = Read<T>(path + ".bak");
            File.Copy(path, $"{path}.{Guid.NewGuid():N}.corrupt");
            AppLog.Write($"Повреждён файл {Path.GetFileName(path)}", ex);
            return backup;
        }
    }

    public static void Write<T>(string path, T data, bool backup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        using (var output = File.Create(temporary))
            JsonSerializer.Serialize(output, data, Options);
        if (backup && File.Exists(path))
            File.Replace(temporary, path, path + ".bak");
        else
            File.Move(temporary, path, overwrite: true);
    }
}

// Keep new samples in a separate file until both inputs have been read successfully.
internal sealed class BatteryFiles<T>(string path)
{
    private readonly string pending = path + ".pending";
    private bool loaded, pendingLoaded, hasPending, damaged, reported;
    public bool Ready => loaded && pendingLoaded;
    public bool NeedsCommit => Ready && (hasPending || damaged);
    public bool WriteFailed { get; private set; }

    public void Read(Action<T[]> merge)
    {
        if (!pendingLoaded)
            pendingLoaded = TryRead(pending, entries => { hasPending = true; merge(entries); }, out _);
        if (!loaded)
            loaded = TryRead(path, merge, out damaged);
    }

    private bool TryRead(string file, Action<T[]> merge, out bool corrupt)
    {
        try
        {
            if (JsonStorage.Load<T[]>(file, out corrupt) is { } entries)
                merge(entries);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            corrupt = false;
            if (!reported)
                AppLog.Write($"Чтение {Path.GetFileName(file)}", ex);
            reported = true;
            return false;
        }
    }

    public bool Save(T[] entries)
    {
        if (!pendingLoaded)
        {
            WriteFailed = true;
            return false;
        }
        try
        {
            if (!loaded)
            {
                JsonStorage.Write(pending, entries, backup: false);
                hasPending = true;
            }
            else
            {
                JsonStorage.Write(path, entries, backup: !damaged);
                damaged = false;
                if (hasPending)
                    File.Delete(pending);
                hasPending = false;
            }
            WriteFailed = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!WriteFailed)
                AppLog.Write($"Сохранение {Path.GetFileName(path)}", ex);
            WriteFailed = true;
            return false;
        }
    }
}
