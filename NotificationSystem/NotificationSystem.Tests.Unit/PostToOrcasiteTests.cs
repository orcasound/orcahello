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
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(newer), Element(first) }, table));
            Assert.Equal(2, handler.Posts.Count);
            Assert.Equal("Latest", handler.Posts[1]["description"]!.GetValue<string>());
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
                return new HttpResponseMessage(Posts.Count == 1 && FailFirst ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created)
                {
                    Content = new StringContent("{}")
                };
            }
        }
    }
}
