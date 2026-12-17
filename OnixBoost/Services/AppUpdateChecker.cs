using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public sealed record UpdateInfo(
    string Version,
    string SetupUrl,
    string? ZipUrl,
    string? Notes,
    IReadOnlyList<string>? Mirrors = null);

/// <summary>
/// In-app update: multi-mirror download → install after exit.
/// Prefer ISP-friendly CDN (HTTP :80), then :8891, then GitHub (+ public proxies).
/// Users should never need to open a browser.
/// </summary>
public static class AppUpdateChecker
{
    public const string RepoOwner = "OnixV-1";
    public const string RepoName = "OnixBoost";
    public const string ReleasesLatest = "https://github.com/OnixV-1/OnixBoost/releases/latest";

    /// <summary>RU edge (in/lk/get) — reachable from Ertelecom when NL is filtered.</summary>
    public const string RuEdgeHttps = "https://in.v-onix.com/onixboost";
    public const string RuEdgeHttpsAlt = "https://lk.v-onix.com/onixboost";
    public const string RuEdgeHttpsGet = "https://get.v-onix.com/onixboost";
    public const string RuEdgeHttp = "http://111.88.82.71/onixboost";
    /// <summary>Primary CDN — port 80 path (most ISPs allow).</summary>
    public const string NlHttp80 = "http://31.42.177.124/onixboost";
    /// <summary>Legacy CDN port.</summary>
    public const string NlHttp8891 = "http://31.42.177.124:8891";

    private static readonly string[] BuiltInMirrors =
    {
        RuEdgeHttps,
        RuEdgeHttpsAlt,
        RuEdgeHttpsGet,
        RuEdgeHttp,
        NlHttp80,
        NlHttp8891,
    };

    private const string RuManifestUrl = RuEdgeHttps + "/version.json";
    private const string RuManifestUrlAlt = RuEdgeHttpsAlt + "/version.json";
    private const string RuManifestUrlGet = RuEdgeHttpsGet + "/version.json";
    private const string RuManifestUrlHttp = RuEdgeHttp + "/version.json";
    private const string NlManifestUrl = NlHttp80 + "/version.json";
    private const string NlManifestUrlLegacy = NlHttp8891 + "/version.json";
    private const string ApiLatest = "https://api.github.com/repos/OnixV-1/OnixBoost/releases/latest";
    private const string GhManifestUrl = "https://raw.githubusercontent.com/OnixV-1/OnixBoost/main/version.json";
    private const string SetupAssetName = "OnixV-Soft-Setup.exe";
    private const string ZipAssetName = "OnixV-Soft-Update.zip";
    private const string SetupAssetNameLegacy = "OnixBoost-Setup.exe";
    private const string ZipAssetNameLegacy = "OnixBoost-Update.zip";
    private const string LinuxZipAssetName = "OnixBoost-linux-x64.zip";
    private static readonly TimeSpan PerUrlTimeout = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan HeadProbeTimeout = TimeSpan.FromSeconds(6);

    private static readonly HttpClient Http = CreateHttp();

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "0.0.0";
            // 1.0.0 → display "1.0"
            if (v.Build <= 0)
                return $"{v.Major}.{v.Minor}";
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static string UpdateLogPath => Path.Combine(AppPaths.Root, "update.log");

