using System.Collections.ObjectModel;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// Deterministic sample data used only when <see cref="MarketingCapture.IsEnabled"/> is set by
/// the isolated-desktop screenshot capture tool.
/// </summary>
internal static class MarketingFixtures
{
    public static WholePcLimit PcLimitFixture { get; } = new()
    {
        DownloadBytesPerSecond = 20L * 1024 * 1024,
        UploadBytesPerSecond = 3L * 1024 * 1024
    };

    public static DiagnosticInfo DiagnosticsFixture { get; } = new()
    {
        Running = true,
        VirusTotalConfigured = true,
        VirusTotalKeySaved = true,
        GeoIpEnabled = true,
        GeoIpSource = "Local MMDB",
        ApiKeyConfigured = true
    };

    public static HistoryRetentionStatus HistoryRetentionFixture { get; } = new() { DailyDays = 365 };

    public static AutoPauseConfig AutoPauseFixture { get; } = new()
    {
        Enabled = true,
        Processes = ["EasyAntiCheat_EOS", "vgc"]
    };

    public static MeteredNetworks MeteredNetworksFixture { get; } = new() { Names = ["Phone hotspot"] };

    public static NetworkState NetworkStateFixture { get; } = new()
    {
        NetworkNames = ["Home Fiber 5G"],
        Metered = false
    };

