using System.IO.Pipes;
using System.Security.Principal;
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
        using var client = new PipeClient(pipeName, TestAccount.Trusts);

        Assert.True(await client.ConnectAsync());
        var reply = await client.SendCommandAsync("STATUS", TimeSpan.FromMilliseconds(300));

        Assert.Null(reply);
        Assert.Equal(ConnectionState.Disconnected, client.State);
        stop.Cancel();
        await serverTask;
    }

    [Fact]
    public async Task TheApp_LetsTheServiceIdentifyIt_ButNotActAsIt()
    {
        // A program holding the pipe's name while the service was stopped could act as an elevated
        // app it impersonated. Identification lets the other end read who it is and nothing more.
        var pipeName = $"OpenNetLimit-UiTest-{Guid.NewGuid():N}";
        var serving = AnswerWithTheClientsImpersonationLevel(pipeName);
        using var client = new PipeClient(pipeName, TestAccount.Trusts);

        Assert.True(await client.ConnectAsync());
        var reply = await client.SendCommandAsync("STATUS", TimeSpan.FromSeconds(10));

        Assert.Equal(nameof(TokenImpersonationLevel.Identification), reply);
        await serving;
    }

    /// <summary>
    /// A stand-in service that reads one line, then answers with how far the client let it act as
    /// the client: the level of the token it gets by impersonating it.
    /// </summary>
    internal static Task AnswerWithTheClientsImpersonationLevel(string pipeName)
    {
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        return Task.Run(async () =>
        {
            using (server)
            {
                await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(server, utf8, leaveOpen: true);
                using var writer = new StreamWriter(server, utf8, leaveOpen: true) { AutoFlush = true };
                await reader.ReadLineAsync();
                // Loaded first: at Identification the thread can't read anything from disk while it
                // acts as the client, and a failed assembly load stays failed for the whole run.
                using (var self = WindowsIdentity.GetCurrent(TokenAccessLevels.Query))
                    _ = self.ImpersonationLevel;
                var level = TokenImpersonationLevel.None;
                server.RunAsClient(() =>
                {
                    using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                    level = identity.ImpersonationLevel;
                });
                await writer.WriteLineAsync(level.ToString());
            }
        });
    }

    [Fact]
    public async Task AProgramHoldingTheServicesPipeName_IsSentNothing_AndNamed()
    {
        using var squatter = new PipeSquatter();
        using var client = new PipeClient(squatter.Name);

        Assert.False(await client.ConnectAsync());

        Assert.Equal(ConnectionState.Error, client.State);
        Assert.Null(await client.SendCommandAsync("STATUS"));
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.NotNull(client.Impostor);
        Assert.Equal(self.ProcessName, client.Impostor.ProgramName);
        Assert.Equal((uint)self.Id, client.Impostor.ProcessId);
        Assert.Contains("nothing was sent to it", client.LastError);
        // The client has hung up by now, so this is all it ever sent.
        Assert.Empty(await squatter.Received.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task OnceTheServiceHasItsNameBack_TheAppConnects()
    {
        var squatter = new PipeSquatter();
        using var client = new PipeClient(squatter.Name, _ => false);
        Assert.False(await client.ConnectAsync());
        Assert.NotNull(client.Impostor);
        squatter.Dispose();

        // Nobody serves the name now: that's a stopped service again, not an impostor.
        Assert.False(await client.ConnectAsync());

        Assert.Null(client.Impostor);
        Assert.Equal("Service not running", client.LastError);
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