    public static void CleanupAfterUpdate()
    {
        try
        {
            var old = Path.Combine(AppPaths.Root, "OnixBoost.exe.old");
            if (File.Exists(old)) File.Delete(old);
        }
        catch { }

        try
        {
            var staging = Path.Combine(AppPaths.Root, ".update-staging");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
        catch { }

        try
        {
            foreach (var f in Directory.EnumerateFiles(AppPaths.Root, "*.old", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        // Probe ALL mirrors and pick the newest. Returning the first hit was wrong:
        // RU edge often lagged (e.g. 3.1.14) while NL already had 3.1.19 — users
        // downloaded the stale package and thought update was broken.
        UpdateInfo? best = null;
        string bestSrc = "";

        void Consider(UpdateInfo? info, string src)
        {
            if (info == null) return;
            if (!IsNewer(info.Version, CurrentVersion)) return;
            if (best == null || IsNewer(info.Version, best.Version))
            {
                best = info;
                bestSrc = src;
            }
        }

        foreach (var manifest in new[]
                 {
                     RuManifestUrl, RuManifestUrlAlt, RuManifestUrlGet, RuManifestUrlHttp,
                     NlManifestUrl, NlManifestUrlLegacy, GhManifestUrl
                 })
        {
            try
            {
                Consider(await TryManifestAsync(manifest, ct), HostOf(manifest));
            }
            catch (Exception ex) { LogLine("check " + HostOf(manifest) + ": " + ex.Message); }
        }

        try { Consider(await TryGitHubReleaseAsync(ct), "github-api"); }
        catch (Exception ex) { LogLine("check github: " + ex.Message); }

        if (best != null)
            LogLine($"update available best={best.Version} via {bestSrc} (cur={CurrentVersion})");
        return best;
    }

    public static async Task ApplyUpdateAsync(
        UpdateInfo info,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        LogLine($"apply start cur={CurrentVersion} dst={info.Version} setup={info.SetupUrl} zip={info.ZipUrl}");

        Exception? last = null;
        // Two full passes over all mirrors — covers flaky mobile/ISP drops
        for (var pass = 1; pass <= 2; pass++)
        {
            ct.ThrowIfCancellationRequested();
            if (pass > 1)
            {
                progress?.Report("Повтор скачивания…");
                LogLine("apply pass " + pass);
                await Task.Delay(1200, ct);
            }

            // Prefer Update.zip: smaller + extract to %TEMP%, then elevated robocopy into
            // install dir (Program Files). Old "zip into AppPaths" failed silently without admin.
            foreach (var zipUrl in await OrderUrlsAsync(ZipUrlCandidates(info), ct))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    progress?.Report(LabelForUrl(zipUrl));
                    if (PlatformOs.IsLinux)
                        await ApplyZipViaStagingAsync(zipUrl, progress, ct);
                    else
                        await ApplyZipElevatedAsync(zipUrl, progress, ct);
                    LogLine("zip apply scheduled from " + HostOf(zipUrl));
                    _ = PresenceClient.ReportDownloadAsync(
                        "update", info.Version, source: HostOf(zipUrl), ct: CancellationToken.None);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    last = ex;
                    LogLine("zip fail host=" + HostOf(zipUrl) + ": " + ex.Message);
                    if (IsUacCancel(ex))
                        throw; // don't burn mirrors — user must confirm UAC
                    progress?.Report("Другое зеркало…");
                }
            }

            if (PlatformOs.IsLinux)
                continue;

            // Setup.exe fallback (elevated silent /DIR=)
            var setupPath = Path.Combine(Path.GetTempPath(), SetupAssetName);
            foreach (var url in await OrderUrlsAsync(SetupUrlCandidates(info), ct))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    progress?.Report(LabelForUrl(url));
                    await DownloadFileAsync(url, setupPath, progress, ct, minBytes: 5_000_000);
                    var len = new FileInfo(setupPath).Length;
                    LogLine($"setup ok bytes={len} from={HostOf(url)}");
                    if (len < 5_000_000)
                        throw new InvalidOperationException($"Setup битый ({len} байт)");

                    TryUnblockFile(setupPath);
                    progress?.Report("Запуск установщика…");
                    await Task.Yield();
                    await Task.Run(() => LaunchSetupInPlace(setupPath), ct);
                    LogLine("setup launched in-place");
                    _ = PresenceClient.ReportDownloadAsync(
                        "setup", info.Version, source: HostOf(url), ct: CancellationToken.None);
                    progress?.Report("Установка — подтвердите UAC…");
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    last = ex;
                    LogLine($"setup fail host={HostOf(url)}: {ex.Message}");
                    if (IsUacCancel(ex))
                        throw;
                    try { if (File.Exists(setupPath)) File.Delete(setupPath); } catch { }
                    progress?.Report("Другое зеркало…");
                }
            }
        }

        throw new InvalidOperationException(
            "Не удалось скачать обновление. Нажмите «Обновить» ещё раз — приложение само переберёт зеркала.",
            last);
    }

