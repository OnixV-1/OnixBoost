using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using OnixBoost.Engine;
using OnixBoost.Models;
using OnixBoost.Services;

namespace OnixBoost;

public partial class MainWindow : Window
{
    private readonly OnixDpiEngine _native = new();
    private readonly WinwsEngine _winwsDiscord = new(WinwsSlot.Discord);
    private readonly WinwsEngine _winwsGames = new(WinwsSlot.Games);
    private readonly Zapret2Engine _zapret2 = new();
    private readonly TunnelEngine _tunnelMedia = new(TunnelKind.Media);
    private readonly TunnelEngine _tunnelTg = new(TunnelKind.Telegram);
    private readonly TunnelEngine _tunnelDiscord = new(TunnelKind.Discord);
    private readonly HealthChecker _health = new();
    private readonly StrategyAutoPicker _picker;
    private AppSettings _settings = SettingsStore.Load();
    // Discord / Games / TG / YT each have own CTS — dual winws must not cancel each other
    private CancellationTokenSource? _cts;
    private int _opGen;
    private CancellationTokenSource? _twitchCts;
    private int _twitchGen;
    private CancellationTokenSource? _tgCts;
    private int _tgGen;
    private CancellationTokenSource? _ytCts;
    private int _ytGen;
    // Independent cards — any combination can be ON at once
    private bool _discordOn;
    private bool _youtubeOn;
    private bool _twitchOn; // Twitch HY2 (shared media TUN with YouTube, per-card domains)
    private bool _telegramOn;
    private bool _intentDiscord;
    private bool _intentYoutube;
    private bool _intentTwitch;
    private string? _dpiStrategyId;
    private string? _dpiStrategyFile;
    private string? _dpiStrategyTitle;
    private string? _twitchStrategyFile;
    private bool _telegramTunnelOwned;
    private bool _twitchTunnelOwned;
    private bool _youtubeTunnelOwned;
    private bool _aiTunnelOwned;
    /// <summary>Linux: Discord via HY2 TUN when Soft (nfqws) is unavailable.</summary>
    private bool _discordViaTun;
    private BoostTarget? _busyTarget; // Discord connect spinner only
    private DateTime _discordSoftStartedUtc = DateTime.MinValue;
    private bool _twitchConnecting;
    private bool _youtubeConnecting;
    private bool _telegramConnecting;
    private bool _gamesOn;
    private bool _gamesConnecting;
    private bool _powerBusy;
    private bool _suppressToggleEvents;
    private bool _discordFail;
    private bool _youtubeFail;
    private bool _gamesFail;
    private bool _telegramFail;
    private string _dnsStatusLine = "DNS: не проверен";
    private CancellationTokenSource? _discordWatchCts;
    private int _discordWatchGen;
    private CancellationTokenSource? _watchdogCts;
    private UpdateInfo? _pendingUpdate;
    private bool _updateBusy;
    private CancellationTokenSource? _updatePollCts;
    private readonly BinaryUpdater _binaryUpdater = new();
    private bool _dnsApplied;
    private bool _aiOn;
    private bool _aiFail;
    /// <summary>NetworkFix + full WinDivert once per process — reconnects use light kill only.</summary>
    private bool _sessionPrepared;
    /// <summary>Power is ON when every armed service is live (and at least one armed).</summary>
    private bool PowerBundleOn
    {
        get
        {
            var any =
                _settings.WantDiscord || _settings.WantYoutube || _settings.WantTelegram ||
                _settings.WantAi;
            if (!any) return false;
            if (_settings.WantDiscord && !_discordOn) return false;
            if (_settings.WantYoutube && !_youtubeOn) return false;
            if (_settings.WantTelegram && !_telegramOn) return false;
            if (_settings.WantAi && !_aiOn) return false;
            return true;
        }
    }

    /// <summary>At least one Soft/HY2 path already running — toggles apply live (no Power re-press).</summary>
    private bool AnyServiceLive =>
        _discordOn || _youtubeOn || _telegramOn || _aiOn
        || _youtubeConnecting || _telegramConnecting || _aiTunnelOwned;
    private static readonly TimeSpan UpdatePollInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromHours(6);
    // Discord = Flowseal; YT/Twitch/TG = HY2 (not Discord DPI helpers)
    private bool AnyDpiOn => _discordOn;
    private bool AnyDpiIntent => _intentDiscord;

    /// <summary>Hard cap so «Подключение» cannot hang for minutes (22×2 slow probes).</summary>
    private static readonly TimeSpan DpiOpDeadline = TimeSpan.FromSeconds(75);
    /// <summary>Discord Soft: up to ~14 strategies × settle+probe across 2 rounds.</summary>
    private static readonly TimeSpan DiscordOpDeadline = TimeSpan.FromSeconds(200);

