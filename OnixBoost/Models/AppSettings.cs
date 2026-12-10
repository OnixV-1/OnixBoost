using OnixBoost.Engine;

namespace OnixBoost.Models;

public sealed class AppSettings
{
    public string ActiveProfile { get; set; } = "native_fakesplit";
    /// <summary>Last Flowseal strategy per target.</summary>
    public string? LastFlowsealDiscord { get; set; }
    public string? LastFlowsealYoutube { get; set; }
    public string? LastFlowsealTwitch { get; set; }
    public string? LastFlowsealBoth { get; set; }
    /// <summary>Legacy; migrated to LastFlowsealDiscord.</summary>
    public string? LastFlowsealStrategy { get; set; }
    public string IspPreset { get; set; } = "auto";
    public bool AutoHostList { get; set; } = false;
    public bool EnableDoh { get; set; } = true;
    public bool AutostartService { get; set; } = false;
    public bool ShowAnticheatWarning { get; set; } = false;
    public string DohServer { get; set; } = "77.88.8.8";
    public string DohTemplate { get; set; } = "https://common.dot.dns.yandex.net/dns-query";
    /// <summary>Prefer native C# engine over winws.exe</summary>
    public bool UseNativeEngine { get; set; } = true;

    /// <summary>First-run wizard completed.</summary>
    public bool FirstRunDone { get; set; }
    public bool WatchdogEnabled { get; set; } = true;
    public int WatchdogMinutes { get; set; } = 10;
    /// <summary>Power button also starts Twitch HY2 (off by default — Twitch works in RF).</summary>
    public bool PowerIncludeTwitch { get; set; } = false;
    public bool GamesEnabled { get; set; }
    /// <summary>Telegram armed for next Power ON (toggle alone does not start).</summary>
    public bool WantTelegram { get; set; }
    /// <summary>Discord Soft armed for Power (default on).</summary>
    public bool WantDiscord { get; set; } = true;
    /// <summary>YouTube HY2 armed for Power (default on).</summary>
    public bool WantYoutube { get; set; } = true;
    /// <summary>AI (GPT/Cursor/Grok/…) via media HY2 — TUN if AI-only, else PAC with YT.</summary>
    public bool WantAi { get; set; }
    /// <summary>On launch: run Power for armed toggles.</summary>
    public bool StartBoostOnLaunch { get; set; } = true;
    /// <summary>HKCU Run — start app with Windows.</summary>
    public bool AutostartWithWindows { get; set; }
    /// <summary>Stable id for OnixBoost → admin support tickets (ob-…).</summary>
    public string? SupportClientId { get; set; }
    /// <summary>A / B / C / D power button style (see release notes).</summary>
    public string PowerButtonStyle { get; set; } = "A";
}

public sealed class BoostProfile
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public string ArgsFile { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>If set — run OnixDpiEngine with this mode (no winws).</summary>
    public DesyncMode? NativeMode { get; init; }
    public bool IsNative => NativeMode.HasValue;
}
