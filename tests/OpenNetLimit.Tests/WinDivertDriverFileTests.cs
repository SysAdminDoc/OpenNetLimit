using System.Runtime.InteropServices;
using OpenNetLimit.Core;
using Xunit;

namespace OpenNetLimit.Tests;

public class WinDivertDriverFileTests
{
    [Theory]
    [InlineData(Architecture.X64, "WinDivert64.sys")]
    [InlineData(Architecture.Arm64, "WinDivertARM64.sys")]
    public void EachProcessor_GetsTheDriverWinDivertLoadsOnIt(Architecture architecture, string expected)
    {
        Assert.Equal(expected, WinDivertDriverFile.NameFor(architecture));
    }

    [Fact]
    public void ThisPc_GetsTheDriverForItsOwnProcessor()
    {
        Assert.Equal(WinDivertDriverFile.NameFor(RuntimeInformation.OSArchitecture), WinDivertDriverFile.Name);
        if (RuntimeInformation.OSArchitecture == Architecture.X64)
            Assert.Equal("WinDivert64.sys", WinDivertDriverFile.Name);
    }
}
