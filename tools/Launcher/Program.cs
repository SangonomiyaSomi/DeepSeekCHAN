using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DeepSeekCHAN.Launcher;

/// <summary>
/// 单文件启动器：把内嵌的 payload.zip（含 O&amp;O Defrag 资源）解压到
/// %LOCALAPPDATA%\DeepSeekCHAN\single\&lt;hash&gt;，再启动真正的 DeepSeekCHAN.exe。
/// </summary>
internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "chan-single.log");

    private static void Log(string message)
    {
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine); } catch { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Log("start " + string.Join(" ", args));
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
            using var payload = resourceName is null ? null : assembly.GetManifestResourceStream(resourceName);
            if (payload is null)
            {
                Log("payload missing; resources=" + string.Join(",", Assembly.GetExecutingAssembly().GetManifestResourceNames()));
                Fail("启动器缺少内嵌负载。");
                return 1;
            }
            Log("payload ok");

            var hash = Hash(payload);
            payload.Position = 0;

            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeepSeekCHAN", "single", hash[..12]);
            var exe = Path.Combine(root, "DeepSeekCHAN.exe");
            var marker = Path.Combine(root, ".ready");

            Log("root=" + root);
            if (!File.Exists(exe) || !File.Exists(marker))
            {
                Log("extracting");
                Directory.CreateDirectory(root);
                using var archive = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
                archive.ExtractToDirectory(root, overwriteFiles: true);
                File.WriteAllText(marker, hash);
                Log("extracted");
            }

            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = root,
                UseShellExecute = true,
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            Log("launching " + exe);
            Process.Start(start);
            Log("launched");
            return 0;
        }
        catch (Exception ex)
        {
            Log("ERROR " + ex);
            Fail(ex.ToString());
            return 2;
        }
    }

    private static string Hash(Stream stream)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(stream);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static void Fail(string message)
        => MessageBoxW(IntPtr.Zero, message, "DeepSeekCHAN 启动失败", 0x10);
}
