using System.Collections.ObjectModel;
using System.Text.Json;
using OpenNetLimit.Core;
using OpenNetLimit.Core.IPC;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI;
using OpenNetLimit.UI.Services;
using OpenNetLimit.UI.ViewModels;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The controls in each row of the app list (Block, the limit boxes, priority, the open
/// connections) and the Ask mode prompt's wording, against a fake service. These resolve text,
/// so they can't run while another test switches the language.
/// </summary>
[Collection(CultureSwitchingCollection.Name)]
public sealed class InlineAppControlsTests
{
    private const string Ok = """{"ok":true}""";
    private const string SteamPath = @"C:\Games\Steam\steam.exe";
    private static readonly JsonSerializerOptions WriteJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new EnumNameOrNumberConverter() }
    };

    private readonly List<string> _sent = [];

    /// <summary>The rules as the service lists them: in the order it tries them.</summary>
    private List<BandwidthRule> _rules = [];

    private AppLimitActions Create(DiagnosticInfo? status = null) => new(command =>
    {
        _sent.Add(command);
        return Task.FromResult<string?>(command == "RULES" ? JsonSerializer.Serialize(_rules, WriteJson) : Ok);
    }, () => status);

    private IEnumerable<string> Verbs => _sent.Select(c => c.Split(' ', 2)[0]);

    private BandwidthRule Sent(int index, string verb)
    {
        Assert.StartsWith(verb + " ", _sent[index]);
        return JsonSerializer.Deserialize<BandwidthRule>(_sent[index][(verb.Length + 1)..], ReadJson)!;
    }

    private static BandwidthRule Own(RuleAction action, int priority = 0,
        TrafficPriority trafficPriority = TrafficPriority.Normal) => new()
    {
        ProcessName = "steam",
        Action = action,
        Priority = priority,
        TrafficPriority = trafficPriority,
        DownloadBytesPerSecond = action == RuleAction.Limit ? 100 * 1024 : 0
    };

    /// <summary>A rule on every program in the folder steam runs from.</summary>
    private static BandwidthRule Folder(RuleAction action, int priority = 0) => new()
    {
        ProcessPath = @"C:\Games\*",
        Action = action,
        Priority = priority,
        DownloadBytesPerSecond = action == RuleAction.Limit ? 50_000 : 0
    };

    [Fact]
    public async Task Block_GoesAheadOfEveryRuleThatReachesTheApp()
    {
        _rules = [Folder(RuleAction.Allow, 5), Own(RuleAction.Limit, 2)];

        var outcome = await Create().BlockAsync("steam", SteamPath);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var block = Sent(1, "ADD_RULE");
        Assert.Equal(RuleAction.Block, block.Action);
        Assert.Equal("steam", block.ProcessName);
        Assert.Equal(6, block.Priority);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Blocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Block_WhenAlreadyBlocked_SendsNothing()
    {
        _rules = [Own(RuleAction.Block)];

        var outcome = await Create().BlockAsync("steam", SteamPath);

        Assert.Equal(["RULES"], Verbs);
        Assert.Equal(LocalizationManager.Format("AppLimit_AlreadyBlocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Unblock_TakesItsBlockAway_SoItsLimitIsInForceAgain()
    {
        var block = Own(RuleAction.Block, 1);
        _rules = [block, Own(RuleAction.Limit)];

        var outcome = await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES", "REMOVE_RULE"], Verbs);
        Assert.Equal($"REMOVE_RULE {block.Id}", _sent[1]);
        Assert.Equal(LocalizationManager.Format("AppLimit_Unblocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Unblock_InAskMode_KeepsTheRuleAsAnAllow_SoTheAppIsntAskedAboutAgain()
    {
        var block = Own(RuleAction.Block);
        _rules = [block];

        await Create().UnblockAsync("steam", SteamPath, askMode: true);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var allow = Sent(1, "UPDATE_RULE");
        Assert.Equal(block.Id, allow.Id);
        Assert.Equal(RuleAction.Allow, allow.Action);
    }

    [Fact]
    public async Task Unblock_UnderAWiderBlock_PutsItsLimitAheadOfIt()
    {
        var limit = Own(RuleAction.Limit);
        _rules = [Folder(RuleAction.Block, 3), limit];

        await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var raised = Sent(1, "UPDATE_RULE");
        Assert.Equal(limit.Id, raised.Id);
        Assert.Equal(RuleAction.Limit, raised.Action);
        Assert.Equal(4, raised.Priority);
    }

    [Fact]
    public async Task Unblock_UnderAWiderBlock_WithNoRuleOfItsOwn_AddsAnAllowAheadOfIt()
    {
        _rules = [Folder(RuleAction.Block, 3)];

        await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var allow = Sent(1, "ADD_RULE");
        Assert.Equal(RuleAction.Allow, allow.Action);
        Assert.Equal("steam", allow.ProcessName);
        Assert.Equal(4, allow.Priority);
    }

    [Fact]
    public async Task Unblock_WhenNotBlocked_SendsNothing()
    {
        _rules = [Own(RuleAction.Limit)];

        var outcome = await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES"], Verbs);
        Assert.Equal(LocalizationManager.Format("AppLimit_NotBlocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task SetPriority_OnItsOwnRule_ChangesThatRule()
    {
        var limit = Own(RuleAction.Limit);
        _rules = [limit];

        var outcome = await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var changed = Sent(1, "UPDATE_RULE");
        Assert.Equal(limit.Id, changed.Id);
        Assert.Equal(TrafficPriority.High, changed.TrafficPriority);
        Assert.Equal(100 * 1024, changed.DownloadBytesPerSecond);
        Assert.Equal(LocalizationManager.Format("AppLimit_Priority", "steam", LocalizationManager.Text("Priority_High")),
            outcome.Message);
    }

    [Fact]
    public async Task SetPriority_WithNoRule_AddsAnAllowRuleThatCarriesIt()
    {
        await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.Low);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var allow = Sent(1, "ADD_RULE");
        Assert.Equal(RuleAction.Allow, allow.Action);
        Assert.Equal(TrafficPriority.Low, allow.TrafficPriority);
        Assert.Equal("steam", allow.ProcessName);
    }

    [Fact]
    public async Task SetPriority_UnderAWiderLimit_CopiesThatLimitIntoARuleOfItsOwn()
    {
        // The other programs in the folder keep the priority they had.
        var folder = Folder(RuleAction.Limit, 2);
        _rules = [folder];

        await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var own = Sent(1, "ADD_RULE");
        Assert.NotEqual(folder.Id, own.Id);
        Assert.Equal("steam", own.ProcessName);
        Assert.Equal(RuleAction.Limit, own.Action);
        Assert.Equal(50_000, own.DownloadBytesPerSecond);
        Assert.Equal(TrafficPriority.High, own.TrafficPriority);
        Assert.Equal(3, own.Priority);
    }

    [Fact]
    public async Task SetPriority_WhileBlocked_SaysToUnblockFirst()
    {
        _rules = [Own(RuleAction.Block)];

        var outcome = await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal(["RULES"], Verbs);
        Assert.True(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_PriorityWhileBlocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task SetPriority_ToWhatItHas_SendsNothing()
    {
        _rules = [Own(RuleAction.Limit, trafficPriority: TrafficPriority.High)];

        var outcome = await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal(["RULES"], Verbs);
        Assert.False(outcome.IsError);
    }

    [Fact]
    public async Task SetPriority_UnderAWiderLimit_KeepsItsHoursDatesAndDataCap()
    {
        var folder = Folder(RuleAction.Limit, 2);
        folder.Schedule = new RuleSchedule { ActiveDays = Enum.GetValues<DayOfWeek>() };
        folder.ActiveUntil = DateTime.UtcNow.AddDays(30);
        folder.Quota = new QuotaConfig { LimitBytes = 5L << 30, OnExceeded = QuotaAction.Block };
        _rules = [folder];

        await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        var own = Sent(1, "ADD_RULE");
        Assert.Equal(7, own.Schedule?.ActiveDays?.Length);
        Assert.Equal(folder.ActiveUntil, own.ActiveUntil);
        Assert.Equal(5L << 30, own.Quota?.LimitBytes);
        Assert.Equal(QuotaAction.Block, own.Quota?.OnExceeded);
    }

    [Fact]
    public async Task SetPriority_UnderALimitForSomeNetworksOrAProfile_StaysOnThose()
    {
        // The copy left these out, so a limit for metered connections held the app back at home too.
        var folder = Folder(RuleAction.Limit, 2);
        folder.ProfileName = "Travel";
        _rules = [folder];
        var status = new DiagnosticInfo { ActiveProfile = "Travel" };

        await Create(status).SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal("Travel", Sent(1, "ADD_RULE").ProfileName);

        _sent.Clear();
        folder.ProfileName = null;
        folder.MeteredOnly = true;
        folder.NetworkNames = ["Phone"];
        status = new DiagnosticInfo { Network = new NetworkState { Metered = true, NetworkNames = ["Phone"] } };

        await Create(status).SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        var own = Sent(1, "ADD_RULE");
        Assert.True(own.MeteredOnly);
        Assert.Equal(["Phone"], own.NetworkNames!);
    }

    [Fact]
    public async Task LeaveOutOfThePcLimit_KeepsTheAppsLimitAndPriority()
    {
        var folder = Folder(RuleAction.Limit, 2);
        folder.TrafficPriority = TrafficPriority.High;
        _rules = [folder];

        await Create().SetSkipPcLimitAsync("steam", SteamPath, skip: true);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var own = Sent(1, "ADD_RULE");
        Assert.True(own.SkipPcLimit);
        Assert.Equal(TrafficPriority.High, own.TrafficPriority);
        Assert.Equal(50_000, own.DownloadBytesPerSecond);

        // Taking its limit off leaves it out of the whole PC's still, and picking it again puts it back.
        _sent.Clear();
        _rules = [own];
        await Create().ClearLimitAsync("steam", SteamPath);
        var allow = Sent(1, "UPDATE_RULE");
        Assert.Equal(RuleAction.Allow, allow.Action);
        Assert.True(allow.SkipPcLimit);

        _sent.Clear();
        _rules = [allow];
        var outcome = await Create().SetSkipPcLimitAsync("steam", SteamPath, skip: false);
        Assert.False(Sent(1, "UPDATE_RULE").SkipPcLimit);
        Assert.Equal(LocalizationManager.Format("AppLimit_PutBack", "steam"), outcome.Message);
    }

    [Fact]
    public async Task ARuleOfItsOwn_KeepsGivingEachProcessTheWholeLimit()
    {
        var folder = Folder(RuleAction.Limit, 2);
        folder.LimitEachProcess = true;
        _rules = [folder];

        await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High);
        Assert.True(Sent(1, "ADD_RULE").LimitEachProcess);

        _sent.Clear();
        await Create().SetAsync("steam", 65_536, null, processPath: SteamPath);
        Assert.True(Sent(1, "ADD_RULE").LimitEachProcess);
    }

    [Fact]
    public async Task ARuleOfItsOwn_KeepsTheProgramsItStarts_ButNotForWindowsDesktop()
    {
        var wide = Folder(RuleAction.Limit, 2);
        wide.ProcessPath = @"C:\*";
        wide.IncludeChildren = true;
        _rules = [wide];

        async Task<bool> Included(Func<AppLimitActions, Task> act)
        {
            _sent.Clear();
            await act(Create());
            return Sent(1, "ADD_RULE").IncludeChildren;
        }
        Assert.True(await Included(a => a.SetPriorityAsync("steam", SteamPath, TrafficPriority.High)));
        Assert.True(await Included(a => a.SetAsync("steam", 65_536, null, processPath: SteamPath)));
        Assert.True(await Included(a => a.ClearLimitAsync("steam", SteamPath)));
        // The service turns such a rule on explorer away.
        Assert.False(await Included(a => a.SetAsync("explorer", 65_536, null, processPath: @"C:\Windows\explorer.exe")));

        // One that ran out isn't used again, or they'd be limited too without being asked for.
        var ranOut = Own(RuleAction.Limit);
        ranOut.ActiveUntil = DateTime.UtcNow.AddHours(-1);
        ranOut.IncludeChildren = true;
        _rules = [ranOut];
        Assert.False(await Included(a => a.SetAsync("steam", 65_536, 0, processPath: SteamPath)));
    }

    [Fact]
    public async Task Unblock_InAskMode_WithARuleForAnotherProfileOnly_StillAddsAnAllow()
    {
        // That rule doesn't answer Ask mode in this profile, so the app stayed held.
        var elsewhere = Own(RuleAction.Allow);
        elsewhere.ProfileName = "Travel";
        _rules = [elsewhere];

        await Create(new DiagnosticInfo { ActiveProfile = ProfilesState.DefaultProfileName })
            .UnblockAsync("steam", SteamPath, askMode: true);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        Assert.Equal(RuleAction.Allow, Sent(1, "ADD_RULE").Action);
    }

    [Fact]
    public async Task SetLimit_OneWayOnly_LeavesTheOtherAsTheRuleHasIt()
    {
        // The row can show the speed a used-up data cap slowed the app to. Sent along with the box
        // typed in, that stayed on as its upload limit after the cap reset.
        var limit = Own(RuleAction.Limit);
        limit.UploadBytesPerSecond = 900 * 1024;
        _rules = [limit];

        await Create().SetAsync("steam", 200 * 1024, null, processPath: SteamPath);

        var sent = Sent(1, "UPDATE_RULE");
        Assert.Equal(200 * 1024, sent.DownloadBytesPerSecond);
        Assert.Equal(900 * 1024, sent.UploadBytesPerSecond);
    }

    [Fact]
    public async Task SetLimit_OneWayOnly_UnderAWiderLimit_KeepsTheRateTheRowShowed()
    {
        var folder = Folder(RuleAction.Limit);
        folder.UploadBytesPerSecond = 70_000;
        _rules = [folder];

        await Create().SetAsync("steam", null, 10_000, processPath: SteamPath);

        var own = Sent(1, "ADD_RULE");
        Assert.Equal(50_000, own.DownloadBytesPerSecond);
        Assert.Equal(10_000, own.UploadBytesPerSecond);
    }

    [Fact]
    public async Task SetLimit_AfterATemporaryOneRanOut_UsesThatRuleAgain()
    {
        var ranOut = Own(RuleAction.Limit);
        ranOut.ActiveUntil = DateTime.UtcNow.AddHours(-1);
        _rules = [ranOut];

        var outcome = await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var sent = Sent(1, "UPDATE_RULE");
        Assert.Equal(ranOut.Id, sent.Id);
        Assert.Null(sent.ActiveUntil);
        Assert.Equal(200 * 1024, sent.DownloadBytesPerSecond);
        Assert.False(outcome.IsError);
    }

    [Fact]
    public async Task SetLimit_AfterATemporaryOneForEachProcessRanOut_SetsOneForAllOfThem()
    {
        var ranOut = Own(RuleAction.Limit);
        ranOut.ActiveUntil = DateTime.UtcNow.AddHours(-1);
        ranOut.LimitEachProcess = true;
        _rules = [ranOut];

        await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        Assert.False(Sent(1, "ADD_RULE").LimitEachProcess);
    }

    [Fact]
    public async Task SetLimit_AfterATemporaryOneRanOut_NeverMovesAheadOfABlock()
    {
        var ranOut = Own(RuleAction.Limit, 5);
        ranOut.ActiveUntil = DateTime.UtcNow.AddHours(-1);
        _rules = [ranOut, Own(RuleAction.Block, 1)];

        await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        Assert.Equal(1, Sent(1, "ADD_RULE").Priority);
    }

    [Fact]
    public async Task ReadLimits_GivesTheOneInForce_AndTheErrorWhenTheServiceDoesntAnswer()
    {
        _rules = [Own(RuleAction.Limit)];

        var (limits, error) = await Create().ReadLimitsAsync("steam", SteamPath);

        Assert.Null(error);
        Assert.Equal(100 * 1024, limits!(null)!.DownloadBytesPerSecond);
        // The app's limit holds its services too, until one has a rule of its own.
        Assert.Equal(100 * 1024, limits("BITS")!.DownloadBytesPerSecond);

        _rules = [LimitMenu.NewLimit("steam", "BITS", 100 * 1024, 0)];
        (limits, _) = await Create().ReadLimitsAsync("steam", SteamPath);
        Assert.NotNull(limits!("BITS"));
        Assert.Null(limits(null));

        // A dialog opened at 0 would take the limit it couldn't read off.
        (limits, error) = await new AppLimitActions(_ => Task.FromResult<string?>(null)).ReadLimitsAsync("steam", SteamPath);
        Assert.Null(limits);
        Assert.True(error!.IsError);
    }

    [Fact]
    public async Task ReadLimits_GivesAWiderRulesLimit_WhenThatsTheOneInForce()
    {
        _rules = [Folder(RuleAction.Limit)];
        var (limits, _) = await Create().ReadLimitsAsync("steam", SteamPath);
        Assert.Equal(50_000, limits!(null)!.DownloadBytesPerSecond);

        // The one tried first, as on the app's row.
        _rules = [Folder(RuleAction.Limit, 5), Own(RuleAction.Limit)];
        (limits, _) = await Create().ReadLimitsAsync("steam", SteamPath);
        Assert.Equal(50_000, limits!(null)!.DownloadBytesPerSecond);

        // Behind a block, its own limit is still what the dialog changes.
        _rules = [Folder(RuleAction.Block, 5), Own(RuleAction.Limit)];
        (limits, _) = await Create().ReadLimitsAsync("steam", SteamPath);
        Assert.Equal(100 * 1024, limits!(null)!.DownloadBytesPerSecond);
    }

    [Fact]
    public async Task SetPriority_InAskModeWithNoRule_SaysToAnswerThePromptFirst()
    {
        // An Allow rule would answer the Ask prompt for the user without them seeing it.
        var outcome = await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High, askMode: true);

        Assert.Equal(["RULES"], Verbs);
        Assert.True(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_PriorityAskFirst", "steam"), outcome.Message);
    }

    [Fact]
    public async Task SetPriority_InAskMode_WithARuleOnSomeOfItsTraffic_AddsTheAllow()
    {
        // A rule on one port already keeps the service from asking about the app.
        var onePort = Own(RuleAction.Limit);
        onePort.RemotePortFilter = 443;
        _rules = [onePort];

        var outcome = await Create().SetPriorityAsync("steam", SteamPath, TrafficPriority.High, askMode: true);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        Assert.False(outcome.IsError);
    }

    [Fact]
    public async Task SetLimit_LeavesALimitOnOnePortAlone_AndAddsOneForAllTraffic()
    {
        var onePort = Own(RuleAction.Limit);
        onePort.RemotePortFilter = 443;
        _rules = [onePort];

        await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var added = Sent(1, "ADD_RULE");
        Assert.NotEqual(onePort.Id, added.Id);
        Assert.Null(added.RemotePortFilter);
        Assert.Equal(200 * 1024, added.DownloadBytesPerSecond);
    }

    [Fact]
    public async Task Unblock_LeavesABlockOnOnePortAlone()
    {
        var onePort = Own(RuleAction.Block, 2);
        onePort.RemotePortFilter = 25;
        var whole = Own(RuleAction.Block, 1);
        _rules = [onePort, whole];

        await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES", "REMOVE_RULE"], Verbs);
        Assert.Equal($"REMOVE_RULE {whole.Id}", _sent[1]);
    }

    [Fact]
    public async Task Unblock_WhenItsDataCapCutItOff_SaysSo()
    {
        var capped = Own(RuleAction.Limit);
        capped.Quota = new QuotaConfig { LimitBytes = 1L << 30, OnExceeded = QuotaAction.Block };
        _rules = [capped];

        var outcome = await Create().UnblockAsync("steam", SteamPath, askMode: false);

        Assert.Equal(["RULES"], Verbs);
        Assert.True(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_QuotaBlocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task ClearLimit_WithAPriority_KeepsTheRuleAsAnAllow()
    {
        var limit = Own(RuleAction.Limit, trafficPriority: TrafficPriority.High);
        _rules = [limit];

        var outcome = await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var kept = Sent(1, "UPDATE_RULE");
        Assert.Equal(limit.Id, kept.Id);
        Assert.Equal(RuleAction.Allow, kept.Action);
        Assert.Equal(TrafficPriority.High, kept.TrafficPriority);
        Assert.Equal(LocalizationManager.Format("AppLimit_Removed", "steam"), outcome.Message);
    }

    [Fact]
    public async Task ClearLimit_WithoutAPriority_RemovesTheRule()
    {
        var limit = Own(RuleAction.Limit);
        _rules = [limit];

        await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "REMOVE_RULE"], Verbs);
        Assert.Equal($"REMOVE_RULE {limit.Id}", _sent[1]);
    }

    /// <summary>
    /// Answers the UPDATE_RULE on <paramref name="deleted"/> the way the service does once that rule
    /// was deleted somewhere else (onl, the REST API) after the app read the rules: "rule not
    /// found", with the rule gone from the next list.
    /// </summary>
    private AppLimitActions DeletedElsewhere(BandwidthRule deleted) => new(command =>
    {
        _sent.Add(command);
        if (command == "RULES")
            return Task.FromResult<string?>(JsonSerializer.Serialize(_rules, WriteJson));
        if (command.StartsWith("UPDATE_RULE ", StringComparison.Ordinal) && _rules.RemoveAll(r => r.Id == deleted.Id) > 0)
            return Task.FromResult<string?>("""{"error":"rule not found"}""");
        return Task.FromResult<string?>(Ok);
    });

    [Fact]
    public async Task SetLimit_OnARuleDeletedElsewhere_AddsItAgain()
    {
        var limit = Own(RuleAction.Limit);
        _rules = [limit];

        var outcome = await DeletedElsewhere(limit).SetAsync("steam", 200 * 1024, 0, serviceName: null, SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE", "RULES", "ADD_RULE"], Verbs);
        var added = Sent(3, "ADD_RULE");
        Assert.Equal(RuleAction.Limit, added.Action);
        Assert.Equal(200 * 1024, added.DownloadBytesPerSecond);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Set", RuleRow.TargetOf(added), RuleRow.LimitOf(added)), outcome.Message);
    }

    [Fact]
    public async Task ClearLimit_OnARuleDeletedElsewhere_SaysSo()
    {
        // The rule holding the limit is gone, so the limit is too. Nothing's left to change.
        var limit = Own(RuleAction.Limit, trafficPriority: TrafficPriority.High);
        _rules = [limit];

        var outcome = await DeletedElsewhere(limit).ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE", "RULES"], Verbs);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("Rules_Gone", "steam"), outcome.Message);
    }

    [Fact]
    public async Task ClearLimit_OnARuleDeletedElsewhere_StillLiftsAWiderLimit()
    {
        var limit = Own(RuleAction.Limit, priority: 5);
        _rules = [limit, Folder(RuleAction.Limit, 1)];

        var outcome = await DeletedElsewhere(limit).ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE", "RULES", "ADD_RULE"], Verbs);
        Assert.Equal(RuleAction.Allow, Sent(3, "ADD_RULE").Action);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Removed", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Unblock_OnARuleDeletedElsewhere_GoesByTheRulesLeft()
    {
        // In Ask mode an app no rule names is asked about again, so unblocking it still takes an Allow rule.
        var block = Own(RuleAction.Block);
        _rules = [block];

        var outcome = await DeletedElsewhere(block).UnblockAsync("steam", SteamPath, askMode: true);

        Assert.Equal(["RULES", "UPDATE_RULE", "RULES", "ADD_RULE"], Verbs);
        Assert.Equal(RuleAction.Allow, Sent(3, "ADD_RULE").Action);
        Assert.False(outcome.IsError);
        Assert.Equal(LocalizationManager.Format("AppLimit_Unblocked", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Priority_OnARuleDeletedElsewhere_GoesOnARuleOfItsOwn()
    {
        var allow = Own(RuleAction.Allow);
        _rules = [allow];

        var outcome = await DeletedElsewhere(allow).SetPriorityAsync("steam", SteamPath, TrafficPriority.High);

        Assert.Equal(["RULES", "UPDATE_RULE", "RULES", "ADD_RULE"], Verbs);
        var added = Sent(3, "ADD_RULE");
        Assert.Equal(RuleAction.Allow, added.Action);
        Assert.Equal(TrafficPriority.High, added.TrafficPriority);
        Assert.False(outcome.IsError);
        Assert.Equal(
            LocalizationManager.Format("AppLimit_Priority", "steam", AppLimitActions.PriorityName(TrafficPriority.High)),
            outcome.Message);
    }

    [Fact]
    public async Task ClearLimit_FromAWiderRule_AddsAnAllowAheadOfIt()
    {
        _rules = [Folder(RuleAction.Limit, 1)];

        await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "ADD_RULE"], Verbs);
        var allow = Sent(1, "ADD_RULE");
        Assert.Equal(RuleAction.Allow, allow.Action);
        Assert.Equal(2, allow.Priority);
    }

    [Fact]
    public async Task ClearLimit_FromAWiderRuleForEachProcess_KeepsAShareForEach()
    {
        var folder = Folder(RuleAction.Limit, 1);
        folder.LimitEachProcess = true;
        _rules = [folder];

        await Create().ClearLimitAsync("steam", SteamPath);

        Assert.True(Sent(1, "ADD_RULE").LimitEachProcess);
    }

    [Fact]
    public async Task ClearLimit_AheadOfAWiderLimit_KeepsTheRuleAsAnAllow()
    {
        // Removing it would hand the app to the folder's limit.
        var limit = Own(RuleAction.Limit, 3);
        _rules = [limit, Folder(RuleAction.Limit, 1)];

        await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var kept = Sent(1, "UPDATE_RULE");
        Assert.Equal(limit.Id, kept.Id);
        Assert.Equal(RuleAction.Allow, kept.Action);
        Assert.Equal(3, kept.Priority);
    }

    [Fact]
    public async Task ClearLimit_BehindAWiderLimit_MovesTheRuleAheadAsAnAllow()
    {
        var limit = Own(RuleAction.Limit, 1);
        _rules = [Folder(RuleAction.Limit, 4), limit];

        await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var kept = Sent(1, "UPDATE_RULE");
        Assert.Equal(limit.Id, kept.Id);
        Assert.Equal(RuleAction.Allow, kept.Action);
        Assert.Equal(5, kept.Priority);
    }

    [Fact]
    public async Task ClearLimit_WithNoLimit_SendsNothing()
    {
        var outcome = await Create().ClearLimitAsync("steam", SteamPath);

        Assert.Equal(["RULES"], Verbs);
        Assert.Equal(LocalizationManager.Format("AppLimit_NothingToRemove", "steam"), outcome.Message);
    }

    [Fact]
    public async Task Set_OnAnAllowRuleOfItsOwn_TurnsItIntoTheLimit_KeepingThePriority()
    {
        var allow = Own(RuleAction.Allow, trafficPriority: TrafficPriority.High);
        _rules = [allow];

        var outcome = await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        Assert.Equal(["RULES", "UPDATE_RULE"], Verbs);
        var limit = Sent(1, "UPDATE_RULE");
        Assert.Equal(allow.Id, limit.Id);
        Assert.Equal(RuleAction.Limit, limit.Action);
        Assert.Equal(200 * 1024, limit.DownloadBytesPerSecond);
        Assert.Equal(TrafficPriority.High, limit.TrafficPriority);
        Assert.StartsWith(LocalizationManager.Format("AppLimit_Set", "steam", string.Empty), outcome.Message);
    }

    [Fact]
    public async Task Set_UnderAWiderLimit_GoesAheadOfIt_WithItsPriority()
    {
        var folder = Folder(RuleAction.Limit, 2);
        folder.TrafficPriority = TrafficPriority.Low;
        _rules = [folder];

        await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        var limit = Sent(1, "ADD_RULE");
        Assert.Equal(3, limit.Priority);
        Assert.Equal(TrafficPriority.Low, limit.TrafficPriority);
    }

    [Fact]
    public async Task Set_OnABlockedApp_StaysBehindTheBlock()
    {
        // Going ahead of it would let the app out.
        _rules = [Own(RuleAction.Block, 4)];

        await Create().SetAsync("steam", 200 * 1024, 0, processPath: SteamPath);

        var limit = Sent(1, "ADD_RULE");
        Assert.Equal(4, limit.Priority);
    }

    [Fact]
    public void Row_ShowsBlocked_AndWhyItsControlsAreOff()
    {
        var blocked = new ProcessTrafficInfo { ProcessId = 7, ProcessName = "steam", IsBlocked = true };
        var svchost = new ProcessTrafficInfo { ProcessId = 8, ProcessName = "svchost", Services = ["BITS"] };
        var plain = new ProcessTrafficInfo { ProcessId = 9, ProcessName = "steam" };

        Assert.Equal(LocalizationManager.Text("Limit_Blocked"), ProcessRowText.LimitText(blocked));
        Assert.Null(ProcessRowText.InlineHint(plain, editHint: null));
        Assert.Equal(LocalizationManager.Text("Inline_ServiceHost"), ProcessRowText.InlineHint(svchost, editHint: null));
        Assert.Equal("refused", ProcessRowText.InlineHint(plain, "refused"));
    }

    [Fact]
    public void RowPriority_PickedInTheList_AsksForIt_ButAPollDoesnt()
    {
        var asked = new List<TrafficPriority>();
        var row = new ProcessViewModel { ProcessName = "steam", PriorityPicked = (_, p) => asked.Add(p) };

        row.ShowPriority(TrafficPriority.Low);
        row.Priority = TrafficPriority.High;
        row.Priority = TrafficPriority.High;

        Assert.Equal(new[] { TrafficPriority.High }, asked);
    }

    [Fact]
    public void RowLimits_APollDoesntOverwriteWhatsBeingTyped()
    {
        var row = new ProcessViewModel { ProcessName = "steam" };
        row.ShowLimits(1500, 0);
        Assert.Equal("2", row.DownloadLimitText);
        Assert.Equal(string.Empty, row.UploadLimitText);

        row.IsEditingLimit = true;
        row.DownloadLimitText = "300";
        row.ShowLimits(1500, 0);
        Assert.Equal("300", row.DownloadLimitText);

        row.AcceptLimits(300 * 1024, 0);
        Assert.Equal("300", row.DownloadLimitText);
        row.DownloadLimitText = "x";
        row.RevertLimitText();
        Assert.Equal("300", row.DownloadLimitText);
    }

    [Fact]
    public void Connections_RatesComeFromTheCountsSinceTheLastRead()
    {
        var rows = new ObservableCollection<ConnectionRow>();
        var web = Connection(50001, 443, received: 10_000, sent: 1_000, host: "example.com");
        var dns = Connection(50002, 53, received: 100, sent: 100);

        ConnectionList.Update(rows, [web, dns], seconds: null);
        Assert.Equal(["example.com:443", "93.184.216.34:53"], rows.Select(r => r.Remote));
        Assert.All(rows, r => Assert.Equal(ProcessViewModel.FormatBytes(0), r.DownloadDisplay));

        // Two seconds on: 4 KB more in, then the DNS lookup closed and a newer connection opened.
        var newer = Connection(50003, 80, received: 0, sent: 0);
        ConnectionList.Update(rows, [newer, Connection(50001, 443, received: 14_096, sent: 1_000, host: "example.com")], seconds: 2);

        Assert.Equal(["93.184.216.34:80", "example.com:443"], rows.Select(r => r.Remote));
        Assert.Equal(ProcessViewModel.FormatBytes(2048), rows[1].DownloadDisplay);
        Assert.Equal(ProcessViewModel.FormatBytes(0), rows[1].UploadDisplay);
        Assert.Equal("93.184.216.34:443", rows[1].RemoteAddress);
    }

    [Fact]
    public void Connections_TheSameOneTwice_ShowsOnce()
    {
        var rows = new ObservableCollection<ConnectionRow>();
        var web = Connection(50001, 443, received: 1, sent: 1);

        ConnectionList.Update(rows, [web, web], seconds: null);

        Assert.Single(rows);
    }

    [Fact]
    public void Connections_UntilThereAreSome_TheRowSaysWhy()
    {
        var row = new ProcessViewModel { ProcessName = "steam", IsExpanded = true };
        Assert.Equal(LocalizationManager.Text("Connections_Reading"), row.ConnectionsMessage);

        row.ShowConnectionsFailed();
        Assert.Equal(LocalizationManager.Text("Connections_Failed"), row.ConnectionsMessage);

        row.ShowConnections([], DateTime.UtcNow);
        Assert.Equal(LocalizationManager.Text("Connections_None"), row.ConnectionsMessage);

        row.ShowConnections([Connection(50001, 443, received: 1, sent: 1)], DateTime.UtcNow);
        Assert.True(row.HasConnections);
        Assert.Null(row.ConnectionsMessage);

        // One missed answer doesn't take away what's listed.
        row.ShowConnectionsFailed();
        Assert.Single(row.Connections);
        Assert.Null(row.ConnectionsMessage);

        // Closed and opened again, it starts over.
        row.IsExpanded = false;
        row.IsExpanded = true;
        Assert.Equal(LocalizationManager.Text("Connections_Reading"), row.ConnectionsMessage);
    }

    [Fact]
    public void AppList_OpeningAnApp_ShowsItsConnections()
    {
        WpfApp.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                var app = new ProcessViewModel { ProcessId = 7, ProcessName = "steam" };
                viewModel.Processes.Add(app);
                var grid = Assert.IsType<System.Windows.Controls.DataGrid>(window.FindName("ProcessGrid"));
                grid.Measure(new System.Windows.Size(1000, 400));
                grid.Arrange(new System.Windows.Rect(0, 0, 1000, 400));
                grid.UpdateLayout();
                var row = Assert.IsType<System.Windows.Controls.DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(app));
                Assert.Equal(System.Windows.Visibility.Collapsed, row.DetailsVisibility);

                app.IsExpanded = true;
                app.ShowConnections([Connection(50001, 443, received: 1, sent: 1)], DateTime.UtcNow);
                grid.UpdateLayout();

                Assert.Equal(System.Windows.Visibility.Visible, row.DetailsVisibility);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("20 Mbps")]
    [InlineData("1000000")]
    public void AppList_SpeedBox_ShowsAllOfWhatsInIt(string typed)
    {
        WpfApp.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                var app = new ProcessViewModel { ProcessId = 7, ProcessName = "steam" };
                viewModel.Processes.Add(app);
                var grid = Assert.IsType<System.Windows.Controls.DataGrid>(window.FindName("ProcessGrid"));
                grid.Measure(new System.Windows.Size(1100, 400));
                grid.Arrange(new System.Windows.Rect(0, 0, 1100, 400));
                grid.UpdateLayout();
                var cell = ((System.Windows.Controls.DataGridColumn)window.FindName("LimitColumn")).GetCellContent(app);

                foreach (var box in Within<System.Windows.Controls.TextBox>(cell))
                {
                    box.Text = typed;
                    // The window isn't shown, so the grid gets laid out by hand again. The box's
                    // scroll viewer reads its sizes on LayoutUpdated, which UpdateLayout raises.
                    grid.Measure(new System.Windows.Size(1100, 400));
                    grid.Arrange(new System.Windows.Rect(0, 0, 1100, 400));
                    grid.UpdateLayout();
                    Assert.True(box.ExtentWidth > 0, $"the box wasn't laid out: {box.ActualWidth:0.#} wide, showing {box.ViewportWidth:0.#}");
                    Assert.True(box.ExtentWidth <= box.ViewportWidth, $"{typed} needs {box.ExtentWidth:0.#} but the box shows {box.ViewportWidth:0.#}");
                }
                Assert.Equal(typed, app.UploadLimitText);
            }
            finally
            {
                window.RequestForceClose();
                window.Close();
            }
        });
    }

    private static IEnumerable<T> Within<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var deeper in Within<T>(child))
                yield return deeper;
        }
    }

    private static OpenConnection Connection(int localPort, int remotePort, long received, long sent, string? host = null) => new()
    {
        ProcessId = 7,
        Protocol = "Tcp",
        LocalAddress = "192.168.1.20",
        LocalPort = localPort,
        RemoteAddress = "93.184.216.34",
        RemotePort = remotePort,
        RemoteHost = host,
        BytesReceived = received,
        BytesSent = sent,
        EstablishedAt = DateTime.UtcNow
    };

    [Fact]
    public void RuleEditor_KeepsThePriority_ButNotOnABlock()
    {
        var rule = new BandwidthRule
        {
            ProcessName = "steam",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1024,
            TrafficPriority = TrafficPriority.High
        };
        var draft = RuleDraft.From(rule);
        Assert.Equal(TrafficPriority.High, draft.TrafficPriority);

        draft.TrafficPriority = TrafficPriority.Low;
        Assert.Equal(TrafficPriority.Low, draft.Build(rule).Rule!.TrafficPriority);

        draft.Action = RuleAction.Block;
        Assert.Equal(TrafficPriority.Normal, draft.Build(rule).Rule!.TrafficPriority);
    }

    [Fact]
    public void RulesList_ShowsThePriorityBesideTheLimit()
    {
        var limit = new BandwidthRule
        {
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1024,
            TrafficPriority = TrafficPriority.High
        };
        var allow = new BandwidthRule { Action = RuleAction.Allow, TrafficPriority = TrafficPriority.Low };
        var block = new BandwidthRule { Action = RuleAction.Block, TrafficPriority = TrafficPriority.High };
        string Note(string key) => LocalizationManager.Format("Rules_PriorityNote", LocalizationManager.Text(key));

        Assert.Equal(RuleRow.LimitOf(limit) + " · " + Note("Priority_High"), RuleRow.LimitAndPriorityOf(limit));
        Assert.Equal(Note("Priority_Low"), RuleRow.LimitAndPriorityOf(allow));
        Assert.Equal(string.Empty, RuleRow.LimitAndPriorityOf(block));
        Assert.Equal(RuleRow.LimitOf(limit), RuleRow.LimitAndPriorityOf(new BandwidthRule
        {
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 1024
        }));
    }

    [Fact]
    public void AskPrompt_AllowWithLimit_NeedsANumberOneWayAtLeast()
    {
        var id = Guid.NewGuid();

        Assert.Equal("Ask_PromptNeedLimit", AskPromptText.LimitAnswer(id, "", " ").ErrorKey);
        Assert.Equal("Inline_BadNumber", AskPromptText.LimitAnswer(id, "fast", "").ErrorKey);
        Assert.Equal("Inline_BadNumber", AskPromptText.LimitAnswer(id, "-5", "").ErrorKey);
        var (answer, error) = AskPromptText.LimitAnswer(id, "100", "");
        Assert.Null(error);
        Assert.Equal(id, answer!.Id);
        Assert.Equal(AskChoice.Limit, answer.Choice);
        Assert.Equal(100 * 1024, answer.DownloadBytesPerSecond);
        Assert.Equal(0, answer.UploadBytesPerSecond);
    }

    [Fact]
    public void AskPrompt_SaysWhereTheAppTriedToGo()
    {
        var named = new AskPrompt
        {
            ProcessName = "tool",
            Protocol = "Tcp",
            RemoteAddress = "93.184.216.34",
            RemotePort = 443,
            RemoteHost = "example.com",
            HeldPackets = 3
        };
        var bare = new AskPrompt { ProcessName = "tool", Protocol = "Udp", RemoteAddress = "1.1.1.1", RemotePort = 53 };

        Assert.Equal(LocalizationManager.Format("Ask_PromptDestination", "example.com:443 (93.184.216.34)", "TCP"),
            AskPromptText.Destination(named));
        Assert.Equal(LocalizationManager.Format("Ask_PromptDestination", "1.1.1.1:53", "UDP"), AskPromptText.Destination(bare));
        Assert.Equal(LocalizationManager.Format("Ask_PromptPosition", 2, 5), AskPromptText.Position(1, 5));
        Assert.StartsWith(LocalizationManager.Format("Ask_PromptHeldMany", 3, string.Empty).TrimEnd('.'),
            AskPromptText.Held(named));
    }

    [Fact]
    public void ProcessFilter_MatchesNameServiceAndActiveOnlyWindow()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var active = new ProcessViewModel
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 2048,
            LastTrafficAt = now
        };
        var recentlyIdle = new ProcessViewModel
        {
            ProcessName = "svchost",
            Services = ["BITS", "DoSvc"],
            LastTrafficAt = now - TimeSpan.FromSeconds(5)
        };
        var staleIdle = new ProcessViewModel
        {
            ProcessName = "notepad",
            LastTrafficAt = now - TimeSpan.FromSeconds(30)
        };

        Assert.True(MainViewModel.MatchesProcessFilter(active, "ste", activeOnly: true, now));
        Assert.True(MainViewModel.MatchesProcessFilter(recentlyIdle, "dosvc", activeOnly: true, now));
        Assert.False(MainViewModel.MatchesProcessFilter(staleIdle, "", activeOnly: true, now));
        Assert.True(MainViewModel.MatchesProcessFilter(staleIdle, "note", activeOnly: false, now));
        Assert.False(MainViewModel.MatchesProcessFilter(active, "chrome", activeOnly: false, now));
    }

    [Fact]
    public void ProcessFilter_RefiltersOnlyWhenARowWouldShowOrHide_AndNeverMidEdit()
    {
        // Filtering again rebuilds the grid's rows, which would throw the cursor out of a limit box.
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var busy = new ProcessViewModel
        {
            ProcessName = "steam",
            DownloadBytesPerSecond = 2048,
            LastTrafficAt = now,
            ShownByFilter = true
        };
        var idle = new ProcessViewModel
        {
            ProcessName = "notepad",
            LastTrafficAt = now - TimeSpan.FromMinutes(5),
            ShownByFilter = false
        };
        ProcessViewModel[] rows = [busy, idle];

        Assert.False(MainViewModel.FilterChanged(rows, null, activeOnly: true, now));
        Assert.False(MainViewModel.FilterChanged(rows, null, activeOnly: false, now));

        busy.DownloadBytesPerSecond = 0;
        busy.LastTrafficAt = now - TimeSpan.FromMinutes(1);
        Assert.True(MainViewModel.FilterChanged(rows, null, activeOnly: true, now));

        idle.IsEditingLimit = true;
        Assert.False(MainViewModel.FilterChanged(rows, null, activeOnly: true, now));
        idle.IsEditingLimit = false;
        busy.IsPickingPriority = true;
        Assert.False(MainViewModel.FilterChanged(rows, null, activeOnly: true, now));
    }

    [Fact]
    public void PriorityPickTheServiceTurnedDown_GoesBackToTheReportedOne()
    {
        var row = new ProcessViewModel { ProcessName = "steam" };
        row.ShowPriority(TrafficPriority.Low);
        TrafficPriority? picked = null;
        row.PriorityPicked = (_, priority) => picked = priority;

        row.Priority = TrafficPriority.High;
        row.RevertPriority();

        Assert.Equal(TrafficPriority.High, picked);
        Assert.Equal(TrafficPriority.Low, row.Priority);
    }

    [Fact]
    public void AskMode_AfterTheServiceWentAway_ForgetsItsPrompts_AndBringsThemUpAgainOnReconnect()
    {
        var ask = new AskModeViewModel(_ => Task.FromResult<string?>(null), () => true, () => null);
        var arrivals = 0;
        ask.AskPromptsArrived += () => arrivals++;
        var status = JsonSerializer.Serialize(new AskStatus
        {
            Enabled = true,
            Pending = [new AskPrompt { ProcessName = "steam", ProcessIds = [4242], HeldPackets = 3 }]
        }, WriteJson);

        ask.ApplyStatusReply(status);
        ask.Reset();

        Assert.Empty(ask.AskPending);
        Assert.False(ask.HasAskPending);

        ask.ApplyStatusReply(status);

        Assert.Single(ask.AskPending);
        Assert.Equal(2, arrivals);
    }
}