    private static bool IsUacCancel(Exception ex)
    {
        var msg = ex.Message ?? "";
        return msg.Contains("UAC", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("отмен", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("canceled", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
               || (ex is System.ComponentModel.Win32Exception w32 && w32.NativeErrorCode == 1223);
    }

    /// <summary>
    /// Extract zip under %TEMP% (always writable), then elevate a tiny cmd that
    /// waits for our PID, robocopies into the install dir, and relaunches.
    /// </summary>
    private static async Task ApplyZipElevatedAsync(
        string zipUrl, IProgress<string>? progress, CancellationToken ct)
    {
        var tmpZip = Path.Combine(Path.GetTempPath(), ZipAssetName);
        var staging = Path.Combine(Path.GetTempPath(), "onixboost-upd-" + Environment.ProcessId);
        var root = AppPaths.Root.TrimEnd('\\');
        var exePath = Path.Combine(root, "OnixBoost.exe");

        progress?.Report("Скачивание…");
        await DownloadFileAsync(zipUrl, tmpZip, progress, ct, minBytes: 1_000_000);
        var zipLen = new FileInfo(tmpZip).Length;
        LogLine($"zip downloaded bytes={zipLen}");
        if (zipLen < 1_000_000)
            throw new InvalidOperationException($"Zip битый ({zipLen} байт)");

        progress?.Report("Распаковка…");
        try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(tmpZip, staging, overwriteFiles: true);
        if (!File.Exists(Path.Combine(staging, "OnixBoost.exe")))
            throw new InvalidOperationException("В zip нет OnixBoost.exe");

        progress?.Report("Подтвердите UAC…");
        await Task.Yield();
        await Task.Run(() =>
        {
            try { ProcessNames.KillAllWorkers(); } catch { }
            LaunchElevatedStagingSwap(root, staging, exePath);
            try { File.Delete(tmpZip); } catch { }
        }, ct);
        progress?.Report("Установка…");
    }

    private static void LaunchElevatedStagingSwap(string root, string staging, string exePath)
    {
        var pid = Environment.ProcessId;
        var bat = Path.Combine(Path.GetTempPath(), "onixboost-elev-apply.cmd");
        var log = Path.Combine(Path.GetTempPath(), "onixboost-update.log");
        static string Q(string p) => "\"" + p.Replace("\"", "") + "\"";

        File.WriteAllText(bat, $"""
            @echo off
            setlocal EnableExtensions
            echo %date% %time% elev-apply wait pid={pid}>>{Q(log)}
            :wait
            timeout /t 1 /nobreak >nul
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 goto wait
            timeout /t 1 /nobreak >nul
            echo %date% %time% elev-apply copy>>{Q(log)}
            robocopy {Q(staging)} {Q(root)} /E /IS /IT /R:8 /W:1 /NFL /NDL /NJH /NJS /NP >nul
            set RC=%ERRORLEVEL%
            echo %date% %time% elev-apply robocopy=%RC%>>{Q(log)}
            if exist {Q(staging)} rmdir /S /Q {Q(staging)} >nul 2>&1
            start "" {Q(exePath)}
            del /F /Q "%~f0" >nul 2>&1
            """, Encoding.ASCII);

        try
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = bat,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = true,
                Verb = "runas"
            });
            if (p == null)
                throw new InvalidOperationException("Не удалось запустить установку обновления (UAC).");
            LogLine($"elevated apply launched pid={p.Id}");
            try { Thread.Sleep(600); } catch { }
        }
        catch (Exception ex) when (IsUacCancel(ex) || ex is System.ComponentModel.Win32Exception)
        {
            LogLine("elevated apply UAC fail: " + ex.Message);
            throw new InvalidOperationException(
                "Обновление отменено: нужно нажать «Да» в окне UAC.", ex);
        }
    }

