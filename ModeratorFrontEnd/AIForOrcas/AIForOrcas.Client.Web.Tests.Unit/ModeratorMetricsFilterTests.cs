using AIForOrcas.DTO.API;
using System.Web;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class ModeratorMetricsFilterTests
{
    // Read the query as sent over HTTP, without any URI fragment.
    [DataTestMethod]
    [DataRow("listener+night@example.org")]
    [DataRow("listener_example.org#EXT#@example.org")]
    [DataRow("research & review")]
    [DataRow("listener%2Bnight@example.org")]
    [DataRow("listener@example.org")]
    [DataRow(null)]
    public void QueryString_RoundTripsModeratorAndTimeframe(string moderator)
    {
        var filter = new ModeratorMetricsFilterDTO { Moderator = moderator, Timeframe = "1m" };

        var uri = new Uri($"https://example.org/api/metrics/moderator?{filter.QueryString}");
        var query = HttpUtility.ParseQueryString(uri.Query);

        Assert.AreEqual(moderator ?? string.Empty, query["moderator"]);
        Assert.AreEqual("1m", query["timeframe"]);
        Assert.AreEqual(2, query.Count);
    }
}
