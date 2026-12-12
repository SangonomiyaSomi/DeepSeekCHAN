using DeepSeekCHAN.Services;
using Microsoft.UI.Xaml;

namespace DeepSeekCHAN;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();
    public static Window? Shell { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!SingleInstanceGuard.EnsureExecutableName())
        {
            Environment.Exit(1);
            return;
        }

        // 诊断入口：DeepSeekCHAN.exe --ood-probe <输出文件> <oodcmd 参数>，跑完即退出（用于验证 O&O CLI 桥）。
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length >= 3 && commandLine[1] == "--ood-registry")
        {
            var restored = DeepSeekCHAN.Services.Defrag.OodDefragBridge.EnsureRegistry(out var note);
            System.IO.File.WriteAllText(commandLine[2],
                "restored=" + restored + Environment.NewLine + "message=" + note + Environment.NewLine +
                "available=" + DeepSeekCHAN.Services.Defrag.OodDefragBridge.IsAvailable);
            Environment.Exit(0);
            return;
        }

        if (commandLine.Length >= 4 && commandLine[1] == "--ood-probe")
        {
            try
            {
                using var writer = new System.IO.StreamWriter(commandLine[2], false, System.Text.Encoding.UTF8) { AutoFlush = true };
                var text = DeepSeekCHAN.Services.Defrag.DefragService.OodProbeStreamAsync(commandLine[3], line => writer.WriteLine(line)).GetAwaiter().GetResult();
                writer.WriteLine("exit=" + text);
            }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(commandLine[2], "ERROR: " + ex);
            }
            Environment.Exit(0);
            return;
        }

        // 诊断入口：DeepSeekCHAN.exe --gpu-probe <输出文件>，Dump 显卡枚举与各分节条目后退出。
        if (commandLine.Length >= 3 && commandLine[1] == "--gpu-probe")
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var choice in DeepSeekCHAN.Services.Hardware.GpuInfoProvider.EnumerateChoices())
                {
                    sb.AppendLine($"GPU {choice.Index}: {choice.Name} nvidia={choice.Nvidia}");
                }
                foreach (var choice in DeepSeekCHAN.Services.Hardware.GpuInfoProvider.EnumerateChoices())
                {
                    foreach (var category in new[] { "AdvBios", "AdvCuda", "AdvGeneral" })
                    {
                        sb.AppendLine($"--- GPU {choice.Index} {category} ---");
                        foreach (var item in DeepSeekCHAN.Services.Hardware.GpuInfoProvider.AdvancedFor(choice.Index, category))
                        {
                            sb.AppendLine(item.LabelKey + " = " + item.Value);
                        }
                    }
                }
                System.IO.File.WriteAllText(commandLine[2], sb.ToString());
            }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(commandLine[2], "ERROR: " + ex);
            }
            Environment.Exit(0);
            return;
        }

        if (!SingleInstanceGuard.TryAcquire())
        {
            SingleInstanceGuard.ActivateExisting();
            Environment.Exit(0);
            return;
        }

        Settings = AppSettings.Load();
        Settings.Save();
        Loc.Load(Settings.Language);
        UnhandledException += (_, e) => LogCrash(e.Exception);
        // 后台线程/任务的未处理异常也落盘，便于定位“放久了闪退”。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception) LogCrash(exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };
        try
        {
            ShowShell();
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            throw;
        }
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "chanhw");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.txt"), DateTime.Now + Environment.NewLine + ex + Environment.NewLine);
        }
        catch
        {
            // 诊断日志失败不影响启动。
        }
    }

    private static void ShowShell()
    {
        var window = new MainWindow();
        Shell = window;
        window.Activate();
    }

    public static void ReloadShell()
    {
        var old = Shell;
        ShowShell();
        old?.Close();
    }
}