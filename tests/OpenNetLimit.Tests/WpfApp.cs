using System.Windows;
using System.Windows.Threading;
using OpenNetLimit.UI;

namespace OpenNetLimit.Tests;

/// <summary>
/// The app's own styles and brushes for tests that build its windows, which look them up as they
/// load. WPF allows one Application per process, so it's made once, on a thread that stays up for
/// the whole run, and every such test runs there. No window it builds is ever shown.
/// </summary>
internal static class WpfApp
{
    private static readonly Lazy<Dispatcher> AppThread = new(Start);

    /// <summary>Runs <paramref name="test"/> on the app's thread and throws what it threw.</summary>
    public static void Run(Action test) => AppThread.Value.Invoke(test);

    /// <summary>
    /// Runs an async <paramref name="test"/> on the app's thread and waits for it from the caller's,
    /// so its awaits can come back to the dispatcher. Blocking the app's thread on one instead
    /// deadlocks it, and every window test after it with it. Fails after <paramref name="timeout"/>
    /// (30 s unless given) rather than hanging the run.
    /// </summary>
    public static void RunAndWait(Func<Task> test, TimeSpan? timeout = null) =>
        AppThread.Value.InvokeAsync(test).Task.Unwrap()
            .WaitAsync(timeout ?? TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

    private static Dispatcher Start()
    {
        var started = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            App app;
            try
            {
                app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            catch (Exception ex)
            {
                started.SetException(ex);
                return;
            }
            // Application's constructor queues its Startup event for the dispatcher's first turn.
            // App.xaml, which hooks App.OnStartup to it, loads after that turn, so the app's real
            // start never runs here. It took the single-instance lock a launched app needs, then
            // shut this app down after the first test, and would open the main window on the
            // desktop whenever it got the lock.
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                try
                {
                    app.InitializeComponent();
                    started.SetResult(Dispatcher.CurrentDispatcher);
                }
                catch (Exception ex)
                {
                    started.SetException(ex);
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "OpenNetLimit test app"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return started.Task.GetAwaiter().GetResult();
    }
}
