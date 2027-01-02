using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace PrimeWatcher;

internal sealed class BluetoothBattery(string endpointId, Action onChanged, Action connectionChanged) : IDisposable
{
    private static readonly Guid BatteryService = BluetoothUuidHelper.FromShortId(0x180F);
    private static readonly Guid BatteryLevelCharacteristic = BluetoothUuidHelper.FromShortId(0x2A19);
    private static readonly Guid BatteryStatusCharacteristic = BluetoothUuidHelper.FromShortId(0x2BED);
    private readonly List<GattDeviceService> services = [];
    private readonly List<BatteryPart> parts = [];
    private BluetoothLEDevice? device;
    private DateTimeOffset nextDiscovery;
    private int reconnected;

    public async Task<IReadOnlyList<BatteryReading>> ReadAsync(CancellationToken cancellation, bool manual)
    {
        if (Interlocked.Exchange(ref reconnected, 0) != 0)
        {
            Dispose();
            nextDiscovery = DateTimeOffset.MinValue;
        }

        if (parts.Count == 0 && (manual || DateTimeOffset.UtcNow >= nextDiscovery))
        {
            nextDiscovery = DateTimeOffset.UtcNow.AddMinutes(1);
            try
            {
                await DiscoverAsync(cancellation);
            }
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                Dispose();
                nextDiscovery = DateTimeOffset.MinValue;
                throw;
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                Trace.WriteLine(ex);
            }
        }

        await Task.WhenAll(parts.SelectMany(part => new[] { part.PollAsync(cancellation, manual), part.PollStatusAsync(cancellation, manual) }));
        var readings = parts.Select(part => part.Reading).ToArray();
        if (readings.All(reading => !reading.HasLevel && reading.Charging == ChargingState.Unknown))
            return [];

