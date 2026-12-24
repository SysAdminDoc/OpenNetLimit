using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenNetLimit.Core.Models;

/// <summary>What's wrong with ports as someone wrote them.</summary>
public enum PortFilterProblem
{
    None,
    /// <summary>Nothing where a port belongs: an empty filter, or a comma with nothing beside it.</summary>
    Missing,
    NotAPort,
    OutOfRange,
    /// <summary>A range with its higher port first, which would cover nothing.</summary>
    Backwards
}

/// <summary>
/// The remote ports a rule covers: one (443), a range (27015-27050), or a list of both
/// (80, 443, 8000-8100). It's read once, when the rule is made or loaded, so <see cref="Contains"/>
/// costs a packet a few comparisons and no memory. It never changes, so copies of a rule share it.
/// </summary>
[JsonConverter(typeof(PortFilterJsonConverter))]
public sealed class PortFilter : IEquatable<PortFilter>
{
    private readonly record struct Ports(int First, int Last);

    /// <summary>Lowest first, with a gap between each and the next. Empty when the text couldn't be read.</summary>
    private readonly Ports[] _ports;

    private PortFilter(string text, Ports[] ports, PortFilterProblem problem = PortFilterProblem.None, string wrongPart = "")
    {
        Text = text;
        _ports = ports;
        Problem = problem;
        WrongPart = wrongPart;
    }

    /// <summary>The ports in the order they were written, like "80, 443, 8000-8100", or the text as it came when it can't be read.</summary>
    public string Text { get; }

    /// <summary>Why the text can't be read. Such a filter covers no port.</summary>
    public PortFilterProblem Problem { get; }

    /// <summary>The part of the text that's wrong.</summary>
    public string WrongPart { get; }

    /// <summary>What's wrong, in words, or null.</summary>
    public string? Error => Problem switch
    {
        PortFilterProblem.None => null,
        PortFilterProblem.Missing when string.IsNullOrWhiteSpace(Text) => "The port filter is empty.",
        PortFilterProblem.Missing => $"\"{Text}\" has a comma with no port beside it.",
        PortFilterProblem.OutOfRange => $"Port {WrongPart} doesn't exist. Ports go from 1 to 65535.",
        PortFilterProblem.Backwards => $"The port range {WrongPart} is backwards. The lower port goes first.",
        _ => $"\"{WrongPart}\" isn't a port. Use one like 443, a range like 27015-27050, or a list like 80, 443, 8000-8100."
    };

    /// <summary>
    /// The one number the text is, or null for a range or a list. Files and API clients from before
    /// there were lists use a number, so one port is still written as one, a wrong one included.
    /// </summary>
    public int? Number => int.TryParse(Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    [return: NotNullIfNotNull(nameof(port))]
    public static implicit operator PortFilter?(int? port) =>
        port is { } number ? Parse(number.ToString(CultureInfo.InvariantCulture)) : null;

    /// <summary>Reads ports as people write them. One it can't read says so in <see cref="Problem"/>.</summary>
    public static PortFilter Parse(string text)
    {
        var parts = text.Split(',');
        var ports = new Ports[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0)
                return Wrong(PortFilterProblem.Missing, part);
            int dash = part.IndexOf('-');
            var first = (dash < 0 ? part : part[..dash]).Trim();
            var last = dash < 0 ? first : part[(dash + 1)..].Trim();
            if (!IsNumber(first) || !IsNumber(last))
                return Wrong(PortFilterProblem.NotAPort, part);
            if (!IsPort(first, out int from))
                return Wrong(PortFilterProblem.OutOfRange, first);
            if (!IsPort(last, out int to))
                return Wrong(PortFilterProblem.OutOfRange, last);
            if (from > to)
                return Wrong(PortFilterProblem.Backwards, part);
            ports[i] = new Ports(from, to);
        }
        return new PortFilter(
            string.Join(", ", ports.Select(p => p.First == p.Last
                ? p.First.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{p.First}-{p.Last}"))),
            Joined(ports));

        PortFilter Wrong(PortFilterProblem problem, string part) => new(text, [], problem, part);
        static bool IsNumber(string number) => number.Length > 0 && number.All(char.IsAsciiDigit);
        // Too many digits for an int is only a port that's far too high.
        static bool IsPort(string number, out int port) =>
            int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
    }

    /// <summary>The same ports lowest first, with the ones that overlap or follow on made one.</summary>
    private static Ports[] Joined(Ports[] ports)
    {
        var joined = new List<Ports>(ports.Length);
        foreach (var next in ports.OrderBy(p => p.First))
        {
            if (joined.Count > 0 && next.First <= joined[^1].Last + 1)
                joined[^1] = joined[^1] with { Last = Math.Max(joined[^1].Last, next.Last) };
            else
                joined.Add(next);
        }
        return [.. joined];
    }

    /// <summary>Whether the filter covers <paramref name="port"/>. Called for every packet of a rule's program.</summary>
    public bool Contains(int port) => IndexOf(port) >= 0;

    /// <summary>Whether every port <paramref name="other"/> covers is covered here too.</summary>
    public bool Covers(PortFilter other)
    {
        if (Equals(other))
            return true;
        foreach (var ports in other._ports)
        {
            int index = IndexOf(ports.First);
            if (index < 0 || _ports[index].Last < ports.Last)
                return false;
        }
        return other._ports.Length > 0;
    }

    private int IndexOf(int port)
    {
        int low = 0, high = _ports.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (port < _ports[middle].First)
                high = middle - 1;
            else if (port > _ports[middle].Last)
                low = middle + 1;
            else
                return middle;
        }
        return -1;
    }

    public bool Equals(PortFilter? other) => other is not null && Text == other.Text;
    public override bool Equals(object? obj) => Equals(obj as PortFilter);
    public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => Text;
}

/// <summary>
/// One port is a JSON number, as it always was, and anything else is text. Text that isn't ports is
/// read too, so one bad rule in rules.json doesn't keep the others from loading. Whoever takes a new
/// rule checks <see cref="PortFilter.Problem"/>.
/// </summary>
internal sealed class PortFilterJsonConverter : JsonConverter<PortFilter>
{
    public override PortFilter Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number when reader.TryGetInt32(out int port) => PortFilter.Parse(port.ToString(CultureInfo.InvariantCulture)),
        JsonTokenType.String => PortFilter.Parse(reader.GetString()!),
        _ => throw new JsonException("A port filter is a number like 443, or text like \"80, 443, 8000-8100\".")
    };

    public override void Write(Utf8JsonWriter writer, PortFilter value, JsonSerializerOptions options)
    {
        if (value.Number is { } port)
            writer.WriteNumberValue(port);
        else
            writer.WriteStringValue(value.Text);
    }
}
