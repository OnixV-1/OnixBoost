using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OnixBoost.Services;

namespace OnixBoost;

public partial class App : Application
{
    public static MainWindow? MainWnd { get; set; }
    public static TrayRemoteWindow? TrayRemote { get; set; }
    public static bool ExitRequested { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWnd = new MainWindow();
            desktop.MainWindow = MainWnd;
            if (Program.StartInTray)
            {
                // Autostart: services start in background, UI stays in tray near the clock.
                // One-shot hide on first Opened — must NOT stay subscribed or «Открыть»
                // from tray re-fires Opened and immediately hides the window again.
                MainWnd.ShowInTaskbar = false;
                MainWnd.Opacity = 0; // avoid a one-frame flash before Hide
                EventHandler? bootHide = null;
                bootHide = (_, _) =>
                {
                    try
                    {
                        if (bootHide != null)
                            MainWnd.Opened -= bootHide;
                        MainWnd.Hide();
                        MainWnd.ShowInTaskbar = false;
                        MainWnd.Opacity = 1;
                    }
                    catch { }
                };
                MainWnd.Opened += bootHide;
            }
            TrayRemote = new TrayRemoteWindow();
            Program.StartSingleInstanceWatcher();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void OnTrayClicked(object? sender, EventArgs e)
    {
        // Left click → same glass menu as the tray actions (not a second UI language).
        TrayRemote?.ToggleRemote();
    }

    private void OnTrayShow(object? sender, EventArgs e)
    {
        TrayRemote?.HideRemote();
        ShowMain();
    }

    private async void OnTrayTogglePower(object? sender, EventArgs e)
    {
        if (MainWnd == null) return;
        TrayRemote?.HideRemote();
        try { await MainWnd.TrayTogglePowerAsync(); }
        catch { }
    }

    private void OnTrayExit(object? sender, EventArgs e) => RequestExitFromRemote();

    public static void RequestExitFromRemote()
    {
        // Never call Shutdown() here — OnClosing does StopAllAsync().Wait() on the UI
        // thread and freezes the tray menu. Hard-exit after a short background cleanup.
        ExitRequested = true;
        TrayRemote?.HideRemote();
        _ = ExitFromTrayAsync();
    }

    private static async Task ExitFromTrayAsync()
    {
        try
        {
            if (MainWnd != null)
            {
                await Task.Run(async () =>
                {
                    try { ProcessNames.KillAllWorkers(); } catch { }
                    try
                    {
                        // Short budget — Linux nft cleanup is best-effort sudo -n only
                        var stop = MainWnd.StopFromTrayAsync();
                        await Task.WhenAny(stop, Task.Delay(2500));
                    }
                    catch { }
                    try { ProcessNames.KillAllWorkers(); } catch { }
                }).ConfigureAwait(false);
            }
            else
            {
                try { ProcessNames.KillAllWorkers(); } catch { }
            }
        }
        catch { }
        finally
        {
            Environment.Exit(0);
        }
    }

    public static void ShowMainFromSecondInstance() => ShowMain();

    /// <summary>Best-effort tray/window nudge (Avalonia tray has no rich balloon on all OSes).</summary>
    public static void TrayNotify(string title, string message)
    {
        try
        {
            var tip = string.IsNullOrWhiteSpace(message) ? title : $"{title}: {message}";
            if (tip.Length > 120) tip = tip[..117] + "…";
            var icons = Current == null ? null : Avalonia.Controls.TrayIcon.GetIcons(Current);
            if (icons != null)
            {
                foreach (var icon in icons)
                {
                    try { icon.ToolTipText = tip; } catch { }
                }
            }
            if (MainWnd != null)
                MainWnd.Title = tip;
        }
        catch { }
    }

    public static void ShowMain()
    {
        if (MainWnd == null) return;
        try
        {
            MainWnd.Opacity = 1;
            MainWnd.ShowInTaskbar = true;
            if (MainWnd.WindowState == WindowState.Minimized)
                MainWnd.WindowState = WindowState.Normal;
            MainWnd.Show();
            MainWnd.WindowState = WindowState.Normal;
            MainWnd.Activate();
            // Nudge Win32 focus after tray/elevated start
            MainWnd.Topmost = true;
            MainWnd.Topmost = false;
            MainWnd.Focus();
        }
        catch { }
    }
}