    /// <summary>
    /// Start Setup elevated now (manifest requireAdministrator). Pass /DIR so update
    /// lands into the running install folder. Setup KillRunning closes this process.
    /// </summary>
    private static void LaunchSetupInPlace(string setupPath)
    {
        var dir = AppPaths.Root.TrimEnd('\\', '/');
        var args = "/silent /DIR=\"" + dir + "\" /nolaunch";
        var log = Path.Combine(Path.GetTempPath(), "onixboost-update.log");
        try
        {
            File.AppendAllText(log,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} launch setup dir={dir}{Environment.NewLine}");
        }
        catch { }

        try
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = args,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = true,
                Verb = "runas"
            });
            if (p == null)
                throw new InvalidOperationException("Не удалось запустить Setup.");
            LogLine($"setup launched pid={p.Id} args={args}");
            try { Thread.Sleep(800); } catch { }
            // Relaunch ourselves after setup via bat (setup used /nolaunch)
            ScheduleRelaunchAfterExit(dir);
        }
        catch (Exception ex) when (IsUacCancel(ex) || ex is System.ComponentModel.Win32Exception)
        {
            LogLine("setup UAC fail: " + ex.Message);
            throw new InvalidOperationException(
                "Обновление отменено: нужно нажать «Да» в окне UAC.", ex);
        }
    }

    private static void ScheduleRelaunchAfterExit(string installDir)
    {
        var bat = Path.Combine(Path.GetTempPath(), "onixboost-relaunch.cmd");
        var pid = Environment.ProcessId;
        var exe = Path.Combine(installDir.TrimEnd('\\'), "OnixBoost.exe");
        static string Q(string p) => "\"" + p.Replace("\"", "") + "\"";
        File.WriteAllText(bat, $"""
            @echo off
            :wait
            timeout /t 1 /nobreak >nul
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 goto wait
            timeout /t 4 /nobreak >nul
            start "" {Q(exe)}
            del /F /Q "%~f0" >nul 2>&1
            """, Encoding.ASCII);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c start \"\" /min " + Q(bat),
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }
    }

    private static void ScheduleSetupAfterExit(string setupPath, string? installDir = null)
    {
        var bat = Path.Combine(Path.GetTempPath(), "onixboost-run-setup.cmd");
        var log = Path.Combine(Path.GetTempPath(), "onixboost-update.log");
        var pid = Environment.ProcessId;
        var dir = (installDir ?? AppPaths.Root).TrimEnd('\\');
        static string Q(string p) => "\"" + p.Replace("\"", "") + "\"";

        File.WriteAllText(bat, $"""
            @echo off
            setlocal EnableExtensions
            echo %date% %time% wait pid={pid} exit>>{Q(log)}
            :wait
            timeout /t 1 /nobreak >nul
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 goto wait
            timeout /t 2 /nobreak >nul
            echo %date% %time% starting setup>>{Q(log)}
            start /wait "" {Q(setupPath)} /silent /DIR={Q(dir)}
            set EC=%ERRORLEVEL%
            echo %date% %time% setup exit=%EC%>>{Q(log)}
            if not "%EC%"=="0" (
              echo Setup failed code %EC%>>{Q(log)}
            )
            del /F /Q "%~f0" >nul 2>&1
            """, Encoding.ASCII);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c start \"onix-upd\" /min cmd.exe /c " + Q(bat),
            WorkingDirectory = Path.GetTempPath(),
            CreateNoWindow = true,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        var p = Process.Start(psi);
        if (p == null)
            throw new InvalidOperationException("Не удалось запланировать установку");
        try { p.WaitForExit(3000); } catch { }
        LogLine($"watcher launched setup={setupPath}");
    }

    private static async Task ApplyZipViaStagingAsync(string zipUrl, IProgress<string>? progress, CancellationToken ct)
    {
        var zipLeaf = PlatformOs.IsLinux ? LinuxZipAssetName : ZipAssetName;
        var tmpZip = Path.Combine(Path.GetTempPath(), zipLeaf);
        var staging = Path.Combine(AppPaths.Root, ".update-staging");
        var root = AppPaths.Root;
        var exeName = PlatformOs.IsLinux ? "OnixBoost" : "OnixBoost.exe";
        var exePath = Path.Combine(root, exeName);

        progress?.Report("Скачивание…");
        await DownloadFileAsync(zipUrl, tmpZip, progress, ct, minBytes: 1_000_000);
        var zipLen = new FileInfo(tmpZip).Length;
        LogLine($"zip downloaded bytes={zipLen}");
        if (zipLen < 1_000_000)
            throw new InvalidOperationException($"Zip битый ({zipLen} байт)");

        progress?.Report("Распаковка…");
        try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(tmpZip, staging, overwriteFiles: true);
        if (!File.Exists(Path.Combine(staging, exeName)))
            throw new InvalidOperationException("В zip нет " + exeName);

        progress?.Report("Подготовка…");
        await Task.Yield();
        await Task.Run(() =>
        {
            try { ProcessNames.KillAllWorkers(); } catch { }
            ScheduleStagingSwap(root, staging, exePath);
            try { File.Delete(tmpZip); } catch { }
        }, ct);
        progress?.Report("Готово — закрытие…");
    }

    private static void ScheduleStagingSwap(string root, string staging, string exePath)
    {
        var pid = Environment.ProcessId;
        if (PlatformOs.IsLinux)
        {
            var sh = Path.Combine(Path.GetTempPath(), "onixboost-apply-update.sh");
            File.WriteAllText(sh, $"""
                #!/bin/bash
                ROOT="{root.TrimEnd('/')}"
                STAGING="{staging.TrimEnd('/')}"
                EXE="{exePath}"
                while kill -0 {pid} 2>/dev/null; do sleep 1; done
                sleep 2
                cp -a "$STAGING"/. "$ROOT"/
                rm -rf "$ROOT/.update-staging"
                chmod +x "$EXE" "$ROOT/dpi/bin/nfqws" "$ROOT/dpi/core/sing-box" 2>/dev/null || true
                nohup "$EXE" >/dev/null 2>&1 &
                rm -f -- "$0"
                """);
            try { Process.Start("chmod", "+x " + sh)?.WaitForExit(2000); } catch { }
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                Arguments = sh,
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (Process.Start(psi) == null)
                throw new InvalidOperationException("Не удалось запустить скрипт обновления");
            return;
        }

        var bat = Path.Combine(Path.GetTempPath(), "onixboost-apply-update.cmd");
        static string Q(string p) => "\"" + p.Replace("\"", "") + "\"";
        File.WriteAllText(bat, $"""
            @echo off
            setlocal EnableExtensions
            set "ROOT={root.TrimEnd('\\')}"
            set "STAGING={staging.TrimEnd('\\')}"
            set "EXE={exePath}"
            :wait
            timeout /t 1 /nobreak >nul
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul
            if not errorlevel 1 goto wait
            timeout /t 2 /nobreak >nul
            robocopy "%STAGING%" "%ROOT%" /E /IS /IT /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul
            if exist "%ROOT%\.update-staging" rmdir /S /Q "%ROOT%\.update-staging" >nul 2>&1
            start "" "%EXE%"
            del /F /Q "%~f0" >nul 2>&1
            """);
        var psiWin = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c start \"onix-upd\" /min cmd.exe /c " + Q(bat),
            WorkingDirectory = root,
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (Process.Start(psiWin) == null)
            throw new InvalidOperationException("Не удалось запустить скрипт обновления");
    }

    private static async Task DownloadFileAsync(
        string url, string dest, IProgress<string>? progress, CancellationToken ct, long minBytes)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (attempt > 1)
                    progress?.Report($"Повтор {attempt}/3…");
                LogLine($"download try={attempt} host={HostOf(url)}");

                long existing = 0;
                if (File.Exists(dest))
                {
                    try { existing = new FileInfo(dest).Length; } catch { existing = 0; }
                    if (existing > 0 && existing < minBytes)
                        LogLine($"resume from {existing} bytes");
                    else if (existing >= minBytes)
                    {
                        // leftover complete-looking file — start fresh
                        try { File.Delete(dest); } catch { }
                        existing = 0;
                    }
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(PerUrlTimeout);

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream,*/*");
                if (existing > 0)
                    req.Headers.Range = new RangeHeaderValue(existing, null);

                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                LogLine($"http {(int)resp.StatusCode} len={resp.Content.Headers.ContentLength} host={HostOf(url)} resume={existing}");

                var partial = (int)resp.StatusCode == 206;
                if ((int)resp.StatusCode == 416)
                {
                    try { File.Delete(dest); } catch { }
                    existing = 0;
                    throw new InvalidOperationException("Range not satisfiable — restart");
                }

                if (!partial && existing > 0 && resp.IsSuccessStatusCode)
                {
                    // Server ignored Range — rewrite from scratch
                    existing = 0;
                    try { File.Delete(dest); } catch { }
                }

                resp.EnsureSuccessStatusCode();

                var contentLen = resp.Content.Headers.ContentLength ?? -1;
                var total = partial && contentLen >= 0 ? existing + contentLen
                    : contentLen >= 0 ? contentLen
                    : -1;

                await using var src = await resp.Content.ReadAsStreamAsync(linked.Token);
                await using var dst = new FileStream(
                    dest,
                    existing > 0 && partial ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    256 * 1024,
                    useAsync: true);

                var buf = new byte[256 * 1024];
                long read = existing;
                int n;
                var lastPct = -1;
                while ((n = await src.ReadAsync(buf.AsMemory(0, buf.Length), linked.Token)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), linked.Token);
                    read += n;
                    if (total > 0)
                    {
                        var pct = (int)(read * 100 / total);
                        if (pct != lastPct && (pct % 2 == 0 || pct >= 99))
                        {
                            lastPct = pct;
                            progress?.Report($"Скачивание {pct}%");
                        }
                    }
                    else if (read % (8 * 1024 * 1024) < buf.Length)
                        progress?.Report($"Скачивание {read / (1024 * 1024)} МБ");
                }
                await dst.FlushAsync(linked.Token);
                progress?.Report("Скачивание 100%");
                if (read < minBytes)
                    throw new InvalidOperationException($"Скачано только {read} байт");
                return;
            }
            catch (Exception ex) when (attempt < 3 && ex is not OperationCanceledException)
            {
                last = ex;
                LogLine($"download fail try={attempt}: {ex.Message}");
                await Task.Delay(700 * attempt, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new TimeoutException("Таймаут скачивания (" + PerUrlTimeout.TotalMinutes + " мин)");
                LogLine(last.Message + " host=" + HostOf(url));
                break;
            }
        }
        throw last ?? new InvalidOperationException("Скачивание не удалось");
    }

    /// <summary>HEAD-probe mirrors; reachable ones first (by latency).</summary>
    private static async Task<List<string>> OrderUrlsAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var list = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count <= 1) return list;

        var scored = new List<(string url, long ms, bool ok)>();
        foreach (var url in list)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(HeadProbeTimeout);
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                sw.Stop();
                var ok = resp.IsSuccessStatusCode || (int)resp.StatusCode is 405 or 501;
                // Some CDNs reject HEAD — treat as soft-ok if not 4xx/5xx connection fail
                if (!ok && (int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
                    ok = false;
                scored.Add((url, sw.ElapsedMilliseconds, ok || (int)resp.StatusCode == 200));
                LogLine($"probe {(ok ? "ok" : "soft")} {HostOf(url)} {sw.ElapsedMilliseconds}ms {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                scored.Add((url, 60_000 + sw.ElapsedMilliseconds, false));
                LogLine($"probe fail {HostOf(url)}: {ex.GetType().Name}");
            }
        }

        return scored
            .OrderByDescending(x => x.ok)
            .ThenBy(x => x.ms)
            .Select(x => x.url)
            .ToList();
    }

    private static IEnumerable<string> SetupUrlCandidates(UpdateInfo info)
    {
        var list = new List<string>();
        void Add(string? u)
        {
            if (string.IsNullOrWhiteSpace(u)) return;
            if (list.Exists(x => string.Equals(x, u, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(u!);
        }

        Add(info.SetupUrl);
        foreach (var m in MirrorBases(info))
        {
            Add(m.TrimEnd('/') + "/" + SetupAssetName);
            Add(m.TrimEnd('/') + "/" + SetupAssetNameLegacy);
        }

        var ver = Normalize(info.Version);
        var gh = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{ver}/{SetupAssetName}";
        Add(gh);
        Add($"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{ver}/{SetupAssetNameLegacy}");
        Add($"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/{SetupAssetName}");
        Add($"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/{SetupAssetNameLegacy}");
        // Public GitHub download proxies (help when github.com is throttled)
        Add("https://ghfast.top/" + gh);
        Add("https://mirror.ghproxy.com/" + gh);
        return list;
    }

    private static IEnumerable<string> ZipUrlCandidates(UpdateInfo info)
    {
        var list = new List<string>();
        void Add(string? u)
        {
            if (string.IsNullOrWhiteSpace(u)) return;
            if (list.Exists(x => string.Equals(x, u, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(u!);
        }

        Add(info.ZipUrl);
        var zipName = PlatformOs.IsLinux ? LinuxZipAssetName : ZipAssetName;
        foreach (var m in MirrorBases(info))
        {
            Add(m.TrimEnd('/') + "/" + zipName);
            if (!PlatformOs.IsLinux)
                Add(m.TrimEnd('/') + "/" + ZipAssetNameLegacy);
        }

        var ver = Normalize(info.Version);
        var gh = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{ver}/{zipName}";
        Add(gh);
        Add($"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/{zipName}");
        Add("https://ghfast.top/" + gh);
        Add("https://mirror.ghproxy.com/" + gh);
        return list;
    }

    private static IEnumerable<string> MirrorBases(UpdateInfo info)
    {
        var set = new List<string>();
        void Add(string? m)
        {
            if (string.IsNullOrWhiteSpace(m)) return;
            m = m.Trim().TrimEnd('/');
            if (set.Exists(x => string.Equals(x, m, StringComparison.OrdinalIgnoreCase))) return;
            set.Add(m);
        }

        if (info.Mirrors != null)
            foreach (var m in info.Mirrors) Add(m);
        foreach (var m in BuiltInMirrors) Add(m);
        return set;
    }

    private static string LabelForUrl(string url)
    {
        if (url.Contains("github", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("ghproxy", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("ghfast", StringComparison.OrdinalIgnoreCase))
            return "Скачивание (зеркало)…";
        if (url.Contains(":8891", StringComparison.Ordinal))
            return "Скачивание…";
        return "Скачивание…";
    }

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host + (new Uri(url).IsDefaultPort ? "" : ":" + new Uri(url).Port); }
        catch { return "?"; }
    }

    private static void TryUnblockFile(string path)
    {
        try
        {
            var zone = path + ":Zone.Identifier";
            if (File.Exists(zone)) File.Delete(zone);
        }
        catch { }
    }

    public static bool IsNewer(string remote, string local)
    {
        if (!TryParse(remote, out var r) || !TryParse(local, out var l))
            return !string.Equals(Normalize(remote), Normalize(local), StringComparison.OrdinalIgnoreCase);
        // Public relaunch: 1.x supersedes legacy 2.x / 3.x line (semver alone would regress).
        if (r.Major == 1 && l.Major >= 2) return true;
        if (l.Major == 1 && r.Major >= 2) return false;
        return r.CompareTo(l) > 0;
    }

    public static void OpenReleasesInBrowser()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = ReleasesLatest, UseShellExecute = true });
        }
        catch { }
    }

    private static async Task<UpdateInfo?> TryGitHubReleaseAsync(CancellationToken ct)
    {
        // Windows: only /releases/latest with Setup/Update (stable track).
        // Linux: scan recent releases for OnixBoost-linux-x64.zip (may be prerelease).
        if (PlatformOs.IsLinux)
            return await TryGitHubLinuxReleaseAsync(ct);

        using var req = new HttpRequestMessage(HttpMethod.Get, ApiLatest);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var ver = Normalize(tag);
        string? setupUrl = null;
        string? zipUrl = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                var url = a.GetProperty("browser_download_url").GetString();
                if (name.Equals(ZipAssetName, StringComparison.OrdinalIgnoreCase))
                    zipUrl = url;
                else if (name.Equals(SetupAssetName, StringComparison.OrdinalIgnoreCase))
                    setupUrl = url;
            }
        }

        // Never invent Setup URL for a Linux-only tag — that made Win offer 2.10.x.
        if (string.IsNullOrEmpty(setupUrl) && string.IsNullOrEmpty(zipUrl))
        {
            LogLine("github latest " + ver + " has no Windows Setup/Update — skip");
            return null;
        }

        var notes = root.TryGetProperty("body", out var body) ? body.GetString() : null;
        return new UpdateInfo(ver, setupUrl ?? "", zipUrl, notes, BuiltInMirrors);
    }

    /// <summary>Newest GitHub release (incl. prerelease) that ships the Linux zip.</summary>
    private static async Task<UpdateInfo?> TryGitHubLinuxReleaseAsync(CancellationToken ct)
    {
        const string listUrl =
            "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases?per_page=20";
        using var req = new HttpRequestMessage(HttpMethod.Get, listUrl);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draft) && draft.GetBoolean())
                continue;
            string? linuxZip = null;
            if (rel.TryGetProperty("assets", out var assets))
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    if (!name.Equals(LinuxZipAssetName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    linuxZip = a.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
            if (string.IsNullOrEmpty(linuxZip)) continue;

            var tag = rel.GetProperty("tag_name").GetString() ?? "";
            var ver = Normalize(tag);
            var notes = rel.TryGetProperty("body", out var body) ? body.GetString() : null;
            LogLine("github linux release " + ver);
            return new UpdateInfo(ver, "", linuxZip, notes, BuiltInMirrors);
        }

        LogLine("github: no release with linux zip");
        return null;
    }

    private static async Task<UpdateInfo?> TryManifestAsync(string manifestUrl, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(manifestUrl, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;

        var mirrors = new List<string>();
        if (root.TryGetProperty("mirrors", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in mArr.EnumerateArray())
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) mirrors.Add(s!);
            }
        }
        foreach (var b in BuiltInMirrors)
            if (!mirrors.Contains(b, StringComparer.OrdinalIgnoreCase))
                mirrors.Add(b);

        var notes = root.TryGetProperty("notes", out var n) ? n.GetString() : null;

        // Split tracks: Windows = version/url/zip ; Linux = linux_version/linux_zip
        if (PlatformOs.IsLinux)
        {
            var linuxVer = root.TryGetProperty("linux_version", out var lv)
                ? Normalize(lv.GetString() ?? "")
                : "";
            if (string.IsNullOrEmpty(linuxVer) && root.TryGetProperty("version", out var vFallback))
                linuxVer = Normalize(vFallback.GetString() ?? "");

            string? linuxZip = null;
            if (root.TryGetProperty("linux_zip", out var lz))
                linuxZip = lz.GetString();
            if (string.IsNullOrWhiteSpace(linuxZip) || string.IsNullOrEmpty(linuxVer))
            {
                LogLine("manifest " + HostOf(manifestUrl) + ": no linux_version/linux_zip — skip");
                return null;
            }

            return new UpdateInfo(linuxVer, "", linuxZip, notes, mirrors);
        }

        var ver = Normalize(root.GetProperty("version").GetString() ?? "");
        var setupUrl = root.TryGetProperty("url", out var u) ? u.GetString() : null;
        setupUrl ??= NlHttp80 + "/" + SetupAssetName;
        string? zipUrl = null;
        if (root.TryGetProperty("zip", out var z))
            zipUrl = z.GetString();
        zipUrl ??= NlHttp80 + "/" + ZipAssetName;

        return new UpdateInfo(ver, setupUrl!, zipUrl, notes, mirrors);
    }

    private static void LogLine(string msg)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}";
            File.AppendAllText(UpdateLogPath, line, Encoding.UTF8);
            Logger.Info("update: " + msg);
        }
        catch { }
    }

    private static string Normalize(string v)
    {
        v = v.Trim();
        if (v.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            v = v[1..];
        return v;
    }

    private static bool TryParse(string s, out Version ver)
    {
        s = Normalize(s);
        if (!Version.TryParse(s, out ver!))
            return false;
        // .NET: "1.0" → Build/Revision = -1, so "1.0.0" falsely compares as newer.
        ver = new Version(
            ver.Major,
            ver.Minor,
            ver.Build < 0 ? 0 : ver.Build,
            ver.Revision < 0 ? 0 : ver.Revision);
        return true;
    }

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 15,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(25)
        };
        var c = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "OnixBoost-Updater/2.9");
        return c;
    }
}
