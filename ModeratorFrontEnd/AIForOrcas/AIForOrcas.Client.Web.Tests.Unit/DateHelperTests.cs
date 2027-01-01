using AIForOrcas.Client.BL.Helpers;

namespace AIForOrcas.Client.Web.Tests.Unit;

/// <summary>Checks the Pacific clock shown to moderators.</summary>
[TestClass]
public class DateHelperTests
{
    /// <summary>Distinguish repeated wall times and check both sides of the spring and fall transitions.</summary>
    [DataTestMethod]
    [DataRow(11, 2, 8, 1, "PDT")]
    [DataRow(11, 2, 9, 1, "PST")]
    [DataRow(3, 9, 9, 1, "PST")]
    [DataRow(3, 9, 10, 3, "PDT")]
    public void PacificTime_UsesOffsetAtUtcInstant(int month, int day, int utcHour, int localHour, string zone)
    {
        var utc = new DateTime(2025, month, day, utcHour, 30, 0, DateTimeKind.Utc);
        var local = new DateTime(2025, month, day, localHour, 30, 0);

        Assert.AreEqual($"{local:dd MMM HH:mm:ss} {zone}", DateHelper.UTCToPDT(utc));
        Assert.AreEqual($"{local:dd MMM yyyy HH:mm:ss} {zone}", DateHelper.UTCToPDTFull(utc));
        Assert.AreEqual($"{local:HH:mm:ss}", DateHelper.UTCToPDT(utc, timeOnly: true));
    }
}
