using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenNetLimit.Core.IPC;
using Xunit;
using Cli = OpenNetLimit.CLI.Program;

namespace OpenNetLimit.Tests;

/// <summary>onl sends the API key over REST to the service and to no other program on its port.</summary>
public sealed class RestServerCheckTests
{
    private const string Key = "a-key-nobody-else-may-see";
    private const uint WindowsWebServer = 4;
    private static readonly UrlReservation Reserved = new("http://127.0.0.1:47719/", "D:(A;;GX;;;SY)(A;;GX;;;BA)");

    [Fact]
    public async Task AnotherProgramOnThePort_GetsNoKey_AndIsNamed()
    {
        using var listener = new KeyListener();
        using var client = Cli.CreateClient(listener.Url, Key, throughTunnel: false);

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => OpenNetLimit.CLI.LocalPipeTransport.SendAsync(
            client, listener.Url, pipeAllowed: false, HttpMethod.Get, "/api/v1/rules", null,
            (_, _) => throw new InvalidOperationException("The pipe isn't for a caller with a key.")));

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Contains($"{self.ProcessName} (process {self.Id})", thrown.Message);
        Assert.Contains(listener.Port.ToString(), thrown.Message);
        Assert.Empty(await listener.Received.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // The test's own listener stands in for Windows' web server, which the service listens through.
    [Theory]
    [InlineData("D:(A;;GX;;;SY)(A;;GX;;;BA)", true)]
    [InlineData("D:(A;;GX;;;SY)(A;;GX;;;WD)", false)] // everyone may listen there
    [InlineData(null, false)] // nobody reserved it, so every program may
    public async Task TheKeyGoesToWindowsWebServer_OnlyOnAPortKeptForTheService(string? sddl, bool sent)
    {
        using var listener = new KeyListener();
        UrlReservation[] reservations = sddl is null ? [] : [new($"http://127.0.0.1:{listener.Port}/", sddl)];
        using var client = Cli.CreateClient(listener.Url, Key, throughTunnel: false, (connection, scheme) =>
            RestServerCheck.RequireTheService(connection, scheme, _ => WindowsWebServer, () => reservations));

        var failure = await Record.ExceptionAsync(() => client.GetAsync(listener.Url + "/api/v1/rules"));

        Assert.Equal(sent, failure is null);
        Assert.Equal(sent, Encoding.ASCII.GetString(await listener.Received.WaitAsync(TimeSpan.FromSeconds(10))).Contains(Key));
        if (!sent)
            Assert.IsType<NotTheServiceException>(failure!.InnerException);
    }

    [Theory]
    [InlineData("http://+:47719/", "D:(A;;GX;;;WD)", false)] // takes the requests before the service's own address does
    [InlineData("http://127.0.0.1:47719:127.0.0.1/api/", "D:(A;;GX;;;BU)", false)]
    [InlineData("http://+:80/Temporary_Listen_Addresses/", "D:(A;;GX;;;WD)", true)] // another port
    public void OneReservationThatLetsOthersIn_IsEnoughToKeepTheKeyBack(string url, string sddl, bool keptOff)
    {
        Assert.Equal(keptOff, UrlReservations.KeepOthersOff([Reserved, new(url, sddl)], "http", 47719));
    }

    [Fact]
    public void WindowsOwnReservations_CanBeRead()
    {
        // Every Windows has this one, for the programs of anyone signed in.
        Assert.Contains(UrlReservations.Read(), r => r.Url.StartsWith("http://+:80/Temporary_Listen_Addresses/")
            && r.Sddl.Contains("WD"));
    }

    [Fact]
    public void AProgramListeningThroughWindowsWebServer_IsFoundByItsAddress_InAnyLanguage()
    {
        const string state = """

            Momentaufnahme des HTTP-Dienststatus (Anforderungswarteschlangenansicht):
            -----------------------------------------------------

            Name der Anforderungswarteschlange: Die Anforderungswarteschlange ist unbenannt.
                Version: 2.0
                Prozesse:
                    ID: 812, Image: C:\Program Files\OpenNetLimit\service\OpenNetLimit.Service.exe
                URL-Gruppen:
                        Registrierte URLs:
                            HTTP://127.0.0.1:47719:127.0.0.1/
            Name der Anforderungswarteschlange: Die Anforderungswarteschlange ist unbenannt.
                Prozesse:
                    ID: 69724, Image: C:\Users\Someone\Down loads\squatter.exe
                        Registrierte URLs:
                            HTTP://127.0.0.1:47719:127.0.0.1/API/V1/
            """;

        Assert.Equal(("squatter", 69724u), RestServerCheck.ProgramOnPort(state, 47719));
        Assert.Null(RestServerCheck.ProgramOnPort(state, 4771));
    }

    /// <summary>A program on some port of this PC that answers its first caller and keeps what it's sent.</summary>
    private sealed class KeyListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public int Port { get; }

        public string Url => $"http://127.0.0.1:{Port}";

        public Task<byte[]> Received { get; }

        public KeyListener()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Received = Task.Run(async () =>
            {
                using var caller = await _listener.AcceptTcpClientAsync();
                var buffer = new byte[4096];
                var read = 0;
                try
                {
                    read = await caller.GetStream().ReadAsync(buffer);
                    await caller.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
                catch (IOException)
                {
                    // The caller hung up without sending anything.
                }
                return buffer[..read];
            });
        }

        public void Dispose() => _listener.Dispose();
    }
}
