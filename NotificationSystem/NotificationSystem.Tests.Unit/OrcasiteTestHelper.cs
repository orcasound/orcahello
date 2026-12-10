using Azure;
using Azure.Data.Tables;
using Microsoft.Azure.Documents;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NotificationSystem.Models;
using RichardSzalay.MockHttp;
using System.Net;
using System.Text.Json;

namespace NotificationSystem.Tests.Common
{
    public class OrcasiteTestHelper
    {
        private static string _solutionDirectory;

        // Simulate atomic table operations and ETags for Orcasite claims.
        public static TableClient CreateTableClient(
            IEnumerable<TableEntity>? initialEntities = null,
            int transientUpsertFailures = 0,
            int permanentUpsertFailures = 0,
            Action<TableEntity>? afterUpdate = null,
            Action<TableEntity>? afterAdd = null)
        {
            var entities = new Dictionary<(string, string), TableEntity>();
            var gate = new object();
            var mock = new Mock<TableClient>();
            static TableEntity Copy(TableEntity source)
            {
                var copy = new TableEntity(source.PartitionKey, source.RowKey) { ETag = source.ETag };
                foreach (var property in source)
                {
                    if (property.Key != "PartitionKey" && property.Key != "RowKey" && property.Key != "Timestamp")
                        copy[property.Key] = property.Value;
                }
                return copy;
            }
            foreach (var initialEntity in initialEntities ?? Array.Empty<TableEntity>())
            {
                var copy = Copy(initialEntity);
                if (copy.ETag == default)
                {
                    copy.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                }
                entities.Add((copy.PartitionKey, copy.RowKey), copy);
            }
            mock.Setup(x => x.AddEntityAsync(It.IsAny<TableEntity>(), default))
                .ReturnsAsync((TableEntity entity, CancellationToken token) =>
                {
                    lock (gate)
                    {
                        var key = (entity.PartitionKey, entity.RowKey);
                        if (entities.ContainsKey(key)) throw new RequestFailedException(409, "Conflict");
                        var copy = Copy(entity);
                        copy.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                        entities.Add(key, copy);
                        afterAdd?.Invoke(copy);
                        return Mock.Of<Response>();
                    }
                });
            mock.Setup(x => x.GetEntityAsync<TableEntity>(It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IEnumerable<string>>(), default))
                .ReturnsAsync((string partition, string row, IEnumerable<string> select, CancellationToken token) =>
                {
                    lock (gate)
                    {
                        if (!entities.TryGetValue((partition, row), out var entity))
                            throw new RequestFailedException(404, "Not found");
                        return Response.FromValue(Copy(entity), Mock.Of<Response>());
                    }
                });
            mock.Setup(x => x.UpdateEntityAsync(It.IsAny<TableEntity>(), It.IsAny<ETag>(), TableUpdateMode.Replace, default))
                .ReturnsAsync((TableEntity entity, ETag etag, TableUpdateMode mode, CancellationToken token) =>
                {
                    lock (gate)
                    {
                        var key = (entity.PartitionKey, entity.RowKey);
                        if (!entities.TryGetValue(key, out var current) || current.ETag != etag)
                            throw new RequestFailedException(412, "Precondition failed");
                        var copy = Copy(entity);
                        copy.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                        entities[key] = copy;
                        afterUpdate?.Invoke(copy);
                        return Mock.Of<Response>();
                    }
                });
            mock.Setup(x => x.SubmitTransactionAsync(
                    It.IsAny<IEnumerable<TableTransactionAction>>(), default))
                .ReturnsAsync((IEnumerable<TableTransactionAction> actions, CancellationToken token) =>
                {
                    if (transientUpsertFailures-- > 0)
                    {
                        throw new RequestFailedException(503, "Storage unavailable");
                    }
                    if (permanentUpsertFailures-- > 0)
                    {
                        throw new RequestFailedException(403, "Forbidden");
                    }

                    lock (gate)
                    {
                        var transaction = actions.ToList();
                        if (transaction.Select(action => action.Entity.PartitionKey).Distinct().Count() != 1)
                        {
                            throw new RequestFailedException(400, "Transaction entities must share a partition.");
                        }
                        foreach (var action in transaction)
                        {
                            if (action.ActionType == TableTransactionActionType.UpdateReplace)
                            {
                                var entity = (TableEntity)action.Entity;
                                if (!entities.TryGetValue((entity.PartitionKey, entity.RowKey), out var current) ||
                                    current.ETag != action.ETag)
                                {
                                    throw new RequestFailedException(412, "Precondition failed");
                                }
                            }
                        }
                        foreach (var action in transaction)
                        {
                            var entity = (TableEntity)action.Entity;
                            var copy = Copy(entity);
                            copy.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                            entities[(copy.PartitionKey, copy.RowKey)] = copy;
                        }
                        IReadOnlyList<Response> responses = transaction
                            .Select(_ => Mock.Of<Response>())
                            .ToList();
                        return Response.FromValue(responses, Mock.Of<Response>());
                    }
                });
            mock.Setup(x => x.UpsertEntityAsync(It.IsAny<TableEntity>(), TableUpdateMode.Replace, default))
                .ReturnsAsync((TableEntity entity, TableUpdateMode mode, CancellationToken token) =>
                {
                    if (transientUpsertFailures-- > 0)
                    {
                        throw new RequestFailedException(503, "Storage unavailable");
                    }
                    if (permanentUpsertFailures-- > 0)
                    {
                        throw new RequestFailedException(403, "Forbidden");
                    }
                    lock (gate)
                    {
                        var copy = Copy(entity);
                        copy.ETag = new ETag($"\"{Guid.NewGuid()}\"");
                        entities[(entity.PartitionKey, entity.RowKey)] = copy;
                        return Mock.Of<Response>();
                    }
                });
            return mock.Object;
        }

