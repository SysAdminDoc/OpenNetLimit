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
public sealed partial class SpeedTextTests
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
    [InlineData("500 Bps", Bits, 500, Bytes, true)]
    [InlineData("800 bit/s", Bytes, 100, Bits, true)]
    [InlineData("1 KiBps", Bits, 1024, Bytes, true)]
    [InlineData("20 kbit", Bytes, 2500, Bits, true)]
    [InlineData("20 Mb", Bytes, 2_500_000, Bits, true)]
    [InlineData("20 MB", Bits, 20_971_520, Bytes, true)]
    [InlineData("20 mBps", Bits, 20_971_520, Bytes, true)]
    [InlineData(".5 MB/s", Bytes, 524_288, Bytes, true)]
    // No telling bits from bytes here, so it's what the box is in.
    [InlineData("800k", Bytes, 819_200, Bytes, true)]
    [InlineData("800k", Bits, 100_000, Bits, true)]
    [InlineData("800k/s", Bytes, 819_200, Bytes, true)]
    [InlineData("20 mb", Bytes, 20_971_520, Bytes, true)]
    [InlineData("20 mb", Bits, 2_500_000, Bits, true)]
    [InlineData("20 mb/s", Bytes, 20_971_520, Bytes, true)]
    [InlineData("20 mb/s", Bits, 2_500_000, Bits, true)]
    [InlineData("20 MBPS", Bytes, 20_971_520, Bytes, true)]
    [InlineData("20 MBPS", Bits, 2_500_000, Bits, true)]
    // Less than a byte a second, but not 0, which means no limit.
    [InlineData("1 bps", Bytes, 1, Bits, true)]
    [InlineData("0 Mbps", Bytes, 0, Bits, true)]
    [InlineData("0.0 MB/s", Bytes, 0, Bytes, true)]
    [InlineData("0800", Bytes, 819_200, Bytes, false)]
    // The space a Chinese keyboard types, and the one that doesn't break.
    [InlineData("20\u3000Mbps", Bytes, 2_500_000, Bits, true)]
    [InlineData("20\u00A0Mbps", Bytes, 2_500_000, Bits, true)]
    // The most that fits.
    [InlineData("9223372036854775807 B/s", Bytes, long.MaxValue, Bytes, true)]
    public void ReadsASpeed(string text, RateDisplayUnit box, long bytes, RateDisplayUnit meant, bool hasUnit)
    {
        Assert.True(SpeedText.TryParse(text, box, out var speed));
        Assert.Equal((bytes, meant, hasUnit), (speed.BytesPerSecond, speed.Unit, speed.HasUnit));
    }

    [Theory]
    [InlineData("20 mb", true)]
    [InlineData("20 mb/s", true)]
    [InlineData("20 MBPS", true)]
    [InlineData("20 kb/s", true)]
    [InlineData("20 mbps", false)]
    [InlineData("20 Mb/s", false)]
    [InlineData("20 MB/s", false)]
    [InlineData("20 mbit", false)]
    [InlineData("800k", false)]
    [InlineData("800", false)]
    public void SaysWhenAUnitCouldBeBitsOrBytes(string text, bool either)
    {
        foreach (var box in new[] { Bytes, Bits })
        {
            Assert.True(SpeedText.TryParse(text, box, out var speed));
            Assert.Equal(either, speed.EitherUnit);
        }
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
    [InlineData("9223372036854775808 B/s")]
    [InlineData("8589934592 GB/s")]
    [InlineData("\t")]
    [InlineData("+5")]
    [InlineData("+5 Mbps")]
    [InlineData("\u22125 Mbps")]
    [InlineData("1e3 KB/s")]
    [InlineData("0x10")]
    [InlineData("1,5.2 MB/s")]
    [InlineData("1..5 MB/s")]
    [InlineData("1,048,576 KB/s")]
    [InlineData("1 500 KB/s")]
    [InlineData("5-10 MB/s")]
    [InlineData("5 MB/s.")]
    [InlineData("5 MB/")]
    [InlineData("5 MBs")]
    [InlineData("20 KBIT")]
    [InlineData("20 kib/s")]
    [InlineData("20 iB/s")]
    // Digits and points that only look like the ones a number here is made of.
    [InlineData("\uFF12\uFF10")]
    [InlineData("\uFF12\uFF10 Mbps")]
    [InlineData("2\uFF10 Mbps")]
    [InlineData("2\uFF0E5 MB/s")]
    [InlineData("\u0665 MB/s")]
    [InlineData("5\u00B2 MB/s")]
    // What a shell or a paste can leave there.
    [InlineData("C:/")]
    [InlineData("C:/20")]
    [InlineData("20C:/")]
    [InlineData("20 C:/")]
    [InlineData("/20")]
    [InlineData("20/")]
    [InlineData("99999999999999999999999999999999 GB/s")]
    public void RefusesWhatIsntOne(string text)
    {
        Assert.False(SpeedText.TryParse(text, Bytes, out _));
        // More bits than bytes fit in a long, so the size alone can be fine there.
        if (text != "9007199254740993")
            Assert.False(SpeedText.TryParse(text, Bits, out _));
    }

    /// <summary>
    /// "5 b" is what's left of "5 kb" or "5 Mb" when a letter goes missing, and read as it stands
    /// it's a limit a thousand times lower. "20 Mps" lost the letter that says bits or bytes.
    /// </summary>
    [Theory]
    [InlineData("5 b")]
    [InlineData("5b")]
    [InlineData("5 b/s")]
    [InlineData("5 B")]
    [InlineData("5 BPS")]
    [InlineData("5 bit")]
    [InlineData("5 bits")]
    [InlineData("20 Mps")]
    [InlineData("20 kps")]
    public void RefusesAUnitWithALetterMissing(string text)
    {
        Assert.False(SpeedText.TryParse(text, Bytes, out _));
        Assert.False(SpeedText.TryParse(text, Bits, out _));
    }

    /// <summary>
    /// "1.500 KB/s" is one and a half to one reader and fifteen hundred to the next, whatever the
    /// app's language is: a German PC runs it in English.
    /// </summary>
    [Theory]
    [InlineData("1,500")]
    [InlineData("1.500")]
    [InlineData("1,500 KB/s")]
    [InlineData("1.500 KB/s")]
    [InlineData("1,500 MB/s")]
    [InlineData("1.500 MB/s")]
    [InlineData("1500,500 KB/s")]
    [InlineData("1500.500 KB/s")]
    [InlineData("1,048,576 KB/s")]
    [InlineData("1.048.576 KB/s")]
    public void RefusesWhatCouldBeThousands_InEveryLanguage(string text) => InEveryLanguage(language =>
    {
        Assert.False(SpeedText.TryParse(text, Bytes, out _), language);
        Assert.False(SpeedText.TryParse(text, Bits, out _), language);
    });

    [Theory]
    [InlineData("0.500 MB/s", 524_288)]
    [InlineData("0,500 MB/s", 524_288)]
    [InlineData(".500 MB/s", 524_288)]
    [InlineData("1.50 MB/s", 1_572_864)]
    [InlineData("1,50 MB/s", 1_572_864)]
    [InlineData("1.5000 MB/s", 1_572_864)]
    [InlineData("5. MB/s", 5_242_880)]
    public void TakesADecimalThatCantBeThousands_InEveryLanguage(string text, long bytes) => InEveryLanguage(language =>
    {
        Assert.True(SpeedText.TryParse(text, Bytes, out var speed), language);
        Assert.Equal(bytes, speed.BytesPerSecond);
    });

    [Theory]
    [InlineData("en", "2.5 MB/s", 2_621_440L)]
    [InlineData("en", "2,5 MB/s", 2_621_440L)]
    // Two and a half, or two and a half thousand.
    [InlineData("en", "2.500 MB/s", null)]
    [InlineData("en", "2,500 MB/s", null)]
    [InlineData("es", "2,5 MB/s", 2_621_440L)]
    [InlineData("es", "2.5 MB/s", 2_621_440L)]
    [InlineData("es", "2,500 MB/s", null)]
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

    /// <summary>
    /// FluxLimiter 1.4.0 (December 2026) read "1,5 MB" as no limit at all. Here it's one and a
    /// half, in a speed box, on the command line and as a data cap, or refused, never 0.
    /// </summary>
    [Fact]
    public void OneComma5MB_InSpanish_IsOneAndAHalf_OrRefused()
    {
        var before = (ByteFormatting.Numbers, CultureInfo.CurrentCulture);
        try
        {
            ByteFormatting.Numbers = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES");

            Assert.True(SpeedText.TryParse("1,5 MB", Bytes, out var speed));
            Assert.Equal(1_572_864, speed.BytesPerSecond);
            Assert.Equal(1_572_864L, Cli.BuildAddRuleBody(["--process", "steam", "--download", "1,5 MB"], new StringWriter())!
                ["downloadBytesPerSecond"]);
            // The cap's unit list says MB, in thousands as plans bill. A unit typed in the amount is refused.
            Assert.True(RuleDraft.TryCap("1,5", CapUnit.Megabytes, 0, out var cap));
            Assert.Equal(1_500_000, cap);
            Assert.False(RuleDraft.TryCap("1,5 MB", CapUnit.Megabytes, 0, out _));
        }
        finally
        {
            (ByteFormatting.Numbers, CultureInfo.CurrentCulture) = before;
        }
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

    /// <summary>
    /// There's no box here to say which unit was meant, and nothing shows the speed back before
    /// it's a limit, so letters that fit both are asked about.
    /// </summary>
    [Theory]
    [InlineData("20mb/s")]
    [InlineData("20mb")]
    [InlineData("20MBPS")]
    [InlineData("800kb/s")]
    public void Cli_AsksWhetherBitsOrBytesWereMeant(string typed)
    {
        string[] speeds = ["--download", typed];
        foreach (var body in new Func<TextWriter, object?>[]
        {
            error => Cli.BuildAddRuleBody(["--process", "steam", .. speeds], error),
            error => Cli.PcLimitBody(speeds, error),
            error => Cli.AskAnswerBody([Guid.NewGuid().ToString(), "limit", .. speeds], error)
        })
        {
            var error = new StringWriter();
            Assert.Null(body(error));
            Assert.Equal($"Error: --download value '{typed}' could mean bits or bytes. "
                + $"Write 20Mbps for megabits or 2.5MB/s for megabytes{Environment.NewLine}", error.ToString());
        }
    }

    [Theory]
    [InlineData("1,500")]
    [InlineData("1.5")]
    [InlineData("5b")]
    [InlineData("-5")]
    [InlineData("C:/")]
    public void Cli_SaysHowToWriteASpeedItRefused(string typed)
    {
        var error = new StringWriter();

        Assert.Null(Cli.PcLimitBody(["--upload", typed], error));
        Assert.Equal($"Error: --upload value '{typed}' is not a speed above 0. Use a whole number of KB/s, like 1500, "
            + $"or say the unit, like 20Mbps or 2.5MB/s{Environment.NewLine}", error.ToString());
    }

    /// <summary>
    /// The message for a refused speed has to show what would work. The one for the power watch
    /// named "1,048,576 KB/s" as the most it takes, and refused exactly that.
    /// </summary>
    [Theory]
    [InlineData("Inline_BadNumber", Bytes)]
    [InlineData("Inline_BadNumberBits", Bits)]
    [InlineData("SetLimit_InvalidMessage", Bytes)]
    [InlineData("RuleEditor_BadSpeed", Bytes)]
    [InlineData("RuleEditor_NeedThrottle", Bytes)]
    [InlineData("RuleEditor_NeedThrottleBits", Bits)]
    [InlineData("AlertEditor_NeedThreshold", Bytes)]
    [InlineData("AlertEditor_NeedThresholdBits", Bits)]
    [InlineData("PowerWatch_BadThreshold", Bytes)]
    [InlineData("PowerWatch_BadThresholdBits", Bits)]
    public void EverySpeedARefusalNames_IsOneTheBoxTakes(string key, RateDisplayUnit unit) => InEveryLanguage(language =>
    {
        var text = LocalizationManager.Text(key);
        var named = SpeedsIn().Matches(text).Select(m => m.Value).Where(s => s != "0").ToList();

        // A plain number and one with its unit.
        Assert.Contains(named, s => s.All(char.IsAsciiDigit));
        Assert.Contains(named, s => s.Any(char.IsAsciiLetter));
        Assert.All(named, s => Assert.True(SpeedText.TryParse(s, unit, out _), $"{language}: {s} in \"{text}\""));
    });

    /// <summary>
    /// The power watch's upper end is named in a unit that keeps it short, since "1048576" is hard
    /// to read and "1,048,576" is a number the box refuses. The watch still takes that end.
    /// </summary>
    [Theory]
    [InlineData("PowerWatch_BadThreshold", Bytes)]
    [InlineData("PowerWatch_BadThresholdBits", Bits)]
    public void ThePowerWatchRefusal_NamesAShortUpperEndItTakes(string key, RateDisplayUnit unit) => InEveryLanguage(language =>
    {
        var text = LocalizationManager.Text(key);
        var named = SpeedsIn().Matches(text).Select(m => m.Value).ToList();
        Assert.All(named, s => Assert.True(s.TakeWhile(c => c != ' ').Count(char.IsAsciiDigit) <= 4, $"{language}: {s} in \"{text}\""));

        var largest = named.Select(s => SpeedText.TryParse(s, unit, out var speed) ? speed.BytesPerSecond : 0).Max();
        long units = largest / (unit == Bits ? DisplayUnits.BytesPerKilobit : DisplayUnits.BytesPerKilobyte);
        Assert.True(units >= 1_000_000, $"{language}: the top of the range is {units} in \"{text}\"");
        Assert.True(TransferPowerWatchConfig.TryValidate(units, 3, unit, out _), $"{language}: {units} in \"{text}\"");
    });

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+(?:[.,]\d+)*(?: [KMG](?:B/s|bps))?")]
    private static partial System.Text.RegularExpressions.Regex SpeedsIn();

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

            // The box's unit decides when the letters don't, and the line beside it says what was read.
            rule.UploadBox.Text = "20 mb/s";
            Assert.Equal($"= ↓ {ByteFormatting.FormatRate(2_500_000, Bytes)}  ↑ {ByteFormatting.FormatRate(20_971_520, Bits)}", rule.SpeedOtherText.Text);
            rule.QuotaCheck.IsChecked = true;
            rule.ThrottleBox.Text = "1 mb/s";
            Assert.Equal($"= {ByteFormatting.FormatRate(1_048_576, Bits)}", rule.ThrottleOtherText.Text);
            Assert.Equal(Visibility.Visible, rule.ThrottleOtherText.Visibility);
            EditorChoices.Select(rule.QuotaActionCombo, QuotaAction.Block);
            Assert.Equal(Visibility.Collapsed, rule.ThrottleOtherText.Visibility);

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
    public void TheAskPrompt_ShowsTheSpeedInTheOtherUnit() => InKilobytes(() =>
    {
        using var vm = new MainViewModel { IsAdmin = true };
        vm.AskMode.ApplyMarketingFixture(MarketingFixtures.SampleAskPrompts);
        var ask = new AskPromptWindow(vm);
        try
        {
            Assert.Equal(Visibility.Collapsed, ask.SpeedOtherText.Visibility);
            ask.DownloadBox.Text = "20 mb/s";
            ask.UploadBox.Text = "8 Mbps";
            Assert.Equal($"= ↓ {ByteFormatting.FormatRate(20_971_520, Bits)}  ↑ {ByteFormatting.FormatRate(1_000_000, Bytes)}", ask.SpeedOtherText.Text);
            Assert.Equal(Visibility.Visible, ask.SpeedOtherText.Visibility);

            DisplayUnits.SetUnit(Bits);
            Assert.StartsWith($"= ↓ {ByteFormatting.FormatRate(2_500_000, Bytes)}", ask.SpeedOtherText.Text);
        }
        finally { ask.Close(); }
    });

    [Fact]
    public void DraftsAndAskAnswers_TakeASpeedWithItsUnit()
    {
        var rule = new RuleDraft
        {
            ProcessName = "steam", DownloadKbps = "20 Mbps", UploadKbps = "",
            HasQuota = true, QuotaAmount = "100", QuotaAction = QuotaAction.Throttle, ThrottleKbps = "1 Mbps"
        }.Build(null).Rule!;
        Assert.Equal((2_500_000, 0, 125_000), (rule.DownloadBytesPerSecond, rule.UploadBytesPerSecond, rule.Quota!.ThrottleBytesPerSecond));

        var alert = new AlertDraft { ProcessName = "steam", ThresholdKbps = "8 Mbps", CooldownMinutes = "5" }.Build(null).Alert!;
        Assert.Equal(1_000_000, alert.ThresholdBytesPerSecond);

        var answer = AskPromptText.LimitAnswer(Guid.NewGuid(), "20 Mbps", "", null, Bytes).Answer!;
        Assert.Equal(2_500_000, answer.DownloadBytesPerSecond);
    }

    /// <summary>Runs with the app's text and decimals in each of its languages.</summary>
    private static void InEveryLanguage(Action<string> body)
    {
        var language = LocalizationManager.CurrentCultureCode;
        var numbers = ByteFormatting.Numbers;
        try
        {
            foreach (var code in new[] { "en", "es", "zh-Hans", "ko" })
            {
                LocalizationManager.SetCulture(code, save: false);
                ByteFormatting.Numbers = CultureInfo.GetCultureInfo(code);
                body(code);
            }
        }
        finally
        {
            LocalizationManager.SetCulture(language, save: false);
            ByteFormatting.Numbers = numbers;
        }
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
