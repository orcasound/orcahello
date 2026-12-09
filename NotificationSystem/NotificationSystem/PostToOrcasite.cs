using Azure;
using Azure.Data.Tables;
using ComposableAsync;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NotificationSystem.Models;
using NotificationSystem.Utilities;
using RateLimiter;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NotificationSystem
{
    public class PostToOrcasite
    {
        private readonly OrcasiteHelper _helper;
        private readonly ILogger _logger;
        private readonly IConfiguration _configuration;
        const int SendRate = 14; // Max 14 posts per second.
        private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(5);
        private const int StorageRetryAttempts = 5;
        private const int MaxTriggerRetries = 20;

        public PostToOrcasite(OrcasiteHelper helper, ILogger<PostToOrcasite> logger, IConfiguration configuration)
        {
            _helper = helper;
            _logger = logger;
            _configuration = configuration;
        }

        public async Task<bool> ProcessDocumentsAsync(
            IReadOnlyList<JsonElement> input, TableClient tableClient)
        {
            if (input == null || input.Count == 0)
            {
                _logger.LogInformation("No updated records");
                return true;
            }

            await _helper.InitializeAsync(_configuration);

            var timeConstraint = TimeLimiter.GetFromMaxCountByInterval(SendRate, TimeSpan.FromSeconds(1));
            int remaining = input.Count;

            bool batchFailed = false;
            foreach (var document in input)
            {
                if (!_helper.IsValidDetection(document))
                {
                    continue;
                }
                bool ok = await PostOnceAsync(tableClient, document);
                if (!ok)
                {
                    batchFailed = true;
                    continue;
                }
                remaining--;
                if (remaining > 0)
                {
                    await timeConstraint;
                }
            }
            return !batchFailed;
        }

        // Serialize reports for one detection while retaining the first document's Orcasite key.
        private async Task<bool> PostOnceAsync(TableClient tableClient, JsonElement document)
        {
            if (document.ValueKind != JsonValueKind.Object ||
                !document.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                _logger.LogError("Skipping document with a missing or invalid ID.");
                return true;
            }
            string id = idElement.GetString();
            if (!DetectionIdentity.TryCreateOrcasite(document, out string key))
            {
                _logger.LogError("Skipping document with a missing or invalid timestamp or location.");
                return true;
            }
            var claim = await AcquireAsync(tableClient, key, id);
            string owner = claim.GetString("Owner");
            try
            {
                string documentKey = key + "-" + Hash(id);
                string fingerprint = Hash(document.GetRawText());
                string markerRowKey = "Document-" + documentKey;
                TableEntity previous = await GetPreviousMarkerAsync(tableClient, markerRowKey);

                if (previous != null && previous.GetString("Fingerprint") == fingerprint)
                {
                    return true;
                }

                bool reviewed = document.TryGetProperty("reviewed", out var value) && value.ValueKind == JsonValueKind.True;
                bool hasVersion = document.TryGetProperty("_ts", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number &&
                    versionElement.TryGetInt64(out _);
                long version = hasVersion ? versionElement.GetInt64() : 0;
                if (hasVersion && previous?.GetInt64("LatestVersion") is long latestVersion && version < latestVersion)
                {
                    return true;
                }
                bool post = claim.GetBoolean("HasPost") != true || previous != null || reviewed;
                string reviewedId = claim.GetString("ReviewedId");
                bool preserveDescription = !reviewed && reviewedId != null && reviewedId != id;
                if (post)
                {
                    var postResult = await _helper.PostDetectionWithResultAsync(document.ToString(), claim.GetString("DetectionId"),
                        preserveDescription, claim.GetString("ReviewedComments"));
                    if (postResult == OrcasitePostResult.RetryableFailure)
                    {
                        return false;
                    }
                    if (postResult == OrcasitePostResult.Succeeded)
                    {
                        claim["HasPost"] = true;
                        if (reviewed)
                        {
                            claim["ReviewedId"] = id;
                            if (document.TryGetProperty("comments", out var comments) && comments.ValueKind == JsonValueKind.String)
                                claim["ReviewedComments"] = comments.GetString();
                            else
                                claim.Remove("ReviewedComments");
                        }
                        else if (reviewedId == id)
                        {
                            claim.Remove("ReviewedId");
                            claim.Remove("ReviewedComments");
                        }
                        await UpdateOwnedClaimAsync(tableClient, claim, owner);
                    }
                }

                var marker = new TableEntity("OrcasiteDetection", markerRowKey) { ["Fingerprint"] = fingerprint };
                if (hasVersion)
                {
                    marker["LatestVersion"] = version;
                }
                else if (previous?.TryGetValue("LatestVersion", out var latestVersionValue) == true)
                {
                    marker["LatestVersion"] = latestVersionValue;
                }
                await SaveMarkerAsync(tableClient, marker, claim, owner);
                return true;
            }
            finally
            {
                await ReleaseClaimAsync(tableClient, claim, owner);
            }
        }

        /// <summary>
        /// Atomically acquires a detection claim, taking over only a ready or expired claim.
        /// </summary>
        private static async Task<TableEntity> AcquireAsync(TableClient tableClient, string key, string id)
        {
            string owner = Guid.NewGuid().ToString();
            var claim = new TableEntity("OrcasiteDetection", key)
            {
                ["DetectionId"] = id,
                ["State"] = "Pending",
                ["HasPost"] = false,
                ["Owner"] = owner,
                ["LeaseExpires"] = DateTimeOffset.UtcNow.Add(ClaimLeaseDuration)
            };
            try
            {
                await tableClient.AddEntityAsync(claim);
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
            }
            catch (RequestFailedException ex) when (TableStorageErrors.IsTransient(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            for (int attempt = 0; attempt < 30; attempt++)
            {
                claim = await ReadClaimAsync(tableClient, key);
                if (claim.GetString("Owner") == owner && claim.GetString("State") == "Pending")
                {
                    return claim;
                }
                if (claim.GetString("State") == "Ready" || IsLeaseExpired(claim))
                {
                    claim["State"] = "Pending";
                    claim["Owner"] = owner;
                    claim["LeaseExpires"] = DateTimeOffset.UtcNow.Add(ClaimLeaseDuration);
                    try
                    {
                        await tableClient.UpdateEntityAsync(claim, claim.ETag, TableUpdateMode.Replace);
                        var acquired = await ReadClaimAsync(tableClient, key);
                        if (acquired.GetString("Owner") == owner && acquired.GetString("State") == "Pending")
                        {
                            return acquired;
                        }
                    }
                    catch (RequestFailedException ex) when (ex.Status == 412)
                    {
                        continue;
                    }
                    catch (RequestFailedException ex) when (TableStorageErrors.IsTransient(ex))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt + 1, 5)));
                        continue;
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            throw new InvalidOperationException("Orcasite detection claim is still pending; retry the batch.");
        }

        /// <summary>
        /// Checks whether a claim has no lease or its lease has expired.
        /// </summary>
        private static bool IsLeaseExpired(TableEntity entity) =>
            !entity.TryGetValue("LeaseExpires", out var value) ||
            value is not DateTimeOffset leaseUntil ||
            leaseUntil <= DateTimeOffset.UtcNow;

        /// <summary>
        /// Reads an Orcasite claim with bounded transient retries.
        /// </summary>
        private static async Task<TableEntity> ReadClaimAsync(TableClient tableClient, string key)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    return (await tableClient.GetEntityAsync<TableEntity>("OrcasiteDetection", key)).Value;
                }
                catch (RequestFailedException error) when (TableStorageErrors.IsTransient(error) &&
                    attempt + 1 < StorageRetryAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
            return (await tableClient.GetEntityAsync<TableEntity>("OrcasiteDetection", key)).Value;
        }

        /// <summary>
        /// Reads the current marker, falling back to the legacy partition during migration.
        /// </summary>
        private static async Task<TableEntity> GetPreviousMarkerAsync(TableClient tableClient, string markerRowKey)
        {
            try
            {
                return (await tableClient.GetEntityAsync<TableEntity>("OrcasiteDetection", markerRowKey)).Value;
            }
            catch (RequestFailedException error) when (error.Status == 404)
            {
                try
                {
                    return (await tableClient.GetEntityAsync<TableEntity>(
                        "OrcasiteDocument", markerRowKey.Substring("Document-".Length))).Value;
                }
                catch (RequestFailedException legacyError) when (legacyError.Status == 404)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Persists claim state only while this invocation still owns the pending lease.
        /// </summary>
        private static async Task UpdateOwnedClaimAsync(TableClient tableClient, TableEntity claim, string owner)
        {
            claim["LeaseExpires"] = DateTimeOffset.UtcNow.Add(ClaimLeaseDuration);
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    await tableClient.UpdateEntityAsync(claim, claim.ETag, TableUpdateMode.Replace);
                    var current = (await tableClient.GetEntityAsync<TableEntity>(claim.PartitionKey, claim.RowKey)).Value;
                    EnsureClaimOwner(current, owner);
                    claim.ETag = current.ETag;
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 412 || TableStorageErrors.IsTransient(ex))
                {
                    var current = (await tableClient.GetEntityAsync<TableEntity>(claim.PartitionKey, claim.RowKey)).Value;
                    EnsureClaimOwner(current, owner);
                    claim.ETag = current.ETag;
                    if (attempt + 1 == StorageRetryAttempts)
                    {
                        throw;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
        }

        /// <summary>
        /// Releases a claim conditionally and never overwrites a claim acquired by another owner.
        /// </summary>
        private static async Task ReleaseClaimAsync(TableClient tableClient, TableEntity claim, string owner)
        {
            claim["State"] = "Ready";
            claim.Remove("LeaseExpires");
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    await tableClient.UpdateEntityAsync(claim, claim.ETag, TableUpdateMode.Replace);
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 412 || TableStorageErrors.IsTransient(ex))
                {
                    TableEntity current;
                    try
                    {
                        current = (await tableClient.GetEntityAsync<TableEntity>(claim.PartitionKey, claim.RowKey)).Value;
                    }
                    catch (RequestFailedException readError) when (readError.Status == 404)
                    {
                        return;
                    }
                    if (current.GetString("Owner") != owner || current.GetString("State") == "Ready")
                    {
                        return;
                    }
                    EnsureClaimOwner(current, owner);
                    claim.ETag = current.ETag;
                    if (attempt + 1 == StorageRetryAttempts)
                    {
                        throw;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
        }

        /// <summary>
        /// Atomically commits a marker only while the same pending claim is still owned.
        /// </summary>
        private async Task SaveMarkerAsync(TableClient tableClient, TableEntity marker, TableEntity claim, string owner)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    EnsureClaimOwner(claim, owner);
                    claim["LeaseExpires"] = DateTimeOffset.UtcNow.Add(ClaimLeaseDuration);
                    await tableClient.SubmitTransactionAsync(new[]
                    {
                        new TableTransactionAction(TableTransactionActionType.UpdateReplace, claim, claim.ETag),
                        new TableTransactionAction(TableTransactionActionType.UpsertReplace, marker)
                    });
                    var stored = (await tableClient.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    EnsureClaimOwner(stored, owner);
                    claim.ETag = stored.ETag;
                    return;
                }
                catch (RequestFailedException ex) when (
                    (ex.Status == 412 || TableStorageErrors.IsTransient(ex)) &&
                    attempt + 1 < StorageRetryAttempts)
                {
                    var current = (await tableClient.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    EnsureClaimOwner(current, owner);
                    claim.ETag = current.ETag;
                    if (TableStorageErrors.IsTransient(ex))
                    {
                        _logger.LogWarning(ex, "Transient failure persisting Orcasite document state.");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
        }

        /// <summary>
        /// Throws when a claim is no longer owned by the invocation that acquired it.
        /// </summary>
        private static void EnsureClaimOwner(TableEntity claim, string owner)
        {
            if (claim.GetString("Owner") != owner || claim.GetString("State") != "Pending")
            {
                throw new InvalidOperationException("Orcasite detection claim ownership was lost.");
            }
        }

        // Hash arbitrary document identifiers and content for safe table keys and comparisons.
        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        int _successfulRuns = 0;
        public int SuccessfulRuns => _successfulRuns;

        [Function("PostToOrcasite")]
        [ExponentialBackoffRetry(MaxTriggerRetries, "00:00:10", "00:05:00")]
        public async Task Run(
            [CosmosDBTrigger(
                databaseName: "predictions",
                containerName: "metadata",
                Connection = "aifororcasmetadatastore_DOCUMENTDB",
                LeaseContainerName = "leases",
                LeaseContainerPrefix = "orcasite",
                CreateLeaseContainerIfNotExists = true)] IReadOnlyList<JsonElement> input,
            [TableInput("EmailList", Connection = "OrcaNotificationStorageSetting")] TableClient tableClient)
        {
            await _helper.InitializeAsync(_configuration);

            // Data in the OrcaHello database from before the current epoch has
            // incorrect timestamps, so correct for that here.
            IReadOnlyList<JsonElement> correctedInput = await _helper.FixTimestampsAsync(input);

            bool ok = await ProcessDocumentsAsync(correctedInput, tableClient);
            if (ok)
            {
                Interlocked.Increment(ref _successfulRuns);
            }
            else
            {
                throw new InvalidOperationException("Failed to post a detection to Orcasite.");
            }
        }
    }
}
