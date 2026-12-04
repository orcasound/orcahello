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

        /// <summary>
        /// Tries to create an identity for a detection with the required timestamp and location.
        /// </summary>
        internal static bool TryCreate(JsonElement document, out string identity)
        {
            identity = null;
            if (document.ValueKind != JsonValueKind.Object ||
                !document.TryGetProperty("timestamp", out var timestampElement) ||
                timestampElement.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(timestampElement.GetString(), out var timestamp) ||
                !document.TryGetProperty("location", out var location) ||
                location.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string id = location.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            string name = location.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            string locationIdentity = !string.IsNullOrWhiteSpace(id) ? "id:" + id.Trim() : "name:" + (name ?? "").Trim().ToUpperInvariant();
            string locationKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(locationIdentity)));
            identity = timestamp.UtcDateTime.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + locationKey;
            return true;
        }
    }
}
