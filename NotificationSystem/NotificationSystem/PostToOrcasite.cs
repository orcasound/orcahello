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

            foreach (var document in input)
            {
                if (!_helper.IsValidDetection(document))
                {
                    continue;
                }
                bool ok = await PostOnceAsync(tableClient, document);
                if (!ok)
                {
                    return false;
                }
                remaining--;
                if (remaining > 0)
                {
                    await timeConstraint;
                }
            }
            return true;
        }

        // Serialize reports for one detection while retaining the first document's Orcasite key.
        private async Task<bool> PostOnceAsync(TableClient tableClient, JsonElement document)
        {
            string id = document.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(id))
            {
                throw new InvalidOperationException("Detection ID is required.");
            }
            string key = DetectionIdentity.Create(document);
            var claim = await AcquireAsync(tableClient, key, id);
            try
            {
                string documentKey = key + "-" + Hash(id);
                string fingerprint = Hash(document.GetRawText());
                TableEntity previous = null;
                try
                {
                    previous = (await tableClient.GetEntityAsync<TableEntity>("OrcasiteDocument", documentKey)).Value;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                }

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
                    var result = await _helper.PostDetectionWithResultAsync(document.ToString(), claim.GetString("DetectionId"),
                        preserveDescription, claim.GetString("ReviewedComments"));
                    if (result != OrcasiteHelper.PostResult.Sent)
                    {
                        return result == OrcasiteHelper.PostResult.PermanentFailure;
                    }
                }
                if (post)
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
                    await SaveAsync(tableClient, claim);
                }

                var marker = new TableEntity("OrcasiteDocument", documentKey) { ["Fingerprint"] = fingerprint };
                if (hasVersion)
                {
                    marker["LatestVersion"] = version;
                }
                await SaveAsync(tableClient, marker);
                return true;
            }
            finally
            {
                claim["State"] = "Ready";
                await SaveAsync(tableClient, claim);
            }
        }

        // Atomically acquire a detection's claim or wait for the current post to finish.
        private static async Task<TableEntity> AcquireAsync(TableClient tableClient, string key, string id)
        {
            var claim = new TableEntity("OrcasiteDetection", key)
            {
                ["DetectionId"] = id,
                ["State"] = "Pending",
                ["Owner"] = Guid.NewGuid().ToString(),
                ["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(5),
                ["HasPost"] = false
            };
            try
            {
                await tableClient.AddEntityAsync(claim);
                return claim;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
            }

            for (int attempt = 0; attempt < 30; attempt++)
            {
                claim = (await tableClient.GetEntityAsync<TableEntity>("OrcasiteDetection", key)).Value;
                if (claim.GetString("State") == "Ready" ||
                    (claim.GetDateTimeOffset("LeaseExpires") ?? claim.Timestamp?.AddMinutes(5) ?? DateTimeOffset.MinValue)
                        <= DateTimeOffset.UtcNow)
                {
                    claim["State"] = "Pending";
                    claim["Owner"] = Guid.NewGuid().ToString();
                    claim["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(5);
                    try
                    {
                        await tableClient.UpdateEntityAsync(claim, claim.ETag, TableUpdateMode.Replace);
                        return claim;
                    }
                    catch (RequestFailedException ex) when (ex.Status == 412)
                    {
                        continue;
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            throw new InvalidOperationException("Orcasite detection claim is still pending; retry the batch.");
        }

        // Complete state writes before processing another report for the same detection.
        private async Task SaveAsync(TableClient tableClient, TableEntity entity)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (entity.PartitionKey == "OrcasiteDetection")
                    {
                        var current = (await tableClient.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value;
                        if (current.GetString("Owner") != entity.GetString("Owner"))
                        {
                            if (entity.GetString("State") == "Ready")
                            {
                                return;
                            }
                            throw new InvalidOperationException("Orcasite detection claim ownership was lost.");
                        }
                        // A lost response to a successful release must not unlock a subsequent owner.
                        if (current.GetString("State") == "Ready")
                        {
                            if (entity.GetString("State") == "Ready")
                            {
                                return;
                            }
                            throw new InvalidOperationException("Orcasite detection claim was already released.");
                        }
                        entity["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(5);
                        await tableClient.UpdateEntityAsync(entity, current.ETag, TableUpdateMode.Replace);
                    }
                    else
                    {
                        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
                    }
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 412 && attempt < 4)
                {
                    // Recheck ownership after another conditional write or a lost response.
                }
                catch (Exception ex) when (TableStorageRetry.IsTransient(ex) && attempt < 4)
                {
                    _logger.LogError(ex, "Failed to persist Orcasite detection state");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt + 1, 30)));
                }
            }
        }

        // Hash arbitrary document identifiers and content for safe table keys and comparisons.
        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        int _successfulRuns = 0;
        public int SuccessfulRuns => _successfulRuns;

        [Function("PostToOrcasite")]
        [FixedDelayRetry(-1, "00:00:10")]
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
