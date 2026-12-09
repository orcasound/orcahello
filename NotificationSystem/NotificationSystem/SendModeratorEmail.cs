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
        private const int MaxDeliveryAttempts = 5;
        private const int MaxTriggerRetries = 20;

        public SendModeratorEmail(ILogger<SendModeratorEmail> logger, IEmailService emailService)
        {
            _logger = logger;
            _emailService = emailService;
        }

        /// <summary>
        /// Sends moderator notifications once per detection minute and location.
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
                if (document.ValueKind != JsonValueKind.Object)
                {
                    _logger.LogWarning("Skipping moderator notification with a non-object detection.");
                    continue;
                }

                if (document.TryGetProperty("reviewed", out JsonElement reviewed) &&
                    reviewed.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (!DetectionIdentity.TryCreateModerator(document, out string notificationKey))
                {
                    _logger.LogWarning("Skipping moderator notification with a missing or invalid detection identity.");
                    continue;
                }

                DateTime documentTimeStamp = DateTimeOffset.Parse(document.GetProperty("timestamp").GetString()).UtcDateTime;
                JsonElement locationElement = document.GetProperty("location");
                string location = locationElement.TryGetProperty("name", out JsonElement locationName) &&
                    locationName.ValueKind == JsonValueKind.String
                    ? locationName.GetString()
                    : "Unknown";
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
                            ["Attempts"] = 1,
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
                            if (IsAccountLevelDeliveryFailure(deliveryError))
                            {
                                _logger.LogError(
                                    deliveryError,
                                    "Moderator email delivery failed because of sender or account configuration.");
                                throw;
                            }
                            if (IsPermanentDeliveryFailure(deliveryError))
                            {
                                _logger.LogError(
                                    deliveryError,
                                    "Moderator email delivery failed permanently; recording a failed notification.");
                                FailedDeliveryDisposition disposition = await MarkFailedAsync(
                                    tableClient, notification, deliveryError);
                                if (disposition != FailedDeliveryDisposition.RecordedPermanentFailure)
                                {
                                    throw;
                                }
                                continue;
                            }

                            bool attemptsExhausted = await MarkRetryableAsync(
                                tableClient, notification, deliveryError);
                            if (attemptsExhausted)
                            {
                                _logger.LogError(
                                    deliveryError,
                                    "Moderator email delivery exhausted retries; recording a failed notification.");
                                continue;
                            }

                            _logger.LogError(deliveryError, "Moderator email delivery failed; releasing notification claim");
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
                    var stored = await ReadClaimWithTransientRetriesAsync(tableClient, notification);
                    if (stored.GetString("State") == "Pending" &&
                        stored.GetString("Owner") == notification.GetString("Owner"))
                    {
                        notification.ETag = stored.ETag;
                        if (stored.TryGetValue("Attempts", out var attemptsValue))
                        {
                            notification["Attempts"] = attemptsValue;
                        }
                        return true;
                    }
                    continue;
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
                            if (existing.Value.TryGetValue("Attempts", out var attemptsValue))
                            {
                                notification["Attempts"] = attemptsValue;
                            }
                            return true;
                        }
                        if (state == "Sent")
                        {
                            return false;
                        }
                        if (state == "Abandoned")
                        {
                            int attempts = existing.Value.TryGetValue("Attempts", out var attemptsValue) &&
                                attemptsValue is int currentAttempts
                                    ? currentAttempts
                                    : 1;
                            if (attempts >= 2)
                            {
                                _logger.LogWarning(
                                    "Moderator notification claim {RowKey} exceeded the abandoned-claim retry limit; reconcile delivery before resetting it.",
                                    notification.RowKey);
                                return false;
                            }
                            existing.Value["State"] = "Pending";
                            existing.Value["Owner"] = notification.GetString("Owner");
                            existing.Value["Attempts"] = attempts + 1;
                            existing.Value["LeaseUntil"] = notification["LeaseUntil"];
                            try
                            {
                                await tableClient.UpdateEntityAsync(
                                    existing.Value, existing.Value.ETag, TableUpdateMode.Replace);
                                var acquired = await ReadClaimWithTransientRetriesAsync(tableClient, notification);
                                if (acquired.GetString("State") == "Pending" &&
                                    acquired.GetString("Owner") == notification.GetString("Owner"))
                                {
                                    notification.ETag = acquired.ETag;
                                    notification["Attempts"] = acquired.GetInt32("Attempts");
                                    return true;
                                }
                            }
                            catch (RequestFailedException updateError) when (updateError.Status == 412)
                            {
                            }
                            continue;
                        }
                        if (state == "Retryable")
                        {
                            existing.Value["State"] = "Pending";
                            existing.Value["Owner"] = notification.GetString("Owner");
                            existing.Value["Attempts"] =
                                existing.Value.TryGetValue("Attempts", out var attemptsValue) &&
                                attemptsValue is int attempts
                                    ? attempts + 1
                                    : 1;
                            existing.Value["LeaseUntil"] = notification["LeaseUntil"];
                            try
                            {
                                await tableClient.UpdateEntityAsync(
                                    existing.Value, existing.Value.ETag, TableUpdateMode.Replace);
                                var acquired = await ReadClaimWithTransientRetriesAsync(tableClient, notification);
                                if (acquired.GetString("State") == "Pending" &&
                                    acquired.GetString("Owner") == notification.GetString("Owner"))
                                {
                                    notification.ETag = acquired.ETag;
                                    if (acquired.TryGetValue("Attempts", out var acquiredAttempts))
                                    {
                                        notification["Attempts"] = acquiredAttempts;
                                    }
                                    return true;
                                }
                            }
                            catch (RequestFailedException updateError) when (updateError.Status == 412)
                            {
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
                            catch (RequestFailedException updateError) when (updateError.Status == 412)
                            {
                            }
                            continue;
                        }
                        return false;
                    }
                    catch (RequestFailedException readError) when (readError.Status == 404)
                    {
                        continue;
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
        /// Retries transient confirmation reads without sending before ownership is verified.
        /// </summary>
        private static async Task<TableEntity> ReadClaimWithTransientRetriesAsync(
            TableClient tableClient, TableEntity notification)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    return (await tableClient.GetEntityAsync<TableEntity>(
                        notification.PartitionKey, notification.RowKey)).Value;
                }
                catch (RequestFailedException error) when (
                    TableStorageErrors.IsTransient(error) && attempt + 1 < StorageRetryAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                }
            }

            return (await tableClient.GetEntityAsync<TableEntity>(
                notification.PartitionKey, notification.RowKey)).Value;
        }

        /// <summary>
        /// Persists a failed delivery as retryable or dead-lettered without replacing the original exception.
        /// </summary>
        private async Task<bool> MarkRetryableAsync(TableClient tableClient, TableEntity notification, Exception deliveryError)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    var current = await tableClient.GetEntityAsync<TableEntity>(notification.PartitionKey, notification.RowKey);
                    if (!current.Value.TryGetValue("Owner", out var owner) || !Equals(owner, notification["Owner"]))
                    {
                        return false;
                    }
                    if (current.Value.GetString("State") == "Failed")
                    {
                        return true;
                    }
                    string currentState = current.Value.GetString("State");
                    bool retryAbandonedClaim = currentState == "Abandoned" &&
                        IsDefinitiveDeliveryFailure(deliveryError);
                    if (currentState != "Pending" && !retryAbandonedClaim)
                    {
                        return false;
                    }
                    bool attemptsExhausted =
                        current.Value.TryGetValue("Attempts", out var attemptsValue) &&
                        attemptsValue is int attempts &&
                        attempts >= MaxDeliveryAttempts;
                    current.Value["State"] = attemptsExhausted ? "Failed" : "Retryable";
                    if (attemptsExhausted)
                    {
                        current.Value["FailureReason"] = deliveryError.Message;
                    }
                    current.Value.Remove("LeaseUntil");
                    await tableClient.UpdateEntityAsync(
                        current.Value, current.Value.ETag, TableUpdateMode.Replace);
                    return attemptsExhausted;
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    return false;
                }
                catch (RequestFailedException cleanupError) when (
                    cleanupError.Status == 412 && attempt + 1 < StorageRetryAttempts)
                {
                    continue;
                }
                catch (RequestFailedException cleanupError) when (cleanupError.Status == 412)
                {
                    _logger.LogError(cleanupError, "Could not mark moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    return false;
                }
                catch (RequestFailedException cleanupError)
                {
                    _logger.LogError(cleanupError, "Could not mark moderator delivery retryable after delivery error: {DeliveryError}", deliveryError.Message);
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// Records a permanent or exhausted email delivery failure in the notification table.
        /// </summary>
        private enum FailedDeliveryDisposition
        {
            RecordedPermanentFailure,
            RetryAbandonedClaim,
            NotRecorded
        }

        private async Task<FailedDeliveryDisposition> MarkFailedAsync(
            TableClient tableClient, TableEntity notification, Exception deliveryError)
        {
            for (int attempt = 0; attempt < StorageRetryAttempts; attempt++)
            {
                try
                {
                    var current = await ReadClaimWithTransientRetriesAsync(tableClient, notification);
                    if (!current.TryGetValue("Owner", out var owner) ||
                        !Equals(owner, notification["Owner"]))
                    {
                        return FailedDeliveryDisposition.NotRecorded;
                    }
                    string state = current.GetString("State");
                    if (state != "Pending" && state != "Abandoned")
                    {
                        return FailedDeliveryDisposition.NotRecorded;
                    }

                    bool retryAbandonedClaim = state == "Abandoned" &&
                        IsDefinitiveDeliveryFailure(deliveryError);
                    bool attemptsExhausted = current.TryGetValue("Attempts", out var attemptsValue) &&
                        attemptsValue is int attempts &&
                        attempts >= MaxDeliveryAttempts;
                    current["State"] = retryAbandonedClaim && !attemptsExhausted ? "Retryable" : "Failed";
                    current["FailureReason"] = deliveryError.Message;
                    current.Remove("LeaseUntil");
                    await tableClient.UpdateEntityAsync(current, current.ETag, TableUpdateMode.Replace);
                    return retryAbandonedClaim && !attemptsExhausted
                        ? FailedDeliveryDisposition.RetryAbandonedClaim
                        : FailedDeliveryDisposition.RecordedPermanentFailure;
                }
                catch (RequestFailedException error) when (error.Status == 412 && attempt + 1 < StorageRetryAttempts)
                {
                }
                catch (RequestFailedException error)
                {
                    _logger.LogError(error, "Could not record moderator delivery failure: {DeliveryError}", deliveryError.Message);
                    return FailedDeliveryDisposition.NotRecorded;
                }
                catch (Exception error)
                {
                    _logger.LogError(error, "Could not record moderator delivery failure: {DeliveryError}", deliveryError.Message);
                    return FailedDeliveryDisposition.NotRecorded;
                }
            }
            return FailedDeliveryDisposition.NotRecorded;
        }

        /// <summary>
        /// Identifies client-side AWS service failures that will not succeed if retried.
        /// </summary>
        private static bool IsPermanentDeliveryFailure(Exception error)
        {
            if (error is not Amazon.Runtime.AmazonServiceException serviceError)
            {
                return false;
            }

            int statusCode = (int)serviceError.StatusCode;
            string errorCode = serviceError.ErrorCode ?? string.Empty;
            if (IsAccountLevelDeliveryFailure(error))
            {
                return false;
            }
            return statusCode is >= 400 and < 500 and not (408 or 429) &&
                !errorCode.Contains("throttl", StringComparison.OrdinalIgnoreCase) &&
                !errorCode.Contains("timeout", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Identifies sender, authorization, or account configuration failures that require operator action.
        /// </summary>
        private static bool IsAccountLevelDeliveryFailure(Exception error)
        {
            if (error is not Amazon.Runtime.AmazonServiceException serviceError)
            {
                return false;
            }

            int statusCode = (int)serviceError.StatusCode;
            string errorCode = serviceError.ErrorCode ?? string.Empty;
            string message = serviceError.Message ?? string.Empty;
            if (statusCode is 401 or 403)
            {
                return true;
            }

            string combined = errorCode + " " + message;
            return combined.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("InvalidParameter", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("sender", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("sandbox", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("not verified", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("permission", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Identifies an explicit SES client rejection whose outcome is known to be unsuccessful.
        /// </summary>
        private static bool IsDefinitiveDeliveryFailure(Exception error) =>
            error is Amazon.Runtime.AmazonServiceException serviceError &&
            (int)serviceError.StatusCode is >= 400 and < 500 and not 408 &&
            !IsAccountLevelDeliveryFailure(error);

        /// <summary>
        /// Marks an email sent with an ETag condition; the Table Storage SDK retries transient failures.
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
                catch (RequestFailedException error) when (error.Status == 412)
                {
                    var current = await ReadClaimWithTransientRetriesAsync(tableClient, notification);
                    if (current.GetString("Owner") != notification.GetString("Owner"))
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
                }
            }
        }

        [Function("SendModeratorEmail")]
        [ExponentialBackoffRetry(MaxTriggerRetries, "00:00:10", "00:05:00")]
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
