using Amazon.SimpleEmail.Model;
using Azure;
using Azure.Data.Tables;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Moq;
using NotificationSystem.Models;
using NotificationSystem.Utilities;
using System.Text.Json;

namespace NotificationSystem.Tests.Integration
{
    [Collection(SenderEmailTestCollection.Name)]
    public class SendModeratorEmailIntegrationTests
    {
        [Fact]
        public async Task ProcessDocumentsAsync_SendsEmail_ForUnreviewedDetection()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

            try
            {
                var emailServiceMock = new Mock<IEmailService>();
                emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .Returns(Task.CompletedTask);

                var loggerMock = new Mock<ILogger<SendModeratorEmail>>();
                var function = new SendModeratorEmail(loggerMock.Object, emailServiceMock.Object);

                var input = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        reviewed = false,
                        timestamp = DateTime.UtcNow,
                        location = new { name = "MaST Center" }
                    })
                };
                var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };

                await function.ProcessDocumentsAsync(CreateTableClientMock().Object, input, recipients);

                emailServiceMock.Verify(
                    x => x.SendEmailAsync(It.Is<SendEmailRequest>(request =>
                        request.Source == "sender@example.com" &&
                        request.Destination.ToAddresses.Contains("moderator@example.com") &&
                        request.Message.Subject.Data.Contains("MaST Center"))),
                    Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_SendsEmail_ForUnreviewedDetectionWithCategory()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

            try
            {
                var emailServiceMock = new Mock<IEmailService>();
                emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .Returns(Task.CompletedTask);

                var loggerMock = new Mock<ILogger<SendModeratorEmail>>();
                var function = new SendModeratorEmail(loggerMock.Object, emailServiceMock.Object);

                var input = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        reviewed = false,
                        timestamp = DateTime.UtcNow,
                        location = new { name = "MaST Center" },
                        comments = "AI: humpback and vessel"
                    })
                };
                var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };

                await function.ProcessDocumentsAsync(CreateTableClientMock().Object, input, recipients);

                emailServiceMock.Verify(
                    x => x.SendEmailAsync(It.Is<SendEmailRequest>(request =>
                        request.Source == "sender@example.com" &&
                        request.Destination.ToAddresses.Contains("moderator@example.com") &&
                        request.Message.Subject.Data.Contains("MaST Center") &&
                        request.Message.Body.Html.Data.Contains("humpback"))),
                    Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_DoesNotSendEmail_WhenAllReviewed()
        {
            var emailServiceMock = new Mock<IEmailService>();
            emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                .Returns(Task.CompletedTask);

            var loggerMock = new Mock<ILogger<SendModeratorEmail>>();
            var function = new SendModeratorEmail(loggerMock.Object, emailServiceMock.Object);

            var input = new List<JsonElement>
            {
                JsonSerializer.SerializeToElement(new
                {
                    reviewed = true,
                    timestamp = DateTime.UtcNow,
                    location = new { name = "Mast Center" }
                })
            };
            var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };

            await function.ProcessDocumentsAsync(CreateTableClientMock().Object, input, recipients);

            emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Never);
        }

        [Fact]
        public async Task ProcessDocumentsAsync_SendsEmail_WhenReviewedFieldMissing()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

            try
            {
                var emailServiceMock = new Mock<IEmailService>();
                emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .Returns(Task.CompletedTask);

                var loggerMock = new Mock<ILogger<SendModeratorEmail>>();
                var function = new SendModeratorEmail(loggerMock.Object, emailServiceMock.Object);

                var input = new List<JsonElement>
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { name = "Bush Point" }
                    })
                };
                var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };

                await function.ProcessDocumentsAsync(CreateTableClientMock().Object, input, recipients);

                emailServiceMock.Verify(
                    x => x.SendEmailAsync(It.Is<SendEmailRequest>(request =>
                        request.Source == "sender@example.com" &&
                        request.Destination.ToAddresses.Contains("moderator@example.com") &&
                        request.Message.Subject.Data.Contains("Bush Point"))),
                    Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

            // Verifies that duplicate detections are suppressed without dropping distinct minutes or locations.
            [Theory]
            [InlineData(0, "MaST Center", 1)]
            [InlineData(45, "MaST Center", 1)]
            [InlineData(60, "MaST Center", 2)]
            [InlineData(86400, "MaST Center", 2)]
            [InlineData(0, "Bush Point", 2)]
            public async Task ProcessDocumentsAsync_DeduplicatesByMinuteAndLocation(
                int secondsLater, string secondLocation, int expectedNotifications)
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

                try
                {
                    var emailServiceMock = new Mock<IEmailService>();
                    emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(Task.CompletedTask);
                    var logger = Mock.Of<ILogger<SendModeratorEmail>>();
                    var tableClientMock = CreateTableClientMock();
                    var timestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                    var input = new List<JsonElement>
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp,
                            location = new { name = "MaST Center" },
                            comments = "AI: OrcaHello"
                        }),
                        JsonSerializer.SerializeToElement(new
                        {
                            timestamp = timestamp.AddSeconds(secondsLater),
                            location = new { name = secondLocation },
                            comments = "AI: PODS-AI"
                        })
                    };
                    var recipients = new List<ModeratorEmailEntity>
                    {
                        new("first@example.com"), new("second@example.com")
                    };
                    var function = new SendModeratorEmail(logger, emailServiceMock.Object);

                    await function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);

                    foreach (var recipient in recipients)
                    {
                        emailServiceMock.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                            request => request.Destination.ToAddresses.Contains(recipient.Email))),
                            Times.Exactly(expectedNotifications));
                    }

                    // A new function instance must also suppress duplicates arriving in later batches.
                    var nextFunction = new SendModeratorEmail(logger, emailServiceMock.Object);
                    await nextFunction.ProcessDocumentsAsync(tableClientMock.Object, input.AsEnumerable().Reverse().ToList(), recipients);

                    emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()),
                        Times.Exactly(expectedNotifications * recipients.Count));
                    tableClientMock.Verify(x => x.DeleteEntityAsync(
                        It.IsAny<string>(), It.IsAny<string>(), default, default), Times.Never);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Failed sends and reviewed-only batches must not prevent a later notification.
            [Theory]
            [InlineData(true)]
            [InlineData(false)]
            public async Task ProcessDocumentsAsync_DoesNotSuppressUnsentNotifications(bool reviewed)
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

                try
                {
                    var emailServiceMock = new Mock<IEmailService>();
                    emailServiceMock.SetupSequence(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .ThrowsAsync(new InvalidOperationException("Email delivery failed."))
                        .Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), emailServiceMock.Object);
                    var tableClientMock = CreateTableClientMock();
                    var timestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                    var input = new List<JsonElement>
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed,
                            timestamp,
                            location = new { name = "MaST Center" }
                        })
                    };
                    var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };

                    if (reviewed)
                    {
                        await function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);
                        emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Never);
                    }
                    else
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients));
                    }

                    tableClientMock.Verify(x => x.DeleteEntityAsync(
                        It.IsAny<string>(), It.IsAny<string>(), default, default),
                        reviewed ? Times.Never : Times.Once);
                    emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(Task.CompletedTask);
                    input[0] = JsonSerializer.SerializeToElement(new
                    {
                        reviewed = false,
                        timestamp,
                        location = new { name = "MaST Center" }
                    });

                    await function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);

                    emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()),
                        Times.Exactly(reviewed ? 1 : 2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Overlapping invocations must not both send the same notification.
            [Fact]
            public async Task ProcessDocumentsAsync_SuppressesConcurrentDuplicates()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                try
                {
                    var emailServiceMock = new Mock<IEmailService>();
                    emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(() =>
                        {
                            sending.TrySetResult();
                            return release.Task;
                        });
                    var logger = Mock.Of<ILogger<SendModeratorEmail>>();
                    var tableClientMock = CreateTableClientMock();
                    var input = new List<JsonElement>
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { name = "MaST Center" }
                        })
                    };
                    var recipients = new List<ModeratorEmailEntity> { new("moderator@example.com") };
                    var first = new SendModeratorEmail(logger, emailServiceMock.Object);
                    var second = new SendModeratorEmail(logger, emailServiceMock.Object);
                    var firstSend = first.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);
                    await sending.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    try
                    {
                        await second.ProcessDocumentsAsync(tableClientMock.Object, input, recipients)
                            .WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        release.TrySetResult();
                    }

                    await firstSend;
                    emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                }
                finally
                {
                    release.TrySetResult();
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Retrying a failed recipient must not resend to a successful recipient.
            [Fact]
            public async Task ProcessDocumentsAsync_RetriesOnlyFailedRecipients()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");

                try
                {
                    var emailServiceMock = new Mock<IEmailService>();
                    emailServiceMock.SetupSequence(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(Task.CompletedTask)
                        .ThrowsAsync(new InvalidOperationException("Email delivery failed."))
                        .Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), emailServiceMock.Object);
                    var tableClientMock = CreateTableClientMock();
                    var input = new List<JsonElement>
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { name = "MaST Center" }
                        })
                    };
                    var recipients = new List<ModeratorEmailEntity>
                    {
                        new("first@example.com"), new("second@example.com")
                    };

                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients));
                    await function.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);

                    emailServiceMock.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                        request => request.Destination.ToAddresses.Contains("first@example.com"))), Times.Once);
                    emailServiceMock.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                        request => request.Destination.ToAddresses.Contains("second@example.com"))), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Simulates persisted notification records without contacting Azure Table Storage.
            private static Mock<TableClient> CreateTableClientMock()
            {
                var notifications = new ConcurrentDictionary<string, TableEntity>();
                var tableClientMock = new Mock<TableClient>();
                tableClientMock.Setup(x => x.AddEntityAsync(It.IsAny<TableEntity>(), default))
                    .ReturnsAsync((TableEntity entity, CancellationToken token) =>
                    {
                        if (!notifications.TryAdd(entity.RowKey, entity))
                        {
                            throw new RequestFailedException(409, "Conflict");
                        }

                        return Mock.Of<Response>();
                    });
                tableClientMock.Setup(x => x.DeleteEntityAsync(
                    "ModeratorNotification", It.IsAny<string>(), default, default))
                    .Callback<string, string, ETag, CancellationToken>((partitionKey, rowKey, etag, token) =>
                        notifications.TryRemove(rowKey, out _))
                    .ReturnsAsync(Mock.Of<Response>());
                return tableClientMock;
            }
    }
}
