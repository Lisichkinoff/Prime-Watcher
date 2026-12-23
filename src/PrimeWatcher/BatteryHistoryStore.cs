using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PrimeWatcher;

internal sealed class BatteryHistoryStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { IgnoreReadOnlyProperties = true };
    private string? lastSaved;
    private bool writeFailed;

    public DeviceState[] Load()
    {
        try
        {
            if (!File.Exists(path))
                return [];

            string json = File.ReadAllText(path);
            var saved = JsonSerializer.Deserialize<Entry[]>(json, JsonOptions) ?? [];
            lastSaved = json;
            return saved.Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Id)
                    && !string.IsNullOrWhiteSpace(entry.Name) && entry.Transport is not null
                    && Enum.IsDefined(entry.Kind)
                    && entry.Readings is { Length: > 0 } && entry.Readings.All(reading =>
                        reading is not null && reading.Label is not null
                        && (!reading.IsTenPercentRange || reading.Percent % 10 == 5)
                        && ((reading.Percent is >= 0 and <= 100 && reading.Level is null)
                            || (reading.Percent is null && reading.Level is BatteryLevel level && Enum.IsDefined(level)))))
                .Select(entry => new DeviceState(new DeviceSample(entry.Id, entry.Name, entry.Kind,
                    entry.Transport, [], entry.Wireless), false,
                    entry.Readings.Select(reading => reading with { Charging = ChargingState.Unknown }).ToArray(), entry.ObservedAt))
                .Where(state => state.Device.HasStableIdentity && state.Device.Kind != DeviceKind.Other)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write("Чтение последних показаний", ex);
            return [];
        }
    }

    public void Save(IReadOnlyList<DeviceState> states)
    {
        var entries = states.Where(state => state.Device.HasStableIdentity && state.Device.Kind != DeviceKind.Other
                && state.ObservedAt.HasValue)
            .OrderBy(state => state.Device.Id, StringComparer.OrdinalIgnoreCase)
            .Select(state => new Entry(state.Device.Id, state.Device.Name, state.Device.Kind, state.Device.Transport,
                state.Device.Wireless, state.LastReadings.Where(reading => reading.HasLevel).ToArray(), state.ObservedAt!.Value));
        string json = JsonSerializer.Serialize(entries, JsonOptions);
        if (json == lastSaved || (lastSaved is null && json == "[]"))
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
            lastSaved = json;
            writeFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!writeFailed)
                AppLog.Write("Сохранение последних показаний", ex);
            writeFailed = true;
        }
    }

    private sealed record Entry(string Id, string Name, DeviceKind Kind, string Transport, bool Wireless,
        BatteryReading[] Readings, DateTimeOffset ObservedAt);
}
