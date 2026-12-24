using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.CLI;

/// <summary>
/// <c>onl api-key set</c> and <c>onl api-key clear</c>. The key goes to the service over the
/// local pipe, which takes it only from an administrator, and the service keeps it where only it
/// can read it. It's never taken on the command line, where any program can read it.
/// </summary>
internal static class ApiKeyCommand
{
    internal const string Usage = "Usage: onl api-key set [--generate] | onl api-key clear";

    internal const string AdminHint =
        "Setting or clearing the API key needs administrator rights. Run onl from an Administrator terminal.";

    /// <summary>Where the key comes from and where the answers go. Tests fill it in.</summary>
    internal sealed class Terminal
    {
        public required TextWriter Out { get; init; }
        public required TextWriter Error { get; init; }

        /// <summary>Whether a key is piped in, read in full from <see cref="In"/>.</summary>
        public required bool InputRedirected { get; init; }

        public required TextReader In { get; init; }

        /// <summary>Asks for a line without showing what's typed.</summary>
        public required Func<string, string?> ReadHidden { get; init; }

        public static Terminal FromConsole() => new()
        {
            Out = System.Console.Out,
            Error = System.Console.Error,
            InputRedirected = System.Console.IsInputRedirected,
            In = System.Console.In,
            ReadHidden = ReadHiddenLine
        };
    }

    internal static async Task<int> RunAsync(string[] args, Terminal terminal,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct = default)
    {
        var verb = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
        string command;
        string? generated = null;
        switch (verb)
        {
            case "set":
                bool generate = args.Contains("--generate", StringComparer.OrdinalIgnoreCase);
                var key = generate ? generated = NewKey() : ReadKey(terminal);
                if (key is null)
                    return 1;
                command = "SET_API_KEY " + JsonSerializer.Serialize(new Dictionary<string, string> { ["key"] = key });
                break;
            case "clear":
                command = "CLEAR_API_KEY";
                break;
            default:
                terminal.Error.WriteLine(Usage);
                return 1;
        }

        (bool Succeeded, string Body) reply;
        try
        {
            reply = await sendPipe(command, ct);
        }
        catch (Exception ex) when (LocalPipeTransport.IsUnreachable(ex))
        {
            terminal.Error.WriteLine($"Error: couldn't reach the OpenNetLimit service on this PC. {ex.Message}");
            return 1;
        }
        catch (NotTheServiceException ex)
        {
            terminal.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        if (!reply.Succeeded)
        {
            terminal.Error.WriteLine(LocalPipeTransport.IsAdminRefusal(reply.Body)
                ? AdminHint
                : $"Error: {Field(reply.Body, "error") ?? reply.Body}");
            return 1;
        }

        var message = Field(reply.Body, "message") ?? "Done.";
        if (generated is null)
        {
            terminal.Out.WriteLine(message);
            return 0;
        }
        // Only the key on stdout, so a script can capture it.
        terminal.Out.WriteLine(generated);
        terminal.Error.WriteLine("That's the new key, shown this once. Give it to your scripts in OPENNETLIMIT_API_KEY.");
        terminal.Error.WriteLine(message);
        return 0;
    }

    /// <summary>32 random bytes as hex, which travels in a header as it is.</summary>
    internal static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The key piped in, or typed twice at a prompt that doesn't show it. Null, with why on stderr, when there's none.</summary>
    private static string? ReadKey(Terminal terminal)
    {
        string? key;
        if (terminal.InputRedirected)
        {
            key = terminal.In.ReadToEnd().Trim();
        }
        else
        {
            key = terminal.ReadHidden("API key: ")?.Trim();
            if (!string.IsNullOrEmpty(key) && terminal.ReadHidden("Type it again: ")?.Trim() != key)
            {
                terminal.Error.WriteLine("Error: the two keys don't match. Nothing was changed.");
                return null;
            }
        }
        if (string.IsNullOrEmpty(key))
        {
            terminal.Error.WriteLine("Error: no key given. Pipe one in, type one at the prompt, or use --generate.");
            return null;
        }
        return key;
    }

    private static string? ReadHiddenLine(string prompt)
    {
        System.Console.Error.Write(prompt);
        var line = new StringBuilder();
        while (true)
        {
            var key = System.Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (line.Length > 0)
                    line.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                line.Append(key.KeyChar);
            }
        }
        System.Console.Error.WriteLine();
        return line.ToString();
    }

    private static string? Field(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
