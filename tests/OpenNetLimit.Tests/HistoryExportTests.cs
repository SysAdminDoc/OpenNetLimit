using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The History tab's CSV export and chart labels. The service counts traffic in UTC hours and
/// days, and these turn them into the PC's own time.
/// </summary>
public sealed class HistoryExportTests
{
    private const string Header = "process_name,period_utc,start_local,end_local,bytes_received,bytes_sent\r\n";

    /// <summary>Five hours behind UTC all year, so the answers don't move with daylight saving.</summary>
    private static readonly TimeZoneInfo FiveBehind =
        TimeZoneInfo.CreateCustomTimeZone("Five behind", TimeSpan.FromHours(-5), "Five behind", "Five behind");

    private static HistoryViewModel.HistoryEntry Entry(string name, string period, long received = 1000, long sent = 200) =>
        new() { ProcessName = name, Period = period, BytesReceived = received, BytesSent = sent };

    [Fact]
    public void HourlyPeriods_ExportInLocalTime()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "2026-12-18T14")], hourly: true, FiveBehind);

        Assert.Equal(Header + "steam,2026-12-18T14,2026-12-18 09:00,2026-12-18 10:00,1000,200\r\n", csv);
    }

    [Fact]
    public void AnHourJustAfterUtcMidnight_LandsOnTheLocalDayBefore()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("ALL", "2026-12-18T03", 5, 6)], hourly: true, FiveBehind);

        Assert.Equal(Header + "ALL,2026-12-18T03,2026-12-17 22:00,2026-12-17 23:00,5,6\r\n", csv);
    }

    [Fact]
    public void DailyPeriods_StartAndEndWhereTheUtcDayDoes()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "2026-12-18")], hourly: false, FiveBehind);

        Assert.Equal(Header + "steam,2026-12-18,2026-12-17 19:00,2026-12-18 19:00,1000,200\r\n", csv);
    }

    [Fact]
    public void ProcessNames_ThatLookLikeFormulas_ExportAsText()
    {
        var csv = HistoryViewModel.FormatCsv(
            [Entry("=HYPERLINK(\"http://x\")", "2026-12-18T14"), Entry("-cmd", "2026-12-18T14"), Entry("a,b", "2026-12-18T14")],
            hourly: true, FiveBehind);

        var rows = csv.Split("\r\n");
        Assert.StartsWith("\"'=HYPERLINK(\"\"http://x\"\")\",", rows[1]);
        Assert.StartsWith("'-cmd,", rows[2]);
        Assert.StartsWith("\"a,b\",", rows[3]);
    }

    [Fact]
    public void APeriodItCantRead_IsKeptAsTheServiceWroteIt()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "+later")], hourly: true, FiveBehind);

        Assert.Equal(Header + "steam,'+later,,,1000,200\r\n", csv);
    }

    [Fact]
    public void HourlyChartLabels_ShowLocalHours()
    {
        Assert.Equal("09:00", HistoryViewModel.FormatLabel("2026-12-18T14", isHourly: true, FiveBehind));
        Assert.Equal("22:00", HistoryViewModel.FormatLabel("2026-12-18T03", isHourly: true, FiveBehind));
    }
}
