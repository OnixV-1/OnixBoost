using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace OnixBoost.Setup;

internal sealed class InstallOptions
{
    public string InstallDir { get; set; } = Installer.DefaultInstallDir;
    public bool DesktopShortcut { get; set; } = true;
    public bool StartMenuShortcut { get; set; } = true;
    public bool Autostart { get; set; } = true;
    public bool LaunchAfter { get; set; } = true;
    public bool Silent { get; set; }
}

internal static class Installer
{
    public const string AppName = "OnixV Soft";
    public const string AppNameLegacy = "OnixBoost";
    // Latin-only path (DPI/WinDivert). Legacy C:\OnixBoost still detected for upgrades.
    public static readonly string DefaultInstallDir = @"C:\OnixV-Soft";
    public static readonly string LegacyInstallDir = @"C:\OnixBoost";
    public static readonly string SetupLog = Path.Combine(Path.GetTempPath(), "onixboost-setup.log");

    public static string AppVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "0.0.0";
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static string? DetectExistingInstallDir()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OnixBoost");
            var loc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                return loc.TrimEnd('\\');
        }
        catch { }

        foreach (var dir in new[] { DefaultInstallDir, LegacyInstallDir })
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "OnixBoost.exe")))
                return dir;
        }
        return null;
    }

    public static bool IsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool EnsureAdmin(string[] args)
    {
        if (IsAdmin()) return true;
        var self = Environment.ProcessPath;
        if (string.IsNullOrEmpty(self))
            throw new InvalidOperationException("Нужны права администратора.");
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = self,
                Arguments = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Exception ex)
        {
            Log("UAC cancelled: " + ex.Message);
            throw new InvalidOperationException(
                "Нужны права администратора (UAC). Установку отменили.", ex);
        }
        return false;
    }

    public static InstallOptions ParseArgs(string[] args)
    {
        var opt = new InstallOptions();
        foreach (var raw in args)
        {
            var a = raw.Trim();
            if (a.Equals("/silent", StringComparison.OrdinalIgnoreCase)
                || a.Equals("/S", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--silent", StringComparison.OrdinalIgnoreCase))
            {
                opt.Silent = true;
                continue;
            }
            if (a.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
            {
                var eq = a.IndexOf('=');
                var path = a[(eq + 1)..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(path))
                    opt.InstallDir = path;
                continue;
            }
            if (a.Equals("/nodesktop", StringComparison.OrdinalIgnoreCase))
                opt.DesktopShortcut = false;
            else if (a.Equals("/nostartmenu", StringComparison.OrdinalIgnoreCase))
                opt.StartMenuShortcut = false;
            else if (a.Equals("/nolaunch", StringComparison.OrdinalIgnoreCase))
                opt.LaunchAfter = false;
            else if (a.StartsWith("/autostart=", StringComparison.OrdinalIgnoreCase))
            {
                var v = a["/autostart=".Length..];
                opt.Autostart = v is "1" or "true" or "yes";
            }
        }

        if (opt.Silent)
        {
            // In-app update: keep existing shortcuts/autostart unless flags say otherwise.
            // Default silent = update in place, relaunch, do not flip autostart off.
            var existing = DetectExistingInstallDir();
            if (existing != null &&
                !args.Any(x => x.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase)
                               || x.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase)))
                opt.InstallDir = existing;
            // Don't force-enable autostart on silent update unless asked.
            if (!args.Any(x => x.StartsWith("/autostart=", StringComparison.OrdinalIgnoreCase)))
                opt.Autostart = IsAutostartEnabled();
        }

        return opt;
    }

    public static void RunInstall(InstallOptions opt, Action<string>? progress = null)
    {
        Log($"Setup {AppVersion} silent={opt.Silent} dest={opt.InstallDir}");
        progress?.Invoke("Остановка процессов…");
        KillRunning();
        Thread.Sleep(1200);
        KillRunning();
        Thread.Sleep(400);

        progress?.Invoke("Распаковка файлов…");
        ExtractPayload(opt.InstallDir, progress);

        progress?.Invoke("Ярлыки и автозапуск…");
        CreateShortcuts(opt);
        SetAutostart(opt.Autostart, Path.Combine(opt.InstallDir, "OnixBoost.exe"));
        RegisterUninstall(opt.InstallDir);

        progress?.Invoke("Готово");
        Log("OK install complete");

        if (opt.LaunchAfter)
            LaunchApp(opt.InstallDir);
    }

    public static int Uninstall(bool silent)
    {
        Log("uninstall start");
        KillRunning();
        SetAutostart(false, null);

        var installDir = DetectExistingInstallDir() ?? DefaultInstallDir;
        try
        {
            var desktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "OnixBoost.lnk");
            if (File.Exists(desktop)) File.Delete(desktop);
        }
        catch { }
        try
        {
            var userDesktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "OnixBoost.lnk");
            if (File.Exists(userDesktop)) File.Delete(userDesktop);
        }
        catch { }
        try
        {
            var startMenu = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", AppName);
            if (Directory.Exists(startMenu))
                Directory.Delete(startMenu, true);
        }
        catch { }
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OnixBoost", throwOnMissingSubKey: false);
        }
        catch { }

        var bat = Path.Combine(Path.GetTempPath(), "onixboost-uninstall.cmd");
        File.WriteAllText(bat, $"""
            @echo off
            timeout /t 2 /nobreak >nul
            rmdir /s /q "{installDir}"
            del "%~f0"
            """);
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{bat}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        Log("uninstall scheduled");
        return 0;
    }

    public static void KillRunning()
    {
        foreach (var name in new[] { "OnixBoost", "winws", "sing-box", "zapret" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    if (p.Id == Environment.ProcessId) continue;
                    try
                    {
                        Log($"kill {name} pid={p.Id}");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(4000);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void ExtractPayload(string dest, Action<string>? progress)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("OnixBoost.Setup.payload.zip")
            ?? throw new InvalidOperationException("payload.zip не встроен — пересоберите Setup.");

        Directory.CreateDirectory(dest);
        Log("extract to " + dest);

        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var ok = 0;
        var fail = 0;
        var total = zip.Entries.Count;
        var n = 0;
        foreach (var entry in zip.Entries)
        {
            n++;
            if (n % 40 == 0)
                progress?.Invoke($"Распаковка… {n}/{total}");

            if (string.IsNullOrEmpty(entry.Name) &&
                (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
            {
                Directory.CreateDirectory(Path.Combine(dest, entry.FullName));
                continue;
            }

            var rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var outPath = Path.Combine(dest, rel);
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (TryExtractEntry(entry, outPath))
                ok++;
            else
                fail++;
        }

        Log($"extract done ok={ok} fail={fail}");
        if (!File.Exists(Path.Combine(dest, "OnixBoost.exe")))
            throw new FileNotFoundException("OnixBoost.exe не найден после распаковки");
    }

    private static bool TryExtractEntry(ZipArchiveEntry entry, string outPath)
    {
        for (var i = 0; i < 4; i++)
        {
            try
            {
                entry.ExtractToFile(outPath, overwrite: true);
                return true;
            }
            catch (IOException) when (i < 3)
            {
                try
                {
                    var bak = outPath + ".old";
                    if (File.Exists(bak)) File.Delete(bak);
                    if (File.Exists(outPath)) File.Move(outPath, bak);
                }
                catch { }
                Thread.Sleep(400 * (i + 1));
            }
            catch (UnauthorizedAccessException) when (i < 3)
            {
                Thread.Sleep(400 * (i + 1));
            }
            catch (Exception ex)
            {
                Log("extract skip " + outPath + ": " + ex.Message);
                return false;
            }
        }
        Log("extract FAIL " + outPath);
        return false;
    }

    private static void CreateShortcuts(InstallOptions opt)
    {
        var exe = Path.Combine(opt.InstallDir, "OnixBoost.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException("OnixBoost.exe не найден после распаковки", exe);

        // Drop legacy OnixBoost.lnk so desktop isn't stuck on old name/icon
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        TryDelete(Path.Combine(desktop, "OnixBoost.lnk"));
        TryDelete(Path.Combine(desktop, AppNameLegacy + ".lnk"));
        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        TryDelete(Path.Combine(userDesktop, "OnixBoost.lnk"));
        TryDelete(Path.Combine(userDesktop, AppNameLegacy + ".lnk"));

        if (opt.DesktopShortcut)
        {
            WriteShortcut(Path.Combine(desktop, AppName + ".lnk"), exe, opt.InstallDir);
            try { WriteShortcut(Path.Combine(userDesktop, AppName + ".lnk"), exe, opt.InstallDir); } catch { }
        }

        if (opt.StartMenuShortcut)
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
            foreach (var folder in new[] { AppName, AppNameLegacy })
            {
                var legacyDir = Path.Combine(programs, "Programs", folder);
                TryDelete(Path.Combine(legacyDir, "OnixBoost.lnk"));
                TryDelete(Path.Combine(legacyDir, AppNameLegacy + ".lnk"));
            }
            var startMenu = Path.Combine(programs, "Programs", AppName);
            Directory.CreateDirectory(startMenu);
            TryDelete(Path.Combine(startMenu, "OnixBoost.lnk"));
            WriteShortcut(Path.Combine(startMenu, AppName + ".lnk"), exe, opt.InstallDir);
            WriteShortcut(Path.Combine(startMenu, "Удалить " + AppName + ".lnk"),
                Environment.ProcessPath ?? Path.Combine(opt.InstallDir, "OnixV-Soft-Setup.exe"),
                opt.InstallDir, "/uninstall");
        }

        try
        {
            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self) && File.Exists(self))
            {
                File.Copy(self, Path.Combine(opt.InstallDir, "OnixV-Soft-Setup.exe"), overwrite: true);
                File.Copy(self, Path.Combine(opt.InstallDir, "OnixBoost-Setup.exe"), overwrite: true);
            }
        }
        catch (Exception ex) { Log("copy setup: " + ex.Message); }
    }

    private static void WriteShortcut(string lnkPath, string target, string workDir, string? args = null)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell недоступен");
        dynamic shell = Activator.CreateInstance(shellType)!;
        var sc = shell.CreateShortcut(lnkPath);
        sc.TargetPath = target;
        sc.WorkingDirectory = workDir;
        if (!string.IsNullOrEmpty(args))
            sc.Arguments = args;
        sc.Description = "OnixV · SOFT";
        // Prefer standalone .ico (light squircle mark); fallback to exe embedded icon
        var icoFile = Path.Combine(workDir, "onixboost.ico");
        if (!File.Exists(icoFile))
            icoFile = Path.Combine(workDir, "Assets", "onixboost.ico");
        if (File.Exists(icoFile))
            sc.IconLocation = icoFile + ",0";
        else
        {
            var exeIco = Path.Combine(workDir, "OnixBoost.exe");
            if (File.Exists(exeIco))
                sc.IconLocation = exeIco + ",0";
        }
        sc.Save();
    }

    public static bool IsAutostartEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var tn in new[] { AppNameLegacy, AppName })
            {
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("/Query");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(tn);
                using var p = Process.Start(psi);
                if (p == null) continue;
                p.WaitForExit(8000);
                if (p.ExitCode == 0) return true;
            }
        }
        catch { }

        // Legacy Run keys (pre-1.0.2)
        foreach (var name in new[] { AppNameLegacy, AppName })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run");
                if (key?.GetValue(name) != null) return true;
            }
            catch { }
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run");
                if (key?.GetValue(name) != null) return true;
            }
            catch { }
        }
        return false;
    }

    public static void SetAutostart(bool enabled, string? exePath)
    {
        // Soft is requireAdministrator — Run keys silently fail at logon.
        // Register XML logon task: InteractiveToken + HighestAvailable for current user.
        try
        {
            ClearLegacyRunKeys();
            if (enabled && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var user = WindowsIdentity.GetCurrent().Name;
                var workDir = Path.GetDirectoryName(exePath) ?? DefaultInstallDir;
                var xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <Triggers>\r\n" +
                    "    <LogonTrigger>\r\n" +
                    "      <Enabled>true</Enabled>\r\n" +
                    "      <UserId>" + SecurityElement.Escape(user) + "</UserId>\r\n" +
                    "      <Delay>PT15S</Delay>\r\n" +
                    "    </LogonTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals>\r\n" +
                    "    <Principal id=\"Author\">\r\n" +
                    "      <UserId>" + SecurityElement.Escape(user) + "</UserId>\r\n" +
                    "      <LogonType>InteractiveToken</LogonType>\r\n" +
                    "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                    "    </Principal>\r\n" +
                    "  </Principals>\r\n" +
                    "  <Settings>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                    "    <Enabled>true</Enabled>\r\n" +
                    "    <Hidden>false</Hidden>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "    <Priority>7</Priority>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\">\r\n" +
                    "    <Exec>\r\n" +
                    "      <Command>" + SecurityElement.Escape(exePath) + "</Command>\r\n" +
                    "      <Arguments>--autostart</Arguments>\r\n" +
                    "      <WorkingDirectory>" + SecurityElement.Escape(workDir) + "</WorkingDirectory>\r\n" +
                    "    </Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>\r\n";
                var tmp = Path.Combine(Path.GetTempPath(), "onixboost-setup-autostart.xml");
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.System),
                            "schtasks.exe"),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    psi.ArgumentList.Add("/Create");
                    psi.ArgumentList.Add("/TN");
                    psi.ArgumentList.Add(AppNameLegacy); // keep latin task id for upgrades
                    psi.ArgumentList.Add("/XML");
                    psi.ArgumentList.Add(tmp);
                    psi.ArgumentList.Add("/F");
                    using var p = Process.Start(psi)
                        ?? throw new InvalidOperationException("schtasks start failed");
                    var err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
                    p.WaitForExit(20000);
                    if (p.ExitCode != 0)
                        throw new InvalidOperationException(err.Trim());
                    Log("autostart task on (xml) user=" + user);
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
            else
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "schtasks.exe"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/F");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(AppNameLegacy);
                using var p = Process.Start(psi);
                p?.WaitForExit(8000);
                Log("autostart task off");
            }
        }
        catch (Exception ex) { Log("autostart: " + ex.Message); }
    }

    private static void ClearLegacyRunKeys()
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                key?.DeleteValue(AppNameLegacy, throwOnMissingValue: false);
                key?.DeleteValue(AppName, throwOnMissingValue: false);
            }
            catch { }
        }
    }

    private static void RegisterUninstall(string installDir)
    {
        var keyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OnixBoost";
        using var key = Registry.LocalMachine.CreateSubKey(keyPath)
            ?? throw new InvalidOperationException("Не удалось записать Uninstall в реестр");
        var setup = Path.Combine(installDir, "OnixV-Soft-Setup.exe");
        if (!File.Exists(setup))
            setup = Path.Combine(installDir, "OnixBoost-Setup.exe");
        key.SetValue("DisplayName", "OnixV Soft");
        key.SetValue("DisplayVersion", AppVersion);
        key.SetValue("Publisher", "OnixV");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", Path.Combine(installDir, "OnixBoost.exe"));
        key.SetValue("UninstallString", $"\"{setup}\" /uninstall");
        key.SetValue("QuietUninstallString", $"\"{setup}\" /uninstall /silent");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try
        {
            long size = 0;
            foreach (var f in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
                size += new FileInfo(f).Length;
            key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
        }
        catch { }
    }

    public static void LaunchApp(string installDir)
    {
        var exe = Path.Combine(installDir, "OnixBoost.exe");
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = installDir,
            UseShellExecute = true
        });
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static void Log(string msg)
    {
        try
        {
            File.AppendAllText(SetupLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
