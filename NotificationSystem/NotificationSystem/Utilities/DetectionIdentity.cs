using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NotificationSystem.Utilities
{
    internal static class DetectionIdentity
    {
        /// <summary>
        /// Creates a deterministic moderator identity key from the document's UTC minute and location.
        /// </summary>
        /// <remarks>A nonempty location ID is required.</remarks>
        /// <param name="document">The JSON document containing the timestamp and location.</param>
        /// <returns>A key combining the UTC minute with a SHA-256 hash of the location identity.</returns>
        internal static string Create(JsonElement document)
        {
            var timestampElement = document.GetProperty("timestamp");
            var timestamp = (timestampElement.TryGetDateTimeOffset(out var parsedTimestamp)
                ? parsedTimestamp : DateTimeOffset.Parse(timestampElement.GetString())).UtcDateTime;
            var location = document.GetProperty("location");

            string locationKey = GetLocationKey(location);
            return timestamp.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + "-" + locationKey;
        }

        /// <summary>
        /// Tries to create a moderator identity for a detection with the required timestamp and location.
        /// </summary>
        internal static bool TryCreateModerator(JsonElement document, out string identity)
        {
            return TryCreate(document, "yyyyMMddHHmm", out identity);
        }

        /// <summary>
        /// Tries to create an exact-timestamp Orcasite identity for a detection.
        /// </summary>
        internal static bool TryCreateOrcasite(JsonElement document, out string identity)
        {
            return TryCreate(document, "yyyyMMddHHmmssfffffff", out identity);
        }

        /// <summary>
        /// Tries to create an identity using the requested UTC timestamp precision.
        /// </summary>
        private static bool TryCreate(JsonElement document, string timestampFormat, out string identity)
        {
            identity = null;
            if (document.ValueKind != JsonValueKind.Object ||
                !document.TryGetProperty("timestamp", out var timestampElement) ||
                timestampElement.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(timestampElement.GetString(), out var timestamp) ||
                !document.TryGetProperty("location", out var location) ||
                location.ValueKind != JsonValueKind.Object ||
                !location.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                return false;
            }

            DateTime utcTimestamp = timestamp.UtcDateTime;
            identity = utcTimestamp.ToString(timestampFormat, CultureInfo.InvariantCulture) +
                "-" + GetLocationKey(location);
            return true;
        }

        /// <summary>
        /// Hashes a required nonempty location ID for use in a detection identity.
        /// </summary>
        private static string GetLocationKey(JsonElement location)
        {
            string id = location.TryGetProperty("id", out var idElement) &&
                idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("A nonempty location ID is required.", nameof(location));
            }

            string identity = "id:" + id.Trim();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        }
    }
}
