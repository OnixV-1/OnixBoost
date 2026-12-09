using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace OnixBoost.Services;

/// <summary>
/// Autostart OnixBoost with Windows.
/// Soft is requireAdministrator — HKCU/HKLM Run cannot launch elevated apps at logon
/// (Windows suppresses UAC → silent skip). Use a logon Scheduled Task:
/// InteractiveToken + HighestAvailable for the current user (XML registration).
/// </summary>
public static class WindowsAutostart
{
    public const string TaskName = "OnixBoost";
    private const string RunValueName = "OnixBoost";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
#if WINDOWS
        if (TaskExists()) return true;
        return RunKeyExists(Registry.CurrentUser) || RunKeyExistsLocalMachine();
#else
        return false;
#endif
    }

    public static void SetEnabled(bool enabled)
    {
#if WINDOWS
        try
        {
            if (enabled)
            {
                var exe = Environment.ProcessPath
                           ?? Path.Combine(AppPaths.Root, "OnixBoost.exe");
                if (!File.Exists(exe))
                    throw new FileNotFoundException("OnixBoost.exe not found", exe);
                CreateLogonTask(exe);
                ClearRunKeys();
                Logger.Info("autostart: task OK → " + exe);
            }
            else
            {
                DeleteLogonTask();
                ClearRunKeys();
                Logger.Info("autostart: disabled");
            }
        }
        catch (Exception ex)
        {
            Logger.Info("autostart: " + ex.Message);
            throw;
        }
#else
        _ = enabled;
#endif
    }

#if WINDOWS
    private static bool RunKeyExists(RegistryKey root)
    {
        try
        {
            using var key = root.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(RunValueName) != null;
        }
        catch { return false; }
    }

    private static bool RunKeyExistsLocalMachine()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            return RunKeyExists(baseKey);
        }
        catch { return false; }
    }

    private static void ClearRunKeys()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            hkcu?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(RunKey, writable: true);
            hklm?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static bool TaskExists()
    {
        var (code, _) = RunSchtasks(new[] { "/Query", "/TN", TaskName, "/FO", "LIST" });
        return code == 0;
    }

    private static void CreateLogonTask(string exePath)
    {
        var user = WindowsIdentity.GetCurrent().Name; // e.g. PC\Onax
        if (string.IsNullOrWhiteSpace(user))
            throw new InvalidOperationException("cannot resolve current Windows user");

        var workDir = Path.GetDirectoryName(exePath) ?? AppPaths.Root;
        // UTF-16 XML is what schtasks /XML expects.
        var xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo>\r\n" +
            "    <Author>OnixBoost</Author>\r\n" +
            "    <Description>Start OnixBoost elevated at user logon (UAC-safe)</Description>\r\n" +
            "  </RegistrationInfo>\r\n" +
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
            "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>false</Hidden>\r\n" +
            "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
            "    <WakeToRun>false</WakeToRun>\r\n" +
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

        var tmp = Path.Combine(Path.GetTempPath(), "onixboost-autostart-" + Environment.ProcessId + ".xml");
        try
        {
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            var (code, output) = RunSchtasks(new[] { "/Create", "/TN", TaskName, "/XML", tmp, "/F" });
            if (code != 0)
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(output)
                        ? $"schtasks /XML failed ({code})"
                        : output.Trim());
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }

        if (!TaskExists())
            throw new InvalidOperationException("задача автозапуска не появилась в планировщике");
    }

    private static void DeleteLogonTask()
    {
        RunSchtasks(new[] { "/Delete", "/F", "/TN", TaskName });
    }

    private static (int code, string output) RunSchtasks(string[] args)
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
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        try
        {
            try
            {
                psi.StandardOutputEncoding = Encoding.GetEncoding(866);
                psi.StandardErrorEncoding = Encoding.GetEncoding(866);
            }
            catch { }

            using var p = Process.Start(psi);
            if (p == null) return (-1, "schtasks start failed");
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(20000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, "schtasks timeout");
            }
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
#endif
}
