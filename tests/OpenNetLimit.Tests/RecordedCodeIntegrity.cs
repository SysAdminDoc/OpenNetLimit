using System.Globalization;
using System.Xml.Linq;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// What a Windows 11 PC on build 26300 holds about Code Integrity, read on 2026-12-24.
/// code-integrity-events.xml is what <c>wevtutil qe /f:xml /e:Events</c> printed there, with only
/// the PC's name replaced. That log had no event 3033, 3076 or 3077, so <see cref="Event"/> builds
/// those from the field lists that PC's own Code Integrity provider declares for them
/// (code-integrity-templates.xml), around the system part of its recorded event 3004.
/// </summary>
internal static class RecordedCodeIntegrity
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";
    private static readonly XNamespace TemplateNs = "http://schemas.microsoft.com/win/2004/08/events";

    public static string Log { get; } = Read("code-integrity-events.xml");

    private static readonly XDocument Templates = XDocument.Parse(Read("code-integrity-templates.xml"));

    /// <summary>The policies the recorded 3099 events say were loaded, by the name Windows gives them.</summary>
    public static IReadOnlyDictionary<string, string> LoadedPolicies { get; } = XDocument.Parse(Log).Descendants(Ns + "Event")
        .Where(e => e.Descendants(Ns + "EventID").Single().Value == "3099")
        .ToDictionary(e => Data(e, "PolicyNameBuffer"), e => Data(e, "PolicyGUID"));

    /// <summary>An event with every field Windows declares for it, in its order. The ones not given are empty.</summary>
    public static string Event(int id, string time, Dictionary<string, string> values)
    {
        var template = Templates.Root!.Elements("event").Single(e => (int)e.Attribute("id")! == id);
        var fields = template.Descendants(TemplateNs + "data")
            .Select(field => ((string)field.Attribute("name")!, (string)field.Attribute("inType")!)).ToList();
        Assert.Empty(values.Keys.Except(fields.Select(field => field.Item1)));

        var recorded = new XElement(XDocument.Parse(Log).Descendants(Ns + "Event")
            .Single(e => e.Descendants(Ns + "EventID").Single().Value == "3004"));
        var system = recorded.Element(Ns + "System")!;
        system.Element(Ns + "EventID")!.Value = id.ToString(CultureInfo.InvariantCulture);
        foreach (var part in new[] { "Version", "Level", "Task", "Opcode" })
            system.Element(Ns + part)!.Value = (string)template.Attribute(part.ToLowerInvariant())!;
        system.Element(Ns + "TimeCreated")!.SetAttributeValue("SystemTime", time);
        recorded.Element(Ns + "EventData")!.ReplaceNodes(fields.Select(field => new XElement(Ns + "Data",
            new XAttribute("Name", field.Item1),
            values.GetValueOrDefault(field.Item1) ?? (field.Item2 is "win:UnicodeString" or "win:AnsiString" or "win:Binary" ? "" : "0"))));
        return recorded.ToString(SaveOptions.DisableFormatting);
    }

    private static string Data(XElement entry, string name) =>
        entry.Descendants(Ns + "Data").Single(data => (string?)data.Attribute("Name") == name).Value;

    private static string Read(string name)
    {
        using var stream = typeof(RecordedCodeIntegrity).Assembly
            .GetManifestResourceStream($"OpenNetLimit.Tests.Recorded.{name}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
