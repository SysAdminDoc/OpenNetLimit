using System.IO;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

public sealed class RuleDurationAndFiltersTests
{
    [Theory]
    [InlineData("15m", 900)]
    [InlineData("1h", 3600)]
    [InlineData("4h", 14400)]
    [InlineData("1h30m", 5400)]
    [InlineData("2d", 172800)]
    [InlineData("90s", 90)]
    [InlineData("  2H15M ", 8100)]
    public void RuleDuration_TryParse_AcceptsValidDurations(string text, int expectedSeconds)
    {
        Assert.True(RuleDuration.TryParse(text, out var duration));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), duration);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0m")]
    [InlineData("-15m")]
    [InlineData("15")]
    [InlineData("15w")]
    [InlineData("400d")]
    [InlineData("1h-30m")]
    public void RuleDuration_TryParse_RejectsInvalidOrOutOfRangeDurations(string? text)
    {
        Assert.False(RuleDuration.TryParse(text, out _));
    }

    [Fact]
    public void RuleDuration_ActiveUntil_ControlsBandwidthRuleExpiry()
    {
        var futureRule = new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 1024,
            ActiveUntil = RuleDuration.ActiveUntilFrom(TimeSpan.FromHours(1))
        };
        Assert.True(futureRule.IsActiveNow());

        var expiredRule = new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 1024,
            ActiveUntil = DateTime.UtcNow.AddMinutes(-1)
        };
        Assert.False(expiredRule.IsActiveNow());
    }

    [Fact]
    public void RuleDraft_RoundTripsTemporaryDurationAndConnectionFilters()
    {
        var now = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        var original = new BandwidthRule
        {
            ProcessName = "chrome",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 512 * 1024,
            ActiveUntil = now.AddMinutes(45),
            RemoteAddressFilter = "192.168.0.0/16",
            RemotePortFilter = 443,
            ProtocolFilter = "Tcp",
            DnsDomainFilter = "*.example.com",
            CountryFilter = ["US", "DE"]
        };

        var draft = RuleDraft.From(original);
        Assert.Equal(RuleDurationPreset.KeepExisting, draft.Duration);
        Assert.Equal("192.168.0.0/16", draft.RemoteAddressFilter);
        Assert.Equal("443", draft.RemotePortFilter);
        Assert.Equal("Tcp", draft.ProtocolFilter);
        Assert.Equal("*.example.com", draft.DnsDomainFilter);
        Assert.Equal("US, DE", draft.CountryFilter);

        // KeepExisting preserves exact ActiveUntil; all 5 connection filters round-trip.
        var kept = draft.Build(original, now);
        Assert.Null(kept.ErrorKey);
        Assert.Equal(original.ActiveUntil, kept.Rule!.ActiveUntil);
        Assert.Equal("192.168.0.0/16", kept.Rule.RemoteAddressFilter);
        Assert.Equal(443, kept.Rule.RemotePortFilter);
        Assert.Equal("Tcp", kept.Rule.ProtocolFilter);
        Assert.Equal("*.example.com", kept.Rule.DnsDomainFilter);
        Assert.Equal(["US", "DE"], kept.Rule.CountryFilter!);

        // Changing preset to 4h updates ActiveUntil; changing to Forever clears it.
        draft.Duration = RuleDurationPreset.Hours4;
        var extended = draft.Build(original, now);
        Assert.Equal(now.AddHours(4), extended.Rule!.ActiveUntil);

        draft.Duration = RuleDurationPreset.Forever;
        var permanent = draft.Build(original, now);
        Assert.Null(permanent.Rule!.ActiveUntil);
    }

    [Fact]
    public void RuleDraft_ValidatesBadConnectionFilterInputs()
    {
        var draft = new RuleDraft { ProcessName = "chrome", DownloadKbps = "100", RemoteAddressFilter = "not-an-ip" };
        var badIp = draft.Build(null);
        Assert.Equal("RuleEditor_BadAddress", badIp.ErrorKey);
        Assert.Equal(DraftField.RemoteAddress, badIp.Field);

        draft.RemoteAddressFilter = string.Empty;
        foreach (var (ports, key, wrong) in new[]
        {
            ("80, 70000", "RuleEditor_PortOutOfRange", "70000"), ("8100-8000", "RuleEditor_PortBackwards", "8100-8000"),
            ("80,,443", "RuleEditor_PortMissing", ""), ("80, http", "RuleEditor_BadPort", "http")
        })
        {
            draft.RemotePortFilter = ports;
            var badPort = draft.Build(null);
            Assert.Equal(key, badPort.ErrorKey);
            Assert.Equal(DraftField.RemotePort, badPort.Field);
            Assert.Equal(LocalizationManager.Format(key, wrong), badPort.ErrorText);
            Assert.Contains(wrong, badPort.ErrorText);
        }

        draft.RemotePortFilter = " 80,443, 8000-8100 ";
        var list = draft.Build(null).Rule!;
        Assert.Equal("80, 443, 8000-8100", list.RemotePortFilter!.Text);
        Assert.Equal("80, 443, 8000-8100", RuleDraft.From(list).RemotePortFilter);

        draft.RemotePortFilter = "443";
        draft.CountryFilter = "USA";
        var badCountry = draft.Build(null);
        Assert.Equal("RuleEditor_BadCountry", badCountry.ErrorKey);
        Assert.Equal(DraftField.Country, badCountry.Field);
    }

    [Fact]
    public void AskRules_CopiesActiveUntilFromAskAnswer()
    {
        var until = new DateTime(2026, 12, 21, 20, 0, 0, DateTimeKind.Utc);
        var prompt = new AskPrompt { ProcessName = "curl", ProcessPath = @"C:\Tools\curl.exe" };
        var (answer, error) = AskPromptText.LimitAnswer(prompt.Id, "256", "", until);
        Assert.Null(error);
        Assert.NotNull(answer);

        var rule = AskRules.RuleFor(prompt, answer);
        Assert.Equal(until, rule.ActiveUntil);
        Assert.Equal(DateTimeKind.Utc, rule.ActiveUntil!.Value.Kind);
    }

    [Fact]
    public void CliBuildAddRuleBody_ParsesDurationDomainAndCountryAndRejectsInvalidInputs()
    {
        var now = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        var err = new StringWriter();
        var body = Cli.BuildAddRuleBody(
            ["--process", "chrome", "--download", "512", "--duration", "1h30m", "--domain", "*.example.com", "--country", "us, de", "--port", "443"],
            err, now);

        Assert.NotNull(body);
        Assert.Equal(string.Empty, err.ToString());
        Assert.Equal(now.AddMinutes(90), body["activeUntil"]);
        Assert.Equal("*.example.com", body["dnsDomainFilter"]);
        Assert.Equal(new[] { "US", "DE" }, body["countryFilter"]);
        Assert.Equal(443, body["remotePortFilter"]);

        var badErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--download", "512", "--duration", "bad"], badErr, now));
        Assert.Contains("--duration", badErr.ToString());

        var badCountryErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--download", "512", "--country", "123"], badCountryErr, now));
        Assert.Contains("--country", badCountryErr.ToString());

        var badPortErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--download", "512", "--port", "0"], badPortErr, now));
        Assert.Contains("--port", badPortErr.ToString());

        // Trailing flags without values or followed by another --flag must fail instead of silently dropping the filter.
        var trailingDurErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--action", "Block", "--duration"], trailingDurErr, now));
        Assert.Contains("--duration", trailingDurErr.ToString());

        var trailingDomErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--action", "Block", "--domain"], trailingDomErr, now));
        Assert.Contains("--domain", trailingDomErr.ToString());

        var flagAsDomErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--action", "Block", "--domain", "--duration", "1h"], flagAsDomErr, now));
        Assert.Contains("--domain", flagAsDomErr.ToString());

        var trailingCountryErr = new StringWriter();
        Assert.Null(Cli.BuildAddRuleBody(["--process", "chrome", "--action", "Block", "--country"], trailingCountryErr, now));
        Assert.Contains("--country", trailingCountryErr.ToString());
    }

    [Fact]
    public void RuleEngine_HasRuleFor_IgnoresExpiredTemporaryRulesSoAskModeReprompts()
    {
        var engine = new RuleEngine();
        var activeRule = new BandwidthRule
        {
            ProcessName = "activeapp",
            Action = RuleAction.Allow,
            ActiveUntil = DateTime.UtcNow.AddMinutes(15)
        };
        var expiredRule = new BandwidthRule
        {
            ProcessName = "expiredapp",
            Action = RuleAction.Allow,
            ActiveUntil = DateTime.UtcNow.AddMinutes(-1)
        };
        engine.AddRule(activeRule);
        engine.AddRule(expiredRule);

        Assert.True(engine.HasRuleFor("activeapp", null));
        Assert.False(engine.HasRuleFor("expiredapp", null));

        // AskGate must hold and prompt again once the temporary rule expires.
        var askGate = new AskGate();
        askGate.SetEnabled(true);
        var verdict = askGate.Check(42, "expiredapp", @"C:\Apps\expiredapp.exe",
            OpenNetLimit.Engine.Monitoring.ProcessProtection.None, loopback: false,
            System.Net.IPAddress.Parse("93.184.216.34"), 443, "Tcp", null,
            () => engine.HasRuleFor("expiredapp", @"C:\Apps\expiredapp.exe"));
        Assert.Equal(AskGate.Verdict.HoldAndAsk, verdict);
    }

    [Fact]
    public void RuleEditorDialog_PreservesExoticProtocolFilterOnEdit() => WpfApp.Run(() =>
    {
        var original = new BandwidthRule
        {
            ProcessName = "pingtool",
            Action = RuleAction.Block,
            ProtocolFilter = "ICMP"
        };
        var dialog = new OpenNetLimit.UI.RuleEditorDialog(original, _ => Task.FromResult<string?>(null));
        Assert.True(dialog.ConnectionFiltersExpander.IsExpanded);
        var selected = Assert.IsType<System.Windows.Controls.ComboBoxItem>(dialog.ProtocolCombo.SelectedItem);
        Assert.Equal("ICMP", selected.Tag);
    });

    [Fact]
    public void AskPromptWindow_MovingToNextPrompt_ResetsDurationAndLimitInputs() => WpfApp.Run(() =>
    {
        using var vm = new MainViewModel();
        var status = new AskStatus
        {
            Enabled = true,
            Pending =
            [
                new AskPrompt { ProcessName = "first", Protocol = "Tcp", RemoteAddress = "93.184.216.34", RemotePort = 443, HeldPackets = 1, FirstAttemptAt = DateTime.UtcNow },
                new AskPrompt { ProcessName = "second", Protocol = "Udp", RemoteAddress = "1.1.1.1", RemotePort = 443, HeldPackets = 2, FirstAttemptAt = DateTime.UtcNow }
            ]
        };
        var json = System.Text.Json.JsonSerializer.Serialize(status, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        vm.AskMode.ApplyStatusReply(json);

        var window = new OpenNetLimit.UI.AskPromptWindow(vm);
        window.DownloadBox.Text = "256";
        window.UploadBox.Text = "128";
        window.DurationCombo.SelectedIndex = 2; // 1 hour

        window.NextButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Assert.Equal(string.Empty, window.DownloadBox.Text);
        Assert.Equal(string.Empty, window.UploadBox.Text);
        var selected = Assert.IsType<System.Windows.Controls.ComboBoxItem>(window.DurationCombo.SelectedItem);
        Assert.Equal(RuleDurationPreset.Forever, selected.Tag);
    });
}
