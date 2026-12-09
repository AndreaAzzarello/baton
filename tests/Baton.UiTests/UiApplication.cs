using System.Windows;
using System.Windows.Threading;

namespace Baton.UiTests;

/// <summary>
/// One WPF <see cref="Application"/> exists per process and belongs to the thread that made it. The tests that need the app's
/// resources (the window gallery, the main list's columns) therefore run on this one STA thread, which lives as long as the test run.
/// </summary>
internal static class UiApplication
{
    private static Dispatcher? _dispatcher;
    private static readonly object Gate = new();

    public static void Run(Action test)
    {
        var dispatcher = Start();
        Exception? failure = null;
        dispatcher.Invoke(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ex; }
        });
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static Dispatcher Start()
    {
        lock (Gate)
        {
            if (_dispatcher is not null)
                return _dispatcher;
            using var ready = new ManualResetEventSlim();
            Dispatcher? made = null;
            var thread = new Thread(() =>
            {
                // Relative addresses (the windows' "app.ico") belong to the app's assembly, not to the test host: the resource
                // assembly can be set only once, so it is set directly.
                typeof(Application).GetField("_resourceAssembly", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .SetValue(null, typeof(Baton.App.App).Assembly);
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                made = Dispatcher.CurrentDispatcher;
                ready.Set();
                app.Run();
            })
            { IsBackground = true, Name = "ui-tests" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            return _dispatcher = made!;
        }
    }
}
