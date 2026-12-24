using System.Globalization;
using System.Windows;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class SpeedTextTests
{
    private const RateDisplayUnit Bytes = RateDisplayUnit.BytesPerSecond;
    private const RateDisplayUnit Bits = RateDisplayUnit.BitsPerSecond;

    [Theory]
    // A plain number is in the box's unit.
    [InlineData("800", Bytes, 819_200, Bytes, false)]
    [InlineData("800", Bits, 100_000, Bits, false)]
    [InlineData(" 0 ", Bytes, 0, Bytes, false)]
    // The unit it says wins over the box's.
    [InlineData("20 Mbps", Bytes, 2_500_000, Bits, true)]
    [InlineData("20Mbps", Bits, 2_500_000, Bits, true)]
    [InlineData("20 mbps", Bytes, 2_500_000, Bits, true)]
    [InlineData("20 Mb/s", Bytes, 2_500_000, Bits, true)]
    [InlineData("20 Mbit/s", Bytes, 2_500_000, Bits, true)]
    [InlineData("20 mbits/s", Bytes, 2_500_000, Bits, true)]
    [InlineData("800kbps", Bytes, 100_000, Bits, true)]
    [InlineData("1 Gbps", Bytes, 125_000_000, Bits, true)]
    [InlineData("800 bps", Bytes, 100, Bits, true)]
    [InlineData("2.5 MB/s", Bits, 2_621_440, Bytes, true)]
    [InlineData("2.5MB/s", Bytes, 2_621_440, Bytes, true)]
    [InlineData("800 KB/s", Bits, 819_200, Bytes, true)]
    [InlineData("800 kBps", Bits, 819_200, Bytes, true)]
    [InlineData("1 GB/s", Bits, 1_073_741_824, Bytes, true)]
    [InlineData("1 MiB/s", Bits, 1_048_576, Bytes, true)]
    [InlineData("500 B/s", Bits, 500, Bytes, true)]
    [InlineData(".5 MB/s", Bytes, 524_288, Bytes, true)]
    // No telling bits from bytes here, so it's what the box is in.
    [InlineData("800k", Bytes, 819_200, Bytes, true)]
    [InlineData("800k", Bits, 100_000, Bits, true)]
    [InlineData("20 mb/s", Bytes, 20_971_520, Bytes, true)]
    [InlineData("20 mb/s", Bits, 2_500_000, Bits, true)]
    [InlineData("20 MBPS", Bytes, 20_971_520, Bytes, true)]
    [InlineData("20 MBPS", Bits, 2_500_000, Bits, true)]
    // Less than a byte a second, but not 0, which means no limit.
    [InlineData("1 bps", Bytes, 1, Bits, true)]
    [InlineData("0 Mbps", Bytes, 0, Bits, true)]
    public void ReadsASpeed(string text, RateDisplayUnit box, long bytes, RateDisplayUnit meant, bool hasUnit)
    {
        Assert.True(SpeedText.TryParse(text, box, out var speed));
        Assert.Equal(new TypedSpeed(bytes, meant, hasUnit), speed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("-5")]
    [InlineData("-5 Mbps")]
    [InlineData("1.5")]
    [InlineData("1,000")]
    [InlineData("abc")]
    [InlineData("12a")]
    [InlineData("1e3")]
    [InlineData("Mbps")]
    [InlineData(". MB/s")]
    [InlineData("1.2.3 MB/s")]
    [InlineData("1.000,5 MB/s")]
    [InlineData("5 TB/s")]
    [InlineData("5/s")]
    [InlineData("5 Mibps")]
    [InlineData("5 Mbps down")]
    [InlineData("9007199254740993")]
    [InlineData("9007199254740993 KB/s")]
    [InlineData("99999999999999999999999999999999 GB/s")]
    public void RefusesWhatIsntOne(string text) => Assert.False(SpeedText.TryParse(text, Bytes, out _));

    [Theory]
    [InlineData("en", "2.5 MB/s", 2_621_440L)]
    [InlineData("en", "2,5 MB/s", 2_621_440L)]
    [InlineData("en", "2.500 MB/s", 2_621_440L)]
    // Two and a half, or two and a half thousand.
    [InlineData("en", "2,500 MB/s", null)]
    [InlineData("es", "2,5 MB/s", 2_621_440L)]
    [InlineData("es", "2.5 MB/s", 2_621_440L)]
    [InlineData("es", "2,500 MB/s", 2_621_440L)]
    [InlineData("es", "2.500 MB/s", null)]
    public void DecimalsFollowTheAppsLanguage(string language, string text, long? bytes)
    {
        var before = ByteFormatting.Numbers;
        try
        {
            ByteFormatting.Numbers = CultureInfo.GetCultureInfo(language);

            Assert.Equal(bytes, SpeedText.TryParse(text, Bytes, out var speed) ? speed.BytesPerSecond : null);
        }
        finally { ByteFormatting.Numbers = before; }
    }

    [Fact]
    public void ABox_KeepsTheExactSpeedItShowed()
    {
        // 1500 B/s shows as 2 in a box for KB/s.
        Assert.True(RuleDraft.TrySpeed("2", Bytes, 1500, out var bytes));
        Assert.Equal(1500, bytes);
        Assert.True(RuleDraft.TrySpeed("2 KB/s", Bytes, 1500, out bytes));
        Assert.Equal(2048, bytes);
        Assert.True(RuleDraft.TrySpeed("", Bytes, 1500, out bytes));
        Assert.Equal(0, bytes);
    }

    [Theory]
    [InlineData("20Mbps", "2.5MB/s", 2_500_000, 2_621_440)]
    [InlineData("512", "800k", 524_288, 819_200)]
    public void Cli_TakesASpeedWithItsUnit(string download, string upload, long down, long up)
    {
        string[] speeds = ["--download", download, "--upload", upload];
        var error = new StringWriter();

        var rule = Cli.BuildAddRuleBody(["--process", "steam", .. speeds], error);
        var wholePc = Cli.PcLimitBody(speeds, error);
        var answer = Cli.AskAnswerBody([Guid.NewGuid().ToString(), "limit", .. speeds], error);

        Assert.Equal("", error.ToString());
        Assert.Equal((down, up), ((long)rule!["downloadBytesPerSecond"]!, (long)rule["uploadBytesPerSecond"]!));
        Assert.Equal((down, up), ((long)wholePc!["downloadBytesPerSecond"], (long)wholePc["uploadBytesPerSecond"]));
        Assert.Equal((down, up), ((long)answer!["downloadBytesPerSecond"], (long)answer["uploadBytesPerSecond"]));
    }

    [Fact]
    public void Cli_ARuleCanLeaveADirectionUnlimited()
    {
        var error = new StringWriter();

        Assert.Equal(0L, Cli.BuildAddRuleBody(["--process", "steam", "--download", "512", "--upload", "0"], error)!["uploadBytesPerSecond"]);
        Assert.Null(Cli.BuildAddRuleBody(["--process", "steam", "--download", "fast"], error));
        Assert.Contains("--download value 'fast' is not a speed", error.ToString());
    }

    [Fact]
    public void Dialogs_ShowTheSpeedInTheOtherUnit_AndDropTheLabelItDoesntNeed() => InKilobytes(() =>
    {
        var limit = SetLimitDialog.ForApp("steam", null);
        var watch = new PowerWatchDialog("steam");
        BandwidthRule? savedRule = null;
        var rule = new RuleEditorDialog(null, edited => { savedRule = edited; return Task.FromResult<string?>(null); });
        var alert = new AlertEditorDialog(null, _ => Task.FromResult<string?>(null));
        try
        {
            Assert.Equal("", limit.DownloadOtherText.Text);
            limit.DownloadBox.Text = "8192";
            Assert.Equal($"= {ByteFormatting.FormatRate(8192 * 1024, Bits)}", limit.DownloadOtherText.Text);
            Assert.Equal(Visibility.Visible, limit.DownloadUnitText.Visibility);

            limit.DownloadBox.Text = "20 Mbps";
            limit.UploadBox.Text = "2 MB/s";
            Assert.Equal($"= {ByteFormatting.FormatRate(2_500_000, Bytes)}", limit.DownloadOtherText.Text);
            Assert.Equal($"= {ByteFormatting.FormatRate(2 * 1024 * 1024, Bits)}", limit.UploadOtherText.Text);
            Assert.Equal(Visibility.Collapsed, limit.DownloadUnitText.Visibility);
            Assert.True(limit.ReadRates());
            Assert.Equal((2_500_000, 2_097_152), (limit.DownloadBytesPerSecond, limit.UploadBytesPerSecond));

            limit.DownloadBox.Text = "fast";
            Assert.Equal("", limit.DownloadOtherText.Text);
            Assert.False(limit.ReadRates());

            rule.DownloadBox.Text = "20 Mbps";
            rule.UploadBox.Text = "";
            Assert.Equal($"= ↓ {ByteFormatting.FormatRate(2_500_000, Bytes)}", rule.SpeedOtherText.Text);
            Assert.Equal(Visibility.Hidden, rule.DownloadUnitText.Visibility);
            Assert.Equal(Visibility.Visible, rule.UploadUnitText.Visibility);

            alert.ThresholdBox.Text = "1 MB/s";
            Assert.Equal($"= {ByteFormatting.FormatRate(1024 * 1024, Bits)}", alert.ThresholdOtherText.Text);

            watch.ThresholdBox.Text = "2 Mbps";
            Assert.Equal($"= {ByteFormatting.FormatRate(250_000, Bytes)}", watch.ThresholdOtherText.Text);
            Assert.True(watch.TryBuildConfig(out var config, out _, out _));
            Assert.Equal(250_000, config!.ThresholdBytesPerSecond);
            watch.ThresholdBox.Text = "";
            Assert.False(watch.TryBuildConfig(out _, out var errorKey, out _));
            Assert.Equal("PowerWatch_BadThreshold", errorKey);
            Assert.Null(savedRule);
        }
        finally
        {
            limit.Close();
            watch.Close();
            rule.Close();
            alert.Close();
        }
    });

    [Fact]
    public void DraftsAndAskAnswers_TakeASpeedWithItsUnit()
    {
        var rule = new RuleDraft
        {
            ProcessName = "steam", DownloadKbps = "20 Mbps", UploadKbps = "",
            HasQuota = true, QuotaMegabytes = "100", QuotaAction = QuotaAction.Throttle, ThrottleKbps = "1 Mbps"
        }.Build(null).Rule!;
        Assert.Equal((2_500_000, 0, 125_000), (rule.DownloadBytesPerSecond, rule.UploadBytesPerSecond, rule.Quota!.ThrottleBytesPerSecond));

        var alert = new AlertDraft { ProcessName = "steam", ThresholdKbps = "8 Mbps", CooldownMinutes = "5" }.Build(null).Alert!;
        Assert.Equal(1_000_000, alert.ThresholdBytesPerSecond);

        var answer = AskPromptText.LimitAnswer(Guid.NewGuid(), "20 Mbps", "", null, Bytes).Answer!;
        Assert.Equal(2_500_000, answer.DownloadBytesPerSecond);
    }

    private static void InKilobytes(Action body) => WpfApp.Run(() =>
    {
        var before = DisplayUnits.RateUnit;
        try
        {
            DisplayUnits.SetUnit(Bytes);
            body();
        }
        finally { DisplayUnits.SetUnit(before); }
    });
}
