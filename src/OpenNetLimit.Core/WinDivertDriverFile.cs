using System.Runtime.InteropServices;

namespace OpenNetLimit.Core;

/// <summary>
/// The WinDivert driver file Windows loads, which is named for the processor. WinDivert.dll loads
/// WinDivertARM64.sys on ARM64 (WinDivert commit 69bbdf6, after 2.2.2) and WinDivert64.sys on x64.
/// It's here rather than in the engine because the diagnostics in this project name it too.
/// </summary>
public static class WinDivertDriverFile
{
    /// <summary>The driver file for this PC's processor.</summary>
    public static string Name { get; } = NameFor(RuntimeInformation.OSArchitecture);

    /// <summary>The driver file for <paramref name="architecture"/>.</summary>
    public static string NameFor(Architecture architecture) =>
        architecture == Architecture.Arm64 ? "WinDivertARM64.sys" : "WinDivert64.sys";
}
