using System.Globalization;
using System.Text.Json;

namespace OpenNetLimit.Core.Diagnostics;

/// <summary>
/// Which mode the Windows Driver Policy is in, as Windows itself reports it with
/// <c>CiTool.exe -lp -json</c>. Microsoft's page "The Windows Driver Policy" checks it the same way:
/// of the policies that are enforced and authorized, the policy's own one means it blocks, and its
/// audit one means it only records. The events the log holds say only what it did to a driver.
/// </summary>
public static class DriverPolicyMode
{
    // https://support.microsoft.com/windows/hardware/drivers/the-windows-driver-policy
    private static readonly Guid Enforcing = new("8F9CB695-5D48-48D6-A329-7202B44607E3");
    private static readonly Guid Evaluating = new("784C4414-79F4-4C32-A6A5-F0FB42A51D0D");

    /// <summary>What CiTool answers a user who isn't an administrator, E_ACCESSDENIED.</summary>
    private const int AccessDenied = unchecked((int)0x80070005);

    internal const string Enforcement = "enforcement mode (it blocks drivers that don't meet its signing rules)";
    internal const string Evaluation = "evaluation mode (it records drivers it would block, and they still load)";
    internal const string NotActive = "not active on this PC";
    internal const string NoTool = "unknown, since CiTool.exe, which reports it, isn't on this PC";

    /// <summary>
    /// The mode in words, or that CiTool isn't there. Throws when CiTool can't list the policies,
    /// which it does only for an administrator, or runs past <paramref name="timeout"/>.
    /// </summary>
    public static async Task<string> ReadAsync(TimeSpan timeout, CancellationToken ct)
    {
        var tool = Path.Combine(Environment.SystemDirectory, "CiTool.exe");
        if (!File.Exists(tool))
            return NoTool;
        // A refusal exits with an error and says why in the JSON, so the exit code isn't the failure.
        return Parse(await DiagnoseSources.RunAsync(tool, ["-lp", "-json"], timeout, exitCodeFails: false, ct));
    }

    /// <summary>Reads what <c>CiTool.exe -lp -json</c> prints.</summary>
    internal static string Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("Policies", out var policies) || policies.ValueKind != JsonValueKind.Array)
        {
            var result = root.TryGetProperty("OperationResult", out var code) && code.TryGetInt32(out var value) ? value : 0;
            throw new InvalidOperationException(result == AccessDenied
                ? "CiTool.exe lists Windows' code integrity policies only for an administrator."
                : $"CiTool.exe listed no policies (result 0x{result.ToString("X8", CultureInfo.InvariantCulture)}).");
        }

        var active = policies.EnumerateArray()
            .Where(policy => IsTrue(policy, "IsEnforced") && IsTrue(policy, "IsAuthorized"))
            .Select(policy => policy.TryGetProperty("PolicyID", out var id) && id.ValueKind == JsonValueKind.String
                && Guid.TryParse(id.GetString(), out var guid) ? guid : Guid.Empty)
            .ToHashSet();
        return active.Contains(Enforcing) ? Enforcement : active.Contains(Evaluating) ? Evaluation : NotActive;
    }

    private static bool IsTrue(JsonElement policy, string name) =>
        policy.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