    /// <summary>Cancel previous Discord op (if any) and start a new CTS. Does not touch Telegram/Games/YT.</summary>
    private (CancellationToken Ct, int Gen) BeginOp()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource(DiscordOpDeadline);
        var gen = Interlocked.Increment(ref _opGen);
        return (_cts.Token, gen);
    }

    private void CancelDiscordWatch()
    {
        try { _discordWatchCts?.Cancel(); } catch { }
        try { _discordWatchCts?.Dispose(); } catch { }
        _discordWatchCts = null;
        Interlocked.Increment(ref _discordWatchGen);
    }

    private bool IsCurrentOp(int gen) => gen == Volatile.Read(ref _opGen);

    private void CancelCurrentOp()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private (CancellationToken Ct, int Gen) BeginTgOp()
    {
        try { _tgCts?.Cancel(); } catch { }
        try { _tgCts?.Dispose(); } catch { }
        _tgCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var gen = Interlocked.Increment(ref _tgGen);
        return (_tgCts.Token, gen);
    }

    private bool IsCurrentTgOp(int gen) => gen == Volatile.Read(ref _tgGen);

    private void CancelTgOp()
    {
        try { _tgCts?.Cancel(); } catch { }
    }

    private (CancellationToken Ct, int Gen) BeginYtOp()
    {
        try { _ytCts?.Cancel(); } catch { }
        try { _ytCts?.Dispose(); } catch { }
        _ytCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var gen = Interlocked.Increment(ref _ytGen);
        return (_ytCts.Token, gen);
    }

    private bool IsCurrentYtOp(int gen) => gen == Volatile.Read(ref _ytGen);

    private void CancelYtOp()
    {
        try { _ytCts?.Cancel(); } catch { }
    }

    private (CancellationToken Ct, int Gen) BeginTwitchOp()
    {
        try { _twitchCts?.Cancel(); } catch { }
        try { _twitchCts?.Dispose(); } catch { }
        _twitchCts = new CancellationTokenSource(DpiOpDeadline);
        var gen = Interlocked.Increment(ref _twitchGen);
        return (_twitchCts.Token, gen);
    }

    private bool IsCurrentTwitchOp(int gen) => gen == Volatile.Read(ref _twitchGen);

    private void CancelTwitchOp()
    {
        try { _twitchCts?.Cancel(); } catch { }
    }

    private void SetDpiIntent(BoostTarget target, bool on)
    {
        switch (target)
        {
            case BoostTarget.Discord: _intentDiscord = on; break;
            case BoostTarget.Youtube: _intentYoutube = on; break;
            case BoostTarget.Twitch: _intentTwitch = on; break;
        }
    }

    private void ClearDpiIntents()
    {
        _intentDiscord = false;
        _intentYoutube = false;
        _intentTwitch = false;
    }

    private static readonly Color ColDiscord = Color.Parse("#5865F2");
    private static readonly Color ColYoutube = Color.Parse("#FF0000");
    private static readonly Color ColTwitch = Color.Parse("#9146FF");
    private static readonly Color ColTelegram = Color.Parse("#229ED9");
    private static readonly Color ColActive = Color.Parse("#5CC494");
    private static readonly Color ColActiveBorder = Color.Parse("#5CC494");

    private DateTime? _powerOnSinceUtc;
    private readonly DispatcherTimer _powerClock = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow()
    {
        _picker = new StrategyAutoPicker(_winwsDiscord, _winwsGames, _native, _health, _zapret2);
        InitializeComponent();
        Opened += (_, _) => WinDarkTitleBar.Apply(this, mica: true);
        _powerClock.Tick += (_, _) => UpdatePowerSubStatus();
        _powerClock.Start();
        if (PowerChrome.RenderTransform is ScaleTransform powerScale)
        {
            powerScale.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = ScaleTransform.ScaleXProperty,
                    Duration = TimeSpan.FromMilliseconds(160)
                },
                new DoubleTransition
                {
                    Property = ScaleTransform.ScaleYProperty,
                    Duration = TimeSpan.FromMilliseconds(160)
                }
            };
        }
        UpdateStatusUi(false);
        RefreshCards();
        if (string.IsNullOrEmpty(_settings.LastFlowsealDiscord) && !string.IsNullOrEmpty(_settings.LastFlowsealStrategy))
            _settings.LastFlowsealDiscord = _settings.LastFlowsealStrategy;
        ResetDiscordPreferIfFlowsealProfileChanged();
        VersionText.Text = "v" + AppUpdateChecker.CurrentVersion;
        Log("OnixV Soft " + AppUpdateChecker.CurrentVersion);
        DnsStatusText.Text = _dnsStatusLine;
        try { AiSoftLists.EnsureBundledFile(); } catch { }
        try { AiSoftLists.ApplyWantAi(_settings.WantAi); } catch { }
        _suppressToggleEvents = true;
        // Games removed from UI — keep Soft slot idle
        _settings.GamesEnabled = false;
        DiscordSwitch.IsChecked = _settings.WantDiscord;
        YoutubeSwitch.IsChecked = _settings.WantYoutube;
        TgSwitch.IsChecked = _settings.WantTelegram;
        AiSwitch.IsChecked = _settings.WantAi;
        ChkAutostartWindows.IsChecked = _settings.AutostartWithWindows || WindowsAutostart.IsEnabled();
        ChkStartBoost.IsChecked = _settings.StartBoostOnLaunch;
        _suppressToggleEvents = false;
        // Keep Task Scheduler in sync (and migrate legacy HKCU/HKLM Run → task).
        try
        {
            if (_settings.AutostartWithWindows)
                WindowsAutostart.SetEnabled(true); // recreates task, clears dead Run keys
            else if (WindowsAutostart.IsEnabled())
                WindowsAutostart.SetEnabled(false);
        }
        catch (Exception ex)
        {
            StatusText.IsVisible = true;
            StatusText.Text = "Автозапуск: " + ex.Message;
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
            Log("Автозапуск: " + ex.Message);
        }
        if (!_settings.FirstRunDone)
            WizardOverlay.IsVisible = true;
        else if (_settings.StartBoostOnLaunch)
            _ = Dispatcher.UIThread.InvokeAsync(async () => { await Task.Delay(400); await PowerOnAsync(); });
        if (_settings.WatchdogEnabled)
            StartWatchdog();
        if (PathAscii.RootHasNonAscii)
            Log("Лучше путь C:\\OnixV-Soft (латиница, без кириллицы).");
        if (PlatformOs.IsLinux)
        {
            Log(LinuxElevate.SoftReady
                ? "Linux Soft (zapret/nfqws): права OK — Discord как на Win 2.9.4"
                : "Linux Soft: один раз в терминале: bash " + Path.Combine(AppPaths.Root, "fix-caps.sh"));
            Log(LinuxElevate.TunnelCapsReady
                ? "Linux TUN caps OK (Telegram)"
                : "Telegram TUN тоже из fix-caps.sh");
            Log("YouTube/Twitch на Linux не требуют sudo.");
        }
        AppPaths.HideDpiFolder();
        AppUpdateChecker.CleanupAfterUpdate();
        try { BinaryUpdater.ApplyOnixListPatches(); } catch { }
        EnsureSupportClientId();
        SetBusy(null);
        _ = PresenceClient.PingAsync(_settings.SupportClientId!);
        _ = RunBackgroundMaintenanceAsync();
    }

    private void EnsureSupportClientId()
    {
        if (!string.IsNullOrWhiteSpace(_settings.SupportClientId) &&
            _settings.SupportClientId!.StartsWith("ob-", StringComparison.Ordinal))
            return;
        _settings.SupportClientId = "ob-" + Guid.NewGuid().ToString("N")[..16];
        PersistUiSettings();
    }

    /// <summary>
    /// New Flowseal import (vanilla 1.10.4) — drop saved Discord strategy so Soft re-sweeps
    /// from SIMPLE FAKE instead of a broken ALT13 prefer from older Soft rewrites.
    /// </summary>
    private void ResetDiscordPreferIfFlowsealProfileChanged()
    {
        try
        {
            var metaPath = Path.Combine(AppPaths.ArgsDir, "flowseal_auto_order.json");
            if (!File.Exists(metaPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var ver = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var profile = doc.RootElement.TryGetProperty("profile", out var p) ? p.GetString() ?? "" : "";
            var want = $"{ver}|{profile}";
            var stamp = Path.Combine(AppPaths.DpiRoot, ".discord-flowseal-profile");
            var prev = File.Exists(stamp) ? File.ReadAllText(stamp).Trim() : "";
            if (prev == want) return;
            if (!string.IsNullOrEmpty(_settings.LastFlowsealDiscord) ||
                !string.IsNullOrEmpty(_settings.LastFlowsealStrategy))
            {
                Log($"Discord Soft: новый Flowseal {ver} — сброс стратегии, подбор заново");
                _settings.LastFlowsealDiscord = null;
                _settings.LastFlowsealStrategy = null;
                SettingsStore.Save(_settings);
            }
            Directory.CreateDirectory(AppPaths.DpiRoot);
            File.WriteAllText(stamp, want);
        }
        catch (Exception ex)
        {
            Log("Discord Soft profile stamp: " + ex.Message);
        }
    }

    /// <summary>Updates every 30m; Flowseal lists + Discord IPs every 6h when idle.</summary>
    private async Task RunBackgroundMaintenanceAsync()
    {
        _updatePollCts?.Cancel();
        _updatePollCts?.Dispose();
        _updatePollCts = new CancellationTokenSource();
        var ct = _updatePollCts.Token;
        await CheckForUpdatesAsync(ct);
        _ = Task.Run(() => QuietSyncAsync(force: false, ct), ct);

        var nextMaint = DateTime.UtcNow + MaintenanceInterval;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(UpdatePollInterval, ct); }
            catch (OperationCanceledException) { break; }
            if (_updateBusy) continue;
            await CheckForUpdatesAsync(ct);
            try
            {
                EnsureSupportClientId();
                await PresenceClient.PingAsync(_settings.SupportClientId!, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }
            if (DateTime.UtcNow >= nextMaint)
            {
                nextMaint = DateTime.UtcNow + MaintenanceInterval;
                if (!EngineAlive)
                    await QuietSyncAsync(force: false, ct);
            }
        }
    }

    private async Task QuietSyncAsync(bool force, CancellationToken ct)
    {
        try
        {
            var (ipOk, ipMsg) = await DiscordIpSync.SyncAsync(force, ct);
            if (ipOk && !ipMsg.Contains("cached", StringComparison.OrdinalIgnoreCase) &&
                !ipMsg.Contains("stamp", StringComparison.OrdinalIgnoreCase))
                Log(ipMsg);

            if (EngineAlive) return; // lists copy needs idle
            var (listOk, listMsg) = await _binaryUpdater.SyncListsAsync(force, ct);
            if (listOk && listMsg.StartsWith("Flowseal lists ←", StringComparison.Ordinal))
                Log(listMsg);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log("Sync: " + ex.Message);
        }
    }

    private async Task CheckForUpdatesAsync(CancellationToken ct = default)
    {
        try
        {
            var info = await AppUpdateChecker.CheckAsync(ct);
            if (info == null || ct.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_updateBusy) return;
                var same = _pendingUpdate != null &&
                           string.Equals(_pendingUpdate.Version, info.Version, StringComparison.OrdinalIgnoreCase);
                _pendingUpdate = info;
                UpdateBtn.Content = "Обновить " + info.Version;
                UpdateBtn.IsVisible = true;
                if (!same)
                    Log("Доступно обновление: " + info.Version);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log("Update check: " + ex.Message);
        }
    }

    private async void OnUpdate(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy || _pendingUpdate == null) return;
        _updateBusy = true;
        UpdateBtn.IsEnabled = false;
        UpdateBtn.Content = "Обновление…";
        StatusText.Text = "Остановка…";
        StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
        try
        {
            CancelCurrentOp();
            CancelTgOp();
            try { _updatePollCts?.Cancel(); } catch { }

            // Never block UI on DNS/WinDivert stop — cap wait so Update can't freeze here
            try
            {
                await Task.Run(async () =>
                {
                    var stop = StopAllAsync();
                    var done = await Task.WhenAny(stop, Task.Delay(12000));
                    if (done != stop)
                        Log("Update: stop timeout — продолжаем установку");
                }).ConfigureAwait(true);
            }
            catch (Exception ex) { Log("Update stop: " + ex.Message); }

            ResetAllBoostState();
            UpdateStatusUi(false);

            var progress = new Progress<string>(s =>
            {
                // Always marshal to UI — ApplyUpdate runs on threadpool
                Dispatcher.UIThread.Post(() =>
                {
                    var shortMsg = s.Length > 22 ? s[..22] + "…" : s;
                    UpdateBtn.Content = shortMsg;
                    StatusText.Text = s;
                    StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
                });
            });

            var info = _pendingUpdate;
            await Task.Run(() => AppUpdateChecker.ApplyUpdateAsync(info, progress)).ConfigureAwait(true);

            StatusText.IsVisible = true;
            StatusText.Text = "UAC → Да, затем подождите";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
            UpdateBtn.Content = "Установка…";
            // Elevated apply already launched (zip robocopy or Setup). Exit so files unlock.
            App.ExitRequested = true;
            try { await Task.Run(() => ProcessNames.KillAllWorkers()); } catch { }
            await Task.Delay(500);
            try { Hide(); } catch { }
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log("Update ERROR: " + ex);
            var uac = ex.Message.Contains("UAC", StringComparison.OrdinalIgnoreCase)
                      || ex.Message.Contains("отмен", StringComparison.OrdinalIgnoreCase);
            StatusText.IsVisible = true;
            StatusText.Text = uac
                ? "Нужно нажать «Да» в UAC — попробуйте снова"
                : "Не удалось обновить — нажмите Обновить ещё раз";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
            UpdateBtn.Content = "Обновить " + (_pendingUpdate?.Version ?? "");
            UpdateBtn.IsEnabled = true;
            _updateBusy = false;
        }
    }

    private void RefreshCards()
    {
        bool discordConn = IsDpiConnecting(BoostTarget.Discord);
        bool youtubeConn = _youtubeConnecting && !_youtubeOn;
        bool tgConn = _telegramConnecting && !_telegramOn;
        bool powerConn = _powerBusy || discordConn || youtubeConn;

        // Pills under power = selected (armed) services; grey until online, green when up
        ApplyStatusPill(PillDiscord, DotDiscord,
            show: _settings.WantDiscord,
            online: _discordOn && !discordConn, connecting: discordConn && _settings.WantDiscord,
            failed: _discordFail && !_discordOn);
        ApplyStatusPill(PillYoutube, DotYoutube,
            show: _settings.WantYoutube,
            online: _youtubeOn && !youtubeConn, connecting: youtubeConn,
            failed: _youtubeFail && !_youtubeOn);
        ApplyStatusPill(PillTelegram, DotTelegram,
            show: _settings.WantTelegram,
            online: _telegramOn && !tgConn, connecting: tgConn,
            failed: _telegramFail && !_telegramOn);
        ApplyStatusPill(PillAi, DotAi,
            show: _settings.WantAi,
            online: _aiOn && !powerConn, connecting: powerConn && _settings.WantAi && !_aiOn,
            failed: _aiFail && !_aiOn);

        StatusStrip.IsVisible =
            PillDiscord.IsVisible || PillYoutube.IsVisible ||
            PillTelegram.IsVisible || PillAi.IsVisible;

        SpinPower.IsVisible = powerConn;
        SpinTelegram.IsVisible = tgConn;
        PowerLabel.IsVisible = false;
        PowerLabel.Text = "";

        if (powerConn)
        {
            PowerChrome.Background = new SolidColorBrush(Color.Parse("#40C8B896"));
            PowerChrome.BorderBrush = new SolidColorBrush(Color.Parse("#88C8B896"));
            PowerIcon.Stroke = Brushes.White;
            PowerIcon.Opacity = 0.35;
            PowerGlow.Background = new SolidColorBrush(Color.Parse("#C8B896"));
            PowerGlowOuter.Background = new SolidColorBrush(Color.Parse("#C8B896"));
            if (!PowerGlow.Classes.Contains("powerPulse"))
                PowerGlow.Classes.Add("powerPulse");
            if (!PowerGlowOuter.Classes.Contains("powerPulse"))
                PowerGlowOuter.Classes.Add("powerPulse");
            _powerOnSinceUtc = null;
        }
        else if (PowerBundleOn)
        {
            PowerChrome.Background = new SolidColorBrush(Color.Parse("#4012B76A"));
            PowerChrome.BorderBrush = new SolidColorBrush(ColActiveBorder);
            PowerIcon.Stroke = new SolidColorBrush(ColActiveBorder);
            PowerIcon.Opacity = 1;
            PowerGlow.Background = new SolidColorBrush(ColActiveBorder);
            PowerGlowOuter.Background = new SolidColorBrush(ColActiveBorder);
            if (!PowerGlow.Classes.Contains("powerPulse"))
                PowerGlow.Classes.Add("powerPulse");
            if (!PowerGlowOuter.Classes.Contains("powerPulse"))
                PowerGlowOuter.Classes.Add("powerPulse");
            PowerGlow.Opacity = 0.42;
            PowerGlowOuter.Opacity = 0.2;
            _powerOnSinceUtc ??= DateTime.UtcNow;
        }
        else
        {
            PowerChrome.Background = new SolidColorBrush(Color.Parse("#1A1A1A"));
            PowerChrome.BorderBrush = new SolidColorBrush(Color.Parse("#99C8B896"));
            PowerIcon.Stroke = Brushes.White;
            PowerIcon.Opacity = 1;
            PowerGlow.Background = new SolidColorBrush(Color.Parse("#C8B896"));
            PowerGlowOuter.Background = new SolidColorBrush(Color.Parse("#C8B896"));
            PowerGlow.Classes.Remove("powerPulse");
            PowerGlowOuter.Classes.Remove("powerPulse");
            PowerGlow.Opacity = 0.28;
            PowerGlowOuter.Opacity = 0.12;
            _powerOnSinceUtc = null;
        }
        UpdatePowerSubStatus();

        // Switches = intent (armed for next Power), not live service state.
        _suppressToggleEvents = true;
        try
        {
            if (DiscordSwitch.IsChecked != _settings.WantDiscord)
                DiscordSwitch.IsChecked = _settings.WantDiscord;
            if (YoutubeSwitch.IsChecked != _settings.WantYoutube)
                YoutubeSwitch.IsChecked = _settings.WantYoutube;
            if (TgSwitch.IsChecked != _settings.WantTelegram)
                TgSwitch.IsChecked = _settings.WantTelegram;
            if (AiSwitch.IsChecked != _settings.WantAi)
                AiSwitch.IsChecked = _settings.WantAi;
        }
        finally { _suppressToggleEvents = false; }

        UiChanged?.Invoke();
    }

    private void UpdatePowerSubStatus()
    {
        if (PowerSubStatus == null) return;
        if (_powerBusy || IsDpiConnecting(BoostTarget.Discord) || (_youtubeConnecting && !_youtubeOn))
        {
            var parts = new List<string>();
            if (_settings.WantDiscord && (!_discordOn || IsDpiConnecting(BoostTarget.Discord)))
                parts.Add("Discord");
            if (_settings.WantYoutube && !_youtubeOn)
                parts.Add("YouTube");
            if (_settings.WantAi && !_aiOn)
                parts.Add("ИИ");
            if (_settings.WantTelegram && !_telegramOn)
                parts.Add("Telegram");
            PowerSubStatus.Text = parts.Count == 0
                ? "Подключение…"
                : "Поднимаем " + string.Join(", ", parts) + "…";
            PowerSubStatus.IsVisible = true;
            return;
        }
        if (PowerBundleOn && _powerOnSinceUtc is DateTime since)
        {
            var elapsed = DateTime.UtcNow - since;
            var clock = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
            PowerSubStatus.Text = "Работает · " + clock;
            PowerSubStatus.IsVisible = true;
            return;
        }
        if (PowerBundleOn)
        {
            PowerSubStatus.Text = "Работает";
            PowerSubStatus.IsVisible = true;
            return;
        }
        PowerSubStatus.Text = "";
        PowerSubStatus.IsVisible = false;
    }

    private static void ApplyStatusPill(
        Border pill,
        Avalonia.Controls.Shapes.Ellipse dot,
        bool show,
        bool online,
        bool connecting,
        bool failed)
    {
        pill.IsVisible = show;
        if (!show) return;
        if (connecting)
        {
            dot.Fill = new SolidColorBrush(Color.Parse("#C8B896"));
            pill.Background = new SolidColorBrush(Color.Parse("#33C8B896"));
            pill.BorderBrush = new SolidColorBrush(Color.Parse("#66C8B896"));
        }
        else if (online)
        {
            dot.Fill = new SolidColorBrush(ColActiveBorder);
            pill.Background = new SolidColorBrush(Color.Parse("#3312B76A"));
            pill.BorderBrush = new SolidColorBrush(Color.Parse("#5532DC8C"));
        }
        else if (failed)
        {
            dot.Fill = new SolidColorBrush(Color.Parse("#FF6B6B"));
            pill.Background = new SolidColorBrush(Color.Parse("#33FF6B6B"));
            pill.BorderBrush = new SolidColorBrush(Color.Parse("#66FF6B6B"));
        }
        else
        {
            dot.Fill = new SolidColorBrush(Color.Parse("#94A3B8"));
            pill.Background = new SolidColorBrush(Color.Parse("#14FFFFFF"));
            pill.BorderBrush = new SolidColorBrush(Color.Parse("#22C8B896"));
        }
    }

    /// <summary>
    /// DPI card mid-connect. YouTube/Twitch/Telegram busy must NOT flash Discord as «Подключение».
    /// </summary>
    private bool IsDpiConnecting(BoostTarget t) => t switch
    {
        BoostTarget.Discord => _intentDiscord || _busyTarget == BoostTarget.Discord,
        _ => false
    };

    private void RefreshHealthSummary()
    {
        // Service names live in status pills — don't duplicate under the title.
        UpdateStatusUi(EngineAlive || PowerBundleOn || _telegramOn || _gamesOn);
        UiChanged?.Invoke();
    }

    private void SetBusy(BoostTarget? target)
    {
        // DPI busy only — never steal YouTube/Twitch/Telegram connecting flags
        if (target is BoostTarget.Youtube or BoostTarget.Twitch or BoostTarget.Telegram)
            return;
        _busyTarget = target;
        RefreshCards();
        if (target is BoostTarget.Discord)
            StatusText.Text = "Подключение";
        else if (!_youtubeConnecting && !_twitchConnecting && !_telegramConnecting)
        {
            var st = StatusText.Text ?? "";
            if (st == "Подключение" || st.StartsWith("Подключение", StringComparison.Ordinal) ||
                st.StartsWith("Подбор", StringComparison.Ordinal) ||
                st.StartsWith("Ищем", StringComparison.Ordinal))
                StatusText.Text = EngineAlive ? "Работает" : "Готов";
        }
    }

    private bool IsServiceOn(BoostTarget t) => t switch
    {
        BoostTarget.Discord => _discordOn,
        BoostTarget.Youtube => _youtubeOn,
        BoostTarget.Twitch => _twitchOn,
        BoostTarget.Telegram => _telegramOn,
        _ => false
    };

    private async Task ToggleOrBoostAsync(BoostTarget target)
    {
        // YouTube / Twitch = NL HY2 media TUN (per-card domains), not Discord DPI
        if (target == BoostTarget.Youtube)
        {
            await ToggleYoutubeTunnelAsync();
            return;
        }

        if (target == BoostTarget.Twitch)
        {
            await ToggleTwitchTunnelAsync();
            return;
        }

        // Discord Soft connecting: ignore re-clicks for 60s (was cancelling Soft mid-probe)
        if (_busyTarget == BoostTarget.Discord && _intentDiscord)
        {
            var connectingFor = DateTime.UtcNow - _discordSoftStartedUtc;
            if (connectingFor < TimeSpan.FromSeconds(60))
            {
                Log($"Discord Soft: подожди подбор стратегии ({(int)connectingFor.TotalSeconds}s) — не жми повторно");
                StatusText.Text = "Подбор стратегии…";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
                return;
            }
            SetDpiIntent(BoostTarget.Discord, false);
            CancelCurrentOp();
            SetBusy(null);
            RefreshCards();
            Log("Discord Soft: отменено пользователем");
            return;
        }
        if (IsServiceOn(BoostTarget.Discord))
        {
            SetServiceOn(BoostTarget.Discord, false);
            SetDpiIntent(BoostTarget.Discord, false);
            RefreshCards();
            await TurnOffServiceAsync(BoostTarget.Discord, alreadyCleared: true);
            return;
        }
        SetDpiIntent(BoostTarget.Discord, true);
        SetBusy(BoostTarget.Discord);
        await Task.Yield();
        await BoostDiscordAsync();
    }

    private async Task ToggleTwitchTunnelAsync()
    {
        if (_twitchConnecting)
        {
            CancelTwitchOp();
            return;
        }

        if (_twitchOn)
        {
            _twitchOn = false;
            _twitchTunnelOwned = false;
            RefreshCards();
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            UpdateStatusUi(EngineAlive);
            RefreshCards();
            RefreshHealthSummary();
            return;
        }

        _twitchConnecting = true;
        RefreshCards();
        SetStatusProgress("Подключение", "#C8B896");
        await Task.Yield();
        var (ct, gen) = BeginTwitchOp();
        try
        {
            if (_discordOn)
            {
                try { _ = DiscordIpSync.SyncAsync(force: false, ct); } catch { }
            }

            Exception? last = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await RebuildMediaTunnelAsync(ct, forceTwitch: true);
                    if (_tunnelMedia.IsRunning) { last = null; break; }
                    last = new InvalidOperationException("туннель не стартовал");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    Log($"Twitch tunnel try {attempt}/3: {ex.Message}");
                }
                await Task.Delay(400 * attempt, ct);
            }
            if (last != null || !_tunnelMedia.IsRunning)
                throw last ?? new InvalidOperationException("туннель не стартовал");

            await Task.Delay(500, ct);
            var probe = await _health.CheckTargetAsync(BoostTarget.Twitch, ct, fastFail: true);
            Log(probe.Ok
                ? $"Twitch OK ({probe.Detail}, {probe.Ms} ms)"
                : $"Twitch tunnel up · probe soft: {probe.Detail}");

            _twitchOn = true;
            _twitchTunnelOwned = true;
            _twitchConnecting = false;
            _intentTwitch = false;

            if (_discordOn)
                _ = SoftRepairDiscordAfterTunnelAsync(CancellationToken.None);

            UpdateStatusUi(true);
            RefreshCards();
            RefreshHealthSummary();
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentTwitchOp(gen)) return;
            _twitchConnecting = false;
            if (!_twitchOn)
            {
                try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            }
            RefreshCards();
            StatusText.Text = "Таймаут Twitch";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
        catch (Exception ex)
        {
            if (!IsCurrentTwitchOp(gen)) return;
            _twitchConnecting = false;
            _twitchOn = false;
            _twitchTunnelOwned = false;
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            if (_discordOn)
                _ = SoftRepairDiscordAfterTunnelAsync(CancellationToken.None);
            RefreshCards();
            Log("Twitch ERROR: " + ex.Message);
            var tip = ex.Message.Replace("\u001b", "");
            if (tip.Length > 48) tip = tip[..48] + "…";
            StatusText.Text = "Twitch: " + tip;
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF5A64"));
        }
    }

    private bool GetDpiIntent(BoostTarget t) => t switch
    {
        BoostTarget.Discord => _intentDiscord,
        BoostTarget.Youtube => _intentYoutube,
        BoostTarget.Twitch => _intentTwitch,
        _ => false
    };

    private BoostTarget? FirstDpiIntentOrOn()
    {
        if (_intentDiscord || _discordOn) return BoostTarget.Discord;
        return null;
    }

    private void ResetAllBoostState()
    {
        CancelDiscordWatch();
        _discordOn = false;
        _youtubeOn = false;
        _twitchOn = false;
        _telegramOn = false;
        _gamesOn = false;
        _powerBusy = false;
        _discordFail = false;
        _youtubeFail = false;
        _gamesFail = false;
        _telegramFail = false;
        ClearDpiIntents();
        _dpiStrategyId = null;
        _dpiStrategyFile = null;
        _dpiStrategyTitle = null;
        _twitchStrategyFile = null;
        _telegramTunnelOwned = false;
        _twitchTunnelOwned = false;
        _youtubeTunnelOwned = false;
        _discordViaTun = false;
        _youtubeConnecting = false;
        _telegramConnecting = false;
        _twitchConnecting = false;
        _gamesConnecting = false;
        RefreshCards();
    }

    private void SetServiceOn(BoostTarget target, bool on)
    {
        switch (target)
        {
            case BoostTarget.Discord:
                _discordOn = on;
                break;
            case BoostTarget.Youtube:
                _youtubeOn = on;
                break;
            case BoostTarget.Twitch:
                _twitchOn = on;
                break;
        }
    }

    private void RememberDpiStrategy(string id, string file, string title)
    {
        _dpiStrategyId = id;
        _dpiStrategyFile = file;
        _dpiStrategyTitle = title;
    }

    private async Task StopDpiOnlyAsync()
    {
        try { await _picker.StopAllWinwsAsync(); } catch { }
        try { await _zapret2.StopAsync(); } catch { }
        try { await _native.StopAsync(); } catch { }
    }

    private async Task TurnOffServiceAsync(BoostTarget target, bool alreadyCleared = false)
    {
        if (target == BoostTarget.Twitch)
            CancelTwitchOp();
        else if (target == BoostTarget.Discord)
            CancelCurrentOp();

        if (!alreadyCleared)
            SetServiceOn(target, false);
        SetDpiIntent(target, false);

        if (target == BoostTarget.Youtube)
        {
            _youtubeTunnelOwned = false;
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
        }

        if (target == BoostTarget.Twitch)
        {
            _twitchTunnelOwned = false;
            _twitchStrategyFile = null;
            try { await RebuildMediaTunnelAsync(CancellationToken.None); }
            catch (Exception ex) { Log("Twitch tunnel stop: " + ex.Message); }
        }
        else if (target == BoostTarget.Discord)
        {
            CancelDiscordWatch();
            _dpiStrategyFile = null;
            _dpiStrategyId = null;
            _dpiStrategyTitle = null;
            if (_discordViaTun)
            {
                _discordViaTun = false;
                try { await _tunnelDiscord.StopAsync(); } catch { }
            }
            else
            {
                try { await _picker.StopDiscordAsync(); } catch { }
            }
        }

        // WinDivert cleanup only when Discord DPI is fully off (HY2 TUN is unrelated).
        if (!_discordOn)
        {
            try { await _zapret2.StopAsync(); } catch { }
            try { await _native.StopAsync(); } catch { }
            if (_dnsApplied)
            {
                try
                {
                    var (ok, msg) = await DohHelper.RestoreAsync();
                    Log(ok ? msg : ("DNS restore: " + msg));
                }
                catch (Exception ex) { Log("DNS restore: " + ex.Message); }
                _dnsApplied = false;
            }
            try { await WinDivertCleanup.RunAsync(); } catch { }
        }

        _twitchConnecting = false;
        SetBusy(null);
        UpdateStatusUi(EngineAlive);
        RefreshCards();
        RefreshHealthSummary();
    }

    private static void SetCardLooks(Border card, Color bg, TextBlock label, string idleText, bool active)
    {
        card.Background = new SolidColorBrush(active ? ColActive : bg);
        card.BorderBrush = active
            ? new SolidColorBrush(ColActiveBorder)
            : new SolidColorBrush(Colors.Transparent);
        card.BorderThickness = active ? new Avalonia.Thickness(3) : new Avalonia.Thickness(0);
        // idleText may already be «ОНЛАЙН · TUN» for Games
        label.Text = active
            ? (string.IsNullOrEmpty(idleText) || idleText == "Подключение" ? "ОНЛАЙН" : idleText)
            : idleText;
        label.Foreground = new SolidColorBrush(active ? Colors.White : Color.Parse("#FFFFFFCC"));
    }

    private bool EngineAlive =>
        _zapret2.IsRunning || _native.IsRunning || _picker.GamesDivertRunning ||
        _winwsDiscord.IsRunning || _winwsGames.IsRunning ||
        _tunnelMedia.IsRunning || _tunnelTg.IsRunning || _tunnelDiscord.IsRunning;

    private void PersistUiSettings() => SettingsStore.Save(_settings);

    private static void Log(string msg) => Logger.Info(msg);

    /// <summary>Tray remote listens for live status / toggle sync.</summary>
    public event Action? UiChanged;

    public bool TrayPowerOn => PowerBundleOn;
    public bool TrayPowerBusy => _powerBusy;
    public bool TrayWantTelegram
    {
        get => _settings.WantTelegram;
        set
        {
            _settings.WantTelegram = value;
            PersistUiSettings();
            RefreshCards();
            UiChanged?.Invoke();
        }
    }
    public bool TrayWantGames
    {
        get => _settings.GamesEnabled;
        set
        {
            _settings.GamesEnabled = value;
            PersistUiSettings();
            RefreshCards();
            UiChanged?.Invoke();
        }
    }
    public bool TrayDiscordLive => _discordOn;
    public bool TrayYoutubeLive => _youtubeOn;
    public bool TrayGamesLive => _gamesOn;
    public bool TrayTelegramLive => _telegramOn;
    public bool TrayDiscordConn => IsDpiConnecting(BoostTarget.Discord) || (_powerBusy && !_discordOn);
    public bool TrayYoutubeConn => _youtubeConnecting && !_youtubeOn || (_powerBusy && !_youtubeOn);
    public bool TrayGamesConn => _gamesConnecting && !_gamesOn;
    public bool TrayTelegramConn => _telegramConnecting && !_telegramOn;

    public async Task TrayTogglePowerAsync()
    {
        if (_powerBusy) return;
        if (PowerBundleOn) await PowerOffAsync();
        else await PowerOnAsync();
        UiChanged?.Invoke();
    }

    public void TrayShowCoffee()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        OnCoffee(null, new RoutedEventArgs());
    }

    public void TrayRunDns()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        SetTab("service");
        OnDnsCheck(null, new RoutedEventArgs());
    }

    public void TrayRunDiag()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        SetTab("service");
        OnDiagnostics(null, new RoutedEventArgs());
    }

    private void UpdateStatusUi(bool on)
    {
        if (on)
        {
            StatusText.Text = "Работает";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#5CC494"));
        }
        else
        {
            StatusText.Text = "Готов";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#7A8498"));
        }
    }

    private async Task StopAllAsync()
    {
        CancelDiscordWatch();
        try { await _tunnelMedia.StopAsync(); } catch { }
        try { await _tunnelTg.StopAsync(); } catch { }
        try { await _tunnelDiscord.StopAsync(); } catch { }
        _discordViaTun = false;
        await _zapret2.StopAsync();
        await _native.StopAsync();
        await _picker.StopAllWinwsAsync();
        try { await WinDivertCleanup.RunAsync(); } catch { }
        if (_dnsApplied)
        {
            try
            {
                var (ok, msg) = await DohHelper.RestoreAsync();
                Log(ok ? msg : ("DNS restore: " + msg));
            }
            catch (Exception ex) { Log("DNS restore: " + ex.Message); }
            _dnsApplied = false;
        }
    }

    public async Task StopFromTrayAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _twitchCts?.Cancel(); } catch { }
        try { _tgCts?.Cancel(); } catch { }
        try { _ytCts?.Cancel(); } catch { }
        Interlocked.Increment(ref _opGen);
        Interlocked.Increment(ref _twitchGen);
        Interlocked.Increment(ref _tgGen);
        Interlocked.Increment(ref _ytGen);
        // Heavy stop off caller thread; UI updates marshal back
        await Task.Run(async () =>
        {
            try { await StopAllAsync(); }
            catch (Exception ex) { Log("Tray stop: " + ex.Message); }
        }).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ResetAllBoostState();
            UpdateStatusUi(false);
        });
        Log("Stopped (tray).");
    }

    private string? GetPrefer(BoostTarget t) => t switch
    {
        BoostTarget.Discord => _settings.LastFlowsealDiscord ?? _settings.LastFlowsealStrategy,
        BoostTarget.Youtube => _settings.LastFlowsealYoutube ?? _settings.LastFlowsealDiscord,
        BoostTarget.Twitch => _settings.LastFlowsealTwitch,
        _ => null
    };

    private void SavePrefer(BoostTarget t, string id)
    {
        switch (t)
        {
            case BoostTarget.Discord: _settings.LastFlowsealDiscord = id; break;
            case BoostTarget.Youtube: _settings.LastFlowsealYoutube = id; break;
            case BoostTarget.Twitch: _settings.LastFlowsealTwitch = id; break;
        }
        SettingsStore.Save(_settings);
    }

    private void SetStatusProgress(string text, string colorHex)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetStatusProgress(text, colorHex));
            return;
        }
        // UI: never show legacy «Подбор…» — always «Подключение…»
        if (string.IsNullOrWhiteSpace(text) ||
            text.StartsWith("Подбор", StringComparison.OrdinalIgnoreCase))
            text = "Подключение…";
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(Color.Parse(colorHex));
    }

    private async Task EnsureSessionPreparedAsync(CancellationToken ct, bool killOtherWorkers)
    {
        if (!_sessionPrepared)
        {
            Log("NetworkFix...");
            Log(await NetworkFix.PrepareForDpiAsync());
            await WinDivertCleanup.RunAsync();
            if (_settings.EnableDoh)
            {
                Log("DNS (whitelist probe)…");
                var (dohOk, dohMsg) = await DohHelper.ApplyAsync();
                _dnsApplied = dohOk;
                Log(dohOk ? dohMsg : ("DNS: " + dohMsg));
            }
            _sessionPrepared = true;
        }
        else if (killOtherWorkers && !AnyDpiOn)
        {
            await WinDivertCleanup.KillWorkersAsync();
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task SyncDiscordIpsQuietAsync(CancellationToken ct)
    {
        try
        {
            var (ipOk, ipMsg) = await DiscordIpSync.SyncAsync(force: false, ct);
            if (ipOk && !ipMsg.Contains("cached", StringComparison.OrdinalIgnoreCase) &&
                !ipMsg.Contains("stamp", StringComparison.OrdinalIgnoreCase))
                Log(ipMsg);
        }
        catch (Exception ex) { Log("Discord IPs: " + ex.Message); }
    }

    /// <summary>
    /// Discord via FR HY2 TUN (OnixBoostDC). Linux only — Electron Soft/nfqws often fails.
    /// Windows Discord card is Soft-only (Flowseal/winws + zapret2); no HY2 fallback.
    /// </summary>
    private async Task BoostDiscordTunAsync(CancellationToken ct, int gen)
    {
        try
        {
            SetBusy(BoostTarget.Discord);
            RefreshCards();
            SetStatusProgress("Подключение", "#C8B896");
            try { await _picker.StopDiscordAsync(); } catch { }
            await SyncDiscordIpsQuietAsync(ct);

            if (PlatformOs.IsLinux)
            {
                LinuxElevate.InvalidatePrivilegeCache();
                if (!LinuxElevate.IsRoot && !LinuxElevate.TunnelCapsReady)
                {
                    try { await LinuxElevate.EnsureSoftPrivilegesAsync(); } catch { }
                    LinuxElevate.InvalidatePrivilegeCache();
                    if (!LinuxElevate.TunnelCapsReady)
                    {
                        await LinuxDiagnose.LogAsync("Discord TUN: no CAP_NET_ADMIN on sing-box").ConfigureAwait(false);
                        throw new InvalidOperationException(
                            "Discord TUN: нет cap_net_admin на sing-box (после install caps сбрасываются).\n" +
                            LinuxElevate.CapsHint);
                    }
                }
            }

            Exception? last = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _tunnelDiscord.StartDiscordTunAsync();
                    if (_tunnelDiscord.IsRunning) { last = null; break; }
                    last = new InvalidOperationException("Discord TUN не стартовал");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    Log($"Discord TUN try {attempt}/3: {ex.Message}");
                }
                await Task.Delay(500 * attempt, ct);
            }
            if (last != null || !_tunnelDiscord.IsRunning)
                throw last ?? new InvalidOperationException("Discord TUN не стартовал");

            await Task.Delay(PlatformOs.IsWindows ? 1200 : 700, ct);
            var probe = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: false);
            Log(probe.Ok
                ? $"Discord TUN OK ({probe.Detail}, {probe.Ms} ms)"
                : $"Discord TUN up · probe soft: {probe.Detail}");

            _discordOn = true;
            _intentDiscord = false;
            _discordViaTun = true;
            RememberDpiStrategy(
                PlatformOs.IsWindows ? "tun-win" : "tun-linux",
                PlatformOs.IsWindows ? "tun-win" : "tun-linux",
                "HY2 TUN");
            SetBusy(null);
            UpdateStatusUi(true);
            RefreshCards();
            RefreshHealthSummary();
            Log("Discord ONLINE (HY2 TUN OnixBoostDC → RU:4443→FR)");
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentOp(gen)) return;
            _discordViaTun = false;
            _intentDiscord = false;
            SetBusy(null);
            try { await _tunnelDiscord.StopAsync(); } catch { }
            RefreshCards();
            StatusText.Text = "Таймаут Discord";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
        catch (Exception ex)
        {
            if (!IsCurrentOp(gen)) return;
            _discordViaTun = false;
            _intentDiscord = false;
            _discordOn = false;
            SetBusy(null);
            try { await _tunnelDiscord.StopAsync(); } catch { }
            RefreshCards();
            Log("Discord TUN ERROR: " + ex.Message);
            var needCaps = PlatformOs.IsLinux && (
                !LinuxElevate.TunnelCapsReady ||
                ex.Message.Contains("fix-caps", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("cap_net", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("права", StringComparison.OrdinalIgnoreCase));
            if (needCaps)
                Log(LinuxElevate.CapsHint);
            var oneLine = ex.Message.Replace('\n', ' ').Trim();
            if (oneLine.Length > 72) oneLine = oneLine[..69] + "…";
            StatusText.Text = needCaps ? "Не удалось · fix-caps.sh" : ("TUN: " + oneLine);
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
    }

    private async Task BoostDiscordAsync()
    {
        var (ct, gen) = BeginOp();
        CancelDiscordWatch();
        string? lastSid = null;
        string? lastTitle = null;
        string? lastFile = null;
        try
        {
            SetBusy(BoostTarget.Discord);
            _discordSoftStartedUtc = DateTime.UtcNow;
            RefreshCards();
            SetStatusProgress("Подключение", "#C8B896");
            _ = Task.Run(PersistUiSettings);
            await Task.Yield();

            // Linux Discord: Soft/nfqws often leaves Electron on "Starting" — HY2 TUN is primary.
            // If TUN fails (caps/HY2), fall through to a short Soft sweep (updated Flowseal ALT9+).
            if (PlatformOs.IsLinux)
            {
                Log("Discord Linux: HY2 TUN primary…");
                try
                {
                    await BoostDiscordTunAsync(ct, gen);
                    if (_discordOn) return;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log("Discord Linux TUN fail → Soft fallback: " + ex.Message);
                }

                if (!LinuxElevate.SoftCapsReady && !LinuxElevate.IsRoot)
                {
                    await FailDpiConnectAsync(false, "Discord TUN/Soft");
                    return;
                }

                Log("Discord Linux: Soft fallback (Flowseal ALT9+, nfqws)…");
                SetBusy(BoostTarget.Discord);
                SetStatusProgress("Подключение…", "#C8B896");
                await EnsureSessionPreparedAsync(ct, killOtherWorkers: !_twitchOn && !_youtubeOn && !_telegramOn);
                await SyncDiscordIpsQuietAsync(ct);
                var (softSid, softTitle, softFile) = await _picker.FindWorkingDiscordAsync(
                    Log, ct, GetPrefer(BoostTarget.Discord),
                    maxStrategies: 8,
                    status: _ => SetStatusProgress("Подключение…", "#C8B896"));
                if (softSid != null && !string.IsNullOrEmpty(softFile))
                {
                    SavePrefer(BoostTarget.Discord, softSid);
                    await FinishDiscordOnlineAsync(ct, softSid, softFile, softTitle ?? softSid, probeOk: true);
                    return;
                }
                try { await _picker.StopDiscordAsync(); } catch { }
                await FailDpiConnectAsync(false, "Discord Linux TUN+Soft");
                return;
            }

            // Clash/v2rayN :10809 kills Soft probes + Discord.exe — clear before anything else
            try { SystemProxyHelper.ClearForeignProxyForSoft(); } catch { }

            await EnsureSessionPreparedAsync(ct, killOtherWorkers: !_twitchOn && !_youtubeOn && !_telegramOn);
            await SyncDiscordIpsQuietAsync(ct);

            // Windows Discord Soft = Flowseal/winws1 like 2.9.4; zapret2 only as fallback inside picker
            var prefer = GetPrefer(BoostTarget.Discord);
            var reuseFile = !string.IsNullOrEmpty(_dpiStrategyFile)
                ? _dpiStrategyFile
                : StrategyAutoPicker.ResolveArgsFile(prefer ?? "");
            if (!string.IsNullOrEmpty(reuseFile))
            {
                try
                {
                    Log("Discord Soft: reuse «" + Path.GetFileName(reuseFile) + "»…");
                    await _picker.StartDiscordAsync(reuseFile, gamesAlsoOn: false);
                    lastFile = reuseFile;
                    lastSid = prefer ?? _dpiStrategyId ?? Path.GetFileNameWithoutExtension(reuseFile);
                    lastTitle = _dpiStrategyTitle ?? lastSid;
                    await Task.Delay(1800, ct);
                    if (await AcceptComboAsync(true, false, false, ct, retries: 3))
                    {
                        await FinishDiscordOnlineAsync(ct, lastSid, reuseFile, lastTitle, probeOk: true);
                        return;
                    }
                    Log("Discord Soft reuse: probe fail — sweep");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { Log("Discord Soft reuse: probe timeout"); }
                catch (Exception ex) { Log("Discord Soft reuse: " + ex.Message); }
            }

            Log("Discord Soft: Flowseal/winws (2.9.4 path)…");
            var (sid, stitle, sfile) = await _picker.FindWorkingDiscordAsync(
                Log, ct, prefer,
                maxStrategies: 14,
                status: _ => SetStatusProgress("Подключение…", "#C8B896"));

            if (sid != null && !string.IsNullOrEmpty(sfile))
            {
                lastSid = sid;
                lastTitle = stitle ?? sid;
                lastFile = sfile;
                if (await AcceptComboAsync(true, false, false, ct, retries: 2))
                {
                    SavePrefer(BoostTarget.Discord, sid);
                    await FinishDiscordOnlineAsync(ct, sid, sfile, stitle ?? sid, probeOk: true);
                    return;
                }
                Log("Discord Soft: gateway was OK in sweep — ONLINE");
                SavePrefer(BoostTarget.Discord, sid);
                await FinishDiscordOnlineAsync(ct, sid, sfile, stitle ?? sid, probeOk: true);
                return;
            }

            try { await _picker.StopDiscordAsync(); } catch { }
            await FailDpiConnectAsync(false, "Discord Soft (Flowseal/zapret2)");
            return;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Stray probe timeout bubbled as OCE — treat as Soft fail, not user cancel
            if (!IsCurrentOp(gen)) return;
            Log("Discord Soft: probe OCE (не отмена) — продолжаем fail path");
            try { await _picker.StopDiscordAsync(); } catch { }
            await FailDpiConnectAsync(false, "Discord Soft (probe timeout)");
            return;
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentOp(gen)) return;
            // Deadline: only ONLINE if gateway really answers
            var file = lastFile ?? _dpiStrategyFile;
            if (!string.IsNullOrEmpty(file))
            {
                try
                {
                    await _picker.StartDiscordAsync(file, gamesAlsoOn: false);
                    await Task.Delay(800, CancellationToken.None);
                    var p = await _health.CheckTargetAsync(BoostTarget.Discord, CancellationToken.None, fastFail: false);
                    if (p.Ok)
                    {
                        var sid = lastSid ?? _dpiStrategyId ?? "timeout";
                        var title = lastTitle ?? _dpiStrategyTitle ?? sid;
                        Log($"Discord: deadline but gateway OK ({p.Ms} ms)");
                        await FinishDiscordOnlineAsync(CancellationToken.None, sid, file, title, probeOk: true);
                        return;
                    }
                }
                catch { }
            }
            try { await _picker.StopDiscordAsync(); } catch { }
            Log("Discord: таймаут/отмена");
            if (!_discordOn) _intentDiscord = false;
            SetBusy(null);
            RefreshCards();
            UpdateStatusUi(EngineAlive);
            StatusText.Text = "Таймаут — попробуй ещё";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
        catch (Exception ex)
        {
            if (!IsCurrentOp(gen)) return;
            try { await _picker.StopDiscordAsync(); } catch { }
            var needsCaps = PlatformOs.IsLinux &&
                            (ex.Message.Contains("fix-caps", StringComparison.OrdinalIgnoreCase) ||
                             ex.Message.Contains("права", StringComparison.OrdinalIgnoreCase) ||
                             ex.Message.Contains("NFQUEUE", StringComparison.OrdinalIgnoreCase) ||
                             !LinuxElevate.SoftReady);
            if (needsCaps)
            {
                Log("Soft fail (права): " + ex.Message);
                Log(LinuxElevate.CapsHint);
                if (!_discordOn) _intentDiscord = false;
                SetBusy(null);
                RefreshCards();
                UpdateStatusUi(EngineAlive);
                StatusText.Text = "Не удалось · fix-caps.sh";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
                return;
            }
            if (!_discordOn) _intentDiscord = false;
            SetBusy(null);
            RefreshCards();
            UpdateStatusUi(EngineAlive);
            Log("ERROR: " + ex.Message);
            StatusText.Text = "Ошибка";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF5A64"));
        }
    }

    private async Task FinishDiscordOnlineAsync(
        CancellationToken ct, string sid, string sfile, string stitle, bool probeOk)
    {
        await FinishDpiSuccessAsync(true, false, false, ct, sid, sfile, stitle);
        // Media DPI stays on Games slot; Discord does not rebuild it.
        StartDiscordWatchdog();
        if (!probeOk)
            Log("Discord ONLINE (soft) — watchdog will recheck");
        else
            Log("Discord ONLINE — gateway OK");
    }

    /// <summary>
    /// While Discord card is ON: if gateway dies for real, restart winws without thrashing Discord TLS.
    /// </summary>
    private void StartDiscordWatchdog()
    {
        CancelDiscordWatch();
        var cts = new CancellationTokenSource();
        _discordWatchCts = cts;
        var gen = Interlocked.Increment(ref _discordWatchGen);
        _ = DiscordWatchLoopAsync(cts.Token, gen);
    }

    private async Task DiscordWatchLoopAsync(CancellationToken ct, int gen)
    {
        var consecutiveFails = 0;
        // Linux: Discord Electron "Starting" + Soft settle — don't thrash nfqws mid-handshake
        var bootDelay = PlatformOs.IsLinux ? 70 : 40;
        var failNeed = PlatformOs.IsLinux ? 3 : 2;
        var failWait = PlatformOs.IsLinux ? 20 : 12;
        var okInterval = PlatformOs.IsLinux ? 45 : 35;
        try
        {
            // Let Discord finish "Checking for updates" / Starting before first probe
            await Task.Delay(TimeSpan.FromSeconds(bootDelay), ct);
            while (!ct.IsCancellationRequested && gen == Volatile.Read(ref _discordWatchGen))
            {
                if (!_discordOn || gen != Volatile.Read(ref _discordWatchGen))
                    break;

                var d = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: true);
                if (d.Ok)
                {
                    consecutiveFails = 0;
                    await Task.Delay(TimeSpan.FromSeconds(okInterval), ct);
                    continue;
                }

                consecutiveFails++;
                if (consecutiveFails < failNeed)
                {
                    Log($"Discord watchdog: soft fail ({d.Detail}) — wait");
                    await Task.Delay(TimeSpan.FromSeconds(failWait), ct);
                    continue;
                }

                Log($"Discord watchdog: down ×{consecutiveFails} ({d.Detail}) — repair…");
                SetStatusProgress("Подключение", "#C8B896");

                var repaired = false;
                if (!string.IsNullOrEmpty(_dpiStrategyFile))
                {
                    try
                    {
                        await _picker.StartDiscordAsync(_dpiStrategyFile, gamesAlsoOn: false);
                        await Task.Delay(PlatformOs.IsLinux ? 1800 : 900, ct);
                        var again = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: false);
                        if (again.Ok)
                        {
                            Log($"Discord watchdog OK reuse ({again.Ms} ms)");
                            repaired = true;
                            consecutiveFails = 0;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log("Discord watchdog reuse: " + ex.Message); }
                }

                // Linux: prefer reuse only — full sweep mid-session kills Discord TLS more often than it helps
                if (!repaired && !ct.IsCancellationRequested && _discordOn && !PlatformOs.IsLinux)
                {
                    try
                    {
                        var prefer = GetPrefer(BoostTarget.Discord);
                        var (sid, stitle, sfile) = await _picker.FindWorkingDiscordAsync(
                            Log, ct, prefer, maxStrategies: 0,
                            status: _ => SetStatusProgress("Подключение…", "#C8B896"),
                            gamesAlsoOn: false);
                        if (sid != null && !string.IsNullOrEmpty(sfile))
                        {
                            SavePrefer(BoostTarget.Discord, sid);
                            RememberDpiStrategy(sid, sfile, stitle ?? sid);
                            Log($"Discord watchdog OK sweep: {stitle}");
                            repaired = true;
                            consecutiveFails = 0;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log("Discord watchdog sweep: " + ex.Message); }
                }

                if (_discordOn)
                {
                    UpdateStatusUi(true);
                    RefreshCards();
                    RefreshHealthSummary();
                    if (!repaired)
                        Log("Discord watchdog: still down — will retry");
                }

                await Task.Delay(TimeSpan.FromSeconds(repaired ? okInterval : (PlatformOs.IsLinux ? 25 : 18)), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("Discord watchdog: " + ex.Message); }
    }


    private async Task FailDpiConnectAsync(bool extending, string label)
    {
        Log("Не удалось подключить: " + label);
        if (PlatformOs.IsLinux)
        {
            try { await LinuxDiagnose.LogAsync("Fail " + label); } catch { }
            Log(LinuxElevate.CapsHint);
        }
        if (!_discordOn) _intentDiscord = false;
        SetBusy(null);
        RefreshCards();
        UpdateStatusUi(EngineAlive);
        RefreshHealthSummary();
        // No modal dialog — ShowDialog blocked close when Soft elevate hung.
        StatusText.Text = PlatformOs.IsLinux ? "Не удалось · fix-caps.sh" : "Не удалось";
        StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        await Task.CompletedTask;
    }

    /// <summary>
    /// Discord DPI + Media DPI are independent — only refresh Discord Flowseal.
    /// </summary>
    private async Task RefreshDualExclusiveAsync()
    {
        if (!_discordOn || string.IsNullOrEmpty(_dpiStrategyFile))
            return;
        try
        {
            Log("Discord Flowseal refresh (Media untouched)…");
            await _picker.StartDiscordAsync(_dpiStrategyFile, gamesAlsoOn: false);
        }
        catch (Exception ex)
        {
            Log("Dual refresh: " + ex.Message);
        }
    }

    /// <summary>Mark every requested DPI card ON and clear their connect intents.</summary>
    private void CommitDpiIntents(bool wantDiscord, bool wantYoutube, bool wantTwitch)
    {
        if (wantDiscord)
        {
            _discordOn = true;
            _discordFail = false;
            _intentDiscord = false;
        }
        if (wantYoutube)
        {
            _youtubeOn = true;
            _youtubeFail = false;
            _intentYoutube = false;
        }
        if (wantTwitch)
        {
            _twitchOn = true;
            _intentTwitch = false;
        }
    }

    private async Task FinishDpiSuccessAsync(
        bool wantDiscord, bool wantYoutube, bool wantTwitch, CancellationToken ct,
        string sid, string sfile, string stitle)
    {
        RememberDpiStrategy(sid, sfile, stitle);
        CommitDpiIntents(wantDiscord, wantYoutube, wantTwitch);
        Log($"OK via {stitle}");
        // Discord finish must not restart Media DPI or a healthy Telegram TUN.
        SetBusy(null);
        UpdateStatusUi(true);
        RefreshCards();
        RefreshHealthSummary();
        await Task.CompletedTask;
    }

    /// <summary>
    /// YouTube / Twitch → one media HY2 process (:17890 + PAC). Never stops Telegram.
    /// </summary>
    private async Task RebuildMediaTunnelAsync(
        CancellationToken ct,
        bool forceYoutube = false,
        bool forceTwitch = false,
        bool forceAi = false)
    {
        var wantYt = forceYoutube || _youtubeOn;
        var wantTwitch = forceTwitch || _twitchOn;
        var wantAi = forceAi || _aiTunnelOwned || (_settings.WantAi && (_aiOn || _powerBusy));

        // Drop leftover Media winws DPI from 2.8.89 experiments — HY2 owns YT/Twitch/AI now.
        try { await _picker.StopGamesAsync(); } catch { }

        if (!wantYt && !wantTwitch && !wantAi)
        {
            if (_youtubeTunnelOwned || _twitchTunnelOwned || _aiTunnelOwned || _tunnelMedia.IsRunning)
            {
                try { await _tunnelMedia.StopAsync(); } catch { }
                _youtubeTunnelOwned = false;
                _twitchTunnelOwned = false;
                _aiTunnelOwned = false;
            }
            return;
        }

        ct.ThrowIfCancellationRequested();
        Log($"Media tunnel: YT={wantYt} Twitch={wantTwitch} AI={wantAi} (TG/Discord TUN untouched)");
        await _tunnelMedia.StartMediaAsync(wantYt, wantTwitch, discord: false, ai: wantAi);
        _youtubeTunnelOwned = wantYt;
        _twitchTunnelOwned = wantTwitch;
        _aiTunnelOwned = wantAi;
        await Task.Delay(500, ct);
    }

    /// <summary>Telegram → separate OnixBoostTG HY2 process. Never stops media.</summary>
    private async Task RebuildTelegramTunnelAsync(CancellationToken ct, bool force = false)
    {
        if (force)
            _telegramOn = true;

        try { await _picker.StopGamesAsync(); } catch { }

        if (!_telegramOn)
        {
            if (_telegramTunnelOwned || _tunnelTg.IsRunning)
            {
                try { await _tunnelTg.StopAsync(); } catch { }
                _telegramTunnelOwned = false;
            }
            return;
        }

        ct.ThrowIfCancellationRequested();

        if (_tunnelTg.IsRunning && _tunnelTg.IsTelegramOnly && !force)
        {
            _telegramTunnelOwned = true;
            return;
        }

        Log("Telegram tunnel: start (media process untouched)");
        await _tunnelTg.StartTelegramAsync();
        _telegramTunnelOwned = true;
        await Task.Delay(500, ct);
    }

    /// <summary>Legacy alias — media cards only (Telegram has its own rebuild).</summary>
    private Task RebuildServiceTunnelAsync(
        CancellationToken ct,
        bool forceYoutube = false,
        bool forceTwitch = false) =>
        RebuildMediaTunnelAsync(ct, forceYoutube, forceTwitch);

    private async Task ToggleYoutubeTunnelAsync()
    {
        if (_youtubeConnecting)
        {
            CancelYtOp();
            return;
        }

        if (_youtubeOn)
        {
            _youtubeOn = false;
            _youtubeTunnelOwned = false;
            RefreshCards();
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            UpdateStatusUi(EngineAlive);
            RefreshCards();
            RefreshHealthSummary();
            return;
        }

        _youtubeConnecting = true;
        RefreshCards();
        SetStatusProgress("Подключение", "#C8B896");
        await Task.Yield();
        var (ct, gen) = BeginYtOp();
        try
        {
            if (_discordOn)
            {
                try { _ = DiscordIpSync.SyncAsync(force: false, ct); } catch { }
            }

            Exception? last = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await RebuildMediaTunnelAsync(ct, forceYoutube: true);
                    if (_tunnelMedia.IsRunning) { last = null; break; }
                    last = new InvalidOperationException("туннель не стартовал");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    Log($"YouTube tunnel try {attempt}/3: {ex.Message}");
                }
                await Task.Delay(400 * attempt, ct);
            }
            if (last != null || !_tunnelMedia.IsRunning)
                throw last ?? new InvalidOperationException("туннель не стартовал");

            await Task.Delay(500, ct);
            var probe = await _health.CheckTargetAsync(BoostTarget.Youtube, ct, fastFail: true);
            Log(probe.Ok
                ? $"YouTube OK ({probe.Detail}, {probe.Ms} ms)"
                : $"YouTube tunnel up · probe soft: {probe.Detail}");

            _youtubeOn = true;
            _youtubeFail = false;
            _youtubeTunnelOwned = true;
            _youtubeConnecting = false;

            if (_discordOn)
                _ = SoftRepairDiscordAfterTunnelAsync(CancellationToken.None);

            UpdateStatusUi(true);
            RefreshCards();
            RefreshHealthSummary();
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentYtOp(gen)) return;
            _youtubeConnecting = false;
            if (!_youtubeOn)
            {
                _youtubeFail = true;
                try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            }
            RefreshCards();
            StatusText.Text = "Таймаут YouTube";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
        catch (Exception ex)
        {
            if (!IsCurrentYtOp(gen)) return;
            _youtubeConnecting = false;
            _youtubeOn = false;
            _youtubeFail = true;
            _youtubeTunnelOwned = false;
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            if (_discordOn)
                _ = SoftRepairDiscordAfterTunnelAsync(CancellationToken.None);
            RefreshCards();
            Log("YouTube ERROR: " + ex.Message);
            var tip = ex.Message.Replace("\u001b", "");
            if (tip.Length > 48) tip = tip[..48] + "…";
            StatusText.Text = "YouTube: " + tip;
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF5A64"));
        }
    }

    /// <summary>After HY2 media TUN comes up, re-check Discord and restart Discord winws only.</summary>
    private async Task SoftRepairDiscordAfterTunnelAsync(CancellationToken ct)
    {
        if (!_discordOn || _discordViaTun || string.IsNullOrEmpty(_dpiStrategyFile)) return;
        try
        {
            await Task.Delay(400, ct);
            var d = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: true);
            if (d.Ok)
            {
                Log($"Discord after YT tunnel OK ({d.Ms} ms)");
                return;
            }
            Log($"Discord after YT soft — restart Discord winws: {d.Detail}");
            await _picker.StartDiscordAsync(_dpiStrategyFile, gamesAlsoOn: false);
            await Task.Delay(500, ct);
            d = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: false);
            Log(d.Ok
                ? $"Discord repaired ({d.Ms} ms)"
                : $"Discord still down: {d.Detail}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log("Discord repair: " + ex.Message);
        }
    }

    /// <summary>
    /// Discord and YouTube must really pass when requested (no fake ОНЛАЙН).
    /// Games stays soft — Steam/Epic/Riot probes are unreliable.
    /// </summary>
    private async Task<bool> AcceptComboAsync(
        bool wantDiscord, bool wantYoutube, bool wantTwitch, CancellationToken ct,
        int retries = 0)
    {
        if (wantTwitch && !wantDiscord && !wantYoutube)
            return true;

        for (var attempt = 0; attempt <= retries; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(350, ct);

            Task<(bool Ok, long Ms, string Detail)>? dTask = null;
            Task<(bool Ok, long Ms, string Detail)>? yTask = null;
            // Last attempt: full probe (once). Sweep already used fastFail — don't stack slow confirms.
            var fast = attempt < retries;
            if (wantDiscord) dTask = _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: fast);
            if (wantYoutube) yTask = _health.CheckTargetAsync(BoostTarget.Youtube, ct, fastFail: fast);
            if (dTask != null && yTask != null) await Task.WhenAll(dTask, yTask);
            else if (dTask != null) await dTask;
            else if (yTask != null) await yTask;

            var dOk = true;
            var yOk = true;
            if (dTask != null)
            {
                var d = await dTask;
                dOk = d.Ok;
                if (!dOk && attempt == retries) Log($"Discord fail: {d.Detail}");
            }
            if (yTask != null)
            {
                var y = await yTask;
                yOk = y.Ok;
                if (!yOk && attempt == retries) Log($"YouTube fail: {y.Detail}");
            }
            if (dOk && yOk)
            {
                if (wantTwitch)
                {
                    var g = await _health.CheckTargetAsync(BoostTarget.Twitch, ct, fastFail: true);
                    if (!g.Ok) Log($"Games soft: {g.Detail}");
                }
                return wantDiscord || wantYoutube || wantTwitch;
            }
        }
        return false;
    }

    /// <summary>Telegram HY2 — started from Power when WantTelegram is armed.</summary>
    private async Task StartTelegramAsync()
    {
        if (_telegramOn || _telegramConnecting) return;

        _telegramConnecting = true;
        RefreshCards();
        SetStatusProgress("Подключение", "#C8B896");
        await Task.Yield();
        var (ct, gen) = BeginTgOp();
        try
        {
            for (var round = 1; round <= 6; round++)
            {
                ct.ThrowIfCancellationRequested();

                _telegramOn = true;
                try
                {
                    await RebuildTelegramTunnelAsync(ct, force: true);
                }
                catch
                {
                    _telegramOn = false;
                    throw;
                }

                if (!_tunnelTg.IsRunning)
                {
                    _telegramOn = false;
                    Log($"Telegram tunnel down (round {round})");
                    StatusText.Text = $"Telegram… {round}";
                    StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
                    await Task.Delay(1000, ct);
                    continue;
                }

                var probe = await _health.CheckTelegramStrictAsync(ct);
                Log(probe.Ok
                    ? $"Telegram OK ({probe.Detail}, {probe.Ms} ms)"
                    : $"Telegram tunnel up · probe soft: {probe.Detail}");

                if (_discordOn)
                {
                    var d = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: true);
                    if (!d.Ok)
                        Log($"Discord after TG: {d.Detail}");
                }

                MarkTelegramOnline(owned: _telegramTunnelOwned);
                return;
            }

            _telegramOn = false;
            _telegramFail = true;
            _telegramConnecting = false;
            try { await RebuildTelegramTunnelAsync(CancellationToken.None); } catch { }
            RefreshCards();
            StatusText.Text = "Telegram не удалось (tunnel down)";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF5A64"));
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentTgOp(gen)) return;
            _telegramConnecting = false;
            if (!_telegramOn)
            {
                _telegramFail = true;
                try { await RebuildTelegramTunnelAsync(CancellationToken.None); } catch { }
            }
            RefreshCards();
        }
        catch (Exception ex)
        {
            if (!IsCurrentTgOp(gen)) return;
            _telegramConnecting = false;
            _telegramOn = false;
            _telegramFail = true;
            try { await RebuildTelegramTunnelAsync(CancellationToken.None); } catch { }
            RefreshCards();
            Log("ERROR: " + ex.Message);
            var tip = ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var needCaps = PlatformOs.IsLinux && (
                tip.Contains("fix-caps", StringComparison.OrdinalIgnoreCase) ||
                tip.Contains("cap_net", StringComparison.OrdinalIgnoreCase) ||
                tip.Contains("CAP_NET", StringComparison.OrdinalIgnoreCase) ||
                tip.Contains("нужны права", StringComparison.OrdinalIgnoreCase));
            if (needCaps)
            {
                Log(LinuxElevate.CapsHint);
                StatusText.Text = "Telegram · fix-caps.sh";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
            }
            else
            {
                if (tip.Length > 90) tip = tip[..90] + "…";
                StatusText.Text = string.IsNullOrWhiteSpace(tip)
                    ? "Telegram не удалось"
                    : ("Telegram: " + tip);
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF5A64"));
            }
        }
    }

    /// <summary>Legacy direct toggle path — keep for wizard/emergency callers.</summary>
    private async void OnBoostTelegram(object? sender, RoutedEventArgs e)
    {
        if (_telegramConnecting)
        {
            CancelTgOp();
            return;
        }

        if (_telegramOn)
        {
            _telegramOn = false;
            RefreshCards();
            await TurnOffTelegramAsync(alreadyCleared: true);
            return;
        }

        await StartTelegramAsync();
    }

    private void MarkTelegramOnline(bool owned)
    {
        _telegramOn = true;
        _telegramFail = false;
        _telegramTunnelOwned = owned;
        _telegramConnecting = false;
        UpdateStatusUi(true);
        RefreshCards();
        RefreshHealthSummary();
    }

    private async Task EnsureGamesTunnelIfNeededAsync(CancellationToken ct) =>
        await RebuildMediaTunnelAsync(ct);

    private async Task EnsureTelegramTunnelIfNeededAsync(CancellationToken ct) =>
        await RebuildTelegramTunnelAsync(ct);

    private async Task TurnOffTelegramAsync(bool alreadyCleared = false)
    {
        if (!alreadyCleared)
            _telegramOn = false;
        _telegramFail = false;
        _telegramTunnelOwned = false;
        try { await RebuildTelegramTunnelAsync(CancellationToken.None); } catch { }

        UpdateStatusUi(EngineAlive);
        RefreshCards();
        RefreshHealthSummary();
    }

    private void OnOpenOnixV(object? sender, RoutedEventArgs e)
    {
        // 1) Telegram desktop (works with TG boost via process route)
        // 2) https://t.me — also routed via HY2 when TG card is ON
        const string deep = "tg://resolve?domain=Onix_Vbot&start=onixboost";
        const string https = "https://t.me/Onix_Vbot?start=onixboost";
        try
        {
            Process.Start(new ProcessStartInfo { FileName = deep, UseShellExecute = true });
            Log("OnixV → Telegram app @Onix_Vbot");
            return;
        }
        catch { /* fall through */ }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = https, UseShellExecute = true });
            Log("OnixV → " + https);
        }
        catch (Exception ex)
        {
            Log("OnixV link: " + ex.Message);
            StatusText.Text = "Откройте @Onix_Vbot в Telegram";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
        }
    }

    private void SetPowerPressed(bool down)
    {
        var s = down ? 0.9 : 1.0;
        if (PowerChrome.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform(1, 1);
            PowerChrome.RenderTransform = st;
        }
        st.ScaleX = s;
        st.ScaleY = s;
    }

    private void OnPowerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(PowerChrome).Properties.IsLeftButtonPressed)
            SetPowerPressed(true);
    }

    private void OnPowerPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        SetPowerPressed(false);

    private void OnPowerPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        SetPowerPressed(false);

    private async void OnPowerClick(object? sender, RoutedEventArgs e)
    {
        SetPowerPressed(false);
        if (_powerBusy) return;
        if (PowerBundleOn) await PowerOffAsync();
        else await PowerOnAsync();
    }

    private async Task PowerOnAsync()
    {
        if (_powerBusy || PowerBundleOn) return;
        _powerBusy = true;
        RefreshCards();
        SetStatusProgress("Подключение", "#C8B896");
        try
        {
            try
            {
                await RemoteTunnelProfile.EnsureAsync();
            }
            catch (Exception ex)
            {
                Log("tunnel profile: " + ex.Message);
                StatusText.Text = "Нет сетевого профиля — проверьте интернет";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#E85D5D"));
                return;
            }

            var rivals = RivalShells.Find();
            if (rivals.Count > 0)
            {
                Log("Найдены другие обходы: " + string.Join(", ", rivals.Select(r => r.Name)));
                StatusText.Text = "Чужой обход мешает — см. Диагностика";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5B942"));
            }
            var vpns = VpnPresence.FindActive();
            if (vpns.Count > 0)
            {
                Log("Активный VPN: " + string.Join(", ", vpns));
                StatusText.Text = "Выключите VPN перед автоподбором — см. Диагностика";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5B942"));
            }

            // Soft = Discord DPI only. AI = media HY2 (TUN if AI-only, else PAC with YT).
            // Soft hostlist must stay free of AI domains (WinDivert overhead).
            AiSoftLists.ApplyWantAi(_settings.WantAi);
            if (_settings.WantDiscord && !_discordOn)
            {
                SetDpiIntent(BoostTarget.Discord, true);
                SetBusy(BoostTarget.Discord);
                await BoostDiscordAsync();
            }
            else if (!_settings.WantDiscord && _discordOn)
            {
                await TurnOffServiceAsync(BoostTarget.Discord);
            }
            _discordFail = _settings.WantDiscord && !_discordOn;

            if (_settings.WantYoutube && !_youtubeOn)
                await ToggleYoutubeTunnelAsync();
            else if (!_settings.WantYoutube && _youtubeOn)
                await TurnOffServiceAsync(BoostTarget.Youtube);
            _youtubeFail = _settings.WantYoutube && !_youtubeOn;

            // ChatGPT / Claude / … via same media proxy as YouTube
            if (_settings.WantAi)
            {
                try
                {
                    await RebuildMediaTunnelAsync(CancellationToken.None, forceAi: true);
                    _aiOn = _aiTunnelOwned && _tunnelMedia.IsRunning;
                    _aiFail = !_aiOn;
                    if (_aiOn)
                    {
                        var withYt = _youtubeOn || _twitchOn;
                        Log(withYt
                            ? "AI HY2+PAC ON (piggy-back on media PAC)"
                            : "AI HY2+TUN ON (OnixBoostAI, no system PAC)");
                    }
                    else Log("AI HY2 failed to start");
                }
                catch (Exception ex)
                {
                    _aiOn = false;
                    _aiFail = true;
                    _aiTunnelOwned = false;
                    Log("AI tunnel: " + ex.Message);
                }
            }
            else
            {
                _aiOn = false;
                _aiFail = false;
                if (_aiTunnelOwned)
                {
                    _aiTunnelOwned = false;
                    try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
                }
            }

            // Games UI removed — never arm Soft games slot
            _settings.GamesEnabled = false;
            if (_gamesOn)
                await SetGamesAsync(false);

            if (_settings.WantTelegram && !_telegramOn && !_telegramConnecting)
                await StartTelegramAsync();
            else if (!_settings.WantTelegram && _telegramOn)
                await TurnOffTelegramAsync(alreadyCleared: false);

            if (!PowerBundleOn)
            {
                StatusText.Text = "Частично · проверьте статусы";
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5B942"));
            }
            else
            {
                UpdateStatusUi(true);
                RefreshHealthSummary();
                Log("Power ON");
            }
        }
        catch (Exception ex)
        {
            Log("Power ON: " + ex.Message);
            StatusText.Text = "Не удалось включить";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
        }
        finally
        {
            _powerBusy = false;
            RefreshCards();
        }
    }

    private async Task PowerOffAsync()
    {
        if (_powerBusy) return;
        _powerBusy = true;
        RefreshCards();
        try
        {
            CancelCurrentOp();
            CancelTwitchOp();
            CancelYtOp();
            if (_discordOn) await TurnOffServiceAsync(BoostTarget.Discord);
            if (_youtubeOn) await TurnOffServiceAsync(BoostTarget.Youtube);
            if (_gamesOn) await SetGamesAsync(false);
            if (_telegramOn) await TurnOffTelegramAsync(alreadyCleared: false);
            _discordFail = false;
            _youtubeFail = false;
            _gamesFail = false;
            _telegramFail = false;
            _aiOn = false;
            _aiFail = false;
            _aiTunnelOwned = false;
            try { await RebuildMediaTunnelAsync(CancellationToken.None); } catch { }
            UpdateStatusUi(EngineAlive);
            RefreshHealthSummary();
            Log("Power OFF");
        }
        catch (Exception ex)
        {
            Log("Power OFF: " + ex.Message);
        }
        finally
        {
            _powerBusy = false;
            RefreshCards();
        }
    }

    private async void OnDiscordToggle(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        _settings.WantDiscord = DiscordSwitch.IsChecked == true;
        PersistUiSettings();
        StatusText.IsVisible = false;

        // Live: Power already running something → start/stop Discord without re-pressing Power.
        // Power off → only arm for next Power ON.
        if (AnyServiceLive)
        {
            try
            {
                if (_settings.WantDiscord && !_discordOn)
                {
                    SetDpiIntent(BoostTarget.Discord, true);
                    SetBusy(BoostTarget.Discord);
                    await BoostDiscordAsync();
                    _discordFail = !_discordOn;
                }
                else if (!_settings.WantDiscord && _discordOn)
                {
                    await TurnOffServiceAsync(BoostTarget.Discord);
                    _discordFail = false;
                }
            }
            catch (Exception ex)
            {
                Log("Discord live toggle: " + ex.Message);
                if (_settings.WantDiscord) { _discordFail = true; }
            }
        }
        RefreshCards();
    }

    private async void OnYoutubeToggle(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        _settings.WantYoutube = YoutubeSwitch.IsChecked == true;
        PersistUiSettings();
        StatusText.IsVisible = false;

        if (AnyServiceLive)
        {
            try
            {
                if (_settings.WantYoutube && !_youtubeOn)
                {
                    await ToggleYoutubeTunnelAsync();
                    _youtubeFail = !_youtubeOn;
                }
                else if (!_settings.WantYoutube && _youtubeOn)
                {
                    await TurnOffServiceAsync(BoostTarget.Youtube);
                    _youtubeFail = false;
                }
            }
            catch (Exception ex)
            {
                Log("YouTube live toggle: " + ex.Message);
                if (_settings.WantYoutube) { _youtubeFail = true; }
            }
        }
        RefreshCards();
    }

    private async void OnAiToggle(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        _settings.WantAi = AiSwitch.IsChecked == true;
        AiSoftLists.ApplyWantAi(_settings.WantAi);
        PersistUiSettings();
        StatusText.IsVisible = false;

        // Live apply while something already running (same as Discord/YT/TG)
        if (AnyServiceLive)
        {
            try
            {
                if (_settings.WantAi)
                {
                    await RebuildMediaTunnelAsync(CancellationToken.None, forceAi: true);
                    _aiOn = _aiTunnelOwned && _tunnelMedia.IsRunning;
                    _aiFail = !_aiOn;
                }
                else
                {
                    _aiOn = false;
                    _aiFail = false;
                    _aiTunnelOwned = false;
                    await RebuildMediaTunnelAsync(CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                Log("AI live toggle: " + ex.Message);
                if (_settings.WantAi) { _aiOn = false; _aiFail = true; }
            }
        }
        else if (!_settings.WantAi)
        {
            _aiOn = false;
            _aiFail = false;
            _aiTunnelOwned = false;
        }
        RefreshCards();
    }

    private void OnAutostartWindowsChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        var on = ChkAutostartWindows.IsChecked == true;
        try
        {
            WindowsAutostart.SetEnabled(on);
            _settings.AutostartWithWindows = on;
            PersistUiSettings();
            StatusText.IsVisible = true;
            StatusText.Text = on
                ? "Автозапуск включён (планировщик, с правами админа)"
                : "Автозапуск с Windows выключен";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8C3B8"));
        }
        catch (Exception ex)
        {
            _suppressToggleEvents = true;
            ChkAutostartWindows.IsChecked = WindowsAutostart.IsEnabled();
            _suppressToggleEvents = false;
            StatusText.IsVisible = true;
            StatusText.Text = "Автозапуск: " + ex.Message;
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5A524"));
        }
    }

    private void OnStartBoostChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        _settings.StartBoostOnLaunch = ChkStartBoost.IsChecked == true;
        PersistUiSettings();
    }

    private async Task SetGamesAsync(bool on)
    {
        if (on)
        {
            if (_gamesOn || _gamesConnecting) return;
            _gamesConnecting = true;
            RefreshCards();
            try
            {
                await _picker.StartGamesAsync(discordAlsoOn: _discordOn);
                _gamesOn = _picker.GamesDivertRunning;
                _gamesFail = !_gamesOn;
                Log(_gamesOn ? "Games ON" : "Games: не поднялось");
            }
            catch (Exception ex)
            {
                _gamesOn = false;
                _gamesFail = true;
                Log("Games: " + ex.Message);
            }
            finally
            {
                _gamesConnecting = false;
                RefreshCards();
            }
        }
        else
        {
            try { await _picker.StopGamesAsync(discordStillOn: _discordOn); } catch { }
            _gamesOn = false;
            _gamesFail = false;
            RefreshCards();
            Log("Games OFF");
        }
    }

    private async void OnTelegramToggle(object? sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        _settings.WantTelegram = TgSwitch.IsChecked == true;
        PersistUiSettings();
        StatusText.IsVisible = false;

        if (AnyServiceLive)
        {
            try
            {
                if (_settings.WantTelegram && !_telegramOn && !_telegramConnecting)
                {
                    await StartTelegramAsync();
                    _telegramFail = !_telegramOn;
                }
                else if (!_settings.WantTelegram && _telegramOn)
                {
                    await TurnOffTelegramAsync(alreadyCleared: false);
                    _telegramFail = false;
                }
            }
            catch (Exception ex)
            {
                Log("Telegram live toggle: " + ex.Message);
                if (_settings.WantTelegram) { _telegramFail = true; }
            }
        }
        RefreshCards();
    }

    private async void OnDnsCheck(object? sender, RoutedEventArgs e)
    {
        SpinDns.IsVisible = true;
        DnsStatusText.Text = "DNS: проверяю…";
        try
        {
            var r = await DnsSpoofChecker.CheckAsync();
            if (r.AnySpoofed)
            {
                var bad = r.Hosts.First(h => h.Verdict == DnsVerdict.Spoofed);
                _dnsStatusLine = "DNS: подмена · " + bad.Host + " · " + bad.Detail;
            }
            else if (r.AllOk)
                _dnsStatusLine = "DNS: ок";
            else
                _dnsStatusLine = "DNS: неясно · " + (r.Hosts.FirstOrDefault()?.Detail ?? "—");
            DnsStatusText.Text = _dnsStatusLine;
            Log(_dnsStatusLine);
        }
        catch (Exception ex)
        {
            _dnsStatusLine = "DNS: ошибка · " + ex.Message;
            DnsStatusText.Text = _dnsStatusLine;
        }
        finally { SpinDns.IsVisible = false; }
    }

    private async void OnDnsFix(object? sender, RoutedEventArgs e)
    {
        SpinDns.IsVisible = true;
        DnsStatusText.Text = "DNS: исправляю…";
        try
        {
            var (ok, msg) = await DohHelper.ApplyAsync();
            _dnsApplied = ok;
            _dnsStatusLine = ok ? "DNS: исправлено · " + msg : "DNS: " + msg;
            DnsStatusText.Text = _dnsStatusLine;
            Log(_dnsStatusLine);
        }
        catch (Exception ex)
        {
            _dnsStatusLine = "DNS: " + ex.Message;
            DnsStatusText.Text = _dnsStatusLine;
        }
        finally { SpinDns.IsVisible = false; }
    }

    private async void OnDnsRevert(object? sender, RoutedEventArgs e)
    {
        SpinDns.IsVisible = true;
        try
        {
            var (ok, msg) = await DohHelper.RestoreAsync();
            _dnsApplied = false;
            _dnsStatusLine = ok ? "DNS: возвращён · " + msg : "DNS: " + msg;
            DnsStatusText.Text = _dnsStatusLine;
            Log(_dnsStatusLine);
        }
        catch (Exception ex)
        {
            _dnsStatusLine = "DNS: " + ex.Message;
            DnsStatusText.Text = _dnsStatusLine;
        }
        finally { SpinDns.IsVisible = false; }
    }

    private void HideDiagnostics()
    {
        DiagPanel.IsVisible = false;
        DiagList.Children.Clear();
    }

    private void OnDiagnostics(object? sender, RoutedEventArgs e)
    {
        // Toggle: second click closes the panel
        if (DiagPanel.IsVisible)
        {
            HideDiagnostics();
            return;
        }
        RefreshDiagnosticsPanel();
    }

    private void RefreshDiagnosticsPanel()
    {
        var issues = new List<DiagIssue>();
        try
        {
            foreach (var r in RivalShells.Find())
            {
                var copy = r;
                issues.Add(new DiagIssue
                {
                    Id = "rival-" + r.Name,
                    Title = "Мешает другой обход: " + r.Name,
                    Hint = (r.Running ? "сейчас запущен" : "найден") +
                           (r.Autostart ? " · автозапуск" : "") +
                           " — конфликтует с OnixBoost",
                    FixLabel = "Отключить",
                    Fix = () => { RivalShells.Disable(new[] { copy }); return Task.CompletedTask; }
                });
            }
        }
        catch (Exception ex) { Log("Diag rivals: " + ex.Message); }

        try
        {
            var vpns = VpnPresence.FindActive();
            if (vpns.Count > 0)
            {
                issues.Add(new DiagIssue
                {
                    Id = "vpn",
                    Title = "Включён полный VPN",
                    Hint = string.Join(", ", vpns) + " — Soft/автоподбор часто ломается. Выключите VPN и повторите.",
                    FixLabel = "",
                    Fix = null
                });
            }
        }
        catch (Exception ex) { Log("Diag vpn: " + ex.Message); }

        if (PlatformOs.IsWindows)
        {
            issues.Add(new DiagIssue
            {
                Id = "ipv6",
                Title = "Сброс сетевого кэша (IPv6 / DNS)",
                Hint = "Не диагноз, а действие: сбрасывает DNS/стек, если сайты не открываются ни на одной стратегии.",
                FixLabel = "Сбросить",
                Fix = async () => { Log(await NetworkFix.PrepareForDpiAsync()); }
            });
        }

        var softOk = File.Exists(AppPaths.WinwsExe) || File.Exists(AppPaths.NfqwsExe);
        if (!softOk)
        {
            issues.Add(new DiagIssue
            {
                Id = "bins",
                Title = "Нет файлов Soft (winws/nfqws)",
                Hint = "Часто антивирус удалил бинарники. Обновите приложение или добавьте папку в исключения.",
                FixLabel = "Обновить списки",
                Fix = async () =>
                {
                    var (ok, msg) = await _binaryUpdater.SyncListsAsync(true, CancellationToken.None);
                    Log(msg);
                }
            });
        }

        if (issues.Count == 0)
        {
            issues.Add(new DiagIssue
            {
                Id = "ok",
                Title = "Конфликтов не найдено",
                Hint = "Чужих обходов и VPN нет. Если всё равно плохо — «Отчёт» → поддержка.",
                FixLabel = "",
                Fix = null
            });
        }

        RenderDiagList(issues);
    }

    private void RenderDiagList(List<DiagIssue> issues)
    {
        DiagList.Children.Clear();
        _lastDiagIssues = issues;
        foreach (var issue in issues)
        {
            var row = new Border
            {
                Classes = { "glassSoft" },
                Padding = new Avalonia.Thickness(10, 8)
            };
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto")
            };
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(new TextBlock
            {
                Text = issue.Title,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.Parse("#F4F1EA")),
                TextWrapping = TextWrapping.Wrap
            });
            texts.Children.Add(new TextBlock
            {
                Text = issue.Hint,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
                TextWrapping = TextWrapping.Wrap
            });
            grid.Children.Add(texts);
            if (issue.HasFix)
            {
                var btn = new Button
                {
                    Classes = { "toolBtn" },
                    Content = issue.FixLabel,
                    Tag = issue,
                    Margin = new Avalonia.Thickness(8, 0, 0, 0),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                btn.Click += OnDiagFix;
                Grid.SetColumn(btn, 1);
                grid.Children.Add(btn);
            }
            row.Child = grid;
            DiagList.Children.Add(row);
        }
        DiagPanel.IsVisible = true;
    }

    private List<DiagIssue> _lastDiagIssues = new();

    private async void OnDiagFix(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DiagIssue issue } || issue.Fix == null) return;
        try
        {
            await issue.Fix();
            Log("Fix: " + issue.Title);
            RefreshDiagnosticsPanel();
        }
        catch (Exception ex) { Log("Fix failed: " + ex.Message); }
    }

    private async void OnCopyReport(object? sender, RoutedEventArgs e)
    {
        var diagTitles = _lastDiagIssues.Select(i => i.Title);
        var text = SupportReport.Build(
            AppUpdateChecker.CurrentVersion,
            PowerBundleOn,
            _discordOn, _youtubeOn, _twitchOn, _telegramOn, _gamesOn,
            _dpiStrategyTitle,
            _dnsStatusLine,
            diagTitles);
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip != null) await clip.SetTextAsync(text);
            StatusText.Text = "Отчёт скопирован";
            StatusText.Foreground = new SolidColorBrush(ColActiveBorder);
        }
        catch (Exception ex) { Log("Clipboard: " + ex.Message); }
    }

    private void OnUserSites(object? sender, RoutedEventArgs e)
    {
        SitesBox.Text = string.Join("\n", UserSites.Read());
        SitesAdd.Text = "";
        SitesStatus.Text = "";
        SitesStatus.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
        SitesOverlay.IsVisible = true;
    }

    private void OnSitesClose(object? sender, RoutedEventArgs e) =>
        SitesOverlay.IsVisible = false;

    private void OnSitesDimmerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == SitesOverlay)
            SitesOverlay.IsVisible = false;
    }

    private void OnSitesCardPressed(object? sender, PointerPressedEventArgs e) =>
        e.Handled = true;

    private async void OnSitesProbe(object? sender, RoutedEventArgs e)
    {
        var (okP, detail) = await UserSites.ProbeAsync(SitesAdd.Text ?? "");
        SitesStatus.Text = detail;
        SitesStatus.Foreground = new SolidColorBrush(Color.Parse(okP ? "#3DD68C" : "#FF6B6B"));
    }

    private void OnSitesSave(object? sender, RoutedEventArgs e)
    {
        var lines = (SitesBox.Text ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (!string.IsNullOrWhiteSpace(SitesAdd.Text))
            lines.Add(SitesAdd.Text!);
        UserSites.Save(lines);
        Log("User sites saved: " + UserSites.Read().Count);
        SitesOverlay.IsVisible = false;
    }

    private async void OnWizardStart(object? sender, RoutedEventArgs e)
    {
        _settings.FirstRunDone = true;
        _settings.WatchdogEnabled = WizWatchCheck.IsChecked == true;
        PersistUiSettings();
        WizardOverlay.IsVisible = false;
        if (_settings.WatchdogEnabled) StartWatchdog();
        if (WizTgCheck.IsChecked == true)
        {
            _settings.WantTelegram = true;
            PersistUiSettings();
            _suppressToggleEvents = true;
            TgSwitch.IsChecked = true;
            _suppressToggleEvents = false;
        }
        await PowerOnAsync();
    }

    private void OnWizardSkip(object? sender, RoutedEventArgs e)
    {
        _settings.FirstRunDone = true;
        PersistUiSettings();
        WizardOverlay.IsVisible = false;
    }

    private void StartWatchdog()
    {
        try { _watchdogCts?.Cancel(); } catch { }
        _watchdogCts = new CancellationTokenSource();
        var ct = _watchdogCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var mins = Math.Clamp(_settings.WatchdogMinutes, 2, 60);
                    await Task.Delay(TimeSpan.FromMinutes(mins), ct);
                    if (!PowerBundleOn && !_telegramOn) continue;
                    if (_powerBusy || _youtubeConnecting || _twitchConnecting || _telegramConnecting) continue;

                    var bad = new List<string>();
                    if (_discordOn)
                    {
                        var d = await _health.CheckTargetAsync(BoostTarget.Discord, ct, fastFail: true);
                        if (!d.Ok) bad.Add("Discord");
                    }
                    if (_youtubeOn)
                    {
                        var y = await _health.CheckYoutubeStrictAsync(ct);
                        if (!y.Ok) bad.Add("YouTube");
                    }
                    if (_telegramOn)
                    {
                        var t = await _health.CheckTelegramStrictAsync(ct);
                        if (!t.Ok) bad.Add("Telegram");
                    }
                    if (bad.Count == 0) continue;
                    var msg = "Связь просела: " + string.Join(", ", bad);
                    Log("Watchdog: " + msg);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        StatusText.Text = msg;
                        StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5B942"));
                        try { App.TrayNotify("OnixV Soft", msg); } catch { }
                    });
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Log("Watchdog: " + ex.Message); }
            }
        }, ct);
    }

    private void OnCoffee(object? sender, RoutedEventArgs e)
    {
        EnsureSupportClientId();
        CoffeeAmount.Text = "100";
        CoffeeStatus.Text = "Любая сумма от 10 ₽";
        CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
        CoffeePaySbp.IsEnabled = true;
        CoffeePayCard.IsEnabled = true;
        CoffeeOverlay.IsVisible = true;
    }

    private void OnCoffeeClose(object? sender, RoutedEventArgs e)
    {
        CoffeeOverlay.IsVisible = false;
    }

    private void OnCoffeeDimmerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == CoffeeOverlay)
            CoffeeOverlay.IsVisible = false;
    }

    private void OnCoffeeCardPressed(object? sender, PointerPressedEventArgs e) =>
        e.Handled = true;

    private async void OnCoffeePaySbp(object? sender, RoutedEventArgs e) =>
        await PayCoffeeAsync("sbp");

    private async void OnCoffeePayCard(object? sender, RoutedEventArgs e) =>
        await PayCoffeeAsync("card");

    private async Task PayCoffeeAsync(string method)
    {
        EnsureSupportClientId();
        if (!decimal.TryParse(
                (CoffeeAmount.Text ?? "").Trim().Replace(',', '.'),
                System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture,
                out var amount) || amount < 10)
        {
            CoffeeStatus.Text = "Введите сумму от 10 ₽";
            CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
            return;
        }
        if (amount > 50000)
        {
            CoffeeStatus.Text = "Максимум 50 000 ₽";
            CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
            return;
        }
        CoffeePaySbp.IsEnabled = false;
        CoffeePayCard.IsEnabled = false;
        CoffeeStatus.Text = "Создаём перевод…";
        CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#94A3B8"));
        try
        {
            var (ok, detail, url) = await CoffeeClient.CreateAsync(
                _settings.SupportClientId!, amount, method);
            if (!ok || string.IsNullOrWhiteSpace(url))
            {
                CoffeeStatus.Text = detail;
                CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            StatusText.Text = "Спасибо · откройте оплату";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#C8B896"));
            CoffeeOverlay.IsVisible = false;
        }
        catch (Exception ex)
        {
            CoffeeStatus.Text = ex.Message;
            CoffeeStatus.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
        }
        finally
        {
            CoffeePaySbp.IsEnabled = true;
            CoffeePayCard.IsEnabled = true;
        }
    }

    private string _currentTab = "service";
    private int _tabAnimGen;
    private double _mainTabsWidth;

    private void OnMainTabsLayoutUpdated(object? sender, EventArgs e)
    {
        var w = MainTabs.Bounds.Width;
        if (MainTabPill.Width > 1 && Math.Abs(w - _mainTabsWidth) < 0.5)
            return;
        _mainTabsWidth = w;
        MoveMainTabPill(_currentTab, animate: false);
    }

    private void MoveMainTabPill(string tab, bool animate)
    {
        var target = tab switch
        {
            "help" => TabHelp,
            "support" => TabSupport,
            _ => TabService
        };
        if (target.Bounds.Width <= 1)
            return;

        if (!animate)
        {
            // Snap without transition (first layout / resize).
            var old = MainTabPill.Transitions;
            MainTabPill.Transitions = null;
            MainTabPill.Width = target.Bounds.Width;
            MainTabPill.Margin = new Avalonia.Thickness(target.Bounds.X, 0, 0, 0);
            MainTabPill.Transitions = old;
            return;
        }

        MainTabPill.Width = target.Bounds.Width;
        MainTabPill.Margin = new Avalonia.Thickness(target.Bounds.X, 0, 0, 0);
    }

    private async void SetTab(string tab)
    {
        if (tab == _currentTab &&
            (tab == "service" ? PanelService.IsVisible :
             tab == "help" ? PanelHelp.IsVisible : PanelSupport.IsVisible))
        {
            MoveMainTabPill(tab, animate: true);
            return;
        }

        void Style(Button b, bool on)
        {
            if (on) { if (!b.Classes.Contains("on")) b.Classes.Add("on"); }
            else b.Classes.Remove("on");
        }
        Style(TabService, tab == "service");
        Style(TabHelp, tab == "help");
        Style(TabSupport, tab == "support");
        MoveMainTabPill(tab, animate: true);

        var gen = ++_tabAnimGen;
        Control next = tab switch
        {
            "help" => PanelHelp,
            "support" => PanelSupport,
            _ => PanelService
        };
        Control[] panels = { PanelService, PanelHelp, PanelSupport };
        foreach (var p in panels)
        {
            if (!ReferenceEquals(p, next) && p.IsVisible)
                p.Opacity = 0;
        }

        await Task.Delay(160);
        if (gen != _tabAnimGen) return;

        foreach (var p in panels)
        {
            if (!ReferenceEquals(p, next))
            {
                p.IsVisible = false;
                p.Opacity = 1;
            }
        }

        next.Opacity = 0;
        next.IsVisible = true;
        _currentTab = tab;
        await Task.Delay(16);
        if (gen != _tabAnimGen) return;
        next.Opacity = 1;

        if (tab == "support")
            ShowSupportTools();
    }

    private void OnTabService(object? sender, RoutedEventArgs e) => SetTab("service");
    private void OnTabHelp(object? sender, RoutedEventArgs e)
    {
        SetTab("help");
        SetHelpTab("power");
    }
    private void OnTabSupport(object? sender, RoutedEventArgs e) => SetTab("support");

    private void OnHelpTabPower(object? sender, RoutedEventArgs e) => SetHelpTab("power");
    private void OnHelpTabExtra(object? sender, RoutedEventArgs e) => SetHelpTab("extra");
    private void OnHelpTabDns(object? sender, RoutedEventArgs e) => SetHelpTab("dns");

    private void SetHelpTab(string tab)
    {
        void Style(Button b, bool on)
        {
            if (on) { if (!b.Classes.Contains("on")) b.Classes.Add("on"); }
            else b.Classes.Remove("on");
        }
        Style(HelpTabPower, tab == "power");
        Style(HelpTabExtra, tab == "extra");
        Style(HelpTabDns, tab == "dns");
        HelpBody.Text = tab switch
        {
            "extra" =>
                "Ползунки — какие сервисы войдут в набор при включении.\n\n" +
                "Discord, YouTube, Telegram, ИИ — включайте только нужное.\n\n" +
                "В «Запуск» можно включить автозапуск с Windows и сразу поднимать выбранные сервисы.",
            "dns" =>
                "Кнопки DNS — во вкладке Поддержка.\n\n" +
                "DNS — проверка: не подменяет ли провайдер ответы DNS.\n\n" +
                "Исправить — включает DoH (DNS через HTTPS), чтобы запросы шли шифрованно.\n\n" +
                "Откат — возвращает настройки DNS как были до «Исправить».\n\n" +
                "Диагностика — чужие обходы и файлы Soft.\n\n" +
                "Сайты — свои домены в список обхода.",
            _ =>
                "1. Включи нужные ползунки: Discord, YouTube, Telegram, ИИ.\n\n" +
                "2. Нажми основную кнопку — поднимется выбранный набор.\n\n" +
                "3. Дождись зелёных индикаторов.\n\n" +
                "4. Для YouTube / ИИ один раз перезапусти браузер.\n\n" +
                "5. Повторное нажатие — выключить всё."
        };
    }

    private async Task RefreshSupportChatAsync()
    {
        EnsureSupportClientId();
        try
        {
            var msgs = await SupportClient.FetchAsync(_settings.SupportClientId!);
            RenderSupportMessages(msgs);
        }
        catch (Exception ex) { Log("Support fetch: " + ex.Message); }
    }

    private void ShowSupportTools()
    {
        SupportToolsView.IsVisible = true;
        SupportChatView.IsVisible = false;
    }

    private void ShowSupportChat()
    {
        SupportToolsView.IsVisible = false;
        SupportChatView.IsVisible = true;
        _ = RefreshSupportChatAsync();
    }

    private void OnSupportOpenChat(object? sender, RoutedEventArgs e) => ShowSupportChat();

    private void OnSupportBack(object? sender, RoutedEventArgs e) => ShowSupportTools();

    private void RenderSupportMessages(List<SupportMessage> msgs)
    {
        SupportMessages.Children.Clear();
        if (msgs.Count == 0)
            return;
        foreach (var m in msgs)
        {
            var mine = string.Equals(m.Sender, "user", StringComparison.OrdinalIgnoreCase);
            var bubble = new Border
            {
                Classes = { "glassSoft" },
                Padding = new Avalonia.Thickness(10, 8),
                HorizontalAlignment = mine
                    ? Avalonia.Layout.HorizontalAlignment.Right
                    : Avalonia.Layout.HorizontalAlignment.Left,
                MaxWidth = 340
            };
            bubble.Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = mine ? "Вы" : "Поддержка",
                        FontSize = 11.5,
                        Foreground = new SolidColorBrush(Color.Parse("#CBD5E1"))
                    },
                    new TextBlock
                    {
                        Text = m.Body,
                        FontSize = 13.5,
                        Foreground = new SolidColorBrush(Color.Parse("#FFFFFF")),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
            SupportMessages.Children.Add(bubble);
        }
        try { SupportScroll.ScrollToEnd(); } catch { }
    }

    private async void OnSupportSend(object? sender, RoutedEventArgs e)
    {
        var text = (SupportInput.Text ?? "").Trim();
        if (text.Length < 5)
        {
            StatusText.Text = "Напишите чуть подробнее";
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#F5B942"));
            return;
        }
        EnsureSupportClientId();
        SupportInput.IsEnabled = false;
        try
        {
            var (ok, detail, _) = await SupportClient.SendAsync(
                _settings.SupportClientId!, text, AppUpdateChecker.CurrentVersion);
            if (ok)
            {
                SupportInput.Text = "";
                StatusText.Text = "Отправлено в поддержку";
                StatusText.Foreground = new SolidColorBrush(ColActiveBorder);
                await RefreshSupportChatAsync();
            }
            else
            {
                StatusText.Text = "Поддержка: " + detail;
                StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Поддержка: " + ex.Message;
            StatusText.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
        }
        finally { SupportInput.IsEnabled = true; }
    }

    /// <summary>Emergency stop — tray menu still uses this.</summary>
    private async void OnStop(object? sender, RoutedEventArgs e)
    {
        try
        {
            CancelCurrentOp();
            CancelTwitchOp();
            CancelTgOp();
            CancelYtOp();
            Interlocked.Increment(ref _opGen);
            Interlocked.Increment(ref _twitchGen);
            Interlocked.Increment(ref _tgGen);
            Interlocked.Increment(ref _ytGen);
            await StopAllAsync();
            try { await _picker.StopGamesAsync(); } catch { }
            SetBusy(null);
            ResetAllBoostState();
            UpdateStatusUi(false);
            Log("Stopped.");
        }
        catch (Exception ex)
        {
            Log("STOP ERROR: " + ex.Message);
        }
    }

    private static void TryClearDiscordCache()
    {
        try
        {
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (var sub in new[] { @"discord\Cache", @"discord\Code Cache", @"discord\GPUCache" })
            {
                var p = Path.Combine(appdata, sub);
                if (Directory.Exists(p))
                    Directory.Delete(p, true);
            }
        }
        catch { }
    }

    private async Task MessageBox(string text)
    {
        var w = new Window
        {
            Title = "OnixV Soft",
            Width = 420,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = Icon,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Avalonia.Thickness(0,0,0,16) },
                    new Button { Content = "OK", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right }
                }
            }
        };
        if (w.Content is StackPanel sp && sp.Children[1] is Button b)
            b.Click += (_, _) => w.Close();
        await w.ShowDialog(this);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Minimize to tray instead of exit (exit only from tray menu)
        if (!App.ExitRequested)
        {
            e.Cancel = true;
            Hide();
            Log("Свёрнуто в трей (возле часов). Выход — ПКМ по иконке.");
            return;
        }

        // Tray «Выход» already cleans up off-UI and Environment.Exit — never Wait() on UI thread
        // (that froze the tray menu). Quick kill only; DNS/WinDivert may already be restoring.
        try { _updatePollCts?.Cancel(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _twitchCts?.Cancel(); } catch { }
        try { _tgCts?.Cancel(); } catch { }
        try { ProcessNames.KillAllWorkers(); } catch { }
        base.OnClosing(e);
    }
}
