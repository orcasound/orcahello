using OrcaHello.Web.Shared.Utilities;
using System.Globalization;

namespace OrcaHello.Web.Api.Tests.Unit.Utilities
{
    [TestClass]
    public class CosmosUtilitiesTests
    {
        [DataTestMethod]
        [DataRow("en-US", ":")]
        [DataRow("th-TH", ":")]
        [DataRow("en-US", ".")]
        public void FormatDate_UsesGregorianQueryBoundsRegardlessOfServerCulture(
            string cultureName, string timeSeparator)
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                var culture = new CultureInfo(cultureName, useUserOverride: false);
                culture.DateTimeFormat.TimeSeparator = timeSeparator;
                CultureInfo.CurrentCulture = culture;

                var bound = new DateTime(2024, 2, 29, 5, 6, 7, 890, DateTimeKind.Utc);

                Assert.AreEqual("2024-02-29T05:06:07Z", CosmosUtilities.FormatDate(bound));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
