using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace OnixBoost.Services;

public sealed class RivalShell
{
    public string Name { get; init; } = "";
    public List<int> Pids { get; } = new();
    public List<string> Services { get; } = new();
    public bool Running => Pids.Count > 0;
    public bool Autostart => Services.Count > 0;
}

/// <summary>Detect other DPI/bypass GUIs that conflict with WinDivert Soft.</summary>
public static class RivalShells
{
    private static readonly (string Name, string[] Exe, string[] Svc)[] Known =
    {
        ("GoodbyeDPI", new[] { "goodbyedpi", "GoodbyeDPI" }, Array.Empty<string>()),
        ("Zapret / winws (чужой)", new[] { "winws", "zapret", "nfqws", "tpws" }, new[] { "zapret" }),
        ("Zapret-Zen", new[] { "ZapretZen", "zapret-zen" }, Array.Empty<string>()),
        ("UnblockPro", new[] { "UnblockPro", "unblockpro" }, Array.Empty<string>()),
        ("SpoofDPI", new[] { "spoofdpi", "SpoofDPI" }, Array.Empty<string>()),
        ("ByeDPI", new[] { "byedpi", "ciadpi" }, Array.Empty<string>()),
    };

    public static List<RivalShell> Find()
    {
        var list = new List<RivalShell>();

        foreach (var (name, exes, svcs) in Known)
        {
            var shell = new RivalShell { Name = name };
            foreach (var exe in exes)
            {
                foreach (var p in Process.GetProcessesByName(exe))
                {
                    try
                    {
                        if (IsLikelyOwn(p)) continue;
                        shell.Pids.Add(p.Id);
                    }
                    catch { }
                }
            }

            if (PlatformOs.IsWindows)
            {
                foreach (var svc in svcs)
                {
                    if (ServiceExists(svc)) shell.Services.Add(svc);
                }
            }

            if (shell.Running || shell.Autostart)
                list.Add(shell);
        }

        return list;
    }

    public static void Disable(IEnumerable<RivalShell> shells)
    {
        foreach (var s in shells)
        {
            foreach (var pid in s.Pids.Distinct())
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                }
                catch { }
            }

            if (!PlatformOs.IsWindows) continue;
            foreach (var svc in s.Services)
            {
                try
                {
                    Run("sc.exe", $"stop {svc}");
                    // Do not delete WinDivert service — Soft needs it; only stop rivals' named services
                    if (!svc.StartsWith("WinDivert", StringComparison.OrdinalIgnoreCase))
                        Run("sc.exe", $"config {svc} start= disabled");
                }
                catch { }
            }
        }
    }

    private static bool IsLikelyOwn(Process p)
    {
        try
        {
            var path = p.MainModule?.FileName ?? "";
            return path.Contains("OnixBoost", StringComparison.OrdinalIgnoreCase)
                   || path.Contains(AppPaths.Root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool ServiceExists(string name)
    {
        try
        {
            var o = RunCapture("sc.exe", $"query {name}");
            return o.Contains("SERVICE_NAME", StringComparison.OrdinalIgnoreCase)
                   && !o.Contains("1060", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static void Run(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = file, Arguments = args, UseShellExecute = false, CreateNoWindow = true
        });
        p?.WaitForExit(4000);
    }

    private static string RunCapture(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = file, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        });
        if (p == null) return "";
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(4000);
        return o;
    }
}
