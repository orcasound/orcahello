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
using System.Globalization;
using System.Linq;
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
                string timeStamp = documentTimeStamp.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                string locationKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(location ?? string.Empty)));
                string notificationKey = $"{timeStamp}-{locationKey}";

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
                    await timeConstraint;
                    string recipientKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(emailEntity.Email)));
                    var notification = new TableEntity("ModeratorNotification", $"{notificationKey}-{recipientKey}");
                    try
                    {
                        await tableClient.AddEntityAsync(notification);
                    }
                    catch (RequestFailedException ex) when (ex.Status == 409)
                    {
                        continue;
                    }

                    try
                    {
                        var email = EmailHelpers.CreateEmail(Environment.GetEnvironmentVariable("SenderEmail"),
                            emailEntity.Email, emailSubject, body);
                        await _emailService.SendEmailAsync(email);
                    }
                    catch
                    {
                        await tableClient.DeleteEntityAsync(notification.PartitionKey, notification.RowKey);
                        throw;
                    }
                }
            }
        }

        [Function("SendModeratorEmail")]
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
