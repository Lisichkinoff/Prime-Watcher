using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PrimeWatcher;

internal static class DeviceDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Report(IEnumerable<DeviceSample> devices) =>
        JsonSerializer.Serialize(devices.Select(item => new
        {
            item.Name,
            Type = item.Kind.ToString(),
            item.Transport,
            item.Charge
        }), JsonOptions);
}