        /// <summary>
        /// Find the solution directory.
        /// </summary>
        /// <returns>Directory, or null if not found</returns>
        public static string? FindSolutionDirectory()
        {
            if (_solutionDirectory != null)
            {
                return _solutionDirectory;
            }
            string? currentDirectory = AppDomain.CurrentDomain.BaseDirectory;
            while (currentDirectory != null)
            {
                string path = Path.Combine(currentDirectory, "NotificationSystem.slnx");
                if (File.Exists(path))
                {
                    _solutionDirectory = currentDirectory;
                    return currentDirectory;
                }

                currentDirectory = Directory.GetParent(currentDirectory)?.FullName;
            }
            return null;
        }

        /// <summary>
        /// Get the contents of a TestData file as a string.
        /// </summary>
        /// <param name="filename">Name of file to load</param>
        /// <returns>String contents</returns>
        private static string GetStringFromFile(string filename)
        {
            string solutionDirectory = FindSolutionDirectory() ?? throw new Exception("Could not find solution directory");
            return File.ReadAllText(Path.Combine(solutionDirectory, "TestData", filename));
        }

        /// <summary>
        /// Get a mock OrcasiteHelper along with the MockHttpMessageHandler for verification.
        /// </summary>
        /// <param name="logger">Logger instance</param>
        /// <returns>MockOrcasiteHelperContainer containing all mock components for verification</returns>
        public static MockOrcasiteHelperContainer GetMockOrcasiteHelperWithRequestVerification(ILogger<OrcasiteHelper> logger)
        {
            var mockHttp = new MockHttpMessageHandler();
            string sampleOrcasiteFeeds = GetStringFromFile("OrcasiteFeeds.json");
            string sampleOrcasitePostDetectionResponse = GetStringFromFile("OrcasitePostDetectionResponse.json");

            // Mock the GET request to fetch feeds.
            var getFeedsRequest = mockHttp.When(HttpMethod.Get, "https://*.orcasound.net/api/json/feeds?fields%5Bfeed%5D=id%2Cname%2Cnode_name%2Cslug%2Clocation_point%2Cintro_html%2Cimage_url%2Cvisible%2Cbucket%2Cbucket_region%2Ccloudfront_url%2Cdataplicity_id%2Corcahello_id")
                    .Respond("application/json", sampleOrcasiteFeeds);

            // Mock the POST request to create a detection.
            var postDetectionRequest = mockHttp.When(HttpMethod.Post, "https://*.orcasound.net/api/json/detections?fields%5Bdetection%5D=id%2Csource_ip%2Cplaylist_timestamp%2Cplayer_offset%2Clistener_count%2Ctimestamp%2Cdescription%2Cvisible%2Csource%2Ccategory%2Ccandidate_id%2Cfeed_id")
                    //.WithContent("{\"key\":\"value\"}") // Optional: match request body
                    .Respond(HttpStatusCode.Created, "application/json", sampleOrcasitePostDetectionResponse);

            var httpClient = mockHttp.ToHttpClient();
            var orcasiteHelper = new OrcasiteHelper(logger, httpClient);
            return new MockOrcasiteHelperContainer(orcasiteHelper, mockHttp, getFeedsRequest, postDetectionRequest);
        }

        /// <summary>
        /// Wrapper class to hold both OrcasiteHelper and MockHttpMessageHandler together
        /// for dependency injection scenarios.
        /// </summary>
        public class MockOrcasiteHelperContainer
        {
            public OrcasiteHelper Helper { get; }
            public MockHttpMessageHandler MockHttp { get; }
            public MockedRequest GetFeedsRequest { get; }
            public MockedRequest PostDetectionRequest { get; }

            public MockOrcasiteHelperContainer(OrcasiteHelper helper, MockHttpMessageHandler mockHttp, MockedRequest getFeedsRequest, MockedRequest postDetectionRequest)
            {
                Helper = helper;
                MockHttp = mockHttp;
                GetFeedsRequest = getFeedsRequest;
                PostDetectionRequest = postDetectionRequest;
            }

            public MockOrcasiteHelperContainer(ILogger<OrcasiteHelper> logger)
            {
                var container = GetMockOrcasiteHelperWithRequestVerification(logger);
                Helper = container.Helper;
                MockHttp = container.MockHttp;
                GetFeedsRequest = container.GetFeedsRequest;
                PostDetectionRequest = container.PostDetectionRequest;
            }
        }

        public static List<JsonElement> GetSampleOrcaHelloDetections()
        {
            string sampleOrcaHelloDetection = GetStringFromFile("OrcaHelloDetection.json");
            JsonElement testDocument = JsonDocument.Parse(sampleOrcaHelloDetection).RootElement;
            var documents = new List<JsonElement> { testDocument };
            return documents;
        }
    }
}
