using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using NotificationSystem.Models;
using NotificationSystem.Tests.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;

namespace NotificationSystem.Tests.Unit
{

    public class PostToOrcasiteTests
    {
        /// <summary>
        /// This test mocks the Orcasite API and verifies that a detection can be posted successfully.
        /// It also verifies that the mock HTTP client is actually called when processing documents.
        /// </summary>
        [Fact]
        public async Task PostToOrcasite_ProcessDocumentsAsync()
        {
            var mockOrcasiteLogger = new Mock<ILogger<OrcasiteHelper>>();
            var container = OrcasiteTestHelper.GetMockOrcasiteHelperWithRequestVerification(mockOrcasiteLogger.Object);
            List<JsonElement> documents = OrcasiteTestHelper.GetSampleOrcaHelloDetections();

            // Create a test configuration
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["CURRENT_EPOCH_START"] = "2025-10-12T14:23:00Z",
                    ["ORCASITE_APIKEY"] = "test-key",
                    ["ORCASITE_HOSTNAME"] = "beta.orcasound.net"
                })
                .Build();

            // Process it like the Azure function would.
            var mockFunctionLogger = new Mock<ILogger<PostToOrcasite>>();
            var postToOrcasite = new PostToOrcasite(container.Helper, mockFunctionLogger.Object, configuration);
            bool ok = await postToOrcasite.ProcessDocumentsAsync(documents, OrcasiteTestHelper.CreateTableClient());
            
            // Assert that the operation succeeded.
            Assert.True(ok, "PostToOrcasite.ProcessDocumentsAsync failed");
            
