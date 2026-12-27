namespace OpenNetLimit.Core.Diagnostics;

/// <summary>Which part of a diagnostics bundle couldn't be read, for the app to say it in the language picked.</summary>
public enum DiagnoseWarningKind
{
    Accounts,
    WindowsBuild,
    MemoryIntegrity,
    Antivirus,
    RunningServices,

    /// <summary><c>sc query</c> on the service in <see cref="DiagnoseWarning.Subject"/> didn't run.</summary>
    ServiceState,

    /// <summary><c>sc qc</c> on the service in <see cref="DiagnoseWarning.Subject"/> didn't run.</summary>
    ServiceConfig,

    ServiceEvents,
    DriverBlockEvents,

    /// <summary><c>CiTool.exe -lp -json</c> couldn't say which mode the Windows Driver Policy is in.</summary>
    DriverPolicy,

    /// <summary>The service didn't answer the pipe command in <see cref="DiagnoseWarning.Subject"/>.</summary>
    NoAnswer,

    /// <summary>The service answered the pipe command in <see cref="DiagnoseWarning.Subject"/> with an error.</summary>
    ErrorAnswer,

    /// <summary>The service's address in <see cref="DiagnoseWarning.Subject"/> couldn't be read.</summary>
    Fetch,

    /// <summary>The file in <see cref="DiagnoseWarning.Subject"/> couldn't be read.</summary>
    File,

    DriverFilesNotFound,

    /// <summary>The driver file in <see cref="DiagnoseWarning.Subject"/> was gone by the time it was read.</summary>
    DriverFileNotFound,

    /// <summary>Reading the driver file in <see cref="DiagnoseWarning.Subject"/> was refused.</summary>
    DriverFileDenied,

    /// <summary>The driver file in <see cref="DiagnoseWarning.Subject"/> was locked or failed to read.</summary>
    DriverFileLocked,

    SelfTest
}

/// <summary>
/// A part left out of a diagnostics bundle because it couldn't be read. <see cref="Text"/> is the
/// English that <c>onl diagnose</c> prints and the bundle's manifest lists. The rest is what the app
/// needs to say it in the language picked.
/// </summary>
public sealed record DiagnoseWarning(DiagnoseWarningKind Kind, string Text)
{
    /// <summary>What couldn't be read, for the kinds that leave it open: a service, a file, an address or a pipe command.</summary>
    public string? Subject { get; init; }

    /// <summary>What Windows, .NET or the service said went wrong, redacted. It's passed on as it came, never translated.</summary>
    public string? Detail { get; init; }

    public override string ToString() => Text;
}
