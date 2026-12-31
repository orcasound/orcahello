using AIForOrcas.DTO;
using System.Globalization;

namespace AIForOrcas.Client.Web.Tests.Unit;

/// <summary>Check candidate date ranges as sent to the API.</summary>
[TestClass]
public class CandidateFilterOptionsTests
{
    /// <summary>Preserve the calendar values and precision across client cultures.</summary>
    [DataTestMethod]
    [DataRow("en-GB")]
    [DataRow("en-US")]
    [DataRow("th-TH")]
    public void QueryString_FormatsRangeIndependentlyOfCulture(string culture)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var options = new CandidateFilterOptionsDTO
            {
                SortBy = "timestamp",
                SortOrder = "desc",
                Timeframe = "range",
                Location = "all",
                HydrophoneId = "test",
                DateFrom = new DateTime(2025, 4, 3),
                DateTo = new DateTime(2025, 4, 23, 17, 30, 0, DateTimeKind.Utc).AddTicks(1234567)
            };

            Assert.AreEqual("sortBy=timestamp&sortOrder=desc&timeframe=range&location=all&hydrophoneId=test" +
                "&dateFrom=2025-04-03T00:00:00.0000000&dateTo=2025-04-23T17:30:00.1234567", options.QueryString);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    /// <summary>Leave omitted dates empty without dropping a single supplied bound.</summary>
    [TestMethod]
    public void QueryString_KeepsMissingBoundsEmpty()
    {
        var options = new CandidateFilterOptionsDTO();
        StringAssert.EndsWith(options.QueryString, "&dateFrom=&dateTo=");

        options.DateFrom = new DateTime(2025, 4, 3);
        StringAssert.EndsWith(options.QueryString, "&dateFrom=2025-04-03T00:00:00.0000000&dateTo=");

        options.DateFrom = null;
        options.DateTo = new DateTime(2025, 4, 23);
        StringAssert.EndsWith(options.QueryString, "&dateFrom=&dateTo=2025-04-23T00:00:00.0000000");
    }
}