        return readings;
    }

    internal static TimeSpan PollInterval(bool manual, bool subscribed) =>
        TimeSpan.FromSeconds(manual ? 3 : subscribed ? 120 : 12);

    private async Task DiscoverAsync(CancellationToken cancellation)
    {
        Dispose();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        CancellationToken token = deadline.Token;
        device = await BluetoothLEDevice.FromIdAsync(endpointId).AsTask(token);
        if (device is null || device.ConnectionStatus != BluetoothConnectionStatus.Connected)
            return;

        device.ConnectionStatusChanged += ConnectionChanged;
        var result = await device.GetGattServicesForUuidAsync(BatteryService, BluetoothCacheMode.Cached).AsTask(token);
        if (result.Status != GattCommunicationStatus.Success)
            return;

        services.AddRange(result.Services);
        var characteristics = new List<(GattCharacteristic Level, GattCharacteristic? Status)>();
        foreach (GattDeviceService service in services)
        {
            var found = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(token);
            if (found.Status != GattCommunicationStatus.Success)
                continue;
            var status = found.Characteristics.FirstOrDefault(item => item.Uuid == BatteryStatusCharacteristic
                && item.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read));
            characteristics.AddRange(found.Characteristics.Where(item => item.Uuid == BatteryLevelCharacteristic)
                .Select(level => (level, status)));
        }

        for (int index = 0; index < characteristics.Count; index++)
        {
            var (characteristic, status) = characteristics[index];
            parts.Add(new BatteryPart(characteristic,
                Label(characteristic, characteristics.Count, index + 1), status, onChanged));
        }
        await Task.WhenAll(parts.Select(part => part.SubscribeAsync(token)));
    }

    private void ConnectionChanged(BluetoothLEDevice sender, object args)
    {
        Interlocked.Exchange(ref reconnected, 1);
        connectionChanged();
    }

    private static string Label(GattCharacteristic characteristic, int count, int number)
    {
        string description = characteristic.UserDescription.Trim().ToLowerInvariant();
        if (description.Contains("case", StringComparison.Ordinal) || description.Contains("кейс", StringComparison.Ordinal))
            return "Кейс";
        if (description.Contains("left", StringComparison.Ordinal) || description.Contains("лев", StringComparison.Ordinal))
            return "Левый";
        if (description.Contains("right", StringComparison.Ordinal) || description.Contains("прав", StringComparison.Ordinal))
            return "Правый";

        var format = characteristic.PresentationFormats.FirstOrDefault(item => item.Namespace == 1);
        return format?.Description switch
        {
            0x010D => "Левый",
            0x010E => "Правый",
            0x0106 when count > 1 => "Основной",
            _ => count == 1 ? "" : $"Батарея {number}"
        };
    }

    public void Dispose()
    {
        foreach (BatteryPart part in parts)
            part.Dispose();
        parts.Clear();
        foreach (GattDeviceService service in services)
            service.Dispose();
        services.Clear();
        if (device is not null)
        {
            device.ConnectionStatusChanged -= ConnectionChanged;
            device.Dispose();
            device = null;
        }
    }

    internal static ChargingState DecodePowerState(byte state, int? percent)
    {
        if ((state & 1) == 0)
            return ChargingState.Unknown;
        int chargeState = (state >> 5) & 3;
        bool externalPower = ((state >> 1) & 3) == 1 || ((state >> 3) & 3) == 1;
        return chargeState == 1 ? ChargingState.Charging
            : chargeState == 3 && externalPower && percent == 100 ? ChargingState.Full
            : ChargingState.Unknown;
    }

    internal static int? DecodeStatusPercent(ReadOnlySpan<byte> status)
    {
        // BAS 1.1 Battery Level Status: flags, power state (2 bytes), optional identifier, optional level.
        if (status.Length < 4 || (status[0] & 2) == 0 || (status[1] & 1) == 0)
            return null;
        int index = (status[0] & 1) == 0 ? 3 : 5;
        return index < status.Length && status[index] <= 100 ? status[index] : null;
    }

    internal static BatteryReading LatestReading(string label, int? percent, DateTimeOffset? observedAt,
        int? statusPercent, DateTimeOffset? statusObservedAt, byte powerState)
    {
        bool useStatus = statusPercent.HasValue && (!percent.HasValue || statusObservedAt > observedAt);
        int? level = useStatus ? statusPercent : percent;
        return new BatteryReading(label, level, ObservedAt: useStatus ? statusObservedAt : observedAt,
            Charging: DecodePowerState(powerState, level));
    }

    private sealed class BatteryPart(GattCharacteristic characteristic, string label, GattCharacteristic? statusCharacteristic,
        Action onChanged) : IDisposable
    {
        private readonly object gate = new();
        private bool subscribed;
        private int? percent;
        private DateTimeOffset? observedAt;
        private int revision;
        private DateTimeOffset lastPoll;
        private DateTimeOffset lastStatusPoll;
        private byte powerState;
        private int? statusPercent;
        private ushort? batteryId;
        private DateTimeOffset? statusObservedAt;

        public BatteryReading Reading
        {
            get
            {
                lock (gate)
                    return LatestReading(label, percent, observedAt, statusPercent, statusObservedAt, powerState)
                        with { BatteryId = batteryId };
            }
        }

        public async Task SubscribeAsync(CancellationToken cancellation)
        {
            var properties = characteristic.CharacteristicProperties;
            var mode = properties.HasFlag(GattCharacteristicProperties.Notify)
                ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                : properties.HasFlag(GattCharacteristicProperties.Indicate)
                    ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
                    : GattClientCharacteristicConfigurationDescriptorValue.None;
            if (mode == GattClientCharacteristicConfigurationDescriptorValue.None)
                return;

            characteristic.ValueChanged += ValueChanged;
            try
            {
                subscribed = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(mode)
                    .AsTask(cancellation) == GattCommunicationStatus.Success;
            }
            finally
            {
                if (!subscribed)
                    characteristic.ValueChanged -= ValueChanged;
            }
        }

        public async Task PollAsync(CancellationToken cancellation, bool manual)
        {
            if (!characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read)
                || DateTimeOffset.UtcNow - lastPoll < PollInterval(manual, subscribed))
                return;

            lastPoll = DateTimeOffset.UtcNow;
            int previousRevision;
            lock (gate)
                previousRevision = revision;

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                var response = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(deadline.Token);
                lock (gate)
                {
                    if (revision == previousRevision)
                    {
                        percent = response.Status == GattCommunicationStatus.Success ? Decode(response.Value) : null;
                        observedAt = percent.HasValue ? DateTimeOffset.Now : null;
                    }
                }
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                Trace.WriteLine(ex);
                lock (gate)
                {
                    if (revision == previousRevision)
                        percent = null;
                }
            }
        }

        public async Task PollStatusAsync(CancellationToken cancellation, bool manual)
        {
            if (statusCharacteristic is null || DateTimeOffset.UtcNow - lastStatusPoll < PollInterval(manual, false))
                return;

            lastStatusPoll = DateTimeOffset.UtcNow;
            byte state = 0;
            int? level = null;
            ushort? id = null;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                var response = await statusCharacteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(deadline.Token);
                if (response.Status == GattCommunicationStatus.Success && response.Value?.Length >= 3)
                {
                    using var reader = DataReader.FromBuffer(response.Value);
                    var status = new byte[Math.Min(reader.UnconsumedBufferLength, 6u)];
                    reader.ReadBytes(status);
                    state = status[1];
                    if ((status[0] & 1) != 0 && status.Length >= 5)
                        id = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(status.AsSpan(3));
                    level = DecodeStatusPercent(status);
                }
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                Trace.WriteLine(ex);
            }
            lock (gate)
            {
                powerState = state;
                batteryId = id ?? batteryId;
                statusPercent = level;
                statusObservedAt = level.HasValue ? DateTimeOffset.Now : null;
            }
        }

        private void ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            int? reading;
            try { reading = Decode(args.CharacteristicValue); }
            catch (Exception ex)
            {
                AppLog.Write("Чтение уведомления Bluetooth", ex);
                return;
            }
            if (!reading.HasValue)
                return;
            lock (gate)
            {
                revision++;
                percent = reading;
                observedAt = DateTimeOffset.Now;
            }
            onChanged();
        }

        private static int? Decode(IBuffer? data)
        {
            if (data?.Length != 1)
                return null;
            using var reader = DataReader.FromBuffer(data);
            byte value = reader.ReadByte();
            return value <= 100 ? value : null;
        }

        public void Dispose()
        {
            if (subscribed)
                characteristic.ValueChanged -= ValueChanged;
        }
    }
}
