using System.Globalization;
using System.Windows;

namespace TrayPulse;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Keep the existing instance identity so an upgrade cannot run two tray monitors.
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PulsoPC.Open");
        using var instance = new Mutex(initiallyOwned: true, @"Local\PulsoPC.Instance", out var first);
        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        if (!first)
        {
            if (!background) wake.Set();
            return;
        }

        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = english;
        CultureInfo.DefaultThreadCurrentUICulture = english;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var panel = new MainWindow();
        app.MainWindow = panel;
        app.SessionEnding += (_, _) => panel.Exit();

        var registration = ThreadPool.RegisterWaitForSingleObject(wake,
            (_, _) => app.Dispatcher.BeginInvoke(() => panel.Open()), null, Timeout.Infinite, false);
        try
        {
            panel.Start(background);
            app.Run();
        }
        finally
        {
            registration.Unregister(null);
        }
    }
}