    public static BandwidthRule SampleRuleFixture { get; } = new()
    {
        Name = "Steam downloads",
        ProcessName = "steam",
        ProcessPath = @"C:\Program Files (x86)\Steam\steam.exe",
        Action = RuleAction.Limit,
        TrafficPriority = TrafficPriority.Low,
        Direction = RuleDirection.Both,
        DownloadBytesPerSecond = 8L * 1024 * 1024,
        UploadBytesPerSecond = 1024L * 1024,
        GroupName = "Games",
        ProfileName = "Gaming",
        Enabled = true,
        Schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(9, 0),
            EndTime = new TimeOnly(17, 0),
            ActiveDays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]
        },
        RemotePortFilter = 443,
        ProtocolFilter = "Tcp",
        DnsDomainFilter = "*.steamcontent.com",
        Quota = new QuotaConfig
        {
            LimitBytes = 5120L * 1024 * 1024,
            Period = QuotaPeriod.Daily,
            OnExceeded = QuotaAction.Throttle,
            ThrottleBytesPerSecond = 256L * 1024
        }
    };

    public static BandwidthAlertRule SampleAlertFixture { get; } = new()
    {
        Name = "Big download",
        ProcessName = "steam",
        Direction = RuleDirection.Download,
        ThresholdBytesPerSecond = 50L * 1024 * 1024,
        CooldownSeconds = 600,
        Enabled = true
    };

    public static TransferPowerWatchConfig SamplePowerWatchFixture { get; } = new(
        "steam",
        PowerWatchAction.Sleep,
        64L * 1024,
        TimeSpan.FromMinutes(3));

    public static IReadOnlyList<AskPrompt> SampleAskPrompts { get; } =
    [
        new AskPrompt
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            ProcessName = "Discord",
            ProcessPath = @"C:\Users\Alex\AppData\Local\Discord\app-1.0.9168\Discord.exe",
            SuggestedWildcardPath = @"C:\Users\Alex\AppData\Local\Discord\app-*\Discord.exe",
            VerifiedPublisher = "Discord Inc.",
            RemoteAddress = "162.159.135.234",
            RemoteHost = "gateway.discord.gg",
            RemotePort = 443,
            Protocol = "Tcp",
            HeldPackets = 4,
            FirstAttemptAt = new DateTime(2026, 12, 21, 18, 30, 0, DateTimeKind.Utc)
        },
        new AskPrompt
        {
            Id = Guid.Parse("22222222-3333-4444-5555-666666666666"),
            ProcessName = "curl",
            ProcessPath = @"C:\Windows\System32\curl.exe",
            RemoteAddress = "93.184.216.34",
            RemoteHost = "example.com",
            RemotePort = 443,
            Protocol = "Tcp",
            HeldPackets = 2,
            FirstAttemptAt = new DateTime(2026, 12, 21, 18, 31, 0, DateTimeKind.Utc)
        }
    ];

    // One sample every two seconds makes a minute, with the seconds between filled in halfway.
    private static IEnumerable<double> PerSecond(double[] megabytes)
    {
        for (int i = 0; i < megabytes.Length; i++)
        {
            yield return megabytes[i] * 1024 * 1024;
            yield return (megabytes[i] + megabytes[Math.Min(i + 1, megabytes.Length - 1)]) / 2 * 1024 * 1024;
        }
    }

    public static void PopulateMainView(
        TrafficChartViewModel chart,
        ObservableCollection<ProcessViewModel> processes)
    {
        double[] downloadMbps =
        [
            6.2, 7.1, 7.5, 8.8, 9.4, 8.9, 10.2, 11.6, 10.8, 12.4,
            13.1, 12.7, 14.5, 15.2, 14.8, 16.1, 15.6, 17.3, 16.8, 18.6,
            17.9, 18.2, 16.7, 17.4, 18.1, 17.6, 19.2, 18.8, 17.5, 18.6
        ];
        double[] uploadMbps =
        [
            0.8, 1.0, 0.9, 1.2, 1.1, 1.3, 1.4, 1.2, 1.6, 1.5,
            1.7, 1.9, 1.6, 1.8, 2.0, 1.9, 2.2, 2.1, 2.3, 2.4,
            2.2, 2.5, 2.3, 2.1, 2.4, 2.6, 2.5, 2.3, 2.4, 2.4
        ];

        chart.LoadSamples(PerSecond(downloadMbps), PerSecond(uploadMbps));

        // Match real Windows Process.ProcessName values (no .exe suffix).
        processes.Add(Row(new ProcessTrafficInfo
        {
            ProcessId = 18432,
            ProcessName = "msedge",
            CurrentDownloadBytesPerSecond = Mb(8.4),
            CurrentUploadBytesPerSecond = Kb(620),
            TotalBytesReceived = Gb(5.8),
            TotalBytesSent = Mb(320.4),
            DownloadLimitBytesPerSecond = Mb(12),
            UploadLimitBytesPerSecond = Mb(1.5),
            TrafficPriority = TrafficPriority.High
        }));
        processes.Add(Row(new ProcessTrafficInfo
        {
            ProcessId = 10288,
            ProcessName = "steam",
            CurrentDownloadBytesPerSecond = Mb(6.1),
            CurrentUploadBytesPerSecond = Mb(1.2),
            TotalBytesReceived = Gb(18.4),
            TotalBytesSent = Gb(2.1),
            DownloadLimitBytesPerSecond = Mb(8),
            TrafficPriority = TrafficPriority.Low
        }));
        processes.Add(Row(new ProcessTrafficInfo
        {
            ProcessId = 22576,
            ProcessName = "OneDrive",
            CurrentDownloadBytesPerSecond = Mb(2.7),
            CurrentUploadBytesPerSecond = Kb(480),
            TotalBytesReceived = Gb(3.2),
            TotalBytesSent = Gb(1.8),
            DownloadLimitBytesPerSecond = Mb(3),
            UploadLimitBytesPerSecond = Kb(768),
            TrafficPriority = TrafficPriority.Low
        }));
        processes.Add(Row(new ProcessTrafficInfo
        {
            ProcessId = 30844,
            ProcessName = "Teams",
            CurrentDownloadBytesPerSecond = Kb(640),
            CurrentUploadBytesPerSecond = Kb(190),
            TotalBytesReceived = Gb(1.6),
            TotalBytesSent = Mb(740)
        }));
        processes.Add(Row(new ProcessTrafficInfo
        {
            ProcessId = 1532,
            ProcessName = "svchost",
            Services = ["BITS", "DoSvc"],
            CurrentDownloadBytesPerSecond = Kb(210),
            CurrentUploadBytesPerSecond = Kb(42),
            TotalBytesReceived = Mb(890),
            TotalBytesSent = Mb(120),
            DownloadLimitBytesPerSecond = Kb(256)
        }));
    }

    /// <summary>
    /// The row a live poll makes from the service's numbers, with the same wording for the limit,
    /// the same priority and the same hint on a svchost's controls.
    /// </summary>
    private static ProcessViewModel Row(ProcessTrafficInfo info)
    {
        var row = new ProcessViewModel
        {
            ProcessId = info.ProcessId,
            ProcessName = info.ProcessName,
            Services = info.Services,
            ProtectedReason = ProcessRowText.ProtectedReason(info),
            DownloadBytesPerSecond = info.CurrentDownloadBytesPerSecond,
            UploadBytesPerSecond = info.CurrentUploadBytesPerSecond,
            TotalBytesReceived = info.TotalBytesReceived,
            TotalBytesSent = info.TotalBytesSent,
            DownloadDisplay = ProcessViewModel.FormatBytes(info.CurrentDownloadBytesPerSecond),
            UploadDisplay = ProcessViewModel.FormatBytes(info.CurrentUploadBytesPerSecond),
            TotalDownDisplay = ProcessViewModel.FormatTotalBytes(info.TotalBytesReceived),
            TotalUpDisplay = ProcessViewModel.FormatTotalBytes(info.TotalBytesSent),
            LimitDisplay = ProcessRowText.LimitText(info),
            InlineHint = ProcessRowText.InlineHint(info, editHint: null)
        };
        row.IsBlocked = info.IsBlocked;
        row.ShowPriority(info.TrafficPriority);
        row.ShowLimits(info.DownloadLimitBytesPerSecond ?? 0, info.UploadLimitBytesPerSecond ?? 0);
        return row;
    }

    private static long Kb(double kilobytes) => (long)Math.Round(kilobytes * 1024);

    private static long Mb(double megabytes) => (long)Math.Round(megabytes * 1024 * 1024);

    private static long Gb(double gigabytes) => (long)Math.Round(gigabytes * 1024 * 1024 * 1024);
}
