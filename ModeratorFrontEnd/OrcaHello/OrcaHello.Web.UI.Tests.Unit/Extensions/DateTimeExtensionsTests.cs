using OrcaHello.Web.Shared.Extensions;
using System.Globalization;

namespace OrcaHello.Web.UI.Tests.Unit.Extensions
{
    [TestClass]
    public class DateTimeExtensionsTests
    {
        [DataTestMethod]
        [DataRow(11, 1, 8, 30, 0, "01 Nov", "01:30:00", "PDT")]
        [DataRow(11, 1, 9, 30, 0, "01 Nov", "01:30:00", "PST")]
        [DataRow(3, 8, 9, 59, 59, "08 Mar", "01:59:59", "PST")]
        [DataRow(3, 8, 10, 0, 0, "08 Mar", "03:00:00", "PDT")]
        public void PacificLabels_UseTheUtcInstantAcrossClockChanges(
            int month, int day, int hour, int minute, int second,
            string date, string clock, string zone)
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                var utc = new DateTime(2026, month, day, hour, minute, second, DateTimeKind.Utc);

                Assert.AreEqual($"{date} {clock} {zone}", utc.UTCToPDT());
                Assert.AreEqual($"{date} 2026 {clock} {zone}", utc.UTCToPDTFull());
                Assert.AreEqual($"{date} 26 {clock[..5]}{zone}", utc.UTCToPDTCompact());
                Assert.AreEqual(clock, utc.UTCToPDT(timeOnly: true));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
