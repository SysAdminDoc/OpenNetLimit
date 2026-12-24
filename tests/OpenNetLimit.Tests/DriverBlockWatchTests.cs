using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenNetLimit.Core.Diagnostics;
using OpenNetLimit.Service.Control;
using Xunit;

namespace OpenNetLimit.Tests;

public class DriverBlockWatchTests
{
    internal const string DriverPolicyAudit = "{784c4414-79f4-4c32-a6a5-f0fb42a51d0d}";
    private static readonly DateTime Logged = new(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>The event Windows logs about our driver while the Windows Driver Policy only watches.</summary>
    internal static IReadOnlyList<DriverBlockEvent> Planned(string time = "2026-12-20T08:00:00.0000000Z") =>
        DriverBlockEventsTests.Recorded(DriverBlockEventsTests.PolicyEvent(DriverBlockEvents.Audited, DriverPolicyAudit,
            "Microsoft Windows Cross Certificates for Code Integrity Exceptions Audit Policy", time: time));

    internal static DriverBlockWatch Watch(Func<IReadOnlyList<DriverBlockEvent>> log, ILogger? logger = null, TimeSpan? interval = null) =>
        new(logger ?? NullLogger.Instance, _ => Task.FromResult(log()), () => DriverBlockEventsTests.OurDriver)
        {
            EventDelay = TimeSpan.Zero,
            Interval = interval ?? TimeSpan.FromDays(1)
        };

    [Fact]
    public async Task ALoggedWarning_IsKept_AndSaidOnce()
    {
        var log = Planned();
        var logger = new ListLogger();
        var watch = Watch(() => log, logger);
        Assert.Null(watch.WarnedAt);

        await watch.CheckAsync(CancellationToken.None);
        Assert.Equal(Logged, watch.WarnedAt);

        log = Planned("2026-12-21T08:00:00.0000000Z");
        await watch.CheckAsync(CancellationToken.None);
        Assert.Equal(Logged.AddDays(1), watch.WarnedAt);

        // Windows logs it when the driver loads. On a PC that stays on it's old news, not settled.
        log = [];
        await watch.CheckAsync(CancellationToken.None);
        Assert.Equal(Logged.AddDays(1), watch.WarnedAt);

        var line = Assert.Single(logger.Lines);
        Assert.Equal((LogLevel.Warning, DriverBlockEvents.PlannedBlockText), line);
    }

    [Fact]
    public async Task ALogThatCantBeRead_IsNoWarning_AndTheNextLookTriesAgain()
    {
        var works = false;
        var watch = Watch(() => works ? Planned() : throw new InvalidOperationException("The log is off."));

        await watch.CheckAsync(CancellationToken.None);
        Assert.Null(watch.WarnedAt);

        works = true;
        await watch.CheckAsync(CancellationToken.None);
        Assert.Equal(Logged, watch.WarnedAt);
    }

    [Fact]
    public async Task RunAsync_LooksAfterEachEngineStart_AndOnceEveryInterval()
    {
        using var stop = new CancellationTokenSource();
        using var looked = new SemaphoreSlim(0);
        var watch = Watch(() => { looked.Release(); return []; });
        var running = watch.RunAsync(stop.Token);

        Assert.False(await looked.WaitAsync(TimeSpan.FromMilliseconds(200)), "It looked before the engine started.");
        watch.EngineStarted();
        Assert.True(await looked.WaitAsync(TimeSpan.FromSeconds(20)));
        watch.EngineStarted();
        Assert.True(await looked.WaitAsync(TimeSpan.FromSeconds(20)));
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(20));

        using var stopDaily = new CancellationTokenSource();
        var daily = Watch(() => { looked.Release(); return []; }, interval: TimeSpan.FromMilliseconds(20)).RunAsync(stopDaily.Token);
        for (int i = 0; i < 3; i++)
            Assert.True(await looked.WaitAsync(TimeSpan.FromSeconds(20)));
        await stopDaily.CancelAsync();
        await daily.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel, string)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
