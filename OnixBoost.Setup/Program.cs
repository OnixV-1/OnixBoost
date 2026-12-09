using System;
using Avalonia;

namespace OnixBoost.Setup;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)
                              || a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                if (!Installer.EnsureAdmin(args))
                    return 0;
                var silent = args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase)
                                           || a.Equals("/S", StringComparison.OrdinalIgnoreCase));
                return Installer.Uninstall(silent);
            }

            var opt = Installer.ParseArgs(args);

            if (opt.Silent)
            {
                if (!Installer.EnsureAdmin(args))
                    return 0;
                Installer.RunInstall(opt);
                return 0;
            }

            // Interactive GUI — UAC via manifest / EnsureAdmin before window
            if (!Installer.EnsureAdmin(args))
                return 0;

            return BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Installer.Log("FAIL: " + ex);
            try { ShowPopup("Ошибка установки OnixBoost:\n" + ex.Message); }
            catch { }
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void ShowPopup(string text)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return;
            dynamic sh = Activator.CreateInstance(t)!;
            sh.Popup(text, 0, "OnixBoost Setup", 16);
        }
        catch { }
    }
}
