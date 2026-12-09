using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace OnixBoost.Services;

public static class SupportReport
{
    public static string Build(
        string appVersion,
        bool powerOn,
        bool discordOn,
        bool youtubeOn,
        bool twitchOn,
        bool telegramOn,
        bool gamesOn,
        string? discordStrategy,
        string dnsStatus,
        IEnumerable<string>? diagTitles = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("OnixBoost report");
        sb.AppendLine("version: " + appVersion);
        sb.AppendLine("os: " + RuntimeInformation.OSDescription);
        sb.AppendLine("arch: " + RuntimeInformation.OSArchitecture);
        sb.AppendLine("power: " + (powerOn ? "on" : "off"));
        sb.AppendLine("discord: " + OnOff(discordOn) + (string.IsNullOrEmpty(discordStrategy) ? "" : " · " + discordStrategy));
        sb.AppendLine("youtube: " + OnOff(youtubeOn));
        sb.AppendLine("twitch: " + OnOff(twitchOn));
        sb.AppendLine("telegram: " + OnOff(telegramOn));
        sb.AppendLine("games: " + OnOff(gamesOn));
        sb.AppendLine("dns: " + (dnsStatus ?? "—"));
        if (diagTitles != null)
        {
            sb.AppendLine("diagnostics:");
            foreach (var t in diagTitles)
                sb.AppendLine("  - " + t);
        }
        sb.AppendLine("root: " + Anonymize(AppPaths.Root));
        return sb.ToString();
    }

    private static string OnOff(bool v) => v ? "on" : "off";

    public static string Anonymize(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        try
        {
            var user = Environment.UserName;
            if (!string.IsNullOrEmpty(user))
                s = Regex.Replace(s, Regex.Escape(user), "<user>", RegexOptions.IgnoreCase);
        }
        catch { }
        s = Regex.Replace(s, @"C:\\Users\\[^\\/]+", @"C:\Users\<user>", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"/home/[^/]+", "/home/<user>", RegexOptions.IgnoreCase);
        return s;
    }
}
