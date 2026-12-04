using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using NotificationSystem.Models;
using NotificationSystem.Tests.Common;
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

        // Invalid and unsupported inputs are skipped without blocking subsequent detections.
        [Fact]
        public async Task PostToOrcasite_SkipsPermanentInputFailures()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var valid = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var missingId = valid.DeepClone();
            missingId.AsObject().Remove("id");
            var unknownFeed = valid.DeepClone();
            unknownFeed["location"]!["id"] = "unknown-feed";
            var invalidTimestamp = valid.DeepClone();
            invalidTimestamp["timestamp"] = "invalid";
            Assert.True(await function.ProcessDocumentsAsync(new[]
            {
                Element(missingId), Element(unknownFeed), Element(invalidTimestamp), Element(valid)
            }, table));
            Assert.Single(handler.Posts);
        }

        // Orcasite retains its existing timestamp formats while deduplicating equivalent instants.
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
                .ToString("MM/dd/yyyy HH:mm:ss.fffffff zzz", System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(duplicate) }, table));
            Assert.Single(handler.Posts);
        }

        // Only transient API failures request a batch retry.
        [Theory]
        [InlineData(HttpStatusCode.BadRequest, true)]
        [InlineData(HttpStatusCode.Unauthorized, true)]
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

        // Permanent persistence failures leave the invocation instead of spinning forever.
        [Theory]
        [InlineData(400)]
        [InlineData(403)]
        public async Task PostToOrcasite_PropagatesPermanentStorageFailures(int status)
        {
            var function = CreateFunction(new CaptureHandler());
            var table = OrcasiteTestHelper.CreateTableClient();
            Mock.Get(table).Setup(x => x.UpsertEntityAsync(It.IsAny<TableEntity>(), TableUpdateMode.Replace, default))
                .ThrowsAsync(new RequestFailedException(status, "Permanent failure"));
            var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
                function.ProcessDocumentsAsync(OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table)
                    .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(status, error.Status);
        }

        // Expired claims retain the original idempotency key and allow later batches to progress.
        [Fact]
        public async Task PostToOrcasite_RecoversAbandonedClaim()
        {
            var handler = new CaptureHandler();
            var function = CreateFunction(handler);
            var table = OrcasiteTestHelper.CreateTableClient();
            var documents = OrcasiteTestHelper.GetSampleOrcaHelloDetections();
            Assert.True(await function.ProcessDocumentsAsync(documents, table));
            var inserted = Assert.IsType<TableEntity>(Mock.Get(table).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
            var claim = (await table.GetEntityAsync<TableEntity>(inserted.PartitionKey, inserted.RowKey)).Value;
            claim["State"] = "Pending";
            claim["LeaseExpires"] = DateTimeOffset.UtcNow.AddMinutes(-1);
            await table.UpsertEntityAsync(claim, TableUpdateMode.Replace);
            var update = JsonNode.Parse(documents[0].GetRawText())!;
            update["reviewed"] = true;
            update["comments"] = "Recovered review";
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(update) }, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal(handler.Posts[0]["idempotency_key"]!.GetValue<string>(),
                handler.Posts[1]["idempotency_key"]!.GetValue<string>());
        }

        // A successful release with a lost response must not overwrite the next owner's claim.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PostToOrcasite_ReleaseRetryRechecksOwnership(bool acquiredByAnotherWriter)
        {
            bool failed = false;
            var table = OrcasiteTestHelper.CreateTableClient(entity =>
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
            Assert.True(await function.ProcessDocumentsAsync(OrcasiteTestHelper.GetSampleOrcaHelloDetections(), table));
            var inserted = Assert.IsType<TableEntity>(Mock.Get(table).Invocations.First(x => x.Method.Name == "AddEntityAsync").Arguments[0]);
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
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Return sample feeds and capture each post's attributes.
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get)
                {
                    var directory = OrcasiteTestHelper.FindSolutionDirectory()!;
                    return new HttpResponseMessage(HttpStatusCode.OK)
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
