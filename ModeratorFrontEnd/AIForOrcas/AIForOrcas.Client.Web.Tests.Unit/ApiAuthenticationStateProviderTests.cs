using AIForOrcas.Client.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class ApiAuthenticationStateProviderTests
{
    private const string CircuitId = "circuit";
    private const string MalformedToken = "not-a-jwt";

    [DataTestMethod]
    [DataRow(MalformedToken)]
    [DataRow("header.%%%.signature")]
    [DataRow("header.ew.signature", DisplayName = "Payload is truncated JSON")]
    [DataRow("header.bnVsbA.signature", DisplayName = "Payload is JSON null")]
    public async Task GetAuthenticationStateAsync_MalformedToken_ClearsTokenAndReturnsAnonymous(string token)
    {
        var tokenStore = new ServerSideTokenStore();
        tokenStore.SetToken(CircuitId, token);
        var provider = CreateProvider(tokenStore);

        var state = await provider.GetAuthenticationStateAsync();

        Assert.IsFalse(state.User.Identity.IsAuthenticated);
        Assert.IsNull(tokenStore.GetToken(CircuitId));
    }

    [TestMethod]
    public async Task GetAuthenticationStateAsync_Base64UrlPayload_ReturnsClaims()
    {
        var token = CreateToken("""{"name":"Ana Blaž","groups":["moderators"]}""");
        StringAssert.Contains(token, "-");
        var tokenStore = new ServerSideTokenStore();
        tokenStore.SetToken(CircuitId, token);
        var provider = CreateProvider(tokenStore);

        var state = await provider.GetAuthenticationStateAsync();

        Assert.IsTrue(state.User.Identity.IsAuthenticated);
        Assert.IsTrue(state.User.HasClaim("name", "Ana Blaž"));
        Assert.IsTrue(state.User.HasClaim("groups", "moderators"));
        Assert.AreEqual(token, tokenStore.GetToken(CircuitId));
    }

    [TestMethod]
    public async Task MarkUserAsAuthenticated_MalformedToken_IsNotStored()
    {
        var tokenStore = new ServerSideTokenStore();
        var provider = CreateProvider(tokenStore);
        var notifications = 0;
        provider.AuthenticationStateChanged += _ => notifications++;

        await provider.MarkUserAsAuthenticated(MalformedToken);

        Assert.IsNull(tokenStore.GetToken(CircuitId));
        Assert.AreEqual(0, notifications);
    }

    [TestMethod]
    public async Task MarkUserAsAuthenticated_MalformedToken_KeepsExistingSession()
    {
        var token = CreateToken("""{"name":"Alice"}""");
        var tokenStore = new ServerSideTokenStore();
        var provider = CreateProvider(tokenStore);
        await provider.MarkUserAsAuthenticated(token);

        await provider.MarkUserAsAuthenticated(MalformedToken);

        var state = await provider.GetAuthenticationStateAsync();
        Assert.AreEqual(token, tokenStore.GetToken(CircuitId));
        Assert.IsTrue(state.User.HasClaim("name", "Alice"));
    }

    private static ApiAuthenticationStateProvider CreateProvider(ITokenStore tokenStore)
    {
        var circuitHandler = new CircuitHandlerService(
            tokenStore, null, null, NullLogger<CircuitHandlerService>.Instance);

        // Blazor's Circuit cannot be constructed here, so set the ID it would provide.
        typeof(CircuitHandlerService)
            .GetProperty(nameof(CircuitHandlerService.CircuitId))
            .SetValue(circuitHandler, CircuitId);

        return new ApiAuthenticationStateProvider(
            tokenStore, circuitHandler, NullLogger<ApiAuthenticationStateProvider>.Instance);
    }

    private static string CreateToken(string payload)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"header.{encoded}.signature";
    }
}
