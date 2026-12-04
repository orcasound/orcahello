using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NotificationSystem.Utilities
{
    internal static class DetectionIdentity
    {
        // Use the stable hydrophone ID when available; older documents may only have a name.
        internal static string Create(JsonElement document)
        {
            var timestampElement = document.GetProperty("timestamp");
            var timestamp = (timestampElement.TryGetDateTimeOffset(out var parsedTimestamp)
                ? parsedTimestamp : DateTimeOffset.Parse(timestampElement.GetString())).UtcDateTime;
            var location = document.GetProperty("location");
            string id = location.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            string name = location.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            string identity = !string.IsNullOrWhiteSpace(id) ? "id:" + id.Trim() : "name:" + (name ?? "").Trim().ToUpperInvariant();
            string locationKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            return timestamp.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + locationKey;
        }
    }
}
