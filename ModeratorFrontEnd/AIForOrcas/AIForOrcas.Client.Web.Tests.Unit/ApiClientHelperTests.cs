using AIForOrcas.Client.BL.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class ApiClientHelperTests
{
    private const string RequestUrl = "https://example.test/items";

    [TestMethod]
    public async Task GetPaginatedAsync_DeserializesItemsAndPaginationHeaders()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"name":"Orca"}]""")
        };
        response.Headers.Add("totalAmountPages", "3");
        response.Headers.Add("totalNumberRecords", "24");
        response.Headers.Add("totalNumberMinutes", "12");
        var helper = CreateHelper(_ => response);

        var result = await helper.GetPaginatedAsync<TestItem>("api", RequestUrl);

        Assert.AreEqual("Orca", result.Response.Single().Name);
        Assert.AreEqual(3, result.TotalAmountPages);
        Assert.AreEqual(24, result.TotalNumberRecords);
        Assert.AreEqual(12, result.TotalNumberMinutes);
    }

    [TestMethod]
    public async Task GetPaginatedAsync_MissingOrInvalidHeaders_UsesZeroMetadata()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"name":"Orca"}]""")
        };
        response.Headers.Add("totalAmountPages", "invalid");
        var helper = CreateHelper(_ => response);

        var result = await helper.GetPaginatedAsync<TestItem>("api", RequestUrl);

        Assert.AreEqual(1, result.Response.Count);
        Assert.AreEqual(0, result.TotalAmountPages);
        Assert.AreEqual(0, result.TotalNumberRecords);
        Assert.AreEqual(0, result.TotalNumberMinutes);
    }

    [TestMethod]
    public async Task GetPaginatedAsync_EmptyBody_ReturnsEmptyItems()
    {
        var helper = CreateHelper(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(" ")
        });

        var result = await helper.GetPaginatedAsync<TestItem>("api", RequestUrl);

        Assert.AreEqual(0, result.Response.Count);
        Assert.AreEqual(0, result.TotalAmountPages);
    }

    [TestMethod]
    public async Task GetPaginatedAsync_FailedResponseOrMalformedJson_ReturnsNullItems()
    {
        var failedResponse = CreateHelper(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var malformedResponse = CreateHelper(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[")
        });

        var failedResult = await failedResponse.GetPaginatedAsync<TestItem>("api", RequestUrl);
        var malformedResult = await malformedResponse.GetPaginatedAsync<TestItem>("api", RequestUrl);

        Assert.IsNull(failedResult.Response);
        Assert.IsNull(malformedResult.Response);
        Assert.AreEqual(0, failedResult.TotalAmountPages);
        Assert.AreEqual(0, malformedResult.TotalAmountPages);
    }

    private static ApiClientHelper CreateHelper(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
    {
        return new ApiClientHelper(
            new StubHttpClientFactory(responseFactory),
            NullLogger.Instance);
    }

    private sealed class TestItem
    {
        public string Name { get; set; }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _handler = new StubHttpMessageHandler(responseFactory);
        }

        public HttpClient CreateClient(string name) => new(_handler);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_responseFactory(request));
        }
    }
}
