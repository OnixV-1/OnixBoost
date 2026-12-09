using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace OnixBoost;

/// <summary>Minimal tray menu: Открыть / Вкл·Выкл / Выход — no glass remote chrome.</summary>
public partial class TrayRemoteWindow : Window
{
    private MainWindow? _main;
    private bool _closing;

    public TrayRemoteWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (!_closing)
                HideRemote();
        };
        Opened += (_, _) =>
        {
            BindMain(App.MainWnd);
            RefreshFromMain();
            PositionNearTray();
        };
    }

    public void ShowRemote()
    {
        BindMain(App.MainWnd);
        RefreshFromMain();
        if (!IsVisible)
            Show();
        PositionNearTray();
        Activate();
    }

    public void HideRemote()
    {
        if (IsVisible)
            Hide();
    }

    public void ToggleRemote()
    {
        if (IsVisible) HideRemote();
        else ShowRemote();
    }

    private void BindMain(MainWindow? main)
    {
        if (ReferenceEquals(_main, main)) return;
        if (_main != null)
            _main.UiChanged -= OnMainUiChanged;
        _main = main;
        if (_main != null)
            _main.UiChanged += OnMainUiChanged;
    }

    private void OnMainUiChanged() =>
        Dispatcher.UIThread.Post(RefreshFromMain);

    private void RefreshFromMain()
    {
        if (_main == null) return;
        if (_main.TrayPowerBusy)
            PowerRow.Content = "Подключение…";
        else if (_main.TrayPowerOn)
            PowerRow.Content = "Выкл";
        else
            PowerRow.Content = "Вкл";
    }

    private void PositionNearTray()
    {
        try
        {
            var screen = Screens.Primary ?? Screens.All[0];
            var wa = screen.WorkingArea;
            var scale = screen.Scaling;
            var w = (int)(Bounds.Width > 1 ? Bounds.Width * scale : Width * scale);
            var h = (int)(Bounds.Height > 1 ? Bounds.Height * scale : 140 * scale);
            Position = new PixelPoint(
                wa.X + wa.Width - w - (int)(12 * scale),
                wa.Y + wa.Height - h - (int)(8 * scale));
        }
        catch
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private void OnOpen(object? sender, RoutedEventArgs e)
    {
        HideRemote();
        App.ShowMainFromSecondInstance();
    }

    private async void OnPowerClick(object? sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        await _main.TrayTogglePowerAsync();
        RefreshFromMain();
        // Keep menu open so user sees Вкл→Выкл flip; or close:
        HideRemote();
    }

    private void OnExit(object? sender, RoutedEventArgs e)
    {
        _closing = true;
        HideRemote();
        App.RequestExitFromRemote();
    }
}
