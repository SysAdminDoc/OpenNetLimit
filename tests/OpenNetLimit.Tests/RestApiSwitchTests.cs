using OpenNetLimit.Service.API;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class RestApiSwitchTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "onl-api-switch-" + Guid.NewGuid().ToString("N"));

    private string OffMarker => Path.Combine(_dataDir, "api-off");

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
            Directory.Delete(_dataDir, recursive: true);
    }

    [Fact]
    public async Task TurnedOff_TheListenerStopsAtOnce_AndStaysOffAfterARestart_UntilOnStartsItAgain_AndTheVariableAlwaysWins()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = new RestApiSwitch(OffMarker, offByEnvironment: false);
        Assert.True(service.On);
        var listening = service.WhileOn;
        Assert.True(service.WhenOnAsync(ct).IsCompleted);

        Assert.Contains("stays off after restarts", service.Set(false));
        Assert.True(listening.IsCancellationRequested);
        Assert.False(service.On);
        var turnedOn = service.WhenOnAsync(ct);
        Assert.False(turnedOn.IsCompleted);

        var afterARestart = new RestApiSwitch(OffMarker, offByEnvironment: false);
        Assert.False(afterARestart.On);
        Assert.True(afterARestart.WhileOn.IsCancellationRequested);

        Assert.Equal("The REST API is on.", service.Set(true));
        await turnedOn.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(service.WhileOn.IsCancellationRequested);
        Assert.True(new RestApiSwitch(OffMarker, offByEnvironment: false).On);

        var offByVariable = new RestApiSwitch(OffMarker, offByEnvironment: true);
        Assert.Contains("OPENNETLIMIT_API_DISABLED", offByVariable.Set(true));
        Assert.False(offByVariable.On);
        Assert.False(offByVariable.WhenOnAsync(ct).IsCompleted);
    }
}
