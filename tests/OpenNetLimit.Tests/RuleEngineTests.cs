using System.Net;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

public class RuleEngineTests
{
    [Fact]
    public void HasCountryRules_TracksEnabledCountryFiltersOnly()
    {
        var engine = new RuleEngine();
        Assert.False(engine.HasCountryRules);

        var r1 = new BandwidthRule { ProcessName = "chrome", CountryFilter = ["DE"] };
        engine.AddRule(r1);
        Assert.True(engine.HasCountryRules);

        r1.Enabled = false;
        engine.UpdateRule(r1);
        Assert.False(engine.HasCountryRules);

        r1.Enabled = true;
        engine.UpdateRule(r1);
        Assert.True(engine.HasCountryRules);

        engine.RemoveRule(r1.Id);
        Assert.False(engine.HasCountryRules);
    }

    [Fact]
    public void CountryFilter_RejectsNullOrBlankElementsOnValidation_AndNeverThrowsOnMatch()
    {
        var engine = new RuleEngine();
        Assert.Throws<ArgumentException>(() => engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            CountryFilter = ["US", null!]
        }));
        Assert.Throws<ArgumentException>(() => engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            CountryFilter = ["  "]
        }));

        // Even if a hand-edited rules.json deserializes a null entry, MatchesCountry must never throw.
        var handEdited = new BandwidthRule
        {
            ProcessName = "chrome",
            CountryFilter = [null!, "DE"]
        };
        Assert.True(handEdited.MatchesCountry("DE"));
        Assert.False(handEdited.MatchesCountry("US"));
    }

    public static TheoryData<BandwidthRule, string> RulesThatCouldNeverApply() => new()
    {
        { new BandwidthRule { ProcessName = "app", RemoteAddressFilter = " " }, "address" },
        { new BandwidthRule { ProcessName = "app", ProtocolFilter = "tpc" }, "protocol" },
        { new BandwidthRule { ProcessName = "app", ProtocolFilter = "" }, "protocol" },
        { new BandwidthRule { ProcessName = "app", DnsDomainFilter = "" }, "domain" },
        { new BandwidthRule { ProcessName = "app", DnsDomainFilter = "https://example.com/" }, "domain" },
        { new BandwidthRule { ProcessName = "app", DnsDomainFilter = "cdn*.example.com" }, "domain" },
        { new BandwidthRule { ProcessName = "app", DnsDomainFilter = "*" }, "domain" },
        { new BandwidthRule { ProcessName = "app", CountryFilter = ["US", "Germany"] }, "Germany" },
        { new BandwidthRule { ServiceName = "BITS", ProtocolFilter = "icmp" }, "protocol" },
        { new BandwidthRule { ProcessName = "app", Action = (RuleAction)99 }, "Limit, Block" },
        { new BandwidthRule { ProcessName = "app", Direction = (RuleDirection)9 }, "direction" },
        { new BandwidthRule { ProcessName = "app", TrafficPriority = (TrafficPriority)5 }, "trafficPriority" },
        { new BandwidthRule { ProcessName = "app", Quota = new QuotaConfig { LimitBytes = 1000, Period = (QuotaPeriod)7 } }, "period" },
        { new BandwidthRule { ProcessName = "app", Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = (QuotaAction)7 } }, "onExceeded" },
        { new BandwidthRule { ProcessName = "app", Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Monthly, ResetDay = 0 } }, "resetDay" },
        { new BandwidthRule { ProcessName = "app", Quota = new QuotaConfig { LimitBytes = 1000, Period = QuotaPeriod.Monthly, ResetDay = 32 } }, "resetDay" },
        { new BandwidthRule { ProcessName = "app", Schedule = new RuleSchedule { ActiveDays = [(DayOfWeek)9] } }, "day" },
        {
            new BandwidthRule
            {
                ProcessName = "app",
                Quota = new QuotaConfig { LimitBytes = 1000, OnExceeded = QuotaAction.Throttle, ThrottleBytesPerSecond = 0 }
            },
            "throttle"
        }
    };

    [Theory]
    [MemberData(nameof(RulesThatCouldNeverApply), DisableDiscoveryEnumeration = true)]
    public void AFilterOrThrottleThatCouldNeverWork_IsTurnedAway(BandwidthRule rule, string why)
    {
        var engine = new RuleEngine();

        var refused = Assert.Throws<ArgumentException>(() => engine.AddRule(rule));

        Assert.Contains(why, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(engine.GetAllRules());
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("*.example.com")]
    [InlineData("  _sip.example-1.com ")]
    [InlineData("localhost")]
    public void ADomainALookupCanHave_IsTaken(string domain)
    {
        var engine = new RuleEngine();

        engine.AddRule(new BandwidthRule { ProcessName = "app", DnsDomainFilter = domain, ProtocolFilter = " udp " });

        var rule = Assert.Single(engine.GetAllRules());
        Assert.Equal(domain.Trim(), rule.DnsDomainFilter);
        Assert.True(rule.MatchesConnection(null, null, "Udp"));
    }

    /// <summary>rules.json is read without these checks, so a rule saved with one can still be turned off.</summary>
    [Fact]
    public void ARuleSavedWithAFilterThatNeverWorked_CanStillBeEdited()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {"version":1,"rules":[{"id":"6f1f4a0e-3a50-4c4b-9b7e-0d1f0a3c9a11","processName":"app","protocolFilter":"tpc",
                "dnsDomainFilter":"https://example.com","countryFilter":["Germany"],
                "quota":{"limitBytes":1000,"onExceeded":"Throttle","throttleBytesPerSecond":0}}]}
                """);
            var engine = new RuleEngine();
            engine.LoadRules(path);
            var rule = Assert.Single(engine.GetAllRules());
            rule.Enabled = false;

            engine.UpdateRule(rule);

            Assert.False(Assert.Single(engine.GetAllRules()).Enabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AddRule_FindsMatchingRule()
    {
        var engine = new RuleEngine();
        var rule = new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 100_000
        };

        engine.AddRule(rule);
        var match = engine.FindMatchingRule("chrome", null);

        Assert.NotNull(match);
        Assert.Equal(100_000, match.DownloadBytesPerSecond);
    }

    [Fact]
    public void FindMatchingRule_ByPath_Matches()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessPath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            DownloadBytesPerSecond = 50_000
        });

        var match = engine.FindMatchingRule("chrome",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe");

        Assert.NotNull(match);
    }

    [Fact]
    public void FindMatchingRule_CaseInsensitive()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "Chrome" });

        Assert.NotNull(engine.FindMatchingRule("chrome", null));
    }

    [Fact]
    public void DisabledRule_NotMatched()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome", Enabled = false });

        Assert.Null(engine.FindMatchingRule("chrome", null));
    }

    [Fact]
    public void RemoveRule_NoLongerMatches()
    {
        var engine = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "chrome" };
        engine.AddRule(rule);

        engine.RemoveRule(rule.Id);

        Assert.Null(engine.FindMatchingRule("chrome", null));
    }

    [Fact]
    public void HigherPriority_MatchedFirst()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 100_000,
            Priority = 1
        });
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = 50_000,
            Priority = 10
        });

        var match = engine.FindMatchingRule("chrome", null);
        Assert.Equal(50_000, match?.DownloadBytesPerSecond);
    }

    [Fact]
    public void GetAllRules_ReturnsAll()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "a" });
        engine.AddRule(new BandwidthRule { ProcessName = "b" });

        Assert.Equal(2, engine.GetAllRules().Count);
    }

    [Fact]
    public void WildcardPath_MatchesAnyDirectory()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessPath = @"*\chrome.exe",
            DownloadBytesPerSecond = 50_000
        });

        var match = engine.FindMatchingRule("chrome",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        Assert.NotNull(match);
    }

    [Fact]
    public void WildcardPath_DoesNotMatchWrongExe()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessPath = @"*\chrome.exe"
        });

        Assert.Null(engine.FindMatchingRule("firefox",
            @"C:\Program Files\Mozilla Firefox\firefox.exe"));
    }

    [Fact]
    public void QuestionMarkWildcard_MatchesSingleChar()
    {
        var rule = new BandwidthRule { ProcessPath = @"C:\app?.exe" };
        Assert.True(rule.MatchesProcess("app", @"C:\appX.exe"));
        Assert.False(rule.MatchesProcess("app", @"C:\appXY.exe"));
    }

    [Fact]
    public void PathOnlyRule_LeavesAProcessWhosePathIsUnknownAlone()
    {
        Assert.False(new BandwidthRule { ProcessPath = @"C:\Tools\curl.exe" }.MatchesProcess("curl", null));
        Assert.False(new BandwidthRule { ProcessPath = @"*\curl.exe" }.MatchesProcess("curl", null));
        Assert.True(new BandwidthRule { ProcessName = "curl", ProcessPath = @"C:\Tools\curl.exe" }.MatchesProcess("curl", null));
    }

    // Noon on a Monday in local time, so these don't depend on when the suite runs: on the wall
    // clock a 00:00 to 23:59 window is shut for the day's last minute, and today can turn into
    // tomorrow between reading the day and checking the rule.
    private static readonly DateTime MondayNoon = new(2027, 1, 4, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Schedule_TimeWindow_InsideIsActive()
    {
        var schedule = new RuleSchedule
        {
            StartTime = new TimeOnly(0, 0),
            EndTime = new TimeOnly(23, 59)
        };
        Assert.True(schedule.IsActiveAt(MondayNoon));
    }

    [Fact]
    public void Schedule_DayOfWeek_TodayIsActive()
    {
        var schedule = new RuleSchedule { ActiveDays = [DayOfWeek.Monday] };
        Assert.True(schedule.IsActiveAt(MondayNoon));
    }

    [Fact]
    public void Schedule_WrongDay_IsInactive()
    {
        var schedule = new RuleSchedule { ActiveDays = [DayOfWeek.Tuesday] };
        Assert.False(schedule.IsActiveAt(MondayNoon));
    }

    [Fact]
    public void ExportImport_RoundTrips()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 100_000 });
        engine.AddRule(new BandwidthRule { ProcessName = "firefox", DownloadBytesPerSecond = 50_000 });

        var exported = engine.ExportRules();

        var engine2 = new RuleEngine();
        engine2.ImportRules(exported);
        Assert.Equal(2, engine2.GetAllRules().Count);
    }

    [Fact]
    public void ImportRules_KeepsOnlyAPublisherOrganizationTheRuleAlreadyHadHere()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "MsMpEng.exe", PublisherFilter = "Microsoft Windows Publisher", PublisherOrganization = "Microsoft Corporation",
        });
        var exported = engine.ExportRules();

        // Carried back over itself, as a backup restored on the same PC.
        engine.ImportRules(exported, replace: true);
        Assert.Equal("Microsoft Corporation", Assert.Single(engine.GetAllRules()).PublisherOrganization);

        // A new rule's organization came from the file, not a signature this PC checked.
        var other = new RuleEngine();
        other.ImportRules(exported);
        Assert.Null(Assert.Single(other.GetAllRules()).PublisherOrganization);
    }

    [Fact]
    public void ImportRules_ReadsEnumNamesAndStillSavesNumbers()
    {
        var engine = new RuleEngine();

        engine.ImportRules("""[{"processName":"game","action":"Block","quota":{"limitBytes":1024,"period":"Weekly"}}]""");

        var rule = Assert.Single(engine.GetAllRules());
        Assert.Equal(RuleAction.Block, rule.Action);
        Assert.Equal(QuotaPeriod.Weekly, rule.Quota!.Period);
        Assert.Contains("\"action\": 1", engine.ExportRules());
    }

    [Fact]
    public void AQuotasResetDay_IsSaved_AndIsThe1stInAFileWithoutOne()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {"version":1,"rules":[
                {"processName":"old","quota":{"limitBytes":1024,"period":2}},
                {"processName":"plan","quota":{"limitBytes":1024,"period":2,"resetDay":31}},
                {"id":"6f1f4a0e-3a50-4c4b-9b7e-0d1f0a3c9a11","processName":"typo","quota":{"limitBytes":1024,"period":2,"resetDay":99}}]}
                """);
            var engine = new RuleEngine();
            engine.LoadRules(path);
            engine.SaveRules(path);
            var again = new RuleEngine();
            again.LoadRules(path);

            Assert.Equal([1, 31, 99], again.GetAllRules().Select(r => r.Quota!.ResetDay));

            // One typed into the file by hand still turns off, but isn't taken on another rule.
            var typo = again.GetAllRules()[2];
            typo.Enabled = false;
            again.UpdateRule(typo);
            typo.Id = Guid.NewGuid();
            Assert.Throws<ArgumentException>(() => again.AddRule(typo));
        }
        finally
        {
            File.Delete(path);
            File.Delete(RuleEngine.RemovedRulesPath(path));
        }
    }

    [Theory]
    [InlineData("chrome", null, "chrome", true)]
    [InlineData("chrome", null, "chromium", false)]
    [InlineData(null, @"C:\Apps\Chat\app-*\Chat.exe", "chat", true)]
    [InlineData(null, @"C:\Apps\Chat\app-*\Chat.exe", "steam", false)]
    [InlineData(null, @"C:\Games\*", "steam", true)]
    [InlineData(null, @"C:\Games\ga*", "steam", true)]
    [InlineData(null, @"C:\Games\st??m.exe", "steam", true)]
    [InlineData("chat", @"C:\Apps\talk.exe", "talk", true)]
    [InlineData("chat", @"C:\Apps\talk.exe", "steam", false)]
    public void CouldCoverName_LeavesOutOnlyNamesTheRuleCantMean(string? name, string? path, string program, bool could)
    {
        Assert.Equal(could, new BandwidthRule { ProcessName = name, ProcessPath = path }.CouldCoverName(program));
        Assert.True(new BandwidthRule { ServiceName = "BITS" }.CouldCoverName(program));
    }

    [Fact]
    public void ImportRules_Merge_AddsToExisting()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome" });

        engine.ImportRules("""[{"processName":"firefox"}]""", replace: false);
        Assert.Equal(2, engine.GetAllRules().Count);
    }

    [Fact]
    public void ImportRules_Replace_ClearsExisting()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome" });

        engine.ImportRules("""[{"processName":"firefox"}]""", replace: true);
        Assert.Single(engine.GetAllRules());
        Assert.Equal("firefox", engine.GetAllRules()[0].ProcessName);
    }

    [Fact]
    public void ImportRules_RejectsRulesWithoutProcessIdentifier()
    {
        var engine = new RuleEngine();

        // Rule with neither ProcessName nor ProcessPath should throw
        var ex = Assert.Throws<ArgumentException>(() =>
            engine.ImportRules("""[{"downloadBytesPerSecond":1000}]"""));
        Assert.Contains("ProcessName", ex.Message);
    }

    [Theory]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("not-an-ip")]
    public void MatchesConnection_AndValidateRule_RejectInvalidCidrOrIp(string filter)
    {
        var rule = new BandwidthRule { ProcessName = "chrome", RemoteAddressFilter = filter };
        Assert.False(rule.MatchesConnection(IPAddress.Parse("10.0.0.5"), 443, "Tcp"));
        Assert.False(BandwidthRule.IsValidRemoteAddressFilter(filter));

        var engine = new RuleEngine();
        Assert.Throws<ArgumentException>(() => engine.AddRule(rule));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -100)]
    public void AddRule_RejectsNegativeRates(long down, long up)
    {
        var engine = new RuleEngine();
        Assert.Throws<ArgumentException>(() => engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            DownloadBytesPerSecond = down,
            UploadBytesPerSecond = up
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(65536)]
    public void AddRule_RejectsOutOfRangePortFilter(int port)
    {
        var engine = new RuleEngine();
        Assert.Throws<ArgumentException>(() => engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            RemotePortFilter = port
        }));
    }

    [Fact]
    public void AddRule_WithAnIdAlreadyInUse_GetsItsOwnId()
    {
        var engine = new RuleEngine();
        var first = new BandwidthRule { ProcessName = "chrome" };
        engine.AddRule(first);
        var copy = new BandwidthRule { Id = first.Id, ProcessName = "firefox" };

        engine.AddRule(copy);

        Assert.NotEqual(first.Id, copy.Id);
        engine.RemoveRule(copy.Id);
        Assert.Equal("chrome", Assert.Single(engine.GetAllRules()).ProcessName);
    }

    [Fact]
    public void ImportRules_SameRulesTwice_KeepsOneCopyOfEach()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1000 });
        var exported = engine.ExportRules();
        var rule = engine.GetAllRules()[0];
        rule.DownloadBytesPerSecond = 5000;
        engine.UpdateRule(rule);

        engine.ImportRules(exported, replace: false);
        engine.ImportRules(exported, replace: false);

        var kept = Assert.Single(engine.GetAllRules());
        Assert.Equal(rule.Id, kept.Id);
        Assert.Equal(1000, kept.DownloadBytesPerSecond);
    }

    [Fact]
    public void ImportRules_TwoRulesSharingAnId_KeepsBothWithTheirOwnIds()
    {
        var engine = new RuleEngine();
        var id = Guid.NewGuid();

        engine.ImportRules($$"""[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"}]""");

        var rules = engine.GetAllRules();
        Assert.Equal(2, rules.Count);
        Assert.NotEqual(rules[0].Id, rules[1].Id);
    }

    [Fact]
    public void ImportRules_FileWithTwoRulesSharingAnId_ImportedTwice_KeepsTwoRules()
    {
        var engine = new RuleEngine();
        var id = Guid.NewGuid();
        var json = $$"""[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"}]""";

        engine.ImportRules(json);
        engine.ImportRules(json);

        Assert.Equal(["chrome", "firefox"], engine.GetAllRules().Select(r => r.ProcessName).Order());
    }

    [Fact]
    public void ImportRules_TwoFilesWithAZeroId_KeepBothRules()
    {
        var engine = new RuleEngine();
        const string zero = "00000000-0000-0000-0000-000000000000";

        engine.ImportRules($$"""[{"id":"{{zero}}","processName":"chrome"}]""");
        engine.ImportRules($$"""[{"id":"{{zero}}","processName":"firefox"}]""");

        Assert.Equal(["chrome", "firefox"], engine.GetAllRules().Select(r => r.ProcessName).Order());
    }

    [Fact]
    public void ImportRules_ANewIdNeverTakesOneALaterRuleInTheFileHas()
    {
        var id = Guid.NewGuid();
        var earlier = new RuleEngine();
        earlier.ImportRules($$"""[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"}]""");
        var givenToFirefox = earlier.GetAllRules().Single(r => r.ProcessName == "firefox").Id;

        var engine = new RuleEngine();
        engine.ImportRules($$"""[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"},{"id":"{{givenToFirefox}}","processName":"steam"}]""");

        var rules = engine.GetAllRules();
        Assert.Equal(3, rules.Count);
        Assert.Equal(givenToFirefox, rules.Single(r => r.ProcessName == "steam").Id);
        Assert.Equal(3, rules.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void LoadRules_TwoRulesSharingAnId_GetTheSameIdsEveryTime()
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""{"version":1,"rules":[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"}]}""");
        try
        {
            var first = new RuleEngine();
            first.LoadRules(path);
            var second = new RuleEngine();
            second.LoadRules(path);

            Guid FirefoxId(RuleEngine engine) => engine.GetAllRules().Single(r => r.ProcessName == "firefox").Id;
            Assert.NotEqual(id, FirefoxId(first));
            Assert.Equal(FirefoxId(first), FirefoxId(second));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadRules_TwoRulesSharingAnId_CanBeEditedApart()
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""{"version":1,"rules":[{"id":"{{id}}","processName":"chrome"},{"id":"{{id}}","processName":"firefox"}]}""");
        try
        {
            var engine = new RuleEngine();
            engine.LoadRules(path);

            var chrome = engine.GetAllRules().Single(r => r.ProcessName == "chrome");
            Assert.Equal(id, chrome.Id);
            engine.RemoveRule(chrome.Id);
            Assert.Equal("firefox", Assert.Single(engine.GetAllRules()).ProcessName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"processName":"chrome"},null]""")]
    public void ImportRules_ListWithANull_IsRefusedAndAddsNothing(string json)
    {
        var engine = new RuleEngine();

        var error = Assert.Throws<ArgumentException>(() => engine.ImportRules(json));

        Assert.Contains("empty", error.Message);
        Assert.Empty(engine.GetAllRules());
    }

    [Fact]
    public void LoadRules_FileWithANullEntry_LoadsTheRest()
    {
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"version":1,"rules":[null,{"processName":"chrome"}]}""");
        try
        {
            var engine = new RuleEngine();
            engine.LoadRules(path);

            Assert.Equal("chrome", Assert.Single(engine.GetAllRules()).ProcessName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RulesOfEqualPriority_KeepTheirOrderWhenAnotherIsAdded()
    {
        // The first match wins, so the order decides which rule applies. List.Sort is unstable
        // past 16 items and shuffled equal rules on every add.
        var engine = new RuleEngine();
        for (var i = 0; i < 40; i++)
            engine.AddRule(new BandwidthRule { ProcessName = $"app{i}", DownloadBytesPerSecond = 1024 });
        var before = engine.GetAllRules().Select(r => r.Id).ToList();

        engine.AddRule(new BandwidthRule { ProcessName = "steam", Priority = 5, DownloadBytesPerSecond = 1024 });
        engine.AddRule(new BandwidthRule { ProcessName = "chrome", DownloadBytesPerSecond = 1024 });

        var after = engine.GetAllRules();
        Assert.Equal("steam", after[0].ProcessName);
        Assert.Equal(before, after.Skip(1).Take(40).Select(r => r.Id));
        Assert.Equal("chrome", after[^1].ProcessName);
    }

    [Fact]
    public void RuleRemovedAndAddedBack_GoesBackWhereItWas()
    {
        var engine = new RuleEngine();
        var rules = new[] { "first", "second", "third" }
            .Select(name => new BandwidthRule { Name = name, ProcessName = "chrome", DownloadBytesPerSecond = 1024 })
            .ToList();
        rules.ForEach(engine.AddRule);
        var second = engine.GetAllRules()[1];

        engine.RemoveRule(second.Id);
        engine.AddRule(second);

        Assert.Equal(["first", "second", "third"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void RuleAddedBack_AfterTheOneItCameBeforeWentToo_GoesBeforeTheNext()
    {
        var engine = new RuleEngine();
        foreach (var name in new[] { "a", "b", "c", "d" })
            engine.AddRule(new BandwidthRule { Name = name, ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        var all = engine.GetAllRules();

        engine.RemoveRule(all[1].Id);
        engine.RemoveRule(all[2].Id);
        engine.AddRule(all[1]);

        Assert.Equal(["a", "b", "d"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void ManyDeletes_ForgetOnlyTheOldest_SoARecentUndoKeepsItsPlace()
    {
        // At 64 remembered places the whole list was cleared, so a rule deleted just before the
        // next delete came back after every rule of its priority.
        var engine = new RuleEngine();
        var target = new BandwidthRule { Name = "target", ProcessName = "chrome" };
        var next = new BandwidthRule { Name = "next", ProcessName = "chrome" };
        engine.AddRule(target);
        engine.AddRule(next);
        var fillers = Enumerable.Range(0, 64).Select(i => new BandwidthRule { ProcessName = $"app{i}" }).ToList();
        fillers.ForEach(engine.AddRule);

        foreach (var filler in fillers.Take(63))
            engine.RemoveRule(filler.Id);
        engine.RemoveRule(target.Id);
        engine.RemoveRule(fillers[63].Id);
        engine.AddRule(target.Clone());

        Assert.Equal(["target", "next"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void RulesRemovedTogether_AreOneChange_AndAllGoBackWhereTheyWere()
    {
        // More of them than the removals that are remembered, since they count as one.
        var engine = new RuleEngine();
        for (int i = 0; i < 100; i++)
        {
            engine.AddRule(new BandwidthRule { Name = $"gone{i}", ProcessName = "app" });
            engine.AddRule(new BandwidthRule { Name = $"kept{i}", ProcessName = "app" });
        }
        var before = engine.GetAllRules().Select(r => r.Name).ToList();
        var going = engine.GetAllRules().Where(r => r.Name.StartsWith("gone")).Select(r => r.Clone()).ToList();
        int changes = 0;
        engine.OnRulesChanged += () => changes++;

        engine.RemoveRules(going.Select(r => r.Id).ToList());

        Assert.Equal(1, changes);
        Assert.Equal(100, engine.GetAllRules().Count);
        Assert.All(engine.GetAllRules(), r => Assert.StartsWith("kept", r.Name));

        going.Reverse();
        going.ForEach(engine.AddRule);
        Assert.Equal(before, engine.GetAllRules().Select(r => r.Name));

        engine.RemoveRules([Guid.NewGuid()]);
        engine.RemoveRules([]);
        Assert.Equal(101, changes);
    }

    [Fact]
    public void RemovingARuleThatIsntThere_HasNothingToSave()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome" });
        var changes = 0;
        engine.OnRulesChanged += () => changes++;

        engine.RemoveRule(Guid.NewGuid());

        Assert.Equal(0, changes);
        Assert.Single(engine.GetAllRules());
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public void EmptyImport_HasSomethingToSaveOnlyWhenItReplacedRules(bool replace, bool hadRules, int expected)
    {
        var engine = new RuleEngine();
        if (hadRules)
            engine.AddRule(new BandwidthRule { ProcessName = "chrome" });
        var changes = 0;
        engine.OnRulesChanged += () => changes++;

        engine.ImportRules("[]", replace);

        Assert.Equal(expected, changes);
        Assert.Equal(hadRules && !replace, engine.GetAllRules().Count == 1);
    }

    [Fact]
    public void RuleRemovedAndImportedBack_GoesBackWhereItWas()
    {
        var engine = new RuleEngine();
        foreach (var name in new[] { "first", "second", "third" })
            engine.AddRule(new BandwidthRule { Name = name, ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        var export = engine.ExportRules();

        engine.RemoveRule(engine.GetAllRules()[1].Id);
        engine.ImportRules(export);

        Assert.Equal(["first", "second", "third"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void RuleAddedBack_AfterTheNextOneChangedPriority_StaysAfterTheOneBeforeIt()
    {
        var engine = new RuleEngine();
        foreach (var name in new[] { "a", "x", "w" })
            engine.AddRule(new BandwidthRule { Name = name, ProcessName = "chrome", Priority = 5, DownloadBytesPerSecond = 1024 });
        var all = engine.GetAllRules();
        var w = all[2];

        engine.RemoveRule(all[1].Id);
        w.Priority = 10;
        engine.UpdateRule(w);
        engine.AddRule(all[1]);

        Assert.Equal(["w", "a", "x"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void TwoRulesAddedBack_InTheOtherOrder_GoBackInTheirOwnOrder()
    {
        var engine = new RuleEngine();
        foreach (var name in new[] { "x", "w", "v" })
            engine.AddRule(new BandwidthRule { Name = name, ProcessName = "chrome", DownloadBytesPerSecond = 1024 });
        var all = engine.GetAllRules();

        engine.RemoveRule(all[1].Id);
        engine.RemoveRule(all[0].Id);
        engine.AddRule(all[1]);
        engine.AddRule(all[0]);

        Assert.Equal(["x", "w", "v"], engine.GetAllRules().Select(r => r.Name));
    }

    [Fact]
    public void FindMatchingRule_WithRemotePort_FiltersCorrectly()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "chrome",
            RemotePortFilter = 443,
            DownloadBytesPerSecond = 50_000
        });

        var match = engine.FindMatchingRule("chrome", null, IPAddress.Parse("8.8.8.8"), 443, "Tcp");
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("chrome", null, IPAddress.Parse("8.8.8.8"), 80, "Tcp");
        Assert.Null(noMatch);
    }

    [Fact]
    public void FindMatchingRule_WithProtocol_FiltersCorrectly()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "app",
            ProtocolFilter = "Tcp",
            DownloadBytesPerSecond = 10_000
        });

        var match = engine.FindMatchingRule("app", null, null, null, "Tcp");
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("app", null, null, null, "Udp");
        Assert.Null(noMatch);
    }

    [Fact]
    public void FindMatchingRule_WithCidr_FiltersCorrectly()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "app",
            RemoteAddressFilter = "10.0.0.0/8",
            DownloadBytesPerSecond = 10_000
        });

        var match = engine.FindMatchingRule("app", null, IPAddress.Parse("10.1.2.3"), null, null);
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("app", null, IPAddress.Parse("192.168.1.1"), null, null);
        Assert.Null(noMatch);
    }

    [Fact]
    public void FindMatchingRule_WithExactIp_FiltersCorrectly()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "app",
            RemoteAddressFilter = "8.8.8.8",
            DownloadBytesPerSecond = 10_000
        });

        var match = engine.FindMatchingRule("app", null, IPAddress.Parse("8.8.8.8"), null, null);
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("app", null, IPAddress.Parse("8.8.4.4"), null, null);
        Assert.Null(noMatch);
    }

    [Fact]
    public void MatchesConnection_NoFilters_MatchesAll()
    {
        var rule = new BandwidthRule { ProcessName = "app" };
        Assert.True(rule.MatchesConnection(IPAddress.Parse("1.2.3.4"), 443, "Tcp"));
        Assert.False(rule.HasConnectionFilters);
    }

    [Fact]
    public void FindMatchingRule_WithIPv6Cidr64_FiltersCorrectly()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "app",
            RemoteAddressFilter = "2001:db8::/64",
            DownloadBytesPerSecond = 10_000
        });

        var match = engine.FindMatchingRule("app", null, IPAddress.Parse("2001:db8::1"), null, null);
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("app", null, IPAddress.Parse("2001:db9::1"), null, null);
        Assert.Null(noMatch);
    }

    [Fact]
    public void FindMatchingRule_WithIPv6Cidr128_MatchesExact()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule
        {
            ProcessName = "app",
            RemoteAddressFilter = "::1/128",
            DownloadBytesPerSecond = 10_000
        });

        var match = engine.FindMatchingRule("app", null, IPAddress.Parse("::1"), null, null);
        Assert.NotNull(match);

        var noMatch = engine.FindMatchingRule("app", null, IPAddress.Parse("::2"), null, null);
        Assert.Null(noMatch);
    }

    [Fact]
    public void ARuleSavedBeforeTheChecks_CanStillBeTurnedOff_ImportedBack_AndUndone()
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(Path.GetTempPath(), $"onl-rules-{Guid.NewGuid():N}.json");
        // Port 0 and a host name where an address goes: both refused today, but rules.json loads unchecked.
        File.WriteAllText(path, $$"""{"version":1,"rules":[{"id":"{{id}}","processName":"chrome","remotePortFilter":0,"remoteAddressFilter":"example.com"}]}""");
        try
        {
            var engine = new RuleEngine();
            engine.LoadRules(path);

            var off = engine.GetRule(id)!;
            off.Enabled = false;
            engine.UpdateRule(off);
            Assert.False(engine.GetRule(id)!.Enabled);

            engine.ImportRules(engine.ExportRules());
            Assert.Equal(id, Assert.Single(engine.GetAllRules()).Id);

            // The Rules tab's undo adds the removed rule back with its id.
            var removed = engine.GetRule(id)!;
            engine.RemoveRule(id);
            engine.AddRule(removed);
            Assert.Equal(id, Assert.Single(engine.GetAllRules()).Id);

            // A value it didn't already have is still checked.
            var newPort = engine.GetRule(id)!;
            newPort.RemotePortFilter = 70_000;
            Assert.Throws<ArgumentException>(() => engine.UpdateRule(newPort));
            var newAddress = engine.GetRule(id)!;
            newAddress.RemoteAddressFilter = "example.org";
            Assert.Throws<ArgumentException>(() => engine.UpdateRule(newAddress));

            // So is a copy of it as a new rule.
            var copy = engine.GetRule(id)!;
            copy.Id = Guid.NewGuid();
            Assert.Throws<ArgumentException>(() => engine.AddRule(copy));
            Assert.Single(engine.GetAllRules());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnAddressFilterWithSpaceAroundIt_MatchesThatAddress()
    {
        // The check trims it, so it was accepted, and a Block on it then blocked nothing.
        var rule = new BandwidthRule { ProcessName = "chrome", RemoteAddressFilter = " 93.184.216.34 " };

        Assert.True(BandwidthRule.IsValidRemoteAddressFilter(rule.RemoteAddressFilter));
        Assert.True(rule.MatchesConnection(IPAddress.Parse("93.184.216.34"), 443, "Tcp"));
        Assert.False(rule.MatchesConnection(IPAddress.Parse("93.184.216.35"), 443, "Tcp"));
    }

    [Fact]
    public void ADomainRule_MatchesAnAddressLookedUpByAnAliasOfItsName()
    {
        var engine = new RuleEngine();
        engine.AddRule(new BandwidthRule { ProcessName = "chrome", DnsDomainFilter = "www.youtube.com", Action = RuleAction.Block });
        var address = IPAddress.Parse("142.250.72.206");

        var byAlias = engine.FindMatchingRuleReadOnly("chrome", null, address, 443, "Tcp",
            resolvedDomain: "youtube-ui.l.google.com", resolvedDomains: ["youtube-ui.l.google.com", "www.youtube.com"]);
        var byNameAlone = engine.FindMatchingRuleReadOnly("chrome", null, address, 443, "Tcp",
            resolvedDomain: "youtube-ui.l.google.com");

        Assert.NotNull(byAlias);
        Assert.Null(byNameAlone);
    }

    [Fact]
    public void TryUpdateRule_OfARuleDeletedSince_ChangesNothing()
    {
        // UpdateRule adds a rule it can't find, so an edit sent from an old copy brought back a
        // rule someone had deleted in the meantime.
        var engine = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 };
        engine.AddRule(rule);
        var off = rule.Clone();
        off.Enabled = false;
        engine.RemoveRule(rule.Id);
        bool changed = false;
        engine.OnRulesChanged += () => changed = true;

        Assert.False(engine.TryUpdateRule(off));

        Assert.Empty(engine.GetAllRules());
        Assert.False(changed);
        // The delete can still be undone with the rule as it was.
        engine.AddRule(rule.Clone());
        Assert.True(Assert.Single(engine.GetAllRules()).Enabled);
    }

    [Fact]
    public void TryUpdateRule_OfARuleThatsThere_ChangesIt()
    {
        var engine = new RuleEngine();
        var rule = new BandwidthRule { ProcessName = "steam", DownloadBytesPerSecond = 1024 };
        engine.AddRule(rule);
        var off = rule.Clone();
        off.Enabled = false;

        Assert.True(engine.TryUpdateRule(off));

        Assert.False(Assert.Single(engine.GetAllRules()).Enabled);
    }

    [Fact]
    public void ImportRules_ThatStopsOnARule_SaysWhichOne()
    {
        // The import is all or nothing, and the reason didn't say which rule in the file it was about.
        var engine = new RuleEngine();

        var ex = Assert.Throws<ArgumentException>(() => engine.ImportRules("""
            [{"processName":"chrome"},
             {"processName":"steam"},
             {"name":"Game ports","processName":"game","remotePortFilter":70000}]
            """));

        Assert.Contains("70000", ex.Message);
        Assert.Contains("Rule 3", ex.Message);
        Assert.Contains("Game ports", ex.Message);
        Assert.Contains("game", ex.Message);
        Assert.Empty(engine.GetAllRules());
    }
}