            // Verify that the expected number of HTTP calls were made (1 GET feeds + 1 POST detection).
            Assert.Equal(1, container.MockHttp.GetMatchCount(container.GetFeedsRequest));
            Assert.Equal(1, container.MockHttp.GetMatchCount(container.PostDetectionRequest));
        }

        // Feed metadata failures must fail the invocation so Cosmos retries the batch.
        [Fact]
        public async Task PostToOrcasite_RetriesWhenFeedMetadataIsUnavailable()
        {
            var function = CreateFunction(new CaptureHandler { FeedStatus = HttpStatusCode.ServiceUnavailable });
            var table = OrcasiteTestHelper.CreateTableClient();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                function.ProcessDocumentsAsync(OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table));

            Assert.Contains("feeds", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Mock.Get(table).Invocations);
        }

        // Distinct model reports share a record, while later updates retain their contents.
        [Fact]
        public async Task PostToOrcasite_DeduplicatesAcrossBatchesAndPreservesUpdates()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var duplicate = first.DeepClone();
            duplicate["id"] = "other-model";
            duplicate["location"]!["name"] = "Renamed";
            var later = first.DeepClone();
            later["timestamp"] = "2025-08-31T15:13:53.250261Z";
            var elsewhere = first.DeepClone();
            elsewhere["location"]!["id"] = "rpi_orcasound_lab";

            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(duplicate) }, table));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(duplicate), Element(later), Element(elsewhere) }, table));
            Assert.Equal(3, handler.Posts.Count);
            var initialKey = first["id"]!.GetValue<string>();
            Assert.Equal(initialKey, handler.Posts[0]["idempotency_key"]!.GetValue<string>());

            duplicate["reviewed"] = true;
            duplicate["comments"] = "Moderator update";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(duplicate) }, table));
            Assert.Equal(4, handler.Posts.Count);
            Assert.Equal(initialKey, handler.Posts[3]["idempotency_key"]!.GetValue<string>());
            Assert.Equal("Moderator update", handler.Posts[3]["description"]!.GetValue<string>());

            first["comments"] = "AI update";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(first) }, table));
            Assert.Equal(5, handler.Posts.Count);
            Assert.Equal("Moderator update", handler.Posts[4]["description"]!.GetValue<string>());
            first["reviewed"] = true;
            first["comments"] = "Original updated";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first) }, table));
            Assert.Equal(6, handler.Posts.Count);
            Assert.Equal("Original updated", handler.Posts[5]["description"]!.GetValue<string>());
        }

        // An older Cosmos snapshot must not overwrite a later posted update.
        [Fact]
        public async Task PostToOrcasite_IgnoresOlderSnapshots()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            first["_ts"] = 100;
            var newer = first.DeepClone();
            newer["_ts"] = 200;
            newer["reviewed"] = true;
            newer["comments"] = "Latest";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(newer), Element(first), Element(newer) }, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal("Latest", handler.Posts[1]["description"]!.GetValue<string>());
        }

        // A stale snapshot cannot replace the marker for the latest successful document version.
        [Fact]
        public async Task PostToOrcasite_DoesNotReplaceFingerprintWithStaleSnapshot()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            first["_ts"] = 100;
            var latest = first.DeepClone();
            latest["_ts"] = 300;
            latest["comments"] = "Latest";
            var stale = first.DeepClone();
            stale["_ts"] = 200;
            stale["comments"] = "Stale";

            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(latest), Element(stale), Element(latest) }, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal("Latest", handler.Posts[1]["description"]!.GetValue<string>());
        }

        // A snapshot without Cosmos versioning must not erase the newest known version.
        [Fact]
        public async Task PostToOrcasite_PreservesKnownVersionForUnversionedSnapshot()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var versioned = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            versioned["_ts"] = 300;
            var unversioned = (JsonObject)versioned.DeepClone();
            unversioned.Remove("_ts");
            unversioned["comments"] = "Unversioned";
            var stale = versioned.DeepClone();
            stale["_ts"] = 200;
            stale["comments"] = "Stale";

            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(versioned) }, table));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(unversioned) }, table));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(stale) }, table));

            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal("Unversioned", handler.Posts[1]["description"]!.GetValue<string>());
        }

        // Cosmos versions from different documents cannot suppress a later moderator update.
        [Fact]
        public async Task PostToOrcasite_TracksVersionsPerDocument()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            first["_ts"] = 100;
            var reviewed = first.DeepClone();
            reviewed["id"] = "other-model";
            reviewed["_ts"] = 200;
            reviewed["reviewed"] = true;
            reviewed["comments"] = "Initial review";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(reviewed) }, table));
            first["_ts"] = 300;
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first) }, table));
            reviewed["_ts"] = 250;
            reviewed["comments"] = "Updated review";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(reviewed) }, table));
            Assert.Equal(4, handler.Posts.Count);
            Assert.Equal("Updated review", handler.Posts[^1]["description"]!.GetValue<string>());
        }

        // Expired claims are recoverable without losing completed-post state.
        [Fact]
        public async Task PostToOrcasite_ReclaimsExpiredClaimPreservingState()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var document = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var claim = new TableEntity("OrcasiteDetection", DetectionClaimKey(document))
            {
                ["DetectionId"] = "existing-orcasite-key",
                ["State"] = "Pending",
                ["Owner"] = "abandoned-owner",
                ["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(-1),
                ["HasPost"] = true
            };
            var table = OrcasiteTestHelper.CreateTableClient(new[] { claim });

            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(document) }, table));
            Assert.Empty(handler.Posts);
        }

        // A recovered claim uses its stored Orcasite idempotency key when posting.
        [Fact]
        public async Task PostToOrcasite_ReclaimsExpiredClaimUsingStoredKey()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var document = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            document["reviewed"] = true;
            var claim = new TableEntity("OrcasiteDetection", DetectionClaimKey(document))
            {
                ["DetectionId"] = "existing-orcasite-key",
                ["State"] = "Pending",
                ["Owner"] = "abandoned-owner",
                ["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(-1),
                ["HasPost"] = false
            };
            var table = OrcasiteTestHelper.CreateTableClient(new[] { claim });

            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(document) }, table));
            Assert.Equal("existing-orcasite-key", handler.Posts.Single()["idempotency_key"]!.GetValue<string>());
        }

        [Fact]
        public async Task PostToOrcasite_DoesNotUseAnotherOwnersClaimAfterInsertConfirmation()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient(afterAdd: claim =>
            {
                claim["Owner"] = "replacement-owner";
                claim["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(-1);
                claim.ETag = new ETag($"\"{Guid.NewGuid()}\"");
            });

            Assert.True(await function.ProcessDocumentsAsync(
                OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table));

            Assert.Single(handler.Posts);
            var transaction = Assert.IsAssignableFrom<IEnumerable<TableTransactionAction>>(
                Mock.Get(table).Invocations.First(x => x.Method.Name == "SubmitTransactionAsync").Arguments[0]);
            Assert.NotEqual("replacement-owner", ((TableEntity)transaction.First().Entity).GetString("Owner"));
        }

        // Invalid and unsupported inputs are skipped without blocking subsequent detections.
        [Fact]
        public async Task PostToOrcasite_SkipsPermanentInputFailure()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var valid = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var missingId = valid.DeepClone();
            missingId.AsObject().Remove("id");
            var unknownFeed = valid.DeepClone();
            unknownFeed["location"]!["id"] = "unknown-feed";
            var invalidTimestamp = valid.DeepClone();
            invalidTimestamp["timestamp"] = "invalid";
            valid["id"] = "valid-detection";
            Assert.True(await function.ProcessDocumentsAsync(new[]
            {
                Element(missingId), Element(unknownFeed), Element(invalidTimestamp), Element(valid)
            }, OrcasiteTestHelper.CreateTableClient()));
            Assert.Single(handler.Posts);
        }

        // Orcasite retains timestamp formats while deduplicating equivalent instants.
        [Fact]
        public async Task PostToOrcasite_AcceptsEquivalentTimestampFormats()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var duplicate = first.DeepClone();
            duplicate["id"] = "other-model";
            duplicate["timestamp"] = DateTimeOffset.Parse(first["timestamp"]!.GetValue<string>())
                .ToUniversalTime()
                .ToString("MM/dd/yyyy HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(duplicate) }, table));
            Assert.Single(handler.Posts);
        }

        /// <summary>
        /// Checks that prediction offsets advance zoned timestamps by elapsed seconds
        /// across clock changes and leave timestamps without a zone unzoned.
        /// </summary>
        /// <param name="timestamp">The start of the recording, with or without an offset.</param>
        /// <param name="seconds">The elapsed seconds to the prediction.</param>
        /// <param name="expected">The expected UTC instant or unzoned clock reading.</param>
        [Theory]
        [InlineData("2026-11-01T08:59:59Z", 2.0, "2026-11-01T09:00:01Z")]
        [InlineData("2026-11-01T01:59:58.750-07:00", 2.5, "2026-11-01T09:00:01.250Z")]
        [InlineData("2026-11-01T07:59:59Z", 2.0, "2026-11-01T08:00:01Z")]
        [InlineData("2026-03-08T09:59:59Z", 3602.0, "2026-03-08T11:00:01Z")]
        [InlineData("2026-03-08T09:59:59Z", 2.0, "2026-03-08T10:00:01Z")]
        [InlineData("2026-06-15T11:00:00.250-07:00", 2.25, "2026-06-15T18:00:02.500Z")]
        [InlineData("2026-11-01T01:59:59", 2.0, "2026-11-01T02:00:01")]
        public async Task PostToOrcasite_AddsElapsedPredictionSeconds(string timestamp, double seconds, string expected)
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var document = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            document["timestamp"] = timestamp;
            document["predictions"] = new JsonArray(new JsonObject
            {
                ["id"] = 0, ["startTime"] = seconds, ["duration"] = 1.0, ["confidence"] = 0.9
            });

            Assert.True(await function.ProcessDocumentsAsync(
                new[] { Element(document) }, OrcasiteTestHelper.CreateTableClient()));

            string posted = Assert.Single(handler.Posts)["timestamp"]!.GetValue<string>();
            // Match the local offset at the expected instant. Unzoned input stays unzoned.
            Assert.Equal(DateTime.Parse(expected, CultureInfo.InvariantCulture).ToString("o"), posted);
        }

        // Distinct UTC timestamps within the same minute must use distinct Orcasite claims.
        [Fact]
        public async Task PostToOrcasite_PostsDistinctTimestampsWithinSameMinute()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var later = first.DeepClone();
            later["timestamp"] = DateTimeOffset.Parse(first["timestamp"]!.GetValue<string>())
                .AddSeconds(30).ToString("O", CultureInfo.InvariantCulture);

            Assert.True(await function.ProcessDocumentsAsync(
                new[] { Element(first), Element(later) }, table));
            Assert.Equal(2, handler.Posts.Count);
        }

        // A retryable document must not prevent later documents in the same batch from being processed.
        [Fact]
        public async Task PostToOrcasite_ContinuesBatchAfterRetryableFailure()
        {
            var handler = new CaptureHandler { FirstStatus = HttpStatusCode.ServiceUnavailable };
            var function = CreateFunction(handler);
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var later = first.DeepClone();
            later["timestamp"] = DateTimeOffset.Parse(first["timestamp"]!.GetValue<string>())
                .AddSeconds(30).ToString("O", CultureInfo.InvariantCulture);

            Assert.False(await function.ProcessDocumentsAsync(
                new[] { Element(first), Element(later) }, OrcasiteTestHelper.CreateTableClient()));
            Assert.Equal(2, handler.Posts.Count);
        }

        // Only transient Orcasite API failures fail the batch.
        [Theory]
        [InlineData(HttpStatusCode.BadRequest, true)]
        [InlineData(HttpStatusCode.Unauthorized, false)]
        [InlineData(HttpStatusCode.Forbidden, false)]
        [InlineData(HttpStatusCode.RequestTimeout, false)]
        [InlineData(HttpStatusCode.TooManyRequests, false)]
        [InlineData(HttpStatusCode.ServiceUnavailable, false)]
        public async Task PostToOrcasite_ClassifiesApiFailures(HttpStatusCode status, bool completed)
        {
            var handler = new CaptureHandler { FirstStatus = status };
            var function = CreateFunction(handler);
            var documents = OrcasiteTestHelper.GetSampleOrcaHelloDetections();
            Assert.Equal(completed, await function.ProcessDocumentsAsync(documents, OrcasiteTestHelper.CreateTableClient()));
        }

        [Fact]
        public async Task PostToOrcasite_CommitsMarkerWithOwnedClaimInOneTransaction()
        {
            var function = CreateFunction(new CaptureHandler());
            var table = OrcasiteTestHelper.CreateTableClient();

            Assert.True(await function.ProcessDocumentsAsync(
                OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table));

            var transaction = Assert.IsAssignableFrom<IEnumerable<TableTransactionAction>>(
                Mock.Get(table).Invocations.First(x => x.Method.Name == "SubmitTransactionAsync").Arguments[0])
                .ToArray();
            Assert.Equal(2, transaction.Length);
            Assert.Equal(TableTransactionActionType.UpdateReplace, transaction[0].ActionType);
            Assert.Equal(TableTransactionActionType.UpsertReplace, transaction[1].ActionType);
            Assert.Equal(transaction[0].Entity.PartitionKey, transaction[1].Entity.PartitionKey);
            Assert.Equal("OrcasiteDetection", transaction[0].Entity.PartitionKey);
        }

        // Permanent persistence failures reach the trigger instead of spinning indefinitely.
        [Theory]
        [InlineData(400)]
        [InlineData(403)]
        public async Task PostToOrcasite_PropagatesPermanentStorageFailure(int status)
        {
            var function = CreateFunction(new CaptureHandler());
            var table = OrcasiteTestHelper.CreateTableClient();
            Mock.Get(table).Setup(x => x.SubmitTransactionAsync(
                    It.IsAny<IEnumerable<TableTransactionAction>>(), default))
                .ThrowsAsync(new RequestFailedException(status, "Permanent failure"));
            var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
                function.ProcessDocumentsAsync(OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(status, error.Status);
        }

        // An uncertain release response cannot overwrite a subsequent claim owner.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PostToOrcasite_ReleaseRetryRechecksOwnership(bool acquiredByAnotherWriter)
        {
            bool failed = false;
            var table = OrcasiteTestHelper.CreateTableClient(afterUpdate: entity =>
            {
                if (!failed && entity.GetString("State") == "Ready")
                {
                    failed = true;
                    if (acquiredByAnotherWriter)
                    {
                        entity["Owner"] = "next-owner";
                        entity["State"] = "Pending";
                    }
                    throw new RequestFailedException(503, "Response lost");
                }
            });
            var function = CreateFunction(new CaptureHandler());
            Assert.True(await function.ProcessDocumentsAsync(
                OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table));
            var inserted = Assert.IsType<TableEntity>(
                Mock.Get(table).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
            var claim = (await table.GetEntityAsync<TableEntity>(inserted.PartitionKey, inserted.RowKey)).Value;
            Assert.Equal(acquiredByAnotherWriter ? "Pending" : "Ready", claim.GetString("State"));
            if (acquiredByAnotherWriter)
            {
                Assert.Equal("next-owner", claim.GetString("Owner"));
            }
        }

        // Concurrent model reports must not both create an Orcasite post.
        [Fact]
        public async Task PostToOrcasite_DeduplicatesConcurrentBatches()
        {
            var handler = new CaptureHandler { BlockFirst = true };
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var duplicate = first.DeepClone();
            duplicate["id"] = "other-model";
            var posting = function.ProcessDocumentsAsync(new[] { Element(first) }, table);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var concurrent = function.ProcessDocumentsAsync(new[] { Element(duplicate) }, table);
            handler.Release.TrySetResult();
            Assert.True(await posting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await concurrent.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Single(handler.Posts);
        }

        // A failed post does not consume its document update.
        [Fact]
        public async Task PostToOrcasite_RetriesFailedPost()
        {
            var handler = new CaptureHandler { FailFirst = true };
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var documents = OrcasiteTestHelper.GetSampleOrcaHelloDetections();
            Assert.False(await function.ProcessDocumentsAsync(documents, table));
            Assert.True(await function.ProcessDocumentsAsync(documents, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal(handler.Posts[0]["idempotency_key"]!.GetValue<string>(),
                handler.Posts[1]["idempotency_key"]!.GetValue<string>());
        }

        // Another model can deliver a detection after the first post fails.
        [Fact]
        public async Task PostToOrcasite_FailedPostCanBeDeliveredByAnotherModel()
        {
            var handler = new CaptureHandler { FailFirst = true };
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var duplicate = first.DeepClone();
            duplicate["id"] = "other-model";
            Assert.False(await function.ProcessDocumentsAsync(new[] { Element(first) }, table));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(duplicate) }, table));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first) }, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal(handler.Posts[0]["idempotency_key"]!.GetValue<string>(),
                handler.Posts[1]["idempotency_key"]!.GetValue<string>());
        }

        private static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);

        /// <summary>
        /// Builds the same stable detection key used by the production claim table.
        /// </summary>
        private static string DetectionClaimKey(JsonNode document)
        {
            DateTime timestamp = DateTimeOffset.Parse(document["timestamp"]!.GetValue<string>()).UtcDateTime;
            var location = document["location"]!;
            string? id = location["id"]?.GetValue<string>();
            string locationIdentity = "id:" + (id ?? "").Trim();
            string locationKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(locationIdentity)));
            return timestamp.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + locationKey;
        }

        // Create the function with an HTTP handler that captures Orcasite posts.
        private static PostToOrcasite CreateFunction(CaptureHandler handler)
        {
            var helper = new OrcasiteHelper(Mock.Of<ILogger<OrcasiteHelper>>(), new HttpClient(handler));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ORCASITE_HOSTNAME"] = "beta.orcasound.net",
                ["CURRENT_EPOCH_START"] = "2025-10-12T14:23:00Z"
            }).Build();
            return new PostToOrcasite(helper, Mock.Of<ILogger<PostToOrcasite>>(), configuration);
        }

        private sealed class CaptureHandler : HttpMessageHandler
        {
            public List<JsonNode> Posts { get; } = new();
            public bool BlockFirst { get; init; }
            public bool FailFirst { get; init; }
            public HttpStatusCode? FirstStatus { get; init; }
            public HttpStatusCode? FeedStatus { get; init; }
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Return sample feeds and capture each post's attributes.
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get)
                {
                    var directory = OrcasiteTestHelper.FindSolutionDirectory()!;
                    return new HttpResponseMessage(FeedStatus ?? HttpStatusCode.OK)
                    {
                        Content = new StringContent(File.ReadAllText(Path.Combine(directory, "TestData", "OrcasiteFeeds.json")))
                    };
                }
                var json = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                Posts.Add(json["data"]!["attributes"]!.DeepClone());
                if (Posts.Count == 1 && BlockFirst)
                {
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                }
                return new HttpResponseMessage(Posts.Count == 1
                    ? FirstStatus ?? (FailFirst ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created)
                    : HttpStatusCode.Created)
                {
                    Content = new StringContent("{}")
                };
            }
        }
    }
}
