using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public enum WinwsSlot
{
    /// <summary>Legacy single-process mode (kills all Soft workers on stop).</summary>
    Shared,
    Discord,
    Games
}

public sealed class WinwsEngine
{
    /// <summary>Serializes start so dual Discord+Games slots never claim the same new PID.</summary>
    private static readonly SemaphoreSlim StartGate = new(1, 1);

    private readonly WinwsSlot _slot;
    private Process? _cmdProc;
    private int _winwsPid;

    public WinwsEngine(WinwsSlot slot = WinwsSlot.Shared) => _slot = slot;

    public WinwsSlot Slot => _slot;

    private static string SoftProcName => PlatformOs.IsLinux ? "nfqws" : "winws";

    public bool IsRunning
    {
        get
        {
            if (_winwsPid > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(_winwsPid);
                    if (!p.HasExited) return true;
                }
                catch { }
                _winwsPid = 0;
            }

            if (_slot == WinwsSlot.Shared)
                return Process.GetProcessesByName(SoftProcName).Length > 0;

            return false;
        }
    }

    public IReadOnlyList<string> BuildArgs(string argsFileName, bool autoHostList)
    {
        var file = Path.Combine(AppPaths.ArgsDir, argsFileName);
        if (!File.Exists(file))
            throw new FileNotFoundException("Profile args not found", file);

        // cwd will be dpi/bin — relative paths avoid non-ASCII absolute path breakage
        var root = PlatformOs.IsLinux ? "../" : "..\\";
        const string vbin = "";
        var parts = new List<string>();

        foreach (var raw in File.ReadAllLines(file))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith('#') || trimmed.StartsWith("//")) continue;
            var line = raw.Replace("^", "");
            line = line.Replace("%ROOT%", root).Replace("%VBIN%", vbin).Replace("%BIN%", vbin);
            if (PlatformOs.IsLinux)
                line = line.Replace('\\', '/');
            while (line.Contains("  ")) line = line.Replace("  ", " ");

            foreach (Match m in Regex.Matches(line.Trim(), "(\"([^\"]*)\"|\\S+)"))
            {
                var tok = m.Value;
                var eq = Regex.Match(tok, @"^([-+][^=]+)=(.*)$");
                if (eq.Success)
                {
                    var k = eq.Groups[1].Value;
                    var v = eq.Groups[2].Value;
                    if (v.Length >= 2 && v.StartsWith('"') && v.EndsWith('"'))
                        v = v[1..^1];
                    if (PlatformOs.IsLinux)
                        v = v.Replace('\\', '/');
                    parts.Add(k + "=" + v);
                }
                else
                {
                    if (tok.Length >= 2 && tok.StartsWith('"') && tok.EndsWith('"'))
                        tok = tok[1..^1];
                    parts.Add(tok);
                }
            }
        }

        if (autoHostList)
        {
            Directory.CreateDirectory(AppPaths.ListsDir);
            if (!File.Exists(AppPaths.AutoHostListFile))
                File.WriteAllText(AppPaths.AutoHostListFile, "# auto\n");
            var autoRel = PathAscii.RelFrom(AppPaths.BinDir, AppPaths.AutoHostListFile);
            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i].StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase) &&
                    parts[i].Contains("list-general", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Insert(i + 1, $"--hostlist-auto={autoRel}");
                    break;
                }
            }
        }

        return parts;
    }

    public async Task StartAsync(string argsFileName, bool autoHostList, params string?[] appendArgsFiles)
        => await StartAsync(argsFileName, autoHostList, discordStreamSafe: false, preserveYoutubeQuic: false,
            exclusiveWf: null, appendArgsFiles);

    public async Task StartAsync(
        string argsFileName,
        bool autoHostList,
        bool discordStreamSafe,
        params string?[] appendArgsFiles)
        => await StartAsync(argsFileName, autoHostList, discordStreamSafe, preserveYoutubeQuic: false,
            exclusiveWf: null, appendArgsFiles);

    public async Task StartAsync(
        string argsFileName,
        bool autoHostList,
        bool discordStreamSafe,
        bool preserveYoutubeQuic,
        params string?[] appendArgsFiles)
        => await StartAsync(argsFileName, autoHostList, discordStreamSafe, preserveYoutubeQuic,
            exclusiveWf: null, appendArgsFiles);

    /// <param name="exclusiveWf">
    /// Relative path under dpi/bin for --wf-raw=@file (Windows only). When set, all --wf-* from
    /// profiles are stripped so this instance does not overlap another winws.
    /// </param>
    public async Task StartAsync(
        string argsFileName,
        bool autoHostList,
        bool discordStreamSafe,
        bool preserveYoutubeQuic,
        string? exclusiveWf,
        params string?[] appendArgsFiles)
    {
        await StopAsync(killAllWinws: _slot == WinwsSlot.Shared);

        Logger.Info($"App root: {AppPaths.Root} · soft={PlatformOs.SoftLabel} slot={_slot}");
        if (!File.Exists(AppPaths.SoftExe))
            throw new FileNotFoundException(
                PlatformOs.IsLinux
                    ? "nfqws missing — run packaging/fetch-linux-bins.sh"
                    : "winws.exe missing",
                AppPaths.SoftExe);

        var lists = Path.Combine(AppPaths.ListsDir, "list-general.txt");
        if (!File.Exists(lists))
            throw new FileNotFoundException("list-general.txt missing", lists);

        var args = BuildArgs(argsFileName, autoHostList).ToList();
        foreach (var appendArgsFile in appendArgsFiles)
        {
            if (string.IsNullOrEmpty(appendArgsFile)) continue;
            if (!File.Exists(Path.Combine(AppPaths.ArgsDir, appendArgsFile))) continue;
            var extra = BuildArgs(appendArgsFile, autoHostList: false);
            var filters = extra.Where(a =>
                !a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase)).ToList();
            if (filters.Count == 0) continue;
            if (args.Count > 0 && args[^1] != "--new")
                args.Add("--new");
            args.AddRange(filters);
        }

        if (PlatformOs.IsLinux)
        {
            // WinDivert filters do not exist on Linux — nfqws uses --qnum + nftables.
            args = args.Where(a => !a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase)).ToList();
            // winws-only flags that make zapret nfqws exit immediately
            args = StripWinwsOnlyForNfqws(args);
            var q = LinuxNfqBootstrap.QueueFor(_slot);
            args.RemoveAll(a => a.StartsWith("--qnum=", StringComparison.OrdinalIgnoreCase));
            args.Insert(0, "--qnum=" + q);
        }
        else if (!string.IsNullOrEmpty(exclusiveWf))
        {
            args = args.Where(a => !a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase)).ToList();
            var wfPath = Path.IsPathRooted(exclusiveWf)
                ? exclusiveWf
                : Path.Combine(AppPaths.BinDir, exclusiveWf);
            if (!File.Exists(wfPath))
                throw new FileNotFoundException("exclusive WinDivert filter missing", wfPath);
            args.Insert(0, "--wf-raw=@" + Path.GetFileName(wfPath));
            Logger.Info($"winws[{_slot}]: exclusive --wf-raw=@{Path.GetFileName(wfPath)}");
        }

        if (discordStreamSafe)
        {
            args = SanitizeForDiscordStream(args, preserveYoutubeQuic);
            Logger.Info($"{PlatformOs.SoftLabel}: Discord Soft = vanilla Flowseal (no arg rewrite)");
        }

        var steamProfile =
            argsFileName.Contains("steam_main", StringComparison.OrdinalIgnoreCase) ||
            appendArgsFiles.Any(f =>
                !string.IsNullOrEmpty(f) &&
                f.Contains("steam_main", StringComparison.OrdinalIgnoreCase));
        if (steamProfile && !PlatformOs.IsLinux)
        {
            args = ExpandSteamCmWfPorts(args);
            Logger.Info("winws: expanded --wf-tcp/udp with Steam CM 27015-27050");
        }

        foreach (var a in args)
        {
            var eq = a.IndexOf('=');
            if (eq <= 0) continue;
            var val = a[(eq + 1)..];
            if (!(val.EndsWith(".txt") || val.EndsWith(".bin"))) continue;
            var check = Path.IsPathRooted(val) ? val : Path.Combine(AppPaths.BinDir, val);
            if (!File.Exists(check))
                Logger.Error("MISSING: " + val);
        }

        var argsDump = Path.Combine(AppPaths.Root, $"last-winws-args-{_slot.ToString().ToLowerInvariant()}.txt");
        File.WriteAllText(argsDump, string.Join("\n", args));
        if (_slot == WinwsSlot.Shared)
            File.WriteAllText(Path.Combine(AppPaths.Root, "last-winws-args.txt"), string.Join("\n", args));

        if (PlatformOs.IsLinux)
            await StartLinuxAsync(args);
        else
            await StartWindowsAsync(args);
    }

    private async Task StartLinuxAsync(List<string> args)
    {
        // Soft needs setcap + sudo -n nft. Never wait on terminal/pkexec — that froze the GUI.
        if (!LinuxElevate.IsRoot && !LinuxElevate.SoftReady)
        {
            var (ok, msg) = await LinuxElevate.EnsureSoftPrivilegesAsync().ConfigureAwait(false);
            if (!LinuxElevate.SoftReady)
            {
                await LinuxDiagnose.LogAsync("Soft privileges missing").ConfigureAwait(false);
                throw new InvalidOperationException(
                    "Discord Soft: нужны права Linux один раз.\n" + msg);
            }
            _ = ok;
        }

        // Re-apply nft when starting Soft so stale port lists (e.g. Flowseal priority "12") don't stick.
        if (_slot == WinwsSlot.Discord || _slot == WinwsSlot.Shared)
            LinuxNfqBootstrap.InvalidateCache();

        await LinuxNfqBootstrap.EnsureAsync(_slot, args).ConfigureAwait(false);

        var tag = _slot.ToString().ToLowerInvariant();
        var logBin = Path.Combine(AppPaths.BinDir, $"nfqws_{tag}.log");
        var logOut = Path.Combine(AppPaths.Root, $"nfqws_{tag}.log");
        try { File.Delete(logBin); } catch { }

        var argLine = string.Join(' ', args.Select(QuoteUnixArg));
        var sh = Path.Combine(AppPaths.BinDir, $"_onix_start_{tag}.sh");
        var body = new StringBuilder();
        body.AppendLine("#!/bin/bash");
        body.AppendLine("cd \"$(dirname \"$0\")\"");
        body.AppendLine("export PATH=\"/usr/sbin:/sbin:$PATH\"");
        body.Append("./nfqws ").Append(argLine).AppendLine($" >\"nfqws_{tag}.log\" 2>&1");
        await File.WriteAllTextAsync(sh, body.ToString(), PathAscii.CmdEncoding);
        // chmod only the launcher script — never nfqws (would drop setcap / Soft dies → "fix-caps again").
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "chmod",
                ArgumentList = { "+x", sh },
                UseShellExecute = false,
                CreateNoWindow = true
            })?.WaitForExit(3000);
        }
        catch { }

        await StartGate.WaitAsync();
        try
        {
            var before = SnapshotSoftPids();
            var psi = LinuxElevate.SoftStartInfo(sh, AppPaths.BinDir);
            _cmdProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start nfqws");
            await Task.Delay(700);

            _winwsPid = FindNewSoftPid(before);
            if (_winwsPid == 0 && Process.GetProcessesByName("nfqws").Length == 0)
            {
                var tip = File.Exists(logBin) ? File.ReadAllText(logBin) : "(no nfqws log)";
                try { File.WriteAllText(logOut, tip); } catch { }
                await LinuxDiagnose.LogAsync("nfqws died");
                var tipShort = tip[..Math.Min(600, tip.Length)];
                // Do not append CapsHint when Soft privileges are already OK — that aborts the strategy sweep.
                var hint = LinuxElevate.SoftReady
                    ? ""
                    : ("\n" + LinuxElevate.CapsHint);
                throw new InvalidOperationException(
                    $"nfqws[{_slot}] did not stay up.\n" + tipShort + hint);
            }

            try { if (File.Exists(logBin)) File.Copy(logBin, logOut, true); } catch { }
            Logger.Info($"nfqws[{_slot}] RUNNING pid={_winwsPid} caps={LinuxElevate.SoftCapsReady}");
        }
        finally
        {
            StartGate.Release();
        }
    }

    private async Task StartWindowsAsync(List<string> args)
    {
        var tag = _slot.ToString().ToLowerInvariant();
        var bat = Path.Combine(AppPaths.BinDir, $"_onix_start_{tag}.cmd");
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("cd /d \"%~dp0\"");
        sb.Append("winws.exe");
        foreach (var a in args)
        {
            if (a.Contains('=') && a.Contains(' '))
            {
                var i = a.IndexOf('=');
                sb.Append(' ').Append(a[..i]).Append("=\"").Append(a[(i + 1)..]).Append('"');
            }
            else if (a.Contains(' '))
                sb.Append(" \"").Append(a).Append('"');
            else
                sb.Append(' ').Append(a);
        }
        sb.AppendLine();
        await File.WriteAllTextAsync(bat, sb.ToString(), PathAscii.CmdEncoding);

        var logBin = Path.Combine(AppPaths.BinDir, $"winws_{tag}.log");
        var logOut = Path.Combine(AppPaths.Root, $"winws_{tag}.log");
        try { File.Delete(logBin); } catch { }

        await StartGate.WaitAsync();
        try
        {
            var before = SnapshotSoftPids();

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"_onix_start_{tag}.cmd >winws_{tag}.log 2>&1\"",
                WorkingDirectory = AppPaths.BinDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            _cmdProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start winws cmd");
            await Task.Delay(280);

            _winwsPid = FindNewSoftPid(before);
            if (_winwsPid == 0 && Process.GetProcessesByName("winws").Length == 0)
            {
                var tip = File.Exists(logBin) ? File.ReadAllText(logBin) : "(no winws log)";
                try { File.WriteAllText(logOut, tip); } catch { }
                throw new InvalidOperationException(
                    $"winws[{_slot}] did not stay up.\n" + tip[..Math.Min(600, tip.Length)] +
                    "\nAdmin + AV exclusion for WinDivert required.");
            }

            try { if (File.Exists(logBin)) File.Copy(logBin, logOut, true); } catch { }
            Logger.Info($"winws[{_slot}] RUNNING pid={_winwsPid}");
        }
        finally
        {
            StartGate.Release();
        }
    }

    private static string QuoteUnixArg(string a)
    {
        if (a.Contains('\'') || a.Contains(' ') || a.Contains('"') || a.Contains('$') || a.Contains('`'))
        {
            var eq = a.IndexOf('=');
            if (eq > 0)
                return a[..(eq + 1)] + "'" + a[(eq + 1)..].Replace("'", "'\\''") + "'";
            return "'" + a.Replace("'", "'\\''") + "'";
        }
        return a;
    }

    private static HashSet<int> SnapshotSoftPids()
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(SoftProcName))
        {
            try { set.Add(p.Id); } catch { }
            try { p.Dispose(); } catch { }
        }
        return set;
    }

    private static int FindNewSoftPid(HashSet<int> before)
    {
        foreach (var p in Process.GetProcessesByName(SoftProcName))
        {
            try
            {
                if (!before.Contains(p.Id))
                {
                    var id = p.Id;
                    p.Dispose();
                    return id;
                }
            }
            catch { }
            try { p.Dispose(); } catch { }
        }

        var all = Process.GetProcessesByName(SoftProcName);
        try
        {
            if (all.Length == 1) return all[0].Id;
        }
        finally
        {
            foreach (var p in all) try { p.Dispose(); } catch { }
        }
        return 0;
    }

    /// <summary>
    /// Flowseal profiles target winws.exe. zapret nfqws rejects / differs on some flags.
    /// Also drops WinDivert priority masquerading as --filter-tcp=12 / --filter-udp=12
    /// (orphan sections would otherwise become catch-all desync and break TLS).
    /// </summary>
    private static List<string> StripWinwsOnlyForNfqws(List<string> args)
    {
        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--ip-id",
            "--dpi-desync-hostfakesplit-mod",
        };
        // nfqws desync modes (v70): no hostfakesplit — map to fakedsplit
        var desyncMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hostfakesplit"] = "fakedsplit",
            ["hostfakeddisorder"] = "fakeddisorder",
        };

        var kept = new List<string>(args.Count);
        foreach (var a in args)
        {
            var key = a;
            var eq = a.IndexOf('=');
            if (eq > 0) key = a[..eq];
            if (drop.Contains(key))
            {
                Logger.Info("nfqws: drop winws-only " + a);
                continue;
            }

            if (key.Equals("--dpi-desync", StringComparison.OrdinalIgnoreCase) && eq > 0)
            {
                var modes = a[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var mapped = new List<string>(modes.Length);
                foreach (var m in modes)
                {
                    if (desyncMap.TryGetValue(m, out var repl))
                    {
                        Logger.Info($"nfqws: map desync {m} → {repl}");
                        mapped.Add(repl);
                    }
                    else
                        mapped.Add(m);
                }
                kept.Add("--dpi-desync=" + string.Join(",", mapped));
                continue;
            }

            if ((key.Equals("--filter-tcp", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("--filter-udp", StringComparison.OrdinalIgnoreCase)) && eq > 0)
            {
                var ports = a[(eq + 1)..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var cleaned = ports.Where(p => !IsWinDivertPriorityToken(p)).ToList();
                if (cleaned.Count == 0)
                {
                    Logger.Info("nfqws: drop winws-priority filter " + a);
                    continue;
                }
                if (cleaned.Count != ports.Length)
                    Logger.Info($"nfqws: strip priority from {key} → {string.Join(",", cleaned)}");
                kept.Add(key + "=" + string.Join(",", cleaned));
                continue;
            }

            kept.Add(a);
        }

        return DropNfqwsSectionsWithoutFilters(kept);
    }

    /// <summary>WinDivert --wf-* trailing priority (1..64), not a L4 port.</summary>
    private static bool IsWinDivertPriorityToken(string token)
    {
        if (token.Contains('-', StringComparison.Ordinal)) return false;
        return int.TryParse(token, out var n) && n is >= 1 and <= 64 && n is not (80 or 443);
    }

    /// <summary>
    /// After stripping priority-only filters, drop --new sections that have no --filter-* left
    /// (otherwise nfqws may treat leftover desync as catch-all).
    /// </summary>
    private static List<string> DropNfqwsSectionsWithoutFilters(List<string> args)
    {
        var sections = new List<List<string>> { new() };
        foreach (var a in args)
        {
            if (a.Equals("--new", StringComparison.OrdinalIgnoreCase))
            {
                sections.Add(new List<string>());
                continue;
            }
            sections[^1].Add(a);
        }

        var outArgs = new List<string>(args.Count);
        var keptSections = 0;
        for (var i = 0; i < sections.Count; i++)
        {
            var sec = sections[i];
            var hasFilter = sec.Any(a =>
                a.StartsWith("--filter-", StringComparison.OrdinalIgnoreCase));
            // First section may be empty of filters if only --qnum was prepended later — keep if any args
            if (!hasFilter && i > 0)
            {
                Logger.Info("nfqws: drop orphan strategy section (no --filter-* after priority strip)");
                continue;
            }
            if (keptSections > 0)
                outArgs.Add("--new");
            outArgs.AddRange(sec);
            keptSections++;
        }
        return outArgs;
    }

    /// <summary>
    /// Valve CM servers (cmp*.steamserver.net) listen on 27015–27050, not only 443.
    /// Without these ports in --wf-*, steam_main filters never see CM handshakes → Steam -100.
    /// </summary>
    public static List<string> ExpandSteamCmWfPorts(List<string> args)
    {
        const string cm = "27015-27050";
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith("--wf-tcp=", StringComparison.OrdinalIgnoreCase))
            {
                var v = args[i][(args[i].IndexOf('=') + 1)..];
                if (!v.Contains("27015", StringComparison.Ordinal))
                    args[i] = "--wf-tcp=" + v + "," + cm;
            }
            else if (args[i].StartsWith("--wf-udp=", StringComparison.OrdinalIgnoreCase))
            {
                var v = args[i][(args[i].IndexOf('=') + 1)..];
                if (!v.Contains("27015", StringComparison.Ordinal))
                    args[i] = "--wf-udp=" + v + "," + cm;
            }
        }

        if (!args.Any(a => a.StartsWith("--wf-udp=", StringComparison.OrdinalIgnoreCase)) &&
            args.Any(a => a.StartsWith("--wf-tcp=", StringComparison.OrdinalIgnoreCase)))
        {
            var tcp = args.FindIndex(a => a.StartsWith("--wf-tcp=", StringComparison.OrdinalIgnoreCase));
            args.Insert(tcp + 1, "--wf-udp=443," + cm);
        }

        return args;
    }

    /// <summary>
    /// Discord Soft = vanilla Flowseal (latest zapret-discord-youtube), Game Filter disabled
    /// (sentinel port 12 — same as Flowseal service.bat default). No OnixBoost TCP/QUIC rewrites.
    /// </summary>
    public static List<string> SanitizeForDiscordStream(List<string> args, bool preserveYoutubeQuic = false)
    {
        _ = preserveYoutubeQuic;
        return args;
    }

    public Task StopAsync() => StopAsync(killAllWinws: _slot == WinwsSlot.Shared);

    public async Task StopAsync(bool killAllWinws)
    {
        try
        {
            if (_cmdProc is { HasExited: false })
            {
                try { _cmdProc.Kill(true); _cmdProc.WaitForExit(1500); } catch { }
            }
        }
        catch { }

        _cmdProc = null;

        if (_winwsPid > 0)
        {
            try
            {
                using var p = Process.GetProcessById(_winwsPid);
                if (!p.HasExited)
                {
                    p.Kill(true);
                    p.WaitForExit(2000);
                }
            }
            catch { }
            _winwsPid = 0;
        }

        if (killAllWinws)
        {
            ProcessLocker.KillByName(SoftProcName);
            if (PlatformOs.IsLinux)
                try { await LinuxNfqBootstrap.RemoveAllAsync(); } catch { }
        }
        else if (PlatformOs.IsLinux)
        {
            try { await LinuxNfqBootstrap.RemoveAsync(_slot); } catch { }
        }

        await Task.CompletedTask;
    }
}
