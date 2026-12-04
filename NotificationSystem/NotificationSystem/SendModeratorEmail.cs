using Azure;
using Azure.Data.Tables;
using ComposableAsync;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using NotificationSystem.Models;
using NotificationSystem.Template;
using NotificationSystem.Utilities;
using RateLimiter;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace NotificationSystem
{
    public class SendModeratorEmail
    {
        private readonly ILogger _logger;
        private readonly IEmailService _emailService;
        const int SendRate = 14;
        private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(5);
        private const int StorageRetryAttempts = 5;

        public SendModeratorEmail(ILogger<SendModeratorEmail> logger, IEmailService emailService)
        {
            _logger = logger;
            _emailService = emailService;
        }

        /// <summary>
        /// Sends moderator notifications once per detection time and location.
        /// </summary>
        public async Task ProcessDocumentsAsync(
            TableClient tableClient,
            IReadOnlyList<JsonElement> input,
            IEnumerable<ModeratorEmailEntity> emailEntities)
        {
            if (input == null || input.Count == 0)
            {
                _logger.LogInformation("No updated records");
                return;
            }

            var recipients = emailEntities.ToList();
            if (recipients.Count == 0)
            {
                return;
            }

            var notifiedMinutes = new HashSet<string>();
            ExceptionDispatchInfo failure = null;
            var timeConstraint = TimeLimiter.GetFromMaxCountByInterval(SendRate, TimeSpan.FromSeconds(1));
            foreach (var document in input)
            {
                if (document.TryGetProperty("reviewed", out JsonElement reviewed) &&
                    reviewed.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                DateTime documentTimeStamp = document.GetProperty("timestamp").GetDateTimeOffset().UtcDateTime;
                string location = document.GetProperty("location").GetProperty("name").GetString();
                string notificationKey = DetectionIdentity.Create(document);

                if (!notifiedMinutes.Add(notificationKey))
                {
                    continue;
                }

                string comments = document.TryGetProperty("comments", out var commentsElement) &&
                    commentsElement.ValueKind == JsonValueKind.String
                    ? commentsElement.GetString()
                    : null;
                string category = EmailTemplate.GetCategory(comments);
                string body = EmailTemplate.GetModeratorEmailBody(documentTimeStamp, category, location);
                string emailSubject = EmailTemplate.GetModeratorEmailSubject(category, location);

                _logger.LogInformation("Retrieving email list and sending notifications");
                foreach (var emailEntity in recipients)
                {
                    try
                    {
                        await timeConstraint;
                        string recipientKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(emailEntity.Email)));
                        var notification = new TableEntity("ModeratorNotification", $"{notificationKey}-{recipientKey}")
                        {
                            ["State"] = "Pending",
                            ["Owner"] = Guid.NewGuid().ToString(),
                            ["LeaseUntil"] = DateTimeOffset.UtcNow.Add(ClaimLeaseDuration)
                        };
                        if (!await TryClaimAsync(tableClient, notification))
                        {
                            continue;
                        }

                        try
                        {
                            var email = EmailHelpers.CreateEmail(Environment.GetEnvironmentVariable("SenderEmail"),
                                emailEntity.Email, emailSubject, body);
                            await _emailService.SendEmailAsync(email);
                        }
                        catch (Exception deliveryError)
                        {
                            _logger.LogError(deliveryError, "Moderator email delivery failed; releasing notification claim");
                            await MarkRetryableAsync(tableClient, notification, deliveryError);
                            throw;
                        }
                        notification["State"] = "Sent";
                        await MarkSentAsync(tableClient, notification);
                    }
                    catch (Exception error)
                    {
                        _logger.LogError(error, "Moderator notification failed for detection {NotificationKey}; continuing the batch", notificationKey);
                        failure ??= ExceptionDispatchInfo.Capture(error);
                    }
                }
            }
            failure?.Throw();
        }

        /// <summary>
        /// Claims a notification, retries known failed deliveries, and quarantines expired uncertain claims.
        /// </summary>
        private async Task<bool> TryClaimAsync(TableClient tableClient, TableEntity notification)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    await tableClient.AddEntityAsync(notification);
                    var stored = (await tableClient.GetEntityAsync<TableEntity>(
                        notification.PartitionKey, notification.RowKey)).Value;
                    notification.ETag = stored.ETag;
                    return true;
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    try
                    {
                        var existing = await tableClient.GetEntityAsync<TableEntity>(notification.PartitionKey, notification.RowKey);
                        string state = existing.Value.GetString("State");
                        if (state == "Pending" &&
                            existing.Value.GetString("Owner") == notification.GetString("Owner"))
                        {
                            notification.ETag = existing.Value.ETag;
                            return true;
                        }
                        if (state == "Sent")
                        {
                            return false;
                        }
                        if (state == "Abandoned")
                        {
                            _logger.LogWarning(
                                "Moderator notification claim {RowKey} is quarantined; reconcile delivery before resetting it.",
                                notification.RowKey);
                            return false;
                        }
                        if (state == "Retryable")
                        {
                            existing.Value["State"] = "Pending";
                            existing.Value["Owner"] = notification.GetString("Owner");
                            existing.Value["LeaseUntil"] = notification["LeaseUntil"];
                            try
                            {
                                await tableClient.UpdateEntityAsync(
                                    existing.Value, existing.Value.ETag, TableUpdateMode.Replace);
                                var acquired = await tableClient.GetEntityAsync<TableEntity>(
                                    notification.PartitionKey, notification.RowKey);
                                if (acquired.Value.GetString("State") == "Pending" &&
                                    acquired.Value.GetString("Owner") == notification.GetString("Owner"))
                                {
                                    notification.ETag = acquired.Value.ETag;
                                    return true;
                                }
                            }
                            catch (RequestFailedException updateError) when (
                                updateError.Status == 412 || TableStorageErrors.IsTransient(updateError))
                            {
                                if (attempt + 1 == StorageRetryAttempts &&
                                    TableStorageErrors.IsTransient(updateError))
                                {
                                    throw;
                                }
                                if (TableStorageErrors.IsTransient(updateError))
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                                }
                            }
                            continue;
                        }
                        if (state == "Pending" && !IsLeaseExpired(existing.Value))
                        {
                            if (attempt + 1 == StorageRetryAttempts)
                            {
                                throw new InvalidOperationException(
                                    $"Moderator notification claim {notification.RowKey} is owned by another invocation; retry the batch.");
                            }
                            await Task.Delay(TimeSpan.FromSeconds(1));
                            continue;
                        }
                        if (state == "Pending")
                        {
                            existing.Value["State"] = "Abandoned";
                            try
                            {
                                await tableClient.UpdateEntityAsync(
                                    existing.Value, existing.Value.ETag, TableUpdateMode.Replace);
                                _logger.LogWarning(
                                    "Quarantined expired moderator notification claim {RowKey}; reconcile delivery before resetting it.",
                                    notification.RowKey);
                                return false;
                            }
                            catch (RequestFailedException updateError) when (
                                updateError.Status == 412 || TableStorageErrors.IsTransient(updateError))
                            {
                                if (attempt + 1 == StorageRetryAttempts &&
                                    TableStorageErrors.IsTransient(updateError))
                                {
                                    throw;
                                }
                            }
                            continue;
                        }
                        return false;
                    }
                    catch (RequestFailedException readError) when (readError.Status == 404)
                    {
                        continue;
                    }
                    catch (RequestFailedException readError) when (TableStorageErrors.IsTransient(readError))
                    {
                        if (attempt + 1 == StorageRetryAttempts)
                        {
                            throw;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Detects legacy or expired claims that no longer have an active owner.
        /// </summary>
        private static bool IsLeaseExpired(TableEntity entity) =>
            !entity.TryGetValue("LeaseUntil", out var value) ||
            value is not DateTimeOffset leaseUntil ||
            leaseUntil <= DateTimeOffset.UtcNow;

        /// <summary>
        /// Persists a failed delivery as retryable without replacing the original exception.
        /// </summary>
        private async Task MarkRetryableAsync(TableClient tableClient, TableEntity notification, Exception deliveryError)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    var current = await tableClient.GetEntityAsync<TableEntity>(notification.PartitionKey, notification.RowKey);
                    if (!current.Value.TryGetValue("Owner", out var owner) || !Equals(owner, notification["Owner"]))
                    {
                        return;
                    }
                    if (current.Value.GetString("State") != "Pending")
                    {
                        return;
                    }
                    current.Value["State"] = "Retryable";
                    current.Value.Remove("LeaseUntil");
                    await tableClient.UpdateEntityAsync(
                        current.Value, current.Value.ETag, TableUpdateMode.Replace);
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    return;
                }
                catch (RequestFailedException cleanupError) when (
                    cleanupError.Status == 412 && attempt + 1 < StorageRetryAttempts)
                {
                    continue;
                }
                catch (RequestFailedException cleanupError) when (cleanupError.Status == 412)
                {
                    _logger.LogError(cleanupError, "Could not mark moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    return;
                }
                catch (RequestFailedException cleanupError) when (
                    TableStorageErrors.IsTransient(cleanupError) && attempt + 1 < StorageRetryAttempts)
                {
                    _logger.LogWarning(cleanupError, "Transient failure marking moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
                catch (RequestFailedException cleanupError) when (TableStorageErrors.IsTransient(cleanupError))
                {
                    _logger.LogError(cleanupError, "Failed to mark moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    _logger.LogError("If the retryable state was not persisted, the pending claim will be quarantined after its lease expires.");
                    return;
                }
                catch (RequestFailedException cleanupError)
                {
                    _logger.LogError(cleanupError, "Permanent failure marking moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    return;
                }
                if (attempt + 1 < StorageRetryAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
        }

        /// <summary>
        /// Marks an email sent with an ETag condition and retries only transient storage failures.
        /// </summary>
        private async Task MarkSentAsync(TableClient tableClient, TableEntity notification)
        {
            notification["State"] = "Sent";
            notification.Remove("LeaseUntil");
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    await tableClient.UpdateEntityAsync(notification, notification.ETag, TableUpdateMode.Replace);
                    return;
                }
                catch (RequestFailedException error) when (error.Status == 412 || TableStorageErrors.IsTransient(error))
                {
                    var current = (await tableClient.GetEntityAsync<TableEntity>(
                        notification.PartitionKey, notification.RowKey)).Value;
                    if (current.GetString("Owner") != notification.GetString("Owner") ||
                        current.GetString("State") == "Abandoned")
                    {
                        _logger.LogWarning(
                            "Moderator notification claim {RowKey} is no longer owned by this invocation; leaving the current claim unchanged.",
                            notification.RowKey);
                        return;
                    }
                    if (current.GetString("State") == "Sent")
                    {
                        return;
                    }
                    notification.ETag = current.ETag;
                    if (attempt + 1 == StorageRetryAttempts)
                    {
                        throw;
                    }
                    _logger.LogWarning(error, "Transient failure recording successful moderator email delivery.");
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }
        }

        [Function("SendModeratorEmail")]
        [FixedDelayRetry(-1, "00:00:10")]
        public async Task Run(
            [CosmosDBTrigger(
                databaseName: "predictions",
                containerName: "metadata",
                Connection = "aifororcasmetadatastore_DOCUMENTDB",
                LeaseContainerName = "leases",
                LeaseContainerPrefix = "moderator",
                CreateLeaseContainerIfNotExists = true)] IReadOnlyList<JsonElement> input,
            [TableInput("EmailList", Connection = "OrcaNotificationStorageSetting")] TableClient tableClient)
        {
            if (input == null || input.Count == 0)
            {
                _logger.LogInformation("No updated records");
                return;
            }

            var emailEntities = await EmailHelpers.GetEmailEntitiesAsync<ModeratorEmailEntity>(tableClient, "Moderator");
            await ProcessDocumentsAsync(tableClient, input, emailEntities);
        }
    }
}
