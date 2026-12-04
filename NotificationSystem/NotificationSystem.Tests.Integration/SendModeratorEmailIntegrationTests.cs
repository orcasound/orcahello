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

            // Verifies that duplicate detections are suppressed without dropping distinct times or locations.
            [Theory]
            [InlineData(0, "MaST Center", 1)]
            [InlineData(45, "MaST Center", 2)]
            [InlineData(86400, "MaST Center", 2)]
            [InlineData(0, "Bush Point", 2)]
            public async Task ProcessDocumentsAsync_DeduplicatesByTimeAndLocation(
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
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), default), Times.Never);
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
                        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), default),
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

                    var secondSend = second.ProcessDocumentsAsync(tableClientMock.Object, input, recipients);
                    release.TrySetResult();
                    await firstSend;
                    await secondSend.WaitAsync(TimeSpan.FromSeconds(5));
                    emailServiceMock.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                }
                finally
                {
                    release.TrySetResult();
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // A concurrent invocation must retry after the first delivery fails.
            [Fact]
            public async Task ProcessDocumentsAsync_ConcurrentFailureReleasesClaim()
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    var email = new Mock<IEmailService>();
                    int attempts = 0;
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(async () =>
                    {
                        if (Interlocked.Increment(ref attempts) == 1)
                        {
                            sending.SetResult();
                            await release.Task;
                            throw new InvalidOperationException("Delivery failed.");
                        }
                    });
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock();
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { id = "hydrophone", name = "MaST Center" }
                    }) };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };
                    var first = function.ProcessDocumentsAsync(table.Object, input, recipients);
                    await sending.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var second = function.ProcessDocumentsAsync(table.Object, input, recipients);
                    release.SetResult();
                    await Assert.ThrowsAsync<InvalidOperationException>(() => first);
                    await second.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(2, attempts);
                }
                finally
                {
                    release.TrySetResult();
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Location IDs remain stable when display names differ across models.
            [Fact]
            public async Task ProcessDocumentsAsync_UsesLocationIdInsteadOfName()
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock();
                    var timestamp = DateTime.UtcNow;
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };
                    var first = JsonSerializer.SerializeToElement(new { timestamp, location = new { id = "one", name = "Old name" } });
                    var duplicate = JsonSerializer.SerializeToElement(new { timestamp, location = new { id = "one", name = "New name" } });
                    var other = JsonSerializer.SerializeToElement(new { timestamp, location = new { id = "two", name = "Old name" } });
                    await function.ProcessDocumentsAsync(table.Object, new[] { first }, recipients);
                    await function.ProcessDocumentsAsync(table.Object, new[] { duplicate, other }, recipients);
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Cleanup retries transient storage failures and preserves the delivery exception.
            [Fact]
            public async Task ProcessDocumentsAsync_RetriesClaimCleanup()
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.SetupSequence(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .ThrowsAsync(new InvalidOperationException("Delivery failed."))
                        .Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(cleanupFailures: 1);
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { name = "MaST Center" }
                    }) };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(table.Object, input, recipients));
                    Assert.Equal("Delivery failed.", error.Message);
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // A transient failure recording success must not resend the email.
            [Fact]
            public async Task ProcessDocumentsAsync_RetriesRecordingSuccess()
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(markSentFailures: 1);
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { name = "MaST Center" }
                    }) };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                }
                finally
                {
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

            // Mutations to inserted or retrieved objects do not alter persisted state.
            [Fact]
            public async Task TableClientMock_StoresSnapshots()
            {
                var table = CreateTableClientMock(markSentFailures: 1);
                var entity = new TableEntity("ModeratorNotification", "snapshot") { ["State"] = "Pending" };
                await table.Object.AddEntityAsync(entity);
                entity["State"] = "Sent";
                await Assert.ThrowsAsync<RequestFailedException>(() => table.Object.UpsertEntityAsync(entity, TableUpdateMode.Replace));
                var stored = (await table.Object.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value;
                Assert.Equal("Pending", stored.GetString("State"));
                stored["State"] = "Sent";
                Assert.Equal("Pending", (await table.Object.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value.GetString("State"));
                await table.Object.UpsertEntityAsync(entity, TableUpdateMode.Replace);
                Assert.Equal("Sent", (await table.Object.GetEntityAsync<TableEntity>(entity.PartitionKey, entity.RowKey)).Value.GetString("State"));
            }

            // Permanent cleanup failures preserve the original delivery error and do not hang.
            [Theory]
            [InlineData(400)]
            [InlineData(403)]
            public async Task ProcessDocumentsAsync_PreservesDeliveryErrorAfterPermanentCleanupFailure(int status)
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var deliveryError = new InvalidOperationException("Delivery failed.");
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).ThrowsAsync(deliveryError);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(cleanupError: new RequestFailedException(status, "Permanent failure"));
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { name = "MaST Center" }
                    }) };
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") })
                            .WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Same(deliveryError, error);
                    table.Verify(x => x.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), default), Times.Once);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Permanent success-state failures propagate without repeatedly writing or sending.
            [Theory]
            [InlineData(400)]
            [InlineData(403)]
            public async Task ProcessDocumentsAsync_PropagatesPermanentSuccessStateFailure(int status)
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var logger = new Mock<ILogger<SendModeratorEmail>>();
                    var function = new SendModeratorEmail(logger.Object, email.Object);
                    var table = CreateTableClientMock(markSentError: new RequestFailedException(status, "Permanent failure"));
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { name = "MaST Center" }
                    }) };
                    var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
                        function.ProcessDocumentsAsync(table.Object, input, new[]
                        {
                            new ModeratorEmailEntity("first@example.com"), new ModeratorEmailEntity("second@example.com")
                        })
                            .WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal(status, error.Status);
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(2));
                    table.Verify(x => x.UpsertEntityAsync(It.IsAny<TableEntity>(), TableUpdateMode.Replace, default), Times.Exactly(2));
                    logger.Verify(x => x.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                        It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // An abandoned first recipient must not prevent later recipients and detections from being sent.
            [Fact]
            public async Task ProcessDocumentsAsync_ContinuesPastAbandonedClaim()
            {
                var previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(abandonFirstClaim: true);
                    var timestamp = DateTime.UtcNow;
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new { timestamp, location = new { name = "MaST Center" } }),
                        JsonSerializer.SerializeToElement(new { timestamp = timestamp.AddSeconds(1), location = new { name = "MaST Center" } })
                    };
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(table.Object, input, new[]
                        {
                            new ModeratorEmailEntity("first@example.com"), new ModeratorEmailEntity("second@example.com")
                        }).WaitAsync(TimeSpan.FromSeconds(40)));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(3));
                    email.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                        request => request.Destination.ToAddresses.Contains("second@example.com"))), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Simulates persisted notification records without contacting Azure Table Storage.
            private static Mock<TableClient> CreateTableClientMock(int cleanupFailures = 0, int markSentFailures = 0,
                Exception? cleanupError = null, Exception? markSentError = null, bool abandonFirstClaim = false)
            {
                var notifications = new ConcurrentDictionary<string, TableEntity>();
                var tableClientMock = new Mock<TableClient>();
                // Table Storage does not retain references to entities owned by the caller.
                static TableEntity Copy(TableEntity entity)
                {
                    var copy = new TableEntity(entity.PartitionKey, entity.RowKey) { ETag = entity.ETag };
                    foreach (var property in entity)
                    {
                        copy[property.Key] = property.Value;
                    }
                    return copy;
                }
                tableClientMock.Setup(x => x.AddEntityAsync(It.IsAny<TableEntity>(), default))
                    .ReturnsAsync((TableEntity entity, CancellationToken token) =>
                    {
                        entity.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                        if (!notifications.TryAdd(entity.RowKey, Copy(entity)))
                        {
                            throw new RequestFailedException(409, "Conflict");
                        }

                        if (abandonFirstClaim && notifications.Count == 1)
                        {
                            throw new RequestFailedException(409, "Abandoned claim");
                        }
                        return Mock.Of<Response>();
                    });
                tableClientMock.Setup(x => x.DeleteEntityAsync(
                    "ModeratorNotification", It.IsAny<string>(), It.IsAny<ETag>(), default))
                    .Callback<string, string, ETag, CancellationToken>((partitionKey, rowKey, etag, token) =>
                    {
                        if (cleanupError != null)
                        {
                            throw cleanupError;
                        }
                        if (cleanupFailures-- > 0)
                        {
                            throw new RequestFailedException(503, "Storage unavailable");
                        }
                        if (notifications.TryGetValue(rowKey, out var existing) && existing.ETag == etag)
                        {
                            notifications.TryRemove(rowKey, out _);
                        }
                        else
                        {
                            throw new RequestFailedException(412, "Precondition failed");
                        }
                    })
                    .ReturnsAsync(Mock.Of<Response>());
                tableClientMock.Setup(x => x.GetEntityAsync<TableEntity>(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), default))
                    .ReturnsAsync((string partitionKey, string rowKey, IEnumerable<string> select, CancellationToken token) =>
                    {
                        if (!notifications.TryGetValue(rowKey, out var entity))
                        {
                            throw new RequestFailedException(404, "Not found");
                        }
                        return Response.FromValue(Copy(entity), Mock.Of<Response>());
                    });
                tableClientMock.Setup(x => x.UpsertEntityAsync(
                    It.IsAny<TableEntity>(), TableUpdateMode.Replace, default))
                    .ReturnsAsync((TableEntity entity, TableUpdateMode mode, CancellationToken token) =>
                    {
                        if (markSentError != null)
                        {
                            throw markSentError;
                        }
                        if (markSentFailures-- > 0)
                        {
                            throw new RequestFailedException(503, "Storage unavailable");
                        }
                        notifications[entity.RowKey] = Copy(entity);
                        return Mock.Of<Response>();
                    });
                return tableClientMock;
            }
    }
}
