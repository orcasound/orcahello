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
            bool ok = await postToOrcasite.ProcessDocumentsAsync(documents);
            
            // Assert that the operation succeeded.
            Assert.True(ok, "PostToOrcasite.ProcessDocumentsAsync failed");
            
            // Verify that the expected number of HTTP calls were made (1 GET feeds + 1 POST detection).
            Assert.Equal(1, container.MockHttp.GetMatchCount(container.GetFeedsRequest));
            Assert.Equal(1, container.MockHttp.GetMatchCount(container.PostDetectionRequest));
        }

        // Verify model duplicates share an Orcasite idempotency key across batches.
        [Fact]
        public async Task PostToOrcasite_DeduplicatesByDetectionTimeAndLocation()
        {
            var handler = new CaptureHandler();
            var helper = new OrcasiteHelper(Mock.Of<ILogger<OrcasiteHelper>>(), new HttpClient(handler));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ORCASITE_HOSTNAME"] = "beta.orcasound.net",
                ["CURRENT_EPOCH_START"] = "2025-10-12T14:23:00Z"
            }).Build();
            var function = new PostToOrcasite(helper, Mock.Of<ILogger<PostToOrcasite>>(), configuration);
            var first = JsonNode.Parse(OrcasiteTestHelper.GetSampleOrcaHelloDetections()[0].GetRawText())!;
            var duplicate = first.DeepClone();
            duplicate["id"] = "different-model";
            duplicate["location"]!["name"] = "Renamed";
            var otherTime = first.DeepClone();
            otherTime["timestamp"] = "2025-08-31T15:13:53.250261Z";
            var otherLocation = first.DeepClone();
            otherLocation["location"]!["id"] = "rpi_orcasound_lab";

            static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(first), Element(duplicate) }));
            Assert.True(await function.ProcessDocumentsAsync(new[] { Element(duplicate), Element(otherTime), Element(otherLocation) }));
            Assert.Equal(4, handler.Keys.Count);
            Assert.Equal(handler.Keys[0], handler.Keys[1]);
            Assert.NotEqual(handler.Keys[0], handler.Keys[2]);
            Assert.NotEqual(handler.Keys[0], handler.Keys[3]);
        }

        private sealed class CaptureHandler : HttpMessageHandler
        {
            public List<string> Keys { get; } = new();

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
                Keys.Add(json["data"]!["attributes"]!["idempotency_key"]!.GetValue<string>());
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
            }
        }
    }
}
