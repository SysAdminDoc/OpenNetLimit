using OpenNetLimit.Core;

namespace OpenNetLimit.UI;

internal static class MarketingCapture
{
    private const string EnabledVariable = "OPENNETLIMIT_CAPTURE_MODE";
    private const string ViewVariable = "OPENNETLIMIT_CAPTURE_VIEW";
    private const string LightSuffix = "-light";

    public static bool IsEnabled => EnvHelper.IsEnabled(Environment.GetEnvironmentVariable(EnabledVariable));

    public static bool IsLightTheme => View.EndsWith(LightSuffix, StringComparison.Ordinal);

    public static string BaseView
    {
        get
        {
            var view = View;
            return view.EndsWith(LightSuffix, StringComparison.Ordinal)
                ? view[..^LightSuffix.Length]
                : view;
        }
    }

    public static string View
    {
        get
        {
            var requested = Environment.GetEnvironmentVariable(ViewVariable)?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(requested))
                return "live";

            var isLight = requested.EndsWith(LightSuffix, StringComparison.Ordinal);
            var baseView = isLight ? requested[..^LightSuffix.Length] : requested;
            var valid = baseView is "setup" or "live" or "history" or "rules" or "limit"
                or "settings" or "rule-editor" or "alert-editor" or "power-watch"
                or "ask-prompt" or "connection-log";
            return valid ? requested : "live";
        }
    }
}
