using OpenNetLimit.Core.Models;
using OpenNetLimit.Engine.Rules;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The Rules tab's undo puts a deleted rule back with its id, checked against the rule as it
/// was. A rule saved before a check existed (on svchost by its path, or on a networking service)
/// passes only that way, so a restart between the delete and the undo must not lose what it was.
/// </summary>
public sealed class RuleUndoAcrossRestartTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"onl-undo-{Guid.NewGuid():N}");
    private string RulesPath => Path.Combine(_folder, "rules.json");

    public RuleUndoAcrossRestartTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("""{"processName":"svchost","processPath":"C:\\Windows\\System32\\svchost.exe"}""")]
    [InlineData("""{"serviceName":"SharedAccess"}""")]
    [InlineData("""{"serviceName":"hns"}""")]
    public void AnOldRuleDeletedBeforeARestart_CanStillBeUndone(string target)
    {
        var id = Guid.NewGuid();
        var removed = DeleteAndRestart(id, target);
        var restarted = new RuleEngine();
        restarted.LoadRules(RulesPath);

        restarted.AddRule(removed);

        Assert.Equal(id, Assert.Single(restarted.GetAllRules()).Id);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(-11)]
    public void AnOldRuleDeletedLongerAgoThanAFewMinutes_IsCheckedLikeANewOneAfterARestart(int minutesLater)
    {
        var id = Guid.NewGuid();
        var deletedAt = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var removed = DeleteAndRestart(id, """{"serviceName":"SharedAccess"}""", () => deletedAt);
        // Later than the window, or the clock set back as far.
        var restarted = new RuleEngine { UtcNow = () => deletedAt + TimeSpan.FromMinutes(minutesLater) };
        restarted.LoadRules(RulesPath);

        Assert.Throws<ArgumentException>(() => restarted.AddRule(removed));
        Assert.Empty(restarted.GetAllRules());
    }

    [Fact]
    public void TheRulesRemovedLately_AreKeptBesideTheRules_OnlyWhileThereAreSome()
    {
        var id = Guid.NewGuid();
        var removed = DeleteAndRestart(id, """{"processName":"chrome"}""");
        var removedPath = RuleEngine.RemovedRulesPath(RulesPath);
        Assert.Equal(Path.Combine(_folder, "rules.removed.json"), removedPath);
        Assert.True(File.Exists(removedPath));

        var restarted = new RuleEngine();
        restarted.LoadRules(RulesPath);
        restarted.AddRule(removed);
        restarted.SaveRules(RulesPath);

        Assert.False(File.Exists(removedPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
    }

    [Fact]
    public void ManyOldRulesDeletedTogetherBeforeARestart_CanAllStillBeUndone()
    {
        var rules = string.Join(',', Enumerable.Range(0, 100).Select(i => $$"""{"id":"{{Guid.NewGuid()}}","serviceName":"SharedAccess","name":"r{{i}}"}"""));
        File.WriteAllText(RulesPath, $$"""{"version":1,"rules":[{{rules}}]}""");
        var engine = new RuleEngine();
        engine.LoadRules(RulesPath);
        var removed = engine.GetAllRules().Select(r => r.Clone()).ToList();
        engine.RemoveRules(removed.Select(r => r.Id).ToList());
        engine.SaveRules(RulesPath);

        var restarted = new RuleEngine();
        restarted.LoadRules(RulesPath);
        removed.ForEach(restarted.AddRule);

        Assert.Equal(removed.Select(r => r.Id), restarted.GetAllRules().Select(r => r.Id));
    }

    [Fact]
    public void AnUnreadableListOfRemovedRules_StillLetsTheRulesLoad()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(RulesPath, $$"""{"version":1,"rules":[{"id":"{{id}}","processName":"chrome"}]}""");
        File.WriteAllText(RuleEngine.RemovedRulesPath(RulesPath), "{ not json");
        var engine = new RuleEngine();

        engine.LoadRules(RulesPath);

        Assert.Equal(id, Assert.Single(engine.GetAllRules()).Id);
    }

    private BandwidthRule DeleteAndRestart(Guid id, string target, Func<DateTime>? utcNow = null)
    {
        // rules.json loads unchecked, which is how a rule from before a check gets in.
        File.WriteAllText(RulesPath, $$"""{"version":1,"rules":[{"id":"{{id}}",{{target[1..^1]}},"downloadBytesPerSecond":1024}]}""");
        var engine = new RuleEngine { UtcNow = utcNow ?? (() => DateTime.UtcNow) };
        engine.LoadRules(RulesPath);
        var removed = engine.GetRule(id)!;
        engine.RemoveRule(id);
        engine.SaveRules(RulesPath);
        return removed;
    }
}
