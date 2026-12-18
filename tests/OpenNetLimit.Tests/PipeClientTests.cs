using System.IO.Pipes;
using System.Text;
using OpenNetLimit.UI.Services;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>The app's pipe to the service, against a stand-in service on a pipe of its own.</summary>
public sealed class PipeClientTests
{
    [Fact]
    public async Task ServiceThatNeverAnswers_CountsAsGone_SoTheAppReconnects()
    {
        var pipeName = $"OpenNetLimit-UiTest-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var stop = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
            _ = await reader.ReadLineAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException)
            {
                // The test is done waiting.
            }
        });
        using var client = new PipeClient(pipeName);

        Assert.True(await client.ConnectAsync());
        var reply = await client.SendCommandAsync("STATUS", TimeSpan.FromMilliseconds(300));

        Assert.Null(reply);
        Assert.Equal(ConnectionState.Disconnected, client.State);
        stop.Cancel();
        await serverTask;
    }

    [Fact]
    public void ReplyTimeout_GivesSlowCommandsLonger()
    {
        Assert.Equal(PipeClient.DefaultReplyTimeout, PipeClient.ReplyTimeoutFor("SNAPSHOT"));
        Assert.Equal(PipeClient.DefaultReplyTimeout, PipeClient.ReplyTimeoutFor("RULES"));
        Assert.Equal(PipeClient.SlowReplyTimeout, PipeClient.ReplyTimeoutFor("PAUSE {\"stayPaused\":false}"));
        Assert.Equal(PipeClient.SlowReplyTimeout, PipeClient.ReplyTimeoutFor("RESUME"));
        Assert.Equal(PipeClient.SlowReplyTimeout, PipeClient.ReplyTimeoutFor("STATS_DAILY steam"));
    }
}
