using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace PcPresence;

/// <summary>
/// Starts the watcher and the tray icon; the window opens on start (not with --tray, as in the
/// autostart) and from the tray. Only one copy runs: a second start brings the first one's window up.
/// </summary>
public partial class App : Application
{
    private Mutex? single;
    private EventWaitHandle? showSignal;
    private readonly CancellationTokenSource stop = new();
    private Task? watching;
    private Tray? tray;
    private MainWindow? window;
    private bool quitting;

    public Config Config { get; private set; } = null!;
    public Watcher Watcher { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool trayOnly = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        // The same name as the PowerShell version: the two never run at the same time.
        single = new Mutex(true, @"Local\pc-presence", out bool first);
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\pc-presence-show");
        if (!first)
        {
            if (!trayOnly) showSignal.Set();
            Shutdown();
            return;
        }
        var listener = new Thread(() =>
        {
            while (showSignal.WaitOne()) Dispatcher.BeginInvoke(ShowWindow);
        }) { IsBackground = true, Name = "show signal" };
        listener.Start();

        Config = Config.Load();
        if (!File.Exists(Config.FilePath)) Config.Save();
        StartMenu.Ensure(Config);
        Watcher = new Watcher(Config);
        Watcher.Changed += () => Dispatcher.BeginInvoke(Refresh);
        Watcher.AppsChanged += () => Dispatcher.BeginInvoke(() => window?.ShowApps());
        tray = new Tray(this);
        watching = Task.Run(() => Watcher.RunAsync(stop.Token));
        SessionEnding += (_, _) => Quit();
        if (!trayOnly) ShowWindow();
        Refresh();
    }

    public void ShowWindow()
    {
        if (quitting) return;
        window ??= new MainWindow(this);
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Sharing changed (window or tray).</summary>
    public void SetSharing(bool on)
    {
        if (Config.Sharing == on) return;
        Config.Sharing = on;
        Config.Save();
        Log.Write(on ? "Sharing on" : "Sharing off");
        Watcher.Poke();
        Refresh();
    }

    public void Refresh()
    {
        tray?.Show(Watcher.Now, Config.Sharing, Watcher.LastError);
        window?.Render();
    }

    /// <summary>Clears the row on the website, then quits.</summary>
    public async void Quit()
    {
        if (quitting) return;
        quitting = true;
        window?.Close();
        stop.Cancel();
        try
        {
            if (watching != null) await watching.WaitAsync(TimeSpan.FromSeconds(5));
            await Watcher.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { /* quit anyway */ }
        Log.Write("Quit");
        tray?.Dispose();
        Shutdown();
    }

    public bool Quitting => quitting;

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
