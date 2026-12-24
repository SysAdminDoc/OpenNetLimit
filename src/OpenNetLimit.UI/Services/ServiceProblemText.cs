using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.UI.Services;

/// <summary>Words a problem the service reports, in the app's language.</summary>
public static class ServiceProblemText
{
    public static string Of(ServiceProblem problem) => problem.Kind switch
    {
        ServiceProblemKinds.Change => LocalizationManager.Format("Problem_NotSaved", problem.File ?? string.Empty, problem.Reason),
        ServiceProblemKinds.QuotaUse => LocalizationManager.Format("Problem_QuotaUse", problem.File ?? string.Empty, problem.Reason),
        ServiceProblemKinds.History => LocalizationManager.Format("Problem_History", problem.File ?? string.Empty, problem.Reason),
        ServiceProblemKinds.RoutedTraffic => LocalizationManager.Format("Problem_RoutedTraffic", problem.Reason),
        // A newer service's kind this app doesn't know, in the service's own words.
        _ => problem.Message
    };
}
