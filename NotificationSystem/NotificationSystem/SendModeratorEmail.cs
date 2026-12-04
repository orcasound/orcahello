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
                            ["Owner"] = Guid.NewGuid().ToString()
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
                            await ReleaseClaimAsync(tableClient, notification, deliveryError);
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

        // Wait for an in-flight claim to complete or be released, rather than treating it as sent.
        private static async Task<bool> TryClaimAsync(TableClient tableClient, TableEntity notification)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    await tableClient.AddEntityAsync(notification);
                    return true;
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    try
                    {
                        var existing = await tableClient.GetEntityAsync<TableEntity>(notification.PartitionKey, notification.RowKey);
                        if (!existing.Value.TryGetValue("State", out var state) || (string)state == "Sent")
                        {
                            return false;
                        }
                    }
                    catch (RequestFailedException readError) when (readError.Status == 404)
                    {
                        continue;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
            throw new InvalidOperationException("Notification claim is still pending; retry the batch.");
        }

        // Retry transient cleanup failures without replacing the original delivery exception.
        private async Task ReleaseClaimAsync(TableClient tableClient, TableEntity notification, Exception deliveryError)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var current = await tableClient.GetEntityAsync<TableEntity>(notification.PartitionKey, notification.RowKey);
                    if (!current.Value.TryGetValue("Owner", out var owner) || !Equals(owner, notification["Owner"]))
                    {
                        return;
                    }
                    await tableClient.DeleteEntityAsync(notification.PartitionKey, notification.RowKey, current.Value.ETag);
                    return;
                }
                catch (RequestFailedException ex) when (ex.Status == 404 || ex.Status == 412)
                {
                    return;
                }
                catch (Exception cleanupError) when (TableStorageRetry.IsTransient(cleanupError) && attempt < 4)
                {
                    _logger.LogError(cleanupError, "Failed to release notification claim after delivery error: {DeliveryError}", deliveryError.Message);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt + 1, 30)));
                }
                catch (Exception cleanupError)
                {
                    _logger.LogError(cleanupError, "Notification claim cleanup failed permanently or exhausted retries; preserving delivery failure");
                    return;
                }
            }
        }

        // Retry transient state update failures without sending a second email.
        private async Task MarkSentAsync(TableClient tableClient, TableEntity notification)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await tableClient.UpsertEntityAsync(notification, TableUpdateMode.Replace);
                    return;
                }
                catch (Exception error) when (TableStorageRetry.IsTransient(error) && attempt < 4)
                {
                    _logger.LogError(error, "Failed to record successful moderator email delivery");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt + 1, 30)));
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
