using Safelight.Core;
using Microsoft.UI.Xaml;

namespace Safelight;

public partial class App : Application
{
    readonly string[] _args;
    readonly List<MainWindow> _windows = [];

    public static bool ThemeChosen
    {
        get; private set;
    }
    public static Style Look(string name) => (Style)Current.Resources[name];

    public App(string[] args)
    {
        _args = args;
        Loc.Set(Settings.Current.Language);
        if (ThemeChosen = Settings.Current.Theme is "Light" or "Dark")
            RequestedTheme = Settings.Current.Theme == "Dark" ? ApplicationTheme.Dark : ApplicationTheme.Light;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Paths.LogError("ui", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception x)
                Paths.LogError("the end", x);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Paths.LogError("task", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs e)
    {
        var ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Open(_args.FirstOrDefault());
        VideoCrash.Finish();
        Program.Receive(path => ui.TryEnqueue(() => Open(path)));
    }

    /// <summary>A file gets its own viewer window, a folder or nothing opens the gallery.</summary>
    public void Open(string? path)
    {
        // Starting the app again without a file brings the open gallery forward.
        if (string.IsNullOrEmpty(path) && _windows.FirstOrDefault(w => w.HasShell) is { } g)
        {
            g.BringForward();
            return;
        }
        var w = new MainWindow(path);
        _windows.Add(w);
        w.Closed += (_, _) =>
        {
            _windows.Remove(w);
            Settings.Current.Save();
        };
        w.Activate();
        w.BringForward();
    }
}
