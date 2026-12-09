using Amazon.SimpleEmail.Model;
using Azure;
using Azure.Data.Tables;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
        public void Run_AllowsBoundedRetriesBeyondDeliveryAttemptLimit()
        {
            var retryPolicy = typeof(SendModeratorEmail).GetMethod(nameof(SendModeratorEmail.Run))!
                .GetCustomAttributesData()
                .Single(attribute => attribute.AttributeType.Name == "ExponentialBackoffRetryAttribute");

            Assert.Equal(20, retryPolicy.ConstructorArguments[0].Value);
        }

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
                        location = new { id = "test-location", name = "MaST Center" }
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
        public async Task ProcessDocumentsAsync_SkipsDetectionWithoutLocationId()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    CreateTableClientMock().Object,
                    input,
                    new[] { new ModeratorEmailEntity("moderator@example.com") });

                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Never);
            }

            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_SkipsDetectionWithoutLocationAndContinuesBatch()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new { timestamp = DateTime.UtcNow }),
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    CreateTableClientMock().Object,
                    input,
                    new[] { new ModeratorEmailEntity("moderator@example.com") });

                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_RetriesTransientClaimConfirmationRead()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock(transientConfirmationReadFailures: 1);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") });

                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_RetriesTransientSentReconciliationRead()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock(markSentConflicts: 1, transientSentReadFailures: 1);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") });

                var claim = Assert.IsType<TableEntity>(
                    Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                var stored = (await table.Object.GetEntityAsync<TableEntity>(
                    claim.PartitionKey, claim.RowKey)).Value;
                Assert.Equal("Sent", stored.GetString("State"));
                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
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
                        location = new { id = "test-location", name = "MaST Center" },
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
                    location = new { id = "test-location", name = "Mast Center" }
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
                        location = new { id = "test-location", name = "Bush Point" }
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
            [InlineData(0, "rpi_mast_center", "MaST Center", 1)]
            [InlineData(45, "rpi_mast_center", "MaST Center", 1)]
            [InlineData(86400, "rpi_mast_center", "MaST Center", 2)]
            [InlineData(0, "rpi_bush_point", "Bush Point", 2)]
            public async Task ProcessDocumentsAsync_DeduplicatesByTimeAndLocation(
                int secondsLater, string secondLocationId, string secondLocationName, int expectedNotifications)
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
                            location = new { id = "rpi_mast_center", name = "MaST Center" },
                            comments = "AI: OrcaHello"
                        }),
                        JsonSerializer.SerializeToElement(new
                        {
                            timestamp = timestamp.AddSeconds(secondsLater),
                            location = new { id = secondLocationId, name = secondLocationName },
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
                            location = new { id = "test-location", name = "MaST Center" }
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

                    tableClientMock.Verify(x => x.UpdateEntityAsync(
                        It.Is<TableEntity>(entity => entity.GetString("State") == "Retryable"),
                        It.IsAny<ETag>(), TableUpdateMode.Replace, default),
                        reviewed ? Times.Never : Times.Once);
                    emailServiceMock.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(Task.CompletedTask);
                    input[0] = JsonSerializer.SerializeToElement(new
                    {
                        reviewed = false,
                        timestamp,
                        location = new { id = "test-location", name = "MaST Center" }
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
                            location = new { id = "test-location", name = "MaST Center" }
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

            // Cleanup retries ETag conflicts and preserves the delivery exception.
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
                    var table = CreateTableClientMock(retryableStateConflicts: 1);
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { id = "test-location", name = "MaST Center" }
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

            // An ETag conflict recording success must not resend the email.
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
                    var table = CreateTableClientMock(markSentConflicts: 1);
                    var input = new[] { JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow, location = new { id = "test-location", name = "MaST Center" }
                    }) };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                    table.Verify(x => x.UpdateEntityAsync(
                        It.IsAny<TableEntity>(), It.IsAny<ETag>(), TableUpdateMode.Replace, default), Times.Exactly(2));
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
                            location = new { id = "test-location", name = "MaST Center" }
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

        [Fact]
        public async Task ProcessDocumentsAsync_FailsTriggerForAccountLevelEmailErrors()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .ThrowsAsync(new Amazon.Runtime.AmazonServiceException("The sender address is not verified.")
                    {
                        StatusCode = System.Net.HttpStatusCode.BadRequest,
                        ErrorCode = "MessageRejected"
                    });
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock();
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                var error = await Assert.ThrowsAsync<Amazon.Runtime.AmazonServiceException>(() =>
                    function.ProcessDocumentsAsync(
                        table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") }));

                Assert.Contains("not verified", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_RecordsPermanentEmailFailures()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .ThrowsAsync(new Amazon.Runtime.AmazonServiceException("Message rejected.")
                    {
                        StatusCode = System.Net.HttpStatusCode.BadRequest
                    });
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock();
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };
                var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };

                await function.ProcessDocumentsAsync(table.Object, input, recipients);
                await function.ProcessDocumentsAsync(table.Object, input, recipients);

                var claim = Assert.IsType<TableEntity>(
                    Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                var stored = (await table.Object.GetEntityAsync<TableEntity>(
                    claim.PartitionKey, claim.RowKey)).Value;
                Assert.Equal("Failed", stored.GetString("State"));
                Assert.Equal("Message rejected.", stored.GetString("FailureReason"));
                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_PreservesPermanentDeliveryErrorWhenFailedStateCannotBeStored()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                    .ThrowsAsync(new Amazon.Runtime.AmazonServiceException("Recipient rejected.")
                    {
                        StatusCode = System.Net.HttpStatusCode.BadRequest
                    });
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock(permanentFailedStateFailures: 1);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                var error = await Assert.ThrowsAsync<Amazon.Runtime.AmazonServiceException>(() =>
                    function.ProcessDocumentsAsync(
                        table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") }));
                Assert.Equal("Recipient rejected.", error.Message);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_MarksSameOwnerAbandonedClaimSentAfterSuccessfulDelivery()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock(markSentConflicts: 1, abandonClaimOnSentConflict: true);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") });

                var claim = Assert.IsType<TableEntity>(
                    Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                var stored = (await table.Object.GetEntityAsync<TableEntity>(
                    claim.PartitionKey, claim.RowKey)).Value;
                Assert.Equal("Sent", stored.GetString("State"));
                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

        [Fact]
        public async Task ProcessDocumentsAsync_PreservesSentConflictRefreshEtag()
        {
            string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
            Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
            try
            {
                var email = new Mock<IEmailService>();
                email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                var table = CreateTableClientMock(markSentConflicts: 1);
                var input = new[]
                {
                    JsonSerializer.SerializeToElement(new
                    {
                        timestamp = DateTime.UtcNow,
                        location = new { id = "test-location", name = "MaST Center" }
                    })
                };

                await function.ProcessDocumentsAsync(
                    table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") });

                var claim = Assert.IsType<TableEntity>(
                    Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                var stored = (await table.Object.GetEntityAsync<TableEntity>(
                    claim.PartitionKey, claim.RowKey)).Value;
                Assert.Equal("Sent", stored.GetString("State"));
                email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
            }
            finally
            {
                Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
            }
        }

            [Fact]
            public async Task ProcessDocumentsAsync_DeadLettersAfterMaximumDeliveryAttempts()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .ThrowsAsync(new InvalidOperationException("Temporary delivery failure."));
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock();
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };

                    for (int attempt = 1; attempt < 5; attempt++)
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            function.ProcessDocumentsAsync(table.Object, input, recipients));
                    }
                    var claim = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    var beforeFinalAttempt = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    Assert.Equal(4, beforeFinalAttempt.GetInt32("Attempts"));
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);

                    var stored = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    Assert.Equal("Failed", stored.GetString("State"));
                    Assert.Equal(5, stored.GetInt32("Attempts"));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(5));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // An expired pending claim is quarantined so later recipients are not blocked or resent.
            [Fact]
            public async Task ProcessDocumentsAsync_QuarantinesAbandonedClaimAndContinuesRecipients()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(abandonedEmail: "first@example.com");
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    var recipients = new[]
                    {
                        new ModeratorEmailEntity("first@example.com"),
                        new ModeratorEmailEntity("second@example.com")
                    };

                    await function.ProcessDocumentsAsync(table.Object, input, recipients);

                    email.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                        request => request.Destination.ToAddresses.Contains("first@example.com"))), Times.Never);
                    email.Verify(x => x.SendEmailAsync(It.Is<SendEmailRequest>(
                        request => request.Destination.ToAddresses.Contains("second@example.com"))), Times.Once);
                    var claim = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    string firstRecipientRowKey = claim.RowKey[..claim.RowKey.LastIndexOf('-')] + "-" +
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("first@example.com")));
                    var abandoned = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, firstRecipientRowKey)).Value;
                    Assert.Equal("Abandoned", abandoned.GetString("State"));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            [Fact]
            public async Task ProcessDocumentsAsync_RetriesAbandonedClaimOnceOnLaterInvocation()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(abandonedEmail: "moderator@example.com");
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };

                    await function.ProcessDocumentsAsync(table.Object, input, recipients);
                    await function.ProcessDocumentsAsync(table.Object, input, recipients);

                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                    var claim = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    var stored = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    Assert.Equal("Sent", stored.GetString("State"));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            [Fact]
            public async Task ProcessDocumentsAsync_RetriesDefinitivelyRejectedAbandonedClaim()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var table = CreateTableClientMock();
                    var email = new Mock<IEmailService>();
                    int sendAttempts = 0;
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .Returns(async () =>
                        {
                            if (sendAttempts++ > 0)
                            {
                                return;
                            }
                            var claim = Assert.IsType<TableEntity>(
                                Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                            var current = (await table.Object.GetEntityAsync<TableEntity>(
                                claim.PartitionKey, claim.RowKey)).Value;
                            current["State"] = "Abandoned";
                            current.Remove("LeaseUntil");
                            await table.Object.UpdateEntityAsync(current, current.ETag, TableUpdateMode.Replace);
                            throw new Amazon.Runtime.AmazonServiceException("Message rejected.")
                            {
                                StatusCode = System.Net.HttpStatusCode.BadRequest
                            };
                        });
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    var recipients = new[] { new ModeratorEmailEntity("moderator@example.com") };

                    await Assert.ThrowsAsync<Amazon.Runtime.AmazonServiceException>(() =>
                        function.ProcessDocumentsAsync(table.Object, input, recipients));
                    var claimEntity = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    var retryable = (await table.Object.GetEntityAsync<TableEntity>(
                        claimEntity.PartitionKey, claimEntity.RowKey)).Value;
                    Assert.Equal("Retryable", retryable.GetString("State"));

                    await function.ProcessDocumentsAsync(table.Object, input, recipients);

                    var sent = (await table.Object.GetEntityAsync<TableEntity>(
                        claimEntity.PartitionKey, claimEntity.RowKey)).Value;
                    Assert.Equal("Sent", sent.GetString("State"));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Exactly(2));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Permanent cleanup failures do not replace the original email delivery error.
            [Fact]
            public async Task ProcessDocumentsAsync_PreservesDeliveryErrorWhenCleanupIsPermanentlyRejected()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()))
                        .ThrowsAsync(new InvalidOperationException("Delivery failed."));
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(permanentRetryableStateFailures: 1);
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };

                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(
                            table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") }));
                    Assert.Equal("Delivery failed.", error.Message);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // A stale sender cannot overwrite a claim acquired after the email was delivered.
            [Fact]
            public async Task ProcessDocumentsAsync_DoesNotOverwriteReacquiredClaimAfterDelivery()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(loseOwnershipOnMarkSent: true);
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    const string recipient = "moderator@example.com";
                    await function.ProcessDocumentsAsync(
                        table.Object, input, new[] { new ModeratorEmailEntity(recipient) });

                    var claim = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    var current = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    Assert.Equal("replacement-owner", current.GetString("Owner"));
                    Assert.Equal("Pending", current.GetString("State"));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // A conflict after a committed claim insert belongs to the same sending invocation.
            [Fact]
            public async Task ProcessDocumentsAsync_RecoversClaimAfterInsertResponseIsLost()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(loseFirstAddResponse: true);
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };
                    await function.ProcessDocumentsAsync(
                        table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") });

                    var claim = Assert.IsType<TableEntity>(
                        Mock.Get(table.Object).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
                    var current = (await table.Object.GetEntityAsync<TableEntity>(
                        claim.PartitionKey, claim.RowKey)).Value;
                    Assert.Equal("Sent", current.GetString("State"));
                    Assert.Equal(claim.GetString("Owner"), current.GetString("Owner"));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Once);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // An unresolved claim owned by another invocation must fail the batch for retry.
            [Fact]
            public async Task ProcessDocumentsAsync_UnresolvedForeignClaimFailsBatch()
            {
                string? previousSenderEmail = Environment.GetEnvironmentVariable("SenderEmail");
                Environment.SetEnvironmentVariable("SenderEmail", "sender@example.com");
                try
                {
                    var email = new Mock<IEmailService>();
                    email.Setup(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>())).Returns(Task.CompletedTask);
                    var function = new SendModeratorEmail(Mock.Of<ILogger<SendModeratorEmail>>(), email.Object);
                    var table = CreateTableClientMock(foreignPendingClaim: true);
                    var input = new[]
                    {
                        JsonSerializer.SerializeToElement(new
                        {
                            reviewed = false,
                            timestamp = DateTime.UtcNow,
                            location = new { id = "test-location", name = "MaST Center" }
                        })
                    };

                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        function.ProcessDocumentsAsync(
                            table.Object, input, new[] { new ModeratorEmailEntity("moderator@example.com") })
                            .WaitAsync(TimeSpan.FromSeconds(10)));
                    email.Verify(x => x.SendEmailAsync(It.IsAny<SendEmailRequest>()), Times.Never);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SenderEmail", previousSenderEmail);
                }
            }

            // Simulates persisted notification records without contacting Azure Table Storage.
            private static Mock<TableClient> CreateTableClientMock(
                int retryableStateConflicts = 0,
                int markSentConflicts = 0,
                int permanentFailedStateFailures = 0,
                int permanentRetryableStateFailures = 0,
                int transientConfirmationReadFailures = 0,
                int transientSentReadFailures = 0,
                string? abandonedEmail = null,
                bool loseOwnershipOnMarkSent = false,
                bool loseFirstAddResponse = false,
                bool foreignPendingClaim = false,
                bool abandonClaimOnSentConflict = false)
            {
                var notifications = new ConcurrentDictionary<string, TableEntity>();
                var tableClientMock = new Mock<TableClient>();
                string? abandonedRowKeySuffix = abandonedEmail == null
                    ? null
                    : "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(abandonedEmail)));
                bool abandonedClaimSeeded = false;
                bool sentConflictNeedsReconciliation = false;
                static TableEntity Copy(TableEntity source)
                {
                    var copy = new TableEntity(source.PartitionKey, source.RowKey) { ETag = source.ETag };
                    foreach (var property in source)
                    {
                        if (property.Key != "PartitionKey" && property.Key != "RowKey" && property.Key != "Timestamp")
                        {
                            copy[property.Key] = property.Value;
                        }
                    }
                    return copy;
                }
                tableClientMock.Setup(x => x.AddEntityAsync(It.IsAny<TableEntity>(), default))
                    .ReturnsAsync((TableEntity entity, CancellationToken token) =>
                    {
                        if (!abandonedClaimSeeded &&
                            abandonedRowKeySuffix != null &&
                            entity.RowKey.EndsWith(abandonedRowKeySuffix, StringComparison.Ordinal))
                        {
                            var abandoned = Copy(entity);
                            abandoned["State"] = "Pending";
                            abandoned["Owner"] = "interrupted-owner";
                            abandoned["LeaseUntil"] = DateTimeOffset.UtcNow.AddMinutes(-1);
                            abandoned.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                            notifications.TryAdd(entity.RowKey, abandoned);
                            abandonedClaimSeeded = true;
                        }
                        if (foreignPendingClaim)
                        {
                            var foreign = Copy(entity);
                            foreign["State"] = "Pending";
                            foreign["Owner"] = "foreign-owner";
                            foreign["LeaseUntil"] = DateTimeOffset.UtcNow.AddMinutes(5);
                            foreign.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                            notifications.TryAdd(entity.RowKey, foreign);
                            foreignPendingClaim = false;
                            throw new RequestFailedException(409, "Conflict");
                        }
                        if (loseFirstAddResponse)
                        {
                            var committed = Copy(entity);
                            committed.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                            notifications.TryAdd(entity.RowKey, committed);
                            loseFirstAddResponse = false;
                            throw new RequestFailedException(409, "Conflict after committed insert");
                        }
                        var stored = Copy(entity);
                        stored.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                        if (!notifications.TryAdd(entity.RowKey, stored))
                        {
                            throw new RequestFailedException(409, "Conflict");
                        }
                        return Mock.Of<Response>();
                    });
                tableClientMock.Setup(x => x.GetEntityAsync<TableEntity>(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), default))
                    .ReturnsAsync((string partitionKey, string rowKey, IEnumerable<string> select, CancellationToken token) =>
                    {
                        if (transientConfirmationReadFailures > 0 &&
                            notifications.TryGetValue(rowKey, out _))
                        {
                            transientConfirmationReadFailures--;
                            throw new RequestFailedException(503, "Storage unavailable");
                        }
                        if (sentConflictNeedsReconciliation && transientSentReadFailures > 0)
                        {
                            sentConflictNeedsReconciliation = false;
                            transientSentReadFailures--;
                            throw new RequestFailedException(503, "Storage unavailable");
                        }
                        if (!notifications.TryGetValue(rowKey, out var entity))
                        {
                            throw new RequestFailedException(404, "Not found");
                        }
                        return Response.FromValue(Copy(entity), Mock.Of<Response>());
                    });
                tableClientMock.Setup(x => x.UpdateEntityAsync(
                    It.IsAny<TableEntity>(), It.IsAny<ETag>(), TableUpdateMode.Replace, default))
                    .ReturnsAsync((TableEntity entity, ETag etag, TableUpdateMode mode, CancellationToken token) =>
                    {
                        if (entity.GetString("State") == "Retryable" && retryableStateConflicts-- > 0)
                        {
                            throw new RequestFailedException(412, "Precondition failed");
                        }
                        if (entity.GetString("State") == "Retryable" && permanentRetryableStateFailures-- > 0)
                        {
                            throw new RequestFailedException(403, "Forbidden");
                        }
                        if (entity.GetString("State") == "Failed" && permanentFailedStateFailures-- > 0)
                        {
                            throw new RequestFailedException(403, "Forbidden");
                        }
                        if (entity.GetString("State") == "Sent" && markSentConflicts > 0)
                        {
                            markSentConflicts--;
                            if (notifications.TryGetValue(entity.RowKey, out var currentClaim))
                            {
                                var concurrentUpdate = Copy(currentClaim);
                                concurrentUpdate.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                                if (abandonClaimOnSentConflict)
                                {
                                    concurrentUpdate["State"] = "Abandoned";
                                    concurrentUpdate.Remove("LeaseUntil");
                                }
                                notifications[entity.RowKey] = concurrentUpdate;
                            }
                            sentConflictNeedsReconciliation = true;
                            throw new RequestFailedException(412, "Precondition failed");
                        }
                        if (loseOwnershipOnMarkSent && entity.GetString("State") == "Sent")
                        {
                            if (notifications.TryGetValue(entity.RowKey, out var pendingClaim))
                            {
                                var replacement = Copy(pendingClaim);
                                replacement["Owner"] = "replacement-owner";
                                replacement.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                                notifications[entity.RowKey] = replacement;
                            }
                            loseOwnershipOnMarkSent = false;
                            throw new RequestFailedException(412, "Precondition failed");
                        }
                        lock (notifications)
                        {
                            if (!notifications.TryGetValue(entity.RowKey, out var current) || current.ETag != etag)
                            {
                                throw new RequestFailedException(412, "Precondition failed");
                            }
                            var stored = Copy(entity);
                            stored.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                            notifications[entity.RowKey] = stored;
                            entity.ETag = stored.ETag;
                        }
                        return Mock.Of<Response>();
                    });
                return tableClientMock;
            }
    }
}
