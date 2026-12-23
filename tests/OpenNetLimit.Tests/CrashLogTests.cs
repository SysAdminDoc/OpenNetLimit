using System.Globalization;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

public class CrashLogTests
{
    [Fact]
    public void Entry_DatesACrashTheSameOnEveryPc()
    {
        // A Thai PC would write 2569, and the log is read by someone else.
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("th-TH");
        try
        {
            var entry = CrashLog.Entry("Main window", new InvalidOperationException("boom"),
                new DateTimeOffset(2026, 12, 23, 1, 2, 3, TimeSpan.FromHours(7)));

            Assert.StartsWith("[2026-12-23 01:02:03 +07:00] Main window (OpenNetLimit ", entry);
            Assert.Contains("boom", entry);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
