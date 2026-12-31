using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.CLI;

/// <summary>
/// <c>onl api-key</c> and <c>onl virustotal-key</c>, with <c>set</c> and <c>clear</c>. The key goes
/// to the service over the local pipe, which takes it only from an administrator, and the service
/// keeps it where only it can read it. It's never taken on the command line, where any program can
/// read it.
/// </summary>
internal static class ApiKeyCommand
{
    /// <summary>One of the keys the service keeps.</summary>
    /// <param name="Command">What <c>onl</c> calls it.</param>
    /// <param name="Name">What messages call it.</param>
    /// <param name="PipeName">What the pipe's SET_ and CLEAR_ commands call it.</param>
    /// <param name="CanGenerate">Whether <c>--generate</c> can make one, which it can't for another company's key.</param>
    internal sealed record SavedKey(string Command, string Name, string PipeName, bool CanGenerate)
    {
        public string Usage => $"Usage: onl {Command} set{(CanGenerate ? " [--generate]" : string.Empty)} | onl {Command} clear";

        public string AdminHint =>
            $"Setting or clearing the {Name} needs administrator rights. Run onl from an Administrator terminal.";
    }

    internal static readonly SavedKey Rest = new("api-key", "API key", "API_KEY", CanGenerate: true);
    internal static readonly SavedKey VirusTotal = new("virustotal-key", "VirusTotal key", "VIRUSTOTAL_KEY", CanGenerate: false);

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

    internal static Task<int> RunAsync(string[] args, Terminal terminal,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct = default) =>
        RunAsync(Rest, args, terminal, sendPipe, ct);

    internal static async Task<int> RunAsync(SavedKey kind, string[] args, Terminal terminal,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct = default)
    {
        var verb = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
        bool generate = kind.CanGenerate && verb == "set" && args is [_, var option] && option.Equals("--generate", StringComparison.OrdinalIgnoreCase);
        if (args.Length > 1 && !generate)
        {
            // Not repeated back: it can be the key itself.
            if (verb == "set")
                terminal.Error.WriteLine("Error: a key isn't taken on the command line, where any program can read it. Pipe it in, or type it at the prompt.");
            terminal.Error.WriteLine(kind.Usage);
            return 1;
        }
        string command;
        string? generated = null;
        switch (verb)
        {
            case "set":
                var key = generate ? generated = NewKey() : ReadKey(kind, terminal);
                if (key is null)
                    return 1;
                command = $"SET_{kind.PipeName} " + JsonSerializer.Serialize(new Dictionary<string, string> { ["key"] = key });
                break;
            case "clear":
                command = $"CLEAR_{kind.PipeName}";
                break;
            default:
                terminal.Error.WriteLine(kind.Usage);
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
                ? kind.AdminHint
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

    internal const string SwitchUsage = "Usage: onl api on | onl api off";

    /// <summary>
    /// <c>onl api on|off</c>: turns the REST API on or off, from now on and after restarts. Over the
    /// pipe, so it works with the API off, and only from an administrator.
    /// </summary>
    internal static async Task<int> RunSwitchAsync(string[] args, TextWriter output, TextWriter error,
        Func<string, CancellationToken, Task<(bool Succeeded, string Body)>> sendPipe, CancellationToken ct = default)
    {
        bool? on = args is [var verb] ? verb.ToLowerInvariant() switch { "on" => true, "off" => false, _ => null } : null;
        if (on is null)
        {
            error.WriteLine(SwitchUsage);
            return 1;
        }

        (bool Succeeded, string Body) reply;
        try
        {
            reply = await sendPipe("SET_REST_API " + JsonSerializer.Serialize(new Dictionary<string, bool> { ["on"] = on.Value }), ct);
        }
        catch (Exception ex) when (LocalPipeTransport.IsUnreachable(ex))
        {
            error.WriteLine($"Error: couldn't reach the OpenNetLimit service on this PC. {ex.Message}");
            return 1;
        }
        catch (NotTheServiceException ex)
        {
            error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        if (!reply.Succeeded)
        {
            error.WriteLine(LocalPipeTransport.IsAdminRefusal(reply.Body)
                ? "Turning the REST API on or off needs administrator rights. Run onl from an Administrator terminal."
                : $"Error: {Field(reply.Body, "error") ?? reply.Body}");
            return 1;
        }
        output.WriteLine(Field(reply.Body, "message") ?? "Done.");
        return 0;
    }

    /// <summary>32 random bytes as hex, which travels in a header as it is.</summary>
    internal static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The key piped in, or typed twice at a prompt that doesn't show it. Null, with why on stderr, when there's none.</summary>
    private static string? ReadKey(SavedKey kind, Terminal terminal)
    {
        string? key;
        if (terminal.InputRedirected)
        {
            key = terminal.In.ReadToEnd().Trim();
        }
        else
        {
            key = terminal.ReadHidden($"{kind.Name}: ")?.Trim();
            if (!string.IsNullOrEmpty(key) && terminal.ReadHidden("Type it again: ")?.Trim() != key)
            {
                terminal.Error.WriteLine("Error: the two keys don't match. Nothing was changed.");
                return null;
            }
        }
        if (string.IsNullOrEmpty(key))
        {
            terminal.Error.WriteLine(kind.CanGenerate
                ? "Error: no key given. Pipe one in, type one at the prompt, or use --generate."
                : "Error: no key given. Pipe one in, or type one at the prompt.");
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
