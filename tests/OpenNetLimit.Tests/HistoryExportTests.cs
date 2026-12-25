using System.Globalization;
using System.Text.Json;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The History tab's CSV export and chart labels. The service counts traffic in UTC hours and
/// days, and these turn them into the PC's own time.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class HistoryExportTests
{
    private const string Header = "process_name,period_utc,start_local,end_local,bytes_received,bytes_sent,"
        + "internet_received,internet_sent,local_received,local_sent\r\n";

    /// <summary>Five hours behind UTC all year, so the answers don't move with daylight saving.</summary>
    private static readonly TimeZoneInfo FiveBehind =
        TimeZoneInfo.CreateCustomTimeZone("Five behind", TimeSpan.FromHours(-5), "Five behind", "Five behind");

    private static HistoryViewModel.HistoryEntry Entry(string name, string period, long received = 1000, long sent = 200) =>
        new() { ProcessName = name, Period = period, BytesReceived = received, BytesSent = sent };

    [Fact]
    public void TheScreenshotChart_ExportsTheHoursItShows()
    {
        WpfApp.RunAndWait(async () =>
        {
            using var client = new OpenNetLimit.UI.Services.PipeClient("onl-test-history-" + Guid.NewGuid().ToString("N"));
            var history = new HistoryViewModel(client);
            history.ApplyMarketingFixture();
            var path = Path.Combine(Path.GetTempPath(), "onl-history-" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                await history.ExportToAsync(path);

                var rows = File.ReadAllText(path).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                Assert.True(history.CanExport);
                Assert.Equal(11, rows.Length);
                Assert.Contains($"{DateTime.Today:yyyy-MM-dd} 08:00,{DateTime.Today:yyyy-MM-dd} 09:00,{420L * 1024 * 1024},{110L * 1024 * 1024}", rows[1]);
                Assert.Equal(HistoryViewModel.FormatLabel(DateTime.Today.AddHours(8).ToUniversalTime().ToString("yyyy-MM-ddTHH"), isHourly: true, TimeZoneInfo.Local),
                    history.HistoryXAxes[0].Labels![0]);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void AnExportOfOneRow_SaysOneRow()
    {
        WpfApp.RunAndWait(async () =>
        {
            var thisHour = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture);
            using var history = new HistoryViewModel(command => Task.FromResult<string?>(
                command.StartsWith("STATS_HOURLY", StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new[] { new { processName = "ALL", period = thisHour, bytesReceived = 2048L, bytesSent = 1024L } })
                    : "[]"), () => true);
            await history.LoadDataAsync();
            var path = Path.Combine(Path.GetTempPath(), "onl-history-" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                await history.ExportToAsync(path);

                Assert.Equal(2, File.ReadAllLines(path).Length);
                Assert.Equal(LocalizationManager.Format("History_ExportedOne", Path.GetFileName(path)), history.ExportMessage);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void HourlyPeriods_ExportInLocalTime()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "2026-12-18T14")], hourly: true, FiveBehind);

        Assert.Equal(Header + "steam,2026-12-18T14,2026-12-18 09:00,2026-12-18 10:00,1000,200,,,,\r\n", csv);
    }

    [Fact]
    public void AnHourJustAfterUtcMidnight_LandsOnTheLocalDayBefore()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("ALL", "2026-12-18T03", 5, 6)], hourly: true, FiveBehind);

        Assert.Equal(Header + "ALL,2026-12-18T03,2026-12-17 22:00,2026-12-17 23:00,5,6,,,,\r\n", csv);
    }

    [Fact]
    public void DailyPeriods_StartAndEndWhereTheUtcDayDoes()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "2026-12-18")], hourly: false, FiveBehind);

        Assert.Equal(Header + "steam,2026-12-18,2026-12-17 19:00,2026-12-18 19:00,1000,200,,,,\r\n", csv);
    }

    [Fact]
    public void MonthlyPeriods_StartAndEndWhereTheUtcMonthDoes()
    {
        var csv = HistoryViewModel.FormatCsv([Entry("steam", "2026-12")], hourly: false, FiveBehind);

        Assert.Equal(Header + "steam,2026-12,2026-11-30 19:00,2026-12-31 19:00,1000,200,,,,\r\n", csv);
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

        Assert.Equal(Header + "steam,'+later,,,1000,200,,,,\r\n", csv);
    }

    [Fact]
    public void TheHeader_KeepsInternetAndLocalTrafficApart_AndOlderTrafficOutOfBoth()
    {
        WpfApp.RunAndWait(async () =>
        {
            object[] split = [new { processName = "ALL", period = "2026-12-24", bytesReceived = 5000L, bytesSent = 1000L,
                internetBytesReceived = 900L, internetBytesSent = 100L, localBytesReceived = 4100L, localBytesSent = 900L }];
            object[] older = [new { processName = "ALL", period = "2026-12-23", bytesReceived = 600L, bytesSent = 10L,
                internetBytesReceived = (long?)null }];
            var days = split;
            using var history = new HistoryViewModel(command => Task.FromResult<string?>(
                command.StartsWith("STATS_DAILY", StringComparison.Ordinal) ? JsonSerializer.Serialize(days) : "[]"), () => true);

            // 12 months adds days up into months, which keeps the split.
            history.SelectedSpan = HistorySpan.Last12Months;
            await history.LoadDataAsync();
            Assert.Equal(LocalizationManager.Format("History_Split", "1000 B", "4.9 KB"), history.Subtitle);

            days = [.. older, .. split];
            await history.LoadDataAsync();
            Assert.Equal(LocalizationManager.Format("History_SplitWithOlder", "1000 B", "4.9 KB", "610 B"), history.Subtitle);

            days = older;
            await history.LoadDataAsync();
            Assert.Equal(LocalizationManager.Format("History_NotSplit", "610 B"), history.Subtitle);

            // The speeds at the top do the same.
            using var main = new MainViewModel();
            main.ApplyEngineStatus(new Core.IPC.DiagnosticInfo { Running = true }, announceUnload: false);
            main.ApplySpeeds(new Core.Models.TrafficSnapshot { TotalDownloadBytesPerSecond = 5000, InternetDownloadBytesPerSecond = 900,
                InternetUploadBytesPerSecond = 0 });
            Assert.Equal(ProcessViewModel.FormatBytes(900), main.TotalDownload);
            Assert.Equal(LocalizationManager.Format("Metric_PlusLocal", ProcessViewModel.FormatBytes(4100)), main.DownloadHint);
        });
    }

    [Fact]
    public void HourlyChartLabels_ShowLocalHoursTheWayTheLanguageWritesThem()
    {
        var spanish = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
        Assert.Equal("9:00", HistoryViewModel.FormatLabel("2026-12-18T14", isHourly: true, FiveBehind, spanish));
        Assert.Equal("22:00", HistoryViewModel.FormatLabel("2026-12-18T03", isHourly: true, FiveBehind, spanish));

        var american = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        Assert.Equal("9 AM", HistoryViewModel.FormatLabel("2026-12-18T14", isHourly: true, FiveBehind, american));
        Assert.Equal("Dec 18", HistoryViewModel.FormatLabel("2026-12-18", isHourly: false, FiveBehind, american));
        Assert.Equal("Dec 2026", HistoryViewModel.FormatLabel("2026-12", isHourly: false, FiveBehind, american));
        Assert.Equal("2026年12月", HistoryViewModel.FormatLabel("2026-12", isHourly: false, FiveBehind, System.Globalization.CultureInfo.GetCultureInfo("zh-CN")));
    }

    [Theory]
    [InlineData(0L, "KB")]
    [InlineData(1024L * 1024 - 1, "KB")]
    [InlineData(1024L * 1024, "MB")]
    [InlineData(1024L * 1024 * 1024, "GB")]
    public void TheChartIsDrawnInTheUnitItsTallestPointNeeds(long largest, string unit) =>
        Assert.Equal(unit, HistoryViewModel.ChartUnit(largest).Name);

    [Theory]
    [InlineData(0, 0.1)]
    [InlineData(1.82, 0.5)]
    [InlineData(4, 1)]
    [InlineData(4.1, 2)]
    [InlineData(37, 10)]
    [InlineData(980, 500)]
    public void TheChart_StepsInRoundNumbers_WithNoMoreThanFourLines(double tallest, double step) =>
        Assert.Equal(step, HistoryViewModel.AxisStep(tallest), 6);
}
