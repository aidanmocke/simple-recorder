using System.Runtime.InteropServices;
using System.Windows;

namespace SimpleRecorder;

public partial class App : Application
{
    async void OnStartup(object sender, StartupEventArgs e)
    {
        if (e.Args.Length > 0 && e.Args[0] is "--list" or "--record")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code;
            try { code = await Task.Run(() => CommandLine.Run(e.Args)); }
            catch (Exception x) { Console.Error.WriteLine(x); code = 1; }
            Shutdown(code);
            return;
        }
        // Only one window: a second one would fight over the start/stop key and the settings. The installer looks for this mutex too.
        _single = new Mutex(true, "SimpleRecorder-running", out bool first);
        if (!first)
        {
            nint window = FindWindowW(null, "Simple Recorder");
            if (window != 0) { ShowWindow(window, 9 /* restore */); SetForegroundWindow(window); }
            Shutdown();
            return;
        }
        new MainWindow().Show();
    }

    static Mutex? _single;
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string? cls, string title);
    [DllImport("user32")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
}
