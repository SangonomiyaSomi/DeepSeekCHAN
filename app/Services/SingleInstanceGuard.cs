using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services;

public static class SingleInstanceGuard
{
    private const string ExpectedExecutableName = "DeepSeekCHAN.exe";
    private static FileStream? instanceLock;

    public static bool EnsureExecutableName()
    {
        var executable = Environment.ProcessPath;
        var name = Path.GetFileName(executable);
        if (string.Equals(name, ExpectedExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _ = MessageBoxW(
            IntPtr.Zero,
            "DeepSeekCHAN 只能以 DeepSeekCHAN.exe 文件名运行。\nThe executable must be named DeepSeekCHAN.exe.",
            "DeepSeekCHAN",
            0x00000010 | 0x00040000);
        return false;
    }

    public static bool TryAcquire()
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeepSeekCHAN");
            Directory.CreateDirectory(folder);
            instanceLock = new FileStream(
                Path.Combine(folder, "instance.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void ActivateExisting()
    {
        var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        var currentId = Environment.ProcessId;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    if (process.Id == currentId)
                    {
                        continue;
                    }

                    process.Refresh();
                    var handle = process.MainWindowHandle;
                    if (handle != IntPtr.Zero)
                    {
                        _ = ShowWindow(handle, 9);
                        _ = SetForegroundWindow(handle);
                        return;
                    }
                }
            }

            Thread.Sleep(100);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
