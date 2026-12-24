using System.Text.Json.Nodes;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// Set limit and Remove limit from the app list, against a fake service. These resolve text, so
/// they can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class AppLimitActionsTests
{
    private const string Ok = """{"ok":true}""";
    private readonly List<string> _sent = [];
    private string? _rules = "[]";

    /// <summary>Answers RULES with <see cref="_rules"/> and every change with <paramref name="answer"/>.</summary>
    private AppLimitActions Create(Func<string, string?>? answer = null) => new(command =>
    {
        _sent.Add(command);
        return Task.FromResult(command == "RULES" ? _rules : (answer ?? (_ => Ok))(command));
    });

    private IEnumerable<string> SentVerbs => _sent.Select(c => c.Split(' ', 2)[0]);

    private static string NoService => LocalizationManager.Text("Rules_NoService");

    private static string Refusal(string error) => LocalizationManager.Format("Rules_ServiceError", error);

    private static string Rule(Guid id, string target, string extra = "") =>
        $$"""{"id":"{{id}}",{{target}},"action":0{{extra}}}""";

    private static string LimitText(long down, long up, RuleDirection direction = RuleDirection.Both) =>
        RuleRow.LimitOf(new BandwidthRule { DownloadBytesPerSecond = down, UploadBytesPerSecond = up, Direction = direction });

    [Fact]
    public async Task Set_WithNoRuleYet_AddsOneAndSaysWhatItSet()
    {
        var outcome = await Create().SetAsync("steam", 1024 * 1024, 256 * 1024);

        Assert.Equal(["RULES", "ADD_RULE"], SentVerbs);
        var sent = JsonNode.Parse(_sent[1]["ADD_RULE ".Length..])!;
        Assert.Equal("steam", (string?)sent["processName"]);
        Assert.Equal(1024 * 1024, (long)sent["downloadBytesPerSecond"]!);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Set", "steam", LimitText(1024 * 1024, 256 * 1024)), outcome.Message);
    }

    [Fact]
    public async Task Set_OnARuleInForce_ChangesItAndSaysWhatItHoldsNow()
    {
        // The rule limited downloads only. Both rates typed in apply now, so it covers both ways.
        var id = Guid.NewGuid();
        _rules = $"[{Rule(id, "\"processName\":\"steam\"", ",\"direction\":1,\"downloadBytesPerSecond\":4096")}]";

        var outcome = await Create().SetAsync("steam", 2048 * 1024, 512 * 1024);

        Assert.Equal(["RULES", "UPDATE_RULE"], SentVerbs);
        var sent = JsonNode.Parse(_sent[1]["UPDATE_RULE ".Length..])!;
        Assert.Equal(id.ToString(), (string?)sent["id"]);
        Assert.Equal((int)RuleDirection.Both, (int)sent["direction"]!);
        Assert.Equal(512 * 1024, (long)sent["uploadBytesPerSecond"]!);
        Assert.False(outcome.IsError);
        Assert.Equal(
            LocalizationManager.Format("AppLimit_Changed", "steam", LimitText(2048 * 1024, 512 * 1024)),
            outcome.Message);
    }

    [Fact]
    public async Task Set_OnAService_NamesTheService()
    {
        var outcome = await Create().SetAsync("svchost", 1024 * 1024, 0, serviceName: "BITS");

        Assert.False(outcome.IsError);
        Assert.Equal(
            LocalizationManager.Format("AppLimit_Set", LocalizationManager.Format("Rules_ServiceTarget", "BITS"), LimitText(1024 * 1024, 0)),
            outcome.Message);
    }

    [Fact]
    public async Task Set_TheServiceTurnsItDown_ShowsWhy()
    {
        var outcome = await Create(_ => """{"error":"Rules can't limit svchost itself."}""").SetAsync("steam", 1024, 1024);

        Assert.True(outcome.IsError);
        Assert.Equal(Refusal("Rules can't limit svchost itself."), outcome.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"ok":false}""")]
    public async Task Set_AReplyThatIsntOk_SaysTheChangeDidntGoThrough(string? reply)
    {
        var outcome = await Create(_ => reply).SetAsync("steam", 1024, 1024);

        Assert.True(outcome.IsError);
        Assert.Equal(NoService, outcome.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Set_RulesThatCantBeRead_SendNoChange(string? rules)
    {
        _rules = rules;

        var outcome = await Create().SetAsync("steam", 1024, 1024);

        Assert.Equal(["RULES"], SentVerbs);
        Assert.True(outcome.IsError);
        Assert.Equal(NoService, outcome.Message);
    }

    [Fact]
    public async Task Set_RulesRefused_ShowsWhy()
    {
        _rules = """{"error":"busy"}""";

        var outcome = await Create().SetAsync("steam", 1024, 1024);

        Assert.Equal(["RULES"], SentVerbs);
        Assert.Equal(Refusal("busy"), outcome.Message);
        Assert.True(outcome.IsError);
    }

    [Fact]
    public async Task Set_ARuleListWithAnEmptyEntry_StillReadsTheRest()
    {
        var id = Guid.NewGuid();
        _rules = $"[null,{Rule(id, "\"processName\":\"steam\"", ",\"downloadBytesPerSecond\":4096")}]";

        var outcome = await Create().SetAsync("steam", 8192, 0);

        Assert.Equal(["RULES", "UPDATE_RULE"], SentVerbs);
        Assert.False(outcome.IsError);
    }

    [Fact]
    public async Task Remove_OneRule_SaysWhichCameOff()
    {
        var id = Guid.NewGuid();
        _rules = $"[{Rule(id, "\"processName\":\"steam\"")}]";

        var outcome = await Create().RemoveAsync("steam");

        Assert.Equal(["RULES", $"REMOVE_RULE {id}"], _sent);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Removed", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Remove_TheServicesInASvchost_NamesEachOnce()
    {
        _rules = $"[{Rule(Guid.NewGuid(), "\"serviceName\":\"BITS\"")},{Rule(Guid.NewGuid(), "\"serviceName\":\"DoSvc\"")},"
                 + $"{Rule(Guid.NewGuid(), "\"serviceName\":\"BITS\"", ",\"priority\":-1")}]";

        var outcome = await Create().RemoveAsync("svchost", ["BITS", "DoSvc"]);

        Assert.Equal(3, SentVerbs.Count(v => v == "REMOVE_RULE"));
        Assert.False(outcome.IsError);
        var bits = LocalizationManager.Format("Rules_ServiceTarget", "BITS");
        var doSvc = LocalizationManager.Format("Rules_ServiceTarget", "DoSvc");
        Assert.Equal(LocalizationManager.Format("AppLimit_RemovedMany", $"{bits}, {doSvc}"), outcome.Message);
    }

    [Fact]
    public async Task Remove_WhenNoRuleIsTheApps_SendsNothingAndSaysSo()
    {
        _rules = $"[{Rule(Guid.NewGuid(), "\"processName\":\"chrome\"")}]";

        var outcome = await Create().RemoveAsync("steam");

        Assert.Equal(["RULES"], _sent);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_NothingToRemove", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Remove_SomeRefused_NamesWhatCameOffAndWhatDidnt()
    {
        var steam = Guid.NewGuid();
        var bits = Guid.NewGuid();
        var doSvc = Guid.NewGuid();
        _rules = $"[{Rule(steam, "\"processName\":\"svchost\",\"processPath\":\"C:\\\\Tools\\\\svchost.exe\"")},"
                 + $"{Rule(bits, "\"serviceName\":\"BITS\"")},{Rule(doSvc, "\"serviceName\":\"DoSvc\"")}]";

        var outcome = await Create(command => command switch
        {
            _ when command.EndsWith(bits.ToString()) => """{"error":"first"}""",
            _ when command.EndsWith(doSvc.ToString()) => """{"error":"second"}""",
            _ => Ok
        }).RemoveAsync("svchost", ["BITS", "DoSvc"], @"C:\Tools\svchost.exe");

        Assert.Equal(3, SentVerbs.Count(v => v == "REMOVE_RULE"));
        Assert.True(outcome.IsError);
        var refusedNames = $"{LocalizationManager.Format("Rules_ServiceTarget", "BITS")}, {LocalizationManager.Format("Rules_ServiceTarget", "DoSvc")}";
        Assert.Equal(
            LocalizationManager.Format("AppLimit_RemovedSome", @"C:\Tools\svchost.exe", refusedNames, Refusal("first")),
            outcome.Message);
    }

    [Fact]
    public async Task Remove_AllRefused_ShowsJustTheReason()
    {
        _rules = $"[{Rule(Guid.NewGuid(), "\"processName\":\"steam\"")},{Rule(Guid.NewGuid(), "\"processName\":\"steam\"", ",\"priority\":1")}]";

        var outcome = await Create(_ => null).RemoveAsync("steam");

        Assert.Equal(2, SentVerbs.Count(v => v == "REMOVE_RULE"));
        Assert.True(outcome.IsError);
        Assert.Equal(NoService, outcome.Message);
    }

    [Fact]
    public async Task Remove_RulesThatCantBeRead_SendNoChange()
    {
        _rules = null;

        var outcome = await Create().RemoveAsync("steam");

        Assert.Equal(["RULES"], _sent);
        Assert.True(outcome.IsError);
        Assert.Equal(NoService, outcome.Message);
    }

    [Fact]
    public async Task FiveSelectedApps_EachGetThePresetLimit_SaidInOneLine()
    {
        var limits = Create();
        var preset = LimitMenu.Presets.Single(p => p.BytesPerSecond == 1024 * 1024);
        string[] names = ["steam", "chrome", "Discord", "Teams", "OneDrive"];

        var outcome = await AppLimitActions.ForEachAsync(
            names.Select(name => new AppChange(name, LeftAlone: null,
                () => limits.SetAsync(name, preset.BytesPerSecond, preset.BytesPerSecond))).ToList(),
            "AppLimit_Set", "AppLimit_SetSome", LimitText(preset.BytesPerSecond, preset.BytesPerSecond));

        var added = _sent.Where(c => c.StartsWith("ADD_RULE ")).Select(c => JsonNode.Parse(c["ADD_RULE ".Length..])!).ToList();
        Assert.Equal(names, added.Select(rule => (string?)rule["processName"]));
        Assert.All(added, rule => Assert.Equal(1024 * 1024, (long)rule["downloadBytesPerSecond"]!));
        Assert.All(added, rule => Assert.Equal(1024 * 1024, (long)rule["uploadBytesPerSecond"]!));
        Assert.False(outcome.IsError);
        Assert.Equal(
            LocalizationManager.Format("AppLimit_Set", string.Join(", ", names), LimitText(1024 * 1024, 1024 * 1024)),
            outcome.Message);
    }

    [Fact]
    public async Task SelectedApps_OneTheChangeCantReach_IsLeftAloneAndNamedWithWhy()
    {
        var limits = Create();
        var hint = LocalizationManager.Text("Inline_ServiceHost");

        var outcome = await AppLimitActions.ForEachAsync(
        [
            new AppChange("steam", null, () => limits.BlockAsync("steam", null)),
            new AppChange("svchost", hint, () => limits.BlockAsync("svchost", null)),
            new AppChange("chrome", null, () => limits.BlockAsync("chrome", null))
        ], "AppLimit_BlockedMany", "AppLimit_BlockedSome");

        Assert.Equal(2, SentVerbs.Count(v => v == "ADD_RULE"));
        Assert.DoesNotContain(_sent, c => c.Contains("svchost"));
        Assert.True(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_BlockedSome", "steam, chrome", "svchost", hint), outcome.Message);
    }

    [Fact]
    public async Task SelectedApps_AllBlocked_SayItOnce()
    {
        var limits = Create();

        var outcome = await AppLimitActions.ForEachAsync(
        [
            new AppChange("steam", null, () => limits.BlockAsync("steam", null)),
            new AppChange("chrome", null, () => limits.BlockAsync("chrome", null))
        ], "AppLimit_BlockedMany", "AppLimit_BlockedSome");

        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_BlockedMany", "steam, chrome"), outcome.Message);
    }

    [Fact]
    public async Task OneSelectedApp_SaysWhatItsOwnChangeSaid()
    {
        var limits = Create();

        var outcome = await AppLimitActions.ForEachAsync(
            [new AppChange("steam", null, () => limits.BlockAsync("steam", null))], "AppLimit_BlockedMany", "AppLimit_BlockedSome");

        Assert.Equal(["RULES", "ADD_RULE"], SentVerbs);
        Assert.Equal(LocalizationManager.Format("AppLimit_Blocked", "steam"), outcome.Message);
    }

    private const string NotSaved = """
        {"ok":true,"notSaved":{"kind":"change","file":"C:\\ProgramData\\OpenNetLimit\\rules.json","reason":"The disk is full.","message":"m"}}
        """;

    private static string NotSavedText =>
        LocalizationManager.Format("Problem_NotSaved", @"C:\ProgramData\OpenNetLimit\rules.json", "The disk is full.");

    /// <summary>The change is made, so the row keeps what was typed. What's said is that it won't last.</summary>
    [Theory]
    [InlineData("set")]
    [InlineData("clear")]
    [InlineData("block")]
    [InlineData("unblock")]
    [InlineData("priority")]
    [InlineData("remove")]
    public async Task AChangeThatCouldntBeSaved_IsDoneAndSaysItWontLast(string change)
    {
        var action = change == "unblock" ? 1 : 0;
        _rules = change is "set" or "block"
            ? "[]"
            : $$"""[{"id":"{{Guid.NewGuid()}}","processName":"steam","action":{{action}},"downloadBytesPerSecond":4096}]""";
        Task<LimitOutcome> Change(AppLimitActions limits) => change switch
        {
            "set" => limits.SetAsync("steam", 1024, 1024),
            "clear" => limits.ClearLimitAsync("steam", null),
            "block" => limits.BlockAsync("steam", null),
            "unblock" => limits.UnblockAsync("steam", null, askMode: false),
            "priority" => limits.SetPriorityAsync("steam", null, TrafficPriority.Low),
            _ => limits.RemoveAsync("steam")
        };

        var unsaved = await Change(Create(_ => NotSaved));
        var saved = await Change(Create());

        Assert.False(unsaved.IsError);
        var notice = Notice.ForChange(unsaved.Message, unsaved.LastWrite, unsaved.IsError);
        Assert.Equal(NotSavedText, notice.Text);
        Assert.True(notice.IsError);
        Assert.Equal(new Notice(saved.Message), Notice.ForChange(saved.Message, saved.LastWrite, saved.IsError));
    }

    // Each save writes every rule, so how the last one went is what counts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectedApps_GoByTheLastSave(bool lastOneSaved)
    {
        var changes = 0;
        var limits = Create(_ => ++changes == 2 == lastOneSaved ? Ok : NotSaved);

        var outcome = await AppLimitActions.ForEachAsync(
        [
            new AppChange("steam", null, () => limits.SetAsync("steam", 1024, 1024)),
            new AppChange("chrome", null, () => limits.SetAsync("chrome", 1024, 1024)),
            new AppChange("svchost", "It's part of Windows.", () => throw new InvalidOperationException())
        ], "AppLimit_Set", "AppLimit_SetSome", LimitText(1024, 1024));
        var notice = Notice.ForChange(outcome.Message, outcome.LastWrite, outcome.IsError);

        Assert.Equal(2, changes);
        Assert.Equal(!lastOneSaved, notice.NotSaved);
        Assert.Equal(lastOneSaved ? outcome.Message : $"{outcome.Message} {NotSavedText}", notice.Text);
    }

    [Fact]
    public async Task SelectedApps_AllRefused_ShowJustTheReason()
    {
        var limits = Create(_ => null);

        var outcome = await AppLimitActions.ForEachAsync(
        [
            new AppChange("steam", null, () => limits.SetAsync("steam", 1024, 1024)),
            new AppChange("chrome", null, () => limits.SetAsync("chrome", 1024, 1024))
        ], "AppLimit_Set", "AppLimit_SetSome", LimitText(1024, 1024));

        Assert.True(outcome.IsError);
        Assert.Equal(NoService, outcome.Message);
    }
}
