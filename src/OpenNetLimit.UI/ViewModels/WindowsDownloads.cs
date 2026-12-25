using System.IO;
using System.Security;
using Microsoft.Win32;
using OpenNetLimit.Core.Models;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI.ViewModels;

/// <summary>
/// The rules that slow down what Windows fetches on its own: one for each thing that does the
/// fetching, all in one group so they can be turned off together.
/// </summary>
internal static class WindowsDownloads
{
    /// <summary>One thing that downloads for Windows: a service by its short name, or a program.</summary>
    private sealed record Source(string Name, string? Service = null, string? Program = null)
    {
        public bool Is(BandwidthRule rule) => Service is not null
            ? string.Equals(rule.ServiceName, Service, StringComparison.OrdinalIgnoreCase)
            : string.Equals(rule.ProcessName, Program, StringComparison.OrdinalIgnoreCase);
    }

    private static Source[] Sources =>
    [
        new("Windows Update", Service: "wuauserv"),
        new(LocalizationManager.Text("Quiet_DeliveryOptimization"), Service: "DoSvc"),
        new("BITS", Service: "BITS"),
        new("Microsoft Store", Program: "WinStore.App"),
        new("OneDrive", Program: "OneDrive")
    ];

    /// <summary>What <see cref="PlanFor"/> would change.</summary>
    /// <param name="Rules">The rules to save.</param>
    /// <param name="Replaced">The ones that were there before, as they were.</param>
    /// <param name="Limited">What the rules are on, by name.</param>
    /// <param name="Skipped">What isn't on this PC, by name.</param>
    public sealed record Plan(string Group, List<BandwidthRule> Rules, List<BandwidthRule> Replaced, List<string> Limited, List<string> Skipped);

    /// <summary>
    /// A rule for everything Windows downloads with, at the speeds given. The rules from last time
    /// keep whatever else was set on them. A rule outside the group is somebody's own and stays as it is.
    /// </summary>
    public static Plan PlanFor(IReadOnlyCollection<BandwidthRule> rules, long downloadBytesPerSecond, long uploadBytesPerSecond,
        Func<string, bool> isServiceInstalled)
    {
        var there = InGroup(rules).ToList();
        var plan = new Plan(there.FirstOrDefault()?.GroupName ?? LocalizationManager.Text("Quiet_Group"), [], [], [], []);
        foreach (var source in Sources)
        {
            if (source.Service is not null && !isServiceInstalled(source.Service))
            {
                plan.Skipped.Add(source.Name);
                continue;
            }
            var before = there.Find(source.Is);
            var rule = before?.Clone() ?? new BandwidthRule
            {
                Name = source.Name, ServiceName = source.Service, ProcessName = source.Program, GroupName = plan.Group
            };
            rule.Enabled = true;
            rule.ActiveUntil = null;
            rule.Action = RuleAction.Limit;
            rule.Direction = RuleDirection.Both;
            rule.DownloadBytesPerSecond = downloadBytesPerSecond;
            rule.UploadBytesPerSecond = uploadBytesPerSecond;
            plan.Rules.Add(rule);
            plan.Limited.Add(source.Name);
            if (before is not null)
                plan.Replaced.Add(before);
        }
        return plan;
    }

    /// <summary>The rules added last time, whatever language the app was in then.</summary>
    public static IEnumerable<BandwidthRule> InGroup(IEnumerable<BandwidthRule> rules)
    {
        var names = LocalizationManager.InEveryLanguage("Quiet_Group");
        return rules.Where(rule => rule.GroupName is { } group && names.Contains(group, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Whether Windows has the service, running or not. Any user can read this key. When it can't be read, it counts as there.</summary>
    public static bool IsInstalled(string service)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            return key is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }
}
