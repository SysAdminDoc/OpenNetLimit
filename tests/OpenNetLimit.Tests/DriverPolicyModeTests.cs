using OpenNetLimit.Core.Diagnostics;
using Xunit;

namespace OpenNetLimit.Tests;

/// <summary>
/// The samples are cut from what <c>CiTool.exe -lp -json</c> printed on a Windows 11 build 26300 PC
/// in evaluation mode, with IsEnforced and IsAuthorized changed for the other modes.
/// </summary>
public class DriverPolicyModeTests
{
    private const string Audit = "784c4414-79f4-4c32-a6a5-f0fb42a51d0d";
    private const string Enforce = "8f9cb695-5d48-48d6-a329-7202b44607e3";

    private static string Policy(string id, string name, bool enforced, bool authorized, bool onDisk = true) => $$"""
        {"PolicyID":"{{id}}","BasePolicyID":"{{id}}","FriendlyName":"{{name}}","Version":2941928043708416,"VersionString":"10.29611.0.0",
         "IsSystemPolicy":true,"IsSignedPolicy":true,"IsOnDisk":{{Json(onDisk)}},"IsEnforced":{{Json(enforced)}},"IsAuthorized":{{Json(authorized)}},
         "PolicyOptions":["Enabled:Audit Mode","Enabled:Inherit Default Policy","Enabled:Advanced Boot Options Menu","Enabled:Update Policy No Reboot"]}
        """;

    private static string Json(bool value) => value ? "true" : "false";

    /// <summary>The policies the capture had besides the audit one, the blocklist that's also called a driver policy included.</summary>
    private static readonly string Others = string.Join(",",
        Policy("0283ac0f-fff1-49ae-ada1-8a933130cad6", "VerifiedAndReputableDesktop", enforced: false, authorized: false),
        Policy("d2bda982-ccf6-4344-ac5b-0b44427b6816", "Microsoft Windows Driver Policy", enforced: true, authorized: true, onDisk: false),
        Policy("a072029f-588b-4b5e-b7f9-05aad67df687", "Microsoft Windows Virtualization Based Security Policy", enforced: true, authorized: true));

    private static string Listed(params string[] policies) =>
        $$"""{"Policies":[{{string.Join(",", policies.Prepend(Others))}}],"OperationResult":0}""";

    private const string AuditName = "Microsoft Windows Cross Certificates for Code Integrity Exceptions Audit Policy";

    public static TheoryData<string, string> Modes => new()
    {
        // As captured.
        { Listed(Policy(Audit, AuditName, enforced: true, authorized: true)), DriverPolicyMode.Evaluation },
        // Microsoft's check asks about enforcement first.
        { Listed(Policy(Audit, AuditName, true, true), Policy($"{{{Enforce}}}", "Windows Driver Policy", true, true)), DriverPolicyMode.Enforcement },
        { Listed(Policy(Enforce.ToUpperInvariant(), "Windows Driver Policy", true, true)), DriverPolicyMode.Enforcement },
        // On disk but not in force counts for nothing.
        { Listed(Policy(Audit, AuditName, enforced: false, authorized: false), Policy(Enforce, "Windows Driver Policy", enforced: true, authorized: false)),
            DriverPolicyMode.NotActive },
        { Listed(), DriverPolicyMode.NotActive }
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public void EachMode_IsReadFromThePoliciesInForce(string json, string expected)
    {
        Assert.Equal(expected, DriverPolicyMode.Parse(json));
    }

    [Fact]
    public void AUserWhoIsntAnAdministrator_IsToldWhyItCantBeRead()
    {
        // What CiTool printed, with exit code 5, for a user who wasn't elevated.
        var refused = Assert.Throws<InvalidOperationException>(() => DriverPolicyMode.Parse("""{"OperationResult":-2147024891}"""));

        Assert.Contains("only for an administrator", refused.Message);
    }
}
