using System.Net;
using OpenNetLimit.Core;
using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Monitoring;
using OpenNetLimit.Engine.Rules;
using OpenNetLimit.UI;
using OpenNetLimit.UI.ViewModels;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

[Collection(CultureSwitchingCollection.Name)]
public sealed class VersionedPathAndSignerTests
{
    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe", @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\slack\app-4.41.97\slack.exe", @"C:\Users\me\AppData\Local\slack\app-*\slack.exe")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\131.0.6778.205\chrome.exe", @"C:\Program Files\Google\Chrome\Application\*\chrome.exe")]
    [InlineData(@"C:\Tools\mytool\v2.3.4\tool.exe", @"C:\Tools\mytool\v*\tool.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_1.21.3231.0_x64__8wekyb3d8bbwe\WindowsTerminal.exe", @"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_*__8wekyb3d8bbwe\WindowsTerminal.exe")]
    public void SuggestWildcardPath_ConvertsVersionedDirectorySegments(string input, string expected)
    {
        Assert.Equal(expected, VersionedPathWildcards.SuggestWildcardPath(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Program Files\Mozilla Firefox\firefox.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe")]
    [InlineData(@"C:\app-1.2.3.exe")] // filename itself must never be wildcarded
    public void SuggestWildcardPath_ReturnsNullWhenNoVersionedDirectorySegmentExists(string? input)
    {
        Assert.Null(VersionedPathWildcards.SuggestWildcardPath(input));
    }

    [Fact]
    public void IsPathMatch_EnforcesSingleSegmentForInteriorWildcards_WhilePreservingFolderRules()
    {
        var pattern = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe";
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe", pattern));
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Users\me\AppData\Local\Discord\app-1.0.9200\Discord.exe", pattern));
        // Interior segment wildcard must NOT cross directory separators.
        Assert.False(WildcardMatcher.IsPathMatch(@"C:\Users\me\AppData\Local\Discord\app-1.0.9165\evil\Discord.exe", pattern));
        Assert.False(WildcardMatcher.IsPathMatch(@"C:\Users\me\AppData\Local\Discord\other\Discord.exe", pattern));

        // Existing recursive folder and prefix wildcard semantics remain intact.
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Games\Steam\bin\steam.exe", @"C:\Games\*"));
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Program Files\Google\Chrome\chrome.exe", @"*\chrome.exe"));
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Games\app-1\foo\", @"C:\Games\app-*\foo\*"));
        Assert.True(WildcardMatcher.IsPathMatch(@"C:\Games\app-1\foo\\bar.exe", @"C:\Games\app-*\foo\*"));
    }

    [Theory]
    [InlineData("*chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", true)]
    [InlineData("*chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe.bak", false)]
    [InlineData("*steam*", @"D:\Games\Steam\bin\cef\steamwebhelper.exe", true)]
    [InlineData("*steam*", @"D:\Games\Epic\launcher.exe", false)]
    [InlineData("*", @"C:\Tools\a.exe", true)]
    [InlineData(@"C:\Games*", @"C:\Games\Steam\steam.exe", true)]
    [InlineData(@"C:\Games*", @"C:\Games 2\Steam\steam.exe", true)]
    [InlineData(@"C:\Games*", @"D:\Games\Steam\steam.exe", false)]
    [InlineData(@"*\Discord\app-*\Discord.exe", @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe", true)]
    [InlineData(@"*\Discord\app-*\Discord.exe", @"C:\Users\me\AppData\Local\Discord\app-1\evil\Discord.exe", false)]
    [InlineData(@"*Discord\app-*", @"C:\Users\me\AppData\Local\Discord\app-1\modules\helper.exe", true)]
    public void AWildcardAtEitherEndOfAPath_CoversFolders(string pattern, string path, bool expected)
    {
        var rule = new BandwidthRule { ProcessPath = pattern };

        Assert.Equal(expected, rule.MatchesProcess("whatever", path));
    }

    [Fact]
    public async Task AuthenticodeSignerCache_GetCachedPublisher_WarmsAsynchronouslyWithoutBlocking()
    {
        var file = Path.Combine(Path.GetTempPath(), $"onl-async-sig-{Guid.NewGuid():N}.bin");
        File.WriteAllText(file, "signed-body");
        try
        {
            var gate = new TaskCompletionSource<string?>();
            var cache = new AuthenticodeSignerCache(_ => gate.Task.GetAwaiter().GetResult());

            // Cache miss returns null immediately (non-blocking) and schedules background verification.
            Assert.Null(cache.GetCachedPublisher(file));

            gate.SetResult("Discord Inc.");
            // Poll briefly for background Task.Run to populate cache.
            string? resolved = null;
            for (int i = 0; i < 40 && resolved is null; i++)
            {
                await Task.Delay(25);
                resolved = cache.GetCachedPublisher(file);
            }
            Assert.Equal("Discord Inc.", resolved);

            // Drive-relative paths like C:app.exe are rejected without invoking verifier.
            Assert.Null(cache.GetVerifiedPublisher("C:app.exe"));

            // Deleting the file clears the cached positive publisher on re-verification.
            File.Delete(file);
            Assert.Null(cache.GetVerifiedPublisher(file));
            Assert.Null(cache.GetCachedPublisher(file));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public void LimitMenu_MatchesPublisherConstrainedRules_AndQuotaStateResetsOnPublisherChange()
    {
        var path = @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe";
        var rule = new BandwidthRule
        {
            Name = "Discord",
            ProcessName = "Discord",
            ProcessPath = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe",
            PublisherFilter = "Discord Inc.",
            Action = RuleAction.Block,
            Quota = new QuotaConfig { LimitBytes = 1024 * 1024, Period = QuotaPeriod.Daily, OnExceeded = QuotaAction.Block }
        };

        Assert.Same(rule, LimitMenu.Deciding([rule], "Discord", path));
        Assert.True(LimitMenu.IsOwn(rule, "Discord", path));
        Assert.Equal(1, LimitMenu.OrderAbove([rule], "Discord", path));

        var state = new QuotaState
        {
            RuleId = rule.Id,
            ProcessName = "Discord",
            ProcessPath = rule.ProcessPath,
            PublisherFilter = "Discord Inc."
        };
        Assert.True(state.IsFor(rule));
        rule.PublisherFilter = "Other Corp";
        Assert.False(state.IsFor(rule));
    }

    [Fact]
    public void PublisherFilter_MatchesSignedPublisherAndFailsClosedOnUnsignedOrSpoofedLookalike()
    {
        var publishers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe"] = "Discord Inc.",
            [@"C:\Users\me\AppData\Local\Discord\app-1.0.9999\Discord.exe"] = null, // unsigned lookalike
            [@"C:\Users\me\AppData\Local\Discord\app-1.0.8888\Discord.exe"] = "Shady Corp"
        };

        var rule = new BandwidthRule
        {
            Name = "Discord",
            ProcessPath = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe",
            PublisherFilter = "Discord Inc.",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 256 * 1024
        };

        var engine = new RuleEngine { PublisherResolver = path => publishers.TryGetValue(path, out var p) ? p : null };
        engine.AddRule(rule);

        // Verified publisher matches.
        var matched = engine.FindMatchingRule("Discord", @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe");
        Assert.NotNull(matched);
        Assert.Equal("Discord Inc.", matched.PublisherFilter);
        Assert.True(engine.HasRuleFor("Discord", @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe"));

        // Unsigned binary at matching wildcard path fails closed.
        Assert.Null(engine.FindMatchingRule("Discord", @"C:\Users\me\AppData\Local\Discord\app-1.0.9999\Discord.exe"));
        Assert.False(engine.HasRuleFor("Discord", @"C:\Users\me\AppData\Local\Discord\app-1.0.9999\Discord.exe"));

        // Wrong publisher fails closed.
        Assert.Null(engine.FindMatchingRule("Discord", @"C:\Users\me\AppData\Local\Discord\app-1.0.8888\Discord.exe"));
    }

    [Fact]
    public void AuthenticodeSignerCache_CachesByFileIdentityAndInvalidatesOnModification()
    {
        var file = Path.Combine(Path.GetTempPath(), $"onl-sig-{Guid.NewGuid():N}.bin");
        File.WriteAllText(file, "v1");
        try
        {
            int calls = 0;
            string? currentSigner = "Discord Inc.";
            var cache = new AuthenticodeSignerCache(_ =>
            {
                calls++;
                return currentSigner;
            });

            Assert.Equal("Discord Inc.", cache.GetVerifiedPublisher(file));
            Assert.Equal("Discord Inc.", cache.GetVerifiedPublisher(file));
            Assert.Equal(1, calls);

            // Modifying file size/mtime invalidates cache immediately (prevents binary swap bypass).
            currentSigner = null;
            File.WriteAllText(file, "v2-tampered-unsigned");
            Assert.Null(cache.GetVerifiedPublisher(file));
            Assert.Equal(2, calls);

            // UNC and non-existent paths return null without invoking verifier.
            Assert.Null(cache.GetVerifiedPublisher(@"\\server\share\app.exe"));
            Assert.Null(cache.GetVerifiedPublisher(Path.Combine(Path.GetTempPath(), "nonexistent.exe")));
            Assert.Equal(2, calls);
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public void AuthenticodeSignerCache_TellsAnUncheckedFileFromAnUnsignedOne()
    {
        var file = Path.Combine(Path.GetTempPath(), $"onl-sig-{Guid.NewGuid():N}.bin");
        File.WriteAllText(file, "unsigned");
        try
        {
            var cache = new AuthenticodeSignerCache(_ => null);

            Assert.True(cache.IsUnchecked(file));
            Assert.Null(cache.GetVerifiedPublisher(file));
            Assert.False(cache.IsUnchecked(file));
            // These are never checked, so nothing would ever come of waiting.
            Assert.False(cache.IsUnchecked(@"\\server\share\app.exe"));
            Assert.False(cache.IsUnchecked(null));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AuthenticodeSignerCache_RaisesPublisherVerifiedOnBackgroundWarm_AndHandlesVerifierThrows()
    {
        var file = Path.Combine(Path.GetTempPath(), $"onl-sig-bg-{Guid.NewGuid():N}.bin");
        File.WriteAllText(file, "signed-payload");
        try
        {
            var verifiedTcs = new TaskCompletionSource<(string Path, string? Publisher)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var now = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
            var cache = new AuthenticodeSignerCache(_ => "Contoso Ltd.", () => now);
            cache.PublisherVerified += (p, pub) => verifiedTcs.TrySetResult((p, pub));

            // Cold lookup fails closed and warms asynchronously.
            Assert.Null(cache.GetCachedPublisher(file));
            var (verifiedPath, verifiedPub) = await verifiedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(file, verifiedPath);
            Assert.Equal("Contoso Ltd.", verifiedPub);
            Assert.Equal("Contoso Ltd.", cache.GetCachedPublisher(file));

            // Verifier throwing exceptions fails closed cleanly without crashing.
            var throwingCache = new AuthenticodeSignerCache(_ => throw new InvalidOperationException("boom"));
            Assert.Null(throwingCache.GetVerifiedPublisher(file));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public void BuildAddRuleBody_RejectsOverflowDownloadAndUploadKilobytes()
    {
        var err = new StringWriter();
        // 2^54 KB * 1024 would silently wrap to 0 without an upper-bound check.
        Assert.Null(Cli.BuildAddRuleBody(["--process", "app", "--download", "18014398509481984"], err));
        Assert.Contains("--download", err.ToString());

        var err2 = new StringWriter();
        // 2^53 KB * 1024 would wrap negative to long.MinValue.
        Assert.Null(Cli.BuildAddRuleBody(["--process", "app", "--upload", "9007199254740992"], err2));
        Assert.Contains("--upload", err2.ToString());

        // 0 KB/s remains valid (unlimited).
        var err3 = new StringWriter();
        var body = Cli.BuildAddRuleBody(["--process", "app", "--download", "0", "--upload", "0"], err3);
        Assert.NotNull(body);
        Assert.Equal(0L, body!["downloadBytesPerSecond"]);
        Assert.Equal(0L, body["uploadBytesPerSecond"]);
    }

    [Fact]
    public void AskGateAndAskRules_SuggestWildcardAndAttachVerifiedPublisher()
    {
        var path = @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe";
        var gate = new AskGate(publisherResolver: p => p.Equals(path, StringComparison.OrdinalIgnoreCase) ? "Discord Inc." : null);
        gate.SetEnabled(true);

        var verdict = gate.Check(1234, "Discord", path, ProcessProtection.None, loopback: false,
            IPAddress.Parse("162.159.135.233"), 443, "TCP", "discord.com", () => false);
        Assert.Equal(AskGate.Verdict.HoldAndAsk, verdict);

        var prompt = Assert.Single(gate.Status().Pending);
        Assert.Equal(@"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe", prompt.SuggestedWildcardPath);
        Assert.Equal("Discord Inc.", prompt.VerifiedPublisher);

        var rule = AskRules.RuleFor(prompt, new AskAnswer
        {
            Id = prompt.Id,
            Choice = AskChoice.Allow,
            UseWildcardPath = true
        });
        Assert.Equal(@"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe", rule.ProcessPath);
        Assert.Equal("Discord Inc.", rule.PublisherFilter);

        // When UseWildcardPath is false, exact path is used with no forced publisher constraint.
        var exactRule = AskRules.RuleFor(prompt, new AskAnswer
        {
            Id = prompt.Id,
            Choice = AskChoice.Allow,
            UseWildcardPath = false
        });
        Assert.Equal(path, exactRule.ProcessPath);
        Assert.Null(exactRule.PublisherFilter);
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Temp")]
    [InlineData(@"C:\Windows\Temp")]
    [InlineData(@"C:\Windows\SystemTemp")]
    public void ASignedUpdaterInATempFolder_IsAskedAboutOnce_AndAnyoneElseThereStillAsks(string temp)
    {
        string first = temp + @"\is-A1B2C.tmp\1.2.3\updater.exe", next = temp + @"\{9F3E}\1.2.4\updater.exe";
        string helper = temp + @"\is-J8K9L.tmp\1.2.3\helper.exe";
        string other = temp + @"\is-D4E5F.tmp\2.0\updater.exe", unsigned = temp + @"\is-G6H7I.tmp\1.2.3\updater.exe";
        string? Signer(string path) =>
            path == first || path == next || path == helper ? "Contoso VPN" : path == other ? "Shady Corp" : null;
        var engine = new RuleEngine { PublisherResolver = Signer };
        var gate = new AskGate(publisherResolver: Signer);
        gate.SetEnabled(true);
        AskGate.Verdict Run(uint processId, string path) => gate.Check(processId, "updater", path, ProcessProtection.None,
            loopback: false, IPAddress.Parse("93.184.216.34"), 443, "TCP", null, () => engine.HasRuleFor("updater", path));

        Assert.Equal(AskGate.Verdict.HoldAndAsk, Run(101, first));
        var prompt = Assert.Single(gate.Pending());
        Assert.Equal(temp + @"\*\*\updater.exe", prompt.SuggestedWildcardPath);
        var rule = AskRules.RuleFor(prompt, new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow, UseWildcardPath = true });
        Assert.Equal((temp + @"\*\*\updater.exe", "Contoso VPN"), (rule.ProcessPath, rule.PublisherFilter));
        engine.AddRule(rule);
        gate.Resolve(prompt.Id, allowOnce: false);

        Assert.Equal(AskGate.Verdict.Pass, Run(102, next));
        // Another program from the same publisher there isn't covered.
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Run(105, helper));
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Run(103, other));
        Assert.Equal(AskGate.Verdict.HoldAndAsk, Run(104, unsigned));

        // With no signature to go by there's no offer, and asking for it anyway covers only that file.
        var plain = gate.Pending().Single(p => p.ProcessPath == unsigned);
        Assert.Null(plain.SuggestedWildcardPath);
        Assert.Equal(unsigned, AskRules.RuleFor(plain,
            new AskAnswer { Id = plain.Id, Choice = AskChoice.Allow, UseWildcardPath = true }).ProcessPath);
    }

    [Fact]
    public void AnAnswer_TakesTheOtherProgramsItsRuleCoversOffTheList()
    {
        const string temp = @"C:\Windows\Temp";
        string first = temp + @"\is-A1B2C.tmp\setup.exe", second = temp + @"\is-D4E5F.tmp\setup.exe";
        string other = @"C:\Tools\chat.exe";
        string? Signer(string path) => path.StartsWith(temp, StringComparison.Ordinal) ? "Contoso VPN" : null;
        var engine = new RuleEngine { PublisherResolver = Signer };
        var gate = new AskGate(publisherResolver: Signer);
        gate.SetEnabled(true);
        foreach (var (id, path) in new[] { (201u, first), (202u, second), (203u, other) })
            gate.Check(id, Path.GetFileNameWithoutExtension(path), path, ProcessProtection.None, loopback: false,
                IPAddress.Parse("93.184.216.34"), 443, "TCP", null, () => false);

        var prompt = gate.Pending().Single(p => p.ProcessPath == first);
        engine.AddRule(AskRules.RuleFor(prompt, new AskAnswer { Id = prompt.Id, Choice = AskChoice.Allow, UseWildcardPath = true }));
        gate.Resolve(prompt.Id, allowOnce: false);
        gate.ResolveCovered((name, path) => engine.HasRuleFor(name, path));

        Assert.Equal(other, Assert.Single(gate.Pending()).ProcessPath);
    }

    [Fact]
    public void RuleDraftAndCli_RoundTripPublisherFilter_AndRuleEditorShowsWildcardButton()
    {
        var original = new BandwidthRule
        {
            Name = "Discord",
            ProcessPath = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe",
            PublisherFilter = "Discord Inc.",
            Action = RuleAction.Limit,
            DownloadBytesPerSecond = 512 * 1024
        };
        var draft = RuleDraft.From(original);
        Assert.Equal("Discord Inc.", draft.PublisherFilter);
        var built = draft.Build(original);
        Assert.Null(built.ErrorKey);
        Assert.Equal("Discord Inc.", built.Rule!.PublisherFilter);

        var err = new StringWriter();
        var body = Cli.BuildAddRuleBody(["--process", "Discord", "--download", "512", "--publisher", "Discord Inc."], err);
        Assert.NotNull(body);
        Assert.Equal("Discord Inc.", body!["publisherFilter"]);

        WpfApp.Run(() =>
        {
            var dialog = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
            try
            {
                dialog.PathBox.Text = @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe";
                Assert.Equal(System.Windows.Visibility.Visible, dialog.WildcardPathButton.Visibility);
                dialog.WildcardPathButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(@"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe", dialog.PathBox.Text);
                Assert.Equal(System.Windows.Visibility.Collapsed, dialog.WildcardPathButton.Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void TheRuleForm_NamesTheRunningProgramsAPathMatches_OrSaysNoneDo()
    {
        string[] running =
        [
            @"C:\Games\Doom\doom.exe", @"C:\Games\steam.exe", @"D:\Other\steam.exe", @"C:\Windows\System32\svchost.exe"
        ];
        Assert.Equal("Running programs it matches: doom, steam", RuleEditorDialog.PathMatches(@"C:\Games\*", running));
        Assert.Equal("No running program matches this path.", RuleEditorDialog.PathMatches(@"C:\Windows\*", running));

        // The real list of what's running has this test's own program in it.
        var own = Environment.ProcessPath!;
        WpfApp.RunAndWait(async () =>
        {
            var dialog = new RuleEditorDialog(null, _ => Task.FromResult<string?>(null));
            try
            {
                dialog.PathBox.Text = $"\"{own}\"";
                while (dialog.PathMatchText.Visibility != System.Windows.Visibility.Visible)
                    await Task.Delay(50);
                Assert.Equal($"Running programs it matches: {Path.GetFileNameWithoutExtension(own)}", dialog.PathMatchText.Text);

                dialog.PathBox.Text = string.Empty;
                Assert.Equal(System.Windows.Visibility.Collapsed, dialog.PathMatchText.Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void AskModeViewModel_UpdatesAskPending_WhenVerifiedPublisherArrivesLater()
    {
        var vm = new AskModeViewModel(_ => Task.FromResult<string?>(null), () => true, () => null);
        var promptId = Guid.NewGuid();
        int changedCount = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AskModeViewModel.AskPending))
                changedCount++;
        };

        var initialJson = System.Text.Json.JsonSerializer.Serialize(new AskStatus
        {
            Enabled = true,
            Pending =
            [
                new AskPrompt
                {
                    Id = promptId,
                    ProcessName = "Discord",
                    ProcessPath = @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe",
                    SuggestedWildcardPath = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe",
                    VerifiedPublisher = null,
                    HeldPackets = 1,
                    ProcessIds = [42]
                }
            ]
        }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });

        var enrichedJson = System.Text.Json.JsonSerializer.Serialize(new AskStatus
        {
            Enabled = true,
            Pending =
            [
                new AskPrompt
                {
                    Id = promptId,
                    ProcessName = "Discord",
                    ProcessPath = @"C:\Users\me\AppData\Local\Discord\app-1.0.9165\Discord.exe",
                    SuggestedWildcardPath = @"C:\Users\me\AppData\Local\Discord\app-*\Discord.exe",
                    VerifiedPublisher = "Discord Inc.",
                    HeldPackets = 1,
                    ProcessIds = [42]
                }
            ]
        }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });

        vm.ApplyStatusReply(initialJson);
        Assert.Equal(1, changedCount);
        Assert.Null(Assert.Single(vm.AskPending).VerifiedPublisher);

        vm.ApplyStatusReply(enrichedJson);
        Assert.Equal(2, changedCount);
        Assert.Equal("Discord Inc.", Assert.Single(vm.AskPending).VerifiedPublisher);
    }

    [Fact]
    public async Task SignerCache_OlderConcurrentVerification_DoesNotOverwriteNewerNegativeEntry()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"onl-race-{Guid.NewGuid():N}.exe");
        await File.WriteAllTextAsync(tempFile, "binary-v1");
        try
        {
            using var enteredVerify = new ManualResetEventSlim(false);
            using var releaseVerify = new ManualResetEventSlim(false);
            var cache = new AuthenticodeSignerCache(_ =>
            {
                enteredVerify.Set();
                releaseVerify.Wait(TimeSpan.FromSeconds(5));
                return "Stale Publisher";
            });

            // A thread of its own: on a busy PC a thread-pool task could wait longer than 5 seconds to start.
            var slow = new Thread(() => cache.GetVerifiedPublisher(tempFile)) { IsBackground = true };
            slow.Start();
            Assert.True(enteredVerify.Wait(TimeSpan.FromSeconds(5)));

            // Delete the file while the older verification is still in-flight, and record a newer check.
            File.Delete(tempFile);
            Assert.Null(cache.GetVerifiedPublisher(tempFile));

            releaseVerify.Set();
            slow.Join();

            // The newer negative entry must win over the older in-flight positive result.
            Assert.Null(cache.GetCachedPublisher(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
