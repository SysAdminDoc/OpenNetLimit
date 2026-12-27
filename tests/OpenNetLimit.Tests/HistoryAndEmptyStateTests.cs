using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.Service.Control;
using OpenNetLimit.Service.Geo;
using OpenNetLimit.Service.IPC;
using OpenNetLimit.Service.Plugins;
using OpenNetLimit.Service.Security;
using OpenNetLimit.Service.Storage;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class HistoryAndEmptyStateTests
{
    [Fact]
    public void BuildTopApplications_ComputesTotalsSharesAndOrdersDescending()
    {
        var rows = HistoryViewModel.BuildTopApplications(
        [
            new HistoryViewModel.TopEntry { ProcessName = "msedge", TotalBytesReceived = 200, TotalBytesSent = 50 },
            new HistoryViewModel.TopEntry { ProcessName = "steam", TotalBytesReceived = 700, TotalBytesSent = 50 }
        ]);

        Assert.Equal(2, rows.Count);
        Assert.Equal("steam", rows[0].ProcessName);
        Assert.Equal(750, rows[0].TotalBytes);
        Assert.Equal(75.0, rows[0].SharePercent, precision: 3);
        Assert.Equal("75.0%", rows[0].ShareDisplay);

        Assert.Equal("msedge", rows[1].ProcessName);
        Assert.Equal(250, rows[1].TotalBytes);
        Assert.Equal(25.0, rows[1].SharePercent, precision: 3);
    }

    [Fact]
    public void BuildTopApplications_HandlesZeroTotalWithoutNaN()
    {
        var rows = HistoryViewModel.BuildTopApplications(
        [
            new HistoryViewModel.TopEntry { ProcessName = "idle", TotalBytesReceived = 0, TotalBytesSent = 0 }
        ]);

        var row = Assert.Single(rows);
        Assert.Equal(0, row.TotalBytes);
        Assert.Equal(0.0, row.SharePercent);
        Assert.False(double.IsNaN(row.SharePercent));
        Assert.Equal("0.0%", row.ShareDisplay);
    }

    [Fact]
    public void FilterEntriesForSpan_Filters7DaysAndKeeps30Days()
    {
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var entries = new List<HistoryViewModel.HistoryEntry>
        {
            new() { ProcessName = "ALL", Period = "2026-12-01", BytesReceived = 100 },
            new() { ProcessName = "ALL", Period = "2026-12-13", BytesReceived = 200 },
            new() { ProcessName = "ALL", Period = "2026-12-14", BytesReceived = 300 },
            new() { ProcessName = "ALL", Period = "2026-12-21", BytesReceived = 400 }
        };

        var seven = HistoryViewModel.FilterEntriesForSpan(entries, HistorySpan.Last7Days, now);
        Assert.Equal(["2026-12-14", "2026-12-21"], seven.Select(e => e.Period).ToArray());

        var thirty = HistoryViewModel.FilterEntriesForSpan(entries, HistorySpan.Last30Days, now);
        Assert.Equal(4, thirty.Count);
    }

    [Theory]
    // Always whole months: this one so far and the 11 before it.
    [InlineData("2026-12-24", "2026-01-01")]
    [InlineData("2026-12-31", "2026-01-01")]
    [InlineData("2027-01-01", "2026-02-01")]
    [InlineData("2028-02-29", "2027-03-01")]
    public void TwelveMonths_StartOnTheFirstOfAMonth(string today, string from)
    {
        var now = DateTime.Parse(today, System.Globalization.CultureInfo.InvariantCulture).AddHours(13);

        var days = HistoryViewModel.DaysBack(HistorySpan.Last12Months, now);

        Assert.Equal(from, now.AddDays(-days).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Assert.InRange(days, 1, 365);
        Assert.Equal(90, HistoryViewModel.DaysBack(HistorySpan.Last90Days, now));
    }

    [Fact]
    public void The90DayAnd12MonthCharts_AreDrawnFromDailyTotals()
    {
        WpfApp.RunAndWait(async () =>
        {
            var sent = new List<string>();
            using var vm = new HistoryViewModel(command =>
            {
                sent.Add(command);
                return Task.FromResult<string?>(command.StartsWith("STATS_DAILY", StringComparison.Ordinal)
                    ? """
                      [{"processName":"steam","period":"2026-10-31","bytesReceived":1048576,"bytesSent":1048576},
                       {"processName":"steam","period":"2026-11-01","bytesReceived":2097152,"bytesSent":0},
                       {"processName":"steam","period":"2026-11-30","bytesReceived":3145728,"bytesSent":1048576}]
                      """
                    : "[]");
            }, () => true) { DaysKept = 365 };
            vm.SelectedProcess = "steam";

            vm.Is90Days = true;
            sent.Clear();
            await vm.LoadDataAsync();
            Assert.Equal(["""STATS_DAILY {"process":"steam","days":90}""", "STATS_TOP 90"], sent);
            Assert.Equal(3, vm.HistoryXAxes[0].Labels!.Count);
            Assert.Equal("opennetlimit-history-daily.csv", vm.ExportFileName);

            vm.Is12Months = true;
            sent.Clear();
            await vm.LoadDataAsync();
            var days = HistoryViewModel.DaysBack(HistorySpan.Last12Months, DateTime.UtcNow);
            Assert.Equal([$$"""STATS_DAILY {"process":"steam","days":{{days}}}""", $"STATS_TOP {days}"], sent);
            Assert.Equal(["2026-10", "2026-11"], await ExportedPeriods(vm));
            Assert.Equal([1.0, 5.0], Points(vm, 0));
            Assert.Equal([1.0, 1.0], Points(vm, 1));
            Assert.Equal("opennetlimit-history-monthly.csv", vm.ExportFileName);

            vm.SelectedProcess = "ALL";
            sent.Clear();
            await vm.LoadDataAsync();
            Assert.Equal($$"""STATS_DAILY {"process":null,"days":{{days}}}""", sent[0]);
        });

        static IEnumerable<double?> Points(HistoryViewModel vm, int series) =>
            ((IEnumerable<LiveChartsCore.Defaults.ObservableValue>)vm.HistorySeries[series].Values!).Select(point => point.Value);

        static async Task<string[]> ExportedPeriods(HistoryViewModel vm)
        {
            var path = Path.Combine(Path.GetTempPath(), $"onl-history-{Guid.NewGuid():N}.csv");
            try
            {
                await vm.ExportToAsync(path);
                return [.. File.ReadAllLines(path).Skip(1).Select(row => row.Split(',')[1])];
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void TwelveMonths_IsThereOnlyWhenMoreThan90DaysAreKept()
    {
        WpfApp.Run(() =>
        {
            using var vm = new HistoryViewModel(_ => Task.FromResult<string?>("[]"), () => true);
            Assert.False(vm.CanShow12Months);
            Assert.Equal(LocalizationManager.Format("History_Span12mHint", 90), vm.TwelveMonthsHint);

            vm.DaysKept = HistoryRetention.Keep;
            Assert.True(vm.CanShow12Months);
            Assert.Null(vm.TwelveMonthsHint);
            vm.Is12Months = true;
            vm.DaysKept = 180;
            Assert.True(vm.Is12Months);

            // Set back to 90 days while it's open.
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            vm.DaysKept = 90;
            Assert.True(vm.Is90Days);
            Assert.False(vm.CanShow12Months);
            Assert.Contains(nameof(HistoryViewModel.CanShow12Months), changed);
            Assert.Contains(nameof(HistoryViewModel.TwelveMonthsHint), changed);
        });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    [InlineData("ko")]
    public void TheHistoryHeader_FitsTheSmallestWindow(string language)
    {
        var original = LocalizationManager.CurrentCultureCode;
        try
        {
            LocalizationManager.SetCulture(language, save: false);
            WpfApp.Run(() =>
            {
                var window = new OpenNetLimit.UI.MainWindow();
                try
                {
                    var tab = (TabItem)window.FindName("HistoryTab");
                    var content = (FrameworkElement)tab.Content;
                    // The window's smallest width without its frame and the margins around the tabs.
                    content.Measure(new Size(window.MinWidth - 16 - 48, 500));
                    content.Arrange(new Rect(0, 0, window.MinWidth - 16 - 48, 500));
                    content.UpdateLayout();

                    var heading = (StackPanel)window.FindName("HistoryHeading");
                    var choices = (StackPanel)window.FindName("HistoryChoices");
                    Assert.Same(choices, ((RadioButton)window.FindName("History12MonthsRadio")).Parent);
                    var room = ((FrameworkElement)choices.Parent).ActualWidth;
                    var headingRoom = heading.ActualWidth;
                    foreach (UIElement part in heading.Children.Cast<UIElement>().Append(choices))
                    {
                        var has = part == choices ? room : headingRoom;
                        part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Assert.True(part.DesiredSize.Width <= has, $"{part} needs {part.DesiredSize.Width:0} and has {has:0}");
                    }

                    // And its smallest height still has room for the chart and the table under it.
                    ((TabControl)tab.Parent).SelectedItem = tab;
                    var root = (FrameworkElement)window.Content;
                    root.Measure(new Size(window.MinWidth - 16, window.MinHeight - 39));
                    root.Arrange(new Rect(0, 0, window.MinWidth - 16, window.MinHeight - 39));
                    root.UpdateLayout();
                    var below = (Grid)((Grid)content).Children[1];
                    var needs = below.RowDefinitions.Sum(row => row.Height.IsStar ? row.MinHeight : row.Height.Value);
                    Assert.True(below.ActualHeight > 0 && ((Grid)content).RowDefinitions[1].ActualHeight >= needs,
                        $"The chart and the table need {needs:0} and have {((Grid)content).RowDefinitions[1].ActualHeight:0}");
                }
                finally
                {
                    window.RequestForceClose();
                    window.Close();
                }
            });
        }
        finally
        {
            LocalizationManager.SetCulture(original, save: false);
        }
    }

    [Fact]
    public void HistoryViewModel_SyncsTopApplicationsAcross24h7dAnd30dSpans()
    {
        WpfApp.RunAndWait(async () =>
        {
            var sentCommands = new List<string>();
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var oldDay = DateTime.UtcNow.AddDays(-20).ToString("yyyy-MM-dd");
            var thisHour = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH");

            Task<string?> Send(string cmd)
            {
                sentCommands.Add(cmd);
                if (cmd.StartsWith("STATS_HOURLY", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "ALL", period = thisHour, bytesReceived = 2048L, bytesSent = 1024L }
                    }));
                }
                if (cmd.StartsWith("STATS_DAILY", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "ALL", period = oldDay, bytesReceived = 1000L, bytesSent = 500L },
                        new { processName = "ALL", period = today, bytesReceived = 4096L, bytesSent = 2048L }
                    }));
                }
                if (cmd == "STATS_TOP 1")
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "steam", totalBytesReceived = 3000L, totalBytesSent = 1000L }
                    }));
                }
                if (cmd == "STATS_TOP 7")
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "msedge", totalBytesReceived = 8000L, totalBytesSent = 2000L },
                        new { processName = "steam", totalBytesReceived = 3000L, totalBytesSent = 1000L }
                    }));
                }
                if (cmd == "STATS_TOP 30")
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "OneDrive", totalBytesReceived = 20000L, totalBytesSent = 5000L }
                    }));
                }
                return Task.FromResult<string?>(null);
            }

            using var vm = new HistoryViewModel(Send, () => true);
            Assert.True(vm.Is24Hours);
            await vm.LoadDataAsync();

            Assert.Contains("STATS_HOURLY", sentCommands);
            Assert.Contains("STATS_TOP 1", sentCommands);
            Assert.True(vm.HasTopApplications);
            Assert.Equal("steam", Assert.Single(vm.TopApplications).ProcessName);

            vm.SelectedSpan = HistorySpan.Last7Days;
            await vm.LoadDataAsync();
            Assert.True(vm.Is7Days);
            Assert.Contains("STATS_DAILY", sentCommands);
            Assert.Contains("STATS_TOP 7", sentCommands);
            Assert.Equal(2, vm.TopApplications.Count);
            Assert.Equal("msedge", vm.TopApplications[0].ProcessName);

            vm.SelectedProcess = "msedge";
            vm.SelectedSpan = HistorySpan.Last30Days;
            await vm.LoadDataAsync();
            Assert.True(vm.Is30Days);
            Assert.Contains("STATS_TOP 30", sentCommands);
            Assert.Equal("OneDrive", Assert.Single(vm.TopApplications).ProcessName);
            // Existing process selection stays available in the dropdown even if absent from top list
            Assert.Contains("msedge", vm.ProcessNames);
        });
    }

    [Fact]
    public async Task PipeServer_StatsTop_AcceptsOptionalDaysAndRejectsInvalid()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_top_{Guid.NewGuid():N}.db");
        using var db = new TrafficStatsDb(dbPath);
        try
        {
            db.RecordUsage(TrafficStatsDbTests.Usage(("steam", 5000, 1000)));
            var monitor = new TrafficMonitor();
            var server = new PipeServer(
                monitor,
                new RuleEngine(),
                new BandwidthAlertTracker(monitor),
                new ControlPlaneState { StatsProvider = db },
                new StubVerifier(),
                new StubGeoIpResolver(),
                new PluginManager(new PluginOptions(), NullLogger<PluginManager>.Instance),
                NullLogger<PipeServer>.Instance);

            var defaultReply = await server.ProcessCommandAsync("STATS_TOP", "", CancellationToken.None);
            var oneDayReply = await server.ProcessCommandAsync("STATS_TOP", "1", CancellationToken.None);
            var thirtyDayReply = await server.ProcessCommandAsync("STATS_TOP", "30", CancellationToken.None);
            var badReply = await server.ProcessCommandAsync("STATS_TOP", "nope", CancellationToken.None);
            var zeroReply = await server.ProcessCommandAsync("STATS_TOP", "0", CancellationToken.None);

            Assert.Contains("steam", defaultReply);
            Assert.Contains("steam", oneDayReply);
            Assert.Contains("steam", thirtyDayReply);
            Assert.Contains("\"error\"", badReply);
            Assert.Contains("\"error\"", zeroReply);
        }
        finally
        {
            db.Dispose();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                try { File.Delete(f); } catch { }
        }
    }

    [Fact]
    public void ComputeProcessEmptyMessage_CoversDisconnectedFilteredWaitingAndNonEmpty()
    {
        Assert.Null(MainViewModel.ComputeProcessEmptyMessage(isConnected: true, visibleCount: 1, hasFilter: false));
        Assert.Null(MainViewModel.ComputeProcessEmptyMessage(isConnected: false, visibleCount: 2, hasFilter: false));

        var disconnected = MainViewModel.ComputeProcessEmptyMessage(isConnected: false, visibleCount: 0, hasFilter: false);
        Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), disconnected);

        var filtered = MainViewModel.ComputeProcessEmptyMessage(isConnected: true, visibleCount: 0, hasFilter: true);
        Assert.Equal(LocalizationManager.Text("ProcessGrid_EmptyFiltered"), filtered);

        var waiting = MainViewModel.ComputeProcessEmptyMessage(isConnected: true, visibleCount: 0, hasFilter: false);
        Assert.Equal(LocalizationManager.Text("ProcessGrid_EmptyWaiting"), waiting);
    }

    [Fact]
    public void MainWindow_HasHistoryComboAutomationName_TopAppsGrid_AndProcessEmptyText()
    {
        WpfApp.Run(() =>
        {
            var window = new OpenNetLimit.UI.MainWindow();
            try
            {
                var combo = Assert.IsType<System.Windows.Controls.ComboBox>(window.FindName("HistoryProcessCombo"));
                var comboName = AutomationProperties.GetName(combo);
                Assert.False(string.IsNullOrWhiteSpace(comboName));
                Assert.Equal(LocalizationManager.Text("History_ProcessFilterAutomation"), comboName);

                var topGrid = Assert.IsType<System.Windows.Controls.DataGrid>(window.FindName("TopAppsGrid"));
                Assert.True(topGrid.CanUserSortColumns);
                Assert.Equal(5, topGrid.Columns.Count);
                Assert.Equal("ProcessName", topGrid.Columns[0].SortMemberPath);
                Assert.Equal("BytesReceived", topGrid.Columns[1].SortMemberPath);
                Assert.Equal("BytesSent", topGrid.Columns[2].SortMemberPath);
                Assert.Equal("TotalBytes", topGrid.Columns[3].SortMemberPath);
                Assert.Equal("SharePercent", topGrid.Columns[4].SortMemberPath);

                var emptyText = Assert.IsType<TextBlock>(window.FindName("ProcessEmptyText"));
                Assert.NotNull(emptyText);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }

    [Fact]
    public void GetTopProcesses_OneDay_UsesLast24HoursNotPreviousFullCalendarDay()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"onl_top24h_{Guid.NewGuid():N}.db");
        using var db = new TrafficStatsDb(dbPath);
        try
        {
            db.RecordUsage(TrafficStatsDbTests.Usage(("recent", 2000, 500)));

            // Insert a row from 30 hours ago into both tables (still >= yesterday's UTC date,
            // so a calendar-day query would wrongly include it in 24h top apps).
            var staleUtc = DateTime.UtcNow.AddHours(-30);
            var staleHour = staleUtc.ToString("yyyy-MM-dd'T'HH");
            var staleDate = staleUtc.ToString("yyyy-MM-dd");
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO traffic_hourly (process_name, hour_utc, bytes_received, bytes_sent)
                    VALUES ('oldapp', @hour, 90000, 10000);
                    INSERT INTO traffic_daily (process_name, date_utc, bytes_received, bytes_sent)
                    VALUES ('oldapp', @day, 90000, 10000);
                    """;
                cmd.Parameters.AddWithValue("@hour", staleHour);
                cmd.Parameters.AddWithValue("@day", staleDate);
                cmd.ExecuteNonQuery();
            }

            var top24h = db.GetTopProcesses(days: 1);
            Assert.Equal("recent", Assert.Single(top24h).ProcessName);

            var top7d = db.GetTopProcesses(days: 7);
            Assert.Equal(2, top7d.Count);
            Assert.Equal("oldapp", top7d[0].ProcessName);
        }
        finally
        {
            db.Dispose();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
                try { File.Delete(f); } catch { }
        }
    }

    [Fact]
    public void HistoryViewModel_PreservesSelectionAcrossCaseChangesWithoutResettingToAll()
    {
        WpfApp.RunAndWait(async () =>
        {
            var commands = new List<string>();
            Task<string?> Send(string cmd)
            {
                commands.Add(cmd);
                if (cmd.StartsWith("STATS_TOP", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                    {
                        new { processName = "Steam", totalBytesReceived = 4000L, totalBytesSent = 1000L }
                    }));
                }
                return Task.FromResult<string?>("[]");
            }

            using var vm = new HistoryViewModel(Send, () => true);
            var combo = new System.Windows.Controls.ComboBox { DataContext = vm };
            combo.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(HistoryViewModel.ProcessNames)));
            combo.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                new Binding(nameof(HistoryViewModel.SelectedProcess)) { Mode = BindingMode.TwoWay });

            vm.SelectedProcess = "steam";
            await vm.LoadDataAsync();

            Assert.Equal("Steam", vm.SelectedProcess);
            Assert.Equal("Steam", combo.SelectedItem);
            Assert.Contains("Steam", vm.ProcessNames, StringComparer.Ordinal);
            Assert.DoesNotContain(commands, c => c == "STATS_HOURLY");
        });
    }

    [Fact]
    public void HistoryViewModel_ClearsStaleData_WhenDisconnectedOrStatsTopErrors()
    {
        WpfApp.RunAndWait(async () =>
        {
            bool connected = true;
            bool failTop = false;
            var thisHour = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH");

            Task<string?> Send(string cmd)
            {
                if (cmd.StartsWith("STATS_TOP", StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>(failTop
                        ? "{\"error\":\"stats unavailable\"}"
                        : JsonSerializer.Serialize(new[]
                        {
                            new { processName = "steam", totalBytesReceived = 4000L, totalBytesSent = 1000L }
                        }));
                }
                return Task.FromResult<string?>(JsonSerializer.Serialize(new[]
                {
                    new { processName = "ALL", period = thisHour, bytesReceived = 2048L, bytesSent = 1024L }
                }));
            }

            using var vm = new HistoryViewModel(Send, () => connected);
            await vm.LoadDataAsync();
            Assert.True(vm.CanExport);
            Assert.True(vm.HasTopApplications);

            failTop = true;
            await vm.LoadDataAsync();
            Assert.False(vm.HasTopApplications);

            failTop = false;
            await vm.LoadDataAsync();
            Assert.True(vm.HasTopApplications);

            connected = false;
            vm.SelectedSpan = HistorySpan.Last7Days;
            await vm.LoadDataAsync();
            Assert.False(vm.CanExport);
            Assert.False(vm.HasTopApplications);
        });
    }

    [Fact]
    public void MainViewModel_OnDisconnected_ClearsStaleProcessesAndShowsDisconnectedMessage()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();
            vm.Processes.Add(new ProcessViewModel { ProcessId = 42, ProcessName = "steam" });
            vm.HistoryViewModel.ApplyMarketingFixture();
            Assert.Single(vm.Processes);
            Assert.True(vm.HistoryViewModel.HasTopApplications);

            vm.OnDisconnected();

            Assert.Empty(vm.Processes);
            Assert.False(vm.HistoryViewModel.HasTopApplications);
            Assert.False(vm.HistoryViewModel.CanExport);
            Assert.True(vm.HasProcessEmptyMessage);
            Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.ProcessEmptyMessage);
        });
    }

    [Fact]
    public void History_SaysWhetherItsLoadingEmptyOrOutOfReach()
    {
        WpfApp.RunAndWait(async () =>
        {
            var connected = false;
            var reply = new TaskCompletionSource<string?>();
            using var vm = new HistoryViewModel(_ => reply.Task, () => connected);
            await vm.LoadDataAsync();
            Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.ChartEmptyText);
            Assert.False(vm.IsLoadingChart);

            connected = true;
            var load = vm.LoadDataAsync();
            Assert.True(vm.IsLoadingChart);
            Assert.True(vm.IsLoadingTop);
            Assert.Null(vm.ChartEmptyText);

            reply.SetResult("[]");
            await load;
            Assert.False(vm.IsLoadingChart);
            Assert.Equal(LocalizationManager.Text("History_ChartEmpty"), vm.ChartEmptyText);
            Assert.Equal(LocalizationManager.Text("History_TopAppsEmpty"), vm.TopEmptyText);

            // An error reply isn't an empty history.
            reply = new TaskCompletionSource<string?>();
            reply.SetResult("""{"error":"busy"}""");
            await vm.LoadDataAsync();
            Assert.Equal(LocalizationManager.Text("History_LoadFailed"), vm.ChartEmptyText);
            Assert.Equal(LocalizationManager.Text("History_LoadFailed"), vm.TopEmptyText);
        });
    }

    [Fact]
    public void History_ANewerLoadTakesOverFromOneStillWaiting()
    {
        WpfApp.RunAndWait(async () =>
        {
            var replies = new Queue<TaskCompletionSource<string?>>([new(), new(), new()]);
            var first = replies.Peek();
            var asked = new List<TaskCompletionSource<string?>>();
            using var vm = new HistoryViewModel(_ =>
            {
                asked.Add(replies.Dequeue());
                return asked[^1].Task;
            }, () => true);

            var slow = vm.LoadDataAsync();
            var quick = vm.LoadDataAsync();
            // The load that was replaced used to ask its disposed source for a token and throw.
            first.SetResult("[]");
            await slow;
            Assert.True(vm.IsLoadingChart);

            replies.Peek().SetResult("[]");
            asked[1].SetResult("[]");
            await quick;
            Assert.False(vm.IsLoadingChart);
        });
    }

    [Fact]
    public void ConnectionLog_CopyingOneRowIsWordedForOne()
    {
        WpfApp.Run(() =>
        {
            var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>("[]"), () => true);
            Notice? shown = null;
            vm.NoticeRaised += n => shown = n;

            vm.ReportCopied(1);
            Assert.Equal(LocalizationManager.Text("ConnLog_CopiedOne"), shown!.Text);
            vm.ReportCopied(3);
            Assert.Equal(LocalizationManager.Format("ConnLog_Copied", 3), shown.Text);
            vm.ReportCopyFailed("The clipboard is busy");
            Assert.True(shown.IsError);
        });
    }

    [Fact]
    public void WhileTheServiceIsAway_NumbersSayTheyreWaitingAndNothingCanBeEdited()
    {
        WpfApp.Run(() =>
        {
            using var vm = new MainViewModel();

            Assert.False(vm.IsServiceConnected);
            Assert.Equal(LocalizationManager.Text("Metric_Waiting"), vm.SpeedHint);
            Assert.Equal(LocalizationManager.Text("Metric_Waiting"), vm.ActiveAppsHint);
            // Every card says it doesn't know, the way the whole-PC card does, rather than a zero.
            var unknown = LocalizationManager.Text("PcLimit_Unknown");
            Assert.Equal([unknown, unknown, unknown, unknown],
                new[] { vm.DownloadCardText, vm.UploadCardText, vm.ActiveAppsCardText, vm.PcLimitDisplay });
            Assert.Contains(unknown, vm.DownloadSpeedName);
            Assert.False(vm.CanEditPcLimit);
            Assert.False(vm.RulesViewModel.CanEdit);
            Assert.NotNull(vm.RulesViewModel.EditHint);
        });
    }

    [Fact]
    public void HistoryViewModel_UsesLocalizedAllProcessesLabel_AndRelocalizes()
    {
        WpfApp.Run(() =>
        {
            var previous = LocalizationManager.CurrentCultureCode;
            try
            {
                LocalizationManager.SetCulture("en", save: false);
                using var vm = new HistoryViewModel(_ => Task.FromResult<string?>(null), () => false);
                Assert.Equal(LocalizationManager.Text("History_AllProcesses"), vm.SelectedProcess);
                Assert.Equal(LocalizationManager.Text("History_AllProcesses"), vm.ProcessNames[0]);

                LocalizationManager.SetCulture("es", save: false);
                vm.Relocalize();
                Assert.Equal(LocalizationManager.Text("History_AllProcesses"), vm.SelectedProcess);
                Assert.Equal(LocalizationManager.Text("History_AllProcesses"), vm.ProcessNames[0]);
            }
            finally
            {
                LocalizationManager.SetCulture(previous, save: false);
            }
        });
    }

    [Fact]
    public void ConnectionLogViewModel_UpdatesEmptyMessageWhenServiceConnects()
    {
        WpfApp.RunAndWait(async () =>
        {
            bool connected = false;
            var vm = new ConnectionLogViewModel(_ => Task.FromResult<string?>("[]"), () => connected);
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.Equal(LocalizationManager.Text("Empty_NotConnected"), vm.EmptyMessage);
            Assert.False(vm.IsLoading);

            connected = true;
            Assert.Null(vm.EmptyMessage);
            Assert.True(vm.IsLoading);
            await vm.LoadAsync();

            Assert.Contains(nameof(ConnectionLogViewModel.EmptyMessage), changed);
            Assert.Equal(LocalizationManager.Text("ConnLog_EmptyYet"), vm.EmptyMessage);
            Assert.False(vm.IsLoading);
        });
    }

    private sealed class StubVerifier : IProcessVerifier
    {
        public Task<ProcessVerificationInfo> VerifyFileAsync(string processPath, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IReadOnlyList<ProcessVerificationInfo> GetCachedResults() => [];
    }

    private sealed class StubGeoIpResolver : IGeoIpResolver
    {
        public Task<GeoIpInfo> ResolveAsync(IPAddress ipAddress, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public GeoIpInfo? GetCached(IPAddress ipAddress) => null;
        public IReadOnlyList<GeoIpInfo> GetCachedResults() => [];
    }
}
