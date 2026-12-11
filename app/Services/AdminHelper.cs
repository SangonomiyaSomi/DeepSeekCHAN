using System.Diagnostics;
using System.Security.Principal;

namespace DeepSeekCHAN.Services;

public static class AdminHelper
{
    public static bool IsAdministrator
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    public static void RestartElevated()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path)) return;
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Verb = "runas",
        });
    }
}