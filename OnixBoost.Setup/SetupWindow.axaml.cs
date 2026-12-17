using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace OnixBoost.Setup;

public partial class SetupWindow : Window
{
    private enum Page { Options, Progress, Done }
    private Page _page = Page.Options;
    private bool _busy;

    public SetupWindow()
    {
        InitializeComponent();
        var existing = Installer.DetectExistingInstallDir();
        PathBox.Text = existing ?? Installer.DefaultInstallDir;
        VersionHint.Text = "v" + Installer.AppVersion;
        SubtitleText.Text = existing != null
            ? "Обновление / переустановка"
            : "Мастер установки";
        if (Installer.IsAutostartEnabled())
            ChkAutostart.IsChecked = true;
        ShowPage(Page.Options);
    }

    private void ShowPage(Page page)
    {
        _page = page;
        PageOptions.IsVisible = page == Page.Options;
        PageProgress.IsVisible = page == Page.Progress;
        PageDone.IsVisible = page == Page.Done;
        BtnCancel.IsVisible = page == Page.Options;
        BtnCancel.IsEnabled = page == Page.Options;
        BtnNext.Content = page switch
        {
            Page.Options => "Установить",
            Page.Progress => "Ждите…",
            _ => "Готово"
        };
        BtnNext.IsEnabled = page != Page.Progress;
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Папка установки OnixV Soft",
                AllowMultiple = false
            });
            if (folders.Count == 0) return;
            var path = folders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            // Install into selected folder\OnixV-Soft if user picked a parent
            var leaf = System.IO.Path.GetFileName(path.TrimEnd('\\'));
            if (!string.Equals(leaf, "OnixV-Soft", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(leaf, "OnixBoost", StringComparison.OrdinalIgnoreCase))
                path = System.IO.Path.Combine(path, "OnixV-Soft");
            PathBox.Text = path;
        }
        catch (Exception ex)
        {
            ProgressDetail.Text = ex.Message;
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        Close();
    }

    private async void OnNext(object? sender, RoutedEventArgs e)
    {
        if (_page == Page.Done)
        {
            Close();
            return;
        }
        if (_page != Page.Options || _busy) return;

        var dir = (PathBox.Text ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(dir))
        {
            PathBox.Focus();
            return;
        }

        var opt = new InstallOptions
        {
            InstallDir = dir,
            DesktopShortcut = ChkDesktop.IsChecked == true,
            StartMenuShortcut = ChkStartMenu.IsChecked == true,
            Autostart = ChkAutostart.IsChecked == true,
            LaunchAfter = ChkLaunch.IsChecked == true,
            Silent = false
        };

        _busy = true;
        ShowPage(Page.Progress);
        ProgressLabel.Text = "Установка OnixV Soft…";
        ProgressDetail.Text = "Подготовка…";
        ProgressBar.IsIndeterminate = true;

        try
        {
            await Task.Run(() =>
            {
                Installer.RunInstall(opt, msg =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        ProgressDetail.Text = msg;
                    });
                });
            });

            DoneDetail.Text = "OnixV Soft установлен в:\n" + opt.InstallDir
                + (opt.Autostart ? "\n\nАвтозапуск с Windows включён." : "");
            ShowPage(Page.Done);
            if (opt.LaunchAfter)
            {
                // App already launched by installer; close wizard shortly
                await Task.Delay(600);
                Close();
            }
        }
        catch (Exception ex)
        {
            Installer.Log("GUI install fail: " + ex);
            ProgressBar.IsIndeterminate = false;
            ProgressLabel.Text = "Ошибка установки";
            ProgressDetail.Text = ex.Message;
            BtnNext.Content = "Закрыть";
            BtnNext.IsEnabled = true;
            _page = Page.Done;
            BtnCancel.IsVisible = false;
        }
        finally
        {
            _busy = false;
        }
    }
}
